using System.Text;

namespace Orvano.Wire.Sandbox;

/// <summary>
/// The path rules of a function's source (spec 0053, AC-5; spec 0055, AC-6), shared by <c>orvano</c>'s upload check and
/// the executor's tar check so both refuse exactly the same archives. One instance follows one archive: it counts the
/// entries, remembers every path and its kind, and answers which parent folders a writer must add for an entry.
/// </summary>
/// <param name="maxEntries">How many entries the archive may hold.</param>
public sealed class SourcePaths(int maxEntries)
{
    /// <summary>The longest path, in UTF-8 bytes.</summary>
    public const int MaxPathBytes = 1024;

    private enum Kind
    {
        File,
        Folder,
        ImpliedFolder,
        Link,
    }

    private readonly Dictionary<string, Kind> _kinds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _links = new(StringComparer.Ordinal);
    private int _count;

    /// <summary>How many entries were counted.</summary>
    public int Count => _count;

    /// <summary>
    /// Counts one entry of the archive, whatever its kind, before it is checked.
    /// </summary>
    /// <exception cref="SourcePathException">The archive has more than the allowed entries.</exception>
    public void CountEntry()
    {
        if (++_count > maxEntries)
        {
            throw new SourcePathException($"the archive has more than {maxEntries} entries");
        }
    }

    /// <summary>
    /// Takes a folder entry. Answers the parent folders not seen yet, in order, and whether the folder itself is new
    /// (false for the root and for a folder an earlier entry implied, which the writer then leaves as it is).
    /// </summary>
    /// <exception cref="SourcePathException">The path breaks a rule.</exception>
    public (IReadOnlyList<string> Parents, bool IsNew) AddFolder(string path)
    {
        if (path.Length == 0)
        {
            return ([], false);
        }

        if (_kinds.TryGetValue(path, out var kind))
        {
            return kind == Kind.ImpliedFolder
                ? ([], false)
                : throw new SourcePathException(kind == Kind.Folder ? "the archive holds the same path twice" : "a path is both a file and a folder");
        }

        var parents = Parents(path);
        _kinds[path] = Kind.Folder;
        return (parents, true);
    }

    /// <summary>Takes a regular file entry and answers the parent folders not seen yet, in order.</summary>
    /// <exception cref="SourcePathException">The path breaks a rule.</exception>
    public IReadOnlyList<string> AddFile(string path)
    {
        Claim(path);
        var parents = Parents(path);
        _kinds[path] = Kind.File;
        return parents;
    }

    /// <summary>Takes a symbolic link entry and answers the parent folders not seen yet, in order.</summary>
    /// <exception cref="SourcePathException">The path or the target breaks a rule.</exception>
    public IReadOnlyList<string> AddLink(string path, string target)
    {
        Claim(path);
        if (!LinkStaysInside(path, target))
        {
            throw new SourcePathException("a symbolic link points outside the folder or to an absolute path");
        }

        var parents = Parents(path);
        _kinds[path] = Kind.Link;
        _links[path] = target;
        return parents;
    }

    /// <summary>
    /// Checks what only the whole archive shows: a link whose target passes through another link could leave the
    /// folder once both exist, so no segment of a target may be a link.
    /// </summary>
    /// <exception cref="SourcePathException">A link points through another link.</exception>
    public void Finish()
    {
        foreach (var (path, target) in _links)
        {
            if (TargetCrossesLink(path, target))
            {
                throw new SourcePathException("a symbolic link points through another symbolic link");
            }
        }
    }

    /// <summary>
    /// The path relative to the folder with no leading <c>./</c> and no trailing <c>/</c> (empty for the folder
    /// itself), or null when it is absolute, has a <c>..</c>, <c>.</c> or empty segment, a backslash, a NUL or other
    /// control character, or is longer than <see cref="MaxPathBytes"/>.
    /// </summary>
    public static string? Clean(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.StartsWith('/') || HasBadCharacter(name) || Encoding.UTF8.GetByteCount(name) > MaxPathBytes)
        {
            return null;
        }

        var path = name;
        while (path.StartsWith("./", StringComparison.Ordinal))
        {
            path = path[2..];
        }

        path = path.TrimEnd('/');
        if (path is "." or "")
        {
            return "";
        }

        return path.Split('/').Any(p => p is "" or "." or "..") ? null : path;
    }

    /// <summary>Whether a relative link at <paramref name="path"/> to <paramref name="target"/> resolves inside the folder.</summary>
    public static bool LinkStaysInside(string path, string? target)
    {
        if (string.IsNullOrEmpty(target) || target.StartsWith('/') || HasBadCharacter(target) || Encoding.UTF8.GetByteCount(target) > MaxPathBytes)
        {
            return false;
        }

        var depth = new List<string>(path.Split('/').SkipLast(1));
        foreach (var part in target.Split('/'))
        {
            switch (part)
            {
                case "" or ".":
                    continue;
                case "..":
                    if (depth.Count == 0)
                    {
                        return false;
                    }

                    depth.RemoveAt(depth.Count - 1);
                    break;
                default:
                    depth.Add(part);
                    break;
            }
        }

        return true;
    }

    private static bool HasBadCharacter(string text)
    {
        foreach (var c in text)
        {
            if (c is '\\' or '\u007f' || c < ' ')
            {
                return true;
            }
        }

        return false;
    }

    private void Claim(string path)
    {
        if (path.Length == 0)
        {
            throw new SourcePathException("a file or link has the folder's own path");
        }

        if (_kinds.TryGetValue(path, out var kind))
        {
            throw new SourcePathException(kind is Kind.Folder or Kind.ImpliedFolder ? "a path is both a file and a folder" : "the archive holds the same path twice");
        }
    }

    /// <summary>Checks every parent of <paramref name="path"/> and records the ones not seen yet as implied folders.</summary>
    private List<string> Parents(string path)
    {
        var added = new List<string>();
        var end = path.IndexOf('/', StringComparison.Ordinal);
        while (end > 0)
        {
            var parent = path[..end];
            if (_kinds.TryGetValue(parent, out var kind))
            {
                switch (kind)
                {
                    case Kind.Link:
                        throw new SourcePathException("an entry lies under a symbolic link");
                    case Kind.File:
                        throw new SourcePathException("a path is both a file and a folder");
                }
            }
            else
            {
                _kinds[parent] = Kind.ImpliedFolder;
                added.Add(parent);
            }

            end = path.IndexOf('/', end + 1);
        }

        return added;
    }

    private bool TargetCrossesLink(string path, string target)
    {
        var depth = new List<string>(path.Split('/').SkipLast(1));
        var segments = target.Split('/').Where(p => p is not ("" or ".")).ToList();
        for (var i = 0; i < segments.Count; i++)
        {
            if (segments[i] == "..")
            {
                depth.RemoveAt(depth.Count - 1);
                continue;
            }

            depth.Add(segments[i]);
            if (i < segments.Count - 1 && _links.ContainsKey(string.Join('/', depth)))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>A source archive breaks a path rule; the message names the rule.</summary>
/// <param name="reason">The rule broken, in plain words.</param>
public sealed class SourcePathException(string reason) : Exception(reason);
