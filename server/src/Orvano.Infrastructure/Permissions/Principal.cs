using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;
using Orvano.Contracts;
using Orvano.Wire;
using Orvano.Wire.Ids;

namespace Orvano.Infrastructure.Permissions;

/// <summary>The actions a permission rule governs (spec 0030).</summary>
public enum PermissionAction
{
    /// <summary>Read a row or a file.</summary>
    Read,

    /// <summary>Create a row or a file.</summary>
    Create,

    /// <summary>Change a row or a file.</summary>
    Update,

    /// <summary>Delete a row or a file.</summary>
    Delete,
}

/// <summary>The kinds of principal a rule may name, in their stored order (spec 0030, AC-2).</summary>
public enum PrincipalKind
{
    /// <summary><c>any</c>: every caller.</summary>
    Any,

    /// <summary><c>guests</c>: a caller with no app user.</summary>
    Guests,

    /// <summary><c>users</c>: any signed in app user.</summary>
    Users,

    /// <summary><c>owner</c>: the user whose ID equals the row's <c>owner_id</c>.</summary>
    Owner,

    /// <summary><c>user:&lt;id&gt;</c>: one user.</summary>
    User,

    /// <summary><c>label:&lt;label&gt;</c>: a user holding the label now.</summary>
    Label,
}

/// <summary>
/// One principal of a permission rule (spec 0030, AC-2): <c>any</c>, <c>guests</c>, <c>users</c>, <c>owner</c>,
/// <c>user:usr_…</c> or <c>label:&lt;label&gt;</c>. Parsed only from text that passed <see cref="TryParse"/>, so a
/// user ID is a real <see cref="UserId"/> and a label matches spec 0027's format; neither can hold a quote.
/// </summary>
public readonly partial record struct Principal : IComparable<Principal>
{
    /// <summary>The most principals one action's list holds.</summary>
    public const int MaxPerList = 50;

    private Principal(PrincipalKind kind, UserId? user, string? label)
    {
        Kind = kind;
        User = user;
        Label = label;
    }

    /// <summary>The kind.</summary>
    public PrincipalKind Kind { get; }

    /// <summary>The user of a <see cref="PrincipalKind.User"/> principal.</summary>
    public UserId? User { get; }

    /// <summary>The label of a <see cref="PrincipalKind.Label"/> principal.</summary>
    public string? Label { get; }

    /// <summary>Parses one principal, or says why it is not one.</summary>
    public static bool TryParse(string? text, out Principal principal, [NotNullWhen(false)] out string? error)
    {
        principal = default;
        error = null;
        switch (text)
        {
            case null:
                error = "A principal cannot be null.";
                return false;
            case "any":
                principal = new Principal(PrincipalKind.Any, null, null);
                return true;
            case "guests":
                principal = new Principal(PrincipalKind.Guests, null, null);
                return true;
            case "users":
                principal = new Principal(PrincipalKind.Users, null, null);
                return true;
            case "owner":
                principal = new Principal(PrincipalKind.Owner, null, null);
                return true;
        }

        if (text.StartsWith("user:", StringComparison.Ordinal))
        {
            // Only the canonical (lowercase) form, so the stored text always equals what was sent.
            var id = text["user:".Length..];
            if (OrvanoId.TryParse<UserId>(id, out var user, out _) && string.Equals(user.ToString(), id, StringComparison.Ordinal))
            {
                principal = new Principal(PrincipalKind.User, user, null);
                return true;
            }

            error = $"'{Shorten(text)}' does not name a user. Use user:usr_ followed by the user's ID.";
            return false;
        }

        if (text.StartsWith("label:", StringComparison.Ordinal))
        {
            var label = text["label:".Length..];
            if (LabelPattern().IsMatch(label))
            {
                principal = new Principal(PrincipalKind.Label, null, label);
                return true;
            }

            error = $"'{Shorten(text)}' is not a label rule. A label is 1 to 36 lowercase letters, digits, _ and -, starting with a letter or digit.";
            return false;
        }

        error = $"'{Shorten(text)}' is not a principal. Use any, guests, users, owner, user:<user id> or label:<label>.";
        return false;
    }

    /// <summary>Whether <paramref name="label"/> is a label in spec 0027's format.</summary>
    public static bool IsLabel(string? label) => label is not null && LabelPattern().IsMatch(label);

    /// <summary>The principal as stored and answered.</summary>
    public override string ToString() => Kind switch
    {
        PrincipalKind.Any => "any",
        PrincipalKind.Guests => "guests",
        PrincipalKind.Users => "users",
        PrincipalKind.Owner => "owner",
        PrincipalKind.User => "user:" + User!.Value.ToString(),
        PrincipalKind.Label => "label:" + Label,
        _ => throw new InvalidOperationException($"Unknown principal kind {Kind}."),
    };

    /// <summary>The stored order: by kind, then <c>user:</c> and <c>label:</c> entries by their text (ordinal).</summary>
    public int CompareTo(Principal other)
    {
        var byKind = Kind.CompareTo(other.Kind);
        return byKind != 0 ? byKind : string.CompareOrdinal(ToString(), other.ToString());
    }

    /// <summary>Whether this principal matches <paramref name="caller"/> on a row owned by <paramref name="owner"/>.</summary>
    public bool Matches(PermissionCaller caller, Guid? owner)
    {
        ArgumentNullException.ThrowIfNull(caller);
        return Kind switch
        {
            PrincipalKind.Any => true,
            PrincipalKind.Guests => caller.UserId is null,
            PrincipalKind.Users => caller.UserId is not null,
            PrincipalKind.Owner => owner is { } o && caller.UserId == o,
            PrincipalKind.User => caller.UserId == User!.Value.Value,
            PrincipalKind.Label => caller.UserId is not null && caller.Labels.Contains(Label!, StringComparer.Ordinal),
            _ => false,
        };
    }

    public static bool operator <(Principal left, Principal right) => left.CompareTo(right) < 0;

    public static bool operator <=(Principal left, Principal right) => left.CompareTo(right) <= 0;

    public static bool operator >(Principal left, Principal right) => left.CompareTo(right) > 0;

    public static bool operator >=(Principal left, Principal right) => left.CompareTo(right) >= 0;

    private static string Shorten(string text) => text.Length <= 80 ? text : string.Concat(text.AsSpan(0, 80), "…");

    // Spec 0027's label format, kept equal to Auth's UserLabels by PermissionUnitTests.
    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,35}\\z", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex LabelPattern();
}

/// <summary>How a caller relates to permission rules (spec 0030, AC-7).</summary>
public enum CallerKind
{
    /// <summary>A signed in app user, under rules.</summary>
    User,

    /// <summary>No credential, under rules.</summary>
    Guest,

    /// <summary>An agent token, under rules unless it holds <c>admin</c>.</summary>
    Agent,

    /// <summary>A server key, which bypasses rules.</summary>
    ApiKey,

    /// <summary>A project member (console account), which bypasses rules.</summary>
    Account,
}

/// <summary>
/// The caller as the permission engine sees it: the user it acts as (none for guests, agents, keys and members), that
/// user's labels read with the session (spec 0027), and whether it bypasses rules.
/// </summary>
/// <param name="Kind">The kind of caller.</param>
/// <param name="UserId">The app user's UUID, or <see langword="null"/>.</param>
/// <param name="Labels">The user's labels, sorted; empty for any other caller.</param>
/// <param name="Bypass">Whether rules do not apply (keys, members, agents with <c>admin</c>).</param>
public sealed record PermissionCaller(CallerKind Kind, Guid? UserId, IReadOnlyList<string> Labels, bool Bypass)
{
    /// <summary>A guest: no credential, under rules.</summary>
    public static PermissionCaller Guest { get; } = new(CallerKind.Guest, null, [], Bypass: false);

    /// <summary>
    /// The one bypass decision for a credential caller (spec 0042), shared by <c>CallerDatabase</c> and realtime: a user is
    /// under rules with its labels, an agent bypasses only with the <c>admin</c> scope, a key and a function key (spec 0062) always bypass. A console
    /// account is decided by its endpoint's surface, so it is not handled here.
    /// </summary>
    /// <param name="actorType">The caller's actor type: <c>user</c>, <c>agent</c>, <c>api_key</c> or <c>function</c>.</param>
    /// <param name="userId">The user's UUID, for a user.</param>
    /// <param name="labels">The user's labels, read with the session.</param>
    /// <param name="scopes">The credential's full scope list.</param>
    public static PermissionCaller For(ActorType actorType, Guid? userId, IReadOnlyList<string> labels, IEnumerable<string>? scopes) => actorType switch
    {
        ActorType.User => new PermissionCaller(CallerKind.User, userId ?? throw new ArgumentException("A user caller needs its ID.", nameof(userId)), labels, Bypass: false),
        ActorType.Agent => new PermissionCaller(CallerKind.Agent, null, [], Bypass: scopes?.Contains(PermissionScopes.Admin, StringComparer.Ordinal) == true),
        // Spec 0062, AC-7: a function key runs exactly as a server key does.
        ActorType.ApiKey or ActorType.Function => new PermissionCaller(CallerKind.ApiKey, null, [], Bypass: true),
        _ => throw new ArgumentOutOfRangeException(nameof(actorType), actorType, "Only a user, an agent, a key or a function key has a credential caller."),
    };

    /// <summary>The metric and log name of <see cref="Kind"/>.</summary>
    public string KindName => Kind switch
    {
        CallerKind.User => "user",
        CallerKind.Guest => "guest",
        CallerKind.Agent => "agent",
        CallerKind.ApiKey => "api_key",
        CallerKind.Account => "account",
        _ => Kind.ToString().ToLower(CultureInfo.InvariantCulture),
    };

    /// <summary>The caller facts another module decides with (spec 0051): the same kind, user, labels and bypass.</summary>
    public RulesCaller ToRulesCaller() => new(
        Kind switch
        {
            CallerKind.User => RulesCallerKind.User,
            CallerKind.Guest => RulesCallerKind.Guest,
            CallerKind.Agent => RulesCallerKind.Agent,
            CallerKind.ApiKey => RulesCallerKind.ApiKey,
            CallerKind.Account => RulesCallerKind.Account,
            _ => throw new InvalidOperationException($"Unknown caller kind {Kind}."),
        },
        UserId is { } user ? Wire.Ids.UserId.From(user) : null,
        [.. Labels],
        Bypass);

    /// <summary>The caller another module handed over as <see cref="RulesCaller"/> (spec 0051), exactly as it was.</summary>
    public static PermissionCaller From(RulesCaller caller)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var kind = caller.Kind switch
        {
            RulesCallerKind.User => CallerKind.User,
            RulesCallerKind.Guest => CallerKind.Guest,
            RulesCallerKind.Agent => CallerKind.Agent,
            RulesCallerKind.ApiKey => CallerKind.ApiKey,
            RulesCallerKind.Account => CallerKind.Account,
            _ => throw new ArgumentOutOfRangeException(nameof(caller), caller.Kind, "Unknown caller kind."),
        };
        if (kind == CallerKind.User && caller.UserId is null)
        {
            throw new ArgumentException("A user caller needs its ID.", nameof(caller));
        }

        return new PermissionCaller(kind, caller.UserId?.Value, [.. caller.Labels], caller.Bypass);
    }
}

/// <summary>Scope names the permission engine reads that are not in <c>ApiScopes.All</c>.</summary>
public static class PermissionScopes
{
    /// <summary>The agent token scope that bypasses rules (feature 38 issues it).</summary>
    public const string Admin = "admin";
}
