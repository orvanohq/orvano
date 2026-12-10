using System.Net;
using System.Security.Cryptography;
using System.Text;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

namespace Orvano.IntegrationTests;

/// <summary>
/// The test S3 server of spec 0047: one Versity S3 gateway (Apache 2.0) over a folder in its container, started once
/// per test process on first use. With <c>ORVANO_TEST_STORAGE=s3</c>, every <see cref="OrvanoAppFactory"/> that sets
/// no <c>Storage:Backend</c> stores its blobs here, in a bucket named after its storage root (fresh per factory, the
/// same for a test that reuses a root).
/// </summary>
public static class S3TestServer
{
    public const string Image = "versity/versitygw:v1.12.0";

    public const string AccessKey = "orvano-test-key";

    public const string SecretKey = "orvano-test-secret-0123456789";

    private const int Port = 7070;

    private static readonly Lazy<Task<IContainer>> Shared = new(StartAsync, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>Whether this test run stores blobs on S3 (<c>ORVANO_TEST_STORAGE=s3</c>).</summary>
    public static bool Enabled { get; } = string.Equals(Environment.GetEnvironmentVariable("ORVANO_TEST_STORAGE"), "s3", StringComparison.OrdinalIgnoreCase);

    /// <summary>The gateway's address (starts it on first use).</summary>
    public static async Task<string> ServiceUrlAsync()
    {
        var container = await Shared.Value;
        return $"http://{container.Hostname}:{container.GetMappedPublicPort(Port)}";
    }

    /// <summary>A client of the gateway with the test credentials.</summary>
    public static async Task<IAmazonS3> ClientAsync() => Client(await ServiceUrlAsync());

    /// <summary>A client of an S3 endpoint with the test credentials, path style, no extra checksums.</summary>
    public static IAmazonS3 Client(string serviceUrl) => new AmazonS3Client(new BasicAWSCredentials(AccessKey, SecretKey), new AmazonS3Config
    {
        ServiceURL = serviceUrl,
        ForcePathStyle = true,
        AuthenticationRegion = "us-east-1",
        RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
        ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
    });

    /// <summary>The bucket for a storage root: <c>orvano-t-</c> and 24 hex characters of its SHA-256.</summary>
    public static string BucketFor(string storageRoot) =>
        "orvano-t-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(storageRoot)))[..24];

    /// <summary>Creates a bucket unless it exists.</summary>
    public static async Task CreateBucketAsync(string bucket)
    {
        using var client = await ClientAsync();
        try
        {
            await client.PutBucketAsync(new PutBucketRequest { BucketName = bucket });
        }
        catch (AmazonS3Exception exception) when (exception.StatusCode == HttpStatusCode.Conflict)
        {
            // Already there (a test that reuses its storage root).
        }
    }

    /// <summary>The <c>Storage:</c> settings that point a host at <paramref name="bucket"/> on the gateway.</summary>
    public static async Task<Dictionary<string, string>> SettingsAsync(string bucket) => new()
    {
        ["Storage:Backend"] = "s3",
        ["Storage:S3:ServiceUrl"] = await ServiceUrlAsync(),
        ["Storage:S3:Bucket"] = bucket,
        ["Storage:S3:AccessKeyId"] = AccessKey,
        ["Storage:S3:SecretAccessKey"] = SecretKey,
    };

    /// <summary>Every object key in a bucket, in order.</summary>
    public static async Task<List<string>> KeysAsync(string bucket, string? prefix = null)
    {
        using var client = await ClientAsync();
        var keys = new List<string>();
        var request = new ListObjectsV2Request { BucketName = bucket, Prefix = prefix };
        while (true)
        {
            var page = await client.ListObjectsV2Async(request);
            keys.AddRange((page.S3Objects ?? []).Select(o => o.Key));
            if (page.IsTruncated != true)
            {
                break;
            }

            request.ContinuationToken = page.NextContinuationToken;
        }

        keys.Sort(StringComparer.Ordinal);
        return keys;
    }

    /// <summary>An object's bytes, or <see langword="null"/> when it is missing.</summary>
    public static async Task<byte[]?> ReadAsync(string bucket, string key)
    {
        using var client = await ClientAsync();
        try
        {
            using var response = await client.GetObjectAsync(bucket, key);
            using var copy = new MemoryStream();
            await response.ResponseStream.CopyToAsync(copy);
            return copy.ToArray();
        }
        catch (AmazonS3Exception exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>Writes an object behind Orvano's back (an orphan, a stray, a marker).</summary>
    public static async Task WriteAsync(string bucket, string key, byte[] bytes)
    {
        using var client = await ClientAsync();
        using var body = new MemoryStream(bytes);
        await client.PutObjectAsync(new PutObjectRequest { BucketName = bucket, Key = key, InputStream = body });
    }

    /// <summary>Deletes an object behind Orvano's back.</summary>
    public static async Task DeleteAsync(string bucket, string key)
    {
        using var client = await ClientAsync();
        await client.DeleteObjectAsync(bucket, key);
    }

    private static async Task<IContainer> StartAsync()
    {
        var container = new ContainerBuilder(Image)
            .WithPortBinding(Port, true)
            .WithEnvironment("ROOT_ACCESS_KEY", AccessKey)
            .WithEnvironment("ROOT_SECRET_KEY", SecretKey)
            .WithCommand("posix", "/tmp")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(Port).ForPath("/").ForStatusCodeMatching(_ => true)))
            .Build();
        await container.StartAsync();
        return container;
    }
}
