using Wolverine;
using Wolverine.Attributes;

namespace WolverineDemo;

// ---------- Messages ----------

/// <summary>Commande : créer un dossier. FailAfterPublish simule un bug APRÈS la publication de l'event.</summary>
public record CreateDossier(
    string Reference,
    bool FailAfterPublish = false,
    string? FirstName = null,
    string? LastName = null,
    string? Email = null,
    string? City = null,
    string? MandataireNote = null,
    string TenantId = "t1");

public record UpdateBeneficiary(Guid DossierId, string? FirstName, string? LastName, string? Email, string? City);
public record AddQuote(Guid DossierId, string Number);
public record DeleteQuote(Guid QuoteId);

/// <summary>Event d'intégration, envoyé via RabbitMQ à deux modules (Billing et Mailing).</summary>
public record DossierCreated(Guid DossierId, string Reference);

// ---------- Module Dossiers ----------

public static class CreateDossierHandler
{
    // Le handler dépend d'AppDbContext => AutoApplyTransactions enveloppe l'exécution dans une transaction.
    // On n'appelle NI SaveChangesAsync NI quoi que ce soit pour "envoyer" : le middleware s'en charge après succès.
    public static async Task<Guid> Handle(CreateDossier cmd, AppDbContext db, IMessageContext bus, ILogger logger)
    {
        var dossier = new Dossier
        {
            Id = Guid.CreateVersion7(),
            TenantId = cmd.TenantId,
            Reference = cmd.Reference,
            CreatedAt = DateTimeOffset.UtcNow,
            Beneficiary = new Beneficiary { FirstName = cmd.FirstName, LastName = cmd.LastName, Email = cmd.Email, City = cmd.City },
            MandataireNote = cmd.MandataireNote
        };
        db.Dossiers.Add(dossier);
        // Rien à faire pour la recherche : l'intercepteur indexe le dossier dans ce même SaveChanges.

        // "Publié"... mais en réalité seulement inscrit dans l'outbox (en mémoire pour l'instant).
        await bus.PublishAsync(new DossierCreated(dossier.Id, dossier.Reference));
        logger.LogInformation("[Dossiers] Dossier {Reference} ajouté + DossierCreated publié (dans l'outbox)", cmd.Reference);

        if (cmd.FailAfterPublish)
        {
            // Erreur APRÈS le publish : rollback => ni dossier en base, ni message envoyé.
            throw new InvalidOperationException($"Bug simulé après publication pour {cmd.Reference}");
        }

        return dossier.Id;
    }
}

public static class UpdateBeneficiaryHandler
{
    public static async Task Handle(UpdateBeneficiary cmd, AppDbContext db, CancellationToken ct)
    {
        var dossier = await db.Dossiers.FindAsync([cmd.DossierId], ct)
            ?? throw new KeyNotFoundException($"Dossier {cmd.DossierId} introuvable");

        dossier.Beneficiary = new Beneficiary { FirstName = cmd.FirstName, LastName = cmd.LastName, Email = cmd.Email, City = cmd.City };
        // Pas d'appel "RefreshSearchText()" à oublier : l'intercepteur recalcule l'index au SaveChanges.
    }
}

// ---------- Module Quotes ----------

// Convention Wolverine : le nom de la classe doit finir par "Handler" (ou "Consumer") pour être découvert.
public static class AddQuoteHandler
{
    public static async Task<Guid> Handle(AddQuote cmd, AppDbContext db, CancellationToken ct)
    {
        var dossier = await db.Dossiers.FindAsync([cmd.DossierId], ct)
            ?? throw new KeyNotFoundException($"Dossier {cmd.DossierId} introuvable");

        var quote = new Quote { Id = Guid.CreateVersion7(), TenantId = dossier.TenantId, DossierId = dossier.Id, Number = cmd.Number };
        db.Quotes.Add(quote);
        return quote.Id;
    }
}

public static class DeleteQuoteHandler
{
    public static async Task Handle(DeleteQuote cmd, AppDbContext db, CancellationToken ct)
    {
        var quote = await db.Quotes.FindAsync([cmd.QuoteId], ct)
            ?? throw new KeyNotFoundException($"Devis {cmd.QuoteId} introuvable");
        db.Quotes.Remove(quote);   // l'intercepteur supprime aussi ses lignes d'index
    }
}

// ---------- Module Billing ----------

// StickyHandler : ce handler ne traite que les messages reçus sur la queue "billing".
[StickyHandler("billing")]
public static class DossierCreatedBillingHandler
{
    public static void Handle(DossierCreated evt, AppDbContext db, Envelope envelope, ILogger logger)
    {
        logger.LogInformation("[Billing] Tentative {Attempt} pour {Reference}", envelope.Attempts, evt.Reference);

        // Une référence contenant "FAIL-BILLING" fait planter Billing à chaque tentative
        // => retries, puis dead letter. Le dossier, lui, reste commité, et Mailing n'est pas impacté.
        if (evt.Reference.Contains("FAIL-BILLING", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Billing indisponible pour {evt.Reference}");
        }

        db.Invoices.Add(new Invoice { Id = Guid.CreateVersion7(), DossierId = evt.DossierId, Amount = 1234.56m });
    }
}

// ---------- Module Mailing ----------

[StickyHandler("mailing")]
public static class DossierCreatedMailingHandler
{
    public static void Handle(DossierCreated evt, AppDbContext db, ILogger logger)
    {
        logger.LogInformation("[Mailing] Email pour {Reference}", evt.Reference);
        db.SentEmails.Add(new SentEmail { Id = Guid.CreateVersion7(), DossierId = evt.DossierId, Subject = $"Dossier {evt.Reference} créé" });
    }
}
