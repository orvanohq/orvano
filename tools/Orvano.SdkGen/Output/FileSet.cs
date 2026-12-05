namespace Orvano.SdkGen.Output;

/// <summary>The files one target writes: a path relative to the root (with <c>/</c>) to its text, plus the folder it owns.</summary>
internal sealed class FileSet(string ownedFolder)
{
    private readonly SortedDictionary<string, string> _files = new(StringComparer.Ordinal);

    /// <summary>The owned folder, relative to the root, ending in <c>/</c>.</summary>
    public string OwnedFolder { get; } = ownedFolder;

    public IReadOnlyDictionary<string, string> Files => _files;

    /// <summary>Adds a file under the owned folder.</summary>
    public void Add(string relativeToFolder, string text)
    {
        var path = OwnedFolder + relativeToFolder;
        if (!_files.TryAdd(path, text))
        {
            throw new InvalidOperationException($"The target writes {path} twice.");
        }
    }
}
