using Commander4K.PluginSdk;

namespace Commander4K.Core.Vfs;

public static class PanelMarks
{
    public static HashSet<string> Create(string path) =>
        new(!OperatingSystem.IsWindows() && VfsPath.GetScheme(path) == VfsPath.FileScheme
            ? StringComparer.Ordinal
            : StringComparer.OrdinalIgnoreCase);
}
