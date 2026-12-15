namespace Orvano.Contracts;

/// <summary>
/// One local folder an instance backup archives (spec 0092, AC-2): Storage registers <c>storage</c>, Functions
/// <c>functions</c> and Sites <c>sites</c>. The Backups module reads every registration and never another module's
/// settings.
/// </summary>
public interface IBackedUpRoot
{
    /// <summary>The archive's role in the manifest: <c>storage</c>, <c>functions</c> or <c>sites</c>.</summary>
    string Role { get; }

    /// <summary>The folder's absolute path.</summary>
    string Path { get; }

    /// <summary>
    /// The first level folder names left out of the archive and kept by a restore, such as <c>tmp</c> and <c>cache</c>:
    /// work folders whose content is rebuilt or thrown away.
    /// </summary>
    IReadOnlyList<string> Excluded { get; }
}
