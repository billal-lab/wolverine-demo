using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;

namespace WolverineDemo.Search;

public static class SearchViews
{
    public const string Installateur = "installateur";
    public const string Mandataire = "mandataire";
    public static readonly string[] All = [Installateur, Mandataire];
}

/// <summary>Ce qu'une entité source apporte à l'index : "rends l'entité (type, id) trouvable par ces valeurs, dans cette vue".</summary>
public sealed record SearchContribution(string EntityType, Guid EntityId, string ViewKey, IEnumerable<string?> Values);

/// <summary>
/// Déclaration, PAR MODULE, de ce qui est cherchable.
/// C'est le seul code "métier" de la recherche : le reste (écriture, requête, reconstruction) est générique.
/// </summary>
public abstract class SearchContributor<T> : ISearchContributor where T : class
{
    /// <summary>Nom de la source, unique (ex. "quotes").</summary>
    public abstract string Source { get; }

    /// <summary>À incrémenter quand on change les champs indexés : les lignes plus anciennes sont reconstruites.</summary>
    public abstract int Version { get; }

    /// <summary>L'identifiant de l'entité source (traduisible en SQL : sert aussi à paginer la reconstruction).</summary>
    protected abstract Expression<Func<T, Guid>> Id { get; }
    protected abstract string TenantOf(T entity);
    protected abstract IEnumerable<SearchContribution> Contribute(T entity);

    // --- plomberie non typée, utilisée par l'intercepteur, la reconstruction et le seed ---
    private Func<T, Guid>? _compiledId;
    public Type EntityClrType => typeof(T);
    Guid ISearchContributor.IdOf(object entity) => (_compiledId ??= Id.Compile())((T)entity);
    string ISearchContributor.TenantOf(object entity) => TenantOf((T)entity);
    IEnumerable<SearchContribution> ISearchContributor.Contribute(object entity) => Contribute((T)entity);

    async Task<IReadOnlyList<object>> ISearchContributor.PageAsync(DbContext db, int skip, int take, CancellationToken ct) =>
        await db.Set<T>().AsNoTracking().OrderBy(Id).Skip(skip).Take(take).ToListAsync(ct);
}

public interface ISearchContributor
{
    string Source { get; }
    int Version { get; }
    Type EntityClrType { get; }
    Guid IdOf(object entity);
    string TenantOf(object entity);
    IEnumerable<SearchContribution> Contribute(object entity);

    /// <summary>Une page d'entités sources, triée par id (pagination stable).</summary>
    Task<IReadOnlyList<object>> PageAsync(DbContext db, int skip, int take, CancellationToken ct);
}

public sealed class SearchContributorRegistry(IEnumerable<ISearchContributor> contributors)
{
    private readonly Dictionary<Type, ISearchContributor> _byType = contributors.ToDictionary(c => c.EntityClrType);

    public IReadOnlyCollection<ISearchContributor> All => _byType.Values;

    public ISearchContributor? For(Type entityType) => _byType.GetValueOrDefault(entityType);
}
