using Commander4K.Core.Plugins;

namespace Commander4K.Core.Tests;

/// <summary>Installing over an earlier version: ids that look like working folders, failures half way, and downgrades.</summary>
public sealed class PluginInstallSafetyTests : IDisposable
{
    private const string Stamp = "00000000000000ff";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "c4k-install-" + Guid.NewGuid().ToString("N"));

    public PluginInstallSafetyTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    // ---- ids that contain ".new-" ----

    [Theory]
    [InlineData("acme.new-tools")]
    [InlineData("acme.new-1234abcd")] // Exactly what older app versions named their working folders.
    public void Installing_a_plugin_keeps_another_whose_id_looks_like_a_working_folder(string other)
    {
        Install(other, "1.0.0");
        Install("acme", "1.0.0");
        Install("acme", "1.1.0");

        Assert.Equal(["acme", other], Discovered());
        Assert.Equal("code 1.0.0", Code(other));
    }

    [Fact]
    public void Working_folders_of_every_app_version_are_hidden_and_removed_by_the_next_install()
    {
        Install("acme", "1.0.0");
        Write("acme.new-1234abcd", "acme", "0.9.0");
        Write("acme~new-" + Stamp, "acme", "0.9.0");
        Write("acme~old-" + Stamp, "acme", "0.9.0");
        Assert.Equal(["acme"], Discovered());

        Install("acme", "1.1.0");

        Assert.Equal(["acme"], Folders());
        Assert.Equal("code 1.1.0", Code("acme"));
    }

    // ---- failures ----

    [Fact]
    public void A_refused_rename_falls_back_to_copying()
    {
        Install("acme", "1.0.0");
        var files = new BrokenOperations { MoveFails = (source, _) => source.Contains("~new-", StringComparison.Ordinal) };

        Install("acme", "2.0.0", files);

        Assert.Equal("code 2.0.0", Code("acme"));
        Assert.False(File.Exists(Path.Combine(_root, "acme", "only-1.0.0.txt")));
        Assert.Equal(["acme"], Folders());
    }

    [Theory]
    [InlineData("main.py")]
    [InlineData("plugin.json")]
    public void The_old_version_returns_when_moving_and_copying_both_fail(string failingFile)
    {
        Install("acme", "1.0.0");
        var before = Snapshot("acme");
        var files = new BrokenOperations
        {
            MoveFails = (source, _) => source.Contains("~new-", StringComparison.Ordinal),
            CopyFails = source => Path.GetFileName(source) == failingFile,
        };

        Assert.Throws<IOException>(() => Install("acme", "2.0.0", files));

        Assert.Equal(before, Snapshot("acme"));
        Assert.Equal(["acme"], Folders());
        Assert.Equal(["acme"], Discovered());
    }

    [Fact]
    public void A_locked_installed_folder_is_left_untouched()
    {
        Install("acme", "1.0.0");
        var before = Snapshot("acme");

        Assert.Throws<IOException>(() => Install("acme", "2.0.0", new BrokenOperations { MoveFails = (source, _) => !source.Contains("~new-", StringComparison.Ordinal) }));

        Assert.Equal(before, Snapshot("acme"));
        Assert.Equal(["acme"], Folders());
    }

    [Fact]
    public void The_old_version_still_loads_when_it_cannot_even_be_renamed_back()
    {
        Install("acme", "1.0.0");
        var files = new BrokenOperations
        {
            MoveFails = (source, _) => source.Contains('~', StringComparison.Ordinal),
            CopyFails = source => Path.GetFileName(source) == "plugin.json",
            DeleteFails = folder => !folder.Contains('~', StringComparison.Ordinal),
        };

        var error = Assert.Throws<IOException>(() => Install("acme", "2.0.0", files));

        var kept = Assert.Single(ManifestReader.Discover([_root]));
        Assert.Contains(kept.Folder, error.Message, StringComparison.Ordinal);
        Assert.Equal("1.0.0", kept.Manifest!.Version);
        Assert.True(kept.IsValid);

        // The next install puts it back first; a failure then still leaves the old version, in its own folder.
        Assert.Throws<IOException>(() => Install("acme", "2.0.0", new BrokenOperations { MoveFails = (source, _) => !source.Contains('~', StringComparison.Ordinal) }));
        Assert.Equal("code 1.0.0", Code("acme"));
        Install("acme", "2.0.0");
        Assert.Equal("code 2.0.0", Code("acme"));
        Assert.Equal(["acme"], Folders());
    }

    [Fact]
    public void An_install_cut_short_after_the_rename_keeps_the_old_version()
    {
        Write("acme~old-" + Stamp, "acme", "1.0.0");
        Write("acme~new-" + Stamp, "acme", "2.0.0");
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(_root, "acme")).FullName, "main.py"), "half copied");

        Assert.Equal("1.0.0", Assert.Single(ManifestReader.Discover([_root])).Manifest!.Version);
    }

    [Fact]
    public void A_failed_first_install_leaves_nothing_behind()
    {
        Assert.Throws<IOException>(() => Install("acme", "1.0.0", new BrokenOperations { MoveFails = (_, _) => true, CopyFails = source => source.EndsWith("plugin.json", StringComparison.Ordinal) }));
        Assert.Empty(Folders());
    }

    [Fact]
    public void Replacing_a_linked_folder_never_deletes_the_files_behind_the_link()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Creating links needs extra rights on Windows");
        var checkout = Path.Combine(_root, "checkout");
        var plugins = Path.Combine(_root, "plugins");
        Directory.CreateDirectory(plugins);
        Write("checkout", "acme", "1.0.0");
        Directory.CreateSymbolicLink(Path.Combine(plugins, "acme"), checkout);

        PluginAuthoring.Install(Draft("acme", "2.0.0", plugins), overwrite: true);

        Assert.Equal("code 1.0.0", Code("checkout"));
        Assert.True(File.Exists(Path.Combine(checkout, "plugin.json")));
        Assert.Equal("code 2.0.0", File.ReadAllText(Path.Combine(plugins, "acme", "main.py")));
        Assert.Single(Directory.GetDirectories(plugins));
    }

    // ---- consent ----

    [Fact]
    public void Consent_is_taken_back_by_an_install_and_kept_by_a_failed_one()
    {
        var approvals = new PluginApprovalStore(Path.Combine(_root, "approvals.json"));
        Install("acme", "1.0.0");
        var installed = ManifestReader.Read(Path.Combine(_root, "acme")).Manifest!;
        approvals.Approve(installed);

        Assert.Throws<IOException>(() => PluginAuthoring.InstallWithConsent(Draft("acme", "2.0.0", _root), approvals, approve: false, null, new BrokenOperations { MoveFails = (_, _) => true }));
        Assert.True(approvals.IsApproved(installed));
        Assert.True(new PluginApprovalStore(Path.Combine(_root, "approvals.json")).IsApproved(installed));

        Assert.False(PluginAuthoring.InstallWithConsent(Draft("acme", "2.0.0", _root), approvals, approve: false, null));
        Assert.False(approvals.IsApproved(installed));
        Assert.False(new PluginApprovalStore(Path.Combine(_root, "approvals.json")).IsApproved(installed));
    }

    [Fact]
    public async Task A_failed_install_never_gives_its_consent_to_code_installed_in_parallel()
    {
        var approvals = Approvals();
        Install("acme", "1.0.0");
        approvals.Approve(ManifestReader.Read(Path.Combine(_root, "acme")).Manifest!);
        var second = Draft("acme", "2.0.0", _root);
        Task? parallel = null;
        var overtook = false;
        var failing = new BrokenOperations
        {
            MoveFails = (_, _) =>
            {
                // The first install holds the old consent now; the second one must wait until it has been put back.
                if (parallel is null)
                {
                    parallel = Task.Factory.StartNew(() => PluginAuthoring.InstallWithConsent(second, approvals, approve: false, null), TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                    overtook = parallel.Wait(300, TestContext.Current.CancellationToken);
                }

                return true;
            },
        };

        Assert.Throws<IOException>(() => PluginAuthoring.InstallWithConsent(Draft("acme", "1.5.0", _root), approvals, approve: true, null, failing));
        await parallel!;

        Assert.False(overtook);
        Assert.Equal("code 2.0.0", Code("acme"));
        Assert.False(approvals.IsApproved(second.Manifest));
        Assert.False(Approvals().IsApproved(second.Manifest));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_answer_given_during_a_failed_install_stays(bool enable)
    {
        var approvals = Approvals();
        Install("acme", "1.0.0");
        var installed = ManifestReader.Read(Path.Combine(_root, "acme")).Manifest!;
        approvals.Approve(installed);
        var files = new BrokenOperations
        {
            MoveFails = (_, _) =>
            {
                if (enable)
                {
                    approvals.Approve(installed);
                }
                else
                {
                    approvals.Disable("acme");
                }

                return true;
            },
        };

        Assert.Throws<IOException>(() => PluginAuthoring.InstallWithConsent(Draft("acme", "2.0.0", _root), approvals, approve: false, null, files));

        Assert.Equal(enable, approvals.IsApproved(installed));
    }

    [Fact]
    public void Consent_given_to_the_old_code_during_an_install_does_not_reach_the_new_code()
    {
        var approvals = Approvals();
        Install("acme", "1.0.0");
        var installed = ManifestReader.Read(Path.Combine(_root, "acme")).Manifest!;
        var files = new BrokenOperations
        {
            MoveFails = (_, _) =>
            {
                approvals.Approve(installed);
                return false;
            },
        };

        PluginAuthoring.InstallWithConsent(Draft("acme", "2.0.0", _root), approvals, approve: false, null, files);

        Assert.False(approvals.IsApproved(installed));
    }

    [Fact]
    public void A_catalog_install_is_approved_together_with_its_files()
    {
        var approvals = Approvals();
        var draft = Draft("acme", "1.0.0", _root);

        Assert.True(PluginAuthoring.InstallWithConsent(draft, approvals, approve: true, [_root]));

        Assert.True(Approvals().IsApproved(draft.Manifest));
        Assert.Equal("1.0.0", approvals.Get("acme")!.Version);
    }

    // ---- the manifest's file name ----

    [Theory]
    [InlineData("Plugin.json")]
    [InlineData("./PLUGIN.JSON")]
    public void A_manifest_named_in_another_case_is_installed_as_plugin_json(string name)
    {
        Install("acme", "1.0.0");
        var files = Files("acme", "2.0.0").Select(f => f.Path == "plugin.json" ? f with { Path = name } : f).ToList();

        PluginAuthoring.Install(PluginAuthoring.Prepare(files, _root, _ => null), overwrite: true);

        Assert.Equal("2.0.0", Assert.Single(ManifestReader.Discover([_root])).Manifest!.Version);
        Assert.Contains("plugin.json", Snapshot("acme").Keys);
        Assert.Equal(3, Snapshot("acme").Count);
    }

    [Fact]
    public void Two_manifests_that_differ_only_in_case_are_refused()
    {
        GeneratedFile[] files = [.. Files("acme", "1.0.0"), Files("acme", "2.0.0")[0] with { Path = "Plugin.json" }];
        Assert.Throws<InvalidOperationException>(() => PluginAuthoring.Prepare(files, _root, _ => null));
    }

    [Theory]
    [InlineData("plugin.json")]
    [InlineData("main.py")]
    public void Files_that_are_not_a_plugin_never_replace_the_installed_one(string missing)
    {
        Install("acme", "1.0.0");
        var before = Snapshot("acme");
        var draft = Draft("acme", "2.0.0", _root);

        Assert.Throws<InvalidOperationException>(() => PluginAuthoring.Install(draft with { Files = [.. draft.Files.Where(f => f.Path != missing)] }, overwrite: true));

        Assert.Equal(before, Snapshot("acme"));
        Assert.Equal(["acme"], Folders());
    }

    // ---- downgrades from the catalog ----

    [Fact]
    public void A_newer_version_installed_while_the_dialog_was_open_is_not_replaced()
    {
        var approvals = Approvals();
        Install("acme", "1.0.0");
        var offered = Draft("acme", "1.5.0", _root); // what the dialog shows
        Install("acme", "2.0.0");
        var installed = ManifestReader.Read(Path.Combine(_root, "acme")).Manifest!;
        approvals.Approve(installed);

        Assert.Throws<InvalidOperationException>(() => PluginAuthoring.InstallWithConsent(offered, approvals, approve: true, [_root]));

        Assert.Equal("code 2.0.0", Code("acme"));
        Assert.True(approvals.IsApproved(installed));
        Assert.Equal("2.0.0", approvals.Get("acme")!.Version);
    }

    [Fact]
    public async Task The_version_check_waits_for_an_install_in_progress()
    {
        var approvals = Approvals();
        Install("acme", "1.0.0");
        var older = Draft("acme", "1.5.0", _root);
        var newer = Draft("acme", "2.0.0", _root);
        Task? parallel = null;
        var files = new BrokenOperations
        {
            MoveFails = (_, _) =>
            {
                // On disk there is still 1.0.0: checked now, 1.5.0 would look like an update and then replace 2.0.0.
                if (parallel is null)
                {
                    parallel = Task.Factory.StartNew(() => PluginAuthoring.InstallWithConsent(older, approvals, approve: true, [_root]), TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                    Thread.Sleep(300);
                }

                return false;
            },
        };

        Assert.True(PluginAuthoring.InstallWithConsent(newer, approvals, approve: true, [_root], files));
        await Assert.ThrowsAsync<InvalidOperationException>(() => parallel!);

        Assert.Equal("code 2.0.0", Code("acme"));
        Assert.Equal("2.0.0", approvals.Get("acme")!.Version);
        Assert.True(approvals.IsApproved(newer.Manifest));
    }

    [Theory]
    [InlineData("1.2.0", "1.2.0", CatalogPluginState.Current)]
    [InlineData("1.2.0", "1.2.0+build.7", CatalogPluginState.Current)]
    [InlineData("1.2.0", "1.10.0", CatalogPluginState.Update)]
    [InlineData("1.2.0-beta.1", "1.2.0", CatalogPluginState.Update)]
    [InlineData("1.10.0", "1.9.0", CatalogPluginState.InstalledIsNewer)]
    [InlineData("1.2.0", "1.2.0-beta.1", CatalogPluginState.InstalledIsNewer)]
    [InlineData("not a version", "1.0.0", CatalogPluginState.Update)]
    [InlineData("1.0.0", "not a version", CatalogPluginState.Current)]
    public void Catalog_versions_are_compared_as_semantic_versions(string installed, string offered, CatalogPluginState expected)
    {
        Write("acme", "acme", installed);
        var discovered = ManifestReader.Discover([_root]);

        Assert.Equal(expected, PluginCatalogService.Compare("ACME", offered, discovered).State);
        var refusal = PluginCatalogService.DowngradeRefusal("acme", "Acme", offered, discovered);
        Assert.Equal(expected == CatalogPluginState.InstalledIsNewer, refusal is not null);
    }

    [Fact]
    public void The_newest_of_two_installed_copies_decides()
    {
        Write("copy", "acme", "1.0.0");
        Write("zcopy", "acme", "2.0.0");
        var discovered = ManifestReader.Discover([_root]);

        Assert.Equal(CatalogPluginState.InstalledIsNewer, PluginCatalogService.Compare("acme", "1.5.0", discovered).State);
        Assert.Equal(CatalogPluginState.NotInstalled, PluginCatalogService.Compare("acme.new-tools", "1.5.0", discovered).State);
        Assert.Null(PluginCatalogService.DowngradeRefusal("other", "Other", "0.1.0", discovered));
    }

    // ---- helpers ----

    private PluginApprovalStore Approvals() => new(Path.Combine(_root, "approvals.json"));

    private void Install(string id, string version, PluginFolderOperations? files = null) =>
        PluginAuthoring.Install(Draft(id, version, _root), overwrite: true, files ?? PluginFolderOperations.Default);

    private static PluginDraft Draft(string id, string version, string root) =>
        PluginAuthoring.Prepare([.. Files(id, version)], root, _ => null);

    private void Write(string folder, string id, string version)
    {
        Directory.CreateDirectory(Path.Combine(_root, folder));
        foreach (var file in Files(id, version))
        {
            File.WriteAllText(Path.Combine(_root, folder, file.Path), file.Content);
        }
    }

    private static GeneratedFile[] Files(string id, string version) =>
    [
        new("plugin.json", $$"""
            {
              "id": "{{id}}", "name": "{{id}}", "version": "{{version}}", "author": "Test", "description": "Test.",
              "runtime": { "type": "python", "entry": "main.py" }, "permissions": [],
              "contributes": { "commands": [ { "id": "hi", "title": "Hi", "category": "Test" } ] }
            }
            """),
        new("main.py", "code " + version),
        new($"only-{version.Replace(' ', '-')}.txt", "x"),
    ];

    private string Code(string folder) => File.ReadAllText(Path.Combine(_root, folder, "main.py"));

    private string[] Discovered() => [.. ManifestReader.Discover([_root]).Select(p => p.Manifest!.Id).Order(StringComparer.Ordinal)];

    private string[] Folders() => [.. Directory.GetDirectories(_root).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal)];

    private Dictionary<string, string> Snapshot(string folder) =>
        Directory.GetFiles(Path.Combine(_root, folder)).ToDictionary(f => Path.GetFileName(f), File.ReadAllText);

    /// <summary>A folder that something else holds open: chosen operations always fail, without waiting between attempts.</summary>
    private sealed class BrokenOperations : PluginFolderOperations
    {
        public Func<string, string, bool> MoveFails { get; init; } = (_, _) => false;

        public Func<string, bool> CopyFails { get; init; } = _ => false;

        public Func<string, bool> DeleteFails { get; init; } = _ => false;

        public override void MoveDirectory(string source, string target)
        {
            ThrowIf(MoveFails(Path.GetFileName(source), target));
            base.MoveDirectory(source, target);
        }

        public override void CopyFile(string source, string target)
        {
            ThrowIf(CopyFails(source));
            base.CopyFile(source, target);
        }

        public override void DeleteDirectory(string folder)
        {
            ThrowIf(DeleteFails(Path.GetFileName(folder)));
            base.DeleteDirectory(folder);
        }

        public override void Wait(int milliseconds)
        {
        }

        private static void ThrowIf(bool fails)
        {
            if (fails)
            {
                throw new IOException("Access denied.");
            }
        }
    }
}
