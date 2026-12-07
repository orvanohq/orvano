using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Orvano.Infrastructure.Database;

namespace Orvano.Modules.Email.Persistence;

/// <summary>
/// The <c>email</c> schema (spec 0017, "Data model"). The module reads and writes it with plain Npgsql
/// (<see cref="EmailSql"/>); this context describes the tables for the one baseline migration. <c>auth_templates</c> and
/// <c>messages</c> have a <c>project_id</c> and take the project wall; <c>smtp_settings</c> is instance data.
/// </summary>
internal sealed class EmailDbContext(DbContextOptions<EmailDbContext> options) : OrvanoDbContext(options)
{
    public const string Schema = "email";

    public DbSet<SmtpSettingsRow> SmtpSettings => Set<SmtpSettingsRow>();

    public DbSet<AuthTemplateRow> AuthTemplates => Set<AuthTemplateRow>();

    public DbSet<EmailMessageRow> Messages => Set<EmailMessageRow>();

    public DbSet<AccountMessageEntity> AccountMessages => Set<AccountMessageEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);

        modelBuilder.Entity<SmtpSettingsRow>(entity =>
        {
            entity.ToTable("smtp_settings", table =>
            {
                table.HasCheckConstraint("ck_smtp_settings_singleton", "singleton");
                table.HasCheckConstraint("ck_smtp_settings_port", "port BETWEEN 1 AND 65535");
                table.HasCheckConstraint("ck_smtp_settings_security", "security IN ('none', 'starttls', 'tls')");
                table.HasCheckConstraint("ck_smtp_settings_credentials_pair", "(username IS NULL) = (password IS NULL)");
                table.HasCheckConstraint("ck_smtp_settings_no_clear_credentials", "security <> 'none' OR username IS NULL");
                table.HasCheckConstraint("ck_smtp_settings_host", "char_length(host) BETWEEN 1 AND 253");
                table.HasCheckConstraint("ck_smtp_settings_username", "username IS NULL OR char_length(username) BETWEEN 1 AND 256");
                table.HasCheckConstraint("ck_smtp_settings_from_name", "from_name IS NULL OR char_length(from_name) BETWEEN 1 AND 100");
            });
            entity.HasKey(s => s.Singleton);
            entity.Property(s => s.Singleton).HasDefaultValue(true).ValueGeneratedNever();
            entity.Property(s => s.Host).IsRequired();
            entity.Property(s => s.Security).IsRequired();
            entity.Property(s => s.FromAddress).IsRequired();
        });

        modelBuilder.Entity<AuthTemplateRow>(entity =>
        {
            entity.ToTable("auth_templates", table =>
            {
                table.HasCheckConstraint("ck_auth_templates_kind", KindCheck("kind"));
                table.HasCheckConstraint("ck_auth_templates_subject", "char_length(subject) BETWEEN 1 AND 200");
                table.HasCheckConstraint("ck_auth_templates_html", "char_length(html) BETWEEN 1 AND 100000");
                table.HasCheckConstraint("ck_auth_templates_text", "char_length(text) BETWEEN 1 AND 50000");
            });
            entity.HasKey(t => new { t.ProjectId, t.Kind });
            entity.Property(t => t.Kind).IsRequired();
            entity.Property(t => t.Subject).IsRequired();
            entity.Property(t => t.Html).IsRequired();
            entity.Property(t => t.Text).IsRequired();
        });

        modelBuilder.Entity<EmailMessageRow>(entity =>
        {
            entity.ToTable("messages", table =>
            {
                table.HasCheckConstraint("ck_messages_kind", KindCheck("kind"));
                table.HasCheckConstraint("ck_messages_status", "status IN ('queued', 'sent', 'failed')");
                table.HasCheckConstraint("ck_messages_attempts", "attempts >= 0");
                table.HasCheckConstraint("ck_messages_error", "error IS NULL OR char_length(error) <= 1000");
                table.HasCheckConstraint("ck_messages_sent_at", "(status = 'sent') = (sent_at IS NOT NULL)");
            });
            entity.HasKey(m => m.Id);
            entity.Property(m => m.Id).ValueGeneratedNever();
            entity.Property(m => m.Kind).IsRequired();
            entity.Property(m => m.ToAddress).IsRequired();
            entity.Property(m => m.Status).IsRequired();
            entity.Property(m => m.Attempts).HasDefaultValue(0);
            entity.HasIndex(m => new { m.ProjectId, m.CreatedAt, m.Id })
                .IsDescending(false, true, true)
                .HasDatabaseName("ix_messages_project_id_created_at_id");
            entity.HasIndex(m => m.CreatedAt).HasDatabaseName("ix_messages_created_at");
        });

        modelBuilder.Entity<AccountMessageEntity>(entity =>
        {
            entity.ToTable("account_messages", table =>
            {
                table.HasCheckConstraint("ck_account_messages_kind", "kind IN ('invitation', 'password_reset')");
                table.HasCheckConstraint("ck_account_messages_status", "status IN ('queued', 'sent', 'failed')");
                table.HasCheckConstraint("ck_account_messages_attempts", "attempts >= 0");
                table.HasCheckConstraint("ck_account_messages_error", "error IS NULL OR char_length(error) <= 1000");
                table.HasCheckConstraint("ck_account_messages_sent_at", "(status = 'sent') = (sent_at IS NOT NULL)");
            });
            entity.HasKey(m => m.Id);
            entity.Property(m => m.Id).ValueGeneratedNever();
            entity.Property(m => m.Kind).IsRequired();
            entity.Property(m => m.ToAddress).IsRequired();
            entity.Property(m => m.Status).IsRequired();
            entity.Property(m => m.Attempts).HasDefaultValue(0);
            entity.HasIndex(m => new { m.CreatedAt, m.Id })
                .IsDescending(true, true)
                .HasDatabaseName("ix_account_messages_created_at_id");
        });
    }

    private static string KindCheck(string column) => $"{column} IN ('verification', 'magic_link', 'passcode', 'password_reset')";
}

/// <summary>The one row of <c>email.smtp_settings</c>.</summary>
internal sealed class SmtpSettingsRow
{
    public bool Singleton { get; set; } = true;

    public required string Host { get; set; }

    public int Port { get; set; }

    public required string Security { get; set; }

    public string? Username { get; set; }

    /// <summary><c>ISecretProtector</c> output only (purpose <c>email.smtp.password</c>).</summary>
    public byte[]? Password { get; set; }

    public required string FromAddress { get; set; }

    public string? FromName { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>A project's own version of one auth email, in <c>email.auth_templates</c>.</summary>
internal sealed class AuthTemplateRow
{
    public Guid ProjectId { get; set; }

    public required string Kind { get; set; }

    public required string Subject { get; set; }

    public required string Html { get; set; }

    public required string Text { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>The record of one auth email, in <c>email.messages</c>. It never holds a link, a code or a body.</summary>
internal sealed class EmailMessageRow
{
    public Guid Id { get; set; }

    public Guid ProjectId { get; set; }

    public required string Kind { get; set; }

    public required string ToAddress { get; set; }

    public Guid? UserId { get; set; }

    public required string Status { get; set; }

    public int Attempts { get; set; }

    public string? Error { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public DateTimeOffset? SentAt { get; set; }
}

/// <summary>
/// The record of one account email, in <c>email.account_messages</c> (spec 0024): instance data, no project and no
/// wall. It never holds a link, a token or a body.
/// </summary>
internal sealed class AccountMessageEntity
{
    public Guid Id { get; set; }

    public required string Kind { get; set; }

    public required string ToAddress { get; set; }

    public Guid? AccountId { get; set; }

    public Guid? InvitationId { get; set; }

    public required string Status { get; set; }

    public int Attempts { get; set; }

    public string? Error { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public DateTimeOffset? SentAt { get; set; }
}

/// <summary>Lets <c>dotnet ef</c> build the context without starting the host. The connection string is a placeholder.</summary>
internal sealed class EmailDbContextDesignTimeFactory : IDesignTimeDbContextFactory<EmailDbContext>
{
    public EmailDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<EmailDbContext>()
            .UseNpgsql("Host=localhost;Database=orvano_design;Username=design;Password=design",
                npgsql => npgsql.MigrationsHistoryTable(OrvanoDbContextOptions.HistoryTable, EmailDbContext.Schema))
            .UseSnakeCaseNamingConvention()
            .Options);
}
