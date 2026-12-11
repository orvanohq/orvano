using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Orvano.Wire.Errors;

namespace Orvano.Modules.Storage.Transforms;

/// <summary>How the image fills its box (spec 0049, AC-3).</summary>
internal enum TransformFit
{
    /// <summary>Fill the box and crop the centre (the default).</summary>
    Cover,

    /// <summary>Fit inside the box, keeping the aspect ratio.</summary>
    Contain,

    /// <summary>Stretch to the box.</summary>
    Fill,
}

/// <summary>The asked output format (spec 0049, AC-4).</summary>
internal enum TransformFormat
{
    /// <summary>The source's own format (PNG for a GIF), the default.</summary>
    Origin,

    Jpeg,

    Png,

    Webp,
}

/// <summary>
/// The five transform parameters of one request (spec 0049, AC-2): checked from the query text alone, before any lookup.
/// <see cref="Present"/> holds the keys that were sent, so a link carries back exactly what it was given (AC-15).
/// </summary>
internal sealed record TransformParams(int? Width, int? Height, TransformFit Fit, TransformFormat Format, int Quality, IReadOnlySet<string> Present)
{
    /// <summary>The query keys, in the order links carry them.</summary>
    public static readonly string[] Keys = ["w", "h", "fit", "format", "q"];

    public const int DefaultQuality = 80;

    /// <summary>
    /// The link text a <c>v2</c> signature covers (AC-15): built from the parsed values with the defaults filled in, so
    /// two queries that normalize alike are the same transform.
    /// </summary>
    public string LinkText => string.Create(CultureInfo.InvariantCulture,
        $"w={Width ?? 0};h={Height ?? 0};fit={FitName(Fit)};format={FormatName(Format)};q={Quality}");

    /// <summary>The query the given parameters make, in the order of <see cref="Keys"/> (no leading <c>?</c> or <c>&amp;</c>).</summary>
    public string QueryText
    {
        get
        {
            var parts = new List<string>(5);
            foreach (var key in Keys)
            {
                if (!Present.Contains(key))
                {
                    continue;
                }

                var value = key switch
                {
                    "w" => Width!.Value.ToString(CultureInfo.InvariantCulture),
                    "h" => Height!.Value.ToString(CultureInfo.InvariantCulture),
                    "fit" => FitName(Fit),
                    "format" => FormatName(Format),
                    _ => Quality.ToString(CultureInfo.InvariantCulture),
                };
                parts.Add($"{key}={value}");
            }

            return string.Join('&', parts);
        }
    }

    public static string FitName(TransformFit fit) => fit switch
    {
        TransformFit.Contain => "contain",
        TransformFit.Fill => "fill",
        _ => "cover",
    };

    public static string FormatName(TransformFormat format) => format switch
    {
        TransformFormat.Jpeg => "jpeg",
        TransformFormat.Png => "png",
        TransformFormat.Webp => "webp",
        _ => "origin",
    };

    /// <summary>Whether the query holds any of the five keys (an empty value counts: AC-2).</summary>
    public static bool AnyIn(IReadOnlyList<KeyValuePair<string, string>> query)
    {
        ArgumentNullException.ThrowIfNull(query);
        return query.Any(pair => Keys.Contains(pair.Key, StringComparer.Ordinal));
    }

    /// <summary>
    /// Reads the five keys from <paramref name="query"/> (case sensitive). Answers <see langword="null"/> and no errors when
    /// none is present; the parameters when every present key is valid; otherwise the field errors (AC-2).
    /// </summary>
    public static TransformParams? Parse(IReadOnlyList<KeyValuePair<string, string>> query, int maxDimension, out IReadOnlyList<FieldError> errors)
    {
        ArgumentNullException.ThrowIfNull(query);
        var problems = new List<FieldError>();
        errors = problems;
        var present = new HashSet<string>(StringComparer.Ordinal);
        int? width = null;
        int? height = null;
        var fit = TransformFit.Cover;
        var format = TransformFormat.Origin;
        var quality = DefaultQuality;
        var sent = query.GroupBy(pair => pair.Key, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Select(pair => pair.Value).ToList(), StringComparer.Ordinal);

        foreach (var key in Keys)
        {
            if (!sent.TryGetValue(key, out var values))
            {
                continue;
            }

            present.Add(key);
            if (values.Count != 1)
            {
                problems.Add(new FieldError("query", key, "repeated", $"{key} is given at most once."));
                continue;
            }

            var text = values[0];
            switch (key)
            {
                case "w":
                case "h":
                    if (!TryParseNumber(text, 5, out var size))
                    {
                        problems.Add(new FieldError("query", key, "invalid", $"{key} is a whole number of pixels from 1 to {maxDimension}."));
                    }
                    else if (size > maxDimension)
                    {
                        problems.Add(new FieldError("query", key, "out_of_range", $"{key} is at most {maxDimension} pixels."));
                    }
                    else if (key == "w")
                    {
                        width = size;
                    }
                    else
                    {
                        height = size;
                    }

                    break;
                case "fit":
                    TransformFit? parsedFit = text switch
                    {
                        "cover" => TransformFit.Cover,
                        "contain" => TransformFit.Contain,
                        "fill" => TransformFit.Fill,
                        _ => null,
                    };
                    if (parsedFit is null)
                    {
                        problems.Add(new FieldError("query", key, "invalid", "fit is cover, contain or fill."));
                    }
                    else
                    {
                        fit = parsedFit.Value;
                    }

                    break;
                case "format":
                    TransformFormat? parsedFormat = text switch
                    {
                        "origin" => TransformFormat.Origin,
                        "jpeg" => TransformFormat.Jpeg,
                        "png" => TransformFormat.Png,
                        "webp" => TransformFormat.Webp,
                        _ => null,
                    };
                    if (parsedFormat is null)
                    {
                        problems.Add(new FieldError("query", key, "invalid", "format is origin, jpeg, png or webp."));
                    }
                    else
                    {
                        format = parsedFormat.Value;
                    }

                    break;
                default:
                    if (!TryParseNumber(text, 3, out var q))
                    {
                        problems.Add(new FieldError("query", key, "invalid", "q is a whole number from 1 to 100."));
                    }
                    else if (q > 100)
                    {
                        problems.Add(new FieldError("query", key, "out_of_range", "q is at most 100."));
                    }
                    else
                    {
                        quality = q;
                    }

                    break;
            }
        }

        if (present.Count == 0 || problems.Count > 0)
        {
            return null;
        }

        return new TransformParams(width, height, fit, format, quality, present);
    }

    // 1 to maxDigits ASCII digits with no leading zero.
    private static bool TryParseNumber(string text, int maxDigits, out int value)
    {
        value = 0;
        if (text.Length is 0 || text.Length > maxDigits || text[0] == '0' || !text.All(char.IsAsciiDigit))
        {
            return false;
        }

        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }
}

/// <summary>A source image format Orvano transforms (spec 0049, AC-5).</summary>
internal enum SourceFormat
{
    Jpeg,
    Png,
    Webp,
    Gif,
}

/// <summary>An output format, with its type and extension.</summary>
internal enum OutputFormat
{
    Jpeg,
    Png,
    Webp,
}

/// <summary>
/// One transform resolved against a file's type and the settings (spec 0049, "Transform texts"): the box, the fit, the
/// output format and quality, and the cache key, the SHA-256 of the resolved text.
/// </summary>
internal sealed record TransformPlan(int BoxWidth, int BoxHeight, TransformFit Fit, SourceFormat Source, OutputFormat Output, int Quality)
{
    /// <summary>
    /// The engine version (spec 0049): bump it whenever the output for the same input changes (a SkiaSharp upgrade that
    /// changes encoding, any change to the pixel pipeline), so earlier results are never served as new.
    /// </summary>
    public const string Engine = "t1";

    /// <summary>The source type for a stored MIME type, or <see langword="null"/> when Orvano does not transform it.</summary>
    public static SourceFormat? SourceOf(string mimeType) => mimeType switch
    {
        "image/jpeg" => SourceFormat.Jpeg,
        "image/png" => SourceFormat.Png,
        "image/webp" => SourceFormat.Webp,
        "image/gif" => SourceFormat.Gif,
        _ => null,
    };

    /// <summary>Resolves <paramref name="request"/> for a source of <paramref name="source"/> (AC-3, AC-4).</summary>
    public static TransformPlan Resolve(TransformParams request, SourceFormat source, int maxDimension)
    {
        ArgumentNullException.ThrowIfNull(request);
        var output = request.Format switch
        {
            TransformFormat.Jpeg => OutputFormat.Jpeg,
            TransformFormat.Png => OutputFormat.Png,
            TransformFormat.Webp => OutputFormat.Webp,
            _ => source switch
            {
                SourceFormat.Jpeg => OutputFormat.Jpeg,
                SourceFormat.Webp => OutputFormat.Webp,
                _ => OutputFormat.Png,
            },
        };
        var oneSide = request.Width is null || request.Height is null;
        return new TransformPlan(
            request.Width ?? maxDimension,
            request.Height ?? maxDimension,
            oneSide ? TransformFit.Contain : request.Fit,
            source,
            output,
            output == OutputFormat.Png ? 0 : request.Quality);
    }

    /// <summary>The resolved text the cache key hashes.</summary>
    public string ResolvedText => string.Create(CultureInfo.InvariantCulture,
        $"{Engine};w={BoxWidth};h={BoxHeight};fit={TransformParams.FitName(Fit)};format={OutputName};q={Quality}");

    /// <summary>The cache key: the lowercase hex SHA-256 of <see cref="ResolvedText"/>.</summary>
    public string Key => Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(ResolvedText)));

    /// <summary>The output format's name in the resolved text.</summary>
    public string OutputName => Output switch
    {
        OutputFormat.Jpeg => "jpeg",
        OutputFormat.Png => "png",
        _ => "webp",
    };

    public string ContentType => Output switch
    {
        OutputFormat.Jpeg => "image/jpeg",
        OutputFormat.Png => "image/png",
        _ => "image/webp",
    };

    /// <summary>The output's file extension, with its dot.</summary>
    public string Extension => Output switch
    {
        OutputFormat.Jpeg => ".jpg",
        OutputFormat.Png => ".png",
        _ => ".webp",
    };

    /// <summary>The download name (AC-13): the extension <see cref="Path.GetExtension(string)"/> finds replaced, else appended.</summary>
    public string NameFor(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var extension = Path.GetExtension(name);
        var stem = name[..^extension.Length];
        if (extension.Length == 0 || stem.Length == 0 || stem.EndsWith('/'))
        {
            return name + Extension;
        }

        return stem + Extension;
    }

    /// <summary>The ETag of the output (AC-13): the source's SHA-256 and the first 16 hex characters of the key.</summary>
    public string ETagFor(string sha256Hex) => $"\"{sha256Hex}-{Key[..16]}\"";
}
