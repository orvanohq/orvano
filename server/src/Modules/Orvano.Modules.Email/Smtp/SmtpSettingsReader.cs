using Orvano.Infrastructure.Secrets;

namespace Orvano.Modules.Email.Smtp;

/// <summary>Opens the saved SMTP password for one send. Scoped, like <see cref="ISecretProtector"/>.</summary>
internal sealed class SmtpSettingsReader(ISecretProtector secrets)
{
    /// <summary>The endpoint with the password opened, or <see langword="null"/> when the saved password can no longer be read.</summary>
    public async Task<SmtpEndpoint?> OpenAsync(SmtpSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        SecretValue? password = null;
        if (settings.ProtectedPassword is { } sealedPassword)
        {
            try
            {
                password = await secrets.UnprotectAsync(SecretScope.Instance, SmtpSettings.PasswordPurpose, sealedPassword, SmtpSettings.PasswordContext, cancellationToken).ConfigureAwait(false);
            }
            catch (SecretProtectionException)
            {
                return null;
            }
        }

        return new SmtpEndpoint(settings.Host, settings.Port, settings.Security, settings.Username, password);
    }
}
