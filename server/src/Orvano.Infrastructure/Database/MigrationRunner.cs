using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Orvano.Infrastructure.Database;

/// <summary>
/// Startup step 4: migrates <c>core</c>, then each module in registration order, with EF Core on the owner connection
/// that holds the startup lock. EF Core refusing to migrate a model with changes and no migration is fatal, on purpose.
/// </summary>
internal sealed partial class MigrationRunner(IServiceProvider services, DatabaseSchemaRegistry registry, ILogger<MigrationRunner> logger)
{
    public async Task RunAsync(NpgsqlConnection ownerConnection, CancellationToken cancellationToken)
    {
        foreach (var registration in registry.Registrations)
        {
            await using var context = registration.CreateForMigration(services, ownerConnection);

            // No client limit: a migration of a large table may run for as long as the start or the upgrade lets it (spec 0095,
            // AC-13), where Npgsql would stop a statement after 30 seconds.
            context.Database.SetCommandTimeout(0);

            // EF Core reads the history table before it makes it, which on an empty database is an Error line here and
            // an ERROR in Postgres for every schema (spec 0104, AC-10). So it is made first, by EF Core itself.
            if (!await MigrationPath.HasHistoryAsync(registration.Schema, ownerConnection, cancellationToken).ConfigureAwait(false))
            {
                await context.GetService<IHistoryRepository>().CreateIfNotExistsAsync(cancellationToken).ConfigureAwait(false);
            }

            await context.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
            LogMigrated(logger, registration.Schema);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Migrated the {Schema} schema")]
    private static partial void LogMigrated(ILogger logger, string schema);
}
