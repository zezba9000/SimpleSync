using SimpleSync.Core;
using Xunit;
using static SimpleSync.Tests.TestDirectory;

namespace SimpleSync.Tests;

public sealed class FilterScanTests
{
    [Fact]
    public async Task EvaluatesAbsentPathsFromTheSameScopedRulesAsTheScan()
    {
        using var temp = new TestDirectory();
        string root = temp.Folder("root");
        await WriteTextAsync(root, ".gitignore", "*.log\ncache/\n!cache/child.txt", OldUtc);
        await WriteTextAsync(root, "docs/.gitignore", "!keep.log\n/private", OldUtc);
        await WriteTextAsync(root, "docs/more/.gitignore", "keep.log", OldUtc);
        foreach (string path in new[] { "docs/keep.log", "docs/drop.log", "docs/more/keep.log", "other/keep.log",
            "docs/private", ".secrets/info", "docs/.env", "docs/cache/child.txt", "readme" })
            await WriteTextAsync(root, path, path, OldUtc);

        var scanner = new MeshFiles(root);
        var (files, filter) = await scanner.ScanAsync(new MeshFilters(), default);
        Assert.Equal(["docs/keep.log", "readme"], files.Select(f => f.Path));
        Assert.True(filter.Excludes("new/remote.log"));
        Assert.True(filter.Excludes("unseen/cache/child.txt"));
        Assert.True(filter.Excludes("docs/cache")); // Existing excluded directory vs. a remote file
        Assert.False(filter.Excludes("unseen/cache")); // Absent regular file, not a directory
        Assert.True(filter.Excludes("unseen/cache", isDirectory: true));
        Assert.False(filter.Excludes("docs/new/keep.log"));
        Assert.False(filter.Excludes("other/private"));
        Assert.True(filter.Excludes("new/.hidden/deep.txt"));

        File.Delete(Path.Combine(root, ".gitignore"));
        Assert.True(filter.Excludes("new/remote.log"));
        Assert.False((await scanner.ScanAsync(new MeshFilters(), default)).Filter.Excludes("new/remote.log"));
    }

    [Fact]
    public async Task FiltersAreIndependentAndLegacyInventoryRemainsUnfiltered()
    {
        using var temp = new TestDirectory();
        string root = temp.Folder(".root");
        await WriteTextAsync(root, ".gitignore", "ignore.txt", OldUtc);
        await WriteTextAsync(root, "ignore.txt", "ignored", OldUtc);
        await WriteTextAsync(root, ".dot/visible", "hidden parent", OldUtc);
        var scanner = new MeshFiles(root);
        Assert.Equal([".dot/visible", ".gitignore"],
            (await scanner.ScanAsync(new(true, false), default)).Files.Select(f => f.Path));
        Assert.Equal(["ignore.txt"], (await scanner.ScanAsync(new(false, true), default)).Files.Select(f => f.Path));
        Assert.Equal([".dot/visible", ".gitignore", "ignore.txt"], (await scanner.ScanAsync(default)).Select(f => f.Path));
    }

    [Fact]
    public async Task ExcludedEntriesAreNotOpenedOrRequiredToHavePortableNames()
    {
        using var temp = new TestDirectory();
        string root = temp.Folder("root");
        string nonportable = OperatingSystem.IsWindows() ? new string('€', 90) : "not:portable";
        await WriteTextAsync(root, nonportable, "outside inventory", OldUtc);
        await WriteTextAsync(root, "locked.bin", "unreadable", OldUtc);
        await WriteTextAsync(root, ".gitignore", $"{nonportable}\nlocked.bin", OldUtc);
        var scanner = new MeshFiles(root);
        using (File.Open(Path.Combine(root, "locked.bin"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Empty((await scanner.ScanAsync(new(), default)).Files);
        await Assert.ThrowsAsync<InvalidDataException>(() => scanner.ScanAsync(new(false, true), default));
    }

    [Fact]
    public async Task PrunesBeforeReadingSubtreeButStillDetectsReachableBackup()
    {
        using var temp = new TestDirectory();
        string root = temp.Folder("root");
        string backup = MeshPaths.BackupName();
        await WriteTextAsync(root, ".gitignore", "build/\n*.bak", OldUtc);
        await WriteTextAsync(root, $"build/{backup}/original", "retained", OldUtc);
        await WriteTextAsync(root, MeshPaths.TempName(), "staging", OldUtc);
        var scanner = new MeshFiles(root);
        Assert.Empty((await scanner.ScanAsync(new(), default)).Files);
        Directory.CreateDirectory(Path.Combine(root, backup));
        await Assert.ThrowsAsync<IOException>(() => scanner.ScanAsync(new(), default));
        Directory.Delete(Path.Combine(root, backup));
        Directory.CreateDirectory(Path.Combine(root, MeshPaths.TempName()));
        await Assert.ThrowsAsync<IOException>(() => scanner.ScanAsync(new(), default));
    }

    [Fact]
    public async Task HiddenAttributesAreCapturedForFilesAndDirectoryPrefixes()
    {
        if (!(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())) return;
        using var temp = new TestDirectory();
        string root = temp.Folder("root");
        await WriteTextAsync(root, "secret.bin", "secret", OldUtc);
        await WriteTextAsync(root, "private/local", "secret", OldUtc);
        foreach (string name in new[] { "secret.bin", "private" })
        {
            string path = Path.Combine(root, name);
            File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Hidden);
        }
        var scanner = new MeshFiles(root);
        var (files, filter) = await scanner.ScanAsync(new(), default);
        Assert.Empty(files);
        Assert.True(filter.Excludes("secret.bin"));
        Assert.True(filter.Excludes("private/remote"));
        Assert.False(filter.Excludes("private2/remote"));
        Assert.Equal(2, (await scanner.ScanAsync(new(true, false), default)).Files.Length);
    }

    [Fact]
    public async Task LinkedIgnoreFileIsNotRead()
    {
        using var temp = new TestDirectory();
        string root = temp.Folder("root"), other = temp.Folder("other");
        await WriteTextAsync(other, "rules", "share.txt", OldUtc);
        try { File.CreateSymbolicLink(Path.Combine(root, ".gitignore"), Path.Combine(other, "rules")); }
        catch (IOException ex) when (OperatingSystem.IsWindows() && (ex.HResult & 0xFFFF) == 1314)
        {
            return; // This Windows account cannot create symlinks.
        }
        await WriteTextAsync(root, "share.txt", "shareable", OldUtc);
        var scanner = new MeshFiles(root);
        Assert.Equal("share.txt", Assert.Single((await scanner.ScanAsync(new(), default)).Files).Path);
        await Assert.ThrowsAsync<IOException>(() => scanner.ScanAsync(new(true, false), default));
    }
}
