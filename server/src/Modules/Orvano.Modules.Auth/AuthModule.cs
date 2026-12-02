using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Orvano.Contracts;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Auth.Accounts;
using Orvano.Modules.Auth.Invitations;
using Orvano.Modules.Auth.Passwords;
using Orvano.Modules.Auth.Persistence;
using Orvano.Modules.Auth.Sessions;
using Orvano.Modules.Auth.Setup;
using Orvano.Modules.Auth.SignIn;
using Orvano.Modules.Auth.SigningKeys;
using Orvano.Wire.Events;

namespace Orvano.Modules.Auth;

/// <summary>The Auth module's two public entry points (spec 0010).</summary>
public static class AuthModule
{
    /// <summary>
    /// Registers the module: the <c>Auth</c> settings (checked at startup), its DbContext on the <c>auth</c> schema, the
    /// password hasher and its limit, the setup token and its announcer, sessions, the sign in throttle, its events,
    /// errors and meter, the daily trim job, the <c>Identify</c> and <c>Authorize</c> stages of the <c>/v1</c> pipeline,
    /// <see cref="IInstanceClaim"/> and <see cref="IAccountDirectory"/>, and each project's signing key (spec 0012: the
    /// <c>auth_projects</c> consumer, its three jobs and the startup repair). Call it after the Projects module, which
    /// provides <see cref="IMembershipDirectory"/> and <c>IProjectDirectory</c>.
    /// </summary>
    public static IServiceCollection AddAuthModule(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<AuthOptions>().Bind(configuration.GetSection(AuthOptions.Section)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<AuthOptions>, AuthOptionsValidator>();

        services.AddOrvanoDbContext<AuthDbContext>(
            AuthDbContext.Schema,
            startupTask: (provider, cancellationToken) => provider.GetRequiredService<SigningKeyRepair>().RunAsync(cancellationToken));
        services.AddScoped<SigningKeyRepair>();
        services.AddMetrics();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<AuthMetrics>();
        services.TryAddSingleton<IPasswordHasher, Argon2idPasswordHasher>();
        services.AddSingleton<PasswordHashGate>();
        services.AddSingleton<SetupTokenHolder>();
        services.AddHostedService<SetupAnnouncer>();
        services.AddSingleton<SessionTokens>();
        services.AddSingleton<RejectedCookieLimiter>();
        services.AddSingleton<SignInThrottle>();
        services.AddScoped<SessionIssuer>();
        services.AddSingleton<IInstanceClaim, InstanceClaimReader>();
        services.AddSingleton<IAccountDirectory, AccountDirectory>();

        services.AddErrors([.. AuthErrors.All]);
        services.AddEvents(
            InstanceClaimed.Definition,
            AccountSignedIn.Definition,
            AccountSignedOut.Definition,
            AccountUpdated.Definition,
            AccountPasswordChanged.Definition,
            AccountPasswordReset.Definition,
            InvitationCreated.Definition,
            InvitationRevoked.Definition,
            InvitationAccepted.Definition,
            AccountDeleted.Definition,
            SigningKeyCreated.Definition,
            SigningKeyDeleted.Definition);

        services.AddEventConsumer<AuthMembersConsumer>();
        services.AddEventConsumer<AuthProjectsConsumer>();
        services.AddJob<ProjectRef, CreateSigningKeyJob>(SigningKeyJobs.Create);
        services.AddJob<ProjectRef, ForgetProjectJob>(SigningKeyJobs.ForgetProject);
        services.AddJob<Orvano.Infrastructure.Pipeline.NoPayload, RepairSigningKeysJob>(SigningKeyJobs.Repair);
        services.AddJob<DeleteAccountPayload, DeleteAccountJob>(AccountJobs.DeleteAccount);
        services.AddJob<Orvano.Infrastructure.Pipeline.NoPayload, TrimSessionsJob>(AuthJobs.TrimSessions);
        services.AddSchedule(AuthJobs.TrimSessions.Kind, AuthJobs.TrimCron, AuthJobs.TrimSessions, Orvano.Infrastructure.Pipeline.NoPayload.Value);

        // After any test stage (order 0), so a caller a test already set is kept (spec 0010, "Identify", step 1).
        services.AddApiStage(ApiStage.Identify, app => app.UseMiddleware<IdentifyStage>(), order: 100);
        services.AddApiStage(ApiStage.Authorize, app => app.UseMiddleware<AuthorizeStage>(), order: 100);
        return services;
    }

    /// <summary>
    /// Maps <c>/v1/setup</c>, <c>/v1/account</c>, <c>/v1/invitations</c> and <c>/v1/invitation</c> into the <c>/v1</c> group. Every one is tagged <c>management</c>:
    /// console only, in no SDK.
    /// </summary>
    public static IEndpointRouteBuilder MapAuthEndpoints(this RouteGroupBuilder v1)
    {
        ArgumentNullException.ThrowIfNull(v1);
        SetupEndpoints.Map(v1);
        var account = v1.MapGroup("/account").WithSurface(Wire.Api.ApiSurface.Management);
        SessionEndpoints.Map(account);
        UpdateAccountEndpoint.Map(account);
        InvitationEndpoints.Map(v1.MapGroup("/invitations").WithSurface(Wire.Api.ApiSurface.Management));
        AcceptEndpoints.Map(v1.MapGroup("/invitation").WithSurface(Wire.Api.ApiSurface.Management));
        return v1;
    }
}
