namespace Orvano.Sdk;

/// <summary>Whether <c>Orvano-Project</c> applies to a call.</summary>
internal enum ProjectScope
{
    None,
    Optional,
    Required,
}

/// <summary>
/// One call, as a generated method describes it (spec 0015, "The seam"; spec 0073). Every generated method describes
/// its call as one <see cref="ApiCall"/> and hands it to <see cref="ITransport.SendAsync"/>. Change it only through an
/// amendment to spec 0073: the generator's C# templates depend on it.
/// </summary>
/// <param name="Operation">The operation ID, such as <c>user.create</c>.</param>
/// <param name="Method">The HTTP method.</param>
/// <param name="Path">The path with its IDs already escaped.</param>
internal sealed record ApiCall(string Operation, HttpMethod Method, string Path)
{
    /// <summary>Query parameters by wire name, in order. A parameter left out is not in the list.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Query { get; init; } = [];

    /// <summary>Operation header parameters only, by their exact header name.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Headers { get; init; } = [];

    /// <summary>The JSON body as UTF-8 bytes, or null for none.</summary>
    public byte[]? Body { get; init; }

    /// <summary>A <c>multipart/form-data</c> body (spec 0041), or null for none. A call has a body or a form, never both.</summary>
    public OrvanoForm? Form { get; init; }

    /// <summary>False means the call must work with no credential.</summary>
    public bool Authenticated { get; init; } = true;

    /// <summary>Whether <c>Orvano-Project</c> applies.</summary>
    public ProjectScope ProjectScope { get; init; }

    /// <summary>The call accepts <c>Idempotency-Key</c>: the transport sends <see cref="IdempotencyKey"/> or makes one.</summary>
    public bool Idempotent { get; init; }

    /// <summary>The caller's idempotency key, or null to let the transport make one.</summary>
    public string? IdempotencyKey { get; init; }

    /// <summary>Send <c>Orvano-Dry-Run: true</c> and no idempotency key.</summary>
    public bool DryRun { get; init; }

    /// <summary>The answer holds a secret: never log or cache it.</summary>
    public bool SecretResponse { get; init; }

    /// <summary>A success answer is the bytes (spec 0041), whatever their type.</summary>
    public bool BinaryAnswer { get; init; }
}

/// <summary>A success answer: its status and body bytes (empty for <c>202</c>, <c>204</c> or no body).</summary>
/// <param name="Status">The HTTP status.</param>
/// <param name="Body">The body bytes.</param>
/// <param name="RequestId">The answer's <c>Orvano-Request-Id</c>, for the exception when the body cannot be decoded.</param>
internal readonly record struct ApiAnswer(int Status, byte[] Body, string? RequestId = null);

/// <summary>Sends calls (spec 0073, "The seam"). <see cref="HttpTransport"/> implements it; the tests fake it.</summary>
internal interface ITransport
{
    /// <summary>Sends one call with its retries and answers its success, or throws an <see cref="OrvanoException"/>.</summary>
    Task<ApiAnswer> SendAsync(ApiCall call, CancellationToken cancellationToken);
}
