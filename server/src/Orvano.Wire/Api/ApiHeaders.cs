namespace Orvano.Wire.Api;

/// <summary>The HTTP header names the Orvano API reads and writes (spec 0006).</summary>
public static class ApiHeaders
{
    /// <summary>The request's ID, on every response. Always made by the server.</summary>
    public const string RequestId = "Orvano-Request-Id";

    /// <summary>A caller chosen label that makes a repeated changing request harmless.</summary>
    public const string IdempotencyKey = "Idempotency-Key";

    /// <summary><c>true</c> on a response replayed from an earlier request with the same key.</summary>
    public const string IdempotencyReplayed = "Idempotency-Replayed";

    /// <summary><c>true</c> asks for a dry run; the answer to a dry run carries it too.</summary>
    public const string DryRun = "Orvano-Dry-Run";

    /// <summary>The project a call acts in (feature 14).</summary>
    public const string Project = "Orvano-Project";

    /// <summary>The caller's limit in the current window.</summary>
    public const string RateLimitLimit = "RateLimit-Limit";

    /// <summary>Requests left in the current window.</summary>
    public const string RateLimitRemaining = "RateLimit-Remaining";

    /// <summary>Whole seconds until the current window ends.</summary>
    public const string RateLimitReset = "RateLimit-Reset";

    /// <summary>Whole seconds to wait before trying again.</summary>
    public const string RetryAfter = "Retry-After";

    /// <summary>The address of a created resource.</summary>
    public const string Location = "Location";

    /// <summary>The CSRF token of a console session, required on every change made with the session cookie (spec 0010).</summary>
    public const string Csrf = "Orvano-Csrf";

    /// <summary>An invite link's token, sent by the invite page to preview the invitation (spec 0011). Never logged.</summary>
    public const string InvitationToken = "Orvano-Invitation-Token";

    /// <summary>The console session cookie: host only, <c>Secure</c>, <c>HttpOnly</c>, <c>SameSite=Strict</c> (spec 0010).</summary>
    public const string SessionCookie = "__Host-orvano_session";

    /// <summary>
    /// A server key holding only <c>auth.forward_client_ip</c>, sent by a server rendered app beside
    /// <see cref="ClientIp"/> (spec 0026). Never logged.
    /// </summary>
    public const string ForwardingKey = "Orvano-Forwarding-Key";

    /// <summary>The end user's address (an IPv4 or IPv6 literal) a <see cref="ForwardingKey"/> vouches for (spec 0026).</summary>
    public const string ClientIp = "Orvano-Client-Ip";

    /// <summary>The W3C trace context header browser tracing libraries send.</summary>
    public const string TraceParent = "traceparent";

    /// <summary>The W3C trace state header that travels with <see cref="TraceParent"/>.</summary>
    public const string TraceState = "tracestate";

    /// <summary>The tus protocol version a resumable upload request sends and every tus answer carries (spec 0045).</summary>
    public const string TusResumable = "Tus-Resumable";

    /// <summary>The tus versions the server speaks, on a <c>412</c> (spec 0045).</summary>
    public const string TusVersion = "Tus-Version";

    /// <summary>A resumable upload's total size in bytes (spec 0045).</summary>
    public const string UploadLength = "Upload-Length";

    /// <summary>A resumable upload's metadata, tus form: comma separated <c>key base64value</c> pairs (spec 0045).</summary>
    public const string UploadMetadata = "Upload-Metadata";

    /// <summary>The bytes of a resumable upload stored so far, or where a chunk starts (spec 0045).</summary>
    public const string UploadOffset = "Upload-Offset";

    /// <summary>When an unfinished resumable upload expires, an RFC 9110 date (spec 0045).</summary>
    public const string UploadExpires = "Upload-Expires";

    /// <summary>The file a finished resumable upload became (spec 0045).</summary>
    public const string FileId = "Orvano-File-Id";

    /// <summary>The one tus version Orvano speaks.</summary>
    public const string TusProtocolVersion = "1.0.0";

    /// <summary>The request headers a browser may send across origins (CORS, spec 0012; the tus headers, spec 0045).</summary>
    public static IReadOnlyList<string> AllowedRequestHeaders { get; } =
        ["Authorization", "Content-Type", IdempotencyKey, DryRun, Project, TraceParent, TraceState, "Range", "If-None-Match",
            TusResumable, UploadLength, UploadMetadata, UploadOffset];

    /// <summary>The response headers a browser may read across origins (CORS, spec 0012; the tus headers, spec 0045).</summary>
    public static IReadOnlyList<string> ExposedResponseHeaders { get; } =
        [RequestId, RateLimitLimit, RateLimitRemaining, RateLimitReset, RetryAfter, Location, IdempotencyReplayed, DryRun,
            "Content-Disposition", "ETag", "Last-Modified", "Content-Range", "Accept-Ranges",
            TusResumable, TusVersion, UploadOffset, UploadLength, UploadExpires, FileId];
}
