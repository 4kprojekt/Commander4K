using System.Buffers;
using Commander4K.Core.Localization;
using Commander4K.Core.Vfs;
using Commander4K.PluginSdk;

namespace Commander4K.Core.Jobs;

public enum TransferMode : byte
{
    Copy,
    Move,
}

public enum OverwritePolicy : byte
{
    Skip,
    Overwrite,
}

/// <summary>
/// Copies or moves entries between any two VFS providers (local → SMB, SFTP → local, ...). A move within one
/// provider is tried natively first (an instant rename on the same volume) and falls back to copy + delete, where only
/// what this job has copied is deleted: skipped files, links, files changed since and files that appeared after the scan
/// stay in the source.
/// </summary>
public sealed class VfsTransferJob(
    VfsRouter router,
    IReadOnlyList<VfsEntry> sources,
    string destinationDirectory,
    TransferMode mode,
    OverwritePolicy overwrite) : IJob
{
    private const int BufferSize = 1024 * 1024;

    public string Title { get; } = $"{(mode == TransferMode.Copy ? Loc.T("Kopiowanie") : Loc.T("Przenoszenie"))} {Describe(sources)} → {destinationDirectory}";

    public int SkippedFiles { get; private set; }

    /// <summary>After a move: items left in the source because they were not copied or changed afterwards.</summary>
    public int KeptSources { get; private set; }

    public async Task ExecuteAsync(IProgress<JobMetrics> progress, CancellationToken cancellationToken)
    {
        foreach (var source in sources)
        {
            var target = router.Combine(destinationDirectory, source.Name);
            if (string.Equals(Normalize(target), Normalize(source.Path), StringComparison.OrdinalIgnoreCase)
                || (source.IsContainer && Normalize(target).StartsWith(Normalize(source.Path) + "\\", StringComparison.OrdinalIgnoreCase)))
            {
                throw new IOException(Loc.T("Nie można skopiować '{0}' do samego siebie.", source.Path));
            }
        }

        var pending = new List<VfsEntry>(sources);
        if (mode == TransferMode.Move && router.AreOnSameProvider(sources[0].Path, destinationDirectory))
        {
            pending.Clear();
            var moved = 0;
            foreach (var source in sources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    await router.MoveAsync(source.Path, router.Combine(destinationDirectory, source.Name), overwrite == OverwritePolicy.Overwrite, cancellationToken)
                        .ConfigureAwait(false);
                    progress.Report(new JobMetrics(0, 0, ++moved, sources.Count, source.Name));
                }
                catch (Exception ex) when (ex is IOException or NotSupportedException)
                {
                    pending.Add(source); // e.g. across volumes: copy + delete below.
                }
            }

            if (pending.Count == 0)
            {
                return;
            }
        }

        var plan = await PlanAsync(pending, progress, cancellationToken).ConfigureAwait(false);
        await CopyAsync(plan, progress, cancellationToken).ConfigureAwait(false);

        if (mode == TransferMode.Move)
        {
            await DeleteCopiedAsync(plan, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<TransferPlan> PlanAsync(IReadOnlyList<VfsEntry> roots, IProgress<JobMetrics> progress, CancellationToken cancellationToken)
    {
        var plan = new TransferPlan();
        var stack = new Stack<(VfsEntry Entry, string Target, int Parent)>();
        foreach (var root in roots)
        {
            stack.Push((root, router.Combine(destinationDirectory, root.Name), PlannedDirectory.None));
        }

        while (stack.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (entry, target, parent) = stack.Pop();
            if (!entry.IsContainer)
            {
                plan.Files.Add(new PlannedFile(entry, target, parent));
                plan.TotalBytes += Math.Max(0, entry.Size);
                continue;
            }

            var index = plan.Directories.Count;
            var isLink = (entry.Flags & VfsEntryFlags.ReparsePoint) != 0;
            plan.Directories.Add(new PlannedDirectory(entry, target, parent) { IsLink = isLink });
            if (isLink)
            {
                continue; // Not followed, so nothing in it is copied.
            }

            await foreach (var child in router.EnumerateAsync(entry.Path, cancellationToken).ConfigureAwait(false))
            {
                stack.Push((child, router.Combine(target, child.Name), index));
            }

            progress.Report(new JobMetrics(0, plan.TotalBytes, 0, plan.Files.Count, "Skanowanie: " + entry.Name));
        }

        return plan;
    }

    private async Task CopyAsync(TransferPlan plan, IProgress<JobMetrics> progress, CancellationToken cancellationToken)
    {
        foreach (var directory in plan.Directories)
        {
            if (await router.GetEntryAsync(directory.Target, cancellationToken).ConfigureAwait(false) is null)
            {
                await router.CreateDirectoryAsync(directory.Target, cancellationToken).ConfigureAwait(false);
            }
        }

        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            long done = 0;
            var files = 0;
            foreach (var file in plan.Files)
            {
                var (source, target) = (file.Source, file.Target);
                cancellationToken.ThrowIfCancellationRequested();
                if (overwrite == OverwritePolicy.Skip && await router.GetEntryAsync(target, cancellationToken).ConfigureAwait(false) is not null)
                {
                    SkippedFiles++;
                    done += Math.Max(0, source.Size);
                    progress.Report(new JobMetrics(done, plan.TotalBytes, ++files, plan.Files.Count, Loc.T("Pominięto: ") + source.Name));
                    continue;
                }

                if (mode == TransferMode.Move)
                {
                    file.BeforeCopy = await router.GetEntryAsync(source.Path, cancellationToken).ConfigureAwait(false);
                }

                await using (var input = await router.OpenReadAsync(source.Path, cancellationToken).ConfigureAwait(false))
                await using (var output = await router.BeginWriteAsync(target, overwrite == OverwritePolicy.Overwrite, cancellationToken).ConfigureAwait(false))
                {
                    long copied = 0;
                    int read;
                    while ((read = await input.ReadAsync(buffer.AsMemory(0, BufferSize), cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        await output.Stream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        copied += read;
                        done += read;
                        progress.Report(new JobMetrics(done, plan.TotalBytes, files, plan.Files.Count, source.Name));
                    }

                    // A stream that ends early without an error must not replace the target, let alone cost the source.
                    if (file.BeforeCopy is { Kind: VfsEntryKind.File } expected && copied < expected.Size && (expected.Flags & VfsEntryFlags.ReparsePoint) == 0)
                    {
                        throw new IOException(Loc.T("Plik „{0}” odczytano tylko częściowo ({1} z {2} B), więc nie został przeniesiony.", source.Path, copied, expected.Size));
                    }

                    await output.CommitAsync(cancellationToken).ConfigureAwait(false);
                    file.CopiedBytes = copied;
                }

                progress.Report(new JobMetrics(done, plan.TotalBytes, ++files, plan.Files.Count, source.Name));
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// The delete half of a move. Files go one by one and folders only when empty, deepest first, so nothing the job has
    /// not copied can disappear with them.
    /// </summary>
    private async Task DeleteCopiedAsync(TransferPlan plan, CancellationToken cancellationToken)
    {
        foreach (var file in plan.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (file is { CopiedBytes: { } copied, BeforeCopy: { } before })
            {
                if (await router.GetEntryAsync(file.Source.Path, cancellationToken).ConfigureAwait(false) is not { } now)
                {
                    continue; // Already gone.
                }

                if (IsWhatWasCopied(before, now, copied))
                {
                    await router.DeleteAsync(file.Source.Path, recursive: false, cancellationToken).ConfigureAwait(false);
                    continue;
                }
            }

            Keep(file.Parent);
        }

        // Parents precede their children in the plan.
        for (var i = plan.Directories.Count - 1; i >= 0; i--)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = plan.Directories[i];
            if (directory.HoldsKept)
            {
                HoldKept(directory.Parent);
            }
            else if (directory.IsLink || !await TryDeleteEmptyAsync(directory.Source.Path, cancellationToken).ConfigureAwait(false))
            {
                Keep(directory.Parent);
            }
        }

        void Keep(int parent)
        {
            KeptSources++;
            HoldKept(parent);
        }

        void HoldKept(int parent)
        {
            if (parent != PlannedDirectory.None)
            {
                plan.Directories[parent].HoldsKept = true;
            }
        }
    }

    /// <summary>
    /// The source did not change since it was read (newer content, or through another path to the same folder the copy
    /// itself) and all of it was read. A file of unknown size cannot be checked, so it does not count; a link's size may be
    /// its own rather than its target's, and then it stays too.
    /// </summary>
    private static bool IsWhatWasCopied(VfsEntry before, VfsEntry now, long copied) =>
        now.Kind == before.Kind && now.Size == before.Size && now.LastWriteTime == before.LastWriteTime
        && (before.Kind != VfsEntryKind.File || copied == before.Size); // A registry value is copied as text, not as its raw data.

    /// <summary><c>false</c> = something appeared in the folder after the scan.</summary>
    private async Task<bool> TryDeleteEmptyAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            await router.DeleteAsync(path, recursive: false, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            await foreach (var _ in router.EnumerateAsync(path, cancellationToken).ConfigureAwait(false))
            {
                return false;
            }

            throw; // Empty, so it was refused for another reason.
        }
    }

    private static string Normalize(string path) => path.Replace('/', '\\').TrimEnd('\\');

    internal static string Describe(IReadOnlyList<VfsEntry> entries) =>
        entries.Count == 1 ? Loc.T("„{0}”", entries[0].Name) : Loc.P(entries.Count, "{0} element|{0} elementy|{0} elementów");

    private sealed class TransferPlan
    {
        /// <summary>Every folder comes before the folders in it.</summary>
        public List<PlannedDirectory> Directories { get; } = [];

        public List<PlannedFile> Files { get; } = [];

        public long TotalBytes { get; set; }
    }

    /// <param name="Parent">Index of the folder it is in, or <see cref="None"/> for a source itself.</param>
    private sealed record PlannedDirectory(VfsEntry Source, string Target, int Parent)
    {
        public const int None = -1;

        public bool IsLink { get; init; }

        /// <summary>Something in it, at any depth, stays in the source.</summary>
        public bool HoldsKept { get; set; }
    }

    /// <param name="Parent">Index of the folder it is in, or <see cref="PlannedDirectory.None"/> for a source itself.</param>
    private sealed record PlannedFile(VfsEntry Source, string Target, int Parent)
    {
        /// <summary>Bytes read from the source; <c>null</c> = not copied.</summary>
        public long? CopiedBytes { get; set; }

        /// <summary>The source as it was just before its content was read (moves only); <c>null</c> = the provider could not tell, so it is never deleted.</summary>
        public VfsEntry? BeforeCopy { get; set; }
    }
}

public sealed class VfsDeleteJob(VfsRouter router, IReadOnlyList<VfsEntry> targets) : IJob
{
    public string Title { get; } = $"Usuwanie {VfsTransferJob.Describe(targets)}";

    public async Task ExecuteAsync(IProgress<JobMetrics> progress, CancellationToken cancellationToken)
    {
        for (var i = 0; i < targets.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress.Report(new JobMetrics(0, 0, i, targets.Count, targets[i].Name));
            await router.DeleteAsync(targets[i].Path, recursive: true, cancellationToken).ConfigureAwait(false);
        }

        progress.Report(new JobMetrics(0, 0, targets.Count, targets.Count));
    }
}
