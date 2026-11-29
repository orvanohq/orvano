using Microsoft.EntityFrameworkCore;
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
            await context.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
            LogMigrated(logger, registration.Schema);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Migrated the {Schema} schema")]
    private static partial void LogMigrated(ILogger logger, string schema);
}
