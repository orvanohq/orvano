using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Orvano.Executor.Egress;
using Orvano.Executor.Sandbox;

namespace Orvano.Executor.Tests.Unit;

/// <summary>
/// The egress proxy's name lookups (spec 0053, AC-7) end at their limit although the system's resolver goes on with one it
/// started: the lookup here never looks at its token.
/// </summary>
public sealed class EgressLookupTests
{
    private const int Places = 32;

    private static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(200);

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static EgressProxy Proxy(Func<string, CancellationToken, Task<IPAddress[]>> lookup) =>
        new(new AddressMap(), Settings.Options(), null!, NullLogger<EgressProxy>.Instance) { Lookup = lookup, ResolveLimit = Limit };

    [Fact]
    public async Task A_lookup_past_its_limit_answers_no_address()
    {
        using var proxy = Proxy((_, _) => new TaskCompletionSource<IPAddress[]>().Task);
        Assert.Empty(await proxy.ResolveAsync("slow.example.com", Cancel).WaitAsync(Patience, Cancel));
    }

    [Fact]
    public async Task A_lookup_given_up_on_keeps_its_place_until_it_really_ends()
    {
        var lookups = 0;
        var slow = new TaskCompletionSource<IPAddress[]>();
        using var proxy = Proxy((_, _) =>
        {
            Interlocked.Increment(ref lookups);
            return slow.Task;
        });

        await Task.WhenAll(Enumerable.Range(0, Places).Select(_ => proxy.ResolveAsync("slow.example.com", Cancel))).WaitAsync(Patience, Cancel);
        Assert.Empty(await proxy.ResolveAsync("one.more.example.com", Cancel).WaitAsync(Patience, Cancel));
        Assert.Equal(Places, lookups);

        slow.SetResult([IPAddress.Parse("192.0.2.10")]);
        Assert.Equal([IPAddress.Parse("192.0.2.10")], await proxy.ResolveAsync("one.more.example.com", Cancel).WaitAsync(Patience, Cancel));
        Assert.Equal(Places + 1, lookups);
    }
}
