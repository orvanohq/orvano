using System.Security.Cryptography;
using System.Text;
using Orvano.Modules.Ai.AgentTokens;
using Orvano.Wire.Api;
using Orvano.Wire.Ids;

namespace Orvano.UnitTests;

/// <summary>The agent token secret and aggregate (spec 0033, AC-1, AC-3, AC-4, AC-5).</summary>
public sealed class AgentTokenUnitTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Default = TimeSpan.FromHours(8);
    private static readonly TimeSpan Max = TimeSpan.FromDays(30);

    [Fact]
    public void A_secret_has_the_token_form_and_keeps_only_its_hash_and_hint_in_view()
    {
        var secret = AgentTokenSecret.Generate();
        var text = secret.Reveal();

        Assert.Matches("^ora_[0-9a-hjkmnp-tv-z]{48}$", text);
        Assert.Equal(SHA256.HashData(Encoding.UTF8.GetBytes(text)), secret.Hash);
        Assert.Equal(text[^4..], secret.Hint);
        Assert.Equal("ora_[redacted]", secret.ToString());
        Assert.NotEqual(text, AgentTokenSecret.Generate().Reveal());
        Assert.True(AgentTokenSecret.TryParse(text, out var parsed));
        Assert.Equal(secret.Hash, parsed.Hash);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ora_short")]
    [InlineData("ork_0123456789abcdefghjkmnpqrstvwxyz0123456789abcdef")]
    [InlineData("ora_0123456789ABCDEFGHJKMNPQRSTVWXYZ0123456789ABCDEF")]
    [InlineData("ora_0123456789abcdefghjkmnpqrstvwxyz0123456789abcdei")]
    public void Anything_but_the_token_form_does_not_parse(string? text) => Assert.False(AgentTokenSecret.TryParse(text, out _));

    [Fact]
    public void Scopes_are_deduplicated_and_kept_in_list_order_and_the_default_life_is_eight_hours()
    {
        var (token, errors) = Issue(name: "  Claude Code ", scopes: ["admin", "database.write", "auth.read", "database.write"]);

        Assert.Empty(errors);
        Assert.Equal("Claude Code", token!.Name);
        Assert.Equal(["auth.read", "database.write", "admin"], token.Scopes);
        Assert.Equal(Now + Default, token.ExpiresAt);
        Assert.Equal(AgentTokenStatus.Live, token.StatusAt(Now));
        Assert.Equal(AgentTokenStatus.Expired, token.StatusAt(Now + Default));
    }

    [Theory]
    [InlineData(" ", "name")]
    [InlineData("A\u0007B", "name")]
    public void A_bad_name_is_refused_on_name(string name, string field) => Assert.Equal(field, Assert.Single(Issue(name: name).Errors).Field);

    [Fact]
    public void A_name_of_64_characters_is_refused_and_63_is_kept()
    {
        Assert.Equal("name", Assert.Single(Issue(name: new string('a', 64)).Errors).Field);
        Assert.Empty(Issue(name: new string('a', 63)).Errors);
    }

    [Fact]
    public void Empty_unknown_and_forwarding_scopes_are_refused_and_each_unknown_one_is_named()
    {
        Assert.Equal("scopes", Assert.Single(Issue(scopes: []).Errors).Field);
        Assert.Equal("scopes", Assert.Single(Issue(scopes: [ApiScopes.AuthForwardClientIp]).Errors).Field);
        var unknown = Assert.Single(Issue(scopes: ["nope.read", "database.read", "also.bad"]).Errors);
        Assert.Contains("nope.read", unknown.Reason, StringComparison.Ordinal);
        Assert.Contains("also.bad", unknown.Reason, StringComparison.Ordinal);
        Assert.Empty(Issue(scopes: [.. AgentScopes.All]).Errors);
    }

    [Theory]
    [InlineData(299L, false)]
    [InlineData(300L, true)]
    [InlineData(2_592_000L, true)]
    [InlineData(2_592_001L, false)]
    public void The_lifetime_runs_from_five_minutes_to_the_maximum(long seconds, bool allowed)
    {
        var (token, errors) = Issue(expiresInSeconds: seconds);
        Assert.Equal(allowed, errors.Count == 0);
        if (allowed)
        {
            Assert.Equal(Now.AddSeconds(seconds), token!.ExpiresAt);
        }
        else
        {
            Assert.Equal("expires_in_seconds", Assert.Single(errors).Field);
        }
    }

    [Fact]
    public void A_revoke_happens_once_and_names_a_known_reason()
    {
        var (token, _) = Issue();

        Assert.True(token!.Revoke(AgentTokenRevokeReasons.Person, Now));
        Assert.False(token.Revoke(AgentTokenRevokeReasons.Agent, Now.AddMinutes(1)));
        Assert.Equal((Now, "person"), (token.RevokedAt!.Value, token.RevokedReason));
        Assert.Equal(AgentTokenStatus.Revoked, token.StatusAt(Now));
        Assert.Throws<ArgumentOutOfRangeException>(() => Issue().Token!.Revoke("because", Now));
    }

    [Fact]
    public void The_agent_scope_list_is_the_sixteen_key_scopes_then_admin()
    {
        Assert.Equal([.. ApiScopes.All.Where(s => s != ApiScopes.AuthForwardClientIp), "admin"], AgentScopes.All);
        Assert.False(AgentScopes.IsKnown(ApiScopes.AuthForwardClientIp));
    }

    private static (AgentToken? Token, IReadOnlyList<AgentTokenFieldError> Errors) Issue(string? name = "Claude Code", string?[]? scopes = null, long? expiresInSeconds = null) =>
        AgentToken.Issue(ProjectId.New(), OrganizationId.New(), name, scopes ?? ["database.read"], expiresInSeconds, false, AccountId.New(), AgentTokenSecret.Generate(),
            Default, Max, Now);
}
