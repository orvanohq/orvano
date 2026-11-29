using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Orvano.Infrastructure.Database;

/// <summary>
/// Completes once the database startup steps have finished (spec 0005, "Ready signal"). Hosted services that need the
/// database await <see cref="WaitAsync"/>; the provisioner and the tenant transaction call <see cref="ThrowIfNotReady"/>.
/// </summary>
public sealed class DatabaseReadiness
{
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Whether the startup steps have finished.</summary>
    public bool IsReady => _ready.Task.IsCompletedSuccessfully;

    /// <summary>Waits until the startup steps have finished.</summary>
    public Task WaitAsync(CancellationToken cancellationToken) => _ready.Task.WaitAsync(cancellationToken);

    /// <summary>Throws <see cref="DatabaseNotReadyException"/> at once when the startup steps have not finished.</summary>
    public void ThrowIfNotReady()
    {
        if (!IsReady)
        {
            throw new DatabaseNotReadyException();
        }
    }

    internal void MarkReady() => _ready.TrySetResult();
}

/// <summary>The database startup steps have not finished yet. A later feature turns this into a <c>503</c>.</summary>
public sealed class DatabaseNotReadyException : Exception
{
    /// <summary>Creates the exception with its standard message.</summary>
    public DatabaseNotReadyException()
        : base("The database is not ready: Orvano's startup steps have not finished.")
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    public DatabaseNotReadyException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and a cause.</summary>
    public DatabaseNotReadyException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>The <c>database-bootstrap</c> readiness check: unhealthy until the startup steps have finished.</summary>
public sealed class DatabaseBootstrapCheck(DatabaseReadiness readiness) : IHealthCheck
{
    /// <summary>The name the host registers this check under.</summary>
    public const string Name = "database-bootstrap";

    /// <inheritdoc />
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(readiness.IsReady ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy());
}
