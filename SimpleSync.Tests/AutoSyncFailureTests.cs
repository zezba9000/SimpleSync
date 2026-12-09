using Xunit;

namespace SimpleSync.Tests;

public sealed class AutoSyncFailureTests
{
    [Fact]
    public async Task WatcherStartupFailureTurnsTheMeshOffWithoutBreakingManualSync()
    {
        using var temp = new TestDirectory();
        await using var host = new LoopbackNode(temp, "host");
        await using var client = new LoopbackNode(temp, "client");
        string endpoint = await host.HostAsync();
        await client.JoinAsync(endpoint);
        await host.WaitForPeersAsync(1);

        Directory.Delete(client.Folder);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check()
        {
            if (host.Manager.Status.StartsWith("Auto-sync stopped:", StringComparison.Ordinal))
                stopped.TrySetResult();
        }
        host.Manager.Changed += Check;
        try
        {
            await host.Manager.SetAutoSyncAsync(true).WaitAsync(LoopbackNode.Timeout);
            await stopped.Task.WaitAsync(LoopbackNode.Timeout);
        }
        finally { host.Manager.Changed -= Check; }
        Assert.False(host.Manager.AutoSyncEnabled);
        Assert.False(client.Manager.AutoSyncEnabled);
        Assert.False(Directory.Exists(client.Folder));

        Directory.CreateDirectory(client.Folder);
        await TestDirectory.WriteTextAsync(client.Folder, "manual.txt", "still connected", TestDirectory.OldUtc);
        await host.SyncAsync();
        Assert.Equal("still connected", await File.ReadAllTextAsync(Path.Combine(host.Folder, "manual.txt")));
    }
}
