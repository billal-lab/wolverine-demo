using Microsoft.EntityFrameworkCore;

namespace WolverineDemo.Search;

/// <summary>
/// Une ligne de l'index de recherche : "la source X (ex. le devis 42) rend l'entité Y (ex. le dossier 7)
/// trouvable par ce texte, pour cette vue".
/// Chaque module n'écrit que SES lignes (Source + SourceId) : aucune écriture croisée, aucun écrasement.
/// </summary>
public class SearchEntry
{
    public string TenantId { get; set; } = "";
    public string EntityType { get; set; } = "";   // ce qu'on cherche : "dossier", "lead", "sav"…
    public Guid EntityId { get; set; }
    public string Source { get; set; } = "";       // qui contribue : "dossier", "quotes"…
    public Guid SourceId { get; set; }             // l'entité qui contribue (le dossier lui-même, un devis…)
    public string ViewKey { get; set; } = "";      // "installateur", "mandataire"
    public string Text { get; set; } = "";         // normalisé
    public int Version { get; set; }               // version du contributeur qui a produit la ligne
    public DateTimeOffset UpdatedAt { get; set; }

    public static void Configure(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<SearchEntry>(e =>
        {
            e.ToTable("entries", "search");
            e.HasKey(x => new { x.Source, x.SourceId, x.EntityType, x.EntityId, x.ViewKey });
            e.Property(x => x.TenantId).HasColumnName("tenant_id");
            e.Property(x => x.EntityType).HasColumnName("entity_type");
            e.Property(x => x.EntityId).HasColumnName("entity_id");
            e.Property(x => x.Source).HasColumnName("source");
            e.Property(x => x.SourceId).HasColumnName("source_id");
            e.Property(x => x.ViewKey).HasColumnName("view_key");
            e.Property(x => x.Text).HasColumnName("text");
            e.Property(x => x.Version).HasColumnName("version");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            // L'index GIN trigramme est créé par SearchIndexSetup (opérateur gin_trgm_ops).
        });
    }
}
