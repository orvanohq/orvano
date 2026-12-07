using System.Collections.Frozen;
using Microsoft.Extensions.Logging;
using Npgsql;
using Orvano.Modules.Projects.Platforms;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Projects.Cors;

/// <summary>
/// This process's copy of every registered web origin (spec 0012, "WebOriginSnapshot"), read through
/// <c>projects.list_web_origins()</c>, the one read across projects, named only in this folder. The copy is immutable
/// and swapped whole, so <see cref="IsKnown"/> and <see cref="IsAllowed"/> are synchronous. Before the first load it
/// allows no origin. Spec 0025 adds each project's app schemes (its <c>ios</c> and <c>android</c> identifiers, through
/// <c>projects.list_app_schemes()</c>), loaded in the same refresh and never consulted by the CORS checks.
/// </summary>
internal sealed partial class WebOriginSnapshot(NpgsqlDataSource database, ILogger<WebOriginSnapshot> logger) : IDisposable
{
    private const string Sql = "SELECT project_id, identifier FROM projects.list_web_origins()";

    private const string AppSchemesSql = "SELECT project_id, identifier FROM projects.list_app_schemes()";

    private readonly SemaphoreSlim _loading = new(1, 1);
    private Copy _copy = Copy.Empty;
    private long _requested;
    private long _completed;

    /// <summary>Whether <paramref name="origin"/> matches a web platform of any project (a preflight carries no project).</summary>
    public bool IsKnown(string? origin) =>
        WebOrigin.TryParse(origin, out var parsed, out _) && Volatile.Read(ref _copy).All.Any(p => p.Matches(parsed));

    /// <summary>Whether <paramref name="origin"/> matches a web platform of <paramref name="projectId"/>.</summary>
    public bool IsAllowed(ProjectId projectId, string? origin) =>
        WebOrigin.TryParse(origin, out var parsed, out _)
        && Volatile.Read(ref _copy).ByProject.TryGetValue(projectId.Value, out var origins)
        && origins.Any(p => p.Matches(parsed));

    /// <summary>
    /// Whether <paramref name="scheme"/> (compared lowercase) is the identifier of an <c>ios</c> or <c>android</c>
    /// platform of <paramref name="projectId"/> (spec 0025). An identifier that is not a URI scheme never matches.
    /// </summary>
    public bool IsAppScheme(ProjectId projectId, string? scheme) =>
        !string.IsNullOrEmpty(scheme)
        && Volatile.Read(ref _copy).SchemesByProject.TryGetValue(projectId.Value, out var schemes)
        && schemes.Contains(scheme.ToLowerInvariant());

    /// <summary>
    /// Loads the origins again and swaps the copy. One load runs at a time; a call that arrives during a load waits for
    /// a load that starts after it, so every caller's own change is covered, and an older read never replaces a newer
    /// copy. Throws when the read fails; the copy then stays as it was.
    /// </summary>
    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        var ticket = Interlocked.Increment(ref _requested);
        await _loading.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // A load that started after this call already covers it.
            if (Volatile.Read(ref _completed) >= ticket)
            {
                return;
            }

            var start = Volatile.Read(ref _requested);
            var copy = await LoadAsync(cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _copy, copy);
            Volatile.Write(ref _completed, start);
        }
        finally
        {
            _loading.Release();
        }
    }

    /// <summary>
    /// <see cref="RefreshAsync"/> after a committed change: a failure is logged as a warning and never fails the change.
    /// </summary>
    public async Task RefreshAfterChangeAsync(CancellationToken cancellationToken)
    {
        try
        {
            await RefreshAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogRefreshFailed(logger, exception);
        }
    }

    private async Task<Copy> LoadAsync(CancellationToken cancellationToken)
    {
        var byProject = new Dictionary<Guid, List<WebOrigin>>();
        var all = new List<WebOrigin>();
        await using (var command = database.CreateCommand(Sql))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!WebOrigin.TryParse(reader.GetString(1), out var origin, out _))
                {
                    continue;
                }

                var project = reader.GetGuid(0);
                if (!byProject.TryGetValue(project, out var list))
                {
                    byProject[project] = list = [];
                }

                list.Add(origin);
                all.Add(origin);
            }
        }

        var schemes = new Dictionary<Guid, HashSet<string>>();
        await using (var schemeCommand = database.CreateCommand(AppSchemesSql))
        await using (var schemeReader = await schemeCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await schemeReader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var scheme = schemeReader.GetString(1).ToLowerInvariant();
                if (!AppScheme.IsValid(scheme))
                {
                    continue;
                }

                var project = schemeReader.GetGuid(0);
                if (!schemes.TryGetValue(project, out var set))
                {
                    schemes[project] = set = new HashSet<string>(StringComparer.Ordinal);
                }

                set.Add(scheme);
            }
        }

        return new Copy(byProject.ToFrozenDictionary(p => p.Key, p => (IReadOnlyList<WebOrigin>)p.Value), all,
            schemes.ToFrozenDictionary(p => p.Key, p => p.Value.ToFrozenSet(StringComparer.Ordinal)));
    }

    public void Dispose() => _loading.Dispose();

    [LoggerMessage(Level = LogLevel.Warning, Message = "The copy of the registered web origins could not be refreshed; CORS keeps the previous copy")]
    internal static partial void LogRefreshFailed(ILogger logger, Exception exception);

    private sealed record Copy(FrozenDictionary<Guid, IReadOnlyList<WebOrigin>> ByProject, IReadOnlyList<WebOrigin> All,
        FrozenDictionary<Guid, FrozenSet<string>> SchemesByProject)
    {
        public static readonly Copy Empty = new(FrozenDictionary<Guid, IReadOnlyList<WebOrigin>>.Empty, [], FrozenDictionary<Guid, FrozenSet<string>>.Empty);
    }
}
