using System.Globalization;
using System.Text.Json.Serialization;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Wire.Errors;

namespace Orvano.Modules.GitHub.Client;

/// <summary>Turns a failed call to GitHub into the module's problem answers (spec 0066, AC-5, AC-12).</summary>
internal static class GitHubProblems
{
    /// <summary>
    /// <see cref="GitHubSourceFailure.NotConfigured"/> is <c>409</c>; a rate limit is <c>429</c> with <c>Retry-After</c>;
    /// a not found (or forbidden) answers <paramref name="notFound"/> when given; anything else is <c>502</c>.
    /// </summary>
    public static ProblemResult From(GitHubSourceException exception, ErrorDefinition? notFound = null, string? notFoundDetail = null)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception.Failure switch
        {
            GitHubSourceFailure.NotConfigured => GitHubErrors.AppNotConfigured.Problem("This instance has no GitHub App yet."),
            GitHubSourceFailure.RateLimited => GitHubErrors.RateLimited.Problem("GitHub's rate limit was reached.")
                .WithHeader("Retry-After", ((int)Math.Ceiling((exception.RetryAfter ?? GitHubFailures.DefaultWait).TotalSeconds)).ToString(CultureInfo.InvariantCulture)),
            GitHubSourceFailure.NotFound or GitHubSourceFailure.Forbidden when notFound is not null => notFound.Problem(notFoundDetail ?? exception.Message),
            _ => GitHubErrors.Unavailable.Problem(exception.Message),
        };
    }
}

/// <summary>The module's JSON source generation context, for the small JSON it writes itself.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(Orvano.Infrastructure.Pipeline.NoPayload))]
internal sealed partial class GitHubJsonContext : JsonSerializerContext;
