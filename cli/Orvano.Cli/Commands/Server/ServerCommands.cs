using System.CommandLine;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Server;

/// <summary><c>orvano server</c> (spec 0089): set up Orvano on a Linux server. <c>init</c> is its one command for now.</summary>
internal static class ServerCommands
{
    public static Command Create(CliHost host)
    {
        var server = new Command("server", "Set up and run Orvano on your own Linux server.");

        var dir = new Option<string>("--dir") { Description = $"The folder for the Compose file, the Caddyfile and .env. Default: {ServerFolder.DefaultDir}.", DefaultValueFactory = _ => ServerFolder.DefaultDir };
        var domain = new Option<string?>("--domain") { Description = "The domain Orvano answers on, such as orvano.example.com, or localhost." };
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
            dir, domain, adminEmail, adminName, organization, adminPasswordFile, noSmtp, smtpHost, smtpPort, smtpSecurity, smtpUsername, smtpPasswordFile, smtpFrom,
            smtpFromName, imageTag,
        };
        init.SetAction(Cli.Action(host, (context, parse, cancellationToken) => ServerInit.RunAsync(context, parse, new ServerFlags
        {
            Domain = parse.GetValue(domain),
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
        return server;
    }
}
