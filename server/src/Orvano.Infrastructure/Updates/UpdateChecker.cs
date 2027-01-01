using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orvano.Wire.Versions;

namespace Orvano.Infrastructure.Updates;

/// <summary>The version the update check compares against: <see cref="Versions.OrvanoVersion.Current"/>, replaced only by tests.</summary>
internal sealed record UpdateCurrentVersion(string Value);

/// <summary>
/// The update check (spec 0095, AC-1 and AC-2): one <c>GET</c> of the release feed with three fixed headers and no
/// value about this server, then the newest release this server may move to. The result, the <c>ETag</c> and the last
/// error live in memory only, so nothing is stored and a restart checks again. Callers share one check that is going;
/// a request starts one at most once a minute.
/// </summary>
internal sealed partial class UpdateChecker(
    IHttpClientFactory clients,
    IOptions<UpdatesOptions> options,
    UpdateCurrentVersion current,
    TimeProvider time,
    ILogger<UpdateChecker> logger)
{
    public const string ClientName = "orvano-update-check";

    /// <summary>The largest answer read: 1 MiB.</summary>
    public const int MaxBody = 1 << 20;

    /// <summary>How long one request may take.</summary>
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    /// <summary>After this, a good result no longer counts (<c>stale</c>).</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromDays(7);

    /// <summary>The shortest time between two checks a request starts.</summary>
    public static readonly TimeSpan MinRequestGap = TimeSpan.FromMinutes(1);

    private readonly Lock _gate = new();
    private readonly ReleaseVersion? _running = ReleaseVersion.TryParse(current.Value);
    private Task? _check;
    private GoodCheck? _good;
    private string? _etag;
    private string? _lastError;
    private DateTimeOffset? _lastStarted;

    /// <summary>Whether this server sends requests at all: the check is on and it runs a release.</summary>
    public bool Sends => options.Value.CheckEnabled && _running is { IsDevelopment: false };

    /// <summary>
    /// The status, from a result younger than <paramref name="maxAge"/>, or after a check now (joined when one is going,
    /// skipped when a request started one less than a minute ago).
    /// </summary>
    public async Task<UpdateStatusReport> GetAsync(TimeSpan maxAge, CancellationToken cancellationToken)
    {
        if (!Sends)
        {
            return Report();
        }

        Task check;
        lock (_gate)
        {
            var now = time.GetUtcNow();
            if ((_good is { } good && now - good.CheckedAt < maxAge && maxAge > TimeSpan.Zero)
                || (_check is null && _lastStarted is { } started && now - started < MinRequestGap))
            {
                return Report();
            }

            check = _check ??= StartLocked();
        }

        await check.WaitAsync(cancellationToken).ConfigureAwait(false);
        return Report();
    }

    /// <summary>Checks now (or joins a check that is going), for the schedule; answers whether a good result came back.</summary>
    public async Task<bool> CheckNowAsync(CancellationToken cancellationToken)
    {
        Task check;
        lock (_gate)
        {
            check = _check ??= StartLocked();
        }

        await check.WaitAsync(cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            return _lastError is null;
        }
    }

    private Task StartLocked()
    {
        _lastStarted = time.GetUtcNow();

        // Task.Run keeps the request off the lock; no caller's token cancels a check the others share.
        return Task.Run(async () =>
        {
            try
            {
                await CheckAsync().ConfigureAwait(false);
            }
            finally
            {
                lock (_gate)
                {
                    _check = null;
                }
            }
        }, CancellationToken.None);
    }

    private async Task CheckAsync()
    {
        string? etag;
        lock (_gate)
        {
            etag = _good is null ? null : _etag;
        }

        var answer = await RequestAsync(etag).ConfigureAwait(false);
        lock (_gate)
        {
            var now = time.GetUtcNow();
            if (answer.Error is null)
            {
                _good = answer.NotModified ? _good! with { CheckedAt = now } : new GoodCheck(now, answer.Latest);
                _etag = answer.NotModified ? _etag : answer.ETag;
                _lastError = null;
                return;
            }

            _lastError = answer.Error;
        }

        if (answer.Status is { } status)
        {
            LogFailed(logger, answer.Error, status);
        }
        else
        {
            LogFailedNoAnswer(logger, answer.Error);
        }
    }

    /// <summary>One request's outcome: an error code or a good answer (a <c>304</c>, or the newest candidate and the <c>ETag</c>).</summary>
    private sealed record Answer(string? Error, int? Status, bool NotModified = false, Candidate? Latest = null, string? ETag = null);

    private async Task<Answer> RequestAsync(string? etag)
    {
        var http = clients.CreateClient(ClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, options.Value.Feed);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
        request.Headers.TryAddWithoutValidation("User-Agent", "orvano-update-check");
        if (etag is not null)
        {
            request.Headers.TryAddWithoutValidation("If-None-Match", etag);
        }

        using var timeout = new CancellationTokenSource(RequestTimeout, time);
        try
        {
            using var answer = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            var code = (int)answer.StatusCode;
            switch (answer.StatusCode)
            {
                case HttpStatusCode.NotModified when etag is not null:
                    return new Answer(null, code, NotModified: true);
                case HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests:
                    return new Answer(UpdateValues.RateLimited, code);
                case HttpStatusCode.NotFound:
                    return new Answer(UpdateValues.NotFound, code);
                case not HttpStatusCode.OK:
                    return new Answer(UpdateValues.BadAnswer, code);
            }

            if (answer.Content.Headers.ContentLength > MaxBody)
            {
                return new Answer(UpdateValues.BadAnswer, code);
            }

            var body = await ReadCappedAsync(answer.Content, timeout.Token).ConfigureAwait(false);
            if (body is null || Newest(body, _running!) is not { } newest)
            {
                return new Answer(UpdateValues.BadAnswer, code);
            }

            return new Answer(null, code, Latest: newest.Latest, ETag: answer.Headers.ETag?.ToString());
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException)
        {
            return new Answer(UpdateValues.Unreachable, null);
        }
    }

    private static async Task<byte[]?> ReadCappedAsync(HttpContent content, CancellationToken cancellationToken)
    {
        var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > MaxBody)
                {
                    return null;
                }

                buffer.Write(chunk, 0, read);
            }

            return buffer.ToArray();
        }
    }

    /// <summary>
    /// The newest candidate in a release list (AC-2): entries with <c>draft</c> false and a <c>tag_name</c> of <c>v</c>
    /// plus a version; stable ones, and prereleases too when <paramref name="running"/> is one. Null when the body is not
    /// a JSON array; <c>Latest</c> null when no entry is a candidate.
    /// </summary>
    internal static (Candidate? Latest, int Count)? Newest(byte[] body, ReleaseVersion running)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            Candidate? best = null;
            var count = 0;
            foreach (var entry in document.RootElement.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object
                    || !entry.TryGetProperty("draft", out var draft) || draft.ValueKind != JsonValueKind.False
                    || !entry.TryGetProperty("tag_name", out var tag) || tag.ValueKind != JsonValueKind.String
                    || tag.GetString() is not { Length: > 1 } name || name[0] != 'v' || !char.IsAsciiDigit(name[1])
                    || ReleaseVersion.TryParse(name[1..]) is not { } version
                    || (version.IsPrerelease && !running.IsPrerelease))
                {
                    continue;
                }

                count++;
                DateTimeOffset? published = entry.TryGetProperty("published_at", out var at) && at.ValueKind == JsonValueKind.String && at.TryGetDateTimeOffset(out var value)
                    ? value
                    : null;
                if (best is null || version > best.Version)
                {
                    best = new Candidate(version, published);
                }
            }

            return (best, count);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // Not JSON, or a string that is no valid text (an unpaired surrogate).
            return null;
        }
    }

    private UpdateStatusReport Report()
    {
        var settings = options.Value;
        var check = settings.CheckEnabled ? UpdateValues.On : UpdateValues.Off;
        if (!settings.CheckEnabled)
        {
            return Unknown(check, UpdateValues.CheckOff, null, null);
        }

        if (_running is not { IsDevelopment: false } running)
        {
            return Unknown(check, UpdateValues.NotARelease, null, null);
        }

        GoodCheck? good;
        string? error;
        lock (_gate)
        {
            good = _good;
            error = _lastError;
        }

        if (good is null)
        {
            return Unknown(check, error is null ? UpdateValues.NotCheckedYet : UpdateValues.CheckFailed, null, error);
        }

        if (time.GetUtcNow() - good.CheckedAt > StaleAfter)
        {
            return Unknown(check, UpdateValues.Stale, good.CheckedAt, error);
        }

        var latest = good.Latest;
        var available = latest is not null && latest.Version > running;
        return new UpdateStatusReport(current.Value, check, available ? UpdateValues.UpdateAvailable : UpdateValues.UpToDate, null, good.CheckedAt, error,
            latest is null ? null : UpdateRelease.Of(latest.Version, latest.PublishedAt),
            available ? [$"curl -fsSL https://get.orvano.dev | sudo sh -s -- --version {latest!.Version} --no-init", "sudo orvano server upgrade"] : []);
    }

    private UpdateStatusReport Unknown(string check, string reason, DateTimeOffset? checkedAt, string? error) =>
        new(current.Value, check, UpdateValues.Unknown, reason, checkedAt, error, null, []);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The update check failed: {Error} (status {Status}). The last good result is kept.")]
    private static partial void LogFailed(ILogger logger, string error, int status);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The update check failed: {Error} (no answer). The last good result is kept.")]
    private static partial void LogFailedNoAnswer(ILogger logger, string error);

    /// <summary>A release the server may move to.</summary>
    internal sealed record Candidate(ReleaseVersion Version, DateTimeOffset? PublishedAt);

    /// <summary>A good check: when it finished, and the newest candidate it found, if any.</summary>
    private sealed record GoodCheck(DateTimeOffset CheckedAt, Candidate? Latest);
}

/// <summary>
/// The update check's schedule (spec 0095, AC-1): the first check 1 to 10 minutes after start, then every
/// <c>Updates:Interval</c> give or take 10%, and after a failure again after <c>min(Interval, 1 hour)</c>. With the check
/// off or a development build it never runs.
/// </summary>
internal sealed class UpdateCheckSchedule(UpdateChecker checker, IOptions<UpdatesOptions> options, TimeProvider time) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!checker.Sends)
        {
            return;
        }

        try
        {
            await Task.Delay(TimeSpan.FromSeconds(Random.Shared.Next(60, 601)), time, stoppingToken).ConfigureAwait(false);
            while (!stoppingToken.IsCancellationRequested)
            {
                var good = await checker.CheckNowAsync(stoppingToken).ConfigureAwait(false);
                var interval = options.Value.Interval;
                var next = good
                    ? interval * (0.9 + (Random.Shared.NextDouble() * 0.2))
                    : interval < TimeSpan.FromHours(1) ? interval : TimeSpan.FromHours(1);
                await Task.Delay(next, time, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
