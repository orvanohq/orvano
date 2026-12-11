using Microsoft.Extensions.Options;

namespace Orvano.Modules.Functions.Executor;

/// <summary>
/// Where <c>orvano</c> reaches <c>orvano-executor</c> and the token it sends (spec 0053, AC-2 and AC-12). Bound from the
/// <c>Executor</c> section and validated at startup.
/// </summary>
internal sealed class ExecutorOptions
{
    public const string Section = "Executor";

    /// <summary>An absolute <c>http</c> address, such as <c>http://orvano-executor:8080</c>.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>The shared secret the executor checks, 32 characters or more (Compose: <c>ORVANO_EXECUTOR_TOKEN</c>).</summary>
    public string? Token { get; set; }

    internal const string InvalidBaseUrlMessage =
        "The setting Executor:BaseUrl must be an absolute http address, such as http://orvano-executor:8080. Set Executor__BaseUrl.";

    internal const string InvalidTokenMessage =
        "The setting Executor:Token is required and must be at least 32 characters with no spaces, the same on orvano and orvano-executor. " +
        "Set ORVANO_EXECUTOR_TOKEN (make one with: openssl rand -base64 32).";

    internal static bool HasValidBaseUrl(ExecutorOptions options) =>
        Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttp;

    internal static bool HasValidToken(ExecutorOptions options) =>
        options.Token is { Length: >= 32 } token && !token.Any(char.IsWhiteSpace);
}

internal sealed class ExecutorOptionsValidator : IValidateOptions<ExecutorOptions>
{
    public ValidateOptionsResult Validate(string? name, ExecutorOptions options)
    {
        var errors = new List<string>();
        if (!ExecutorOptions.HasValidBaseUrl(options))
        {
            errors.Add(ExecutorOptions.InvalidBaseUrlMessage);
        }

        if (!ExecutorOptions.HasValidToken(options))
        {
            errors.Add(ExecutorOptions.InvalidTokenMessage);
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
