using System.Text.Json.Nodes;
using Orvano.Infrastructure.Permissions;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Storage.Buckets;

/// <summary>
/// A bucket row (spec 0041, "Data model"): a named place for files in one project, with its size limit, the types it
/// takes and its public flag. The name is the route key and never changes.
/// </summary>
internal sealed class BucketRecord
{
    private BucketRecord()
    {
    }

    public BucketId Id { get; private set; }

    public ProjectId ProjectId { get; private set; }

    public string Name { get; private set; } = "";

    public long MaxFileSize { get; private set; }

    public string[] AllowedMimeTypes { get; private set; } = [];

    public bool Public { get; private set; }

    /// <summary>Who may read the bucket's files, as normalized principal strings (spec 0043).</summary>
    public string[] RulesRead { get; private set; } = [];

    /// <summary>Who may upload files.</summary>
    public string[] RulesCreate { get; private set; } = [];

    /// <summary>Who may rename, replace or change a file (and must also read it).</summary>
    public string[] RulesUpdate { get; private set; } = [];

    /// <summary>Who may delete a file (and must also read it).</summary>
    public string[] RulesDelete { get; private set; } = [];

    /// <summary>
    /// The stored rules, parsed. A list that no longer parses throws, so a damaged row fails closed instead of opening
    /// the bucket (spec 0043, AC-4).
    /// </summary>
    public PermissionRules Rules() => PermissionRules.Parse(RulesRead, RulesCreate, RulesUpdate, RulesDelete);

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>A new bucket from values its rules already checked.</summary>
    public static BucketRecord Create(ProjectId projectId, string name, long maxFileSize, string[] allowedMimeTypes, bool isPublic, PermissionRules rules,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(rules);
        return new()
        {
            Id = BucketId.New(),
            ProjectId = projectId,
            Name = name,
            MaxFileSize = maxFileSize,
            AllowedMimeTypes = allowedMimeTypes,
            Public = isPublic,
            RulesRead = PrincipalLists.Texts(rules.Read),
            RulesCreate = PrincipalLists.Texts(rules.Create),
            RulesUpdate = PrincipalLists.Texts(rules.Update),
            RulesDelete = PrincipalLists.Texts(rules.Delete),
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    /// <summary>Applies the given changes (each already checked) and answers the names of the fields that changed.</summary>
    public IReadOnlyList<string> Change(long? maxFileSize, string[]? allowedMimeTypes, bool? isPublic, PermissionRules? rules, DateTimeOffset now)
    {
        var changed = new List<string>();
        if (maxFileSize is { } size && size != MaxFileSize)
        {
            MaxFileSize = size;
            changed.Add("max_file_size");
        }

        if (allowedMimeTypes is not null && !allowedMimeTypes.SequenceEqual(AllowedMimeTypes, StringComparer.Ordinal))
        {
            AllowedMimeTypes = allowedMimeTypes;
            changed.Add("allowed_mime_types");
        }

        if (isPublic is { } flag && flag != Public)
        {
            Public = flag;
            changed.Add("public");
        }

        if (rules is not null && !PrincipalLists.AreEqual(rules, Rules()))
        {
            RulesRead = PrincipalLists.Texts(rules.Read);
            RulesCreate = PrincipalLists.Texts(rules.Create);
            RulesUpdate = PrincipalLists.Texts(rules.Update);
            RulesDelete = PrincipalLists.Texts(rules.Delete);
            changed.Add("rules");
        }

        if (changed.Count > 0)
        {
            UpdatedAt = now;
        }

        return changed;
    }

    /// <summary>The fields an audit diff shows.</summary>
    public IReadOnlyList<(string Name, object? Value)> Fields() =>
        [("name", Name), ("max_file_size", MaxFileSize), ("allowed_mime_types", AllowedMimeTypes), ("public", Public), ("rules", RulesNode())];

    // The audit diff takes a JsonNode for a nested value: the four lists, as the API answers them.
    private JsonObject RulesNode() => new()
    {
        ["read"] = new JsonArray([.. RulesRead.Select(p => (JsonNode?)p)]),
        ["create"] = new JsonArray([.. RulesCreate.Select(p => (JsonNode?)p)]),
        ["update"] = new JsonArray([.. RulesUpdate.Select(p => (JsonNode?)p)]),
        ["delete"] = new JsonArray([.. RulesDelete.Select(p => (JsonNode?)p)]),
    };

    /// <summary>The rules as the API, events and audit rows show them.</summary>
    public BucketRules RulesBody() => new(RulesRead, RulesCreate, RulesUpdate, RulesDelete);
}
