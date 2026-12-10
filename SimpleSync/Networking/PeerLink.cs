using System;
using System.Buffers.Binary;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using SimpleSync.Core;

namespace SimpleSync.Networking;

// A bounded, length-prefixed JSON header, optionally followed by exactly File.Size
// raw bytes. Only one RPC per direction; the opposite direction remains independent
// so a client can request a sync while serving the host's inventory/file requests.
internal sealed record Packet(string Type)
{
    // Older hosts must reject the greeting before adopting any offered settings.
    // This wire marker is distinct from the app release, checked on every connection.
    public const string Hello = "SimpleSync/3";
    public const string GitDirectoryVersionError = "Update all connected devices to sync Git repository data (.git).";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AppVersion { get; init; }
    public string? Name { get; init; }
    public Guid MeshId { get; init; }
    public Guid ReplicaId { get; init; }
    // Feature capabilities are checked independently after the release matches.
    public bool SupportsAutoSync { get; init; }
    // Non-null in a hello from versions that can negotiate and enforce filtered inventories.
    public MeshFilters? Filters { get; init; }
    public bool SupportsGitDirectory { get; init; }
    public bool? UseGitIgnore { get; init; }
    public bool? IgnoreHidden { get; init; }
    public bool? IncludeGitDirectory { get; init; }
    public string[]? Paths { get; init; }
    public bool? AutoSync { get; init; }
    public long Revision { get; init; }
    public FileEntry? File { get; init; }
    public Inventory? Inventory { get; init; }
    public string? Message { get; init; }
}

internal sealed class PeerLink : IDisposable
{
    private const int MaxHeader = 16 * 1024 * 1024;
    private readonly TcpClient _socket;
    private readonly SslStream _stream;
    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly CancellationTokenSource _closed = new();
    private Pending? _pending;
    private int _closing;
    public CancellationToken Closed => _closed.Token;
    public string Address { get; }

    private PeerLink(TcpClient socket, SslStream stream)
    {
        _socket = socket;
        _stream = stream;
        Address = socket.Client.RemoteEndPoint?.ToString() ?? "peer";
    }

    public static async Task<PeerLink> ConnectAsync(TcpClient socket, CancellationToken ct) =>
        new(socket, await MeshTls.OpenAsync(socket, null, ct).ConfigureAwait(false));

    public static async Task<PeerLink> AcceptAsync(TcpClient socket, X509Certificate2 certificate, CancellationToken ct) =>
        new(socket, await MeshTls.OpenAsync(socket, certificate, ct).ConfigureAwait(false));

    private sealed record Pending(Func<Packet, Stream, CancellationToken, Task>? Download)
    {
        public TaskCompletionSource<Packet> Response { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public async Task<Packet> ReadAsync(CancellationToken ct, int limit = MaxHeader)
    {
        byte[] prefix = new byte[4];
        await _stream.ReadExactlyAsync(prefix, ct).ConfigureAwait(false);
        int size = BinaryPrimitives.ReadInt32BigEndian(prefix);
        if (size <= 0 || size > limit) throw new InvalidDataException("Invalid mesh message length.");
        byte[] data = new byte[size];
        await _stream.ReadExactlyAsync(data, ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<Packet>(data) ?? throw new InvalidDataException("Empty mesh message.");
    }

    public async Task SendAsync(Packet packet, CancellationToken ct, Func<Stream, CancellationToken, Task>? upload = null)
    {
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(packet);
        if (data.Length > MaxHeader) throw new InvalidDataException("Mesh inventory exceeds the 16 MiB protocol limit.");
        byte[] prefix = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(prefix, data.Length);
        await _writer.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _stream.WriteAsync(prefix, ct).ConfigureAwait(false);
            await _stream.WriteAsync(data, ct).ConfigureAwait(false);
            if (upload != null) await upload(_stream, ct).ConfigureAwait(false);
        }
        catch
        {
            // A partial frame cannot be reused.
            Close();
            throw;
        }
        finally { _writer.Release(); }
    }

    public async Task<Packet> CallAsync(Packet request, CancellationToken ct,
        Func<Stream, CancellationToken, Task>? upload = null,
        Func<Packet, Stream, CancellationToken, Task>? download = null)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, Closed);
        var call = new Pending(download);
        if (Interlocked.CompareExchange(ref _pending, call, null) != null)
            throw new InvalidOperationException("Another peer request is in progress.");
        try
        {
            await SendAsync(request, lifetime.Token, upload).ConfigureAwait(false);
            Packet reply = await call.Response.Task.WaitAsync(lifetime.Token).ConfigureAwait(false);
            if (reply.Type == "error") throw new IOException(reply.Message ?? "Peer request failed.");
            return reply;
        }
        catch (OperationCanceledException)
        {
            Close();
            throw new IOException("Peer connection ended before the request completed.");
        }
        finally { Interlocked.CompareExchange(ref _pending, null, call); }
    }

    public async Task RunAsync(Func<Packet, Stream, CancellationToken, Task> handle)
    {
        try
        {
            while (!Closed.IsCancellationRequested)
            {
                Packet packet = await ReadAsync(Closed).ConfigureAwait(false);
                if (packet.Type is "reply" or "data" or "error")
                {
                    Pending call = Volatile.Read(ref _pending) ?? throw new InvalidDataException("Unexpected peer reply.");
                    if (packet.Type == "data")
                    {
                        if (call.Download == null) throw new InvalidDataException("Unexpected file payload.");
                        await call.Download(packet, _stream, Closed).ConfigureAwait(false);
                    }
                    else if (packet.Type == "reply" && call.Download != null)
                        throw new InvalidDataException("Missing file payload.");
                    if (!call.Response.TrySetResult(packet)) throw new InvalidDataException("Duplicate peer reply.");
                }
                else await handle(packet, _stream, Closed).ConfigureAwait(false);
            }
        }
        finally { Close(); }
    }

    public void Dispose() => Close();

    public void Close()
    {
        if (Interlocked.Exchange(ref _closing, 1) != 0) return;
        _closed.Cancel();
        _socket.Dispose();
        _stream.Dispose();
    }
}
