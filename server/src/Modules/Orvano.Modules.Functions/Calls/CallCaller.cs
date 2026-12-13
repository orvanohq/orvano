using System.Text;
using Orvano.Contracts;
using Orvano.Infrastructure.Permissions;
using Orvano.Modules.Functions.CallKeys;
using Orvano.Wire;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Functions.Calls;

/// <summary>
/// How a call came in (spec 0062): <c>http</c> on <c>/fn</c>, <c>call</c> on <c>function.invoke</c>; spec 0064 adds <c>event</c>
/// and <c>cron</c> for triggered calls.
/// </summary>
internal enum CallTrigger
{
    Http,

    Call,

    Event,

    Cron,
}

/// <summary>
/// Who is calling a function (spec 0062, AC-3): the type and ID <c>Orvano-Caller</c> and the run record carry, the
/// <see cref="PermissionCaller"/> the invoke rule is matched with, and for a user the token the function may call the API with.
/// </summary>
internal sealed record CallCaller(string Type, Guid? Id, PermissionCaller Permission, Guid? UserId, IReadOnlyList<string> Labels, string? UserToken, FunctionKey? Key)
{
    public static CallCaller Guest { get; } = new("guest", null, PermissionCaller.Guest, null, [], null, null);

    /// <summary>
    /// A triggered call (spec 0064, AC-10): the caller <c>system</c>, with no ID or user, which passes no invoke rule, at the given
    /// depth and under the given parent run (an event a function key wrote), else depth 1 and no parent.
    /// </summary>
    public static CallCaller System(int depth, RunId? parentRunId) =>
        new("system", null, new PermissionCaller(CallerKind.ApiKey, null, [], Bypass: true), null, [], null, null)
        {
            ChainDepth = depth,
            ChainParent = parentRunId,
        };

    /// <summary>The caller a passed credential gives. <paramref name="token"/> is the bearer, kept only for a user.</summary>
    public static CallCaller From(CheckedCredential credential, string token, FunctionKey? key)
    {
        ArgumentNullException.ThrowIfNull(credential);
        var actor = credential.Actor;
        var userId = credential.UserId?.Value;
        var permission = PermissionCaller.For(actor.Type, userId, credential.Labels, credential.Scopes);

        // Spec 0062, AC-9: an agent without admin is matched as a guest.
        if (actor.Type == ActorType.Agent && !permission.Bypass)
        {
            permission = PermissionCaller.Guest;
        }

        return new CallCaller(actor.Type.ToName(), actor.Id, permission, userId, credential.Labels, actor.Type == ActorType.User ? token : null, key);
    }

    /// <summary>The depth a triggered call was given (spec 0064, AC-10), or null.</summary>
    public int? ChainDepth { get; init; }

    /// <summary>The run whose key wrote the event a triggered call answers (spec 0064, AC-10), or null.</summary>
    public RunId? ChainParent { get; init; }

    /// <summary>The call's depth (spec 0062, AC-8): a triggered call's own, else one past its key's, or 1.</summary>
    public int Depth => ChainDepth ?? (Key is { } key ? key.Depth + 1 : 1);

    /// <summary>The run recorded as <c>parent_run_id</c>: a triggered call's chain parent, else the calling key's run.</summary>
    public RunId? ParentRunId => ChainParent ?? Key?.RunId;

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Type = ").Append(Type).Append(", Id = ").Append(Id);
        return true;
    }
}

/// <summary>The trigger names the headers and the run record use.</summary>
internal static class CallTriggers
{
    public static string Name(CallTrigger trigger) => trigger switch
    {
        CallTrigger.Http => "http",
        CallTrigger.Call => "call",
        CallTrigger.Event => "event",
        _ => "cron",
    };
}
