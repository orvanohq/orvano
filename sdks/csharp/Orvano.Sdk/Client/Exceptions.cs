namespace Orvano.Sdk;

/// <summary>Every failure of an Orvano call (spec 0073, AC-8). Cancellation throws <see cref="OperationCanceledException"/> instead.</summary>
public abstract class OrvanoException : Exception
{
    private protected OrvanoException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>One field the server refused, from the problem's <c>errors</c> list.</summary>
/// <param name="In">Where the field travelled: <c>body</c>, <c>query</c>, <c>path</c> or <c>header</c>.</param>
/// <param name="Field">The field's wire name.</param>
/// <param name="Code">Why, such as <c>required</c> or <c>invalid_value</c>.</param>
/// <param name="Detail">A sentence for people.</param>
public sealed record OrvanoFieldError(string In, string Field, string Code, string Detail);

/// <summary>
/// The server refused the call with a problem (<c>application/problem+json</c>): branch on <see cref="Code"/>, which
/// is stable. The codes are in <see cref="OrvanoErrorCodes"/>.
/// </summary>
public sealed class OrvanoApiException : OrvanoException
{
    internal OrvanoApiException(
        int status,
        string code,
        string? title,
        string? detail,
        string? hint,
        string? docsUrl,
        string? requestId,
        IReadOnlyList<OrvanoFieldError> fieldErrors,
        TimeSpan? retryAfter)
        : base(MessageOf(status, code, title, detail))
    {
        Status = status;
        Code = code;
        Title = title;
        Detail = detail;
        Hint = hint;
        DocsUrl = docsUrl;
        RequestId = requestId;
        FieldErrors = fieldErrors;
        RetryAfter = retryAfter;
    }

    /// <summary>The HTTP status.</summary>
    public int Status { get; }

    /// <summary>The stable error code, such as <c>auth.scope_required</c>.</summary>
    public string Code { get; }

    /// <summary>A short summary for people.</summary>
    public string? Title { get; }

    /// <summary>What went wrong in this call.</summary>
    public string? Detail { get; }

    /// <summary>What to do about it.</summary>
    public string? Hint { get; }

    /// <summary>The docs page about this error.</summary>
    public string? DocsUrl { get; }

    /// <summary>The request ID, for support and the logs.</summary>
    public string? RequestId { get; }

    /// <summary>The refused fields, for <c>request.validation_failed</c>.</summary>
    public IReadOnlyList<OrvanoFieldError> FieldErrors { get; }

    /// <summary>How long the server asked you to wait, from <c>Retry-After</c>.</summary>
    public TimeSpan? RetryAfter { get; }

    private static string MessageOf(int status, string code, string? title, string? detail)
    {
        var text = string.Join(' ', new[] { title, detail }.Where(t => !string.IsNullOrWhiteSpace(t)));
        return text.Length == 0 ? $"{code} ({status})" : $"{code} ({status}): {text}";
    }
}

/// <summary>The server answered with something the SDK cannot read: a failure with no problem, or a success it cannot decode.</summary>
public sealed class OrvanoResponseException : OrvanoException
{
    internal OrvanoResponseException(int status, string? requestId, Exception? innerException = null)
        : base(status is >= 200 and < 300
            ? $"The answer ({status}) could not be read."
            : $"The server answered {status} with no problem details.", innerException)
    {
        Status = status;
        RequestId = requestId;
    }

    /// <summary>The HTTP status.</summary>
    public int Status { get; }

    /// <summary>The request ID, when the answer carried one.</summary>
    public string? RequestId { get; }

    /// <summary>The answer's <c>Retry-After</c>, for the retry wait.</summary>
    internal TimeSpan? RetryAfter { get; init; }
}

/// <summary>No whole answer came: the connection failed, a success broke off, or the attempt passed its timeout.</summary>
public sealed class OrvanoNetworkException : OrvanoException
{
    internal OrvanoNetworkException(bool isTimeout, Exception? innerException)
        : base(isTimeout ? "The call timed out with no answer." : "The call reached no server.", innerException)
    {
        IsTimeout = isTimeout;
    }

    internal OrvanoNetworkException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Whether the attempt passed its timeout.</summary>
    public bool IsTimeout { get; }
}
