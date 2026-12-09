using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SimpleSync.Networking;

namespace SimpleSync.Core;

internal sealed partial class MeshSession
{
    private volatile MeshFilterSnapshot? _localFilter;
    private HashSet<string> _clientExcluded = new(StringComparer.Ordinal);

    private bool IgnoreNotification(string path, WatcherChangeTypes change)
    {
        path = path.TrimEnd('/');
        if (path.Length == 0) return false;
        var options = Settings.Filters;
        if (!options.Enabled) return false;
        var filter = _localFilter;
        int slash = path.LastIndexOf('/');
        if (options.UseGitIgnore && path[(slash + 1)..] == ".gitignore")
        {
            // A hidden rules file still controls its visible siblings.
            return filter?.ReadsIgnoreFile(path) == false;
        }
        try
        {
            if (slash >= 0 && filter?.Excludes(path[..slash], isDirectory: true) == true) return true;
            // Watcher events don't carry the entry type. For example, "*" then
            // "!docs/" excludes a file named docs but includes a directory named docs.
            bool excludesFile = filter?.ExcludesByName(path) == true;
            bool excludesDirectory = filter?.ExcludesByName(path, isDirectory: true) == true;
            if (excludesFile && excludesDirectory) return true;
            bool gitMetadataChange = change == WatcherChangeTypes.Changed && filter?.InsideGitDirectory(path) == true;
            if (excludesFile != excludesDirectory || gitMetadataChange ||
                (options.IgnoreHidden && (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())))
            {
                var attributes = File.GetAttributes(Path.Combine(Settings.Folder, path));
                bool directory = attributes.HasFlag(FileAttributes.Directory);
                // Creating/removing a ref lock can also change its parent directory's
                // timestamp. Directory metadata is not replicated by the Git policy.
                if (gitMetadataChange && directory) return true;
                if (directory ? excludesDirectory : excludesFile) return true;
                // A newly hidden entry changes the mesh-wide scope; let its first
                // notification through, but not every later write to a hidden file.
                return options.IgnoreHidden && attributes.HasFlag(FileAttributes.Hidden) && filter?.Excludes(path, directory) == true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Rename, delete, or a temporarily locked file: reconcile if uncertain.
        }
        return false;
    }

    public bool CanSetFilters => !_stop.IsCancellationRequested && (_host == null
        ? _connections.Peers.All(p => p.SupportsFilters)
        : _host.SupportsFilters && !_host.Link.Closed.IsCancellationRequested);

    public bool CanSetGitDirectory => CanSetFilters && (_host == null
        ? _connections.Peers.All(p => p.SupportsGitDirectory)
        : _host.SupportsGitDirectory);

    public Task SetFiltersAsync(bool? useGitIgnore, bool? ignoreHidden, bool? includeGitDirectory = null)
    {
        if (includeGitDirectory.HasValue && !CanSetGitDirectory)
            throw new InvalidOperationException(Packet.GitDirectoryVersionError);
        if (!CanSetFilters) throw new InvalidOperationException("Update all connected devices to change mesh filters.");
        return _host == null ? SetHostFiltersAsync(useGitIgnore, ignoreHidden, includeGitDirectory, _stop.Token)
            : ClientCommandAsync(new Packet("filters-set")
                { UseGitIgnore = useGitIgnore, IgnoreHidden = ignoreHidden, IncludeGitDirectory = includeGitDirectory });
    }

    private async Task SetHostFiltersAsync(bool? git, bool? hidden, bool? gitDirectory, CancellationToken ct)
    {
        await _round.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var old = Settings.Filters;
            var next = old with
            {
                UseGitIgnore = git ?? old.UseGitIgnore, IgnoreHidden = hidden ?? old.IgnoreHidden,
                IncludeGitDirectory = gitDirectory ?? old.IncludeGitDirectory
            };
            if (next != old)
                await PublishFiltersAsync(next with { Revision = checked(old.Revision + 1), Writer = Settings.ReplicaId })
                    .ConfigureAwait(false);
        }
        finally { _round.Release(); }
    }

    private const string LegacyFilterError = "Update the older SimpleSync device: it cannot enforce this mesh’s ignore settings.";
    private readonly SemaphoreSlim _filterPublication = new(1, 1);

    private static void RequireFilterSupport(MeshFilters value, bool filters, bool gitDirectory)
    {
        if (value.IncludeGitDirectory && !gitDirectory) throw new InvalidOperationException(Packet.GitDirectoryVersionError);
        if (value.Enabled && !filters) throw new InvalidOperationException(LegacyFilterError);
    }

    private async Task<MeshFilters> NegotiateFiltersAsync(Packet hello, CancellationToken ct)
    {
        // Only a supported peer can change a Git-enabled mesh. In particular a
        // newer revision from an older client has no opinion on .git, not "off".
        // Ordinary joins must not wait behind a long file transfer. Synchronize
        // them with settings publication only; a handoff that *changes* policy
        // also waits for the current round.
        if (hello.MeshId == Settings.MeshId && hello.Filters is { } offered && offered.IsNewerThan(Settings.Filters))
        {
            await _round.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                RequireFilterSupport(Settings.Filters, hello.Filters != null, hello.SupportsGitDirectory);
                if (offered.IsNewerThan(Settings.Filters)) await PublishFiltersAsync(offered).ConfigureAwait(false);
            }
            finally { _round.Release(); }
        }
        await _filterPublication.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            RequireFilterSupport(Settings.Filters, hello.Filters != null, hello.SupportsGitDirectory);
            return Settings.Filters;
        }
        finally { _filterPublication.Release(); }
    }

    // Called with the same gate as file rounds: an entire round uses one policy,
    // and a settings save can never overwrite a file checkpoint or vice versa.
    private async Task PublishFiltersAsync(MeshFilters value)
    {
        // After acceptance, delivery belongs to the session, not the requesting
        // socket (which can disconnect without invalidating the other peers).
        CancellationToken ct = _stop.Token;
        await _filterPublication.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            foreach (var p in _connections.FilterParticipants)
                RequireFilterSupport(value, p.SupportsFilters, p.SupportsGitDirectory);
            await AdoptFiltersAsync(value, ct).ConfigureAwait(false);
        }
        finally { _filterPublication.Release(); }
        try
        {
            // Snapshot after saving: anyone arriving later gets this revision
            // through filters-initial, including a peer already sent its welcome.
            await Task.WhenAll(_connections.Peers.Where(p => p.SupportsFilters).Select(async p =>
            {
                try { await p.Link.CallAsync(new Packet("filters-save") { Filters = value }, ct).ConfigureAwait(false); }
                catch { p.Link.Close(); throw; }
            })).ConfigureAwait(false);
        }
        finally { _watch.Signal(); }
    }

    private async Task AdoptFiltersAsync(MeshFilters value, CancellationToken ct)
    {
        if (value.IsNewerThan(Settings.Filters))
        {
            await SaveAsync(Settings with { Filters = value }, ct).ConfigureAwait(false);
            _localFilter = null;
        }
    }

    // Keep the socket reader free: updating settings needs replies from every
    // client, including the one that requested the change.
    private async Task RequestedFiltersAsync(Peer peer, Packet msg, CancellationToken ct)
    {
        try
        {
            Packet result;
            try
            {
                if (msg.IncludeGitDirectory.HasValue && !peer.SupportsGitDirectory)
                    throw new InvalidOperationException(Packet.GitDirectoryVersionError);
                await SetHostFiltersAsync(msg.UseGitIgnore, msg.IgnoreHidden, msg.IncludeGitDirectory, ct).ConfigureAwait(false);
                result = new Packet("reply");
            }
            catch (Exception ex) { result = new Packet("error") { Message = ex.Message }; }
            await peer.Link.SendAsync(result, ct).ConfigureAwait(false);
        }
        catch (Exception ex) { Trace.TraceInformation("mesh.filters.reply_failed reason={0}", ex.Message); }
    }

    private static HashSet<string> ExcludedPaths(MeshFilterSnapshot filter, string[] paths)
    {
        var excluded = new HashSet<string>(StringComparer.Ordinal);
        foreach (string path in paths)
        {
            MeshPaths.Validate(path);
            if (filter.Excludes(path)) excluded.Add(path);
        }
        return excluded;
    }

    private async Task<HashSet<string>> ExclusionsAsync(Inventory[] inventories, Peer[] clients, CancellationToken ct)
    {
        var excluded = new HashSet<string>(StringComparer.Ordinal);
        if (!Settings.Filters.Enabled) return excluded;
        // A local scan alone can't tell whether a file present only on a different
        // device would be ignored here. Ask each participant about candidate names
        // (including history) before deciding that any absence means deletion.
        string[] candidates = inventories.SelectMany(i => i.Files.Select(f => f.Path).Concat(i.KnownPaths))
            .Distinct(StringComparer.Ordinal).ToArray();
        excluded = ExcludedPaths(_localFilter!, candidates);
        foreach (Peer peer in clients)
        {
            var answer = await peer.Link.CallAsync(new Packet("filter-paths") { Paths = candidates }, ct).ConfigureAwait(false);
            if (answer.Paths == null) throw new InvalidDataException("Missing filter response.");
            foreach (string path in answer.Paths) { MeshPaths.Validate(path); excluded.Add(path); }
        }
        return excluded;
    }

    private static Dictionary<string, DateTime> ApplyScope(Inventory[] inventories, HashSet<string> excluded,
        out HashSet<string> newlyUntracked)
    {
        var untracked = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        foreach (Inventory inv in inventories)
        {
            if (inv.UntrackedAt == null) continue;
            inv.ValidateUntrackedHistory();
            foreach (var (path, stamp) in inv.UntrackedAt)
            {
                if (!untracked.TryGetValue(path, out DateTime existing) || stamp > existing) untracked[path] = stamp;
            }
        }
        newlyUntracked = new(StringComparer.Ordinal);
        if (excluded.Count == 0 && untracked.Count == 0) return untracked;
        for (int i = 0; i < inventories.Length; i++)
        {
            var inv = inventories[i];
            bool CurrentHistory(string path) => !untracked.TryGetValue(path, out DateTime stamp) || inv.LastSyncTimeUtc > stamp;
            foreach (string path in inv.KnownPaths)
                if (excluded.Contains(path) && CurrentHistory(path)) newlyUntracked.Add(path);
            inventories[i] = inv with
            {
                Files = inv.Files.Where(f => !excluded.Contains(f.Path)).ToArray(),
                KnownPaths = inv.KnownPaths.Where(p => !excluded.Contains(p) && CurrentHistory(p)).ToArray(),
                BaselineFiles = inv.BaselineFiles?.Where(f => !excluded.Contains(f.Path) && CurrentHistory(f.Path)).ToArray()
            };
        }
        return untracked;
    }
}
