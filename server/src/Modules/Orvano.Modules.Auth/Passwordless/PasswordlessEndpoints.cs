using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Secrets;
using Orvano.Infrastructure.Tenancy;
using Orvano.Modules.Auth.EmailLinks;
using Orvano.Modules.Auth.PasswordSignIn;
using Orvano.Modules.Auth.Security;
using Orvano.Modules.Auth.SigningKeys;
using Orvano.Modules.Auth.Users;
using Orvano.Modules.Auth.UserSessions;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.Passwordless;

/// <summary>
/// The magic link and passcode operations (spec 0021, "API surface"), tagged <c>client</c>, anonymous, and acting in
/// the project in <c>Orvano-Project</c>: two sends that answer <c>202</c> alike for known and unknown emails, and two
/// sign ins that create the user on first use and end in a session.
/// </summary>
internal static partial class PasswordlessEndpoints
{
    public static void Map(RouteGroupBuilder auth)
    {
        auth.MapPost("/magic_link", SendMagicLinkAsync)
            .AllowAnonymous()
            .RequiresProject()
            .WithName("auth.send_magic_link")
            .WithSummary("Email a sign in link. The answer is the same whether or not a user has the email; using the link creates the user unless create_user is false. Within a minute of the last link to this email nothing is sent and Retry-After says when to ask again.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, AuthErrors.EmailNotConfigured, AuthErrors.RateLimited, AuthErrors.MethodDisabled);

        auth.MapPost("/magic_link/sign_in", SignInWithMagicLinkAsync)
            .AllowAnonymous()
            .RequiresProject()
            .WithSecretResponse()
            .WithName("auth.sign_in_with_magic_link")
            .WithSummary("Sign in with the token from a magic link. It works once; the user is created on first use, and their email counts as verified.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, AuthErrors.EmailTokenInvalid, AuthErrors.RateLimited, CredentialErrors.TokenLookupsLimited, AuthErrors.Busy,
                AuthErrors.UserBlocked, AuthErrors.MethodDisabled, AuthErrors.SignUpDisabled);

        auth.MapPost("/passcode", SendPasscodeAsync)
            .AllowAnonymous()
            .RequiresProject()
            .WithName("auth.send_passcode")
            .WithSummary("Email a six digit sign in code. The answer is the same whether or not a user has the email; using the code creates the user unless create_user is false. Within a minute of the last code to this email nothing is sent and Retry-After says when to ask again.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, AuthErrors.EmailNotConfigured, AuthErrors.RateLimited, AuthErrors.MethodDisabled);

        auth.MapPost("/passcode/sign_in", SignInWithPasscodeAsync)
            .AllowAnonymous()
            .RequiresProject()
            .WithSecretResponse()
            .WithName("auth.sign_in_with_passcode")
            .WithSummary("Sign in with an email and the code sent to it. A code works once and ends after 5 wrong tries; the user is created on first use, and their email counts as verified.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, AuthErrors.PasscodeInvalid, AuthErrors.RateLimited, CredentialErrors.TokenLookupsLimited, AuthErrors.Busy,
                AuthErrors.UserBlocked, AuthErrors.MethodDisabled, AuthErrors.SignUpDisabled);
    }

    private static async Task<Results<Accepted, ProblemResult>> SendMagicLinkAsync(
        SendMagicLinkRequest request,
        HttpContext context,
        TenantContextHolder tenant,
        IProjectDirectory projects,
        PasswordlessSender sender,
        CancellationToken cancellationToken)
    {
        if (PasswordFlow.Anonymous(context, tenant) is not { } project)
        {
            return PasswordFlow.NoCredentials();
        }

        if (!UserEmail.TryCreate(request.Email, out var email, out var reason))
        {
            return PlatformErrors.ValidationFailed.Problem(new FieldError("body", "email", "invalid_format", reason));
        }

        var token = EmailToken.Generate();
        if (!RedirectLink.TryBuild(request.RedirectUrl, projects, project.ProjectId, token, EmailTokenKinds.MagicLinkAction, out var link, out var refusal))
        {
            return EmailLinkFlow.LinkRefused(refusal);
        }

        return await sender.SendAsync(context, project, email, new PasswordlessSend(SignInTokenKinds.MagicLink, token.Hash, link, null, request.CreateUser ?? true),
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<Results<Created<UserTokensBody>, ProblemResult>> SignInWithMagicLinkAsync(
        MagicLinkSignInRequest request,
        HttpContext context,
        TenantContextHolder tenant,
        NpgsqlDataSource database,
        [FromKeyedServices(RejectionLimiter.UserTokens)] RejectionLimiter limiter,
        AuthLimiter authLimits,
        SignInMethods.SignInGate methods,
        PasswordlessSignIn signIn,
        IDryRunContext dryRun,
        AuthMetrics metrics,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (PasswordFlow.Anonymous(context, tenant) is not { } project)
        {
            return PasswordFlow.NoCredentials();
        }

        const string Kind = SignInTokenKinds.MagicLink;
        if (!EmailToken.TryParse(request.Token, out var token))
        {
            return PasswordlessFlow.Invalid(metrics, dryRun, Kind);
        }

        if (await methods.CheckMethodAsync(project.ProjectId, SignInMethods.SignInMethodNames.MagicLink, cancellationToken).ConfigureAwait(false) is { } off)
        {
            return off;
        }

        var ip = tenant.ClientIp;
        if (await authLimits.CheckAsync(project.ProjectId, AuthLimitNames.SignInPerIp, null, ip, null, cancellationToken).ConfigureAwait(false) is { } limited)
        {
            return limited;
        }

        if (!limiter.Allows(ip, token.Hash))
        {
            return EmailLinkFlow.Limited(limiter);
        }

        SignInToken? row;
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await SigningKeyJobs.UseProjectAsync(connection, transaction, project.ProjectId, cancellationToken).ConfigureAwait(false);
            row = await SignInTokenStore.FindByHashAsync(connection, transaction, token.Hash, Kind, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (row is null || !row.IsUsable(time.GetUtcNow()))
        {
            limiter.Rejected(ip, token.Hash);
            return PasswordlessFlow.Invalid(metrics, dryRun, Kind);
        }

        return await signIn.UseAsync(context, project, row, limiter, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<Results<Accepted, ProblemResult>> SendPasscodeAsync(
        SendPasscodeRequest request,
        HttpContext context,
        TenantContextHolder tenant,
        IKeyedHash keyedHash,
        PasswordlessSender sender,
        CancellationToken cancellationToken)
    {
        if (PasswordFlow.Anonymous(context, tenant) is not { } project)
        {
            return PasswordFlow.NoCredentials();
        }

        if (!UserEmail.TryCreate(request.Email, out var email, out var reason))
        {
            return PlatformErrors.ValidationFailed.Problem(new FieldError("body", "email", "invalid_format", reason));
        }

        var code = Passcode.Generate();
        var hash = Passcode.Hash(keyedHash, project.ProjectId, email.Normalized, code);
        return await sender.SendAsync(context, project, email, new PasswordlessSend(SignInTokenKinds.Passcode, hash, null, code, request.CreateUser ?? true),
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<Results<Created<UserTokensBody>, ProblemResult>> SignInWithPasscodeAsync(
        PasscodeSignInRequest request,
        HttpContext context,
        TenantContextHolder tenant,
        NpgsqlDataSource database,
        IKeyedHash keyedHash,
        [FromKeyedServices(RejectionLimiter.UserTokens)] RejectionLimiter limiter,
        AuthLimiter authLimits,
        SignInMethods.SignInGate methods,
        PasswordlessSignIn signIn,
        IDryRunContext dryRun,
        AuthMetrics metrics,
        TimeProvider time,
        ILogger<PasswordlessSignIn> logger,
        CancellationToken cancellationToken)
    {
        if (PasswordFlow.Anonymous(context, tenant) is not { } project)
        {
            return PasswordFlow.NoCredentials();
        }

        const string Kind = SignInTokenKinds.Passcode;
        if (!UserEmail.TryCreate(request.Email, out var email, out _) || !Passcode.TryNormalize(request.Code, out var code))
        {
            return PasswordlessFlow.Invalid(metrics, dryRun, Kind);
        }

        if (await methods.CheckMethodAsync(project.ProjectId, SignInMethods.SignInMethodNames.Passcode, cancellationToken).ConfigureAwait(false) is { } off)
        {
            return off;
        }

        var ip = tenant.ClientIp;
        if (await authLimits.CheckAsync(project.ProjectId, AuthLimitNames.SignInPerIp, AuthLimitNames.PasscodePerEmail, ip, email.Normalized, cancellationToken)
                .ConfigureAwait(false) is { } limited)
        {
            return limited;
        }

        // By address alone: a remembered passcode would tell a guesser over the limit which of a million codes is right.
        if (!limiter.Allows(ip))
        {
            return EmailLinkFlow.Limited(limiter);
        }

        // The check transaction: its own connection, committed even in a dry run, so a wrong try always counts
        // (spec 0021, AC-8). It locks only the email's code row, so parallel tries take turns and at most 5 compare.
        SignInToken? row;
        var now = time.GetUtcNow();
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await SigningKeyJobs.UseProjectAsync(connection, transaction, project.ProjectId, cancellationToken).ConfigureAwait(false);
            row = await SignInTokenStore.FindAsync(connection, transaction, project.ProjectId, email.Normalized, Kind, forUpdate: true, cancellationToken).ConfigureAwait(false);
            if (row is not null && row.IsUsable(now) && !Passcode.Matches(row.TokenHash, Passcode.Hash(keyedHash, project.ProjectId, email.Normalized, code)))
            {
                var failed = await SignInTokenStore.CountMissAsync(connection, transaction, project.ProjectId, email.Normalized, cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                var exhausted = failed >= Passcode.MaxFailedAttempts;
                if (!dryRun.Active)
                {
                    metrics.PasscodeFailure(exhausted);
                }

                if (exhausted)
                {
                    LogExhausted(logger, project.ProjectId, ip);
                }

                row = null;
            }
            else
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        if (row is null || !row.IsUsable(now))
        {
            limiter.Rejected(ip);
            return PasswordlessFlow.Invalid(metrics, dryRun, Kind);
        }

        return await signIn.UseAsync(context, project, row, limiter, cancellationToken).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A sign in code in the project {ProjectId} was ended by its fifth wrong try, from {Ip}")]
    private static partial void LogExhausted(ILogger logger, ProjectId projectId, System.Net.IPAddress? ip);
}
