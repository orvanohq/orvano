using System.Globalization;
using Orvano.Contracts;

namespace Orvano.Modules.Projects.Members;

/// <summary>
/// The <c>admin</c> setup check (spec 0091, AC-14): the organization's admins and their emails. The caller is an admin,
/// so <c>no_admin</c> is reachable only through the database, but the check never lies.
/// </summary>
internal sealed class AdminSetupCheck(
    IOrganizationDirectory organizations,
    IMembershipDirectory memberships,
    IAccountDirectory accounts) : ISetupCheck
{
    private const string NoAdmin = "This instance has no admin. Run `account list` and `account reset-password` on the server.";

    public static IReadOnlyList<string> Ids { get; } = [SetupCheckIds.Admin];

    public async Task<IReadOnlyList<SetupCheckResult>> RunAsync(CancellationToken cancellationToken)
    {
        var organization = await organizations.GetAsync(cancellationToken).ConfigureAwait(false);
        if (organization is null)
        {
            return [SetupCheckResult.Attention(SetupCheckIds.Admin, "no_admin", NoAdmin)];
        }

        var (admins, total) = await memberships.ListAdminAccountsAsync(organization.Id, 3, cancellationToken).ConfigureAwait(false);
        var summaries = admins.Count == 0 ? new Dictionary<Wire.Ids.AccountId, AccountSummary>()
            : await accounts.GetManyAsync(admins, cancellationToken).ConfigureAwait(false);
        var first = admins.Select(id => summaries.TryGetValue(id, out var summary) ? summary.Email : null).FirstOrDefault(email => email is not null);
        if (total == 0 || first is null)
        {
            return [SetupCheckResult.Attention(SetupCheckIds.Admin, "no_admin", NoAdmin)];
        }

        return [SetupCheckResult.Passed(SetupCheckIds.Admin, "admins_present", Detail(first, total))];
    }

    public static string Detail(string email, int total) => total switch
    {
        1 => $"{email} is the instance admin.",
        2 => $"{email} and 1 other are admins.",
        _ => string.Create(CultureInfo.InvariantCulture, $"{email} and {total - 1} others are admins."),
    };
}
