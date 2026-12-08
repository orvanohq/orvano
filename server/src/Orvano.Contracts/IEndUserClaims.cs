using System.Text;
using System.Text.Json;
using Orvano.Wire.Ids;

namespace Orvano.Contracts;

/// <summary>
/// The end user a request runs as (spec 0027, AC-11): set by Auth's user token stage from the access token's
/// <c>sub</c> and <c>sid</c>, with the user's labels read fresh from the database in the same query as the session, so a
/// label change is seen by the next request, not at the token's next refresh. Permission checks (feature 29) read
/// labels only from here, never from the token's own <c>labels</c> claim.
/// </summary>
/// <param name="UserId">The user, the token's <c>sub</c>.</param>
/// <param name="SessionId">The session, the token's <c>sid</c>.</param>
/// <param name="Labels">The user's labels as stored now: sorted (ordinal), unique, possibly empty.</param>
public sealed record EndUserClaims(UserId UserId, UserSessionId SessionId, IReadOnlyList<string> Labels)
{
    /// <summary>The claims as JSON with the token's names: <c>{"sub":"usr_…","sid":"uss_…","labels":[…]}</c>.</summary>
    public string ToClaimsJson()
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("sub", UserId.ToString());
            writer.WriteString("sid", SessionId.ToString());
            writer.WriteStartArray("labels");
            foreach (var label in Labels)
            {
                writer.WriteStringValue(label);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }
}

/// <summary>
/// The current request's end user claims (spec 0027, AC-11), scoped to the request. <see cref="Current"/> is
/// <see langword="null"/> for every caller that is not an end user with an access token: a server key, an agent, a
/// console session, or no caller at all.
/// </summary>
public interface IEndUserClaims
{
    /// <summary>The end user's claims, or <see langword="null"/>.</summary>
    EndUserClaims? Current { get; }
}
