using System.Text.Json;
using System.Text.RegularExpressions;

namespace Orvano.Executor.Guard;

internal enum GuardBodyKind
{
    None,
    CreateContainer,
    CreateNetwork,
    Connect,
    Disconnect,
    Commit,

    /// <summary>A tar passed through as it comes.</summary>
    Archive,
}

/// <summary>A request that is on the list: the target to ask Docker for and what its body must be.</summary>
internal sealed record GuardRoute(string Target, GuardBodyKind Body, GuardName? Name);

/// <summary>
/// The routes the guard knows (spec 0101, AC-12), matched on the request line as sent. A path holding <c>%</c>, <c>//</c>
/// or <c>..</c>, another API version and a query key the route does not list are all refused, so nothing is left for
/// Docker to read another way. The target is written again from the parts that were checked.
/// </summary>
internal static partial class GuardRoutes
{
    private const string Version = "/v1.44";

    private static readonly Dictionary<string, Func<string, bool>> NoQuery = [];

    private static readonly Dictionary<string, Func<string, bool>> ListQuery = new(StringComparer.Ordinal)
    {
        ["all"] = IsTrue,
        ["filters"] = IsLabelFilter,
    };

    private static readonly Dictionary<string, Func<string, bool>> InspectQuery = new(StringComparer.Ordinal) { ["size"] = IsTrue };

    private static readonly Dictionary<string, Func<string, bool>> LogQuery = new(StringComparer.Ordinal)
    {
        ["follow"] = IsTrue,
        ["stdout"] = IsTrue,
        ["stderr"] = IsTrue,
        ["timestamps"] = IsTrue,
        ["since"] = v => SinceText().IsMatch(v),
    };

    private static readonly Dictionary<string, Func<string, bool>> RemoveContainerQuery = new(StringComparer.Ordinal)
    {
        ["force"] = IsTrue,
        ["v"] = IsTrue,
    };

    private static readonly Dictionary<string, Func<string, bool>> RemoveImageQuery = new(StringComparer.Ordinal) { ["force"] = IsTrue };

    private static readonly Dictionary<string, Func<string, bool>> CreateQuery = new(StringComparer.Ordinal)
    {
        ["name"] = v => GuardName.Container(v) is not null,
    };

    private static readonly Dictionary<string, Func<string, bool>> PullQuery = new(StringComparer.Ordinal)
    {
        ["fromImage"] = v => ReferenceText().IsMatch(v),
        ["tag"] = v => TagText().IsMatch(v),
    };

    private static readonly Dictionary<string, Func<string, bool>> CommitQuery = new(StringComparer.Ordinal)
    {
        ["container"] = v => GuardName.Container(v) is { Kind: GuardNameKind.Build },
        ["repo"] = v => RepoText().IsMatch(v),
        ["tag"] = v => BuildText().IsMatch(v),
        ["pause"] = v => v is "true" or "false",
    };

    private static readonly Dictionary<string, Func<string, bool>> ArchiveQuery = new(StringComparer.Ordinal) { ["path"] = v => v == "/" };

    /// <summary>The route of a request line, or a <see cref="GuardRefusal"/>.</summary>
    public static GuardRoute Match(string method, string rawTarget)
    {
        var mark = rawTarget.IndexOf('?', StringComparison.Ordinal);
        var path = mark < 0 ? rawTarget : rawTarget[..mark];
        if (!path.StartsWith(Version + "/", StringComparison.Ordinal) || path.Contains("//", StringComparison.Ordinal)
            || path.Contains("..", StringComparison.Ordinal) || !path.All(IsPathCharacter))
        {
            throw new GuardRefusal("the path");
        }

        var rest = path[(Version.Length + 1)..];
        var query = mark < 0 ? "" : rawTarget[(mark + 1)..];
        var name = (GuardName?)null;
        var (body, allowed, required) = Find(method, rest, ref name);
        var values = Query(query, allowed);
        foreach (var key in required)
        {
            if (!values.ContainsKey(key))
            {
                throw new GuardRefusal($"the query's {key}");
            }
        }

        name ??= values.TryGetValue("name", out var created) ? GuardName.Container(created)
            : values.TryGetValue("container", out var committed) ? GuardName.Container(committed) : null;
        if (body == GuardBodyKind.Commit)
        {
            var repo = values["repo"].Split('/');
            name = name! with { Project = repo[1] == name.Instance ? repo[2] : throw new GuardRefusal("the query's repo") };
        }

        var target = path + (values.Count == 0 ? "" : "?" + string.Join('&', values.Select(v => $"{v.Key}={Uri.EscapeDataString(v.Value)}")));
        return new GuardRoute(target, body, name);
    }

    private static (GuardBodyKind Body, Dictionary<string, Func<string, bool>> Query, string[] Required) Find(string method, string path, ref GuardName? name)
    {
        switch (method, path)
        {
            case ("GET", "_ping" or "version" or "info" or "networks"):
                return (GuardBodyKind.None, NoQuery, []);
            case ("GET", "containers/json" or "images/json"):
                return (GuardBodyKind.None, ListQuery, []);
            case ("POST", "containers/create"):
                return (GuardBodyKind.CreateContainer, CreateQuery, ["name"]);
            case ("POST", "networks/create"):
                return (GuardBodyKind.CreateNetwork, NoQuery, []);
            case ("POST", "images/create"):
                return (GuardBodyKind.None, PullQuery, ["fromImage"]);
            case ("POST", "commit"):
                return (GuardBodyKind.Commit, CommitQuery, ["container", "repo", "tag"]);
        }

        if (path.StartsWith("images/", StringComparison.Ordinal))
        {
            var image = path["images/".Length..];
            if (method == "GET" && image.EndsWith("/json", StringComparison.Ordinal) && IsImage(image[..^"/json".Length]))
            {
                return (GuardBodyKind.None, NoQuery, []);
            }

            if (method == "DELETE" && FunctionImageText().IsMatch(image))
            {
                return (GuardBodyKind.None, RemoveImageQuery, []);
            }
        }

        var parts = path.Split('/');
        var action = parts.Length == 3 ? parts[2] : "";
        if (parts is ["containers", _] or ["containers", _, _] && GuardName.Container(parts[1]) is { } container)
        {
            name = container;
            switch (method, parts.Length, action)
            {
                case ("GET", 3, "json"):
                    return (GuardBodyKind.None, InspectQuery, []);
                case ("GET", 3, "logs"):
                    return (GuardBodyKind.None, LogQuery, []);
                case ("POST", 3, "start" or "kill" or "wait"):
                    return (GuardBodyKind.None, NoQuery, []);
                case ("PUT", 3, "archive") when container.Kind == GuardNameKind.Build:
                    return (GuardBodyKind.Archive, ArchiveQuery, ["path"]);
                case ("DELETE", 2, _):
                    return (GuardBodyKind.None, RemoveContainerQuery, []);
            }
        }

        if (parts is ["networks", _] or ["networks", _, _] && GuardName.Network(parts[1]) is { } network)
        {
            name = network;
            switch (method, parts.Length, action)
            {
                case ("GET" or "DELETE", 2, _):
                    return (GuardBodyKind.None, NoQuery, []);
                case ("POST", 3, "connect"):
                    return (GuardBodyKind.Connect, NoQuery, []);
                case ("POST", 3, "disconnect"):
                    return (GuardBodyKind.Disconnect, NoQuery, []);
            }
        }

        throw new GuardRefusal("the method and path");
    }

    private static Dictionary<string, string> Query(string query, Dictionary<string, Func<string, bool>> allowed)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (query.Length == 0)
        {
            return values;
        }

        foreach (var pair in query.Split('&'))
        {
            var equals = pair.IndexOf('=', StringComparison.Ordinal);
            var key = equals < 0 ? pair : pair[..equals];
            if (!allowed.TryGetValue(key, out var accept))
            {
                throw new GuardRefusal("a query key that is not on the list");
            }

            // A plus sign means a space to some readers and a semicolon ends a pair to others: neither is ever sent plain.
            var raw = equals < 0 ? "" : pair[(equals + 1)..];
            if (raw.AsSpan().ContainsAny('+', ';') || !accept(Uri.UnescapeDataString(raw)) || !values.TryAdd(key, Uri.UnescapeDataString(raw)))
            {
                throw new GuardRefusal($"the query's {key}");
            }
        }

        return values;
    }

    private static bool IsPathCharacter(char c) => char.IsAsciiLetterOrDigit(c) || c is '/' or '.' or '_' or '-' or ':' or '@';

    private static bool IsTrue(string value) => value == "true";

    private static bool IsImage(string reference) => ReferenceText().IsMatch(reference) || ImageIdText().IsMatch(reference);

    /// <summary>A filter by label alone, as in <c>{"label":["orvano.instance=main"]}</c>.</summary>
    private static bool IsLabelFilter(string value)
    {
        try
        {
            using var document = JsonDocument.Parse(value);
            return document.RootElement is { ValueKind: JsonValueKind.Object } root && root.GetPropertyCount() == 1
                && root.TryGetProperty("label", out var labels) && labels.ValueKind == JsonValueKind.Array
                && labels.EnumerateArray().All(l => l.ValueKind == JsonValueKind.String);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    [GeneratedRegex("^[0-9]{1,12}(\\.[0-9]{1,9})?\\z", RegexOptions.CultureInvariant)]
    private static partial Regex SinceText();

    [GeneratedRegex("^[a-z0-9]+([._-][a-z0-9]+)*(/[a-z0-9]+([._-][a-z0-9]+)*)*(:[A-Za-z0-9_][A-Za-z0-9_.-]{0,127})?(@sha256:[a-f0-9]{64})?\\z", RegexOptions.CultureInvariant)]
    private static partial Regex ReferenceText();

    [GeneratedRegex("^sha256:[a-f0-9]{64}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex ImageIdText();

    [GeneratedRegex("^[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex TagText();

    [GeneratedRegex("^[a-z0-9_]{1,64}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex BuildText();

    [GeneratedRegex("^orvano-sb-img/[a-z0-9]{1,16}/prj_[0-9a-hjkmnp-tv-z]{26}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex RepoText();

    [GeneratedRegex("^orvano-sb-img/[a-z0-9]{1,16}/prj_[0-9a-hjkmnp-tv-z]{26}:[a-z0-9_]{1,64}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex FunctionImageText();
}
