using System.Text;
using Orvano.Sdk.Tests.Fixture;
using Orvano.Sdk.Tests.Support;

namespace Orvano.Sdk.Tests;

/// <summary>Spec 0073, AC-3 and AC-4: the fixture services and models through the transport.</summary>
public sealed class ServiceTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Query_values_are_formatted_as_the_server_reads_them_and_null_is_left_out()
    {
        var handler = new FakeHandler().Json(200, Samples.Page(null));
        var page = await Fakes.Fixture(handler).Widget.ListAsync(
            color: "red & blue", createdAfter: new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.FromHours(2)), includeArchived: false, limit: 10, cancellationToken: Token);

        Assert.Equal(
            "/v1/widgets?color=red%20%26%20blue&created_after=2026-12-01T10%3A00%3A00.000000Z&include_archived=false&limit=10",
            handler.Seen[0].Uri.PathAndQuery);
        Assert.Null(page.NextCursor);
        Assert.Equal(WidgetStatus.Active, Assert.Single(page.Data).Status);
    }

    [Fact]
    public async Task The_walker_follows_every_cursor_from_the_first_page()
    {
        var handler = new FakeHandler().Json(200, Samples.Page("c2")).Json(200, Samples.Page("c3")).Json(200, Samples.Page(null));
        var items = new List<Widget>();
        await foreach (var widget in Fakes.Fixture(handler).Widget.ListAllAsync(limit: 1, cancellationToken: Token))
        {
            items.Add(widget);
        }

        Assert.Equal(3, items.Count);
        Assert.DoesNotContain("cursor", handler.Seen[0].Uri.Query, StringComparison.Ordinal);
        Assert.Contains("cursor=c2", handler.Seen[1].Uri.Query, StringComparison.Ordinal);
        Assert.Contains("cursor=c3", handler.Seen[2].Uri.Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Models_read_every_type()
    {
        var handler = new FakeHandler().Json(200, Samples.Widget);
        var widget = await Fakes.Fixture(handler).Widget.GetAsync("wdg_1", Token);

        Assert.Equal(1.5, widget.Weight);
        Assert.Equal(3, widget.Count);
        Assert.False(widget.Archived);
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero), widget.CreatedAt);
        Assert.Null(widget.ExpiresAt);
        Assert.Equal("usr_1", widget.Owner!.Id);
        Assert.Null(widget.Owner.Name);
        Assert.Equal(["prt_1"], widget.PartIds);
        Assert.Equal(2, widget.Metadata!["a"]!.AsArray().Count);
        Assert.Null(widget.Note);
        Assert.Equal(3, widget.Dimensions.Height);
    }

    [Fact]
    public async Task An_enum_value_the_server_adds_later_still_reads()
    {
        var handler = new FakeHandler().Json(200, Samples.Widget.Replace("\"active\"", "\"melted\"", StringComparison.Ordinal));
        var widget = await Fakes.Fixture(handler).Widget.GetAsync("wdg_1", Token);

        Assert.Equal("melted", widget.Status.Value);
        Assert.DoesNotContain(widget.Status, WidgetStatus.Known);
        Assert.Equal(WidgetStatus.OnHold, WidgetStatus.From("on.hold"));
        Assert.Equal("on.hold", WidgetStatus.OnHold.ToString());
    }

    [Fact]
    public async Task Unknown_fields_are_ignored()
    {
        var handler = new FakeHandler().Json(200, Samples.Widget.Replace("{\"id\"", "{\"extra\":{\"x\":1},\"id\"", StringComparison.Ordinal));
        var widget = await Fakes.Fixture(handler).Widget.GetAsync("wdg_1", Token);
        Assert.Equal("wdg_1", widget.Id);
    }

    [Fact]
    public async Task An_optional_field_left_out_is_not_sent_and_a_required_nullable_one_is()
    {
        var handler = new FakeHandler().Json(201, Samples.Widget);
        await Fakes.Fixture(handler).Widget.CreateAsync(new CreateWidgetRequest { Name = "Gear", Dimensions = new() { Width = 1, Height = 2 } }, cancellationToken: Token);

        Assert.Equal("""{"name":"Gear","dimensions":{"width":1,"height":2}}""", handler.Seen[0].Text);
    }

    [Fact]
    public async Task Presence_sends_an_assigned_null_and_nothing_for_a_field_left_out()
    {
        var handler = new FakeHandler().Json(200, Samples.Widget).Json(200, Samples.Widget).Json(200, Samples.Widget);
        var fixture = Fakes.Fixture(handler);
        await fixture.Widget.UpdateAsync("wdg_1", new UpdateWidgetRequest { ExpiresAt = null }, cancellationToken: Token);
        await fixture.Widget.UpdateAsync("wdg_1", cancellationToken: Token);
        await fixture.Widget.UpdateAsync("wdg_1", new UpdateWidgetRequest { Weight = 2.5, Name = "New" }, cancellationToken: Token);

        Assert.Equal("""{"expires_at":null}""", handler.Seen[0].Text);
        Assert.Equal("{}", handler.Seen[1].Text);
        Assert.Equal("""{"name":"New","weight":2.5}""", handler.Seen[2].Text);
    }

    [Fact]
    public void Presence_survives_with_and_takes_part_in_equality()
    {
        var cleared = new UpdateWidgetRequest { ExpiresAt = null };
        var empty = new UpdateWidgetRequest();

        Assert.NotEqual(cleared, empty);
        Assert.Equal(cleared, cleared with { });
        Assert.True(((IOrvanoPresence)(cleared with { Name = "x" })).IsSet("expires_at"));
        Assert.False(((IOrvanoPresence)empty).IsSet("expires_at"));
    }

    [Fact]
    public async Task A_form_sends_each_part_with_its_type_and_a_file_name()
    {
        var handler = new FakeHandler().Json(200, Samples.Widget);
        var form = new AttachPictureForm
        {
            Picture = OrvanoUpload.FromBytes([1, 2, 3], "a.png", "image/png"),
            Caption = "Front",
            Dimensions = new Dimensions { Width = 1, Height = 2 },
        };
        await Fakes.Fixture(handler).Widget.AttachPictureAsync("wdg_1", form, cancellationToken: Token);

        var seen = handler.Seen[0];
        Assert.StartsWith("multipart/form-data; boundary=\"orvano-000102030405060708090a0b0c0d0e0f\"", seen.ContentType, StringComparison.Ordinal);
        var text = Encoding.UTF8.GetString(seen.Body);
        Assert.Contains("name=\"picture\"; filename=\"a.png\"", text, StringComparison.Ordinal);
        Assert.Contains("Content-Type: image/png", text, StringComparison.Ordinal);
        Assert.Contains("name=\"caption\"", text, StringComparison.Ordinal);
        Assert.Contains("Front", text, StringComparison.Ordinal);
        Assert.Contains("Content-Type: application/json", text, StringComparison.Ordinal);
        Assert.Contains("""{"width":1,"height":2}""", text, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"label\"", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_dry_run_with_no_content_answers_its_effects()
    {
        var handler = new FakeHandler().Json(200, """{"dry_run":true,"status":204,"result":null,"effects":{"events":[],"sql":["delete"]}}""");
        var result = await Fakes.Fixture(handler).Widget.DryRun.DeleteAsync("wdg_1", Token);

        Assert.Equal(204, result.Status);
        Assert.Null(result.Result);
        Assert.Equal(["delete"], result.Effects.Sql);
    }

    [Fact]
    public async Task A_map_body_is_sent_as_given()
    {
        var handler = new FakeHandler().Json(200, """{"ok":true}""");
        await Fakes.Fixture(handler).Gauge.RecordAsync([], cancellationToken: Token);
        Assert.Equal("{}", handler.Seen[0].Text);
    }

    [Fact]
    public async Task A_required_argument_cannot_be_null()
    {
        var fixture = Fakes.Fixture(new FakeHandler());
        await Assert.ThrowsAsync<ArgumentNullException>(() => fixture.Widget.GetAsync(null!, Token));
        await Assert.ThrowsAsync<ArgumentNullException>(() => fixture.Widget.CreateAsync(null!, cancellationToken: Token));
    }

    [Fact]
    public void Error_codes_are_constants()
    {
        Assert.Equal("widget.locked", Fixture.OrvanoErrorCodes.WidgetLocked);
        Assert.Equal("rate_limit.exceeded", OrvanoErrorCodes.RateLimitExceeded);
    }

    [Fact]
    public void Every_group_is_a_property_and_management_is_not()
    {
        var names = typeof(Fixture.ServerServices).GetProperties().Select(p => p.Name).Order().ToList();
        Assert.Equal(["Gadget", "Gauge", "Widget"], names);
        Assert.Null(typeof(Fixture.ServerServices).Assembly.GetType("Orvano.Sdk.Tests.Fixture.GizmoService"));
        Assert.Null(typeof(OrvanoServer).Assembly.GetTypes().FirstOrDefault(t => t.Name.EndsWith("Service", StringComparison.Ordinal) && t.Name.Contains("Project", StringComparison.Ordinal)));
    }

}
