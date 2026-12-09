using SimpleSync.Core;
using System.Text.Json;
using Xunit;

namespace SimpleSync.Tests;

public sealed class CheckpointTests
{
    private static readonly DateTime Epoch = DateTime.UnixEpoch;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NewestReplicaSupersedesAnOlderRecordedDeletion(bool latestHosts)
    {
        var restored = new FileEntry("archive.txt", 8, Epoch);
        // The restored archive kept its original mtime. The newer manifest, not
        // the elected host or that old mtime, establishes that it was restored.
        var older = new Inventory([], Epoch.AddDays(1), [restored.Path], []);
        var latest = new Inventory([restored], Epoch.AddDays(2), [restored.Path], [restored]);
        var change = Assert.Single(SyncEngine.Plan(latestHosts ? [latest, older] : [older, latest]));
        Assert.Equal(latestHosts ? 0 : 1, change.Source);
        Assert.Equal(latestHosts ? 1 : 0, Assert.Single(change.Targets));
    }

    [Fact]
    public void HistoricalNamesDoNotConflictWithTheCurrentDirectoryTree()
    {
        var nested = new FileEntry("docs/note.txt", 1, Epoch);
        string[] history = ["docs", nested.Path];
        var current = new Inventory([nested], Epoch.AddDays(2), history, [nested]);
        var fresh = new Inventory([], null, []);
        var change = Assert.Single(SyncEngine.Plan([fresh, current]));
        Assert.Equal(1, change.Source);
        Assert.Equal(nested.Path, change.Path);
    }

    [Fact]
    public async Task ReconnectingClientsCheckpointCanBeAheadOfTheNewHostsClock()
    {
        using var temp = new TestDirectory();
        await using var oldHost = new LoopbackNode(temp, "old");
        await using var newHost = new LoopbackNode(temp, "new");
        string address = await oldHost.HostAsync();
        await newHost.JoinAsync(address);
        await oldHost.WaitForPeersAsync(1);
        await oldHost.SyncAsync();
        var old = oldHost.Manager.Active!;
        await newHost.StopAsync();
        await oldHost.StopAsync();

        // Simulate a later successful round under a clock ahead of this machine.
        DateTime future = DateTime.UtcNow.AddDays(1);
        string file = Assert.Single(Directory.GetFiles(temp.Folder("old-settings"), "*.json"));
        await File.WriteAllTextAsync(file, JsonSerializer.Serialize(old with { LastSyncTimeUtc = future }));
        address = await newHost.HostAsync();
        await oldHost.JoinAsync(address);
        await newHost.WaitForPeersAsync(1);
        Assert.True(newHost.Checkpoint() < future);
        Assert.Equal(future, oldHost.Checkpoint());
        await newHost.SyncAsync();
        Assert.True(newHost.Checkpoint() > future);
        Assert.Equal(newHost.Checkpoint(), oldHost.Checkpoint());
    }
}
