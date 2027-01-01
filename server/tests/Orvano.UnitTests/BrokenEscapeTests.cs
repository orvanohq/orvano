using System.Buffers.Text;
using System.Text;
using System.Text.Json;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Paging;
using Orvano.Infrastructure.Api.Requests;
using Orvano.Modules.Ai.OAuth;
using Orvano.Modules.Auth.OAuth;
using Orvano.Modules.Auth.UserSessions.Tokens;
using Orvano.Modules.Email.Sends;
using Orvano.Modules.Realtime.Protocol;
using Orvano.Modules.Sites.Sites;
using Orvano.Modules.Storage.Files;
using Orvano.Wire.Json;

namespace Orvano.UnitTests;

/// <summary>
/// JSON from outside whose text cannot be read: half of a surrogate pair written as an escape, which the parser takes and
/// only reading the string or name refuses. Every reader answers it as the bad JSON it is, never as a failure of its own.
/// </summary>
public sealed class BrokenEscapeTests
{
    private static readonly JsonSerializerOptions Http = HttpOptions();

    [Theory]
    [InlineData("""{"v":1,"f":"\ud800","k":["a"]}""")]
    [InlineData("""{"v":1,"f":"abcd","k":["\udc00"]}""")]
    [InlineData("""{"\ud800":1,"v":1,"f":"abcd"}""")]
    public void A_cursor_is_refused(string json) =>
        Assert.Null(Cursor.Decode(Base64Url.EncodeToString(Encoding.UTF8.GetBytes(json)), "abcd", 1024));

    [Theory]
    [InlineData("""{"redirect_uris":["\ud800"]}""")]
    [InlineData("""{"redirect_uris":["http://localhost/cb"],"client_name":"\ud800"}""")]
    [InlineData("""{"redirect_uris":["http://localhost/cb"],"grant_types":["\udc00"]}""")]
    [InlineData("""{"redirect_uris":["http://localhost/cb"],"\ud800":1}""")]
    public void A_client_registration_is_not_json(string json)
    {
        var (error, description, _, uris) = RegisterEndpoint.Parse(Encoding.UTF8.GetBytes(json));

        Assert.Equal("invalid_client_metadata", error);
        Assert.Equal("The body is not JSON.", description);
        Assert.Null(uris);
    }

    [Theory]
    [InlineData("""{"type":"\ud800"}""")]
    [InlineData("""{"\ud800":1}""")]
    [InlineData("""{"type":"presence","id":"a","state":{"\udc00":"x"}}""")]
    [InlineData("""{"type":"broadcast","id":"a","event":"e","payload":["\ud800"]}""")]
    public void A_realtime_message_is_not_json(string json)
    {
        using var message = ClientMessage.TryParse(Encoding.UTF8.GetBytes(json), out var problem);

        Assert.Null(message);
        Assert.Equal("The message is not valid JSON.", problem);
    }

    [Theory]
    [InlineData("""{"a":"\ud800"}""")]
    [InlineData("""{"\udc00":1}""")]
    public void File_metadata_is_refused_by_its_own_rule_as_text_and_in_a_body(string json)
    {
        using var body = JsonDocument.Parse(json);

        Assert.Equal("invalid_value", MetadataRules.CheckText(json, out _)?.Code);
        Assert.Equal("invalid_value", MetadataRules.CheckElement(body.RootElement, checkSize: true, out _)?.Code);
    }

    // Other free form objects of a body keep the JSON as sent, so each converter has to refuse it while the body binds.
    [Theory]
    [InlineData(typeof(EmailVariables), """{"a":"\ud800"}""")]
    [InlineData(typeof(EmailVariables), """{"\udc00":"a"}""")]
    [InlineData(typeof(SiteEnvVars), """{"A":"\ud800"}""")]
    [InlineData(typeof(SiteEnvVars), """{"\udc00":"a"}""")]
    public void A_free_form_object_in_a_body_does_not_bind(Type type, string json) =>
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, type, Http));

    // The explanation of a failed body reads its names and values again.
    [Theory]
    [InlineData("""{"name":"x","\ud800":1}""")]
    [InlineData("""{"\udc00":{"name":"x"}}""")]
    [InlineData("""{"name":"\ud800"}""")]
    public void A_body_is_explained_as_bad_json(string json)
    {
        var body = Encoding.UTF8.GetBytes(json);
        var failure = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<Named>(body, Http));

        var answer = JsonBodyFailures.Explain(body, typeof(Named), Http, failure);

        Assert.Equal("request.invalid", answer.Definition.Code);
    }

    [Theory]
    [InlineData("""{"alg":"ES256","typ":"JWT","kid":"\ud800"}""", "{}")]
    [InlineData("""{"\ud800":1}""", "{}")]
    [InlineData("""{"alg":"ES256","typ":"JWT","kid":"KID"}""", """{"\udc00":1}""")]
    [InlineData("""{"alg":"ES256","typ":"JWT","kid":"KID"}""", """{"iss":"\ud800","aud":"a","sub":"a","sid":"a","iat":1,"exp":2}""")]
    public void An_access_token_is_no_token(string header, string payload)
    {
        var kid = Wire.Ids.SigningKeyId.New().ToString();
        var token = string.Join('.', new[] { header.Replace("KID", kid, StringComparison.Ordinal), payload, "sig" }.Select(p => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(p))));

        Assert.False(AccessTokenReader.TryParse(token, DateTimeOffset.UnixEpoch, out _));
    }

    [Theory]
    [InlineData("""{"name":{"firstName":"\ud800","lastName":"b"}}""")]
    [InlineData("""{"\ud800":1}""")]
    public void A_name_from_apple_is_dropped(string user) => Assert.Null(ProviderClient.AppleName(user));

    [Theory]
    [InlineData("""{"id_token":"\ud800","error":"\ud800"}""")]
    [InlineData("""{"\ud800":1}""")]
    public void A_token_answer_of_a_provider_holds_nothing(string body)
    {
        Assert.Null(ProviderClient.ReadIdToken(body));
        Assert.Equal("", ProviderClient.ErrorValue(body));
    }

    [Theory]
    [InlineData("""{"a":"\ud83d\ude00 \u0041 \\ud800"}""")]
    [InlineData("""[{"\ud83d\ude00":[null,1,true]}]""")]
    public void A_whole_pair_and_an_escaped_backslash_are_text(string json)
    {
        using var document = JsonText.Parse(json);

        Assert.True(JsonText.IsWhole(document.RootElement));
    }

    [Fact]
    public void Bytes_that_are_not_utf_8_are_bad_json_and_so_is_a_broken_name_the_repeated_name_check_reads()
    {
        Assert.Throws<JsonException>(() => JsonText.Parse(new byte[] { (byte)'"', 0xFF, (byte)'"' }));
        Assert.Throws<JsonException>(() => JsonText.Parse("""{"\ud800":1}""", new JsonDocumentOptions { AllowDuplicateProperties = false }));
    }

    private static JsonSerializerOptions HttpOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        HttpJsonRules.Apply(options);
        return options;
    }

    private sealed record Named(string Name);
}
