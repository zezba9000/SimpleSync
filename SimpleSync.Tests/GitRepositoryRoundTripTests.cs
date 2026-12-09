using System.Diagnostics;
using Xunit;

namespace SimpleSync.Tests;

public sealed class GitRepositoryRoundTripTests
{
    [GitInstalledFact]
    public async Task GitCanReadAndRepackHistoryOnAnotherReplicaWithoutCopyingLocalConfigOrIndex()
    {
        using var temp = new TestDirectory();
        await using var host = new LoopbackNode(temp, "host");
        await using var peer = new LoopbackNode(temp, "peer");
        string emptyConfig = Path.Combine(temp.Folder("git-env"), "no-global-config");
        async Task<string> Git(LoopbackNode node, params string[] args)
        {
            var start = new ProcessStartInfo("git")
            {
                WorkingDirectory = node.Folder, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
                start.Environment.Remove(key);
            start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
            start.Environment["GIT_CONFIG_GLOBAL"] = emptyConfig;
            foreach (var arg in new[] { "-c", "user.name=Mesh Test", "-c", "user.email=mesh@example.invalid" }.Concat(args))
                start.ArgumentList.Add(arg);
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(LoopbackNode.Timeout);
            Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)}: {await stderr}");
            return (await stdout).Trim();
        }

        try
        {
            await Git(host, "init", "--template=");
            await Git(host, "symbolic-ref", "HEAD", "refs/heads/main");
            await TestDirectory.WriteTextAsync(host.Folder, "payload.txt", "payload\n", TestDirectory.OldUtc);
            await Git(host, "add", "payload.txt");
            await Git(host, "commit", "-m", "Shared commit");
            string commit = await Git(host, "rev-parse", "HEAD");
            // A packed-only repository has no loose heads from which SimpleSync
            // would ordinarily create the required empty refs directory.
            await Git(host, "pack-refs", "--all", "--prune");
            await peer.JoinAsync(await host.HostAsync());
            await host.WaitForPeersAsync(1);
            await host.Manager.SetFiltersAsync(includeGitDirectory: true);
            await host.SyncAsync();
            Assert.Equal(commit, await Git(peer, "rev-parse", "HEAD"));
            Assert.Equal("payload", await Git(peer, "show", "HEAD:payload.txt"));
            Assert.False(File.Exists(Path.Combine(peer.Folder, ".git", "config")));
            Assert.False(File.Exists(Path.Combine(peer.Folder, ".git", "index")));

            await Git(peer, "repack", "-ad");
            await Git(peer, "prune-packed");
            await peer.SyncAsync();
            Assert.NotEmpty(Directory.GetFiles(Path.Combine(host.Folder, ".git/objects/pack"), "*.pack"));
            await Git(host, "fsck", "--full");
            Assert.Equal("payload", await Git(host, "show", "HEAD:payload.txt"));
        }
        finally
        {
            // Git can mark its own objects read-only on Windows, even in a disposable repo.
            if (OperatingSystem.IsWindows())
                foreach (var folder in new[] { host.Folder, peer.Folder })
                    foreach (string file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
                        if (File.GetAttributes(file).HasFlag(FileAttributes.ReadOnly))
                            File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
        }
    }

    private sealed class GitInstalledFactAttribute : FactAttribute
    {
        public GitInstalledFactAttribute()
        {
            string exe = OperatingSystem.IsWindows() ? "git.exe" : "git";
            if (!(Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
                .Any(dir => File.Exists(Path.Combine(dir.Trim('"'), exe))))
                Skip = "The real repository round-trip test needs Git on PATH.";
        }
    }
}
