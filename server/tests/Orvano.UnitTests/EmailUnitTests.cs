using System.Net.Sockets;
using MailKit.Net.Smtp;
using MailKit.Security;
using Orvano.Contracts;
using Orvano.Modules.Email.AuthEmails;
using Orvano.Modules.Email.Messages;
using Orvano.Modules.Email.Smtp;
using Orvano.Modules.Email.Templates;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;

namespace Orvano.UnitTests;

/// <summary>The <c>{{expires_in}}</c> words (spec 0017): rounded down, minutes up to 90, hours below 48, else days.</summary>
public sealed class ExpiresInTests
{
    [Theory]
    [InlineData(1, "1 minute")]
    [InlineData(15, "15 minutes")]
    [InlineData(90, "90 minutes")]
    [InlineData(91, "1 hour")]
    [InlineData(119, "1 hour")]
    [InlineData(120, "2 hours")]
    [InlineData(2879, "47 hours")]
    [InlineData(2880, "2 days")]
    [InlineData(1440 * 7, "7 days")]
    public void Words_round_down_at_each_boundary(int minutes, string words) => Assert.Equal(words, ExpiresIn.Words(minutes));

    // covers: what is left when the email goes out, rounded down; only the first 30 seconds of a minute are forgiven.
    [Theory]
    [InlineData(0, 15)]
    [InlineData(2, 15)]
    [InlineData(30, 15)]
    [InlineData(31, 14)]
    [InlineData(60, 14)]
    [InlineData(480, 7)]
    [InlineData(870, 1)]
    [InlineData(899, 1)]
    [InlineData(900, 1)]
    public void Minutes_are_those_left_rounded_down_and_never_zero(int secondsLater, int minutes)
    {
        var at = new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero);
        Assert.Equal(minutes, ExpiresIn.Minutes(at.AddSeconds(secondsLater), at.AddMinutes(15)));
    }
}

/// <summary>Rendering (spec 0017, AC-11).</summary>
public sealed class TemplateRendererTests
{
    private static readonly Dictionary<string, string> Values = new(StringComparer.Ordinal)
    {
        ["app_name"] = "Tom & Jerry's <App>",
        ["link"] = "https://example.com/a?x=1&y=2",
    };

    [Fact]
    public void Spaces_inside_the_braces_are_optional()
    {
        var email = TemplateRenderer.Render("{{app_name}}|{{ app_name }}|{{  app_name}}", "h", "{{link}}", Values);
        Assert.Equal("Tom & Jerry's <App>|Tom & Jerry's <App>|Tom & Jerry's <App>", email.Subject);
    }

    [Fact]
    public void Html_is_encoded_only_in_the_html_part()
    {
        var email = TemplateRenderer.Render("s", "<a href=\"{{link}}\">{{app_name}}</a>", "{{app_name}} {{link}}", Values);
        Assert.Equal("<a href=\"https://example.com/a?x=1&amp;y=2\">Tom &amp; Jerry&#39;s &lt;App&gt;</a>", email.Html);
        Assert.Equal("Tom & Jerry's <App> https://example.com/a?x=1&y=2", email.Text);
    }

    [Fact]
    public void Line_breaks_in_a_subject_value_become_spaces()
    {
        var email = TemplateRenderer.Render("Hi {{app_name}}", "h", "t", new Dictionary<string, string>(StringComparer.Ordinal) { ["app_name"] = "A\r\nB\nC" });
        Assert.Equal("Hi A B C", email.Subject);
    }

    [Theory]
    [InlineData("{{ Link }}")]
    [InlineData("{{link")]
    [InlineData("{ {link} }")]
    [InlineData("{{li-nk}}")]
    [InlineData("{{unknown}}")]
    public void A_sequence_that_does_not_match_or_has_no_value_stays_as_written(string text) =>
        Assert.Equal(text, TemplateRenderer.Render("s", "h", text, Values).Text);
}

/// <summary>What a template may hold (spec 0017, AC-8).</summary>
public sealed class TemplateRulesTests
{
    [Fact]
    public void Every_built_in_default_passes_its_own_rules()
    {
        foreach (var kind in TemplateKinds.All)
        {
            var content = BuiltInTemplates.For(kind);
            var errors = new List<FieldError>();
            Assert.True(TemplateRules.Check(kind, content.Subject, content.Html, content.Text, errors), $"{kind}: {string.Join("; ", errors.Select(e => e.Detail))}");
        }
    }

    [Fact]
    public void The_required_variable_is_code_for_the_passcode_and_link_for_the_rest()
    {
        Assert.Equal("code", TemplateRules.RequiredOf(AuthEmailKind.Passcode));
        Assert.All(new[] { AuthEmailKind.Verification, AuthEmailKind.MagicLink, AuthEmailKind.PasswordReset }, k => Assert.Equal("link", TemplateRules.RequiredOf(k)));
    }

    [Fact]
    public void Each_field_gets_its_own_error()
    {
        var errors = new List<FieldError>();
        Assert.False(TemplateRules.Check(AuthEmailKind.MagicLink, "Line\r\nbreak", "{{code}}", "no link", errors));
        Assert.Equal([("subject", "invalid_format"), ("html", "unknown_variable"), ("text", "missing_variable")], errors.Select(e => (e.Field, e.Code)));
    }

    // covers: Postgres stores no NUL, so each field refuses it.
    [Fact]
    public void A_nul_character_is_refused_on_its_field()
    {
        var errors = new List<FieldError>();
        Assert.False(TemplateRules.Check(AuthEmailKind.MagicLink, "a\0b", "<p>{{link}}\0</p>", "\0{{link}}", errors));
        Assert.Equal([("subject", "invalid_format"), ("html", "invalid_format"), ("text", "invalid_format")], errors.Select(e => (e.Field, e.Code)));
    }

    [Fact]
    public void Kind_names_round_trip()
    {
        Assert.Equal(["verification", "magic_link", "passcode", "password_reset"], TemplateKinds.All.Select(k => k.ToName()));
        Assert.True(TemplateKinds.TryParse("magic_link", out var kind));
        Assert.Equal(AuthEmailKind.MagicLink, kind);
        Assert.False(TemplateKinds.TryParse("MagicLink", out _));
    }
}

/// <summary>The MIME message (spec 0017, AC-11).</summary>
public sealed class MessageBuilderTests
{
    [Fact]
    public void The_message_is_multipart_alternative_text_then_html_with_the_headers()
    {
        var date = new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero);
        var id = EmailId.New();
        var message = MessageBuilder.Build("Acme \"Shop\" ✓", "auth@example.com", "ada@example.com",
            new RenderedEmail("Hello", "Plain", "<p>Html</p>"), MessageBuilder.AuthMessageId(id, "auth@example.com"), date);

        var body = Assert.IsType<MimeKit.MultipartAlternative>(message.Body);
        Assert.Equal(["text/plain", "text/html"], body.Select(p => p.ContentType.MimeType));
        Assert.All(body.OfType<MimeKit.TextPart>(), p => Assert.Equal("utf-8", p.ContentType.Charset));
        Assert.Equal($"{id}@example.com", message.MessageId);
        Assert.Equal("auto-generated", message.Headers["Auto-Submitted"]);
        Assert.Equal(date, message.Date);
        var from = Assert.IsType<MimeKit.MailboxAddress>(Assert.Single(message.From));
        Assert.Equal(("Acme \"Shop\" ✓", "auth@example.com"), (from.Name, from.Address));
        using var stream = new MemoryStream();
        message.WriteTo(stream, TestContext.Current.CancellationToken);
        var raw = System.Text.Encoding.ASCII.GetString(stream.ToArray());
        Assert.DoesNotContain("✓", raw, StringComparison.Ordinal);
    }

    [Fact]
    public void A_test_send_gets_a_fresh_message_id_on_the_senders_domain()
    {
        var a = MessageBuilder.FreshMessageId("auth@mail.example.com");
        var b = MessageBuilder.FreshMessageId("auth@mail.example.com");
        Assert.NotEqual(a, b);
        Assert.EndsWith("@mail.example.com", a, StringComparison.Ordinal);
    }
}

/// <summary>Failure classification by step (spec 0017, "Failure classification").</summary>
public sealed class SmtpFailureTests
{
    [Theory]
    [InlineData(SmtpErrorCode.RecipientNotAccepted, SmtpStatusCode.MailboxUnavailable, true)]
    [InlineData(SmtpErrorCode.MessageNotAccepted, SmtpStatusCode.TransactionFailed, true)]
    [InlineData(SmtpErrorCode.SenderNotAccepted, SmtpStatusCode.MailboxUnavailable, false)]
    [InlineData(SmtpErrorCode.UnexpectedStatusCode, SmtpStatusCode.AuthenticationRequired, false)]
    [InlineData(SmtpErrorCode.RecipientNotAccepted, SmtpStatusCode.MailboxBusy, false)]
    public void Only_a_5xx_to_the_recipient_or_the_message_is_permanent(SmtpErrorCode code, SmtpStatusCode status, bool permanent)
    {
        var failure = SmtpSender.Classify(new SmtpCommandException(code, status, "No thanks"), SmtpStep.Send, "smtp.example.com:587");
        Assert.Equal(permanent, failure.Permanent);
        Assert.Equal((int)status, failure.StatusCode);
        Assert.StartsWith($"{(int)status} No thanks", failure.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Everything_else_is_temporary_and_names_the_step_and_the_host()
    {
        Assert.Contains("refused the username or password", SmtpSender.Classify(new AuthenticationException("bad"), SmtpStep.Authenticate, "h:1").Text, StringComparison.Ordinal);
        Assert.Contains("does not offer STARTTLS", SmtpSender.Classify(new NotSupportedException(), SmtpStep.Connect, "h:1").Text, StringComparison.Ordinal);
        Assert.Contains("does not offer authentication", SmtpSender.Classify(new NotSupportedException(), SmtpStep.Authenticate, "h:1").Text, StringComparison.Ordinal);
        Assert.Contains("Could not connect to h:1", SmtpSender.Classify(new SocketException((int)SocketError.ConnectionRefused), SmtpStep.Connect, "h:1").Text, StringComparison.Ordinal);
        Assert.Contains("while sending the email", SmtpSender.Classify(new IOException("reset"), SmtpStep.Send, "h:1").Text, StringComparison.Ordinal);
        Assert.All(new Exception[] { new AuthenticationException("x"), new IOException("x"), new SmtpProtocolException("x"), new InvalidOperationException("x") },
            e => Assert.False(SmtpSender.Classify(e, SmtpStep.Send, "h:1").Permanent));
    }

    [Fact]
    public void The_text_loses_control_characters_and_stops_at_1000()
    {
        Assert.Equal("a b c", SmtpFailure.Clean("a\r\nb\u0007\tc"));
        Assert.Equal(1000, SmtpFailure.Clean(new string('x', 5000)).Length);
    }

    // covers: the cut never leaves half a character, which Npgsql refuses to write.
    [Fact]
    public void The_cut_never_splits_a_surrogate_pair()
    {
        Assert.Equal(new string('x', 999), SmtpFailure.Clean(new string('x', 999) + "\U0001F600 and more"));
        Assert.Equal(new string('x', 998) + "\U0001F600", SmtpFailure.Clean(new string('x', 998) + "\U0001F600 and more"));
        Assert.Equal(new string('x', 998), SmtpFailure.Clean(new string('x', 998) + " \U0001F600").TrimEnd());
    }
}

/// <summary>The waits between attempts and the rules of a queued auth email (spec 0017, AC-12, AC-14).</summary>
public sealed class AuthEmailRuleTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(1, 15)]
    [InlineData(2, 60)]
    [InlineData(3, 120)]
    [InlineData(4, 300)]
    [InlineData(5, 600)]
    [InlineData(20, 600)]
    public void The_retry_plan_waits_15_seconds_then_1_2_5_and_10_minutes(int attempts, int seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), RetryPlan.After(attempts));

    [Fact]
    public void The_request_text_leaves_out_the_link_and_the_code()
    {
        var request = new AuthEmailRequest(ProjectId.New(), AuthEmailKind.MagicLink, "ada@example.com", null, "https://app.example.com/?t=secret", null, Now.AddMinutes(5));
        Assert.DoesNotContain("secret", request.ToString(), StringComparison.Ordinal);
    }

    public static TheoryData<AuthEmailKind, string, string?, string?, int> Broken => new()
    {
        { AuthEmailKind.Verification, "not an email", "https://a.example.com", null, 10 },
        { AuthEmailKind.Verification, "a@example.com", null, null, 10 },
        { AuthEmailKind.Verification, "a@example.com", "https://a.example.com", "123456", 10 },
        { AuthEmailKind.MagicLink, "a@example.com", "/relative", null, 10 },
        { AuthEmailKind.MagicLink, "a@example.com", "javascript:alert(1)", null, 10 },
        { AuthEmailKind.MagicLink, "a@example.com", "https://a.example.com/" + new string('x', 2048), null, 10 },
        { AuthEmailKind.Passcode, "a@example.com", null, "12", 10 },
        { AuthEmailKind.Passcode, "a@example.com", null, "abc123", 10 },
        { AuthEmailKind.Passcode, "a@example.com", "https://a.example.com", "123456", 10 },
        { AuthEmailKind.PasswordReset, "a@example.com", "https://a.example.com", null, 0 },
        { AuthEmailKind.PasswordReset, "a@example.com", "https://a.example.com", null, 7 * 24 * 60 + 1 },
        { (AuthEmailKind)42, "a@example.com", "https://a.example.com", null, 10 },
    };

    [Theory]
    [MemberData(nameof(Broken))]
    public void A_request_that_breaks_a_rule_throws(AuthEmailKind kind, string to, string? link, string? code, int minutes) =>
        Assert.Throws<ArgumentException>(() => AuthEmails.Check(new AuthEmailRequest(ProjectId.New(), kind, to, null, link, code, Now.AddMinutes(minutes)), Now));

    [Fact]
    public void A_good_request_answers_the_checked_recipient()
    {
        Assert.Equal("ada@example.com", AuthEmails.Check(new AuthEmailRequest(ProjectId.New(), AuthEmailKind.Passcode, "ada@example.com", null, null, "K7Q2XP", Now.AddDays(7)), Now));
        Assert.Equal("ada@example.com", AuthEmails.Check(new AuthEmailRequest(ProjectId.New(), AuthEmailKind.Verification, "ada@example.com", null, "http://localhost:3000/verify?t=1", null, Now.AddMinutes(1)), Now));
    }
}
