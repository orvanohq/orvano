using System.Diagnostics;
using System.Net;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Orvano.Modules.Storage.Blobs;

/// <summary>
/// The one S3 client of an instance (spec 0047), built from <c>Storage:S3</c>, and the wrapper every S3 call goes through:
/// it times the call for <c>orvano.storage.s3.*</c>, answers an expected status (a missing object, a refused create only
/// write) with a fallback, rethrows the caller's own cancellation, and turns every other failure into a
/// <see cref="BlobStoreUnavailableException"/> after logging the operation, the key, the HTTP status and the store's
/// error code. It never logs an exception's message or a credential (AC-12).
/// </summary>
internal sealed partial class S3Client : IDisposable
{
    /// <summary>The SDK's timeout for one request; a large part takes a while on a slow link.</summary>
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromMinutes(10);

    private readonly StorageMetrics _metrics;
    private readonly ILogger<S3Client> _logger;

    public S3Client(IOptions<StorageOptions> options, StorageMetrics metrics, ILogger<S3Client> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        _metrics = metrics;
        _logger = logger;
        var settings = options.Value.S3;
        Settings = settings;
        Bucket = settings.Bucket ?? "";
        var config = new AmazonS3Config
        {
            ForcePathStyle = settings.UsesPathStyle,
            Timeout = RequestTimeout,
            RetryMode = RequestRetryMode.Standard,
            MaxErrorRetry = 3,

            // Orvano sends its own checksums (x-amz-checksum-sha256 or Content-MD5); stores that do not know the SDK's
            // default CRC trailers keep working, and ranged reads are not checked against a whole object checksum.
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
        };
        if (string.IsNullOrWhiteSpace(settings.ServiceUrl))
        {
            config.RegionEndpoint = RegionEndpoint.GetBySystemName(settings.Region);
            Endpoint = $"AWS S3 in {settings.Region}";
        }
        else
        {
            var url = new Uri(settings.ServiceUrl);
            config.ServiceURL = url.GetLeftPart(UriPartial.Authority);
            config.AuthenticationRegion = settings.SigningRegion;
            Endpoint = url.GetLeftPart(UriPartial.Authority);
        }

        Client = settings.HasKeys
            ? new AmazonS3Client(new BasicAWSCredentials(settings.AccessKeyId, settings.SecretAccessKey), config)
            : new AmazonS3Client(config);
    }

    /// <summary>The settings this client was built from.</summary>
    public S3Options Settings { get; }

    /// <summary>The SDK client.</summary>
    public IAmazonS3 Client { get; }

    /// <summary>The bucket every call names.</summary>
    public string Bucket { get; }

    /// <summary>The endpoint for messages: scheme, host and port only, or the AWS region.</summary>
    public string Endpoint { get; }

    /// <summary>Runs one S3 call (see the class summary).</summary>
    public Task CallAsync(string operation, string? key, Func<CancellationToken, Task> call, CancellationToken cancellationToken) =>
        CallAsync(operation, key, async token =>
        {
            await call(token).ConfigureAwait(false);
            return true;
        }, cancellationToken);

    /// <summary>Runs one S3 call (see the class summary).</summary>
    public Task<T> CallAsync<T>(string operation, string? key, Func<CancellationToken, Task<T>> call, CancellationToken cancellationToken) =>
        CallCoreAsync(operation, key, expected: null, fallback: default!, call, cancellationToken);

    /// <summary>
    /// Runs one S3 call (see the class summary). When the store answers <paramref name="expected"/>, the call answers
    /// <paramref name="fallback"/> instead of failing.
    /// </summary>
    public Task<T> CallOrAsync<T>(string operation, string? key, HttpStatusCode expected, T fallback, Func<CancellationToken, Task<T>> call,
        CancellationToken cancellationToken) =>
        CallCoreAsync(operation, key, expected, fallback, call, cancellationToken);

    private async Task<T> CallCoreAsync<T>(string operation, string? key, HttpStatusCode? expected, T fallback, Func<CancellationToken, Task<T>> call,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(call);
        var started = Stopwatch.GetTimestamp();
        try
        {
            var result = await call(cancellationToken).ConfigureAwait(false);
            _metrics.S3Call(operation, "ok", Stopwatch.GetElapsedTime(started));
            return result;
        }
        catch (AmazonServiceException exception) when (expected is { } status && IsStatus(exception, status))
        {
            _metrics.S3Call(operation, status == HttpStatusCode.NotFound ? "not_found" : "ok", Stopwatch.GetElapsedTime(started));
            return fallback;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (IsStoreFailure(exception))
        {
            _metrics.S3Call(operation, "error", Stopwatch.GetElapsedTime(started));
            var (status, code) = Describe(exception);
            LogCallFailed(_logger, operation, key ?? "", status, code);
            throw new BlobStoreUnavailableException(
                "The file store could not be reached just now.",
                new S3StoreException(operation, status, code));
        }
    }

    /// <summary>Whether an exception is one the store wrapper turns into <see cref="BlobStoreUnavailableException"/>.</summary>
    public static bool IsStoreFailure(Exception exception) =>
        exception is AmazonServiceException or AmazonClientException or HttpRequestException or IOException or TimeoutException
            or OperationCanceledException;

    /// <summary>The HTTP status (0 when none) and the store's error code (or the exception's type) of a failure.</summary>
    public static (int Status, string Code) Describe(Exception exception) => exception switch
    {
        AmazonServiceException service => ((int)service.StatusCode, string.IsNullOrEmpty(service.ErrorCode) ? service.StatusCode.ToString() : service.ErrorCode),
        OperationCanceledException or TimeoutException => (0, "Timeout"),
        _ => (0, exception.GetType().Name),
    };

    private static bool IsStatus(AmazonServiceException exception, HttpStatusCode status) =>
        exception.StatusCode == status
        || (status == HttpStatusCode.NotFound && exception.ErrorCode is "NoSuchKey" or "NotFound")
        || (status == HttpStatusCode.PreconditionFailed && exception.ErrorCode is "PreconditionFailed");

    public void Dispose() => Client.Dispose();

    [LoggerMessage(Level = LogLevel.Warning, Message = "The S3 store refused {Operation} on '{Key}': HTTP {Status}, error code {ErrorCode}")]
    private static partial void LogCallFailed(ILogger logger, string operation, string key, int status, string errorCode);
}

/// <summary>
/// What an S3 call that failed answered (spec 0047, AC-12): the operation, the HTTP status and the store's error code,
/// with no message from the store and no credential, so it is safe to log and to show at startup.
/// </summary>
internal sealed class S3StoreException(string operation, int status, string errorCode)
    : Exception($"The S3 store answered {operation} with {(status == 0 ? "no HTTP status" : $"HTTP {status}")} ({errorCode}).")
{
    public string Operation { get; } = operation;

    public int Status { get; } = status;

    public string ErrorCode { get; } = errorCode;
}
