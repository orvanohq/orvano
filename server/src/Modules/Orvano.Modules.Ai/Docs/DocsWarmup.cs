using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Orvano.Modules.Ai.Docs;

/// <summary>
/// Builds the docs pack at startup (spec 0069, AC-8), so the first docs read is fast, and logs one warning per page the
/// converter could not handle. Never fails startup: the docs pack test is the gate.
/// </summary>
internal sealed partial class DocsWarmup(DocsPack pack, ILogger<DocsWarmup> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.Run(() =>
    {
        try
        {
            foreach (var page in pack.Pages)
            {
                foreach (var problem in page.Content.Problems)
                {
                    LogProblem(logger, page.Content.Slug, problem);
                }
            }

            LogBuilt(logger, pack.Pages.Count);
        }
#pragma warning disable CA1031 // A docs failure must never stop the server; the docs operations fail on their own.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            LogFailed(logger, exception);
        }
    }, stoppingToken);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The docs page {Slug} did not convert cleanly: {Problem}")]
    private static partial void LogProblem(ILogger logger, string slug, string problem);

    [LoggerMessage(Level = LogLevel.Debug, Message = "The docs pack holds {Count} pages")]
    private static partial void LogBuilt(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "The docs pack could not be built")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
