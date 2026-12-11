using System.Security.Cryptography;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Storage.Files;
using Orvano.Wire.Ids;

namespace Orvano.UnitTests;

/// <summary>Signed link signatures and their <c>expires</c> grammar (spec 0043, AC-11 and AC-12).</summary>
public sealed class SignedLinkUnitTests
{
    private static readonly ProjectId Project = ProjectId.New();
    private static readonly FileId File = FileId.New();
    private static readonly Guid Blob = Guid.CreateVersion7();
    private const long Expires = 1_765_364_400;

    private sealed class Hmac(byte[] key) : IKeyedHash
    {
        public byte[] Compute(string purpose, ReadOnlySpan<byte> data)
        {
            Assert.Equal(SignedLinks.Purpose, purpose);
            return HMACSHA256.HashData(key, data);
        }
    }

    private static readonly Hmac Key = new(RandomNumberGenerator.GetBytes(32));

    [Fact]
    public void A_transform_link_signs_v2_and_never_verifies_as_v1_or_another_transform()
    {
        const string Thumb = "w=40;h=0;fit=cover;format=webp;q=80";
        var plain = SignedLinks.Sign(Key, Project, "photos", File, Blob, Expires);
        var thumb = SignedLinks.Sign(Key, Project, "photos", File, Blob, Expires, Thumb);
        Assert.NotEqual(plain, thumb);
        Assert.True(SignedLinks.Verify(Key, Project, "photos", File, Blob, Expires, thumb, Thumb));
        Assert.False(SignedLinks.Verify(Key, Project, "photos", File, Blob, Expires, thumb));
        Assert.False(SignedLinks.Verify(Key, Project, "photos", File, Blob, Expires, plain, Thumb));
        Assert.False(SignedLinks.Verify(Key, Project, "photos", File, Blob, Expires, thumb, "w=41;h=0;fit=cover;format=webp;q=80"));
        Assert.False(SignedLinks.Verify(Key, Project, "photos", File, Guid.CreateVersion7(), Expires, thumb, Thumb));

        // The v2 message is v1's fields plus the link text on its own line.
        var message = $"v2\n{Project}\nphotos\n{File}\n{Blob:N}\n{Expires}\n{Thumb}";
        Assert.Equal(System.Buffers.Text.Base64Url.EncodeToString(Key.Compute(SignedLinks.Purpose, System.Text.Encoding.UTF8.GetBytes(message))), thumb);
    }

    [Fact]
    public void A_signature_is_43_base64url_characters_and_verifies_only_for_its_own_fields()
    {
        var signature = SignedLinks.Sign(Key, Project, "photos", File, Blob, Expires);
        Assert.Matches("^[A-Za-z0-9_-]{43}$", signature);
        Assert.True(SignedLinks.Verify(Key, Project, "photos", File, Blob, Expires, signature));

        Assert.False(SignedLinks.Verify(Key, ProjectId.New(), "photos", File, Blob, Expires, signature));
        Assert.False(SignedLinks.Verify(Key, Project, "other", File, Blob, Expires, signature));
        Assert.False(SignedLinks.Verify(Key, Project, "photos", FileId.New(), Blob, Expires, signature));
        Assert.False(SignedLinks.Verify(Key, Project, "photos", File, Guid.CreateVersion7(), Expires, signature));
        Assert.False(SignedLinks.Verify(Key, Project, "photos", File, Blob, Expires + 1, signature));
        Assert.False(SignedLinks.Verify(new Hmac(RandomNumberGenerator.GetBytes(32)), Project, "photos", File, Blob, Expires, signature));
    }

    [Fact]
    public void A_signature_in_any_other_spelling_is_refused()
    {
        var signature = SignedLinks.Sign(Key, Project, "photos", File, Blob, Expires);
        string[] spellings =
        [
            signature + "=",
            signature[..42],
            signature + "A",
            signature.Replace('-', '+').Replace('_', '/'),
            " " + signature[1..],
            "",
        ];
        foreach (var spelling in spellings.Where(s => s != signature))
        {
            Assert.False(SignedLinks.Verify(Key, Project, "photos", File, Blob, Expires, spelling), spelling);
        }

        // The last character carries 2 spare bits: a different character with the same top 4 bits decodes to the same
        // bytes, and must still be refused, so a link has exactly one spelling.
        var last = signature[^1];
        var alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
        var index = alphabet.IndexOf(last, StringComparison.Ordinal);
        var twin = alphabet[(index & ~0b11) | ((index + 1) & 0b11)];
        Assert.False(SignedLinks.Verify(Key, Project, "photos", File, Blob, Expires, signature[..^1] + twin));
    }

    [Theory]
    [InlineData("1765364400", true)]
    [InlineData("1", true)]
    [InlineData("99999999999", true)]
    [InlineData("0", false)]
    [InlineData("01765364400", false)]
    [InlineData("999999999999", false)]
    [InlineData("-5", false)]
    [InlineData("+5", false)]
    [InlineData("1.5", false)]
    [InlineData(" 5", false)]
    [InlineData("١٢", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Expires_is_plain_digits_with_no_leading_zero(string? text, bool valid) =>
        Assert.Equal(valid, SignedLinks.TryParseExpires(text, out _));
}
