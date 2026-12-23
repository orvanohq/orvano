using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Orvano.Executor.Guard;

/// <summary>
/// The <c>docker-guard</c> process (spec 0101, AC-12): the executor image started with the argument <c>docker-guard</c>. It
/// stands between the executor and the socket proxy, on a network each, and is the only one the proxy answers.
/// </summary>
internal static class GuardHost
{
    /// <summary>The first command line argument that starts the guard in place of the executor.</summary>
    public const string Argument = "docker-guard";

    public static bool IsRequested(string[] args) => args.Length > 0 && string.Equals(args[0], Argument, StringComparison.Ordinal);

    public static async Task<int> RunAsync(string[] args)
    {
        // docker-guard healthcheck: the container's own check, on the guard's port.
        if (HealthProbe.IsRequested(args))
        {
            return await HealthProbe.RunAsync(GuardSettings.Port);
        }

        var builder = WebApplication.CreateBuilder(args);
        builder.AddServiceDefaults();
        var settings = builder.Configuration.GetSection(GuardSettings.Section).Get<GuardSettings>() ?? new GuardSettings();
        var problems = settings.Problems();
        if (problems.Count > 0)
        {
            foreach (var problem in problems)
            {
                await Console.Error.WriteLineAsync(problem);
            }

            return 1;
        }

        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.ListenAnyIP(GuardSettings.Port);
            kestrel.AddServerHeader = false;

            // A log is followed and an archive is sent at the pace of whoever reads it.
            kestrel.Limits.MinRequestBodyDataRate = null;
            kestrel.Limits.MinResponseDataRate = null;
        });
        builder.Services.AddSingleton(settings);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<ExecutorCaller>();
        builder.Services.AddSingleton(services => new GuardProxy(
            new HttpClient(new SocketsHttpHandler
            {
                UseProxy = false,
                AllowAutoRedirect = false,
                UseCookies = false,
                ConnectTimeout = TimeSpan.FromSeconds(5),
            })
            {
                BaseAddress = new Uri(settings.Upstream),
                Timeout = Timeout.InfiniteTimeSpan,
            },
            services.GetRequiredService<ExecutorCaller>(), settings, services.GetRequiredService<ILogger<GuardProxy>>()));

        var app = builder.Build();
        app.MapLiveness();
        app.MapFallback(context => context.RequestServices.GetRequiredService<GuardProxy>().HandleAsync(context));
        await app.RunAsync();
        return 0;
    }
}

/// <summary>Docker's own error shape.</summary>
internal sealed record GuardError([property: JsonPropertyName("message")] string Message);

[JsonSerializable(typeof(GuardError))]
[JsonSerializable(typeof(JsonObject))]
internal sealed partial class GuardJson : JsonSerializerContext;

internal static partial class GuardLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "docker-guard refused a {Method} request: {Field}")]
    public static partial void GuardRefused(this ILogger logger, string method, string field);

    [LoggerMessage(Level = LogLevel.Warning, Message = "docker-guard cannot reach the socket proxy: {Reason}")]
    public static partial void GuardUpstreamFailed(this ILogger logger, string reason);
}
