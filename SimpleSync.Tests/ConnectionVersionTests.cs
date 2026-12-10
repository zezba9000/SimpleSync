using System.Net;
using System.Net.Sockets;
using SimpleSync.Core;
using SimpleSync.Networking;
using Xunit;

namespace SimpleSync.Tests;

public sealed class ConnectionVersionTests
{
    private static string OtherPatch
    {
        get
        {
            var version = Version.Parse(AppVersion.Current);
            return $"{version.Major}.{version.Minor}.{version.Build + 1}";
        }
    }

    [Theory]
    [InlineData(Packet.Hello, true)]
    [InlineData(Packet.Hello, false)]
    [InlineData("SimpleSync/1", false)]
    [InlineData("SimpleSync/2", false)]
    public async Task HostRejectsIncompatibleClientBeforeApplyingItsNewerSettings(string greeting, bool reportDifferentVersion)
    {
        using var temp = new TestDirectory();
        await using var host = new LoopbackNode(temp, "host");
        string address = await host.HostAsync();
        await host.Manager.SetFiltersAsync(useGitIgnore: false, ignoreHidden: false);
        var saved = host.Manager.Active!;
        using var timeout = new CancellationTokenSource(LoopbackNode.Timeout);
        using var socket = new TcpClient();
        await socket.ConnectAsync(IPEndPoint.Parse(address), timeout.Token);
        var link = new PeerLink(socket);
        await link.SendAsync(new Packet(greeting)
        {
            AppVersion = reportDifferentVersion ? OtherPatch : null, Name = "Returning replica",
            ReplicaId = Guid.NewGuid(), MeshId = saved.MeshId, SupportsGitDirectory = true,
            Filters = new MeshFilters { Revision = saved.Filters.Revision + 1 }
        }, timeout.Token);
        var rejection = await link.ReadAsync(timeout.Token);
        Assert.Equal("error", rejection.Type);
        Assert.Contains(AppVersion.Current, rejection.Message);
        if (reportDifferentVersion) Assert.Contains(OtherPatch, rejection.Message);
        await Assert.ThrowsAsync<EndOfStreamException>(() => link.ReadAsync(timeout.Token));
        Assert.Empty(host.Manager.Peers);
        Assert.Equal(saved.Filters, host.Manager.Active!.Filters);
        Assert.Null(host.Manager.Active.LastSyncTimeUtc);

        // A rejected connection must not interfere with the next matching peer.
        await using var matching = new LoopbackNode(temp, "matching");
        await matching.JoinAsync(address);
        await host.WaitForPeersAsync(1);
        await matching.SyncAsync();
        Assert.Equal(host.Checkpoint(), matching.Checkpoint());
    }

    [Theory]
    [InlineData("different")]
    [InlineData("missing")]
    [InlineData("legacy-close")]
    public async Task ClientChecksWelcomeBeforeSendingReadyOrChangingSavedMesh(string response)
    {
        using var temp = new TestDirectory();
        await using var client = new LoopbackNode(temp, "client");
        await client.HostAsync();
        var saved = client.Manager.Active!;
        await client.StopAsync();
        string record = Assert.Single(Directory.GetFiles(temp.Folder("client-settings"), "*.json"));
        string original = await File.ReadAllTextAsync(record);

        using var timeout = new CancellationTokenSource(LoopbackNode.Timeout);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var join = client.JoinAsync(listener.LocalEndpoint.ToString()!);
        using var socket = await listener.AcceptTcpClientAsync(timeout.Token);
        var link = new PeerLink(socket);
        var hello = await link.ReadAsync(timeout.Token);
        Assert.Equal(Packet.Hello, hello.Type);
        Assert.Equal(AppVersion.Current, hello.AppVersion);
        if (response == "legacy-close")
        {
            // Legacy hosts reject an unknown protocol before reading the offered mesh settings.
            Assert.DoesNotContain(hello.Type, new[] { "SimpleSync/1", "SimpleSync/2" });
            link.Close();
            var error = await Assert.ThrowsAsync<IOException>(() => join);
            Assert.Contains(AppVersion.Current, error.GetBaseException().Message);
        }
        else
        {
            await link.SendAsync(new Packet(Packet.Hello)
            {
                AppVersion = response == "missing" ? null : OtherPatch, MeshId = saved.MeshId,
                ReplicaId = Guid.NewGuid(), Name = "Other host", SupportsGitDirectory = true,
                Filters = new MeshFilters(false, false) { Revision = saved.Filters.Revision + 1 }
            }, timeout.Token);
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => join);
            Assert.Contains(AppVersion.Current, error.Message);
            Assert.Contains(response == "missing" ? "not reported" : OtherPatch, error.Message);
            await Assert.ThrowsAsync<EndOfStreamException>(() => link.ReadAsync(timeout.Token));
        }
        Assert.Null(client.Manager.Active);
        Assert.Equal(original, await File.ReadAllTextAsync(record));
    }
}
