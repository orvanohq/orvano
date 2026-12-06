using System.Diagnostics.CodeAnalysis;
using Orvano.Modules.Auth.Domain;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.Users;

/// <summary>
/// An end user's email (spec 0016, the email rule of spec 0010): trimmed, 3 to 254 characters, exactly one <c>@</c>, no
/// spaces or control characters. <see cref="Normalized"/> (trim, NFKC, lowercase) is unique per project.
/// </summary>
internal sealed record UserEmail(string Value, string Normalized)
{
    public static bool TryCreate(string? text, [NotNullWhen(true)] out UserEmail? email, [NotNullWhen(false)] out string? reason)
    {
        email = null;
        if (!AccountEmail.TryCreate(text, out var parsed, out reason))
        {
            return false;
        }

        email = new UserEmail(parsed.Value, parsed.Normalized);
        return true;
    }
}

/// <summary>
/// A row of <c>auth.users</c> (spec 0016): an end user of one project. Listing, blocking, deleting and labels are
/// feature 28; this feature only creates and reads users.
/// </summary>
internal sealed class User
{
    private User()
    {
    }

    public UserId Id { get; private set; }

    /// <summary>The project, by ID only: it lives in the Projects module.</summary>
    public ProjectId ProjectId { get; private set; }

    public string? Email { get; private set; }

    public string? EmailNormalized { get; private set; }

    /// <summary>Always empty in this feature (feature 28 sets labels).</summary>
    public List<string> Labels { get; private set; } = [];

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>Rebuilds a stored user.</summary>
    public static User FromRow(UserId id, ProjectId projectId, string? email, string? emailNormalized, List<string> labels, DateTimeOffset createdAt, DateTimeOffset updatedAt) => new()
    {
        Id = id,
        ProjectId = projectId,
        Email = email,
        EmailNormalized = emailNormalized,
        Labels = labels,
        CreatedAt = createdAt,
        UpdatedAt = updatedAt,
    };

    public static User Create(ProjectId projectId, UserEmail? email, DateTimeOffset now) => new()
    {
        Id = UserId.New(),
        ProjectId = projectId,
        Email = email?.Value,
        EmailNormalized = email?.Normalized,
        CreatedAt = now,
        UpdatedAt = now,
    };
}
