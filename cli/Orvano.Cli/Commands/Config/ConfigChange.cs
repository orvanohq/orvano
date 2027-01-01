using System.Text.Json.Nodes;
using Orvano.Wire.Config;

namespace Orvano.Cli.Commands.Config;

/// <summary>Who makes a change (spec 0075, *Who applies*).</summary>
internal static class Who
{
    public const string You = "you";
    public const string Approval = "approval";
    public const string Person = "person";
}

/// <summary>What a change does (spec 0075, *Plan document*).</summary>
internal static class ChangeAction
{
    public const string Create = "create";
    public const string Update = "update";
    public const string Delete = "delete";
    public const string Deploy = "deploy";
    public const string RequestDelete = "request_delete";
}

/// <summary>
/// One change of a plan (spec 0075, *Plan document*): what the document shows, plus the request that makes it, which
/// never leaves the CLI (its body may hold a secret read from the environment).
/// </summary>
internal sealed class ConfigChange
{
    /// <summary>The section in the document: a <c>ConfigSections</c> name, or <c>functions.triggers</c>.</summary>
    public const string Triggers = "functions.triggers";

    public int Id { get; set; }

    public required string Section { get; init; }

    /// <summary>The entry's key; <see langword="null"/> for a settings object.</summary>
    public string? Key { get; init; }

    public required string Action { get; init; }

    public string Who { get; set; } = Config.Who.You;

    /// <summary>Each field that changes, as <c>{from, to}</c>, in shown form (a secret is <c>env:NAME</c> or <c>set</c>).</summary>
    public JsonObject Fields { get; init; } = [];

    /// <summary>The name a person must confirm (<c>bucket:avatars</c>, <c>database:analytics</c>), if any.</summary>
    public string? Confirm { get; init; }

    /// <summary>Whether a dry run checked it (AC-10).</summary>
    public bool Checked { get; set; }

    /// <summary>The refusal of its check: <c>{code, detail, hint, errors}</c>.</summary>
    public JsonObject? Refused { get; set; }

    /// <summary>The step of *Order* (1 to 13).</summary>
    public required int Step { get; init; }

    /// <summary>Whether it waits for another change of the plan (a trigger or deploy of a function the plan creates).</summary>
    public bool DependsOnCreate { get; init; }

    /// <summary>The function a trigger or deploy belongs to, so one of a new function can follow its create.</summary>
    public string? Function { get; init; }

    public HttpMethod? Method { get; init; }

    public string? Path { get; init; }

    /// <summary>The request body. Never printed, logged or put in a document.</summary>
    public JsonObject? Body { get; init; }

    /// <summary>For a deploy: the function and its source folder (full path) and as written.</summary>
    public (string Function, string Folder, string Written)? Deploy { get; init; }

    /// <summary>The fields an agent's create left out (AC-19), compared again with the create's answer.</summary>
    public JsonObject? LeftForPerson { get; init; }

    public bool IsDelete => Action is ChangeAction.Delete or ChangeAction.RequestDelete;

    /// <summary>
    /// Its place in the apply: creates and updates by step, then deletes in reverse step order, then database deletes
    /// last (spec 0094, AC-23); each by key.
    /// </summary>
    public (int Phase, int Step, string Key) OrderKey => IsDelete ? (Section == ConfigSections.Databases ? 2 : 1, -Step, Key ?? "") : (0, Step, Key ?? "");

    /// <summary>The change as the plan document shows it.</summary>
    public JsonObject ToJson(bool withChecks = true)
    {
        var json = new JsonObject
        {
            ["id"] = Id,
            ["section"] = Section,
            ["key"] = Key,
            ["action"] = Action,
            ["who"] = Who,
            ["destructive"] = IsDelete,
            ["fields"] = Fields.DeepClone(),
            ["confirm"] = Confirm,
        };
        if (withChecks)
        {
            json["checked"] = Checked;
            json["refused"] = Refused?.DeepClone();
        }

        return json;
    }

    /// <summary>The text line: <c>+</c> create, <c>~</c> update, <c>-</c> delete, <c>&gt;</c> deploy, <c>?</c> approval request.</summary>
    public string Line()
    {
        var mark = Action switch
        {
            ChangeAction.Create => "+",
            ChangeAction.Update => "~",
            ChangeAction.Delete => "-",
            ChangeAction.Deploy => ">",
            _ => "?",
        };
        var name = Key is null ? Section : $"{Section} {Key}";
        var line = Action switch
        {
            ChangeAction.Deploy => $"{mark} deploy functions/{Deploy?.Function} ({Deploy?.Written})",
            ChangeAction.RequestDelete => $"{mark} request delete {name} (a person approves it)",
            _ => $"{mark} {name}",
        };
        if (Who != Config.Who.You)
        {
            line += $"  [{Who}]";
        }

        return line;
    }

    /// <summary>The field lines under an update: <c>field: from → to</c>.</summary>
    public IEnumerable<string> FieldLines() =>
        Action == ChangeAction.Update
            ? Fields.Select(f => $"    {f.Key}: {Show(f.Value?["from"])} → {Show(f.Value?["to"])}")
            : [];

    private static string Show(JsonNode? value) => value?.ToJsonString(Core.Output.Relaxed) ?? "null";
}
