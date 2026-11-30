using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Orvano.Infrastructure.Api.Contract;

/// <summary>One generated contract file.</summary>
/// <param name="Name">The file name, such as <c>openapi.json</c>.</param>
/// <param name="Bytes">UTF-8 with no byte order mark, <c>LF</c> line ends and one final newline.</param>
internal sealed record ContractFile(string Name, byte[] Bytes);

/// <summary>
/// Writes the contract files (spec 0007, "The contract builder"): one writer for the JSON and one for the YAML, so
/// the same documents give the same bytes on every machine and every run.
/// </summary>
internal static class ContractFiles
{
    /// <summary>The JSON writer settings of the files and of the runtime answers: two spaces, <c>LF</c>, readable quotes.</summary>
    public static JsonWriterOptions JsonWriter { get; } = new()
    {
        Indented = true,
        IndentSize = 2,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static IReadOnlyList<ContractFile> Render(ContractDocuments documents)
    {
        ArgumentNullException.ThrowIfNull(documents);
        return [new ContractFile(ContractDocument.OpenApiFile, Json(documents.OpenApi))];
    }

    /// <summary>A JSON tree as indented JSON with one final newline.</summary>
    public static byte[] Json(JsonNode node)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, JsonWriter))
        {
            node.WriteTo(writer);
        }

        stream.WriteByte((byte)'\n');
        return stream.ToArray();
    }

    /// <summary>The text of a file, for comparing line by line.</summary>
    public static string Text(byte[] bytes) => new UTF8Encoding(false).GetString(bytes);
}
