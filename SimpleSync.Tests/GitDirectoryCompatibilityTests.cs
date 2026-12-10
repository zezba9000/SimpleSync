using System.Net;
using System.Net.Sockets;
using SimpleSync.Core;
using SimpleSync.Networking;
using Xunit;

namespace SimpleSync.Tests;

public sealed class GitDirectoryCompatibilityTests
{
    [Fact]
    public async Task SameVersionPeerWithoutGitCapabilityCanJoinOnlyWithGitOptInOff()
    {
        using var temp = new TestDirectory();
        await using var host = new LoopbackNode(temp, "host");
        var endpoint = IPEndPoint.Parse(await host.HostAsync());
        var hello = new Packet(Packet.Hello) { AppVersion = AppVersion.Current, Name = "Limited peer", ReplicaId = Guid.NewGuid(), Filters = new() };
        using var timeout = new CancellationTokenSource(LoopbackNode.Timeout);
        using (var socket = new TcpClient())
        {
            await socket.ConnectAsync(endpoint, timeout.Token);
            using var link = await PeerLink.ConnectAsync(socket, timeout.Token);
            await link.SendAsync(hello, timeout.Token);
            Assert.Equal(Packet.Hello, (await link.ReadAsync(timeout.Token)).Type);
            // A peer that's received its welcome but not yet sent ready counts too.
            await Assert.ThrowsAsync<InvalidOperationException>(() => host.Manager.SetFiltersAsync(includeGitDirectory: true));
            await link.SendAsync(new Packet("ready"), timeout.Token);
            await host.WaitForPeersAsync(1);
            Assert.True(host.Manager.CanSetFilters);
            Assert.False(host.Manager.CanSetGitDirectory);
            Assert.False(host.Manager.Active!.Filters.IncludeGitDirectory);
        }

        await host.WaitForPeersAsync(0);
        await host.Manager.SetFiltersAsync(includeGitDirectory: true);
        using var retry = new TcpClient();
        await retry.ConnectAsync(endpoint, timeout.Token);
        using var older = await PeerLink.ConnectAsync(retry, timeout.Token);
        await older.SendAsync(hello with
        {
            MeshId = host.Manager.Active!.MeshId, Filters = new MeshFilters { Revision = 100 }
        }, timeout.Token);
        Assert.Equal("error", (await older.ReadAsync(timeout.Token)).Type);
        Assert.True(host.Manager.Active!.Filters.IncludeGitDirectory);
        Assert.Empty(host.Manager.Peers);
    }
}
