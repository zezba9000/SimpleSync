using System.Diagnostics;
using System.Net;
using SimpleSync.Core;
using Xunit;
using Xunit.Sdk;

namespace SimpleSync.Tests;

internal sealed class LoopbackNode(TestDirectory directories, string name, int httpPort = 0) : IAsyncDisposable
{
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    public string Folder { get; } = directories.Folder(name);
    public MeshManager Manager { get; } = new(directories.Folder(name + "-settings"), httpPort);

    public async Task<string> HostAsync()
    {
        await Manager.LoadAsync().WaitAsync(Timeout);
        await Manager.HostAsync(Folder, 0, false, false).WaitAsync(Timeout);
        Assert.NotNull(Manager.Endpoint);
        int port = IPEndPoint.Parse(Manager.Endpoint).Port;
        Assert.InRange(port, 1, 65535);
        // The advertised LAN address need not be loopback. Only use its assigned port.
        return $"{IPAddress.Loopback}:{port}";
    }

    public async Task JoinAsync(string endpoint)
    {
        await Manager.LoadAsync().WaitAsync(Timeout);
        await Manager.JoinAsync(Folder, endpoint).WaitAsync(Timeout);
    }

    public async Task WaitForPeersAsync(int count)
    {
        var timer = Stopwatch.StartNew();
        while (Manager.Peers.Count != count)
        {
            if (timer.Elapsed >= Timeout)
                throw new XunitException($"Expected {count} connected peers; saw {Manager.Peers.Count}. Status: {Manager.Status}");
            await Task.Delay(20);
        }
    }

    public Task SyncAsync() => Manager.SyncAsync().WaitAsync(Timeout);

    public Task StopAsync() => Manager.StopAsync().WaitAsync(Timeout);

    public DateTime Checkpoint()
    {
        var saved = Manager.Active?.LastSyncTimeUtc;
        Assert.NotNull(saved);
        var checkpoint = saved.Value;
        Assert.Equal(DateTimeKind.Utc, checkpoint.Kind);
        return checkpoint;
    }

    public ValueTask DisposeAsync() => new(Manager.DisposeAsync().AsTask().WaitAsync(Timeout));
}
