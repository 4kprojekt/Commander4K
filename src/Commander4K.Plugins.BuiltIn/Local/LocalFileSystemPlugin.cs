using System.Runtime.CompilerServices;
using Commander4K.Core.Localization;
using Commander4K.PluginSdk;

namespace Commander4K.Plugins.BuiltIn.Local;

/// <summary>
/// Local disks. <c>C:\...</c> paths are served directly; <c>local://</c> is the virtual root listing the drives.
/// </summary>
public sealed class LocalFileSystemPlugin : IVfsProviderPlugin, IVfsStagedWriter, IVfsChangeNotifier, IVfsTreeListing
{
    public const string RootPath = "local://";

    private const int CancellationCheckInterval = 1024;

    public string Id => "builtin.local";

    public string DisplayName => "Local disks";

    public PluginManifest Manifest { get; } = BuiltInManifest.Create("builtin.local", Loc.T("Dyski lokalne"), Loc.T("Przeglądanie i operacje na dyskach lokalnych."), PluginPermissions.FileRead, PluginPermissions.FileWrite);

    public IReadOnlyList<string> Schemes { get; } = [VfsPath.FileScheme, "local"];

    public VfsCapabilities Capabilities => VfsCapabilities.Read | VfsCapabilities.Write | VfsCapabilities.CreateDirectory
        | VfsCapabilities.Delete | VfsCapabilities.Move | VfsCapabilities.Watch;

    /// <summary>
    /// Network part of "This PC": the network neighbourhood's root (saved connections, Windows network locations, LAN
    /// hosts streamed as they are discovered). Set by the app, which owns both providers; <c>null</c> = drives and folders only.
    /// </summary>
    public Func<CancellationToken, IAsyncEnumerable<VfsEntry>>? NetworkEntries { get; set; }

    public async IAsyncEnumerable<VfsEntry> EnumerateAsync(string path, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var local = ToLocalPath(path);
        if (local is null)
        {
            // "This PC": drives and well-known folders at once, then the network as it answers (in the background).
            foreach (var drive in EnumerateDrives())
            {
                yield return drive;
            }

            foreach (var folder in KnownFolders.Enumerate())
            {
                yield return folder;
            }

            if (NetworkEntries is { } network)
            {
                // Share kind: first in the network group (shares sort before hosts), with the network icon.
                yield return new VfsEntry(Loc.T("Sieć"), "net://", VfsEntryKind.Share, Description: Loc.T("Hosty LAN i zapisane połączenia Remote: SMB, SFTP/FTP"));
                await foreach (var entry in network(cancellationToken).ConfigureAwait(false))
                {
                    yield return entry;
                }
            }

            yield break;
        }

        var count = 0;
        foreach (var entry in FileSystemListing.Enumerate(local))
        {
            if (++count % CancellationCheckInterval == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            yield return entry;
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    public async IAsyncEnumerable<VfsEntry> EnumerateForWalkAsync(string path, Action inaccessible, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (ToLocalPath(path) is not { } local)
        {
            yield break; // "This PC" is not part of any folder's size.
        }

        var count = 0;
        foreach (var entry in FileSystemListing.EnumerateForWalk(local, inaccessible))
        {
            if (++count % CancellationCheckInterval == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            yield return entry;
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    public ValueTask<VfsEntry?> GetEntryAsync(string path, CancellationToken cancellationToken)
    {
        var local = ToLocalPath(path);
        if (local is null)
        {
            return ValueTask.FromResult<VfsEntry?>(new VfsEntry(DisplayName, RootPath, VfsEntryKind.Directory));
        }

        FileSystemInfo info = Directory.Exists(local) ? new DirectoryInfo(local) : new FileInfo(local);
        return ValueTask.FromResult<VfsEntry?>(info.Exists ? FileSystemListing.ToEntry(info) : null);
    }

    public string? GetParentPath(string path)
    {
        var local = ToLocalPath(path);
        if (local is null)
        {
            return null;
        }

        var trimmed = local.Length > 1 ? Path.TrimEndingDirectorySeparator(local) : local;
        return Path.GetDirectoryName(trimmed) ?? RootPath;
    }

    public string Combine(string directoryPath, string name)
    {
        var local = ToLocalPath(directoryPath);
        return local is null ? name : Path.Join(local, name);
    }

    public ValueTask<Stream> OpenReadAsync(string path, CancellationToken cancellationToken) =>
        ValueTask.FromResult<Stream>(new FileStream(RequireLocal(path), new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.ReadWrite | FileShare.Delete,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
            BufferSize = 0,
        }));

    public ValueTask<Stream> OpenWriteAsync(string path, bool overwrite, CancellationToken cancellationToken) =>
        ValueTask.FromResult<Stream>(new FileStream(RequireLocal(path), new FileStreamOptions
        {
            Mode = overwrite ? FileMode.Create : FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
            BufferSize = 0,
        }));

    public ValueTask<VfsStagedWrite> BeginWriteAsync(string path, bool overwrite, CancellationToken cancellationToken) =>
        ValueTask.FromResult<VfsStagedWrite>(LocalStagedWrite.Begin(RequireLocal(path), overwrite));

    public ValueTask CreateDirectoryAsync(string path, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(RequireLocal(path));
        return ValueTask.CompletedTask;
    }

    public ValueTask DeleteAsync(string path, bool recursive, CancellationToken cancellationToken)
    {
        var local = RequireLocal(path);
        if (Directory.Exists(local))
        {
            Directory.Delete(local, recursive);
        }
        else
        {
            File.Delete(local);
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask MoveAsync(string sourcePath, string destinationPath, bool overwrite, CancellationToken cancellationToken) =>
        LocalStagedWrite.MoveAsync(RequireLocal(sourcePath), RequireLocal(destinationPath), overwrite, cancellationToken);

    /// <remarks>The drive list (<c>local://</c>) has nothing to watch: an empty subscription, not an error (panels start there).</remarks>
    public IDisposable Watch(string directoryPath, Action changed) =>
        ToLocalPath(directoryPath) is { } local ? FileSystemListing.Watch(local, changed) : NoWatch.Instance;

    /// <summary>Returns the local OS path, or <c>null</c> for the virtual drive list.</summary>
    public static string? ToLocalPath(string path)
    {
        var stripped = VfsPath.StripScheme(path);
        var hadScheme = !ReferenceEquals(stripped, path);
        if (stripped.Length == 0)
        {
            return null;
        }

        if (OperatingSystem.IsWindows())
        {
            if (hadScheme)
            {
                // file:///C:/dir and local://C:\dir both reach here.
                stripped = stripped.TrimStart('/').Replace('/', '\\');
            }

            if (stripped.Length == 0)
            {
                return null;
            }

            // "C:" alone means the drive's current directory to Win32; we always mean its root.
            return stripped.Length == 2 && stripped[1] == ':' ? stripped + "\\" : stripped;
        }

        if (hadScheme)
        {
            // file:///home/user -> /home/user; local:/// -> /; local://home -> /home.
            stripped = "/" + stripped.TrimStart('/');
        }

        return stripped;
    }

    private static string RequireLocal(string path) =>
        ToLocalPath(path) ?? throw new NotSupportedException("The drive list is virtual.");

    private static IEnumerable<VfsEntry> EnumerateDrives()
    {
        foreach (var drive in DriveInfo.GetDrives())
        {
            if (!OperatingSystem.IsWindows() && drive.Name != "/" && IsLinuxPseudoMount(drive))
            {
                continue;
            }

            string? description;
            long size = -1;
            try
            {
                // IsReady on a disconnected mapped drive can stall; we are on a background producer, so that is fine.
                if (drive.IsReady)
                {
                    size = drive.TotalSize;
                    var label = string.IsNullOrEmpty(drive.VolumeLabel) || drive.VolumeLabel == drive.Name
                        ? DescribeType(drive.DriveType)
                        : drive.VolumeLabel;
                    description = Loc.T("{0} — wolne {1}", label, FormatBytes(drive.AvailableFreeSpace));
                }
                else
                {
                    description = DescribeType(drive.DriveType);
                }
            }
            catch (IOException)
            {
                description = DescribeType(drive.DriveType);
            }
            catch (UnauthorizedAccessException)
            {
                description = DescribeType(drive.DriveType);
            }

            var displayName = drive.Name == "/" ? "/" : drive.Name.TrimEnd('\\', '/');
            yield return new VfsEntry(displayName, drive.Name, VfsEntryKind.Drive, size, Description: description);
        }
    }

    private static bool IsLinuxPseudoMount(DriveInfo drive)
    {
        if (drive.Name.StartsWith("/proc", StringComparison.Ordinal)
            || drive.Name.StartsWith("/sys", StringComparison.Ordinal)
            || drive.Name.StartsWith("/dev", StringComparison.Ordinal)
            || drive.Name.StartsWith("/run", StringComparison.Ordinal)
            || drive.Name.StartsWith("/snap/", StringComparison.Ordinal))
        {
            return true;
        }

        try
        {
            return drive.DriveType is DriveType.Ram or DriveType.Unknown or DriveType.NoRootDirectory
                || !drive.IsReady
                || drive.TotalSize <= 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    internal sealed class NoWatch : IDisposable
    {
        public static readonly NoWatch Instance = new();

        public void Dispose()
        {
        }
    }

    private static string DescribeType(DriveType type) => type switch
    {
        DriveType.Fixed => Loc.T("Dysk lokalny"),
        DriveType.Removable => Loc.T("Dysk wymienny"),
        DriveType.Network => Loc.T("Dysk sieciowy"),
        DriveType.CDRom => Loc.T("Napęd optyczny"),
        DriveType.Ram => "RAM-dysk",
        _ => Loc.T("Dysk"),
    };

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return $"{value:0.#} {units[unit]}";
    }
}
