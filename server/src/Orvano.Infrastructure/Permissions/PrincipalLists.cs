using Orvano.Wire.Errors;

namespace Orvano.Infrastructure.Permissions;

/// <summary>
/// Checks four optional principal lists sent in a request body and merges them into a resource's current rules
/// (spec 0043, AC-2, with spec 0030's shape rules): a left out or <see langword="null"/> list keeps that action's
/// current list, <c>[]</c> empties it. Every principal must parse, none may repeat, a list holds at most
/// <see cref="Principal.MaxPerList"/>, and final rules that let someone update or delete must let someone read.
/// </summary>
public static class PrincipalLists
{
    /// <summary>
    /// Merges the sent lists into <paramref name="current"/>, adding a <see cref="FieldError"/> for each failure to
    /// <paramref name="errors"/> with fields named from <paramref name="path"/> (such as <c>rules.read[1]</c>).
    /// Answers the merged rules, or <see langword="null"/> when any error was added.
    /// </summary>
    /// <param name="current">The rules before the change (<see cref="PermissionRules.Empty"/> on create).</param>
    /// <param name="read">The sent read list, or <see langword="null"/> to keep the current one.</param>
    /// <param name="create">The sent create list, or <see langword="null"/>.</param>
    /// <param name="update">The sent update list, or <see langword="null"/>.</param>
    /// <param name="delete">The sent delete list, or <see langword="null"/>.</param>
    /// <param name="path">The body field that holds the lists, such as <c>rules</c>.</param>
    /// <param name="errors">Collects every failure at once.</param>
    public static PermissionRules? Merge(PermissionRules current, IReadOnlyList<string?>? read, IReadOnlyList<string?>? create,
        IReadOnlyList<string?>? update, IReadOnlyList<string?>? delete, string path, List<FieldError> errors)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(errors);
        var before = errors.Count;
        var readList = Check(read, current.Read, path + ".read", errors);
        var createList = Check(create, current.Create, path + ".create", errors);
        var updateList = Check(update, current.Update, path + ".update", errors);
        var deleteList = Check(delete, current.Delete, path + ".delete", errors);
        if (errors.Count > before)
        {
            return null;
        }

        var merged = PermissionRules.Of(readList, createList, updateList, deleteList);
        if (merged.Read.Count == 0)
        {
            foreach (var (name, list) in new[] { ("update", merged.Update), ("delete", merged.Delete) })
            {
                if (list.Count > 0)
                {
                    errors.Add(new FieldError("body", $"{path}.{name}", "needs_read",
                        $"Nobody may read, so nobody can {name} either: {name} also needs read. Add the same principals to read, or empty {name}."));
                }
            }
        }

        return errors.Count > before ? null : merged;
    }

    /// <summary>Whether two rule sets hold the same normalized lists.</summary>
    public static bool AreEqual(PermissionRules left, PermissionRules right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        return left.Read.SequenceEqual(right.Read) && left.Create.SequenceEqual(right.Create)
            && left.Update.SequenceEqual(right.Update) && left.Delete.SequenceEqual(right.Delete);
    }

    /// <summary>The four lists as stored and answered, in the normalized order.</summary>
    public static string[] Texts(IReadOnlyList<Principal> list)
    {
        ArgumentNullException.ThrowIfNull(list);
        return [.. list.Select(p => p.ToString())];
    }

    private static IReadOnlyList<Principal> Check(IReadOnlyList<string?>? sent, IReadOnlyList<Principal> current, string field, List<FieldError> errors)
    {
        if (sent is null)
        {
            return current;
        }

        if (sent.Count > Principal.MaxPerList)
        {
            errors.Add(new FieldError("body", field, "too_long", $"A rule lists at most {Principal.MaxPerList} principals."));
            return [];
        }

        var seen = new HashSet<Principal>();
        var list = new List<Principal>(sent.Count);
        for (var i = 0; i < sent.Count; i++)
        {
            if (!Principal.TryParse(sent[i], out var principal, out var error))
            {
                errors.Add(new FieldError("body", $"{field}[{i}]", "invalid_value", error));
            }
            else if (!seen.Add(principal))
            {
                errors.Add(new FieldError("body", $"{field}[{i}]", "duplicate", $"The principal '{principal}' is listed twice."));
            }
            else
            {
                list.Add(principal);
            }
        }

        return list;
    }
}
