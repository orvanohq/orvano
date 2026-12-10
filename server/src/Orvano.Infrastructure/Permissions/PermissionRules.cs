namespace Orvano.Infrastructure.Permissions;

/// <summary>
/// The four principal lists of one resource (a table now, a bucket later), each normalized: no repeats, in the stored
/// order of <see cref="Principal.CompareTo"/>. An empty list allows nothing. The <c>Can…</c> methods answer exactly as
/// the compiled policies and the owner guard do (spec 0030, "Evaluator"); <c>PermissionEquivalenceTests</c> holds them
/// to it. A bypass caller may do everything.
/// </summary>
public sealed class PermissionRules
{
    private PermissionRules(IReadOnlyList<Principal> read, IReadOnlyList<Principal> create, IReadOnlyList<Principal> update, IReadOnlyList<Principal> delete)
    {
        Read = read;
        Create = create;
        Update = update;
        Delete = delete;
    }

    /// <summary>No rule at all: nothing is allowed under rules.</summary>
    public static PermissionRules Empty { get; } = new([], [], [], []);

    /// <summary>Who may read.</summary>
    public IReadOnlyList<Principal> Read { get; }

    /// <summary>Who may create.</summary>
    public IReadOnlyList<Principal> Create { get; }

    /// <summary>Who may update (and must also read).</summary>
    public IReadOnlyList<Principal> Update { get; }

    /// <summary>Who may delete (and must also read).</summary>
    public IReadOnlyList<Principal> Delete { get; }

    /// <summary>Builds rules from principals, dropping repeats and sorting each list.</summary>
    public static PermissionRules Of(IEnumerable<Principal> read, IEnumerable<Principal> create, IEnumerable<Principal> update, IEnumerable<Principal> delete) =>
        new(Normalize(read), Normalize(create), Normalize(update), Normalize(delete));

    /// <summary>
    /// Builds rules from stored text, which was checked when it was written. Throws when a stored entry no longer parses,
    /// so a damaged document fails closed instead of opening a table.
    /// </summary>
    public static PermissionRules Parse(IEnumerable<string> read, IEnumerable<string> create, IEnumerable<string> update, IEnumerable<string> delete) =>
        Of(ParseAll(read), ParseAll(create), ParseAll(update), ParseAll(delete));

    /// <summary>One action's list.</summary>
    public IReadOnlyList<Principal> For(PermissionAction action) => action switch
    {
        PermissionAction.Read => Read,
        PermissionAction.Create => Create,
        PermissionAction.Update => Update,
        PermissionAction.Delete => Delete,
        _ => throw new ArgumentOutOfRangeException(nameof(action), action, "Unknown action."),
    };

    /// <summary>Whether <paramref name="caller"/> may read a row owned by <paramref name="owner"/>.</summary>
    public bool CanRead(PermissionCaller caller, Guid? owner)
    {
        ArgumentNullException.ThrowIfNull(caller);
        return caller.Bypass || Matches(Read, caller, owner);
    }

    /// <summary>Whether <paramref name="caller"/> may create a row owned by <paramref name="newOwner"/>.</summary>
    public bool CanCreate(PermissionCaller caller, Guid? newOwner)
    {
        ArgumentNullException.ThrowIfNull(caller);
        return caller.Bypass || (Matches(Create, caller, newOwner) && (newOwner is null || newOwner == caller.UserId));
    }

    /// <summary>
    /// Whether <paramref name="caller"/> may update a row owned by <paramref name="oldOwner"/> so that it is owned by
    /// <paramref name="newOwner"/>: update and read on the old row (<c>USING</c>), an unchanged owner (the guard) and
    /// update on the new row (<c>WITH CHECK</c>).
    /// </summary>
    public bool CanUpdate(PermissionCaller caller, Guid? oldOwner, Guid? newOwner)
    {
        ArgumentNullException.ThrowIfNull(caller);
        return caller.Bypass
            || (Matches(Update, caller, oldOwner) && Matches(Read, caller, oldOwner) && newOwner == oldOwner && Matches(Update, caller, newOwner));
    }

    /// <summary>Whether <paramref name="caller"/> may delete a row owned by <paramref name="owner"/>.</summary>
    public bool CanDelete(PermissionCaller caller, Guid? owner)
    {
        ArgumentNullException.ThrowIfNull(caller);
        return caller.Bypass || (Matches(Delete, caller, owner) && Matches(Read, caller, owner));
    }

    /// <summary>
    /// Whether no principal in any of the four lists can match <paramref name="caller"/>, for any owner: the resource
    /// looks missing (spec 0032, AC-25; spec 0043, AC-5). A row's or file's owner is the caller, nobody or another
    /// user, so trying those three owners covers every one the resource can hold. A bypass caller is never closed out.
    /// </summary>
    public bool IsClosedTo(PermissionCaller caller)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (caller.Bypass)
        {
            return false;
        }

        var owners = OwnersFor(caller);
        return !new[] { Read, Create, Update, Delete }.Any(list => list.Any(p => owners.Any(o => p.Matches(caller, o))));
    }

    /// <summary>Whether the rules can ever let <paramref name="caller"/> take <paramref name="action"/> on some row or file.</summary>
    public bool CanEver(PermissionCaller caller, PermissionAction action)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (caller.Bypass)
        {
            return true;
        }

        var owners = OwnersFor(caller);
        return action switch
        {
            PermissionAction.Read => owners.Any(o => CanRead(caller, o)),
            PermissionAction.Create => CanCreate(caller, caller.UserId),
            PermissionAction.Update => owners.Any(o => CanUpdate(caller, o, o)),
            PermissionAction.Delete => owners.Any(o => CanDelete(caller, o)),
            _ => false,
        };
    }

    // The three owners a row can have as seen by the caller: the caller, nobody and someone else.
    private static Guid?[] OwnersFor(PermissionCaller caller)
    {
        var other = Guid.CreateVersion7();
        return caller.UserId is { } self ? [self, null, other] : [null, other];
    }

    private static bool Matches(IReadOnlyList<Principal> list, PermissionCaller caller, Guid? owner) => list.Any(p => p.Matches(caller, owner));

    private static List<Principal> Normalize(IEnumerable<Principal> principals)
    {
        ArgumentNullException.ThrowIfNull(principals);
        var list = principals.Distinct().ToList();
        list.Sort();
        return list;
    }

    private static IEnumerable<Principal> ParseAll(IEnumerable<string> texts)
    {
        ArgumentNullException.ThrowIfNull(texts);
        foreach (var text in texts)
        {
            if (!Principal.TryParse(text, out var principal, out var error))
            {
                throw new InvalidOperationException("A stored permission rule does not parse: " + error);
            }

            yield return principal;
        }
    }
}
