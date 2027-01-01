using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Executor;

namespace Orvano.UnitTests;

/// <summary>How the executor's client says that the executor is away (spec 0053, AC-12).</summary>
public sealed class ExecutorClientTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_connect_timeout_is_an_executor_that_cannot_be_reached()
    {
        // What SocketsHttpHandler throws when its ConnectTimeout passes.
        var client = Client((_, _) => throw new TaskCanceledException("The operation was canceled.", new TimeoutException("A connection could not be established within the configured ConnectTimeout.")));
        await Assert.ThrowsAsync<ExecutorUnavailableException>(() => client.GetStatusAsync(Cancel));
    }

    [Fact]
    public async Task A_callers_own_cancel_stays_a_cancel()
    {
        using var stop = new CancellationTokenSource();
        await stop.CancelAsync();
        var client = Client(async (_, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return new HttpResponseMessage();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetStatusAsync(stop.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.DrainSiteLogsAsync(stop.Token));
    }

    [Fact]
    public async Task A_drain_of_the_site_logs_gives_up_on_an_executor_that_never_answers()
    {
        var client = Client(async (_, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return new HttpResponseMessage();
        });
        await Assert.ThrowsAsync<ExecutorUnavailableException>(() => client.DrainSiteLogsAsync(Cancel).WaitAsync(TimeSpan.FromSeconds(10), Cancel));
    }

    private static ExecutorClient Client(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer)
    {
        var options = new ExecutorOptions { BaseUrl = "http://executor.test:8080", Token = new string('t', 32) };
#pragma warning disable CA2000 // The client owns its handler for the test's life.
        var http = new HttpClient(new Answering(answer));
#pragma warning restore CA2000
        ExecutorClient.Configure(http, options);
        return new ExecutorClient(http, Options.Create(options)) { DrainTimeout = TimeSpan.FromMilliseconds(200) };
    }

    private sealed class Answering(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => answer(request, cancellationToken);
    }
}
