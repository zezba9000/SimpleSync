using System.Security.Cryptography;
using Xunit;
using static SimpleSync.Tests.TestDirectory;

namespace SimpleSync.Tests;

public sealed class MeshIntegrationTests
{
    [Fact]
    public async Task ClientRequestedSyncTransfersPeerDataAndNewestVersionToAllThreeFolders()
    {
        using var directories = new TestDirectory();
        await using var host = new LoopbackNode(directories, "host");
        await using var first = new LoopbackNode(directories, "first");
        await using var second = new LoopbackNode(directories, "second");
        string endpoint = await host.HostAsync();
        await first.JoinAsync(endpoint);
        await second.JoinAsync(endpoint);
        await host.WaitForPeersAsync(2);

        // Same length, distinct UTC mtimes. Neither the host nor the requester wins.
        await WriteTextAsync(host.Folder, "conflict.txt", "host", OldUtc);
        await WriteTextAsync(first.Folder, "conflict.txt", "peer", OldUtc.AddHours(1));
        DateTime newest = OldUtc.AddHours(2);
        await WriteTextAsync(second.Folder, "conflict.txt", "last", newest);
        await WriteTextAsync(host.Folder, "empty.txt", "", OldUtc);

        byte[] payload = new byte[4 * 1024 * 1024 + 37];
        new Random(714).NextBytes(payload);
        string nestedName = Path.Combine("nested folder", "data.bin");
        Directory.CreateDirectory(Path.Combine(second.Folder, "nested folder"));
        string source = Path.Combine(second.Folder, nestedName);
        await File.WriteAllBytesAsync(source, payload);
        File.SetLastWriteTimeUtc(source, OldUtc);
        byte[] expectedHash = SHA256.HashData(payload);

        await first.SyncAsync();

        // Intentionally don't poll for file changes: the requesting client's returned
        // task must represent completion of the full mesh sync, not request dispatch.
        foreach (var node in new[] { host, first, second })
        {
            string path = Path.Combine(node.Folder, "conflict.txt");
            Assert.Equal("last", await File.ReadAllTextAsync(path));
            Assert.Equal(newest, File.GetLastWriteTimeUtc(path));
            Assert.Empty(await File.ReadAllBytesAsync(Path.Combine(node.Folder, "empty.txt")));
            string copy = Path.Combine(node.Folder, nestedName);
            Assert.Equal(OldUtc, File.GetLastWriteTimeUtc(copy));
            await using var stream = File.OpenRead(copy);
            Assert.Equal(payload.LongLength, stream.Length);
            Assert.Equal(expectedHash, await SHA256.HashDataAsync(stream));
        }
    }

    [Fact]
    public async Task KnownMissingFilesAreDeletedUnlessAnotherReplicaEditedAfterTheCheckpoint()
    {
        using var directories = new TestDirectory();
        await using var host = new LoopbackNode(directories, "host");
        await using var peer = new LoopbackNode(directories, "peer");
        string endpoint = await host.HostAsync();
        await peer.JoinAsync(endpoint);
        await host.WaitForPeersAsync(1);
        await WriteTextAsync(host.Folder, "removed.txt", "original", OldUtc);
        await WriteTextAsync(host.Folder, "edited.txt", "original", OldUtc);
        await host.SyncAsync();
        Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(peer.Folder, "removed.txt")));
        Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(peer.Folder, "edited.txt")));

        File.Delete(Path.Combine(peer.Folder, "removed.txt"));
        File.Delete(Path.Combine(peer.Folder, "edited.txt"));
        DateTime newer = peer.Checkpoint().Date.AddDays(1); // exact UTC, even on coarse filesystems
        await WriteTextAsync(host.Folder, "edited.txt", "edited after sync", newer);
        await host.SyncAsync();

        foreach (var node in new[] { host, peer })
        {
            Assert.False(File.Exists(Path.Combine(node.Folder, "removed.txt")));
            string edited = Path.Combine(node.Folder, "edited.txt");
            Assert.Equal("edited after sync", await File.ReadAllTextAsync(edited));
            Assert.Equal(newer, File.GetLastWriteTimeUtc(edited));
        }
    }

    [Fact]
    public async Task FirstJoinMergesOldFilesInBothDirectionsDespiteExistingHostCheckpoint()
    {
        using var directories = new TestDirectory();
        await using var host = new LoopbackNode(directories, "host");
        await using var first = new LoopbackNode(directories, "first");
        string endpoint = await host.HostAsync();
        await first.JoinAsync(endpoint);
        await host.WaitForPeersAsync(1);
        await WriteTextAsync(host.Folder, "existing.txt", "already shared", OldUtc);
        await host.SyncAsync();
        Assert.True(host.Checkpoint() > OldUtc);

        await using var newcomer = new LoopbackNode(directories, "newcomer");
        await WriteTextAsync(newcomer.Folder, "archive.txt", "old but new to mesh", OldUtc);
        await newcomer.JoinAsync(endpoint);
        await host.WaitForPeersAsync(2);
        await host.SyncAsync();

        foreach (var node in new[] { host, first, newcomer })
        {
            Assert.Equal("already shared", await File.ReadAllTextAsync(Path.Combine(node.Folder, "existing.txt")));
            Assert.Equal("old but new to mesh", await File.ReadAllTextAsync(Path.Combine(node.Folder, "archive.txt")));
        }
    }

    [Fact]
    public async Task ReopenedOfflineReplicaUsesPersistedCheckpointAndReceivesMissedDeletions()
    {
        using var directories = new TestDirectory();
        await using var host = new LoopbackNode(directories, "host");
        await using var online = new LoopbackNode(directories, "online");
        string endpoint = await host.HostAsync();
        await online.JoinAsync(endpoint);
        string offlineFolder;
        DateTime oldCheckpoint;
        await using (var leaving = new LoopbackNode(directories, "offline"))
        {
            await leaving.JoinAsync(endpoint);
            await host.WaitForPeersAsync(2);
            await WriteTextAsync(host.Folder, "discard.txt", "stale", OldUtc);
            await WriteTextAsync(host.Folder, "restore.txt", "original", OldUtc);
            await host.SyncAsync();
            offlineFolder = leaving.Folder;
            oldCheckpoint = leaving.Checkpoint();
            await leaving.Manager.StopAsync().WaitAsync(LoopbackNode.Timeout);
        }

        await host.WaitForPeersAsync(1);
        Assert.Equal("stale", await File.ReadAllTextAsync(Path.Combine(offlineFolder, "discard.txt")));
        Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(offlineFolder, "restore.txt")));
        File.Delete(Path.Combine(offlineFolder, "restore.txt"));
        File.Delete(Path.Combine(online.Folder, "discard.txt"));
        await WriteTextAsync(online.Folder, "restore.txt", "online edit", DateTime.UtcNow);
        DateTime editedAt = File.GetLastWriteTimeUtc(Path.Combine(online.Folder, "restore.txt"));
        Assert.True(editedAt > oldCheckpoint);
        await host.SyncAsync();
        Assert.False(File.Exists(Path.Combine(host.Folder, "discard.txt")));
        Assert.True(host.Checkpoint() >= editedAt);
        Assert.True(File.Exists(Path.Combine(offlineFolder, "discard.txt")));

        // Nothing in memory is reused; reopen using only the record loaded from disk.
        await using var restarted = new LoopbackNode(directories, "offline");
        await restarted.Manager.LoadAsync().WaitAsync(LoopbackNode.Timeout);
        var saved = Assert.Single(restarted.Manager.Meshes);
        Assert.Equal(offlineFolder, saved.Folder);
        Assert.Equal(endpoint, saved.HostEndpoint);
        Assert.Equal(oldCheckpoint, saved.LastSyncTimeUtc);
        await restarted.Manager.ReopenAsync(saved).WaitAsync(LoopbackNode.Timeout);
        await host.WaitForPeersAsync(2);
        await restarted.SyncAsync();

        foreach (var node in new[] { host, online, restarted })
        {
            Assert.False(File.Exists(Path.Combine(node.Folder, "discard.txt")));
            Assert.Equal("online edit", await File.ReadAllTextAsync(Path.Combine(node.Folder, "restore.txt")));
        }
        Assert.True(restarted.Checkpoint() > oldCheckpoint);
    }
}
