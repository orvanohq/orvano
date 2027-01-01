using System.Text.Json;

namespace Orvano.Cli.Core;

/// <summary>
/// The project folder (spec 0031, "Files"): from the working folder upwards, the first folder holding <c>.orvano/</c>
/// or <c>orvano/</c> (or, from spec 0075, <c>orvano.json</c>); none means the working folder. It holds <c>.orvano/link.json</c> and <c>orvano/migrations/</c>.
/// </summary>
internal sealed class ProjectRoot(string path)
{
    public string Path { get; } = path;

    public string LinkFolder => System.IO.Path.Combine(Path, ".orvano");

    public string LinkPath => System.IO.Path.Combine(LinkFolder, "link.json");

    public string MigrationsFolder => System.IO.Path.Combine(Path, "orvano", "migrations");

    /// <summary>The project's <c>orvano.json</c> (spec 0075).</summary>
    public string ConfigPath => System.IO.Path.Combine(Path, "orvano.json");

    public static ProjectRoot Find(string workingDirectory)
    {
        for (var dir = new DirectoryInfo(workingDirectory); dir is not null; dir = dir.Parent)
        {
            if (Directory.Exists(System.IO.Path.Combine(dir.FullName, ".orvano")) || Directory.Exists(System.IO.Path.Combine(dir.FullName, "orvano"))
                || File.Exists(System.IO.Path.Combine(dir.FullName, "orvano.json")))
            {
                return new ProjectRoot(dir.FullName);
            }
        }

        return new ProjectRoot(workingDirectory);
    }

    /// <summary>The link file, or <see langword="null"/> when there is none. A broken one stops the run.</summary>
    public LinkFile? ReadLink()
    {
        try
        {
            var link = JsonSerializer.Deserialize(File.ReadAllText(LinkPath), CliJsonContext.Default.LinkFile);
            if (link is null || link.Version != 1 || string.IsNullOrEmpty(link.Url) || string.IsNullOrEmpty(link.ProjectId))
            {
                throw CliErrors.ConfigInvalid(LinkPath, "it is not a version 1 link file.");
            }

            return link;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            throw CliErrors.ConfigInvalid(LinkPath, e is JsonException ? "it is not valid JSON." : e.Message);
        }
    }

    /// <summary>Writes <c>.orvano/link.json</c> and <c>.orvano/.gitignore</c> (<c>*</c>, so the folder stays out of git).</summary>
    public void WriteLink(LinkFile link)
    {
        Directory.CreateDirectory(LinkFolder);
        File.WriteAllText(System.IO.Path.Combine(LinkFolder, ".gitignore"), "*\n");
        File.WriteAllText(LinkPath, JsonSerializer.Serialize(link, ConfigStore.Indented(CliJsonContext.Default.LinkFile)) + "\n");
    }
}
