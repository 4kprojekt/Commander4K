using System.Runtime.InteropServices;

namespace Commander4K.Plugins.BuiltIn.Interop;

/// <summary>
/// A rename that refuses to cross volumes. <see cref="File.Move(string, string, bool)"/> silently turns into copy +
/// delete there: it writes straight over the old target and deletes a source that changed meanwhile.
/// </summary>
internal static partial class FileRename
{
    private const uint MoveFileReplaceExisting = 1;
    private const int ErrorNotSameDevice = 17;
    private const int Exdev = 18; // Same value on Linux and macOS.
    private const int MaxShortPath = 247;

    /// <summary>Renames a file, atomically also when it replaces one; <c>false</c> = the paths are on different volumes and nothing changed.</summary>
    public static bool TryMove(string source, string destination, bool overwrite)
    {
        if (OperatingSystem.IsWindows())
        {
            if (MoveFileEx(Extended(source), Extended(destination), overwrite ? MoveFileReplaceExisting : 0))
            {
                return true;
            }

            if (Marshal.GetLastPInvokeError() == ErrorNotSameDevice)
            {
                return false;
            }
        }
        else if (overwrite)
        {
            if (Rename(source, destination) == 0)
            {
                return true;
            }

            if (Marshal.GetLastPInvokeError() == Exdev)
            {
                return false;
            }
        }
        else if (Link(source, destination) == 0)
        {
            // rename(2) always replaces; a second name for the file does not. File.Move does the same.
            try
            {
                File.Delete(source);
            }
            catch
            {
                File.Delete(destination);
                throw;
            }

            return true;
        }
        else if (Marshal.GetLastPInvokeError() == Exdev)
        {
            return false;
        }

        // The same volume: it fails the same way, with .NET's exception, or copes with a file system without links.
        File.Move(source, destination, overwrite);
        return true;
    }

    /// <summary>Long paths need the <c>\\?\</c> form in raw Win32 calls.</summary>
    private static string Extended(string path)
    {
        var full = Path.GetFullPath(path);
        return full.Length <= MaxShortPath || full.StartsWith(@"\\?\", StringComparison.Ordinal) ? full
            : full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..]
            : @"\\?\" + full;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "MoveFileExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool MoveFileEx(string existingFileName, string newFileName, uint flags);

    [LibraryImport("libc", EntryPoint = "rename", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Rename(string oldPath, string newPath);

    [LibraryImport("libc", EntryPoint = "link", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Link(string oldPath, string newPath);
}
