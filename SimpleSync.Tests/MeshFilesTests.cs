using SimpleSync.Core;
using Xunit;
using static SimpleSync.Tests.TestDirectory;

namespace SimpleSync.Tests;

public sealed class MeshFilesTests
{
    [Fact]
    public async Task ScanReturnsPortableRelativePathsSizesAndUtcTimestamps()
    {
        using var directories = new TestDirectory();
        string root = directories.Folder("mesh");
        await WriteTextAsync(root, "docs/sub/notes.txt", "notes", OldUtc);
        await WriteTextAsync(root, "empty.txt", "", OldUtc.AddMinutes(2));
        Directory.CreateDirectory(Path.Combine(root, "empty-directory"));

        var files = new MeshFiles(root);
        var entries = await files.ScanAsync(CancellationToken.None);
        Assert.All(entries, entry => Assert.Equal(DateTimeKind.Utc, entry.LastWriteUtc.Kind));
        Assert.Equal(
            [new FileEntry("docs/sub/notes.txt", 5, OldUtc), new FileEntry("empty.txt", 0, OldUtc.AddMinutes(2))],
            entries.OrderBy(entry => entry.Path, StringComparer.Ordinal).ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReceiveRejectsPathsOutsideRoot(bool absolute)
    {
        using var directories = new TestDirectory();
        string root = directories.Folder("mesh");
        string sibling = directories.Folder("sibling");
        string outside = Path.Combine(sibling, "unpublished.txt");
        string name = absolute ? outside : "../sibling/unpublished.txt";
        var files = new MeshFiles(root);
        using var source = new MemoryStream([1]);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            files.ReceiveAsync(new FileEntry(name, 1, OldUtc), null, source, CancellationToken.None));

        Assert.False(File.Exists(outside));
        Assert.Empty(Directory.GetFiles(root, "*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TruncatedTransferNeverPublishesPartialDataAndCanBeRetried(bool replacing)
    {
        using var directories = new TestDirectory();
        string root = directories.Folder("mesh");
        const string relativePath = "docs/transfer.bin";
        string path = Path.GetFullPath(relativePath, root);
        var files = new MeshFiles(root);
        FileEntry? expected = null;
        if (replacing)
        {
            await WriteTextAsync(root, relativePath, "keep me", OldUtc);
            expected = Assert.Single(await files.ScanAsync(CancellationToken.None));
        }

        var bytes = new byte[512 * 1024 + 19];
        new Random(73).NextBytes(bytes);
        var incoming = new FileEntry(relativePath, bytes.Length, OldUtc.AddHours(1));
        using var shortSource = new MemoryStream(bytes, 0, bytes.Length / 2, writable: false);
        await Assert.ThrowsAnyAsync<IOException>(() =>
            files.ReceiveAsync(incoming, expected, shortSource, CancellationToken.None));

        // Check the disk, not just ScanAsync: hidden staging files must be cleaned up too.
        if (replacing)
        {
            Assert.Equal("keep me", await File.ReadAllTextAsync(path));
            Assert.Equal(OldUtc, File.GetLastWriteTimeUtc(path));
            Assert.Equal(path, Assert.Single(Directory.GetFiles(root, "*", SearchOption.AllDirectories)));
        }
        else
        {
            Assert.Empty(Directory.GetFiles(root, "*", SearchOption.AllDirectories));
        }

        using var complete = new MemoryStream(bytes);
        await files.ReceiveAsync(incoming, expected, complete, CancellationToken.None);
        Assert.Equal(incoming, Assert.Single(await files.ScanAsync(CancellationToken.None)));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task ReceivePreservesEditsMadeSinceInventory()
    {
        using var directories = new TestDirectory();
        string root = directories.Folder("mesh");
        var files = new MeshFiles(root);
        const string name = "edited.txt";
        await WriteTextAsync(root, name, "original", OldUtc);
        var expected = Assert.Single(await files.ScanAsync(CancellationToken.None));
        DateTime editedAt = OldUtc.AddHours(2);
        await WriteTextAsync(root, name, "new local edit", editedAt);
        using var incoming = new MemoryStream([1, 2, 3]);

        await Assert.ThrowsAnyAsync<IOException>(() => files.ReceiveAsync(
            new FileEntry(name, incoming.Length, OldUtc.AddHours(1)), expected, incoming, CancellationToken.None));

        string path = Assert.Single(Directory.GetFiles(root, "*", SearchOption.AllDirectories));
        Assert.Equal(Path.Combine(root, name), path);
        Assert.Equal("new local edit", await File.ReadAllTextAsync(path));
        Assert.Equal(editedAt, File.GetLastWriteTimeUtc(path));
    }
}
