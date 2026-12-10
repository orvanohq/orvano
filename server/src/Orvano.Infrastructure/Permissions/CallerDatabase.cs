using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Tenancy;
using Orvano.Wire;
using Orvano.Wire.Api;
using Orvano.Wire.Ids;

namespace Orvano.Infrastructure.Permissions;

/// <summary>
/// The one way a request opens tenant SQL for its caller (spec 0030, AC-7): it picks the project role (rules or bypass)
/// and the claims, so no handler decides access or writes claims itself. Scoped to the request.
/// </summary>
public interface ICallerDatabase
{
    /// <summary>
    /// The request's caller as the permission engine sees it, for checks made outside SQL with
    /// <see cref="PermissionRules"/>. Throws for a caller that may not open tenant SQL (<c>system</c>, an unknown type).
    /// </summary>
    PermissionCaller Caller { get; }

    /// <summary>
    /// The request's project, a guest's included (spec 0041): a guest has no tenant context, so a module that opens its
    /// own platform transaction for a guest sets the project wall from this.
    /// </summary>
    ProjectId Project { get; }

    /// <summary>
    /// Opens a tenant transaction in the request's project for the caller: app users, guests and agents without
    /// <c>admin</c> under rules, keys, project members and agents with <c>admin</c> with bypass. Throws
    /// <see cref="InvalidOperationException"/> when the request has no resolved project or a caller that may not run
    /// tenant SQL, and lets <see cref="ProjectNotProvisionedException"/> through (answer it as <c>project.not_found</c>).
    /// </summary>
    Task<TenantTransaction> BeginAsync(CancellationToken cancellationToken);
}

internal sealed class CallerDatabase(
    TenantContextHolder tenant,
    ITenantDatabase database,
    IHttpContextAccessor http,
    IServiceProvider services,
    PermissionsMetrics metrics) : ICallerDatabase
{
    private (PermissionCaller Caller, ProjectId Project)? _resolved;

    public PermissionCaller Caller => Resolve().Caller;

    public ProjectId Project => Resolve().Project;

    public async Task<TenantTransaction> BeginAsync(CancellationToken cancellationToken)
    {
        var (caller, project) = Resolve();
        var transaction = await database.BeginAsync(project, caller.Bypass ? TenantAccess.Bypass : TenantAccess.Rules, CallerClaims.Of(caller), cancellationToken)
            .ConfigureAwait(false);
        metrics.Began(caller.Bypass, caller.KindName);
        return transaction;
    }

    private (PermissionCaller Caller, ProjectId Project) Resolve() => _resolved ??= ResolveOnce();

    private (PermissionCaller Caller, ProjectId Project) ResolveOnce()
    {
        var context = http.HttpContext;
        if (!tenant.IsSet)
        {
            var guestProject = context?.Features.Get<AnonymousProject>()
                ?? throw new InvalidOperationException("The request has no caller and no guest project. Mark the endpoint .AllowsGuests() and .RequiresProject().");
            return (new PermissionCaller(CallerKind.Guest, null, [], Bypass: false), guestProject.ProjectId);
        }

        var actor = tenant.Actor;
        var caller = actor.Type switch
        {
            ActorType.User => UserCaller(actor),
            ActorType.Agent => new PermissionCaller(CallerKind.Agent, null, [],
                Bypass: context?.CallerScopesOf()?.Contains(PermissionScopes.Admin) == true),
            ActorType.ApiKey => new PermissionCaller(CallerKind.ApiKey, null, [], Bypass: true),
            // A console session may call only management endpoints, where its role mark is the gate (spec 0030, AC-7).
            ActorType.Account when context?.GetEndpoint()?.Metadata.GetMetadata<SurfaceMetadata>()?.Surface == ApiSurface.Management =>
                new PermissionCaller(CallerKind.Account, null, [], Bypass: true),
            _ => throw new InvalidOperationException($"A {actor.Type.ToName()} caller cannot open tenant SQL through ICallerDatabase."),
        };
        var project = tenant.ProjectId
            ?? throw new InvalidOperationException("The request has no resolved project. Mark the endpoint .RequiresProject().");
        return (caller, project);
    }

    private PermissionCaller UserCaller(Actor actor)
    {
        var id = actor.Id ?? throw new InvalidOperationException("A user caller has no ID.");
        var claims = services.GetService<IEndUserClaims>()?.Current;
        if (claims is null)
        {
            // A user set without a token (a test caller): no labels, which can only narrow what the rules allow.
            return new PermissionCaller(CallerKind.User, id, [], Bypass: false);
        }

        if (claims.UserId.Value != id)
        {
            throw new InvalidOperationException("The request's end user claims name another user than its caller.");
        }

        return new PermissionCaller(CallerKind.User, id, claims.Labels, Bypass: false);
    }
}
