using Orvano.Wire.Ids;

namespace Orvano.Contracts;

/// <summary>
/// A project's schema fingerprint (spec 0092, AC-12), owned by the Database module: the SHA-256, as 64 lowercase hex
/// characters, of the sorted lines <c>table|column|data_type|udt_name|is_nullable</c> and <c>table|constraint|definition</c>
/// of exactly the tables of the project's schema document. A project's rows restore from a backup only while its
/// fingerprint equals the one the backup recorded.
/// </summary>
public interface ISchemaFingerprint
{
    /// <summary>The fingerprint of one project's tables now.</summary>
    /// <param name="projectId">The project.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<string> ComputeAsync(ProjectId projectId, CancellationToken cancellationToken);
}
