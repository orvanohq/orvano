using Npgsql;
using Orvano.Modules.GitHub.Persistence;

namespace Orvano.Modules.GitHub.App;

/// <summary>The one <c>github.app</c> row. The three secrets are sealed bytes; <see cref="ToString"/> leaves them out.</summary>
internal sealed record AppRow(
    long AppId,
    string Slug,
    string Name,
    string Owner,
    string OwnerType,
    string HtmlUrl,
    string ClientId,
    byte[] PrivateKey,
    byte[] WebhookSecret,
    byte[] ClientSecret,
    DateTimeOffset CreatedAt,
    Guid CreatedBy)
{
    /// <summary>The <c>github.app.*</c> purposes and the context the secrets are sealed under (AC-3).</summary>
    public const string PrivateKeyPurpose = "github.app.private_key";

    public const string WebhookSecretPurpose = "github.app.webhook_secret";

    public const string ClientSecretPurpose = "github.app.client_secret";

    public string SecretContext => SecretContextOf(AppId);

    public static string SecretContextOf(long appId) => "app:" + appId.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public bool IsOrganization => OwnerType == "organization";

    public override string ToString() => $"AppRow {{ AppId = {AppId}, Slug = {Slug}, Owner = {Owner} }}";
}

/// <summary>Reads and writes <c>github.app</c>, <c>github.manifest_flows</c> and <c>github.deliveries</c> with raw SQL.</summary>
internal static class AppStore
{
    private const string Columns =
        "app_id, slug, name, owner, owner_type, html_url, client_id, private_key, webhook_secret, client_secret, created_at, created_by";

    /// <summary>The App, or null.</summary>
    public static async Task<AppRow?> ReadAsync(NpgsqlDataSource database, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await ReadAsync(connection, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The App, or null, in the caller's transaction; <paramref name="forUpdate"/> locks the row.</summary>
    public static async Task<AppRow?> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken, bool forUpdate = false)
    {
        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM github.app WHERE id = 1{(forUpdate ? " FOR UPDATE" : "")}", connection, transaction);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new AppRow(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5),
            reader.GetString(6), (byte[])reader[7], (byte[])reader[8], (byte[])reader[9], GitHubSql.Timestamp(reader, 10), reader.GetGuid(11));
    }

    /// <summary>Inserts the App; false when one is already there (the singleton key).</summary>
    public static async Task<bool> InsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, AppRow app, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(app);
        await using var command = new NpgsqlCommand($"""
            INSERT INTO github.app (id, {Columns}) VALUES (1, $1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12)
            ON CONFLICT (id) DO NOTHING
            """, connection, transaction)
        {
            Parameters =
            {
                GitHubSql.Bigint(app.AppId), GitHubSql.Text(app.Slug), GitHubSql.Text(app.Name), GitHubSql.Text(app.Owner), GitHubSql.Text(app.OwnerType),
                GitHubSql.Text(app.HtmlUrl), GitHubSql.Text(app.ClientId), GitHubSql.Bytes(app.PrivateKey), GitHubSql.Bytes(app.WebhookSecret),
                GitHubSql.Bytes(app.ClientSecret), GitHubSql.Time(app.CreatedAt), GitHubSql.Uuid(app.CreatedBy),
            },
        };
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    /// <summary>Removes the App and every manifest flow.</summary>
    public static async Task DeleteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        await GitHubSql.ExecuteAsync(connection, transaction, "DELETE FROM github.app WHERE id = 1", cancellationToken).ConfigureAwait(false);
        await GitHubSql.ExecuteAsync(connection, transaction, "DELETE FROM github.manifest_flows", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The newest recorded delivery's time, or null.</summary>
    public static async Task<DateTimeOffset?> LastDeliveryAsync(NpgsqlDataSource database, CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand("SELECT max(received_at) FROM github.deliveries");
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is DateTime at ? new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)) : value as DateTimeOffset?;
    }
}
