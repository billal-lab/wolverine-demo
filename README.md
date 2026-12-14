# Démo Wolverine : messaging, outbox/inbox transactionnelles et recherche full-text

.NET 11 · Wolverine 7.1 · PostgreSQL · RabbitMQ · EF Core

Objectifs :
1. Montrer que Wolverine fait **du messaging** (pas seulement médiateur) et qu'il est **atomique** :
   les données métier et les messages publiés sont commités ensemble, ou pas du tout.
2. Montrer une **recherche full-text robuste** sur Postgres : beaucoup de champs, plusieurs modules,
   une vue par profil, et un index jamais désynchronisé ([section Recherche](#recherche-full-text--index-alimenté-dans-la-même-transaction)).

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

## Recherche full-text : index alimenté dans la même transaction

Problème : un dossier doit être trouvable par **beaucoup de champs** (référence, bénéficiaire, e-mail, ville…),
dont certains viennent **d'autres modules** (numéros de devis…), et certains ne sont visibles **que dans une vue**
(installateur / mandataire). Et l'index ne doit **jamais** être désynchronisé.

### Le principe

Une table `search.entries`, indexée en GIN trigramme (`pg_trgm`) :

| source | view_key | text |
|---|---|---|
| dossier | installateur | `cct 202612 581 00006 jean dupont jean dupont mail fr lyon` |
| dossier | mandataire | `cct 202612 581 00006 jean dupont jean dupont mail fr lyon lot alpha` |
| quotes | installateur | `dev 2026 0042` |
| quotes | mandataire | `dev 2026 0042` |

- **Chaque module déclare ce qui est cherchable** (`SearchContributors.cs`). C'est le seul code métier à écrire.
- **Un intercepteur EF** (`Search/SearchIndexInterceptor.cs`) recalcule les lignes des entités modifiées
  **dans le même `SaveChanges`**. Personne n'a d'appel à faire (ni à oublier), et l'index suit les commits et les rollbacks.
- **Chaque module n'écrit que ses lignes** (clé = source + source_id + entité + vue) : pas d'écrasement entre modules.
- **Une seule normalisation** (`Search/SearchTextNormalizer.cs`), utilisée à l'écriture **et** pour les mots de la requête.
- **La requête** (`Search/SearchIndex.cs`) renvoie un `IQueryable` composable. La recherche, la jointure avec les dossiers,
  les filtres, le tri par pertinence et la pagination tiennent en **une seule requête SQL** : préfiltre sur le mot le plus
  discriminant, puis `GROUP BY … HAVING` (chaque mot doit être trouvé, quelle que soit la source).
  Voir [la section Volume](#volume--300-000-dossiers) pour le pourquoi.

### Scénarios (vérifiés)

| Action | Recherche | Résultat |
|---|---|---|
| Dossier Jean Dupont, Lyon | `dupont` | ✅ trouvé |
| + devis `DEV-2026-0042` (module Quotes) | `Dupont DEV-2026-0042` | ✅ trouvé : les mots viennent de **deux modules** |
| Dossier José Muñoz, Saint-Étienne | `munoz etienne` | ✅ trouvé (accents, tirets) |
| Note mandataire « lot alpha » | `alpha` en vue installateur | ❌ rien : la note n'est pas visible pour lui |
| | `alpha` en vue mandataire | ✅ trouvé |
| Bénéficiaire renommé en Martin | `dupont` / `martin 0042` | ❌ rien / ✅ trouvé, **immédiatement** |
| Devis supprimé | `0042` | ❌ rien, ses lignes sont supprimées |
| Création qui plante (`fail=true`) | `fantome` | ❌ rien : rollback de la donnée **et** de l'index |

### Robustesse

| Cas de panne | Réponse |
|---|---|
| Désynchronisation | Impossible : même transaction que la donnée |
| Mise à jour oubliée dans un nouveau flux | L'intercepteur s'applique à tout `SaveChanges` |
| Écrasement entre modules | Chaque module ne touche que ses lignes (`source`, `source_id`) |
| Ajout d'un champ cherchable | `Version` du contributeur + `POST /search/rebuild?onlyStale=true` (`GET /search/health` montre les lignes à reconstruire) |
| Accents et ponctuation différents entre écriture et lecture | Une seule fonction de normalisation |

Limites connues :
- `ExecuteUpdate`, `ExecuteDelete` et le SQL brut **contournent l'intercepteur**. Il faut une règle d'équipe et un test
  d'architecture, ou un job de réconciliation.
- Le bénéficiaire est un **type complexe** EF (`ComplexProperty`). Avec une entité *owned* ou une table séparée, une modification
  ne marquerait pas forcément le dossier comme modifié : il faudrait alors un contributeur sur cette entité.
- Mots de moins de 3 caractères : l'index trigramme ne s'applique pas.

### Volume : 300 000 dossiers

```bash
curl -X POST "http://localhost:5099/seed?dossiers=300000"     # ~45 s
curl "http://localhost:5099/search/benchmark?tenant=t1"       # gros tenant (~150 000 dossiers)
```

Le seed (`Seeding/DemoDataSeeder.cs`) génère des données réalistes avec Bogus :
- noms français et ~20 % espagnols, e-mails, villes, références `CCT-aaaamm-ttt-nnnnn` ;
- 0 à 3 devis par dossier, et une note mandataire sur 30 % des dossiers ;
- 20 tenants, dont un gros client (t1 ≈ 50 %), 3 moyens et 16 petits.

L'insertion se fait par `COPY` binaire. COPY contourne EF, donc l'intercepteur : les lignes d'index sont calculées avec **les mêmes
contributeurs et la même normalisation** que l'application, et insérées **dans la même transaction** que les données.
C'est le modèle à suivre pour tout import en masse.

Résultat : 300 000 dossiers, 449 463 devis, **1 498 926 lignes d'index** en ~43 s.

### Performance mesurée (tenant t1 : 149 716 dossiers, 747 256 lignes d'index, 60 requêtes par cas)

Chaque requête est la vraie requête de l'écran : index, jointure, tri par pertinence et page de 20.

| Saisie | Exemple | p50 | p95 |
|---|---|---|---|
| Référence complète | `CCT-202503-001-99206` | 83 ms | 108 ms |
| Fin de référence | `99206` | 9 ms | 11 ms |
| Nom de famille | `Razo` | 22 ms | 40 ms |
| Prénom + nom | `Roberto Razo` | 9 ms | 23 ms |
| Nom + ville | `Razo Ponferrada` | 22 ms | 29 ms |
| Début d'e-mail | `Roberto.Razo` | 5 ms | 22 ms |
| Numéro de devis | `DEV-2026-306327` | 11 ms | 16 ms |
| Nom + numéro de devis (2 modules) | `Faure DEV-2026-306327` | 9 ms | 25 ms |
| Ville seule (mot courant) | `Ponferrada` | 28 ms | 33 ms |
| Prénom seul (mot courant) | `Roberto` | 8 ms | 27 ms |

Petit tenant (4 679 dossiers) : tout est sous **25 ms** au p95.
Reconstruction complète de l'index (750 000 entités, 1,5 M lignes, via EF par lots de 2 000) : **~2 min 50 s**.

#### Ce que le volume a révélé, et le correctif

La première version préfiltrait avec un **OR** sur tous les mots. `CCT-202406-001-46229` est découpé en `cct 202406 001 46229`,
et `cct` et `001` sont présents dans **toutes** les références du tenant : Postgres regroupait ~750 000 lignes,
soit **2,4 s** pour une référence et **1,5 s** pour un numéro de devis (`dev` est dans toutes les lignes de devis).

Le correctif (`Search/SearchIndex.cs`) :
1. **Préfiltrer avec le mot le plus discriminant** (le plus long, à égalité celui qui a le plus de chiffres), via l'index GIN trigramme.
2. **Plafonner les candidats** (`MaxCandidates = 5000`) pour les saisies trop vagues.
3. Sur les seules lignes de ces candidats (index btree `entity_type, entity_id, view_key`), **vérifier que chaque mot est trouvé**,
   quelle que soit la source.

Résultat : référence complète de 2 400 à **83 ms**, numéro de devis de 1 500 à **9 ms**.

Pistes si nécessaire : pour une référence complète, préfiltrer sur la phrase entière (encore plus sélective) ;
et côté écran, inviter à préciser la recherche quand le plafond de candidats est atteint.

### Endpoints

| | |
|---|---|
| `POST /dossiers?reference=…&firstName=…&lastName=…&email=…&city=…&mandataireNote=…` | crée un dossier |
| `PUT /dossiers/{id}/beneficiary?…` | renomme le bénéficiaire |
| `POST /dossiers/{id}/quotes?number=…` / `DELETE /quotes/{id}` | ajoute / supprime un devis |
| `GET /search/dossiers?q=…&view=installateur\|mandataire` | recherche (renvoie aussi le SQL généré) |
| `GET /search/entries/{dossierId}` | les lignes d'index d'un dossier |
| `GET /search/health` · `POST /search/rebuild?onlyStale=true` | état et reconstruction de l'index |
| `POST /seed?dossiers=300000&seed=42` | génère le volume (COPY + index) |
| `GET /search/benchmark?tenant=t1&samples=30` | mesure p50 / p95 par type de saisie |

## Docs

- Outbox/inbox avec EF Core : https://wolverinefx.net/guide/durability/efcore/outbox-and-inbox
- Middleware transactionnel (Eager / Lightweight) : https://wolverinefx.net/guide/durability/efcore/transactional-middleware
- Idempotence : https://wolverinefx.net/guide/durability/idempotency
- Gestion d'erreurs : https://wolverinefx.net/guide/handlers/error-handling.html
- Historique (Jasper → Wolverine) : https://jeremydmiller.com/2023/06/18/wolverine-1-0-is-out/
