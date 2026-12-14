using System.Reflection;
using Microsoft.AspNetCore.Http;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Usage.Reading;

/// <summary>The <c>window</c> of <c>GET /v1/usage</c> (spec 0084, AC-6): <c>24h</c> (the default) or <c>7d</c>.</summary>
internal sealed class UsageWindow
{
    public const string Name = "window";
    public const string Day = "24h";
    public const string Week = "7d";

    public static readonly IReadOnlyList<string> Values = [Day, Week];

    private UsageWindow(string value, int hours) => (Value, Hours) = (value, hours);

    /// <summary><c>24h</c> or <c>7d</c>.</summary>
    public string Value { get; }

    /// <summary>The hour buckets of the window: 24 or 168.</summary>
    public int Hours { get; }

    public static readonly UsageWindow Default = new(Day, 24);

    public static ValueTask<UsageWindow?> BindAsync(HttpContext context, ParameterInfo parameter)
    {
        ArgumentNullException.ThrowIfNull(context);
        return ValueTask.FromResult<UsageWindow?>(Parse(context.Request.Query));
    }

    internal static UsageWindow Parse(IQueryCollection query)
    {
        if (!query.TryGetValue(Name, out var values))
        {
            return Default;
        }

        return values.Count == 1 ? values[0] switch
        {
            Day => Default,
            Week => new UsageWindow(Week, 168),
            _ => throw Invalid("invalid_value", "window is one of 24h, 7d."),
        }
        : throw Invalid("invalid", "window may be sent only once.");
    }

    private static ApiException Invalid(string code, string detail) =>
        new(PlatformErrors.ValidationFailed, "One or more parameters are not valid. Every failure is in errors.",
            errors: [new FieldError("query", Name, code, detail)]);
}

/// <summary>The <c>project_ids</c> of <c>GET /v1/usage/projects</c> (spec 0084, AC-7): 1 to 100 distinct project IDs, comma separated.</summary>
internal sealed class UsageProjectIds
{
    public const string Name = "project_ids";
    public const int Max = 100;

    private UsageProjectIds(IReadOnlyList<ProjectId> ids) => Ids = ids;

    /// <summary>The IDs, in the order asked.</summary>
    public IReadOnlyList<ProjectId> Ids { get; }

    public static ValueTask<UsageProjectIds?> BindAsync(HttpContext context, ParameterInfo parameter)
    {
        ArgumentNullException.ThrowIfNull(context);
        return ValueTask.FromResult<UsageProjectIds?>(Parse(context.Request.Query));
    }

    internal static UsageProjectIds Parse(IQueryCollection query)
    {
        if (!query.TryGetValue(Name, out var values) || values.Count == 0 || string.IsNullOrEmpty(values[0]))
        {
            throw Invalid("required", "project_ids is required: 1 to 100 project IDs (prj_...), comma separated.");
        }

        if (values.Count != 1)
        {
            throw Invalid("invalid", "project_ids may be sent only once.");
        }

        var parts = values[0]!.Split(',');
        if (parts.Length > Max)
        {
            throw Invalid("invalid_value", $"project_ids holds at most {Max} project IDs.");
        }

        var ids = new List<ProjectId>(parts.Length);
        var seen = new HashSet<ProjectId>();
        foreach (var part in parts)
        {
            if (!ProjectId.TryParse(part, null, out var id))
            {
                throw Invalid("invalid_format", "project_ids holds project IDs (prj_...), comma separated, with no spaces.");
            }

            if (!seen.Add(id))
            {
                throw Invalid("invalid_value", $"project_ids names {id} more than once.");
            }

            ids.Add(id);
        }

        return new UsageProjectIds(ids);
    }

    private static ApiException Invalid(string code, string detail) =>
        new(PlatformErrors.ValidationFailed, "One or more parameters are not valid. Every failure is in errors.",
            errors: [new FieldError("query", Name, code, detail)]);
}
