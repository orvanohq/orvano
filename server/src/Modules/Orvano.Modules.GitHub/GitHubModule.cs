using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Orvano.Contracts;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Outbound;
using Orvano.Infrastructure.Pipeline;
using Orvano.Infrastructure.Setup;
using Orvano.Modules.GitHub.App;
using Orvano.Modules.GitHub.Cleanup;
using Orvano.Modules.GitHub.Client;
using Orvano.Modules.GitHub.Installations;
using Orvano.Modules.GitHub.Persistence;
using Orvano.Modules.GitHub.Reachability;
using Orvano.Modules.GitHub.Source;
using Orvano.Modules.GitHub.Webhooks;
using Orvano.Wire.Api;
using Orvano.Wire.Events;

namespace Orvano.Modules.GitHub;

/// <summary>The GitHub module's two public entry points (spec 0066).</summary>
public static class GitHubModule
{
    /// <summary>
    /// Registers the module: the <c>GitHub</c> settings (checked at startup), its DbContext on the <c>github</c> schema,
    /// the one GitHub client on the outbound guard, <see cref="IGitHubSource"/>, the public URL check, the webhook and
    /// callback limiters, the daily <c>github.trim</c>, the <c>github_app.*</c> events, the <c>github.*</c> errors and the
    /// <c>Orvano.GitHub</c> meter.
    /// </summary>
    public static IServiceCollection AddGitHubModule(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddOptions<GitHubOptions>().BindConfiguration(GitHubOptions.Section).ValidateOnStart();
        services.AddSingleton<IValidateOptions<GitHubOptions>, GitHubOptionsValidator>();
        services.AddOrvanoDbContext<GitHubDbContext>(GitHubDbContext.Schema);
        services.AddMetrics();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IOutboundDns, SystemOutboundDns>();
        services.AddSingleton<GitHubMetrics>();
        services.AddSingleton<GitHubClient>();
        services.AddScoped<GitHubApp>();
        services.AddScoped<IGitHubSource, GitHubSource>();
        services.AddScoped<IGitHubPullRequests, GitHubPullRequests>();
        services.AddSingleton<PublicUrlCheck>();
        services.AddSetupCheck<GitHubSetupCheck>();
        services.AddSingleton<GitHubLimiters>();
        services.AddJob<NoPayload, GitHubTrimJob>(GitHubJobs.Trim);
        services.AddSchedule(GitHubJobs.Trim.Kind, GitHubJobs.TrimCron, GitHubJobs.Trim, NoPayload.Value);
        services.AddErrors([.. GitHubErrors.All]);
        services.AddEvents(GitHubAppChanged.Created, GitHubAppChanged.Deleted);
        return services;
    }

    /// <summary>
    /// Maps <c>/v1/github/app</c> and <c>/v1/github/installations</c> (management, instance level), and on the root, outside
    /// <c>/v1</c>, the manifest callback <c>GET /github/app/callback</c> and the webhook <c>POST /github/webhook</c>.
    /// </summary>
    public static RouteGroupBuilder MapGitHubEndpoints(this RouteGroupBuilder v1, IEndpointRouteBuilder root)
    {
        ArgumentNullException.ThrowIfNull(v1);
        ArgumentNullException.ThrowIfNull(root);
        var github = v1.MapGroup("/github").WithSurface(ApiSurface.Management);
        AppEndpoints.Map(github.MapGroup("/app"));
        InstallationEndpoints.Map(github.MapGroup("/installations"));
        CallbackEndpoint.Map(root);
        WebhookEndpoint.Map(root);
        return v1;
    }
}
