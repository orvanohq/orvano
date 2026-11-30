namespace Orvano.Wire.Errors;

/// <summary>The platform error codes every endpoint can answer with (spec 0006, "Errors").</summary>
public static class PlatformErrors
{
    /// <summary>JSON that does not parse, a missing body, or a route, query or header value of the wrong type.</summary>
    public static readonly ErrorDefinition RequestInvalid = new("request.invalid", 400, "Invalid request",
        "The body is not valid JSON (the `detail` gives the line and position), the body is missing, or a route, query or header value has the wrong type.",
        "Check the route, query string and body against the API reference.");

    /// <summary>The body has a field the endpoint does not know.</summary>
    public static readonly ErrorDefinition RequestUnknownField = new("request.unknown_field", 400, "Unknown field",
        "The body has a field the endpoint does not know. Every unknown field is listed in `errors`, and the `hint` names the closest known field or lists the allowed ones.",
        "Remove the fields listed in errors.");

    /// <summary>One or more fields break a rule.</summary>
    public static readonly ErrorDefinition ValidationFailed = new("request.validation_failed", 400, "Validation failed",
        "One or more fields break a rule: a required field is missing, a field has the wrong type, or a value is too long, out of range or in the wrong format. Every failure is in `errors` at once.",
        "Fix every entry in errors and send the request again.");

    /// <summary>The body arrived too slowly.</summary>
    public static readonly ErrorDefinition RequestTimeout = new("request.timeout", 408, "Request timeout",
        "The body arrived too slowly. Send it again without long pauses.",
        "Send the whole body without long pauses.");

    /// <summary>The body is over the limit.</summary>
    public static readonly ErrorDefinition RequestTooLarge = new("request.too_large", 413, "Request too large",
        "The body is over the limit, 1 MiB by default.",
        "Send a smaller body. JSON bodies are limited to 1 MiB unless the server sets Api:MaxJsonBodyBytes.");

    /// <summary>The body is not JSON.</summary>
    public static readonly ErrorDefinition UnsupportedMediaType = new("request.unsupported_media_type", 415, "Unsupported media type",
        "The body is not JSON. Send `Content-Type: application/json`.",
        "Send the body as JSON with Content-Type: application/json.");

    /// <summary>No route matches the path.</summary>
    public static readonly ErrorDefinition RouteNotFound = new("route.not_found", 404, "Route not found",
        "No route matches the method and path. Every API path starts with `/v1/`.",
        "Check the method and path against the API reference. Every API path starts with /v1/.");

    /// <summary>The path exists, the method does not.</summary>
    public static readonly ErrorDefinition MethodNotAllowed = new("route.method_not_allowed", 405, "Method not allowed",
        "The path exists, but not with this method. The `Allow` header lists the methods it takes.",
        "Use one of the methods in the Allow header.");

    /// <summary>The call needs a signed in caller.</summary>
    public static readonly ErrorDefinition AuthRequired = new("auth.required", 401, "Sign in required",
        "The call needs a signed in caller. Send a token or key in the `Authorization` header.",
        "Send a valid token or key in the Authorization header.");

    /// <summary>The caller may not do this.</summary>
    public static readonly ErrorDefinition AuthForbidden = new("auth.forbidden", 403, "Not allowed",
        "The caller is signed in but may not do this.",
        "Use a caller with the rights this call needs.");

    /// <summary>A value that is no valid ID of the expected kind.</summary>
    public static readonly ErrorDefinition IdInvalid = new("id.invalid", 400, "Invalid ID",
        "The value is not an ID of the kind the field expects. See [IDs](/docs/concepts/ids/).",
        "An ID is a lowercase prefix, an underscore and 26 lowercase letters and digits.");

    /// <summary>A valid ID of another kind than the one expected.</summary>
    public static readonly ErrorDefinition IdWrongType = new("id.wrong_type", 400, "Wrong kind of ID",
        "The value is a valid ID of another kind, such as an API key ID where a project ID belongs.",
        "Send the ID with the prefix the field expects.");

    /// <summary><c>limit</c> is not a whole number from 1 to 200.</summary>
    public static readonly ErrorDefinition PaginationLimitInvalid = new("pagination.limit_invalid", 400, "Invalid limit",
        "`limit` is not a whole number from 1 to 200. See [pagination](/docs/api/pagination/).",
        "Send limit as a whole number from 1 to 200, or leave it out for 50.");

    /// <summary>The cursor does not decode or belongs to another query.</summary>
    public static readonly ErrorDefinition PaginationCursorInvalid = new("pagination.cursor_invalid", 400, "Invalid cursor",
        "The cursor does not decode, or it came from a different list query. Start again without `cursor`.",
        "Start again without cursor.");

    /// <summary>The key is empty, too long, not visible ASCII, or sent twice.</summary>
    public static readonly ErrorDefinition IdempotencyKeyInvalid = new("idempotency.key_invalid", 400, "Invalid idempotency key",
        "The `Idempotency-Key` is empty, longer than 255 characters, holds characters other than visible ASCII, or was sent twice. See [safe retries](/docs/api/idempotency/).",
        "Send one Idempotency-Key of 1 to 255 visible ASCII characters, such as a UUID.");

    /// <summary>The same key was used for a different request.</summary>
    public static readonly ErrorDefinition IdempotencyKeyReused = new("idempotency.key_reused", 422, "Idempotency key reused",
        "You used the key before for a different request. Use a new key for a new request.",
        "Use a new key for a different request. Reuse a key only to retry the very same request.");

    /// <summary>The first request with this key is still running.</summary>
    public static readonly ErrorDefinition IdempotencyInProgress = new("idempotency.in_progress", 409, "Request in progress",
        "The first request with this key is still running. Wait for `Retry-After` seconds and retry with the same key.",
        "Wait for the first request to finish, then retry with the same key.");

    /// <summary>The first request made its change, but no body can be replayed.</summary>
    public static readonly ErrorDefinition IdempotencyResponseUnavailable = new("idempotency.response_unavailable", 409, "Response not available",
        "The first request with this key made its change, but its answer cannot be replayed. Read the resource to see the result; do not send the change again with a new key.",
        "Read the resource to see the result. Do not send the change again with a new key.");

    /// <summary>The dry run header is not <c>true</c> or <c>false</c>.</summary>
    public static readonly ErrorDefinition DryRunInvalid = new("dry_run.invalid", 400, "Invalid dry run header",
        "`Orvano-Dry-Run` is not `true` or `false`. See [dry runs](/docs/api/dry-runs/).",
        "Send Orvano-Dry-Run: true for a dry run, or leave the header out.");

    /// <summary>The caller is over its limit.</summary>
    public static readonly ErrorDefinition RateLimitExceeded = new("rate_limit.exceeded", 429, "Too many requests",
        "You are over your limit. Wait for `Retry-After` seconds. See [rate limits](/docs/api/rate-limits/).",
        "Wait for the number of seconds in Retry-After, then send the request again.");

    /// <summary>The server cannot answer right now, such as while its database starts.</summary>
    public static readonly ErrorDefinition ServiceUnavailable = new("service.unavailable", 503, "Service unavailable",
        "The server cannot answer right now, for example while its database starts. Retry after `Retry-After` seconds.",
        "Retry the request in a few seconds.");

    /// <summary>Anything unhandled.</summary>
    public static readonly ErrorDefinition InternalError = new("internal.error", 500, "Internal error",
        "Something went wrong on the server. Retry; if it keeps failing, give the `request_id` to whoever runs the server.",
        "Retry the request. If it keeps failing, give the request_id to whoever runs this server.");

    /// <summary>Every platform definition, for registration and the docs anchor test.</summary>
    public static IReadOnlyList<ErrorDefinition> All { get; } =
    [
        RequestInvalid, RequestUnknownField, ValidationFailed, RequestTimeout, RequestTooLarge, UnsupportedMediaType,
        RouteNotFound, MethodNotAllowed, AuthRequired, AuthForbidden, IdInvalid, IdWrongType,
        PaginationLimitInvalid, PaginationCursorInvalid,
        IdempotencyKeyInvalid, IdempotencyKeyReused, IdempotencyInProgress, IdempotencyResponseUnavailable,
        DryRunInvalid, RateLimitExceeded, ServiceUnavailable, InternalError,
    ];
}
