using System.Data.Common;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Email.Smtp;
using Orvano.Modules.Email.Templates;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Email.AuthEmails;

/// <summary>
/// <see cref="IAuthEmails"/> (spec 0017, AC-12): checks the request, seals the link or code under the project's data
/// key, and enqueues one <c>email.send_auth</c> job in the caller's transaction. No <c>email</c> table is touched.
/// </summary>
internal sealed partial class AuthEmails(IJobQueue queue, ISecretProtector secrets, NpgsqlDataSource database, TimeProvider time) : IAuthEmails
{
    public const int MaxLinkLength = 2048;

    public static readonly TimeSpan MaxLifetime = TimeSpan.FromDays(7);

    [GeneratedRegex("^[A-Z0-9]{4,12}\\z", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex CodePattern();

    public async Task<EmailId> QueueAsync(DbConnection connection, DbTransaction transaction, AuthEmailRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var npgsqlConnection = connection as NpgsqlConnection ?? throw new ArgumentException("The connection must be an NpgsqlConnection.", nameof(connection));
        var npgsqlTransaction = transaction as NpgsqlTransaction ?? throw new ArgumentException("The transaction must be an NpgsqlTransaction.", nameof(transaction));
        var requestedAt = time.GetUtcNow();
        var to = Check(request, requestedAt);

        var id = EmailId.New();
        var variables = JsonSerializer.Serialize(new SealedVariables(request.Link, request.Code), EmailJsonContext.Default.SealedVariables);
        var sealedValue = await secrets.ProtectAsync(SecretScope.ForProject(request.ProjectId), EmailJobs.VariablesPurpose, new SecretValue(variables), id.ToString(), cancellationToken).ConfigureAwait(false);
        var payload = new SendAuthEmailPayload(id, request.ProjectId, request.Kind.ToName(), to, request.UserId, requestedAt, request.ExpiresAt, Convert.ToBase64String(sealedValue));
        await queue.EnqueueAsync(npgsqlConnection, npgsqlTransaction, EmailJobs.SendAuth, payload, new EnqueueOptions { ProjectId = request.ProjectId }, cancellationToken).ConfigureAwait(false);
        return id;
    }

    public async Task<bool> IsConfiguredAsync(ProjectId project, CancellationToken cancellationToken) =>
        await EffectiveSmtp.ReadAsync(database, project, cancellationToken).ConfigureAwait(false) is not null;

    /// <summary>The rules of AC-12; answers the recipient as checked.</summary>
    internal static string Check(AuthEmailRequest request, DateTimeOffset now)
    {
        if (!EmailAddressRule.TryCheck(request.To, out var to, out var reason))
        {
            throw new ArgumentException($"The recipient is not a valid email address: {reason}", nameof(request));
        }

        if (!Enum.IsDefined(request.Kind))
        {
            throw new ArgumentException("The kind is not one of the four auth emails.", nameof(request));
        }

        if (request.Kind == AuthEmailKind.Passcode)
        {
            if (request.Link is not null)
            {
                throw new ArgumentException("A passcode email takes a code, not a link.", nameof(request));
            }

            if (request.Code is null || !CodePattern().IsMatch(request.Code))
            {
                throw new ArgumentException("A passcode email needs a code of 4 to 12 of A to Z and 0 to 9.", nameof(request));
            }
        }
        else
        {
            if (request.Code is not null)
            {
                throw new ArgumentException("This email takes a link, not a code.", nameof(request));
            }

            if (request.Link is null || request.Link.Length > MaxLinkLength
                || !Uri.TryCreate(request.Link, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                throw new ArgumentException($"This email needs an absolute http or https link of at most {MaxLinkLength} characters.", nameof(request));
            }
        }

        if (request.ExpiresAt <= now || request.ExpiresAt > now + MaxLifetime)
        {
            throw new ArgumentException("The expiry must be in the next 7 days.", nameof(request));
        }

        return to;
    }
}
