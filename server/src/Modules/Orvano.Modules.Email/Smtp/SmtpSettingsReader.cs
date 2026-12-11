using Orvano.Infrastructure.Secrets;

namespace Orvano.Modules.Email.Smtp;

/// <summary>Opens the saved SMTP password for one send. Scoped, like <see cref="ISecretProtector"/>.</summary>
internal sealed class SmtpSettingsReader(ISecretProtector secrets)
{
    /// <summary>The instance's settings with the password opened, or <see langword="null"/> when it can no longer be read.</summary>
    public Task<SmtpEndpoint?> OpenAsync(SmtpSettings settings, CancellationToken cancellationToken) =>
        OpenAsync(new EffectiveSettings(settings, null), cancellationToken);

    /// <summary>
    /// The endpoint with the password opened under the scope of whoever owns the settings (spec 0054: a project's own
    /// settings under the project's key, and their host checked before connecting), or <see langword="null"/> when the
    /// saved password can no longer be read.
    /// </summary>
    public async Task<SmtpEndpoint?> OpenAsync(EffectiveSettings effective, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(effective);
        var settings = effective.Settings;
        SecretValue? password = null;
        if (settings.ProtectedPassword is { } sealedPassword)
        {
            var (scope, purpose) = effective.Project is { } project
                ? (SecretScope.ForProject(project), ProjectSmtpSettingsStore.PasswordPurpose)
                : (SecretScope.Instance, SmtpSettings.PasswordPurpose);
            try
            {
                password = await secrets.UnprotectAsync(scope, purpose, sealedPassword, SmtpSettings.PasswordContext, cancellationToken).ConfigureAwait(false);
            }
            catch (SecretProtectionException)
            {
                return null;
            }
        }

        return new SmtpEndpoint(settings.Host, settings.Port, settings.Security, settings.Username, password, effective.Project is not null);
    }
}

/// <summary>Whether an address is one a project's SMTP host must not resolve to (spec 0054, AC-21).</summary>
internal static class PrivateAddresses
{
    public static bool IsPrivate(System.Net.IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return b[0] == 0 // this network
                || b[0] == 10
                || b[0] == 127
                || (b[0] == 100 && b[1] is >= 64 and <= 127) // shared (CGNAT)
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 172 && b[1] is >= 16 and <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 192 && b[1] == 0 && b[2] == 0)
                || b[0] >= 224; // multicast, reserved and broadcast
        }

        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            var b = address.GetAddressBytes();
            return address.Equals(System.Net.IPAddress.IPv6Any)
                || address.Equals(System.Net.IPAddress.IPv6Loopback)
                || address.IsIPv6LinkLocal
                || address.IsIPv6SiteLocal
                || address.IsIPv6Multicast
                || (b[0] & 0xfe) == 0xfc; // unique local fc00::/7
        }

        return true;
    }
}
