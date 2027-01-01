using System.Net;
using System.Net.Sockets;
using System.Text;
using Npgsql;

namespace Orvano.IntegrationTests;

/// <summary>
/// A TCP relay between a host and Postgres that cuts one connection while it commits, so the host cannot know whether the
/// commit went through: after Postgres answered it (<see cref="Arm"/> with <c>commits: true</c>) or before Postgres got
/// it. Everything else passes through unchanged.
/// </summary>
internal sealed class CommitBreaker : IAsyncDisposable
{
    // The simple query Npgsql sends on its own for a commit.
    private static readonly byte[] Commit = "COMMIT\0"u8.ToArray();

    // Every address, since pg_dump reaches the relay from its own container.
    private readonly TcpListener _listener = new(IPAddress.Any, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly string _host;
    private readonly int _port;
    private readonly Task _accepting;
    private CancellationTokenSource _down = new();
    private Armed? _armed;
    private int _broken;

    public CommitBreaker(string connectionString)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        (_host, _port) = (builder.Host!, builder.Port);
        _listener.Start();
        builder.Host = "127.0.0.1";
        builder.Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        ConnectionString = builder.ConnectionString;
        _accepting = AcceptAsync();
    }

    /// <summary>The same database through this relay.</summary>
    public string ConnectionString { get; }

    /// <summary>How many commits were cut.</summary>
    public int Broken => Volatile.Read(ref _broken);

    /// <summary>Takes connections again after a cut that left the database down.</summary>
    public void Restore() => Interlocked.Exchange(ref _down, new CancellationTokenSource()).Dispose();

    /// <summary>
    /// Cuts the next commit of a transaction that sent <paramref name="statement"/> (a piece of its SQL): with
    /// <paramref name="commits"/> once Postgres committed, else before Postgres sees the commit, which rolls it back.
    /// With <paramref name="staysDown"/> every connection is cut too, and no new one works until <see cref="Restore"/>.
    /// </summary>
    public void Arm(string statement, bool commits, bool staysDown = false) =>
        Volatile.Write(ref _armed, new Armed(Encoding.UTF8.GetBytes(statement), commits, staysDown));

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await _accepting;
        _listener.Dispose();
        _down.Dispose();
        _stop.Dispose();
    }

    private async Task AcceptAsync()
    {
        var relays = new List<Task>();
        try
        {
            while (true)
            {
                relays.Add(RelayAsync(await _listener.AcceptTcpClientAsync(_stop.Token)));
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            await Task.WhenAll(relays);
        }
    }

    private async Task RelayAsync(TcpClient client)
    {
        using var server = new TcpClient();
        using (client)
        using (var ended = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, _down.Token))
        {
            try
            {
                client.NoDelay = server.NoDelay = true;
                await server.ConnectAsync(_host, _port, ended.Token);
                var (near, far) = (client.GetStream(), server.GetStream());
                var cut = new Cut();
                await Task.WhenAny(SendAsync(near, far, cut, ended.Token), AnswerAsync(far, near, cut, ended.Token));
            }
            catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException)
            {
                // Either side went away.
            }

            await ended.CancelAsync();
        }
    }

    private async Task SendAsync(NetworkStream from, NetworkStream to, Cut cut, CancellationToken cancellationToken)
    {
        var buffer = new byte[81_920];
        var matched = false;
        int read;
        while ((read = await from.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (Volatile.Read(ref _armed) is { } armed)
            {
                matched |= buffer.AsSpan(0, read).IndexOf(armed.Statement) >= 0;
                if (matched && buffer.AsSpan(0, read).IndexOf(Commit) >= 0 && Interlocked.CompareExchange(ref _armed, null, armed) == armed)
                {
                    Interlocked.Increment(ref _broken);
                    cut.StaysDown = armed.StaysDown;
                    if (!armed.Commits)
                    {
                        await BreakAsync(cut);
                        return;
                    }

                    cut.OnAnswer = true;
                }
            }

            await to.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
    }

    private async Task AnswerAsync(NetworkStream from, NetworkStream to, Cut cut, CancellationToken cancellationToken)
    {
        var buffer = new byte[81_920];
        int read;
        while ((read = await from.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (cut.OnAnswer)
            {
                // Postgres committed; its answer never arrives.
                await BreakAsync(cut);
                return;
            }

            await to.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
    }

    private Task BreakAsync(Cut cut) => cut.StaysDown ? _down.CancelAsync() : Task.CompletedTask;

    private sealed record Armed(byte[] Statement, bool Commits, bool StaysDown);

    private sealed class Cut
    {
        private volatile bool _onAnswer;

        public bool StaysDown { get; set; }

        public bool OnAnswer
        {
            get => _onAnswer;
            set => _onAnswer = value;
        }
    }
}
