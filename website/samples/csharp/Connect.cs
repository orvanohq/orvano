namespace Orvano.Sdk.Samples;

// Builds the server client from the environment. Keep the key on your server: it holds the project's secrets.
internal static class Connect
{
    public static OrvanoServer? FromEnvironment()
    {
        var url = Environment.GetEnvironmentVariable("ORVANO_URL");
        var project = Environment.GetEnvironmentVariable("ORVANO_PROJECT");
        var key = Environment.GetEnvironmentVariable("ORVANO_KEY");
        if (url is null || project is null || key is null)
        {
            Console.Error.WriteLine("Set ORVANO_URL, ORVANO_PROJECT and ORVANO_KEY.");
            return null;
        }

        return new OrvanoServer(new OrvanoServerOptions
        {
            Url = new Uri(url),
            Project = project,
            ApiKey = key,
        });
    }
}
