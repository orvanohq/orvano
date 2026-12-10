using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Orvano.Infrastructure.Database;
using Orvano.Modules.Realtime.RoomRules;

namespace Orvano.Modules.Realtime.Persistence;

/// <summary>
/// The <c>realtime</c> schema (spec 0044, "Data model"): <c>room_rules</c>, behind the project wall. Presence and
/// broadcast write nothing here, or anywhere.
/// </summary>
internal sealed class RealtimeDbContext(DbContextOptions<RealtimeDbContext> options) : OrvanoDbContext(options)
{
    public const string Schema = "realtime";

    public DbSet<RoomRuleRecord> RoomRules => Set<RoomRuleRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);

        modelBuilder.Entity<RoomRuleRecord>(entity =>
        {
            entity.ToTable("room_rules", table =>
            {
                table.HasCheckConstraint("ck_room_rules_prefix", "prefix = '*' OR (char_length(prefix) <= 128 AND prefix ~ '^[A-Za-z0-9_-]{1,64}(\\.[A-Za-z0-9_-]{1,64}){0,7}$')");
                table.HasCheckConstraint("ck_room_rules_join", "cardinality(\"join\") <= 50");
                table.HasCheckConstraint("ck_room_rules_send", "cardinality(send) <= 50");
            });
            entity.HasKey(r => new { r.ProjectId, r.Prefix });
            entity.Property(r => r.Prefix).IsRequired().UseCollation("C");
            entity.Property(r => r.Join).IsRequired();
            entity.Property(r => r.Send).IsRequired();
        });
    }
}

/// <summary>Lets <c>dotnet ef</c> build the context without starting the host. The connection string is a placeholder.</summary>
internal sealed class RealtimeDbContextDesignTimeFactory : IDesignTimeDbContextFactory<RealtimeDbContext>
{
    public RealtimeDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<RealtimeDbContext>()
            .UseNpgsql("Host=localhost;Database=orvano_design;Username=design;Password=design",
                npgsql => npgsql.MigrationsHistoryTable(OrvanoDbContextOptions.HistoryTable, RealtimeDbContext.Schema))
            .UseSnakeCaseNamingConvention()
            .Options);
}
