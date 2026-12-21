using System.Globalization;
using System.Text.RegularExpressions;

namespace Commander4K.Core.Plugins;

/// <summary>The file operations of an install that can fail on a busy folder; replaced in tests to make them fail.</summary>
internal class PluginFolderOperations
{
    public static readonly PluginFolderOperations Default = new();

    public virtual void MoveDirectory(string source, string target) => Directory.Move(source, target);

    public virtual void CopyFile(string source, string target) => File.Copy(source, target, overwrite: true);

    public virtual void DeleteDirectory(string folder) => Directory.Delete(folder, recursive: true);

    public virtual void Wait(int milliseconds) => Thread.Sleep(milliseconds);
}

/// <summary>
/// Puts a plugin's files in place of its installed folder without a moment in which the old version can be lost:
/// <list type="number">
/// <item>the files are written to <c>&lt;id&gt;~new-…</c>;</item>
/// <item>the installed folder is renamed to <c>&lt;id&gt;~old-…</c>;</item>
/// <item>the new folder is renamed to <c>&lt;id&gt;</c>, or copied there (plugin.json last) when Windows refuses the rename;</item>
/// <item>the old folder is deleted; when step 3 fails it is renamed back instead.</item>
/// </list>
/// <c>~</c> cannot occur in a plugin id, so a working folder is never mistaken for a plugin such as <c>acme.new-tools</c>.
/// A folder <c>&lt;id&gt;</c> with a plugin.json is always complete; while there is none, <see cref="IsWorkingFolder"/>
/// lets the kept old version load, so it survives even a killed process or a folder that cannot be renamed back.
/// </summary>
internal static partial class PluginFolderSwap
{
    private const string NewMark = "~new-";
    private const string OldMark = "~old-";

    /// <summary>
    /// One install at a time (the user's and an MCP client's can meet): they would clean up each other's working folders.
    /// <see cref="PluginAuthoring.InstallWithConsent(PluginDraft, PluginApprovalStore, bool, IReadOnlyList{string}?)"/>
    /// holds it around the version check and the consent too. Never wait for it on the UI thread.
    /// </summary>
    public static readonly Lock Gate = new();

    /// <param name="write">Writes the plugin's files into the folder it is given; throws when they are not a plugin.</param>
    /// <exception cref="InvalidOperationException">The folder exists and <paramref name="overwrite"/> is <c>false</c>.</exception>
    /// <remarks>Whenever this throws, the code that loads as this plugin is still the old one.</remarks>
    public static void Replace(string target, bool overwrite, Action<string> write, PluginFolderOperations files)
    {
        lock (Gate)
        {
            RestoreInterrupted(target, files);
            if (!overwrite && Directory.Exists(target))
            {
                throw new InvalidOperationException($"\"{target}\" already exists.");
            }

            RemoveLeftovers(target, files);
            var stamp = DateTime.UtcNow.Ticks.ToString("x16", CultureInfo.InvariantCulture);
            var fresh = target + NewMark + stamp;
            var old = target + OldMark + stamp;
            try
            {
                write(fresh);
                if (Directory.Exists(target))
                {
                    // A rename is all or nothing: when a file inside is in use, the installed version stays as it was.
                    Retry(() => files.MoveDirectory(target, old), files);
                }

                Place(fresh, target, old, files);
            }
            catch
            {
                TryDelete(fresh, files);
                throw;
            }

            TryDelete(old, files);
            TryDelete(fresh, files);
        }
    }

    /// <summary>
    /// A folder that belongs to an install, not a plugin of its own. The kept old version (<c>~old-</c>) counts as the
    /// plugin while the folder it was renamed from holds none.
    /// </summary>
    public static bool IsWorkingFolder(string folder)
    {
        folder = Path.TrimEndingDirectorySeparator(folder);
        if (WorkingName().Match(Path.GetFileName(folder)) is { Success: true } match)
        {
            var target = Path.Combine(Path.GetDirectoryName(folder) ?? string.Empty, match.Groups["id"].Value);
            return match.Groups["mark"].Value != OldMark || HasManifest(target)
                || !string.Equals(Path.GetFileName(LatestBackup(target)), Path.GetFileName(folder), StringComparison.OrdinalIgnoreCase);
        }

        return IsLegacyLeftover(folder);
    }

    private static void Place(string fresh, string target, string old, PluginFolderOperations files)
    {
        try
        {
            // Windows briefly keeps freshly written files (Defender, the indexer) and a just-stopped plugin's folder
            // open: renaming then fails with "access denied". Retry, and copy as a last resort.
            try
            {
                Retry(() => files.MoveDirectory(fresh, target), files);
            }
            catch (Exception ex) when (IsBusy(ex))
            {
                CopyTree(fresh, target, files);
            }
        }
        catch (Exception failure)
        {
            try
            {
                DeleteIfExists(target, files);
                if (Directory.Exists(old))
                {
                    Retry(() => files.MoveDirectory(old, target), files);
                }
            }
            catch (Exception restore) when (IsBusy(restore) && Directory.Exists(old))
            {
                // Still usable: without a plugin.json in the target, Discover loads the plugin from this folder, and the
                // next install puts it back first.
                throw new IOException($"{failure.Message} The previous version is kept in \"{old}\" ({restore.Message})", failure);
            }
            catch (Exception restore) when (IsBusy(restore))
            {
                // A first install: there is nothing to put back, and what is left has no plugin.json.
            }

            throw;
        }
    }

    /// <summary>An install that was cut short after the old version was renamed: puts it back before anything is deleted.</summary>
    private static void RestoreInterrupted(string target, PluginFolderOperations files)
    {
        if (!HasManifest(target) && LatestBackup(target) is { } backup)
        {
            DeleteIfExists(target, files);
            Retry(() => files.MoveDirectory(backup, target), files);
        }
    }

    /// <summary>Working folders that earlier installs of the same plugin left behind (also those of older app versions).</summary>
    private static void RemoveLeftovers(string target, PluginFolderOperations files)
    {
        var parent = Path.GetDirectoryName(target);
        if (parent is null || !Directory.Exists(parent))
        {
            return;
        }

        var name = Path.GetFileName(target);
        foreach (var leftover in WorkingFolders(target, NewMark).Concat(WorkingFolders(target, OldMark))
            .Concat(Directory.EnumerateDirectories(parent, name + ".new-*")
                .Where(f => LegacyName().Match(Path.GetFileName(f)) is { Success: true } match
                    && string.Equals(match.Groups["id"].Value, name, StringComparison.OrdinalIgnoreCase)
                    && IsLegacyLeftover(f)))
            .ToList())
        {
            // Still held by something: Discover skips it anyway, the next install tries again.
            TryDelete(leftover, files, retry: false);
        }
    }

    /// <summary>
    /// App versions up to 0.8.1 wrote to <c>&lt;id&gt;.new-xxxxxxxx</c>, which is a valid id too. Only the manifest tells
    /// them apart: a leftover names the plugin it was meant for, a real plugin names its own folder.
    /// </summary>
    private static bool IsLegacyLeftover(string folder)
    {
        if (LegacyName().Match(Path.GetFileName(folder)) is not { Success: true } match || !HasManifest(folder))
        {
            return false;
        }

        try
        {
            return string.Equals(ManifestReader.Read(folder).Manifest?.Id, match.Groups["id"].Value, StringComparison.OrdinalIgnoreCase);
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string? LatestBackup(string target) =>
        WorkingFolders(target, OldMark).Where(HasManifest).Max(StringComparer.OrdinalIgnoreCase);

    private static IEnumerable<string> WorkingFolders(string target, string mark) =>
        Path.GetDirectoryName(target) is { } parent && Directory.Exists(parent)
            ? Directory.EnumerateDirectories(parent, Path.GetFileName(target) + mark + "*").Where(f => WorkingName().IsMatch(Path.GetFileName(f)))
            : [];

    private static bool HasManifest(string folder) => File.Exists(Path.Combine(folder, ManifestReader.FileName));

    private static bool IsBusy(Exception ex) => ex is IOException or UnauthorizedAccessException;

    /// <summary>Up to 8 attempts over about 3 s for file operations that fail only while something else holds the files.</summary>
    private static void Retry(Action action, PluginFolderOperations files)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                action();
                return;
            }
            catch (Exception ex) when (IsBusy(ex) && attempt < 8)
            {
                files.Wait(100 * attempt);
            }
        }
    }

    /// <summary>Copies everything, plugin.json last and in one step: a half-copied folder never looks like a plugin.</summary>
    private static void CopyTree(string source, string target, PluginFolderOperations files)
    {
        var manifest = Path.Combine(source, ManifestReader.FileName);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).Where(f => !string.Equals(f, manifest, StringComparison.OrdinalIgnoreCase)))
        {
            var destination = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            Retry(() => files.CopyFile(file, destination), files);
        }

        var partial = Path.Combine(target, ManifestReader.FileName + NewMark);
        Directory.CreateDirectory(target);
        Retry(() => files.CopyFile(manifest, partial), files);
        Retry(() => File.Move(partial, Path.Combine(target, ManifestReader.FileName), overwrite: true), files);
    }

    private static void DeleteIfExists(string folder, PluginFolderOperations files)
    {
        if (Directory.Exists(folder))
        {
            Retry(() => files.DeleteDirectory(folder), files);
        }
    }

    /// <summary>Deletes a working folder, its plugin.json first, so that whatever Windows holds on to is not a plugin any more.</summary>
    private static void TryDelete(string folder, PluginFolderOperations files, bool retry = true)
    {
        void Delete()
        {
            var info = new DirectoryInfo(folder);
            if (!info.Exists)
            {
                return;
            }

            // A linked plugin folder (a developer's checkout): only the link goes, never the files behind it.
            if (info.LinkTarget is null)
            {
                File.Delete(Path.Combine(folder, ManifestReader.FileName));
            }

            files.DeleteDirectory(folder);
        }

        try
        {
            if (retry)
            {
                Retry(Delete, files);
            }
            else
            {
                Delete();
            }
        }
        catch (Exception ex) when (IsBusy(ex))
        {
        }
    }

    [GeneratedRegex("^(?<id>.+)(?<mark>~new-|~old-)[0-9a-f]{16}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WorkingName();

    [GeneratedRegex(@"^(?<id>.+)\.new-[0-9a-f]{8}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LegacyName();
}
