using System.CommandLine;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Server;

/// <summary>
/// <c>orvano server</c>: set up Orvano on a Linux server (<c>init</c>, spec 0089), and back it up and restore it
/// (<c>backup</c>, <c>backups</c>, <c>restore</c>, spec 0092), and upgrade it (<c>upgrade</c>, <c>rollback</c>, <c>status</c>, spec 0095).
/// </summary>
internal static class ServerCommands
{
    public static Command Create(CliHost host)
    {
        var server = new Command("server", "Set up and run Orvano on your own Linux server.");

        var dir = new Option<string>("--dir") { Description = $"The folder for the Compose file, the Caddyfile and .env. Default: {ServerFolder.DefaultDir}.", DefaultValueFactory = _ => ServerFolder.DefaultDir };
        var domain = new Option<string?>("--domain") { Description = "The domain Orvano answers on, such as orvano.example.com, or localhost." };
        var consoleDomain = new Option<string?>("--console-domain") { Description = "A domain of its own for the console, such as console.example.com, while apps keep calling --domain. Default: the console is on --domain." };
        var adminEmail = new Option<string?>("--admin-email") { Description = "The admin's email." };
        var adminName = new Option<string?>("--admin-name") { Description = $"The admin's name. Default: {ServerAnswers.DefaultAdminName}." };
        var organization = new Option<string?>("--organization") { Description = $"The organization's name. Default: {ServerAnswers.DefaultOrganization}." };
        var adminPasswordFile = new Option<string?>("--admin-password-file") { Description = "A file holding the admin's password (12 characters or more), or - for standard input." };
        var noSmtp = new Option<bool>("--no-smtp") { Description = "Skip SMTP; set it later on the Instance settings page." };
        var smtpHost = new Option<string?>("--smtp-host") { Description = "The mail server, such as smtp.example.com." };
        var smtpPort = new Option<int?>("--smtp-port") { Description = "The mail server's port. Default: 587 for starttls, 465 for tls, 25 for none." };
        var smtpSecurity = new Option<string?>("--smtp-security") { Description = "starttls (default), tls or none." };
        var smtpUsername = new Option<string?>("--smtp-username") { Description = "The mail server's sign in name; needs --smtp-password-file." };
        var smtpPasswordFile = new Option<string?>("--smtp-password-file") { Description = "A file holding the mail server's password, or - for standard input." };
        var smtpFrom = new Option<string?>("--smtp-from") { Description = "The from address. Default when asked: no-reply@<domain>." };
        var smtpFromName = new Option<string?>("--smtp-from-name") { Description = "The from name." };
        var imageTag = new Option<string?>("--image-tag") { Description = "Run these Orvano images instead of the ones matching this CLI's version." };
        var init = new Command("init", "Set up Orvano on this Linux server: check Docker, write the folder with new secrets, start the stack, create the admin and set SMTP. Safe to run again.")
        {
            dir, domain, consoleDomain, adminEmail, adminName, organization, adminPasswordFile, noSmtp, smtpHost, smtpPort, smtpSecurity, smtpUsername, smtpPasswordFile, smtpFrom,
            smtpFromName, imageTag,
        };
        init.SetAction(Cli.Action(host, (context, parse, cancellationToken) => ServerInit.RunAsync(context, parse, new ServerFlags
        {
            Domain = parse.GetValue(domain),
            ConsoleDomain = parse.GetValue(consoleDomain),
            AdminEmail = parse.GetValue(adminEmail),
            AdminName = parse.GetValue(adminName),
            Organization = parse.GetValue(organization),
            AdminPasswordFile = parse.GetValue(adminPasswordFile),
            NoSmtp = parse.GetValue(noSmtp),
            SmtpHost = parse.GetValue(smtpHost),
            SmtpPort = parse.GetValue(smtpPort),
            SmtpSecurity = parse.GetValue(smtpSecurity),
            SmtpUsername = parse.GetValue(smtpUsername),
            SmtpPasswordFile = parse.GetValue(smtpPasswordFile),
            SmtpFrom = parse.GetValue(smtpFrom),
            SmtpFromName = parse.GetValue(smtpFromName),
        }, parse.GetValue(dir) ?? ServerFolder.DefaultDir, parse.GetValue(imageTag), cancellationToken)));
        server.Add(init);
        server.Add(Backup(host));
        server.Add(Backups(host));
        server.Add(Restore(host));
        server.Add(Upgrade(host));
        server.Add(Rollback(host));
        server.Add(Status(host));
        return server;
    }

    private static Option<string> Dir() =>
        new("--dir") { Description = $"The folder orvano server init set up. Default: {ServerFolder.DefaultDir}.", DefaultValueFactory = _ => ServerFolder.DefaultDir };

    private static Command Backup(CliHost host)
    {
        var dir = Dir();
        var backup = new Command("backup", "Back up this server's Orvano now: the database and the files, encrypted, to the backup folder or bucket.") { dir };
        backup.SetAction(Cli.Action(host, (context, parse, cancellationToken) =>
            ServerBackups.BackupAsync(context, parse, parse.GetValue(dir) ?? ServerFolder.DefaultDir, cancellationToken)));
        return backup;
    }

    private static Command Backups(CliHost host)
    {
        var dir = Dir();
        var from = new Option<string?>("--from") { Description = "List the backups in this folder (it holds bkp_... folders, such as a copy from another server) instead of the backup target." };
        var backups = new Command("backups", "List this server's backups, newest first, and which of them can be restored here.") { dir, from };
        backups.SetAction(Cli.Action(host, (context, parse, cancellationToken) =>
            ServerBackups.ListAsync(context, parse, parse.GetValue(dir) ?? ServerFolder.DefaultDir, parse.GetValue(from), cancellationToken)));
        return backups;
    }

    private static Command Upgrade(CliHost host)
    {
        var dir = Dir();
        var yes = new Option<bool>("--yes") { Description = "Upgrade without asking for the typed word upgrade." };
        var noRollback = new Option<bool>("--no-rollback") { Description = "When the migrations fail, leave Orvano stopped instead of rolling back on its own." };
        var replace = new Option<bool>("--replace-local-changes") { Description = "Replace a compose.yaml or Caddyfile you changed with the new version's (the old ones are kept in previous/)." };
        var timeout = new Option<int>("--migrate-timeout") { Description = "Minutes the database migrations may take before they are stopped and rolled back. Default: 120.", DefaultValueFactory = _ => 120 };
        var upgrade = new Command("upgrade", "Upgrade this server's Orvano to this CLI's version: a backup first, then the new images, the database migrations and a restart. A failed migration rolls back on its own.")
        {
            dir, yes, noRollback, replace, timeout,
        };
        upgrade.SetAction(Cli.Action(host, (context, parse, cancellationToken) =>
        {
            var minutes = parse.GetValue(timeout);
            if (minutes is < 1 or > 1440)
            {
                throw CliErrors.Usage($"--migrate-timeout {minutes} is not between 1 and 1440 minutes.", "Pass the minutes the migrations may take, such as --migrate-timeout 240.");
            }

            return ServerUpgrade.RunAsync(context, parse, parse.GetValue(dir) ?? ServerFolder.DefaultDir,
                new UpgradeFlags(parse.GetValue(yes), parse.GetValue(noRollback), parse.GetValue(replace), TimeSpan.FromMinutes(minutes)), cancellationToken);
        }));
        return upgrade;
    }

    private static Command Rollback(CliHost host)
    {
        var dir = Dir();
        var yes = new Option<bool>("--yes") { Description = "Roll back without asking for the typed word rollback." };
        var rollback = new Command("rollback", "Undo the last upgrade: restore the backup taken just before it with the old version. Everything written since that backup is lost.") { dir, yes };
        rollback.SetAction(Cli.Action(host, (context, parse, cancellationToken) =>
            ServerRollback.RunAsync(context, parse, parse.GetValue(dir) ?? ServerFolder.DefaultDir, parse.GetValue(yes), cancellationToken)));
        return rollback;
    }

    private static Command Status(CliHost host)
    {
        var dir = Dir();
        var status = new Command("status", "Report this server's Orvano: the versions, each service's health, the database and the last upgrade.") { dir };
        status.SetAction(Cli.Action(host, (context, parse, cancellationToken) =>
            ServerStatus.RunAsync(context, parse, parse.GetValue(dir) ?? ServerFolder.DefaultDir, cancellationToken)));
        return status;
    }

    private static Command Restore(CliHost host)
    {
        var dir = Dir();
        var backup = new Option<string?>("--backup") { Description = "The backup to restore (bkp_...). Default: the newest one that can be restored here." };
        var from = new Option<string?>("--from") { Description = "Restore from this folder of bkp_... folders, such as a copy from another server, instead of the backup target." };
        var intoEmpty = new Option<bool>("--into-empty") { Description = "Restore into the configured database as it is, when it holds no tables (an external Postgres where you made an empty database)." };
        var abandon = new Option<bool>("--abandon") { Description = "Remove the marker of a restore that did not finish, without restoring, so Orvano can start again." };
        var yes = new Option<bool>("--yes") { Description = "Restore without asking for the typed word restore." };
        var restore = new Command("restore", "Replace this server's Orvano with a backup: a safety backup first, then the database and the files. Orvano stops until it is done.")
        {
            dir, backup, from, intoEmpty, abandon, yes,
        };
        restore.SetAction(Cli.Action(host, (context, parse, cancellationToken) => ServerBackups.RestoreAsync(context, parse, parse.GetValue(dir) ?? ServerFolder.DefaultDir,
            new RestoreFlags(parse.GetValue(backup), parse.GetValue(from), parse.GetValue(intoEmpty), parse.GetValue(abandon), parse.GetValue(yes)), cancellationToken)));
        return restore;
    }
}
