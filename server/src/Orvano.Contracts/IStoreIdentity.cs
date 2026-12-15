namespace Orvano.Contracts;

/// <summary>
/// The file store this instance uses (spec 0047), for a backup's manifest (spec 0092, AC-3). Implemented by the Storage
/// module.
/// </summary>
public interface IStoreIdentity
{
    /// <summary>The storage backend, <c>local</c> or <c>s3</c>, and the store's own ID (spec 0047's store identity) (null before the first start wrote it).</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<StoreFacts> ReadAsync(CancellationToken cancellationToken);
}

/// <summary>The facts of an instance's file store.</summary>
/// <param name="Backend"><c>local</c> or <c>s3</c>.</param>
/// <param name="StoreId">The store's ID, or <see langword="null"/>.</param>
public sealed record StoreFacts(string Backend, Guid? StoreId);
