using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Modules.Functions.Calls;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.CallTestSupport;
using static Orvano.IntegrationTests.FunctionsTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>
/// The call bodies one process holds (spec 0062, AC-2 and AC-9): a call counts for the bytes it has sent, for a bounded
/// time, in its project's share, and gives all of it back however it ends.
/// </summary>
public sealed class FunctionCallBodyTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const int MiB = 1024 * 1024;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly Dictionary<string, string> Small = new()
    {
        ["Functions:Calls:MaxInFlightBytes"] = (16 * MiB).ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    private static readonly Dictionary<string, string> Short = new() { ["Functions:Calls:BodyTimeout"] = "00:00:05" };

    [Fact]
    public async Task A_call_holds_the_budget_only_for_the_bytes_it_has_sent() // covers: AC-2
    {
        var executor = new FakeExecutor { InvokeBehavior = Echo() };
        var (host, _, admin) = await StartWithFunctionsAsync(postgres, executor, Small);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Budget", Cancel);
        await client.DeployedAsync(host, admin, project, ["any"]);
        var budget = host.Services.GetRequiredService<CallBudget>();

        using var leave = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        var slow = new List<Task>();
        foreach (var declared in new[] { 6, 6, 4 })
        {
            var body = new StalledContent(new byte[1000], declared * MiB);
            slow.Add(client.SendAsync(WithBody(project, body), leave.Token));
            await body.Started;
        }

        await HeldAsync(budget, held => held >= 3000);
        using var normal = await client.SendAsync(Call(HttpMethod.Post, project, "hello", body: new string('n', 200_000)), Cancel);
        Assert.Equal(HttpStatusCode.OK, normal.StatusCode);
        await HeldAsync(budget, held => held == 3000);

        // A caller that goes away gives its bytes back.
        await leave.CancelAsync();
        foreach (var call in slow)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        }

        await HeldAsync(budget, held => held == 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_body_that_does_not_arrive_in_time_answers_408_and_gives_its_bytes_back(bool direct) // covers: AC-2, AC-9
    {
        var executor = new FakeExecutor { InvokeBehavior = Echo() };
        var (host, _, admin) = await StartWithFunctionsAsync(postgres, executor, Short);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Slow", Cancel);
        await client.DeployedAsync(host, admin, project, ["any"]);
        var budget = host.Services.GetRequiredService<CallBudget>();

        var body = new StalledContent(Encoding.UTF8.GetBytes("{\"body\":\"aaaa"), 5000);
        var call = client.SendAsync(direct ? Invoke(project, "hello", body) : WithBody(project, body), Cancel);
        await HeldAsync(budget, held => held > 0);
        await ProblemAsync(await call.WaitAsync(TimeSpan.FromSeconds(30), Cancel), HttpStatusCode.RequestTimeout, "request.timeout");
        Assert.Equal(0, budget.Held);
        Assert.Empty(executor.Invocations);
    }

    [Fact]
    public async Task A_direct_call_reads_no_body_for_a_function_the_caller_may_not_call() // covers: AC-3, AC-9
    {
        var (host, _, admin) = await StartWithFunctionsAsync(postgres, new FakeExecutor { InvokeBehavior = Echo() });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Closed", Cancel);
        await client.DeployedAsync(host, admin, project, []);

        foreach (var name in new[] { "hello", "nope" })
        {
            var body = new StalledContent(Encoding.UTF8.GetBytes("{\"body\":\"aaaa"), 5 * MiB);
            using var answer = await client.SendAsync(Invoke(project, name, body), Cancel).WaitAsync(TimeSpan.FromSeconds(20), Cancel);
            await ProblemAsync(answer, HttpStatusCode.NotFound, "function.not_found");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task One_projects_bodies_never_take_the_room_of_another(bool direct) // covers: AC-2, AC-9
    {
        var executor = new FakeExecutor { InvokeBehavior = Echo() };
        var (host, _, admin) = await StartWithFunctionsAsync(postgres, executor, Small);
        await using var _h = host;
        using var client = host.Client();
        var full = await client.CreateProjectIdAsync(admin, "Full", Cancel);
        await client.DeployedAsync(host, admin, full, ["any"]);
        var other = await client.CreateProjectIdAsync(admin, "Other", Cancel);
        await client.DeployedAsync(host, admin, other, ["any"]);
        var budget = host.Services.GetRequiredService<CallBudget>();

        HttpRequestMessage Request(string project, HttpContent content) => direct ? Invoke(project, "hello", content) : WithBody(project, content);

        using var leave = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        var held = client.SendAsync(Request(full, new StalledContent(Json(5 * MiB), (5 * MiB) + 1000)), leave.Token);
        await HeldAsync(budget, h => h >= 5 * MiB);

        using (var refused = await client.SendAsync(Request(full, Whole(Json(5 * MiB))), Cancel))
        {
            await ProblemAsync(refused, HttpStatusCode.ServiceUnavailable, "function_call.busy");
            Assert.Equal("1", refused.Headers.GetValues("Retry-After").Single());
        }

        using (var small = await client.SendAsync(Request(full, Whole(Json(1000))), Cancel))
        {
            Assert.Equal(HttpStatusCode.OK, small.StatusCode);
        }

        using (var passed = await client.SendAsync(Request(other, Whole(Json(5 * MiB))), Cancel))
        {
            Assert.Equal(HttpStatusCode.OK, passed.StatusCode);
        }

        await leave.CancelAsync();

        // The caller is gone: what its own task ends with depends on who notices first, what the budget holds does not.
        await Record.ExceptionAsync(() => held);
        await HeldAsync(budget, h => h == 0);
    }

    // A JSON body of exactly this many bytes that function.invoke takes and /fn passes on as it is.
    private static byte[] Json(int bytes) => Encoding.UTF8.GetBytes("{\"body\":\"" + new string('a', bytes - 11) + "\"}");

    private static ByteArrayContent Whole(byte[] bytes)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new("application/json");
        return content;
    }

    private static HttpRequestMessage WithBody(string project, HttpContent content)
    {
        var request = Call(HttpMethod.Post, project, "hello");
        request.Content = content;
        return request;
    }

    private static HttpRequestMessage Invoke(string project, string name, HttpContent content)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/functions/{name}/invoke") { Content = content };
        request.Headers.TryAddWithoutValidation("Orvano-Project", project);
        return request;
    }

    private static async Task HeldAsync(CallBudget budget, Func<long, bool> until)
    {
        for (var i = 0; i < 400; i++)
        {
            if (until(budget.Held))
            {
                return;
            }

            await Task.Delay(25, Cancel);
        }

        Assert.Fail($"The budget holds {budget.Held} bytes.");
    }

    /// <summary>A body that declares a length, sends its first bytes and then nothing until its request ends.</summary>
    private sealed class StalledContent : HttpContent
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly byte[] _first;

        public StalledContent(byte[] first, long declared)
        {
            _first = first;
            Headers.ContentLength = declared;
            Headers.ContentType = new("application/json");
        }

        public Task Started => _started.Task;

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => SerializeToStreamAsync(stream, context, Cancel);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            await stream.WriteAsync(_first, cancellationToken);
            await stream.FlushAsync(cancellationToken);
            _started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
