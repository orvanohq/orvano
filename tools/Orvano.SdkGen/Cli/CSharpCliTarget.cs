using System.Globalization;
using System.Text;
using Orvano.SdkGen.Contract;
using Orvano.SdkGen.Output;
using Orvano.SdkGen.Targets;

namespace Orvano.SdkGen.Cli;

/// <summary>
/// The <c>cli</c> target (spec 0070, AC-3): writes <c>Operations.g.cs</c>, the table of generated commands the CLI's
/// hand written runtime turns into System.CommandLine commands. Every contract text reaches the file as an escaped C#
/// string literal, so no summary can change the code around it.
/// </summary>
internal static class CSharpCliTarget
{
    public const string FileName = "Operations.g.cs";

    public static FileSet Render(TargetSpec spec, CliModel model, bool fixture)
    {
        var set = new FileSet(spec.OwnedFolder(fixture));
        var view = new
        {
            Commands = model.Commands.Select(CommandView).ToList(),
            Handwritten = model.HandwrittenPaths.Select(Literal).ToList(),
            Groups = model.Groups.Select(g => new { Path = Literal(g.Path), Description = Literal(g.Description) }).ToList(),
        };
        set.Add(FileName, TemplateRenderer.Render("cli/operations", view));
        return set;
    }

    private static object CommandView(CliCommand command)
    {
        var operation = command.Operation;
        return new
        {
            Id = Literal(operation.Id),
            Method = Literal(operation.HttpMethod),
            Path = Literal(operation.Path),
            Command = string.Join(", ", command.Path.Select(Literal)),
            Summary = Literal(OneLine(operation.Summary)),
            Arguments = command.Arguments.Select(a => $"new({Literal(a.Name)}, {Bool(a.Integer)}, {Literal(OneLine(a.Description))})").ToList(),
            Query = command.Query.Select(Field).ToList(),
            HasBody = command.Body is not null,
            Body = (command.Body ?? []).Select(Field).ToList(),
            NeedsProject = Bool(operation.ProjectScope == ProjectScope.Required),
            DryRun = Bool(operation.DryRun),
            IdempotencyKey = Bool(operation.IdempotencyKey),
            Paged = Bool(operation.Cursor),
            SecretResponse = Bool(operation.SecretResponse),
            Confirm = Bool(command.Confirm),
            Agent = command.Agent is { } agent ? $"new({Literal(agent.Operation)}, {Literal(agent.HttpMethod)}, {Literal(agent.Path)})" : "null",
            Table = command.TableProperty is { } table ? Literal(table) : "null",
            Columns = string.Join(", ", command.Columns.Select(Literal)),
        };
    }

    private static string Field(CliField field) =>
        $"new({Literal(field.Name)}, {Literal(field.Flag)}, FieldKind.{field.Kind}, [{string.Join(", ", field.Values.Select(Literal))}], " +
        $"{Bool(field.Required)}, {Literal(OneLine(field.Description))})";

    private static string Bool(bool value) => value ? "true" : "false";

    /// <summary>Folds a contract text onto one line: help text in a terminal is one paragraph.</summary>
    public static string OneLine(string? text) =>
        string.Join(' ', (text ?? "").Split(['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).Where(s => s.Length > 0));

    /// <summary>A C# regular string literal: quotes, backslashes and every control or non ASCII character escaped.</summary>
    public static string Literal(string? text)
    {
        var builder = new StringBuilder("\"");
        foreach (var c in text ?? "")
        {
            switch (c)
            {
                case '"':
                    builder.Append("\\\"");
                    break;
                case '\\':
                    builder.Append("\\\\");
                    break;
                case < ' ' or > '~':
                    builder.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    break;
                default:
                    builder.Append(c);
                    break;
            }
        }

        return builder.Append('"').ToString();
    }
}
