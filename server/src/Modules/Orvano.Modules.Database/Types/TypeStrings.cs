using System.Globalization;
using System.Text;

namespace Orvano.Modules.Database.Types;

/// <summary>
/// The string escapers (spec 0036, AC-6). Every enum value reaches generated code only through one of these, so no
/// schema text can end a string and run.
/// </summary>
internal static class TypeStrings
{
    /// <summary>A double quoted TypeScript string literal holding <paramref name="value"/> exactly.</summary>
    public static string Ts(string value)
    {
        var text = new StringBuilder(value.Length + 2).Append('"');
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            switch (c)
            {
                case '\\': text.Append(@"\\"); break;
                case '"': text.Append("\\\""); break;
                case '\n': text.Append(@"\n"); break;
                case '\r': text.Append(@"\r"); break;
                case '\t': text.Append(@"\t"); break;
                default:
                    if (NeedsEscape(value, i))
                    {
                        text.Append(@"\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        text.Append(c);
                    }

                    break;
            }
        }

        return text.Append('"').ToString();
    }

    /// <summary>
    /// A regular double quoted C# string literal holding <paramref name="value"/> exactly (spec 0073, AC-11): <c>\\</c>,
    /// <c>\"</c> and every character <see cref="NeedsEscape"/> names as a <c>\u</c> escape, so no newline ends it.
    /// </summary>
    public static string CSharp(string value)
    {
        var text = new StringBuilder(value.Length + 2).Append('"');
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            switch (c)
            {
                case '\\': text.Append(@"\\"); break;
                case '"': text.Append("\\\""); break;
                default:
                    if (NeedsEscape(value, i))
                    {
                        text.Append(@"\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        text.Append(c);
                    }

                    break;
            }
        }

        return text.Append('"').ToString();
    }

    /// <summary>A single quoted Dart string literal holding <paramref name="value"/> exactly (no interpolation).</summary>
    public static string Dart(string value)
    {
        var text = new StringBuilder(value.Length + 2).Append('\'');
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            switch (c)
            {
                case '\\': text.Append(@"\\"); break;
                case '\'': text.Append(@"\'"); break;
                case '$': text.Append(@"\$"); break;
                case '\n': text.Append(@"\n"); break;
                case '\r': text.Append(@"\r"); break;
                case '\t': text.Append(@"\t"); break;
                default:
                    if (NeedsEscape(value, i))
                    {
                        text.Append(@"\u{").Append(((int)c).ToString("x", CultureInfo.InvariantCulture)).Append('}');
                    }
                    else
                    {
                        text.Append(c);
                    }

                    break;
            }
        }

        return text.Append('\'').ToString();
    }

    /// <summary>
    /// Control characters (C0, DEL, C1), the two JavaScript line separators and any lone surrogate (which UTF-8 cannot
    /// hold) are written as escapes.
    /// </summary>
    private static bool NeedsEscape(string value, int index)
    {
        var c = value[index];
        if (char.IsControl(c) || c is (char)0x2028 or (char)0x2029)
        {
            return true;
        }

        if (char.IsHighSurrogate(c))
        {
            return index + 1 >= value.Length || !char.IsLowSurrogate(value[index + 1]);
        }

        return char.IsLowSurrogate(c) && (index == 0 || !char.IsHighSurrogate(value[index - 1]));
    }
}
