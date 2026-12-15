using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Secrets;

namespace Orvano.UnitTests;

/// <summary>
/// The backup file format of spec 0092 (AC-3), with no database: 1 MiB segments under a key per backup and file, each
/// bound to its place, so a change, a swap, a cut, a reorder or an unfinished file fails to open, and the manifest's MAC.
/// </summary>
public sealed class BackupCryptoUnitTests
{
    private const string File = "database.dump.orvbk";

    private static BackupKeys Keys(byte[]? master = null) =>
        new(new MasterKeyring(Options.Create(new SecretsOptions { MasterKey = Convert.ToBase64String(master ?? RandomNumberGenerator.GetBytes(32)) })));

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static async Task<byte[]> EncryptAsync(BackupKey key, byte[] plain, string fileName = File, bool finish = true)
    {
        using var output = new MemoryStream();
        await using (var encrypt = key.Encrypt(output, fileName))
        {
            // Odd sized writes, so segments are filled across calls.
            for (var offset = 0; offset < plain.Length; offset += 77_777)
            {
                await encrypt.WriteAsync(plain.AsMemory(offset, Math.Min(77_777, plain.Length - offset)), Cancel);
            }

            if (finish)
            {
                await encrypt.FinishAsync(Cancel);
            }
        }

        return output.ToArray();
    }

    private static async Task<byte[]> DecryptAsync(BackupKey key, byte[] cipher, string fileName = File)
    {
        await using var decrypt = key.Decrypt(new MemoryStream(cipher), fileName);
        using var plain = new MemoryStream();
        await decrypt.CopyToAsync(plain, Cancel);
        return plain.ToArray();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(BackupKey.SegmentSize)]
    [InlineData(BackupKey.SegmentSize + 1)]
    [InlineData(3 * BackupKey.SegmentSize - 5)]
    public async Task A_file_round_trips_at_every_segment_edge(int size)
    {
        var keys = Keys();
        using var key = keys.Create(Guid.NewGuid());
        var plain = RandomNumberGenerator.GetBytes(size);
        var cipher = await EncryptAsync(key, plain);
        using var opened = keys.Open(key.BackupId, key.MasterKeyId, key.WrappedKey);
        Assert.Equal(plain, await DecryptAsync(opened, cipher));
    }

    [Fact]
    public async Task A_changed_byte_a_cut_tail_or_an_unfinished_file_fails_to_open()
    {
        using var key = Keys().Create(Guid.NewGuid());
        var plain = RandomNumberGenerator.GetBytes(2 * BackupKey.SegmentSize + 10);
        var cipher = await EncryptAsync(key, plain);

        var changed = (byte[])cipher.Clone();
        changed[BackupKey.SegmentSize + 100] ^= 1;
        await Assert.ThrowsAnyAsync<CryptographicException>(() => DecryptAsync(key, changed));

        // Drop the last (short) segment: what is left is whole segments, none of them marked last.
        var cut = cipher[..^(10 + BackupKey.TagSize)];
        await Assert.ThrowsAnyAsync<CryptographicException>(() => DecryptAsync(key, cut));

        var unfinished = await EncryptAsync(key, plain, finish: false);
        await Assert.ThrowsAnyAsync<CryptographicException>(() => DecryptAsync(key, unfinished));
    }

    [Fact]
    public async Task A_file_opens_only_under_its_own_name_and_backup()
    {
        var keys = Keys();
        using var key = keys.Create(Guid.NewGuid());
        var cipher = await EncryptAsync(key, RandomNumberGenerator.GetBytes(1000));
        await Assert.ThrowsAnyAsync<CryptographicException>(() => DecryptAsync(key, cipher, "storage.tar.orvbk"));

        // The data key is wrapped for its backup ID: another ID does not open it.
        Assert.ThrowsAny<CryptographicException>(() => keys.Open(Guid.NewGuid(), key.MasterKeyId, key.WrappedKey));
    }

    [Fact]
    public void A_backup_needs_its_own_master_key()
    {
        using var key = Keys().Create(Guid.NewGuid());
        Assert.Throws<BackupKeyMissingException>(() => Keys().Open(key.BackupId, key.MasterKeyId, key.WrappedKey));
    }

    [Fact]
    public void The_manifest_mac_covers_every_byte()
    {
        using var key = Keys().Create(Guid.NewGuid());
        var manifest = "{\"id\":\"bkp_1\",\"skipped\":0}"u8.ToArray();
        var mac = key.Mac(manifest);
        Assert.True(key.VerifyMac(manifest, mac));
        manifest[^2] = (byte)'1';
        Assert.False(key.VerifyMac(manifest, mac));
    }
}
