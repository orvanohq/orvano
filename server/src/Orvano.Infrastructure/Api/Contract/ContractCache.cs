using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace Orvano.Infrastructure.Api.Contract;

/// <summary>Which contract document an endpoint serves.</summary>
internal enum ContractPart
{
    OpenApi,
    Events,
    Errors,
}

/// <summary>One served document: its JSON bytes and their strong <c>ETag</c>.</summary>
internal sealed record ContractAnswer(byte[] Body, string ETag);

/// <summary>
/// Builds the contract once, on first use, and keeps the JSON of each document with its <c>ETag</c> (spec 0007).
/// The OpenAPI answer is the same bytes as the file the export command writes; each catalog answer is the catalog
/// written through <c>OrvanoJsonContext</c> with the same JSON writer settings.
/// </summary>
internal sealed class ContractCache(ContractBuilder builder)
{
    private readonly Lazy<Task<IReadOnlyDictionary<ContractPart, ContractAnswer>>> _answers = new(() => BuildAsync(builder));

    public async Task<ContractAnswer> GetAsync(ContractPart part) => (await _answers.Value.ConfigureAwait(false))[part];

    /// <summary>The first 32 hex characters of the SHA-256 of the body, in double quotes.</summary>
    public static string ETagOf(byte[] body) => "\"" + Convert.ToHexStringLower(SHA256.HashData(body))[..32] + "\"";

    /// <summary>
    /// Whether an <c>If-None-Match</c> value matches the tag, compared weakly: each entry matches after dropping a
    /// <c>W/</c> prefix and a <c>-gzip</c>, <c>-zstd</c> or <c>-br</c> suffix before the closing quote (Caddy's
    /// <c>encode</c> changes the tag of a compressed answer). <c>*</c> matches too.
    /// </summary>
    public static bool Matches(string? ifNoneMatch, string etag)
    {
        if (string.IsNullOrWhiteSpace(ifNoneMatch))
        {
            return false;
        }

        foreach (var raw in ifNoneMatch.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (raw == "*")
            {
                return true;
            }

            var entry = raw.StartsWith("W/", StringComparison.Ordinal) ? raw[2..] : raw;
            foreach (var suffix in (string[])["-gzip\"", "-zstd\"", "-br\""])
            {
                if (entry.EndsWith(suffix, StringComparison.Ordinal))
                {
                    entry = entry[..^suffix.Length] + "\"";
                    break;
                }
            }

            if (string.Equals(entry, etag, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Answers <c>200</c> with the document, or <c>304</c> with no body when the caller already holds it.</summary>
    public async Task<IResult> AnswerAsync(HttpContext context, ContractPart part)
    {
        ArgumentNullException.ThrowIfNull(context);
        var answer = await GetAsync(part).ConfigureAwait(false);
        var headers = context.Response.Headers;
        headers.ETag = answer.ETag;
        headers.CacheControl = "no-cache";
        if (Matches(context.Request.Headers[HeaderNames.IfNoneMatch].ToString(), answer.ETag))
        {
            return TypedResults.StatusCode(StatusCodes.Status304NotModified);
        }

        return TypedResults.Bytes(answer.Body, "application/json");
    }

    private static async Task<IReadOnlyDictionary<ContractPart, ContractAnswer>> BuildAsync(ContractBuilder builder)
    {
        var documents = await builder.BuildAsync(CancellationToken.None).ConfigureAwait(false);
        var openApi = ContractFiles.Json(documents.OpenApi);
        var events = ContractFiles.Json(ContractFiles.EventsTree(documents.Events));
        var errors = ContractFiles.Json(ContractFiles.ErrorsTree(documents.Errors));
        return new Dictionary<ContractPart, ContractAnswer>
        {
            [ContractPart.OpenApi] = new(openApi, ETagOf(openApi)),
            [ContractPart.Events] = new(events, ETagOf(events)),
            [ContractPart.Errors] = new(errors, ETagOf(errors)),
        };
    }
}
