using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Unicode;
using System.Threading;
using System.Threading.Tasks;

namespace SimpleSync.Networking;

public sealed record DiscoveredMesh(string Name, string Endpoint);

public sealed class DiscoveryService
{
    public const int DiscoveryPort = 45831;
    private const int MaxNameBytes = 1024;
    private const int MaxMeshes = 256;
    private const int AnnounceIntervalMs = 2000;
    private const int SnapshotIntervalMs = 1000;
    private const int ExpireAfterMs = 8000;

    // Wire format: versioned magic, TCP listen port (unsigned big endian), UTF-8 name.
    // No address field: the receiving socket supplies the host's address.
    private static ReadOnlySpan<byte> Magic => "SimpleSync/1\0"u8;
    private static int HeaderSize => Magic.Length + sizeof(ushort);

    public async Task ListenAsync(Action<IReadOnlyList<DiscoveredMesh>> update, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(update);
        ct.ThrowIfCancellationRequested();
        using Socket socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.ExclusiveAddressUse = false;
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        IPEndPoint any = new(IPAddress.Any, DiscoveryPort);
        socket.Bind(any);

        Dictionary<string, (DiscoveredMesh Mesh, long LastSeen)> hosts = new(StringComparer.Ordinal);
        // One extra byte detects truncation on systems that don't report MessageSize.
        byte[] buffer = new byte[HeaderSize + MaxNameBytes + 1];
        update(Array.Empty<DiscoveredMesh>());
        while (true)
        {
            using CancellationTokenSource tick = CancellationTokenSource.CreateLinkedTokenSource(ct);
            tick.CancelAfter(SnapshotIntervalMs);
            while (!tick.IsCancellationRequested)
            {
                SocketReceiveFromResult result;
                try
                {
                    result = await socket.ReceiveFromAsync(buffer.AsMemory(), SocketFlags.None, any, tick.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (tick.IsCancellationRequested)
                {
                    break;
                }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.MessageSize)
                {
                    continue;
                }

                if (TryDecode(buffer.AsSpan(0, result.ReceivedBytes), ((IPEndPoint)result.RemoteEndPoint).Address) is { } mesh
                    && (hosts.Count < MaxMeshes || hosts.ContainsKey(mesh.Endpoint)))
                {
                    hosts[mesh.Endpoint] = (mesh, Environment.TickCount64);
                }
            }

            ct.ThrowIfCancellationRequested();
            long now = Environment.TickCount64;
            foreach (var host in hosts)
            {
                if (now - host.Value.LastSeen >= ExpireAfterMs)
                {
                    hosts.Remove(host.Key);
                }
            }
            update(hosts.Values.Select(h => h.Mesh).OrderBy(h => h.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(h => h.Endpoint, StringComparer.Ordinal).ToArray());
        }
    }

    public async Task AnnounceAsync(string name, int port, CancellationToken ct)
    {
        HostAddress.ValidatePort(port);
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(name) || name.Length > MaxNameBytes || name.Any(char.IsControl))
        {
            throw new ArgumentException("Expected a non-empty mesh name without control characters.", nameof(name));
        }
        UTF8Encoding utf8 = new(false, true);
        int length = utf8.GetByteCount(name);
        if (length > MaxNameBytes)
        {
            throw new ArgumentException($"Mesh names cannot exceed {MaxNameBytes} UTF-8 bytes.", nameof(name));
        }
        byte[] packet = new byte[HeaderSize + length];
        Magic.CopyTo(packet);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(Magic.Length), (ushort)port);
        utf8.GetBytes(name, packet.AsSpan(HeaderSize));

        using Socket socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { EnableBroadcast = true };
        while (true)
        {
            foreach (IPAddress address in HostAddress.GetBroadcastAddresses())
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await socket.SendToAsync(packet.AsMemory(), SocketFlags.None, new IPEndPoint(address, DiscoveryPort), ct)
                        .ConfigureAwait(false);
                }
                catch (SocketException)
                {
                    // Interfaces may disappear, or not permit broadcasts. Retry next interval.
                }
            }
            await Task.Delay(AnnounceIntervalMs, ct).ConfigureAwait(false);
        }
    }

    private static DiscoveredMesh? TryDecode(ReadOnlySpan<byte> packet, IPAddress source)
    {
        if (packet.Length <= HeaderSize || packet.Length > HeaderSize + MaxNameBytes || !packet.StartsWith(Magic))
        {
            return null;
        }
        int port = BinaryPrimitives.ReadUInt16BigEndian(packet[Magic.Length..]);
        ReadOnlySpan<byte> encodedName = packet[HeaderSize..];
        if (port == 0 || !Utf8.IsValid(encodedName))
        {
            return null;
        }
        string name = Encoding.UTF8.GetString(encodedName);
        return string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl)
            ? null : new DiscoveredMesh(name, new IPEndPoint(source, port).ToString());
    }
}
