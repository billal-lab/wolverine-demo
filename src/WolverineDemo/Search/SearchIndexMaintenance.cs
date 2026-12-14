using Microsoft.EntityFrameworkCore;

namespace WolverineDemo.Search;

/// <summary>
/// Crée les extensions et l'index trigramme au démarrage (après la création des tables).
/// </summary>
public sealed class SearchIndexSetup(IServiceScopeFactory scopes, ILogger<SearchIndexSetup> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        await db.Database.ExecuteSqlRawAsync("""
            CREATE EXTENSION IF NOT EXISTS pg_trgm;
            CREATE EXTENSION IF NOT EXISTS btree_gin;
            CREATE INDEX IF NOT EXISTS ix_search_entries_text
                ON search.entries USING gin (tenant_id, entity_type, view_key, text gin_trgm_ops);
            """, ct);

        logger.LogInformation("[Search] Extensions pg_trgm/btree_gin et index GIN trigramme prêts");
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}

/// <summary>
/// Reconstruction de l'index : complète, ou seulement des sources dont la version a changé.
/// Remplace les outils de backfill ponctuels.
/// </summary>
public sealed class SearchIndexRebuilder(AppDbContext db, SearchContributorRegistry registry, ILogger<SearchIndexRebuilder> logger)
{
    private const int BatchSize = 500;

    /// <summary>Par source : nombre de lignes produites par une ancienne version du contributeur.</summary>
    public async Task<Dictionary<string, object>> HealthAsync(CancellationToken ct)
    {
        var result = new Dictionary<string, object>();
        foreach (var c in registry.All)
        {
            result[c.Source] = new
            {
                currentVersion = c.Version,
                rows = await db.SearchEntries.CountAsync(e => e.Source == c.Source, ct),
                staleRows = await db.SearchEntries.CountAsync(e => e.Source == c.Source && e.Version < c.Version, ct)
            };
        }
        return result;
    }

    public async Task<Dictionary<string, int>> RebuildAsync(bool onlyStale, CancellationToken ct)
    {
        var rebuilt = new Dictionary<string, int>();

        foreach (var contributor in registry.All)
        {
            if (onlyStale && !await db.SearchEntries.AnyAsync(e => e.Source == contributor.Source && e.Version < contributor.Version, ct))
                continue;

            var count = 0;
            for (var page = 0; ; page++)
            {
                var batch = await contributor.All(db).AsNoTracking().Skip(page * BatchSize).Take(BatchSize).ToListAsync(ct);
                if (batch.Count == 0) break;

                foreach (var entity in batch)
                    await SearchIndexWriter.ApplyAsync(db, contributor, entity, deleted: false, ct);

                await db.SaveChangesAsync(ct);   // un lot = une transaction
                db.ChangeTracker.Clear();
                count += batch.Count;
            }

            rebuilt[contributor.Source] = count;
            logger.LogInformation("[Search] Source {Source} reconstruite : {Count} entités", contributor.Source, count);
        }

        return rebuilt;
    }
}
