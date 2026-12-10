using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using SimpleSync.Core;

namespace SimpleSync.Networking;

internal sealed record Peer(Guid Id, string Name, PeerLink Link, bool SupportsAutoSync, bool SupportsFilters, bool SupportsGitDirectory)
{
    public string Label => $"{Name} ({Link.Address})";

    public static Peer FromHello(Packet hello, PeerLink link) =>
        new(hello.ReplicaId, hello.Name!, link, hello.SupportsAutoSync, hello.Filters != null, hello.SupportsGitDirectory);
}

internal sealed class ConnectionManager : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<Guid, Peer> _peers = [];
    private readonly HashSet<Peer> _joining = [];
    private readonly object _gate = new();
    private readonly HashSet<Task> _workers = [];
    private TcpListener? _listener;
    private X509Certificate2? _hostCertificate;
    private Task? _accept;
    public event Action? Changed;
    public event Action<string>? Failed;
    public Func<Peer, CancellationToken, Task>? ClientJoinedAsync { get; set; }
    public Func<Packet, CancellationToken, Task<MeshFilters>>? NegotiateFiltersAsync { get; set; }
    public Peer[] Peers { get { lock (_gate) return [.. _peers.Values.OrderBy(p => p.Id)]; } }
    // A welcomed peer that hasn't sent "ready" yet cannot join a file round,
    // but its capabilities already constrain changes to the agreed settings.
    public Peer[] FilterParticipants { get { lock (_gate) return [.. _peers.Values, .. _joining]; } }
    public int Port => ((IPEndPoint)_listener!.LocalEndpoint).Port;

    public void Bind(int port)
    {
        _hostCertificate = MeshTls.CreateHostCertificate();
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
                Track(WelcomeAsync(socket, welcome, handle));
            }
        }
        catch (Exception) when (_stop.IsCancellationRequested) { }
        catch (Exception ex) { Failed?.Invoke($"Listener stopped: {ex.Message}"); }
    }

    private async Task WelcomeAsync(TcpClient socket, Packet welcome, Func<Peer, Packet, Stream, CancellationToken, Task> handle)
    {
        PeerLink? link = null;
        Peer? peer = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            link = await PeerLink.AcceptAsync(socket, _hostCertificate!, timeout.Token).ConfigureAwait(false);
            Packet hello = await link.ReadAsync(timeout.Token, 4096).ConfigureAwait(false);
            try { ValidateHello(hello, fromHost: false); }
            catch (InvalidDataException ex)
            {
                Trace.TraceInformation("mesh.handshake.rejected peer={0} reason={1}", link.Address, ex.Message);
                await link.SendAsync(new Packet("error") { Message = ex.Message }, timeout.Token).ConfigureAwait(false);
                return;
            }
            if (hello.MeshId != Guid.Empty && hello.MeshId != welcome.MeshId)
            {
                await link.SendAsync(new Packet("error") { Message = "This endpoint hosts a different mesh than the saved folder." },
                    timeout.Token).ConfigureAwait(false);
                return;
            }
            peer = Peer.FromHello(hello, link);
            if (peer.Id == welcome.ReplicaId) throw new InvalidDataException("Cannot connect a replica to itself.");
            lock (_gate)
            {
                if (_peers.ContainsKey(peer.Id) || _joining.Any(p => p.Id == peer.Id))
                    throw new InvalidDataException("This replica is already connected.");
                _joining.Add(peer);
            }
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
            Trace.TraceInformation("mesh.handshake.end peer={0} reason={1}", link?.Address ?? "unconnected", ex.Message);
        }
        finally
        {
            if (peer != null) lock (_gate) _joining.Remove(peer);
            if (link != null) link.Close(); else socket.Dispose();
        }
    }

    public async Task<(Packet Welcome, Peer Host)> DialAsync(IPEndPoint endpoint, Packet hello)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var socket = new TcpClient(endpoint.AddressFamily) { NoDelay = true };
        PeerLink? link = null;
        try
        {
            await socket.ConnectAsync(endpoint.Address, endpoint.Port, timeout.Token).ConfigureAwait(false);
            try { link = await PeerLink.ConnectAsync(socket, timeout.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is AuthenticationException or IOException)
            {
                Trace.TraceInformation("mesh.tls.failed peer={0} reason={1}", endpoint, ex.Message);
                throw new IOException("Cannot establish an AES-GCM encrypted connection. " +
                    $"Make sure both devices run an encryption-capable build of SimpleSync {AppVersion.Current}.");
            }
            await link.SendAsync(hello, timeout.Token).ConfigureAwait(false);
            Packet reply;
            try { reply = await link.ReadAsync(timeout.Token, 4096).ConfigureAwait(false); }
            catch (EndOfStreamException)
            {
                throw new IOException("The host closed the handshake without reporting its version. " +
                    $"Make sure both devices run SimpleSync {AppVersion.Current}.");
            }
            if (reply.Type == "error") throw new InvalidDataException(reply.Message ?? "Host rejected the connection.");
            ValidateHello(reply, fromHost: true);
            if (reply.MeshId == Guid.Empty || hello.MeshId != Guid.Empty && hello.MeshId != reply.MeshId)
                throw new InvalidDataException("Host mesh ID does not match the saved mesh.");
            if (hello.Filters is { IncludeGitDirectory: true } && !reply.SupportsGitDirectory)
                throw new InvalidOperationException(Packet.GitDirectoryVersionError);
            if (hello.MeshId != Guid.Empty && hello.Filters is { } offered && reply.Filters is { } agreed &&
                offered.IncludeGitDirectory != agreed.IncludeGitDirectory && !agreed.IsNewerThan(offered))
                throw new InvalidDataException("Host did not acknowledge the saved Git repository setting.");
            if (reply.Filters == null && hello.Filters is { Enabled: true })
                throw new InvalidOperationException("The host must be updated to support this folder’s ignore settings.");
            return (reply, Peer.FromHello(reply, link));
        }
        catch { if (link != null) link.Close(); else socket.Dispose(); throw; }
    }

    private static void ValidateHello(Packet packet, bool fromHost)
    {
        if (packet.Type is "SimpleSync/1" or "SimpleSync/2")
            throw new InvalidDataException($"The {(fromHost ? "host" : "client")} uses an older handshake without version checks. " +
                $"Both devices must run SimpleSync {AppVersion.Current}.");
        if (packet.Type != Packet.Hello)
            throw new InvalidDataException("Invalid SimpleSync handshake.");
        if (!string.Equals(packet.AppVersion, AppVersion.Current, StringComparison.Ordinal))
        {
            string remote = packet.AppVersion switch
            {
                null or "" => "not reported",
                { Length: <= 32 } v when v.All(c => char.IsAsciiDigit(c) || c == '.') => v,
                _ => "invalid"
            };
            string host = fromHost ? remote : AppVersion.Current, client = fromHost ? AppVersion.Current : remote;
            throw new InvalidDataException($"SimpleSync version mismatch (host: {host}, client: {client}). Install the same version on both devices.");
        }
        if (packet.ReplicaId == Guid.Empty || string.IsNullOrWhiteSpace(packet.Name)
            || packet.Name.Length > 255 || packet.Name.Any(char.IsControl))
            throw new InvalidDataException("Invalid SimpleSync handshake.");
        if (packet.SupportsGitDirectory && packet.Filters == null ||
            !packet.SupportsGitDirectory && packet.Filters is { IncludeGitDirectory: true })
            throw new InvalidDataException(Packet.GitDirectoryVersionError);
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
            _joining.Remove(peer);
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
        _hostCertificate?.Dispose();
        _stop.Dispose();
    }
}
