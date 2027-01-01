using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using Orvano.Modules.Backups;
using Orvano.Modules.Backups.Targets;
using Orvano.Wire.Ids;

namespace Orvano.IntegrationTests;

/// <summary>The S3 backup target (spec 0092, AC-4) against a real S3 server (the Versity gateway in <see cref="S3TestServer"/>).</summary>
public sealed class BackupS3TargetTests
{
    private const int MiB = 1024 * 1024;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(0, 1)]
    [InlineData(10 * MiB, 2)]
    [InlineData(23 * MiB + 7, 4)]
    [InlineData(40 * MiB, 4)]
    public async Task A_file_comes_back_as_it_was_sent_whatever_its_parts(int size, int parts)
    {
        var bucket = "orvano-t-" + Guid.NewGuid().ToString("N")[..20];
        await S3TestServer.CreateBucketAsync(bucket);
        var storage = await S3TestServer.SettingsAsync(bucket);
        using var target = new S3Target(Options.Create(new BackupsOptions
        {
            Target = BackupsOptions.S3Target,
            S3 = new BackupS3Options
            {
                Bucket = bucket,
                ServiceUrl = storage["Storage:S3:ServiceUrl"],
                AccessKeyId = S3TestServer.AccessKey,
                SecretAccessKey = S3TestServer.SecretKey,
            },
        }))
        {
            // Two parts of 5 MiB, the smallest S3 takes, then 10, 20 and 40 MiB.
            Plan = _ => new PartPlan(5 * MiB, Same: 2, Doubling: 1),
        };
        var id = BackupId.New();
        var sent = RandomNumberGenerator.GetBytes(size);

        await using (var writer = await target.BeginAsync(id, Cancel))
        {
            await using var file = await writer.CreateFileAsync("storage.tar.orvbk", size, Cancel);
            for (var offset = 0; offset < size; offset += 777_777)
            {
                await file.Stream.WriteAsync(sent.AsMemory(offset, Math.Min(777_777, size - offset)), Cancel);
            }

            await file.CompleteAsync(Cancel);
            await writer.WriteManifestAsync([1], Cancel);
        }

        using var back = new MemoryStream();
        await using (var stream = await target.OpenReadAsync(id, "storage.tar.orvbk", Cancel))
        {
            await stream.CopyToAsync(back, Cancel);
        }

        Assert.Equal(Convert.ToHexString(SHA256.HashData(sent)), Convert.ToHexString(SHA256.HashData(back.ToArray())));
        using var client = await S3TestServer.ClientAsync();
        var head = await client.GetObjectMetadataAsync(bucket, $"{id}/storage.tar.orvbk", Cancel);
        Assert.EndsWith($"-{parts}\"", head.ETag, StringComparison.Ordinal);
    }
}
