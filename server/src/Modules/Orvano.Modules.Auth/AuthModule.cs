using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Orvano.Contracts;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Auth.AccountReset;
using Orvano.Modules.Auth.Accounts;
using Orvano.Modules.Auth.CliLogins;
using Orvano.Modules.Auth.Invitations;
using Orvano.Modules.Auth.OAuth;
using Orvano.Modules.Auth.Passwordless;
using Orvano.Modules.Auth.Passwords;
using Orvano.Modules.Auth.PasswordSignIn;
using Orvano.Modules.Auth.Persistence;
using Orvano.Modules.Auth.Security;
using Orvano.Modules.Auth.Sessions;
using Orvano.Modules.Auth.Setup;
using Orvano.Modules.Auth.SignIn;
using Orvano.Modules.Auth.SigningKeys;
using Orvano.Modules.Auth.Users;
using Orvano.Modules.Auth.UserSessions;
using Orvano.Modules.Auth.UserSessions.Identify;
using Orvano.Modules.Auth.UserSessions.Tokens;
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
            functions: [AuthDbContext.FindUserSession, AuthDbContext.FindOAuthFlow],
            startupTask: (provider, cancellationToken) => provider.GetRequiredService<SigningKeyRepair>().RunAsync(cancellationToken));
        services.AddScoped<SigningKeyRepair>();
        services.AddMetrics();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<AuthMetrics>();
        services.AddSingleton<IUserCounts, Users.UserCountsReader>();
        services.TryAddSingleton<IPasswordHasher, Argon2idPasswordHasher>();
        services.AddSingleton<PasswordHashGate>();

        // Spec 0018: the breached password check behind every new password. No loggers, no redirects, no trace
        // propagation, so neither a log line nor a span holds the range request's path.
        services.AddSingleton<IBreachedPasswordCheck, BreachedPasswordCheck>();
        services.AddSingleton<PasswordPolicy>();
        services.AddHttpClient(BreachedPasswordCheck.ClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler { AllowAutoRedirect = false, ActivityHeadersPropagator = null, UseProxy = true })
            .RemoveAllLoggers();
        services.AddSingleton<SetupTokenHolder>();
        services.AddHostedService<SetupAnnouncer>();
        services.AddSingleton<SessionTokens>();
        services.AddSingleton<SignInThrottle>();
        services.AddSingleton<UserSignInThrottle>();
        services.AddScoped<SessionIssuer>();
        services.AddSingleton<IInstanceClaim, InstanceClaimReader>();
        services.AddSingleton<IAccountDirectory, AccountDirectory>();
        services.AddSingleton<IEndUserDirectory, Users.EndUserDirectory>();
        services.AddSingleton<IAccountEmailLinks, AccountEmailLinks>();

        // Spec 0016: end users, their sessions and tokens, and the project signing keys behind them.
        services.AddSingleton<PublicKeyCache>();
        services.AddSingleton<SigningKeySigner>();
        services.AddSingleton<UserSessionLookup>();
        services.AddScoped<SigningKeyStore>();
        services.AddScoped<SessionStarter>();
        services.AddScoped<SessionRefresher>();
        services.AddScoped<SessionEnder>();
        services.AddScoped<Users.Admin.UserAdmin>();

        // Spec 0021: magic links and passcodes.
        services.AddSingleton<SignInEmailGate>();
        services.AddScoped<PasswordlessSender>();
        services.AddScoped<PasswordlessSignIn>();

        // Spec 0022: Google and Apple sign in. The provider client follows no redirect, sends no trace headers and logs
        // nothing, so no log line or span holds a code, a token or a client secret.
        services.AddSingleton<ProviderClient>();
        services.AddSingleton<CallbackTurns>();
        services.AddSingleton<OAuthGate>();
        services.AddScoped<OAuthSignIn>();
        services.AddScoped<OAuthIdentityStep>();
        services.AddScoped<IdTokenSignIn>();
        services.AddHttpClient(ProviderClient.ClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler { AllowAutoRedirect = false, ActivityHeadersPropagator = null, UseProxy = true })
            .RemoveAllLoggers();

        // Spec 0026: the auth limits, counted in memory, and each project's security settings behind a short cache.
        services.AddSingleton<SecuritySettingsCache>();
        services.AddSingleton<AuthLimiter>();
        services.AddHostedService<AuthLimitSweepService>();

        // Spec 0027: each project's sign in switches behind a short cache, and the gate every flow asks.
        services.AddSingleton<SignInMethods.SignInMethodsCache>();
        services.AddScoped<SignInMethods.SignInGate>();

        // Spec 0031: the CLI's device code sign in and its logins.
        services.AddSingleton<CliSessionLookup>();
        services.AddSingleton<CliLoginThrottle>();
        services.AddScoped<CliLoginDecider>();

        services.AddErrors([.. AuthErrors.All, .. CredentialErrors.TokenRefusals, .. CredentialErrors.CliRefusals]);
        services.AddEvents(
            InstanceClaimed.Definition,
            AccountSignedIn.Definition,
            AccountSignedOut.Definition,
            CliLoginApproved.Definition,
            CliLoginDenied.Definition,
            AccountUpdated.Definition,
            AccountPasswordChanged.Definition,
            AccountPasswordReset.Definition,
            AccountPasswordResetRequested.Definition,
            InvitationCreated.Definition,
            InvitationRevoked.Definition,
            InvitationAccepted.Definition,
            AccountDeleted.Definition,
            SigningKeyCreated.Definition,
            SigningKeyDeleted.Definition,
            SigningKeySuperseded.Definition,
            SigningKeyRevoked.Definition,
            UserCreated.Definition,
            UserSessionCreated.Definition,
            UserSessionEnded.Definition,
            UserVerificationRequested.Definition,
            UserEmailVerified.Definition,
            UserPasswordResetRequested.Definition,
            UserPasswordChanged.Definition,
            MagicLinkRequested.Definition,
            PasscodeRequested.Definition,
            UserIdentityLinked.Definition,
            OAuthProviderUpdated.Definition,
            OAuthProviderDeleted.Definition,
            SecuritySettingsUpdated.Definition,
            UserUpdated.Definition,
            UserDeleted.Definition,
            UserIdentityRemoved.Definition,
            SignInMethodsUpdated.Definition);

        services.AddScoped<UserSessions.Identify.EndUserClaimsHolder>();
        services.AddScoped<IEndUserClaims>(provider => provider.GetRequiredService<UserSessions.Identify.EndUserClaimsHolder>());

        services.AddEventConsumer<AuthMembersConsumer>();
        services.AddEventConsumer<AuthProjectsConsumer>();
        services.AddJob<ProjectRef, CreateSigningKeyJob>(SigningKeyJobs.Create);
        services.AddJob<ProjectRef, ForgetProjectJob>(SigningKeyJobs.ForgetProject);
        services.AddJob<Orvano.Infrastructure.Pipeline.NoPayload, RepairSigningKeysJob>(SigningKeyJobs.Repair);
        services.AddJob<DeleteAccountPayload, DeleteAccountJob>(AccountJobs.DeleteAccount);
        services.AddJob<Orvano.Infrastructure.Pipeline.NoPayload, TrimSessionsJob>(AuthJobs.TrimSessions);
        services.AddSchedule(AuthJobs.TrimSessions.Kind, AuthJobs.TrimCron, AuthJobs.TrimSessions, Orvano.Infrastructure.Pipeline.NoPayload.Value);
        services.AddJob<Orvano.Infrastructure.Pipeline.NoPayload, TrimUserSessionsJob>(UserSessionJobs.TrimUserSessions);
        services.AddSchedule(UserSessionJobs.TrimUserSessions.Kind, UserSessionJobs.TrimUserSessionsCron, UserSessionJobs.TrimUserSessions, Orvano.Infrastructure.Pipeline.NoPayload.Value);
        services.AddJob<Orvano.Infrastructure.Pipeline.NoPayload, TrimSigningKeysJob>(UserSessionJobs.TrimSigningKeys);
        services.AddSchedule(UserSessionJobs.TrimSigningKeys.Kind, UserSessionJobs.TrimSigningKeysCron, UserSessionJobs.TrimSigningKeys, Orvano.Infrastructure.Pipeline.NoPayload.Value);

        // After any test stage (order 0), so a caller a test already set is kept (spec 0010, "Identify", step 1).
        services.AddApiStage(ApiStage.Identify, app => app.UseMiddleware<IdentifyStage>(), order: 100);
        // Spec 0031: CLI login tokens, after the cookie stage (so a cookie wins) and before the user token stage.
        services.AddApiStage(ApiStage.Identify, app => app.UseMiddleware<CliTokenIdentifyStage>(), order: 110);
        // Spec 0016: after the cookie stage, before the key stage (150) and the project stage (200).
        services.AddApiStage(ApiStage.Identify, app => app.UseMiddleware<UserTokenIdentifyStage>(), order: 120);

        // Spec 0042: the stage's checks, shared with the realtime socket through ICredentialCheck.
        services.AddSingleton<AccessTokenCheck>();
        services.AddSingleton<ICredentialCheck, UserCredentialCheck>();
        services.AddApiStage(ApiStage.Authorize, app => app.UseMiddleware<AuthorizeStage>(), order: 100);
        return services;
    }

    /// <summary>
    /// Maps <c>/v1/setup</c>, <c>/v1/account</c>, <c>/v1/invitations</c> and <c>/v1/invitation</c> (tagged
    /// <c>management</c>: console only, in no SDK), and spec 0016's <c>/v1/users</c> (<c>server</c>), <c>/v1/auth</c>
    /// (<c>client</c>) and <c>/v1/signing_keys</c> (<c>management</c>); spec 0022's <c>/v1/oauth_providers</c>
    /// (<c>management</c>), spec 0026's <c>/v1/auth/security_settings</c> and spec 0027's <c>/v1/auth/users</c> and
    /// <c>/v1/auth/sign_in_methods</c> (<c>management</c>), and on <paramref name="root"/>
    /// the Google and Apple callback, outside <c>/v1</c>.
    /// </summary>
    public static IEndpointRouteBuilder MapAuthEndpoints(this RouteGroupBuilder v1, IEndpointRouteBuilder root)
    {
        ArgumentNullException.ThrowIfNull(v1);
        ArgumentNullException.ThrowIfNull(root);
        SetupEndpoints.Map(v1);
        var account = v1.MapGroup("/account").WithSurface(Wire.Api.ApiSurface.Management);
        SessionEndpoints.Map(account);
        UpdateAccountEndpoint.Map(account);
        AccountResetEndpoints.Map(account);
        CliLoginEndpoints.Map(account);
        InvitationEndpoints.Map(v1.MapGroup("/invitations").WithSurface(Wire.Api.ApiSurface.Management));
        AcceptEndpoints.Map(v1.MapGroup("/invitation").WithSurface(Wire.Api.ApiSurface.Management));
        UserEndpoints.Map(v1.MapGroup("/users").WithSurface(Wire.Api.ApiSurface.Server).RequiresProject());
        var auth = v1.MapGroup("/auth").WithSurface(Wire.Api.ApiSurface.Client);
        UserSessionEndpoints.Map(auth);
        PasswordEndpoints.Map(auth);
        PasswordlessEndpoints.Map(auth);
        OAuthStartEndpoint.Map(auth);
        OAuthSignInEndpoint.Map(auth);
        IdTokenSignInEndpoint.Map(auth);
        OAuthProviderEndpoints.Map(v1.MapGroup("/oauth_providers").WithSurface(Wire.Api.ApiSurface.Management).RequiresProject());
        OAuthCallbackEndpoint.Map(root);
        Users.Admin.UserAdminEndpoints.MapManagement(v1.MapGroup("/auth/users").WithSurface(Wire.Api.ApiSurface.Management).RequiresProject());
        SignInMethods.SignInMethodsEndpoints.Map(v1.MapGroup("/auth/sign_in_methods").WithSurface(Wire.Api.ApiSurface.Management).RequiresProject());
        SecuritySettingsEndpoints.Map(v1.MapGroup("/auth/security_settings").WithSurface(Wire.Api.ApiSurface.Management).RequiresProject());
        SigningKeyEndpoints.Map(v1.MapGroup("/signing_keys").WithSurface(Wire.Api.ApiSurface.Management).RequiresProject());
        return v1;
    }
}
