using System.Diagnostics.Metrics;

namespace Orvano.Modules.Storage;

/// <summary>The instruments on the <c>Orvano.Storage</c> meter (spec 0041, "Observability"). Dry runs are never counted.</summary>
internal sealed class StorageMetrics
{
    public const string MeterName = "Orvano.Storage";

    private readonly Counter<long> _uploads;
    private readonly Histogram<long> _uploadBytes;
    private readonly Counter<long> _downloads;
    private readonly Counter<long> _blobsDeleted;
    private readonly Counter<long> _sweepRemoved;
    private readonly Counter<long> _urlsSigned;
    private readonly Counter<long> _urlsServed;
    private readonly Counter<long> _resumableUploads;
    private readonly Histogram<long> _resumableBytes;
    private readonly Counter<long> _resumableAppends;
    private readonly Counter<long> _s3Requests;
    private readonly Histogram<double> _s3Duration;
    private readonly Counter<long> _transforms;
    private readonly Counter<long> _rowLinks;
    private readonly Counter<long> _rowFilesDeleted;
    private readonly Histogram<double> _transformDuration;
    private Func<long>? _cacheBytes;

    public StorageMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        var meter = meterFactory.Create(MeterName);
        _uploads = meter.CreateCounter<long>("orvano.storage.uploads", description: "Uploads and replaces, by outcome: created, replaced, too_large, type_refused, invalid or failed.");
        _uploadBytes = meter.CreateHistogram<long>("orvano.storage.upload.bytes", unit: "By", description: "The size of each stored upload or replace.");
        _downloads = meter.CreateCounter<long>("orvano.storage.downloads", description: "Downloads, by status: 200, 206, 304, 416 or 404 for missing bytes.");
        _blobsDeleted = meter.CreateCounter<long>("orvano.storage.blobs.deleted", description: "Blobs and folders removed by storage.delete_blobs and storage.forget_project.");
        _sweepRemoved = meter.CreateCounter<long>("orvano.storage.sweep.removed", description: "Orphan blobs and stale temporary files the daily sweep removed.");
        _urlsSigned = meter.CreateCounter<long>("orvano.storage.urls.signed", description: "Signed file links made (spec 0043).");
        _resumableUploads = meter.CreateCounter<long>("orvano.storage.resumable.uploads", description: "Resumable uploads (spec 0045), by outcome: created, finished, cancelled, refused or expired.");
        _resumableBytes = meter.CreateHistogram<long>("orvano.storage.resumable.appended.bytes", unit: "By", description: "The bytes each resumable upload chunk stored.");
        _resumableAppends = meter.CreateCounter<long>("orvano.storage.resumable.appends", description: "Resumable upload chunks, by answer status.");
        _s3Requests = meter.CreateCounter<long>("orvano.storage.s3.requests", description: "Calls to the S3 store (spec 0047), by operation and outcome: ok, not_found or error.");
        _s3Duration = meter.CreateHistogram<double>("orvano.storage.s3.duration", unit: "s", description: "How long each call to the S3 store took, by operation.");
        _transforms = meter.CreateCounter<long>("orvano.storage.transforms", description: "Image transform requests (spec 0049), by outcome: hit, made, refused, busy or failed.");
        _transformDuration = meter.CreateHistogram<double>("orvano.storage.transform.duration", unit: "s", description: "How long each image transform took, from reading the source to the written result.");
        meter.CreateObservableGauge("orvano.storage.transform.cache.bytes", () => _cacheBytes?.Invoke() ?? 0, unit: "By", description: "The bytes the image transform cache holds.");
        _rowLinks = meter.CreateCounter<long>("orvano.storage.row_links", description: "File links answered in rows (spec 0051), by outcome: signed, public, none or failed.");
        _rowFilesDeleted = meter.CreateCounter<long>("orvano.storage.row_files.deleted", description: "Files a row delete named (spec 0051), by outcome: deleted or kept.");
        _urlsServed = meter.CreateCounter<long>("orvano.storage.urls.served", description: "Requests to file links, by kind (plain or signed) and status: 200, 403 for an expired link, 404 or 503.");
    }

    public void Upload(string outcome) => _uploads.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    public void Stored(long bytes) => _uploadBytes.Record(bytes);

    public void Download(int status) => _downloads.Add(1, new KeyValuePair<string, object?>("status", status));

    public void UrlSigned() => _urlsSigned.Add(1);

    public void RowLinks(string outcome, long count)
    {
        if (count > 0)
        {
            _rowLinks.Add(count, new KeyValuePair<string, object?>("outcome", outcome));
        }
    }

    public void RowFilesDeleted(string outcome, long count)
    {
        if (count > 0)
        {
            _rowFilesDeleted.Add(count, new KeyValuePair<string, object?>("outcome", outcome));
        }
    }

    public void UrlServed(string kind, int status) =>
        _urlsServed.Add(1, new KeyValuePair<string, object?>("kind", kind), new KeyValuePair<string, object?>("status", status));

    public void Resumable(string outcome, long count = 1)
    {
        if (count > 0)
        {
            _resumableUploads.Add(count, new KeyValuePair<string, object?>("outcome", outcome));
        }
    }

    public void Appended(long bytes, int status)
    {
        _resumableAppends.Add(1, new KeyValuePair<string, object?>("status", status));
        if (bytes > 0)
        {
            _resumableBytes.Record(bytes);
        }
    }

    /// <summary>One call to the S3 store (spec 0047, AC-14).</summary>
    public void S3Call(string operation, string outcome, TimeSpan elapsed)
    {
        var op = new KeyValuePair<string, object?>("operation", operation);
        _s3Requests.Add(1, op, new KeyValuePair<string, object?>("outcome", outcome));
        _s3Duration.Record(elapsed.TotalSeconds, op);
    }

    /// <summary>One image transform request (spec 0049, AC-19).</summary>
    public void Transform(string outcome) => _transforms.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    public void TransformTook(TimeSpan elapsed) => _transformDuration.Record(elapsed.TotalSeconds);

    /// <summary>Where the cache size gauge reads from.</summary>
    public void ObserveCache(Func<long> bytes) => _cacheBytes = bytes;

    public void BlobsDeleted(long count)
    {
        if (count > 0)
        {
            _blobsDeleted.Add(count);
        }
    }

    public void SweepRemoved(long count)
    {
        if (count > 0)
        {
            _sweepRemoved.Add(count);
        }
    }
}
