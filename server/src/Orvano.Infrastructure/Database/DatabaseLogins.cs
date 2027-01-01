using System.Data.Common;
using System.Text.RegularExpressions;
using Npgsql;

namespace Orvano.Infrastructure.Database;

/// <summary>
/// The two logins Orvano uses (spec 0005, "Two logins"): the owner from <c>ConnectionStrings:orvano</c>, used only by
/// startup and the project provisioner, and the app login every request uses. Built from settings alone; opens nothing.
/// </summary>
public sealed partial class DatabaseLogins
{
    private DatabaseLogins(string ownerConnectionString, string ownerUser, string ownerPassword, string database, string appUser)
    {
        OwnerConnectionString = ownerConnectionString;
        OwnerUser = ownerUser;
        OwnerPassword = ownerPassword;
        Database = database;
        AppUser = appUser;
        AppPassword = AppLoginCredentials.DerivePassword(ownerPassword, appUser);
    }

    /// <summary>The owner user named in the connection string.</summary>
    public string OwnerUser { get; }

    /// <summary>The app login: <c>&lt;owner user&gt;_app</c>, or <c>Database:RuntimeRole</c>.</summary>
    public string AppUser { get; }

    /// <summary>The database Orvano lives in.</summary>
    public string Database { get; }

    internal string OwnerConnectionString { get; }

    internal string OwnerPassword { get; }

    internal string AppPassword { get; }

    /// <summary>The connection string for the app login: the owner's, with the user and password replaced.</summary>
    internal string AppConnectionString(string? overrideHost = null)
    {
        var builder = new NpgsqlConnectionStringBuilder(OwnerConnectionString)
        {
            Username = AppUser,
            Password = AppPassword,
        };
        if (overrideHost is not null)
        {
            builder.Host = overrideHost;
        }

        return builder.ConnectionString;
    }

    /// <summary>
    /// Reads the logins from the settings, or returns the reason startup must stop, naming the setting. A missing or
    /// malformed connection string is reported by <see cref="OrvanoDatabaseOptions"/> itself, so it is not repeated.
    /// </summary>
    public static bool TryCreate(string? connectionString, DatabaseOptions options, out DatabaseLogins? logins, out string? error)
    {
        ArgumentNullException.ThrowIfNull(options);
        logins = null;
        error = null;

        NpgsqlConnectionStringBuilder builder;
        try
        {
            builder = new NpgsqlConnectionStringBuilder(connectionString);
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException)
        {
            error = OrvanoDatabaseOptions.MalformedMessage;
            return false;
        }

        if (string.IsNullOrEmpty(builder.Username))
        {
            error = "The setting ConnectionStrings:orvano has no Username. Name the owner login that owns the database.";
            return false;
        }

        if (string.IsNullOrEmpty(builder.Password))
        {
            error = "The setting ConnectionStrings:orvano has no Password. Orvano derives its app login's password from the owner's, so the owner needs one.";
            return false;
        }

        if (SetsNoResetOnClose(connectionString))
        {
            error = "The setting ConnectionStrings:orvano sets No Reset On Close. Remove it: pooled connections must be reset between uses.";
            return false;
        }

        if (string.IsNullOrEmpty(builder.Database))
        {
            error = "The setting ConnectionStrings:orvano has no Database. Orvano needs a database of its own.";
            return false;
        }

        var appUser = string.IsNullOrWhiteSpace(options.RuntimeRole) ? builder.Username + "_app" : options.RuntimeRole;
        var source = string.IsNullOrWhiteSpace(options.RuntimeRole)
            ? "derived from the Username in ConnectionStrings:orvano; set Database:RuntimeRole to choose another"
            : "set by Database:RuntimeRole";

        if (!LoginName().IsMatch(appUser))
        {
            error = $"The app login name '{appUser}' ({source}) must be lowercase letters, digits and underscores, start with a letter or underscore, and be at most 63 characters.";
            return false;
        }

        if (string.Equals(appUser, builder.Username, StringComparison.Ordinal))
        {
            error = $"The app login name '{appUser}' ({source}) must differ from the owner login in ConnectionStrings:orvano.";
            return false;
        }

        // Applied here, where both logins' connection strings are born, so every connection Orvano opens gets it.
        DisableGssUnlessSet(builder, connectionString);
        logins = new DatabaseLogins(builder.ConnectionString, builder.Username, builder.Password, builder.Database, appUser);
        return true;
    }

    /// <summary>
    /// Npgsql tries GSS encryption by default, which loads the Kerberos library. The chiseled image has none, and the
    /// failed load prints a plain text line to stdout, breaking the all JSON logs rule. Off unless the string asks for it.
    /// </summary>
    internal static void DisableGssUnlessSet(NpgsqlConnectionStringBuilder builder, string? connectionString)
    {
        var written = new DbConnectionStringBuilder { ConnectionString = connectionString };
        if (!written.ContainsKey("GSS Encryption Mode") && !written.ContainsKey("GssEncryptionMode"))
        {
            builder.GssEncryptionMode = GssEncryptionMode.Disable;
        }
    }

    // The plain builder holds only the keys written in the string.
    private static bool SetsNoResetOnClose(string? connectionString)
    {
        var written = new DbConnectionStringBuilder { ConnectionString = connectionString };
        return written.ContainsKey("No Reset On Close") || written.ContainsKey("NoResetOnClose");
    }

    [GeneratedRegex("^[a-z_][a-z0-9_]{0,62}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex LoginName();
}
