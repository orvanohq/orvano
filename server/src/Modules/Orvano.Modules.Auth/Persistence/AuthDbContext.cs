using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Database;
using Orvano.Modules.Auth.Domain;
using Orvano.Modules.Auth.Invitations;
using Orvano.Modules.Auth.SigningKeys;
using Orvano.Modules.Auth.Users;
using Orvano.Modules.Auth.UserSessions;

namespace Orvano.Modules.Auth.Persistence;

/// <summary>
/// The <c>auth</c> schema. <c>signing_keys</c> (spec 0012), <c>users</c> and <c>user_sessions</c> (spec 0016) have a
/// <c>project_id</c>, and each takes the project wall.
/// </summary>
internal sealed class AuthDbContext(DbContextOptions<AuthDbContext> options) : OrvanoDbContext(options)
{
    public const string Schema = "auth";

    /// <summary>
    /// The <c>SECURITY DEFINER</c> function refresh finds a session by the hash of its refresh token through (spec
    /// 0016): the one read of sessions across projects. Granted to the app login; only <c>UserSessions/</c> names it.
    /// </summary>
    public const string FindUserSession = "find_user_session";

    /// <summary>
    /// The <c>SECURITY DEFINER</c> function the OAuth callback finds its flow's project and provider through, by the
    /// hash of the <c>state</c> (spec 0022): it carries no project header. Granted to the app login; only <c>OAuth/</c> names it.
    /// </summary>
    public const string FindOAuthFlow = "find_oauth_flow";

    /// <summary>The unique index on an identity's provider subject within a project (spec 0022).</summary>
    public const string IdentitySubjectIndex = "ix_user_identities_project_id_provider_subject";

    /// <summary>The unique index allowing one identity per provider per user (spec 0022).</summary>
    public const string IdentityUserProviderIndex = "ix_user_identities_user_id_provider";

    /// <summary>The unique index that allows one current signing key per project.</summary>
    public const string CurrentSigningKeyIndex = "ix_signing_keys_project_id_current";

    /// <summary>The unique index on a user's normalized email within a project.</summary>
    public const string UserEmailIndex = "ix_users_project_id_email_normalized";

    public DbSet<Account> Accounts => Set<Account>();

    public DbSet<AccountSession> Sessions => Set<AccountSession>();

    public DbSet<InstanceClaimRow> Instance => Set<InstanceClaimRow>();

    public DbSet<SignInFailureRow> SignInFailures => Set<SignInFailureRow>();

    public DbSet<Invitation> Invitations => Set<Invitation>();

    public DbSet<AccountPasswordResetRow> AccountPasswordResets => Set<AccountPasswordResetRow>();

    /// <summary>The CLI's device code sign in requests (spec 0031).</summary>
    public DbSet<CliLoginRow> CliLogins => Set<CliLoginRow>();

    public DbSet<SigningKey> SigningKeys => Set<SigningKey>();

    /// <summary>The index the users list walks (spec 0027).</summary>
    public const string UserListIndex = "ix_users_project_created";

    /// <summary>
    /// Spec 0027, AC-4: the labels check. The pattern reads the joined list, so the list must also be what splitting that
    /// text gives back: an entry that is empty or holds a space would not be.
    /// </summary>
    public const string UserLabelsCheck =
        "cardinality(labels) <= 20 AND array_position(labels, NULL) IS NULL AND labels = string_to_array(array_to_string(labels, ' '), ' ') AND array_to_string(labels, ' ') ~ '^([a-z0-9][a-z0-9_-]{0,35}( [a-z0-9][a-z0-9_-]{0,35})*)?$'";

    public DbSet<User> Users => Set<User>();

    public DbSet<UserSession> UserSessions => Set<UserSession>();

    public DbSet<EmailTokenRow> EmailTokens => Set<EmailTokenRow>();

    public DbSet<UserSignInFailureRow> UserSignInFailures => Set<UserSignInFailureRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);

        modelBuilder.Entity<Account>(entity =>
        {
            entity.ToTable("accounts", table => table.HasCheckConstraint("ck_accounts_pending_role", "pending_role IN ('admin', 'developer', 'viewer')"));
            entity.HasKey(a => a.Id);
            entity.Property(a => a.Id).ValueGeneratedNever();
            entity.Property(a => a.Email).IsRequired();
            entity.Property(a => a.EmailNormalized).IsRequired();
            entity.Property(a => a.Name).IsRequired();
            entity.Property(a => a.PasswordHash).IsRequired();
            entity.HasIndex(a => a.EmailNormalized).IsUnique();
            // The startup repair reads the few accounts waiting for their member (spec 0011).
            entity.HasIndex(a => a.PendingRole).HasFilter("pending_role IS NOT NULL").HasDatabaseName("ix_accounts_pending_role");
        });

        modelBuilder.Entity<AccountSession>(entity =>
        {
            entity.ToTable("account_sessions", table =>
            {
                // Spec 0031: a console session or a CLI login; only a CLI login carries a client name.
                table.HasCheckConstraint("ck_account_sessions_kind", "kind IN ('console', 'cli')");
                table.HasCheckConstraint("ck_account_sessions_client_name", "(kind = 'cli') = (client_name IS NOT NULL) AND (client_name IS NULL OR char_length(client_name) BETWEEN 1 AND 100)");
            });
            entity.HasKey(s => s.Id);
            entity.Property(s => s.Id).ValueGeneratedNever();
            entity.Property(s => s.TokenHash).IsRequired();
            entity.Property(s => s.Ip).HasColumnType("inet");
            entity.Property(s => s.Kind).IsRequired().HasDefaultValue(AccountSessionKinds.Console);
            entity.HasOne<Account>().WithMany().HasForeignKey(s => s.AccountId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(s => s.TokenHash).IsUnique();
            entity.HasIndex(s => new { s.AccountId, s.Kind, s.CreatedAt });
        });

        modelBuilder.Entity<CliLoginRow>(entity =>
        {
            entity.ToTable("cli_logins", table =>
            {
                table.HasCheckConstraint("ck_cli_logins_status", "status IN ('pending', 'approved', 'denied')");
                table.HasCheckConstraint("ck_cli_logins_decision", "(status = 'pending') = (account_id IS NULL AND decided_at IS NULL)");
                table.HasCheckConstraint("ck_cli_logins_hashes", "octet_length(device_code_hash) = 32 AND octet_length(user_code_hash) = 32");
                table.HasCheckConstraint("ck_cli_logins_client_name", "char_length(client_name) BETWEEN 1 AND 100");
                table.HasCheckConstraint("ck_cli_logins_interval", "interval_seconds BETWEEN 1 AND 60");
            });
            entity.HasKey(c => c.Id);
            entity.Property(c => c.Id).ValueGeneratedNever();
            entity.Property(c => c.DeviceCodeHash).IsRequired();
            entity.Property(c => c.UserCodeHash).IsRequired();
            entity.Property(c => c.Status).IsRequired();
            entity.Property(c => c.ClientName).IsRequired();
            entity.Property(c => c.ClientIp).HasColumnType("inet");
            entity.HasOne<Account>().WithMany().HasForeignKey(c => c.AccountId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(c => c.DeviceCodeHash).IsUnique();
            entity.HasIndex(c => c.UserCodeHash).IsUnique();
            entity.HasIndex(c => c.ClientIp).HasFilter("status = 'pending'").HasDatabaseName("ix_cli_logins_pending_client_ip");
            entity.HasIndex(c => c.AccountId).HasFilter("account_id IS NOT NULL").HasDatabaseName("ix_cli_logins_account_id");
            entity.HasIndex(c => c.ExpiresAt);
        });

        modelBuilder.Entity<InstanceClaimRow>(entity =>
        {
            entity.ToTable("instance", table => table.HasCheckConstraint("ck_instance_id", "id = 1"));
            entity.HasKey(i => i.Id);
            entity.Property(i => i.Id).ValueGeneratedNever();
            entity.Property(i => i.OrganizationName).IsRequired();
            // Spec 0011: removing the claimant deletes their account; the instance stays claimed with no account.
            entity.HasOne<Account>().WithMany().HasForeignKey(i => i.AccountId).OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<Invitation>(entity =>
        {
            entity.ToTable("invitations", table => table.HasCheckConstraint("ck_invitations_role", "role IN ('admin', 'developer', 'viewer')"));
            entity.HasKey(i => i.Id);
            entity.Property(i => i.Id).ValueGeneratedNever();
            entity.Property(i => i.Email).IsRequired();
            entity.Property(i => i.EmailNormalized).IsRequired();
            entity.Property(i => i.Role).HasConversion(role => role.ToName(), name => RoleFromName(name)).IsRequired();
            entity.Property(i => i.TokenHash).IsRequired();
            entity.HasOne<Account>().WithMany().HasForeignKey(i => i.InvitedBy).OnDelete(DeleteBehavior.SetNull);
            entity.HasIndex(i => i.EmailNormalized).IsUnique();
            entity.HasIndex(i => i.TokenHash).IsUnique();
            entity.HasIndex(i => i.ExpiresAt);
            // Spec 0024: the invite email of the current link; the send job asks whether it is still current.
            entity.HasIndex(i => i.EmailId).HasFilter("email_id IS NOT NULL").HasDatabaseName("ix_invitations_email_id");
        });

        // Spec 0024: the one live console password reset link of each account, held only as its SHA-256.
        modelBuilder.Entity<AccountPasswordResetRow>(entity =>
        {
            entity.ToTable("account_password_resets", table => table.HasCheckConstraint("ck_account_password_resets_token_hash", "octet_length(token_hash) = 32"));
            entity.HasKey(r => r.AccountId);
            entity.Property(r => r.AccountId).ValueGeneratedNever();
            entity.Property(r => r.TokenHash).IsRequired();
            entity.HasOne<Account>().WithMany().HasForeignKey(r => r.AccountId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(r => r.TokenHash).IsUnique();
            entity.HasIndex(r => r.ExpiresAt);
        });

        modelBuilder.Entity<SignInFailureRow>(entity =>
        {
            entity.ToTable("sign_in_failures");
            entity.HasKey(f => f.EmailKey);
        });

        // The project lives in the Projects module, so project_id is an ID only, with no foreign key (spec 0012).
        modelBuilder.Entity<SigningKey>(entity =>
        {
            entity.ToTable("signing_keys", table => table.HasCheckConstraint("ck_signing_keys_algorithm", "algorithm = 'ES256'"));
            entity.HasKey(k => k.Id);
            entity.Property(k => k.Id).ValueGeneratedNever();
            entity.Property(k => k.Algorithm).IsRequired();
            entity.Property(k => k.PublicJwk).HasColumnType("jsonb").IsRequired();
            entity.Property(k => k.PrivateKey).IsRequired();
            // Spec 0016: one current key per project; retiring keys sit beside it until they retire.
            entity.HasIndex(k => k.ProjectId, CurrentSigningKeyIndex).IsUnique().HasFilter("retires_at IS NULL").HasDatabaseName(CurrentSigningKeyIndex);
            entity.HasIndex(k => k.ProjectId, "ix_signing_keys_project_id").HasDatabaseName("ix_signing_keys_project_id");
        });

        // Spec 0016: an end user of one project. The project lives in the Projects module, so no foreign key.
        modelBuilder.Entity<User>(entity =>
        {
            // Spec 0022: identities live in auth.user_identities, read and written by UserIdentityStore, never through EF Core.
            entity.Ignore(u => u.Identities);
            entity.ToTable("users", table =>
            {
                table.HasCheckConstraint("ck_users_email_normalized", "(email IS NULL) = (email_normalized IS NULL)");
                // Spec 0018: a password needs an email, and its change time is set exactly when it is.
                table.HasCheckConstraint("ck_users_password_email", "password_hash IS NULL OR email IS NOT NULL");
                table.HasCheckConstraint("ck_users_password_changed_at", "(password_hash IS NULL) = (password_changed_at IS NULL)");
                // Spec 0027: at most 20 labels, none NULL, each a lowercase slug (the app keeps them sorted and unique).
                table.HasCheckConstraint("ck_users_labels", UserLabelsCheck);
            });
            entity.HasKey(u => u.Id);
            entity.Property(u => u.Id).ValueGeneratedNever();
            entity.Property(u => u.Labels).HasDefaultValueSql("'{}'").IsRequired();
            entity.HasIndex(u => new { u.ProjectId, u.EmailNormalized }, UserEmailIndex).IsUnique().HasFilter("email_normalized IS NOT NULL").HasDatabaseName(UserEmailIndex);
            // Spec 0027: the users list walks the project's users newest first.
            entity.HasIndex(u => new { u.ProjectId, u.CreatedAt, u.Id }, UserListIndex).IsDescending(false, true, true).HasDatabaseName(UserListIndex);
        });

        modelBuilder.Entity<UserSession>(entity =>
        {
            entity.ToTable("user_sessions", table =>
            {
                table.HasCheckConstraint("ck_user_sessions_sign_in_method", "sign_in_method IN ('server', 'password', 'magic_link', 'passcode', 'google', 'apple')");
                table.HasCheckConstraint("ck_user_sessions_refresh_token_hash", "octet_length(refresh_token_hash) = 32");
                table.HasCheckConstraint("ck_user_sessions_previous_token_hash", "previous_token_hash IS NULL OR octet_length(previous_token_hash) = 32");
                table.HasCheckConstraint("ck_user_sessions_rotated_at", "(previous_token_hash IS NULL) = (rotated_at IS NULL)");
            });
            entity.HasKey(s => s.Id);
            entity.Property(s => s.Id).ValueGeneratedNever();
            entity.Property(s => s.RefreshTokenHash).IsRequired();
            entity.Property(s => s.SignInMethod).IsRequired();
            entity.Property(s => s.Ip).HasColumnType("inet");
            entity.HasOne<User>().WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(s => s.RefreshTokenHash).IsUnique();
            entity.HasIndex(s => s.PreviousTokenHash).IsUnique().HasFilter("previous_token_hash IS NOT NULL");
            entity.HasIndex(s => new { s.ProjectId, s.UserId });
            entity.HasIndex(s => s.UserId);
            entity.HasIndex(s => s.LastRefreshedAt);
            entity.HasIndex(s => s.ExpiresAt);
        });

        // Spec 0018: the current verification and reset token of each user, held only as its SHA-256.
        modelBuilder.Entity<EmailTokenRow>(entity =>
        {
            entity.ToTable("email_tokens", table =>
            {
                table.HasCheckConstraint("ck_email_tokens_kind", "kind IN ('verification', 'password_reset')");
                table.HasCheckConstraint("ck_email_tokens_token_hash", "octet_length(token_hash) = 32");
            });
            entity.HasKey(t => new { t.UserId, t.Kind });
            entity.Property(t => t.Kind).IsRequired();
            entity.Property(t => t.TokenHash).IsRequired();
            entity.Property(t => t.EmailNormalized).IsRequired();
            entity.HasOne<User>().WithMany().HasForeignKey(t => t.UserId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(t => t.TokenHash).IsUnique();
            entity.HasIndex(t => t.ProjectId);
        });

        // Spec 0021: the current magic link and passcode of each project and email, held only as a hash. Keyed by the
        // email, not a user, because the user may not exist until the token is used.
        modelBuilder.Entity<SignInTokenRow>(entity =>
        {
            entity.ToTable("sign_in_tokens", table =>
            {
                table.HasCheckConstraint("ck_sign_in_tokens_kind", "kind IN ('magic_link', 'passcode')");
                table.HasCheckConstraint("ck_sign_in_tokens_token_hash", "octet_length(token_hash) = 32");
                table.HasCheckConstraint("ck_sign_in_tokens_failed_attempts", "failed_attempts BETWEEN 0 AND 5");
            });
            entity.HasKey(t => new { t.ProjectId, t.EmailNormalized, t.Kind });
            entity.Property(t => t.Kind).IsRequired();
            entity.Property(t => t.Email).IsRequired();
            entity.Property(t => t.TokenHash).IsRequired();
            entity.Property(t => t.FailedAttempts).HasDefaultValue(0);
            entity.HasIndex(t => t.TokenHash).IsUnique();
            entity.HasIndex(t => t.ExpiresAt);
        });

        // Spec 0018: the end user sign in throttle, per project and email (spec 0010's counter, behind the wall).
        modelBuilder.Entity<UserSignInFailureRow>(entity =>
        {
            entity.ToTable("user_sign_in_failures");
            entity.HasKey(f => new { f.ProjectId, f.EmailKey });
            entity.Property(f => f.EmailKey).IsRequired();
            entity.HasIndex(f => f.WindowStartedAt);
        });

        // Spec 0026: each project's overrides of the auth limits, the password rules and the failure lock.
        modelBuilder.Entity<SecuritySettingsRow>(entity =>
        {
            entity.ToTable("security_settings", table =>
                table.HasCheckConstraint("ck_security_settings_overrides", "jsonb_typeof(overrides) = 'object'"));
            entity.HasKey(s => s.ProjectId);
            entity.Property(s => s.Overrides).HasColumnType("jsonb").IsRequired();
        });

        // Spec 0027: each project's sign in method switches; no row means every method and sign ups are on.
        modelBuilder.Entity<SignInMethodsRow>(entity =>
        {
            entity.ToTable("sign_in_methods");
            entity.HasKey(s => s.ProjectId);
        });

        // Spec 0022: each project's Google and Apple credentials, the secret only as ISecretProtector output.
        modelBuilder.Entity<OAuthProviderRow>(entity =>
        {
            entity.ToTable("oauth_providers", table =>
            {
                table.HasCheckConstraint("ck_oauth_providers_provider", "provider IN ('google', 'apple')");
                table.HasCheckConstraint("ck_oauth_providers_apple", "(provider = 'apple') = (apple_team_id IS NOT NULL) AND (apple_team_id IS NULL) = (apple_key_id IS NULL)");
                table.HasCheckConstraint("ck_oauth_providers_native_client_ids", "cardinality(native_client_ids) <= 10");
            });
            entity.HasKey(p => new { p.ProjectId, p.Provider });
            entity.Property(p => p.Provider).IsRequired();
            entity.Property(p => p.ClientId).IsRequired();
            entity.Property(p => p.Secret).IsRequired();
            entity.Property(p => p.NativeClientIds).IsRequired().HasDefaultValueSql("'{}'::text[]");
        });

        // Spec 0025: every native ID token a sign in accepted, by hash, until it expires, so each signs in once.
        modelBuilder.Entity<UsedIdTokenRow>(entity =>
        {
            entity.ToTable("used_id_tokens", table =>
            {
                table.HasCheckConstraint("ck_used_id_tokens_provider", "provider IN ('google', 'apple')");
                table.HasCheckConstraint("ck_used_id_tokens_token_hash", "octet_length(token_hash) = 32");
            });
            entity.HasKey(t => new { t.ProjectId, t.TokenHash });
            entity.Property(t => t.Provider).IsRequired();
            entity.HasIndex(t => t.ExpiresAt);
        });

        // Spec 0022: a sign in from its start to its use, held only as hashes of the state and the one time code.
        modelBuilder.Entity<OAuthFlowRow>(entity =>
        {
            entity.ToTable("oauth_flows", table =>
            {
                table.HasCheckConstraint("ck_oauth_flows_provider", "provider IN ('google', 'apple')");
                table.HasCheckConstraint("ck_oauth_flows_state_hash", "octet_length(state_hash) = 32");
                table.HasCheckConstraint("ck_oauth_flows_code_hash", "code_hash IS NULL OR octet_length(code_hash) = 32");
                table.HasCheckConstraint("ck_oauth_flows_subject", "(subject IS NULL) = (code_hash IS NULL)");
            });
            entity.HasKey(f => f.StateHash);
            entity.Property(f => f.Provider).IsRequired();
            entity.Property(f => f.RedirectUrl).IsRequired();
            entity.Property(f => f.CodeChallenge).IsRequired();
            entity.Property(f => f.CallbackUrl).IsRequired();
            entity.HasIndex(f => f.ProjectId);
            entity.HasIndex(f => f.ExpiresAt);
            entity.HasIndex(f => f.CodeHash).IsUnique().HasFilter("code_hash IS NOT NULL");
        });

        // Spec 0022: a user's Google or Apple account, keyed by the provider's subject.
        modelBuilder.Entity<UserIdentityRow>(entity =>
        {
            entity.ToTable("user_identities", table =>
            {
                table.HasCheckConstraint("ck_user_identities_provider", "provider IN ('google', 'apple')");
                table.HasCheckConstraint("ck_user_identities_subject", "char_length(subject) BETWEEN 1 AND 255");
                table.HasCheckConstraint("ck_user_identities_name", "name IS NULL OR char_length(name) <= 200");
            });
            entity.HasKey(i => i.Id);
            entity.Property(i => i.Id).ValueGeneratedNever();
            entity.Property(i => i.Provider).IsRequired();
            entity.Property(i => i.Subject).IsRequired();
            entity.HasOne<User>().WithMany().HasForeignKey(i => i.UserId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(i => new { i.UserId, i.Provider }, IdentityUserProviderIndex).IsUnique().HasDatabaseName(IdentityUserProviderIndex);
            entity.HasIndex(i => new { i.ProjectId, i.Provider, i.Subject }, IdentitySubjectIndex).IsUnique().HasDatabaseName(IdentitySubjectIndex);
        });
    }

    private static ApiRole RoleFromName(string name) =>
        ApiRoles.TryParse(name, out var role) ? role : throw new InvalidOperationException($"The stored role '{name}' is not a role.");
}

/// <summary>A row of <c>auth.account_password_resets</c> (spec 0024). Written only by raw SQL; the model is for the migration.</summary>
internal sealed class AccountPasswordResetRow
{
    public Orvano.Wire.Ids.AccountId AccountId { get; set; }

    public required byte[] TokenHash { get; set; }

    public Orvano.Wire.Ids.EmailId EmailId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }
}

/// <summary>
/// A row of <c>auth.cli_logins</c> (spec 0031): one CLI sign in request, holding only the hashes of its codes. Read and
/// written only by raw SQL in <c>CliLogins/</c>; the model is for the migration and the bulk deletes.
/// </summary>
internal sealed class CliLoginRow
{
    public Guid Id { get; set; }

    public required byte[] DeviceCodeHash { get; set; }

    public required byte[] UserCodeHash { get; set; }

    public required string Status { get; set; }

    public Orvano.Wire.Ids.AccountId? AccountId { get; set; }

    public required string ClientName { get; set; }

    public System.Net.IPAddress? ClientIp { get; set; }

    public string? UserAgent { get; set; }

    public int IntervalSeconds { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    public DateTimeOffset? LastPolledAt { get; set; }

    public DateTimeOffset? DecidedAt { get; set; }
}

/// <summary>A row of <c>auth.email_tokens</c> (spec 0018). Written only by raw SQL; the model is for the migration.</summary>
internal sealed class EmailTokenRow
{
    public Orvano.Wire.Ids.UserId UserId { get; set; }

    public required string Kind { get; set; }

    public Orvano.Wire.Ids.ProjectId ProjectId { get; set; }

    public required byte[] TokenHash { get; set; }

    public required string EmailNormalized { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }
}

/// <summary>A row of <c>auth.sign_in_tokens</c> (spec 0021). Written only by raw SQL; the model is for the migration.</summary>
internal sealed class SignInTokenRow
{
    public Orvano.Wire.Ids.ProjectId ProjectId { get; set; }

    public required string EmailNormalized { get; set; }

    public required string Kind { get; set; }

    public required string Email { get; set; }

    public required byte[] TokenHash { get; set; }

    public bool CreateUser { get; set; }

    public int FailedAttempts { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }
}

/// <summary>A row of <c>auth.user_sign_in_failures</c> (spec 0018). Written only by raw SQL; the model is for the migration.</summary>
internal sealed class UserSignInFailureRow
{
    public Orvano.Wire.Ids.ProjectId ProjectId { get; set; }

    public required string EmailKey { get; set; }

    public int Failures { get; set; }

    public DateTimeOffset WindowStartedAt { get; set; }

    public DateTimeOffset? LockedUntil { get; set; }
}

/// <summary>A row of <c>auth.security_settings</c> (spec 0026). Written only by raw SQL; the model is for the migration.</summary>
internal sealed class SecuritySettingsRow
{
    public Orvano.Wire.Ids.ProjectId ProjectId { get; set; }

    public required string Overrides { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>A row of <c>auth.sign_in_methods</c> (spec 0027). Written only by raw SQL; the model is for the migration.</summary>
internal sealed class SignInMethodsRow
{
    public Orvano.Wire.Ids.ProjectId ProjectId { get; set; }

    public bool Password { get; set; }

    public bool MagicLink { get; set; }

    public bool Passcode { get; set; }

    public bool SignUp { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>A row of <c>auth.oauth_providers</c> (spec 0022). Written only by raw SQL; the model is for the migration.</summary>
internal sealed class OAuthProviderRow
{
    public Orvano.Wire.Ids.ProjectId ProjectId { get; set; }

    public required string Provider { get; set; }

    public bool Enabled { get; set; }

    public required string ClientId { get; set; }

    public required byte[] Secret { get; set; }

    public string? AppleTeamId { get; set; }

    public string? AppleKeyId { get; set; }

    public required string[] NativeClientIds { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>A row of <c>auth.used_id_tokens</c> (spec 0025). Written only by raw SQL; the model is for the migration.</summary>
internal sealed class UsedIdTokenRow
{
    public Orvano.Wire.Ids.ProjectId ProjectId { get; set; }

    public required byte[] TokenHash { get; set; }

    public required string Provider { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>A row of <c>auth.oauth_flows</c> (spec 0022). Written only by raw SQL; the model is for the migration.</summary>
internal sealed class OAuthFlowRow
{
    public required byte[] StateHash { get; set; }

    public Orvano.Wire.Ids.ProjectId ProjectId { get; set; }

    public required string Provider { get; set; }

    public required string RedirectUrl { get; set; }

    public required string CodeChallenge { get; set; }

    public required string CallbackUrl { get; set; }

    public bool CreateUser { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    public byte[]? CodeHash { get; set; }

    public string? Subject { get; set; }

    public string? Email { get; set; }

    public string? Name { get; set; }

    public bool? EmailVerified { get; set; }

    public DateTimeOffset? AuthorizedAt { get; set; }
}

/// <summary>A row of <c>auth.user_identities</c> (spec 0022). Written only by raw SQL; the model is for the migration.</summary>
internal sealed class UserIdentityRow
{
    public Orvano.Wire.Ids.UserIdentityId Id { get; set; }

    public Orvano.Wire.Ids.ProjectId ProjectId { get; set; }

    public Orvano.Wire.Ids.UserId UserId { get; set; }

    public required string Provider { get; set; }

    public required string Subject { get; set; }

    public string? Email { get; set; }

    public bool EmailVerified { get; set; }

    public string? Name { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset LastSignInAt { get; set; }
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
