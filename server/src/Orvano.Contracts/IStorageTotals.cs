using Orvano.Wire.Ids;

namespace Orvano.Contracts;

/// <summary>What a project stores in its buckets (spec 0084, AC-5).</summary>
/// <param name="Bytes">The sum of every file's size.</param>
/// <param name="Files">The number of files.</param>
public sealed record StorageTotals(long Bytes, long Files);

/// <summary>Measures what a project stores for its usage figures (spec 0084, AC-5). Answered by the Storage module.</summary>
public interface IStorageTotals
{
    /// <summary>The project's files in every bucket. Zeros for a project with none.</summary>
    Task<StorageTotals> MeasureAsync(ProjectId projectId, CancellationToken cancellationToken);
}
