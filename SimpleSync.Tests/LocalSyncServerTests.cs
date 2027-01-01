using System.Net;
using System.Net.Sockets;
using SimpleSync.Networking;
using Xunit;
using static SimpleSync.Tests.TestDirectory;

namespace SimpleSync.Tests;

public sealed class LocalSyncServerTests
{
    [Fact]
    public async Task PostFromEitherRoleCompletesFullRoundAndListenerFollowsMembership()
    {
        using var temp = new TestDirectory();
        await using var host = new LoopbackNode(temp, "host");
        await using var first = new LoopbackNode(temp, "first");
        await using var second = new LoopbackNode(temp, "second");
        string mesh = await host.HostAsync();
        Assert.Null(host.Manager.LocalHttpEndpoint);
        await first.JoinAsync(mesh);
        await host.WaitForPeersAsync(1);
        using var hostApi = await OpenAsync(host);
        using var clientApi = await OpenAsync(first);
        await second.JoinAsync(mesh);
        await host.WaitForPeersAsync(2);

        await WriteTextAsync(second.Folder, "file.txt", "initial", OldUtc);
        using var requested = await clientApi.PostAsync("/sync", null);
        Assert.Equal(HttpStatusCode.NoContent, requested.StatusCode);
        Assert.Equal(host.Checkpoint(), first.Checkpoint());
        Assert.Equal(host.Checkpoint(), second.Checkpoint());
        Assert.Equal("initial", await File.ReadAllTextAsync(Path.Combine(first.Folder, "file.txt")));

        await second.StopAsync();
        await host.WaitForPeersAsync(1);
        await WriteTextAsync(first.Folder, "file.txt", "updated", OldUtc.AddHours(1));
        using var local = await hostApi.PostAsync("/sync", null);
        Assert.Equal(HttpStatusCode.NoContent, local.StatusCode);
        Assert.Equal("updated", await File.ReadAllTextAsync(Path.Combine(host.Folder, "file.txt")));

        await first.StopAsync();
        await host.WaitForPeersAsync(0);
        await Task.WhenAll(AssertClosedAsync(first, clientApi), AssertClosedAsync(host, hostApi));

        await first.JoinAsync(mesh);
        await host.WaitForPeersAsync(1);
        using var reopenedHost = await OpenAsync(host);
        using var reopenedClient = await OpenAsync(first);
        using var retry = await reopenedHost.PostAsync("/sync", null);
        Assert.Equal(HttpStatusCode.NoContent, retry.StatusCode);
        await host.StopAsync();
        await first.WaitForPeersAsync(0);
        await Task.WhenAll(AssertClosedAsync(first, reopenedClient), AssertClosedAsync(host, reopenedHost));
    }

    [Fact]
    public async Task OverlappingRequestsAreRejectedAndAFailedRoundCanBeRetried()
    {
        bool connected = true;
        int calls = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task SyncAsync()
        {
            if (Interlocked.Increment(ref calls) != 1) return;
            started.SetResult();
            await finish.Task;
            throw new IOException("Sync failed");
        }

        var server = new LocalSyncServer(0, () => connected, () => false, SyncAsync, Assert.Fail);
        await server.RefreshAsync();
        try
        {
            using var api = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(server.Endpoint!) };
            var first = api.PostAsync("/sync", null);
            await started.Task.WaitAsync(LoopbackNode.Timeout);
            using var overlapping = await api.PostAsync("/sync", null).WaitAsync(LoopbackNode.Timeout);
            Assert.Equal(HttpStatusCode.Conflict, overlapping.StatusCode);
            Assert.Equal(1, calls);
            finish.SetResult();
            using var failed = await first;
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
            using var retry = await api.PostAsync("/sync", null);
            Assert.Equal(HttpStatusCode.NoContent, retry.StatusCode);
            Assert.Equal(2, calls);
        }
        finally
        {
            finish.TrySetResult();
            connected = false;
            await server.RefreshAsync();
        }
    }

    [Fact]
    public async Task OnlyLocalBodylessPostToSyncCanStartARound()
    {
        using var temp = new TestDirectory();
        await using var host = new LoopbackNode(temp, "host");
        await using var client = new LoopbackNode(temp, "client");
        await client.JoinAsync(await host.HostAsync());
        using var api = await OpenAsync(client);

        using var get = await api.GetAsync("/sync");
        Assert.Equal(HttpStatusCode.MethodNotAllowed, get.StatusCode);
        Assert.Contains("POST", get.Content.Headers.Allow);
        using var other = await api.PostAsync("/stop", null);
        Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
        using var body = await api.PostAsync("/sync", new StringContent("unexpected"));
        Assert.Equal(HttpStatusCode.BadRequest, body.StatusCode);
        using var browser = new HttpRequestMessage(HttpMethod.Post, "/sync");
        browser.Headers.Add("Origin", "https://example.org");
        using var crossOrigin = await api.SendAsync(browser);
        Assert.Equal(HttpStatusCode.Forbidden, crossOrigin.StatusCode);
        using var foreign = new HttpRequestMessage(HttpMethod.Post, "/sync");
        foreign.Headers.Host = "example.org";
        using var unknownHost = await api.SendAsync(foreign);
        Assert.Equal(HttpStatusCode.Forbidden, unknownHost.StatusCode);
        Assert.Null(host.Manager.Active!.LastSyncTimeUtc);
        Assert.Null(client.Manager.Active!.LastSyncTimeUtc);
    }

    [Fact]
    public async Task OccupiedHttpPortDoesNotPreventJoiningOrManualSync()
    {
        using var occupied = new TcpListener(IPAddress.Loopback, 0);
        occupied.Start();
        using var temp = new TestDirectory();
        await using var host = new LoopbackNode(temp, "host");
        await using var client = new LoopbackNode(temp, "client", ((IPEndPoint)occupied.LocalEndpoint).Port);
        await client.JoinAsync(await host.HostAsync());
        await host.WaitForPeersAsync(1);
        Assert.Null(client.Manager.LocalHttpEndpoint);
        Assert.Contains("Local sync API unavailable", client.Manager.Status);
        await client.SyncAsync();
        Assert.Equal(host.Checkpoint(), client.Checkpoint());
    }

    private static async Task<HttpClient> OpenAsync(LoopbackNode node)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (node.Manager.LocalHttpEndpoint == null && !node.Manager.Status.Contains("API unavailable"))
            await Task.Delay(10, timeout.Token);
        Assert.True(node.Manager.LocalHttpEndpoint != null, node.Manager.Status);
        var uri = new Uri(node.Manager.LocalHttpEndpoint);
        Assert.Equal("127.0.0.1", uri.Host);
        return new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = uri, Timeout = LoopbackNode.Timeout };
    }

    private static async Task AssertClosedAsync(LoopbackNode node, HttpClient api)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (node.Manager.LocalHttpEndpoint != null)
            await Task.Delay(10, timeout.Token);
        using var socket = new TcpClient();
        await Assert.ThrowsAsync<SocketException>(() => socket.ConnectAsync(IPAddress.Loopback, api.BaseAddress!.Port));
    }
}
