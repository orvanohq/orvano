namespace Orvano.Sdk.Samples;

// Every failure is an OrvanoException: an API problem carries its stable code, so compare it with OrvanoErrorCodes.
internal static class Errors
{
    public static async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        using var orvano = Connect.FromEnvironment();
        if (orvano is null)
        {
            return 1;
        }

        try
        {
            await orvano.User.GetAsync("usr_01hqz3v9k8m4n6p2r5s7t9w1x3", cancellationToken);
            return 0;
        }
        catch (OrvanoApiException error) when (error.Code == OrvanoErrorCodes.UserNotFound)
        {
            Console.Error.WriteLine($"no such user (request {error.RequestId})");
            return 1;
        }
        catch (OrvanoApiException error)
        {
            Console.Error.WriteLine($"{error.Status} {error.Code}: {error.Hint ?? error.Message}");
            return 1;
        }
        catch (OrvanoNetworkException error)
        {
            Console.Error.WriteLine($"could not reach Orvano: {error.Message}");
            return 1;
        }
    }
}
