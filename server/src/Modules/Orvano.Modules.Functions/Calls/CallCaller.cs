using System.Text;
using Orvano.Contracts;
using Orvano.Infrastructure.Permissions;
using Orvano.Modules.Functions.CallKeys;
using Orvano.Wire;

namespace Orvano.Modules.Functions.Calls;

/// <summary>How a call came in (spec 0062): <c>http</c> on <c>/fn</c>, <c>call</c> on <c>function.invoke</c>.</summary>
internal enum CallTrigger
{
    Http,

    Call,
}

/// <summary>
/// Who is calling a function (spec 0062, AC-3): the type and ID <c>Orvano-Caller</c> and the run record carry, the
/// <see cref="PermissionCaller"/> the invoke rule is matched with, and for a user the token the function may call the API with.
/// </summary>
internal sealed record CallCaller(string Type, Guid? Id, PermissionCaller Permission, Guid? UserId, IReadOnlyList<string> Labels, string? UserToken, FunctionKey? Key)
{
    public static CallCaller Guest { get; } = new("guest", null, PermissionCaller.Guest, null, [], null, null);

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

    /// <summary>The call's depth (spec 0062, AC-8): one past its key's, or 1.</summary>
    public int Depth => Key is { } key ? key.Depth + 1 : 1;

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Type = ").Append(Type).Append(", Id = ").Append(Id);
        return true;
    }
}

/// <summary>The trigger names the headers and the run record use.</summary>
internal static class CallTriggers
{
    public static string Name(CallTrigger trigger) => trigger == CallTrigger.Http ? "http" : "call";
}
