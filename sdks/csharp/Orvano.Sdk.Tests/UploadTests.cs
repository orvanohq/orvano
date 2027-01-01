using Orvano.Sdk.Tests.Fixture;
using Orvano.Sdk.Tests.Support;

namespace Orvano.Sdk.Tests;

/// <summary>Spec 0073, AC-4 and AC-7: what an <see cref="OrvanoUpload"/> puts on the wire.</summary>
public sealed class UploadTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<SeenRequest> SendAsync(OrvanoUpload upload, string? idempotencyKey = null)
    {
        var handler = new FakeHandler().Json(200, Samples.Widget);
        await Fakes.Fixture(handler).Widget.AttachPictureAsync("wdg_1", new AttachPictureForm { Picture = upload }, idempotencyKey: idempotencyKey, cancellationToken: Token);
        return Assert.Single(handler.Seen);
    }

    [Fact]
    public async Task A_stream_that_cannot_seek_sends_the_length_it_was_given()
    {
        using var stream = new ForwardStream([1, 2, 3]);
        var seen = await SendAsync(OrvanoUpload.FromStream(stream, "a.png", "image/png", length: 3));

        Assert.Equal(seen.Body.Length, seen.ContentLength);
        Assert.NotNull(seen.Header("Idempotency-Key"));
        Assert.Contains("\u0001\u0002\u0003", seen.Text, StringComparison.Ordinal);
    }

    // The server refuses a key with no Content-Length (spec 0041), and such a call is sent once anyway.
    [Fact]
    public async Task A_stream_of_unknown_length_gets_no_key_of_the_sdk()
    {
        using var stream = new ForwardStream([1, 2, 3]);
        var seen = await SendAsync(OrvanoUpload.FromStream(stream, "a.png", "image/png"));

        Assert.Null(seen.ContentLength);
        Assert.Null(seen.Header("Idempotency-Key"));
        Assert.Contains("\u0001\u0002\u0003", seen.Text, StringComparison.Ordinal);

        using var second = new ForwardStream([1, 2, 3]);
        Assert.Equal("mine", (await SendAsync(OrvanoUpload.FromStream(second, "a.png"), "mine")).Header("Idempotency-Key"));
    }

    [Fact]
    public async Task A_stream_that_can_seek_sends_what_is_left_of_it()
    {
        using var stream = new MemoryStream([1, 2, 3]);
        stream.Position = 1;
        var seen = await SendAsync(OrvanoUpload.FromStream(stream, "a.png"));

        Assert.Equal(seen.Body.Length, seen.ContentLength);
        Assert.NotNull(seen.Header("Idempotency-Key"));
        Assert.Contains("\r\n\r\n\u0002\u0003\r\n", seen.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_callers_stream_stays_open()
    {
        using var stream = new MemoryStream([1, 2, 3]);
        await SendAsync(OrvanoUpload.FromStream(stream, "a.png"));
        Assert.True(stream.CanRead);
        stream.Position = 0;
        Assert.Equal(1, stream.ReadByte());

        using var forward = new ForwardStream([1, 2, 3]);
        await SendAsync(OrvanoUpload.FromStream(forward, "a.png", length: 3));
        Assert.True(forward.CanRead);
    }

    // The server reads filename* first and never unescapes a quote in filename.
    [Theory]
    [InlineData("say \"hi\".pdf", "filename=\"say _hi_.pdf\"; filename*=utf-8''say%20%22hi%22.pdf")]
    [InlineData("a b.pdf", "filename=\"a b.pdf\"")]
    public async Task A_file_name_reaches_the_server_as_given(string name, string expected)
    {
        var seen = await SendAsync(OrvanoUpload.FromBytes([1], name));
        Assert.Contains($"Content-Disposition: form-data; name=\"picture\"; {expected}\r\n", seen.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("png")]
    [InlineData("image/")]
    [InlineData("image/png, image/gif")]
    public void A_malformed_content_type_is_refused_when_the_upload_is_made(string contentType)
    {
        Assert.Equal("contentType", Assert.Throws<ArgumentException>(() => OrvanoUpload.FromBytes([1], "a.png", contentType)).ParamName);
        using var stream = new MemoryStream([1]);
        Assert.Equal("contentType", Assert.Throws<ArgumentException>(() => OrvanoUpload.FromStream(stream, "a.png", contentType)).ParamName);
    }

    [Fact]
    public async Task A_content_type_with_a_parameter_is_sent()
    {
        var seen = await SendAsync(OrvanoUpload.FromBytes([1], "a.txt", "text/plain; charset=utf-8"));
        Assert.Contains("Content-Type: text/plain; charset=utf-8\r\n", seen.Text, StringComparison.Ordinal);
    }
}
