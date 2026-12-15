using System.Globalization;
using Npgsql;
using Orvano.Contracts;

namespace Orvano.Modules.Email.Smtp;

/// <summary>
/// The <c>smtp</c> setup check (spec 0091, AC-15): the instance's SMTP setting, then a sign in with no message through
/// <see cref="SmtpSender.ProbeAsync"/>. It never sends an email, and the detail holds the mail server's own error, never
/// the password.
/// </summary>
internal sealed class SmtpSetupCheck(NpgsqlDataSource database, SmtpSettingsReader reader, SmtpSender sender) : ISetupCheck
{
    public const string NotConfiguredDetail = "Auth emails (magic links, passcodes, password resets) and invitations need SMTP.";

    public static IReadOnlyList<string> Ids { get; } = [SetupCheckIds.Smtp];

    public async Task<IReadOnlyList<SetupCheckResult>> RunAsync(CancellationToken cancellationToken)
    {
        var settings = await SmtpSettingsStore.ReadAsync(database, cancellationToken).ConfigureAwait(false);
        if (settings is null)
        {
            return [SetupCheckResult.Attention(SetupCheckIds.Smtp, "not_configured", NotConfiguredDetail)];
        }

        var endpoint = await reader.OpenAsync(settings, cancellationToken).ConfigureAwait(false);
        if (endpoint is null)
        {
            return [SetupCheckResult.Attention(SetupCheckIds.Smtp, "auth_failed",
                "The saved SMTP password can no longer be read. Save the SMTP settings again.")];
        }

        var failure = await sender.ProbeAsync(endpoint, cancellationToken).ConfigureAwait(false);
        return [Judge(settings, failure)];
    }

    public static SetupCheckResult Judge(SmtpSettings settings, SmtpFailure? failure)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (failure is null)
        {
            // A sign in happens only with a saved username (SmtpSender authenticates only then), so the detail says no more.
            var done = settings.Username is null ? "connected to" : "signed in to";
            return SetupCheckResult.Passed(SetupCheckIds.Smtp, "signed_in",
                string.Create(CultureInfo.InvariantCulture, $"Orvano {done} {settings.Host}:{settings.Port} ({Security(settings.Security)})."));
        }

        var reason = failure switch
        {
            { Tls: true } => "tls_failed",
            { Step: SmtpStep.Connect } => "connect_failed",
            _ => "auth_failed",
        };
        return SetupCheckResult.Attention(SetupCheckIds.Smtp, reason, failure.Text);
    }

    private static string Security(SmtpSecurity security) => security switch
    {
        SmtpSecurity.StartTls => "STARTTLS",
        SmtpSecurity.Tls => "TLS",
        _ => "no encryption",
    };
}
