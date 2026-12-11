using Orvano.Wire.Ids;

namespace Orvano.Contracts;

/// <summary>
/// Reads the project's end users for email (spec 0054): who exists, their current address and whether they are
/// blocked. Implemented by the Auth module; the Email module calls it on its own connection, never inside its own
/// transaction, so no transaction spans two modules.
/// </summary>
public interface IEndUserDirectory
{
    /// <summary>The most IDs one call takes.</summary>
    const int MaxPerCall = 500;

    /// <summary>
    /// The users among <paramref name="userIds"/> that exist in <paramref name="project"/>, in no particular order; an ID
    /// that is not a user of the project is left out. At most <see cref="MaxPerCall"/> IDs (an
    /// <see cref="ArgumentException"/> otherwise). Reads under the project wall.
    /// </summary>
    Task<IReadOnlyList<EndUserRecipient>> FindRecipientsAsync(ProjectId project, IReadOnlyCollection<UserId> userIds, CancellationToken cancellationToken);
}

/// <summary>One end user as email sees them.</summary>
/// <param name="UserId">The user.</param>
/// <param name="Email">The user's current address, or <see langword="null"/> when they have none. Personal data: never log it.</param>
/// <param name="Blocked">Whether the user is blocked (spec 0027).</param>
public sealed record EndUserRecipient(UserId UserId, string? Email, bool Blocked)
{
    /// <summary>Leaves the address out, so a log line or an exception never carries it.</summary>
    public override string ToString() => $"EndUserRecipient {{ UserId = {UserId}, Blocked = {Blocked} }}";
}
