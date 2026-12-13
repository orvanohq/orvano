using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Idempotency;
using Orvano.Infrastructure.Api.Requests;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Permissions;
using Orvano.Modules.Auth.SigningKeys;
using Orvano.Modules.Auth.Users;
using Orvano.Wire;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.SignInMethods;

/// <summary>A project's sign in switches (spec 0027, AC-12).</summary>
/// <param name="Password">Whether email and password sign up, sign in and reset work.</param>
/// <param name="MagicLink">Whether magic link sends and sign ins work.</param>
/// <param name="Passcode">Whether passcode sends and sign ins work.</param>
/// <param name="SignUp">Whether any sign in may create a new user.</param>
/// <param name="UpdatedAt">When a switch last changed; <see langword="null"/> until the first change.</param>
internal sealed record SignInMethodsBody(bool Password, bool MagicLink, bool Passcode, bool SignUp, DateTimeOffset? UpdatedAt)
{
    public static SignInMethodsBody From(SignInMethodSettings settings) =>
        new(settings.Password, settings.MagicLink, settings.Passcode, settings.SignUp, settings.UpdatedAt);
}

/// <summary>The body of <c>sign_in_methods.update</c> (spec 0027, AC-12): only the switches sent change.</summary>
internal sealed class UpdateSignInMethodsRequest
{
    /// <summary>Email and password sign in.</summary>
    public Optional<bool?> Password { get; init; }

    /// <summary>Magic link sign in.</summary>
    public Optional<bool?> MagicLink { get; init; }

    /// <summary>Passcode sign in.</summary>
    public Optional<bool?> Passcode { get; init; }

    /// <summary>New sign ups.</summary>
    public Optional<bool?> SignUp { get; init; }
}

/// <summary>Names the logger of the sign in methods endpoints.</summary>
internal sealed class SignInMethodsEndpointsLog;

/// <summary>
/// <c>/v1/auth/sign_in_methods</c> (spec 0027, "API surface"): read and change a project's sign in switches. Any
/// member reads; a developer or admin changes.
/// </summary>
internal static partial class SignInMethodsEndpoints
{
    private const string GetTool = """
        Read how the app's users may sign in: password (email and password sign up, sign in and reset), magic_link (a link sent by email), passcode (a six digit code sent by email), each true or false, sign_up (whether a sign in may create a new user) and updated_at. Google and Apple sign in are set up by a person in the console and are not shown here. Change the switches with configure_auth.
        """;

    private const string UpdateTool = """
        Turn the app's email sign in methods on or off: password, magic_link, passcode and sign_up, each true or false; send only the switches to change, and sessions already started keep working. Needs the admin scope, since it decides who may sign in and sign up; without it the answer is agent.approval_required and a person must change them in the console. Email methods need SMTP set up to send their emails. Read the current switches with get_auth_config first, and try it with dry_run: true.
        """;

    public static void Map(RouteGroupBuilder methods)
    {
        methods.MapGet("", GetAsync)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents(ApiScopes.AuthRead)
            .WithName("sign_in_methods.get")
            .WithSummary("Get which email sign in methods are on and whether new sign ups are open in the project. Google and Apple keep their own switch on their provider.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound)
            .McpTool("get_auth_config", "Read sign in methods", GetTool);

        methods.MapPatch("", UpdateAsync)
            .RequiresRole(ApiRole.Developer)
            .AllowsAgents(ApiScopes.AuthWrite)
            .WithName("sign_in_methods.update")
            .WithSummary("Turn email and password, magic link or passcode sign in on or off, or open or close new sign ups. Only the switches sent change; sessions already started keep working.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, AccessErrors.AgentApprovalRequired, AccessErrors.CsrfFailed)
            .McpTool("configure_auth", "Change sign in methods", UpdateTool, destructive: true);
    }

    private static async Task<Ok<SignInMethodsBody>> GetAsync(ITenantContext tenant, SignInMethodsCache cache, CancellationToken cancellationToken)
    {
        var (projectId, _) = UserEndpoints.Tenant(tenant);
        var settings = await cache.LoadAsync(projectId, cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(SignInMethodsBody.From(settings));
    }

    private static async Task<Results<Ok<SignInMethodsBody>, ProblemResult>> UpdateAsync(
        UpdateSignInMethodsRequest request,
        ITenantContext tenant,
        NpgsqlDataSource database,
        IProjectDirectory projects,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IdempotencyClaim idempotency,
        ChangeCommitter committer,
        IDryRunContext dryRun,
        SignInMethodsCache cache,
        TimeProvider time,
        ILogger<SignInMethodsEndpointsLog> logger,
        HttpContext http,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Spec 0067, AC-5: who may sign in is a rules change, so an agent sends a switch only with admin, before anything else.
        var sendsSwitch = request.Password.HasValue || request.MagicLink.HasValue || request.Passcode.HasValue || request.SignUp.HasValue;
        if (sendsSwitch && tenant.Actor.Type == ActorType.Agent && http.CallerScopesOf()?.Contains(PermissionScopes.Admin) != true)
        {
            return AccessErrors.AgentApprovalRequired.Problem(
                "Sign in methods decide who may sign in and sign up, and this agent token does not hold the admin scope. A person must make this change.");
        }

        var errors = new List<FieldError>();
        Refuse(request.Password, SignInMethodNames.Password, errors);
        Refuse(request.MagicLink, SignInMethodNames.MagicLink, errors);
        Refuse(request.Passcode, SignInMethodNames.Passcode, errors);
        Refuse(request.SignUp, SignInMethodNames.SignUp, errors);
        if (errors.Count > 0)
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
        }

        var (projectId, organizationId) = UserEndpoints.Tenant(tenant);
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false))
        {
            return UserSessions.SessionStarter.ProjectGone(projectId);
        }

        await SignInMethodsStore.LockAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var before = await SignInMethodsStore.ReadAsync(connection, transaction, projectId, forUpdate: true, cancellationToken).ConfigureAwait(false);
        var after = new SignInMethodSettings(
            request.Password.Or(before.Password) ?? before.Password,
            request.MagicLink.Or(before.MagicLink) ?? before.MagicLink,
            request.Passcode.Or(before.Passcode) ?? before.Passcode,
            request.SignUp.Or(before.SignUp) ?? before.SignUp,
            now);
        var oldFields = before.Fields();
        var newFields = after.Fields();
        var changed = oldFields.Zip(newFields).Where(pair => pair.First.Value != pair.Second.Value).Select(pair => pair.First.Name).ToList();
        if (changed.Count == 0)
        {
            // Nothing changes: nothing to write, and a retry with the same key answers the same.
            await idempotency.MarkCommittedAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
            return TypedResults.Ok(SignInMethodsBody.From(before));
        }

        await SignInMethodsStore.SaveAsync(connection, transaction, projectId, after, cancellationToken).ConfigureAwait(false);
        var names = changed.ToHashSet(StringComparer.Ordinal);
        var oldChanged = oldFields.Where(f => names.Contains(f.Name)).Select(f => (f.Name, (object?)f.Value)).ToList();
        var newChanged = newFields.Where(f => names.Contains(f.Name)).Select(f => (f.Name, (object?)f.Value)).ToList();
        await outbox.WriteAsync(connection, transaction, SignInMethodsUpdated.Definition, organizationId, projectId, null,
            new SignInMethodsUpdated(projectId, changed, Elements(oldChanged), Elements(newChanged)), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(SignInMethodsUpdated.Type, "sign_in_methods", projectId.ToString(),
            AuditDiff.Of(oldChanged, newChanged), organizationId, projectId, now), cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            cache.Drop(projectId);
            var list = string.Join(", ", changed);
            LogUpdated(logger, projectId, list);
        }

        return TypedResults.Ok(SignInMethodsBody.From(after));
    }

    private static void Refuse(Optional<bool?> value, string field, List<FieldError> errors)
    {
        if (value.HasValue && value.Value is null)
        {
            errors.Add(new FieldError("body", field, "invalid_type", $"{field} is true or false."));
        }
    }

    private static Dictionary<string, JsonElement> Elements(IEnumerable<(string Name, object? Value)> fields) =>
        fields.ToDictionary(f => f.Name, f => Flag((bool)f.Value!), StringComparer.Ordinal);

    private static JsonElement Flag(bool value)
    {
        using var document = JsonDocument.Parse(value ? "true" : "false");
        return document.RootElement.Clone();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Changed the sign in methods of the project {ProjectId}: {Changed}")]
    private static partial void LogUpdated(ILogger logger, ProjectId projectId, string changed);
}
