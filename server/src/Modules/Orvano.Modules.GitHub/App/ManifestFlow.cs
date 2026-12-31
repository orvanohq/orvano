using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;
using Orvano.Modules.GitHub.Persistence;

namespace Orvano.Modules.GitHub.App;

/// <summary>A started manifest flow, as the callback reads it back (spec 0066, AC-2, AC-3).</summary>
internal sealed record ManifestFlowRow(byte[] NonceHash, Guid AccountId, string Owner, string? Organization, DateTimeOffset ExpiresAt);

/// <summary>The manifest flow's single use values and its stored rows.</summary>
internal static class ManifestFlow
{
    /// <summary>The cookie that binds a flow to the browser that started it.</summary>
    public const string CookieName = "__Host-orvano_github_flow";

    /// <summary>How long a flow is usable: GitHub's code lifetime.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);

    /// <summary>The longest App name GitHub accepts.</summary>
    public const int MaxNameLength = 34;

    /// <summary>A fresh value: 32 random bytes as base64url.</summary>
    public static string NewToken() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    /// <summary>Whether <paramref name="text"/> has a token's shape: 43 base64url characters.</summary>
    public static bool IsToken(string? text) => text is { Length: 43 } && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    public static byte[] Hash(string token) => SHA256.HashData(Encoding.ASCII.GetBytes(token));

    /// <summary>The default App name: <c>Orvano</c> and the public URL's host, cut to 34 characters.</summary>
    public static string DefaultName(string publicOrigin)
    {
        var host = Uri.TryCreate(publicOrigin, UriKind.Absolute, out var url) ? url.Host : "instance";
        var name = "Orvano " + host;
        return name.Length > MaxNameLength ? name[..MaxNameLength].TrimEnd() : name;
    }

    /// <summary>
    /// The manifest GitHub makes the App from (AC-2). GitHub keeps every address but <c>redirect_url</c> for good, so they
    /// use the API address, which never changes and sends a browser on to the console; <c>redirect_url</c> is used once,
    /// on the host that holds the nonce cookie (spec 0105).
    /// </summary>
    public static string Manifest(string publicOrigin, string consoleOrigin, string name)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("name", name);
            json.WriteString("url", publicOrigin);
            json.WriteStartObject("hook_attributes");
            json.WriteString("url", publicOrigin + "/github/webhook");
            json.WriteBoolean("active", true);
            json.WriteEndObject();
            json.WriteString("redirect_url", consoleOrigin + "/github/app/callback");
            json.WriteString("setup_url", publicOrigin + "/console/settings/");
            json.WriteBoolean("setup_on_update", true);
            json.WriteBoolean("public", false);
            json.WriteStartObject("default_permissions");
            json.WriteString("contents", "read");
            json.WriteString("metadata", "read");
            json.WriteString("pull_requests", "write");
            json.WriteEndObject();
            json.WriteStartArray("default_events");
            json.WriteStringValue("push");
            json.WriteStringValue("pull_request");
            json.WriteEndArray();
            json.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    public static async Task InsertAsync(NpgsqlDataSource database, byte[] stateHash, byte[] nonceHash, Guid accountId, string owner, string? organization,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand("""
            INSERT INTO github.manifest_flows (state_hash, nonce_hash, account_id, owner, organization, created_at, expires_at)
            VALUES ($1, $2, $3, $4, $5, $6, $7)
            """);
        command.Parameters.Add(GitHubSql.Bytes(stateHash));
        command.Parameters.Add(GitHubSql.Bytes(nonceHash));
        command.Parameters.Add(GitHubSql.Uuid(accountId));
        command.Parameters.Add(GitHubSql.Text(owner));
        command.Parameters.Add(GitHubSql.Text(organization));
        command.Parameters.Add(GitHubSql.Time(now));
        command.Parameters.Add(GitHubSql.Time(now + Lifetime));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes the flow of <paramref name="stateHash"/> and answers it, or null when there is none (single use).</summary>
    public static async Task<ManifestFlowRow?> TakeAsync(NpgsqlDataSource database, byte[] stateHash, CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand(
            "DELETE FROM github.manifest_flows WHERE state_hash = $1 RETURNING nonce_hash, account_id, owner, organization, expires_at");
        command.Parameters.Add(GitHubSql.Bytes(stateHash));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new ManifestFlowRow((byte[])reader[0], reader.GetGuid(1), reader.GetString(2), GitHubSql.NullableString(reader, 3), GitHubSql.Timestamp(reader, 4))
            : null;
    }
}
