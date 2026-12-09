using SimpleSync.Core;
using Xunit;
using static SimpleSync.Tests.TestDirectory;

namespace SimpleSync.Tests;

public sealed class HostRoleChangeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReconcileSameMeshAcrossHostChanges(bool olderReplicaHostsReunion)
    {
        using var directories = new TestDirectory();
        await using var original = new LoopbackNode(directories, "original-host");
        await using var promoted = new LoopbackNode(directories, "next-host");
        await using var third = new LoopbackNode(directories, "third");
        string endpoint = await original.HostAsync();
        await promoted.JoinAsync(endpoint);
        await third.JoinAsync(endpoint);
        await original.WaitForPeersAsync(2);
        foreach (string path in new[] { "gone.txt", "revived.txt", "edited-online.txt" })
            await WriteTextAsync(original.Folder, path, "baseline", OldUtc);
        await original.SyncAsync();
        MeshSettings identity = original.Manager.Active!;
        DateTime shared = original.Checkpoint();
        Assert.Equal(shared, promoted.Checkpoint());
        Assert.Equal(shared, third.Checkpoint());

        await original.StopAsync();
        await promoted.StopAsync();
        await third.StopAsync();

        string promotedEndpoint = await promoted.HostAsync();
        AssertReplica(promoted, identity, shared);
        Assert.Null(promoted.Manager.Active!.HostEndpoint);
        await third.JoinAsync(promotedEndpoint);
        await promoted.WaitForPeersAsync(1);
        AssertReplica(third, identity, shared);
        File.Delete(Path.Combine(third.Folder, "gone.txt"));
        File.Delete(Path.Combine(third.Folder, "revived.txt"));
        await WriteTextAsync(third.Folder, "edited-online.txt", "online edit", DateTime.UtcNow);
        DateTime onlineEditTime = File.GetLastWriteTimeUtc(Path.Combine(third.Folder, "edited-online.txt"));
        Assert.True(onlineEditTime > shared);
        // Make the offline edit *before* the online sync commits its deletion. Using
        // a future timestamp here would let a global newest-checkpoint cutoff pass.
        await WriteTextAsync(original.Folder, "revived.txt", "offline edit", DateTime.UtcNow);
        DateTime offlineEditTime = File.GetLastWriteTimeUtc(Path.Combine(original.Folder, "revived.txt"));
        Assert.True(offlineEditTime > shared);
        await third.SyncAsync();
        DateTime branch = promoted.Checkpoint();
        Assert.True(branch >= onlineEditTime);
        Assert.True(branch >= offlineEditTime);
        Assert.Equal(branch, third.Checkpoint());
        Assert.False(File.Exists(Path.Combine(promoted.Folder, "gone.txt")));
        Assert.False(File.Exists(Path.Combine(promoted.Folder, "revived.txt")));

        // The isolated replica still has its older checkpoint. One local delete
        // competes with an online edit; one local edit competes with an online delete.
        Assert.Equal("baseline", await File.ReadAllTextAsync(Path.Combine(original.Folder, "gone.txt")));
        File.Delete(Path.Combine(original.Folder, "edited-online.txt"));
        if (olderReplicaHostsReunion)
        {
            await third.StopAsync();
            await promoted.StopAsync();
            string olderEndpoint = await original.HostAsync();
            await promoted.JoinAsync(olderEndpoint);
            await third.JoinAsync(olderEndpoint);
            await original.WaitForPeersAsync(2);
        }
        else
        {
            await original.JoinAsync(promotedEndpoint);
            await promoted.WaitForPeersAsync(2);
        }

        // Neither the dialer nor the listener may copy the other's timestamp
        // when they connect: an older host can accept a newer client and vice versa.
        AssertReplica(original, identity, shared);
        AssertReplica(promoted, identity, branch);
        AssertReplica(third, identity, branch);
        await original.SyncAsync();
        DateTime reunited = original.Checkpoint();
        Assert.True(reunited > branch);
        foreach (var node in new[] { original, promoted, third })
        {
            AssertReplica(node, identity, reunited);
            Assert.False(File.Exists(Path.Combine(node.Folder, "gone.txt")));
            string revived = Path.Combine(node.Folder, "revived.txt");
            Assert.Equal("offline edit", await File.ReadAllTextAsync(revived));
            Assert.Equal(offlineEditTime, File.GetLastWriteTimeUtc(revived));
            string edited = Path.Combine(node.Folder, "edited-online.txt");
            Assert.Equal("online edit", await File.ReadAllTextAsync(edited));
            Assert.Equal(onlineEditTime, File.GetLastWriteTimeUtc(edited));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavedFolderCannotJoinAnUnrelatedMesh(bool savedFolderWasHost)
    {
        using var directories = new TestDirectory();
        await using var host = new LoopbackNode(directories, "ours");
        await using var client = new LoopbackNode(directories, "replica");
        await using var other = new LoopbackNode(directories, "theirs");
        string ours = await host.HostAsync();
        string theirs = await other.HostAsync();
        await client.JoinAsync(ours);
        await host.WaitForPeersAsync(1);
        await WriteTextAsync(host.Folder, "ours.txt", "private to this mesh", OldUtc);
        await WriteTextAsync(other.Folder, "theirs.txt", "unrelated mesh", OldUtc);
        await host.SyncAsync();
        var candidate = savedFolderWasHost ? host : client;
        var saved = candidate.Manager.Active!;
        Assert.NotEqual(saved.MeshId, other.Manager.Active!.MeshId);
        DateTime checkpoint = candidate.Checkpoint();
        await candidate.StopAsync();

        var failure = await Record.ExceptionAsync(() => candidate.JoinAsync(theirs));
        Assert.NotNull(failure);
        Assert.IsNotType<TimeoutException>(failure);
        Assert.Null(candidate.Manager.Active);
        await other.WaitForPeersAsync(0);
        await candidate.Manager.LoadAsync().WaitAsync(LoopbackNode.Timeout);
        var reloaded = Assert.Single(candidate.Manager.Meshes);
        Assert.Equal(saved.MeshId, reloaded.MeshId);
        Assert.Equal(saved.Name, reloaded.Name);
        Assert.Equal(saved.HostEndpoint, reloaded.HostEndpoint);
        Assert.Equal(checkpoint, reloaded.LastSyncTimeUtc);
        Assert.Equal("private to this mesh", await File.ReadAllTextAsync(Path.Combine(candidate.Folder, "ours.txt")));
        Assert.False(File.Exists(Path.Combine(candidate.Folder, "theirs.txt")));
        Assert.False(File.Exists(Path.Combine(other.Folder, "ours.txt")));
    }

    private static void AssertReplica(LoopbackNode node, MeshSettings identity, DateTime checkpoint)
    {
        var active = node.Manager.Active;
        Assert.NotNull(active);
        Assert.Equal(identity.MeshId, active.MeshId);
        Assert.Equal(identity.Name, active.Name);
        Assert.Equal(checkpoint, node.Checkpoint());
    }
}
