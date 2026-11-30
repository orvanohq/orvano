using System.Collections;
using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Requests;
using Orvano.Wire.Errors;

namespace Orvano.Infrastructure.Api.Validation;

/// <summary>
/// The endpoint filter <c>MapV1</c> adds (spec 0006, "Validation"): checks data annotation rules on handler parameters
/// and request types before the handler runs, and answers every failure at once with
/// <c>request.validation_failed</c>.
/// </summary>
internal static class ValidationFilter
{
    public const int MaxErrors = 100;
    private const int MaxDepth = 32;

    private static readonly ConcurrentDictionary<Type, IReadOnlyList<ValidatedMember>> MemberCache = new();

    public static EndpointFilterDelegate Create(EndpointFilterFactoryContext context, EndpointFilterDelegate next)
    {
        var plans = Plan(context);
        if (plans.Count == 0)
        {
            return next;
        }

        return async invocation =>
        {
            var json = invocation.HttpContext.RequestServices.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions;
            var errors = new List<FieldError>();
            foreach (var plan in plans)
            {
                var value = invocation.Arguments[plan.Index];
                switch (plan.Kind)
                {
                    case ParameterKind.Simple:
                        CheckValue(errors, plan.In, plan.Name, value, plan.Attributes);
                        break;
                    case ParameterKind.Body when value is not null:
                        WalkBody(errors, value, json, "", 0);
                        break;
                    case ParameterKind.AsParameters when value is not null:
                        WalkAsParameters(errors, value);
                        break;
                }
            }

            if (errors.Count > 0)
            {
                return PlatformErrors.ValidationFailed.Problem([.. errors.Take(MaxErrors)]);
            }

            return await next(invocation).ConfigureAwait(false);
        };
    }

    private static List<ParameterPlan> Plan(EndpointFilterFactoryContext context)
    {
        var services = context.ApplicationServices.GetService<IServiceProviderIsService>();
        var plans = new List<ParameterPlan>();
        var parameters = context.MethodInfo.GetParameters();

        for (var i = 0; i < parameters.Length; i++)
        {
            var parameter = parameters[i];
            var attributes = parameter.GetCustomAttributes(inherit: true).ToList();
            if (attributes.OfType<AsParametersAttribute>().Any())
            {
                plans.Add(new ParameterPlan(i, ParameterKind.AsParameters, "", "", []));
                continue;
            }

            var isBody = attributes.OfType<IFromBodyMetadata>().Any() || IsInferredBody(parameter, attributes, services);
            if (isBody)
            {
                plans.Add(new ParameterPlan(i, ParameterKind.Body, "body", "", []));
                continue;
            }

            var rules = attributes.OfType<ValidationAttribute>().ToArray();
            if (rules.Length == 0)
            {
                continue;
            }

            var (where, name) = Source(attributes, parameter.Name ?? "");
            plans.Add(new ParameterPlan(i, ParameterKind.Simple, where, name, rules));
        }

        return plans;
    }

    // A route parameter names itself with [FromRoute(Name = ...)] (the convention test checks it), so an unmarked
    // simple parameter is read as a query value.
    private static (string In, string Name) Source(IEnumerable<object> attributes, string fallback)
    {
        foreach (var attribute in attributes)
        {
            switch (attribute)
            {
                case IFromRouteMetadata route:
                    return ("path", route.Name ?? fallback);
                case IFromQueryMetadata query:
                    return ("query", query.Name ?? fallback);
                case IFromHeaderMetadata header:
                    return ("header", header.Name ?? fallback);
            }
        }

        return ("query", fallback);
    }

    // The framework's own rule, in short: a complex type with no binding attribute, no BindAsync or TryParse, that is
    // not a service or a framework type, binds from the body.
    private static bool IsInferredBody(ParameterInfo parameter, List<object> attributes, IServiceProviderIsService? services)
    {
        var type = Nullable.GetUnderlyingType(parameter.ParameterType) ?? parameter.ParameterType;
        if (type.IsPrimitive || type.IsEnum || type == typeof(string) || type.IsInterface || type.IsAbstract
            || attributes.OfType<IFromRouteMetadata>().Any() || attributes.OfType<IFromQueryMetadata>().Any()
            || attributes.OfType<IFromHeaderMetadata>().Any() || attributes.OfType<IFromServiceMetadata>().Any()
            || attributes.OfType<IFromFormMetadata>().Any()
            || type.Namespace?.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal) == true
            || type.Namespace?.StartsWith("System", StringComparison.Ordinal) == true
            || services?.IsService(type) == true)
        {
            return false;
        }

        return type.GetMethod("BindAsync", BindingFlags.Public | BindingFlags.Static) is null
            && type.GetMethod("TryParse", BindingFlags.Public | BindingFlags.Static, [typeof(string), type.MakeByRefType()]) is null
            && type.GetMethod("TryParse", BindingFlags.Public | BindingFlags.Static, [typeof(string), typeof(IFormatProvider), type.MakeByRefType()]) is null;
    }

    private static void WalkBody(List<FieldError> errors, object target, JsonSerializerOptions json, string path, int depth)
    {
        if (depth > MaxDepth || errors.Count >= MaxErrors)
        {
            return;
        }

        foreach (var member in MembersOf(target.GetType(), json))
        {
            var raw = member.Get(target);
            object? value = raw;
            if (raw is IOptional optional)
            {
                if (!optional.HasValue)
                {
                    continue;
                }

                value = optional.BoxedValue;
            }

            var field = Join(path, member.Name);
            if (!CheckValue(errors, "body", field, value, member.Rules) || value is null)
            {
                continue;
            }

            WalkNested(errors, value, json, field, depth);
        }

        if (target is IValidatableObject validatable && errors.Count < MaxErrors)
        {
            var names = MembersOf(target.GetType(), json).ToDictionary(m => m.ClrName, m => m.Name, StringComparer.Ordinal);
            foreach (var result in validatable.Validate(new ValidationContext(target)))
            {
                var member = result.MemberNames.FirstOrDefault();
                var name = member is null ? "" : names.GetValueOrDefault(member, member);
                var code = result is FieldValidationResult typed ? typed.Code : "invalid";
                errors.Add(new FieldError("body", member is null ? path : Join(path, name), code, result.ErrorMessage ?? "Is not valid."));
            }
        }
    }

    private static void WalkNested(List<FieldError> errors, object value, JsonSerializerOptions json, string field, int depth)
    {
        if (value is string || value.GetType().IsPrimitive || value is IDictionary)
        {
            return;
        }

        if (value is IEnumerable items)
        {
            var index = 0;
            foreach (var item in items)
            {
                if (item is not null && IsWalkable(item.GetType(), json))
                {
                    WalkBody(errors, item, json, $"{field}[{index}]", depth + 1);
                }

                index++;
            }

            return;
        }

        if (IsWalkable(value.GetType(), json))
        {
            WalkBody(errors, value, json, field, depth + 1);
        }
    }

    private static bool IsWalkable(Type type, JsonSerializerOptions json) =>
        !type.IsPrimitive && type != typeof(string) && json.GetTypeInfo(type).Kind == JsonTypeInfoKind.Object;

    private static void WalkAsParameters(List<FieldError> errors, object target)
    {
        foreach (var property in target.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            var attributes = property.GetCustomAttributes(inherit: true).ToList();
            var rules = attributes.OfType<ValidationAttribute>().ToArray();
            if (rules.Length > 0)
            {
                var (where, name) = Source(attributes, property.Name);
                CheckValue(errors, where, name, property.GetValue(target), rules);
            }
        }
    }

    private static IReadOnlyList<ValidatedMember> MembersOf(Type type, JsonSerializerOptions json) =>
        MemberCache.GetOrAdd(type, t =>
        {
            var members = new List<ValidatedMember>();
            foreach (var property in json.GetTypeInfo(t).Properties)
            {
                if (property.Get is not { } get || property.AttributeProvider is not MemberInfo member)
                {
                    continue;
                }

                var rules = member.GetCustomAttributes(inherit: true).OfType<ValidationAttribute>().ToList();
                if (property.AssociatedParameter?.AttributeProvider is ParameterInfo parameter)
                {
                    rules.AddRange(parameter.GetCustomAttributes(inherit: true).OfType<ValidationAttribute>());
                }

                members.Add(new ValidatedMember(property.Name, member.Name, get, [.. rules.Distinct()]));
            }

            return members;
        });

    // Returns false when a Required rule failed, so the property's other rules and children are skipped.
    private static bool CheckValue(List<FieldError> errors, string where, string field, object? value, IReadOnlyList<ValidationAttribute> rules)
    {
        if (rules.OfType<RequiredAttribute>().FirstOrDefault() is { } required && !required.IsValid(value))
        {
            Add(errors, new FieldError(where, field, "required", "This field is required."));
            return false;
        }

        foreach (var rule in rules)
        {
            if (rule is RequiredAttribute || rule.IsValid(value))
            {
                continue;
            }

            var (code, detail) = Describe(rule, value, field);
            Add(errors, new FieldError(where, field, code, detail));
        }

        return true;
    }

    private static void Add(List<FieldError> errors, FieldError error)
    {
        if (errors.Count < MaxErrors)
        {
            errors.Add(error);
        }
    }

    private static (string Code, string Detail) Describe(ValidationAttribute rule, object? value, string field)
    {
        var unit = value is string or null ? "characters" : "items";
        var length = value switch
        {
            string text => text.Length,
            ICollection collection => collection.Count,
            IEnumerable sequence => sequence.Cast<object?>().Count(),
            _ => 0,
        };

        string Bound(int min, int max) => length > max ? "too_long" : "too_short";
        string Text(string code, int min, int max) =>
            code == "too_long" ? $"Must be at most {max} {unit}." : $"Must be at least {min} {unit}.";

        switch (rule)
        {
            case StringLengthAttribute s:
                {
                    var code = Bound(s.MinimumLength, s.MaximumLength);
                    return (code, Text(code, s.MinimumLength, s.MaximumLength));
                }

            case MaxLengthAttribute m:
                return ("too_long", Text("too_long", 0, m.Length));
            case MinLengthAttribute m:
                return ("too_short", Text("too_short", m.Length, int.MaxValue));
            case LengthAttribute l:
                {
                    var code = Bound(l.MinimumLength, l.MaximumLength);
                    return (code, Text(code, l.MinimumLength, l.MaximumLength));
                }

            case RangeAttribute r:
                return ("out_of_range", string.Create(CultureInfo.InvariantCulture, $"Must be between {r.Minimum} and {r.Maximum}."));
            case RegularExpressionAttribute or EmailAddressAttribute or UrlAttribute or PhoneAttribute or Base64StringAttribute:
                return ("invalid_format", "Is not in the expected format.");
            case AllowedValuesAttribute or DeniedValuesAttribute or EnumDataTypeAttribute:
                return ("invalid_value", "Is not one of the allowed values.");
            default:
                return ("invalid", rule.FormatErrorMessage(field));
        }
    }

    private static string Join(string path, string name) => path.Length == 0 ? name : $"{path}.{name}";

    private enum ParameterKind
    {
        Simple,
        Body,
        AsParameters,
    }

    private sealed record ParameterPlan(int Index, ParameterKind Kind, string In, string Name, IReadOnlyList<ValidationAttribute> Attributes);

    private sealed record ValidatedMember(string Name, string ClrName, Func<object, object?> Get, IReadOnlyList<ValidationAttribute> Rules);
}
