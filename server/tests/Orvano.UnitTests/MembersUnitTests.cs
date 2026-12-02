using System.Security.Cryptography;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.WebUtilities;
using Orvano.Infrastructure.Api.Access;
using Orvano.Modules.Auth;
using Orvano.Modules.Auth.Domain;
using Orvano.Modules.Auth.Invitations;
using Orvano.Modules.Projects.Members;
using Orvano.Wire.Ids;

namespace Orvano.UnitTests;

/// <summary>The domain rules of spec 0011: the role ladder, access marks, the last admin rule, invite tokens and expiry.</summary>
public sealed class MembersUnitTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    // covers: AC-1, AC-2 (the ladder a role mark compares against)

    [Theory]
    [InlineData("viewer", ApiRole.Viewer)]
    [InlineData("developer", ApiRole.Developer)]
    [InlineData("admin", ApiRole.Admin)]
    public void A_wire_name_parses_to_its_role_and_back(string name, ApiRole role)
    {
        Assert.True(ApiRoles.TryParse(name, out var parsed));
        Assert.Equal(role, parsed);
        Assert.Equal(name, parsed.ToName());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Admin")]
    [InlineData("owner")]
    [InlineData(" admin")]
    public void Anything_but_an_exact_lowercase_name_is_no_role(string? name)
    {
        Assert.False(ApiRoles.TryParse(name, out _));
    }

    [Fact]
    public void The_ladder_orders_viewer_below_developer_below_admin()
    {
        Assert.True(ApiRole.Viewer < ApiRole.Developer);
        Assert.True(ApiRole.Developer < ApiRole.Admin);
    }

    // covers: AC-1 (exactly one access mark)

    [Fact]
    public void An_endpoint_with_no_mark_has_no_marks()
    {
        Assert.Empty(AccessConventions.MarksOf([new object()]));
    }

    [Fact]
    public void Each_kind_of_mark_is_named_once()
    {
        Assert.Equal(["anonymous"], AccessConventions.MarksOf([new AllowAnonymousAttribute()]));
        Assert.Equal(["session"], AccessConventions.MarksOf([RequiresSessionMetadata.Instance]));
        Assert.Equal(["role:developer"], AccessConventions.MarksOf([new RequiresRoleMetadata(ApiRole.Developer)]));
    }

    [Fact]
    public void A_role_repeated_by_a_group_and_its_endpoint_counts_once_but_two_roles_count_twice()
    {
        Assert.Equal(["role:admin"], AccessConventions.MarksOf([new RequiresRoleMetadata(ApiRole.Admin), new RequiresRoleMetadata(ApiRole.Admin)]));
        Assert.Equal(2, AccessConventions.MarksOf([new RequiresRoleMetadata(ApiRole.Viewer), new RequiresRoleMetadata(ApiRole.Admin)]).Count);
        Assert.Equal(2, AccessConventions.MarksOf([new AllowAnonymousAttribute(), new RequiresRoleMetadata(ApiRole.Admin)]).Count);
    }

    // covers: AC-11 (the last admin rule on the aggregate)

    [Theory]
    [InlineData("admin", "developer", 1, true)]
    [InlineData("admin", "viewer", 1, true)]
    [InlineData("admin", null, 1, true)]
    [InlineData("admin", "developer", 2, false)]
    [InlineData("admin", null, 2, false)]
    [InlineData("admin", "admin", 1, false)]
    [InlineData("developer", null, 1, false)]
    [InlineData("viewer", "admin", 1, false)]
    public void Only_taking_the_last_admin_off_admin_leaves_no_admin(string from, string? to, int admins, bool leavesNone)
    {
        var member = Member.Create(OrganizationId.New(), AccountId.New(), MemberRoles.FromName(from), Now);

        Assert.Equal(leavesNone, member.WouldLeaveNoAdmin(to is null ? null : MemberRoles.FromName(to), admins));
    }

    // covers: AC-9 (a role change, and the no op change)

    [Fact]
    public void A_new_role_changes_the_member_and_its_time()
    {
        var member = Member.Create(OrganizationId.New(), AccountId.New(), MemberRole.Developer, Now);

        var changed = member.ChangeRole(MemberRole.Viewer, Now.AddMinutes(5));

        Assert.True(changed);
        Assert.Equal(MemberRole.Viewer, member.Role);
        Assert.Equal(Now.AddMinutes(5), member.UpdatedAt);
        Assert.Equal(Now, member.CreatedAt);
    }

    [Fact]
    public void The_role_it_holds_already_changes_nothing()
    {
        var member = Member.Create(OrganizationId.New(), AccountId.New(), MemberRole.Developer, Now);

        Assert.False(member.ChangeRole(MemberRole.Developer, Now.AddMinutes(5)));
        Assert.Equal(Now, member.UpdatedAt);
    }

    // covers: AC-4, AC-14 (invite tokens: 32 random bytes, stored only as SHA-256)

    [Fact]
    public void A_new_token_is_43_base64url_characters_and_its_hash_is_the_sha256_of_its_bytes()
    {
        var token = InvitationTokens.Create();

        Assert.Equal(43, token.Text.Length);
        Assert.Matches("^[A-Za-z0-9_-]{43}$", token.Text);
        Assert.Equal(SHA256.HashData(WebEncoders.Base64UrlDecode(token.Text)), token.Hash);
        Assert.Equal(token.Hash, InvitationTokens.HashOf(token.Text));
    }

    [Fact]
    public void Two_tokens_are_never_the_same()
    {
        Assert.NotEqual(InvitationTokens.Create().Text, InvitationTokens.Create().Text);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]   // 42
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")] // 44
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]  // padding
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA+")]  // plain base64, not base64url
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA ")]
    public void A_text_that_is_not_43_base64url_characters_has_no_hash(string? text)
    {
        Assert.Null(InvitationTokens.HashOf(text));
    }

    // covers: AC-4, AC-5, AC-6 (one row per email, renewed in place; expired at expires_at)

    [Fact]
    public void A_new_invitation_expires_one_lifetime_after_it_is_made()
    {
        var invitation = NewInvitation(TimeSpan.FromDays(7));

        Assert.StartsWith("inv_", invitation.Id.ToString(), StringComparison.Ordinal);
        Assert.Equal("grace@orvano.example.com", invitation.EmailNormalized);
        Assert.Equal("Grace@Orvano.Example.com", invitation.Email);
        Assert.Equal(Now.AddDays(7), invitation.ExpiresAt);
    }

    [Fact]
    public void An_invitation_is_expired_from_its_expiry_on_and_not_a_moment_before()
    {
        var invitation = NewInvitation(TimeSpan.FromHours(1));

        Assert.False(invitation.IsExpired(Now.AddHours(1).AddTicks(-1)));
        Assert.True(invitation.IsExpired(Now.AddHours(1)));
    }

    [Fact]
    public void Renewing_keeps_the_id_and_first_invite_time_and_replaces_token_role_inviter_and_expiry()
    {
        var invitation = NewInvitation(TimeSpan.FromHours(1));
        var id = invitation.Id;
        var inviter = AccountId.New();
        var token = InvitationTokens.Create();
        Assert.True(AccountEmail.TryCreate("grace@orvano.example.com", out var lower, out _));

        invitation.Renew(lower, ApiRole.Admin, token.Hash, inviter, Now.AddDays(2), TimeSpan.FromDays(7));

        Assert.Equal(id, invitation.Id);
        Assert.Equal(Now, invitation.CreatedAt);
        Assert.Equal(Now.AddDays(2), invitation.UpdatedAt);
        Assert.Equal(Now.AddDays(9), invitation.ExpiresAt);
        Assert.Equal(ApiRole.Admin, invitation.Role);
        Assert.Equal(inviter, invitation.InvitedBy);
        Assert.Equal(token.Hash, invitation.TokenHash);
        Assert.Equal("grace@orvano.example.com", invitation.Email);
    }

    // covers: AC-7 (the account waits for its member with the invited role)

    [Fact]
    public void A_new_account_holds_its_pending_role()
    {
        Assert.True(AccountEmail.TryCreate("grace@orvano.example.com", out var email, out _));

        var account = Account.Create(email, "Grace", "hash", ApiRole.Developer, Now);

        Assert.Equal("developer", account.PendingRole);
    }

    // Configuration: Auth:Invitations:Lifetime is 1 hour to 30 days.

    [Theory]
    [InlineData("01:00:00")]
    [InlineData("7.00:00:00")]
    [InlineData("30.00:00:00")]
    public void An_invitation_lifetime_from_one_hour_to_thirty_days_passes(string lifetime)
    {
        var options = new AuthOptions { Invitations = { Lifetime = TimeSpan.Parse(lifetime, System.Globalization.CultureInfo.InvariantCulture) } };

        Assert.True(new AuthOptionsValidator().Validate(null, options).Succeeded);
    }

    [Theory]
    [InlineData("00:59:59")]
    [InlineData("30.00:00:01")]
    [InlineData("00:00:00")]
    public void An_invitation_lifetime_outside_one_hour_to_thirty_days_fails_naming_the_setting(string lifetime)
    {
        var options = new AuthOptions { Invitations = { Lifetime = TimeSpan.Parse(lifetime, System.Globalization.CultureInfo.InvariantCulture) } };

        var result = new AuthOptionsValidator().Validate(null, options);

        Assert.True(result.Failed);
        Assert.Contains(result.Failures!, f => f.Contains("Auth:Invitations:Lifetime", StringComparison.Ordinal));
    }

    private static Invitation NewInvitation(TimeSpan lifetime)
    {
        Assert.True(AccountEmail.TryCreate("  Grace@Orvano.Example.com ", out var email, out _));
        return Invitation.Create(email, ApiRole.Viewer, InvitationTokens.Create().Hash, AccountId.New(), Now, lifetime);
    }
}
