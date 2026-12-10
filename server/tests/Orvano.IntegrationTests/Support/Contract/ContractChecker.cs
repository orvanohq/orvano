using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Orvano.Infrastructure.Api.Contract;
using Orvano.Wire.Errors;

namespace Orvano.IntegrationTests;

/// <summary>One HTTP exchange as the response check sees it. Header names are compared without case.</summary>
public sealed record ContractExchange(
    string Method,
    string Path,
    IReadOnlyDictionary<string, string> RequestHeaders,
    string? RequestContentType,
    string? RequestBody,
    int Status,
    IReadOnlyDictionary<string, string> ResponseHeaders,
    string? ResponseContentType,
    string? ResponseBody);

/// <summary>A broken rule: which one, where, and the full message.</summary>
public sealed record ContractViolation(int Rule, string Place, string Message);

/// <summary>
/// The response check of spec 0007 ("The response check"): a pure function from a contract and one exchange to the
/// first broken rule. Validates against a strict copy of the document, where every object schema that lists
/// properties and leaves <c>additionalProperties</c> unset is closed.
/// </summary>
public static class ContractChecker
{
    private static readonly HashSet<string> PlatformCodes = [.. PlatformErrors.All.Select(e => e.Code)];

    /// <summary>The strict copy of a document: every open object schema with properties is closed.</summary>
    public static JsonObject Strict(JsonObject document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var copy = document.DeepClone().AsObject();
        Close(copy);
        return copy;
    }

    /// <summary>The first rule the exchange breaks, or null. <paramref name="strict"/> comes from <see cref="Strict"/>.</summary>
    public static ContractViolation? Check(JsonObject strict, ContractExchange exchange)
    {
        ArgumentNullException.ThrowIfNull(strict);
        ArgumentNullException.ThrowIfNull(exchange);
        if (!exchange.Path.Equals("/v1", StringComparison.Ordinal) && !exchange.Path.StartsWith("/v1/", StringComparison.Ordinal))
        {
            return null;
        }

        var match = Match(strict, exchange.Method, exchange.Path);
        var operationId = match?["operationId"]?.GetValue<string>() ?? "no operation";
        ContractViolation Fail(int rule, string place, string what) => new(rule, place,
            $"{exchange.Method} {exchange.Path} ({operationId}): rule {rule}, {what}{(place.Length > 0 ? $" at {place}" : "")}. "
            + $"If the endpoint is right, run the export command ({ContractDocument.ExportCommand}). If the contract is right, fix the endpoint.");

        var isProblem = Media(exchange.ResponseContentType) == "application/problem+json";
        JsonNode? problem = null;

        // Spec 0041: a download answers the file's bytes under the file's own type, which may even be JSON.
        var binary = match?["responses"]?["200"]?["content"]?["application/octet-stream"] is not null;

        // 1: a problem body matches Problem.
        if (isProblem)
        {
            problem = Parse(exchange.ResponseBody);
            if (SchemaValidator.Validate(strict, SchemaRef("Problem"), problem) is { } error)
            {
                return Fail(1, error.Place, $"the problem body {error.Message}");
            }
        }

        // 5: a 204 or 304 has no body.
        if (exchange.Status is 204 or 304 && !string.IsNullOrEmpty(exchange.ResponseBody))
        {
            return Fail(5, "", $"a {exchange.Status} answer has a body");
        }

        if (match is null)
        {
            return null;
        }

        var responses = match["responses"] as JsonObject ?? [];
        var status = exchange.Status.ToString(CultureInfo.InvariantCulture);

        // 2: the problem's code is a platform code or declared.
        if (problem?["code"]?.GetValue<string>() is { } code)
        {
            var declared = (match["x-orvano-errors"] as JsonArray ?? []).Select(c => c!.GetValue<string>());
            if (!PlatformCodes.Contains(code) && !declared.Contains(code, StringComparer.Ordinal))
            {
                return Fail(2, "/code", $"undeclared error code '{code}'");
            }
        }

        var dryRun = Header(exchange.RequestHeaders, "Orvano-Dry-Run") is { } asked && asked.Equals("true", StringComparison.OrdinalIgnoreCase)
            && Header(exchange.ResponseHeaders, "Orvano-Dry-Run") is { } answered && answered.Equals("true", StringComparison.OrdinalIgnoreCase)
            && exchange.Status == 200;

        if (dryRun)
        {
            // 8: a dry run answers DryRunResult, whose result is the body of a declared success status.
            var body = Parse(exchange.ResponseBody);
            if (SchemaValidator.Validate(strict, SchemaRef("DryRunResult"), body) is { } error)
            {
                return Fail(8, error.Place, $"the dry run body {error.Message}");
            }

            var realStatus = body?["status"]?.GetValue<int>().ToString(CultureInfo.InvariantCulture) ?? "";
            if (!realStatus.StartsWith('2') || responses[realStatus] is not JsonObject real)
            {
                return Fail(8, "/status", $"the dry run status {realStatus} is not a declared success status");
            }

            var resultSchema = real["content"]?["application/json"]?["schema"];
            var result = body?["result"];
            if (resultSchema is null)
            {
                if (result is not null)
                {
                    return Fail(8, "/result", $"the dry run result is not null, but status {realStatus} has no body");
                }
            }
            else if (SchemaValidator.Validate(strict, resultSchema, result, "/result") is { } inResult)
            {
                return Fail(8, inResult.Place, $"the dry run result {inResult.Message}");
            }
        }
        else
        {
            // 3: the status is declared, or the body is a problem. Spec 0041: a binary download also answers a range
            // (206, 416) and a match of its ETag (304), which the contract names in the description only.
            if (!responses.ContainsKey(status) && !isProblem && !(binary && exchange.Status is 206 or 304 or 416))
            {
                return Fail(3, "", $"status {status} is not declared");
            }

            // 4: a declared success with a JSON body has the declared type and matches its schema.
            if (exchange.Status is >= 200 and < 300 && !binary && responses[status] is JsonObject declared && IsJson(exchange.ResponseContentType))
            {
                var media = Media(exchange.ResponseContentType)!;
                if (declared["content"]?[media]?["schema"] is not { } schema)
                {
                    return Fail(4, "", $"the content type {media} is not declared for status {status}");
                }

                if (SchemaValidator.Validate(strict, schema, Parse(exchange.ResponseBody)) is { } error)
                {
                    return Fail(4, error.Place, $"the body {error.Message}");
                }
            }
        }

        // 6: every header the response declares as required is present.
        var response = responses[status] as JsonObject ?? responses["default"] as JsonObject;
        foreach (var (name, header) in Resolve(strict, response)?["headers"] as JsonObject ?? [])
        {
            if (Resolve(strict, header)?["required"]?.GetValue<bool>() == true && Header(exchange.ResponseHeaders, name) is null)
            {
                return Fail(6, "", $"the required header {name} is missing");
            }
        }

        // 7: on success, a JSON request body matches the request schema.
        if (exchange.Status is >= 200 and < 300 && exchange.RequestBody is not null && IsJson(exchange.RequestContentType)
            && match["requestBody"]?["content"]?[Media(exchange.RequestContentType)!]?["schema"] is { } requestSchema
            && SchemaValidator.Validate(strict, requestSchema, Parse(exchange.RequestBody)) is { } inRequest)
        {
            return Fail(7, inRequest.Place, $"the request body {inRequest.Message}");
        }

        return null;
    }

    /// <summary>The operation for a method and path, matched by path template, or null.</summary>
    public static JsonObject? Match(JsonObject document, string method, string path)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(path);
        var segments = path.Split('/');
        foreach (var (template, item) in document["paths"] as JsonObject ?? [])
        {
            var parts = template.Split('/');
            if (parts.Length != segments.Length)
            {
                continue;
            }

            var matches = parts.Zip(segments).All(p => (p.First.StartsWith('{') && p.First.EndsWith('}') && p.Second.Length > 0)
                || string.Equals(p.First, Uri.UnescapeDataString(p.Second), StringComparison.Ordinal));
            if (matches && item?[method.ToLowerInvariant()] is JsonObject operation)
            {
                return operation;
            }
        }

        return null;
    }

    private static JsonObject SchemaRef(string name) => new() { ["$ref"] = "#/components/schemas/" + name };

    // Follows one $ref to a component.
    private static JsonNode? Resolve(JsonObject document, JsonNode? node)
    {
        if (node?["$ref"] is not JsonValue reference)
        {
            return node;
        }

        JsonNode? current = document;
        foreach (var part in reference.GetValue<string>()[2..].Split('/'))
        {
            current = current?[part];
        }

        return current;
    }

    private static void Close(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o:
                if (o["properties"] is JsonObject && !o.ContainsKey("additionalProperties"))
                {
                    o["additionalProperties"] = false;
                }

                foreach (var (_, value) in o.ToList())
                {
                    Close(value);
                }

                break;
            case JsonArray a:
                foreach (var item in a)
                {
                    Close(item);
                }

                break;
        }
    }

    private static JsonNode? Parse(string? body)
    {
        if (string.IsNullOrEmpty(body))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(body);
        }
        catch (JsonException)
        {
            return JsonValue.Create(body);
        }
    }

    private static string? Media(string? contentType) =>
        contentType?.Split(';')[0].Trim().ToLowerInvariant() is { Length: > 0 } media ? media : null;

    private static bool IsJson(string? contentType) =>
        Media(contentType) is { } media && (media == "application/json" || media.EndsWith("+json", StringComparison.Ordinal));

    private static string? Header(IReadOnlyDictionary<string, string> headers, string name) =>
        headers.FirstOrDefault(h => string.Equals(h.Key, name, StringComparison.OrdinalIgnoreCase)).Value;
}
