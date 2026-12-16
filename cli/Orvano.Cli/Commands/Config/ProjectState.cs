using System.Text.Json.Nodes;
using Orvano.Cli.Commands.Db;
using Orvano.Cli.Core;
using Orvano.Cli.Core.Operations;
using Orvano.Wire.Config;

namespace Orvano.Cli.Commands.Config;

/// <summary>A section the credential could not read (spec 0075, AC-5): an agent token's <c>403</c>.</summary>
internal sealed record SkippedSection(string Section, string Code);

/// <summary>
/// What the project holds for each managed part (spec 0075, *Reads*): the answers <see cref="ConfigExport"/> shapes,
/// the applied migrations, and the sections skipped for an agent token.
/// </summary>
internal sealed class ProjectState
{
    /// <summary>The page size every list is walked with.</summary>
    public const int PageSize = 100;

    /// <summary>At most this many per entry reads at a time.</summary>
    public const int MaxParallelReads = 4;

    public required ConfigAnswers Answers { get; init; }

    /// <summary>The applied migrations of <c>default</c>, when <c>database</c> was read.</summary>
    public IReadOnlyList<MigrationBody>? Applied => AppliedBy?.GetValueOrDefault(ConfigExport.DefaultDatabase);

    /// <summary>
    /// The applied migrations of each database the project has, by name, <c>default</c> first then by name, when
    /// <c>database</c> was read (spec 0094, AC-23). Only <c>default</c> when the database list could not be read.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<MigrationBody>>? AppliedBy { get; init; }

    /// <summary>The names of the databases the project has, <c>default</c> included, when the list was read.</summary>
    public IReadOnlyList<string>? DatabaseNames { get; init; }

    public required IReadOnlyList<SkippedSection> Skipped { get; init; }

    /// <summary>Reads <paramref name="sections"/> (any of <see cref="ConfigSections.All"/>).</summary>
    public static async Task<ProjectState> ReadAsync(ApiClient api, ProjectRef project, bool agent, IReadOnlySet<string> sections, CancellationToken cancellationToken)
    {
        var skipped = new List<SkippedSection>();
        var reader = new Reader(api, project, agent, skipped, cancellationToken);
        bool Wants(string section) => sections.Contains(section);

        var methods = Wants(ConfigSections.SignInMethods) ? await reader.ObjectAsync(ConfigSections.SignInMethods, "/v1/auth/sign_in_methods").ConfigureAwait(false) : null;
        var security = Wants(ConfigSections.Security) ? await reader.ObjectAsync(ConfigSections.Security, "/v1/auth/security_settings").ConfigureAwait(false) : null;
        var providers = Wants(ConfigSections.OAuthProviders) ? await reader.ListAsync(ConfigSections.OAuthProviders, "/v1/oauth_providers").ConfigureAwait(false) : null;
        var platforms = Wants(ConfigSections.Platforms) ? await reader.ListAsync(ConfigSections.Platforms, "/v1/platforms").ConfigureAwait(false) : null;
        var buckets = Wants(ConfigSections.Buckets) ? await reader.ListAsync(ConfigSections.Buckets, "/v1/storage/buckets").ConfigureAwait(false) : null;

        // The database list serves both databases and database: each database's migrations are read (spec 0094, AC-23).
        List<JsonObject>? databases = null;
        if (Wants(ConfigSections.Databases) || Wants(ConfigSections.Database))
        {
            databases = await reader.ListAsync(Wants(ConfigSections.Databases) ? ConfigSections.Databases : ConfigSections.Database, "/v1/db/databases")
                .ConfigureAwait(false);
        }

        var names = databases is null ? null : NamesOf(databases);
        Dictionary<string, IReadOnlyList<MigrationBody>>? applied = null;
        if (Wants(ConfigSections.Database) && skipped.All(s => s.Section != ConfigSections.Database))
        {
            try
            {
                applied = new Dictionary<string, IReadOnlyList<MigrationBody>>(StringComparer.Ordinal);
                foreach (var name in names ?? [ConfigExport.DefaultDatabase])
                {
                    applied[name] = await DbCommands.ListAppliedAsync(api, project, name, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (CliException e) when (agent && e.Status == 403)
            {
                applied = null;
                skipped.Add(new SkippedSection(ConfigSections.Database, e.Code));
            }
        }

        var rooms = Wants(ConfigSections.Rooms) ? await reader.ListAsync(ConfigSections.Rooms, "/v1/realtime/room_rules").ConfigureAwait(false) : null;
        var topics = Wants(ConfigSections.Topics) ? await reader.ListAsync(ConfigSections.Topics, agent ? "/v1/topics" : "/v1/email/topics").ConfigureAwait(false) : null;

        List<JsonObject>? templates = null;
        if (Wants(ConfigSections.Templates))
        {
            var path = agent ? "/v1/templates" : "/v1/email/templates";
            var summaries = await reader.ListAsync(ConfigSections.Templates, path).ConfigureAwait(false);
            if (summaries is not null)
            {
                templates = [.. await reader.EachAsync(summaries, s => reader.ObjectAsync(ConfigSections.Templates, $"{path}/{Uri.EscapeDataString(Text(s, "key"))}"))
                    .ConfigureAwait(false)];
            }
        }

        List<JsonObject>? functions = null;
        if (Wants(ConfigSections.Functions))
        {
            var list = await reader.ListAsync(ConfigSections.Functions, "/v1/functions").ConfigureAwait(false);
            if (list is not null)
            {
                functions = [.. await reader.EachAsync(list, async function =>
                {
                    var triggers = await reader.ObjectAsync(ConfigSections.Functions, $"/v1/functions/{Uri.EscapeDataString(Text(function, "name"))}/triggers").ConfigureAwait(false);
                    var copy = (JsonObject)function.DeepClone();
                    copy["triggers"] = triggers?["data"]?.DeepClone() ?? new JsonArray();
                    return copy;
                }).ConfigureAwait(false)];
            }
        }

        var secrets = Wants(ConfigSections.Secrets) ? await reader.ListAsync(ConfigSections.Secrets, "/v1/secrets").ConfigureAwait(false) : null;
        var webhooks = Wants(ConfigSections.Webhooks) ? await reader.ListAsync(ConfigSections.Webhooks, "/v1/webhooks").ConfigureAwait(false) : null;

        // A section an agent could not read in part (one template, one function's triggers) is skipped whole.
        bool Read(string section) => skipped.All(s => s.Section != section);
        return new ProjectState
        {
            Answers = new ConfigAnswers
            {
                SignInMethods = Read(ConfigSections.SignInMethods) ? methods : null,
                Security = Read(ConfigSections.Security) ? security : null,
                OAuthProviders = Read(ConfigSections.OAuthProviders) ? providers : null,
                Platforms = Read(ConfigSections.Platforms) ? platforms : null,
                Buckets = Read(ConfigSections.Buckets) ? buckets : null,
                Databases = Wants(ConfigSections.Databases) && Read(ConfigSections.Databases) ? databases : null,
                Database = applied is not null,
                Rooms = Read(ConfigSections.Rooms) ? rooms : null,
                Topics = Read(ConfigSections.Topics) ? topics : null,
                Templates = Read(ConfigSections.Templates) ? templates : null,
                Functions = Read(ConfigSections.Functions) ? functions : null,
                Secrets = Read(ConfigSections.Secrets) ? secrets : null,
                Webhooks = Read(ConfigSections.Webhooks) ? webhooks : null,
            },
            AppliedBy = applied,
            DatabaseNames = names,
            Skipped = [.. skipped.DistinctBy(s => s.Section).OrderBy(s => ConfigSections.Rank(s.Section))],
        };
    }

    internal static string Text(JsonObject source, string field) => source[field]?.GetValue<string>() ?? "";

    // default first, then by name, as the list answers them; default even if the answer left it out.
    private static List<string> NamesOf(List<JsonObject> databases) =>
        [ConfigExport.DefaultDatabase, .. databases.Select(d => Text(d, "name")).Where(n => n.Length > 0 && n != ConfigExport.DefaultDatabase)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    private sealed class Reader(ApiClient api, ProjectRef project, bool agent, List<SkippedSection> skipped, CancellationToken cancellationToken)
    {
        private readonly Lock _lock = new();

        public async Task<JsonObject?> ObjectAsync(string section, string path)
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
            catch (CliException e) when (agent && e.Status == 403)
            {
                lock (_lock)
                {
                    skipped.Add(new SkippedSection(section, e.Code));
                }

                return null;
            }
        }

        public async Task<List<JsonObject>?> ListAsync(string section, string path)
        {
            var all = new List<JsonObject>();
            string? cursor = null;
            do
            {
                var page = await ObjectAsync(section, $"{path}?limit={PageSize}{(cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor))}").ConfigureAwait(false);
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

        /// <summary>One read per entry, at most <see cref="MaxParallelReads"/> at a time, answers in entry order; a refused one is left out.</summary>
        public async Task<IEnumerable<JsonObject>> EachAsync(List<JsonObject> entries, Func<JsonObject, Task<JsonObject?>> read)
        {
            var results = new JsonObject?[entries.Count];
            using var gate = new SemaphoreSlim(MaxParallelReads);
            await Task.WhenAll(entries.Select(async (entry, i) =>
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    results[i] = await read(entry).ConfigureAwait(false);
                }
                finally
                {
                    gate.Release();
                }
            })).ConfigureAwait(false);
            return results.OfType<JsonObject>();
        }
    }
}
