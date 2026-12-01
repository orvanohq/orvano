using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Infrastructure.Database;

namespace Orvano.Modules.Auth.Setup;

/// <summary>
/// Announces the setup token once the database is ready (spec 0010, "Setup announcer"): checks for the
/// <c>auth.instance</c> row and sets the holder to <see cref="SetupTokenState.Claimed"/>, or to
/// <see cref="SetupTokenState.Token"/> and logs the one <c>Warning</c> line. A failing check logs at <c>Error</c> and is
/// tried again every 5 seconds; it never throws out and never stops the host.
/// </summary>
internal sealed partial class SetupAnnouncer(
    DatabaseReadiness readiness,
    NpgsqlDataSource database,
    SetupTokenHolder holder,
    IOptions<AuthOptions> options,
    TimeProvider time,
    ILogger<SetupAnnouncer> logger) : BackgroundService
{
    public static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await readiness.WaitAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await CheckOnceAsync(stoppingToken).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (exception is NpgsqlException or System.Net.Sockets.SocketException or TimeoutException or InvalidOperationException)
            {
                LogCheckFailed(logger, RetryDelay.TotalSeconds, exception);
            }

            try
            {
                await Task.Delay(RetryDelay, time, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    internal async Task CheckOnceAsync(CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand("SELECT EXISTS (SELECT 1 FROM auth.instance)");
        var claimed = (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        if (claimed)
        {
            holder.SetClaimed();
            return;
        }

        if (options.Value.PinnedSetupToken is { } pinned)
        {
            holder.SetToken(pinned);
            LogPinned(logger);
            return;
        }

        var token = SetupTokenFormat.Generate();
        holder.SetToken(SetupTokenFormat.Normalize(token));
        LogToken(logger, token);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "This instance is not set up yet. The setup token is {SetupToken}. Open /console/setup/ on this server and enter it to create the admin account. A new token is made at each start until then.")]
    private static partial void LogToken(ILogger logger, string setupToken);

    [LoggerMessage(Level = LogLevel.Warning, Message = "This instance is not set up yet. The setup token comes from the setting Auth:SetupToken (ORVANO_SETUP_TOKEN). Open /console/setup/ on this server and enter it to create the admin account.")]
    private static partial void LogPinned(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not check whether this instance is set up; trying again in {Seconds} seconds")]
    private static partial void LogCheckFailed(ILogger logger, double seconds, Exception exception);
}
