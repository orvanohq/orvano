using System.Net.Http.Headers;

namespace Orvano.Sdk;

/// <summary>
/// A file to send in a form body (spec 0041), such as <c>file.upload</c>'s. Bytes can be sent again when a call is
/// retried; a stream is read once, so a call carrying one is never retried.
/// </summary>
public sealed class OrvanoUpload
{
    private OrvanoUpload(byte[]? bytes, Stream? stream, long? length, string fileName, string contentType)
    {
        Bytes = bytes;
        Stream = stream;
        Length = length;
        FileName = fileName;
        ContentType = contentType;
    }

    /// <summary>The file name the part carries.</summary>
    public string FileName { get; }

    /// <summary>The media type the part carries.</summary>
    public string ContentType { get; }

    /// <summary>The length in bytes when it is known.</summary>
    public long? Length { get; }

    /// <summary>Whether the upload can be sent again: true for bytes, false for a stream.</summary>
    public bool IsReplayable => Bytes is not null;

    internal byte[]? Bytes { get; }

    internal Stream? Stream { get; }

    /// <summary>An upload of bytes held in memory.</summary>
    /// <param name="bytes">The file's bytes.</param>
    /// <param name="fileName">The file name, such as <c>avatar.png</c>.</param>
    /// <param name="contentType">The media type; <c>application/octet-stream</c> when you leave it out.</param>
    public static OrvanoUpload FromBytes(byte[] bytes, string fileName, string contentType = "application/octet-stream")
    {
        ArgumentNullException.ThrowIfNull(bytes);
        Check(fileName, contentType);
        return new OrvanoUpload(bytes, null, bytes.LongLength, fileName, contentType);
    }

    /// <summary>An upload read from a stream once. The SDK never disposes the stream.</summary>
    /// <param name="stream">A readable stream.</param>
    /// <param name="fileName">The file name, such as <c>report.pdf</c>.</param>
    /// <param name="contentType">The media type; <c>application/octet-stream</c> when you leave it out.</param>
    /// <param name="length">The length in bytes, when you know it and the stream cannot tell. With no length at all the upload is sent without an idempotency key of the SDK.</param>
    public static OrvanoUpload FromStream(Stream stream, string fileName, string contentType = "application/octet-stream", long? length = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead)
        {
            throw new ArgumentException("The stream must be readable.", nameof(stream));
        }

        Check(fileName, contentType);
        if (length is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length), "The length cannot be negative.");
        }

        var known = length ?? (stream.CanSeek ? stream.Length - stream.Position : null);
        return new OrvanoUpload(null, stream, known, fileName, contentType);
    }

    private static void Check(string fileName, string contentType)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentType);
        if (fileName.Any(char.IsControl) || contentType.Any(char.IsControl))
        {
            throw new ArgumentException("The file name and content type cannot hold control characters.");
        }

        if (!MediaTypeHeaderValue.TryParse(contentType, out _))
        {
            throw new ArgumentException("The content type must be a media type such as image/png.", nameof(contentType));
        }
    }
}

/// <summary>A <c>multipart/form-data</c> body the generated code builds part by part (spec 0041).</summary>
internal sealed class OrvanoForm
{
    private readonly List<FormPart> _parts = [];

    /// <summary>The parts in the order they were added.</summary>
    public IReadOnlyList<FormPart> Parts => _parts;

    /// <summary>Whether every part can be sent again.</summary>
    public bool IsReplayable => _parts.All(p => p.Upload is null || p.Upload.IsReplayable);

    /// <summary>Whether the length of every part is known, so the request can name its own.</summary>
    public bool HasLength => _parts.All(p => p.Upload is null or { Length: not null });

    /// <summary>Adds a text part.</summary>
    public OrvanoForm Text(string name, string? value)
    {
        if (value is not null)
        {
            _parts.Add(new FormPart(name, value, null, null));
        }

        return this;
    }

    /// <summary>Adds an <c>application/json</c> part.</summary>
    public OrvanoForm Json(string name, byte[]? json)
    {
        if (json is not null)
        {
            _parts.Add(new FormPart(name, null, json, null));
        }

        return this;
    }

    /// <summary>Adds the file part.</summary>
    public OrvanoForm File(string name, OrvanoUpload? upload)
    {
        if (upload is not null)
        {
            _parts.Add(new FormPart(name, null, null, upload));
        }

        return this;
    }

    /// <summary>One part: exactly one of text, JSON or a file.</summary>
    internal sealed record FormPart(string Name, string? Text, byte[]? Json, OrvanoUpload? Upload);
}
