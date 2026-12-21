using System.Runtime.CompilerServices;
using Commander4K.Core.Execution;
using Commander4K.Core.Jobs;
using Commander4K.Core.Vfs;
using Commander4K.PluginSdk;
using Commander4K.Plugins.BuiltIn.Local;
using Commander4K.Plugins.BuiltIn.Remote;

namespace Commander4K.Plugins.Tests;

/// <summary>A move, copy or pack must never lose a file: neither the source nor what was already at the target.</summary>
public sealed class TransferSafetyTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("c4k-safety-").FullName;
    private readonly HookedProvider _hooked = new();
    private readonly VfsRouter _router;
    private readonly string _src;
    private readonly string _dst;

    public TransferSafetyTests()
    {
        _router = new VfsRouter(new ResilientAsyncExecutor(), [new LocalFileSystemPlugin(), _hooked]);
        _src = Directory.CreateDirectory(Path.Combine(_root, "src")).FullName;
        _dst = Directory.CreateDirectory(Path.Combine(_root, "dst")).FullName;
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task Move_with_skip_keeps_a_source_file_that_was_not_copied()
    {
        Write(_src, "a.txt", "new");
        Write(_dst, "a.txt", "old");

        var job = await RunAsync(await LocalAsync(_src, "a.txt"), TransferMode.Move, OverwritePolicy.Skip);

        Assert.Equal("new", Read(_src, "a.txt"));
        Assert.Equal("old", Read(_dst, "a.txt"));
        Assert.Equal((1, 1), (job.SkippedFiles, job.KeptSources));
    }

    [Fact]
    public async Task Move_with_skip_of_a_merged_folder_removes_only_what_was_copied()
    {
        Write(_src, "tree/sub/kept.txt", "new");
        Write(_src, "tree/sub/moved.txt", "moved");
        Write(_src, "tree/done/gone.txt", "gone");
        Write(_dst, "tree/sub/kept.txt", "old");

        var job = await RunAsync(await LocalAsync(_src, "tree"), TransferMode.Move, OverwritePolicy.Skip);

        Assert.Equal(["tree/sub/kept.txt"], Files(_src));
        Assert.False(Directory.Exists(Path.Combine(_src, "tree", "done")));
        Assert.Equal(["tree/done/gone.txt", "tree/sub/kept.txt", "tree/sub/moved.txt"], Files(_dst));
        Assert.Equal("old", Read(_dst, "tree/sub/kept.txt"));
        Assert.Equal(1, job.KeptSources);
    }

    [Fact]
    public async Task Move_keeps_files_added_after_the_scan()
    {
        Write(_src, "tree/sub/a.txt", "a");
        _hooked.OnOpenRead = _ =>
        {
            Write(_src, "tree/sub/late.txt", "late");
            Write(_src, "tree/fresh/late.txt", "late");
        };

        var job = await RunAsync(Hooked(_src, "tree"), TransferMode.Move, OverwritePolicy.Skip);

        Assert.Equal(["tree/fresh/late.txt", "tree/sub/late.txt"], Files(_src));
        Assert.Equal(["tree/sub/a.txt"], Files(_dst));
        Assert.True(job.KeptSources > 0);
    }

    [Fact]
    public async Task Move_keeps_a_source_changed_after_it_was_copied()
    {
        Write(_src, "a.txt", "first");
        Write(_src, "b.txt", "first");
        string? copied = null;
        _hooked.OnOpenRead = path =>
        {
            if (copied is null)
            {
                copied = Path.GetFileName(path);
            }
            else
            {
                Write(_src, copied, "edited later"); // The other file is being copied by now.
            }
        };

        var job = new VfsTransferJob(_router, [Hooked(_src, "a.txt"), Hooked(_src, "b.txt")], _dst, TransferMode.Move, OverwritePolicy.Skip);
        await job.ExecuteAsync(new Sink(), Token);

        Assert.Equal([copied!], Files(_src));
        Assert.Equal("edited later", Read(_src, copied!));
        Assert.Equal(1, job.KeptSources);
    }

    [Fact]
    public async Task Move_onto_the_same_folder_seen_through_another_provider_keeps_the_file()
    {
        Write(_src, "a.txt", "content");
        File.SetLastWriteTimeUtc(Path.Combine(_src, "a.txt"), new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        // Usually refused, because the job itself is reading the target; either way the only copy must survive.
        await Record.ExceptionAsync(() => new VfsTransferJob(_router, [Hooked(_src, "a.txt")], _src, TransferMode.Move, OverwritePolicy.Overwrite).ExecuteAsync(new Sink(), Token));

        Assert.Equal("content", Read(_src, "a.txt"));
    }

    [Fact]
    public async Task Move_across_providers_removes_everything_it_copied()
    {
        Write(_src, "tree/sub/a.txt", "a");
        Directory.CreateDirectory(Path.Combine(_src, "tree", "empty"));

        var job = await RunAsync(Hooked(_src, "tree"), TransferMode.Move, OverwritePolicy.Overwrite);

        Assert.Empty(Directory.GetFileSystemEntries(_src));
        Assert.Equal(["tree/sub/a.txt"], Files(_dst));
        Assert.True(Directory.Exists(Path.Combine(_dst, "tree", "empty")));
        Assert.Equal(0, job.KeptSources);
    }

    [Fact]
    public async Task Move_leaves_a_folder_link_it_did_not_follow()
    {
        Write(_root, "elsewhere/x.txt", "x");
        Write(_src, "tree/a.txt", "a");
        var link = Path.Combine(_src, "tree", "link");
        Link(() => Directory.CreateSymbolicLink(link, Path.Combine(_root, "elsewhere")));

        await RunAsync(Hooked(_src, "tree"), TransferMode.Move, OverwritePolicy.Skip);

        Assert.NotNull(new DirectoryInfo(link).LinkTarget);
        Assert.Equal("x", Read(_root, "elsewhere/x.txt"));
        Assert.False(File.Exists(Path.Combine(_src, "tree", "a.txt")));
    }

    [Theory]
    [InlineData(TransferMode.Copy)]
    [InlineData(TransferMode.Move)]
    public async Task A_read_error_halfway_leaves_the_old_target_and_the_source(TransferMode mode)
    {
        Write(_src, "a.txt", "new content");
        Write(_dst, "a.txt", "old");
        _hooked.Wrap = stream => new HalfwayStream(stream, () => throw new IOException("connection reset"));

        await Assert.ThrowsAsync<IOException>(() => RunAsync(Hooked(_src, "a.txt"), mode, OverwritePolicy.Overwrite));

        Assert.Equal("old", Read(_dst, "a.txt"));
        Assert.Equal("new content", Read(_src, "a.txt"));
        Assert.Equal(["a.txt"], Files(_dst));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancelling_halfway_leaves_the_target_as_it_was(bool existed)
    {
        Write(_src, "a.txt", "new content");
        if (existed)
        {
            Write(_dst, "a.txt", "old");
        }

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        _hooked.Wrap = stream => new HalfwayStream(stream, cancel.Cancel);
        var job = new VfsTransferJob(_router, [Hooked(_src, "a.txt")], _dst, TransferMode.Move, OverwritePolicy.Overwrite);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => job.ExecuteAsync(new Sink(), cancel.Token));

        Assert.Equal("new content", Read(_src, "a.txt"));
        Assert.Equal(existed ? ["a.txt"] : [], Files(_dst));
        if (existed)
        {
            Assert.Equal("old", Read(_dst, "a.txt"));
        }
    }

    [Fact]
    public async Task Overwriting_replaces_the_whole_content_and_leaves_no_staging_file()
    {
        Write(_src, "a.txt", "new");
        Write(_dst, "a.txt", "much longer old content");

        await RunAsync(await LocalAsync(_src, "a.txt"), TransferMode.Copy, OverwritePolicy.Overwrite);

        Assert.Equal("new", Read(_dst, "a.txt"));
        Assert.Equal(["a.txt"], Files(_dst));
    }

    [Fact]
    public async Task A_target_in_use_is_refused_before_anything_is_written()
    {
        Write(_dst, "a.txt", "old");
        await using (new FileStream(Path.Combine(_dst, "a.txt"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await Assert.ThrowsAnyAsync<IOException>(() => _router.BeginWriteAsync(Path.Combine(_dst, "a.txt"), overwrite: true, Token));
        }

        Assert.Equal(["a.txt"], Files(_dst));
        Assert.Equal("old", Read(_dst, "a.txt"));
    }

    [Fact]
    public async Task Overwriting_keeps_unix_permissions_and_writes_through_a_link()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix permissions");
        Write(_dst, "real.txt", "old");
        var real = Path.Combine(_dst, "real.txt");
        var link = Path.Combine(_dst, "link.txt");
        const UnixFileMode Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupExecute;
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(real, Mode);
        }

        File.CreateSymbolicLink(link, "real.txt");
        await using (var write = await _router.BeginWriteAsync(link, overwrite: true, Token))
        {
            await write.Stream.WriteAsync("new"u8.ToArray(), Token);
            await write.CommitAsync(Token);
        }

        Assert.Equal("new", Read(_dst, "real.txt"));
        Assert.Equal("real.txt", new FileInfo(link).LinkTarget);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(Mode, File.GetUnixFileMode(real));
        }
    }

    [Fact]
    public async Task A_write_without_overwrite_never_replaces_a_file_that_appeared_meanwhile()
    {
        var target = Path.Combine(_dst, "a.txt");
        await using (var write = await _router.BeginWriteAsync(target, overwrite: false, Token))
        {
            await write.Stream.WriteAsync("ours"u8.ToArray(), Token);
            Write(_dst, "a.txt", "theirs");
            await Assert.ThrowsAnyAsync<IOException>(async () => await write.CommitAsync(Token));
        }

        Assert.Equal("theirs", Read(_dst, "a.txt"));
        Assert.Equal(["a.txt"], Files(_dst));
    }

    [Fact]
    public async Task Native_move_replaces_a_file_on_the_same_volume()
    {
        Write(_src, "a.txt", "new");
        Write(_dst, "a.txt", "old");

        await RunAsync(await LocalAsync(_src, "a.txt"), TransferMode.Move, OverwritePolicy.Overwrite);

        Assert.Empty(Files(_src));
        Assert.Equal("new", Read(_dst, "a.txt"));
    }

    [Fact]
    public async Task Native_move_across_volumes_replaces_the_target_only_with_a_complete_copy()
    {
        var other = OtherVolume();
        try
        {
            Write(other, "a.txt", "new");
            Write(other, "folder/b.txt", "b");
            Write(_dst, "a.txt", "old");
            using var cancelled = new CancellationTokenSource();
            await cancelled.CancelAsync();
            var plugin = new LocalFileSystemPlugin();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await plugin.MoveAsync(Path.Combine(other, "a.txt"), Path.Combine(_dst, "a.txt"), overwrite: true, cancelled.Token));
            Assert.Equal("old", Read(_dst, "a.txt"));
            Assert.Equal("new", Read(other, "a.txt"));
            Assert.Equal(["a.txt"], Files(_dst));

            await RunAsync(await LocalAsync(other, "a.txt"), TransferMode.Move, OverwritePolicy.Overwrite);
            await RunAsync(await LocalAsync(other, "folder"), TransferMode.Move, OverwritePolicy.Overwrite);
            Assert.Equal("new", Read(_dst, "a.txt"));
            Assert.Equal(["a.txt", "folder/b.txt"], Files(_dst));
            Assert.Empty(Directory.GetFileSystemEntries(other));
        }
        finally
        {
            Directory.Delete(other, recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Native_move_across_volumes_keeps_a_source_changed_while_it_was_copied(bool existed)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows refuses the writer: the move holds the source open");
        Write(_src, "a.txt", "first");
        if (existed)
        {
            Write(_dst, "a.txt", "old");
        }

        await Assert.ThrowsAsync<IOException>(async () => await LocalStagedWrite.CopyAcrossAsync(
            Path.Combine(_src, "a.txt"), Path.Combine(_dst, "a.txt"), overwrite: true,
            (from, to) =>
            {
                File.Copy(from, to);
                Edit(from, "later");
            },
            Swap, Token));

        Assert.Equal("later", Read(_src, "a.txt"));
        Assert.Equal(existed ? ["a.txt"] : [], Files(_dst));
        if (existed)
        {
            Assert.Equal("old", Read(_dst, "a.txt"));
        }
    }

    [Fact]
    public async Task Native_move_across_volumes_keeps_a_source_changed_while_the_swap_was_retried()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows refuses the writer: the move holds the source open");
        Write(_src, "a.txt", "first");
        Write(_dst, "a.txt", "old");

        await Assert.ThrowsAsync<IOException>(async () => await LocalStagedWrite.CopyAcrossAsync(
            Path.Combine(_src, "a.txt"), Path.Combine(_dst, "a.txt"), overwrite: true, (from, to) => File.Copy(from, to),
            (staging, target, overwrite) =>
            {
                Edit(Path.Combine(_src, "a.txt"), "later");
                return Swap(staging, target, overwrite);
            },
            Token));

        Assert.Equal("later", Read(_src, "a.txt"));
        Assert.Equal("first", Read(_dst, "a.txt"));
        Assert.Equal(["a.txt"], Files(_dst));
    }

    [Fact]
    public async Task Native_move_across_volumes_refuses_an_incomplete_copy()
    {
        Write(_src, "a.txt", "whole content");
        Write(_dst, "a.txt", "old");

        await Assert.ThrowsAsync<IOException>(async () => await LocalStagedWrite.CopyAcrossAsync(
            Path.Combine(_src, "a.txt"), Path.Combine(_dst, "a.txt"), overwrite: true, (_, to) => File.WriteAllText(to, "who"), Swap, Token));

        Assert.Equal("whole content", Read(_src, "a.txt"));
        Assert.Equal("old", Read(_dst, "a.txt"));
        Assert.Equal(["a.txt"], Files(_dst));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Native_move_without_overwrite_never_replaces_a_file(bool sameVolume)
    {
        var from = sameVolume ? _src : OtherVolume();
        try
        {
            Write(from, "a.txt", "new");
            Write(from, "b.txt", "b");
            Write(_dst, "a.txt", "old");
            var plugin = new LocalFileSystemPlugin();

            await Assert.ThrowsAsync<IOException>(async () => await plugin.MoveAsync(Path.Combine(from, "a.txt"), Path.Combine(_dst, "a.txt"), overwrite: false, Token));
            await plugin.MoveAsync(Path.Combine(from, "b.txt"), Path.Combine(_dst, "b.txt"), overwrite: false, Token);

            Assert.Equal(["a.txt"], Files(from));
            Assert.Equal("new", Read(from, "a.txt"));
            Assert.Equal("old", Read(_dst, "a.txt"));
            Assert.Equal("b", Read(_dst, "b.txt"));
            Assert.Equal(["a.txt", "b.txt"], Files(_dst));
        }
        finally
        {
            if (!sameVolume)
            {
                Directory.Delete(from, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Move_that_reads_less_than_the_file_holds_keeps_the_source_and_the_old_target()
    {
        Write(_src, "a.txt", "whole content");
        Write(_dst, "a.txt", "old");
        _hooked.Wrap = stream =>
        {
            stream.Dispose();
            return new MemoryStream("who"u8.ToArray()); // Ends early, without an error.
        };

        await Assert.ThrowsAsync<IOException>(() => RunAsync(Hooked(_src, "a.txt"), TransferMode.Move, OverwritePolicy.Overwrite));

        Assert.Equal("whole content", Read(_src, "a.txt"));
        Assert.Equal("old", Read(_dst, "a.txt"));
        Assert.Equal(["a.txt"], Files(_dst));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Move_keeps_a_source_it_cannot_check(bool sizeUnknown)
    {
        Write(_src, "tree/a.txt", "a");
        _hooked.Describe = entry => entry.IsContainer ? entry : sizeUnknown ? entry with { Size = -1 } : null;

        var job = await RunAsync(Hooked(_src, "tree"), TransferMode.Move, OverwritePolicy.Skip);

        Assert.Equal(["tree/a.txt"], Files(_src));
        Assert.Equal("a", Read(_dst, "tree/a.txt"));
        Assert.Equal(1, job.KeptSources);
    }

    [Fact]
    public async Task Panel_provide_that_fails_halfway_leaves_the_old_file()
    {
        Write(_dst, "a.bin", "old");
        var job = new PanelProvideJob(
            new ProvidingSession(new ProvideResult([new ProvidedFile("a.bin", Url: new Uri("https://example.test/a")), new ProvidedFile("b.txt", Text: "b")])),
            new PanelProvider("p", "P"), ["r"], _router, _dst, OverwritePolicy.Overwrite,
            (_, _) => Task.FromResult<Stream>(new HalfwayStream(new MemoryStream(new byte[100]), () => throw new IOException("connection reset"))));

        await job.ExecuteAsync(new Sink(), Token);

        var error = Assert.Single(job.Errors);
        Assert.Contains("connection reset", error, StringComparison.Ordinal);
        Assert.DoesNotContain("częściowo", error, StringComparison.Ordinal);
        Assert.Equal("old", Read(_dst, "a.bin"));
        Assert.Equal(["a.bin", "b.txt"], Files(_dst));
    }

    [Fact]
    public async Task Packing_onto_an_existing_archive_fails_without_deleting_it()
    {
        Write(_src, "a.txt", "a");
        Write(_dst, "old.zip", "precious");
        var job = new VfsPackJob(_router, (_, _, _, _) => ValueTask.CompletedTask, [await LocalAsync(_src, "a.txt")], Path.Combine(_dst, "old.zip"));

        await Assert.ThrowsAnyAsync<IOException>(() => job.ExecuteAsync(new Sink(), Token));

        Assert.Equal("precious", Read(_dst, "old.zip"));
    }

    /// <summary>The servers of <see cref="RemoteServerTests"/>.</summary>
    [Theory]
    [InlineData("C4K_TEST_SFTP")]
    [InlineData("C4K_TEST_FTP")]
    public async Task Move_from_a_server_deletes_only_what_it_copied(string variable)
    {
        var server = Environment.GetEnvironmentVariable(variable);
        Assert.SkipWhen(string.IsNullOrEmpty(server), variable + " is not set");
        await using var remote = new RemoteTransferVfsPlugin();
        var url = new Uri(server!);
        var user = url.UserInfo.Split(':', 2);
        remote.SetCredentials($"{url.Scheme}://{user[0]}@{url.Host}:{url.Port}", new System.Net.NetworkCredential(user[0], Uri.UnescapeDataString(user[1])));
        _router.Register(remote);
        Write(_src, "tree/sub/moved.txt", "moved");
        Write(_src, "tree/sub/kept.txt", "new");
        Write(_src, "tree/gone/x.txt", "x");
        Write(_dst, "tree/sub/kept.txt", "old");
        var root = _router.Combine(server!, "c4k-" + Guid.NewGuid().ToString("N")[..8]);
        await _router.CreateDirectoryAsync(root, Token);
        try
        {
            await new VfsTransferJob(_router, [await LocalAsync(_src, "tree")], root, TransferMode.Copy, OverwritePolicy.Skip).ExecuteAsync(new Sink(), Token);
            var tree = _router.Combine(root, "tree");

            var skip = await RunAsync((await _router.GetEntryAsync(tree, Token))!.Value, TransferMode.Move, OverwritePolicy.Skip);

            Assert.Equal(1, skip.KeptSources);
            Assert.Equal("old", Read(_dst, "tree/sub/kept.txt"));
            Assert.Equal("moved", Read(_dst, "tree/sub/moved.txt"));
            var sub = _router.Combine(tree, "sub");
            Assert.NotNull(await _router.GetEntryAsync(_router.Combine(sub, "kept.txt"), Token));
            Assert.Null(await _router.GetEntryAsync(_router.Combine(sub, "moved.txt"), Token));
            Assert.Null(await _router.GetEntryAsync(_router.Combine(tree, "gone"), Token));

            await RunAsync((await _router.GetEntryAsync(tree, Token))!.Value, TransferMode.Move, OverwritePolicy.Overwrite);
            Assert.Equal("new", Read(_dst, "tree/sub/kept.txt"));
            Assert.Null(await _router.GetEntryAsync(tree, Token));
        }
        finally
        {
            await _router.DeleteAsync(root, recursive: true, CancellationToken.None);
        }
    }

    private async Task<VfsTransferJob> RunAsync(VfsEntry source, TransferMode mode, OverwritePolicy overwrite)
    {
        var job = new VfsTransferJob(_router, [source], _dst, mode, overwrite);
        await job.ExecuteAsync(new Sink(), Token);
        return job;
    }

    private async Task<VfsEntry> LocalAsync(string folder, string name) => (await _router.GetEntryAsync(Path.Combine(folder, name), Token))!.Value;

    private static VfsEntry Hooked(string folder, string name)
    {
        var path = Path.Combine(folder, name);
        return new VfsEntry(name, HookedProvider.Prefix + path, Directory.Exists(path) ? VfsEntryKind.Directory : VfsEntryKind.File);
    }

    private static void Write(string folder, string name, string text)
    {
        var path = Path.Combine(folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    /// <summary>Changes a file the way another program does, with a time that differs even on a coarse file system.</summary>
    private static void Edit(string path, string text)
    {
        using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            stream.Write(System.Text.Encoding.UTF8.GetBytes(text));
        }

        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
    }

    private static ValueTask Swap(string staging, string target, bool overwrite)
    {
        File.Move(staging, target, overwrite);
        return ValueTask.CompletedTask;
    }

    private static string Read(string folder, string name) => File.ReadAllText(Path.Combine(folder, name));

    /// <summary>Every file under the folder, staging leftovers included, relative with '/'.</summary>
    private static List<string> Files(string folder) =>
        [.. Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(folder, f).Replace('\\', '/')).Order(StringComparer.Ordinal)];

    private static void Link(Action create)
    {
        try
        {
            create();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("Creating symbolic links is not allowed here: " + ex.Message);
        }
    }

    /// <summary>A folder on a volume other than the temp folder's; <c>/dev/shm</c> is its own tmpfs on Linux.</summary>
    private static string OtherVolume()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() && Directory.Exists("/dev/shm") && !Path.GetTempPath().StartsWith("/dev/shm", StringComparison.Ordinal), "No second volume");
        return Directory.CreateDirectory("/dev/shm/c4k-safety-" + Guid.NewGuid().ToString("N")).FullName;
    }

    private sealed class Sink : IProgress<JobMetrics>
    {
        public void Report(JobMetrics value)
        {
        }
    }

    /// <summary>The local disk under another scheme (so moves become copy + delete), with hooks around reads.</summary>
    private sealed class HookedProvider : IVfsProviderPlugin
    {
        public const string Prefix = "hook://";

        private readonly LocalFileSystemPlugin _inner = new();

        public Action<string>? OnOpenRead { get; set; }

        public Func<Stream, Stream>? Wrap { get; set; }

        /// <summary>What <see cref="GetEntryAsync"/> says about a file; the identity by default.</summary>
        public Func<VfsEntry, VfsEntry?> Describe { get; set; } = entry => entry;

        public string Id => "test.hook";

        public string DisplayName => "Hook";

        public PluginManifest Manifest { get; } = new("test.hook", "Hook", "1.0.0", "tests", "hook", []);

        public IReadOnlyList<string> Schemes { get; } = ["hook"];

        public VfsCapabilities Capabilities => VfsCapabilities.Read | VfsCapabilities.Delete;

        public async IAsyncEnumerable<VfsEntry> EnumerateAsync(string path, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await foreach (var entry in _inner.EnumerateAsync(Local(path), cancellationToken))
            {
                yield return entry with { Path = Prefix + entry.Path };
            }
        }

        public async ValueTask<VfsEntry?> GetEntryAsync(string path, CancellationToken cancellationToken) =>
            await _inner.GetEntryAsync(Local(path), cancellationToken) is { } entry ? Describe(entry with { Path = path }) : null;

        public string? GetParentPath(string path) => _inner.GetParentPath(Local(path)) is { } parent ? Prefix + parent : null;

        public string Combine(string directoryPath, string name) => Prefix + _inner.Combine(Local(directoryPath), name);

        public async ValueTask<Stream> OpenReadAsync(string path, CancellationToken cancellationToken)
        {
            OnOpenRead?.Invoke(path);
            var stream = await _inner.OpenReadAsync(Local(path), cancellationToken);
            return Wrap?.Invoke(stream) ?? stream;
        }

        public ValueTask DeleteAsync(string path, bool recursive, CancellationToken cancellationToken) =>
            _inner.DeleteAsync(Local(path), recursive, cancellationToken);

        private static string Local(string path) => path[Prefix.Length..];
    }

    /// <summary>Gives a few bytes, then runs <paramref name="then"/> (which throws or cancels) before the next read.</summary>
    private sealed class HalfwayStream(Stream inner, Action then) : Stream
    {
        private bool _started;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_started)
            {
                then();
                cancellationToken.ThrowIfCancellationRequested();
            }

            _started = true;
            return await inner.ReadAsync(buffer[..Math.Min(4, buffer.Length)], cancellationToken);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class ProvidingSession(ProvideResult result) : IPanelSession
    {
        public TimeSpan? RefreshInterval => null;

        public IReadOnlyList<PanelAction> Actions => [];

        public Task<PanelSnapshot> LoadAsync(PanelRequest request, IProgress<string>? progress, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<PanelDetails?> GetDetailsAsync(string rowId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<string?> ExecuteActionAsync(string actionId, IReadOnlyList<string> rowIds, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<ProvideResult> ProvideAsync(string providerId, IReadOnlyList<string> rowIds, IProgress<TransferProgress>? progress, CancellationToken ct) => Task.FromResult(result);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
