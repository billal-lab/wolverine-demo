# Démo Wolverine : messaging + outbox/inbox transactionnelles

.NET 11 · Wolverine 7.1 · PostgreSQL · RabbitMQ · EF Core

Objectif : montrer que Wolverine fait **du messaging** (pas seulement médiateur) et qu'il est **atomique** :
les données métier et les messages publiés sont commités ensemble, ou pas du tout.

## Lancer

```bash
docker compose -p wolverine-demo up -d      # Postgres :55432, RabbitMQ :55672 (UI http://localhost:55673, guest/guest)
cd src/WolverineDemo
dotnet run                                  # http://localhost:5099
```

Les tables (schémas `app` et `wolverine`), l'exchange et les queues RabbitMQ sont créés au démarrage.

## Ce que fait l'appli

```
POST /dossiers ──► CreateDossierHandler (module Dossiers)
                     ├─ ajoute un Dossier (EF Core)
                     └─ publie DossierCreated  ──► exchange RabbitMQ "dossier-created" (fanout)
                                                     ├─► queue "billing" ──► DossierCreatedBillingHandler → Invoice
                                                     └─► queue "mailing" ──► DossierCreatedMailingHandler → SentEmail
```

`GET /state` montre ce qui est **réellement commité** en base, plus le contenu des tables Wolverine.

## Les 3 scénarios (voir `WolverineDemo.http`)

| # | Appel | Ce qui se passe | Résultat dans `/state` |
|---|---|---|---|
| 1 | `POST /dossiers?reference=DOS-001` | Cas nominal | Dossier + facture + email |
| 2 | `POST /dossiers?reference=DOS-002&fail=true` | Le handler **publie l'event puis plante** | **Rien** : ni dossier, ni event envoyé, ni facture, ni email |
| 3 | `POST /dossiers?reference=DOS-003-FAIL-BILLING` | Billing plante à chaque tentative | Dossier ✅, email ✅, **pas de facture**, message en **dead letter** |

Résultat obtenu :

```json
{
  "dossiers": ["DOS-001", "DOS-003-FAIL-BILLING"],
  "invoices": ["DOS-001"],
  "emails":   ["DOS-001", "DOS-003-FAIL-BILLING"],
  "wolverine": {
    "outgoing": 0,
    "incoming": 3,
    "deadLetters": ["WolverineDemo.DossierCreated : Billing indisponible pour DOS-003-FAIL-BILLING"]
  }
}
```

### Scénario 2 : pourquoi rien n'est parti

Dans un handler, `PublishAsync` **n'envoie pas** : il inscrit le message dans l'outbox de l'exécution en cours.
Le middleware transactionnel (`AutoApplyTransactions` + mode `Eager`) fait ensuite, **uniquement si le handler réussit** :

```
BEGIN
  INSERT app."Dossiers"                         ┐
  INSERT wolverine.wolverine_outgoing_envelopes ┘  même transaction
COMMIT
→ envoi à RabbitMQ, puis suppression de la ligne outgoing
```

Le handler a levé une exception, donc rollback : le dossier et le message disparaissent ensemble.
Si l'appli plante **entre** le COMMIT et l'envoi, la ligne reste dans `wolverine_outgoing_envelopes`
et l'agent de durabilité de Wolverine la renvoie au redémarrage.

> Note : la politique `OnException<InvalidOperationException>` s'applique aussi à `InvokeAsync` :
> le handler est retenté 4 fois (on le voit dans les logs). Chaque tentative est rollbackée.

### Scénario 3 : chaque module est isolé

- Billing et Mailing ont **chacun leur queue, leur transaction et leurs retries**. L'échec de Billing n'annule pas Mailing.
- Le dossier n'est pas annulé : il a été commité avant. C'est de la cohérence à terme. Pour défaire, il faudrait
  une compensation explicite (event ou saga).
- Après 1 essai + 3 retries (`RetryWithCooldown`), le message part dans `wolverine.wolverine_dead_letters`,
  d'où il peut être rejoué une fois le bug corrigé.

### Inbox : déduplication

Chaque message reçu est d'abord inséré dans `wolverine_incoming_envelopes` (clé = id du message + destination).
Si RabbitMQ relivre le même message, l'insert échoue : c'est un doublon, ignoré.
Ensuite, les effets du handler et le marquage « traité » sont commités **dans la même transaction**.

`MessageIdentity.IdAndDestination` est nécessaire ici : le même message (même id) arrive sur deux queues,
billing et mailing. Avec la clé par défaut (id seul), le second serait pris pour un doublon.

## Où regarder dans le code

| Fichier | Quoi |
|---|---|
| `Program.cs` | Toute la config : persistance Postgres, transactions EF, inbox/outbox durables, RabbitMQ, retries, dead letters |
| `Handlers.cs` | Les 3 handlers. Aucun `SaveChangesAsync`, aucun `Send` explicite |
| `Domain.cs` | `MapWolverineEnvelopeStorage` : les tables Wolverine font partie du modèle EF, donc un seul `SaveChanges` |

## Explorer en SQL

```sql
-- docker exec -it wolverine-demo-postgres-1 psql -U demo -d wolverine_demo
select * from app."Dossiers";
select id, status, message_type, received_at from wolverine.wolverine_incoming_envelopes;
select * from wolverine.wolverine_outgoing_envelopes;
select message_type, exception_message from wolverine.wolverine_dead_letters;
```

## Docs

- Outbox/inbox avec EF Core : https://wolverinefx.net/guide/durability/efcore/outbox-and-inbox
- Middleware transactionnel (Eager / Lightweight) : https://wolverinefx.net/guide/durability/efcore/transactional-middleware
- Idempotence : https://wolverinefx.net/guide/durability/idempotency
- Gestion d'erreurs : https://wolverinefx.net/guide/handlers/error-handling.html
- Historique (Jasper → Wolverine) : https://jeremydmiller.com/2023/06/18/wolverine-1-0-is-out/
