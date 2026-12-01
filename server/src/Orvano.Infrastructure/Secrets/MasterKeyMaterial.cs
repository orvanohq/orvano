using System.Security.Cryptography;
using System.Text;

namespace Orvano.Infrastructure.Secrets;

/// <summary>
/// The master keys read from the settings (spec 0009, "Parsing"): the current key and the previous keys, each 32 bytes
/// in a pinned array. Both <see cref="SecretsOptionsValidator"/> and <see cref="MasterKeyring"/> load through here, so a
/// file is read the same way twice. No message ever shows a key or part of one.
/// </summary>
internal sealed class MasterKeyMaterial : IDisposable
{
    public const int KeyLength = 32;
    public const int MaxPreviousKeys = 8;

    private const string Hint = "Make one with: openssl rand -base64 32";

    private MasterKeyMaterial(byte[] current, IReadOnlyList<byte[]> previous)
    {
        Current = current;
        Previous = previous;
    }

    /// <summary>The current master key.</summary>
    public byte[] Current { get; }

    /// <summary>The previous master keys, one per ID, in the order given.</summary>
    public IReadOnlyList<byte[]> Previous { get; }

    /// <summary>The master key ID: 8 bytes of HKDF-SHA256 over the key, as 16 lowercase hex characters. Not secret.</summary>
    public static string IdOf(ReadOnlySpan<byte> key)
    {
        Span<byte> id = stackalloc byte[8];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, key, id, [], "orvano/secrets/master-key-id/v1"u8);
        return Convert.ToHexStringLower(id);
    }

    /// <summary>Loads and checks the keys. On failure, <paramref name="error"/> names the setting (and a file's path) only.</summary>
    public static bool TryLoad(SecretsOptions options, out MasterKeyMaterial? material, out string? error)
    {
        ArgumentNullException.ThrowIfNull(options);
        material = null;

        var hasKey = !string.IsNullOrWhiteSpace(options.MasterKey);
        var hasFile = !string.IsNullOrWhiteSpace(options.MasterKeyFile);
        if (!hasKey && !hasFile)
        {
            error = $"The setting Secrets:MasterKey is missing. Set ORVANO_MASTER_KEY (Secrets__MasterKey) to a master key, or Secrets:MasterKeyFile to a file holding one. {Hint}";
            return false;
        }

        if (hasKey && hasFile)
        {
            error = "Both Secrets:MasterKey and Secrets:MasterKeyFile are set. Set only one of them.";
            return false;
        }

        string text;
        string setting;
        if (hasKey)
        {
            text = options.MasterKey!;
            setting = "Secrets:MasterKey";
        }
        else
        {
            setting = $"Secrets:MasterKeyFile ({options.MasterKeyFile})";
            if (!TryReadFile(options.MasterKeyFile!, "Secrets:MasterKeyFile", out text, out error))
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                error = $"The file at Secrets:MasterKeyFile ({options.MasterKeyFile}) is empty. {Hint}";
                return false;
            }
        }

        if (!TryDecode(text, setting, out var current, out error))
        {
            return false;
        }

        var previous = new List<byte[]>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var currentId = IdOf(current);
        try
        {
            var items = new List<(string Text, string Setting)>();
            if (!string.IsNullOrWhiteSpace(options.PreviousMasterKeys))
            {
                items.AddRange(options.PreviousMasterKeys.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                    .Select(item => (item, "Secrets:PreviousMasterKeys")));
            }

            if (!string.IsNullOrWhiteSpace(options.PreviousMasterKeysFile))
            {
                if (!TryReadFile(options.PreviousMasterKeysFile, "Secrets:PreviousMasterKeysFile", out var lines, out error))
                {
                    Zero(current, previous);
                    return false;
                }

                items.AddRange(lines.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                    .Select(line => (line, $"Secrets:PreviousMasterKeysFile ({options.PreviousMasterKeysFile})")));
            }

            foreach (var (item, itemSetting) in items)
            {
                if (!TryDecode(item, itemSetting, out var key, out error))
                {
                    Zero(current, previous);
                    return false;
                }

                var id = IdOf(key);
                if (id == currentId)
                {
                    CryptographicOperations.ZeroMemory(key);
                    Zero(current, previous);
                    error = $"A key in {itemSetting} is the current master key (ID {id}). A previous key must be an old key; remove it from the previous keys.";
                    return false;
                }

                if (!seen.Add(id))
                {
                    CryptographicOperations.ZeroMemory(key);
                    continue;
                }

                previous.Add(key);
            }
        }
        catch
        {
            Zero(current, previous);
            throw;
        }

        if (previous.Count > MaxPreviousKeys)
        {
            Zero(current, previous);
            error = $"The settings Secrets:PreviousMasterKeys and Secrets:PreviousMasterKeysFile give {previous.Count} previous master keys. At most {MaxPreviousKeys} are allowed.";
            return false;
        }

        material = new MasterKeyMaterial(current, previous);
        error = null;
        return true;
    }

    public void Dispose() => Zero(Current, Previous);

    private static bool TryReadFile(string path, string setting, out string text, out string? error)
    {
        try
        {
            text = File.ReadAllText(path, Encoding.UTF8);
            error = null;
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            text = "";
            error = exception is FileNotFoundException or DirectoryNotFoundException
                ? $"The file at {setting} ({path}) does not exist."
                : $"The file at {setting} ({path}) cannot be read: {exception.GetType().Name}.";
            return false;
        }
    }

    private static bool TryDecode(string text, string setting, out byte[] key, out string? error)
    {
        key = GC.AllocateArray<byte>(KeyLength, pinned: true);
        var trimmed = text.Trim();

        // Base64 of 32 bytes is exactly 44 characters; a longer text could still decode to 32 bytes only with junk.
        Span<byte> buffer = stackalloc byte[48];
        if (trimmed.Length != 44 || !Convert.TryFromBase64String(trimmed, buffer, out var written) || written != KeyLength)
        {
            CryptographicOperations.ZeroMemory(buffer);
            error = $"The setting {setting} is not base64 of exactly 32 bytes. {Hint}";
            return false;
        }

        buffer[..KeyLength].CopyTo(key);
        CryptographicOperations.ZeroMemory(buffer);
        if (key.AsSpan().IndexOfAnyExcept(key[0]) < 0)
        {
            CryptographicOperations.ZeroMemory(key);
            error = $"The setting {setting} is not a random key: its 32 bytes are all equal. {Hint}";
            return false;
        }

        error = null;
        return true;
    }

    private static void Zero(byte[] current, IEnumerable<byte[]> previous)
    {
        CryptographicOperations.ZeroMemory(current);
        foreach (var key in previous)
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }
}
