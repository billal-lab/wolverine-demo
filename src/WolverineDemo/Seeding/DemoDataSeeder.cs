using System.Diagnostics;
using Bogus;
using Npgsql;
using NpgsqlTypes;
using WolverineDemo.Search;

namespace WolverineDemo.Seeding;

public sealed record SeedResult(int Tenants, int Dossiers, int Quotes, int SearchEntries, double Seconds);

/// <summary>
/// Génère des centaines de milliers de dossiers / devis réalistes et les insère avec COPY (binaire).
///
/// COPY contourne EF, donc l'intercepteur : les lignes d'index sont calculées ici avec LES MÊMES
/// contributeurs et LA MÊME normalisation que l'application, et insérées dans la même transaction
/// que les données. C'est le modèle à suivre pour tout import en masse.
/// </summary>
public sealed class DemoDataSeeder(IConfiguration configuration, SearchContributorRegistry registry, ILogger<DemoDataSeeder> logger)
{
    private const int ChunkSize = 20_000;
    private const int TenantCount = 20;

    public async Task<SeedResult> SeedAsync(int dossierCount, int seed, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        Randomizer.Seed = new Random(seed);

        var fr = new Faker("fr");
        var es = new Faker("es");   // ~20 % de noms espagnols (la future appli Espagne)
        var rnd = new Random(seed);

        var dossierContributor = registry.For(typeof(Dossier))!;
        var quoteContributor = registry.For(typeof(Quote))!;

        await using var dataSource = NpgsqlDataSource.Create(configuration.GetConnectionString("postgres")!);

        var sequencePerTenant = new int[TenantCount + 1];
        var quoteSequence = 0;
        int dossiers = 0, quotes = 0, entries = 0;

        while (dossiers < dossierCount)
        {
            var size = Math.Min(ChunkSize, dossierCount - dossiers);
            var chunkDossiers = new List<Dossier>(size);
            var chunkQuotes = new List<Quote>(size * 2);

            for (var i = 0; i < size; i++)
            {
                var tenantNo = PickTenant(rnd);
                var f = rnd.NextDouble() < 0.2 ? es : fr;
                var createdAt = DateTimeOffset.UtcNow.AddDays(-rnd.Next(0, 3 * 365)).AddMinutes(-rnd.Next(0, 1440));
                var firstName = f.Name.FirstName();
                var lastName = f.Name.LastName();

                var dossier = new Dossier
                {
                    Id = Guid.CreateVersion7(createdAt),
                    TenantId = $"t{tenantNo}",
                    Reference = $"CCT-{createdAt:yyyyMM}-{tenantNo:000}-{++sequencePerTenant[tenantNo]:00000}",
                    CreatedAt = createdAt,
                    Beneficiary = new Beneficiary
                    {
                        FirstName = firstName,
                        LastName = lastName,
                        Email = f.Internet.Email(firstName, lastName),
                        City = f.Address.City()
                    },
                    MandataireNote = rnd.NextDouble() < 0.3 ? $"lot {f.Lorem.Word()} {f.Random.AlphaNumeric(4)}" : null
                };
                chunkDossiers.Add(dossier);

                // 0 à 3 devis par dossier (~1,5 en moyenne)
                var quoteCount = rnd.Next(0, 4);
                for (var q = 0; q < quoteCount; q++)
                {
                    chunkQuotes.Add(new Quote
                    {
                        Id = Guid.CreateVersion7(createdAt),
                        TenantId = dossier.TenantId,
                        DossierId = dossier.Id,
                        Number = $"DEV-{createdAt:yyyy}-{++quoteSequence:000000}"
                    });
                }
            }

            var now = DateTimeOffset.UtcNow;
            var chunkEntries = chunkDossiers.SelectMany(d => SearchIndexWriter.BuildEntries(dossierContributor, d, now))
                .Concat(chunkQuotes.SelectMany(q => SearchIndexWriter.BuildEntries(quoteContributor, q, now)))
                .ToList();

            // Données + index dans UNE transaction par lot
            await using var conn = await dataSource.OpenConnectionAsync(ct);
            await using var tx = await conn.BeginTransactionAsync(ct);
            await CopyDossiersAsync(conn, chunkDossiers, ct);
            await CopyQuotesAsync(conn, chunkQuotes, ct);
            await CopyEntriesAsync(conn, chunkEntries, ct);
            await tx.CommitAsync(ct);

            dossiers += chunkDossiers.Count;
            quotes += chunkQuotes.Count;
            entries += chunkEntries.Count;
            logger.LogInformation("[Seed] {Dossiers}/{Total} dossiers, {Quotes} devis, {Entries} lignes d'index ({Elapsed:F1}s)",
                dossiers, dossierCount, quotes, entries, sw.Elapsed.TotalSeconds);
        }

        await using (var analyze = dataSource.CreateCommand("""ANALYZE app."Dossiers"; ANALYZE app."Quotes"; ANALYZE search.entries;"""))
            await analyze.ExecuteNonQueryAsync(ct);

        return new SeedResult(TenantCount, dossiers, quotes, entries, Math.Round(sw.Elapsed.TotalSeconds, 1));
    }

    /// <summary>Répartition réaliste : t1 = gros client (~50 %), t2-t4 moyens, le reste petits.</summary>
    private static int PickTenant(Random rnd)
    {
        var x = rnd.NextDouble();
        if (x < 0.50) return 1;
        if (x < 0.75) return 2 + rnd.Next(0, 3);
        return 5 + rnd.Next(0, TenantCount - 4);
    }

    private static async Task CopyDossiersAsync(NpgsqlConnection conn, List<Dossier> rows, CancellationToken ct)
    {
        await using var w = await conn.BeginBinaryImportAsync("""
            COPY app."Dossiers" ("Id", "TenantId", "Reference", "CreatedAt", "MandataireNote",
                                 "Beneficiary_FirstName", "Beneficiary_LastName", "Beneficiary_Email", "Beneficiary_City")
            FROM STDIN (FORMAT BINARY)
            """, ct);
        foreach (var d in rows)
        {
            await w.StartRowAsync(ct);
            await w.WriteAsync(d.Id, NpgsqlDbType.Uuid, ct);
            await w.WriteAsync(d.TenantId, NpgsqlDbType.Text, ct);
            await w.WriteAsync(d.Reference, NpgsqlDbType.Text, ct);
            await w.WriteAsync(d.CreatedAt, NpgsqlDbType.TimestampTz, ct);
            await WriteNullableAsync(w, d.MandataireNote, ct);
            await WriteNullableAsync(w, d.Beneficiary.FirstName, ct);
            await WriteNullableAsync(w, d.Beneficiary.LastName, ct);
            await WriteNullableAsync(w, d.Beneficiary.Email, ct);
            await WriteNullableAsync(w, d.Beneficiary.City, ct);
        }
        await w.CompleteAsync(ct);
    }

    private static async Task CopyQuotesAsync(NpgsqlConnection conn, List<Quote> rows, CancellationToken ct)
    {
        await using var w = await conn.BeginBinaryImportAsync("""
            COPY app."Quotes" ("Id", "TenantId", "DossierId", "Number") FROM STDIN (FORMAT BINARY)
            """, ct);
        foreach (var q in rows)
        {
            await w.StartRowAsync(ct);
            await w.WriteAsync(q.Id, NpgsqlDbType.Uuid, ct);
            await w.WriteAsync(q.TenantId, NpgsqlDbType.Text, ct);
            await w.WriteAsync(q.DossierId, NpgsqlDbType.Uuid, ct);
            await w.WriteAsync(q.Number, NpgsqlDbType.Text, ct);
        }
        await w.CompleteAsync(ct);
    }

    private static async Task CopyEntriesAsync(NpgsqlConnection conn, List<SearchEntry> rows, CancellationToken ct)
    {
        await using var w = await conn.BeginBinaryImportAsync("""
            COPY search.entries (tenant_id, entity_type, entity_id, source, source_id, view_key, text, version, updated_at)
            FROM STDIN (FORMAT BINARY)
            """, ct);
        foreach (var e in rows)
        {
            await w.StartRowAsync(ct);
            await w.WriteAsync(e.TenantId, NpgsqlDbType.Text, ct);
            await w.WriteAsync(e.EntityType, NpgsqlDbType.Text, ct);
            await w.WriteAsync(e.EntityId, NpgsqlDbType.Uuid, ct);
            await w.WriteAsync(e.Source, NpgsqlDbType.Text, ct);
            await w.WriteAsync(e.SourceId, NpgsqlDbType.Uuid, ct);
            await w.WriteAsync(e.ViewKey, NpgsqlDbType.Text, ct);
            await w.WriteAsync(e.Text, NpgsqlDbType.Text, ct);
            await w.WriteAsync(e.Version, NpgsqlDbType.Integer, ct);
            await w.WriteAsync(e.UpdatedAt, NpgsqlDbType.TimestampTz, ct);
        }
        await w.CompleteAsync(ct);
    }

    private static Task WriteNullableAsync(NpgsqlBinaryImporter w, string? value, CancellationToken ct) =>
        value is null ? w.WriteNullAsync(ct) : w.WriteAsync(value, NpgsqlDbType.Text, ct);
}
