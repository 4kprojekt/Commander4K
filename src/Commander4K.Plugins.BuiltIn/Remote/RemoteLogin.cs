namespace Commander4K.Plugins.BuiltIn.Remote;

/// <summary>
/// How to sign in to an SFTP/FTP server: a password, a private key file (with an optional passphrase), or both (the
/// server picks). Without either, SFTP tries the user's default keys in <c>~/.ssh</c>, like the <c>ssh</c> client.
/// </summary>
public sealed record RemoteLogin(string UserName, string? Password = null, string? PrivateKeyFile = null, string? Passphrase = null)
{
    /// <summary>
    /// Key files that exist for the current user, in the order <c>ssh</c> tries them: the <c>IdentityFile</c>s of
    /// <paramref name="host"/> in <c>~/.ssh/config</c>, then the default OpenSSH names.
    /// </summary>
    public static IReadOnlyList<string> DefaultKeyFiles(string? host = null)
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
        var standard = new[] { "id_ed25519", "id_ecdsa", "id_rsa" }.Select(name => Path.Combine(folder, name)).Where(File.Exists);
        return [.. (host is null ? [] : SshConfig.For(host).IdentityFiles).Concat(standard).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>The user to sign in as when the path names none: <c>User</c> from <c>~/.ssh/config</c>, else the Windows user.</summary>
    public static string DefaultUser(string host) => SshConfig.For(host).User ?? Environment.UserName;

    /// <summary>Expands a leading <c>~</c> to the user's home folder and normalizes directory separators; passes everything else through.</summary>
    public static string? ExpandKeyPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var trimmed = path.Trim();
        if (trimmed == "~")
        {
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        if (trimmed.StartsWith("~/", StringComparison.Ordinal) || trimmed.StartsWith(@"~\", StringComparison.Ordinal))
        {
            var rest = trimmed[2..].Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), rest);
        }

        return trimmed;
    }

    public static bool SameKeyPath(string? left, string? right)
    {
        var a = ExpandKeyPath(left);
        var b = ExpandKeyPath(right);
        return string.Equals(a, b, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }
}
