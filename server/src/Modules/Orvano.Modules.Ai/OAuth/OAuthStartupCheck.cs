using System.Net;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Api;

namespace Orvano.Modules.Ai.OAuth;

/// <summary>
/// Refuses <c>Ai:OAuth:AllowLocalClientMetadata</c> unless <c>Api:PublicUrl</c> is a loopback origin (spec 0063,
/// AC-4), at startup with the other settings.
/// </summary>
internal sealed class OAuthPublicUrlValidator(IOptions<PublicUrlOptions> publicUrl) : IValidateOptions<AiOptions>
{
    public ValidateOptionsResult Validate(string? name, AiOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!options.OAuth.AllowLocalClientMetadata)
        {
            return ValidateOptionsResult.Success;
        }

        return PublicUrl.TryNormalize(publicUrl.Value.PublicUrl, out var origin, out _) && IsLoopback(origin)
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail("The setting Ai:OAuth:AllowLocalClientMetadata may be true only when Api:PublicUrl is a loopback origin (localhost, 127.0.0.1 or [::1]).");
    }

    internal static bool IsLoopback(string origin)
    {
        var host = new Uri(origin).IdnHost.ToLowerInvariant();
        return host == "localhost" || host.EndsWith(".localhost", StringComparison.Ordinal) || (IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address));
    }
}

/// <summary>Logs a warning at startup while <c>Ai:OAuth:AllowLocalClientMetadata</c> is on (spec 0063, AC-4).</summary>
internal sealed partial class OAuthStartupCheck(IOptions<AiOptions> options, ILogger<OAuthStartupCheck> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (options.Value.OAuth.AllowLocalClientMetadata)
        {
            LogLocalMetadata(logger);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(Level = LogLevel.Warning, Message = "Ai:OAuth:AllowLocalClientMetadata is on: http client IDs are accepted and client metadata fetches may reach loopback and private addresses. Use it only for development.")]
    private static partial void LogLocalMetadata(ILogger logger);
}
