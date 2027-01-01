using System.Globalization;
using System.Text;
using System.Text.Json;
using Orvano.Wire;
using Orvano.Wire.Ids;

namespace Orvano.Contracts;

/// <summary>
/// The tenant log stream (spec 0065): what a project's members read with <c>log.list</c>. Producers hand it typed entries
/// built by <see cref="TenantLogEntry"/>'s builders only. It never waits, throws or opens a connection: an entry past a
/// limit or a full buffer is dropped and counted.
/// </summary>
public interface ITenantLog
{
    /// <summary>Offers one entry; returns at once.</summary>
    void Write(TenantLogEntry entry);

    /// <summary>
    /// Counts one request of <paramref name="projectId"/> answered <c>429</c> <c>rate_limit.exceeded</c>, which writes no
    /// entry of its own; the minute's count goes into that minute's notice (AC-9).
    /// </summary>
    void CountRateLimited(ProjectId projectId);
}

/// <summary>The service an entry belongs to (spec 0065).</summary>
public enum TenantLogService
{
    /// <summary>A request to the API or <c>/fn</c>.</summary>
    Api,

    /// <summary>A function's output line or a run's end.</summary>
    Functions,

    /// <summary>A notice from the stream itself (drops).</summary>
    Logs,

    /// <summary>A Next.js site's output line, an instance's start or stop, a build's end or a serving notice (spec 0082).</summary>
    Sites,
}

/// <summary>An entry's level, lowest first.</summary>
public enum TenantLogLevel
{
    /// <summary>Debug.</summary>
    Debug,

    /// <summary>Info.</summary>
    Info,

    /// <summary>Warn.</summary>
    Warn,

    /// <summary>Error.</summary>
    Error,
}

/// <summary>What a project lost in one window, for its notice (AC-9).</summary>
/// <param name="Api">Request entries past the api share.</param>
/// <param name="Guest">Request entries past the guest share.</param>
/// <param name="Functions">Function entries past the functions share.</param>
/// <param name="Day">Entries past the daily cap.</param>
/// <param name="Process">Entries past the process cap.</param>
/// <param name="BufferFull">Entries refused because the buffer was full.</param>
/// <param name="RateLimited">Requests answered <c>429</c> <c>rate_limit.exceeded</c>.</param>
public sealed record TenantLogDrops(long Api, long Guest, long Functions, long Day, long Process, long BufferFull, long RateLimited)
{
    /// <summary>Whether anything was lost or collapsed.</summary>
    public bool Any => Api + Guest + Functions + Day + Process + BufferFull + RateLimited > 0;
}

/// <summary>
/// One tenant log entry (spec 0065). Built only by <see cref="Request"/>, <see cref="FunctionLine"/>, <see cref="RunEnded"/>,
/// <see cref="PushDeploy"/>, the <c>Site</c> builders of spec 0082 and <see cref="DropNotice"/>, each from typed values: no builder takes an exception, a problem detail, a header, a query,
/// a body, a path as sent, an address or a log message of Orvano's own (AC-3). Every text is cleaned of U+0000 and lone
/// surrogates and cut on a code point boundary (AC-8). Credential patterns are blanked by the writer before storing (AC-4).
/// </summary>
public sealed class TenantLogEntry
{
    /// <summary>The longest message kept, in UTF-8 bytes.</summary>
    public const int MaxMessageBytes = 8 * 1024;

    /// <summary>The longest <see cref="FieldsJson"/> kept, in UTF-8 bytes; past it the fields are dropped.</summary>
    public const int MaxFieldsBytes = 4 * 1024;

    /// <summary>The log search, which writes no entry of its own, so a follow loop does not feed itself.</summary>
    public const string SelfOperation = "log.list";

    /// <summary>The request explanation (spec 0067), which writes no entry of its own either.</summary>
    public const string ExplainOperation = "log.explain";

    /// <summary>Whether <paramref name="operation"/> reads the stream and so writes no entry of its own.</summary>
    public static bool ReadsStream(string? operation) => operation is SelfOperation or ExplainOperation;

    private TenantLogEntry(ProjectId projectId, DateTimeOffset at, TenantLogService service, TenantLogLevel level, string message)
    {
        ProjectId = projectId;
        At = at.ToUniversalTime();
        Service = service;
        Level = level;
        Message = Clean(message, MaxMessageBytes);
    }

    /// <summary>The project.</summary>
    public ProjectId ProjectId { get; }

    /// <summary>When it happened.</summary>
    public DateTimeOffset At { get; }

    /// <summary>The service.</summary>
    public TenantLogService Service { get; }

    /// <summary>The level.</summary>
    public TenantLogLevel Level { get; }

    /// <summary>The message.</summary>
    public string Message { get; }

    /// <summary>The request ID, if any.</summary>
    public RequestId? RequestId { get; private init; }

    /// <summary>A structured line's other fields as a JSON object, or null.</summary>
    public string? FieldsJson { get; private init; }

    /// <summary>The HTTP method (api).</summary>
    public string? Method { get; private init; }

    /// <summary>The route template (api).</summary>
    public string? Route { get; private init; }

    /// <summary>The operation name (api on <c>/v1</c>).</summary>
    public string? Operation { get; private init; }

    /// <summary>The HTTP status (api), or the function's status of an <c>ok</c> run end.</summary>
    public int? Status { get; private init; }

    /// <summary>How long it took (api, run end).</summary>
    public long? DurationMs { get; private init; }

    /// <summary>The problem code (api).</summary>
    public string? ErrorCode { get; private init; }

    /// <summary>The caller's type, if a caller was set.</summary>
    public ActorType? ActorType { get; private init; }

    /// <summary>The caller's ID, if it has one.</summary>
    public Guid? ActorId { get; private init; }

    /// <summary>The function (functions).</summary>
    public FunctionId? FunctionId { get; private init; }

    /// <summary>The run (functions).</summary>
    public RunId? RunId { get; private init; }

    /// <summary><c>stdout</c> or <c>stderr</c> (a function line).</summary>
    public string? Stream { get; private init; }

    /// <summary>The run's outcome (run end).</summary>
    public string? Outcome { get; private init; }

    /// <summary>An entry with <see cref="FieldsJson"/> replaced (the writer's redaction); the rest unchanged.</summary>
    public TenantLogEntry WithText(string message, string? fieldsJson) => new(ProjectId, At, Service, Level, message)
    {
        RequestId = RequestId,
        FieldsJson = fieldsJson is null ? null : CleanFields(fieldsJson),
        Method = Method,
        Route = Route,
        Operation = Operation,
        Status = Status,
        DurationMs = DurationMs,
        ErrorCode = ErrorCode,
        ActorType = ActorType,
        ActorId = ActorId,
        FunctionId = FunctionId,
        RunId = RunId,
        Stream = Stream,
        Outcome = Outcome,
    };

    /// <summary>
    /// A request entry (AC-1): <c>"&lt;METHOD&gt; &lt;route&gt; &lt;status&gt; in &lt;ms&gt; ms"</c> plus the code, at level
    /// <c>error</c> for 500 and up, <c>warn</c> for 400 to 499, else <c>info</c>.
    /// </summary>
    public static TenantLogEntry Request(ProjectId projectId, DateTimeOffset at, RequestId requestId, string method, string route, string? operation,
        int status, long durationMs, string? errorCode, ActorType? actorType, Guid? actorId)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(route);
        var level = status >= 500 ? TenantLogLevel.Error : status >= 400 ? TenantLogLevel.Warn : TenantLogLevel.Info;
        var message = string.Create(CultureInfo.InvariantCulture, $"{method} {route} {status} in {durationMs} ms")
            + (errorCode is null ? "" : $" ({errorCode})");
        return new TenantLogEntry(projectId, at, TenantLogService.Api, level, message)
        {
            RequestId = requestId,
            Method = Clean(method, 16),
            Route = Clean(route, 512),
            Operation = operation is null ? null : Clean(operation, 128),
            Status = status,
            DurationMs = Math.Max(0, durationMs),
            ErrorCode = errorCode is null ? null : Clean(errorCode, 128),
            ActorType = actorType,
            ActorId = actorType is Wire.ActorType.Anonymous or Wire.ActorType.System ? null : actorId,
        };
    }

    /// <summary>One line a function printed during a run (AC-2), already shaped and redacted by the run's own pass.</summary>
    public static TenantLogEntry FunctionLine(ProjectId projectId, FunctionId functionId, RunId runId, RequestId? requestId, ActorType? actorType, Guid? actorId,
        DateTimeOffset at, string stream, TenantLogLevel level, string message, JsonElement? fields)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(message);
        return new TenantLogEntry(projectId, at, TenantLogService.Functions, level, message)
        {
            RequestId = requestId,
            FieldsJson = fields is { ValueKind: JsonValueKind.Object } f ? CleanFields(f.GetRawText()) : null,
            ActorType = actorType,
            ActorId = actorType is Wire.ActorType.Anonymous or Wire.ActorType.System ? null : actorId,
            FunctionId = functionId,
            RunId = runId,
            Stream = stream is "stderr" ? "stderr" : "stdout",
        };
    }

    /// <summary>
    /// A run's end (AC-2): <c>"run &lt;run&gt; &lt;outcome&gt;"</c> with the status for <c>ok</c> or the duration otherwise,
    /// and the lines it dropped; <c>info</c> for <c>ok</c>, else <c>error</c>.
    /// </summary>
    public static TenantLogEntry RunEnded(ProjectId projectId, FunctionId functionId, RunId runId, RequestId? requestId, ActorType? actorType, Guid? actorId,
        DateTimeOffset at, string outcome, int? status, long durationMs, int logsDropped)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        var ok = outcome == "ok";
        var message = new StringBuilder(string.Create(CultureInfo.InvariantCulture, $"run {runId} {outcome}"));
        message.Append(ok && status is { } s ? string.Create(CultureInfo.InvariantCulture, $" with status {s}") : string.Create(CultureInfo.InvariantCulture, $" after {durationMs} ms"));
        if (logsDropped > 0)
        {
            message.Append(CultureInfo.InvariantCulture, $" ({logsDropped} lines dropped)");
        }

        return new TenantLogEntry(projectId, at, TenantLogService.Functions, ok ? TenantLogLevel.Info : TenantLogLevel.Error, message.ToString())
        {
            RequestId = requestId,
            Status = ok ? status : null,
            DurationMs = Math.Max(0, durationMs),
            ActorType = actorType,
            ActorId = actorType is Wire.ActorType.Anonymous or Wire.ActorType.System ? null : actorId,
            FunctionId = functionId,
            RunId = runId,
            Outcome = Clean(outcome, 32),
        };
    }

    /// <summary>
    /// One push outcome for a linked function (spec 0066, AC-18): service <c>functions</c>, the function, and the fields
    /// <c>repository</c>, <c>branch</c>, <c>commit</c>, <c>outcome</c> and <c>reason</c>; level <c>error</c> for a failed
    /// build, <c>info</c> otherwise. Every value is a name GitHub or Orvano gave, never a token or URL.
    /// </summary>
    public static TenantLogEntry PushDeploy(ProjectId projectId, FunctionId functionId, DateTimeOffset at, string repository, string branch, string commit,
        string outcome, string? reason)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(branch);
        ArgumentNullException.ThrowIfNull(commit);
        ArgumentNullException.ThrowIfNull(outcome);
        var shortCommit = commit.Length > 12 ? commit[..12] : commit;
        var message = reason is null
            ? $"push of {shortCommit} to {branch} of {repository}: {outcome}"
            : $"push of {shortCommit} to {branch} of {repository}: {outcome} ({reason})";
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("repository", repository);
            json.WriteString("branch", branch);
            json.WriteString("commit", commit);
            json.WriteString("outcome", outcome);
            if (reason is null)
            {
                json.WriteNull("reason");
            }
            else
            {
                json.WriteString("reason", reason);
            }

            json.WriteEndObject();
        }

        return new TenantLogEntry(projectId, at, TenantLogService.Functions, outcome == "failed" ? TenantLogLevel.Error : TenantLogLevel.Info, message)
        {
            FunctionId = functionId,
            Outcome = Clean(outcome, 32),
            FieldsJson = CleanFields(Encoding.UTF8.GetString(buffer.ToArray())),
        };
    }

    /// <summary>
    /// The outcome of one push or pull request event for one linked site (spec 0087, AC-19): service <c>sites</c>, the fields
    /// <c>site</c>, <c>repository</c>, <c>branch</c>, <c>commit</c>, <c>pull_request</c>, <c>outcome</c> and <c>reason</c>;
    /// level <c>error</c> for a failed deployment, <c>warn</c> for a comment that could not be posted, <c>info</c> otherwise.
    /// Every value is a name GitHub or Orvano gave, never a token, URL or comment text.
    /// </summary>
    public static TenantLogEntry SitePush(ProjectId projectId, DateTimeOffset at, string site, string repository, string branch, string? commit, int? pullRequest,
        string outcome, string? reason)
    {
        ArgumentNullException.ThrowIfNull(site);
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(branch);
        ArgumentNullException.ThrowIfNull(outcome);
        var what = pullRequest is { } number
            ? string.Create(CultureInfo.InvariantCulture, $"pull request #{number} ({branch}) of {repository}")
            : commit is null
                ? $"deletion of {branch} of {repository}"
                : $"push of {(commit.Length > 12 ? commit[..12] : commit)} to {branch} of {repository}";
        var message = $"site {Clean(site, 64)}: {what}: {outcome}" + (reason is null ? "" : $" ({reason})");
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("site", site);
            json.WriteString("repository", repository);
            json.WriteString("branch", branch);
            WriteOrNull(json, "commit", commit);
            if (pullRequest is { } n)
            {
                json.WriteNumber("pull_request", n);
            }
            else
            {
                json.WriteNull("pull_request");
            }

            json.WriteString("outcome", outcome);
            WriteOrNull(json, "reason", reason);
            json.WriteEndObject();
        }

        var level = outcome switch
        {
            "failed" => TenantLogLevel.Error,
            "comment_forbidden" or "comment_not_found" or "alias_cap" or "label_taken" => TenantLogLevel.Warn,
            _ => TenantLogLevel.Info,
        };
        return new TenantLogEntry(projectId, at, TenantLogService.Sites, level, message)
        {
            Outcome = Clean(outcome, 32),
            FieldsJson = CleanFields(Encoding.UTF8.GetString(buffer.ToArray())),
        };
    }

    private static void WriteOrNull(Utf8JsonWriter json, string name, string? value)
    {
        if (value is null)
        {
            json.WriteNull(name);
        }
        else
        {
            json.WriteString(name, value);
        }
    }

    /// <summary>
    /// One line a site instance printed (spec 0082, AC-12): service <c>sites</c>, <c>info</c> for stdout and <c>warn</c> for
    /// stderr, with the fields <c>site</c>, <c>deployment</c>, <c>environment</c>, <c>instance</c> and <c>stream</c>.
    /// </summary>
    public static TenantLogEntry SiteLine(ProjectId projectId, DateTimeOffset at, string site, SiteDeploymentId deploymentId, bool production, string instance,
        string stream, string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var error = stream is "stderr";
        return new TenantLogEntry(projectId, at, TenantLogService.Sites, error ? TenantLogLevel.Warn : TenantLogLevel.Info, message)
        {
            Stream = error ? "stderr" : "stdout",
            FieldsJson = SiteFields(site, deploymentId, production, instance, error ? "stderr" : "stdout"),
        };
    }

    /// <summary>
    /// An instance's start (spec 0082, AC-12): <c>"instance &lt;id&gt; started in &lt;ms&gt; ms"</c>, level <c>info</c>.
    /// </summary>
    public static TenantLogEntry SiteInstanceStarted(ProjectId projectId, DateTimeOffset at, string site, SiteDeploymentId deploymentId, bool production,
        string instance, long? startMs)
    {
        var message = startMs is { } ms
            ? string.Create(CultureInfo.InvariantCulture, $"instance {Clean(instance, 64)} started in {Math.Max(0, ms)} ms")
            : $"instance {Clean(instance, 64)} started";
        return new TenantLogEntry(projectId, at, TenantLogService.Sites, TenantLogLevel.Info, message)
        {
            DurationMs = startMs is { } d ? Math.Max(0, d) : null,
            FieldsJson = SiteFields(site, deploymentId, production, instance, "lifecycle"),
        };
    }

    /// <summary>
    /// An instance's stop (spec 0082, AC-12): <c>"instance &lt;id&gt; stopped: &lt;reason&gt;"</c>, level <c>error</c> for
    /// <c>crashed</c>, <c>out_of_memory</c> and <c>unresponsive</c>, else <c>info</c>.
    /// </summary>
    public static TenantLogEntry SiteInstanceStopped(ProjectId projectId, DateTimeOffset at, string site, SiteDeploymentId deploymentId, bool production,
        string instance, string reason)
    {
        ArgumentNullException.ThrowIfNull(reason);
        var known = reason is "idle" or "evicted" or "drained" or "crashed" or "out_of_memory" or "unresponsive" or "purged" ? reason : "stopped";
        var level = known is "crashed" or "out_of_memory" or "unresponsive" ? TenantLogLevel.Error : TenantLogLevel.Info;
        return new TenantLogEntry(projectId, at, TenantLogService.Sites, level, $"instance {Clean(instance, 64)} stopped: {known}")
        {
            Outcome = known,
            FieldsJson = SiteFields(site, deploymentId, production, instance, "lifecycle"),
        };
    }

    /// <summary>
    /// A Next.js build's end (spec 0082, AC-7): <c>"build of deployment &lt;id&gt; succeeded in &lt;s&gt; s"</c> at <c>info</c>, or
    /// <c>"build of deployment &lt;id&gt; failed: &lt;reason&gt;"</c> at <c>error</c>; the field <c>site</c>.
    /// </summary>
    public static TenantLogEntry SiteBuildEnded(ProjectId projectId, DateTimeOffset at, string site, SiteDeploymentId deploymentId, string? failureReason,
        long? durationMs)
    {
        var message = failureReason is null
            ? string.Create(CultureInfo.InvariantCulture, $"build of deployment {deploymentId} succeeded in {Math.Max(0, durationMs ?? 0) / 1000.0:0.#} s")
            : $"build of deployment {deploymentId} failed: {Clean(failureReason, 64)}";
        return new TenantLogEntry(projectId, at, TenantLogService.Sites, failureReason is null ? TenantLogLevel.Info : TenantLogLevel.Error, message)
        {
            DurationMs = durationMs is { } d ? Math.Max(0, d) : null,
            Outcome = failureReason is null ? "succeeded" : "failed",
            FieldsJson = SiteFields(site, deploymentId, null, null, null),
        };
    }

    /// <summary>
    /// A serving notice about one site (spec 0082, AC-10 and AC-11), level <c>warn</c>: <c>count</c> cookies set for another
    /// host or an Orvano name and dropped, or the env and secret <paramref name="names"/> left out because they are reserved.
    /// Names only, never a value.
    /// </summary>
    public static TenantLogEntry SiteServingNotice(ProjectId projectId, DateTimeOffset at, string site, long cookiesDropped, IReadOnlyCollection<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        var parts = new List<string>();
        if (cookiesDropped > 0)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{cookiesDropped:N0} cookies set for another host or an Orvano name were dropped"));
        }

        if (names.Count > 0)
        {
            parts.Add("reserved env or secret names were left out: " + string.Join(", ", names.Order(StringComparer.Ordinal)));
        }

        return new TenantLogEntry(projectId, at, TenantLogService.Sites, TenantLogLevel.Warn, $"site {Clean(site, 64)}: " + string.Join("; ", parts))
        {
            FieldsJson = SiteFields(site, null, null, null, null),
        };
    }

    /// <summary>The site output lines the executor's buffer dropped for a project (spec 0082, AC-12), level <c>warn</c>.</summary>
    public static TenantLogEntry SiteLinesDropped(ProjectId projectId, DateTimeOffset at, long count) =>
        new(projectId, at, TenantLogService.Sites, TenantLogLevel.Warn, string.Create(CultureInfo.InvariantCulture, $"{count:N0} lines of site output dropped"));

    private static string SiteFields(string site, SiteDeploymentId? deploymentId, bool? production, string? instance, string? stream)
    {
        ArgumentNullException.ThrowIfNull(site);
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("site", site);
            if (deploymentId is { } deployment)
            {
                json.WriteString("deployment", deployment.ToString());
            }

            if (production is { } p)
            {
                json.WriteString("environment", p ? "production" : "preview");
            }

            if (instance is not null)
            {
                json.WriteString("instance", instance);
            }

            if (stream is not null)
            {
                json.WriteString("stream", stream);
            }

            json.WriteEndObject();
        }

        return CleanFields(Encoding.UTF8.GetString(buffer.ToArray()))!;
    }

    /// <summary>A notice of what a project lost in a window (AC-9): service <c>logs</c>, level <c>warn</c>.</summary>
    public static TenantLogEntry DropNotice(ProjectId projectId, DateTimeOffset at, TenantLogDrops drops, int apiLimit, int guestLimit, int functionsLimit,
        int dayLimit)
    {
        ArgumentNullException.ThrowIfNull(drops);
        var parts = new List<string>();
        void Add(long count, string text)
        {
            if (count > 0)
            {
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"{count:N0} {text}"));
            }
        }

        Add(drops.Api, string.Create(CultureInfo.InvariantCulture, $"api entries over this project's limit of {apiLimit:N0} a minute"));
        Add(drops.Guest, string.Create(CultureInfo.InvariantCulture, $"api entries of guests over their limit of {guestLimit:N0} a minute"));
        Add(drops.Functions, string.Create(CultureInfo.InvariantCulture, $"functions entries over this project's limit of {functionsLimit:N0} a minute"));
        Add(drops.Day, string.Create(CultureInfo.InvariantCulture, $"entries over this project's limit of {dayLimit:N0} a day"));
        Add(drops.Process, "entries over this server's limit a minute");
        Add(drops.BufferFull, "entries while this server's log buffer was full");
        var message = parts.Count > 0 ? "Dropped " + string.Join("; ", parts) : "";
        if (drops.RateLimited > 0)
        {
            message += (message.Length > 0 ? "; " : "") + string.Create(CultureInfo.InvariantCulture, $"{drops.RateLimited:N0} requests were refused with rate_limit.exceeded");
        }

        return new TenantLogEntry(projectId, at, TenantLogService.Logs, TenantLogLevel.Warn, message);
    }

    // AC-8: no U+0000 (text and jsonb refuse it), no lone surrogate (UTF-8 cannot encode it), at most max bytes on a code
    // point boundary, with an ellipsis when cut.
    private static string Clean(string text, int maxBytes)
    {
        var builder = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\0')
            {
                continue;
            }

            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                builder.Append(c).Append(text[i + 1]);
                i++;
            }
            else
            {
                builder.Append(char.IsSurrogate(c) ? '\uFFFD' : c);
            }
        }

        var clean = builder.ToString();
        if (Encoding.UTF8.GetByteCount(clean) <= maxBytes)
        {
            return clean;
        }

        // Cut on a code point boundary, leaving room for the ellipsis (3 bytes).
        var bytes = 0;
        var end = 0;
        while (end < clean.Length)
        {
            var width = char.IsHighSurrogate(clean[end]) ? 2 : 1;
            var size = Encoding.UTF8.GetByteCount(clean.AsSpan(end, width));
            if (bytes + size > maxBytes - 3)
            {
                break;
            }

            bytes += size;
            end += width;
        }

        return string.Concat(clean.AsSpan(0, end), "…");
    }

    private static string? CleanFields(string json)
    {
        // A JSON escaped U+0000 is refused by jsonb, as is an escaped lone surrogate; write the decoded object again without them.
        // Never cut the escape out of the JSON text: in "\\u0000" its backslash belongs to the one before it.
        var text = json;
        if (text.Contains("\\u0000", StringComparison.Ordinal) || text.Contains("\\ud8", StringComparison.OrdinalIgnoreCase) || text.Contains("\\ud9", StringComparison.OrdinalIgnoreCase)
            || text.Contains("\\uda", StringComparison.OrdinalIgnoreCase) || text.Contains("\\udb", StringComparison.OrdinalIgnoreCase)
            || text.Contains("\\udc", StringComparison.OrdinalIgnoreCase) || text.Contains("\\udd", StringComparison.OrdinalIgnoreCase)
            || text.Contains("\\ude", StringComparison.OrdinalIgnoreCase) || text.Contains("\\udf", StringComparison.OrdinalIgnoreCase))
        {
            text = Reencode(text);
            if (text is null)
            {
                return null;
            }
        }

        return Encoding.UTF8.GetByteCount(text) > MaxFieldsBytes ? null : text;
    }

    // Parses and writes the object again; lone surrogates decode to U+FFFD.
    private static string? Reencode(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                Write(writer, document.RootElement);
            }

            return Encoding.UTF8.GetString(stream.ToArray());
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static void Write(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject())
                {
                    writer.WritePropertyName(Clean(property.Name, MaxFieldsBytes));
                    Write(writer, property.Value);
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    Write(writer, item);
                }

                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                writer.WriteStringValue(Clean(element.GetString() ?? "", MaxFieldsBytes));
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }
}
