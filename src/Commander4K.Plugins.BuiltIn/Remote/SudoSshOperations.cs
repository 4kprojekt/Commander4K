using System.Globalization;
using System.IO.Pipelines;
using System.Net.Sockets;
using Commander4K.Core.Localization;
using Commander4K.PluginSdk;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Commander4K.Plugins.BuiltIn.Remote;

/// <summary>
/// Non-interactive <c>sudo -n</c> fallback over SSH exec for an <see cref="SftpSession"/> when the server's
/// <c>sftp-server</c> refuses access (<see cref="SftpPermissionDeniedException"/>) even though the authenticated key
/// is allowed passwordless <c>sudo</c>.
/// </summary>
internal sealed class SudoSshOperations(
    ConnectionInfo connectionInfo,
    HostKeyValidator hostKeyValidator,
    TimeSpan keepAlive,
    string host,
    int port) : IAsyncDisposable
{
    private const string ListScript = """
        p="$1"
        [ -e "$p" ] || exit 2
        [ -d "$p" ] || exit 3
        base=${p%/}
        for item in "$base"/.[!.]* "$base"/..?* "$base"/*; do
            [ -e "$item" ] || [ -L "$item" ] || continue
            d=0; l=0; s=0; m=0
            [ -d "$item" ] && d=1
            [ -L "$item" ] && l=1
            if info=$(stat -L -c '%s %Y' -- "$item" 2>/dev/null || stat -c '%s %Y' -- "$item" 2>/dev/null || stat -L -f '%z %m' -- "$item" 2>/dev/null || stat -f '%z %m' -- "$item" 2>/dev/null); then
                s=${info%% *}; m=${info##* }
            fi
            printf '%s\t%s\t%s\t%s\t%s\0' "$d" "$l" "$s" "$m" "${item##*/}"
        done
        """;

    private const string StatScript = """
        p="$1"
        [ -e "$p" ] || [ -L "$p" ] || exit 2
        d=0; l=0; s=0; m=0
        [ -d "$p" ] && d=1
        [ -L "$p" ] && l=1
        if info=$(stat -L -c '%s %Y' -- "$p" 2>/dev/null || stat -c '%s %Y' -- "$p" 2>/dev/null || stat -L -f '%z %m' -- "$p" 2>/dev/null || stat -f '%z %m' -- "$p" 2>/dev/null); then
            s=${info%% *}; m=${info##* }
        fi
        printf '%s\t%s\t%s\t%s' "$d" "$l" "$s" "$m"
        """;

    private static readonly PipeOptions TransferPipe = new(pauseWriterThreshold: 4 * 1024 * 1024, resumeWriterThreshold: 2 * 1024 * 1024);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private SshClient? _client;
    private bool? _sudoSupported;

    public async Task<IReadOnlyList<VfsEntry>> ListAsync(RemoteEndpoint endpoint, SftpPermissionDeniedException original, CancellationToken cancellationToken)
    {
        var (client, allowed) = await EnsureSudoAsync(cancellationToken).ConfigureAwait(false);
        if (!allowed)
        {
            throw original;
        }

        var (exitCode, output, error) = await RunScriptAsync(client, ListScript, [endpoint.RemotePath], cancellationToken).ConfigureAwait(false);
        return exitCode switch
        {
            0 => ParseListing(endpoint, output),
            2 => throw new DirectoryNotFoundException(Loc.T("Nie ma „{0}”.", endpoint.RemotePath)),
            3 => throw new IOException(Loc.T("„{0}” nie jest folderem.", endpoint.RemotePath)),
            _ => throw new IOException(string.IsNullOrWhiteSpace(error) ? original.Message : error.Trim()),
        };
    }

    public async Task<VfsEntry?> GetEntryAsync(RemoteEndpoint endpoint, SftpPermissionDeniedException original, CancellationToken cancellationToken)
    {
        var (client, allowed) = await EnsureSudoAsync(cancellationToken).ConfigureAwait(false);
        if (!allowed)
        {
            throw original;
        }

        var (exitCode, output, error) = await RunScriptAsync(client, StatScript, [endpoint.RemotePath], cancellationToken).ConfigureAwait(false);
        return exitCode switch
        {
            0 => ParseEntry(endpoint, output) ?? throw new IOException(original.Message),
            2 => null,
            _ => throw new IOException(string.IsNullOrWhiteSpace(error) ? original.Message : error.Trim()),
        };
    }

    public async Task<Stream> OpenReadAsync(string remotePath, SftpPermissionDeniedException original, CancellationToken cancellationToken)
    {
        var (client, allowed) = await EnsureSudoAsync(cancellationToken).ConfigureAwait(false);
        if (!allowed)
        {
            throw original;
        }

        var (checkCode, _, checkError) = await RunScriptAsync(client, "p=\"$1\"; [ -e \"$p\" ] || exit 2; [ -d \"$p\" ] && exit 3; [ -r \"$p\" ] || exit 4", [remotePath], cancellationToken).ConfigureAwait(false);
        switch (checkCode)
        {
            case 0:
                break;
            case 2:
                throw new FileNotFoundException(Loc.T("Nie ma „{0}”.", remotePath), remotePath);
            case 3:
                throw new IOException(Loc.T("„{0}” jest folderem.", remotePath));
            default:
                throw new IOException(string.IsNullOrWhiteSpace(checkError) ? original.Message : checkError.Trim());
        }

        var command = client.CreateCommand("sudo -n cat -- " + QuoteShell(remotePath));
        var pipe = new Pipe(TransferPipe);
        var abort = new CancellationTokenSource();
        var asyncResult = command.BeginExecute();
        var transfer = Task.Run(async () =>
        {
            Exception? error = null;
            using var cancelRegistration = abort.Token.Register(() =>
            {
                try
                {
                    command.CancelAsync();
                }
                catch (Exception ex) when (ex is ObjectDisposedException or SshException)
                {
                }
            });
            try
            {
                await using var sink = pipe.Writer.AsStream(leaveOpen: true);
                await command.OutputStream.CopyToAsync(sink, abort.Token).ConfigureAwait(false);
                await Task.Factory.FromAsync(asyncResult, command.EndExecute).ConfigureAwait(false);
                if (command.ExitStatus != 0)
                {
                    throw new IOException(string.IsNullOrWhiteSpace(command.Error) ? original.Message : command.Error.Trim());
                }
            }
            catch (Exception ex)
            {
                error = ex;
            }
            finally
            {
                await pipe.Writer.CompleteAsync(error).ConfigureAwait(false);
                command.Dispose();
            }
        }, CancellationToken.None);

        return new PipedTransferStream(pipe.Reader.AsStream(), transfer, abort, writable: false);
    }

    public async Task<Stream> OpenWriteAsync(string remotePath, bool overwrite, SftpPermissionDeniedException original, CancellationToken cancellationToken)
    {
        var (client, allowed) = await EnsureSudoAsync(cancellationToken).ConfigureAwait(false);
        if (!allowed)
        {
            throw original;
        }

        if (!overwrite)
        {
            var (existsCode, _, _) = await RunScriptAsync(client, "[ ! -e \"$1\" ] || exit 17", [remotePath], cancellationToken).ConfigureAwait(false);
            if (existsCode == 17)
            {
                throw new IOException(Loc.T("„{0}” już istnieje.", remotePath));
            }
        }

        var command = client.CreateCommand("sudo -n sh -c 'cat > \"$1\"' _ " + QuoteShell(remotePath));
        var pipe = new Pipe(TransferPipe);
        var abort = new CancellationTokenSource();
        var asyncResult = command.BeginExecute();
        var input = command.CreateInputStream();
        var transfer = Task.Run(async () =>
        {
            try
            {
                await using var source = pipe.Reader.AsStream(leaveOpen: true);
                await source.CopyToAsync(input, abort.Token).ConfigureAwait(false);
                await input.FlushAsync(abort.Token).ConfigureAwait(false);
                await input.DisposeAsync().ConfigureAwait(false);
                await Task.Factory.FromAsync(asyncResult, command.EndExecute).ConfigureAwait(false);
                if (command.ExitStatus != 0)
                {
                    throw new IOException(string.IsNullOrWhiteSpace(command.Error) ? original.Message : command.Error.Trim());
                }

                await pipe.Reader.CompleteAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await pipe.Reader.CompleteAsync(ex).ConfigureAwait(false);
                throw;
            }
            finally
            {
                command.Dispose();
            }
        }, CancellationToken.None);

        return new PipedTransferStream(pipe.Writer.AsStream(), transfer, abort, writable: true);
    }

    public async Task CreateDirectoryAsync(string remotePath, SftpPermissionDeniedException original, CancellationToken cancellationToken)
    {
        var (client, allowed) = await EnsureSudoAsync(cancellationToken).ConfigureAwait(false);
        if (!allowed)
        {
            throw original;
        }

        var (exitCode, _, error) = await RunCommandAsync(client, "sudo -n mkdir -p -- " + QuoteShell(remotePath), cancellationToken).ConfigureAwait(false);
        if (exitCode != 0)
        {
            throw new IOException(string.IsNullOrWhiteSpace(error) ? original.Message : error.Trim());
        }
    }

    public async Task DeleteAsync(string remotePath, bool isDirectory, SftpPermissionDeniedException original, CancellationToken cancellationToken)
    {
        var (client, allowed) = await EnsureSudoAsync(cancellationToken).ConfigureAwait(false);
        if (!allowed)
        {
            throw original;
        }

        var commandText = isDirectory
            ? "sudo -n rm -rf -- " + QuoteShell(remotePath)
            : "sudo -n rm -f -- " + QuoteShell(remotePath);
        var (exitCode, _, error) = await RunCommandAsync(client, commandText, cancellationToken).ConfigureAwait(false);
        if (exitCode != 0)
        {
            throw new IOException(string.IsNullOrWhiteSpace(error) ? original.Message : error.Trim());
        }
    }

    public async Task MoveAsync(string sourcePath, string destinationPath, bool isDirectory, bool overwrite, SftpPermissionDeniedException original, CancellationToken cancellationToken)
    {
        var (client, allowed) = await EnsureSudoAsync(cancellationToken).ConfigureAwait(false);
        if (!allowed)
        {
            throw original;
        }

        var (existsCode, _, _) = await RunScriptAsync(client, "[ -e \"$1\" ] || [ -L \"$1\" ] || exit 1", [destinationPath], cancellationToken).ConfigureAwait(false);
        if (existsCode == 0 && (!overwrite || isDirectory))
        {
            throw new IOException(Loc.T("„{0}” już istnieje.", destinationPath));
        }

        var (exitCode, _, error) = await RunCommandAsync(client, $"sudo -n mv -f -- {QuoteShell(sourcePath)} {QuoteShell(destinationPath)}", cancellationToken).ConfigureAwait(false);
        if (exitCode != 0)
        {
            throw new IOException(string.IsNullOrWhiteSpace(error) ? original.Message : error.Trim());
        }
    }

    public async ValueTask DisposeAsync()
    {
        var client = Interlocked.Exchange(ref _client, null);
        if (client is not null)
        {
            await Task.Run(() =>
            {
                try
                {
                    client.Dispose();
                }
                catch (Exception ex) when (ex is SshException or SocketException or ObjectDisposedException)
                {
                }
            }).ConfigureAwait(false);
        }

        _gate.Dispose();
    }

    internal static IReadOnlyList<VfsEntry> ParseListing(RemoteEndpoint endpoint, string output)
    {
        var basePath = endpoint.RemotePath.TrimEnd('/');
        var entries = new List<VfsEntry>();
        foreach (var record in output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = record.Split('\t', 5);
            if (parts.Length != 5 || parts[4].Length == 0 || parts[4] is "." or "..")
            {
                continue;
            }

            var isDir = parts[0] == "1";
            var isLink = parts[1] == "1";
            _ = long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var size);
            _ = long.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds);
            var name = parts[4];
            var fullPath = (basePath.Length == 0 ? string.Empty : basePath) + "/" + name;
            entries.Add(BuildEntry(name, endpoint.ToPath(fullPath), isDir, isLink, size, seconds));
        }

        return entries;
    }

    internal static VfsEntry? ParseEntry(RemoteEndpoint endpoint, string output)
    {
        var parts = output.Trim().Split('\t', 4);
        if (parts.Length != 4)
        {
            return null;
        }

        var isDir = parts[0] == "1";
        var isLink = parts[1] == "1";
        _ = long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var size);
        _ = long.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds);
        var trimmed = endpoint.RemotePath.TrimEnd('/');
        var name = trimmed.Length > 0 ? trimmed[(trimmed.LastIndexOf('/') + 1)..] : endpoint.Host;
        return BuildEntry(name, endpoint.ToPath(endpoint.RemotePath), isDir, isLink, size, seconds);
    }

    internal static string QuoteShell(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private static VfsEntry BuildEntry(string name, string vfsPath, bool isDir, bool isLink, long size, long epochSeconds)
    {
        var modified = epochSeconds > 0 ? DateTimeOffset.FromUnixTimeSeconds(epochSeconds) : default;
        var flags = (isLink ? VfsEntryFlags.ReparsePoint : VfsEntryFlags.None)
            | (name.StartsWith('.') ? VfsEntryFlags.Hidden : VfsEntryFlags.None);
        return new VfsEntry(name, vfsPath, isDir ? VfsEntryKind.Directory : VfsEntryKind.File, isDir ? -1 : size, modified, flags);
    }

    private async Task<(SshClient Client, bool Allowed)> EnsureSudoAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_client is null || !_client.IsConnected)
            {
                _client?.Dispose();
                var client = new SshClient(connectionInfo) { KeepAliveInterval = keepAlive };
                client.HostKeyReceived += (_, e) => e.CanTrust = hostKeyValidator(host, port, e.FingerPrintSHA256);
                await client.ConnectAsync(cancellationToken).ConfigureAwait(false);
                _client = client;
                _sudoSupported = null;
            }

            if (_sudoSupported is null)
            {
                var (exitCode, _, _) = await RunCommandAsync(_client, "sudo -n true", cancellationToken).ConfigureAwait(false);
                _sudoSupported = exitCode == 0;
            }

            return (_client, _sudoSupported == true);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static Task<(int ExitCode, string Output, string Error)> RunScriptAsync(
        SshClient client, string script, IEnumerable<string> args, CancellationToken cancellationToken)
    {
        var commandText = $"sudo -n sh -c {QuoteShell(script)} _ {string.Join(' ', args.Select(QuoteShell))}";
        return RunCommandAsync(client, commandText, cancellationToken);
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunCommandAsync(
        SshClient client, string commandText, CancellationToken cancellationToken)
    {
        using var command = client.CreateCommand(commandText);
        command.CommandTimeout = TimeSpan.FromSeconds(15);
        await command.ExecuteAsync(cancellationToken).ConfigureAwait(false);
        return (command.ExitStatus ?? -1, command.Result, command.Error);
    }
}
