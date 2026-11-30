namespace Orvano.Wire.Errors;

/// <summary>The platform error codes every endpoint can answer with (spec 0006, "Errors").</summary>
public static class PlatformErrors
{
    /// <summary>JSON that does not parse, a missing body, or a route, query or header value of the wrong type.</summary>
    public static readonly ErrorDefinition RequestInvalid = new("request.invalid", 400, "Invalid request",
        "Check the route, query string and body against the API reference.");

    /// <summary>The body has a field the endpoint does not know.</summary>
    public static readonly ErrorDefinition RequestUnknownField = new("request.unknown_field", 400, "Unknown field",
        "Remove the fields listed in errors.");

    /// <summary>One or more fields break a rule.</summary>
    public static readonly ErrorDefinition ValidationFailed = new("request.validation_failed", 400, "Validation failed",
        "Fix every entry in errors and send the request again.");

    /// <summary>The body arrived too slowly.</summary>
    public static readonly ErrorDefinition RequestTimeout = new("request.timeout", 408, "Request timeout",
        "Send the whole body without long pauses.");

    /// <summary>The body is over the limit.</summary>
    public static readonly ErrorDefinition RequestTooLarge = new("request.too_large", 413, "Request too large",
        "Send a smaller body. JSON bodies are limited to 1 MiB unless the server sets Api:MaxJsonBodyBytes.");

    /// <summary>The body is not JSON.</summary>
    public static readonly ErrorDefinition UnsupportedMediaType = new("request.unsupported_media_type", 415, "Unsupported media type",
        "Send the body as JSON with Content-Type: application/json.");

    /// <summary>No route matches the path.</summary>
    public static readonly ErrorDefinition RouteNotFound = new("route.not_found", 404, "Route not found",
        "Check the method and path against the API reference. Every API path starts with /v1/.");

    /// <summary>The path exists, the method does not.</summary>
    public static readonly ErrorDefinition MethodNotAllowed = new("route.method_not_allowed", 405, "Method not allowed",
        "Use one of the methods in the Allow header.");

    /// <summary>The call needs a signed in caller.</summary>
    public static readonly ErrorDefinition AuthRequired = new("auth.required", 401, "Sign in required",
        "Send a valid token or key in the Authorization header.");

    /// <summary>The caller may not do this.</summary>
    public static readonly ErrorDefinition AuthForbidden = new("auth.forbidden", 403, "Not allowed",
        "Use a caller with the rights this call needs.");

    /// <summary>A value that is no valid ID of the expected kind.</summary>
    public static readonly ErrorDefinition IdInvalid = new("id.invalid", 400, "Invalid ID",
        "An ID is a lowercase prefix, an underscore and 26 lowercase letters and digits.");

    /// <summary>A valid ID of another kind than the one expected.</summary>
    public static readonly ErrorDefinition IdWrongType = new("id.wrong_type", 400, "Wrong kind of ID",
        "Send the ID with the prefix the field expects.");

    /// <summary><c>limit</c> is not a whole number from 1 to 200.</summary>
    public static readonly ErrorDefinition PaginationLimitInvalid = new("pagination.limit_invalid", 400, "Invalid limit",
        "Send limit as a whole number from 1 to 200, or leave it out for 50.");

    /// <summary>The cursor does not decode or belongs to another query.</summary>
    public static readonly ErrorDefinition PaginationCursorInvalid = new("pagination.cursor_invalid", 400, "Invalid cursor",
        "Start again without cursor.");

    /// <summary>The key is empty, too long, not visible ASCII, or sent twice.</summary>
    public static readonly ErrorDefinition IdempotencyKeyInvalid = new("idempotency.key_invalid", 400, "Invalid idempotency key",
        "Send one Idempotency-Key of 1 to 255 visible ASCII characters, such as a UUID.");

    /// <summary>The same key was used for a different request.</summary>
    public static readonly ErrorDefinition IdempotencyKeyReused = new("idempotency.key_reused", 422, "Idempotency key reused",
        "Use a new key for a different request. Reuse a key only to retry the very same request.");

    /// <summary>The first request with this key is still running.</summary>
    public static readonly ErrorDefinition IdempotencyInProgress = new("idempotency.in_progress", 409, "Request in progress",
        "Wait for the first request to finish, then retry with the same key.");

    /// <summary>The first request made its change, but no body can be replayed.</summary>
    public static readonly ErrorDefinition IdempotencyResponseUnavailable = new("idempotency.response_unavailable", 409, "Response not available",
        "Read the resource to see the result. Do not send the change again with a new key.");

    /// <summary>The dry run header is not <c>true</c> or <c>false</c>.</summary>
    public static readonly ErrorDefinition DryRunInvalid = new("dry_run.invalid", 400, "Invalid dry run header",
        "Send Orvano-Dry-Run: true for a dry run, or leave the header out.");

    /// <summary>The caller is over its limit.</summary>
    public static readonly ErrorDefinition RateLimitExceeded = new("rate_limit.exceeded", 429, "Too many requests",
        "Wait for the number of seconds in Retry-After, then send the request again.");

    /// <summary>The server cannot answer right now, such as while its database starts.</summary>
    public static readonly ErrorDefinition ServiceUnavailable = new("service.unavailable", 503, "Service unavailable",
        "Retry the request in a few seconds.");

    /// <summary>Anything unhandled.</summary>
    public static readonly ErrorDefinition InternalError = new("internal.error", 500, "Internal error",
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
