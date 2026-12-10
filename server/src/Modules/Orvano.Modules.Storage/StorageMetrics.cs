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
        _urlsServed = meter.CreateCounter<long>("orvano.storage.urls.served", description: "Requests to file links, by kind (plain or signed) and status: 200, 403 for an expired link, 404 or 503.");
    }

    public void Upload(string outcome) => _uploads.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    public void Stored(long bytes) => _uploadBytes.Record(bytes);

    public void Download(int status) => _downloads.Add(1, new KeyValuePair<string, object?>("status", status));

    public void UrlSigned() => _urlsSigned.Add(1);

    public void UrlServed(string kind, int status) =>
        _urlsServed.Add(1, new KeyValuePair<string, object?>("kind", kind), new KeyValuePair<string, object?>("status", status));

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
