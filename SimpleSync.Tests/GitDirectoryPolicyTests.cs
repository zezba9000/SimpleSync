using SimpleSync.Core;
using Xunit;
using static SimpleSync.Tests.TestDirectory;

namespace SimpleSync.Tests;

public sealed class GitDirectoryPolicyTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task ScanAndAbsentPathVotesAgreeOnPortableGitData(bool ignoreRules, bool ignoreHidden)
    {
        using var temp = new TestDirectory();
        string root = temp.Folder("root");
        const string repo = "project/.git/";
        string sha1 = new('a', 40), sha256 = new('b', 64);
        string[] shared = ["HEAD", "packed-refs", "shallow", "refs/heads/topic/release.tmp", "refs/tags/v1",
            "refs/notes/commits", $"objects/aa/{sha1[2..]}", $"objects/bb/{sha256[2..]}",
            $"objects/pack/pack-{sha1}.pack", $"objects/pack/pack-{sha1}.idx", $"objects/pack/pack-{sha1}.mtimes",
            "reftable/tables.list", "reftable/00000001-00000001-ab12.ref", "reftable/00000002-00000002-cd34.log"];
        string[] local = ["index", "config", "config.worktree", "HEAD.lock", "FETCH_HEAD", "COMMIT_EDITMSG",
            "MERGE_HEAD", "gc.pid", "shallow.lock", "sharedindex." + sha1, "hooks/post-merge", "logs/HEAD",
            "refs/heads/main.lock", "refs/bisect/good", "refs/worktree/local", "refs/rewritten/topic",
            "refs/heads/.temp", "rebase-merge/head-name", "sequencer/todo", "worktrees/other/gitdir",
            "modules/sub/config", "info/exclude", "info/sparse-checkout", "objects/info/alternates",
            "objects/info/commit-graph", "objects/incoming-123/pack/a", "objects/aa/tmp_obj_123",
            "objects/pack/tmp_pack_123", $"objects/pack/pack-{sha1}.keep", "reftable/tables.list.lock",
            "reftable/tmp_123", "lfs/tmp/upload", "unexpected-tool/state"];
        await WriteTextAsync(root, ".gitignore", ".git/\n*.pack\nrefs/\n", OldUtc);
        await WriteTextAsync(root, repo + ".gitignore", "*\n", OldUtc);
        foreach (string name in shared.Concat(local)) await WriteTextAsync(root, repo + name, name, OldUtc);
        var (files, snapshot) = await new MeshFiles(root).ScanAsync(
            new MeshFilters(ignoreRules, ignoreHidden) { IncludeGitDirectory = true }, default);
        Assert.Equal(shared.Select(p => repo + p).Order(), files.Select(f => f.Path).Where(p => p.StartsWith(repo)).Order());
        foreach (string name in shared.Concat(local))
        {
            bool excluded = local.Contains(name);
            Assert.Equal(excluded, snapshot.Excludes(repo + name));
            Assert.Equal(excluded, snapshot.Excludes("absent/.git/" + name));
        }
        Assert.False(snapshot.ReadsIgnoreFile(repo + ".gitignore"));
    }

    [Fact]
    public async Task GitfilesVetoRemoteMetadataAndExcludedParentsAreNotTraversed()
    {
        using var temp = new TestDirectory();
        string root = temp.Folder("root"), other = temp.Folder("external");
        await WriteTextAsync(root, "linked/.git", $"gitdir: {other}\n", OldUtc);
        await WriteTextAsync(other, "HEAD", "external", OldUtc);
        await WriteTextAsync(root, ".gitignore", "vendor/\n", OldUtc);
        await WriteTextAsync(root, "vendor/sub/.git/HEAD", "ignored project", OldUtc);
        await WriteTextAsync(root, ".private/.git/HEAD", "hidden project", OldUtc);
        var scanner = new MeshFiles(root);
        var (files, snapshot) = await scanner.ScanAsync(new() { IncludeGitDirectory = true }, default);
        Assert.Equal(".gitignore", Assert.Single(files).Path);
        Assert.True(snapshot.Excludes("linked/.git/objects/pack/data"));
        Assert.True(snapshot.Excludes("linked/.git/refs/heads/missing"));
        Assert.True(snapshot.Excludes("vendor/sub/.git/HEAD"));
        Assert.True(snapshot.Excludes(".private/.git/HEAD"));
        Assert.False(snapshot.Excludes("absent/.git/HEAD"));
        var raw = await scanner.ScanAsync(new(false, false), default);
        Assert.Contains(raw.Files, f => f.Path == "linked/.git"); // Old unfiltered behavior when opt-in is off.
        Assert.Equal("external", await File.ReadAllTextAsync(Path.Combine(other, "HEAD")));
    }

    [Fact]
    public async Task SelectingTheGitDirectoryItselfStillProtectsItsLocalFiles()
    {
        using var temp = new TestDirectory();
        string root = temp.Folder(".git");
        await WriteTextAsync(root, "HEAD", "ref: refs/heads/main\n", OldUtc);
        await WriteTextAsync(root, ".gitignore", "HEAD\n", OldUtc);
        await WriteTextAsync(root, "config", "local", OldUtc);
        var (files, snapshot) = await new MeshFiles(root).ScanAsync(new() { IncludeGitDirectory = true }, default);
        Assert.Equal("HEAD", Assert.Single(files).Path);
        Assert.True(snapshot.Excludes("objects/info/alternates"));
        Assert.False(snapshot.Excludes("packed-refs"));
        Assert.False(snapshot.ReadsIgnoreFile(".gitignore"));
    }
}
