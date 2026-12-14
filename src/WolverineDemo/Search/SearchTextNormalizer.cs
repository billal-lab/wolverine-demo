using System.Globalization;
using System.Text;

namespace WolverineDemo.Search;

/// <summary>
/// LA normalisation unique, utilisée à l'écriture (index) ET à la lecture (mots de la requête).
/// Une seule implémentation => impossible que les deux côtés divergent.
/// </summary>
public static class SearchTextNormalizer
{
    public static string Normalize(IEnumerable<string?> values) =>
        string.Join(' ', values.Select(Normalize).Where(v => v.Length > 0).Distinct());

    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";

        var lower = value.Trim().ToLowerInvariant()
            .Replace("œ", "oe").Replace("æ", "ae").Replace("ß", "ss");

        var sb = new StringBuilder(lower.Length);
        foreach (var ch in lower.Normalize(NormalizationForm.FormD))
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (category == UnicodeCategory.NonSpacingMark) continue;            // é -> e, ñ -> n
            sb.Append(char.IsLetterOrDigit(ch) ? ch : ' ');                       // - _ . @ ' / -> espace
        }

        return string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>Découpe une saisie utilisateur en mots normalisés (≥ 2 caractères).</summary>
    public static string[] Words(string query) =>
        Normalize(query).Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.Length >= 2)
            .Distinct()
            .ToArray();
}
