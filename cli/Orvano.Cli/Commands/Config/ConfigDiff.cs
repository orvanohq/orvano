using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Orvano.Cli.Core;
using Orvano.Wire.Config;

namespace Orvano.Cli.Commands.Config;

/// <summary>How a diff is worked out.</summary>
/// <param name="Agent">An agent token makes the changes (AC-19).</param>
/// <param name="SetSecrets">Send OAuth secrets of configured providers again (AC-17).</param>
/// <param name="DeployAll">Deploy every function with a <c>source</c> (AC-20).</param>
/// <param name="Env">Reads an environment variable (<see langword="null"/> when unset or empty).</param>
/// <param name="RootPath">The project root, which <c>source</c> paths are under.</param>
internal sealed record DiffOptions(bool Agent, bool SetSecrets, bool DeployAll, Func<string, string?> Env, string RootPath);

/// <summary>What the diff found besides changes.</summary>
internal sealed class DiffResult
{
    public List<ConfigChange> Changes { get; } = [];

    /// <summary>Sections left out of the file (AC-2).</summary>
    public List<string> Unmanaged { get; } = [];

    public List<string> MissingSecrets { get; } = [];

    public List<string> UnlistedSecrets { get; } = [];

    /// <summary>The SHA-256 of each webhook URL read from the environment, by variable (AC-12).</summary>
    public SortedDictionary<string, string> EnvUrlHashes { get; } = new(StringComparer.Ordinal);

    /// <summary>Webhook URLs to show for each change key (a resolved URL is never shown).</summary>
    public bool Managed(string section) => !Unmanaged.Contains(section);
}

/// <summary>
/// Works out the changes that turn the project into the file (spec 0075, *Diff rules*, *Order*, *Who applies*): the
/// file's entries against the project's, both in file shape (<see cref="ConfigExport"/>), field by field.
/// </summary>
internal static class ConfigDiff
{
    /// <summary>The lists compared as sets.</summary>
    public static readonly IReadOnlySet<string> SetFields = new HashSet<string>(StringComparer.Ordinal)
    {
        "read", "create", "update", "delete", "invoke", "join", "send", "events", "allowed_mime_types", "native_client_ids",
    };

    private static readonly string[] RuleLists = ["read", "create", "update", "delete"];

    /// <summary>The changes and findings for <paramref name="file"/> against <paramref name="state"/>.</summary>
    public static DiffResult Diff(JsonObject file, ProjectState state, DiffOptions options)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(options);
        var result = new DiffResult();
        var problems = new List<CliFieldError>();
        foreach (var section in ConfigSections.All)
        {
            if (SectionOf(file, section) is null)
            {
                result.Unmanaged.Add(section);
            }
        }

        var answers = state.Answers;
        var diff = new Differ(result, problems, options);
        if (SectionOf(file, ConfigSections.SignInMethods) is JsonObject methods && answers.SignInMethods is { } methodsNow)
        {
            diff.SignInMethods(methods, ConfigExport.SignInMethods(methodsNow));
        }

        if (SectionOf(file, ConfigSections.Security) is JsonObject security && answers.Security is { } securityNow)
        {
            diff.Security(security, ConfigExport.Security(securityNow));
        }

        if (SectionOf(file, ConfigSections.OAuthProviders) is JsonObject providers && answers.OAuthProviders is { } providersNow)
        {
            diff.OAuthProviders(providers, providersNow);
        }

        if (SectionOf(file, ConfigSections.Platforms) is JsonArray platforms && answers.Platforms is { } platformsNow)
        {
            diff.Platforms(platforms, platformsNow);
        }

        if (SectionOf(file, ConfigSections.Buckets) is JsonObject buckets && answers.Buckets is { } bucketsNow)
        {
            diff.Buckets(buckets, bucketsNow);
        }

        if (SectionOf(file, ConfigSections.Databases) is JsonArray databases && answers.Databases is { } databasesNow)
        {
            diff.Databases(databases, databasesNow);
        }

        if (SectionOf(file, ConfigSections.Rooms) is JsonObject rooms && answers.Rooms is { } roomsNow)
        {
            diff.Rooms(rooms, roomsNow);
        }

        if (SectionOf(file, ConfigSections.Topics) is JsonObject topics && answers.Topics is { } topicsNow)
        {
            diff.Topics(topics, topicsNow);
        }

        if (SectionOf(file, ConfigSections.Templates) is JsonObject templates && answers.Templates is { } templatesNow)
        {
            diff.Templates(templates, templatesNow);
        }

        if (SectionOf(file, ConfigSections.Functions) is JsonObject functions && answers.Functions is { } functionsNow)
        {
            diff.Functions(functions, functionsNow);
        }

        if (SectionOf(file, ConfigSections.Secrets) is JsonArray secrets && answers.Secrets is { } secretsNow)
        {
            var have = secretsNow.Select(s => s["name"]?.GetValue<string>() ?? "").ToHashSet(StringComparer.Ordinal);
            var want = secrets.Select(s => s!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
            result.MissingSecrets.AddRange(want.Where(n => !have.Contains(n)).Order(StringComparer.Ordinal));
            result.UnlistedSecrets.AddRange(have.Where(n => !want.Contains(n)).Order(StringComparer.Ordinal));
        }

        if (SectionOf(file, ConfigSections.Webhooks) is JsonArray webhooks && answers.Webhooks is { } webhooksNow)
        {
            diff.Webhooks(webhooks, webhooksNow);
        }

        if (problems.Count > 0)
        {
            throw CliErrors.OrvanoJsonInvalid(ConfigFile.Name, problems);
        }

        var id = 1;
        foreach (var change in result.Changes.OrderBy(c => c.OrderKey.Phase).ThenBy(c => c.OrderKey.Step).ThenBy(c => c.OrderKey.Key, StringComparer.Ordinal).ToList())
        {
            change.Id = id++;
        }

        result.Changes.Sort((a, b) => a.Id.CompareTo(b.Id));
        return result;
    }

    /// <summary>The part of the file at a section's path, or <see langword="null"/> when it is left out.</summary>
    public static JsonNode? SectionOf(JsonObject file, string section)
    {
        JsonNode? node = file;
        foreach (var name in ConfigSections.PathOf(section))
        {
            node = node is JsonObject obj && obj.TryGetPropertyValue(name, out var child) ? child : null;
        }

        return node;
    }

    /// <summary>Whether two values are the same, a set field compared as a sorted list.</summary>
    public static bool Same(string field, JsonNode? a, JsonNode? b) =>
        SetFields.Contains(field) && (a is JsonArray || b is JsonArray)
            ? JsonNode.DeepEquals(ConfigExport.SortedList(a), ConfigExport.SortedList(b))
            : JsonNode.DeepEquals(a, b);

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private sealed class Differ(DiffResult result, List<CliFieldError> problems, DiffOptions options)
    {
        private bool Agent => options.Agent;

        private void Add(ConfigChange change) => result.Changes.Add(change);

        private static JsonObject FromTo(JsonNode? from, JsonNode? to) => new() { ["from"] = from?.DeepClone(), ["to"] = to?.DeepClone() };

        // The fields of want that differ from have (have null: every field), and the body that sends them.
        private static (JsonObject Fields, JsonObject Body) Compare(JsonObject want, JsonObject? have, IEnumerable<string> fields)
        {
            var shown = new JsonObject();
            var body = new JsonObject();
            foreach (var field in fields)
            {
                if (!want.TryGetPropertyValue(field, out var value))
                {
                    continue;
                }

                var current = have?[field];
                if (have is not null && Same(field, value, current))
                {
                    continue;
                }

                shown[field] = FromTo(current, SetFields.Contains(field) && value is JsonArray ? ConfigExport.SortedList(value) : value);
                body[field] = value?.DeepClone();
            }

            return (shown, body);
        }

        private void Require(JsonObject entry, string path, params string[] fields)
        {
            foreach (var field in fields.Where(f => !entry.ContainsKey(f)))
            {
                problems.Add(new CliFieldError(ConfigSchema.Child(path, field), "required_to_create", "is required to create this entry, which the project does not have yet."));
            }
        }

        private static string Escape(string key) => Uri.EscapeDataString(key);

        // ---- auth ------------------------------------------------------------------------------------------------

        public void SignInMethods(JsonObject want, JsonObject have)
        {
            var (fields, body) = Compare(want, have, ["password", "magic_link", "passcode", "sign_up"]);
            if (fields.Count > 0)
            {
                Add(new ConfigChange
                {
                    Section = ConfigSections.SignInMethods,
                    Action = ChangeAction.Update,
                    Step = 1,
                    Fields = fields,
                    Method = HttpMethod.Patch,
                    Path = "/v1/auth/sign_in_methods",
                    Body = body,
                });
            }
        }

        public void Security(JsonObject want, JsonObject have)
        {
            var fields = new JsonObject();
            var body = new JsonObject();
            if (want["limits"] is JsonObject limits)
            {
                var sent = new JsonObject();
                foreach (var (name, limit) in limits)
                {
                    var current = have["limits"]?[name];
                    if (!JsonNode.DeepEquals(limit, current))
                    {
                        fields[$"limits.{name}"] = FromTo(current, limit);
                        sent[name] = limit?.DeepClone();
                    }
                }

                if (sent.Count > 0)
                {
                    body["limits"] = sent;
                }
            }

            var (rest, restBody) = Compare(want, have, ["sign_in_lock", "password_min_length", "breached_password_check"]);
            foreach (var (field, value) in rest)
            {
                fields[field] = value?.DeepClone();
                body[field] = restBody[field]?.DeepClone();
            }

            if (fields.Count > 0)
            {
                Add(new ConfigChange
                {
                    Section = ConfigSections.Security,
                    Action = ChangeAction.Update,
                    Step = 2,
                    Fields = fields,
                    Who = Agent ? Who.Person : Who.You,
                    Method = HttpMethod.Patch,
                    Path = "/v1/auth/security_settings",
                    Body = body,
                });
            }
        }

        public void OAuthProviders(JsonObject want, IReadOnlyList<JsonObject> now)
        {
            var configured = now.Where(p => p["configured"] is JsonValue c && c.GetValue<bool>()).ToDictionary(p => p["provider"]!.GetValue<string>(), StringComparer.Ordinal);
            var who = Agent ? Who.Person : Who.You;
            foreach (var (name, node) in want.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                var entry = (JsonObject)node!;
                var path = ConfigSchema.Child("auth.oauth_providers", name);
                var secretField = name == "apple" ? "apple_private_key" : "client_secret";
                var plain = name == "apple"
                    ? new[] { "enabled", "client_id", "apple_team_id", "apple_key_id", "native_client_ids" }
                    : ["enabled", "client_id", "native_client_ids"];
                configured.TryGetValue(name, out var current);
                var (fields, body) = Compare(entry, current is null ? null : ConfigExport.OAuthProvider(current), plain);

                var variable = entry[secretField]?["env"]?.GetValue<string>();
                var hasSecret = current?["has_secret"] is JsonValue h && h.GetValue<bool>();
                if (current is null)
                {
                    Require(entry, path, name == "apple" ? ["client_id", "apple_team_id", "apple_key_id", "apple_private_key"] : ["client_id", "client_secret"]);
                }

                if (variable is not null && (current is null || !hasSecret || options.SetSecrets))
                {
                    var value = options.Env(variable);
                    if (value is null && (current is null || !hasSecret))
                    {
                        throw CliErrors.EnvMissing(variable, ConfigSchema.Child(path, secretField));
                    }

                    if (value is not null)
                    {
                        fields[secretField] = FromTo(hasSecret ? "set" : null, $"env:{variable}");
                        body[secretField] = value;
                    }
                }

                if (fields.Count > 0)
                {
                    Add(new ConfigChange
                    {
                        Section = ConfigSections.OAuthProviders,
                        Key = name,
                        Action = current is null ? ChangeAction.Create : ChangeAction.Update,
                        Step = 3,
                        Fields = fields,
                        Who = who,
                        Method = HttpMethod.Patch,
                        Path = $"/v1/oauth_providers/{Escape(name)}",
                        Body = body,
                    });
                }
            }

            foreach (var name in configured.Keys.Where(k => !want.ContainsKey(k)).Order(StringComparer.Ordinal))
            {
                Add(new ConfigChange
                {
                    Section = ConfigSections.OAuthProviders,
                    Key = name,
                    Action = ChangeAction.Delete,
                    Step = 3,
                    Who = who,
                    Confirm = $"oauth:{name}",
                    Method = HttpMethod.Delete,
                    Path = $"/v1/oauth_providers/{Escape(name)}",
                });
            }
        }

        // ---- platforms -------------------------------------------------------------------------------------------

        public void Platforms(JsonArray want, IReadOnlyList<JsonObject> now)
        {
            static string KeyOf(JsonObject p) => $"{p["type"]?.GetValue<string>()} {p["identifier"]?.GetValue<string>()}";
            var repeated = now.GroupBy(KeyOf, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
            if (repeated is not null)
            {
                throw CliErrors.ConfigAmbiguous(
                    $"The project has {repeated.Count()} platforms {repeated.Key}: {string.Join(", ", repeated.Select(p => p["id"]?.GetValue<string>()))}.",
                    "Delete one in the console (Settings, Platforms), or leave platforms out of orvano.json.");
            }

            var have = now.ToDictionary(KeyOf, StringComparer.Ordinal);
            var who = Agent ? Who.Person : Who.You;
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in want.OfType<JsonObject>())
            {
                var key = KeyOf(entry);
                keys.Add(key);
                if (!have.TryGetValue(key, out var current))
                {
                    var (fields, body) = Compare(entry, null, ["type", "name", "identifier"]);
                    Add(new ConfigChange
                    {
                        Section = ConfigSections.Platforms,
                        Key = key,
                        Action = ChangeAction.Create,
                        Step = 4,
                        Fields = fields,
                        Who = who,
                        Method = HttpMethod.Post,
                        Path = "/v1/platforms",
                        Body = body,
                    });
                }
                else
                {
                    var (fields, body) = Compare(entry, ConfigExport.Platform(current), ["name"]);
                    if (fields.Count > 0)
                    {
                        Add(new ConfigChange
                        {
                            Section = ConfigSections.Platforms,
                            Key = key,
                            Action = ChangeAction.Update,
                            Step = 4,
                            Fields = fields,
                            Who = who,
                            Method = HttpMethod.Patch,
                            Path = $"/v1/platforms/{Escape(current["id"]!.GetValue<string>())}",
                            Body = body,
                        });
                    }
                }
            }

            foreach (var (key, current) in have.Where(p => !keys.Contains(p.Key)).OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                Add(new ConfigChange
                {
                    Section = ConfigSections.Platforms,
                    Key = key,
                    Action = ChangeAction.Delete,
                    Step = 4,
                    Who = who,
                    Method = HttpMethod.Delete,
                    Path = $"/v1/platforms/{Escape(current["id"]!.GetValue<string>())}",
                });
            }
        }

        // ---- storage ---------------------------------------------------------------------------------------------

        public void Buckets(JsonObject want, IReadOnlyList<JsonObject> now)
        {
            var have = now.ToDictionary(b => b["name"]!.GetValue<string>(), StringComparer.Ordinal);
            foreach (var (name, node) in want.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                var entry = (JsonObject)node!;
                have.TryGetValue(name, out var raw);
                var current = raw is null ? null : ConfigExport.Bucket(raw);
                var (fields, body) = Compare(entry, current, ["max_file_size", "allowed_mime_types", "public"]);
                if (entry["rules"] is JsonObject rules)
                {
                    var sent = new JsonObject();
                    foreach (var list in RuleLists.Where(rules.ContainsKey))
                    {
                        var now2 = current?["rules"]?[list];
                        if (current is null || !Same(list, rules[list], now2))
                        {
                            fields[$"rules.{list}"] = FromTo(now2, ConfigExport.SortedList(rules[list]));
                            sent[list] = rules[list]?.DeepClone();
                        }
                    }

                    if (sent.Count > 0)
                    {
                        body["rules"] = sent;
                    }
                }

                var path = current is null ? "/v1/storage/buckets" : $"/v1/storage/buckets/{Escape(name)}";
                var method = current is null ? HttpMethod.Post : HttpMethod.Patch;
                if (current is null)
                {
                    body["name"] = name;
                }

                ConfigChange? forPerson = null;
                if (Agent && (body.ContainsKey("rules") || body.ContainsKey("public")))
                {
                    // AC-19: the rules part is a person's. A create leaves it out and gets the defaults (public false,
                    // empty lists); only what then still differs from the file is left for a person.
                    var personFields = new JsonObject();
                    var personBody = new JsonObject();
                    foreach (var field in fields.Select(f => f.Key).Where(f => f == "public" || f.StartsWith("rules.", StringComparison.Ordinal)).ToList())
                    {
                        var to = fields[field]!["to"];
                        var from = current is null ? (field == "public" ? JsonValue.Create(false) : new JsonArray()) : fields[field]!["from"];
                        fields.Remove(field);
                        if (Same(field.Split('.')[^1], from, to))
                        {
                            continue;
                        }

                        personFields[field] = FromTo(from, to);
                        if (field == "public")
                        {
                            personBody["public"] = to?.DeepClone();
                        }
                        else
                        {
                            ((JsonObject)(personBody["rules"] ??= new JsonObject()))[field["rules.".Length..]] = to?.DeepClone();
                        }
                    }

                    body.Remove("rules");
                    body.Remove("public");
                    if (personFields.Count > 0)
                    {
                        forPerson = new ConfigChange
                        {
                            Section = ConfigSections.Buckets,
                            Key = name,
                            Action = ChangeAction.Update,
                            Step = 5,
                            Fields = personFields,
                            Who = Who.Person,
                            DependsOnCreate = current is null,
                            Method = HttpMethod.Patch,
                            Path = $"/v1/storage/buckets/{Escape(name)}",
                            Body = personBody,
                        };
                    }
                }

                if (current is null || fields.Count > 0)
                {
                    Add(new ConfigChange
                    {
                        Section = ConfigSections.Buckets,
                        Key = name,
                        Action = current is null ? ChangeAction.Create : ChangeAction.Update,
                        Step = 5,
                        Fields = fields,
                        Method = method,
                        Path = path,
                        Body = body,
                    });
                }

                if (forPerson is not null)
                {
                    Add(forPerson);
                }
            }

            foreach (var name in have.Keys.Where(k => !want.ContainsKey(k)).Order(StringComparer.Ordinal))
            {
                Add(Agent
                    ? new ConfigChange
                    {
                        Section = ConfigSections.Buckets,
                        Key = name,
                        Action = ChangeAction.RequestDelete,
                        Step = 5,
                        Who = Who.Approval,
                        Confirm = $"bucket:{name}",
                        Method = HttpMethod.Post,
                        Path = $"/v1/storage/buckets/{Escape(name)}/request_delete",
                        Body = [],
                    }
                    : new ConfigChange
                    {
                        Section = ConfigSections.Buckets,
                        Key = name,
                        Action = ChangeAction.Delete,
                        Step = 5,
                        Confirm = $"bucket:{name}",
                        Method = HttpMethod.Delete,
                        Path = $"/v1/storage/buckets/{Escape(name)}",
                    });
            }
        }

        // ---- databases (spec 0094, AC-23) ------------------------------------------------------------------------

        // Created before the migrations run (step 6), deleted after every other delete (ConfigChange.OrderKey).
        // default is never created or deleted; a database has no field to update (no rename, one type).
        public void Databases(JsonArray want, IReadOnlyList<JsonObject> now)
        {
            var have = now.Select(d => d["name"]?.GetValue<string>() ?? "").Where(n => n.Length > 0).ToHashSet(StringComparer.Ordinal);
            var listed = new HashSet<string>(StringComparer.Ordinal) { ConfigExport.DefaultDatabase };
            foreach (var entry in want.OfType<JsonObject>().OrderBy(e => e["name"]!.GetValue<string>(), StringComparer.Ordinal))
            {
                var name = entry["name"]!.GetValue<string>();
                if (!listed.Add(name) || have.Contains(name))
                {
                    continue;
                }

                var body = new JsonObject { ["name"] = name };
                var fields = new JsonObject { ["name"] = FromTo(null, name) };
                if (entry["type"] is JsonNode type)
                {
                    body["type"] = type.DeepClone();
                    fields["type"] = FromTo(null, type);
                }

                Add(new ConfigChange
                {
                    Section = ConfigSections.Databases,
                    Key = name,
                    Action = ChangeAction.Create,
                    Step = 6,
                    Fields = fields,
                    Method = HttpMethod.Post,
                    Path = "/v1/db/databases",
                    Body = body,
                });
            }

            foreach (var name in have.Where(n => !listed.Contains(n)).Order(StringComparer.Ordinal))
            {
                Add(Agent
                    ? new ConfigChange
                    {
                        Section = ConfigSections.Databases,
                        Key = name,
                        Action = ChangeAction.RequestDelete,
                        Step = 6,
                        Who = Who.Approval,
                        Confirm = $"database:{name}",
                        Method = HttpMethod.Post,
                        Path = $"/v1/db/databases/{Escape(name)}/request_delete",
                        Body = [],
                    }
                    : new ConfigChange
                    {
                        Section = ConfigSections.Databases,
                        Key = name,
                        Action = ChangeAction.Delete,
                        Step = 6,
                        Confirm = $"database:{name}",
                        Method = HttpMethod.Delete,
                        Path = $"/v1/db/databases/{Escape(name)}?confirm={Escape(name)}",
                    });
            }
        }

        // ---- realtime and email ----------------------------------------------------------------------------------

        public void Rooms(JsonObject want, IReadOnlyList<JsonObject> now) =>
            Map(ConfigSections.Rooms, 7, want, now, "prefix", ConfigExport.Room, ["join", "send"], "/v1/realtime/room_rules", "prefix",
                required: [], who: Agent ? Who.Person : Who.You, confirm: null);

        public void Topics(JsonObject want, IReadOnlyList<JsonObject> now) =>
            Map(ConfigSections.Topics, 8, want, now, "key", ConfigExport.Topic, ["name", "description", "self_service"], "/v1/email/topics", "key",
                required: ["name"], who: Agent ? Who.Person : Who.You, confirm: "topic");

        public void Templates(JsonObject want, IReadOnlyList<JsonObject> now) =>
            Map(ConfigSections.Templates, 9, want, now, "key", ConfigExport.Template, ["name", "description", "subject", "text", "html"], "/v1/email/templates", "key",
                required: ["name", "subject", "text"], who: Agent ? Who.Person : Who.You, confirm: null);

        // A map section whose create, update and delete all go to one collection path.
        private void Map(string section, int step, JsonObject want, IReadOnlyList<JsonObject> now, string keyField, Func<JsonObject, JsonObject> shape,
            string[] fieldNames, string collection, string bodyKey, string[] required, string who, string? confirm)
        {
            var have = now.ToDictionary(e => e[keyField]!.GetValue<string>(), StringComparer.Ordinal);
            foreach (var (key, node) in want.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                var entry = (JsonObject)node!;
                have.TryGetValue(key, out var raw);
                var (fields, body) = Compare(entry, raw is null ? null : shape(raw), fieldNames);
                if (raw is null)
                {
                    Require(entry, ConfigSchema.Child(section, key), required);
                    body[bodyKey] = key;
                    Add(new ConfigChange
                    {
                        Section = section,
                        Key = key,
                        Action = ChangeAction.Create,
                        Step = step,
                        Fields = fields,
                        Who = who,
                        Method = HttpMethod.Post,
                        Path = collection,
                        Body = body,
                    });
                }
                else if (fields.Count > 0)
                {
                    Add(new ConfigChange
                    {
                        Section = section,
                        Key = key,
                        Action = ChangeAction.Update,
                        Step = step,
                        Fields = fields,
                        Who = who,
                        Method = HttpMethod.Patch,
                        Path = $"{collection}/{Escape(key)}",
                        Body = body,
                    });
                }
            }

            foreach (var key in have.Keys.Where(k => !want.ContainsKey(k)).Order(StringComparer.Ordinal))
            {
                Add(new ConfigChange
                {
                    Section = section,
                    Key = key,
                    Action = ChangeAction.Delete,
                    Step = step,
                    Who = who,
                    Confirm = confirm is null ? null : $"{confirm}:{key}",
                    Method = HttpMethod.Delete,
                    Path = $"{collection}/{Escape(key)}",
                });
            }
        }

        // ---- functions -------------------------------------------------------------------------------------------

        public void Functions(JsonObject want, IReadOnlyList<JsonObject> now)
        {
            var have = now.ToDictionary(f => f["name"]!.GetValue<string>(), StringComparer.Ordinal);
            foreach (var (name, node) in want.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                var entry = (JsonObject)node!;
                var path = ConfigSchema.Child("functions", name);
                have.TryGetValue(name, out var raw);
                var current = raw is null ? null : ConfigExport.Function(raw);
                var (fields, body) = Compare(entry, current, ["runtime", "timeout_ms", "memory_mb", "concurrency", "invoke"]);
                var functionPath = $"/v1/functions/{Escape(name)}";
                if (current is null)
                {
                    Require(entry, path, "runtime");
                    body["name"] = name;
                }

                ConfigChange? forPerson = null;
                if (Agent && fields.ContainsKey("invoke"))
                {
                    // AC-19: invoke is a rules change; a create starts with no invoke rule.
                    var to = fields["invoke"]!["to"];
                    var from = current is null ? new JsonArray() : fields["invoke"]!["from"];
                    fields.Remove("invoke");
                    body.Remove("invoke");
                    if (!Same("invoke", from, to))
                    {
                        forPerson = new ConfigChange
                        {
                            Section = ConfigSections.Functions,
                            Key = name,
                            Action = ChangeAction.Update,
                            Step = 10,
                            Who = Who.Person,
                            Fields = new JsonObject { ["invoke"] = FromTo(from, to) },
                            DependsOnCreate = current is null,
                            Method = HttpMethod.Patch,
                            Path = functionPath,
                            Body = new JsonObject { ["invoke"] = to?.DeepClone() },
                        };
                    }
                }

                if (current is null || fields.Count > 0)
                {
                    Add(new ConfigChange
                    {
                        Section = ConfigSections.Functions,
                        Key = name,
                        Action = current is null ? ChangeAction.Create : ChangeAction.Update,
                        Step = 10,
                        Fields = fields,
                        Method = current is null ? HttpMethod.Post : HttpMethod.Patch,
                        Path = current is null ? "/v1/functions" : functionPath,
                        Body = body,
                    });
                }

                if (forPerson is not null)
                {
                    Add(forPerson);
                }

                if (entry["triggers"] is JsonArray triggers)
                {
                    Triggers(name, triggers, raw?["triggers"] as JsonArray, created: current is null);
                }

                if (entry["source"] is JsonValue source)
                {
                    var written = source.GetValue<string>();
                    var folder = ConfigFile.SourceFolder(options.RootPath, written);
                    if (folder is null || !Directory.Exists(folder))
                    {
                        throw CliErrors.SourceMissing(name, written);
                    }

                    if (current is null || raw?["active_deployment"] is not JsonObject || options.DeployAll)
                    {
                        Add(new ConfigChange
                        {
                            Section = ConfigSections.Functions,
                            Key = name,
                            Action = ChangeAction.Deploy,
                            Step = 12,
                            DependsOnCreate = current is null,
                            Function = name,
                            Deploy = (name, folder, written),
                        });
                    }
                }
            }

            foreach (var name in have.Keys.Where(k => !want.ContainsKey(k)).Order(StringComparer.Ordinal))
            {
                Add(Agent
                    ? new ConfigChange
                    {
                        Section = ConfigSections.Functions,
                        Key = name,
                        Action = ChangeAction.RequestDelete,
                        Step = 10,
                        Who = Who.Approval,
                        Confirm = $"function:{name}",
                        Method = HttpMethod.Post,
                        Path = $"/v1/functions/{Escape(name)}/request_delete",
                        Body = [],
                    }
                    : new ConfigChange
                    {
                        Section = ConfigSections.Functions,
                        Key = name,
                        Action = ChangeAction.Delete,
                        Step = 10,
                        Confirm = $"function:{name}",
                        Method = HttpMethod.Delete,
                        Path = $"/v1/functions/{Escape(name)}",
                    });
            }
        }

        private void Triggers(string function, JsonArray want, JsonArray? now, bool created)
        {
            var have = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            foreach (var trigger in (now ?? []).OfType<JsonObject>())
            {
                have.TryAdd(ConfigExport.TriggerKey(ConfigExport.Trigger(trigger)), trigger);
            }

            var collection = $"/v1/functions/{Escape(function)}/triggers";
            var keys = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < want.Count; i++)
            {
                var entry = (JsonObject)want[i]!;
                var key = ConfigExport.TriggerKey(entry);
                keys.Add(key);
                var shownKey = $"{function} {key}";
                have.TryGetValue(key, out var raw);
                var fieldNames = new[] { "kind", "events", "cron", "time_zone", "description", "enabled" };
                var (fields, body) = Compare(entry, raw is null ? null : ConfigExport.Trigger(raw), raw is null ? fieldNames : ["description", "enabled"]);
                if (raw is null)
                {
                    var path = ConfigSchema.Index(ConfigSchema.Child(ConfigSchema.Child("functions", function), "triggers"), i);
                    Require(entry, path, entry["kind"]?.GetValue<string>() == "cron" ? ["kind", "cron"] : ["kind", "events"]);
                    Add(new ConfigChange
                    {
                        Section = ConfigChange.Triggers,
                        Key = shownKey,
                        Action = ChangeAction.Create,
                        Step = 11,
                        Fields = fields,
                        DependsOnCreate = created,
                        Function = function,
                        Method = HttpMethod.Post,
                        Path = collection,
                        Body = body,
                    });
                }
                else if (fields.Count > 0)
                {
                    Add(new ConfigChange
                    {
                        Section = ConfigChange.Triggers,
                        Key = shownKey,
                        Action = ChangeAction.Update,
                        Step = 11,
                        Fields = fields,
                        Method = HttpMethod.Patch,
                        Path = $"{collection}/{Escape(raw["id"]!.GetValue<string>())}",
                        Body = body,
                    });
                }
            }

            foreach (var (key, raw) in have.Where(p => !keys.Contains(p.Key)).OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                Add(new ConfigChange
                {
                    Section = ConfigChange.Triggers,
                    Key = $"{function} {key}",
                    Action = ChangeAction.Delete,
                    Step = 11,
                    Who = Agent ? Who.Person : Who.You,
                    Method = HttpMethod.Delete,
                    Path = $"{collection}/{Escape(raw["id"]!.GetValue<string>())}",
                });
            }
        }

        // ---- webhooks --------------------------------------------------------------------------------------------

        public void Webhooks(JsonArray want, IReadOnlyList<JsonObject> now)
        {
            var repeated = now.GroupBy(w => w["url"]?.GetValue<string>() ?? "", StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
            if (repeated is not null)
            {
                throw CliErrors.ConfigAmbiguous(
                    $"The project has {repeated.Count()} webhooks with the URL {ConfigSecrets.ShowUrl(repeated.Key)}: {string.Join(", ", repeated.Select(w => w["id"]?.GetValue<string>()))}.",
                    "Delete one (orvano webhooks delete <id>), or leave webhooks out of orvano.json.");
            }

            var have = now.ToDictionary(w => w["url"]!.GetValue<string>(), StringComparer.Ordinal);
            var entries = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = 0; i < want.Count; i++)
            {
                var entry = (JsonObject)want[i]!;
                var path = ConfigSchema.Index("webhooks", i);
                string url;
                string shown;
                if (entry["url"] is JsonObject env)
                {
                    var variable = env["env"]!.GetValue<string>();
                    url = options.Env(variable) ?? throw CliErrors.EnvMissing(variable, ConfigSchema.Child(path, "url"));
                    shown = $"env:{variable}";
                    result.EnvUrlHashes[variable] = Hash(url);
                }
                else
                {
                    url = entry["url"]!.GetValue<string>();
                    shown = ConfigSecrets.ShowUrl(url);
                }

                // Two entries can name one URL through the environment, which the file alone does not show.
                if (!entries.TryAdd(url, i))
                {
                    problems.Add(new CliFieldError(ConfigSchema.Child(path, "url"), "duplicate", $"names the same URL as {ConfigSchema.Index("webhooks", entries[url])}. Keep one entry for it."));
                    continue;
                }

                have.TryGetValue(url, out var raw);
                var (fields, body) = Compare(entry, raw is null ? null : ConfigExport.Webhook(raw), ["events", "description", "enabled"]);
                if (raw is null)
                {
                    Require(entry, path, "events");
                    fields.Insert(0, "url", FromTo(null, shown));
                    body["url"] = url;
                    Add(new ConfigChange
                    {
                        Section = ConfigSections.Webhooks,
                        Key = shown,
                        Action = ChangeAction.Create,
                        Step = 13,
                        Fields = fields,
                        Method = HttpMethod.Post,
                        Path = "/v1/webhooks",
                        Body = body,
                    });
                }
                else if (fields.Count > 0)
                {
                    Add(new ConfigChange
                    {
                        Section = ConfigSections.Webhooks,
                        Key = shown,
                        Action = ChangeAction.Update,
                        Step = 13,
                        Fields = fields,
                        Method = HttpMethod.Patch,
                        Path = $"/v1/webhooks/{Escape(raw["id"]!.GetValue<string>())}",
                        Body = body,
                    });
                }
            }

            foreach (var (url, raw) in have.Where(p => !entries.ContainsKey(p.Key)).OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                Add(new ConfigChange
                {
                    Section = ConfigSections.Webhooks,
                    Key = ConfigSecrets.ShowUrl(url),
                    Action = ChangeAction.Delete,
                    Step = 13,
                    Who = Agent ? Who.Person : Who.You,
                    Method = HttpMethod.Delete,
                    Path = $"/v1/webhooks/{Escape(raw["id"]!.GetValue<string>())}",
                });
            }
        }
    }

    /// <summary>The canonical JSON of a value, for digests.</summary>
    public static string Canonical(JsonNode? node) => ConfigExport.Canonical(node);

    /// <summary>The SHA-256 of bytes as <c>sha256:&lt;hex&gt;</c>.</summary>
    public static string Digest(string canonical) => "sha256:" + Hash(canonical);
}
