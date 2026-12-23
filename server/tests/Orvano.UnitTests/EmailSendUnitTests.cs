using System.Net;
using System.Security.Cryptography;
using Orvano.Infrastructure.Outbound;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Email.Sends;
using Orvano.Modules.Email.Topics;
using Orvano.Modules.Email.Unsubscribe;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;

namespace Orvano.UnitTests;

/// <summary>
/// The pure parts of spec 0054: the private host check (AC-21), the unsubscribe token (AC-18, AC-19), the topic send's
/// footer (AC-18) and the field rules of sends and topics (AC-1, AC-10, AC-11).
/// </summary>
public sealed class EmailSendUnitTests
{
    private sealed class Hmac(byte[] key) : IKeyedHash
    {
        public byte[] Compute(string purpose, ReadOnlySpan<byte> data)
        {
            Assert.Equal(UnsubscribeToken.Purpose, purpose);
            return HMACSHA256.HashData(key, data);
        }
    }

    private static readonly Hmac Key = new(RandomNumberGenerator.GetBytes(32));

    // covers: AC-21, every range the spec names is refused and a public address is not.
    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("10.1.2.3", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.31.255.255", true)]
    [InlineData("192.168.1.1", true)]
    [InlineData("169.254.10.10", true)]
    [InlineData("100.64.0.1", true)]
    [InlineData("100.127.255.255", true)]
    [InlineData("0.0.0.0", true)]
    [InlineData("224.0.0.1", true)]
    [InlineData("255.255.255.255", true)]
    [InlineData("::", true)]
    [InlineData("::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("fc00::1", true)]
    [InlineData("fd12:3456::1", true)]
    [InlineData("ff02::1", true)]
    [InlineData("::ffff:10.0.0.1", true)]
    [InlineData("::ffff:127.0.0.1", true)]
    [InlineData("172.15.255.255", false)]
    [InlineData("172.32.0.1", false)]
    [InlineData("100.63.255.255", false)]
    [InlineData("100.128.0.1", false)]
    [InlineData("93.184.216.34", false)]
    [InlineData("2606:4700::1111", false)]
    [InlineData("::ffff:93.184.216.34", false)]
    public void The_private_host_check_refuses_every_private_range_and_lets_a_public_address_through(string address, bool refused)
    {
        Assert.Equal(!refused, OutboundAddressRule.Strict.IsAllowed(IPAddress.Parse(address)));
    }

    // covers: AC-18, AC-19
    [Fact]
    public void An_unsubscribe_token_is_107_characters_round_trips_and_holds_no_address()
    {
        var target = new UnsubscribeTarget(ProjectId.New(), EmailTopicId.New(), UserId.New());
        var token = UnsubscribeToken.Create(Key, target);

        Assert.Equal(UnsubscribeToken.Length, token.Length);
        Assert.Matches("^[A-Za-z0-9_-]{107}$", token);
        Assert.Equal(target, UnsubscribeToken.Verify(Key, token));
        Assert.Equal(token, UnsubscribeToken.Create(Key, target));
    }

    // covers: AC-19, a token that does not verify answers nothing, so the endpoint reads no row.
    [Fact]
    public void A_tampered_truncated_padded_or_foreign_token_does_not_verify()
    {
        var target = new UnsubscribeTarget(ProjectId.New(), EmailTopicId.New(), UserId.New());
        var token = UnsubscribeToken.Create(Key, target);
        var flipped = token[..10] + (token[10] == 'A' ? 'B' : 'A') + token[11..];

        Assert.Null(UnsubscribeToken.Verify(Key, flipped));
        Assert.Null(UnsubscribeToken.Verify(Key, token[..^1]));
        Assert.Null(UnsubscribeToken.Verify(Key, token + "A"));
        Assert.Null(UnsubscribeToken.Verify(Key, token[..^1] + "="));
        Assert.Null(UnsubscribeToken.Verify(Key, null));
        Assert.Null(UnsubscribeToken.Verify(Key, ""));
        Assert.Null(UnsubscribeToken.Verify(Key, new string('!', UnsubscribeToken.Length)));
        Assert.Null(UnsubscribeToken.Verify(new Hmac(RandomNumberGenerator.GetBytes(32)), token));
    }

    // covers: AC-19, no character in the last place (where two bits are spare) throws or makes a second spelling.
    [Fact]
    public void Every_other_last_character_is_refused_without_throwing()
    {
        var target = new UnsubscribeTarget(ProjectId.New(), EmailTopicId.New(), UserId.New());
        var token = UnsubscribeToken.Create(Key, target);

        for (var c = (char)32; c < 127; c++)
        {
            var variant = token[..^1] + c;
            Assert.Equal(variant == token ? target : null, UnsubscribeToken.Verify(Key, variant));
        }
    }

    // covers: AC-18, each user's token names only that user.
    [Fact]
    public void Two_users_of_one_topic_get_different_tokens()
    {
        var project = ProjectId.New();
        var topic = EmailTopicId.New();
        var one = UnsubscribeToken.Create(Key, new UnsubscribeTarget(project, topic, UserId.New()));
        var two = UnsubscribeToken.Create(Key, new UnsubscribeTarget(project, topic, UserId.New()));

        Assert.NotEqual(one, two);
    }

    private static (bool Topic, SendContentRecord Content) Send(string? topic, string text, string? html) =>
        (topic is not null, new SendContentRecord("Hi", text, html, new Dictionary<string, string>()));

    private static readonly Dictionary<string, string> Values = new(StringComparer.Ordinal)
    {
        ["app_name"] = "Bakery",
        ["email"] = "ada@example.com",
        ["topic_name"] = "Bakery news",
        ["unsubscribe_url"] = "https://orvano.test/console/unsubscribe/#token=abc",
    };

    private static Orvano.Modules.Email.Messages.RenderedEmail Render((bool Topic, SendContentRecord Content) send) =>
        SendContent.Render(send.Topic, send.Content, Values);

    // covers: AC-18
    [Fact]
    public void A_topic_send_gets_the_footer_in_both_parts_and_the_HTML_one_goes_before_the_body_end()
    {
        var email = Render(Send("news", "Fresh bread.", "<html><body><p>Fresh bread.</p></body></html>"));

        Assert.StartsWith("Fresh bread.", email.Text, StringComparison.Ordinal);
        Assert.Contains("You get this email because you subscribed to Bakery news.", email.Text, StringComparison.Ordinal);
        Assert.Contains("Unsubscribe: https://orvano.test/console/unsubscribe/#token=abc", email.Text, StringComparison.Ordinal);
        var footer = email.Html.IndexOf("You get this email because you subscribed to Bakery news.", StringComparison.Ordinal);
        Assert.InRange(footer, 0, email.Html.IndexOf("</body>", StringComparison.Ordinal));
        Assert.Contains("href=\"https://orvano.test/console/unsubscribe/#token=abc\"", email.Html, StringComparison.Ordinal);
    }

    // covers: AC-18, a part that already holds the link gets no footer; the other part still does.
    [Fact]
    public void A_part_that_places_the_unsubscribe_url_itself_gets_no_footer()
    {
        var email = Render(Send("news", "Leave: {{ unsubscribe_url }}", "<p>Fresh bread.</p>"));

        Assert.Equal("Leave: https://orvano.test/console/unsubscribe/#token=abc", email.Text);
        Assert.EndsWith("Unsubscribe</a></p>", email.Html, StringComparison.Ordinal);
    }

    // covers: AC-10, AC-18, a user send gets no footer and a text only send no HTML.
    [Fact]
    public void A_user_send_gets_no_footer_and_a_text_only_send_renders_no_HTML()
    {
        var email = Render(Send(null, "Hi {{email}}", null));

        Assert.Equal("Hi ada@example.com", email.Text);
        Assert.Equal("", email.Html);
    }

    // covers: AC-11 (spec 0054), widened by spec 0056 AC-7: a custom name is a variable now; a topic only one is still refused in a user send.
    [Theory]
    [InlineData(false, "{{ unsubscribe_url }}", "works only in a topic send")]
    [InlineData(false, "{{ topic_name }}", "works only in a topic send")]
    public void A_topic_only_variable_is_refused_on_its_field_in_a_user_send(bool topic, string text, string detail)
    {
        var errors = new List<FieldError>();
        SendContent.Check("Hi", text, null, null, topic, errors, out _);

        var error = Assert.Single(errors);
        Assert.Equal(("text", "unknown_variable"), (error.Field, error.Code));
        Assert.Contains(detail, error.Detail, StringComparison.Ordinal);
    }

    // covers: spec 0056 AC-7, a custom name passes the content check; its value is checked by SendVariables.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_custom_variable_passes_the_content_check(bool topic)
    {
        var errors = new List<FieldError>();
        SendContent.Check("Hi", "{{ first_name }}", null, null, topic, errors, out _);

        Assert.Empty(errors);
    }

    // covers: AC-10
    [Fact]
    public void The_send_fields_follow_their_length_line_and_address_rules()
    {
        var errors = new List<FieldError>();
        SendContent.Check("Two\nlines", "", "", "not an address", topic: true, errors, out var replyTo);

        Assert.Null(replyTo);
        Assert.Equal(
            [("subject", "invalid_format"), ("text", "invalid_length"), ("html", "invalid_length"), ("reply_to", "invalid_format")],
            errors.Select(e => (e.Field, e.Code)));

        errors.Clear();
        SendContent.Check(new string('s', 201), new string('t', 50_001), new string('h', 100_001), null, topic: false, errors, out _);
        Assert.Equal(["subject", "text", "html"], errors.Select(e => e.Field));

        errors.Clear();
        SendContent.Check(new string('s', 200), "{{app_name}} {{email}}", null, "Shop@Example.com", topic: false, errors, out replyTo);
        Assert.Empty(errors);
        Assert.NotNull(replyTo);
    }

    // covers: AC-1
    [Theory]
    [InlineData("news", true)]
    [InlineData("0-release_notes", true)]
    [InlineData("a", true)]
    [InlineData("", false)]
    [InlineData("News", false)]
    [InlineData("-news", false)]
    [InlineData("_news", false)]
    [InlineData("news letter", false)]
    [InlineData("news.letter", false)]
    public void A_topic_key_is_lowercase_letters_digits_dash_and_underscore_starting_with_a_letter_or_digit(string key, bool valid)
    {
        Assert.Equal(valid, TopicRules.IsKey(key));
    }

    // covers: AC-1, the key is at most 63 characters.
    [Fact]
    public void A_topic_key_is_at_most_63_characters()
    {
        Assert.True(TopicRules.IsKey(new string('a', 63)));
        Assert.False(TopicRules.IsKey(new string('a', 64)));
    }
}
