namespace Orvano.Sdk.Samples;

// Creates a user with a server key, first as a dry run, then for real with an idempotency key, lists users page by
// page, and starts a session for the new user. Run it on your own server, never in an app.
internal static class ServerKey
{
    public static async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        using var orvano = Connect.FromEnvironment();
        if (orvano is null)
        {
            return 1;
        }

        var email = $"sample-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}@example.com";

        // A dry run checks the request and answers what would happen, but changes nothing.
        var dry = await orvano.User.DryRun.CreateAsync(new CreateUserRequest { Email = email }, cancellationToken);
        Console.WriteLine($"would create {dry.Result?.Email}");

        // The same idempotency key on a retry answers the first result, so a repeated create makes one user.
        var user = await orvano.User.CreateAsync(new CreateUserRequest { Email = email }, $"create-{email}", cancellationToken);

        // ListAllAsync walks every page for you.
        await foreach (var found in orvano.User.ListAllAsync(search: "sample-", cancellationToken: cancellationToken))
        {
            Console.WriteLine($"{found.Id} {found.Email}");
        }

        // A session for the user. The server client keeps its key: it never adopts these tokens.
        var tokens = await orvano.User.CreateSessionAsync(user.Id, cancellationToken: cancellationToken);
        Console.WriteLine($"session {tokens.Session.Id} for {user.Id}");
        return 0;
    }
}
