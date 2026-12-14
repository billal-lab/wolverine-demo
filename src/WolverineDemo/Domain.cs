using Microsoft.EntityFrameworkCore;
using Wolverine.EntityFrameworkCore;
using WolverineDemo.Search;

namespace WolverineDemo;

public class Dossier
{
    public Guid Id { get; set; }
    public string TenantId { get; set; } = "t1";
    public string Reference { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }

    // Type complexe (pas une table à part) : toute modification du bénéficiaire
    // marque le dossier comme modifié, donc l'index de recherche est recalculé.
    public Beneficiary Beneficiary { get; set; } = new();

    /// <summary>Champ visible uniquement côté mandataire : il ne doit pas être cherchable côté installateur.</summary>
    public string? MandataireNote { get; set; }
}

public class Beneficiary
{
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Email { get; set; }
    public string? City { get; set; }
}

/// <summary>Module "Quotes" : un devis rattaché à un dossier. Son numéro doit rendre le dossier trouvable.</summary>
public class Quote
{
    public Guid Id { get; set; }
    public string TenantId { get; set; } = "t1";
    public Guid DossierId { get; set; }
    public string Number { get; set; } = "";
}

public class Invoice
{
    public Guid Id { get; set; }
    public Guid DossierId { get; set; }
    public decimal Amount { get; set; }
}

public class SentEmail
{
    public Guid Id { get; set; }
    public Guid DossierId { get; set; }
    public string Subject { get; set; } = "";
}

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<Dossier> Dossiers => Set<Dossier>();
    public DbSet<Quote> Quotes => Set<Quote>();
    public DbSet<Invoice> Invoices => Set<Invoice>();
    public DbSet<SentEmail> SentEmails => Set<SentEmail>();
    public DbSet<SearchEntry> SearchEntries => Set<SearchEntry>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("app");

        modelBuilder.Entity<Dossier>().ComplexProperty(d => d.Beneficiary);

        // Index de recherche (schéma "search") : dans chaque module, le DbContext mappe aussi cette table.
        SearchEntry.Configure(modelBuilder);

        // Les tables inbox/outbox de Wolverine font partie du modèle EF :
        // le même SaveChangesAsync écrit les entités ET les messages sortants.
        modelBuilder.MapWolverineEnvelopeStorage("wolverine");
    }
}
