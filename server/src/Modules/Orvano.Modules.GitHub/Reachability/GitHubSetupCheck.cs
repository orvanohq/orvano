using Npgsql;
using Orvano.Contracts;
using Orvano.Modules.GitHub.App;

namespace Orvano.Modules.GitHub.Reachability;

/// <summary>
/// The <c>github</c> setup check (spec 0091, AC-16), never required: no App is <c>optional</c>; with one,
/// <see cref="PublicUrlCheck"/> says whether GitHub can reach the webhook.
/// </summary>
internal sealed class GitHubSetupCheck(NpgsqlDataSource database, PublicUrlCheck check) : ISetupCheck
{
    public const string NotConnectedDetail = "Create a GitHub App for this instance to deploy functions and sites on push.";

    public static IReadOnlyList<string> Ids { get; } = [SetupCheckIds.GitHub];

    public async Task<IReadOnlyList<SetupCheckResult>> RunAsync(CancellationToken cancellationToken)
    {
        var app = await AppStore.ReadAsync(database, cancellationToken).ConfigureAwait(false);
        if (app is null)
        {
            return [SetupCheckResult.Optional(SetupCheckIds.GitHub, "not_connected", NotConnectedDetail)];
        }

        var verdict = await check.CheckAsync(cancellationToken).ConfigureAwait(false);
        return [Judge(app.Slug, verdict)];
    }

    public static SetupCheckResult Judge(string slug, PublicUrlVerdict verdict)
    {
        ArgumentNullException.ThrowIfNull(verdict);
        const string Id = SetupCheckIds.GitHub;
        return verdict.Result switch
        {
            PublicUrlVerdict.Unreachable => Attention("webhooks_unreachable", $"The GitHub App {slug} is connected, but {verdict.Reason}"),
            PublicUrlVerdict.Unlikely => Attention("webhooks_unlikely", $"The GitHub App {slug} is connected, but {verdict.Reason}"),
            PublicUrlVerdict.Likely => Passed($"The GitHub App {slug} is connected."),
            _ => Passed($"The GitHub App {slug} is connected. {verdict.Reason}"),
        };

        // Never required: GitHub is optional on every instance.
        static SetupCheckResult Attention(string reason, string detail) => new(Id, false, SetupCheckStatus.Attention, reason, detail, []);

        static SetupCheckResult Passed(string detail) => new(Id, false, SetupCheckStatus.Passed, "connected", detail, []);
    }
}
