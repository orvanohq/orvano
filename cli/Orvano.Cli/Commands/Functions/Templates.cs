namespace Orvano.Cli.Commands.Functions;

/// <summary>
/// The starter each runtime's <c>functions create</c> writes (spec 0055, AC-4): the files of
/// <c>runtimes/&lt;id&gt;/template/</c>, embedded in the binary under <c>templates/&lt;id&gt;/</c>.
/// </summary>
internal static class Templates
{
    private const string Prefix = "templates/";

    /// <summary>The runtimes the CLI has a starter for.</summary>
    public static IReadOnlyList<string> Runtimes { get; } = ["dart3", "dotnet10", "node22"];

    /// <summary>The starter's files for a runtime, by path relative to the function's folder, in ordinal order.</summary>
    public static IReadOnlyList<(string Path, byte[] Bytes)> For(string runtime)
    {
        var assembly = typeof(Templates).Assembly;
        var prefix = $"{Prefix}{runtime}/";
        var files = new List<(string, byte[])>();
        foreach (var name in assembly.GetManifestResourceNames())
        {
            var normal = name.Replace('\\', '/');
            if (!normal.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            using var stream = assembly.GetManifestResourceStream(name)!;
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            files.Add((normal[prefix.Length..], copy.ToArray()));
        }

        files.Sort((a, b) => string.CompareOrdinal(a.Item1, b.Item1));
        return files;
    }
}
