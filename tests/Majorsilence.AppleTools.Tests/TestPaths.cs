namespace Majorsilence.AppleTools.Tests;

internal static class TestPaths
{
    public static readonly string RepoRoot = FindRepoRoot();

    static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Majorsilence.AppleTools.slnx")))
            dir = dir.Parent;
        return dir?.FullName
            ?? throw new InvalidOperationException("could not locate the repo root (Majorsilence.AppleTools.slnx)");
    }
}
