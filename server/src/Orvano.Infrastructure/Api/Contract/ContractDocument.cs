namespace Orvano.Infrastructure.Api.Contract;

/// <summary>
/// The fixed parts of the contract (spec 0007): the OpenAPI document's name and info block, the server entry, the
/// three file names and the command that writes them. A later feature adds to the document with
/// <c>services.Configure&lt;OpenApiOptions&gt;(ContractDocument.Name, ...)</c>.
/// </summary>
public static class ContractDocument
{
    /// <summary>The OpenAPI document name: <c>v1</c>, the API prefix without its slash.</summary>
    public const string Name = "v1";

    /// <summary>The document's <c>info.title</c>.</summary>
    public const string Title = "Orvano API";

    /// <summary>The document's <c>info.version</c>. A constant, never the product version.</summary>
    public const string Version = Name;

    /// <summary>The document's <c>info.description</c>.</summary>
    public const string Description = "The HTTP API of an Orvano instance. Generated from the server code.";

    /// <summary>The one server entry. The instance's host name is a variable, never the real host.</summary>
    public const string ServerUrl = "https://{instance}";

    /// <summary>The name of the server variable.</summary>
    public const string ServerVariable = "instance";

    /// <summary>The server variable's default.</summary>
    public const string ServerVariableDefault = "orvano.example.com";

    /// <summary>The server variable's description.</summary>
    public const string ServerVariableDescription = "The host name of your Orvano instance.";

    /// <summary>The file that holds the OpenAPI document.</summary>
    public const string OpenApiFile = "openapi.json";

    /// <summary>The file that holds the event catalog.</summary>
    public const string EventsFile = "events.yaml";

    /// <summary>The file that holds the error catalog.</summary>
    public const string ErrorsFile = "errors.yaml";

    /// <summary>The file that holds the realtime protocol (spec 0042).</summary>
    public const string RealtimeFile = "realtime.yaml";

    /// <summary>The file that holds the <c>orvano.json</c> JSON Schema, copied from <c>Orvano.Wire</c> (spec 0075).</summary>
    public const string ConfigSchemaFile = "orvano.schema.json";

    /// <summary>The command that writes the files, run from the repo root.</summary>
    public const string ExportCommand = "dotnet run --project server/src/Orvano.Host --no-launch-profile -- contract export";

    /// <summary>The usage line of the export command.</summary>
    public const string Usage = "Usage: Orvano.Host contract export [--check] [--output <dir>]";

    /// <summary>The schemas the document always holds, also when no operation uses them.</summary>
    public static IReadOnlyList<string> SharedSchemas { get; } = ["Problem", "FieldError", "DryRunResult"];
}
