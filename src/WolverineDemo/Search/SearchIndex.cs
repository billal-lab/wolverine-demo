using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace WolverineDemo.Search;

public sealed record SearchMatch(Guid EntityId, double Score);

public static class SearchIndex
{
    /// <summary>
    /// Les entités (d'un type donné) dont l'index contient TOUS les mots de la requête, quelle que soit la source
    /// qui les apporte (dossier, devis…), dans la vue de l'utilisateur.
    /// Retourne un IQueryable composable : EF l'intègre en sous-requête => un seul aller-retour SQL.
    /// </summary>
    public static IQueryable<SearchMatch> Match(DbContext db, string tenantId, string entityType, string view, string query)
    {
        var words = SearchTextNormalizer.Words(query);
        if (words.Length == 0)
            return db.Database.SqlQueryRaw<SearchMatch>("""SELECT NULL::uuid AS "EntityId", 0::float8 AS "Score" WHERE false""");

        var parameters = new List<NpgsqlParameter>
        {
            new("t", tenantId), new("type", entityType), new("view", view), new("q", string.Join(' ', words))
        };
        for (var i = 0; i < words.Length; i++)
            parameters.Add(new NpgsqlParameter($"w{i}", $"%{words[i]}%"));   // après normalisation : que [a-z0-9], rien à échapper

        var anyWord = string.Join(" OR ", words.Select((_, i) => $"e.text LIKE @w{i}"));
        var everyWord = string.Join(" AND ", words.Select((_, i) => $"bool_or(e.text LIKE @w{i})"));

        var sql = $"""
            SELECT e.entity_id AS "EntityId", max(word_similarity(@q, e.text))::float8 AS "Score"
            FROM search.entries e
            WHERE e.tenant_id = @t AND e.entity_type = @type AND e.view_key = @view
              AND ({anyWord})
            GROUP BY e.entity_id
            HAVING {everyWord}
            """;

        return db.Database.SqlQueryRaw<SearchMatch>(sql, parameters.Cast<object>().ToArray());
    }
}
