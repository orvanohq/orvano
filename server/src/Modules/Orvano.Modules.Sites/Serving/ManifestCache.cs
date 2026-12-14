using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Modules.Sites.Persistence;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Sites.Serving;

/// <summary>One file of a deployment: its blob digest and size.</summary>
internal sealed record ManifestFile(byte[] Sha256, long Size)
{
    /// <summary>The strong ETag: the digest in hex, in quotes.</summary>
    public string ETag { get; } = $"\"{Convert.ToHexStringLower(Sha256)}\"";
}

/// <summary>
/// Deployments' file lists in memory (spec 0076, AC-10), at most <c>Sites:Serve:ManifestCacheFiles</c> paths across
/// deployments, least recently used first out. A deployment never changes, so an entry is never stale; it only goes when
/// room is needed.
/// </summary>
internal sealed class ManifestCache(NpgsqlDataSource database, IOptions<SitesOptions> options)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<SiteDeploymentId, LinkedListNode<(SiteDeploymentId Id, IReadOnlyDictionary<string, ManifestFile> Files)>> _index = [];
    private readonly LinkedList<(SiteDeploymentId Id, IReadOnlyDictionary<string, ManifestFile> Files)> _order = new();
    private long _files;

    /// <summary>The deployment's files by path, read from <c>sites.deployment_files</c> under the project's wall on a miss.</summary>
    public async Task<IReadOnlyDictionary<string, ManifestFile>> GetAsync(ProjectId projectId, SiteDeploymentId deploymentId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_index.TryGetValue(deploymentId, out var node))
            {
                _order.Remove(node);
                _order.AddFirst(node);
                return node.Value.Files;
            }
        }

        var files = await LoadAsync(projectId, deploymentId, cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            if (!_index.ContainsKey(deploymentId))
            {
                var max = options.Value.Serve.ManifestCacheFiles;
                while (_files + files.Count > max && _order.Last is { } last)
                {
                    _order.RemoveLast();
                    _index.Remove(last.Value.Id);
                    _files -= last.Value.Files.Count;
                }

                _index[deploymentId] = _order.AddFirst((deploymentId, files));
                _files += files.Count;
            }
        }

        return files;
    }

    private async Task<IReadOnlyDictionary<string, ManifestFile>> LoadAsync(ProjectId projectId, SiteDeploymentId deploymentId, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SitesSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var files = new Dictionary<string, ManifestFile>(StringComparer.Ordinal);
        await using (var command = SitesSql.Command("SELECT path, sha256, size FROM sites.deployment_files WHERE deployment_id = $1", connection, transaction,
            SitesSql.Uuid(deploymentId.Value)))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                files[reader.GetString(0)] = new ManifestFile(reader.GetFieldValue<byte[]>(1), reader.GetInt64(2));
            }
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return files;
    }
}
