using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using SimpleSync.Core;
using SimpleSync.Networking;
using Xunit;
using static SimpleSync.Tests.TestDirectory;

namespace SimpleSync.Tests;

public sealed class EncryptedTransportTests
{
    [Fact]
    public async Task MeshHelloPathsAndFileBodiesAreEncryptedInBothDirections()
    {
        using var temp = new TestDirectory();
        await using var host = new LoopbackNode(temp, "wire-test-mesh-name");
        await using var client = new LoopbackNode(temp, "client");
        const string downName = "outgoing-private-name.txt", upName = "incoming-private-name.txt";
        const string downMarker = "host-file-content-marker/", upMarker = "client-file-content-marker/";
        string downBody = string.Concat(Enumerable.Repeat(downMarker, 5000));
        string upBody = string.Concat(Enumerable.Repeat(upMarker, 5000));
        await WriteTextAsync(host.Folder, downName, downBody, OldUtc);
        await WriteTextAsync(client.Folder, upName, upBody, OldUtc);
        var hostEndpoint = IPEndPoint.Parse(await host.HostAsync());
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var stop = new CancellationTokenSource(LoopbackNode.Timeout);
        var join = client.JoinAsync(listener.LocalEndpoint.ToString()!);
        using var fromClient = await listener.AcceptTcpClientAsync(stop.Token);
        using var toHost = new TcpClient();
        await toHost.ConnectAsync(hostEndpoint, stop.Token);
        using var up = new MemoryStream();
        using var down = new MemoryStream();
        var relay = Task.WhenAll(RelayAsync(fromClient.GetStream(), toHost.GetStream(), up, stop.Token),
            RelayAsync(toHost.GetStream(), fromClient.GetStream(), down, stop.Token));
        try
        {
            await join;
            await host.WaitForPeersAsync(1);
            await client.SyncAsync();
            Assert.Equal(upBody, await File.ReadAllTextAsync(Path.Combine(host.Folder, upName)));
            Assert.Equal(downBody, await File.ReadAllTextAsync(Path.Combine(client.Folder, downName)));
        }
        finally
        {
            stop.Cancel();
            await relay;
        }

        foreach (var (capture, body) in new[] { (up, upBody), (down, downBody) })
        {
            byte[] wire = capture.ToArray();
            Assert.True(wire.Length > body.Length);
            Assert.Equal(0x16, wire[0]); // The first record is a TLS handshake, not a JSON hello.
            foreach (string marker in new[] { Packet.Hello, "wire-test-mesh-name", downName, upName, downMarker, upMarker })
                Assert.True(wire.AsSpan().IndexOf(Encoding.UTF8.GetBytes(marker)) < 0, $"Plaintext on the wire: {marker}");
        }
    }

    private static async Task RelayAsync(Stream source, Stream destination, MemoryStream capture, CancellationToken ct)
    {
        var buffer = new byte[16384];
        try
        {
            int n;
            while ((n = await source.ReadAsync(buffer, ct)) != 0)
            {
                capture.Write(buffer, 0, n);
                await destination.WriteAsync(buffer.AsMemory(0, n), ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    [Fact]
    public async Task MatchingVersionPlaintextHelloCannotNegotiateOrJoin()
    {
        using var temp = new TestDirectory();
        await using var host = new LoopbackNode(temp, "host");
        var endpoint = IPEndPoint.Parse(await host.HostAsync());
        var saved = host.Manager.Active!;
        using var timeout = new CancellationTokenSource(LoopbackNode.Timeout);
        using var client = new TcpClient();
        await client.ConnectAsync(endpoint, timeout.Token);
        var stream = client.GetStream();
        byte[] hello = JsonSerializer.SerializeToUtf8Bytes(new Packet(Packet.Hello)
        {
            AppVersion = AppVersion.Current, MeshId = saved.MeshId, ReplicaId = Guid.NewGuid(), Name = "plaintext",
            Filters = new MeshFilters(false, false) { Revision = saved.Filters.Revision + 1 }
        });
        byte[] frame = new byte[4 + hello.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame, hello.Length);
        hello.CopyTo(frame, 4);
        await stream.WriteAsync(frame, timeout.Token);
        client.Client.Shutdown(SocketShutdown.Send);
        var reply = new byte[1];
        try
        {
            int n = await stream.ReadAsync(reply, timeout.Token);
            Assert.True(n == 0 || reply[0] == 0x15, "Expected EOF or a TLS alert, not a mesh welcome.");
        }
        catch (IOException ex) when (ex.InnerException is SocketException) { } // TLS provider reset the socket.
        Assert.Equal(saved.Filters, host.Manager.Active!.Filters);
        Assert.Empty(host.Manager.Peers);
    }

    [Fact]
    public async Task ClientDoesNotFallBackWhenHostHasNoTls()
    {
        using var temp = new TestDirectory();
        await using var client = new LoopbackNode(temp, "client");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(LoopbackNode.Timeout);
        var join = client.JoinAsync(listener.LocalEndpoint.ToString()!);
        using (var socket = await listener.AcceptTcpClientAsync(timeout.Token))
        {
            byte[] header = new byte[5];
            await socket.GetStream().ReadExactlyAsync(header, timeout.Token);
            Assert.Equal(0x16, header[0]);
            // A plaintext host would reject these bytes as an overlong JSON frame.
        }
        var error = await Assert.ThrowsAsync<IOException>(() => join);
        Assert.Contains("AES-GCM", error.GetBaseException().Message);
        Assert.False(listener.Pending());
        Assert.Null(client.Manager.Active);
        Assert.Empty(Directory.GetFiles(temp.Folder("client-settings"), "*.json"));
    }
}
