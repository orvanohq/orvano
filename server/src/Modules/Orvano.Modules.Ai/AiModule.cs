using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Ai.AgentTokens;
using Orvano.Modules.Ai.AgentTokens.Ending;
using Orvano.Modules.Ai.AgentTokens.Identify;
using Orvano.Modules.Ai.Approvals;
using Orvano.Modules.Ai.Approvals.Lifecycle;
using Orvano.Modules.Ai.Mcp;
using Orvano.Modules.Ai.OAuth;
using Orvano.Modules.Ai.Overview;
using Orvano.Modules.Ai.Persistence;
using Orvano.Wire.Api;
using Orvano.Wire.Events;

namespace Orvano.Modules.Ai;

/// <summary>The Ai module's two public entry points (spec 0033).</summary>
public static class AiModule
{
    /// <summary>
    /// Registers the module: the <c>Ai</c> settings (checked at startup), its DbContext on the <c>ai</c> schema with the
    /// two lookup functions, the agent token stage at order 160 in <c>Identify</c> (after the key stage, before the
    /// project stage), the token events and errors, the <c>ai_issuers</c> and <c>ai_projects</c> consumers with their
    /// jobs, the daily trim and the <c>Orvano.Ai</c> meter. Call it after <c>AddProjectsModule</c> and
    /// <c>AddAuthModule</c>, whose directories it reads.
    /// </summary>
    public static IServiceCollection AddAiModule(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddOptions<AiOptions>().BindConfiguration(AiOptions.Section).ValidateOnStart();
        services.AddSingleton<IValidateOptions<AiOptions>, AiOptionsValidator>();
        services.AddOrvanoDbContext<AiDbContext>(AiDbContext.Schema, functions: [AiDbContext.FindAgentToken, AiDbContext.FindIssuerTokens, AiDbContext.FindOAuthCode, AiDbContext.FindIssuerCodes]);
        services.AddMetrics();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<AiMetrics>();
        services.AddSingleton<AgentTokenLookup>();
        services.AddSingleton<AgentTokenTouch>();
        services.AddApiStage(ApiStage.Identify, app => app.UseMiddleware<AgentTokenIdentifyStage>(), order: 160);

        // Spec 0042: the stage's checks, shared with the realtime socket through ICredentialCheck.
        services.AddSingleton<AgentTokenCheck>();
        services.AddSingleton<Orvano.Contracts.ICredentialCheck, AgentCredentialCheck>();
        services.AddEvents(AgentTokenCreated.Definition, AgentTokenRevoked.Definition);
        services.AddErrors([.. AiErrors.All]);
        services.AddEventConsumer<AiIssuersConsumer>();
        services.AddEventConsumer<AiProjectsConsumer>();
        services.AddJob<RevokeIssuerTokens, RevokeIssuerTokensJob>(AiJobs.RevokeIssuerTokens);
        services.AddJob<AiProjectRef, ForgetProjectJob>(AiJobs.ForgetProject);
        services.AddJob<NoPayload, TrimAgentTokensJob>(AiJobs.TrimAgentTokens);
        services.AddSchedule(AiJobs.TrimAgentTokens.Kind, AiJobs.TrimCron, AiJobs.TrimAgentTokens, NoPayload.Value);

        // The approval queue (spec 0061): the queue other modules ask, the decisions, the recheck and the daily trim.
        services.AddScoped<Orvano.Contracts.IApprovalRequests, ApprovalRequests>();
        services.AddScoped<ApprovalDecisions>();
        services.AddScoped<AgentCap>();
        services.AddEvents(ApprovalRequested.Definition, ApprovalDecided.Approved, ApprovalDecided.Rejected, ApprovalVoided.Definition);
        services.AddEventConsumer<AiApprovalsConsumer>();
        services.AddJob<RecheckApprovals, RecheckApprovalsJob>(ApprovalJobs.Recheck);
        services.AddJob<NoPayload, TrimApprovalsJob>(ApprovalJobs.Trim);
        services.AddSchedule(ApprovalJobs.Trim.Kind, ApprovalJobs.TrimCron, ApprovalJobs.Trim, NoPayload.Value);

        // OAuth sign in for MCP clients (spec 0063): the CIMD fetcher, the consent events and the daily trim.
        services.AddSingleton<IValidateOptions<AiOptions>, OAuthPublicUrlValidator>();
        services.AddHostedService<OAuthStartupCheck>();
        services.TryAddSingleton<Orvano.Infrastructure.Outbound.IOutboundDns, Orvano.Infrastructure.Outbound.SystemOutboundDns>();
        services.AddSingleton<ClientMetadataFetcher>();
        services.AddEvents(AgentAuthorizationApproved.Definition, AgentAuthorizationDenied.Definition);
        services.AddJob<NoPayload, OAuthTrimJob>(OAuthJobs.Trim);
        services.AddSchedule(OAuthJobs.Trim.Kind, OAuthJobs.TrimCron, OAuthJobs.Trim, NoPayload.Value);

        // The docs built into the server (spec 0069): converted once, warmed at startup, searched in memory.
        services.AddSingleton<Docs.DocsPack>();
        services.AddHostedService<Docs.DocsWarmup>();

        // The skills built into the server (spec 0078), read once from the embedded pack.
        services.AddSingleton<Skills.SkillCatalog>();

        // The MCP server at /mcp (spec 0035): its gate stage, the tool catalog and runner, the SDK in stateless mode.
        McpServerSetup.Add(services);
        return services;
    }

    /// <summary>
    /// Maps <c>/v1/agent_tokens</c> (tagged <c>management</c>, in the project the <c>Orvano-Project</c> header names, for
    /// people only), <c>/v1/agent_token</c> (tagged <c>server</c>: the calling agent token itself), the project overview
    /// <c>/v1/project/overview</c> and, on <paramref name="root"/>, the MCP endpoint <c>/mcp</c> (spec 0035).
    /// </summary>
    public static IEndpointRouteBuilder MapAiEndpoints(this RouteGroupBuilder v1, IEndpointRouteBuilder root)
    {
        ArgumentNullException.ThrowIfNull(v1);
        ArgumentNullException.ThrowIfNull(root);
        AgentTokenEndpoints.Map(v1.MapGroup("/agent_tokens").WithSurface(ApiSurface.Management).RequiresProject());
        CurrentAgentTokenEndpoints.Map(v1);
        ApprovalEndpoints.Map(v1.MapGroup("/approvals").WithSurface(ApiSurface.Management).RequiresProject());
        ProjectOverviewEndpoint.Map(v1.MapGroup("/project").WithSurface(ApiSurface.Management).RequiresProject());
        Docs.DocsEndpoints.Map(v1.MapGroup("/docs").WithSurface(ApiSurface.Management).RequiresProject());
        Skills.SkillEndpoints.Map(v1.MapGroup("/skills").WithSurface(ApiSurface.Management).RequiresProject());
        AgentAuthorizationEndpoints.Map(v1.MapGroup("/agent_authorization").WithSurface(ApiSurface.Management));
        McpSetupEndpoint.Map(v1);
        McpServerSetup.Map(root);
        OAuthEndpoints.Map(root);
        return v1;
    }
}
