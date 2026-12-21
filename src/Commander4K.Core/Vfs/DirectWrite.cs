using Commander4K.PluginSdk;

namespace Commander4K.Core.Vfs;

/// <summary>Write into the target itself, for providers without <see cref="IVfsStagedWriter"/>.</summary>
internal sealed class DirectWrite(Stream stream) : VfsStagedWrite
{
    private bool _closed;

    public override Stream Stream => stream;

    public override bool IsAtomic => false;

    /// <remarks>Closing an upload is what confirms it: a server's refusal surfaces here.</remarks>
    public override ValueTask CommitAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return DisposeAsync();
    }

    public override ValueTask DisposeAsync()
    {
        if (_closed)
        {
            return ValueTask.CompletedTask;
        }

        _closed = true;
        return stream.DisposeAsync();
    }
}
