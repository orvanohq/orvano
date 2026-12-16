using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Orvano.Contracts;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Database.Changes;
using Orvano.Modules.Database.Cleanup;
using Orvano.Modules.Database.Databases;
using Orvano.Modules.Database.Persistence;
using Orvano.Modules.Database.Rows;
using Orvano.Modules.Database.Schema;
using Orvano.Modules.Database.Sql;
using Orvano.Modules.Database.Transactions;
using Orvano.Modules.Database.Types;
using Orvano.Wire.Api;
using Orvano.Wire.Events;

namespace Orvano.Modules.Database;

/// <summary>The Database module's two public entry points (spec 0028).</summary>
public static class DatabaseModule
{
    /// <summary>
    /// Registers the module: the <c>Database:Migrations</c> settings (checked at startup), its DbContext on the
    /// <c>db_meta</c> schema, the migration applier, the project delete consumer and job, the daily trim of expired
    /// plans, the type generator behind <see cref="ISchemaTypes"/>, the SQL console's runner and gate (spec 0039), its events, errors and meter.
    /// </summary>
    public static IServiceCollection AddDatabaseModule(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddOptions<DatabaseModuleOptions>().BindConfiguration(DatabaseModuleOptions.Section).ValidateOnStart();
        services.AddSingleton<IValidateOptions<DatabaseModuleOptions>, DatabaseModuleOptionsValidator>();
        // Spec 0094, AC-20: after the Projects module's repair (registered first), every stored database's schema and SQL login.
        services.AddOrvanoDbContext<DbMetaDbContext>(DbMetaDbContext.Schema,
            startupTask: (provider, cancellationToken) => provider.GetRequiredService<DatabaseSchemas>().RepairAllAsync(cancellationToken));
        services.AddMetrics();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<DatabaseMetrics>();
        services.AddSingleton<DatabaseDirectory>();
        services.AddSingleton<DatabaseSchemas>();
        services.AddSingleton<IDatabaseRepair>(provider => provider.GetRequiredService<DatabaseSchemas>());
        services.AddScoped<MigrationApplier>();
        services.AddScoped<Orvano.Contracts.IApprovalTarget, MigrationApprovalTarget>();
        services.AddScoped<Orvano.Contracts.IApprovalTarget, DatabaseDeleteApprovalTarget>();
        services.AddScoped<DatabaseDeletion>();
        services.AddSingleton<SchemaCache>();
        services.AddSingleton<Orvano.Contracts.ISchemaOverview, Schema.SchemaOverview>();
        services.AddSingleton<Orvano.Contracts.ISchemaFingerprint, Backups.SchemaFingerprint>();
        services.AddSingleton<Orvano.Contracts.IProjectRowsRestore, Backups.ProjectRowsRestore>();
        services.AddScoped<RowEngine>();
        services.AddScoped<RowLinks>();
        services.AddScoped<RowRequests>();
        services.AddScoped<TransactionRunner>();
        services.AddSingleton<ISchemaTypes, SchemaTypes>();
        services.AddSingleton<SqlGate>();
        services.AddScoped<SqlRunner>();
        services.AddEventConsumer<DbProjectsConsumer>();
        services.AddJob<DbProjectRef, ForgetProjectJob>(DatabaseJobs.ForgetProject);
        services.AddJob<NoPayload, TrimMigrationsJob>(DatabaseJobs.TrimMigrations);
        services.AddSchedule(DatabaseJobs.TrimMigrations.Kind, DatabaseJobs.TrimCron, DatabaseJobs.TrimMigrations, NoPayload.Value);

        services.AddErrors([.. DatabaseErrors.All]);
        services.AddEvents(DatabaseCreated.Definition, DatabaseDeleted.Definition, MigrationPlanned.Definition, MigrationApplied.Definition, MigrationDiscarded.Definition,
            RowCreated.Definition, RowUpdated.Definition, RowDeleted.Definition);
        return services;
    }

    /// <summary>
    /// Maps the databases (spec 0094) under <c>/v1/databases</c> (<c>server</c>) and <c>/v1/db/databases</c>
    /// (<c>management</c>), and per database: <c>/v1/db/{database}/schema</c>, <c>/types</c>, <c>/tables/{table}</c>,
    /// <c>/migrations</c>, <c>/sql</c> and the row twins under <c>/tables/{table}/rows</c>, tagged <c>management</c>,
    /// the Rows API under <c>/v1/db/{database}/{table}</c>, tagged <c>client</c> (spec 0032), and the server
    /// transaction <c>POST /v1/db/{database}/transactions</c>, tagged <c>server</c> (spec 0038), all in the project.
    /// </summary>
    public static IEndpointRouteBuilder MapDatabaseEndpoints(this RouteGroupBuilder v1)
    {
        ArgumentNullException.ThrowIfNull(v1);
        DatabaseEndpoints.MapServer(v1);
        DatabaseEndpoints.MapManagement(v1);
        var db = v1.MapGroup("/db/{database}").WithSurface(ApiSurface.Management).RequiresProject();
        SchemaEndpoints.MapSchema(db);
        MigrationEndpoints.Map(db.MapGroup("/migrations"));
        RulesEndpoints.Map(db);
        RowEndpoints.MapManagement(db);
        SqlEndpoints.Map(db);
        RowEndpoints.MapClient(v1);
        TransactionEndpoints.Map(v1);
        return v1;
    }
}
