using Microsoft.EntityFrameworkCore;
using Wolverine.EntityFrameworkCore;

namespace WolverineDemo;

public class Dossier
{
    public Guid Id { get; set; }
    public string Reference { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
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
    public DbSet<Invoice> Invoices => Set<Invoice>();
    public DbSet<SentEmail> SentEmails => Set<SentEmail>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("app");

        // Les tables inbox/outbox de Wolverine font partie du modèle EF :
        // le même SaveChangesAsync écrit les entités ET les messages sortants.
        modelBuilder.MapWolverineEnvelopeStorage("wolverine");
    }
}
