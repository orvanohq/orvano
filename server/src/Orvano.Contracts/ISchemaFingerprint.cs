using Orvano.Wire.Ids;

namespace Orvano.Contracts;

/// <summary>
/// A project's schema fingerprint (spec 0092, AC-12; spec 0094, AC-21), owned by the Database module: one SHA-256, as 64
/// lowercase hex characters, over every database of the project, <c>default</c> first and then by name: its name, a
/// <c>0x00</c> byte, the sorted lines <c>table|column|data_type|udt_name|is_nullable</c> and
/// <c>table|constraint|definition</c> of exactly the tables of its schema document, and a <c>0x00</c> byte. A project's
/// rows restore from a backup only while its fingerprint equals the one the backup recorded.
/// </summary>
public interface ISchemaFingerprint
{
    /// <summary>The fingerprint of one project's tables now.</summary>
    /// <param name="projectId">The project.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<string> ComputeAsync(ProjectId projectId, CancellationToken cancellationToken);
}
