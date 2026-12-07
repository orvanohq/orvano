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

    [Fact]
    public void A_token_works_only_before_it_expires_and_under_five_wrong_tries()
    {
        // covers: AC-8 (expired at now >= expires_at, exhausted at 5)
        var now = DateTimeOffset.UtcNow;
        var token = new SignInToken("ada@example.com", SignInTokenKinds.Passcode, "Ada@example.com", new byte[32], true, 0, now.AddMinutes(-10), now.AddTicks(1));

        Assert.True(token.IsUsable(now));
        Assert.False(token.IsUsable(now.AddTicks(1)));
        Assert.True((token with { FailedAttempts = Passcode.MaxFailedAttempts - 1 }).IsUsable(now));
        Assert.False((token with { FailedAttempts = Passcode.MaxFailedAttempts }).IsUsable(now));
    }

    [Fact]
    public void Hashes_of_different_lengths_never_match()
    {
        byte[] hash = new byte[32];

        Assert.False(Passcode.Matches(hash, new byte[31]));
        Assert.False(Passcode.Matches(hash, []));
    }

    [Fact]
    public void A_send_never_prints_its_link_code_or_hash()
    {
        // covers: AC-11 (nothing that logs the send can show its secret)
        var send = new PasswordlessSend(SignInTokenKinds.Passcode, [0xAB, 0xCD], "https://app.example.com/?orvano_token=ore_secret", "123456", true);

        var text = send.ToString();

        Assert.DoesNotContain("123456", text, StringComparison.Ordinal);
        Assert.DoesNotContain("ore_secret", text, StringComparison.Ordinal);
        Assert.DoesNotContain("ABCD", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("passcode", text, StringComparison.Ordinal);
    }
}
