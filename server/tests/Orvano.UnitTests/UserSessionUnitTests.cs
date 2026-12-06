using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Orvano.Modules.Auth;
using Orvano.Modules.Auth.SigningKeys;
using Orvano.Modules.Auth.Users;
using Orvano.Modules.Auth.UserSessions;

namespace Orvano.UnitTests;

/// <summary>The pure rules behind end user sessions (spec 0016): the refresh token, the session limits, key status, the email and the settings.</summary>
public sealed partial class UserSessionUnitTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    [GeneratedRegex("^orr_[0-9a-hjkmnp-tv-z]{48}$")]
    private static partial Regex RefreshFormat();

    // covers: AC-2 (format, 30 random bytes, only the SHA-256 is stored)
    [Fact]
    public void A_new_refresh_token_has_the_orr_form_differs_each_time_and_parses_back()
    {
        var tokens = Enumerable.Range(0, 200).Select(_ => RefreshToken.Generate().Reveal()).ToList();

        Assert.All(tokens, token => Assert.Matches(RefreshFormat(), token));
        Assert.Equal(tokens.Count, tokens.Distinct(StringComparer.Ordinal).Count());
        Assert.True(RefreshToken.TryParse(tokens[0], out var parsed));
        Assert.Equal(tokens[0], parsed.Reveal());
    }

    [Fact]
    public void A_refresh_token_uses_every_letter_of_the_alphabet_over_many_draws()
    {
        var seen = new HashSet<char>();
        for (var i = 0; i < 500; i++)
        {
            seen.UnionWith(RefreshToken.Generate().Reveal()[RefreshToken.Prefix.Length..]);
        }

        Assert.Equal("0123456789abcdefghjkmnpqrstvwxyz".ToHashSet(), seen);
    }

    // covers: AC-2, AC-17 (the row holds SHA-256 of the UTF-8 text; the token never prints itself)
    [Fact]
    public void The_hash_is_sha256_of_the_utf8_text_and_printing_the_token_hides_it()
    {
        var token = RefreshToken.Generate();

        Assert.Equal(SHA256.HashData(Encoding.UTF8.GetBytes(token.Reveal())), token.Hash);
        Assert.Equal("orr_[redacted]", token.ToString());
        Assert.DoesNotContain(token.Reveal(), $"{token}", StringComparison.Ordinal);
    }

    // covers: AC-10 (a token that does not match the format is refresh_token_invalid without a lookup)
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("orr_")]
    [InlineData("orr_00000000000000000000000000000000000000000000000")]
    [InlineData("orr_0000000000000000000000000000000000000000000000000")]
    [InlineData("ork_000000000000000000000000000000000000000000000000")]
    [InlineData("ORR_000000000000000000000000000000000000000000000000")]
    [InlineData("orr_00000000000000000000000000000000000000000000000A")]
    [InlineData("orr_00000000000000000000000000000000000000000000000i")]
    [InlineData("orr_00000000000000000000000000000000000000000000000l")]
    [InlineData("orr_00000000000000000000000000000000000000000000000o")]
    [InlineData("orr_00000000000000000000000000000000000000000000000u")]
    [InlineData(" orr_00000000000000000000000000000000000000000000000")]
    [InlineData("orr_00000000000000000000000000000000000000000000000 ")]
    public void A_text_off_the_exact_form_never_parses(string? text)
    {
        Assert.False(RefreshToken.TryParse(text, out var token));
        Assert.Null(token);
    }

    // covers: AC-10 (idle limit and absolute limit, at the exact instant)
    [Fact]
    public void A_session_ends_at_its_idle_limit_or_its_absolute_limit_whichever_comes_first()
    {
        var idle = TimeSpan.FromDays(30);
        var session = new UserSession { LastRefreshedAt = Now, ExpiresAt = Now.AddDays(365) };

        Assert.False(session.IsExpired(Now + idle - TimeSpan.FromTicks(1), idle));
        Assert.True(session.IsExpired(Now + idle, idle));
        Assert.Equal(Now + idle, session.IdleExpiresAt(idle));

        var nearEnd = new UserSession { LastRefreshedAt = Now, ExpiresAt = Now.AddDays(3) };
        Assert.False(nearEnd.IsExpired(Now.AddDays(3) - TimeSpan.FromTicks(1), idle));
        Assert.True(nearEnd.IsExpired(Now.AddDays(3), idle));
        Assert.Equal(Now.AddDays(3), nearEnd.IdleExpiresAt(idle));
    }

    // covers: AC-16 (a key past retires_at is neither listed nor accepted)
    [Fact]
    public void A_key_is_current_with_no_retires_at_retiring_before_it_and_gone_from_that_instant()
    {
        Assert.Equal("current", SigningKey.StatusOf(null, Now));
        Assert.Equal("retiring", SigningKey.StatusOf(Now.AddTicks(1), Now));
        Assert.Null(SigningKey.StatusOf(Now, Now));
        Assert.Null(SigningKey.StatusOf(Now.AddMinutes(-1), Now));
    }

    // covers: AC-1 (stored as given, trimmed, and in its normalized form)
    [Fact]
    public void A_user_email_is_trimmed_and_normalized_and_a_bad_one_names_the_reason()
    {
        Assert.True(UserEmail.TryCreate("  Ada@Example.COM ", out var email, out _));
        Assert.Equal("Ada@Example.COM", email.Value);
        Assert.Equal("ada@example.com", email.Normalized);

        Assert.False(UserEmail.TryCreate("nope", out var none, out var reason));
        Assert.Null(none);
        Assert.False(string.IsNullOrWhiteSpace(reason));
    }

    [Theory]
    [InlineData("Auth:UserSessions:AccessTokenLifetime", "access short")]
    [InlineData("Auth:UserSessions:AccessTokenLifetime", "access long")]
    [InlineData("Auth:UserSessions:IdleTimeout", "idle short")]
    [InlineData("Auth:UserSessions:IdleTimeout", "idle long")]
    [InlineData("Auth:UserSessions:Lifetime", "lifetime under idle")]
    [InlineData("Auth:UserSessions:Lifetime", "lifetime long")]
    [InlineData("Auth:UserSessions:MaxPerUser", "cap zero")]
    [InlineData("Auth:UserSessions:MaxPerUser", "cap high")]
    [InlineData("Auth:UserSessions:RefreshReuseGrace", "grace negative")]
    [InlineData("Auth:UserSessions:RefreshReuseGrace", "grace long")]
    public void A_user_session_setting_out_of_range_fails_naming_it(string setting, string change)
    {
        var options = new AuthOptions();
        var users = options.UserSessions;
        switch (change)
        {
            case "access short": users.AccessTokenLifetime = TimeSpan.FromSeconds(59); break;
            case "access long": users.AccessTokenLifetime = TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1); break;
            case "idle short": users.IdleTimeout = TimeSpan.FromMinutes(59); break;
            case "idle long": users.IdleTimeout = TimeSpan.FromDays(366); users.Lifetime = TimeSpan.FromDays(366); break;
            case "lifetime under idle": users.Lifetime = TimeSpan.FromDays(29); break;
            case "lifetime long": users.Lifetime = TimeSpan.FromDays(401); break;
            case "cap zero": users.MaxPerUser = 0; break;
            case "cap high": users.MaxPerUser = 1_001; break;
            case "grace negative": users.RefreshReuseGrace = TimeSpan.FromSeconds(-1); break;
            default: users.RefreshReuseGrace = TimeSpan.FromSeconds(61); break;
        }

        var result = new AuthOptionsValidator().Validate(null, options);

        Assert.True(result.Failed);
        var failure = Assert.Single(result.Failures!);
        Assert.StartsWith($"The setting {setting} ", failure, StringComparison.Ordinal);
    }

    [Fact]
    public void The_user_session_defaults_and_the_edges_of_every_range_pass()
    {
        var defaults = new AuthOptions().UserSessions;
        Assert.Equal(TimeSpan.FromMinutes(15), defaults.AccessTokenLifetime);
        Assert.Equal(TimeSpan.FromDays(30), defaults.IdleTimeout);
        Assert.Equal(TimeSpan.FromDays(365), defaults.Lifetime);
        Assert.Equal(50, defaults.MaxPerUser);
        Assert.Equal(TimeSpan.FromSeconds(10), defaults.RefreshReuseGrace);

        var low = new AuthOptions { UserSessions = { AccessTokenLifetime = TimeSpan.FromMinutes(1), IdleTimeout = TimeSpan.FromHours(1), Lifetime = TimeSpan.FromHours(1), MaxPerUser = 1, RefreshReuseGrace = TimeSpan.Zero } };
        var high = new AuthOptions { UserSessions = { AccessTokenLifetime = TimeSpan.FromHours(1), IdleTimeout = TimeSpan.FromDays(365), Lifetime = TimeSpan.FromDays(400), MaxPerUser = 1_000, RefreshReuseGrace = TimeSpan.FromSeconds(60) } };

        Assert.True(new AuthOptionsValidator().Validate(null, new AuthOptions()).Succeeded);
        Assert.True(new AuthOptionsValidator().Validate(null, low).Succeeded);
        Assert.True(new AuthOptionsValidator().Validate(null, high).Succeeded);
    }
}
