using System.Net;
using System.Net.Sockets;
using Xunit;
using static SimpleSync.Tests.TestDirectory;

namespace SimpleSync.Tests;

public sealed class TransferInterruptionTests
{
    [Fact]
    public async Task DroppedConnectionFailsRoundWithoutReplacingFileOrAdvancingCheckpoints()
    {
        using var directories = new TestDirectory();
        await using var host = new LoopbackNode(directories, "host");
        string hostEndpoint = await host.HostAsync();
        await using var relay = new LoopbackCutoff(IPEndPoint.Parse(hostEndpoint).Port);
        await using var client = new LoopbackNode(directories, "client");
        await client.JoinAsync(relay.Endpoint);
        await host.WaitForPeersAsync(1);
        await WriteTextAsync(host.Folder, "file.bin", "original", OldUtc);
        await host.SyncAsync();
        DateTime hostBefore = host.Checkpoint();
        DateTime clientBefore = client.Checkpoint();

        string hostFile = Path.Combine(host.Folder, "file.bin");
        string clientFile = Path.Combine(client.Folder, "file.bin");
        var bytes = new byte[2 * 1024 * 1024 + 17];
        new Random(733).NextBytes(bytes);
        await File.WriteAllBytesAsync(hostFile, bytes);
        File.SetLastWriteTimeUtc(hostFile, OldUtc.AddMinutes(2));
        relay.DisconnectAfter(256 * 1024);
        Exception? failure = await Record.ExceptionAsync(host.SyncAsync);

        Assert.True(relay.CutoffReached, "The connection must fail during this transfer.");
        Assert.NotNull(failure);
        Assert.IsNotType<TimeoutException>(failure);
        Assert.False(host.Manager.IsBusy);
        Assert.Equal(hostBefore, host.Checkpoint());
        await host.WaitForPeersAsync(0);
        await client.WaitForPeersAsync(0); // receiver has processed EOF and unwound the transfer
        Assert.Equal(clientBefore, client.Checkpoint());
        Assert.Equal("original", await File.ReadAllTextAsync(clientFile));
        Assert.Equal(OldUtc, File.GetLastWriteTimeUtc(clientFile));
        Assert.Equal(clientFile, Assert.Single(Directory.GetFiles(client.Folder, "*", SearchOption.AllDirectories)));

        await client.Manager.StopAsync().WaitAsync(LoopbackNode.Timeout);
        await client.JoinAsync(hostEndpoint);
        await host.WaitForPeersAsync(1);
        await host.SyncAsync();
        Assert.Equal(bytes, await File.ReadAllBytesAsync(clientFile));
        Assert.True(host.Checkpoint() > hostBefore);
    }

    // One ordinary TCP connection with a byte-count cutoff in the download direction.
    // No protocol parsing or timing race against a fast local file copy.
    private sealed class LoopbackCutoff : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _relay;
        private int _remaining = -1;
        private volatile bool _cutoffReached;

        public LoopbackCutoff(int hostPort)
        {
            _listener.Start();
            Endpoint = _listener.LocalEndpoint.ToString()!;
            _relay = ForwardAsync(hostPort);
        }

        public string Endpoint { get; }
        public bool CutoffReached => _cutoffReached;
        public void DisconnectAfter(int bytes) => Volatile.Write(ref _remaining, bytes);

        private async Task ForwardAsync(int hostPort)
        {
            using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
            using var host = new TcpClient();
            await host.ConnectAsync(IPAddress.Loopback, hostPort, _stop.Token);
            using var done = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            var up = client.GetStream().CopyToAsync(host.GetStream(), done.Token);
            var down = DownloadAsync(host.GetStream(), client.GetStream(), done.Token);
            try
            {
                await await Task.WhenAny(up, down);
            }
            finally
            {
                done.Cancel();
                client.Close();
                host.Close();
                try { await Task.WhenAll(up, down); }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
            }
        }

        private async Task DownloadAsync(Stream source, Stream destination, CancellationToken ct)
        {
            var buffer = new byte[32 * 1024];
            int count;
            while ((count = await source.ReadAsync(buffer, ct)) != 0)
            {
                int remaining = Volatile.Read(ref _remaining);
                int forward = remaining < 0 ? count : Math.Min(count, remaining);
                await destination.WriteAsync(buffer.AsMemory(0, forward), ct);
                if (remaining >= 0 && Interlocked.Add(ref _remaining, -forward) == 0)
                {
                    _cutoffReached = true;
                    return;
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            try { await _relay.WaitAsync(LoopbackNode.Timeout); }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            finally { _listener.Stop(); _stop.Dispose(); }
        }
    }
}
