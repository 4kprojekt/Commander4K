using Commander4K.PluginSdk;

namespace Commander4K.Core.Mcp;

public static class McpSelection
{
    public static (int Requested, IReadOnlyList<string> Missing, int? CursorIndex) Apply(
        List<VfsEntry> entries, HashSet<string> marked, IReadOnlyList<string> names, string? cursor)
    {
        var rows = new Dictionary<string, int>(marked.Comparer);
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i].Kind is not (VfsEntryKind.ParentLink or VfsEntryKind.Action or VfsEntryKind.Service))
            {
                rows.TryAdd(entries[i].Name, i);
            }
        }

        marked.Clear();
        var missing = new List<string>();
        var requested = 0;
        foreach (var name in names.Distinct(marked.Comparer))
        {
            requested++;
            if (rows.TryGetValue(name, out var index))
            {
                marked.Add(entries[index].Path);
            }
            else
            {
                missing.Add(name);
            }
        }

        return (requested, missing, cursor is not null && rows.TryGetValue(cursor, out var row) ? row : null);
    }
}
