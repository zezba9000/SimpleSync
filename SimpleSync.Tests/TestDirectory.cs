namespace SimpleSync.Tests;

internal sealed class TestDirectory : IDisposable
{
    private readonly DirectoryInfo _root = PhysicalPath(Directory.CreateTempSubdirectory("SimpleSync.Tests-"));

    // macOS commonly places TMPDIR under /var, a symlink to /private/var.
    // Use real directories for the fixture; the mesh deliberately rejects linked ancestors.
    private static DirectoryInfo PhysicalPath(DirectoryInfo directory)
    {
        if (OperatingSystem.IsWindows() || directory.Parent is not { } parent)
            return directory;
        var physical = new DirectoryInfo(Path.Combine(PhysicalPath(parent).FullName, directory.Name));
        return physical.ResolveLinkTarget(returnFinalTarget: true) as DirectoryInfo ?? physical;
    }

    public string Folder(string name) => Directory.CreateDirectory(Path.Combine(_root.FullName, name)).FullName;

    public static readonly DateTime OldUtc = new(2020, 1, 2, 3, 4, 6, DateTimeKind.Utc);

    public static async Task WriteTextAsync(string folder, string name, string text, DateTime utc)
    {
        string path = Path.Combine(folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, text);
        File.SetLastWriteTimeUtc(path, utc);
    }

    public void Dispose() => _root.Delete(recursive: true);
}
