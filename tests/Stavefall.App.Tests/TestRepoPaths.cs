namespace Stavefall.Core.Tests;

internal static class TestRepoPaths
{
    public static string GetRepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Stavefall.sln")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate Stavefall.sln above " + AppContext.BaseDirectory);
    }
}
