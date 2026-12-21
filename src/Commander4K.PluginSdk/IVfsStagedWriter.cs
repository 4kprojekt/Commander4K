namespace Commander4K.PluginSdk;

/// <summary>
/// Optional provider capability: writes a file's new content beside the target and puts it in place in one step, so a
/// cancelled or failed write leaves an existing file as it was and never leaves half a new one.
/// </summary>
public interface IVfsStagedWriter
{
    /// <summary>
    /// Fails before anything is written when the target exists and <paramref name="overwrite"/> is not set, or when an
    /// existing target cannot be written.
    /// </summary>
    ValueTask<VfsStagedWrite> BeginWriteAsync(string path, bool overwrite, CancellationToken cancellationToken);
}

/// <summary>A write that takes effect on <see cref="CommitAsync"/>; disposing it without a commit gives the write up.</summary>
public abstract class VfsStagedWrite : IAsyncDisposable
{
    /// <summary>Receives the new content. Closed by <see cref="CommitAsync"/> and <see cref="DisposeAsync"/>.</summary>
    public abstract Stream Stream { get; }

    /// <summary>
    /// <c>true</c> = without a commit the target is untouched; <c>false</c> = the content goes straight into the target
    /// (the provider has no <see cref="IVfsStagedWriter"/>), so giving up leaves a partly written file.
    /// </summary>
    public abstract bool IsAtomic { get; }

    /// <summary>Finishes the write. The token is only observed before the target is touched.</summary>
    public abstract ValueTask CommitAsync(CancellationToken cancellationToken);

    public abstract ValueTask DisposeAsync();
}
