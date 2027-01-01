using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Options;
using MimeKit;
using Orvano.Infrastructure.Outbound;
using Orvano.Infrastructure.Secrets;

namespace Orvano.Modules.Email.Smtp;

/// <summary>
/// Where and how to send: the saved settings with the password opened, for one send. <paramref name="CheckHost"/> is set
/// for a project's own settings (spec 0054, AC-21): the host must not resolve to a private address.
/// </summary>
internal sealed record SmtpEndpoint(string Host, int Port, SmtpSecurity Security, string? Username, SecretValue? Password, bool CheckHost = false);

/// <summary>A project's SMTP host resolved to an address it may not reach (spec 0054, AC-21).</summary>
internal sealed class PrivateHostException() : Exception("The SMTP host resolves to a private address, or to this server itself.");

/// <summary>The step of the SMTP conversation a failure happened in.</summary>
internal enum SmtpStep
{
    Connect,
    Authenticate,
    Send,
}

/// <summary>
/// Why a send failed (spec 0017, "Failure classification"): the text an admin or developer reads, whether resending
/// can help, and for a refused reply its status code.
/// </summary>
internal sealed record SmtpFailure(string Text, bool Permanent, SmtpStep Step, int? StatusCode, bool Tls = false)
{
    public const int MaxLength = 1000;

    /// <summary>Removes control characters and cuts the text to 1,000 characters.</summary>
    public static string Clean(string text)
    {
        var builder = new StringBuilder(Math.Min(text.Length, MaxLength));
        var space = false;
        foreach (var c in text)
        {
            if (char.IsControl(c) || char.IsWhiteSpace(c))
            {
                space = builder.Length > 0;
                continue;
            }

            if (space)
            {
                builder.Append(' ');
                space = false;
            }

            builder.Append(c);
            if (builder.Length >= MaxLength)
            {
                break;
            }
        }

        return Cut(builder.ToString(), MaxLength);
    }

    /// <summary>At most <paramref name="max"/> characters, never ending in half a surrogate pair (Npgsql refuses such text).</summary>
    public static string Cut(string text, int max)
    {
        if (text.Length > max)
        {
            text = text[..max];
        }

        return text.Length > 0 && char.IsHighSurrogate(text[^1]) ? text[..^1] : text;
    }
}

/// <summary>
/// An extra certificate check for the SMTP connection. Empty in the product, where the system's trust store decides
/// alone (spec 0017, "TLS"); the tests set it to trust their Mailpit's self signed certificate.
/// </summary>
internal sealed class SmtpCertificateTrust
{
    public RemoteCertificateValidationCallback? Callback { get; init; }
}

/// <summary>
/// One SMTP conversation per email through MailKit: connect, authenticate when a username is saved, send, quit (spec
/// 0017, "The SMTP conversation"). The whole send runs under <c>Email:Smtp:Timeout</c>. Every failure comes back as an
/// <see cref="SmtpFailure"/>; a cancellation by the caller's own token is thrown.
/// </summary>
internal sealed class SmtpSender(IOptions<EmailOptions> options, SmtpCertificateTrust trust, IOutboundDns dns, OwnAddresses own)
{
    // A project's SMTP server takes the same rule as every other address a tenant chose (spec 0101, AC-11).
    private readonly GuardedConnector _guard = new(OutboundAddressRule.Strict, dns, own);

    /// <summary>The longest a probe's conversation may take, whatever <c>Email:Smtp:Timeout</c> says (spec 0091, AC-15).</summary>
    public static readonly TimeSpan MaxProbeTimeout = TimeSpan.FromSeconds(10);

    public Task<SmtpFailure?> SendAsync(SmtpEndpoint endpoint, MimeMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        return ConverseAsync(endpoint, (client, token) => client.SendAsync(message, token), options.Value.Smtp.Timeout, cancellationToken);
    }

    /// <summary>
    /// The setup check's probe (spec 0091, AC-15): the same connect, security, certificate trust and sign in as a send, then
    /// <c>QUIT</c>, sending no message, under the smaller of <c>Email:Smtp:Timeout</c> and 10 seconds.
    /// </summary>
    public Task<SmtpFailure?> ProbeAsync(SmtpEndpoint endpoint, CancellationToken cancellationToken)
    {
        var timeout = options.Value.Smtp.Timeout < MaxProbeTimeout ? options.Value.Smtp.Timeout : MaxProbeTimeout;
        return ConverseAsync(endpoint, null, timeout, cancellationToken);
    }

    private async Task<SmtpFailure?> ConverseAsync(
        SmtpEndpoint endpoint,
        Func<SmtpClient, CancellationToken, Task>? send,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timer.CancelAfter(timeout);
        using var client = new Client
        {
            CheckCertificateRevocation = false,
            Timeout = (int)timeout.TotalMilliseconds,
        };
        if (trust.Callback is { } callback)
        {
            client.ServerCertificateValidationCallback = callback;
        }

        var where = $"{endpoint.Host}:{endpoint.Port}";
        var step = SmtpStep.Connect;
        try
        {
            if (endpoint.CheckHost && !options.Value.Smtp.AllowPrivateHosts)
            {
                // Connect to the address that was checked, so a DNS answer that changes in between cannot reach an inner one.
                var socket = await ConnectCheckedAsync(endpoint.Host, endpoint.Port, timer.Token).ConfigureAwait(false);
                await client.ConnectAsync(socket, endpoint.Host, endpoint.Port, SocketOptions(endpoint.Security), timer.Token).ConfigureAwait(false);
            }
            else
            {
                await client.ConnectAsync(endpoint.Host, endpoint.Port, SocketOptions(endpoint.Security), timer.Token).ConfigureAwait(false);
            }
            if (endpoint.Username is { } username)
            {
                step = SmtpStep.Authenticate;
                await client.AuthenticateAsync(username, endpoint.Password?.Reveal() ?? "", timer.Token).ConfigureAwait(false);
            }

            if (send is not null)
            {
                step = SmtpStep.Send;
                await send(client, timer.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is OperationCanceledException or TimeoutException)
        {
            return Temporary(step, $"Timed out at {where} while {Words(step)}.");
        }
        catch (Exception exception)
        {
            return Classify(exception, step, where);
        }

        // The server accepted the message (or the sign in, for a probe); a failed goodbye changes nothing.
        try
        {
            await client.DisconnectAsync(true, timer.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Ignored on purpose.
        }

        return null;
    }

    /// <summary>
    /// Resolves <paramref name="host"/>, refuses it when any address is one the outbound guard denies, and opens a TCP socket to the first
    /// address that answers. The socket is handed to MailKit, which then owns it.
    /// </summary>
    private async Task<Socket> ConnectCheckedAsync(string host, int port, CancellationToken cancellationToken)
    {
        IReadOnlyList<System.Net.IPAddress> addresses;
        try
        {
            addresses = await _guard.ResolveAsync(host, cancellationToken).ConfigureAwait(false);
        }
        catch (OutboundRefusedException refused) when (refused.Refusal == OutboundRefusal.DnsFailed)
        {
            // What a failed lookup always was here: temporary, and sent again.
            throw refused.InnerException as SocketException ?? new SocketException((int)SocketError.TryAgain);
        }
        catch (OutboundRefusedException)
        {
            throw new PrivateHostException();
        }

        SocketException? last = null;
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(new System.Net.IPEndPoint(address, port), cancellationToken).ConfigureAwait(false);
                return socket;
            }
            catch (SocketException exception)
            {
                socket.Dispose();
                last = exception;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        throw last!;
    }

    /// <summary>Sorts a failure into permanent (resending changes nothing) or temporary (an admin can fix it, or it passes).</summary>
    public static SmtpFailure Classify(Exception exception, SmtpStep step, string where)
    {
        ArgumentNullException.ThrowIfNull(exception);
        switch (exception)
        {
            case SmtpCommandException command:
                var status = (int)command.StatusCode;
                var permanent = status is >= 500 and < 600 && command.ErrorCode is SmtpErrorCode.RecipientNotAccepted or SmtpErrorCode.MessageNotAccepted;
                return new SmtpFailure(SmtpFailure.Clean($"{status} {command.Message}"), permanent, step, status);

            case AuthenticationException: // ServiceNotAuthenticatedException and SaslException are both one
                return Temporary(step, $"The SMTP server at {where} refused the username or password: {exception.Message}");

            case SslHandshakeException:
                return Temporary(step, $"The TLS handshake with {where} failed: the certificate was not trusted, or the server does not speak TLS on this port. {exception.Message}") with { Tls = true };

            case NotSupportedException when step == SmtpStep.Connect:
                return Temporary(step, $"The SMTP server at {where} does not offer STARTTLS. Choose tls or none, or another port.") with { Tls = true };

            case NotSupportedException when step == SmtpStep.Authenticate:
                return Temporary(step, $"The SMTP server at {where} does not offer authentication. Remove the username and password.");

            case SmtpProtocolException:
                return Temporary(step, $"The SMTP server at {where} broke the protocol while {Words(step)}: {exception.Message}");

            case PrivateHostException:
                return Temporary(step, $"{exception.Message} A project's SMTP server must be reachable on the public internet.");

            case SocketException socket:
                return Temporary(step, $"Could not connect to {where}: {socket.Message}");

            case IOException:
                return Temporary(step, $"The connection to {where} failed while {Words(step)}: {exception.Message}");

            default:
                return Temporary(step, $"Sending through {where} failed while {Words(step)}: {exception.Message}");
        }
    }

    /// <summary>MailKit's client, checking the server's certificate with <see cref="OutboundTls"/>, after <c>STARTTLS</c> too.</summary>
    private sealed class Client : SmtpClient
    {
        protected override SslClientAuthenticationOptions GetSslClientAuthenticationOptions(string host, RemoteCertificateValidationCallback remoteCertificateValidationCallback)
        {
            var tls = base.GetSslClientAuthenticationOptions(host, remoteCertificateValidationCallback);
            tls.CertificateChainPolicy = OutboundTls.ChainPolicy();
            return tls;
        }
    }

    private static SmtpFailure Temporary(SmtpStep step, string text) => new(SmtpFailure.Clean(text), false, step, null);

    private static string Words(SmtpStep step) => step switch
    {
        SmtpStep.Connect => "connecting",
        SmtpStep.Authenticate => "signing in",
        _ => "sending the email",
    };

    private static SecureSocketOptions SocketOptions(SmtpSecurity security) => security switch
    {
        SmtpSecurity.None => SecureSocketOptions.None,
        SmtpSecurity.StartTls => SecureSocketOptions.StartTls,
        SmtpSecurity.Tls => SecureSocketOptions.SslOnConnect,
        _ => throw new ArgumentOutOfRangeException(nameof(security)),
    };
}
