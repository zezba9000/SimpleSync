using System.Diagnostics;
using SimpleSync.Core;
using Xunit;
using Xunit.Sdk;
using static SimpleSync.Tests.TestDirectory;

namespace SimpleSync.Tests;

public sealed class GitDirectoryIntegrationTests
{
    private const string Head = ".git/HEAD";
    private const string MainRef = ".git/refs/heads/main";
    private const string LooseObject = ".git/objects/ab/cdef0123456789abcdef0123456789abcdef01";
    private const string IgnoreRules = ".git/\nHEAD\nobjects/\nrefs/\n*.generated\n";
    private static readonly TimeSpan QuietWindow = TimeSpan.FromSeconds(2);

    [Fact]
    public async Task ClientOptInPersistsOnBothReplicasAndFollowsTheClientWhenItHosts()
    {
        using var temp = new TestDirectory();
        Guid meshId;
        await using (var original = new LoopbackNode(temp, "original"))
        await using (var client = new LoopbackNode(temp, "client"))
        {
            await client.JoinAsync(await original.HostAsync());
            await original.WaitForPeersAsync(1);
            meshId = original.Manager.Active!.MeshId;
            AssertPolicy(original.Manager.Active!, false);
            AssertPolicy(client.Manager.Active!, false);

            await client.Manager.SetFiltersAsync(includeGitDirectory: true).WaitAsync(LoopbackNode.Timeout);
            AssertPolicy(original.Manager.Active!, true);
            AssertPolicy(client.Manager.Active!, true);
            Assert.Null(original.Manager.Active!.LastSyncTimeUtc);
            Assert.Null(client.Manager.Active!.LastSyncTimeUtc);
        }

        foreach (string name in new[] { "original", "client" })
        {
            await using var reopened = new LoopbackNode(temp, name);
            await reopened.Manager.LoadAsync().WaitAsync(LoopbackNode.Timeout);
            var saved = Assert.Single(reopened.Manager.Meshes);
            Assert.Equal(meshId, saved.MeshId);
            AssertPolicy(saved, true);
        }

        await using var promoted = new LoopbackNode(temp, "client");
        await using var fresh = new LoopbackNode(temp, "fresh");
        await fresh.JoinAsync(await promoted.HostAsync());
        await promoted.WaitForPeersAsync(1);
        Assert.Equal(meshId, fresh.Manager.Active!.MeshId);
        AssertPolicy(fresh.Manager.Active!, true);
        await WriteTextAsync(promoted.Folder, Head, "ref: refs/heads/main\n", OldUtc);
        await fresh.SyncAsync();
        Assert.Equal("ref: refs/heads/main\n", await ReadAsync(fresh, Head));
    }

    [Fact]
    public async Task OptInTransfersRepositoryDataButPreservesCheckoutLocalFiles()
    {
        using var temp = new TestDirectory();
        await using var host = new LoopbackNode(temp, "host");
        await using var peer = new LoopbackNode(temp, "peer");
        string[] shared = [Head, MainRef, LooseObject];
        string[] local = [".git/config", ".git/index", ".git/hooks/pre-commit", ".git/index.lock", MainRef + ".lock"];
        foreach (string path in shared.Concat(local)) await WriteTextAsync(host.Folder, path, path, OldUtc);
        if (OperatingSystem.IsWindows())
        {
            string git = Path.Combine(host.Folder, ".git");
            File.SetAttributes(git, File.GetAttributes(git) | FileAttributes.Hidden);
        }
        foreach (var node in new[] { host, peer })
            await WriteTextAsync(node.Folder, ".gitignore", IgnoreRules, OldUtc);
        await WriteTextAsync(host.Folder, "build.generated", "ignored outside .git", OldUtc);
        await WriteTextAsync(host.Folder, ".secret", "hidden outside .git", OldUtc);

        await peer.JoinAsync(await host.HostAsync());
        await host.WaitForPeersAsync(1);
        await host.SyncAsync();
        Assert.False(Directory.Exists(Path.Combine(peer.Folder, ".git")));

        // The peer also ignores .git/ but has no such directory in its snapshot.
        // Both scanning the source and asking the peer about remote-only paths must allow these.
        await peer.Manager.SetFiltersAsync(includeGitDirectory: true).WaitAsync(LoopbackNode.Timeout);
        await peer.SyncAsync();
        foreach (string path in shared) Assert.Equal(path, await ReadAsync(peer, path));
        foreach (string path in local)
        {
            Assert.Equal(path, await ReadAsync(host, path));
            AssertMissing(peer, path);
        }
        AssertMissing(peer, "build.generated");
        AssertMissing(peer, ".secret");
        foreach (var node in new[] { host, peer })
            Assert.Equal(shared.Append(".gitignore").Order(), node.Manager.Active!.BaselineFiles!.Select(f => f.Path).Order());

        // Even with ordinary filters off, deleting a tracked ref must neither
        // delete its adjacent lock nor spread either checkout's config or hooks.
        await host.Manager.SetFiltersAsync(useGitIgnore: false, ignoreHidden: false).WaitAsync(LoopbackNode.Timeout);
        await WriteTextAsync(peer.Folder, ".git/config", "peer config", OldUtc.AddDays(1));
        await WriteTextAsync(peer.Folder, ".git/hooks/post-checkout", "peer hook", OldUtc);
        File.Delete(Path.Combine(peer.Folder, MainRef));
        await host.SyncAsync();
        AssertMissing(host, MainRef);
        Assert.Equal(MainRef + ".lock", await ReadAsync(host, MainRef + ".lock"));
        AssertMissing(peer, MainRef + ".lock");
        AssertMissing(peer, ".git/index");
        AssertMissing(peer, ".git/hooks/pre-commit");
        Assert.Equal(".git/config", await ReadAsync(host, ".git/config"));
        Assert.Equal("peer config", await ReadAsync(peer, ".git/config"));
        Assert.Equal("peer hook", await ReadAsync(peer, ".git/hooks/post-checkout"));
        AssertMissing(host, ".git/hooks/post-checkout");

        await peer.Manager.SetFiltersAsync(useGitIgnore: true, ignoreHidden: true, includeGitDirectory: false)
            .WaitAsync(LoopbackNode.Timeout);
        AssertPolicy(host.Manager.Active!, false);
        File.Delete(Path.Combine(peer.Folder, LooseObject));
        await WriteTextAsync(host.Folder, Head, "host-only change", OldUtc.AddDays(1));
        await peer.SyncAsync();
        Assert.Equal(LooseObject, await ReadAsync(host, LooseObject));
        AssertMissing(peer, LooseObject);
        Assert.Equal(Head, await ReadAsync(peer, Head));
    }

    [Fact]
    public async Task ProjectControlsOverrideHiddenAndIgnoreFiltersWithoutIncludingUserSettings()
    {
        using var temp = new TestDirectory();
        await using var host = new LoopbackNode(temp, "host");
        await using var peer = new LoopbackNode(temp, "peer");
        string[] controls = [".gitignore", ".gitattributes", "src/.gitignore", "src/.gitattributes",
            ".gitmodules", ".mailmap", ".lfsconfig", ".git-blame-ignore-revs", "empty/.gitkeep"];
        string[] excluded = [".env", ".gitconfig", ".git-credentials", ".gitignore.bak", ".github/private", "vendor/.gitignore", "src/private.tmp"];
        foreach (string path in controls.Concat(excluded))
            await WriteTextAsync(host.Folder, path, path switch
            {
                ".gitignore" => ".*\nvendor/\n", "src/.gitignore" => "*.tmp\n", _ => path
            }, OldUtc);
        await peer.JoinAsync(await host.HostAsync());
        await host.WaitForPeersAsync(1);
        await host.SyncAsync();
        foreach (string path in controls) AssertMissing(peer, path);
        await peer.Manager.SetFiltersAsync(includeGitDirectory: true);
        await peer.SyncAsync();
        foreach (string path in controls) Assert.Equal(await ReadAsync(host, path), await ReadAsync(peer, path));
        foreach (string path in excluded) AssertMissing(peer, path);

        await host.Manager.SetAutoSyncAsync(true);
        await WriteTextAsync(peer.Folder, "src/.gitignore", "# include private.tmp\n", DateTime.UtcNow);
        await UntilAsync(host, peer, "updated project rules and newly eligible data", () =>
            File.Exists(Path.Combine(peer.Folder, "src/private.tmp")) &&
            host.Manager.Active!.BaselineFiles!.Any(f => f.Path == "src/private.tmp"));
        Assert.Equal("# include private.tmp\n", await ReadAsync(host, "src/.gitignore"));
    }

    [Fact]
    public async Task AutoSyncIgnoresLockChurnButPropagatesLockRenamedToRef()
    {
        using var temp = new TestDirectory();
        await using var host = new LoopbackNode(temp, "host");
        await using var peer = new LoopbackNode(temp, "peer");
        await WriteTextAsync(peer.Folder, MainRef, "old ref", OldUtc);
        await WriteTextAsync(peer.Folder, ".gitignore", IgnoreRules, OldUtc);
        await peer.JoinAsync(await host.HostAsync());
        await host.WaitForPeersAsync(1);
        await peer.Manager.SetFiltersAsync(includeGitDirectory: true).WaitAsync(LoopbackNode.Timeout);
        await host.Manager.SetAutoSyncAsync(true).WaitAsync(LoopbackNode.Timeout);

        // Let the enable round and any resulting filesystem notifications drain before
        // using checkpoints to distinguish a real wakeup from an unsolicited no-op round.
        DateTime? observed = null;
        var quiet = Stopwatch.StartNew();
        await UntilAsync(host, peer, "an idle shared checkpoint", () =>
        {
            var stamp = host.Manager.Active!.LastSyncTimeUtc;
            if (stamp != peer.Manager.Active!.LastSyncTimeUtc || host.Manager.IsBusy || peer.Manager.IsBusy)
                stamp = null;
            if (observed != stamp) { observed = stamp; quiet.Restart(); }
            return observed.HasValue && quiet.Elapsed >= QuietWindow;
        });
        Assert.Equal("old ref", await ReadAsync(host, MainRef));
        DateTime before = host.Checkpoint();
        const string refLock = MainRef + ".lock";
        string lockPath = Path.Combine(peer.Folder, refLock);
        await File.WriteAllTextAsync(lockPath, "abandoned update");
        File.Delete(lockPath);
        await File.WriteAllTextAsync(lockPath, "new ref value");
        await Task.Delay(QuietWindow);
        Assert.Equal(before, host.Checkpoint());
        Assert.Equal(before, peer.Checkpoint());
        AssertMissing(host, refLock);

        File.Move(lockPath, Path.Combine(peer.Folder, MainRef), overwrite: true);
        await UntilAsync(host, peer, "a committed automatic ref update", () =>
            host.Manager.Active!.LastSyncTimeUtc is DateTime stamp && stamp > before &&
            peer.Manager.Active!.LastSyncTimeUtc == stamp && !host.Manager.IsBusy && !peer.Manager.IsBusy &&
            host.Manager.Active!.BaselineFiles!.Any(f => f.Path == MainRef && f.Size == "new ref value".Length));
        Assert.Equal("new ref value", await ReadAsync(host, MainRef));
        AssertMissing(host, refLock);
    }

    private static void AssertPolicy(MeshSettings settings, bool includeGitDirectory)
    {
        Assert.Equal(includeGitDirectory, settings.Filters.IncludeGitDirectory);
        Assert.True(settings.Filters.IgnoreHidden);
        Assert.True(settings.Filters.UseGitIgnore);
    }

    private static Task<string> ReadAsync(LoopbackNode node, string path) =>
        File.ReadAllTextAsync(Path.Combine(node.Folder, path));

    private static void AssertMissing(LoopbackNode node, string path) =>
        Assert.False(File.Exists(Path.Combine(node.Folder, path)), $"Unexpected {path} in {node.Folder}");

    private static async Task UntilAsync(LoopbackNode host, LoopbackNode peer, string expectation, Func<bool> ready)
    {
        var elapsed = Stopwatch.StartNew();
        while (!ready())
        {
            if (elapsed.Elapsed >= LoopbackNode.Timeout)
                throw new XunitException($"Timed out waiting for {expectation}. Host: {host.Manager.Status}; peer: {peer.Manager.Status}");
            await Task.Delay(25);
        }
    }
}
