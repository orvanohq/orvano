using System.Text;

namespace Orvano.Modules.Auth.Domain;

/// <summary>
/// The NFKC form emails and passwords are compared in. A text holding U+FFFE, which is no character, or half of a
/// surrogate pair has none: <see cref="string.Normalize(NormalizationForm)"/> throws on it, so every caller asks first.
/// </summary>
internal static class NormalForm
{
    private const char NotACharacter = '\uFFFE';

    /// <summary>Whether the text has a normal form.</summary>
    public static bool Exists(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == NotACharacter)
            {
                return false;
            }

            if (char.IsSurrogate(text[i]) && !(i + 1 < text.Length && char.IsSurrogatePair(text[i], text[++i])))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The normal form of any text: U+FFFD stands in for each part that has none, so this never throws.</summary>
    public static string OfAny(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!Exists(text))
        {
            // Enumerating runes already answers U+FFFD for half a pair.
            text = string.Concat(text.EnumerateRunes()).Replace(NotACharacter, (char)Rune.ReplacementChar.Value);
        }

        return text.Normalize(NormalizationForm.FormKC);
    }
}
