using Commander4K.Core.Mcp;
using Commander4K.Core.Vfs;
using Commander4K.PluginSdk;

namespace Commander4K.Core.Tests;

public sealed class McpSelectionTests
{
    [Fact]
    public void LocalNamesUsePlatformCaseRulesForMarksCursorAndMissingNames()
    {
        var folder = OperatingSystem.IsWindows() ? @"C:\docs" : "/docs";
        var marks = PanelMarks.Create(folder);
        var rows = new List<VfsEntry>
        {
            new("A", Path.Combine(folder, "A"), VfsEntryKind.File),
            new("a", Path.Combine(folder, "a"), VfsEntryKind.File),
        };

        var result = McpSelection.Apply(rows, marks, ["A", "a", "a", "B", "b", "B"], "a");
        Assert.Equal(OperatingSystem.IsWindows() ? 2 : 4, result.Requested);
        Assert.Equal(OperatingSystem.IsWindows() ? 1 : 2, marks.Count);
        Assert.Equal(OperatingSystem.IsWindows() ? 0 : 1, result.CursorIndex);
        Assert.Equal(OperatingSystem.IsWindows() ? new[] { "B" } : ["B", "b"], result.Missing);

        McpSelection.Apply(rows, marks, ["a"], null);
        Assert.Single(marks);
        Assert.Contains(rows[1].Path, marks, marks.Comparer);
        Assert.Equal(OperatingSystem.IsWindows(), marks.Contains(rows[0].Path));
    }

    [Fact]
    public void VirtualPanelKeepsCaseInsensitiveMatchingAndSkipsParent()
    {
        var marks = PanelMarks.Create("smb://host/share");
        var result = McpSelection.Apply(
            [new("..", "smb://host", VfsEntryKind.ParentLink), new("A", "smb://host/share/A", VfsEntryKind.File)],
            marks, ["a", "A", ".."], "a");

        Assert.Equal(2, result.Requested);
        Assert.Equal(1, result.CursorIndex);
        Assert.Equal("..", Assert.Single(result.Missing));
        Assert.Equal("smb://host/share/A", Assert.Single(marks));
    }
}
