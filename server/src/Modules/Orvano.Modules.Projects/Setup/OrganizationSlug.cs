using System.Text;

namespace Orvano.Modules.Projects.Setup;

/// <summary>
/// The slug of the first organization (spec 0010, "Tokens and formats"): the name lowercased, every run of characters
/// outside <c>a-z0-9</c> replaced by <c>-</c>, <c>-</c> trimmed from both ends, cut to 40 characters and trimmed again;
/// when shorter than 3, <c>orvano</c>.
/// </summary>
internal static class OrganizationSlug
{
    public const string Fallback = "orvano";
    public const int MaxLength = 40;

    public static string From(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var builder = new StringBuilder(name.Length);
        var dash = false;
        foreach (var c in name.ToLowerInvariant())
        {
            if (c is (>= 'a' and <= 'z') or (>= '0' and <= '9'))
            {
                builder.Append(c);
                dash = false;
            }
            else if (!dash)
            {
                builder.Append('-');
                dash = true;
            }
        }

        var slug = builder.ToString().Trim('-');
        if (slug.Length > MaxLength)
        {
            slug = slug[..MaxLength].Trim('-');
        }

        return slug.Length < 3 ? Fallback : slug;
    }
}
