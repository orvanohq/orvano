using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Modules.Auth.Passwords;

namespace Orvano.IntegrationTests;

/// <summary>
/// A stand in for the Pwned Passwords range API on the <c>breached_passwords</c> client (spec 0018, "Critical test
/// scenarios"), so no test reaches the network. It records every request and answers through <see cref="Answer"/>.
/// </summary>
public sealed class FakeRangeHandler : HttpMessageHandler
{
    /// <summary>The requests seen: the full URI and the headers that matter.</summary>
    public ConcurrentQueue<(Uri Uri, string? Padding, string? UserAgent)> Requests { get; } = new();

    /// <summary>How the next request is answered. By default, a clean range with padding rows.</summary>
    public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Answer { get; set; } = (_, _) => Task.FromResult(Range());

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        Requests.Enqueue((request.RequestUri!, Header(request, "Add-Padding"), Header(request, "User-Agent")));
        return await Answer(request, cancellationToken);
    }

    /// <summary>A <c>200</c> range answer of <c>SUFFIX:COUNT</c> lines.</summary>
    public static HttpResponseMessage Range(params (string Suffix, int Count)[] rows)
    {
        var lines = rows.Select(r => $"{r.Suffix}:{r.Count}").Append("00000000000000000000000000000000000:0").Append("0018A45C4D1DEF81644B54AB7F969B88D65:3");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(string.Join("\r\n", lines), Encoding.UTF8, "text/plain") };
    }

    /// <summary>The 40 uppercase hex SHA-1 of a password as the check hashes it (NFKC, UTF-8).</summary>
#pragma warning disable CA5350 // The range API is keyed by SHA-1, so the test computes the same key.
    public static string Sha1Of(string password) =>
        Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(password.Normalize(NormalizationForm.FormKC))));
#pragma warning restore CA5350

    /// <summary>An answer that lists <paramref name="password"/> as seen <paramref name="count"/> times.</summary>
    public static HttpResponseMessage Listing(string password, int count = 42) => Range((Sha1Of(password)[5..], count));

    private static string? Header(HttpRequestMessage request, string name) =>
        request.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : null;
}

/// <summary>Helpers for the breach check tests.</summary>
public static class BreachTestSupport
{
    /// <summary>The settings that turn the check on (test hosts leave it off).</summary>
    public static Dictionary<string, string> On(IReadOnlyDictionary<string, string>? more = null)
    {
        var settings = new Dictionary<string, string> { ["Auth:BreachedPasswords:Enabled"] = "true" };
        foreach (var (key, value) in more ?? new Dictionary<string, string>())
        {
            settings[key] = value;
        }

        return settings;
    }

    /// <summary>Sends the <c>breached_passwords</c> client through <paramref name="handler"/>, kept for the host's life.</summary>
    public static void UseFakeRange(this IServiceCollection services, FakeRangeHandler handler) =>
        services.AddHttpClient(BreachedPasswordCheck.ClientName)
            .ConfigurePrimaryHttpMessageHandler(() => handler)
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan);
}
