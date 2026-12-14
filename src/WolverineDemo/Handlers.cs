using Wolverine;
using Wolverine.Attributes;

namespace WolverineDemo;

// ---------- Messages ----------

/// <summary>Commande : créer un dossier. FailAfterPublish simule un bug APRÈS la publication de l'event.</summary>
public record CreateDossier(string Reference, bool FailAfterPublish = false);

/// <summary>Event d'intégration, envoyé via RabbitMQ à deux modules (Billing et Mailing).</summary>
public record DossierCreated(Guid DossierId, string Reference);

// ---------- Module Dossiers ----------

public static class CreateDossierHandler
{
    // Le handler dépend d'AppDbContext => AutoApplyTransactions enveloppe l'exécution dans une transaction.
    // On n'appelle NI SaveChangesAsync NI quoi que ce soit pour "envoyer" : le middleware s'en charge après succès.
    public static async Task<Guid> Handle(CreateDossier cmd, AppDbContext db, IMessageContext bus, ILogger logger)
    {
        var dossier = new Dossier { Id = Guid.CreateVersion7(), Reference = cmd.Reference, CreatedAt = DateTimeOffset.UtcNow };
        db.Dossiers.Add(dossier);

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
