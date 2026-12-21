using System.Security.Cryptography;
using System.Text;

namespace Commander4K.Core.Security;

/// <summary>
/// Secrets stored in configuration files (AI keys, connection passwords, key passphrases): encrypted with Windows
/// DPAPI on Windows (<c>dpapi:</c>) or AES-256-GCM with a per-user key on Unix (<c>aes256:</c>), so the files are
/// useless on another account or machine. Text without a known prefix is returned as is, so a value typed into the
/// JSON by hand still works.
/// </summary>
public static class SecretProtector
{
    private const string DpapiPrefix = "dpapi:";
    private const string AesPrefix = "aes256:";
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int KeySize = 32;
    private static readonly byte[] Entropy = "Commander4K.ai"u8.ToArray();
    private static readonly Lock KeyGate = new();
    private static byte[]? s_unixKey;

    public static string Protect(string secret)
    {
        var plain = Encoding.UTF8.GetBytes(secret);
        if (OperatingSystem.IsWindows())
        {
            return DpapiPrefix + Convert.ToBase64String(ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser));
        }

        var key = GetOrCreateUnixKey();
        var output = new byte[NonceSize + TagSize + plain.Length];
        var nonce = output.AsSpan(0, NonceSize);
        var tag = output.AsSpan(NonceSize, TagSize);
        var cipher = output.AsSpan(NonceSize + TagSize);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(nonce, plain, cipher, tag, Entropy);
        return AesPrefix + Convert.ToBase64String(output);
    }

    /// <summary>The plain secret, or <c>null</c> when it was encrypted by another user, machine, or OS (or is damaged).</summary>
    public static string? Unprotect(string? stored)
    {
        if (string.IsNullOrEmpty(stored))
        {
            return stored;
        }

        if (stored.StartsWith(DpapiPrefix, StringComparison.Ordinal))
        {
            if (!OperatingSystem.IsWindows())
            {
                return null;
            }

            try
            {
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored[DpapiPrefix.Length..]), Entropy, DataProtectionScope.CurrentUser));
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException)
            {
                return null;
            }
        }

        if (stored.StartsWith(AesPrefix, StringComparison.Ordinal))
        {
            if (OperatingSystem.IsWindows())
            {
                return null;
            }

            try
            {
                var blob = Convert.FromBase64String(stored[AesPrefix.Length..]);
                if (blob.Length < NonceSize + TagSize)
                {
                    return null;
                }

                var key = LoadUnixKey();
                if (key is null)
                {
                    return null;
                }

                var plain = new byte[blob.Length - NonceSize - TagSize];
                using var aes = new AesGcm(key, TagSize);
                aes.Decrypt(blob.AsSpan(0, NonceSize), blob.AsSpan(NonceSize + TagSize), blob.AsSpan(NonceSize, TagSize), plain, Entropy);
                return Encoding.UTF8.GetString(plain);
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException or IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        return stored;
    }

    private static string UnixKeyPath()
    {
        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(baseDir))
        {
            baseDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        return Path.Combine(baseDir, "Commander4K", ".secret.key");
    }

    private static byte[]? LoadUnixKey()
    {
        lock (KeyGate)
        {
            if (s_unixKey is not null)
            {
                return s_unixKey;
            }

            var path = UnixKeyPath();
            if (!File.Exists(path))
            {
                return null;
            }

            var bytes = File.ReadAllBytes(path);
            if (bytes.Length != KeySize)
            {
                return null;
            }

            s_unixKey = bytes;
            return bytes;
        }
    }

    private static byte[] GetOrCreateUnixKey()
    {
        lock (KeyGate)
        {
            if (LoadUnixKey() is { } existing)
            {
                return existing;
            }

            var path = UnixKeyPath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var key = RandomNumberGenerator.GetBytes(KeySize);
            try
            {
                var options = new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                };
                if (!OperatingSystem.IsWindows())
                {
                    options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                }

                using var stream = new FileStream(path, options);
                stream.Write(key);
                s_unixKey = key;
                return key;
            }
            catch (IOException) when (File.Exists(path))
            {
                return LoadUnixKey() ?? key;
            }
        }
    }
}
