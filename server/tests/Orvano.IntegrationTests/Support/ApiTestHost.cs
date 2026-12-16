using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Idempotency;
using Orvano.Infrastructure.Tenancy;
using Orvano.Wire;
using Orvano.Wire.Ids;

namespace Orvano.IntegrationTests;

/// <summary>
/// Builds the real host with the test only pieces of spec 0006 ("Critical test scenarios"): the probe endpoints under
/// <c>/v1/test/</c>, an <c>Identify</c> stage that sets the caller from a test header, and a startup filter that sets
/// the peer address from a test header (the test server has none). Rate limits default to very high, so only the
/// rate limit tests ever reach them.
/// </summary>
public static class ApiTestHost
{
    /// <summary><c>&lt;actor type&gt;:&lt;uuid&gt;</c>, or <c>system</c>. Without it the caller is anonymous.</summary>
    public const string ActorHeader = "X-Test-Actor";

    /// <summary>The caller's role: <c>viewer</c>, <c>developer</c> or <c>admin</c> (the default), or <c>none</c> for no membership.</summary>
    public const string RoleHeader = "X-Test-Role";

    /// <summary>The project the caller acts in.</summary>
    public const string ProjectHeader = "X-Test-Project";

    /// <summary>The peer address the request comes from.</summary>
    public const string PeerHeader = "X-Test-Peer";

    /// <summary>Spec 0030: the caller's scopes, comma separated (an agent's <c>admin</c>); without it the caller holds no scope list.</summary>
    public const string ScopesHeader = "X-Test-Scopes";

    /// <summary>A database address nothing listens on, for tests that never reach Postgres.</summary>
    public const string UnreachableDatabase = "Host=127.0.0.1;Port=1;Database=orvano;Username=orvano;Password=unused";

    public static OrvanoAppFactory Create(
        string? connectionString,
        IReadOnlyDictionary<string, string>? settings = null,
        Action<IServiceCollection>? configureServices = null,
        bool withProbes = true,
        bool withPipeline = false)
    {
        var merged = new Dictionary<string, string>
        {
            ["Api:RateLimits:Anonymous"] = "1000000",
            ["Api:RateLimits:User"] = "1000000",
            ["Api:RateLimits:Server"] = "1000000",
        };
        foreach (var (key, value) in settings ?? new Dictionary<string, string>())
        {
            merged[key] = value;
        }

        return new OrvanoAppFactory(connectionString, settings: merged, configureServices: services =>
        {
            services.AddSingleton<IStartupFilter, PeerAddressFilter>();
            services.AddApiStage(ApiStage.Identify, app => app.Use(IdentifyAsync));
            if (withProbes)
            {
                ProbeEndpoints.Register(services);
            }

            configureServices?.Invoke(services);
        }, withPipeline: withPipeline);
    }

    /// <summary>A header value for an actor.</summary>
    public static string ActorValue(Actor actor) => actor.Type == ActorType.System ? "system" : $"{actor.Type.ToName()}:{actor.Id}";

    /// <summary>A request with the test headers set.</summary>
    public static HttpRequestMessage Request(HttpMethod method, string path, object? json = null, Actor? actor = null, ProjectId? project = null, string? peer = null, string? role = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (json is not null)
        {
            request.Content = json is string text
                ? new StringContent(text, System.Text.Encoding.UTF8, "application/json")
                : new StringContent(JsonSerializer.Serialize(json), System.Text.Encoding.UTF8, "application/json");
        }

        if (actor is not null)
        {
            request.Headers.Add(ActorHeader, ActorValue(actor));
        }

        if (project is { } p)
        {
            request.Headers.Add(ProjectHeader, p.ToString());
        }

        if (role is not null)
        {
            request.Headers.Add(RoleHeader, role);
        }

        if (peer is not null)
        {
            request.Headers.Add(PeerHeader, peer);
        }

        return request;
    }

    /// <summary>A new account actor.</summary>
    public static Actor NewAccount() => new(ActorType.Account, Guid.CreateVersion7(), "someone@orvano.example.com");

    /// <summary>Reads a problem body and checks the shape every problem has.</summary>
    public static async Task<JsonElement> ProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(status == response.StatusCode, $"Expected {(int)status}, got {(int)response.StatusCode}: {text}");
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var json = JsonDocument.Parse(text);
        var body = json.RootElement.Clone();
        Assert.Equal(code, body.GetProperty("code").GetString());
        Assert.Equal(response.Headers.GetValues("Orvano-Request-Id").Single(), body.GetProperty("request_id").GetString());
        return body;
    }

    private static async Task IdentifyAsync(HttpContext context, Func<Task> next)
    {
        if (context.Request.Headers.TryGetValue(ActorHeader, out var values) && values.Count == 1)
        {
            var text = values[0]!;
            var actor = text == "system"
                ? Actor.System
                : new Actor(ActorTypeNames.FromName(text[..text.IndexOf(':', StringComparison.Ordinal)]), Guid.Parse(text[(text.IndexOf(':', StringComparison.Ordinal) + 1)..]), "test");
            ProjectId? project = context.Request.Headers.TryGetValue(ProjectHeader, out var p) ? ProjectId.Parse(p[0]!, null) : null;
            context.RequestServices.GetRequiredService<TenantContextHolder>().Set(actor, projectId: project);
            var role = context.Request.Headers.TryGetValue(RoleHeader, out var r) ? r[0]! : ApiRoles.Admin;
            if (ApiRoles.TryParse(role, out var parsed))
            {
                context.Features.Set(new CallerRole(parsed));
            }

            if (context.Request.Headers.TryGetValue(ScopesHeader, out var scopes))
            {
                context.Features.Set(new CallerScopes(new HashSet<string>(scopes.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal)));
            }
        }

        await next();
    }

    // Runs ahead of the host's pipeline, so stage 1 sees the address as the peer's.
    private sealed class PeerAddressFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                if (context.Request.Headers.TryGetValue(PeerHeader, out var peer) && IPAddress.TryParse(peer[0], out var address))
                {
                    context.Connection.RemoteIpAddress = address;
                }

                return nextMiddleware();
            });
            next(app);
        };
    }
}

/// <summary>Lets a test hold a probe handler at a known point, once.</summary>
public sealed class ProbeGate
{
    private readonly Lock _lock = new();
    private Hold? _armed;

    /// <summary>Arms the gate: the next request that passes it waits until the hold is released.</summary>
    public Hold HoldNext()
    {
        lock (_lock)
        {
            _armed = new Hold();
            return _armed;
        }
    }

    internal async Task PassAsync()
    {
        Hold? hold;
        lock (_lock)
        {
            (hold, _armed) = (_armed, null);
        }

        if (hold is not null)
        {
            hold.Entered.TrySetResult();
            await hold.Released.Task;
        }
    }

    public sealed class Hold
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

/// <summary>Counts how often each probe handler ran.</summary>
public sealed class ProbeCounters
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _counts = new();

    public int this[string name] => _counts.GetValueOrDefault(name);

    internal void Hit(string name) => _counts.AddOrUpdate(name, 1, (_, n) => n + 1);
}

/// <summary>Replaces the idempotency finish for a test: throw there, or skip it as a crash would.</summary>
internal sealed class ScriptedIdempotencyFaults : IIdempotencyFaults
{
    public bool SkipNext { get; set; }

    public ValueTask<bool> BeforeFinishAsync(bool succeeded)
    {
        if (SkipNext)
        {
            SkipNext = false;
            return ValueTask.FromResult(false);
        }

        return ValueTask.FromResult(true);
    }
}

/// <summary>Database setup the probe endpoints need: the shared probe schema and one project's probe table.</summary>
public static class ProbeDatabase
{
    public const string Schema = "probe_tests";

    /// <summary>Creates <c>probe_tests.probes</c> and <c>probe_tests.rows</c> and grants them to the app login.</summary>
    public static async Task CreateSharedAsync(string ownerConnectionString, string appUser, CancellationToken cancellationToken)
    {
        await TenancyTestHelpers.ExecuteAsync(ownerConnectionString, $"""
            CREATE SCHEMA IF NOT EXISTS {Schema};
            CREATE TABLE IF NOT EXISTS {Schema}.probes (id uuid PRIMARY KEY, name text NOT NULL UNIQUE);
            CREATE TABLE IF NOT EXISTS {Schema}.rows (id uuid PRIMARY KEY, filter text NOT NULL);
            GRANT USAGE ON SCHEMA {Schema} TO "{appUser}";
            GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA {Schema} TO "{appUser}";
            """, cancellationToken);
    }

    /// <summary>Creates the project's own <c>probes</c> table through a bypass tenant transaction.</summary>
    public static async Task CreateForProjectAsync(IServiceProvider services, ProjectId project, CancellationToken cancellationToken)
    {
        await using var tx = await TenancyTestHelpers.TenantDatabaseOf(services).BeginAsync(project, DatabaseId.DefaultOf(project), Orvano.Infrastructure.Database.TenantAccess.Bypass, null, cancellationToken);
        await using (var command = new NpgsqlCommand("CREATE TABLE probes (id uuid PRIMARY KEY, name text NOT NULL UNIQUE)", tx.Connection, tx.Transaction))
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// Counts every row the probe endpoints and the pipeline could have written. Needs the superuser: the owner login
    /// cannot read a project's own tables (spec 0005).
    /// </summary>
    public static async Task<(long Shared, long Project, long Outbox, long Audit, long Keys)> CountAsync(string superuserConnectionString, ProjectId project, CancellationToken cancellationToken)
    {
        var schema = Orvano.Infrastructure.Database.ProjectSchema.SchemaName(project, DatabaseId.DefaultOf(project));
        return (
            await TenancyTestHelpers.ScalarAsync<long>(superuserConnectionString, $"SELECT count(*) FROM {Schema}.probes", cancellationToken),
            await TenancyTestHelpers.ScalarAsync<long>(superuserConnectionString, $"SELECT count(*) FROM \"{schema}\".probes", cancellationToken),
            await TenancyTestHelpers.ScalarAsync<long>(superuserConnectionString, "SELECT count(*) FROM core.outbox_events WHERE type LIKE 'probe.%'", cancellationToken),
            await TenancyTestHelpers.ScalarAsync<long>(superuserConnectionString, "SELECT count(*) FROM core.audit_events WHERE action LIKE 'probe.%'", cancellationToken),
            await TenancyTestHelpers.ScalarAsync<long>(superuserConnectionString, "SELECT count(*) FROM core.idempotency_keys", cancellationToken));
    }
}
