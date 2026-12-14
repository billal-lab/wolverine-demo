using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace WolverineDemo.Search;

public sealed record SearchMatch(Guid EntityId, double Score);

public static class SearchIndex
{
    /// <summary>
    /// Plafond de candidats : au-delà, la saisie est trop vague ("paris", "jean") et on ne classe
    /// que les N premiers candidats. L'écran peut inviter à préciser la recherche.
    /// </summary>
    public const int MaxCandidates = 5000;

    /// <summary>
    /// Le mot qui sert à préfiltrer : le plus discriminant. Le plus long, à égalité celui qui a le plus de chiffres.
    /// "CCT-202406-001-46229" donne "202406" (et pas "cct" ou "001", présents dans toutes les références du tenant).
    /// </summary>
    public static string DriverWord(string[] words) =>
        words.OrderByDescending(w => w.Length).ThenByDescending(w => w.Count(char.IsDigit)).First();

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
            new("t", tenantId), new("type", entityType), new("view", view), new("q", string.Join(' ', words)),
            new("driver", $"%{DriverWord(words)}%"), new("cap", MaxCandidates)
        };
        for (var i = 0; i < words.Length; i++)
            parameters.Add(new NpgsqlParameter($"w{i}", $"%{words[i]}%"));   // après normalisation : que [a-z0-9], rien à échapper

        var everyWord = string.Join(" AND ", words.Select((_, i) => $"bool_or(e.text LIKE @w{i})"));

        // 1. Candidats : les entités dont une ligne contient le mot le plus discriminant (index GIN trigramme), plafonnées.
        // 2. Sur TOUTES les lignes de ces candidats (index btree entity), chaque mot doit être trouvé, quelle que soit la source.
        var sql = $"""
            SELECT e.entity_id AS "EntityId", max(word_similarity(@q, e.text))::float8 AS "Score"
            FROM search.entries e
            WHERE e.tenant_id = @t AND e.entity_type = @type AND e.view_key = @view
              AND e.entity_id IN (
                  SELECT c.entity_id FROM search.entries c
                  WHERE c.tenant_id = @t AND c.entity_type = @type AND c.view_key = @view
                    AND c.text LIKE @driver
                  LIMIT @cap)
            GROUP BY e.entity_id
            HAVING {everyWord}
            """;

        return db.Database.SqlQueryRaw<SearchMatch>(sql, parameters.Cast<object>().ToArray());
    }
}
