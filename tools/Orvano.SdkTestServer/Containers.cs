using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Testcontainers.PostgreSql;

namespace Orvano.SdkTestServer;

/// <summary>
/// Postgres 17 and Mailpit in Testcontainers, each on a free host port (spec 0020, "Test server, step by step", step 2).
/// The images are the ones the server tests and the smoke test pin.
/// </summary>
internal sealed class Containers : IAsyncDisposable
{
    public const string PostgresImage = "postgres:17";
    public const string MailpitImage = "axllent/mailpit:v1.34.1";

    private PostgreSqlContainer? _postgres;
    private IContainer? _mailpit;

    /// <summary>The superuser connection string of the Postgres container.</summary>
    public string ConnectionString => _postgres?.GetConnectionString() ?? throw new InvalidOperationException("Postgres has not started.");

    /// <summary>Mailpit's HTTP API, such as <c>http://127.0.0.1:55001</c>.</summary>
    public Uri MailpitUrl => _mailpit is null
        ? throw new InvalidOperationException("Mailpit has not started.")
        : new Uri($"http://127.0.0.1:{_mailpit.GetMappedPublicPort(8025)}");

    /// <summary>Mailpit's SMTP port on the host.</summary>
    public int MailpitSmtpPort => _mailpit?.GetMappedPublicPort(1025) ?? throw new InvalidOperationException("Mailpit has not started.");

    public async Task StartPostgresAsync(CancellationToken cancellationToken)
    {
        _postgres = new PostgreSqlBuilder(PostgresImage).Build();
        await _postgres.StartAsync(cancellationToken);
    }

    public async Task StartMailpitAsync(CancellationToken cancellationToken)
    {
        _mailpit = new ContainerBuilder(MailpitImage)
            .WithPortBinding(1025, true)
            .WithPortBinding(8025, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(8025).ForPath("/livez")))
            .Build();
        await _mailpit.StartAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (_mailpit is not null)
        {
            await _mailpit.DisposeAsync();
        }

        if (_postgres is not null)
        {
            await _postgres.DisposeAsync();
        }
    }
}
