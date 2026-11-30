using System.ComponentModel.DataAnnotations;

namespace Orvano.Infrastructure.Api.Validation;

/// <summary>
/// A validation result with its own field <c>code</c>, for <see cref="IValidatableObject.Validate"/>. A plain
/// <see cref="ValidationResult"/> is reported with the code <c>invalid</c>.
/// </summary>
public sealed class FieldValidationResult : ValidationResult
{
    public FieldValidationResult(string code, string errorMessage, params string[] memberNames)
        : base(errorMessage, memberNames)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        Code = code;
    }

    /// <summary>The field code, lowercase snake_case, such as <c>already_taken</c>.</summary>
    public string Code { get; }
}
