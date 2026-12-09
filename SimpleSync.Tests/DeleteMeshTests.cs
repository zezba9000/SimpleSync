using SimpleSync.Core;
using Xunit;

namespace SimpleSync.Tests;

public sealed class DeleteMeshTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeletingASavedMeshPreservesFilesAndOtherReplicas(bool deleteHost)
    {
        using var temp = new TestDirectory();
        await using var host = new LoopbackNode(temp, "host");
        await using var client = new LoopbackNode(temp, "client");
        string address = await host.HostAsync();
        await client.JoinAsync(address);
        await host.WaitForPeersAsync(1);
        await TestDirectory.WriteTextAsync(host.Folder, "keep.txt", "keep me", TestDirectory.OldUtc);
        await client.SyncAsync();
        var (node, peer) = deleteHost ? (host, client) : (client, host);
        var saved = node.Manager.Active!;
        await node.StopAsync();

        await node.Manager.HostAsync(temp.Folder("unrelated"), 0, false, false);
        var other = node.Manager.Active!;
        await node.StopAsync();
        await node.Manager.DeleteAsync(saved);
        Assert.Equal(other.Folder, Assert.Single(node.Manager.Meshes).Folder);
        await node.Manager.LoadAsync();
        Assert.Equal(other.Folder, Assert.Single(node.Manager.Meshes).Folder);
        Assert.Equal("keep me", await File.ReadAllTextAsync(Path.Combine(node.Folder, "keep.txt")));
        await peer.StopAsync();
        await peer.Manager.LoadAsync();
        var retained = Assert.Single(peer.Manager.Meshes);
        Assert.Equal(saved.MeshId, retained.MeshId);
        Assert.Equal(saved.LastSyncTimeUtc, retained.LastSyncTimeUtc);
        Assert.Equal("keep me", await File.ReadAllTextAsync(Path.Combine(peer.Folder, "keep.txt")));
    }

    [Fact]
    public async Task CanForgetMissingFolderAndRetryWithoutRecreatingIt()
    {
        using var temp = new TestDirectory();
        await using var host = new LoopbackNode(temp, "host");
        await host.HostAsync();
        var saved = host.Manager.Active!;
        await host.StopAsync();
        Directory.Delete(host.Folder);
        await host.Manager.DeleteAsync(saved);
        await host.Manager.DeleteAsync(saved);
        await host.Manager.LoadAsync();
        Assert.Empty(host.Manager.Meshes);
        Assert.False(Directory.Exists(host.Folder));
    }

    [Fact]
    public async Task ActiveAndReplacedAssociationsCannotBeDeletedByAStaleSelection()
    {
        using var temp = new TestDirectory();
        await using var host = new LoopbackNode(temp, "host");
        await host.HostAsync();
        var original = host.Manager.Active!;
        await using var second = new MeshManager(temp.Folder("host-settings"));
        await second.LoadAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.Manager.DeleteAsync(original));
        await Assert.ThrowsAsync<IOException>(() => second.DeleteAsync(original));
        Assert.Equal(original.MeshId, Assert.Single(second.Meshes).MeshId);

        await host.StopAsync();
        await host.Manager.DeleteAsync(original);
        await host.HostAsync();
        var replacement = host.Manager.Active!;
        Assert.NotEqual(original.MeshId, replacement.MeshId);
        await host.StopAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => second.DeleteAsync(original));
        await second.LoadAsync();
        Assert.Equal(replacement.MeshId, Assert.Single(second.Meshes).MeshId);
    }
}
