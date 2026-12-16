using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Events;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Realtime.Channels;
using Orvano.Wire;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Realtime.Inspector;

/// <summary>
/// The live event inspector (spec 0050): <c>POST /v1/realtime/inspector</c> starts it, writes its audit row and answers a
/// cursor at the log's head; <c>GET /v1/realtime/inspector/events</c> reads the events after a cursor. Both are for
/// developers and admins on the console's surface, with no agent mark and no MCP tool. The inspector is an operator
/// view: it shows every row, file and account event of the project as a server key's socket gets it.
/// </summary>
internal static class InspectorEndpoints
{
    /// <summary>The audit action of a start, written with no event (a named exception, like <c>sql_query.ran</c>).</summary>
    public const string OpenedAction = "realtime_inspector.opened";

    public static void Map(RouteGroupBuilder realtime)
    {
        realtime.MapPost("/inspector", OpenAsync)
            .RequiresRole(ApiRole.Developer)
            .IgnoresIdempotencyKey()
            .WithName("realtime_inspector.open")
            .WithSummary("Start a live event inspector for the project. It answers a cursor at the event log's head that works for an hour, for this account only. The inspector shows every row, file and account event as a server key's realtime socket gets it, past every table and bucket rule, so every start is written to the audit log.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, AccessErrors.CsrfFailed);

        realtime.MapGet("/inspector/events", ReadAsync)
            .RequiresRole(ApiRole.Developer)
            .WithName("realtime_inspector.read")
            .WithSummary("Read the events after an inspector cursor, oldest first, with the cursor for the next read. caught_up false means read again at once; gap true means events were skipped because the cursor was too old or trimmed. Filter by one realtime channel (db.{database}.{table}, db.{database}.{table}.{row id}, storage.{bucket} or account) and by event types.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, InspectorErrors.CursorInvalid, InspectorErrors.Expired, InspectorErrors.Busy);
    }

    private static async Task<Ok<RealtimeInspectorSession>> OpenAsync(
        HttpContext context,
        ITenantContext tenant,
        IEventLog log,
        IKeyedHash hash,
        NpgsqlDataSource database,
        IAuditWriter audit,
        IDryRunContext dryRun,
        IOptions<RealtimeOptions> options,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var projectId = ProjectOf(tenant);
        var now = time.GetUtcNow();
        var expiresAt = now + settings.InspectorLifetime;
        var pollMs = (int)settings.InspectorPollInterval.TotalMilliseconds;
        context.Response.Headers.CacheControl = "no-store";
        if (dryRun.Active)
        {
            return TypedResults.Ok(new RealtimeInspectorSession(null, now, expiresAt, pollMs, settings.InspectorMaxEvents));
        }

        var head = await log.GetHeadAsync(cancellationToken).ConfigureAwait(false);
        await WriteAuditAsync(database, audit, tenant, projectId, expiresAt, now).ConfigureAwait(false);
        var cursor = InspectorCursor.Issue(hash, InspectorCursor.Binding(projectId, tenant.Actor), new InspectorPoint(head, now, now));
        return TypedResults.Ok(new RealtimeInspectorSession(cursor, now, expiresAt, pollMs, settings.InspectorMaxEvents));
    }

    private static async Task<Results<Ok<RealtimeInspectorPage>, ProblemResult>> ReadAsync(
        [Description("The cursor realtime_inspector.open or the last read answered (ins_...).")][FromQuery(Name = "cursor"), Required] string? cursor,
        [Description("The most events to answer: 1 to Realtime:InspectorMaxEvents (100 by default), which is also the default.")][FromQuery(Name = "limit")] int? limit,
        [Description("Only events on this realtime channel: db.{database}.{table}, db.{database}.{table}.{row id}, storage.{bucket} or account.")][FromQuery(Name = "channel")] string? channel,
        [Description("Only these event types, separated by commas, such as db.row.created,db.row.deleted.")][FromQuery(Name = "types")] string? types,
        HttpContext context,
        ITenantContext tenant,
        IKeyedHash hash,
        InspectorGate gate,
        InspectorReader reader,
        RealtimeMetrics metrics,
        IOptions<RealtimeOptions> options,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var query = context.Request.Query;
        var errors = new List<FieldError>();
        var max = settings.InspectorMaxEvents;
        var count = limit ?? max;
        if (query["cursor"].Count != 1 || string.IsNullOrEmpty(cursor))
        {
            errors.Add(new FieldError("query", "cursor", "required", "cursor is required, once: the cursor realtime_inspector.open or the last read answered."));
        }

        if (count < 1 || count > max)
        {
            errors.Add(new FieldError("query", "limit", "out_of_range", $"limit is 1 to {max}."));
        }

        ChannelName? channelName = null;
        if (query["channel"].Count > 1 || (channel is not null && ((channelName = ChannelName.TryParse(channel)) is null || channelName.IsRoom)))
        {
            errors.Add(new FieldError("query", "channel", "invalid_value", "channel is one realtime channel: db.{database}.{table}, db.{database}.{table}.{row id}, storage.{bucket} or account. Presence and broadcast rooms are never stored, so the inspector cannot show them."));
        }

        var typeList = ParseTypes(query["types"].Count > 1 ? "" : types);
        if (typeList is null)
        {
            errors.Add(new FieldError("query", "types", "invalid_value", $"types is a comma separated list of distinct event types, given once, from: {string.Join(", ", InspectorReader.AllTypes)}."));
        }

        if (errors.Count > 0)
        {
            metrics.InspectorRead("invalid", 0);
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
        }

        var projectId = ProjectOf(tenant);
        var binding = InspectorCursor.Binding(projectId, tenant.Actor);
        if (!InspectorCursor.TryRead(hash, binding, cursor, out var point))
        {
            metrics.InspectorRead("invalid", 0);
            return InspectorErrors.CursorInvalid.Problem("This cursor was not issued for this project and this account, or it was changed.");
        }

        var now = time.GetUtcNow();
        if (point.OpenedAt + settings.InspectorLifetime <= now)
        {
            metrics.InspectorRead("expired", 0);
            return InspectorErrors.Expired.Problem("This inspector started more than " + settings.InspectorLifetime.TotalMinutes.ToString(CultureInfo.InvariantCulture) + " minutes ago. Start it again.");
        }

        var readTypes = typeList is { Count: > 0 } ? typeList : channelName is not null ? InspectorReader.TypesOf(channelName.Kind) : InspectorReader.AllTypes;
        context.Response.Headers.CacheControl = "no-store";
        using var lease = await gate.TryEnterAsync($"{tenant.Actor.Type.ToName()}:{tenant.Actor.Id:N}", cancellationToken).ConfigureAwait(false);
        if (lease is null)
        {
            metrics.InspectorRead("busy", 0);
            return Busy(context, "Another inspector read is running for your account, or this server is running the most inspector reads it allows.");
        }

        InspectorResult result;
        try
        {
            result = await reader.ReadAsync(projectId, new InspectorQuery(point, count, channelName, [.. readTypes]), cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            metrics.InspectorRead("busy", 0);
            return Busy(context, "The event log read took too long. Read again in a moment with the same cursor.");
        }

        var next = InspectorCursor.Issue(hash, binding, new InspectorPoint(result.Next, time.GetUtcNow(), point.OpenedAt));
        var events = result.Events.Select(e => new RealtimeInspectorEvent(
            e.Body.Event.Id, e.Body.Event.Type, e.Body.Event.Topic, e.Body.Event.OccurredAt, e.Channels, new InspectorEventData(e.Body.Event.Data), e.Body.Event.Truncated)).ToList();
        metrics.InspectorRead(result.Gap ? "gap" : "ok", events.Count);
        return TypedResults.Ok(new RealtimeInspectorPage(events, next, result.CaughtUp, result.Gap));
    }

    // null when invalid; empty when not given.
    private static List<string>? ParseTypes(string? text)
    {
        if (text is null)
        {
            return [];
        }

        var parts = text.Split(',');
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in parts)
        {
            if (!InspectorReader.AllTypes.Contains(part, StringComparer.Ordinal) || !seen.Add(part))
            {
                return null;
            }
        }

        return [.. InspectorReader.AllTypes.Where(seen.Contains)];
    }

    private static ProblemResult Busy(HttpContext context, string detail)
    {
        context.Response.Headers.RetryAfter = "1";
        return InspectorErrors.Busy.Problem(detail);
    }

    private static ProjectId ProjectOf(ITenantContext tenant) =>
        tenant.ProjectId ?? throw new InvalidOperationException("RequiresProject sets the project before the handler runs.");

    /// <summary>
    /// The start's audit row (spec 0050, AC-3), in its own transaction on the app login, with no outbox event. Written with
    /// <see cref="CancellationToken.None"/> so a caller who went away does not skip it; a row that cannot be written throws,
    /// which answers <c>500</c> and no cursor (fail closed).
    /// </summary>
    private static async Task WriteAuditAsync(NpgsqlDataSource database, IAuditWriter audit, ITenantContext tenant, ProjectId project, DateTimeOffset expiresAt, DateTimeOffset occurredAt)
    {
        var diff = AuditDiff.Of(null, [("expires_at", expiresAt)]);
        await using var connection = await database.OpenConnectionAsync(CancellationToken.None).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(CancellationToken.None).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction,
            new AuditEntry(OpenedAction, "project", project.ToString(), diff, tenant.OrganizationId, project, occurredAt), CancellationToken.None).ConfigureAwait(false);
        await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
    }
}
