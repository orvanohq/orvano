using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Events;
using Orvano.Infrastructure.Secrets;
using Orvano.Infrastructure.Tenancy;

namespace Orvano.Infrastructure.Database;

/// <summary>Registers the platform database: two logins, the startup steps, the tenant transaction and the writers (spec 0005).</summary>
public static class DatabaseServiceCollectionExtensions
{
    /// <summary>
    /// Registers the owner pool (<see cref="OwnerDataSource"/>), the unkeyed <see cref="NpgsqlDataSource"/> as the app
    /// login, the startup steps as the first hosted service, the readiness signal and checks, the tenant context,
    /// <see cref="ITenantDatabase"/>, the outbox and audit writers, and <c>core</c> as the first schema. Call it before
    /// any module. Settings are validated at startup and every error names its setting; no connection is opened
    /// before the host starts.
    /// </summary>
    public static IServiceCollection AddOrvanoDatabase(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<OrvanoDatabaseOptions>()
            .Configure(options => options.ConnectionString = configuration.GetConnectionString(OrvanoDatabaseOptions.ConnectionName))
            .Validate(options => !string.IsNullOrWhiteSpace(options.ConnectionString), OrvanoDatabaseOptions.MissingMessage)
            .Validate(options => string.IsNullOrWhiteSpace(options.ConnectionString) || IsWellFormed(options.ConnectionString), OrvanoDatabaseOptions.MalformedMessage)
            .ValidateOnStart();

        services.AddOptions<DatabaseOptions>()
            .Bind(configuration.GetSection(DatabaseOptions.Section))
            .Validate(options => options.OwnerMaxPoolSize is >= 1 and <= 100, "The setting Database:OwnerMaxPoolSize must be between 1 and 100.")
            .Validate(options => options.Tenant.RulesStatementTimeout > TimeSpan.Zero, "The setting Database:Tenant:RulesStatementTimeout must be above zero.")
            .Validate(options => options.Tenant.BypassStatementTimeout > TimeSpan.Zero, "The setting Database:Tenant:BypassStatementTimeout must be above zero.")
            .Validate(options => options.Tenant.LockTimeout > TimeSpan.Zero, "The setting Database:Tenant:LockTimeout must be above zero.")
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<DatabaseOptions>>(new LoginsValidator(configuration));

        services.AddSingleton(provider =>
        {
            var connectionString = provider.GetRequiredService<IOptions<OrvanoDatabaseOptions>>().Value.ConnectionString;
            return DatabaseLogins.TryCreate(connectionString, provider.GetRequiredService<IOptions<DatabaseOptions>>().Value, out var logins, out var error)
                ? logins!
                : throw new OptionsValidationException(nameof(DatabaseOptions), typeof(DatabaseOptions), [error!]);
        });

        services.AddSingleton(provider =>
        {
            var connectionString = provider.GetRequiredService<IOptions<OrvanoDatabaseOptions>>().Value.ConnectionString;
            return new OwnerDataSource(
                provider.GetRequiredService<DatabaseLogins>(),
                provider.GetRequiredService<IOptions<DatabaseOptions>>().Value.OwnerMaxPoolSize,
                provider.GetRequiredService<ILoggerFactory>(),
                builder => ApplyDefaults(builder, connectionString));
        });

        // The plain data source is the app login: every request, the worker and tenant transactions use it.
        services.AddNpgsqlDataSource(string.Empty, (provider, builder) =>
        {
            var connectionString = provider.GetRequiredService<IOptions<OrvanoDatabaseOptions>>().Value.ConnectionString;
            builder.ConnectionStringBuilder.ConnectionString = provider.GetRequiredService<DatabaseLogins>().AppConnectionString();
            ApplyDefaults(builder.ConnectionStringBuilder, connectionString);
        });

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<DatabaseReadiness>();
        services.AddSingleton<PostgresReadinessCheck>();
        services.AddSingleton<DatabaseBootstrapCheck>();
        services.AddSingleton(new DatabaseSchemaRegistry());
        services.AddSingleton<AppLoginEnsurer>();
        services.AddSingleton<ProjectSqlLogin>();
        services.AddSingleton<BackupFence>();
        services.AddSingleton<IBackupFence>(provider => provider.GetRequiredService<BackupFence>());
        services.AddSingleton<PgTools>();
        services.AddSingleton(provider => new BackupDatabase(provider.GetRequiredService<OwnerDataSource>(), provider.GetRequiredService<DatabaseSchemaRegistry>(),
            provider.GetRequiredService<AppLoginEnsurer>(), provider.GetRequiredService<PgTools>(),
            provider.GetRequiredService<NpgsqlDataSource>()));
        services.AddSingleton<MigrationRunner>();
        services.AddSingleton(provider => new DatabaseStartup(provider.GetRequiredService<OwnerDataSource>(), provider.GetRequiredService<AppLoginEnsurer>(),
            provider.GetRequiredService<MigrationRunner>(), provider.GetRequiredService<DatabaseSchemaRegistry>(), provider,
            provider.GetRequiredService<ILogger<DatabaseStartup>>()));
        services.AddHostedService<DatabaseBootstrapService>();

        services.AddScoped<TenantContextHolder>();
        services.AddScoped<ITenantContext>(provider => provider.GetRequiredService<TenantContextHolder>());
        services.AddScoped<ITenantDatabase, TenantDatabase>();
        services.AddDryRunContext();
        services.AddEventCatalog();
        services.AddScoped<IOutboxWriter, OutboxWriter>();
        services.AddScoped<IAuditWriter, AuditWriter>();

        // The core schema's startup task checks the data keys against the master keys (spec 0009, "Startup").
        services.AddOrvanoDbContext<CoreDbContext>(
            CoreDbContext.Schema,
            CoreDbContext.InsertOnlyTables,
            startupTask: (provider, cancellationToken) => provider.GetRequiredService<SecretsStartup>().RunAsync(cancellationToken),
            readOnlyTables: CoreDbContext.ReadOnlyTables,
            functions: CoreDbContext.AppFunctions,
            appendOnlyTables: CoreDbContext.AppendOnlyTables);

        return services;
    }

    /// <summary>
    /// Registers a module's DbContext against the app login and records its schema for the startup steps, in
    /// registration order: migrated in step 4, granted in step 5 (<paramref name="insertOnlyTables"/> get
    /// <c>INSERT</c> only, <paramref name="readOnlyTables"/> <c>SELECT</c> only, <paramref name="appendOnlyTables"/>
    /// <c>SELECT</c> and <c>INSERT</c>, <paramref name="deleteTables"/> <c>SELECT</c>, <c>INSERT</c> and <c>DELETE</c>, and the schema's
    /// <paramref name="functions"/> <c>EXECUTE</c>), and <paramref name="startupTask"/> run in step 6 with its own owner
    /// connection. DbContext pooling is not allowed: the project wall interceptor reads the scoped
    /// <see cref="ITenantContext"/>.
    /// </summary>
    public static IServiceCollection AddOrvanoDbContext<TContext>(
        this IServiceCollection services,
        string schema,
        IReadOnlyList<string>? insertOnlyTables = null,
        Func<IServiceProvider, CancellationToken, Task>? startupTask = null,
        IReadOnlyList<string>? readOnlyTables = null,
        IReadOnlyList<string>? functions = null,
        IReadOnlyList<string>? appendOnlyTables = null,
        IReadOnlyList<string>? deleteTables = null)
        where TContext : OrvanoDbContext
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrEmpty(schema);

        var registry = services.FirstOrDefault(d => d.ServiceType == typeof(DatabaseSchemaRegistry))?.ImplementationInstance as DatabaseSchemaRegistry
            ?? throw new InvalidOperationException("Call AddOrvanoDatabase before AddOrvanoDbContext.");

        registry.Add(new DatabaseSchemaRegistration(
            schema,
            typeof(TContext),
            insertOnlyTables ?? [],
            (provider, connection) => ActivatorUtilities.CreateInstance<TContext>(
                provider, OrvanoDbContextOptions.ForMigration<TContext>(connection, schema, provider.GetService<ILoggerFactory>())),
            startupTask,
            readOnlyTables ?? [],
            functions ?? [],
            appendOnlyTables ?? [],
            deleteTables ?? []));

        services.AddDbContext<TContext>((provider, options) =>
            options.UseOrvano(provider.GetRequiredService<NpgsqlDataSource>(), schema, provider.GetRequiredService<ITenantContext>(), provider.GetRequiredService<CommitSignals>(), provider.GetRequiredService<IDryRunContext>()));

        return services;
    }

    private static void ApplyDefaults(NpgsqlConnectionStringBuilder builder, string? connectionString) =>
        DatabaseLogins.DisableGssUnlessSet(builder, connectionString);

    private static bool IsWellFormed(string connectionString)
    {
        try
        {
            var builder = new NpgsqlConnectionStringBuilder(connectionString);
            return !string.IsNullOrWhiteSpace(builder.Host);
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    // The checks that need both settings: a password, a username and database, no No Reset On Close, a valid app
    // login name. A missing or malformed connection string is left to OrvanoDatabaseOptions, so it is reported once.
    private sealed class LoginsValidator(IConfiguration configuration) : IValidateOptions<DatabaseOptions>
    {
        public ValidateOptionsResult Validate(string? name, DatabaseOptions options)
        {
            var connectionString = configuration.GetConnectionString(OrvanoDatabaseOptions.ConnectionName);
            if (string.IsNullOrWhiteSpace(connectionString) || !IsWellFormed(connectionString))
            {
                return ValidateOptionsResult.Skip;
            }

            return DatabaseLogins.TryCreate(connectionString, options, out _, out var error)
                ? ValidateOptionsResult.Success
                : ValidateOptionsResult.Fail(error!);
        }
    }
}

/// <summary>Where the platform database lives. Bound from <c>ConnectionStrings:orvano</c>.</summary>
public sealed class OrvanoDatabaseOptions
{
    /// <summary>The connection string name, so the key is <c>ConnectionStrings:orvano</c> (<c>ConnectionStrings__orvano</c> in the environment).</summary>
    public const string ConnectionName = "orvano";

    internal const string MissingMessage =
        "The setting ConnectionStrings:orvano is missing. Set ConnectionStrings__orvano to the Postgres connection string.";

    internal const string MalformedMessage =
        "The setting ConnectionStrings:orvano is not a valid Postgres connection string with a Host.";

    /// <summary>The owner login's connection string.</summary>
    public string? ConnectionString { get; set; }
}
