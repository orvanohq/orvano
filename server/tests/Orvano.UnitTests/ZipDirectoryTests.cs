using System.Buffers.Binary;
using Orvano.Infrastructure.Archives;

namespace Orvano.UnitTests;

/// <summary>The zip directory reader shared by function sources and site archives (specs 0055 and 0076).</summary>
public sealed class ZipDirectoryTests
{
    [Theory]
    [InlineData(65_534)]
    [InlineData(65_535)]
    public void A_zip_with_no_zip64_record_keeps_its_own_count_up_to_the_largest_it_can_hold(int count)
    {
        var headers = Read(Directory(count));

        Assert.Equal(count, headers.Count);
        Assert.All(headers, h => Assert.Equal(new ZipDirectory.Header(ZipDirectory.Deflate, false), h));
    }

    [Fact]
    public void A_zip_whose_directory_is_said_to_be_elsewhere_with_no_zip64_record_is_refused()
    {
        var zip = Directory(65_535);
        BinaryPrimitives.WriteUInt32LittleEndian(zip.AsSpan(zip.Length - 6), 0xFFFFFFFF);

        Assert.Throws<InvalidDataException>(() => Read(zip));
    }

    [Fact]
    public void A_zip_that_claims_more_entries_than_it_holds_is_refused()
    {
        var zip = Directory(3);
        BinaryPrimitives.WriteUInt16LittleEndian(zip.AsSpan(zip.Length - 12), 0xFFFF);

        Assert.Throws<InvalidDataException>(() => Read(zip));
    }

    [Fact]
    public void A_zip_with_more_entries_than_the_cap_is_refused_and_one_at_the_cap_is_read()
    {
        Assert.Equal(3, Read(Directory(3), maxEntries: 3).Count);
        Assert.Throws<NotSupportedException>(() => Read(Directory(4), maxEntries: 3));
    }

    private static IReadOnlyList<ZipDirectory.Header> Read(byte[] zip, int maxEntries = 1_000_000) =>
        ZipDirectory.Read(new MemoryStream(zip), maxEntries, () => new NotSupportedException("over the cap"));

    // Only the directory and its end record: the entries have no name and no data, which the reader never looks at.
    private static byte[] Directory(int count)
    {
        var zip = new byte[(count * 46) + 22];
        for (var i = 0; i < count; i++)
        {
            var entry = zip.AsSpan(i * 46);
            BinaryPrimitives.WriteUInt32LittleEndian(entry, 0x02014b50);
            BinaryPrimitives.WriteUInt16LittleEndian(entry[10..], ZipDirectory.Deflate);
        }

        var end = zip.AsSpan(count * 46);
        BinaryPrimitives.WriteUInt32LittleEndian(end, 0x06054b50);
        BinaryPrimitives.WriteUInt16LittleEndian(end[8..], (ushort)count);
        BinaryPrimitives.WriteUInt16LittleEndian(end[10..], (ushort)count);
        BinaryPrimitives.WriteUInt32LittleEndian(end[12..], (uint)(count * 46));
        return zip;
    }
}
