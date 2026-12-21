namespace Commander4K.Plugins.Tests;

internal static class GitTestSupport
{
    internal static void RequireGit()
    {
        var executable = OperatingSystem.IsWindows() ? "git.exe" : "git";
        var paths = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator);
        Assert.SkipUnless(paths.Any(path => File.Exists(Path.Combine(path, executable))), "git is not installed");
    }
}
