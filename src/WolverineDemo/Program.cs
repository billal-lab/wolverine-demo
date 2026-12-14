using JasperFx;
using JasperFx.Resources;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Wolverine;
using Wolverine.EntityFrameworkCore;
using Wolverine.ErrorHandling;
using Wolverine.Persistence;
using Wolverine.Postgresql;
using Wolverine.RabbitMQ;
using WolverineDemo;
using WolverineDemo.Search;
using WolverineDemo.Seeding;

var builder = WebApplication.CreateBuilder(args);

var postgres = builder.Configuration.GetConnectionString("postgres")!;
var rabbit = builder.Configuration.GetConnectionString("rabbitmq")!;

// Recherche : contributeurs (un par module), registre, intercepteur EF, setup de l'index, reconstruction
builder.Services.AddSingleton<ISearchContributor, DossierSearchContributor>();
builder.Services.AddSingleton<ISearchContributor, QuoteSearchContributor>();
builder.Services.AddSingleton<SearchContributorRegistry>();
builder.Services.AddSingleton<SearchIndexInterceptor>();
builder.Services.AddScoped<SearchIndexRebuilder>();
builder.Services.AddScoped<DemoDataSeeder>();
builder.Services.AddScoped<SearchBenchmark>();

builder.Services.AddDbContextWithWolverineIntegration<AppDbContext>((sp, o) => o
    .UseNpgsql(postgres)
    .AddInterceptors(sp.GetRequiredService<SearchIndexInterceptor>()));

builder.Host.UseWolverine(opts =>
{
    // 1. Stockage durable des messages (inbox / outbox / dead letters) dans Postgres
    opts.PersistMessagesWithPostgresql(postgres, "wolverine");

    // 2. Transactions EF Core automatiques sur tout handler qui dépend d'un DbContext.
    //    Eager = une vraie transaction est ouverte AVANT le handler.
    opts.UseEntityFrameworkCoreTransactions(TransactionMiddlewareMode.Eager);
    opts.Policies.AutoApplyTransactions();

    // Crée les tables métier (schéma "app") au démarrage — pratique pour une démo.
    opts.UseEntityFrameworkCoreWolverineManagedMigrations();

    // 3. Inbox + outbox durables partout
    opts.Policies.UseDurableInboxOnAllListeners();
    opts.Policies.UseDurableOutboxOnAllSendingEndpoints();
    opts.Policies.UseDurableLocalQueues();

    // Le même message arrive sur deux queues (billing + mailing) avec le même id :
    // la déduplication de l'inbox doit se faire sur (id, destination), sinon le 2e serait vu comme doublon.
    opts.Durability.MessageIdentity = MessageIdentity.IdAndDestination;

    // 4. Messaging via RabbitMQ : un exchange fanout -> deux queues, une par module
    // Dead letters stockés dans Postgres (table wolverine_dead_letters) plutôt que dans une queue RabbitMQ :
    // visibles en SQL et rejouables.
    opts.UseRabbitMq(new Uri(rabbit))
        .AutoProvision()
        .CustomizeDeadLetterQueueing(new DeadLetterQueue("wolverine-dead-letter-queue", DeadLetterQueueMode.WolverineStorage));

    opts.PublishMessage<DossierCreated>().ToRabbitExchange("dossier-created", exchange =>
    {
        exchange.ExchangeType = ExchangeType.Fanout;
        exchange.BindQueue("billing");
        exchange.BindQueue("mailing");
    });

    opts.ListenToRabbitQueue("billing");
    opts.ListenToRabbitQueue("mailing");

    // 5. Politique d'erreur : 3 retries rapprochés, puis dead letter (table wolverine.wolverine_dead_letters)
    opts.OnException<InvalidOperationException>()
        .RetryWithCooldown(TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1))
        .Then.MoveToErrorQueue();
});

builder.Services.AddResourceSetupOnStartup();
builder.Services.AddHostedService<SearchIndexSetup>();   // après la création des tables

var app = builder.Build();

// Crée un dossier. ?fail=true => le handler plante APRÈS avoir publié l'event.
app.MapPost("/dossiers", async (
    string reference, bool? fail,
    string? firstName, string? lastName, string? email, string? city, string? mandataireNote,
    IMessageBus bus) =>
{
    try
    {
        var id = await bus.InvokeAsync<Guid>(new CreateDossier(
            reference, fail ?? false, firstName, lastName, email, city, mandataireNote));
        return Results.Ok(new { id, reference });
    }
    catch (Exception ex)
    {
        return Results.Problem(ex.Message, statusCode: 500);
    }
});

// ---------- Recherche ----------

app.MapPut("/dossiers/{id:guid}/beneficiary", async (Guid id, string? firstName, string? lastName, string? email, string? city, IMessageBus bus) =>
{
    await bus.InvokeAsync(new UpdateBeneficiary(id, firstName, lastName, email, city));
    return Results.NoContent();
});

app.MapPost("/dossiers/{id:guid}/quotes", async (Guid id, string number, IMessageBus bus) =>
    Results.Ok(new { quoteId = await bus.InvokeAsync<Guid>(new AddQuote(id, number)) }));

app.MapDelete("/quotes/{id:guid}", async (Guid id, IMessageBus bus) =>
{
    await bus.InvokeAsync(new DeleteQuote(id));
    return Results.NoContent();
});

// Recherche de dossiers : UNE requête SQL (index + jointure + filtres + tri + pagination).
app.MapGet("/search/dossiers", async (string q, string? view, string? tenant, int? take, AppDbContext db, CancellationToken ct) =>
{
    var tenantId = tenant ?? "t1";
    var matches = SearchIndex.Match(db, tenantId, "dossier", view ?? SearchViews.Installateur, q);

    var query =
        from m in matches
        join d in db.Dossiers on m.EntityId equals d.Id
        where d.TenantId == tenantId               // + ici, les clauses de visibilité habituelles
        orderby m.Score descending, d.CreatedAt descending
        select new
        {
            d.Id,
            d.Reference,
            beneficiary = d.Beneficiary.FirstName + " " + d.Beneficiary.LastName,
            d.Beneficiary.City,
            score = Math.Round(m.Score, 3)
        };

    return Results.Ok(new
    {
        q,
        view = view ?? SearchViews.Installateur,
        words = SearchTextNormalizer.Words(q),
        sql = query.Take(take ?? 20).ToQueryString(),
        results = await query.Take(take ?? 20).ToListAsync(ct)
    });
});

// Les lignes d'index d'un dossier : qui contribue quoi, pour quelle vue.
app.MapGet("/search/entries/{dossierId:guid}", async (Guid dossierId, AppDbContext db) =>
    Results.Ok(await db.SearchEntries
        .Where(e => e.EntityType == "dossier" && e.EntityId == dossierId)
        .OrderBy(e => e.Source).ThenBy(e => e.ViewKey)
        .Select(e => new { e.Source, e.SourceId, e.ViewKey, e.Text, e.Version })
        .ToListAsync()));

app.MapGet("/search/health", async (SearchIndexRebuilder rebuilder, CancellationToken ct) =>
    Results.Ok(await rebuilder.HealthAsync(ct)));

app.MapPost("/search/rebuild", async (bool? onlyStale, SearchIndexRebuilder rebuilder, CancellationToken ct) =>
    Results.Ok(await rebuilder.RebuildAsync(onlyStale ?? false, ct)));

// ---------- Volume ----------

// Génère N dossiers réalistes (+ devis + lignes d'index) via COPY. Ex : POST /seed?dossiers=300000
app.MapPost("/seed", async (int? dossiers, int? seed, DemoDataSeeder seeder, CancellationToken ct) =>
    Results.Ok(await seeder.SeedAsync(dossiers ?? 300_000, seed ?? 42, ct)));

// Mesure la recherche sur des termes réels du tenant. Ex : GET /search/benchmark?tenant=t1
app.MapGet("/search/benchmark", async (string? tenant, int? samples, SearchBenchmark bench, CancellationToken ct) =>
    Results.Ok(await bench.RunAsync(tenant ?? "t1", samples ?? 30, ct)));

// Ce qui a réellement été commité en base, et le contenu des tables Wolverine.
app.MapGet("/state", async (AppDbContext db) =>
{
    await using var conn = new NpgsqlConnection(postgres);
    await conn.OpenAsync();

    async Task<long> Count(string table)
    {
        await using var cmd = new NpgsqlCommand($"select count(*) from {table}", conn);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    async Task<List<string>> DeadLetters()
    {
        var list = new List<string>();
        await using var cmd = new NpgsqlCommand(
            "select message_type || ' : ' || coalesce(exception_message, '') from wolverine.wolverine_dead_letters", conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync()) list.Add(reader.GetString(0));
        return list;
    }

    return Results.Ok(new
    {
        dossiers = await db.Dossiers.OrderBy(d => d.CreatedAt).Select(d => d.Reference).ToListAsync(),
        invoices = await db.Invoices.Join(db.Dossiers, i => i.DossierId, d => d.Id, (i, d) => d.Reference).ToListAsync(),
        emails = await db.SentEmails.Join(db.Dossiers, e => e.DossierId, d => d.Id, (e, d) => d.Reference).ToListAsync(),
        wolverine = new
        {
            outgoing = await Count("wolverine.wolverine_outgoing_envelopes"),
            incoming = await Count("wolverine.wolverine_incoming_envelopes"),
            deadLetters = await DeadLetters()
        }
    });
});

return await app.RunJasperFxCommands(args);
