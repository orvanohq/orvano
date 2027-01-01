namespace Orvano.Infrastructure.Archives;

// Shared by Functions' SourcePackage (spec 0055) and Sites' SiteArchive (spec 0076).

/// <summary>
/// Reads the compression method and encryption flag of each zip entry from the central directory, in its order (the
/// order <see cref="System.IO.Compression.ZipArchive.Entries"/> keeps), since <see cref="System.IO.Compression.ZipArchiveEntry"/> does not say which method an entry uses.
/// </summary>
public static class ZipDirectory
{
    /// <summary>The refusal every malformed directory answers.</summary>
    public const string NotAZip = "the upload is not a readable zip";

    /// <summary>The stored method.</summary>
    public const int Stored = 0;

    /// <summary>The deflate method.</summary>
    public const int Deflate = 8;

    private const uint EndSignature = 0x06054b50;
    private const uint Zip64LocatorSignature = 0x07064b50;
    private const uint Zip64EndSignature = 0x06064b50;
    private const uint EntrySignature = 0x02014b50;

    /// <summary>One entry's method and encryption flag.</summary>
    /// <param name="Method">The compression method.</param>
    /// <param name="Encrypted">Whether the entry is encrypted.</param>
    public readonly record struct Header(int Method, bool Encrypted);

    /// <summary>Reads the headers of a seekable zip, then puts the stream back at 0.</summary>
    /// <exception cref="InvalidDataException">The central directory is missing or malformed.</exception>
    public static IReadOnlyList<Header> Read(Stream zip)
    {
        ArgumentNullException.ThrowIfNull(zip);
        var length = zip.Length;
        var tailLength = (int)Math.Min(length, 22 + 65535);
        var tail = new byte[tailLength];
        zip.Position = length - tailLength;
        zip.ReadExactly(tail);
        var end = -1;
        for (var i = tailLength - 22; i >= 0; i--)
        {
            if (U32(tail, i) == EndSignature)
            {
                end = i;
                break;
            }
        }

        if (end < 0)
        {
            throw new InvalidDataException(NotAZip);
        }

        long count = U16(tail, end + 10);
        long offset = U32(tail, end + 16);
        if (count == 0xFFFF || offset == 0xFFFFFFFF)
        {
            var buffer = new byte[56];
            var locator = length - tailLength + end - 20;
            if (locator >= 0)
            {
                zip.Position = locator;
                zip.ReadExactly(buffer.AsSpan(0, 20));
            }

            if (U32(buffer, 0) == Zip64LocatorSignature)
            {
                var record = (long)U64(buffer, 8);
                if (record < 0 || record > length - 56)
                {
                    throw new InvalidDataException(NotAZip);
                }

                zip.Position = record;
                zip.ReadExactly(buffer);
                if (U32(buffer, 0) != Zip64EndSignature)
                {
                    throw new InvalidDataException(NotAZip);
                }

                count = (long)U64(buffer, 32);
                offset = (long)U64(buffer, 48);
            }
            else if (offset == 0xFFFFFFFF)
            {
                throw new InvalidDataException(NotAZip);
            }

            // With no ZIP64 record, 65,535 is the count itself: some tools write a zip of exactly that many entries so.
        }

        if (offset < 0 || offset > length || count > 1_000_000)
        {
            throw new InvalidDataException(NotAZip);
        }

        var headers = new List<Header>((int)count);
        var fixedPart = new byte[46];
        zip.Position = offset;
        for (var n = 0; n < count; n++)
        {
            if (zip.Position + 46 > length)
            {
                throw new InvalidDataException(NotAZip);
            }

            zip.ReadExactly(fixedPart);
            if (U32(fixedPart, 0) != EntrySignature)
            {
                throw new InvalidDataException(NotAZip);
            }

            var flags = U16(fixedPart, 8);
            headers.Add(new Header(U16(fixedPart, 10), (flags & 1) != 0));
            zip.Position += U16(fixedPart, 28) + U16(fixedPart, 30) + U16(fixedPart, 32);
        }

        zip.Position = 0;
        return headers;
    }

    private static int U16(byte[] b, int i) => System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(i));

    private static uint U32(byte[] b, int i) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(i));

    private static ulong U64(byte[] b, int i) => System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(i));
}
