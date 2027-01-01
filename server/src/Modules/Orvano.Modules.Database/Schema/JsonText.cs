using System.Text.Json;

namespace Orvano.Modules.Database.Schema;

/// <summary>
/// Whether a JSON value's text can be read: the parser takes a <c>\u</c> escape of half a surrogate pair, which is no
/// character and which Postgres refuses, and only reading the string or name fails.
/// </summary>
internal static class JsonText
{
    /// <summary>False when a string or a name in <paramref name="value"/> holds a broken escape.</summary>
    public static bool IsWhole(JsonElement value)
    {
        try
        {
            Read(value);
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static void Read(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                _ = value.GetString();
                break;
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray())
                {
                    Read(item);
                }

                break;
            case JsonValueKind.Object:
                foreach (var property in value.EnumerateObject())
                {
                    _ = property.Name;
                    Read(property.Value);
                }

                break;
        }
    }
}
