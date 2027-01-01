namespace Orvano.Infrastructure.Executor;

/// <summary>The image check a change asks for before it makes an older build run again (spec 0092, AC-18).</summary>
public static class ExecutorImages
{
    /// <summary>The longest the change waits for the answer.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Whether the executor says it holds no image of this build or deployment. False when it cannot be asked: the change goes
    /// ahead as it would have. Never called inside a database transaction.
    /// </summary>
    public static async Task<bool> IsImageGoneAsync(this IExecutorClient executor, string projectId, string buildId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(executor);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(Limit);
        try
        {
            return await executor.FindImageAsync(projectId, buildId, limit.Token).ConfigureAwait(false) is null;
        }
        catch (Exception exception) when (exception is ExecutorUnavailableException or ExecutorProblemException
            || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return false;
        }
    }
}
