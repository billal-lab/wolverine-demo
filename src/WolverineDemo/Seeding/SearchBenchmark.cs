using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using WolverineDemo.Search;

namespace WolverineDemo.Seeding;

/// <summary>
/// Mesure la recherche sur des termes réels tirés de la base, par familles typiques de saisie.
/// Chaque requête = la vraie requête de l'écran (index + jointure + tri + page de 20).
/// </summary>
public sealed class SearchBenchmark(AppDbContext db)
{
    public async Task<object> RunAsync(string tenantId, int samplesPerCase, CancellationToken ct)
    {
        // Échantillon de dossiers réels du tenant
        var sample = await db.Dossiers.AsNoTracking()
            .Where(d => d.TenantId == tenantId)
            .OrderBy(d => EF.Functions.Random())
            .Take(samplesPerCase)
            .Select(d => new { d.Reference, d.Beneficiary.FirstName, d.Beneficiary.LastName, d.Beneficiary.City, d.Beneficiary.Email })
            .ToListAsync(ct);

        // Devis + nom du bénéficiaire de LEUR dossier (pour le cas "2 modules")
        var quoteSample = await (
                from q in db.Quotes.AsNoTracking()
                join d in db.Dossiers on q.DossierId equals d.Id
                where q.TenantId == tenantId
                orderby EF.Functions.Random()
                select new { q.Number, d.Beneficiary.LastName })
            .Take(samplesPerCase)
            .ToListAsync(ct);
        var quoteNumbers = quoteSample.Select(q => q.Number).ToList();

        var cases = new Dictionary<string, List<string>>
        {
            ["Référence complète"] = sample.Select(s => s.Reference).ToList(),
            ["Fin de référence (5 chiffres)"] = sample.Select(s => s.Reference[^5..]).ToList(),
            ["Nom de famille"] = sample.Select(s => s.LastName!).ToList(),
            ["Prénom + nom"] = sample.Select(s => $"{s.FirstName} {s.LastName}").ToList(),
            ["Nom + ville"] = sample.Select(s => $"{s.LastName} {s.City}").ToList(),
            ["Début d'e-mail"] = sample.Select(s => s.Email!.Split('@')[0]).ToList(),
            ["Numéro de devis"] = quoteNumbers,
            ["Nom + numéro de devis (2 modules)"] = quoteSample.Select(q => $"{q.LastName} {q.Number}").ToList(),
            ["Ville seule (mot courant)"] = sample.Select(s => s.City!).ToList(),
            ["Prénom seul (mot courant)"] = sample.Select(s => s.FirstName!).ToList(),
        };

        // Chauffe (plans, caches)
        await SearchPageAsync(tenantId, sample[0].LastName!, ct);

        var results = new List<object>();
        foreach (var (name, terms) in cases)
        {
            var timings = new List<double>();
            var hits = new List<int>();
            foreach (var term in terms)
            {
                var sw = Stopwatch.StartNew();
                var count = await SearchPageAsync(tenantId, term, ct);
                timings.Add(sw.Elapsed.TotalMilliseconds);
                hits.Add(count);
            }

            timings.Sort();
            results.Add(new
            {
                cas = name,
                exemple = terms[0],
                p50_ms = Math.Round(Percentile(timings, 0.50), 1),
                p95_ms = Math.Round(Percentile(timings, 0.95), 1),
                max_ms = Math.Round(timings[^1], 1),
                resultats_page_moyenne = Math.Round(hits.Average(), 1)
            });
        }

        return new
        {
            tenant = tenantId,
            dossiersDuTenant = await db.Dossiers.CountAsync(d => d.TenantId == tenantId, ct),
            lignesIndexDuTenant = await db.SearchEntries.CountAsync(e => e.TenantId == tenantId, ct),
            requetesParCas = samplesPerCase,
            cas = results
        };
    }

    private async Task<int> SearchPageAsync(string tenantId, string q, CancellationToken ct)
    {
        var matches = SearchIndex.Match(db, tenantId, "dossier", SearchViews.Installateur, q);
        return await (
                from m in matches
                join d in db.Dossiers on m.EntityId equals d.Id
                where d.TenantId == tenantId
                orderby m.Score descending, d.CreatedAt descending
                select new { d.Id, d.Reference })
            .Take(20)
            .CountAsync(ct);   // Take(20) puis Count : on mesure bien la page, pas un comptage total
    }

    private static double Percentile(List<double> sorted, double p) =>
        sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Count) - 1, 0, sorted.Count - 1)];
}
