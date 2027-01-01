using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Auth;
using Orvano.Modules.Auth.Domain;
using Orvano.Modules.Auth.Passwords;
using Orvano.Modules.Auth.Sessions;
using Orvano.Modules.Auth.Setup;
using Orvano.Modules.Projects.Setup;

namespace Orvano.UnitTests;

/// <summary>
/// The parts of spec 0010 that need no database: the password rules and PHC format (AC-5), the setup token format
/// (AC-2, AC-3), the organization slug (AC-4), the email and name rules (AC-6), session and CSRF tokens (AC-9, AC-10),
/// the origin rules (AC-10), the settings check (AC-2 and "Configuration required") and the hash limit (AC-6).
/// </summary>
public sealed partial class AuthUnitTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // ---- AC-5: password rules (spec 0010), and the end user minimum of spec 0018 ------------------------------------

    private static PasswordRefusal? Console(SecretValue password, string email = "ada@orvano.example.com") =>
        PasswordRules.Evaluate(password, email, PasswordRules.ConsoleMinLength);

    [Theory]
    [InlineData(11, "too_short")]
    [InlineData(12, null)]
    [InlineData(256, null)]
    [InlineData(257, "too_long")]
    public void A_console_password_is_12_to_256_characters(int length, string? code)
    {
        var password = new SecretValue(new string('p', length));

        var refusal = Console(password);

        Assert.Equal(code, refusal?.Code);
        if (refusal is not null)
        {
            Assert.DoesNotContain(password.Reveal(), refusal.Reason, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(7, "too_short")]
    [InlineData(8, null)]
    [InlineData(256, null)]
    [InlineData(257, "too_long")]
    public void An_end_user_password_is_8_to_256_characters(int length, string? code)
    {
        var refusal = PasswordRules.Evaluate(new SecretValue(new string('p', length)), "ada@orvano.example.com", PasswordRules.EndUserMinLength);

        Assert.Equal(code, refusal?.Code);
    }

    [Fact]
    public void An_oversized_password_is_too_long_without_being_normalized()
    {
        Assert.Equal("too_long", Console(new SecretValue(new string('p', PasswordRules.MaxTypedLength + 1)))?.Code);
    }

    [Fact]
    public void The_length_is_counted_after_nfkc_so_a_ligature_counts_as_its_letters()
    {
        // U+FB03 is the "ffi" ligature: 4 characters as typed, 12 after NFKC.
        var password = new SecretValue(new string('\uFB03', 4));

        Assert.Null(Console(password));
        Assert.Equal("ffiffiffiffi", PasswordRules.Normalize(password));
    }

    [Fact]
    public void The_length_is_counted_after_nfkc_so_combining_marks_fold_into_their_letter()
    {
        // "e" plus a combining acute accent, six times: 12 UTF-16 units as typed, 6 letters after NFKC.
        var password = new SecretValue(string.Concat(Enumerable.Repeat("e\u0301", 6)));

        Assert.Equal("too_short", Console(password)?.Code);
    }

    [Fact]
    public void The_length_counts_an_emoji_as_one_character_not_two_utf16_units()
    {
        var eleven = new SecretValue(string.Concat(Enumerable.Repeat("\U0001F511", 11)));
        var twelve = new SecretValue(string.Concat(Enumerable.Repeat("\U0001F511", 12)));

        Assert.Equal("too_short", Console(eleven)?.Code);
        Assert.Null(Console(twelve));
    }

    [Theory]
    [InlineData("Ada.Admin@Orvano.Example.com")]
    [InlineData("ADA.ADMIN@ORVANO.EXAMPLE.COM")]
    [InlineData("  ada.admin@orvano.example.com  ")]
    public void A_password_equal_to_the_email_ignoring_case_is_refused(string password)
    {
        var refusal = Console(new SecretValue(password), "ada.admin@orvano.example.com");

        Assert.Equal(new PasswordRefusal("invalid", "A password must not be the account's email."), refusal);
    }

    [Fact]
    public void A_password_that_only_contains_the_email_is_allowed()
    {
        Assert.Null(Console(new SecretValue("ada.admin@orvano.example.com!"), "ada.admin@orvano.example.com"));
    }

    [Theory]
    [InlineData("            ")]
    [InlineData("\u3000\u3000\u3000\u3000\u3000\u3000\u3000\u3000\u3000\u3000\u3000\u3000")]
    public void A_password_of_only_white_space_is_refused(string password)
    {
        Assert.Equal("invalid", Console(new SecretValue(password))?.Code);
    }

    [Theory]
    [InlineData("correct horse\tbattery")]
    [InlineData("correct horse\nbattery")]
    [InlineData("correct horse\u0000battery")]
    public void A_password_with_a_control_character_is_refused(string password)
    {
        Assert.Equal("invalid", Console(new SecretValue(password))?.Code);
    }

    [Fact]
    public void A_password_with_no_normal_form_is_refused()
    {
        Assert.Equal("invalid", Console(new SecretValue("correct horse\uFFFEbattery"))?.Code);
    }

    // U+FFFE is no character, and a surrogate alone is half of one: normalizing either throws on every platform.
    [Theory]
    [InlineData(0xFFFE)]
    [InlineData(0xD800)]
    [InlineData(0xDC00)]
    public void Text_has_no_normal_form_exactly_when_normalizing_it_throws(int unit)
    {
        foreach (var text in new[] { $"{(char)unit}ada", $"a{(char)unit}da", $"ada{(char)unit}" })
        {
            Assert.Throws<ArgumentException>(() => text.Normalize(NormalizationForm.FormKC));
            Assert.False(NormalForm.Exists(text));
            Assert.Equal(text.Replace((char)unit, '\uFFFD'), NormalForm.OfAny(text));
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("ada@example.com")]
    [InlineData("\uFB03 e\u0301 \U0001F511")]
    [InlineData("\uFFFD\uFFFF\uFDD0")]
    public void Any_other_text_has_its_normal_form(string text)
    {
        Assert.True(NormalForm.Exists(text));
        Assert.Equal(text.Normalize(NormalizationForm.FormKC), NormalForm.OfAny(text));
    }

    [Fact]
    public void Spaces_inside_a_password_are_kept_and_counted()
    {
        Assert.Null(PasswordRules.Evaluate(new SecretValue(" a b c d "), null, PasswordRules.EndUserMinLength));
    }

    // ---- AC-5: the PHC string ------------------------------------------------------------------------------------

    [Fact]
    public void A_new_hash_is_an_argon2id_phc_string_with_the_pinned_settings_and_a_fresh_salt()
    {
        var hasher = new Argon2idPasswordHasher();

        var one = hasher.Hash("correct horse battery staple");
        var two = hasher.Hash("correct horse battery staple");

        Assert.Matches(PhcPattern(), one);
        Assert.NotEqual(one, two);
        Assert.True(Argon2idPasswordHasher.TryParse(one, out var phc));
        Assert.Equal((19, 65_536, 3, 16, 32), (phc.Version, phc.MemoryKib, phc.Passes, phc.Salt.Length, phc.Hash.Length));
    }

    [Fact]
    public void A_hash_round_trips_the_right_password_and_refuses_a_wrong_one_without_an_upgrade()
    {
        var hasher = new Argon2idPasswordHasher();
        var stored = hasher.Hash("correct horse battery staple");

        Assert.Equal(new PasswordCheck(true, false), hasher.Verify("correct horse battery staple", stored));
        Assert.Equal(new PasswordCheck(false, false), hasher.Verify("correct horse battery stapler", stored));
    }

    [Fact]
    public void A_hash_with_weaker_settings_still_verifies_and_needs_an_upgrade_only_when_right()
    {
        var hasher = new Argon2idPasswordHasher();
        var weak = Argon2idPasswordHasher.HashWith("correct horse battery staple", memoryKib: 19_456, passes: 2);

        Assert.StartsWith("$argon2id$v=19$m=19456,t=2,p=1$", weak, StringComparison.Ordinal);
        Assert.Equal(new PasswordCheck(true, true), hasher.Verify("correct horse battery staple", weak));
        Assert.Equal(new PasswordCheck(false, false), hasher.Verify("wrong horse battery staple", weak));
    }

    [Fact]
    public void A_hash_of_another_version_needs_an_upgrade()
    {
        var hasher = new Argon2idPasswordHasher();
        var stored = hasher.Hash("correct horse battery staple").Replace("$v=19$", "$v=16$", StringComparison.Ordinal);

        Assert.Equal(new PasswordCheck(true, true), hasher.Verify("correct horse battery staple", stored));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("plain text")]
    [InlineData("$argon2i$v=19$m=65536,t=3,p=1$c2FsdHNhbHRzYWx0c2FsdA$aGFzaGhhc2hoYXNoaGFzaGhhc2hoYXNoaGFzaGhhc2g")]
    [InlineData("$argon2id$v=19$m=65536,t=3,p=1$c2FsdHNhbHRzYWx0c2FsdA")]
    [InlineData("$argon2id$v=19$m=65536,t=3,p=1$c2FsdHNhbHRzYWx0c2FsdA$aGFzaGhhc2hoYXNoaGFzaGhhc2hoYXNoaGFzaGhhc2g$")]
    [InlineData("x$argon2id$v=19$m=65536,t=3,p=1$c2FsdHNhbHRzYWx0c2FsdA$aGFzaGhhc2hoYXNoaGFzaGhhc2hoYXNoaGFzaGhhc2g")]
    [InlineData("$argon2id$19$m=65536,t=3,p=1$c2FsdHNhbHRzYWx0c2FsdA$aGFzaGhhc2hoYXNoaGFzaGhhc2hoYXNoaGFzaGhhc2g")]
    [InlineData("$argon2id$v=x$m=65536,t=3,p=1$c2FsdHNhbHRzYWx0c2FsdA$aGFzaGhhc2hoYXNoaGFzaGhhc2hoYXNoaGFzaGhhc2g")]
    [InlineData("$argon2id$v=-19$m=65536,t=3,p=1$c2FsdHNhbHRzYWx0c2FsdA$aGFzaGhhc2hoYXNoaGFzaGhhc2hoYXNoaGFzaGhhc2g")]
    [InlineData("$argon2id$v=19$m=65536,t=3,p=2$c2FsdHNhbHRzYWx0c2FsdA$aGFzaGhhc2hoYXNoaGFzaGhhc2hoYXNoaGFzaGhhc2g")]  // p other than 1
    [InlineData("$argon2id$v=19$t=3,p=1$c2FsdHNhbHRzYWx0c2FsdA$aGFzaGhhc2hoYXNoaGFzaGhhc2hoYXNoaGFzaGhhc2g")]          // no m
    [InlineData("$argon2id$v=19$m=65536,p=1$c2FsdHNhbHRzYWx0c2FsdA$aGFzaGhhc2hoYXNoaGFzaGhhc2hoYXNoaGFzaGhhc2g")]      // no t
    [InlineData("$argon2id$v=19$m=65536,t=3,p=1,x=1$c2FsdHNhbHRzYWx0c2FsdA$aGFzaGhhc2hoYXNoaGFzaGhhc2hoYXNoaGFzaGhhc2g")] // unknown key
    [InlineData("$argon2id$v=19$m=65536,t=3,=1$c2FsdHNhbHRzYWx0c2FsdA$aGFzaGhhc2hoYXNoaGFzaGhhc2hoYXNoaGFzaGhhc2g")]   // no key
    [InlineData("$argon2id$v=19$m=lots,t=3,p=1$c2FsdHNhbHRzYWx0c2FsdA$aGFzaGhhc2hoYXNoaGFzaGhhc2hoYXNoaGFzaGhhc2g")]   // not a number
    [InlineData("$argon2id$v=19$m=65536,t=3,p=1$c2FsdA$aGFzaGhhc2hoYXNoaGFzaGhhc2hoYXNoaGFzaGhhc2g")]                 // salt of 4 bytes
    [InlineData("$argon2id$v=19$m=65536,t=3,p=1$c2FsdHNhbHRzYWx0c2FsdA==$aGFzaGhhc2hoYXNoaGFzaGhhc2hoYXNoaGFzaGhhc2g")] // padded salt
    [InlineData("$argon2id$v=19$m=65536,t=3,p=1$c2FsdHNhbHRzYWx0c2FsdA$aGFzaA")]                                     // hash of 4 bytes
    [InlineData("$argon2id$v=19$m=65536,t=3,p=1$c2FsdHNhbHRzYWx0c2FsdA$")]                                           // empty hash
    [InlineData("$argon2id$v=19$m=65536,t=3,p=1$c2FsdHNhbHRz!Wx0c2FsdA$aGFzaGhhc2hoYXNoaGFzaGhhc2hoYXNoaGFzaGhhc2g")]   // not base64
    public void A_string_that_is_not_an_argon2id_phc_string_is_refused_and_never_matches(string? stored)
    {
        Assert.False(Argon2idPasswordHasher.TryParse(stored, out _));
        if (stored is not null)
        {
            Assert.Equal(new PasswordCheck(false, false), new Argon2idPasswordHasher().Verify("anything at all here", stored));
        }
    }

    [GeneratedRegex(@"^\$argon2id\$v=19\$m=65536,t=3,p=1\$[A-Za-z0-9+/]{22}\$[A-Za-z0-9+/]{43}$")]
    private static partial Regex PhcPattern();

    // ---- AC-2, AC-3: the setup token -----------------------------------------------------------------------------

    [Fact]
    public void A_new_token_is_eight_groups_of_four_crockford_characters_and_differs_each_time()
    {
        var tokens = Enumerable.Range(0, 50).Select(_ => SetupTokenFormat.Generate()).ToList();

        Assert.All(tokens, token => Assert.Matches(TokenPattern(), token));
        Assert.Equal(50, tokens.Distinct(StringComparer.Ordinal).Count());
        Assert.All(tokens, token => Assert.True(SetupTokenFormat.IsValidPinned(SetupTokenFormat.Normalize(token))));
    }

    [Fact]
    public void A_new_token_uses_every_part_of_the_alphabet_over_many_draws()
    {
        // 160 random bits in 32 characters: over many tokens every one of the 32 letters shows up.
        var seen = Enumerable.Range(0, 200).SelectMany(_ => SetupTokenFormat.Normalize(SetupTokenFormat.Generate())).ToHashSet();

        Assert.Equal(SetupTokenFormat.Alphabet.Order(), seen.Order());
    }

    [Theory]
    [InlineData("7qk2-m4xr 9d0b", "7QK2M4XR9D0B")]
    [InlineData("io-IO-lL", "101011")]
    [InlineData(" 7QK2\tM4XR\n", "7QK2M4XR")]
    [InlineData("--  --", "")]
    [InlineData(null, "")]
    [InlineData("7qk2u", "7QK2U")]
    public void Typed_text_is_normalized_without_spaces_or_dashes_in_upper_case_reading_i_l_as_one_and_o_as_zero(string? typed, string normalized) =>
        Assert.Equal(normalized, SetupTokenFormat.Normalize(typed));

    [Theory]
    [InlineData(23, false)]
    [InlineData(24, true)]
    [InlineData(128, true)]
    [InlineData(129, false)]
    public void A_pinned_token_is_24_to_128_characters(int length, bool valid) =>
        Assert.Equal(valid, SetupTokenFormat.IsValidPinned(new string('7', length)));

    [Theory]
    [InlineData("7QK2M4XR9D0BZT6W3HNP8VGU")] // U is not in the alphabet
    [InlineData("7QK2M4XR9D0BZT6W3HNP8VG!")]
    [InlineData("7QK2M4XR9D0BZT6W3HNP8VGÄ")]
    public void A_pinned_token_with_a_character_outside_the_alphabet_is_invalid(string normalized)
    {
        Assert.False(SetupTokenFormat.IsValidPinned(normalized));
        Assert.False(SetupTokenFormat.IsInAlphabet(normalized));
    }

    [Fact]
    public void The_holder_matches_only_the_held_token_and_nothing_once_claimed()
    {
        var holder = new SetupTokenHolder();
        const string Token = "7QK2-M4XR-9D0B-ZT6W-3HNP-8VGS-1CJE-5FYA";
        Assert.Equal(SetupTokenState.Unknown, holder.State);
        Assert.Equal(SetupTokenCheck.NotReady, holder.Check(Token));

        holder.SetToken(SetupTokenFormat.Normalize(Token));

        Assert.Equal(SetupTokenState.Token, holder.State);
        Assert.Equal(SetupTokenCheck.Right, holder.Check("7qk2 m4xr 9dob zt6w 3hnp 8vgs icje 5fya"));
        Assert.Equal(SetupTokenCheck.Wrong, holder.Check("7QK2-M4XR-9D0B-ZT6W-3HNP-8VGS-1CJE-5FYB"));
        Assert.Equal(SetupTokenCheck.Wrong, holder.Check(""));
        Assert.Equal(SetupTokenCheck.Wrong, holder.Check(null));

        holder.SetClaimed();
        holder.SetToken(SetupTokenFormat.Normalize(Token));

        Assert.Equal(SetupTokenState.Claimed, holder.State);
        Assert.Equal(SetupTokenCheck.Claimed, holder.Check(Token));
        Assert.Equal(SetupTokenCheck.Claimed, holder.Check("7QK2-M4XR-9D0B-ZT6W-3HNP-8VGS-1CJE-5FYB"));
    }

    // Regression: a claim reading the state and the token apart could see "token held" and then no token, because
    // another claim committed in between, and answer 403 setup.token_invalid instead of 409 (spec 0010, AC-3).
    [Fact]
    public async Task A_right_token_checked_while_the_claim_commits_is_never_wrong()
    {
        const string Token = "7QK2-M4XR-9D0B-ZT6W-3HNP-8VGS-1CJE-5FYA";
        for (var round = 0; round < 200; round++)
        {
            var holder = new SetupTokenHolder();
            holder.SetToken(SetupTokenFormat.Normalize(Token));
            using var start = new Barrier(5);

            var checks = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
            {
                start.SignalAndWait(TestContext.Current.CancellationToken);
                var answers = new List<SetupTokenCheck>();
                for (var i = 0; i < 50; i++)
                {
                    answers.Add(holder.Check(Token));
                }

                return answers;
            }, TestContext.Current.CancellationToken)).ToArray();
            var claim = Task.Run(() =>
            {
                start.SignalAndWait(TestContext.Current.CancellationToken);
                holder.SetClaimed();
            }, TestContext.Current.CancellationToken);

            await claim;
            foreach (var answers in await Task.WhenAll(checks))
            {
                Assert.All(answers, a => Assert.Contains(a, new[] { SetupTokenCheck.Right, SetupTokenCheck.Claimed }));
            }
        }
    }

    [GeneratedRegex("^[0-9A-HJKMNP-TV-Z]{4}(-[0-9A-HJKMNP-TV-Z]{4}){7}$")]
    private static partial Regex TokenPattern();

    // ---- AC-4: the organization slug -----------------------------------------------------------------------------

    [Theory]
    [InlineData("Acme Corp!!", "acme-corp")]
    [InlineData("!!", "orvano")]
    [InlineData("ab", "orvano")]
    [InlineData("a b", "a-b")]
    [InlineData("abc", "abc")]
    [InlineData("  Team   42 -- Ops  ", "team-42-ops")]
    [InlineData("Ünïcode Org", "n-code-org")]
    [InlineData("日本", "orvano")]
    public void A_slug_is_the_lowercase_name_with_runs_of_other_characters_as_one_dash(string name, string slug) =>
        Assert.Equal(slug, OrganizationSlug.From(name));

    [Fact]
    public void A_slug_is_cut_to_40_characters_and_trimmed_again()
    {
        Assert.Equal(new string('a', 40), OrganizationSlug.From(new string('a', 63)));
        // The cut lands on a dash: it is trimmed, leaving 39 characters.
        Assert.Equal(new string('a', 39), OrganizationSlug.From(new string('a', 39) + " bcdef"));
    }

    // ---- AC-6: the email and the name ----------------------------------------------------------------------------

    [Fact]
    public void An_email_is_kept_trimmed_as_typed_with_a_lowercase_nfkc_key()
    {
        Assert.True(AccountEmail.TryCreate("  Ada.Admin@Orvano.Example.COM ", out var email, out _));

        Assert.Equal("Ada.Admin@Orvano.Example.COM", email.Value);
        Assert.Equal("ada.admin@orvano.example.com", email.Normalized);
    }

    [Fact]
    public void The_email_key_folds_fullwidth_letters_so_both_forms_share_one_throttle_counter()
    {
        Assert.Equal("ada@example.com", AccountEmail.Normalize("ＡＤＡ@example.com"));
        Assert.Equal(AccountEmail.Normalize(" ADA@Example.COM "), AccountEmail.Normalize("ada@example.com"));
        Assert.Equal("", AccountEmail.Normalize(null));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("a@")]
    [InlineData("@ab")]
    [InlineData("ab@")]
    [InlineData("noatsign")]
    [InlineData("a@b@c")]
    [InlineData("ada admin@example.com")]
    [InlineData("ada\u0001@example.com")]
    public void An_email_without_one_at_sign_with_text_around_it_or_with_spaces_is_refused(string? text)
    {
        Assert.False(AccountEmail.TryCreate(text, out var email, out var reason));
        Assert.Null(email);
        Assert.False(string.IsNullOrEmpty(reason));
    }

    [Fact]
    public void An_email_is_3_to_254_characters()
    {
        Assert.True(AccountEmail.TryCreate("a@b", out _, out _));
        Assert.True(AccountEmail.TryCreate(new string('a', 250) + "@b.c", out _, out _));
        Assert.False(AccountEmail.TryCreate(new string('a', 251) + "@b.c", out _, out var reason));
        Assert.Equal("An email is 3 to 254 characters.", reason);
    }

    [Theory]
    [InlineData("  Ada Admin  ", "Ada Admin")]
    [InlineData("A", "A")]
    public void A_name_is_trimmed(string text, string name)
    {
        Assert.True(AccountName.TryCreate(text, out var trimmed, out _));
        Assert.Equal(name, trimmed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("    ")]
    [InlineData("Ada\u0007")]
    [InlineData("Ada\nAdmin")]
    public void An_empty_name_or_one_with_control_characters_is_refused(string? text)
    {
        Assert.False(AccountName.TryCreate(text, out var name, out var reason));
        Assert.Null(name);
        Assert.NotNull(reason);
    }

    [Fact]
    public void A_name_is_at_most_100_characters_counting_an_emoji_as_one()
    {
        Assert.True(AccountName.TryCreate(new string('n', 100), out _, out _));
        Assert.False(AccountName.TryCreate(new string('n', 101), out _, out _));
        Assert.True(AccountName.TryCreate(string.Concat(Enumerable.Repeat("\U0001F600", 100)), out _, out _));
    }

    // ---- AC-8, AC-9, AC-10: session and CSRF tokens --------------------------------------------------------------

    [Fact]
    public void A_new_session_token_is_43_base64url_characters_whose_hash_and_csrf_token_follow_from_its_bytes()
    {
        var token = SessionTokens.Create();

        Assert.Matches("^[A-Za-z0-9_-]{43}$", token.Text);
        var raw = SessionTokens.Decode(token.Text);
        Assert.NotNull(raw);
        Assert.Equal(32, raw.Length);
        Assert.Equal(SHA256.HashData(raw), token.Hash);
        Assert.Equal(WebEncoders.Base64UrlEncode(HMACSHA256.HashData(raw, "orvano/csrf/v1"u8.ToArray())), token.CsrfToken);
        Assert.Equal(token.CsrfToken, SessionTokens.CsrfOf(raw));
        Assert.NotEqual(token.Text, SessionTokens.Create().Text);
    }

    [Fact]
    public void The_csrf_token_differs_per_session_and_is_not_the_session_token()
    {
        var one = SessionTokens.Create();
        var two = SessionTokens.Create();

        Assert.NotEqual(one.CsrfToken, two.CsrfToken);
        Assert.NotEqual(one.Text, one.CsrfToken);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]     // 42
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]   // 44
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA+")]    // standard base64, not base64url
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA/")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA.")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAÄ")]
    public void A_cookie_that_is_not_43_base64url_characters_decodes_to_nothing(string? cookie) =>
        Assert.Null(SessionTokens.Decode(cookie));

    [Fact]
    public void A_csrf_header_matches_only_the_exact_expected_token()
    {
        var expected = SessionTokens.Create().CsrfToken;

        Assert.True(SessionTokens.CsrfMatches(expected, expected));
        Assert.False(SessionTokens.CsrfMatches(null, expected));
        Assert.False(SessionTokens.CsrfMatches("", expected));
        var otherCase = string.Concat(expected.Select(c => char.IsUpper(c) ? char.ToLowerInvariant(c) : char.ToUpperInvariant(c)));
        Assert.False(SessionTokens.CsrfMatches(otherCase, expected));
        Assert.False(SessionTokens.CsrfMatches(expected + "A", expected));
        Assert.False(SessionTokens.CsrfMatches(SessionTokens.Create().CsrfToken, expected));
    }

    [Fact]
    public void The_cookie_is_host_only_secure_http_only_strict_with_whole_seconds_to_its_end()
    {
        var context = new DefaultHttpContext();
        var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

        SessionCookie.Write(context.Response, "tok", now.AddDays(30).AddMilliseconds(900), now);
        SessionCookie.Clear(context.Response);

        Assert.Equal(
            ["__Host-orvano_session=tok; Path=/; Max-Age=2592000; Secure; HttpOnly; SameSite=Strict", "__Host-orvano_session=; Path=/; Max-Age=0; Secure; HttpOnly; SameSite=Strict"],
            context.Response.Headers.SetCookie.ToArray());
    }

    [Theory]
    [InlineData("http", "localhost", true)]
    [InlineData("http", "LOCALHOST", true)]
    [InlineData("http", "console.localhost", true)]
    [InlineData("http", "127.0.0.1", true)]
    [InlineData("http", "[::1]", true)]
    [InlineData("https", "orvano.example.com", true)]
    [InlineData("http", "orvano.example.com", false)]
    [InlineData("http", "192.168.1.20", false)]
    [InlineData("http", "localhost.example.com", false)]
    [InlineData("http", "127.0.0.2", true)]
    [InlineData("http", "[::ffff:127.0.0.1]", true)]
    [InlineData("http", "[::ffff:192.168.1.20]", false)]
    [InlineData("http", "[2001:db8::1]", false)]
    public void Plain_http_is_allowed_only_to_a_loopback_host(string scheme, string host, bool allowed)
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = scheme;
        context.Request.Host = new HostString(host, 8080);

        Assert.Equal(allowed, HttpsGuard.Allows(context.Request));
    }

    // ---- AC-10: origins ------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("HTTPS://Orvano.Example.com:443", "https://orvano.example.com")]
    [InlineData("http://orvano.example.com:80", "http://orvano.example.com")]
    [InlineData("https://orvano.example.com:80", "https://orvano.example.com:80")]
    [InlineData("http://localhost:3000", "http://localhost:3000")]
    [InlineData(" http://localhost:3000 ", "http://localhost:3000")]
    [InlineData("http://localhost:3000/", "http://localhost:3000")]
    [InlineData("http://[::1]:3000", "http://[::1]:3000")]
    [InlineData("https://Bücher.example", "https://xn--bcher-kva.example")]
    public void An_origin_is_normalized_to_lowercase_without_a_default_port(string origin, string normalized) =>
        Assert.Equal(normalized, OriginRules.Normalize(origin));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("null")]
    [InlineData("localhost:3000")]
    [InlineData("ftp://orvano.example.com")]
    [InlineData("http://orvano.example.com/console")]
    [InlineData("http://orvano.example.com?x=1")]
    [InlineData("http://orvano.example.com#top")]
    [InlineData("http://user:pass@orvano.example.com")]
    [InlineData("/relative")]
    public void Text_that_is_not_an_absolute_http_origin_without_a_path_normalizes_to_nothing(string? origin) =>
        Assert.Null(OriginRules.Normalize(origin));

    [Fact]
    public void A_request_origin_is_built_from_its_scheme_and_host_like_a_sent_origin()
    {
        Assert.Equal("https://orvano.example.com", OriginRules.Of("https", "Orvano.Example.com:443"));
        Assert.Equal("http://localhost:5000", OriginRules.Of("http", "localhost:5000"));
        Assert.Equal(OriginRules.Normalize("HTTPS://ORVANO.example.com"), OriginRules.Of("https", "orvano.example.com"));
    }

    // ---- AC-2 and "Configuration required": the settings check ---------------------------------------------------

    [Fact]
    public void The_default_settings_pass()
    {
        Assert.True(new AuthOptionsValidator().Validate(null, new AuthOptions()).Succeeded);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("7qk2-m4xr-9dob-zt6w-3hnp-8vgs")]
    public void An_unset_or_valid_pinned_token_passes(string? token)
    {
        Assert.True(new AuthOptionsValidator().Validate(null, new AuthOptions { SetupToken = token }).Succeeded);
    }

    [Theory]
    [InlineData("7QK2-M4XR-9D0B-ZT6W-3HNP")]                 // 20 characters
    [InlineData("7QK2-M4XR-9D0B-ZT6W-3HNP-8VGU")]            // U
    [InlineData("SHORT")]
    public void A_bad_pinned_token_fails_naming_the_setting_but_never_its_value(string token)
    {
        var result = new AuthOptionsValidator().Validate(null, new AuthOptions { SetupToken = token });

        Assert.True(result.Failed);
        var message = Assert.Single(result.Failures!);
        Assert.Contains("Auth:SetupToken", message, StringComparison.Ordinal);
        Assert.DoesNotContain(token, message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(SetupTokenFormat.Normalize(token), message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Auth:Sessions:IdleTimeout", "idle short")]
    [InlineData("Auth:Sessions:IdleTimeout", "idle long")]
    [InlineData("Auth:Sessions:Lifetime", "lifetime under idle")]
    [InlineData("Auth:Sessions:Lifetime", "lifetime long")]
    [InlineData("Auth:Sessions:MaxPerAccount", "cap zero")]
    [InlineData("Auth:Sessions:MaxPerAccount", "cap high")]
    [InlineData("Auth:SignIn:MaxFailures", "failures zero")]
    [InlineData("Auth:SignIn:MaxFailures", "failures high")]
    [InlineData("Auth:SignIn:FailureWindow", "window short")]
    [InlineData("Auth:SignIn:FailureWindow", "window long")]
    [InlineData("Auth:Password:MaxConcurrentHashes", "hashes zero")]
    [InlineData("Auth:Password:MaxConcurrentHashes", "hashes high")]
    [InlineData("Auth:AllowedOrigins:1", "origin with a path")]
    public void A_setting_out_of_range_fails_naming_it(string setting, string change)
    {
        var options = new AuthOptions();
        switch (change)
        {
            case "idle short": options.Sessions.IdleTimeout = TimeSpan.FromMinutes(4); break;
            case "idle long": options.Sessions.IdleTimeout = TimeSpan.FromDays(31); options.Sessions.Lifetime = TimeSpan.FromDays(31); break;
            case "lifetime under idle": options.Sessions.Lifetime = TimeSpan.FromDays(6); break;
            case "lifetime long": options.Sessions.Lifetime = TimeSpan.FromDays(91); break;
            case "cap zero": options.Sessions.MaxPerAccount = 0; break;
            case "cap high": options.Sessions.MaxPerAccount = 1_001; break;
            case "failures zero": options.SignIn.MaxFailures = 0; break;
            case "failures high": options.SignIn.MaxFailures = 101; break;
            case "window short": options.SignIn.FailureWindow = TimeSpan.FromSeconds(59); break;
            case "window long": options.SignIn.FailureWindow = TimeSpan.FromDays(1) + TimeSpan.FromSeconds(1); break;
            case "hashes zero": options.Password.MaxConcurrentHashes = 0; break;
            case "hashes high": options.Password.MaxConcurrentHashes = 65; break;
            default: options.AllowedOrigins.Add("http://localhost:3000"); options.AllowedOrigins.Add("http://localhost:3000/console"); break;
        }

        var result = new AuthOptionsValidator().Validate(null, options);

        Assert.True(result.Failed);
        var failure = Assert.Single(result.Failures!);
        Assert.StartsWith($"The setting {setting} ", failure, StringComparison.Ordinal);
    }

    [Fact]
    public void The_edges_of_every_range_pass()
    {
        var low = new AuthOptions { Sessions = { IdleTimeout = TimeSpan.FromMinutes(5), Lifetime = TimeSpan.FromMinutes(5), MaxPerAccount = 1 }, SignIn = { MaxFailures = 1, FailureWindow = TimeSpan.FromMinutes(1) }, Password = { MaxConcurrentHashes = 1 } };
        var high = new AuthOptions { Sessions = { IdleTimeout = TimeSpan.FromDays(30), Lifetime = TimeSpan.FromDays(90), MaxPerAccount = 1_000 }, SignIn = { MaxFailures = 100, FailureWindow = TimeSpan.FromDays(1) }, Password = { MaxConcurrentHashes = 64 } };
        high.AllowedOrigins.Add("https://console.example.com");

        Assert.True(new AuthOptionsValidator().Validate(null, low).Succeeded);
        Assert.True(new AuthOptionsValidator().Validate(null, high).Succeeded);
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 2)]
    [InlineData(16, 16)]
    [InlineData(64, 64)]
    [InlineData(65, 64)]
    [InlineData(256, 64)]
    public void The_default_hash_limit_passes_its_own_check_on_a_machine_of_any_size(int processors, int expected)
    {
        var hashes = AuthOptions.PasswordSettings.DefaultHashes(processors);

        Assert.Equal(expected, hashes);
        Assert.True(new AuthOptionsValidator().Validate(null, new AuthOptions { Password = { MaxConcurrentHashes = hashes } }).Succeeded);
    }

    // ---- AC-6: the hash limit ------------------------------------------------------------------------------------

    [Fact]
    public async Task With_one_slot_busy_eight_requests_wait_and_the_ninth_is_refused_at_once()
    {
        using var hasher = new HeldHasher();
        using var meters = new TestMeterFactory();
        using var gate = Gate(hasher, meters, slots: 1);
        hasher.Hold();

        var running = gate.HashAsync(new SecretValue("password one two"), Cancel);
        await hasher.WaitUntilInsideAsync(1);
        var waiting = Enumerable.Range(0, 8).Select(_ => gate.HashAsync(new SecretValue("password one two"), Cancel)).ToList();

        await Assert.ThrowsAsync<AuthBusyException>(() => gate.HashAsync(new SecretValue("password one two"), Cancel));

        hasher.Release();
        await Task.WhenAll(waiting.Append(running));
        Assert.Equal(9, hasher.Calls);
    }

    [Fact]
    public async Task A_cancelled_waiter_leaves_the_queue_and_frees_its_place()
    {
        using var hasher = new HeldHasher();
        using var meters = new TestMeterFactory();
        using var gate = Gate(hasher, meters, slots: 1);
        hasher.Hold();
        var running = gate.HashAsync(new SecretValue("password one two"), Cancel);
        await hasher.WaitUntilInsideAsync(1);
        using var leaving = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        var cancelled = gate.HashAsync(new SecretValue("password one two"), leaving.Token);
        var waiting = Enumerable.Range(0, 7).Select(_ => gate.HashAsync(new SecretValue("password one two"), Cancel)).ToList();

        await leaving.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        // Its place is free again: one more may wait.
        waiting.Add(gate.HashAsync(new SecretValue("password one two"), Cancel));

        hasher.Release();
        await Task.WhenAll(waiting.Append(running));
        Assert.Equal(9, hasher.Calls);
    }

    [Fact]
    public async Task A_request_that_waits_ten_seconds_for_a_slot_is_refused()
    {
        using var hasher = new HeldHasher();
        using var meters = new TestMeterFactory();
        using var gate = Gate(hasher, meters, slots: 1);
        hasher.Hold();
        var running = gate.VerifyAsync(new SecretValue("password one two"), "$argon2id$", Cancel);
        await hasher.WaitUntilInsideAsync(1);
        var started = System.Diagnostics.Stopwatch.GetTimestamp();

        await Assert.ThrowsAsync<AuthBusyException>(() => gate.VerifyAsync(new SecretValue("password one two"), "$argon2id$", Cancel));

        Assert.InRange(System.Diagnostics.Stopwatch.GetElapsedTime(started), PasswordHashGate.MaxWait - TimeSpan.FromMilliseconds(100), PasswordHashGate.MaxWait + TimeSpan.FromSeconds(5));
        hasher.Release();
        await running;
    }

    [Fact]
    public async Task The_gate_hashes_the_nfkc_form_and_an_unknown_email_costs_one_verify()
    {
        using var hasher = new HeldHasher();
        using var meters = new TestMeterFactory();
        using var gate = Gate(hasher, meters, slots: 2);

        await gate.HashAsync(new SecretValue("ﬃﬃﬃﬃ"), Cancel);
        await gate.VerifyDummyAsync(new SecretValue("password one two"), Cancel);
        await gate.VerifyDummyAsync(new SecretValue("password one two"), Cancel);

        Assert.Equal("ffiffiffiffi", hasher.Passwords[0]);
        // One verify per unknown email; the dummy hash itself is made once per process.
        Assert.Equal(2, hasher.Verifies);
        Assert.Equal(2, hasher.Hashes);
    }

    private static PasswordHashGate Gate(IPasswordHasher hasher, IMeterFactory meters, int slots) =>
        new(hasher, Options.Create(new AuthOptions { Password = { MaxConcurrentHashes = slots } }), new AuthMetrics(meters));

    /// <summary>A fast fake hasher that can hold every call until released. The gate is what is under test.</summary>
    private sealed class HeldHasher : IPasswordHasher, IDisposable
    {
        private readonly ManualResetEventSlim _open = new(initialState: true);
        private int _inside;
        private int _hashes;
        private int _verifies;

        public List<string> Passwords { get; } = [];

        public int Calls => Hashes + Verifies;

        public int Hashes => Volatile.Read(ref _hashes);

        public int Verifies => Volatile.Read(ref _verifies);

        public void Hold() => _open.Reset();

        public void Release() => _open.Set();

        public async Task WaitUntilInsideAsync(int count)
        {
            var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
            while (Volatile.Read(ref _inside) < count)
            {
                Assert.True(DateTimeOffset.UtcNow < deadline, "The hasher was never entered.");
                await Task.Delay(10, Cancel);
            }
        }

        public string Hash(string normalizedPassword)
        {
            Interlocked.Increment(ref _hashes);
            Enter(normalizedPassword);
            return "$argon2id$fake";
        }

        public PasswordCheck Verify(string normalizedPassword, string stored)
        {
            Interlocked.Increment(ref _verifies);
            Enter(normalizedPassword);
            return new PasswordCheck(false, false);
        }

        public void Dispose() => _open.Dispose();

        private void Enter(string password)
        {
            lock (Passwords)
            {
                Passwords.Add(password);
            }

            Interlocked.Increment(ref _inside);
            try
            {
                _open.Wait(TimeSpan.FromSeconds(30));
            }
            finally
            {
                Interlocked.Decrement(ref _inside);
            }
        }
    }

    private sealed class TestMeterFactory : IMeterFactory
    {
        private readonly List<Meter> _meters = [];

        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options);
            _meters.Add(meter);
            return meter;
        }

        public void Dispose() => _meters.ForEach(m => m.Dispose());
    }
}
