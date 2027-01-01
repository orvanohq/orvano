using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace Orvano.Infrastructure.Outbound;

/// <summary>
/// How every client that connects to an address a tenant, a caller or a DNS record chose checks the server's certificate
/// (SR-34, spec 0097): against the system's trusted roots as always, and with only the certificates the server sent, so
/// the check opens no connection of its own beside the one the guard allowed.
/// </summary>
public static class OutboundTls
{
    /// <summary>
    /// A new policy for <see cref="SslClientAuthenticationOptions.CertificateChainPolicy"/>. A chain the server sent
    /// incomplete is not trusted. Revocation stays unchecked, as it is for a client with no policy; it is set here because
    /// a new policy's own default is to ask for it online.
    /// </summary>
    public static X509ChainPolicy ChainPolicy() => new()
    {
        DisableCertificateDownloads = true,
        RevocationMode = X509RevocationMode.NoCheck,
    };
}
