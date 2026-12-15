using Orvano.Wire.Ids;

namespace Orvano.Contracts;

/// <summary>
/// Reads who claimed the instance (spec 0010). Implemented by the Auth module; the Projects module reads it at startup
/// to redo the organization setup when its job never finished.
/// </summary>
public interface IInstanceClaim
{
    /// <summary>The claim, or <see langword="null"/> while the instance is unclaimed.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<InstanceClaimInfo?> GetAsync(CancellationToken cancellationToken);
}

/// <summary>Who claimed the instance, and the organization name they chose.</summary>
/// <param name="AccountId">
/// The claiming account, the instance's first admin, or <see langword="null"/> once that account was removed as a
/// member and deleted (spec 0011, AC-12). The instance stays claimed either way.
/// </param>
/// <param name="OrganizationName">The organization name from the setup form, trimmed.</param>
/// <param name="ClaimedAt">When the instance was claimed (the backup setup check's grace, spec 0092).</param>
public sealed record InstanceClaimInfo(AccountId? AccountId, string OrganizationName, DateTimeOffset ClaimedAt);
