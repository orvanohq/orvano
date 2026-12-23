using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Permissions;
using Orvano.Modules.Auth.SigningKeys;
using Orvano.Modules.Auth.UserSessions;
using Orvano.Wire;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.Users;

/// <summary>
/// The server key operations on users (spec 0016, "API surface"): create and read a user, start a session for a user
/// your backend has already checked, and end all of a user's sessions. Each acts in the project in
/// <c>Orvano-Project</c>, under its wall.
/// </summary>
internal static partial class UserEndpoints
{
    private const string CreateTool = """
        Create a real end user of the project, for testing the app: email (optional, 3 to 254 characters, unique in the project ignoring case) and labels (optional, at most 20, each 1 to 36 lowercase letters, digits, _ and -). The user has no password and no session; the app signs them in through its own sign in methods (get_auth_config shows which are on), such as a magic link or passcode sent to that email. Labels can be principals in table and bucket rules (label:staff), so a label gives the user what those rules give it; an agent token needs the admin scope to give labels (agent.approval_required otherwise), and may always remove them. While the project has sign ups off, an agent token without the admin scope cannot create users either (agent.approval_required). Answers the user: its id (usr_...), email, email_verified, labels and created_at. Try it first with dry_run: true; list users with list_users.
        """;

    public static void Map(RouteGroupBuilder users)
    {
        Admin.UserAdminEndpoints.MapServer(users);

        users.MapPost("", CreateAsync)
            .RequiresScope(ApiScopes.AuthWrite)
            .WithName("user.create")
            .WithSummary("Create an end user of the project, with an optional email. Users from sign in methods are created by those methods.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, AuthErrors.UserEmailTaken, AccessErrors.AgentApprovalRequired)
            .McpTool("create_test_user", "Create a test user", CreateTool);

        users.MapGet("/{user_id}", GetAsync)
            .RequiresScope(ApiScopes.AuthRead)
            .WithName("user.get")
            .WithSummary("Get one of the project's users.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, AuthErrors.UserNotFound);

        users.MapPost("/{user_id}/sessions", CreateSessionAsync)
            .RequiresScope(ApiScopes.AuthWrite)
            .RefusesAgents()
            .WithSecretResponse()
            .WithName("user.create_session")
            .WithSummary("Start a session for a user your backend has already checked (custom sign in). The answer holds the user's access token and refresh token; hand them to the user's app. An API key only: agent tokens are refused.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, AuthErrors.UserNotFound, AuthErrors.UserBlocked);

        users.MapDelete("/{user_id}/sessions", EndSessionsAsync)
            .RequiresScope(ApiScopes.AuthWrite)
            .WithName("user.end_sessions")
            .WithSummary("End every session of the user in this project, such as after your backend changed their password. Their tokens are refused from the next request.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, AuthErrors.UserNotFound);
    }

    private static async Task<Results<Created<UserBody>, ProblemResult>> CreateAsync(
        CreateUserRequest request,
        NpgsqlDataSource database,
        ITenantContext tenant,
        HttpContext http,
        SignInMethods.SignInGate signIn,
        IOutboxWriter outbox,
        IAuditWriter audit,
        ChangeCommitter committer,
        IDryRunContext dryRun,
        TimeProvider time,
        ILogger<UserEndpointsLog> logger,
        CancellationToken cancellationToken)
    {
        var errors = new List<FieldError>();
        UserEmail? email = null;
        if (request.Email is not null && !UserEmail.TryCreate(request.Email, out email, out var reason))
        {
            errors.Add(new FieldError("body", "email", "invalid_format", reason));
        }

        IReadOnlyList<string>? labels = null;
        if (request.Labels is { } given && !UserLabels.TryNormalize(given, "labels", out labels, out var labelError))
        {
            errors.Add(labelError);
        }

        if (errors.Count > 0)
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
        }

        if (labels is { Count: > 0 } && IsAgentUnderRules(tenant, http))
        {
            return UserLabels.AgentMayNotAdd();
        }

        var (projectId, organizationId) = Tenant(tenant);
        if (IsAgentUnderRules(tenant, http) && !await signIn.AllowsSignUpAsync(projectId, cancellationToken).ConfigureAwait(false))
        {
            return AccessErrors.AgentApprovalRequired.Problem(
                "This project closed new sign ups, and this agent token does not hold the admin scope. A person or an API key creates its users, or opens sign ups.");
        }

        var user = User.Create(projectId, email, time.GetUtcNow(), labels: labels);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        try
        {
            await UserSessionRows.InsertUserAsync(connection, transaction, user, cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation && exception.ConstraintName == Persistence.AuthDbContext.UserEmailIndex)
        {
            return AuthErrors.UserEmailTaken.Problem("A user of this project already has this email.");
        }

        await WriteCreatedAsync(outbox, audit, connection, transaction, organizationId, user, cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            LogCreated(logger, user.Id, projectId);
        }

        return ApiResults.Created($"/v1/users/{user.Id}", UserBody.From(user));
    }

    /// <summary>An agent token without <c>admin</c> (spec 0097, SR-25): it may not add labels.</summary>
    internal static bool IsAgentUnderRules(ITenantContext tenant, HttpContext http) =>
        tenant.Actor.Type == ActorType.Agent && http.CallerScopesOf()?.Contains(PermissionScopes.Admin) != true;

    private static async Task<Results<Ok<UserBody>, ProblemResult>> GetAsync(
        [FromRoute(Name = "user_id")] UserId userId,
        NpgsqlDataSource database,
        ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        var (projectId, _) = Tenant(tenant);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var user = await UserSessionRows.ReadUserAsync(connection, transaction, userId, forUpdate: false, cancellationToken).ConfigureAwait(false);
        if (user is not null)
        {
            await OAuth.UserIdentityStore.LoadAsync(connection, transaction, user, cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return user is null ? SessionStarter.UserNotFound(userId) : TypedResults.Ok(UserBody.From(user));
    }

    private static async Task<Results<Created<UserTokensBody>, ProblemResult>> CreateSessionAsync(
        [FromRoute(Name = "user_id")] UserId userId,
        CreateUserSessionRequest request,
        ITenantContext tenant,
        SessionStarter starter,
        CancellationToken cancellationToken)
    {
        if (!SessionStartFields.TryReadIp(request.Ip, out var ip))
        {
            return PlatformErrors.ValidationFailed.Problem(new FieldError("body", "ip", "invalid_format", "An IP address is an IPv4 or IPv6 address, such as 203.0.113.7."));
        }

        var (projectId, organizationId) = Tenant(tenant);
        var started = await starter.StartAsync(projectId, organizationId, userId, UserSession.ServerMethod, ip, request.UserAgent, cancellationToken).ConfigureAwait(false);
        return started.Problem is { } problem ? problem : ApiResults.Created("/v1/auth/session", started.Tokens!);
    }

    private static async Task<Results<NoContent, ProblemResult>> EndSessionsAsync(
        [FromRoute(Name = "user_id")] UserId userId,
        ITenantContext tenant,
        SessionEnder ender,
        CancellationToken cancellationToken)
    {
        var (projectId, organizationId) = Tenant(tenant);
        var problem = await ender.EndAllAsync(projectId, organizationId, userId, EndReasons.EndedByServer, requireUser: true, cancellationToken).ConfigureAwait(false);
        return problem is null ? ApiResults.NoContent() : problem;
    }

    /// <summary>
    /// Writes <c>user.created</c> and its audit row. Spec 0016 and 0018: the audit row says only whether an email and a
    /// password were set; the append only log never holds an end user's email.
    /// </summary>
    internal static async Task WriteCreatedAsync(IOutboxWriter outbox, IAuditWriter audit, NpgsqlConnection connection, NpgsqlTransaction transaction,
        OrganizationId organizationId, User user, CancellationToken cancellationToken)
    {
        await outbox.WriteAsync(connection, transaction, UserCreated.Definition, organizationId, user.ProjectId, null,
            new UserCreated(user.Id, user.ProjectId, user.Email), user.CreatedAt, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(UserCreated.Type, "user", user.Id.ToString(),
            AuditDiff.Of(null, [("has_email", user.Email is not null), ("has_password", user.PasswordHash is not null), ("labels", user.Labels)]), organizationId, user.ProjectId, user.CreatedAt),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The project and organization the endpoint acts in. <c>RequiresProject</c> guarantees both.</summary>
    internal static (ProjectId ProjectId, OrganizationId OrganizationId) Tenant(ITenantContext tenant) =>
        (tenant.ProjectId ?? throw new InvalidOperationException("RequiresProject sets the project before the handler runs."),
         tenant.OrganizationId ?? throw new InvalidOperationException("A caller in a project has an organization."));

    [LoggerMessage(Level = LogLevel.Information, Message = "Created the user {UserId} in the project {ProjectId}")]
    private static partial void LogCreated(ILogger logger, UserId userId, ProjectId projectId);
}

/// <summary>The log category of the user endpoints.</summary>
internal sealed class UserEndpointsLog;
