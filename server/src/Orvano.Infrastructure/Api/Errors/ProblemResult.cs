using Microsoft.AspNetCore.Http;
using Orvano.Wire.Errors;

namespace Orvano.Infrastructure.Api.Errors;

/// <summary>An endpoint's failure as an <see cref="IResult"/>: written by <see cref="ProblemWriter"/>.</summary>
public sealed class ProblemResult : IResult, IStatusCodeHttpResult
{
    internal ProblemResult(ErrorDefinition definition, string detail, string? hint, IReadOnlyList<FieldError>? errors, IReadOnlyDictionary<string, string>? headers)
    {
        Definition = definition;
        Detail = detail;
        Hint = hint;
        Errors = errors;
        Headers = headers;
    }

    public ErrorDefinition Definition { get; }

    public string Detail { get; }

    public string? Hint { get; }

    public IReadOnlyList<FieldError>? Errors { get; }

    public IReadOnlyDictionary<string, string>? Headers { get; }

    int? IStatusCodeHttpResult.StatusCode => Definition.Status;

    /// <summary>The same problem with an extra response header, such as <c>Retry-After</c>.</summary>
    public ProblemResult WithHeader(string name, string value)
    {
        var headers = new Dictionary<string, string>(Headers ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase) { [name] = value };
        return new ProblemResult(Definition, Detail, Hint, Errors, headers);
    }

    public Task ExecuteAsync(HttpContext httpContext) =>
        ProblemWriter.For(httpContext).WriteAsync(httpContext, Definition, Detail, Hint, Errors, Headers);
}

/// <summary>A failure raised by code that cannot return a <see cref="ProblemResult"/>. Ends in the same writer.</summary>
public sealed class ApiException : Exception
{
    public ApiException(ErrorDefinition definition, string detail, string? hint = null, IReadOnlyList<FieldError>? errors = null, IReadOnlyDictionary<string, string>? headers = null)
        : base(detail)
    {
        ArgumentNullException.ThrowIfNull(definition);
        Definition = definition;
        Detail = detail;
        Hint = hint;
        Errors = errors;
        Headers = headers;
    }

    public ApiException()
        : this(PlatformErrors.InternalError, ProblemWriter.InternalDetail)
    {
    }

    public ApiException(string message)
        : this(PlatformErrors.InternalError, message)
    {
    }

    public ApiException(string message, Exception innerException)
        : base(message, innerException)
    {
        Definition = PlatformErrors.InternalError;
        Detail = ProblemWriter.InternalDetail;
    }

    public ErrorDefinition Definition { get; }

    public string Detail { get; }

    public string? Hint { get; }

    public IReadOnlyList<FieldError>? Errors { get; }

    public IReadOnlyDictionary<string, string>? Headers { get; }
}

/// <summary>Turns an <see cref="ErrorDefinition"/> into a response.</summary>
public static class ErrorDefinitionExtensions
{
    /// <summary>The problem for this definition. A null <paramref name="hint"/> means the definition's default.</summary>
    public static ProblemResult Problem(this ErrorDefinition definition, string detail, string? hint = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentException.ThrowIfNullOrWhiteSpace(detail);
        return new ProblemResult(definition, detail, hint, null, null);
    }

    /// <summary>
    /// The problem with a list of bad fields, such as <c>PlatformErrors.ValidationFailed.Problem(new FieldError(...))</c>
    /// for a field a value object refused.
    /// </summary>
    public static ProblemResult Problem(this ErrorDefinition definition, params FieldError[] errors)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(errors);
        return new ProblemResult(definition, FieldCountDetail(errors.Length), null, errors, null);
    }

    /// <summary>
    /// The problem with its own detail and hint and a list of entries, such as a Postgres refusal whose SQLSTATE rides in
    /// <c>errors[0].code</c> (spec 0039). A null <paramref name="hint"/> means the definition's default.
    /// </summary>
    public static ProblemResult Problem(this ErrorDefinition definition, string detail, string? hint, IReadOnlyList<FieldError> errors)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentException.ThrowIfNullOrWhiteSpace(detail);
        ArgumentNullException.ThrowIfNull(errors);
        return new ProblemResult(definition, detail, hint, errors, null);
    }

    internal static string FieldCountDetail(int count) =>
        count == 1 ? "1 field failed validation." : $"{count} fields failed validation.";
}
