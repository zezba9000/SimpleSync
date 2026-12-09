using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SimpleSync.Networking;

namespace SimpleSync.Core;

internal sealed partial class MeshSession
{
    private AutoSyncWatcher _watch = null!;
    private readonly SemaphoreSlim _modeGate = new(1, 1);
    private readonly SemaphoreSlim _clientCommands = new(1, 1);
    private long _revision;

    public bool AutoSyncEnabled => _watch.Enabled;
    public bool CanSetAutoSync => !_stop.IsCancellationRequested &&
        (_host == null || _host.SupportsAutoSync && !_host.Link.Closed.IsCancellationRequested);

    public Task SetAutoSyncAsync(bool enabled)
    {
        if (!CanSetAutoSync) throw new InvalidOperationException("The current host does not support Auto-sync or has disconnected.");
        return _host == null ? SetHostModeAsync(enabled) :
            ClientCommandAsync(new Packet("auto-set") { AutoSync = enabled });
    }

    // Both manual sync and a mode change expect replies. PeerLink permits one
    // pending RPC per direction; watcher hints are one-way and don't occupy this slot.
    private async Task ClientCommandAsync(Packet packet)
    {
        CancellationToken ct = _stop.Token;
        await _clientCommands.WaitAsync(ct).ConfigureAwait(false);
        try { await _host!.Link.CallAsync(packet, ct).ConfigureAwait(false); }
        finally { _clientCommands.Release(); }
    }

    private Packet ModePacket() => new("auto-state") { AutoSync = AutoSyncEnabled, Revision = _revision };

    private async Task SetHostModeAsync(bool enabled, long? onlyIfRevision = null)
    {
        CancellationToken ct = _stop.Token;
        await _modeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if ((onlyIfRevision.HasValue && onlyIfRevision != _revision) || enabled == AutoSyncEnabled) return;
            _watch.Set(enabled, _revision + 1);
            _revision++;
            changed();
            Packet state = ModePacket();
            await Task.WhenAll(_connections.Peers.Where(p => p.SupportsAutoSync)
                .Select(p => SendStateAsync(p, state, ct))).ConfigureAwait(false);
            if (enabled) _watch.Signal(); // catch up existing contents once
        }
        finally { _modeGate.Release(); }
    }

    private static async Task SendStateAsync(Peer peer, Packet state, CancellationToken ct)
    {
        try { await peer.Link.SendAsync(state, ct).ConfigureAwait(false); }
        catch (Exception) when (!ct.IsCancellationRequested && peer.Link.Closed.IsCancellationRequested)
        {
            // A departing peer must not prevent the remaining peers from adopting the setting.
        }
    }

    private async Task ClientJoinedAsync(Peer peer, CancellationToken ct)
    {
        // Serialize admission with toggles so a late join cannot receive stale state last.
        await _modeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var filters = Settings.Filters;
            RequireFilterSupport(filters, peer.SupportsFilters, peer.SupportsGitDirectory);
            if (peer.SupportsFilters)
                await SendStateAsync(peer, new Packet("filters-initial") { Filters = filters }, ct).ConfigureAwait(false);
            if (peer.SupportsAutoSync) await SendStateAsync(peer, ModePacket(), ct).ConfigureAwait(false);
            _watch.Signal(); // include newly joined (and previously offline) replicas
        }
        finally { _modeGate.Release(); }
    }

    private async Task HandleAutoRequestAsync(Peer peer, Packet msg, CancellationToken ct)
    {
        if (!peer.SupportsAutoSync) throw new InvalidDataException("Auto-sync capability was not negotiated.");
        switch (msg.Type)
        {
            case "auto-set" when msg.AutoSync is bool enabled:
                try { await SetHostModeAsync(enabled).ConfigureAwait(false); }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    await peer.Link.SendAsync(new Packet("error") { Message = ex.Message }, ct).ConfigureAwait(false);
                    return;
                }
                await peer.Link.SendAsync(new Packet("reply"), ct).ConfigureAwait(false);
                break;
            case "auto-dirty":
                if (_watch.IsCurrent(msg.Revision)) _watch.Signal();
                break;
            case "auto-watch-failed":
                if (_watch.IsCurrent(msg.Revision))
                {
                    await SetHostModeAsync(false, msg.Revision).ConfigureAwait(false);
                    Report($"Auto-sync stopped: {peer.Name} could not watch its folder.");
                }
                break;
            default: throw new InvalidDataException("Unknown Auto-sync request.");
        }
    }

    private async Task ApplyHostStateAsync(Peer host, Packet state, CancellationToken ct)
    {
        if (!host.SupportsAutoSync || state.AutoSync is not bool enabled)
            throw new InvalidDataException("Invalid Auto-sync state.");
        if (state.Revision < _revision) return;
        _revision = state.Revision;
        try { _watch.Set(enabled, state.Revision); }
        catch (Exception ex)
        {
            Report($"Cannot watch this folder: {ex.Message}");
            await host.Link.SendAsync(new Packet("auto-watch-failed") { Revision = state.Revision }, ct).ConfigureAwait(false);
        }
        changed();
    }

    private async Task WatchFailedAsync(long revision, Exception ex)
    {
        if (!_watch.IsCurrent(revision) || _stop.IsCancellationRequested) return;
        Report($"Auto-sync stopped: {ex.Message}");
        if (_host == null) await SetHostModeAsync(false, revision).ConfigureAwait(false);
        else await _host.Link.SendAsync(new Packet("auto-watch-failed") { Revision = revision }, _stop.Token).ConfigureAwait(false);
    }

    private async Task AutoReconcileAsync(long revision, CancellationToken ct)
    {
        if (_stop.IsCancellationRequested || !_watch.IsCurrent(revision)) return;
        if (_host != null)
        {
            if (!_host.Link.Closed.IsCancellationRequested)
                await _host.Link.SendAsync(new Packet("auto-dirty") { Revision = revision }, _stop.Token).ConfigureAwait(false);
            return;
        }
        // Do not lose edits made during an existing manual or automatic round.
        // Disabling drops queued work; an already-started transfer can finish.
        await _round.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_stop.IsCancellationRequested && _watch.IsCurrent(revision) && _connections.Peers.Length != 0)
                await ExecuteRoundAsync().ConfigureAwait(false);
        }
        finally { _round.Release(); }
    }
}
