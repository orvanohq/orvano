using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Infrastructure.Jobs;

/// <summary>How a job kind is retried and limited (spec 0008, "The job queue").</summary>
public sealed record JobOptions
{
    /// <summary>Tries before the job is dead. 1 to 100.</summary>
    public int MaxAttempts { get; init; } = 8;

    /// <summary>The wait after the first failed try. Above zero.</summary>
    public TimeSpan FirstRetryDelay { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Each wait is this many times the one before. 1 to 10.</summary>
    public double BackoffFactor { get; init; } = 4;

    /// <summary>The longest wait between tries. Above zero.</summary>
    public TimeSpan MaxRetryDelay { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>How long one try may run before it is cancelled and counted as failed. Above zero.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>The most jobs of this kind one process runs at once, or <see langword="null"/> for no cap of its own.</summary>
    public int? MaxConcurrency { get; init; }

    /// <summary>
    /// The wait after the <paramref name="attempts"/>th failed try, before jitter:
    /// <c>min(MaxRetryDelay, FirstRetryDelay × BackoffFactor^(attempts - 1))</c>.
    /// </summary>
    public TimeSpan RetryDelay(int attempts)
    {
        var seconds = FirstRetryDelay.TotalSeconds * Math.Pow(BackoffFactor, Math.Max(0, attempts - 1));
        return seconds >= MaxRetryDelay.TotalSeconds ? MaxRetryDelay : TimeSpan.FromSeconds(seconds);
    }

    internal string? Problem()
    {
        if (MaxAttempts is < 1 or > 100)
        {
            return "MaxAttempts must be between 1 and 100";
        }

        if (FirstRetryDelay <= TimeSpan.Zero || MaxRetryDelay <= TimeSpan.Zero || Timeout <= TimeSpan.Zero)
        {
            return "FirstRetryDelay, MaxRetryDelay and Timeout must be above zero";
        }

        if (BackoffFactor is < 1 or > 10 || double.IsNaN(BackoffFactor))
        {
            return "BackoffFactor must be between 1 and 10";
        }

        return MaxConcurrency is < 1 ? "MaxConcurrency must be 1 or more" : null;
    }
}

/// <summary>A job kind: its name, payload type and options. Register it with <c>AddJob</c>.</summary>
public abstract class JobDefinition
{
    private protected JobDefinition(string kind, JobOptions? options)
    {
        Kind = kind;
        Options = options ?? new JobOptions();
    }

    /// <summary>The kind, with the grammar of an event type, such as <c>events.trim</c>.</summary>
    public string Kind { get; }

    /// <summary>The kind's retry and limit options.</summary>
    public JobOptions Options { get; }

    /// <summary>The payload's type.</summary>
    public abstract Type PayloadType { get; }

    /// <inheritdoc />
    public override string ToString() => Kind;

    internal static bool IsValidKind(string? kind) => EventDefinition.IsValidType(kind);
}

/// <summary>A job kind whose payload is <typeparamref name="T"/>.</summary>
/// <typeparam name="T">The payload. Never a secret.</typeparam>
public sealed class JobDefinition<T> : JobDefinition
{
    /// <summary>Declares a job kind. Startup checks the kind and the options.</summary>
    public JobDefinition(string kind, JsonTypeInfo<T> typeInfo, JobOptions? options = null)
        : base(kind, options)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        TypeInfo = typeInfo;
    }

    /// <summary>The payload's source generated JSON metadata.</summary>
    public JsonTypeInfo<T> TypeInfo { get; }

    /// <inheritdoc />
    public override Type PayloadType => typeof(T);
}

/// <summary>Runs the jobs of one kind. Resolved from the job's own DI scope, whose actor is <c>system</c>.</summary>
/// <typeparam name="T">The payload.</typeparam>
public interface IJobHandler<T>
{
    /// <summary>Runs one try. Throw to fail it; honour <paramref name="cancellationToken"/>, which ends at the timeout, a lost lease or shutdown.</summary>
    Task HandleAsync(JobContext<T> job, CancellationToken cancellationToken);
}

/// <summary>What a handler gets for one try.</summary>
/// <param name="Id">The job.</param>
/// <param name="Payload">The payload.</param>
/// <param name="Attempt">The try number, 1 for the first.</param>
/// <param name="OrganizationId">The job's organization, when any.</param>
/// <param name="ProjectId">The job's project, when any.</param>
/// <param name="CreatedAt">When the job was added.</param>
public sealed record JobContext<T>(JobId Id, T Payload, int Attempt, OrganizationId? OrganizationId, ProjectId? ProjectId, DateTimeOffset CreatedAt);

/// <summary>Thrown by a handler: the job is dead at once, with no more tries.</summary>
public sealed class PermanentJobException : Exception
{
    /// <summary>Creates the exception.</summary>
    public PermanentJobException()
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    public PermanentJobException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and a cause.</summary>
    public PermanentJobException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>Thrown by a handler: try again after <see cref="Delay"/>. On the last try the job is dead all the same.</summary>
public sealed class JobRetryException : Exception
{
    /// <summary>Asks for a retry after a given wait.</summary>
    public JobRetryException(TimeSpan delay)
        : base($"The job asked to be tried again in {delay}.")
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(delay, TimeSpan.Zero);
        Delay = delay;
    }

    /// <summary>Creates the exception with a zero delay.</summary>
    public JobRetryException()
        : this(TimeSpan.Zero)
    {
    }

    /// <summary>Creates the exception with a message and a zero delay.</summary>
    public JobRetryException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message, a cause and a zero delay.</summary>
    public JobRetryException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>The wait before the next try.</summary>
    public TimeSpan Delay { get; }
}

/// <summary>The job's payload could not be read, so the job is dead at once.</summary>
internal sealed class JobPayloadException(string kind, Exception? inner)
    : Exception($"The payload of a {kind} job could not be read.", inner);

/// <summary>One claimed job, as the runner holds it.</summary>
internal sealed record ClaimedJob(Guid Id, string Kind, string Payload, Guid? OrganizationId, Guid? ProjectId, int Attempts, Guid LockToken, DateTimeOffset CreatedAt);

/// <summary>A registered kind: its definition and how to run one try of it.</summary>
internal sealed record JobRegistration(JobDefinition Definition, Func<IServiceProvider, ClaimedJob, CancellationToken, Task> Invoke)
{
    public static JobRegistration For<T, THandler>(JobDefinition<T> definition)
        where THandler : class, IJobHandler<T> =>
        new(definition, async (services, job, cancellationToken) =>
        {
            T? payload;
            try
            {
                payload = JsonSerializer.Deserialize(job.Payload, definition.TypeInfo);
            }
            catch (JsonException exception)
            {
                throw new JobPayloadException(definition.Kind, exception);
            }

            if (payload is null)
            {
                throw new JobPayloadException(definition.Kind, null);
            }

            var context = new JobContext<T>(
                JobId.From(job.Id),
                payload,
                job.Attempts,
                job.OrganizationId is { } organization ? OrganizationId.From(organization) : null,
                job.ProjectId is { } project ? ProjectId.From(project) : null,
                job.CreatedAt);
            await services.GetRequiredService<THandler>().HandleAsync(context, cancellationToken).ConfigureAwait(false);
        });
}

/// <summary>Every registered job kind (singleton). Built at startup: a bad or repeated kind, or a bad option, stops it.</summary>
internal sealed class JobRegistry
{
    private readonly Dictionary<string, JobRegistration> _byKind = new(StringComparer.Ordinal);

    public JobRegistry(IEnumerable<JobRegistration> registrations)
    {
        foreach (var registration in registrations)
        {
            var definition = registration.Definition;
            if (!JobDefinition.IsValidKind(definition.Kind))
            {
                throw new InvalidOperationException($"The job kind '{definition.Kind}' breaks the grammar: 2 or 3 lowercase snake_case parts joined by dots, such as events.trim.");
            }

            if (definition.Options.Problem() is { } problem)
            {
                throw new InvalidOperationException($"The options of the job kind '{definition.Kind}' are out of range: {problem}.");
            }

            if (!_byKind.TryAdd(definition.Kind, registration))
            {
                throw new InvalidOperationException($"The job kind '{definition.Kind}' is registered twice.");
            }
        }

        Kinds = [.. _byKind.Keys.Order(StringComparer.Ordinal)];
    }

    /// <summary>Every registered kind, sorted.</summary>
    public IReadOnlyList<string> Kinds { get; }

    public bool TryGet(string kind, out JobRegistration registration) => _byKind.TryGetValue(kind, out registration!);

    public bool IsRegistered(JobDefinition definition) =>
        definition is not null && _byKind.TryGetValue(definition.Kind, out var found) && ReferenceEquals(found.Definition, definition);
}

/// <summary>The random factor between 0.8 and 1.2 that moves each retry wait. Tests replace it with a fixed one.</summary>
internal class JobJitter
{
    public virtual double Next() => 0.8 + (Random.Shared.NextDouble() * 0.4);
}
