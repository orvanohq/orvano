using System.Buffers;
using System.Text;
using System.Text.Json;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Mcp;

/// <summary>What one stdin line is (spec 0072, AC-11).</summary>
internal enum McpLineKind
{
    /// <summary>Answered by the CLI itself with <see cref="McpLine.ErrorCode"/>; never sent.</summary>
    Refused,

    /// <summary>A JSON-RPC response from the client: dropped, since the stateless server never asks anything.</summary>
    Response,

    /// <summary><c>notifications/cancelled</c>: handled by the relay (AC-14), never sent.</summary>
    Cancel,

    /// <summary>A notification: sent, never answered.</summary>
    Notification,

    /// <summary>A request with a string or number <c>id</c>: sent and answered.</summary>
    Request,
}

/// <summary>
/// One stdin line, classified without changing its bytes (spec 0072, AC-11). <see cref="Id"/> is the request's
/// <c>id</c> as its raw JSON text, so <c>"1"</c> and <c>1</c> differ and a long number keeps every digit.
/// </summary>
internal sealed record McpLine(McpLineKind Kind, byte[] Bytes, string? Method, string? Id, string? ClientName, int ErrorCode = 0, string? ErrorMessage = null)
{
    public const int ParseError = -32700;
    public const int InvalidRequest = -32600;

    /// <summary>The code of every error the relay answers for a failed send or a refusal from Orvano.</summary>
    public const int ServerError = -32000;

    /// <summary>Whether the line goes to <c>/mcp</c>.</summary>
    public bool Relayed => Kind is McpLineKind.Notification or McpLineKind.Request;

    public static McpLine TooLong() =>
        new(McpLineKind.Refused, [], null, null, null, InvalidRequest, $"Invalid request: a message may be at most {McpRelay.MaxLineBytes / (1024 * 1024)} MiB.");

    public static McpLine Classify(byte[] bytes)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(bytes);
        }
        catch (JsonException)
        {
            return new McpLine(McpLineKind.Refused, bytes, null, null, null, ParseError, "Parse error");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new McpLine(McpLineKind.Refused, bytes, null, null, null, InvalidRequest, "Invalid request: send one JSON-RPC message object per line.");
            }

            var hasId = root.TryGetProperty("id", out var id);
            var idText = hasId && id.ValueKind is JsonValueKind.String or JsonValueKind.Number ? id.GetRawText() : null;
            if (!root.TryGetProperty("method", out var method) || method.ValueKind != JsonValueKind.String)
            {
                if (root.TryGetProperty("result", out _) || root.TryGetProperty("error", out _))
                {
                    return new McpLine(McpLineKind.Response, bytes, null, idText, null);
                }

                return new McpLine(McpLineKind.Refused, bytes, null, idText, null, InvalidRequest, "Invalid request.");
            }

            var name = method.GetString()!;
            if (name == "notifications/cancelled")
            {
                var target = root.TryGetProperty("params", out var parameters) && parameters.ValueKind == JsonValueKind.Object
                    && parameters.TryGetProperty("requestId", out var requestId) && requestId.ValueKind is JsonValueKind.String or JsonValueKind.Number
                        ? requestId.GetRawText()
                        : null;
                return new McpLine(McpLineKind.Cancel, bytes, name, target, null);
            }

            if (!hasId)
            {
                return new McpLine(McpLineKind.Notification, bytes, name, null, null);
            }

            if (idText is null)
            {
                return new McpLine(McpLineKind.Refused, bytes, name, null, null, InvalidRequest, "Invalid request.");
            }

            return new McpLine(McpLineKind.Request, bytes, name, idText, ClientNameOf(root, name));
        }
    }

    private const string MetaClientInfo = "io.modelcontextprotocol/clientInfo";

    // Spec 0072, "Session token name": clientInfo.title, else clientInfo.name, when a string. An initialize carries it in
    // params.clientInfo; the stateless protocol (2026-07-28 on) carries it in every request's params._meta.
    private static string? ClientNameOf(JsonElement root, string method)
    {
        if (!root.TryGetProperty("params", out var parameters) || parameters.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        JsonElement info;
        if (method == "initialize")
        {
            if (!parameters.TryGetProperty("clientInfo", out info) || info.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
        }
        else if (!parameters.TryGetProperty("_meta", out var meta) || meta.ValueKind != JsonValueKind.Object
            || !meta.TryGetProperty(MetaClientInfo, out info) || info.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var field in (ReadOnlySpan<string>)["title", "name"])
        {
            if (info.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text)
            {
                return text;
            }
        }

        return null;
    }
}

/// <summary>Builds the lines the CLI writes itself: JSON-RPC errors (spec 0072, *Errors*).</summary>
internal static class JsonRpc
{
    private static readonly JsonWriterOptions Compact = new() { Indented = false, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>A JSON-RPC error with <paramref name="id"/> as raw JSON text (<see langword="null"/> writes <c>null</c>).</summary>
    public static byte[] Error(string? id, int code, string message, CliException? cause = null)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, Compact))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WritePropertyName("id");
            if (id is null)
            {
                writer.WriteNullValue();
            }
            else
            {
                writer.WriteRawValue(id, skipInputValidation: false);
            }

            writer.WriteStartObject("error");
            writer.WriteNumber("code", code);
            writer.WriteString("message", message);
            if (cause is not null)
            {
                writer.WriteStartObject("data");
                writer.WriteString("code", cause.Code);
                if (!string.IsNullOrWhiteSpace(cause.Hint))
                {
                    writer.WriteString("hint", cause.Hint);
                }

                if (cause.RequestId is not null)
                {
                    writer.WriteString("request_id", cause.RequestId);
                }

                if (cause.Status is { } status)
                {
                    writer.WriteNumber("status", status);
                }

                if (cause.RetryAfter is { } seconds)
                {
                    writer.WriteNumber("retry_after_seconds", seconds);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>The <c>-32000</c> error for a failure: <c>"&lt;title&gt;: &lt;detail&gt; &lt;hint&gt;"</c> for a server problem, else <c>"&lt;detail&gt; &lt;hint&gt;"</c>.</summary>
    public static byte[] Failure(string? id, CliException cause, string? suffix = null)
    {
        var head = cause.Title != cause.Code ? $"{cause.Title}: {cause.Detail}" : cause.Detail;
        var message = new StringBuilder(head);
        foreach (var part in (ReadOnlySpan<string?>)[cause.Hint, suffix])
        {
            if (!string.IsNullOrWhiteSpace(part))
            {
                message.Append(' ').Append(part);
            }
        }

        return Error(id, McpLine.ServerError, message.ToString(), cause);
    }

    /// <summary>One JSON value written again without indentation, so no newline can split the line.</summary>
    public static byte[] Compacted(JsonElement value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, Compact))
        {
            value.WriteTo(writer);
        }

        return buffer.WrittenSpan.ToArray();
    }
}
