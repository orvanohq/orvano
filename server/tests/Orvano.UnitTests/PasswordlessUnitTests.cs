using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Auth.Passwordless;
using Orvano.Wire.Ids;

namespace Orvano.UnitTests;

/// <summary>The keyed hash and the passcode format of spec 0021 (AC-6, AC-7, AC-14), with no database.</summary>
public sealed class PasswordlessUnitTests
{
    private static KeyedHash Keyed(byte[]? master = null) =>
        new(new MasterKeyring(Options.Create(new SecretsOptions { MasterKey = Convert.ToBase64String(master ?? RandomKey()) })));

    private static byte[] RandomKey() => System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);

    [Fact]
    public void One_purpose_gives_one_key_two_purposes_and_two_master_keys_differ()
    {
        var master = RandomKey();
        var keyed = Keyed(master);
        byte[] data = [1, 2, 3];

        var first = keyed.Compute("auth.passcode", data);
        Assert.Equal(32, first.Length);
        Assert.Equal(first, keyed.Compute("auth.passcode", data));
        Assert.Equal(first, Keyed(master).Compute("auth.passcode", data));
        Assert.NotEqual(first, keyed.Compute("auth.other_purpose", data));
        Assert.NotEqual(first, Keyed().Compute("auth.passcode", data));
        Assert.NotEqual(first, keyed.Compute("auth.passcode", [1, 2, 4]));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Auth.passcode")]
    [InlineData("1auth")]
    [InlineData("auth passcode")]
    [InlineData("auth-passcode")]
    public void A_bad_purpose_throws(string purpose) =>
        Assert.Throws<ArgumentException>(() => Keyed().Compute(purpose, [1]));

    [Fact]
    public void A_passcode_is_six_digits_with_leading_zeros_kept()
    {
        for (var i = 0; i < 200; i++)
        {
            Assert.Matches("^[0-9]{6}$", Passcode.Generate());
        }
    }

    [Theory]
    [InlineData("123456", "123456")]
    [InlineData(" 012345 ", "012345")]
    [InlineData("123 456", "123456")]
    [InlineData("123-456", "123456")]
    [InlineData("1 2-3 4-5 6", "123456")]
    public void A_typed_code_is_normalized(string typed, string expected)
    {
        Assert.True(Passcode.TryNormalize(typed, out var code));
        Assert.Equal(expected, code);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("12345")]
    [InlineData("1234567")]
    [InlineData("12345a")]
    [InlineData("１２３４５６")]
    [InlineData("123_456")]
    [InlineData("123.456")]
    public void A_malformed_code_is_refused(string? typed) => Assert.False(Passcode.TryNormalize(typed, out _));

    [Fact]
    public void The_passcode_hash_binds_the_project_the_email_and_the_code()
    {
        var keyed = Keyed();
        var project = ProjectId.New();
        var hash = Passcode.Hash(keyed, project, "ada@example.com", "123456");

        Assert.True(Passcode.Matches(hash, Passcode.Hash(keyed, project, "ada@example.com", "123456")));
        Assert.False(Passcode.Matches(hash, Passcode.Hash(keyed, ProjectId.New(), "ada@example.com", "123456")));
        Assert.False(Passcode.Matches(hash, Passcode.Hash(keyed, project, "ada@example.org", "123456")));
        Assert.False(Passcode.Matches(hash, Passcode.Hash(keyed, project, "ada@example.com", "123457")));
        Assert.NotEqual(System.Security.Cryptography.SHA256.HashData("123456"u8), hash);
    }
}
