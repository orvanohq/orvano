using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace Orvano.IntegrationTests;

/// <summary>A response that breaks the contract of the host under test.</summary>
public sealed class ContractViolationException : Exception
{
    public ContractViolationException()
    {
    }

    public ContractViolationException(string message)
        : base(message)
    {
    }

    public ContractViolationException(string message, Exception inner)
        : base(message, inner)
    {
    }

    public ContractViolationException(ContractViolation violation)
        : base(violation?.Message)
    {
        Violation = violation;
    }

    /// <summary>The broken rule.</summary>
    public ContractViolation? Violation { get; }
}

/// <summary>Lets a test send one raw exchange past the response check. Say why in a comment where you call it.</summary>
public static class ContractCheck
{
    private static readonly HttpRequestOptionsKey<bool> SkipKey = new("Orvano.ContractCheck.Skip");

    /// <summary>The response check leaves this request alone.</summary>
    public static HttpRequestMessage Skip(HttpRequestMessage request)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Options.Set(SkipKey, true);
        return request;
    }

    internal static bool IsSkipped(HttpRequestMessage request) => request.Options.TryGetValue(SkipKey, out var skip) && skip;
}

/// <summary>
/// Checks every <c>/v1</c> exchange against the contract of the host under test (spec 0007, AC-13). The contract is
/// built on the first <c>/v1</c> exchange, not when the client is made. A response body is read only when a rule needs
/// it, so a held or streaming probe never blocks; the body read is put back so the test can read it too.
/// </summary>
internal sealed class ContractCheckingHandler(Func<Task<JsonObject>> strictContract) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri?.AbsolutePath ?? "";
        if (ContractCheck.IsSkipped(request) || (path != "/v1" && !path.StartsWith("/v1/", StringComparison.Ordinal)))
        {
            return await base.SendAsync(request, cancellationToken);
        }

        // Only content that can be read again: other content is gone once sent.
        string? requestBody = null;
        if (request.Content is ByteArrayContent buffered)
        {
            requestBody = await buffered.ReadAsStringAsync(cancellationToken);
        }

        var response = await base.SendAsync(request, cancellationToken);
        var strict = await strictContract();
        var status = (int)response.StatusCode;
        var contentType = response.Content.Headers.ContentType?.ToString();
        var media = response.Content.Headers.ContentType?.MediaType ?? "";
        var matched = ContractChecker.Match(strict, request.Method.Method, path) is not null;
        var needsBody = media == "application/problem+json" || status is 204 or 304
            || (matched && status is >= 200 and < 300 && (media == "application/json" || media.EndsWith("+json", StringComparison.Ordinal)));

        string? responseBody = null;
        if (needsBody)
        {
            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            responseBody = System.Text.Encoding.UTF8.GetString(bytes);
            var copy = new ByteArrayContent(bytes);
            foreach (var header in response.Content.Headers)
            {
                copy.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            response.Content = copy;
        }

        var exchange = new ContractExchange(
            request.Method.Method,
            path,
            Headers(request.Headers, request.Content?.Headers),
            request.Content?.Headers.ContentType?.ToString(),
            requestBody,
            status,
            Headers(response.Headers, response.Content.Headers),
            contentType,
            responseBody);

        if (ContractChecker.Check(strict, exchange) is { } violation)
        {
            response.Dispose();
            throw new ContractViolationException(violation);
        }

        return response;
    }

    private static Dictionary<string, string> Headers(HttpHeaders headers, HttpHeaders? content)
    {
        var all = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in headers.Concat(content ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>()))
        {
            all[header.Key] = string.Join(", ", header.Value);
        }

        return all;
    }
}
