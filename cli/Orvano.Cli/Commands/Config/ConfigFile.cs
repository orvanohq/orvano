using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Orvano.Cli.Core;
using Orvano.Wire.Config;

namespace Orvano.Cli.Commands.Config;

/// <summary>
/// Reads and writes <c>orvano.json</c> (spec 0075, AC-1): at most 1 MiB of UTF-8 JSON with no comments, no trailing
/// commas and no repeated member, checked against <c>orvano.schema.json</c>, the secret wall, the list keys and the
/// function source paths. Every problem is reported at once, each with its path.
/// </summary>
internal static class ConfigFile
{
    /// <summary>The largest file read.</summary>
    public const int MaxBytes = 1024 * 1024;

    /// <summary>The file name, for messages.</summary>
    public const string Name = "orvano.json";

    /// <summary>The checked document at <see cref="ProjectRoot.ConfigPath"/>.</summary>
    public static JsonObject Read(ProjectRoot root)
    {
        var path = root.ConfigPath;
        if (!File.Exists(path))
        {
            throw CliErrors.OrvanoJsonMissing(path);
        }

        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw CliErrors.OrvanoJsonInvalid(Name, [new CliFieldError("", "unreadable", e.Message)]);
        }

        return Parse(bytes, root.Path);
    }

    /// <summary>Checks the bytes of a file (spec 0075, AC-1); <paramref name="rootPath"/> is the folder <c>source</c> paths are under.</summary>
    public static JsonObject Parse(byte[] bytes, string rootPath)
    {
        if (bytes.Length > MaxBytes)
        {
            throw CliErrors.OrvanoJsonInvalid(Name, [new CliFieldError("", "too_large", $"the file holds {bytes.Length} bytes; at most {MaxBytes} are read.")]);
        }

        JsonNode? document;
        try
        {
            var text = new UTF8Encoding(false, true).GetString(bytes).TrimStart('﻿');
            document = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                AllowDuplicateProperties = false,
            });
        }
        catch (Exception e) when (e is JsonException or DecoderFallbackException)
        {
            throw CliErrors.OrvanoJsonInvalid(Name, [new CliFieldError("", "not_json", e is JsonException ? $"it is not valid JSON ({e.Message})" : "it is not UTF-8 text.")]);
        }

        var problems = new List<CliFieldError>();
        problems.AddRange(ConfigSchema.Validate(document).Select(p => new CliFieldError(p.Path, "invalid", p.Message)));
        problems.AddRange(ConfigSecrets.Find(document).Select(p => new CliFieldError(p.Path, "secret", p.Message)));
        if (problems.Count == 0 && document is JsonObject checkedDocument)
        {
            problems.AddRange(Duplicates(checkedDocument));
            problems.AddRange(SourcePaths(checkedDocument, rootPath));
        }

        if (problems.Count > 0)
        {
            throw CliErrors.OrvanoJsonInvalid(Name, problems.Take(ConfigSchema.MaxProblems).ToList());
        }

        return (JsonObject)document!;
    }

    /// <summary>Writes the document through a temporary file and a rename.</summary>
    public static void Write(string path, JsonNode document) => WriteText(path, ConfigExport.Write(document));

    /// <summary>Writes text through a temporary file beside <paramref name="path"/> and a rename.</summary>
    public static void WriteText(string path, string text)
    {
        var folder = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(folder);
        var temporary = Path.Combine(folder, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporary, text, new UTF8Encoding(false));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    /// <summary>A function's <c>source</c> as a full path, or <see langword="null"/> when the path may not be used.</summary>
    public static string? SourceFolder(string rootPath, string source)
    {
        if (Path.IsPathRooted(source) || source.Split('/', '\\').Any(segment => segment == ".."))
        {
            return null;
        }

        var root = Path.GetFullPath(rootPath).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(root, source));
        if (!full.StartsWith(root, StringComparison.Ordinal))
        {
            return null;
        }

        if (File.Exists(full))
        {
            return null;
        }

        // Any part of either path may be a link, so the two are compared by the places they really name.
        if (RealPath(root) is not { } realRoot || RealPath(full) is not { } realFull)
        {
            return null;
        }

        return WithSeparator(realFull).StartsWith(WithSeparator(realRoot), StringComparison.Ordinal) ? full : null;
    }

    private static string WithSeparator(string path) => path.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

    // The path with every link on the way followed, one part at a time; a part that does not exist stays as written.
    // Null when the links go round.
    private static string? RealPath(string full)
    {
        const int MaxLinks = 40;
        var current = Path.GetPathRoot(full)!;
        var left = new Stack<string>();
        void Push(string path)
        {
            foreach (var part in path.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries).Reverse())
            {
                left.Push(part);
            }
        }

        Push(full[current.Length..]);
        var links = 0;
        while (left.TryPop(out var part))
        {
            if (part == ".")
            {
                continue;
            }

            if (part == "..")
            {
                current = Path.GetDirectoryName(current) ?? current;
                continue;
            }

            var next = Path.Combine(current, part);
            if (new DirectoryInfo(next).LinkTarget is not { } target)
            {
                current = next;
                continue;
            }

            if (++links > MaxLinks)
            {
                return null;
            }

            target = OperatingSystem.IsWindows() ? Path.GetFullPath(target, current) : target;
            if (Path.IsPathRooted(target))
            {
                current = Path.GetPathRoot(target)!;
                target = target[current.Length..];
            }

            Push(target);
        }

        return current;
    }

    // AC-1: a list entry that repeats a key.
    private static IEnumerable<CliFieldError> Duplicates(JsonObject document)
    {
        static IEnumerable<CliFieldError> Repeats(JsonArray? list, string path, Func<JsonObject, string?> key, string what)
        {
            var seen = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = 0; i < (list?.Count ?? 0); i++)
            {
                if (list![i] is JsonObject entry && key(entry) is { } value)
                {
                    if (seen.TryGetValue(value, out var first))
                    {
                        yield return new CliFieldError(ConfigSchema.Index(path, i), "duplicate", $"repeats {what} of {ConfigSchema.Index(path, first)}.");
                    }
                    else
                    {
                        seen[value] = i;
                    }
                }
            }
        }

        foreach (var error in Repeats(document["platforms"] as JsonArray, "platforms", p => $"{p["type"]} {p["identifier"]}", "the type and identifier"))
        {
            yield return error;
        }

        foreach (var error in Repeats(document["databases"] as JsonArray, "databases", d => d["name"]?.GetValue<string>(), "the name"))
        {
            yield return error;
        }

        foreach (var error in Repeats(document["webhooks"] as JsonArray, "webhooks",
            w => w["url"] is JsonValue url ? "url " + url.GetValue<string>() : w["url"]?["env"] is JsonValue env ? "env " + env.GetValue<string>() : null, "the URL"))
        {
            yield return error;
        }

        if (document["functions"] is JsonObject functions)
        {
            foreach (var (name, function) in functions)
            {
                foreach (var error in Repeats(function?["triggers"] as JsonArray, ConfigSchema.Child(ConfigSchema.Child("functions", name), "triggers"),
                    ConfigExport.TriggerKey, "the trigger"))
                {
                    yield return error;
                }
            }
        }

        if (document["secrets"] is JsonArray secrets)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < secrets.Count; i++)
            {
                if (!seen.Add(secrets[i]!.GetValue<string>()))
                {
                    yield return new CliFieldError(ConfigSchema.Index("secrets", i), "duplicate", "repeats a secret name.");
                }
            }
        }
    }

    // AC-1: a source must stay inside the project root.
    private static IEnumerable<CliFieldError> SourcePaths(JsonObject document, string rootPath)
    {
        if (document["functions"] is not JsonObject functions)
        {
            yield break;
        }

        foreach (var (name, function) in functions)
        {
            if (function?["source"] is JsonValue source && SourceFolder(rootPath, source.GetValue<string>()) is null)
            {
                yield return new CliFieldError(ConfigSchema.Child(ConfigSchema.Child("functions", name), "source"), "path",
                    "must be a folder inside the project root, written relative to it, with no .. segment.");
            }
        }
    }
}
