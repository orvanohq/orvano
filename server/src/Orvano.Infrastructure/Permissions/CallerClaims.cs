using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Orvano.Infrastructure.Permissions;

/// <summary>
/// The one builder of <c>orvano.claims</c> (spec 0030, "Claims"): <c>{"type":"user","uid":"&lt;uuid&gt;","labels":[…]}</c>
/// for an app user, <c>{"type":"&lt;kind&gt;"}</c> for every other caller. Claims hold no secret, no email and no session.
/// </summary>
public static class CallerClaims
{
    /// <summary>The claims JSON for <paramref name="caller"/>.</summary>
    public static string Of(PermissionCaller caller)
    {
        ArgumentNullException.ThrowIfNull(caller);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("type", caller.KindName);
            if (caller.Kind == CallerKind.User)
            {
                var user = caller.UserId ?? throw new InvalidOperationException("A user caller needs a user ID.");
                writer.WriteString("uid", user.ToString("D", CultureInfo.InvariantCulture));
                writer.WriteStartArray("labels");
                foreach (var label in caller.Labels)
                {
                    writer.WriteStringValue(label);
                }

                writer.WriteEndArray();
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }
}
