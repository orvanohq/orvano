using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Tenancy;
using Orvano.Wire;
using static Orvano.IntegrationTests.EmailTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// How an email job ends when something beside SMTP goes wrong (spec 0017, AC-14; spec 0024, AC-7; spec 0054, AC-14 and
/// AC-16): a stop after the server took the message, the last try, and a fan out stopped on its last try.
/// </summary>
public sealed class EmailJobEndingTests(PostgresFixture postgres, MailpitFixture mailpit) : IClassFixture<PostgresFixture>, IClassFixture<MailpitFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public static TheoryData<string> Kinds => ["email.send_auth", "email.send_account", "email.send_message"];

    /// <summary>A host with SMTP at <paramref name="smtp"/> and one queued job of <paramref name="kind"/>.</summary>
    private async Task<(OrvanoAppFactory Host, string Owner)> QueuedAsync(string kind, object smtp)
    {
        var (host, owner, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        using var client = host.Client();

        // Joined before any SMTP settings, so no invite email is queued.
        var member = $"a{Guid.NewGuid():N}@ending.example.com";
        await host.JoinAsync(admin, "developer", Cancel, member);
        await client.SaveSmtpAsync(admin, smtp, Cancel);
        switch (kind)
        {
            case "email.send_auth":
                var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
                await host.QueueAuthEmailAsync(LinkEmail(project, AuthEmailKind.MagicLink, "ada@users.example.com", "https://app.example.com/l", DateTimeOffset.UtcNow.AddDays(1)), Cancel);
                break;
            case "email.send_account":
                Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsJsonAsync("/v1/account/password/recovery", new { email = member }, Cancel)).StatusCode);
                break;
            default:
                var store = await client.EmailProjectAsync(admin, null, Cancel);
                var (user, _) = await client.NewUserAsync(store, Cancel);
                await client.SendEmailAsync(store, new { user_ids = new[] { user }, subject = "Hi", text = "Hi" }, Cancel);
                await host.Jobs().RunJobsOnceAsync(Cancel);
                break;
        }

        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs WHERE state = 'queued' AND kind = $1", Cancel, kind));
        return (host, owner);
    }

    private static string TableOf(string kind) => kind == "email.send_account" ? "email.account_messages" : "email.messages";

    // covers: the row says sent once the server took the message, also when the job is canceled right after.
    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task A_message_the_server_took_is_recorded_and_not_sent_again_when_the_job_is_canceled(string kind)
    {
        using var smtp = new SilentQuitSmtpServer();
        var (host, owner) = await QueuedAsync(kind, new { host = "127.0.0.1", port = smtp.Port, security = "none", from_address = "auth@orvano.example.com" });
        await using var _h = host;

        // The run a clean stop cancels: the message is in, and the sender waits for the answer to QUIT.
        using var stop = new CancellationTokenSource();
        var run = RunAsync(host, owner, kind, stop.Token);
        await smtp.Quit.Task.WaitAsync(TimeSpan.FromSeconds(20), Cancel);
        await stop.CancelAsync();
        _ = await Record.ExceptionAsync(() => run);

        Assert.Equal("sent|1", await ScalarAsync<string>(owner, $"SELECT status || '|' || attempts FROM {TableOf(kind)}", Cancel));
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(1, smtp.Messages);
    }

    // covers: spec 0017, AC-14: the job's last try marks the row failed, whatever ended it.
    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task The_last_try_marks_the_row_failed_when_its_outcome_cannot_be_written(string kind)
    {
        var (host, owner) = await QueuedAsync(kind, PlainSettings(mailpit.Mailpit));
        await using var _h = host;
        await ExecuteAsync(owner, $"""
            CREATE FUNCTION public.refuse_sent() RETURNS trigger LANGUAGE plpgsql AS $f$
            BEGIN IF NEW.status = 'sent' THEN RAISE EXCEPTION 'planted fault'; END IF; RETURN NEW; END $f$;
            CREATE TRIGGER refuse_sent BEFORE UPDATE ON {TableOf(kind)} FOR EACH ROW EXECUTE FUNCTION public.refuse_sent();
            """, Cancel);

        // An earlier try leaves the row queued for the next one.
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal("queued", await ScalarAsync<string>(owner, $"SELECT status FROM {TableOf(kind)}", Cancel));

        await ExecuteAsync(owner, "UPDATE core.jobs SET attempts = 99, run_at = now() WHERE kind = $1", Cancel, kind);
        await host.Jobs().RunJobsOnceAsync(Cancel);

        Assert.Equal("failed|The email could not be finished on its last try.",
            await ScalarAsync<string>(owner, $"SELECT status || '|' || error FROM {TableOf(kind)}", Cancel));
        Assert.Equal("dead", await ScalarAsync<string>(owner, "SELECT state FROM core.jobs WHERE kind = $1", Cancel, kind));
    }

    // covers: spec 0054, AC-14: only a failure ends a send on its last try, never a clean stop.
    [Fact]
    public async Task A_clean_stop_on_the_last_try_of_a_fan_out_leaves_the_send_for_the_next_start()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var standing = new WaitingStanding();
        var settings = AuthTestSupport.Settings(new Dictionary<string, string>
        {
            ["Jobs:ShutdownGrace"] = "00:00:00",
            ["Secrets:MasterKey"] = OrvanoAppFactory.NewMasterKey(),
        });
        var first = await PipelineTestHost.Create(owner, withPipeline: true, settings: settings, consumers: false,
            configure: services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IActorStanding>(standing));
                services.Insert(0, ServiceDescriptor.Singleton<IHostedService, LastToStop>());
            }).StartAsync(Cancel);
        await using (first)
        {
            var admin = await first.ClaimAsAdminAsync(Cancel);
            using var client = first.Client();
            await client.SaveSmtpAsync(admin, PlainSettings(mailpit.Mailpit), Cancel);
            var store = await client.EmailProjectAsync(admin, null, Cancel);
            var (user, _) = await client.NewUserAsync(store, Cancel);

            // The next run of the fan out is its 20th.
            await ExecuteAsync(owner, """
                CREATE FUNCTION public.nineteen() RETURNS trigger LANGUAGE plpgsql AS $f$ BEGIN NEW.attempts := 19; RETURN NEW; END $f$;
                CREATE TRIGGER nineteen BEFORE INSERT ON core.jobs FOR EACH ROW WHEN (NEW.kind = 'email.expand_send') EXECUTE FUNCTION public.nineteen();
                """, Cancel);
            await client.SendEmailAsync(store, new { user_ids = new[] { user }, subject = "Hi", text = "Hi" }, Cancel);
            await standing.Asked.Task.WaitAsync(TimeSpan.FromSeconds(20), Cancel);
            Assert.Equal("running|20", await ScalarAsync<string>(owner, "SELECT state || '|' || attempts FROM core.jobs WHERE kind = 'email.expand_send'", Cancel));
        }

        Assert.Equal("queued|19", await ScalarAsync<string>(owner, "SELECT state || '|' || attempts FROM core.jobs WHERE kind = 'email.expand_send'", Cancel));
        Assert.True(await ScalarAsync<bool>(owner, "SELECT canceled_at IS NULL AND NOT expanded FROM email.sends", Cancel));

        await using var second = await PipelineTestHost.Create(owner, settings: settings, consumers: false).StartAsync(Cancel);
        await second.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM email.messages WHERE kind = 'send'", Cancel));
    }

    /// <summary>Runs the queued job of <paramref name="kind"/> once on a token of the test's own, as the runner would.</summary>
    private static async Task RunAsync(OrvanoAppFactory host, string owner, string kind, CancellationToken token)
    {
        ClaimedJob job;
        await using (var connection = new NpgsqlConnection(owner))
        {
            await connection.OpenAsync(Cancel);
            await using var command = new NpgsqlCommand("SELECT id, payload::text, organization_id, project_id, created_at FROM core.jobs WHERE kind = $1", connection);
            command.Parameters.Add(new NpgsqlParameter { Value = kind });
            await using var reader = await command.ExecuteReaderAsync(Cancel);
            Assert.True(await reader.ReadAsync(Cancel));
            job = new ClaimedJob(reader.GetGuid(0), kind, reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetGuid(2),
                reader.IsDBNull(3) ? null : reader.GetGuid(3), 1, Guid.NewGuid(), reader.GetFieldValue<DateTimeOffset>(4));
        }

        await using var scope = host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(Actor.System);
        var registration = Assert.Single(host.Services.GetServices<JobRegistration>(), r => r.Definition.Kind == kind);
        await registration.Invoke(scope.ServiceProvider, job, token);
    }

    /// <summary>A creator check that waits until its caller is canceled.</summary>
    private sealed class WaitingStanding : IActorStanding
    {
        public TaskCompletionSource Asked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<bool> StillMayAsync(Wire.Ids.ProjectId project, ActorType type, Guid id, string scope, string minimumRole, CancellationToken cancellationToken)
        {
            Asked.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return true;
        }
    }

    /// <summary>Registered first, so it stops last: it gives the canceled fan out time to write what it would.</summary>
    private sealed class LastToStop : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
    }

    /// <summary>An SMTP server on loopback that takes every message and never answers <c>QUIT</c> the first time.</summary>
    private sealed class SilentQuitSmtpServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly ConcurrentQueue<string> _messages = new();

        public SilentQuitSmtpServer()
        {
            _listener.Start();
            _ = AcceptAsync();
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public int Messages => _messages.Count;

        public TaskCompletionSource Quit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    _ = ServeAsync(await _listener.AcceptTcpClientAsync(_stop.Token));
                }
            }
            catch (OperationCanceledException)
            {
                // The test is over.
            }
        }

        private async Task ServeAsync(TcpClient socket)
        {
            using var _ = socket;
            await using var stream = socket.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII);
            await using var writer = new StreamWriter(stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
            await writer.WriteLineAsync("220 silent.example ESMTP");
            while (await reader.ReadLineAsync(_stop.Token) is { } line)
            {
                if (line == "DATA")
                {
                    await writer.WriteLineAsync("354 go on");
                    while (await reader.ReadLineAsync(_stop.Token) is { } body && body != ".")
                    {
                    }

                    _messages.Enqueue(line);
                }
                else if (line == "QUIT" && Quit.TrySetResult())
                {
                    continue;
                }
                else if (line == "QUIT")
                {
                    await writer.WriteLineAsync("221 bye");
                    return;
                }

                await writer.WriteLineAsync("250 ok");
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
            _stop.Dispose();
        }
    }
}
