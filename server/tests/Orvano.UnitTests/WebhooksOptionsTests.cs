using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Api;
using Orvano.Modules.Webhooks;

namespace Orvano.UnitTests;

/// <summary>
/// Plain <c>http</c> webhooks are for a receiver on this machine or the operator's own network (spec 0101, AC-13): startup
/// refuses the setting anywhere else and names it.
/// </summary>
public sealed class WebhooksOptionsTests
{
    [Theory]
    [InlineData("https://orvano.example.com", "", false)]
    [InlineData("https://orvano.example.com", "  ", false)]
    [InlineData("", "", false)]
    [InlineData("https://orvano.example.com", "10.0.0.0/8", true)]
    [InlineData("http://localhost:8080", "", true)]
    [InlineData("http://127.0.0.1:8080", "", true)]
    [InlineData("https://dev.localhost", "", true)]
    public void Http_is_allowed_only_on_loopback_or_with_private_ranges(string publicUrl, string ranges, bool allowed)
    {
        var validator = new WebhooksOptionsValidator(Options.Create(new PublicUrlOptions { PublicUrl = publicUrl }));

        var result = validator.Validate(null, new WebhooksOptions { AllowHttp = true, AllowPrivateRanges = ranges });

        Assert.Equal(allowed, result.Succeeded);
        if (!allowed)
        {
            Assert.Contains("Webhooks:AllowHttp", Assert.Single(result.Failures!), StringComparison.Ordinal);
        }

        Assert.True(validator.Validate(null, new WebhooksOptions { AllowPrivateRanges = ranges }).Succeeded);
    }
}
