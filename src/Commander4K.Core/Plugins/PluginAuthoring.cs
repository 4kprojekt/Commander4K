using System.Text;
using Commander4K.PluginSdk;

namespace Commander4K.Core.Plugins;

/// <summary>One file of a plugin. When <paramref name="Bytes"/> is set the file is binary: written as-is and <paramref name="Content"/> is empty.</summary>
public sealed record GeneratedFile(string Path, string Content, byte[]? Bytes = null);

/// <summary>Size limits for a set of plugin files.</summary>
public sealed record PluginLimits(int MaxFiles, long MaxFileBytes, long MaxTotalBytes)
{
    /// <summary>Files sent in one MCP call, or a catalog download.</summary>
    public static readonly PluginLimits Answer = new(30, 1024 * 1024, 30L * 1024 * 1024);

    /// <summary>A plugin folder with assets (e.g. a bundled PDF viewer).</summary>
    public static readonly PluginLimits Folder = new(500, 8L * 1024 * 1024, 64L * 1024 * 1024);
}

/// <summary>A parsed and validated plugin, ready to be written to the plugins folder.</summary>
public sealed record PluginDraft(PluginManifest Manifest, IReadOnlyList<GeneratedFile> Files, string TargetFolder, bool TargetExists);

/// <summary>
/// Plugin files from an MCP client or the official catalog: reads a plugin folder, validates the manifest in a staging
/// folder before anything lands in <c>plugins/</c>, and installs it. Installed plugins stay disabled until the user
/// approves their permissions, like any other plugin.
/// </summary>
public static class PluginAuthoring
{
    public const int MaxFiles = 30;
    public const int MaxFileBytes = 1024 * 1024;

    /// <summary>SDK client file names per runtime; added from the app's copy when the plugin refers to one but omits it.</summary>
    public static readonly IReadOnlyDictionary<string, string> SdkClients = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["python"] = "c4k.py",
        ["node"] = "c4k.js",
        ["powershell"] = "c4k.ps1",
    };

    /// <summary>
    /// Validates the files in a staging folder (paths, sizes, manifest) and returns where they would go. Throws
    /// <see cref="InvalidOperationException"/> with a readable reason.
    /// </summary>
    public static PluginDraft Prepare(IReadOnlyList<GeneratedFile> files, string pluginsRoot, Func<string, string?> sdkClient, PluginLimits? limits = null)
    {
        limits ??= PluginLimits.Answer;
        if (files.Count == 0)
        {
            throw new InvalidOperationException("No files found. Each file needs a line \"File: <path>\" followed by a code block.");
        }

        if (files.Count > limits.MaxFiles)
        {
            throw new InvalidOperationException($"Too many files ({files.Count}, at most {limits.MaxFiles}).");
        }

        long total = 0;
        foreach (var file in files)
        {
            if (!IsSafeRelativePath(file.Path))
            {
                throw new InvalidOperationException($"Unsafe file path \"{file.Path}\": only relative paths inside the plugin folder are allowed.");
            }

            var size = file.Bytes?.Length ?? Encoding.UTF8.GetByteCount(file.Content);
            if (size > limits.MaxFileBytes)
            {
                throw new InvalidOperationException($"\"{file.Path}\" is larger than {limits.MaxFileBytes / (1024 * 1024)} MB.");
            }

            total += size;
        }

        if (total > limits.MaxTotalBytes)
        {
            throw new InvalidOperationException($"The files are larger than {limits.MaxTotalBytes / (1024 * 1024)} MB in total.");
        }

        // "Plugin.json" works on Windows only: the manifest is always written under the name the app looks for.
        files = [.. files.Select(f => f with { Path = Normalize(f.Path) })
            .Select(f => string.Equals(f.Path, ManifestReader.FileName, StringComparison.OrdinalIgnoreCase) ? f with { Path = ManifestReader.FileName } : f)];
        switch (files.Count(f => f.Path == ManifestReader.FileName))
        {
            case 0:
                throw new InvalidOperationException("There is no plugin.json in the plugin folder's root.");
            case > 1:
                throw new InvalidOperationException("There is more than one plugin.json in the plugin folder's root.");
        }

        var staging = Path.Combine(Path.GetTempPath(), "c4k-plugin-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(staging);
            foreach (var file in files)
            {
                WriteFile(Path.Combine(staging, file.Path), file);
            }

            var result = new List<GeneratedFile>(files);
            var discovered = ManifestReader.Read(staging);
            if (discovered.Manifest is { Runtime.Type: { } runtime } && SdkClients.TryGetValue(runtime, out var client)
                && !result.Any(f => string.Equals(f.Path, client, StringComparison.OrdinalIgnoreCase))
                && result.Any(f => f.Bytes is null && f.Content.Contains(Path.GetFileNameWithoutExtension(client), StringComparison.Ordinal))
                && sdkClient(runtime) is { } sdk)
            {
                File.WriteAllText(Path.Combine(staging, client), sdk);
                result.Add(new GeneratedFile(client, sdk));
                discovered = ManifestReader.Read(staging);
            }

            if (discovered.Manifest is null || discovered.Errors.Count > 0)
            {
                throw new InvalidOperationException("plugin.json is not valid: " + string.Join(" ", discovered.Errors));
            }

            var target = Path.Combine(pluginsRoot, discovered.Manifest.Id);
            return new PluginDraft(discovered.Manifest, result, target, Directory.Exists(target));
        }
        finally
        {
            try
            {
                Directory.Delete(staging, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    /// <summary>
    /// Writes the draft; an existing folder of the same plugin is replaced only with <paramref name="overwrite"/>. When it
    /// fails, the installed version is still there (see <see cref="PluginFolderSwap"/>).
    /// </summary>
    public static void Install(PluginDraft draft, bool overwrite) => Install(draft, overwrite, PluginFolderOperations.Default);

    internal static void Install(PluginDraft draft, bool overwrite, PluginFolderOperations operations) =>
        PluginFolderSwap.Replace(draft.TargetFolder, overwrite, folder =>
        {
            foreach (var file in draft.Files)
            {
                WriteFile(Path.Combine(folder, file.Path), file);
            }

            // Checked on what was really written, while the installed version is still in its place.
            var written = ManifestReader.Read(folder);
            if (!written.IsValid || written.Manifest!.Id != draft.Manifest.Id)
            {
                throw new InvalidOperationException("The written files are not a valid plugin: " + string.Join(" ", written.Errors));
            }
        }, operations);

    /// <summary>
    /// Installs over any earlier version once the user agreed. New code never inherits a consent; when the install fails,
    /// the old code is still the installed one and keeps the consent it had. The version check, the files and the consent
    /// change under one lock: another install of the plugin comes before all of it or after all of it.
    /// </summary>
    /// <param name="approve">The user's answer is also the consent to this draft's permissions.</param>
    /// <param name="noDowngradeIn">The plugin folders to check for a newer installed version (it may have arrived while
    /// the dialog was open); <c>null</c> = any version may be replaced.</param>
    /// <returns>Whether the installed code has the user's consent.</returns>
    /// <exception cref="InvalidOperationException">A newer version is installed.</exception>
    public static bool InstallWithConsent(PluginDraft draft, PluginApprovalStore approvals, bool approve, IReadOnlyList<string>? noDowngradeIn) =>
        InstallWithConsent(draft, approvals, approve, noDowngradeIn, PluginFolderOperations.Default);

    internal static bool InstallWithConsent(PluginDraft draft, PluginApprovalStore approvals, bool approve, IReadOnlyList<string>? noDowngradeIn, PluginFolderOperations operations)
    {
        var manifest = draft.Manifest;
        lock (PluginFolderSwap.Gate)
        {
            if (noDowngradeIn is not null
                && PluginCatalogService.DowngradeRefusal(manifest.Id, manifest.Name, manifest.Version, ManifestReader.Discover(noDowngradeIn)) is { } refusal)
            {
                throw new InvalidOperationException(refusal);
            }

            var before = approvals.Get(manifest.Id);
            var suspended = approvals.Disable(manifest.Id);
            try
            {
                Install(draft, overwrite: true, operations);
            }
            catch when (before is not null && suspended is not null)
            {
                try
                {
                    approvals.Restore(manifest.Id, before, suspended);
                }
                catch (Exception ex) when (IsFileError(ex))
                {
                    // The install's own failure is the one to report; at worst the user approves the old version again.
                }

                throw;
            }

            if (!approve)
            {
                // An answer given meanwhile (plugin manager, MCP) was about the code that has just been replaced.
                if (approvals.Get(manifest.Id) is { Enabled: true })
                {
                    approvals.Disable(manifest.Id);
                }

                return false;
            }

            try
            {
                approvals.Approve(manifest);
                return true;
            }
            catch (Exception ex) when (IsFileError(ex))
            {
                return false; // Installed, but the consent could not be saved: it waits in the plugin manager.
            }
        }
    }

    private static bool IsFileError(Exception ex) => ex is IOException or UnauthorizedAccessException;

    private static void WriteFile(string path, GeneratedFile file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (file.Bytes is { } bytes)
        {
            File.WriteAllBytes(path, bytes);
        }
        else
        {
            File.WriteAllText(path, file.Content);
        }
    }

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".json", ".js", ".mjs", ".cjs", ".ts", ".py", ".ps1", ".psm1", ".md", ".txt", ".html", ".css", ".csv", ".xml", ".yml", ".yaml", ".svg",
    };

    /// <summary>
    /// Reads a local plugin folder: known text extensions as UTF-8 text (when valid and free of NUL), everything else as
    /// bytes. Skips <c>.git</c>, <c>__pycache__</c>, <c>node_modules/.cache</c> and links. Blocking; throws
    /// <see cref="InvalidOperationException"/> when a limit is exceeded.
    /// </summary>
    public static IReadOnlyList<GeneratedFile> FromFolder(string folder, PluginLimits limits, CancellationToken ct = default)
    {
        var result = new List<GeneratedFile>();
        long total = 0;
        var strict = new UTF8Encoding(false, throwOnInvalidBytes: true);
        var pending = new Stack<string>();
        pending.Push(folder);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    continue;
                }

                if (entry is DirectoryInfo sub)
                {
                    var rel = Path.GetRelativePath(folder, sub.FullName).Replace('\\', '/');
                    if (sub.Name.Equals(".git", StringComparison.OrdinalIgnoreCase) || sub.Name == "__pycache__"
                        || rel.Equals("node_modules/.cache", StringComparison.OrdinalIgnoreCase)
                        || rel.EndsWith("/node_modules/.cache", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    pending.Push(sub.FullName);
                    continue;
                }

                if (entry.Name.Equals(".git", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var info = (FileInfo)entry;
                var relative = Path.GetRelativePath(folder, info.FullName);
                if (result.Count + 1 > limits.MaxFiles)
                {
                    throw new InvalidOperationException($"Too many files (more than {limits.MaxFiles}).");
                }

                if (info.Length > limits.MaxFileBytes)
                {
                    throw new InvalidOperationException($"\"{relative}\" is larger than {limits.MaxFileBytes / (1024 * 1024)} MB.");
                }

                total += info.Length;
                if (total > limits.MaxTotalBytes)
                {
                    throw new InvalidOperationException($"The files are larger than {limits.MaxTotalBytes / (1024 * 1024)} MB in total.");
                }

                var bytes = File.ReadAllBytes(info.FullName);
                if (LintedExtensions.Contains(info.Extension))
                {
                    // Code the lint must see: never binary, whatever its encoding.
                    result.Add(new GeneratedFile(relative, DecodeLeniently(bytes)));
                }
                else if (TextExtensions.Contains(info.Extension) && Array.IndexOf(bytes, (byte)0) < 0 && TryDecode(strict, bytes) is { } text)
                {
                    result.Add(new GeneratedFile(relative, text));
                }
                else
                {
                    result.Add(new GeneratedFile(relative, string.Empty, bytes));
                }
            }
        }

        return result;
    }

    private static readonly HashSet<string> LintedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".py", ".js", ".mjs", ".cjs", ".ts", ".ps1", ".psm1",
    };

    /// <summary>Honours a UTF-8 / UTF-16 BOM, otherwise UTF-8 with replacement characters.</summary>
    private static string DecodeLeniently(byte[] b) => b switch
    {
        [0xEF, 0xBB, 0xBF, ..] => Encoding.UTF8.GetString(b, 3, b.Length - 3),
        [0xFF, 0xFE, ..] => Encoding.Unicode.GetString(b, 2, b.Length - 2),
        [0xFE, 0xFF, ..] => Encoding.BigEndianUnicode.GetString(b, 2, b.Length - 2),
        _ => Encoding.UTF8.GetString(b),
    };

    private static string? TryDecode(UTF8Encoding strict, byte[] bytes)
    {
        try
        {
            return strict.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    public static bool IsSafeRelativePath(string path)
    {
        var normalized = Normalize(path);
        return normalized.Length is > 0 and < 200
            && !path.EndsWith(' ')
            && !Path.IsPathRooted(normalized)
            && !normalized.Contains(':')
            && normalized.Split(Path.DirectorySeparatorChar).All(IsSafeSegment);
    }

    /// <summary>The segments of a relative path, normalised exactly as <see cref="IsSafeRelativePath"/> does.</summary>
    public static string[] SplitRelativePath(string path) => Normalize(path).Split(Path.DirectorySeparatorChar);

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private static bool IsSafeSegment(string part)
    {
        if (part.Length == 0 || part is "." or ".." || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || part[^1] is '.' or ' ')
        {
            return false;
        }

        var dot = part.IndexOf('.');
        return !ReservedDeviceNames.Contains((dot < 0 ? part : part[..dot]).TrimEnd());
    }

    /// <summary>Platform separators, without a leading <c>./</c>; <c>..</c> and rooted paths are left for <see cref="IsSafeRelativePath"/> to reject.</summary>
    private static string Normalize(string path)
    {
        var normalized = path.Trim().Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        return normalized.Replace('/', Path.DirectorySeparatorChar);
    }
}
