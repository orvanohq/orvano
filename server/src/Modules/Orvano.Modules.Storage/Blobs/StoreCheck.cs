using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Modules.Storage.Cleanup;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Storage.Blobs;

/// <summary>
/// The Storage module's database startup task (spec 0047), run by the database bootstrap under its advisory lock:
/// on S3 the probe (AC-3) and the store marker (AC-9), on both backends the sample check of the newest files (AC-10).
/// A failure stops the process with one plain <see cref="InvalidOperationException"/> that has no inner exception, so
/// the bootstrap treats it as fatal (exit code 1), never as a database outage to retry. Messages name the settings and
/// the store's error code, never a credential.
/// </summary>
internal sealed partial class StoreCheck(
    IBlobStore blobs,
    NpgsqlDataSource database,
    IOptions<StorageOptions> options,
    TimeProvider time,
    ILogger<StoreCheck> logger)
{
    /// <summary>How long the probe keeps trying before startup stops.</summary>
    public static readonly TimeSpan ProbeWindow = TimeSpan.FromSeconds(60);

    /// <summary>How long the store may take to answer one call of the checks after the probe.</summary>
    public static readonly TimeSpan CallWindow = TimeSpan.FromSeconds(60);

    /// <summary>The wait between probe attempts.</summary>
    public static readonly TimeSpan ProbeDelay = TimeSpan.FromSeconds(3);

    /// <summary>How many of the newest files the sample check looks for.</summary>
    public const int SampleSize = 5;

    /// <summary>The docs section on moving files between backends.</summary>
    public const string MoveGuide = "https://orvano.dev/docs/storage/s3/#move-existing-files";

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        if (!blobs.KeepsMarker)
        {
            await SampleAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        await ProbeAsync(cancellationToken).ConfigureAwait(false);
        var identity = await EnsureIdentityAsync(cancellationToken).ConfigureAwait(false);
        var marker = await ReadMarkerAsync(cancellationToken).ConfigureAwait(false);
        if (marker is not null)
        {
            CheckMarker(marker, identity);
        }

        await SampleAsync(cancellationToken).ConfigureAwait(false);
        if (marker is null)
        {
            var text = JsonSerializer.Serialize(new StoreMarker(1, identity.Id, identity.CreatedAt), StorageJsonContext.Default.StoreMarker);
            var written = await StoreCallAsync("write the store marker", token => blobs.TryWriteMarkerAsync(text, token), cancellationToken).ConfigureAwait(false);
            var back = await ReadMarkerAsync(cancellationToken).ConfigureAwait(false)
                ?? throw Stop($"Orvano wrote the store marker {S3BlobStore.MarkerKey} to {blobs.Location} but cannot read it back.");
            CheckMarker(back, identity);
            if (written)
            {
                LogMarkerWritten(logger, S3BlobStore.MarkerKey, identity.Id);
            }
        }
    }

    // Spec 0047, AC-3: write, read back and delete a probe object, retrying for up to a minute. A store that takes a request
    // and never answers it ends with the same minute, long before the S3 client gives the request up.
    private async Task ProbeAsync(CancellationToken cancellationToken)
    {
        var started = time.GetTimestamp();
        using var window = new CancellationTokenSource(ProbeWindow, time);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, window.Token);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await blobs.ProbeAsync(either.Token).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw StopProbe($"it did not answer within {ProbeWindow.TotalSeconds:0} seconds (Timeout).");
            }
            catch (BlobStoreUnavailableException exception)
            {
                var reason = Reason(exception);
                if (time.GetElapsedTime(started) + ProbeDelay >= ProbeWindow)
                {
                    throw StopProbe(reason);
                }

                LogProbeRetry(logger, attempt, reason);
            }

            await Task.Delay(ProbeDelay, time, cancellationToken).ConfigureAwait(false);
        }
    }

    private InvalidOperationException StopProbe(string reason) =>
        Stop($"Orvano cannot use {blobs.Location}: {reason} Check Storage:S3:ServiceUrl, Storage:S3:Region, Storage:S3:Bucket and the access key's rights (read, write, delete and list on that bucket).");

    // The instance's identity: inserted once (ON CONFLICT DO NOTHING under the bootstrap's lock), then read back.
    private async Task<StoreIdentity> EnsureIdentityAsync(CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (var insert = new NpgsqlCommand(
            "INSERT INTO storage.store_identity (singleton, id, created_at) VALUES (true, $1, $2) ON CONFLICT DO NOTHING", connection))
        {
            insert.Parameters.Add(new NpgsqlParameter { Value = Guid.NewGuid() });
            insert.Parameters.Add(new NpgsqlParameter { Value = time.GetUtcNow() });
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using var read = new NpgsqlCommand("SELECT id, created_at FROM storage.store_identity WHERE singleton", connection);
        await using var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("The storage.store_identity row is missing after its insert.");
        }

        return new StoreIdentity(reader.GetGuid(0), reader.GetFieldValue<DateTimeOffset>(1));
    }

    private async Task<StoreMarker?> ReadMarkerAsync(CancellationToken cancellationToken)
    {
        var text = await StoreCallAsync("read the store marker", blobs.ReadMarkerAsync, cancellationToken).ConfigureAwait(false);
        if (text is null)
        {
            return null;
        }

        try
        {
            var marker = JsonSerializer.Deserialize(text, StorageJsonContext.Default.StoreMarker);
            if (marker is { OrvanoStore: 1 } && marker.Id != Guid.Empty)
            {
                return marker;
            }
        }
        catch (JsonException)
        {
            // Not ours: answered below.
        }

        throw Stop($"The object {S3BlobStore.MarkerKey} in {blobs.Location} is not an Orvano store marker. Point Storage:S3:Bucket at a bucket that only this Orvano uses.");
    }

    private void CheckMarker(StoreMarker marker, StoreIdentity identity)
    {
        if (marker.Id != identity.Id)
        {
            throw Stop($"{Capitalized(blobs.Location)} belongs to another Orvano database (its store marker {S3BlobStore.MarkerKey} names {marker.Id}, this database is {identity.Id}). Use one bucket per Orvano database: point Storage:S3:Bucket at this database's bucket, or at an empty one.");
        }
    }

    // Spec 0047, AC-10: when the newest files exist in the database, at least one of their blobs must be in the store.
    private async Task SampleAsync(CancellationToken cancellationToken)
    {
        if (options.Value.AllowMissingFiles)
        {
            return;
        }

        var sample = new List<BlobKey>();
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        {
            await using var command = new NpgsqlCommand("SELECT project_id, bucket_id, blob_id FROM storage.recent_blobs($1)", connection);
            command.Parameters.Add(new NpgsqlParameter { Value = SampleSize });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                sample.Add(new BlobKey(ProjectId.From(reader.GetGuid(0)), BucketId.From(reader.GetGuid(1)), reader.GetGuid(2)));
            }
        }

        if (sample.Count == 0)
        {
            return;
        }

        foreach (var key in sample)
        {
            if (await StoreCallAsync("look for the newest files", token => blobs.ExistsAsync(key, token), cancellationToken).ConfigureAwait(false))
            {
                return;
            }
        }

        throw Stop($"The bytes of this database's {sample.Count} newest files are not in {blobs.Location}, and Storage:Backend is {options.Value.Backend}. "
            + $"If the files live in another store, point the settings at it, or copy them over first: {MoveGuide}. "
            + "If you know the bytes are gone, set Storage:AllowMissingFiles to true to start anyway.");
    }

    // Each call gets its own window, so a slow store that answers still starts, and one that falls silent stops startup long
    // before the S3 client gives the request up.
    private async Task<T> StoreCallAsync<T>(string what, Func<CancellationToken, Task<T>> call, CancellationToken cancellationToken)
    {
        using var window = new CancellationTokenSource(CallWindow, time);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, window.Token);
        try
        {
            return await call(either.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw Stop($"Orvano cannot {what} in {blobs.Location}: it did not answer within {CallWindow.TotalSeconds:0} seconds (Timeout).");
        }
        catch (BlobStoreUnavailableException exception)
        {
            throw Stop($"Orvano cannot {what} in {blobs.Location}: {Reason(exception)}");
        }
    }

    private InvalidOperationException Stop(string message)
    {
        LogStopped(logger, message);
        return new InvalidOperationException(message);
    }

    // The store's answer, from the safe inner exception the S3 wrapper attaches; never the SDK's message.
    private static string Reason(BlobStoreUnavailableException exception) =>
        exception.InnerException is S3StoreException store ? store.Message : exception.Message;

    private static string Capitalized(string text) => string.Concat(text[..1].ToUpper(CultureInfo.InvariantCulture), text[1..]);

    private readonly record struct StoreIdentity(Guid Id, DateTimeOffset CreatedAt);

    [LoggerMessage(Level = LogLevel.Information, Message = "The file store did not pass its probe (attempt {Attempt}), trying again: {Reason}")]
    private static partial void LogProbeRetry(ILogger logger, int attempt, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Wrote the store marker {Key} for store identity {Identity}")]
    private static partial void LogMarkerWritten(ILogger logger, string key, Guid identity);

    [LoggerMessage(Level = LogLevel.Critical, Message = "Storage startup stopped: {Reason}")]
    private static partial void LogStopped(ILogger logger, string reason);
}

/// <summary>The store marker object (spec 0047, AC-9), at the bucket root.</summary>
internal sealed record StoreMarker(int OrvanoStore, Guid Id, DateTimeOffset CreatedAt);
