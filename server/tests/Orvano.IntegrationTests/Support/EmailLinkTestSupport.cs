using System.Text.RegularExpressions;
using static Orvano.IntegrationTests.EmailTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Helpers for the emailed link tests of spec 0018: a project with a web platform and SMTP, and the link (or spec 0021's code) from Mailpit.</summary>
public static partial class EmailLinkTestSupport
{
    /// <summary>The app page every test link goes to; its origin is the project's web platform.</summary>
    public const string AppUrl = "https://app.example.com/auth/callback?from=email";

    /// <summary>A new address, so tests sharing one Mailpit never read each other's email.</summary>
    public static string NewEmail() => $"u{Guid.NewGuid():N}@users.example.com";

    /// <summary>A project with a server key, the web platform of <see cref="AppUrl"/> and, when given, SMTP set up.</summary>
    public static async Task<(string Project, string Key)> LinkProjectAsync(this HttpClient client, TestSession admin, MailpitContainer? mailpit, CancellationToken cancellationToken, string name = "Store")
    {
        var (project, key) = await client.ProjectWithKeyAsync(admin, cancellationToken, name);
        await client.CreatePlatformAsync(admin, project, "web", "https://app.example.com", cancellationToken);
        if (mailpit is not null)
        {
            await client.SaveSmtpAsync(admin, PlainSettings(mailpit), cancellationToken);
        }

        return (project, key);
    }

    /// <summary>Sends the queued emails, then answers the link in the newest of at least <paramref name="count"/> emails to <paramref name="to"/>.</summary>
    public static async Task<string> LinkToAsync(this OrvanoAppFactory host, MailpitContainer mailpit, string to, CancellationToken cancellationToken, int count = 1)
    {
        ArgumentNullException.ThrowIfNull(mailpit);
        await host.Jobs().RunJobsOnceAsync(cancellationToken);
        var message = await mailpit.Client.NewestToAsync(to, count, cancellationToken);
        var match = LinkPattern().Match(message.GetProperty("Text").GetString()!);
        Assert.True(match.Success, "The email holds no link to the app.");
        return match.Value;
    }

    /// <summary>Sends the queued emails, then answers the six digit code in the newest of at least <paramref name="count"/> emails to <paramref name="to"/> (spec 0021).</summary>
    public static async Task<string> CodeToAsync(this OrvanoAppFactory host, MailpitContainer mailpit, string to, CancellationToken cancellationToken, int count = 1)
    {
        ArgumentNullException.ThrowIfNull(mailpit);
        await host.Jobs().RunJobsOnceAsync(cancellationToken);
        var message = await mailpit.Client.NewestToAsync(to, count, cancellationToken);
        return CodeOf(message.GetProperty("Text").GetString()!);
    }

    /// <summary>The six digit code in an email's text: the built in template puts it on a line of its own.</summary>
    public static string CodeOf(string text)
    {
        var match = CodePattern().Match(text);
        Assert.True(match.Success, "The email holds no six digit code.");
        return match.Groups[1].Value;
    }

    /// <summary>The <c>orvano_token</c> of a link.</summary>
    public static string TokenOf(string link) => TokenPattern().Match(link).Groups[1].Value;

    [GeneratedRegex(@"https://app\.example\.com/\S*orvano_token=ore_[0-9a-z]{48}\S*")]
    private static partial Regex LinkPattern();

    [GeneratedRegex(@"^\s*([0-9]{6})\s*$", RegexOptions.Multiline)]
    private static partial Regex CodePattern();

    [GeneratedRegex(@"orvano_token=(ore_[0-9a-z]{48})")]
    private static partial Regex TokenPattern();
}
