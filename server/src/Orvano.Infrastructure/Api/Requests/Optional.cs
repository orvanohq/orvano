using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Orvano.Infrastructure.Api.Requests;

/// <summary>
/// A <c>PATCH</c> field that may be left out (spec 0006, "Update"): <see cref="HasValue"/> is <c>true</c> for any field
/// that was sent, <c>null</c> included. Use it only in <c>PATCH</c> request types, declared as init properties. A field
/// that may be cleared is <c>Optional&lt;T?&gt;</c>; <c>null</c> for <c>Optional&lt;string&gt;</c> is refused.
/// </summary>
[SuppressMessage("Naming", "CA1716", Justification = "Spec 0006 names it Optional<T>; the API is C# only.")]
public readonly record struct Optional<T> : IOptional
{
    public Optional(T value)
    {
        Value = value;
        HasValue = true;
    }

    /// <summary>Whether the field was sent.</summary>
    public bool HasValue { get; }

    /// <summary>The sent value. <c>default</c> when the field was left out.</summary>
    public T Value { get; }

    object? IOptional.BoxedValue => Value;

    /// <summary>The value when sent, else <paramref name="fallback"/>: the merge patch rule.</summary>
    public T Or(T fallback) => HasValue ? Value : fallback;
}

/// <summary>Reads <see cref="Optional{T}"/> without knowing <c>T</c>.</summary>
public interface IOptional
{
    bool HasValue { get; }

    object? BoxedValue { get; }
}

/// <summary>Helpers for <see cref="Optional{T}"/>.</summary>
[SuppressMessage("Naming", "CA1716", Justification = "Spec 0006 names it Optional<T>; the API is C# only.")]
public static class Optional
{
    /// <summary>The <c>T</c> of an <c>Optional&lt;T&gt;</c>, or null for any other type.</summary>
    public static Type? InnerType(Type type)
    {
        ArgumentNullException.ThrowIfNull(type);
        return type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Optional<>) ? type.GetGenericArguments()[0] : null;
    }

    /// <summary>
    /// A resolver modifier that refuses <c>null</c> for an <c>Optional&lt;T&gt;</c> property whose <c>T</c> is a reference
    /// type declared non nullable, the way <c>RespectNullableAnnotations</c> does for plain properties.
    /// </summary>
    internal static void RefuseNullForNonNullable(JsonTypeInfo typeInfo)
    {
        if (typeInfo.Kind != JsonTypeInfoKind.Object)
        {
            return;
        }

        var nullability = new NullabilityInfoContext();
        foreach (var property in typeInfo.Properties)
        {
            if (InnerType(property.PropertyType) is not { IsValueType: false }
                || property.AttributeProvider is not PropertyInfo member
                || property.Set is not { } set)
            {
                continue;
            }

            var info = nullability.Create(member);
            if (info.GenericTypeArguments is [{ ReadState: NullabilityState.NotNull }])
            {
                property.Set = (target, value) =>
                {
                    if (value is IOptional { HasValue: true, BoxedValue: null })
                    {
                        throw new JsonException("This field may not be null.");
                    }

                    set(target, value);
                };
            }
        }
    }
}

/// <summary>Makes the converter for each <see cref="Optional{T}"/>.</summary>
public sealed class OptionalJsonConverterFactory : JsonConverterFactory
{
    public override bool CanConvert(Type typeToConvert) => Optional.InnerType(typeToConvert) is not null;

    public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options)
    {
        var inner = Optional.InnerType(typeToConvert) ?? throw new ArgumentException("Not an Optional<T>.", nameof(typeToConvert));
        return (JsonConverter)Activator.CreateInstance(typeof(OptionalJsonConverter<>).MakeGenericType(inner))!;
    }

    private sealed class OptionalJsonConverter<T> : JsonConverter<Optional<T>>
    {
        public override bool HandleNull => true;

        public override Optional<T> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            try
            {
                return new(JsonSerializer.Deserialize<T>(ref reader, options)!);
            }
            catch (JsonException exception)
            {
                // The inner read stamps a path from its own root; a fresh exception with no path lets the outer read name
                // the field (spec 0006, invalid_type on the field), as it does for a plain property, and keeps the rest of
                // the path beside it. The message is dropped on purpose: it may quote the sent value.
                throw new OptionalJsonException(OptionalJsonException.PathOf(exception).TrimStart('$'));
            }
        }

        public override void Write(Utf8JsonWriter writer, Optional<T> value, JsonSerializerOptions options)
        {
            ArgumentNullException.ThrowIfNull(writer);
            if (value.HasValue)
            {
                JsonSerializer.Serialize(writer, value.Value, options);
            }
            else
            {
                writer.WriteNullValue();
            }
        }
    }
}

/// <summary>A value inside an <see cref="Optional{T}"/> failed to read: <see cref="JsonException.Path"/> names the field, this the place inside it.</summary>
[SuppressMessage("Design", "CA1032", Justification = "Made and read only by the JSON body rules.")]
internal sealed class OptionalJsonException(string innerPath) : JsonException("This field has the wrong type or may not be null.")
{
    /// <summary>The whole path of a failed read, such as <c>$.group.max</c>; empty when it has none.</summary>
    public static string PathOf(JsonException exception) => exception.Path + (exception as OptionalJsonException)?.InnerPath;

    /// <summary>The path below the field, such as <c>.max</c> or <c>[1]</c>; empty when the field itself is wrong.</summary>
    public string InnerPath { get; } = innerPath;
}
