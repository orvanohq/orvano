using Orvano.Wire.Ids;

namespace Orvano.Contracts;

/// <summary>
/// Opens a project's secrets for code Orvano runs (spec 0082, AC-11). Implemented by the Functions module through the
/// same read and <c>ISecretProtector</c> open as its function calls. An opened value goes only into a sandbox
/// environment: never a log, event, audit row, metric or answer.
/// </summary>
public interface IRunSecrets
{
    /// <summary>
    /// Every secret of the project, opened, or <see langword="null"/> when one did not open (all or none).
    /// </summary>
    /// <param name="projectId">The project.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<IReadOnlyDictionary<string, string>?> OpenAsync(ProjectId projectId, CancellationToken cancellationToken);
}
