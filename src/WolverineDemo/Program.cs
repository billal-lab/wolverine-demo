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

var builder = WebApplication.CreateBuilder(args);

var postgres = builder.Configuration.GetConnectionString("postgres")!;
var rabbit = builder.Configuration.GetConnectionString("rabbitmq")!;

builder.Services.AddDbContextWithWolverineIntegration<AppDbContext>(o => o.UseNpgsql(postgres));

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

var app = builder.Build();

// Crée un dossier. ?fail=true => le handler plante APRÈS avoir publié l'event.
app.MapPost("/dossiers", async (string reference, bool? fail, IMessageBus bus) =>
{
    try
    {
        var id = await bus.InvokeAsync<Guid>(new CreateDossier(reference, fail ?? false));
        return Results.Ok(new { id, reference });
    }
    catch (Exception ex)
    {
        return Results.Problem(ex.Message, statusCode: 500);
    }
});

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
