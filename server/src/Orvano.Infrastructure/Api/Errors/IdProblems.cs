using Orvano.Wire.Errors;
using Orvano.Wire.Ids;

namespace Orvano.Infrastructure.Api.Errors;

/// <summary>
/// Builds the <c>id.invalid</c> and <c>id.wrong_type</c> problems for a value that is not an ID of the expected kind,
/// the same for a route or query value and for a header such as <c>Orvano-Project</c> (spec 0006, spec 0012).
/// </summary>
public static class IdProblems
{
    /// <summary>The problem for <paramref name="error"/>, naming the field <paramref name="wireName"/>.</summary>
    public static ApiException For(IdKind expected, string wireName, IdParseError error)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(error);
        return error.Failure == IdParseFailure.WrongType && error.Found is { } found
            ? new ApiException(
                PlatformErrors.IdWrongType,
                $"Expected {expected.KindWithArticle} ID ({expected.Prefix}_...) in '{wireName}', got {found.KindWithArticle} ID ({found.Prefix}_...).",
                $"Send the ID that starts with {expected.Prefix}_.")
            : new ApiException(
                PlatformErrors.IdInvalid,
                $"The value in '{wireName}' is not a valid {expected.Kind} ID.",
                error.LooksLikeSecret
                    ? "This looks like a secret, not an ID. Never send a key or token where an ID belongs."
                    : $"A {expected.Kind} ID is {expected.Prefix}_ followed by 26 lowercase letters and digits.");
    }
}
