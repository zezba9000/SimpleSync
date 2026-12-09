using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

using Reign;

namespace SimpleSync.Networking;

public static class HostAddress
{
    public static string GetLocalEndpoint(int port)
    {
        ValidatePort(port);
        var addresses = GetInterfaces();
        IPAddress local = addresses.OrderByDescending(a => a.HasGateway).Select(a => a.Local)
            .FirstOrDefault() ?? IPAddress.Loopback;
        return new IPEndPoint(local, port).ToString();
    }

    internal static void ValidatePort(int port)
    {
        if (port is < 1 or > IPEndPoint.MaxPort)
        {
            throw new ArgumentOutOfRangeException(nameof(port), "Expected a TCP listen port from 1 to 65535.");
        }
    }

    internal static IEnumerable<IPAddress> GetBroadcastAddresses()
    {
        HashSet<IPAddress> broadcasts = [];
        foreach (var address in GetInterfaces())
        {
            if (!address.SupportsBroadcast || address.Prefix is < 1 or > 30)
            {
                continue;
            }
            byte[] bytes = address.Local.GetAddressBytes();
            uint hostBits = uint.MaxValue >> address.Prefix;
            BinaryPrimitives.WriteUInt32BigEndian(bytes, BinaryPrimitives.ReadUInt32BigEndian(bytes) | hostBits);
            broadcasts.Add(new IPAddress(bytes));
        }
        if (broadcasts.Count == 0)
        {
            broadcasts.Add(IPAddress.Broadcast);
        }
        return broadcasts;
    }

    private static List<(IPAddress Local, int Prefix, bool HasGateway, bool SupportsBroadcast)> GetInterfaces()
    {
        List<(IPAddress, int, bool, bool)> addresses = [];
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }
                try
                {
                    var properties = nic.GetIPProperties();
                    bool gateway = properties.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork
                        && !g.Address.Equals(IPAddress.Any));
                    bool broadcast = nic.NetworkInterfaceType is not (NetworkInterfaceType.Ppp or NetworkInterfaceType.Tunnel);
                    foreach (var address in properties.UnicastAddresses)
                    {
                        if (address.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address.Address)
                            && !address.Address.Equals(IPAddress.Any))
                        {
                            addresses.Add((address.Address, address.PrefixLength, gateway, broadcast));
                        }
                    }
                }
                catch (NetworkInformationException) { } // Interface removed during enumeration.
            }
        }
        catch (NetworkInformationException) { }
        catch (PlatformNotSupportedException) { }
        return addresses;
    }
}

public sealed class PortMapping : IAsyncDisposable
{
    private readonly OpenedNATDevice _device;
    private readonly object _disposeLock = new();
    private Task? _close;

    public string Endpoint { get; }

    private PortMapping(OpenedNATDevice device)
    {
        _device = device;
        if (device.externalAddress is null || device.externalAddress.Equals(IPAddress.Any) ||
            device.externalAddress.Equals(IPAddress.IPv6Any) || device.PublicTcpPort is < 1 or > IPEndPoint.MaxPort)
        {
            throw new InvalidOperationException("The router did not return a usable external endpoint.");
        }
        Endpoint = new IPEndPoint(device.externalAddress, device.PublicTcpPort).ToString();
    }

    public static async Task<PortMapping> OpenAsync(int port, CancellationToken ct)
    {
        HostAddress.ValidatePort(port);
        ct.ThrowIfCancellationRequested();
        OpenedNATDevice device;
        try
        {
            // In bundled Open.NAT, int.MaxValue requests a renewable 10-minute session;
            // zero is permanent (and means delete to NAT-PMP); other durations are manual.
            device = await NATUtils.OpenPortAsync(true, false, port, int.MaxValue, "SimpleSync", ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException("Router discovery was canceled.", ex, ct);
        }
        try
        {
            // Do not abandon the operation with WaitAsync(ct): a late success owns a mapping.
            ct.ThrowIfCancellationRequested();
            return new PortMapping(device);
        }
        catch
        {
            await NATUtils.ClosePortAsync(device).ConfigureAwait(false);
            throw;
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeLock)
        {
            if (_close is null || _close.IsFaulted)
            {
                _close = NATUtils.ClosePortAsync(_device);
            }
            return new ValueTask(_close);
        }
    }
}
