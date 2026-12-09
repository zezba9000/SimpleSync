using System.Diagnostics;
using System.Text.Json.Nodes;
using SimpleSync.Core;
using Xunit;
using Xunit.Sdk;
using static SimpleSync.Tests.TestDirectory;

namespace SimpleSync.Tests;

public sealed class MeshFilterIntegrationTests
{
    [Fact]
    public async Task DefaultFiltersCanBeToggledIndependentlyFromEitherRole()
    {
        using var temp = new TestDirectory();
        await using var host = new LoopbackNode(temp, "host");
        await using var client = new LoopbackNode(temp, "client");
        LoopbackNode[] nodes = [host, client];
        await StartAsync(host, client);
        Assert.All(nodes, n => AssertFilters(n.Manager.Active!, true, true));

        await WriteTextAsync(host.Folder, ".gitignore", "*.tmp\n", OldUtc);
        await WriteTextAsync(host.Folder, "notes.txt", "visible", OldUtc);
        await WriteTextAsync(host.Folder, "build.tmp", "build", OldUtc);
        await WriteTextAsync(host.Folder, "nested/.token", "token", OldUtc);
        await WriteTextAsync(host.Folder, ".private/docs/file.txt", "private", OldUtc);
        await host.SyncAsync();
        await ExpectFileAsync(client, "notes.txt", "visible");
        await ExpectFileAsync(client, "build.tmp", null);
        await ExpectFileAsync(client, "nested/.token", null);
        await ExpectFileAsync(client, ".private/docs/file.txt", null);

        await SetFiltersAsync(client, nodes, useGitIgnore: false);
        await client.SyncAsync();
        await ExpectFileAsync(client, "build.tmp", "build");
        await ExpectFileAsync(client, "nested/.token", null);
        await ExpectFileAsync(client, ".private/docs/file.txt", null);

        await SetFiltersAsync(host, nodes, useGitIgnore: true);
        await SetFiltersAsync(host, nodes, ignoreHidden: false);
        await WriteTextAsync(host.Folder, "another.tmp", "still ignored by rule", OldUtc);
        await host.SyncAsync();
        await ExpectFileAsync(client, "another.tmp", null);
        await ExpectFileAsync(client, "nested/.token", "token");
        await ExpectFileAsync(client, ".private/docs/file.txt", "private");
    }

    [Fact]
    public async Task FiltersPersistOnEveryReplicaAndFollowTheNextHostWithoutAdvancingCheckpoints()
    {
        using var temp = new TestDirectory();
        Guid meshId;
        DateTime checkpoint;
        await using (var host = new LoopbackNode(temp, "host"))
        await using (var client = new LoopbackNode(temp, "client"))
        await using (var late = new LoopbackNode(temp, "late"))
        {
            string endpoint = await StartAsync(host, client);
            await host.SyncAsync();
            checkpoint = host.Checkpoint();
            meshId = host.Manager.Active!.MeshId;
            await WriteTextAsync(host.Folder, "pending.txt", "not synchronized", OldUtc);
            await SetFiltersAsync(host, [host, client], ignoreHidden: false);
            await SetFiltersAsync(client, [host, client], useGitIgnore: false);
            await late.JoinAsync(endpoint);
            await host.WaitForPeersAsync(2);
            await WaitForFiltersAsync([host, client, late], false, false);

            // Give any mistakenly scheduled round time to commit. Even fresh
            // checkpoint metadata on the late joiner would mean it was marked current.
            await Task.Delay(TimeSpan.FromSeconds(2));
            Assert.All(new[] { host, client, late }, n => Assert.False(n.Manager.AutoSyncEnabled));
            Assert.Equal(checkpoint, host.Checkpoint());
            Assert.Equal(checkpoint, client.Checkpoint());
            Assert.Null(late.Manager.Active!.LastSyncTimeUtc);
            await ExpectFileAsync(client, "pending.txt", null);
            await ExpectFileAsync(late, "pending.txt", null);
        }

        // Load every record from disk *before* there is any session to update it.
        foreach (var name in new[] { "host", "client", "late" })
        {
            await using var restarted = new LoopbackNode(temp, name);
            await restarted.Manager.LoadAsync().WaitAsync(LoopbackNode.Timeout);
            var saved = Assert.Single(restarted.Manager.Meshes);
            AssertFilters(saved, false, false);
            Assert.Equal(meshId, saved.MeshId);
            Assert.Equal(name == "late" ? (DateTime?)null : checkpoint, saved.LastSyncTimeUtc);
        }

        await using var promoted = new LoopbackNode(temp, "client");
        await using var fresh = new LoopbackNode(temp, "fresh");
        await StartAsync(promoted, fresh);
        Assert.Equal(meshId, promoted.Manager.Active!.MeshId);
        Assert.Equal(checkpoint, promoted.Checkpoint());
        await WaitForFiltersAsync([promoted, fresh], false, false);
        await WriteTextAsync(promoted.Folder, ".gitignore", "*.tmp\n", OldUtc);
        await WriteTextAsync(promoted.Folder, ".cache/out.tmp", "both filters off", OldUtc);
        await fresh.SyncAsync();
        await ExpectFileAsync(fresh, ".cache/out.tmp", "both filters off");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OlderSavedMeshesReopenWithGitOptInOff(bool predatesAllFilters)
    {
        using var temp = new TestDirectory();
        Guid meshId;
        await using (var host = new LoopbackNode(temp, "legacy"))
        {
            await host.HostAsync();
            meshId = host.Manager.Active!.MeshId;
        }
        string path = Assert.Single(Directory.GetFiles(temp.Folder("legacy-settings"), "*.json"));
        var old = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        if (predatesAllFilters) old.Remove(nameof(MeshSettings.Filters));
        else
        {
            var filters = old[nameof(MeshSettings.Filters)]!.AsObject();
            filters.Remove(nameof(MeshFilters.IncludeGitDirectory));
            filters[nameof(MeshFilters.UseGitIgnore)] = false; // Preserve the user's previous choice.
        }
        await File.WriteAllTextAsync(path, old.ToJsonString());

        await using var reopened = new LoopbackNode(temp, "legacy");
        await reopened.Manager.LoadAsync().WaitAsync(LoopbackNode.Timeout);
        var saved = Assert.Single(reopened.Manager.Meshes);
        AssertFilters(saved, predatesAllFilters, true);
        Assert.False(saved.Filters.IncludeGitDirectory);
        Assert.Equal(meshId, saved.MeshId);
        await reopened.Manager.ReopenAsync(saved).WaitAsync(LoopbackNode.Timeout);
        AssertFilters(reopened.Manager.Active!, predatesAllFilters, true);
        Assert.False(reopened.Manager.Active!.Filters.IncludeGitDirectory);
    }

    [Fact]
    public Task OneClientsGitignoreProtectsAllReplicasUntilTheRuleIsRemoved() =>
        CheckMeshWideExclusionAsync(windowsAttributes: false);

    [WindowsFact]
    public Task OneClientsHiddenAttributesProtectAllReplicasUntilHiddenFilteringIsDisabled() =>
        CheckMeshWideExclusionAsync(windowsAttributes: true);

    private static async Task CheckMeshWideExclusionAsync(bool windowsAttributes)
    {
        using var temp = new TestDirectory();
        await using var host = new LoopbackNode(temp, "host");
        await using var filterOwner = new LoopbackNode(temp, "filter-owner");
        await using var third = new LoopbackNode(temp, "third");
        LoopbackNode[] nodes = [host, filterOwner, third];
        await StartAsync(host, filterOwner, third);

        const string known = "former.txt";
        const string remoteOnly = "cache/only-on-host.txt";
        await WriteTextAsync(host.Folder, known, "baseline", OldUtc);
        await host.SyncAsync();
        DateTime before = host.Checkpoint();
        foreach (var node in nodes) await ExpectFileAsync(node, known, "baseline");

        if (windowsAttributes)
        {
            MarkHidden(Path.Combine(filterOwner.Folder, known));
            MarkHidden(Directory.CreateDirectory(Path.Combine(filterOwner.Folder, "cache")).FullName);
        }
        else
            await WriteTextAsync(filterOwner.Folder, ".gitignore", "former.txt\ncache/\n", OldUtc);

        // There is no copy of remoteOnly at the replica excluding it. Merely
        // omitting locally ignored files from that replica's inventory cannot work.
        await WriteTextAsync(host.Folder, remoteOnly, "remote only", OldUtc);
        File.Delete(Path.Combine(third.Folder, known));
        await WriteTextAsync(host.Folder, known, "newer but still pre-checkpoint", OldUtc.AddDays(1));
        await WriteTextAsync(third.Folder, "unrelated.txt", "still synced", OldUtc);
        await third.SyncAsync();
        DateTime filtered = host.Checkpoint();
        Assert.True(filtered > before);
        foreach (var node in nodes)
        {
            Assert.Equal(filtered, node.Checkpoint());
            await ExpectFileAsync(node, "unrelated.txt", "still synced");
        }
        await ExpectFileAsync(host, known, "newer but still pre-checkpoint");
        await ExpectFileAsync(filterOwner, known, "baseline");
        await ExpectFileAsync(third, known, null);
        await ExpectFileAsync(host, remoteOnly, "remote only");
        await ExpectFileAsync(filterOwner, remoteOnly, null);
        await ExpectFileAsync(third, remoteOnly, null);

        if (windowsAttributes)
            await SetFiltersAsync(filterOwner, nodes, ignoreHidden: false);
        else
            File.Delete(Path.Combine(filterOwner.Folder, ".gitignore"));

        // Re-inclusion must not reinterpret a filtered checkpoint as a deletion:
        // both candidate timestamps predate even the initial successful sync.
        await filterOwner.SyncAsync();
        foreach (var node in nodes)
        {
            await ExpectFileAsync(node, known, "newer but still pre-checkpoint");
            await ExpectFileAsync(node, remoteOnly, "remote only");
        }
    }

    [Fact]
    public async Task EditingOnlyAnIgnoredDotGitignoreTriggersAutomaticReconciliation()
    {
        using var temp = new TestDirectory();
        await using var host = new LoopbackNode(temp, "host");
        await using var client = new LoopbackNode(temp, "client");
        LoopbackNode[] nodes = [host, client];
        await WriteTextAsync(host.Folder, "out.tmp", "already on host", OldUtc);
        await WriteTextAsync(client.Folder, ".gitignore", "*.tmp\n", OldUtc);
        await StartAsync(host, client);
        await client.Manager.SetAutoSyncAsync(true).WaitAsync(LoopbackNode.Timeout);

        DateTime last = await WaitForIdleCheckpointAsync(nodes);
        await ExpectFileAsync(client, "out.tmp", null);
        await File.WriteAllTextAsync(Path.Combine(client.Folder, ".gitignore"), "# now included\n");
        await WaitForAsync(nodes, "automatic sync after changing the rule", () =>
            host.Manager.Active?.LastSyncTimeUtc is DateTime current && current > last &&
            current == client.Manager.Active?.LastSyncTimeUtc &&
            File.Exists(Path.Combine(client.Folder, "out.tmp")));
        await ExpectFileAsync(client, "out.tmp", "already on host");
    }

    [Fact]
    public async Task MovingADirectoryAllowedByANegationTriggersAutoSync()
    {
        using var temp = new TestDirectory();
        await using var host = new LoopbackNode(temp, "host");
        await using var client = new LoopbackNode(temp, "client");
        LoopbackNode[] nodes = [host, client];
        await WriteTextAsync(host.Folder, ".gitignore", "*\n!docs/\n!/docs/guide.txt\n", OldUtc);
        string source = temp.Folder("incoming");
        await WriteTextAsync(source, "guide.txt", "included by exception", OldUtc);
        await WriteTextAsync(source, "draft.txt", "still ignored", OldUtc);
        await StartAsync(host, client);
        await host.Manager.SetAutoSyncAsync(true).WaitAsync(LoopbackNode.Timeout);
        DateTime last = await WaitForIdleCheckpointAsync(nodes);

        // Moving the populated directory can produce just one event: "docs".
        Directory.Move(source, Path.Combine(host.Folder, "docs"));
        await WaitForAsync(nodes, "automatic sync of the moved-in directory", () =>
            host.Manager.Active?.LastSyncTimeUtc is DateTime current && current > last &&
            current == client.Manager.Active?.LastSyncTimeUtc &&
            File.Exists(Path.Combine(client.Folder, "docs/guide.txt")));
        await ExpectFileAsync(client, "docs/guide.txt", "included by exception");
        await ExpectFileAsync(client, "docs/draft.txt", null);
    }

    private static async Task<DateTime> WaitForIdleCheckpointAsync(LoopbackNode[] nodes)
    {
        // Drain the enable/join rounds so only the subsequent file event can wake the mesh.
        DateTime? last = null;
        var quiet = Stopwatch.StartNew();
        await WaitForAsync(nodes, "idle shared checkpoint", () =>
        {
            var current = nodes[0].Manager.Active!.LastSyncTimeUtc;
            if (current is null || nodes.Any(n => n.Manager.Active?.LastSyncTimeUtc != current || n.Manager.IsBusy))
            {
                quiet.Restart();
                return false;
            }
            if (current != last) { last = current; quiet.Restart(); }
            return quiet.Elapsed >= TimeSpan.FromSeconds(2);
        });
        return last!.Value;
    }

    private static async Task<string> StartAsync(LoopbackNode host, params LoopbackNode[] clients)
    {
        string endpoint = await host.HostAsync();
        foreach (var client in clients) await client.JoinAsync(endpoint);
        await host.WaitForPeersAsync(clients.Length);
        return endpoint;
    }

    private static async Task SetFiltersAsync(LoopbackNode requester, LoopbackNode[] nodes,
        bool? useGitIgnore = null, bool? ignoreHidden = null)
    {
        var prior = requester.Manager.Active!.Filters;
        await requester.Manager.SetFiltersAsync(useGitIgnore: useGitIgnore, ignoreHidden: ignoreHidden)
            .WaitAsync(LoopbackNode.Timeout);
        await WaitForFiltersAsync(nodes, useGitIgnore ?? prior.UseGitIgnore, ignoreHidden ?? prior.IgnoreHidden);
    }

    private static Task WaitForFiltersAsync(LoopbackNode[] nodes, bool useGitIgnore, bool ignoreHidden) =>
        WaitForAsync(nodes, $"UseGitIgnore={useGitIgnore}, IgnoreHidden={ignoreHidden}", () =>
            nodes.All(n => n.Manager.Active?.Filters is { } f &&
                f.UseGitIgnore == useGitIgnore && f.IgnoreHidden == ignoreHidden));

    private static void AssertFilters(MeshSettings settings, bool useGitIgnore, bool ignoreHidden)
    {
        Assert.Equal(useGitIgnore, settings.Filters.UseGitIgnore);
        Assert.Equal(ignoreHidden, settings.Filters.IgnoreHidden);
    }

    private static async Task WaitForAsync(LoopbackNode[] nodes, string expectation, Func<bool> condition)
    {
        var timer = Stopwatch.StartNew();
        while (!condition())
        {
            if (timer.Elapsed >= LoopbackNode.Timeout)
                throw new XunitException($"Timed out waiting for {expectation}. " +
                    string.Join("; ", nodes.Select(n => $"{Path.GetFileName(n.Folder)}: {n.Manager.Status}")));
            await Task.Delay(25);
        }
    }

    private static async Task ExpectFileAsync(LoopbackNode node, string path, string? content)
    {
        string full = Path.Combine(node.Folder, path);
        if (content is null) Assert.False(File.Exists(full), $"Unexpected file: {full}");
        else Assert.Equal(content, await File.ReadAllTextAsync(full));
    }

    private static void MarkHidden(string path) =>
        File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Hidden);

    private sealed class WindowsFactAttribute : FactAttribute
    {
        public WindowsFactAttribute()
        {
            if (!OperatingSystem.IsWindows()) Skip = "Requires Windows hidden attributes.";
        }
    }
}
