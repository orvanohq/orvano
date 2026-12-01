using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Orvano.Infrastructure.Secrets;

/// <summary>
/// A secret in memory: a password, a client secret, a token (spec 0009, "The public surface"). It prints as
/// <c>[redacted]</c> everywhere (<see cref="ToString"/>, string interpolation, log templates, the debugger, JSON
/// output), so a careless log line or response never shows it. Its text comes out only through <see cref="Reveal"/>.
/// It is read from a JSON string, so a request type takes a secret as a <see cref="SecretValue"/> property; in the
/// contract it is a write only <c>password</c> string.
/// </summary>
[DebuggerDisplay("[redacted]")]
[JsonConverter(typeof(SecretValueJsonConverter))]
public sealed class SecretValue
{
    /// <summary>The text every redacted form shows.</summary>
    public const string Redacted = "[redacted]";

    /// <summary>The largest value: 65,536 bytes of <c>UTF-8</c>.</summary>
    public const int MaxBytes = 65_536;

    private readonly string _value;

    /// <summary>
    /// Wraps a value of 1 to 65,536 bytes of <c>UTF-8</c>. Throws <see cref="ArgumentException"/> (whose message never
    /// repeats the value) for an empty or longer value, or one that is not valid Unicode.
    /// </summary>
    public SecretValue(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var length = SecretFormat.Utf8Length(value, nameof(value));
        if (length is < 1 or > MaxBytes)
        {
            throw new ArgumentException($"A secret value is 1 to {MaxBytes} bytes of UTF-8.", nameof(value));
        }

        _value = value;
    }

    /// <summary>The secret's text. Call it only at the moment the secret is used, and never log what it returns.</summary>
    public string Reveal() => _value;

    /// <summary>Compares two secrets in time that does not depend on where they first differ.</summary>
    public bool FixedTimeEquals(SecretValue other)
    {
        ArgumentNullException.ThrowIfNull(other);
        var mine = SecretFormat.Utf8.GetBytes(_value);
        var theirs = SecretFormat.Utf8.GetBytes(other._value);
        try
        {
            return CryptographicOperations.FixedTimeEquals(mine, theirs);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(mine);
            CryptographicOperations.ZeroMemory(theirs);
        }
    }

    /// <summary>Always <c>[redacted]</c>.</summary>
    public override string ToString() => Redacted;
}

/// <summary>
/// Reads a <see cref="SecretValue"/> from a JSON string and writes the JSON string <c>[redacted]</c>. A token that is
/// not a string, an empty string, one that is not valid Unicode or one over the size limit gives a
/// <see cref="JsonException"/> whose message never repeats the value, so the body error of spec 0006 answers.
/// </summary>
public sealed class SecretValueJsonConverter : JsonConverter<SecretValue>
{
    /// <inheritdoc />
    public override SecretValue Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException("A secret must be a JSON string.");
        }

        string text;
        try
        {
            text = reader.GetString() ?? throw new JsonException("A secret must be a JSON string.");
        }
        catch (InvalidOperationException)
        {
            throw new JsonException("A secret must be valid Unicode.");
        }

        try
        {
            return new SecretValue(text);
        }
        catch (ArgumentException)
        {
            throw new JsonException($"A secret must be 1 to {SecretValue.MaxBytes} bytes of valid UTF-8.");
        }
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, SecretValue value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStringValue(SecretValue.Redacted);
    }
}
