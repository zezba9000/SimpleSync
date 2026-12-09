using System.Diagnostics;
using System.Text;
using Xunit;
using Xunit.Sdk;
using static SimpleSync.Tests.TestDirectory;

namespace SimpleSync.Tests;

public sealed class AutoSyncTests
{
    // Positive assertions poll for a committed result, not for a particular debounce delay.
    // Negative assertions observe a quiet window; they don't demand exactly one sync round.
    private static readonly TimeSpan QuietWindow = TimeSpan.FromSeconds(2);

    [Fact]
    public async Task ClientsCanEnableAndDisableForAllParticipants()
    {
        using var temp = new TestDirectory();
        await using var host = new LoopbackNode(temp, "host");
        await using var first = new LoopbackNode(temp, "first");
        await using var second = new LoopbackNode(temp, "second");
        LoopbackNode[] nodes = [host, first, second];
        string endpoint = await host.HostAsync();
        await first.JoinAsync(endpoint);
        await second.JoinAsync(endpoint);
        await host.WaitForPeersAsync(2);
        Assert.All(nodes, node => Assert.False(node.Manager.AutoSyncEnabled));

        const string seed = "while-off.txt";
        await WriteTextAsync(second.Folder, seed, "before enabling", OldUtc);
        await Task.Delay(QuietWindow);
        Assert.All(nodes, node => Assert.Null(node.Manager.Active!.LastSyncTimeUtc));
        Assert.False(File.Exists(Path.Combine(host.Folder, seed)));
        Assert.False(File.Exists(Path.Combine(first.Folder, seed)));

        // No post-enable writes: turning it on must reconcile existing data.
        await SetModeAsync(first, true, nodes);
        await WaitForRoundAsync(nodes, null, (seed, "before enabling"));
        DateTime checkpoint = await WaitForQuietCheckpointAsync(nodes);
        await SetModeAsync(second, false, nodes);

        const string pending = "after-disable.txt";
        await WriteTextAsync(first.Folder, pending, "local only", OldUtc);
        await Task.Delay(QuietWindow);
        Assert.All(nodes, node => Assert.Equal(checkpoint, node.Checkpoint()));
        Assert.False(File.Exists(Path.Combine(host.Folder, pending)));
        Assert.False(File.Exists(Path.Combine(second.Folder, pending)));
    }

    [Fact]
    public async Task LateJoinInheritsEnabledModeAndReconcilesWithoutAnotherEdit()
    {
        using var temp = new TestDirectory();
        await using var host = new LoopbackNode(temp, "host");
        await using var first = new LoopbackNode(temp, "first");
        await using var late = new LoopbackNode(temp, "late");
        string endpoint = await host.HostAsync();
        await first.JoinAsync(endpoint);
        await host.WaitForPeersAsync(1);
        await WriteTextAsync(first.Folder, "existing.txt", "already shared", OldUtc);
        await WriteTextAsync(late.Folder, "archive.txt", "offline file", OldUtc);
        await SetModeAsync(host, true, [host, first]);
        await WaitForRoundAsync([host, first], null, ("existing.txt", "already shared"));
        DateTime beforeJoin = await WaitForQuietCheckpointAsync([host, first]);

        await late.JoinAsync(endpoint);
        await host.WaitForPeersAsync(2);
        LoopbackNode[] nodes = [host, first, late];
        await WaitForModeAsync(true, nodes);
        await WaitForRoundAsync(nodes, beforeJoin, ("existing.txt", "already shared"), ("archive.txt", "offline file"));

        // Let join/transfer notifications drain before relying on a fresh
        // notification from the newcomer's own watcher.
        DateTime joined = await WaitForQuietCheckpointAsync(nodes);
        File.Delete(Path.Combine(late.Folder, "archive.txt"));
        await WaitForRoundAsync(nodes, joined, ("existing.txt", "already shared"));
        Assert.All(nodes, node => Assert.False(File.Exists(Path.Combine(node.Folder, "archive.txt"))));
        await SetModeAsync(host, false, nodes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NestedCreateEditRenameAndDeletePropagateFromEitherRole(bool hostCreates)
    {
        using var temp = new TestDirectory();
        await using var host = new LoopbackNode(temp, "host");
        await using var first = new LoopbackNode(temp, "first");
        await using var second = new LoopbackNode(temp, "second");
        LoopbackNode[] nodes = [host, first, second];
        const string nested = "docs/drafts";
        const string original = nested + "/note.txt";
        const string renamed = nested + "/renamed.txt";
        // Already-existing directories: a non-recursive watcher won't see a root
        // directory creation and accidentally kick off the right sync.
        foreach (var node in nodes) Directory.CreateDirectory(Path.Combine(node.Folder, nested));
        string endpoint = await host.HostAsync();
        await first.JoinAsync(endpoint);
        await second.JoinAsync(endpoint);
        await host.WaitForPeersAsync(2);
        await SetModeAsync(host, true, nodes);
        await WaitForRoundAsync(nodes, null);
        DateTime before = await WaitForQuietCheckpointAsync(nodes);

        var creator = hostCreates ? host : first;
        var editor = hostCreates ? first : host;
        var mover = hostCreates ? host : second;
        var remover = hostCreates ? second : host;
        await WriteTextAsync(creator.Folder, original, "draft", OldUtc);
        before = await WaitForRoundAsync(nodes, before, (original, "draft"));

        // Real write burst. The final version must win, regardless of how the OS
        // coalesces events. Its mtime is newer than the explicitly dated draft.
        string local = Path.Combine(editor.Folder, original);
        await File.WriteAllTextAsync(local, "in progress");
        await File.WriteAllTextAsync(local, "final revision");
        before = await WaitForRoundAsync(nodes, before, (original, "final revision"));

        File.Move(Path.Combine(mover.Folder, original), Path.Combine(mover.Folder, renamed));
        before = await WaitForRoundAsync(nodes, before, (renamed, "final revision"));
        Assert.All(nodes, node => Assert.False(File.Exists(Path.Combine(node.Folder, original))));

        File.Delete(Path.Combine(remover.Folder, renamed));
        await WaitForRoundAsync(nodes, before);
        Assert.All(nodes, node => Assert.False(File.Exists(Path.Combine(node.Folder, renamed))));
        await WaitForQuietCheckpointAsync(nodes);
    }

    [Fact]
    public async Task EditMadeDuringCommitIsPickedUpByAnotherAutomaticRound()
    {
        using var temp = new TestDirectory();
        await using var host = new LoopbackNode(temp, "host");
        await using var peer = new LoopbackNode(temp, "peer");
        LoopbackNode[] nodes = [host, peer];
        const string note = "note.txt";
        foreach (var node in nodes) await WriteTextAsync(node.Folder, note, "before", OldUtc);
        string endpoint = await host.HostAsync();
        await peer.JoinAsync(endpoint);
        await host.WaitForPeersAsync(1);

        // The peer publishes its new checkpoint before acknowledging the host's
        // commit. Both inventories have been verified, but the coordinator is still
        // busy. This exercises an actual in-round write without racing a large copy.
        var edited = new TaskCompletionSource<DateTime>(TaskCreationOptions.RunContinuationsAsynchronously);
        int once = 0;
        void EditOnCommit()
        {
            if (peer.Manager.Active?.LastSyncTimeUtc is not DateTime committed || !host.Manager.IsBusy ||
                Interlocked.Exchange(ref once, 1) != 0) return;
            try
            {
                File.WriteAllText(Path.Combine(peer.Folder, note), "edited during commit");
                edited.SetResult(committed);
            }
            catch (Exception ex) { edited.SetException(ex); }
        }

        peer.Manager.Changed += EditOnCommit;
        try
        {
            await SetModeAsync(host, true, nodes);
            DateTime firstCommit = await edited.Task.WaitAsync(LoopbackNode.Timeout);
            await WaitForRoundAsync(nodes, firstCommit, (note, "edited during commit"));
        }
        finally { peer.Manager.Changed -= EditOnCommit; }
    }

    [Fact]
    public async Task ReopeningAPreviouslyEnabledMeshStartsOff()
    {
        using var temp = new TestDirectory();
        string endpoint;
        DateTime checkpoint;
        await using (var host = new LoopbackNode(temp, "host"))
        await using (var client = new LoopbackNode(temp, "client"))
        {
            endpoint = await host.HostAsync();
            await client.JoinAsync(endpoint);
            await host.WaitForPeersAsync(1);
            await SetModeAsync(client, true, [host, client]);
            await WaitForRoundAsync([host, client], null);
            checkpoint = await WaitForQuietCheckpointAsync([host, client]);
            // End the session while it is still enabled.
        }

        await using var reopened = new LoopbackNode(temp, "host");
        await using var rejoined = new LoopbackNode(temp, "client");
        await reopened.Manager.LoadAsync().WaitAsync(LoopbackNode.Timeout);
        await reopened.Manager.ReopenAsync(Assert.Single(reopened.Manager.Meshes)).WaitAsync(LoopbackNode.Timeout);
        Assert.False(reopened.Manager.AutoSyncEnabled);
        await WriteTextAsync(reopened.Folder, "pending.txt", "new session", OldUtc);
        await rejoined.JoinAsync(endpoint);
        await reopened.WaitForPeersAsync(1);
        await Task.Delay(QuietWindow);
        Assert.False(reopened.Manager.AutoSyncEnabled);
        Assert.False(rejoined.Manager.AutoSyncEnabled);
        Assert.Equal(checkpoint, reopened.Checkpoint());
        Assert.Equal(checkpoint, rejoined.Checkpoint());
        Assert.False(File.Exists(Path.Combine(rejoined.Folder, "pending.txt")));
    }

    private static async Task SetModeAsync(LoopbackNode source, bool enabled, LoopbackNode[] nodes)
    {
        await source.Manager.SetAutoSyncAsync(enabled).WaitAsync(LoopbackNode.Timeout);
        await WaitForModeAsync(enabled, nodes);
    }

    private static Task WaitForModeAsync(bool enabled, LoopbackNode[] nodes) =>
        UntilAsync(nodes, $"auto-sync = {enabled}", () => nodes.All(n => n.Manager.AutoSyncEnabled == enabled));

    private static async Task<DateTime> WaitForRoundAsync(LoopbackNode[] nodes, DateTime? after,
        params (string Path, string Text)[] expected)
    {
        // A visible file alone isn't completion: the next deletion/edit needs the new
        // baseline on every participant. Checking the manifest also excludes a stale
        // no-op round that happened to finish just after the caller's mutation.
        DateTime checkpoint = default;
        await UntilAsync(nodes, $"shared checkpoint for [{string.Join(", ", expected.Select(e => e.Path))}]", () =>
        {
            if (nodes[0].Manager.Active?.LastSyncTimeUtc is not DateTime current || current <= after) return false;
            checkpoint = current;
            return nodes.All(n => !n.Manager.IsBusy && n.Manager.Active is { BaselineFiles: { } files } mesh &&
                mesh.LastSyncTimeUtc == current && files.Length == expected.Length &&
                expected.All(e => files.Any(f => f.Path == e.Path && f.Size == Encoding.UTF8.GetByteCount(e.Text))));
        });
        foreach (var node in nodes)
            foreach (var entry in expected)
                Assert.Equal(entry.Text, await File.ReadAllTextAsync(Path.Combine(node.Folder, entry.Path)));
        return checkpoint;
    }

    private static async Task<DateTime> WaitForQuietCheckpointAsync(LoopbackNode[] nodes)
    {
        DateTime? observed = null;
        var quiet = Stopwatch.StartNew();
        await UntilAsync(nodes, "idle participants with an unchanged shared checkpoint", () =>
        {
            var current = nodes[0].Manager.Active?.LastSyncTimeUtc;
            if (!current.HasValue || nodes.Any(n => n.Manager.IsBusy || n.Manager.Active?.LastSyncTimeUtc != current))
                current = null;
            if (current != observed) { observed = current; quiet.Restart(); }
            return observed.HasValue && quiet.Elapsed >= QuietWindow;
        });
        return observed!.Value;
    }

    private static async Task UntilAsync(LoopbackNode[] nodes, string expectation, Func<bool> condition)
    {
        var timer = Stopwatch.StartNew();
        while (!condition())
        {
            if (timer.Elapsed >= LoopbackNode.Timeout)
            {
                string states = string.Join("; ", nodes.Select(n => $"{Path.GetFileName(n.Folder)}: " +
                    $"auto={n.Manager.AutoSyncEnabled}, checkpoint={n.Manager.Active?.LastSyncTimeUtc:O}, {n.Manager.Status}"));
                throw new XunitException($"Timed out waiting for {expectation}. {states}");
            }
            await Task.Delay(25);
        }
    }
}
