using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Commander4K.Core.Localization;
using Commander4K.PluginSdk;
using Commander4K.Plugins.BuiltIn.Interop;

namespace Commander4K.Plugins.BuiltIn.Local;

/// <summary>
/// Writes on disks and shares: the content goes to a temporary file in the target's folder (so the same volume) and a
/// rename puts it in place. Shared by the local and SMB providers, with the replacing move.
/// </summary>
internal sealed class LocalStagedWrite : VfsStagedWrite
{
    private const int SwapAttempts = 5;

    private readonly string _target;
    private readonly string _staging;
    private readonly bool _overwrite;
    private readonly FileStream _stream;
    private bool _swapped;

    private LocalStagedWrite(string target, string staging, bool overwrite, FileStream stream)
    {
        _target = target;
        _staging = staging;
        _overwrite = overwrite;
        _stream = stream;
    }

    public override Stream Stream => _stream;

    public override bool IsAtomic => true;

    public static LocalStagedWrite Begin(string path, bool overwrite)
    {
        var target = path;
        var info = new FileInfo(path);
        if (Directory.Exists(path) || (info.Exists && !overwrite))
        {
            throw new IOException(Loc.T("„{0}” już istnieje.", path));
        }

        if (info.LinkTarget is not null && info.ResolveLinkTarget(returnFinalTarget: true) is { } final)
        {
            target = final.FullName; // Written through, as an ordinary open does; the link stays.
        }

        var exists = File.Exists(target);
        if (exists)
        {
            // A rename needs no access to the file it replaces (Unix) or finds out only after the whole copy (locked
            // file on Windows): ask now, without changing anything.
            using var probe = new FileStream(target, FileMode.Open, FileAccess.Write, FileShare.None);
        }

        var staging = StagingPath(target);
        var stream = new FileStream(staging, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
            BufferSize = 0,
        });
        if (exists)
        {
            CopyPermissions(target, staging);
        }

        return new LocalStagedWrite(target, staging, overwrite, stream);
    }

    public override async ValueTask CommitAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await _stream.DisposeAsync().ConfigureAwait(false);
        await SwapAsync(_staging, _target, _overwrite).ConfigureAwait(false);
        _swapped = true;
    }

    public override async ValueTask DisposeAsync()
    {
        if (_swapped)
        {
            return;
        }

        try
        {
            await _stream.DisposeAsync().ConfigureAwait(false);
        }
        catch (IOException)
        {
            // The content is being thrown away; what stopped the write is already on its way to the caller.
        }

        Discard(_staging);
    }

    /// <summary>
    /// Move within the provider: one rename on the same volume. Across volumes the content is copied beside the target
    /// first, so an old file there stays until the new one is complete.
    /// </summary>
    public static async ValueTask MoveAsync(string source, string destination, bool overwrite, CancellationToken cancellationToken)
    {
        if (Directory.Exists(source))
        {
            Directory.Move(source, destination);
        }
        else if (!FileRename.TryMove(source, destination, overwrite))
        {
            await CopyAcrossAsync(source, destination, overwrite, static (from, to) => File.Copy(from, to), SwapAsync, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Copy + delete that deletes the source only if it is still what was copied: other programs may write to it during
    /// a long copy or while the swap is retried. A changed source is an error and stays.
    /// </summary>
    internal static async ValueTask CopyAcrossAsync(
        string source, string destination, bool overwrite, Action<string, string> copy, Func<string, string, bool, ValueTask> swap, CancellationToken cancellationToken)
    {
        if (!overwrite && File.Exists(destination))
        {
            throw new IOException(Loc.T("„{0}” już istnieje.", destination));
        }

        // Keeps new writers out until the source is deleted (on Windows; elsewhere the lock is only advisory).
        using var hold = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var before = Stamp(source);
        var staging = StagingPath(destination);
        try
        {
            copy(source, staging);
            cancellationToken.ThrowIfCancellationRequested();
            if (IsSameFolder(source, staging) && string.Equals(Path.GetFileName(source), Path.GetFileName(destination), StringComparison.OrdinalIgnoreCase))
            {
                return; // One file seen through two mounts: there is nothing to move, and deleting the source would delete it.
            }

            if (new FileInfo(staging).Length != before.Length)
            {
                throw Changed(source);
            }

            ThrowIfChanged(source, before); // Before the old target is given up for a copy of two versions.
            await swap(staging, destination, overwrite).ConfigureAwait(false);
        }
        finally
        {
            Discard(staging);
        }

        ThrowIfChanged(source, before);
        File.Delete(source);
    }

    private static void ThrowIfChanged(string source, (long Length, DateTime Written) before)
    {
        if (Stamp(source) != before)
        {
            throw Changed(source);
        }
    }

    private static IOException Changed(string source) =>
        new(Loc.T("„{0}” zmienił się podczas przenoszenia, więc zostaje w źródle.", source));

    /// <summary>Of the file whose content is copied, so of a link's target.</summary>
    private static (long Length, DateTime Written) Stamp(string path)
    {
        var info = new FileInfo(path);
        if (info.LinkTarget is not null && info.ResolveLinkTarget(returnFinalTarget: true) is FileInfo final)
        {
            info = final;
        }

        return info.Exists ? (info.Length, info.LastWriteTimeUtc) : (-1, default);
    }

    /// <summary>The staging file, just written in the destination's folder, is also visible in the source's folder.</summary>
    private static bool IsSameFolder(string source, string staging) =>
        File.Exists(Path.Join(Path.GetDirectoryName(source), Path.GetFileName(staging)));

    /// <summary>A name of its own rather than the target's plus a suffix, which could exceed the file system's limit.</summary>
    private static string StagingPath(string target) =>
        Path.Join(Path.GetDirectoryName(target), $".c4k-{Guid.NewGuid():N}.part");

    /// <remarks>On Windows a virus scanner may hold the file it has just seen written, hence the short retry.</remarks>
    private static async ValueTask SwapAsync(string staging, string target, bool overwrite)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(staging, target, overwrite);
                return;
            }
            catch (Exception ex) when (OperatingSystem.IsWindows() && attempt < SwapAttempts
                && ex is IOException or UnauthorizedAccessException && File.Exists(staging) && (overwrite || !File.Exists(target)))
            {
                await Task.Delay(100 * attempt, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private static void Discard(string staging)
    {
        try
        {
            if (File.Exists(staging))
            {
                File.SetAttributes(staging, FileAttributes.Normal); // A moved read-only file passes the attribute on.
                File.Delete(staging);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Must not mask the real failure; the leftover has a recognizable name.
        }
    }

    /// <summary>
    /// The replacement keeps who may read and write the old file. Best effort: FAT, Samba and the like may refuse, and
    /// that is no reason to refuse the copy.
    /// </summary>
    private static void CopyPermissions(string target, string staging)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                CopyAccessRules(target, staging);
            }
            else
            {
                const UnixFileMode Permissions = (UnixFileMode)0b111_111_111; // Never set-uid/set-gid: writing clears those too.
                File.SetUnixFileMode(staging, File.GetUnixFileMode(target) & Permissions);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
        }
    }

    [SupportedOSPlatform("windows")]
    private static void CopyAccessRules(string target, string staging)
    {
        var current = new FileInfo(target).GetAccessControl(AccessControlSections.Access);
        if (!current.AreAccessRulesProtected && current.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier)).Count == 0)
        {
            return; // Only inherited rules: the staging file got them from the same folder.
        }

        var copy = new FileSecurity();
        copy.SetSecurityDescriptorBinaryForm(current.GetSecurityDescriptorBinaryForm(), AccessControlSections.Access);
        new FileInfo(staging).SetAccessControl(copy);
    }
}
