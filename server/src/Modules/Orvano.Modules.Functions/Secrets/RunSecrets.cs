using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Orvano.Contracts;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Functions.Persistence;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Functions.Secrets;

/// <summary>
/// A project's sealed secrets kept for at most <see cref="Lifetime"/> on this process (spec 0082, AC-11): never an opened
/// value. <c>secret.set</c> and <c>secret.delete</c> drop the project's entry at once.
/// </summary>
internal sealed class SealedSecretCache(TimeProvider time)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(5);

    private readonly ConcurrentDictionary<ProjectId, (List<(string Name, byte[] Sealed)> Values, DateTimeOffset Until)> _entries = new();

    public List<(string Name, byte[] Sealed)>? Find(ProjectId projectId) =>
        _entries.TryGetValue(projectId, out var entry) && entry.Until > time.GetUtcNow() ? entry.Values : null;

    public void Keep(ProjectId projectId, List<(string Name, byte[] Sealed)> values)
    {
        if (_entries.Count > 10_000)
        {
            _entries.Clear();
        }

        _entries[projectId] = (values, time.GetUtcNow() + Lifetime);
    }

    public void Drop(ProjectId projectId) => _entries.TryRemove(projectId, out _);
}

/// <summary>Opens sealed secrets of a project, every one or none (spec 0060, AC-10); shared by the invoker and <see cref="RunSecrets"/>.</summary>
internal static class SecretOpener
{
    public static async Task<(IReadOnlyDictionary<string, string>? Values, SecretFailure? Failure)> OpenAsync(ISecretProtector protector, ProjectId projectId,
        IReadOnlyList<(string Name, byte[] Sealed)> sealedSecrets, CancellationToken cancellationToken)
    {
        var secrets = new Dictionary<string, string>(sealedSecrets.Count, StringComparer.Ordinal);
        var scope = SecretScope.ForProject(projectId);
        foreach (var (name, sealedValue) in sealedSecrets)
        {
            try
            {
                var value = await protector.UnprotectAsync(scope, SecretStore.Purpose, sealedValue, name, cancellationToken).ConfigureAwait(false);
                secrets[name] = value.Reveal();
            }
            catch (SecretProtectionException exception)
            {
                return (null, exception.Reason);
            }
        }

        return (secrets, null);
    }

    public static async Task<List<(string Name, byte[] Sealed)>> ReadAsync(FunctionsDbContext db, ProjectId projectId, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = FunctionsSql.Raw(db, transaction);
        await FunctionsSql.UseProjectAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false);
        var sealedSecrets = await SecretStore.ReadAllAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return sealedSecrets;
    }
}

/// <summary><see cref="IRunSecrets"/> for site instances (spec 0082, AC-11): the sealed values cached briefly, opened per request.</summary>
internal sealed partial class RunSecrets(FunctionsDbContext db, ISecretProtector protector, SealedSecretCache cache, ILogger<RunSecrets> logger) : IRunSecrets
{
    public async Task<IReadOnlyDictionary<string, string>?> OpenAsync(ProjectId projectId, CancellationToken cancellationToken)
    {
        var sealedSecrets = cache.Find(projectId);
        if (sealedSecrets is null)
        {
            sealedSecrets = await SecretOpener.ReadAsync(db, projectId, cancellationToken).ConfigureAwait(false);
            cache.Keep(projectId, sealedSecrets);
        }

        var (values, failure) = await SecretOpener.OpenAsync(protector, projectId, sealedSecrets, cancellationToken).ConfigureAwait(false);
        if (failure is { } reason)
        {
            LogUnavailable(logger, projectId, reason.ToString());
        }

        return values;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The secrets of project {ProjectId} did not open for a site instance ({SecretFailure})")]
    private static partial void LogUnavailable(ILogger logger, ProjectId projectId, string secretFailure);
}
