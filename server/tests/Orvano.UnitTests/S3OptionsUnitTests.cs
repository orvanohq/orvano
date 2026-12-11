using Microsoft.Extensions.Configuration;
using Orvano.Modules.Storage;
using Orvano.Modules.Storage.Blobs;

namespace Orvano.UnitTests;

/// <summary>The <c>Storage:Backend</c> and <c>Storage:S3</c> checks of spec 0047 (AC-2, AC-12), and the multipart part size.</summary>
public sealed class S3OptionsUnitTests
{
    private static StorageOptions S3(Action<S3Options>? change = null)
    {
        var options = new StorageOptions
        {
            Backend = StorageOptions.S3Backend,
            RootPath = Path.Combine(Path.GetTempPath(), "orvano-s3-unit"),
            S3 = new S3Options { ServiceUrl = "https://s3.example.com", Bucket = "orvano-files", AccessKeyId = "AKIAEXAMPLE", SecretAccessKey = "secret-value" },
        };
        change?.Invoke(options.S3);
        return options;
    }

    private static string? Failure(StorageOptions options)
    {
        var result = new StorageOptionsValidator().Validate(null, options);
        return result.Failed ? result.FailureMessage : null;
    }

    [Fact]
    public void Good_settings_pass() => Assert.Null(Failure(S3()));

    [Fact]
    public void Aws_needs_a_region_and_takes_no_endpoint()
    {
        Assert.Contains("Storage:S3:Region", Failure(S3(s => s.ServiceUrl = "")), StringComparison.Ordinal);
        Assert.Null(Failure(S3(s => (s.ServiceUrl, s.Region) = ("", "eu-central-1"))));
    }

    [Theory]
    [InlineData("ab")]
    [InlineData("Orvano-Files")]
    [InlineData("orvano_files")]
    [InlineData("-orvano")]
    [InlineData("orvano..files")]
    public void A_bucket_must_be_an_s3_bucket_name(string bucket) =>
        Assert.Contains("Storage:S3:Bucket", Failure(S3(s => s.Bucket = bucket)), StringComparison.Ordinal);

    [Fact]
    public void A_bucket_is_required() => Assert.Contains("Storage:S3:Bucket is required", Failure(S3(s => s.Bucket = null)), StringComparison.Ordinal);

    [Theory]
    [InlineData("https://s3.example.com/path")]
    [InlineData("https://s3.example.com?x=1")]
    [InlineData("https://name:hidden-password@s3.example.com")]
    [InlineData("s3.example.com")]
    [InlineData("ftp://s3.example.com")]
    public void An_endpoint_is_a_bare_http_origin_and_is_never_echoed(string url)
    {
        var failure = Failure(S3(s => s.ServiceUrl = url));
        Assert.Contains("Storage:S3:ServiceUrl", failure, StringComparison.Ordinal);
        Assert.DoesNotContain("hidden-password", failure!, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http://localhost:9000", false, true)]
    [InlineData("http://127.0.0.1:9000", false, true)]
    [InlineData("http://minio.internal:9000", false, false)]
    [InlineData("http://minio.internal:9000", true, true)]
    public void Http_is_for_loopback_or_a_trusted_private_network(string url, bool allowHttp, bool ok) =>
        Assert.Equal(ok, Failure(S3(s => (s.ServiceUrl, s.AllowHttp) = (url, allowHttp))) is null);

    [Fact]
    public void Keys_come_in_pairs_and_the_secret_is_never_printed()
    {
        var failure = Failure(S3(s => s.AccessKeyId = ""));
        Assert.Contains("Storage:S3:SecretAccessKey", failure, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-value", failure!, StringComparison.Ordinal);
        Assert.Null(Failure(S3(s => (s.AccessKeyId, s.SecretAccessKey) = ("", ""))));
    }

    [Fact]
    public void The_backend_is_local_or_s3_and_local_ignores_the_s3_section()
    {
        Assert.Contains("Storage:Backend", Failure(new StorageOptions { Backend = "S3", RootPath = "/var/lib/orvano/storage" }), StringComparison.Ordinal);
        var local = S3(s => (s.Bucket, s.ServiceUrl) = ("Not A Bucket", "ftp://nowhere"));
        local.Backend = StorageOptions.LocalBackend;
        Assert.Null(Failure(local));
    }

    [Fact]
    public void Path_style_defaults_on_for_an_endpoint_and_off_for_aws()
    {
        Assert.True(new S3Options { ServiceUrl = "https://r2.example.com" }.UsesPathStyle);
        Assert.False(new S3Options { Region = "us-east-1" }.UsesPathStyle);
        Assert.False(new S3Options { ServiceUrl = "https://r2.example.com", ForcePathStyle = false }.UsesPathStyle);
        Assert.Equal("us-east-1", new S3Options { ServiceUrl = "https://r2.example.com" }.SigningRegion);
        Assert.Equal("auto", new S3Options { ServiceUrl = "https://r2.example.com", Region = "auto" }.SigningRegion);
    }

    [Fact]
    public void The_empty_values_compose_passes_bind_as_not_set()
    {
        // deploy/compose.yaml passes every Storage__S3__* variable, empty when .env leaves it out (AC-13).
        var section = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Storage:Backend"] = "s3",
            ["Storage:RootPath"] = "/var/lib/orvano/storage",
            ["Storage:S3:ServiceUrl"] = "https://s3.example.com",
            ["Storage:S3:Region"] = "",
            ["Storage:S3:Bucket"] = "orvano-files",
            ["Storage:S3:AccessKeyId"] = "",
            ["Storage:S3:SecretAccessKey"] = "",
            ["Storage:S3:ForcePathStyle"] = "",
            ["Storage:S3:AllowHttp"] = "false",
            ["Storage:S3:Sha256Checksums"] = "true",
        }).Build().GetSection("Storage");
        var options = new StorageOptions();
        section.Bind(options);

        Assert.Null(options.S3.ForcePathStyle);
        Assert.True(options.S3.UsesPathStyle);
        Assert.False(options.S3.HasKeys);
        Assert.Null(Failure(options));
    }

    [Theory]
    [InlineData(101L * 1024 * 1024, 64L * 1024 * 1024)]
    [InlineData(5L * 1024 * 1024 * 1024, 64L * 1024 * 1024)]
    [InlineData(1024L * 1024 * 1024 * 1024, 105L * 1024 * 1024)]
    public void Parts_are_at_least_64_mib_in_whole_mib_and_never_more_than_ten_thousand(long size, long expected)
    {
        var partSize = new S3BlobStore(null!, null!, null!).PartSize(size);
        Assert.Equal(expected, partSize);
        Assert.True((size + partSize - 1) / partSize <= 10_000);
    }
}
