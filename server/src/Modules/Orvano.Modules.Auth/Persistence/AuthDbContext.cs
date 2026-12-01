using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Orvano.Infrastructure.Database;
using Orvano.Modules.Auth.Domain;

namespace Orvano.Modules.Auth.Persistence;

/// <summary>The <c>auth</c> schema. No table has a <c>project_id</c>, so none takes the project wall.</summary>
internal sealed class AuthDbContext(DbContextOptions<AuthDbContext> options) : OrvanoDbContext(options)
{
    public const string Schema = "auth";

    public DbSet<Account> Accounts => Set<Account>();

    public DbSet<AccountSession> Sessions => Set<AccountSession>();

    public DbSet<InstanceClaimRow> Instance => Set<InstanceClaimRow>();

    public DbSet<SignInFailureRow> SignInFailures => Set<SignInFailureRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);

        modelBuilder.Entity<Account>(entity =>
        {
            entity.ToTable("accounts");
            entity.HasKey(a => a.Id);
            entity.Property(a => a.Id).ValueGeneratedNever();
            entity.Property(a => a.Email).IsRequired();
            entity.Property(a => a.EmailNormalized).IsRequired();
            entity.Property(a => a.Name).IsRequired();
            entity.Property(a => a.PasswordHash).IsRequired();
            entity.HasIndex(a => a.EmailNormalized).IsUnique();
        });

        modelBuilder.Entity<AccountSession>(entity =>
        {
            entity.ToTable("account_sessions");
            entity.HasKey(s => s.Id);
            entity.Property(s => s.Id).ValueGeneratedNever();
            entity.Property(s => s.TokenHash).IsRequired();
            entity.Property(s => s.Ip).HasColumnType("inet");
            entity.HasOne<Account>().WithMany().HasForeignKey(s => s.AccountId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(s => s.TokenHash).IsUnique();
            entity.HasIndex(s => new { s.AccountId, s.CreatedAt });
        });

        modelBuilder.Entity<InstanceClaimRow>(entity =>
        {
            entity.ToTable("instance", table => table.HasCheckConstraint("ck_instance_id", "id = 1"));
            entity.HasKey(i => i.Id);
            entity.Property(i => i.Id).ValueGeneratedNever();
            entity.Property(i => i.OrganizationName).IsRequired();
            entity.HasOne<Account>().WithMany().HasForeignKey(i => i.AccountId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<SignInFailureRow>(entity =>
        {
            entity.ToTable("sign_in_failures");
            entity.HasKey(f => f.EmailKey);
        });
    }
}

/// <summary>Lets <c>dotnet ef</c> build the context without starting the host. The connection string is a placeholder.</summary>
internal sealed class AuthDbContextDesignTimeFactory : IDesignTimeDbContextFactory<AuthDbContext>
{
    public AuthDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<AuthDbContext>()
            .UseNpgsql("Host=localhost;Database=orvano_design;Username=design;Password=design",
                npgsql => npgsql.MigrationsHistoryTable(OrvanoDbContextOptions.HistoryTable, AuthDbContext.Schema))
            .UseSnakeCaseNamingConvention()
            .Options);
}
