using Microsoft.EntityFrameworkCore;
using Npgsql;
using Orvano.Contracts;

namespace Orvano.Infrastructure.Database;

/// <summary>The one way an Orvano DbContext is configured for requests (spec 0005, "Registering a context").</summary>
public static class OrvanoDbContextOptions
{
    /// <summary>The migrations history table, one in each schema.</summary>
    public const string HistoryTable = "__ef_migrations_history";

    /// <summary>
    /// Configures a context against the app login: Npgsql with the schema's own history table, snake_case names, and
    /// the project wall interceptor that reads <paramref name="tenant"/>. Never pool such a context.
    /// </summary>
    public static DbContextOptionsBuilder UseOrvano(this DbContextOptionsBuilder builder, NpgsqlDataSource dataSource, string schema, ITenantContext tenant)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder
            .UseNpgsql(dataSource, npgsql => npgsql.MigrationsHistoryTable(HistoryTable, schema))
            .UseSnakeCaseNamingConvention()
            .AddInterceptors(new ProjectWallInterceptor(tenant));
    }

    /// <inheritdoc cref="UseOrvano(DbContextOptionsBuilder, NpgsqlDataSource, string, ITenantContext)" />
    public static DbContextOptionsBuilder<TContext> UseOrvano<TContext>(this DbContextOptionsBuilder<TContext> builder, NpgsqlDataSource dataSource, string schema, ITenantContext tenant)
        where TContext : DbContext =>
        (DbContextOptionsBuilder<TContext>)UseOrvano((DbContextOptionsBuilder)builder, dataSource, schema, tenant);

    /// <summary>Configures a context on an owner connection, for migrations only.</summary>
    internal static DbContextOptions<TContext> ForMigration<TContext>(NpgsqlConnection ownerConnection, string schema, Microsoft.Extensions.Logging.ILoggerFactory? loggerFactory)
        where TContext : DbContext
    {
        var builder = new DbContextOptionsBuilder<TContext>()
            .UseNpgsql(ownerConnection, npgsql => npgsql.MigrationsHistoryTable(HistoryTable, schema))
            .UseSnakeCaseNamingConvention();
        if (loggerFactory is not null)
        {
            builder.UseLoggerFactory(loggerFactory);
        }

        return builder.Options;
    }
}
