using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Server;

/// <summary>The errors of <c>orvano server upgrade</c>, <c>rollback</c> and <c>status</c> (spec 0095, AC-18).</summary>
internal static class UpgradeErrors
{
    public const string DocsUrl = "https://orvano.dev/docs/operate/upgrades/";

    public static CliException Downgrade(string current, string target, ServerFolder folder) =>
        new("cli.upgrade_downgrade", $"This server runs Orvano {current}, which is newer than this CLI's {target}. An upgrade only moves forward.",
            $"Update the CLI to the version you want, or go back to the version before the last upgrade with {folder.Command("rollback")}.", ExitCodes.Invalid, docsUrl: DocsUrl);

    public static CliException VersionSkip(string current, string target, string minimum, ServerFolder folder) =>
        new("cli.upgrade_version_skip", $"Orvano {target} cannot take a database from {current} directly: it needs {minimum} or newer.",
            $"Upgrade to {minimum} first (install that CLI with curl -fsSL https://get.orvano.dev | sudo sh -s -- --version {minimum} --no-init, then run {folder.Command("upgrade")}), then to {target}.",
            ExitCodes.Invalid, docsUrl: DocsUrl);

    public static CliException BaselineChanged(string current, string target, string message) =>
        new("cli.upgrade_baseline_changed", $"Orvano {target} cannot migrate this database from {current} in place: {message}",
            "Between two alphas a schema's first migration could be rebuilt; from the first beta on it cannot. The way across is a fresh install of the new version; see the upgrade docs.",
            ExitCodes.Invalid, docsUrl: DocsUrl);

    public static CliException Blocked(string reason, string detail, string hint) =>
        new("cli.upgrade_blocked", $"The upgrade is blocked ({reason}): {detail} Nothing was changed.", hint, ExitCodes.Conflict, docsUrl: DocsUrl);

    public static CliException Failed(string step, string detail, string hint) =>
        new("cli.upgrade_failed", $"The upgrade failed at the {step} step: {detail}", hint, ExitCodes.Failed, docsUrl: DocsUrl);

    public static CliException RollbackUnavailable(string reason, string detail, string hint) =>
        new("cli.rollback_unavailable", $"There is nothing to roll back ({reason}): {detail}", hint, ExitCodes.Conflict, docsUrl: DocsUrl);

    /// <param name="detail">What failed.</param>
    /// <param name="hint">How to go on.</param>
    /// <param name="stopped">Whether orvano is stopped; a start that took too long may still end well.</param>
    public static CliException RollbackFailed(string detail, string hint, bool stopped = true) =>
        new("cli.rollback_failed", $"The rollback failed: {detail}{(stopped ? " Orvano is stopped." : "")}", hint, ExitCodes.Failed, docsUrl: DocsUrl);

    public static CliException Unhealthy(IReadOnlyList<string> problems) =>
        new("cli.server_unhealthy", $"This server is not healthy: {string.Join("; ", problems)}.",
            "See the report above, which names the command that finishes an upgrade or a rollback that did not end; docker compose logs shows what a service said.", ExitCodes.Unavailable,
            docsUrl: DocsUrl);
}
