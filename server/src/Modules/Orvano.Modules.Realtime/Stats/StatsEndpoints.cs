using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Modules.Realtime.Connections;
using Orvano.Wire.Api;

namespace Orvano.Modules.Realtime.Stats;

/// <summary>How many of each kind of caller hold a ready connection.</summary>
/// <param name="Users">Signed in end users.</param>
/// <param name="Guests">Callers with no credential.</param>
/// <param name="ApiKeys">API keys, server and client alike.</param>
/// <param name="Agents">Agent tokens.</param>
internal sealed record RealtimeCallerCounts(int Users, int Guests, int ApiKeys, int Agents);

/// <summary>
/// The project's realtime connections on the server process that answered (spec 0050). Counted from memory: a deployment
/// with several processes has a count on each.
/// </summary>
/// <param name="Connections">Connections that finished signing in and are not closing.</param>
/// <param name="Callers">Those connections by caller kind; they sum to <c>connections</c>.</param>
/// <param name="Subscriptions">Every subscription those connections hold, data and room channels alike.</param>
/// <param name="PresenceMembers">Tracked presence members in the project's rooms.</param>
/// <param name="Scope">Always <c>process</c>: the count covers this server process only.</param>
/// <param name="MeasuredAt">When the server counted.</param>
internal sealed record RealtimeStats(int Connections, RealtimeCallerCounts Callers, int Subscriptions, int PresenceMembers, string Scope, DateTimeOffset MeasuredAt);

/// <summary><c>GET /v1/realtime/stats</c> (spec 0050, AC-1): the project's live connection count.</summary>
internal static class StatsEndpoints
{
    private const string Tool = """
        Count the project's live realtime connections on the server process that answered: connections by caller kind (users, guests, API keys, agents), their subscriptions and the tracked presence members. Counted from memory, so with several server processes each has its own count (scope is always "process").
        """;

    public static void Map(RouteGroupBuilder realtime)
    {
        realtime.MapGet("/stats", Get)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents(ApiScopes.RealtimeRead)
            .WithName("realtime_stats.get")
            .WithSummary("Count the project's live realtime connections on the server process that answered, by caller kind, with their subscriptions and presence members.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound)
            .McpTool("get_realtime_stats", "Get realtime stats", Tool);
    }

    private static Ok<RealtimeStats> Get(HttpContext context, ITenantContext tenant, ConnectionRegistry registry, TimeProvider time)
    {
        var project = tenant.ProjectId ?? throw new InvalidOperationException("RequiresProject sets the project before the handler runs.");
        context.Response.Headers.CacheControl = "no-store";
        return TypedResults.Ok(Count(registry.Find(project), time.GetUtcNow()));
    }

    /// <summary>One pass over the entry's connection snapshot; each connection reports under its own gate.</summary>
    internal static RealtimeStats Count(ProjectEntry? entry, DateTimeOffset now)
    {
        int users = 0, guests = 0, keys = 0, agents = 0, subscriptions = 0;
        if (entry is not null)
        {
            foreach (var connection in entry.Connections)
            {
                var snapshot = connection.Snapshot();
                if (!snapshot.Ready)
                {
                    continue;
                }

                subscriptions += snapshot.Subscriptions;
                switch (snapshot.CallerKind)
                {
                    case "user": users++; break;
                    case "api_key": keys++; break;
                    case "agent": agents++; break;
                    default: guests++; break;
                }
            }
        }

        return new RealtimeStats(users + guests + keys + agents, new RealtimeCallerCounts(users, guests, keys, agents), subscriptions,
            entry?.Rooms.MemberCount ?? 0, "process", now);
    }
}
