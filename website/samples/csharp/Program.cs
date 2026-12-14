// Runs one sample by name: dotnet run -- server-key | typed-queries | errors
// Each reads ORVANO_URL, ORVANO_PROJECT and ORVANO_KEY.
using Orvano.Sdk.Samples;

return args.FirstOrDefault() switch
{
    "server-key" => await ServerKey.RunAsync(),
    "typed-queries" => await TypedQueries.RunAsync(),
    "errors" => await Errors.RunAsync(),
    _ => Usage(),
};

static int Usage()
{
    Console.Error.WriteLine("Usage: dotnet run -- server-key | typed-queries | errors");
    return 2;
}
