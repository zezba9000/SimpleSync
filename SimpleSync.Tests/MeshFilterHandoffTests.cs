using Xunit;

namespace SimpleSync.Tests;

public sealed class MeshFilterHandoffTests
{
    [Fact]
    public async Task IgnoredBuildOutputDoesNotWakeAnIdleMesh()
    {
        using var temp = new TestDirectory();
        await using var host = new LoopbackNode(temp, "host");
        await using var peer = new LoopbackNode(temp, "peer");
        await TestDirectory.WriteTextAsync(host.Folder, ".gitignore", "build/\n*.tmp\n", TestDirectory.OldUtc);
        await peer.JoinAsync(await host.HostAsync());
        await host.WaitForPeersAsync(1);
        var synced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check()
        {
            if (host.Manager.Active?.LastSyncTimeUtc != null && !host.Manager.IsBusy) synced.TrySetResult();
        }
        host.Manager.Changed += Check;
        try
        {
            await host.Manager.SetAutoSyncAsync(true);
            await synced.Task.WaitAsync(LoopbackNode.Timeout);
        }
        finally { host.Manager.Changed -= Check; }
        DateTime stamp = host.Checkpoint();
        await TestDirectory.WriteTextAsync(host.Folder, "build/nested/output", "generated", TestDirectory.OldUtc);
        await TestDirectory.WriteTextAsync(host.Folder, "other.tmp", "temporary", TestDirectory.OldUtc);
        await TestDirectory.WriteTextAsync(host.Folder, ".private/x", "hidden", TestDirectory.OldUtc);
        await Task.Delay(TimeSpan.FromSeconds(2));
        Assert.Equal(stamp, host.Checkpoint());
        Assert.False(File.Exists(Path.Combine(peer.Folder, "build/nested/output")));
    }

    [Fact]
    public async Task OfflineDeletionFromBeforeUntrackingDoesNotEraseAReincludedFile()
    {
        using var temp = new TestDirectory();
        await using var host = new LoopbackNode(temp, "host");
        await using var online = new LoopbackNode(temp, "online");
        await using var stale = new LoopbackNode(temp, "stale");
        var address = await host.HostAsync();
        await online.JoinAsync(address);
        await stale.JoinAsync(address);
        await host.WaitForPeersAsync(2);
        await TestDirectory.WriteTextAsync(host.Folder, "keep.txt", "original", TestDirectory.OldUtc);
        await host.SyncAsync();
        await stale.StopAsync();
        await host.WaitForPeersAsync(1);
        File.Delete(Path.Combine(stale.Folder, "keep.txt"));
        await TestDirectory.WriteTextAsync(host.Folder, ".gitignore", "keep.txt\n", TestDirectory.OldUtc);
        await host.SyncAsync();
        await TestDirectory.WriteTextAsync(host.Folder, "keep.txt", "untracked edit", TestDirectory.OldUtc.AddHours(1));
        File.Delete(Path.Combine(host.Folder, ".gitignore"));
        await host.SyncAsync();
        await stale.JoinAsync(address);
        await host.WaitForPeersAsync(2);
        await host.SyncAsync();
        foreach (var node in new[] { host, online, stale })
            Assert.Equal("untracked edit", await File.ReadAllTextAsync(Path.Combine(node.Folder, "keep.txt")));
        // Deletions based on the new tracking period must still propagate normally.
        File.Delete(Path.Combine(online.Folder, "keep.txt"));
        await host.SyncAsync();
        Assert.False(File.Exists(Path.Combine(host.Folder, "keep.txt")));
    }

    [Fact]
    public async Task ReconnectingReplicaBringsNewerFiltersToAStaleCoordinator()
    {
        using var temp = new TestDirectory();
        await using var old = new LoopbackNode(temp, "old");
        await using var current = new LoopbackNode(temp, "current");
        await current.JoinAsync(await old.HostAsync());
        await old.WaitForPeersAsync(1);
        await current.StopAsync();
        await old.StopAsync();

        await current.HostAsync();
        await current.Manager.SetFiltersAsync(ignoreHidden: false);
        await current.StopAsync();

        string address = await old.HostAsync();
        await using var observer = new LoopbackNode(temp, "observer");
        await observer.JoinAsync(address);
        await old.WaitForPeersAsync(1);
        Assert.True(observer.Manager.Active!.Filters.IgnoreHidden);
        await current.JoinAsync(address);
        await old.WaitForPeersAsync(2);
        Assert.All(new[] { old, current, observer }, n =>
        {
            Assert.False(n.Manager.Active!.Filters.IgnoreHidden);
            Assert.True(n.Manager.Active.Filters.UseGitIgnore);
            Assert.Null(n.Manager.Active.LastSyncTimeUtc);
        });
    }

    [Fact]
    public async Task SimultaneousRequestsChangeOnlyTheirOwnCheckbox()
    {
        using var temp = new TestDirectory();
        await using var host = new LoopbackNode(temp, "host");
        await using var a = new LoopbackNode(temp, "a");
        await using var b = new LoopbackNode(temp, "b");
        var address = await host.HostAsync();
        await a.JoinAsync(address);
        await b.JoinAsync(address);
        await host.WaitForPeersAsync(2);
        await Task.WhenAll(a.Manager.SetFiltersAsync(ignoreHidden: false), b.Manager.SetFiltersAsync(useGitIgnore: false))
            .WaitAsync(LoopbackNode.Timeout);
        foreach (var node in new[] { host, a, b })
        {
            Assert.False(node.Manager.Active!.Filters.UseGitIgnore);
            Assert.False(node.Manager.Active.Filters.IgnoreHidden);
        }
    }
}
