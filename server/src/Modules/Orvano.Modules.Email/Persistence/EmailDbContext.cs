using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Orvano.Infrastructure.Database;

namespace Orvano.Modules.Email.Persistence;

/// <summary>
/// The <c>email</c> schema (spec 0017, "Data model"; spec 0054 adds topics, subscriptions, sends and project SMTP
/// settings). The module reads and writes it with plain Npgsql (<see cref="EmailSql"/>); this context describes the
/// tables for the one baseline migration. Every table with a <c>project_id</c> takes the project wall;
/// <c>smtp_settings</c> and <c>account_messages</c> are instance data. Spec 0056 adds <c>templates</c> and the
/// scheduling columns of <c>sends</c>.
/// </summary>
internal sealed class EmailDbContext(DbContextOptions<EmailDbContext> options) : OrvanoDbContext(options)
{
    public const string Schema = "email";

    public DbSet<SmtpSettingsRow> SmtpSettings => Set<SmtpSettingsRow>();

    public DbSet<AuthTemplateRow> AuthTemplates => Set<AuthTemplateRow>();

    public DbSet<EmailMessageRow> Messages => Set<EmailMessageRow>();

    public DbSet<AccountMessageEntity> AccountMessages => Set<AccountMessageEntity>();

    public DbSet<TopicRow> Topics => Set<TopicRow>();

    public DbSet<TopicSubscriptionRow> TopicSubscriptions => Set<TopicSubscriptionRow>();

    public DbSet<SendRow> Sends => Set<SendRow>();

    public DbSet<ProjectSmtpSettingsRow> ProjectSmtpSettings => Set<ProjectSmtpSettingsRow>();

    public DbSet<AppTemplateRow> Templates => Set<AppTemplateRow>();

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
                table.HasCheckConstraint("ck_messages_kind", "kind IN ('verification', 'magic_link', 'passcode', 'password_reset', 'send')");
                table.HasCheckConstraint("ck_messages_status", "status IN ('queued', 'sent', 'failed', 'skipped')");
                table.HasCheckConstraint("ck_messages_send_id", "(kind = 'send') = (send_id IS NOT NULL)");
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
            entity.HasIndex(m => new { m.SendId, m.UserId })
                .IsUnique()
                .HasFilter("send_id IS NOT NULL")
                .HasDatabaseName("ux_messages_send_id_user_id");
            entity.HasOne<SendRow>().WithMany().HasForeignKey(m => m.SendId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AccountMessageEntity>(entity =>
        {
            entity.ToTable("account_messages", table =>
            {
                table.HasCheckConstraint("ck_account_messages_kind", "kind IN ('invitation', 'password_reset', 'webhook_disabled')");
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

        modelBuilder.Entity<TopicRow>(entity =>
        {
            entity.ToTable("topics", table =>
            {
                table.HasCheckConstraint("ck_topics_key", "key ~ '^[a-z0-9][a-z0-9_-]{0,62}$'");
                table.HasCheckConstraint("ck_topics_name", "char_length(name) BETWEEN 1 AND 100");
                table.HasCheckConstraint("ck_topics_description", "description IS NULL OR char_length(description) <= 500");
            });
            entity.HasKey(t => t.Id);
            entity.Property(t => t.Id).ValueGeneratedNever();
            entity.Property(t => t.Key).IsRequired();
            entity.Property(t => t.Name).IsRequired();
            entity.Property(t => t.SelfService).HasDefaultValue(true);
            entity.HasIndex(t => new { t.ProjectId, t.Key }).IsUnique().HasDatabaseName("ux_topics_project_id_key");
        });

        modelBuilder.Entity<TopicSubscriptionRow>(entity =>
        {
            entity.ToTable("topic_subscriptions", table =>
            {
                table.HasCheckConstraint("ck_topic_subscriptions_state", "state IN ('subscribed', 'opted_out')");
                table.HasCheckConstraint("ck_topic_subscriptions_changed_by", "changed_by IN ('user', 'link', 'server', 'console')");
            });
            entity.HasKey(s => new { s.TopicId, s.UserId });
            entity.Property(s => s.State).IsRequired();
            entity.Property(s => s.ChangedBy).IsRequired();
            entity.HasIndex(s => new { s.ProjectId, s.UserId }).HasDatabaseName("ix_topic_subscriptions_project_id_user_id");
            entity.HasIndex(s => new { s.TopicId, s.UserId })
                .HasFilter("state = 'subscribed'")
                .HasDatabaseName("ix_topic_subscriptions_subscribed");
            entity.HasOne<TopicRow>().WithMany().HasForeignKey(s => s.TopicId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SendRow>(entity =>
        {
            entity.ToTable("sends", table =>
            {
                table.HasCheckConstraint("ck_sends_target", "(topic_key IS NULL) = (user_ids IS NOT NULL)");
                table.HasCheckConstraint("ck_sends_user_ids", "user_ids IS NULL OR cardinality(user_ids) BETWEEN 1 AND 500");
                table.HasCheckConstraint("ck_sends_subject", "char_length(subject) BETWEEN 1 AND 200");
                table.HasCheckConstraint("ck_sends_text", "char_length(text) BETWEEN 1 AND 50000");
                table.HasCheckConstraint("ck_sends_html", "html IS NULL OR char_length(html) BETWEEN 1 AND 100000");
                table.HasCheckConstraint("ck_sends_counts", "estimated >= 0 AND skipped >= 0");
                table.HasCheckConstraint("ck_sends_error", "error IS NULL OR char_length(error) <= 1000");
                table.HasCheckConstraint("ck_sends_template_key", "template_key IS NULL OR template_key ~ '^[a-z0-9][a-z0-9_-]{0,62}$'");
                table.HasCheckConstraint("ck_sends_variables", "variables IS NULL OR jsonb_typeof(variables) = 'object'");
                table.HasCheckConstraint("ck_sends_dispatch_or_cancel", "NOT (dispatched_at IS NOT NULL AND canceled_at IS NOT NULL)");
                table.HasCheckConstraint("ck_sends_created_by_type", "created_by_type IN ('api_key', 'account', 'function')");
            });
            entity.HasKey(s => s.Id);
            entity.Property(s => s.Id).ValueGeneratedNever();
            entity.Property(s => s.Subject).IsRequired();
            entity.Property(s => s.Text).IsRequired();
            entity.Property(s => s.Expanded).HasDefaultValue(false);
            entity.Property(s => s.Skipped).HasDefaultValue(0);
            entity.Property(s => s.Variables).HasColumnType("jsonb");
            entity.Property(s => s.CreatedByType).IsRequired();
            entity.HasIndex(s => new { s.ProjectId, s.CreatedAt, s.Id })
                .IsDescending(false, true, true)
                .HasDatabaseName("ix_sends_project_id_created_at_id");
            entity.HasIndex(s => new { s.ProjectId, s.SendAt }).HasDatabaseName("ix_sends_project_id_send_at");
            entity.HasIndex(s => s.SendAt).HasDatabaseName("ix_sends_send_at");
            entity.HasOne<TopicRow>().WithMany().HasForeignKey(s => s.TopicId).OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<ProjectSmtpSettingsRow>(entity =>
        {
            entity.ToTable("project_smtp_settings", table =>
            {
                table.HasCheckConstraint("ck_project_smtp_settings_port", "port BETWEEN 1 AND 65535");
                table.HasCheckConstraint("ck_project_smtp_settings_security", "security IN ('none', 'starttls', 'tls')");
                table.HasCheckConstraint("ck_project_smtp_settings_credentials_pair", "(username IS NULL) = (password IS NULL)");
                table.HasCheckConstraint("ck_project_smtp_settings_no_clear_credentials", "security <> 'none' OR username IS NULL");
                table.HasCheckConstraint("ck_project_smtp_settings_host", "char_length(host) BETWEEN 1 AND 253");
                table.HasCheckConstraint("ck_project_smtp_settings_username", "username IS NULL OR char_length(username) BETWEEN 1 AND 256");
                table.HasCheckConstraint("ck_project_smtp_settings_from_name", "from_name IS NULL OR char_length(from_name) BETWEEN 1 AND 100");
            });
            entity.HasKey(s => s.ProjectId);
            entity.Property(s => s.ProjectId).ValueGeneratedNever();
            entity.Property(s => s.Host).IsRequired();
            entity.Property(s => s.Security).IsRequired();
            entity.Property(s => s.FromAddress).IsRequired();
        });

        ConfigureTemplates(modelBuilder);
    }

    private static void ConfigureTemplates(ModelBuilder modelBuilder) =>
        modelBuilder.Entity<AppTemplateRow>(entity =>
        {
            entity.ToTable("templates", table =>
            {
                table.HasCheckConstraint("ck_templates_key", "key ~ '^[a-z0-9][a-z0-9_-]{0,62}$'");
                table.HasCheckConstraint("ck_templates_name", "char_length(name) BETWEEN 1 AND 100");
                table.HasCheckConstraint("ck_templates_description", "description IS NULL OR char_length(description) <= 500");
                table.HasCheckConstraint("ck_templates_subject", "char_length(subject) BETWEEN 1 AND 200");
                table.HasCheckConstraint("ck_templates_text", "char_length(text) BETWEEN 1 AND 50000");
                table.HasCheckConstraint("ck_templates_html", "html IS NULL OR char_length(html) BETWEEN 1 AND 100000");
            });
            entity.HasKey(t => t.Id);
            entity.Property(t => t.Id).ValueGeneratedNever();
            entity.Property(t => t.Key).IsRequired();
            entity.Property(t => t.Name).IsRequired();
            entity.Property(t => t.Subject).IsRequired();
            entity.Property(t => t.Text).IsRequired();
            entity.HasIndex(t => new { t.ProjectId, t.Key }).IsUnique().HasDatabaseName("ux_templates_project_id_key");
        });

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

    /// <summary>The send a tenant email belongs to (spec 0054), exactly when the kind is <c>send</c>.</summary>
    public Guid? SendId { get; set; }

    /// <summary>The topic of a topic send's email; no foreign key, since the topic may go first.</summary>
    public Guid? TopicId { get; set; }
}

/// <summary>An email topic users subscribe to (spec 0054), in <c>email.topics</c>.</summary>
internal sealed class TopicRow
{
    public Guid Id { get; set; }

    public Guid ProjectId { get; set; }

    public required string Key { get; set; }

    public required string Name { get; set; }

    public string? Description { get; set; }

    public bool SelfService { get; set; } = true;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>One user's state on one topic (spec 0054, AC-3), in <c>email.topic_subscriptions</c>.</summary>
internal sealed class TopicSubscriptionRow
{
    public Guid TopicId { get; set; }

    public Guid UserId { get; set; }

    public Guid ProjectId { get; set; }

    public required string State { get; set; }

    public required string ChangedBy { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>One send to users or a topic (spec 0054), in <c>email.sends</c>.</summary>
internal sealed class SendRow
{
    public Guid Id { get; set; }

    public Guid ProjectId { get; set; }

    public Guid? TopicId { get; set; }

    public string? TopicKey { get; set; }

    public Guid[]? UserIds { get; set; }

    public required string Subject { get; set; }

    public required string Text { get; set; }

    public string? Html { get; set; }

    public string? ReplyTo { get; set; }

    public int Estimated { get; set; }

    public bool Expanded { get; set; }

    public Guid? ExpandedThrough { get; set; }

    public int Skipped { get; set; }

    public string? Error { get; set; }

    /// <summary>The template's key when the send used one (spec 0056); the content is a copy.</summary>
    public string? TemplateKey { get; set; }

    /// <summary>The send's custom variable values (spec 0056): a JSON object of strings, only the names the content uses.</summary>
    public string? Variables { get; set; }

    /// <summary>When the send goes out: its <c>created_at</c> for a send now (spec 0056).</summary>
    public DateTimeOffset SendAt { get; set; }

    /// <summary>When the dispatch check passed (spec 0056, AC-11).</summary>
    public DateTimeOffset? DispatchedAt { get; set; }

    /// <summary>When the send was canceled (spec 0056, AC-13).</summary>
    public DateTimeOffset? CanceledAt { get; set; }

    /// <summary><c>api_key</c> or <c>account</c>: who made it, checked again at dispatch.</summary>
    public required string CreatedByType { get; set; }

    public Guid CreatedById { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>One of a project's app email templates (spec 0056), in <c>email.templates</c>.</summary>
internal sealed class AppTemplateRow
{
    public Guid Id { get; set; }

    public Guid ProjectId { get; set; }

    public required string Key { get; set; }

    public required string Name { get; set; }

    public string? Description { get; set; }

    public required string Subject { get; set; }

    public required string Text { get; set; }

    public string? Html { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>A project's own SMTP settings (spec 0054, AC-21), in <c>email.project_smtp_settings</c>.</summary>
internal sealed class ProjectSmtpSettingsRow
{
    public Guid ProjectId { get; set; }

    public required string Host { get; set; }

    public int Port { get; set; }

    public required string Security { get; set; }

    public string? Username { get; set; }

    /// <summary><c>ISecretProtector</c> output only, under the project's scope (purpose <c>email.project_smtp.password</c>).</summary>
    public byte[]? Password { get; set; }

    public required string FromAddress { get; set; }

    public string? FromName { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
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
