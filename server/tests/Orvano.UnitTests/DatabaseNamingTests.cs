using Npgsql;
using Orvano.Infrastructure.Database;
using Orvano.Modules.Projects.Domain;
using Orvano.Wire.Ids;

namespace Orvano.UnitTests;

/// <summary>Project schema and role names, project names, and the app login settings (spec 0005).</summary>
public sealed class DatabaseNamingTests
{
    [Fact]
    public void Project_names_come_only_from_the_project_id()
    {
        var project = OrvanoId.Parse<ProjectId>("prj_01h455vb4pex5vsknk084sn02q");

        Assert.Equal("prj_01h455vb4pex5vsknk084sn02q", ProjectSchema.SchemaName(project, DatabaseId.DefaultOf(project)));
        Assert.Equal("prj_01h455vb4pex5vsknk084sn02q_owner", ProjectSchema.OwnerRole(project));
        Assert.Equal("prj_01h455vb4pex5vsknk084sn02q_api", ProjectSchema.ApiRole(project));
        Assert.Equal("\"prj_01h455vb4pex5vsknk084sn02q_api\"", ProjectSchema.Quote(ProjectSchema.ApiRole(project)));
    }

    [Theory]
    [InlineData("prj_x\"; DROP ROLE x; --")]
    [InlineData("public")]
    [InlineData("prj_01h455vb4pex5vsknk084sn02q_admin")]
    public void Quoting_refuses_anything_that_is_not_a_project_name(string name) =>
        Assert.Throws<ArgumentException>(() => ProjectSchema.Quote(name));

    [Theory]
    [InlineData("Shop", "Shop")]
    [InlineData("  Shop  ", "Shop")]
    [InlineData("Café ☕", "Café ☕")]
    public void Valid_project_names_are_trimmed(string raw, string expected)
    {
        Assert.True(ProjectName.TryCreate(raw, out var name, out _));
        Assert.Equal(expected, name.Value);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a\u0000b")]
    [InlineData("line\nbreak")]
    public void Invalid_project_names_are_refused(string raw) =>
        Assert.False(ProjectName.TryCreate(raw, out _, out _));

    [Fact]
    public void A_project_name_is_at_most_63_characters()
    {
        Assert.True(ProjectName.TryCreate(new string('a', 63), out _, out _));
        Assert.False(ProjectName.TryCreate(new string('a', 64), out _, out _));
    }

    [Theory]
    [InlineData("acme", true)]
    [InlineData("acme-inc", true)]
    [InlineData("ab", false)]
    [InlineData("-acme", false)]
    [InlineData("acme-", false)]
    [InlineData("Acme", false)]
    public void Organization_slugs_follow_the_rules(string slug, bool valid) =>
        Assert.Equal(valid, Organization.TryCreate("Acme", slug, DateTimeOffset.UnixEpoch, out _, out _));

    [Fact]
    public void The_app_login_is_the_owner_plus_app_and_its_password_is_derived_and_stable()
    {
        Assert.True(DatabaseLogins.TryCreate("Host=db;Database=orvano;Username=orvano;Password=secret", new DatabaseOptions(), out var logins, out _));

        Assert.Equal("orvano_app", logins!.AppUser);
        Assert.Matches("^[0-9a-f]{64}$", logins.AppPassword);
        Assert.Equal(AppLoginCredentials.DerivePassword("secret", "orvano_app"), logins.AppPassword);
        Assert.NotEqual(AppLoginCredentials.DerivePassword("secret2", "orvano_app"), logins.AppPassword);
        Assert.NotEqual(AppLoginCredentials.DerivePassword("secret", "other_app"), logins.AppPassword);
        Assert.Contains("Username=orvano_app", logins.AppConnectionString(), StringComparison.Ordinal);
    }

    // The chiseled image has no Kerberos library; trying GSS prints a plain text line and breaks the all JSON logs rule.
    [Theory]
    [InlineData("Host=db;Database=orvano;Username=orvano;Password=secret", GssEncryptionMode.Disable)]
    [InlineData("Host=db;Database=orvano;Username=orvano;Password=secret;GSS Encryption Mode=Prefer", GssEncryptionMode.Prefer)]
    public void Both_logins_turn_gss_encryption_off_unless_the_connection_string_sets_it(string connectionString, GssEncryptionMode expected)
    {
        Assert.True(DatabaseLogins.TryCreate(connectionString, new DatabaseOptions(), out var logins, out _));

        Assert.Equal(expected, new NpgsqlConnectionStringBuilder(logins!.OwnerConnectionString).GssEncryptionMode);
        Assert.Equal(expected, new NpgsqlConnectionStringBuilder(logins.AppConnectionString()).GssEncryptionMode);
    }

    [Theory]
    [InlineData("Host=db;Database=orvano;Username=orvano", null, "Password")]
    [InlineData("Host=db;Database=orvano;Password=x", null, "Username")]
    [InlineData("Host=db;Database=orvano;Username=orvano;Password=x;No Reset On Close=true", null, "No Reset On Close")]
    [InlineData("Host=db;Database=orvano;Username=my.user;Password=x", null, "Database:RuntimeRole")]
    [InlineData("Host=db;Database=orvano;Username=orvano;Password=x", "orvano", "must differ")]
    [InlineData("Host=db;Database=orvano;Username=orvano;Password=x", "Bad-Name", "Database:RuntimeRole")]
    public void Bad_login_settings_stop_startup_naming_the_setting(string connectionString, string? runtimeRole, string expected)
    {
        Assert.False(DatabaseLogins.TryCreate(connectionString, new DatabaseOptions { RuntimeRole = runtimeRole }, out _, out var error));
        Assert.Contains(expected, error, StringComparison.Ordinal);
        Assert.DoesNotContain("Password=x", error, StringComparison.Ordinal);
    }

    [Fact]
    public void The_scram_verifier_matches_the_rfc_7677_test_vector()
    {
        // RFC 7677 section 3: user "user", password "pencil", salt W22ZaJ0SNY7soEsUEjb6gQ==, 4096 iterations.
        var verifier = AppLoginCredentials.ComputeScramVerifier("pencil", Convert.FromBase64String("W22ZaJ0SNY7soEsUEjb6gQ=="));

        Assert.Equal("SCRAM-SHA-256$4096:W22ZaJ0SNY7soEsUEjb6gQ==$WG5d8oPm3OtcPnkdi4Uo7BkeZkBFzpcXkuLmtbsT4qY=:wfPLwcE6nTWhTAmQ7tl2KeoiWGPlZqQxSrmfPwDl2dU=", verifier);
    }
}
