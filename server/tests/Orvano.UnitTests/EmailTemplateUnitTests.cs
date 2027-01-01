using System.Text.Json;
using Orvano.Modules.Email.AppTemplates;
using Orvano.Modules.Email.Messages;
using Orvano.Modules.Email.Sends;
using Orvano.Modules.Email.Templates;
using Orvano.Wire.Errors;

namespace Orvano.UnitTests;

/// <summary>
/// The pure parts of spec 0056: template names (AC-2), the variables of a send (AC-7), the one line subject (AC-8), the
/// daily limit by <c>send_at</c> (AC-10) and the redacted SMTP error (AC-16).
/// </summary>
public sealed class EmailTemplateUnitTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    // covers: AC-2
    [Fact]
    public void Custom_names_are_found_sorted_once_and_built_ins_and_non_names_are_left_out()
    {
        var names = AppTemplateRules.CustomNames("{{ order_id }} {{app_name}}", "{{city}} {{order_id}} {{order_id2}} {{OrderId}} {{order-id}}", "{{ zip }}");

        Assert.Equal(["city", "order_id", "zip"], names);
        Assert.True(AppTemplateRules.TopicOnly("Hi", "{{ unsubscribe_url }}", null));
        Assert.False(AppTemplateRules.TopicOnly("Hi", "{{ email }}", null));
    }

    // covers: AC-7, the shape of every entry is checked, and nothing quotes a value.
    [Fact]
    public void Variables_refuse_built_in_names_bad_names_and_bad_values_without_quoting_them()
    {
        var errors = new List<FieldError>();
        var json = JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
            ["email"] = "x",
            ["Bad"] = "x",
            ["count"] = 5,
            ["big"] = new string('s', SendVariables.MaxValue + 1),
            ["nul"] = "a\0b",
            ["fine"] = "",
        });

        SendVariables.Check(new EmailVariables(json), errors);

        Assert.Equal(5, errors.Count);
        Assert.All(errors, e => Assert.Equal("variables", e.Field));
        Assert.Contains(errors, e => e.Detail == "Orvano sets {{email}} itself.");
        Assert.DoesNotContain(errors, e => e.Detail.Contains("sss", StringComparison.Ordinal));
    }

    // covers: AC-7, every missing name in one error, sorted; unused entries dropped; an empty string is a value.
    [Fact]
    public void Missing_names_are_named_together_and_unused_entries_are_dropped()
    {
        var errors = new List<FieldError>();
        Assert.Null(SendVariables.Used(new Dictionary<string, string> { ["b"] = "1" }, ["c", "a", "b"], errors));
        var error = Assert.Single(errors);
        Assert.Equal("missing_variable", error.Code);
        Assert.Contains("{{a}}, {{c}}", error.Detail, StringComparison.Ordinal);

        errors.Clear();
        var used = SendVariables.Used(new Dictionary<string, string> { ["a"] = "", ["unused"] = "x" }, ["a"], errors);
        Assert.Empty(errors);
        Assert.Equal(new Dictionary<string, string> { ["a"] = "" }, used);
        Assert.Equal(new Dictionary<string, string> { ["a"] = "1", ["b"] = "[b]" }, SendVariables.ForTest(new Dictionary<string, string> { ["a"] = "1" }, ["a", "b"]));
    }

    // covers: AC-8
    [Fact]
    public void The_subject_turns_every_control_and_line_separator_into_a_space()
    {
        Assert.Equal("a b c d e f", TemplateRenderer.OneLine("a\r\nb\tc\u0085d\u2028e\u2029f"));
    }

    // covers: AC-10
    [Fact]
    public void The_limit_counts_every_window_that_holds_the_send_at()
    {
        (DateTimeOffset, int)[] others = [(Noon.AddHours(-23), 2), (Noon.AddHours(10), 2)];

        // At noon the windows starting 23 hours ago and at noon each hold 2: 2 + 2 fits a limit of 4.
        Assert.Null(DailyLimit.Refusal(others, Noon, 2, 4, sendNow: false));

        // Starting at noon, the window also holds the send at 10 pm: 2 + 2 + 1 passes.
        var detail = DailyLimit.Refusal(others, Noon, 3, 4, sendNow: true);
        Assert.NotNull(detail);
        Assert.Contains("already use 2", detail, StringComparison.Ordinal);
        Assert.DoesNotContain("frees up", detail, StringComparison.Ordinal);

        // With nothing ahead, a send now learns when room frees up.
        detail = DailyLimit.Refusal([(Noon.AddHours(-23), 3)], Noon, 2, 4, sendNow: true);
        Assert.Contains("Room for this send frees up at 2026-12-01T13:00:00Z.", detail, StringComparison.Ordinal);

        // A send exactly 24 hours away is in another window.
        Assert.Null(DailyLimit.Refusal([(Noon.AddHours(24), 4), (Noon.AddHours(-24), 4)], Noon, 4, 4, sendNow: false));
        Assert.Equal("This send is larger than the daily limit of 4 recipients.", DailyLimit.Refusal([], Noon, 5, 4, sendNow: true));
    }

    // covers: AC-16
    [Theory]
    [InlineData("550 5.1.1 ADA.Lovelace@Example.com unknown", "550 5.1.1 <recipient> unknown")]
    [InlineData("mailbox ada.lovelace full", "mailbox <recipient> full")]
    [InlineData("nothing here", "nothing here")]
    public void An_smtp_error_loses_the_address_and_its_long_local_part(string error, string expected)
    {
        Assert.Equal(expected, RecipientRedaction.Apply(error, "ada.lovelace@example.com"));
    }

    // covers: AC-16, a local part under 4 characters stays (it would hit ordinary words); the cap holds.
    [Fact]
    public void A_short_local_part_is_kept_and_the_result_stays_under_the_cap()
    {
        Assert.Equal("no <recipient> for bob", RecipientRedaction.Apply("no bob@x.io for bob", "bob@x.io"));
        Assert.Equal(RecipientRedaction.MaxError, RecipientRedaction.Apply(new string('e', 2000), "ada@example.com").Length);
        Assert.Equal(new string('e', 999), RecipientRedaction.Apply(new string('e', 999) + "\U0001F600", "ada@example.com"));
    }

    // covers: AC-1, Postgres stores no NUL, so each field refuses it.
    [Fact]
    public void A_nul_character_is_refused_on_its_field()
    {
        var errors = new List<FieldError>();
        AppTemplateRules.CheckContent("a\0b", "a\0b", "a\0b", topicAllowed: true, errors);
        Assert.Equal([("subject", "invalid_format"), ("text", "invalid_format"), ("html", "invalid_format")], errors.Select(e => (e.Field, e.Code)));
    }
}
