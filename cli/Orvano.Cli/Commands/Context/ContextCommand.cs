using System.CommandLine;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Orvano.Cli.Commands.Db;
using Orvano.Cli.Commands.Functions;
using Orvano.Cli.Core;
using Orvano.Cli.Core.Operations;

namespace Orvano.Cli.Commands.Context;

/// <summary>
/// <c>orvano context</c> (spec 0070, AC-22): a Markdown summary of the project in use for an AI chat, built only from
/// structure and names through a whitelist of fields: no secret, key, token, webhook URL, row or user.
/// </summary>
internal static class ContextCommand
{
    public const string NotShown = "Not shown: this credential cannot read it.";

    public static Command Create(CliHost host)
    {
        var command = new Command("context", "Print a Markdown summary of the project in use (tables, buckets, functions, sign in methods) to paste into an AI chat.");
        command.SetAction(Cli.Action(host, RunAsync));
        return command;
    }

    private static async Task RunAsync(CliContext context, ParseResult parse, CancellationToken cancellationToken)
    {
        var session = await FunctionCommands.StartAsync(context, cancellationToken).ConfigureAwait(false);
        using var api = session.Api;
        var project = session.Project;

        var overview = await ReadAsync(api, project, "/v1/project/overview", cancellationToken).ConfigureAwait(false);
        var named = overview?["project"] as JsonObject;
        var projectJson = new JsonObject
        {
            ["id"] = named?["id"]?.DeepClone() ?? project.Id,
            ["name"] = named?["name"]?.DeepClone() ?? project.Name,
        };

        // Every database with its tables (spec 0094): default first, as the list answers it.
        var databaseList = await AllAsync(api, project, "/v1/db/databases", cancellationToken).ConfigureAwait(false);
        JsonArray? databases = null;
        if (databaseList is not null)
        {
            databases = [];
            foreach (var database in databaseList)
            {
                var name = database["name"]?.GetValue<string>() ?? "default";
                var schema = await ReadAsync(api, project, DbCommands.Base(name) + "/schema", cancellationToken).ConfigureAwait(false);
                databases.Add((JsonNode)new JsonObject
                {
                    ["name"] = name,
                    ["type"] = database["type"]?.DeepClone(),
                    ["tables"] = schema is null ? null : new JsonArray([.. (schema["tables"] as JsonArray ?? []).OfType<JsonObject>().Select(t => (JsonNode)Table(t))]),
                });
            }
        }

        var bucketList = await AllAsync(api, project, "/v1/storage/buckets", cancellationToken).ConfigureAwait(false);
        var buckets = bucketList is null ? null : new JsonArray([.. bucketList.Select(b => (JsonNode)Pick(b, "name", "public", "max_file_size", "allowed_mime_types"))]);

        var functionList = await AllAsync(api, project, "/v1/functions", cancellationToken).ConfigureAwait(false);
        var functions = functionList is null
            ? null
            : new JsonArray([.. functionList.Select(f => (JsonNode)new JsonObject
            {
                ["name"] = f["name"]?.DeepClone(),
                ["runtime"] = f["runtime"]?.DeepClone(),
                ["active"] = f["active_deployment"] is JsonObject,
            })]);

        var methods = await ReadAsync(api, project, "/v1/auth/sign_in_methods", cancellationToken).ConfigureAwait(false);
        var signIn = methods is null ? null : Pick(methods, "password", "magic_link", "passcode", "sign_up");
        var providerList = await AllAsync(api, project, "/v1/oauth_providers", cancellationToken).ConfigureAwait(false);
        var providers = providerList is null
            ? null
            : new JsonArray([.. providerList.Where(p => p["enabled"] is JsonValue on && on.GetValue<bool>()).Select(p => (JsonNode?)p["provider"]?.DeepClone())]);

        var url = api.BaseUrl;
        var result = new JsonObject
        {
            ["url"] = url,
            ["project"] = projectJson,
            ["databases"] = databases,
            ["buckets"] = buckets,
            ["functions"] = functions,
            ["auth"] = new JsonObject { ["sign_in_methods"] = signIn, ["oauth_providers"] = providers },
        };
        context.Output.Result(result, output => output.Write(Markdown(result)));
    }

    private static void Tables(StringBuilder text, JsonNode? node)
    {
        if (node is not JsonArray tables)
        {
            text.Append(NotShown).Append("\n\n");
            return;
        }

        if (tables.Count == 0)
        {
            text.Append("No tables yet.\n\n");
            return;
        }

        foreach (var table in tables.OfType<JsonObject>())
        {
            text.Append("#### ").Append(Text(table["name"])).Append('\n');

            foreach (var column in (table["columns"] as JsonArray ?? []).OfType<JsonObject>())
            {
                text.Append("- ").Append(Text(column["name"])).Append(": ").Append(Text(column["type"]));
                if (column["required"] is JsonValue required && !required.GetValue<bool>())
                {
                    text.Append('?');
                }

                if (column["references"] is JsonValue references)
                {
                    text.Append(" -> ").Append(references.GetValue<string>());
                }

                if (column["bucket"] is JsonValue bucket)
                {
                    text.Append(" (files in ").Append(bucket.GetValue<string>()).Append(')');
                }

                if (column["values"] is JsonArray { Count: > 0 } values)
                {
                    text.Append(" (one of ").Append(string.Join(", ", values.Select(Text))).Append(')');
                }

                text.Append('\n');
            }

            if (table["rules"] is JsonObject rules)
            {
                text.Append("- rules: ").Append(string.Join("; ", rules.Select(r =>
                    r.Key + " " + (r.Value is JsonArray { Count: > 0 } who ? string.Join(", ", who.Select(Text)) : "nobody")))).Append('\n');
            }

            text.Append('\n');
        }
    }

    /// <summary>The Markdown page of AC-22, from the whitelisted JSON.</summary>
    public static string Markdown(JsonObject result)
    {
        var text = new StringBuilder();
        var project = (JsonObject)result["project"]!;
        text.Append("# Orvano project ").Append(Text(project["name"])).Append(" (").Append(Text(project["id"])).Append(")\n\n");
        text.Append("Instance: ").Append(Text(result["url"])).Append("\n\n");

        text.Append("## Databases\n\n");
        if (result["databases"] is not JsonArray databases)
        {
            text.Append(NotShown).Append("\n\n");
        }
        else
        {
            foreach (var database in databases.OfType<JsonObject>())
            {
                text.Append("### Database ").Append(Text(database["name"])).Append(" (").Append(Text(database["type"])).Append(")\n\n");
                Tables(text, database["tables"]);
            }
        }

        text.Append("## Buckets\n\n");
        List(text, result["buckets"], bucket =>
            $"{Text(bucket["name"])}: {(bucket["public"] is JsonValue p && p.GetValue<bool>() ? "public" : "private")}, up to {Storage.StorageCommands.Size(bucket["max_file_size"]?.GetValue<long>() ?? 0)}, " +
            (bucket["allowed_mime_types"] is JsonArray { Count: > 0 } types ? "types " + string.Join(", ", types.Select(Text)) : "any type"));

        text.Append("## Functions\n\n");
        List(text, result["functions"], function =>
            $"{Text(function["name"])}: {Text(function["runtime"])}, {(function["active"] is JsonValue a && a.GetValue<bool>() ? "deployed" : "not deployed")}");

        text.Append("## Sign in\n\n");
        var auth = (JsonObject)result["auth"]!;
        if (auth["sign_in_methods"] is JsonObject methods)
        {
            var on = methods.Where(m => m.Value is JsonValue v && v.GetValueKind() == JsonValueKind.True).Select(m => m.Key.Replace('_', ' ')).ToList();
            text.Append("- methods: ").Append(on.Count == 0 ? "none" : string.Join(", ", on)).Append('\n');
        }
        else
        {
            text.Append("- methods: ").Append(NotShown).Append('\n');
        }

        text.Append("- OAuth providers: ").Append(auth["oauth_providers"] is JsonArray providers
            ? providers.Count == 0 ? "none" : string.Join(", ", providers.Select(Text))
            : NotShown).Append('\n');
        return text.ToString();
    }

    private static void List(StringBuilder text, JsonNode? section, Func<JsonObject, string> line)
    {
        if (section is not JsonArray items)
        {
            text.Append(NotShown).Append("\n\n");
            return;
        }

        if (items.Count == 0)
        {
            text.Append("None yet.\n\n");
            return;
        }

        foreach (var item in items.OfType<JsonObject>())
        {
            text.Append("- ").Append(line(item)).Append('\n');
        }

        text.Append('\n');
    }

    /// <summary>A table as the server answers it, without its columns' defaults: a default is a value, and this output holds structure and names (spec 0070, AC-22).</summary>
    private static JsonObject Table(JsonObject source)
    {
        var table = Pick(source, "name", "columns", "rules");
        foreach (var column in (table["columns"] as JsonArray ?? []).OfType<JsonObject>())
        {
            column.Remove("default");
        }

        return table;
    }

    private static JsonObject Pick(JsonObject source, params string[] names)
    {
        var picked = new JsonObject();
        foreach (var name in names)
        {
            picked[name] = source[name]?.DeepClone();
        }

        return picked;
    }

    /// <summary>One read; null when the credential may not read it (<c>403</c>), every other failure ends the command.</summary>
    private static async Task<JsonObject?> ReadAsync(ApiClient api, ProjectRef project, string path, CancellationToken cancellationToken)
    {
        try
        {
            JsonObject? answer = null;
            await DbCommands.InProjectAsync(project, async () =>
            {
                var raw = await api.RawAsync(HttpMethod.Get, path, null, DbCommands.InProject(project), cancellationToken).ConfigureAwait(false);
                answer = OperationOutput.ParseObject(raw, api.BaseUrl);
            }).ConfigureAwait(false);
            return answer;
        }
        catch (CliException e) when (e.Status == 403)
        {
            return null;
        }
    }

    /// <summary>Every page of a list, or null when it is refused.</summary>
    private static async Task<List<JsonObject>?> AllAsync(ApiClient api, ProjectRef project, string path, CancellationToken cancellationToken)
    {
        var all = new List<JsonObject>();
        string? cursor = null;
        do
        {
            var page = await ReadAsync(api, project, $"{path}?limit={OperationCommand.AllPageSize}{(cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor))}", cancellationToken)
                .ConfigureAwait(false);
            if (page is null)
            {
                return null;
            }

            all.AddRange((page["data"] as JsonArray ?? []).OfType<JsonObject>());
            cursor = page["next_cursor"] is JsonValue next ? next.GetValue<string>() : null;
        }
        while (cursor is not null);

        return all;
    }

    private static string Text(JsonNode? node) => node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : node?.ToJsonString() ?? "-";
}
