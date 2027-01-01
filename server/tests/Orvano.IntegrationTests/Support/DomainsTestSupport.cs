using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Sites.Domains;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// The DNS a domain test controls (spec 0083): a TXT record is present only after <see cref="Publish"/>, and a name set
/// with <see cref="Fail"/> answers a resolver error. Every lookup is counted.
/// </summary>
internal sealed class FakeDomainDns : IDomainDns
{
    private readonly ConcurrentDictionary<string, string> _records = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _failing = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string Name, bool Ipv6), AddressAnswer> _addresses = new();
    private readonly ConcurrentDictionary<string, string> _wildcards = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DnsHold> _holds = new(StringComparer.Ordinal);
    private int _lookups;

    public int Lookups => _lookups;

    /// <summary>Publishes <c>orvano-verify=&lt;token&gt;</c> at <c>_orvano-challenge.&lt;domain&gt;</c>.</summary>
    public void Publish(string domain, string recordValue) => _records[domain] = recordValue;

    public void Remove(string domain) => _records.TryRemove(domain, out _);

    public void Fail(string domain, bool failing = true)
    {
        if (failing)
        {
            _failing[domain] = true;
        }
        else
        {
            _failing.TryRemove(domain, out _);
        }
    }

    /// <summary>Makes the next TXT lookup of <paramref name="domain"/> slow: its answer is settled at once and arrives after <see cref="DnsHold.Release"/>.</summary>
    public DnsHold HoldNext(string domain) => _holds[domain] = new DnsHold();

    /// <summary>Answers <paramref name="addresses"/> for the A (IPv4) and AAAA (IPv6) questions of <paramref name="name"/>.</summary>
    public void PublishAddresses(string name, params string[] addresses)
    {
        var parsed = addresses.Select(System.Net.IPAddress.Parse).ToList();
        _addresses[(name, false)] = DomainDns.Addresses([.. parsed.Where(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)]);
        _addresses[(name, true)] = DomainDns.Addresses([.. parsed.Where(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)]);
    }

    /// <summary>Answers every name under <paramref name="parent"/> as <paramref name="name"/> does: a wildcard record.</summary>
    public void PublishWildcard(string parent, string name) => _wildcards[parent] = name;

    /// <summary>Answers one type of <paramref name="name"/> with <paramref name="answer"/>.</summary>
    public void SetAddressAnswer(string name, bool ipv6, AddressAnswer answer) => _addresses[(name, ipv6)] = answer;

    public Task<AddressAnswer> ResolveAsync(string name, bool ipv6, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _lookups);
        var dot = name.IndexOf('.', StringComparison.Ordinal);
        if (!_addresses.ContainsKey((name, ipv6)) && dot > 0 && _wildcards.TryGetValue(name[(dot + 1)..], out var target))
        {
            name = target;
        }

        return Task.FromResult(_addresses.GetValueOrDefault((name, ipv6)) ?? AddressAnswer.Missing);
    }

    public async Task<DnsAnswer> CheckAsync(string domain, string token, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _lookups);
        var answer = _failing.ContainsKey(domain) ? DnsAnswer.Error
            : _records.TryGetValue(domain, out var value) && value == DomainTokens.RecordValue(token) ? DnsAnswer.Present
            : DnsAnswer.Missing;
        if (_holds.TryRemove(domain, out var hold))
        {
            await hold.WaitAsync(cancellationToken);
        }

        return answer;
    }
}

/// <summary>One slow TXT lookup of <see cref="FakeDomainDns"/>.</summary>
internal sealed class DnsHold
{
    private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Ends once the lookup was asked and its answer is settled.</summary>
    public Task Reached => _reached.Task.WaitAsync(TimeSpan.FromSeconds(30));

    public void Release() => _released.TrySetResult();

    public Task WaitAsync(CancellationToken cancellationToken)
    {
        _reached.TrySetResult();
        return _released.Task.WaitAsync(cancellationToken);
    }
}

/// <summary>Helpers for the custom domain tests (spec 0083).</summary>
internal static class DomainsTestSupport
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>A host whose DNS is <paramref name="dns"/>.</summary>
    public static Task<(OrvanoAppFactory Host, string Owner, TestSession Admin)> StartWithDomainsAsync(PostgresFixture postgres, FakeDomainDns dns,
        IReadOnlyDictionary<string, string>? more = null, Action<IServiceCollection>? configure = null) =>
        StartAsync(postgres, Cancel, more, services =>
        {
            services.AddSingleton<IDomainDns>(dns);
            configure?.Invoke(services);
        });

    /// <summary>A domains request (<c>/v1/domains...</c>) as a console session in a project.</summary>
    public static HttpRequestMessage Domains(HttpMethod method, string path, TestSession session, string project, object? json = null) =>
        InProject(method, "/v1/domains" + path, session, project, json);

    /// <summary>Adds a domain and answers its body.</summary>
    public static async Task<JsonElement> AddDomainAsync(this HttpClient client, TestSession session, string project, string domain, object? target = null) =>
        await JsonAsync(await client.SendAsync(Domains(HttpMethod.Post, "", session, project, target is null ? new { domain } : new { domain, target }), Cancel),
            HttpStatusCode.Created, Cancel);

    /// <summary>Verifies a domain and answers its body.</summary>
    public static async Task<JsonElement> VerifyDomainAsync(this HttpClient client, TestSession session, string project, string domain) =>
        await JsonAsync(await client.SendAsync(Domains(HttpMethod.Post, $"/{domain}/verify", session, project), Cancel), HttpStatusCode.OK, Cancel);

    /// <summary>Publishes the TXT record a domain's body names.</summary>
    public static void PublishFor(this FakeDomainDns dns, JsonElement domain) =>
        dns.Publish(domain.GetProperty("domain").GetString()!, domain.GetProperty("verification").GetProperty("record_value").GetString()!);

    /// <summary>A plain request to a custom domain, as Caddy's custom domain block forwards it (with the marker) unless <paramref name="marker"/> is false.</summary>
    public static HttpRequestMessage OnDomain(HttpMethod method, string domain, string path = "/", bool marker = true)
    {
        var request = new HttpRequestMessage(method, $"http://{domain}{path}");
        if (marker)
        {
            request.Headers.Add(DomainServer.MarkerHeader, "1");
        }

        // A custom domain request is never an API call, though its path may look like one.
        return ContractCheck.Skip(request);
    }

    /// <summary>A GET on a custom domain, answering its status and body text.</summary>
    public static async Task<(HttpStatusCode Status, string Body)> DomainTextAsync(this HttpClient client, string domain, string path = "/", bool marker = true)
    {
        using var response = await client.SendAsync(OnDomain(HttpMethod.Get, domain, path, marker), Cancel);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Cancel));
    }

    /// <summary>Asks the TLS ask endpoint about a name, from an in memory caller.</summary>
    public static async Task<HttpStatusCode> AskAsync(this HttpClient client, string domain)
    {
        using var response = await client.GetAsync(new Uri($"/sites/tls/ask?domain={Uri.EscapeDataString(domain)}", UriKind.Relative), Cancel);
        return response.StatusCode;
    }

    /// <summary>Moves a project's last checks an hour back, past the verify cooldown, and empties the verify rate window.</summary>
    public static async Task ExpireVerifyCooldownAsync(this OrvanoAppFactory host, string owner, string project)
    {
        await ExecuteAsync(owner, "UPDATE sites.domains SET checked_at = checked_at - interval '1 hour' WHERE project_id = $1 AND checked_at IS NOT NULL",
            Cancel, ProjectId.Parse(project, null).Value);
        host.Services.GetRequiredService<VerifyRate>().Clear();
    }

    /// <summary>Queues one <c>sites.domains.check</c> run and runs every due job twice (a check may queue a release).</summary>
    public static async Task RunDomainChecksAsync(this OrvanoAppFactory host)
    {
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var queue = scope.ServiceProvider.GetRequiredService<IJobQueue>();
            await using var connection = await scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(Cancel);
            await using var transaction = await connection.BeginTransactionAsync(Cancel);
            await queue.EnqueueAsync(connection, transaction, DomainJobs.Check, new NoPayload(), null, Cancel);
            await transaction.CommitAsync(Cancel);
        }

        await host.Jobs().RunJobsOnceAsync(Cancel);
    }

    /// <summary>Relays the outbox and runs one consumer once (run it once before the events it must see: a new bookmark starts at the end).</summary>
    public static async Task DeliverToConsumerAsync(this OrvanoAppFactory host, string consumer)
    {
        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync(consumer, Cancel);
    }

    /// <summary>Runs every due job once (a release a verify queued, a detach).</summary>
    public static Task RunDueJobsAsync(this OrvanoAppFactory host) => host.Jobs().RunJobsOnceAsync(Cancel);

    /// <summary>Runs SQL on a project's domain rows as the owner (to move check times).</summary>
    public static Task SetDomainAsync(string owner, string project, string domain, string set) =>
        ExecuteAsync(owner, $"UPDATE sites.domains SET {set} WHERE project_id = $1 AND domain = $2", Cancel, ProjectId.Parse(project, null).Value, domain);

    /// <summary>The domain events of a project as <c>type</c>, in order.</summary>
    public static Task<List<string>> DomainOutboxAsync(string owner, string project) =>
        ColumnAsync(owner, "SELECT type FROM core.outbox_events WHERE project_id = $1 AND type LIKE 'domain.%' ORDER BY seq", Cancel,
            ProjectId.Parse(project, null).Value);

    /// <summary>The domain audit rows of a project as <c>action</c>, ordered by time then action.</summary>
    public static Task<List<string>> DomainAuditAsync(string owner, string project) =>
        ColumnAsync(owner, "SELECT action FROM core.audit_events WHERE project_id = $1 AND action LIKE 'domain.%' ORDER BY occurred_at, action", Cancel,
            ProjectId.Parse(project, null).Value);
}
