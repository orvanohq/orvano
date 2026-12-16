using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Idempotency;
using Orvano.Infrastructure.Api.Paging;
using Orvano.Infrastructure.Api.Requests;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Events;
using Orvano.Wire;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;
using Orvano.Wire.Paging;

namespace Orvano.IntegrationTests;

/// <summary>
/// Test only endpoints under <c>/v1/test/</c>, mapped with <c>AddV1Endpoints</c> so the whole pipeline of spec 0006
/// sits in front of them. Every one has a surface tag, so the convention checker passes on this host too. Each probe
/// is either contract grade (a name, a summary, typed bodies, declared errors) or hidden from the contract.
/// </summary>
public static partial class ProbeEndpoints
{
    public const string Event = "probe.created";

    /// <summary>The probes' event, registered with <c>AddEvents</c> like a module's.</summary>
    public static readonly EventDefinition<ProbePayload> ProbeCreated = new(Event, "A probe was created",
        "Sent by the test probes that change the database.", ProbeJson.Default.ProbePayload);

    public static readonly ErrorDefinition NameTaken = new("probe.name_taken", 409, "Name taken", "A probe with this name exists.", "Pick another name.");

    /// <summary>The widget update's 404: a module's own not found code, the way a product endpoint declares one.</summary>
    public static readonly ErrorDefinition WidgetNotFound = new("probe.widget_not_found", 404, "Widget not found", "No widget has this ID.", "List the widgets to find a valid ID.");

    /// <summary>A registered code no probe declares, for the liar that answers with it.</summary>
    public static readonly ErrorDefinition LiarCode = new("probe.liar_code", 400, "Liar code", "Sent by the liar probe, which never declares it.", "None.");

    public static void Register(IServiceCollection services)
    {
        services.AddSingleton<ProbeGate>();
        services.AddSingleton<ProbeCounters>();
        services.AddSingleton<WidgetStore>();
        SecretProbes.Register(services);
        services.AddErrors(NameTaken, WidgetNotFound, LiarCode);
        services.AddEvents(ProbeCreated);
        services.AddDbContext<ApiProbeDbContext>((provider, options) => options.UseOrvano(
            provider.GetRequiredService<NpgsqlDataSource>(), ProbeDatabase.Schema,
            provider.GetRequiredService<ITenantContext>(), provider.GetRequiredService<CommitSignals>(), provider.GetRequiredService<IDryRunContext>()));
        services.AddV1Endpoints(Map);
    }

    private static void Map(RouteGroupBuilder v1)
    {
        // Anonymous, so the pipeline tests run with or without a test caller; deny by default (spec 0010) is tested
        // through the secured probes in AuthProbes instead.
        var test = v1.MapGroup("/test").WithSurface(ApiSurface.Management).AllowAnonymous();

        // Probes that exist to misbehave, hold or count are hidden from the contract (spec 0007, "Probes").
        var hidden = test.MapGroup("").ExcludeFromDescription();

        // Errors and the request context.
        hidden.MapGet("/throw", ThrowSecret);
        hidden.MapPost("/throw", ThrowSecret);
        hidden.MapGet("/unregistered", () => new ErrorDefinition("test.unregistered", 400, "Not registered", "Never registered.", "None.").Problem("This code was never registered."));
        hidden.MapGet("/ip", (ITenantContext tenant) => new { ip = tenant.ClientIp?.ToString() });
        hidden.MapGet("/log", (ILogger<ProbeCounters> logger) =>
        {
            LogProbe(logger);
            return new { ok = true };
        });
        hidden.MapGet("/cache", (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "max-age=60";
            return new { ok = true };
        });

        // JSON rules, body failures and validation. Contract grade: a name, a summary, typed bodies.
        test.MapGet("/json", () => TypedResults.Ok(new JsonSample(null, SampleColor.DarkBlue, ActorType.ApiKey,
            ProjectId.From(Guid.Parse("0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b")),
            new DateTimeOffset(2026, 11, 29, 16, 4, 5, TimeSpan.FromHours(1)).AddTicks(1_234_560))))
            .WithName("test_json.get").WithSummary("Get a sample of every JSON rule.");
        test.MapPost("/authors", (AuthorRequest author, ProbeCounters counters) =>
        {
            counters.Hit("authors");
            return TypedResults.Ok(new ProbeOk(true));
        }).WithName("test_authors.create").WithSummary("Accept an author.");
        test.MapPost("/orders", (OrderRequest order, ProbeCounters counters) =>
        {
            counters.Hit("orders");
            return TypedResults.Ok(new ProbeOk(true));
        }).WithName("test_orders.create").WithSummary("Accept an order.");
        hidden.MapGet("/search", ([FromQuery(Name = "term"), StringLength(3)] string? term) => new { term = term is null ? 0 : 1 });

        // Create, update and delete.
        test.MapPost("/widgets", (WidgetCreate create, WidgetStore store) =>
        {
            var widget = store.Add(create);
            return ApiResults.Created($"/v1/test/widgets/{widget.Id}", widget);
        }).WithName("test_widgets.create").WithSummary("Create a widget.").WithErrors(NameTaken);
        test.MapPatch("/widgets/{widget_id}", Results<Ok<Widget>, ProblemResult> ([FromRoute(Name = "widget_id")] Guid widgetId, WidgetPatch patch, WidgetStore store) =>
            store.Update(widgetId, patch) is { } widget ? TypedResults.Ok(widget) : WidgetNotFound.Problem($"No widget has the ID '{widgetId}'."))
            .WithName("test_widgets.update").WithSummary("Change a widget.").WithErrors(WidgetNotFound);
        test.MapDelete("/widgets/{widget_id}", ([FromRoute(Name = "widget_id")] Guid widgetId, ProbeCounters counters) =>
        {
            counters.Hit("delete");
            return ApiResults.NoContent();
        }).WithName("test_widgets.delete").WithSummary("Delete a widget.");

        // Paging over probe_tests.rows, newest first by id.
        test.MapGet("/rows", ListRowsAsync).WithName("test_rows.list").WithSummary("List rows, newest first.");

        // Probes that change the database, for idempotency and dry runs.
        hidden.MapPost("/probes/tenant", TenantProbeAsync);
        hidden.MapPost("/probes/ef", EfProbeAsync);
        hidden.MapPost("/probes/anon", AnonymousProbeAsync);
        hidden.MapPost("/probes/raw_commit", RawCommitProbeAsync);
        test.MapPost("/secret", (ProbeCounters counters) =>
        {
            counters.Hit("secret");
            return ApiResults.Created("/v1/test/secret/1", new ProbeSecret("sk_test_TOPSECRET_value_123"));
        }).WithSecretResponse().WithName("test_secrets.create").WithSummary("Create a secret shown once.");
        // Two probes that lie on purpose, so the response check has something to catch (spec 0007, "Probes").
        test.MapGet("/liars/extra_field", () => Results.Json(new { ok = true, surprise = "not in ProbeOk" }))
            .Produces<ProbeOk>().WithName("test_liars.extra_field").WithSummary("Answer with a field the contract does not name.");
        test.MapGet("/liars/undeclared_code", () => LiarCode.Problem("This code was not declared."))
            .Produces<ProbeOk>().WithName("test_liars.undeclared_code").WithSummary("Answer with an error code the endpoint did not declare.");

        // Spec 0009: protect a secret under a project, and open it again.
        SecretProbes.Map(test, hidden);

        hidden.MapPost("/big", (ProbeCounters counters) =>
        {
            counters.Hit("big");
            return Results.Ok(new { filler = new string('x', 2000) });
        });
    }

    private static IResult ThrowSecret() =>
        throw new InvalidOperationException("Exception detail with SECRET_TEXT that must never leak.");

    private static async Task<Ok<Page<RowItem>>> ListRowsAsync([FromQuery(Name = "filter")] string filter, PageRequest page, NpgsqlDataSource appLogin, CancellationToken cancellationToken)
    {
        Guid? after = null;
        if (page.AfterKeys(1) is { } keys)
        {
            after = keys[0].ValueKind == JsonValueKind.String && Guid.TryParse(keys[0].GetString(), out var id) ? id : throw PageRequest.InvalidCursor();
        }

        await using var command = appLogin.CreateCommand(
            $"SELECT id FROM {ProbeDatabase.Schema}.rows WHERE filter = $1 AND ($2::uuid IS NULL OR id < $2) ORDER BY id DESC LIMIT $3");
        command.Parameters.Add(new NpgsqlParameter { Value = filter, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)after ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter { Value = page.Limit + 1, NpgsqlDbType = NpgsqlDbType.Integer });

        var rows = new List<RowItem>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add(new RowItem(reader.GetGuid(0)));
            }
        }

        return TypedResults.Ok(page.ToPage(rows, row => [row.Id.ToString()]));
    }

    // The outbox write comes first (and with it the idempotency mark), so a held request holds no row locks.
    private static async Task<IResult> TenantProbeAsync(
        ProbeCreate create, ITenantContext tenant, ITenantDatabase database, IOutboxWriter outbox, IAuditWriter audit,
        ProbeGate gate, ProbeCounters counters, TimeProvider time, CancellationToken cancellationToken)
    {
        counters.Hit("tenant");
        var project = tenant.ProjectId ?? throw new InvalidOperationException("The tenant probe needs a project.");
        var id = Guid.CreateVersion7();
        var now = time.GetUtcNow();

        await using var tx = await database.BeginAsync(project, DatabaseId.DefaultOf(project), TenantAccess.Bypass, null, cancellationToken);
        await gate.PassAsync();
        await tx.RunAsPlatformAsync(async (connection, transaction) =>
        {
            await outbox.WriteAsync(connection, transaction, ProbeCreated, null, project, null, new ProbePayload(id, create.Name), now, cancellationToken);
            await audit.WriteAsync(connection, transaction, new AuditEntry(Event, "probe", id.ToString(), null, null, project, now), cancellationToken);
        }, cancellationToken);

        try
        {
            await using var insert = new NpgsqlCommand("INSERT INTO probes (id, name) VALUES ($1, $2)", tx.Connection, tx.Transaction);
            insert.Parameters.Add(new NpgsqlParameter { Value = id, NpgsqlDbType = NpgsqlDbType.Uuid });
            insert.Parameters.Add(new NpgsqlParameter { Value = create.Name, NpgsqlDbType = NpgsqlDbType.Text });
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return NameTaken.Problem("A probe with this name exists.");
        }

        var body = new ProbeResponse(id, create.Name);
        await tx.CommitAsync(cancellationToken);
        return ApiResults.Created($"/v1/test/probes/{id}", body);
    }

    private static async Task<IResult> EfProbeAsync(
        ProbeCreate create, ApiProbeDbContext db, IOutboxWriter outbox, ProbeCounters counters, TimeProvider time, CancellationToken cancellationToken)
    {
        counters.Hit("ef");
        var id = Guid.CreateVersion7();
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        await outbox.WriteAsync((NpgsqlConnection)db.Database.GetDbConnection(), (NpgsqlTransaction)tx.GetDbTransaction(),
            ProbeCreated, null, null, null, new ProbePayload(id, create.Name), time.GetUtcNow(), cancellationToken);
        db.Probes.Add(new ProbeRow { Id = id, Name = create.Name });
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return NameTaken.Problem("A probe with this name exists.");
        }

        var body = new ProbeResponse(id, create.Name);
        await tx.CommitAsync(cancellationToken);
        return ApiResults.Created($"/v1/test/probes/{id}", body);
    }

    // No outbox event (the outbox needs a caller), so the key is marked by hand, for anonymous callers.
    private static async Task<IResult> AnonymousProbeAsync(
        ProbeCreate create, NpgsqlDataSource appLogin, IdempotencyClaim claim, ChangeCommitter committer, ProbeCounters counters, CancellationToken cancellationToken)
    {
        counters.Hit("anon");
        var id = Guid.CreateVersion7();
        await using var connection = await appLogin.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var insert = new NpgsqlCommand($"INSERT INTO {ProbeDatabase.Schema}.probes (id, name) VALUES ($1, $2)", connection, transaction))
        {
            insert.Parameters.Add(new NpgsqlParameter { Value = id, NpgsqlDbType = NpgsqlDbType.Uuid });
            insert.Parameters.Add(new NpgsqlParameter { Value = create.Name, NpgsqlDbType = NpgsqlDbType.Text });
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await claim.MarkCommittedAsync(connection, transaction, cancellationToken);
        await committer.CommitAsync(transaction, cancellationToken);
        return ApiResults.Created($"/v1/test/probes/{id}", new ProbeResponse(id, create.Name));
    }

    // Commits straight through Npgsql, skipping every commit point: only the Postgres backstop can stop a dry run here.
    private static async Task<IResult> RawCommitProbeAsync(
        ProbeCreate create, NpgsqlDataSource appLogin, IOutboxWriter outbox, TimeProvider time, CancellationToken cancellationToken)
    {
        var id = Guid.CreateVersion7();
        await using var connection = await appLogin.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await outbox.WriteAsync(connection, transaction, ProbeCreated, null, null, null, new ProbePayload(id, create.Name), time.GetUtcNow(), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return ApiResults.Created($"/v1/test/probes/{id}", new ProbeResponse(id, create.Name));
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The probe handler ran")]
    private static partial void LogProbe(ILogger logger);
}

public sealed record ProbeCreate([property: Required, StringLength(40)] string Name);

public sealed record ProbeResponse(Guid Id, string Name);

public sealed record ProbePayload(Guid Id, string Name);

[System.Text.Json.Serialization.JsonSourceGenerationOptions(PropertyNamingPolicy = System.Text.Json.Serialization.JsonKnownNamingPolicy.SnakeCaseLower)]
[System.Text.Json.Serialization.JsonSerializable(typeof(ProbePayload))]
public sealed partial class ProbeJson : System.Text.Json.Serialization.JsonSerializerContext;

public sealed record RowItem(Guid Id);

public sealed record ProbeOk(bool Ok);

public sealed record ProbeSecret(string Secret);

public enum SampleColor
{
    DarkBlue,
}

public sealed record JsonSample(string? Note, SampleColor Color, ActorType Kind, ProjectId Project, DateTimeOffset At);

public sealed record AuthorRequest(string AuthorId, string Title, int Count);

public sealed class OrderRequest
{
    [Required, StringLength(10)]
    public required string Name { get; init; }

    [Range(1, 5)]
    public int Quantity { get; init; }

    public required OrderAddress Address { get; init; }

    public IReadOnlyList<OrderItem> Items { get; init; } = [];

    [StringLength(5)]
    public Optional<string?> Nickname { get; init; }
}

public sealed class OrderAddress
{
    [Required]
    public string? City { get; init; }

    [StringLength(5)]
    public string? Zip { get; init; }
}

public sealed class OrderItem
{
    [EmailAddress]
    public string? Email { get; init; }
}

public sealed record Widget(Guid Id, string Name, string? Color, int? Size);

/// <summary>A widget to create. This XML comment must never reach the contract.</summary>
public sealed record WidgetCreate([property: Required] string Name, string? Color, int? Size);

public sealed class WidgetPatch
{
    public Optional<string> Name { get; init; }

    public Optional<string?> Color { get; init; }

    public Optional<int?> Size { get; init; }
}

public sealed class WidgetStore
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, Widget> _widgets = new();

    public Widget Add(WidgetCreate create)
    {
        var widget = new Widget(Guid.CreateVersion7(), create.Name, create.Color, create.Size);
        _widgets[widget.Id] = widget;
        return widget;
    }

    public Widget? Update(Guid id, WidgetPatch patch)
    {
        if (!_widgets.TryGetValue(id, out var widget))
        {
            return null;
        }

        widget = new Widget(id, patch.Name.Or(widget.Name), patch.Color.Or(widget.Color), patch.Size.Or(widget.Size));
        _widgets[id] = widget;
        return widget;
    }
}

public sealed class ApiProbeDbContext(DbContextOptions<ApiProbeDbContext> options) : DbContext(options)
{
    public DbSet<ProbeRow> Probes => Set<ProbeRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(ProbeDatabase.Schema);
        modelBuilder.Entity<ProbeRow>(entity =>
        {
            entity.ToTable("probes");
            entity.HasKey(e => e.Id);
        });
    }
}

public sealed class ProbeRow
{
    public Guid Id { get; set; }

    public string Name { get; set; } = "";
}
