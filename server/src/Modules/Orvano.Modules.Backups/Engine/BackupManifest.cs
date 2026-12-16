using System.Text.Json;
using System.Text.Json.Serialization;
using Orvano.Infrastructure.Secrets;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Backups.Engine;

/// <summary>A project a backup holds, with its schema fingerprint at backup time (spec 0092, AC-12).</summary>
/// <param name="Id">The project.</param>
/// <param name="Fingerprint">The fingerprint of its tables.</param>
/// <param name="Schemas">The project's tenant schemas the backup holds. Today a project has exactly one; the list keeps the
/// format open for a project with several databases.</param>
internal sealed record ManifestProject(ProjectId Id, string Fingerprint, IReadOnlyList<string> Schemas);

/// <summary>A platform schema's newest migration at backup time.</summary>
/// <param name="Schema">The schema, such as <c>core</c>.</param>
/// <param name="Migration">Its newest migration ID.</param>
internal sealed record ManifestMigration(string Schema, string Migration);

/// <summary>One encrypted file of a backup.</summary>
/// <param name="Name">Its file name, such as <c>database.dump.orvbk</c>.</param>
/// <param name="Role"><c>database</c>, <c>storage</c>, <c>functions</c> or <c>sites</c>.</param>
/// <param name="Bytes">Its size, encrypted.</param>
/// <param name="Sha256">The SHA-256 of its encrypted bytes, lowercase hex.</param>
internal sealed record ManifestFile(string Name, string Role, long Bytes, string Sha256);

/// <summary>
/// A backup's <c>manifest.json</c> (spec 0092, AC-3): plain JSON, written last, with a MAC under a key derived from the
/// backup's data key over the manifest serialized without <c>mac</c> (properties in this order, no whitespace).
/// </summary>
internal sealed record BackupManifest(
    int Format,
    BackupId Id,
    string Kind,
    ProjectId? ProjectId,
    DateTimeOffset CreatedAt,
    DateTimeOffset FinishedAt,
    string OrvanoVersion,
    IReadOnlyList<ManifestMigration> Migrations,
    string MasterKeyId,
    string WrappedKey,
    string StorageBackend,
    Guid? StoreId,
    IReadOnlyList<ManifestProject> Projects,
    IReadOnlyList<ManifestFile> Files,
    long Skipped,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Mac = null)
{
    public const int CurrentFormat = 2;

    public const string FileName = "manifest.json";

    public const string DatabaseFile = "database.dump.orvbk";

    /// <summary>The archive file name of a folder role.</summary>
    public static string ArchiveFile(string role) => $"{role}.tar.orvbk";

    public bool IsInstance => ProjectId is null && Kind != Persistence.BackupKinds.Project;

    public ManifestFile? Database => Files.FirstOrDefault(f => f.Role == "database");

    /// <summary>The manifest's bytes with its MAC, ready to write.</summary>
    public byte[] Sign(BackupKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var unsigned = this with { Mac = null };
        var mac = key.Mac(JsonSerializer.SerializeToUtf8Bytes(unsigned, Jobs.BackupsJsonContext.Default.BackupManifest));
        return JsonSerializer.SerializeToUtf8Bytes(unsigned with { Mac = mac }, Jobs.BackupsJsonContext.Default.BackupManifest);
    }

    /// <summary>Whether the MAC matches under <paramref name="key"/>.</summary>
    public bool Verify(BackupKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return Mac is { Length: > 0 } mac
            && key.VerifyMac(JsonSerializer.SerializeToUtf8Bytes(this with { Mac = null }, Jobs.BackupsJsonContext.Default.BackupManifest), mac);
    }

    /// <summary>Reads a manifest, or <see langword="null"/> for bytes that are not one of the current format (spec 0094, AC-21: a format 1 backup is refused).</summary>
    public static BackupManifest? TryParse(ReadOnlySpan<byte> bytes)
    {
        try
        {
            var manifest = JsonSerializer.Deserialize(bytes, Jobs.BackupsJsonContext.Default.BackupManifest);
            return manifest is { Format: CurrentFormat, Files: not null, Projects: not null, Migrations: not null } ? manifest : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
