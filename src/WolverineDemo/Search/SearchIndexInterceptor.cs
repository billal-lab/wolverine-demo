using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace WolverineDemo.Search;

/// <summary>
/// À chaque SaveChanges, met à jour l'index de recherche des entités ajoutées / modifiées / supprimées
/// qui ont un contributeur. Les lignes d'index partent dans le MÊME SaveChanges, donc la MÊME transaction :
/// si la sauvegarde échoue, l'index n'est pas modifié non plus. Personne n'a rien à appeler à la main.
/// </summary>
public sealed class SearchIndexInterceptor(SearchContributorRegistry registry) : SaveChangesInterceptor
{
    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        if (eventData.Context is not null)
            SearchIndexWriter.SyncTrackedChangesAsync(eventData.Context, registry, CancellationToken.None).GetAwaiter().GetResult();
        return result;
    }

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (eventData.Context is not null)
            await SearchIndexWriter.SyncTrackedChangesAsync(eventData.Context, registry, cancellationToken);
        return result;
    }
}

public static class SearchIndexWriter
{
    public static async Task SyncTrackedChangesAsync(DbContext db, SearchContributorRegistry registry, CancellationToken ct)
    {
        db.ChangeTracker.DetectChanges();

        var changed = db.ChangeTracker.Entries()
            .Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            .Select(e => (Entry: e, Contributor: registry.For(e.Metadata.ClrType)))
            .Where(x => x.Contributor is not null)
            .ToList();

        foreach (var group in changed.GroupBy(x => x.Contributor!))
        {
            await ApplyManyAsync(db, group.Key,
                group.Select(x => (x.Entry.Entity, Deleted: x.Entry.State == EntityState.Deleted)).ToList(), ct);
        }
    }

    /// <summary>
    /// Remplace les lignes d'index produites par des entités sources par ce qu'elles produisent maintenant.
    /// Recalcul complet depuis l'état courant => idempotent, rejouable, indépendant de l'ordre.
    /// Une seule requête pour charger les lignes existantes de tout le lot.
    /// </summary>
    public static async Task ApplyManyAsync(
        DbContext db, ISearchContributor contributor, IReadOnlyList<(object Entity, bool Deleted)> items, CancellationToken ct)
    {
        if (items.Count == 0) return;

        var entries = db.Set<SearchEntry>();
        var sourceIds = items.Select(i => contributor.IdOf(i.Entity)).Distinct().ToList();

        var existingBySource = (await entries
                .Where(s => s.Source == contributor.Source && sourceIds.Contains(s.SourceId))
                .ToListAsync(ct))
            .ToLookup(s => s.SourceId);

        var now = DateTimeOffset.UtcNow;
        foreach (var (entity, deleted) in items)
        {
            var sourceId = contributor.IdOf(entity);
            var wanted = deleted ? [] : BuildEntries(contributor, entity, now).ToList();

            // Diff par clé : on met à jour ce qui existe, on supprime ce qui n'est plus produit, on ajoute le reste.
            foreach (var row in existingBySource[sourceId])
            {
                var match = wanted.FirstOrDefault(w => w.EntityType == row.EntityType && w.EntityId == row.EntityId && w.ViewKey == row.ViewKey);
                if (match is null)
                {
                    entries.Remove(row);
                    continue;
                }

                row.TenantId = match.TenantId;
                row.Text = match.Text;
                row.Version = match.Version;
                row.UpdatedAt = match.UpdatedAt;
                wanted.Remove(match);
            }

            entries.AddRange(wanted);
        }
    }

    /// <summary>Les lignes d'index que produit une entité. Utilisé par l'intercepteur, la reconstruction ET le seed en masse.</summary>
    public static IEnumerable<SearchEntry> BuildEntries(ISearchContributor contributor, object entity, DateTimeOffset now) =>
        contributor.Contribute(entity)
            .Select(c => new SearchEntry
            {
                TenantId = contributor.TenantOf(entity),
                EntityType = c.EntityType,
                EntityId = c.EntityId,
                Source = contributor.Source,
                SourceId = contributor.IdOf(entity),
                ViewKey = c.ViewKey,
                Text = SearchTextNormalizer.Normalize(c.Values),
                Version = contributor.Version,
                UpdatedAt = now
            })
            .Where(e => e.Text.Length > 0);
}
