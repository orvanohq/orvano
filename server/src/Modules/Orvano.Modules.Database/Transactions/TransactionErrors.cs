using Orvano.Infrastructure.Api.Errors;
using Orvano.Wire.Errors;

namespace Orvano.Modules.Database.Transactions;

/// <summary>
/// Names the failing step in a problem (spec 0038, AC-4): the detail starts with the step's label, every entry is
/// <c>in: body</c> with its field under <c>steps[i]</c>, and a problem with no entries gets a <c>step_failed</c> entry.
/// Built from the engine's <see cref="ApiException"/>, never by parsing its text.
/// </summary>
internal static class TransactionErrors
{
    public const string StepFailed = "step_failed";

    /// <summary>The problem <paramref name="exception"/> as the failure of <paramref name="step"/>.</summary>
    public static ApiException Name(ApiException exception, TransactionStep step)
    {
        ArgumentNullException.ThrowIfNull(exception);
        ArgumentNullException.ThrowIfNull(step);
        IReadOnlyList<FieldError> errors = exception.Errors is { Count: > 0 } found
            ? [.. found.Select(e => e with { In = "body", Field = FieldOf(e, step) })]
            : [new FieldError("body", step.Path, StepFailed, exception.Detail)];
        return new ApiException(exception.Definition, $"{step.Label}: {exception.Detail}", exception.Hint, errors, exception.Headers);
    }

    /// <summary>A problem whose entries already name their steps: the detail names the step when only one step failed.</summary>
    public static ApiException Across(ErrorDefinition definition, string detail, string? hint, IReadOnlyList<FieldError> errors, IReadOnlyList<TransactionStep> steps)
    {
        var failed = errors.Select(e => StepOf(e.Field)).Distinct().ToList();
        var prefix = failed is [{ } only] && only < steps.Count ? steps[only].Label + ": " : "";
        return new ApiException(definition, prefix + detail, hint, errors);
    }

    /// <summary><c>db.table_not_found</c> for a step's table, never echoing a name that breaks the name rule.</summary>
    public static ApiException TableNotFound(TransactionStep step) =>
        new(DatabaseErrors.TableNotFound, $"{step.Label}: This project has no table by that name.",
            errors: [new FieldError("body", step.Path + ".table", "not_found", "This project has no table by that name.")]);

    /// <summary>A query entry (<c>filter</c>, <c>filter[n]</c>, <c>select</c>) moved under its step, in the body.</summary>
    public static FieldError Query(FieldError error, TransactionStep step) => error with { In = "body", Field = $"{step.Path}.{error.Field}" };

    // Maps what the engine or a parser names to the step's field: a query entry under the step; body to the step; a
    // many row field as sent; any other column under data (or rows for a create_many column without its row).
    private static string FieldOf(FieldError error, TransactionStep step)
    {
        if (error.Field.StartsWith("steps[", StringComparison.Ordinal))
        {
            return error.Field;
        }

        if (error.In == "query")
        {
            return $"{step.Path}.{error.Field}";
        }

        if (error.Field == "body" || step.Op == DbTransactionOp.Delete)
        {
            return step.Path;
        }

        if (error.Field.StartsWith("rows[", StringComparison.Ordinal))
        {
            return $"{step.Path}.{error.Field}";
        }

        return step.Op == DbTransactionOp.CreateMany ? $"{step.Path}.rows" : $"{step.Path}.data.{error.Field}";
    }

    private static int StepOf(string field)
    {
        if (!field.StartsWith("steps[", StringComparison.Ordinal))
        {
            return int.MaxValue;
        }

        var end = field.IndexOf(']', StringComparison.Ordinal);
        return end > 6 && int.TryParse(field.AsSpan(6, end - 6), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var index)
            ? index
            : int.MaxValue;
    }
}
