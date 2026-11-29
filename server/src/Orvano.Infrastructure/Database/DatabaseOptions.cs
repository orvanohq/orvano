using System.ComponentModel.DataAnnotations;

namespace Orvano.Infrastructure.Database;

/// <summary>Optional database settings, bound from the <c>Database</c> section (spec 0005, "Configuration required").</summary>
public sealed class DatabaseOptions
{
    /// <summary>The configuration section.</summary>
    public const string Section = "Database";

    /// <summary>
    /// The app login's name, for when <c>&lt;owner user&gt;_app</c> does not fit (an owner user with a dot, for example).
    /// </summary>
    public string? RuntimeRole { get; set; }

    /// <summary>The size of the owner login's pool, used only by startup and the project provisioner.</summary>
    [Range(1, 100)]
    public int OwnerMaxPoolSize { get; set; } = 3;

    /// <summary>Limits applied to every tenant transaction.</summary>
    public TenantTimeoutOptions Tenant { get; set; } = new();
}

/// <summary>Limits applied to every tenant transaction, bound from <c>Database:Tenant</c>.</summary>
public sealed class TenantTimeoutOptions
{
    /// <summary>The statement timeout under the project's <c>api</c> role (callers that obey rules).</summary>
    public TimeSpan RulesStatementTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>The statement timeout under the project's <c>owner</c> role (callers that bypass rules).</summary>
    public TimeSpan BypassStatementTimeout { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>The lock timeout in every tenant transaction.</summary>
    public TimeSpan LockTimeout { get; set; } = TimeSpan.FromSeconds(5);
}
