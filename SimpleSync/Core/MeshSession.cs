using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using SimpleSync.Networking;

namespace SimpleSync.Core;

internal sealed partial class MeshSession(MeshSettings settings, MeshStore store, FileStream folderLock, Action<MeshSettings> saved,
    Action changed, int httpPort)
    : IAsyncDisposable
{
    private readonly ConnectionManager _connections = new();
    private LocalSyncServer? _http;
    private readonly MeshFiles _files = new(settings.Folder);
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _round = new(1, 1);
    private volatile MeshSettings _settings = settings;
    private volatile string _status = "Starting mesh…";
    private volatile bool _busy;
    private Task? _announcements;
    private PortMapping? _mapping;
    private Peer? _host;
    private Dictionary<string, FileEntry>? _clientInventory;
    private Inventory? _prepared;

    public MeshSettings Settings => _settings;
    public string? Endpoint { get; private set; }
    internal string? LocalHttpEndpoint => _http?.Endpoint;
    public IReadOnlyList<string> Peers => _connections.Peers.Select(p => p.Label).ToArray();
    public bool IsBusy => _busy;
    public string Status => _status;

    private void Report(string message)
    {
        _status = message;
        changed();
    }

    private async Task SaveAsync(MeshSettings value, CancellationToken ct)
    {
        await store.SaveAsync(value, ct).ConfigureAwait(false);
        _settings = value;
        saved(value);
    }

    private Packet Hello(string name) => new(Packet.Hello)
    {
        AppVersion = AppVersion.Current, MeshId = Settings.MeshId, ReplicaId = Settings.ReplicaId, Name = name, SupportsAutoSync = true,
        SupportsGitDirectory = true, Filters = Settings.Filters
    };

    public async Task StartAsync(IPEndPoint? remote)
    {
        _watch = new AutoSyncWatcher(Settings.Folder, AutoReconcileAsync, WatchFailedAsync, Report, IgnoreNotification);
        _connections.Changed += changed;
        _connections.Failed += message =>
        {
            if (remote != null) { _busy = false; _watch.Set(false, _revision); }
            Report(message);
        };
        if (remote != null)
        {
            (Packet welcome, Peer host) = await _connections.DialAsync(remote, Hello(Environment.MachineName)).ConfigureAwait(false);
            _host = host;
            Endpoint = remote.ToString();
            await SaveAsync(Settings with
            {
                MeshId = welcome.MeshId, Name = welcome.Name!, Filters = welcome.Filters ?? Settings.Filters
            }, _stop.Token).ConfigureAwait(false);
            _connections.StartClient(host, HandleHostAsync);
            await host.Link.SendAsync(new Packet("ready"), _stop.Token).ConfigureAwait(false);
            Report($"Connected to {welcome.Name}.");
            await EnableLocalCommandsAsync().ConfigureAwait(false);
            return;
        }

        _connections.Bind(Settings.Port);
        int port = _connections.Port;
        Endpoint = HostAddress.GetLocalEndpoint(port);
        string status = "Hosting. Waiting for a peer.";
        if (Settings.EnableNat)
        {
            try
            {
                _mapping = await PortMapping.OpenAsync(port, _stop.Token).ConfigureAwait(false);
                Endpoint = _mapping.Endpoint;
            }
            catch (Exception ex) when (!_stop.IsCancellationRequested)
            {
                status = $"Hosting on the LAN. Router mapping unavailable: {ex.Message}";
            }
        }
        await SaveAsync(Settings with { Port = port }, _stop.Token).ConfigureAwait(false);
        Report(status);
        _connections.ClientJoinedAsync = ClientJoinedAsync;
        _connections.NegotiateFiltersAsync = NegotiateFiltersAsync;
        await EnableLocalCommandsAsync().ConfigureAwait(false);
        _connections.StartAccepting(Hello(Settings.Name), HandleClientAsync);
        if (Settings.Discovery) _announcements = AnnounceAsync(port);
    }

    private Task EnableLocalCommandsAsync()
    {
        _http = new LocalSyncServer(httpPort, () => !_stop.IsCancellationRequested && _connections.Peers.Length != 0,
            () => IsBusy, SyncAsync, Report);
        _connections.Changed += () => { _ = _http.RefreshAsync(); };
        return _http.RefreshAsync();
    }

    private async Task AnnounceAsync(int port)
    {
        try { await new DiscoveryService().AnnounceAsync(Settings.Name, port, _stop.Token).ConfigureAwait(false); }
        catch (Exception ex) when (!_stop.IsCancellationRequested) { Report($"Hosting without LAN announcements: {ex.Message}"); }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    private long _scanSequence;
    private async Task<Inventory> ScanAsync(CancellationToken ct)
    {
        _scanSequence = _watch.LocalSequence;
        var (files, filter) = await _files.ScanAsync(Settings.Filters, ct).ConfigureAwait(false);
        _localFilter = filter;
        return new(files, Settings.LastSyncTimeUtc, Settings.KnownPaths, Settings.BaselineFiles) { UntrackedAt = Settings.UntrackedAt };
    }

    public async Task SyncAsync()
    {
        if (_host == null) { await RunRoundAsync().ConfigureAwait(false); return; }
        await ClientCommandAsync(new Packet("sync")).ConfigureAwait(false);
    }

    private Task HandleClientAsync(Peer peer, Packet msg, Stream stream, CancellationToken ct)
    {
        if (msg.Type == "filters-set" && peer.SupportsFilters)
        {
            _ = RequestedFiltersAsync(peer, msg, ct);
            return Task.CompletedTask;
        }
        if (msg.Type != "sync") return HandleAutoRequestAsync(peer, msg, ct);
        // The socket reader must remain available for replies to our own requests.
        // Take the gate synchronously so repeated requests don't queue more rounds.
        if (!_round.Wait(0)) return peer.Link.SendAsync(new Packet("error") { Message = "A sync is already running." }, ct);
        _ = RequestedRoundAsync(peer, ct);
        return Task.CompletedTask;
    }

    private async Task RequestedRoundAsync(Peer peer, CancellationToken ct)
    {
        try
        {
            Packet result;
            try { await ExecuteRoundAsync().ConfigureAwait(false); result = new Packet("reply"); }
            catch (Exception ex) { result = new Packet("error") { Message = ex.Message }; }
            await peer.Link.SendAsync(result, ct).ConfigureAwait(false);
        }
        catch (Exception ex) { Trace.TraceInformation("mesh.sync.reply_failed reason={0}", ex.Message); }
        finally { _round.Release(); }
    }

    private async Task RunRoundAsync()
    {
        if (!_round.Wait(0)) throw new InvalidOperationException("A sync is already running.");
        try { await ExecuteRoundAsync().ConfigureAwait(false); }
        finally { _round.Release(); }
    }

    private async Task ExecuteRoundAsync()
    {
        CancellationToken ct = _stop.Token;
        Peer[] clients = _connections.Peers;
        if (clients.Length == 0) throw new InvalidOperationException("Connect a peer before syncing.");
        _busy = true;
        bool committed = false;
        _watch.BeginRound();
        try
        {
            Report("Collecting file inventories…");
            foreach (Peer peer in clients)
                RequireFilterSupport(Settings.Filters, peer.SupportsFilters, peer.SupportsGitDirectory);
            Trace.TraceInformation("mesh.sync.begin mesh={0} clients={1}", Settings.MeshId, clients.Length);
            Inventory[] all = new Inventory[clients.Length + 1];
            all[0] = await ScanAsync(ct).ConfigureAwait(false);
            for (int i = 0; i < clients.Length; ++i)
                all[i + 1] = (await clients[i].Link.CallAsync(new Packet("scan") { Filters = Settings.Filters }, ct).ConfigureAwait(false)).Inventory
                    ?? throw new InvalidDataException("Missing peer inventory.");

            HashSet<string> excluded = await ExclusionsAsync(all, clients, ct).ConfigureAwait(false);
            var untracked = ApplyScope(all, excluded, out var newlyUntracked);
            var plan = SyncEngine.Plan(all);
            var entries = all.Select(inv => inv.Files.ToDictionary(f => f.Path, StringComparer.Ordinal)).ToArray();
            var manifest = new Dictionary<string, FileEntry>(entries[0], StringComparer.Ordinal);
            int done = 0;
            foreach (SyncChange change in plan)
            {
                ct.ThrowIfCancellationRequested();
                Report($"Syncing {++done}/{plan.Count}: {change.Path}");
                entries[0].TryGetValue(change.Path, out FileEntry? local);
                if (change.Source < 0)
                {
                    foreach (int target in change.Targets)
                    {
                        if (target == 0) await _files.DeleteAsync(local!, ct, Settings.Filters.IncludeGitDirectory).ConfigureAwait(false);
                        else await clients[target - 1].Link.CallAsync(new Packet("delete") { File = entries[target][change.Path] }, ct).ConfigureAwait(false);
                    }
                    manifest.Remove(change.Path);
                    continue;
                }
                FileEntry winner = entries[change.Source][change.Path];
                manifest[change.Path] = winner;
                // Materialize the winner on the host once, then stream it to all losing clients.
                if (change.Source != 0 && change.Targets.Contains(0))
                {
                    await clients[change.Source - 1].Link.CallAsync(new Packet("get") { File = winner }, ct,
                        download: (reply, stream, token) => reply.File == winner
                            ? _files.ReceiveAsync(winner, local, stream, token, Settings.Filters.IncludeGitDirectory)
                            : throw new InvalidDataException("Peer sent a different file than requested.")).ConfigureAwait(false);
                }
                foreach (int target in change.Targets.Where(t => t != 0))
                    await clients[target - 1].Link.CallAsync(new Packet("put") { File = winner }, ct,
                        upload: (stream, token) => _files.SendAsync(winner, stream, token)).ConfigureAwait(false);
            }

            // Recheck the resulting tree everywhere before advancing anyone's history.
            // This catches local edits made during the round, including to untouched files.
            await VerifyFilesAsync(manifest, excluded, ct).ConfigureAwait(false);
            string[] known = all.SelectMany(inv => inv.KnownPaths.Concat(inv.Files.Select(f => f.Path)))
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            DateTime stamp = SyncEngine.NextCheckpoint(all);
            foreach (string path in newlyUntracked) untracked[path] = stamp;
            Inventory checkpoint = new([.. manifest.Values.OrderBy(f => f.Path, StringComparer.Ordinal)], stamp, known)
                { UntrackedAt = untracked.Count == 0 ? null : untracked };
            var finish = new Packet("finish") { Inventory = checkpoint, Paths = excluded.Count == 0 ? null : [.. excluded] };
            foreach (Peer peer in clients) await peer.Link.CallAsync(finish, ct).ConfigureAwait(false);
            var commit = new Packet("commit");
            foreach (Peer peer in clients) await peer.Link.CallAsync(commit, ct).ConfigureAwait(false);
            await SaveCheckpointAsync(checkpoint, ct).ConfigureAwait(false);
            committed = true;
            Report($"Synced {clients.Length + 1} folders. {plan.Count} changed path(s).");
            Trace.TraceInformation("mesh.sync.complete mesh={0} changed={1}", Settings.MeshId, plan.Count);
        }
        catch (Exception ex)
        {
            Report($"Sync incomplete: {ex.Message}");
            Trace.TraceWarning("mesh.sync.failed mesh={0} reason={1}", Settings.MeshId, ex.Message);
            foreach (Peer peer in clients.Where(p => !p.Link.Closed.IsCancellationRequested))
            {
                try { await peer.Link.SendAsync(new Packet("abort") { Message = "Sync incomplete. Retry when all peers are ready." }, ct).ConfigureAwait(false); }
                catch (Exception) when (ct.IsCancellationRequested || peer.Link.Closed.IsCancellationRequested) { }
            }
            throw;
        }
        finally { _watch.EndRound(committed); _busy = false; changed(); }
    }

    private async Task HandleHostAsync(Peer host, Packet request, Stream stream, CancellationToken ct)
    {
        try { await ServeHostAsync(host, request, stream, ct).ConfigureAwait(false); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Return the local failure before dropping a possibly incomplete stream.
            await host.Link.SendAsync(new Packet("error") { Message = $"{Environment.MachineName}: {ex.Message}" }, ct).ConfigureAwait(false);
            // These requests have no raw body. A writer may still have the file
            // open or change it mid-round; keep the link usable for the retry.
            if ((request.Type is "scan" or "finish" or "delete") && ex is (IOException or UnauthorizedAccessException)) return;
            throw;
        }
    }

    // The host can operate on files only inside this replica. Deletes and replacements
    // are conditional on what this client itself inventoried, not on peer-supplied state.
    private async Task ServeHostAsync(Peer host, Packet request, Stream stream, CancellationToken ct)
    {
        PeerLink link = host.Link;
        if ((request.Type is "filters-save" or "filters-initial") && request.Filters is { } filters && host.SupportsFilters)
        {
            RequireFilterSupport(filters, host.SupportsFilters, host.SupportsGitDirectory);
            await AdoptFiltersAsync(filters, ct).ConfigureAwait(false);
            if (request.Type == "filters-save") await link.SendAsync(new Packet("reply"), ct).ConfigureAwait(false);
            return;
        }
        if (request.Type == "auto-state")
        {
            await ApplyHostStateAsync(host, request, ct).ConfigureAwait(false);
            return;
        }
        if (request.Type == "abort")
        {
            _clientInventory = null;
            _prepared = null;
            _busy = false;
            _watch.EndRound(committed: false);
            Report("Sync incomplete. Ready to retry.");
            return;
        }
        if (request.Type == "scan")
        {
            if (request.Filters is { } roundFilters)
            {
                RequireFilterSupport(roundFilters, host.SupportsFilters, host.SupportsGitDirectory);
                await AdoptFiltersAsync(roundFilters, ct).ConfigureAwait(false);
                if (roundFilters != Settings.Filters) throw new InvalidDataException("Mesh filter revisions disagree.");
            }
            else if (Settings.Filters.Enabled)
                throw new InvalidDataException("The host did not supply the mesh filters for this round.");
            _clientExcluded.Clear();
            _busy = true;
            _watch.BeginRound();
            _prepared = null;
            Report("Collecting inventory for the host…");
            Inventory inventory = await ScanAsync(ct).ConfigureAwait(false);
            _clientInventory = inventory.Files.ToDictionary(f => f.Path, StringComparer.Ordinal);
            await link.SendAsync(new Packet("reply") { Inventory = inventory }, ct).ConfigureAwait(false);
            return;
        }
        if (_clientInventory == null) throw new InvalidDataException("No sync is active.");
        if (request.Type == "filter-paths" && request.Paths != null)
        {
            _clientExcluded = ExcludedPaths(_localFilter!, request.Paths);
            await link.SendAsync(new Packet("reply") { Paths = [.. _clientExcluded] }, ct).ConfigureAwait(false);
            return;
        }
        if (request.Type is "get" or "put" or "delete")
        {
            FileEntry file = request.File ?? throw new InvalidDataException("No file specified.");
            MeshPaths.Validate(file);
            if (_localFilter!.Excludes(file.Path)) throw new InvalidDataException("Requested file is ignored by this replica.");
            _clientInventory.TryGetValue(file.Path, out FileEntry? expected);
            Report($"Syncing: {file.Path}");
            switch (request.Type)
            {
                case "get" when file == expected:
                    await link.SendAsync(new Packet("data") { File = file }, ct,
                        (output, token) => _files.SendAsync(file, output, token)).ConfigureAwait(false);
                    return;
                case "put": await _files.ReceiveAsync(file, expected, stream, ct, Settings.Filters.IncludeGitDirectory).ConfigureAwait(false); break;
                case "delete" when file == expected: await _files.DeleteAsync(file, ct, Settings.Filters.IncludeGitDirectory).ConfigureAwait(false); break;
                default: throw new InvalidDataException("Requested file differs from the inventory.");
            }
        }
        else if (request.Type == "finish" && request.Inventory is { LastSyncTimeUtc.Kind: DateTimeKind.Utc } next)
        {
            if (next.LastSyncTimeUtc <= Settings.LastSyncTimeUtc) throw new InvalidDataException("Stale checkpoint.");
            // Validate paths and the history/live-manifest relationship before persisting.
            next.ValidateUntrackedHistory();
            SyncEngine.Plan([next with { BaselineFiles = next.Files }]);
            if (request.Paths != null) _clientExcluded.UnionWith(request.Paths);
            if (next.KnownPaths.Any(path => _clientExcluded.Contains(path) || _localFilter!.Excludes(path)))
                throw new InvalidDataException("Checkpoint contains an ignored path.");
            await VerifyFilesAsync(next.Files.ToDictionary(f => f.Path, StringComparer.Ordinal), _clientExcluded, ct).ConfigureAwait(false);
            _prepared = next;
        }
        else if (request.Type == "commit" && _prepared != null)
        {
            await SaveCheckpointAsync(_prepared, ct).ConfigureAwait(false);
            _clientInventory = null;
            _prepared = null;
            _busy = false;
            _watch.EndRound(committed: true);
            Report("Sync complete.");
        }
        else throw new InvalidDataException("Unknown sync command.");
        await link.SendAsync(new Packet("reply"), ct).ConfigureAwait(false);
    }

    private async Task VerifyFilesAsync(Dictionary<string, FileEntry> expected, HashSet<string> excluded, CancellationToken ct)
    {
        // A changed ignore file or hidden attribute can expose a path on a different
        // device. Only the original discovery pass verified the distributed scope.
        long sequence = Settings.Filters.Enabled ? _scanSequence : _watch.LocalSequence;
        var (files, _) = await _files.ScanAsync(Settings.Filters, ct).ConfigureAwait(false);
        var actual = files.Where(f => !excluded.Contains(f.Path) && !_localFilter!.Excludes(f.Path)).ToArray();
        if (actual.Length != expected.Count || actual.Any(f => expected.GetValueOrDefault(f.Path) != f))
            throw new IOException("Folder changed during sync; retry with a fresh inventory.");
        if (Settings.Filters.IncludeGitDirectory) _files.EnsureGitLayout(actual, ct);
        _watch.VerifiedThrough(sequence);
    }

    private Task SaveCheckpointAsync(Inventory checkpoint, CancellationToken ct) => SaveAsync(Settings with
    {
        LastSyncTimeUtc = checkpoint.LastSyncTimeUtc,
        KnownPaths = checkpoint.KnownPaths,
        BaselineFiles = checkpoint.Files,
        UntrackedAt = checkpoint.UntrackedAt
    }, ct);

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _host?.Link.Close();
        if (_http != null) await _http.RefreshAsync().ConfigureAwait(false);
        try
        {
            try { await _connections.DisposeAsync().ConfigureAwait(false); }
            finally
            {
                await _watch.DisposeAsync().ConfigureAwait(false);
                await _round.WaitAsync().ConfigureAwait(false);
            }
            if (_announcements != null) await _announcements.ConfigureAwait(false);
        }
        finally
        {
            try { if (_mapping != null) await _mapping.DisposeAsync().ConfigureAwait(false); }
            finally { folderLock.Dispose(); _stop.Dispose(); }
        }
    }
}
