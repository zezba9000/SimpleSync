using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using SimpleSync.Core;

namespace SimpleSync.Networking;

internal sealed record Peer(Guid Id, string Name, PeerLink Link, bool SupportsAutoSync, bool SupportsFilters)
{
    public string Label => $"{Name} ({Link.Address})";
}

internal sealed class ConnectionManager : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<Guid, Peer> _peers = [];
    private readonly object _gate = new();
    private readonly HashSet<Task> _workers = [];
    private TcpListener? _listener;
    private Task? _accept;
    public event Action? Changed;
    public event Action<string>? Failed;
    public Func<Peer, CancellationToken, Task>? ClientJoinedAsync { get; set; }
    public Func<Packet, CancellationToken, Task<MeshFilters>>? NegotiateFiltersAsync { get; set; }
    public Peer[] Peers { get { lock (_gate) return [.. _peers.Values.OrderBy(p => p.Id)]; } }
    public int Port => ((IPEndPoint)_listener!.LocalEndpoint).Port;

    public void Bind(int port)
    {
        _listener = TcpListener.Create(port);
        _listener.Start();
    }

    public void StartAccepting(Packet welcome, Func<Peer, Packet, Stream, CancellationToken, Task> handle)
        => _accept = AcceptAsync(welcome, handle);

    private async Task AcceptAsync(Packet welcome, Func<Peer, Packet, Stream, CancellationToken, Task> handle)
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient socket = await _listener!.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
                socket.NoDelay = true;
                lock (_gate)
                {
                    if (_workers.Count >= 64) { socket.Dispose(); continue; }
                }
                Track(WelcomeAsync(new PeerLink(socket), welcome, handle));
            }
        }
        catch (Exception) when (_stop.IsCancellationRequested) { }
        catch (Exception ex) { Failed?.Invoke($"Listener stopped: {ex.Message}"); }
    }

    private async Task WelcomeAsync(PeerLink link, Packet welcome, Func<Peer, Packet, Stream, CancellationToken, Task> handle)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            Packet hello = await link.ReadAsync(timeout.Token, 4096).ConfigureAwait(false);
            ValidateHello(hello);
            if (hello.MeshId != Guid.Empty && hello.MeshId != welcome.MeshId)
            {
                await link.SendAsync(new Packet("error") { Message = "This endpoint hosts a different mesh than the saved folder." },
                    timeout.Token).ConfigureAwait(false);
                return;
            }
            var peer = new Peer(hello.ReplicaId, hello.Name!, link, hello.SupportsAutoSync, hello.Filters != null);
            if (peer.Id == welcome.ReplicaId) throw new InvalidDataException("Cannot connect a replica to itself.");
            if (NegotiateFiltersAsync != null)
            {
                try { welcome = welcome with { Filters = await NegotiateFiltersAsync(hello, timeout.Token).ConfigureAwait(false) }; }
                catch (InvalidOperationException ex)
                {
                    await link.SendAsync(new Packet("error") { Message = ex.Message }, timeout.Token).ConfigureAwait(false);
                    return;
                }
            }
            await link.SendAsync(welcome, timeout.Token).ConfigureAwait(false);
            // Only admit the client to a round after its folder association was persisted.
            if ((await link.ReadAsync(timeout.Token, 4096).ConfigureAwait(false)).Type != "ready")
                throw new InvalidDataException("Client handshake did not finish.");
            await ServeAsync(peer, handle).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Trace.TraceInformation("mesh.handshake.end peer={0} reason={1}", link.Address, ex.Message);
        }
        finally { link.Close(); }
    }

    public async Task<(Packet Welcome, Peer Host)> DialAsync(IPEndPoint endpoint, Packet hello)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var socket = new TcpClient(endpoint.AddressFamily) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(endpoint.Address, endpoint.Port, timeout.Token).ConfigureAwait(false);
            var link = new PeerLink(socket);
            await link.SendAsync(hello, timeout.Token).ConfigureAwait(false);
            Packet reply = await link.ReadAsync(timeout.Token, 4096).ConfigureAwait(false);
            if (reply.Type == "error") throw new InvalidDataException(reply.Message ?? "Host rejected the connection.");
            ValidateHello(reply);
            if (reply.MeshId == Guid.Empty || hello.MeshId != Guid.Empty && hello.MeshId != reply.MeshId)
                throw new InvalidDataException("Host mesh ID does not match the saved mesh.");
            if (reply.Filters == null && hello.Filters is { Enabled: true })
                throw new InvalidOperationException("The host must be updated to support this folder’s ignore settings.");
            return (reply, new Peer(reply.ReplicaId, reply.Name!, link, reply.SupportsAutoSync, reply.Filters != null));
        }
        catch { socket.Dispose(); throw; }
    }

    private static void ValidateHello(Packet packet)
    {
        if (packet.Type != Packet.Hello || packet.ReplicaId == Guid.Empty || string.IsNullOrWhiteSpace(packet.Name)
            || packet.Name.Length > 255 || packet.Name.Any(char.IsControl))
            throw new InvalidDataException("Invalid SimpleSync handshake.");
    }

    public void StartClient(Peer host, Func<Peer, Packet, Stream, CancellationToken, Task> handle)
        => Track(ServeAsync(host, handle));

    private void Track(Task task)
    {
        lock (_gate) _workers.Add(task);
        _ = task.ContinueWith(completed => { lock (_gate) _workers.Remove(completed); },
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private async Task ServeAsync(Peer peer, Func<Peer, Packet, Stream, CancellationToken, Task> handle)
    {
        lock (_gate)
        {
            if (!_peers.TryAdd(peer.Id, peer)) throw new IOException("This replica is already connected.");
        }
        try
        {
            using var registration = _stop.Token.Register(peer.Link.Close);
            Trace.TraceInformation("mesh.connect peer={0}", peer.Label);
            Changed?.Invoke();
            if (ClientJoinedAsync != null) await ClientJoinedAsync(peer, _stop.Token).ConfigureAwait(false);
            await peer.Link.RunAsync((msg, stream, ct) => handle(peer, msg, stream, ct)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (!_stop.IsCancellationRequested) Failed?.Invoke($"{peer.Name} disconnected: {ex.Message}");
        }
        finally
        {
            peer.Link.Close();
            lock (_gate) _peers.Remove(peer.Id);
            Changed?.Invoke();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener?.Stop();
        if (_accept != null) await _accept.ConfigureAwait(false);
        Task[] workers;
        lock (_gate) workers = [.. _workers];
        await Task.WhenAll(workers).ConfigureAwait(false);
        _stop.Dispose();
    }
}
