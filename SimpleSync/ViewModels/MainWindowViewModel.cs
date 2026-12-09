using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using SimpleSync.Core;
using SimpleSync.Networking;

namespace SimpleSync.ViewModels;

// Keep selection keyed by folder (saved meshes) or endpoint (discovery), not by
// the lifetime of an object returned in a manager or discovery snapshot.
public sealed record MeshChoice(string Title, string Detail);

public sealed class MainWindowViewModel : INotifyPropertyChanged, IAsyncDisposable
{
    private readonly MeshManager _manager = new();
    private readonly CancellationTokenSource _listenerCancellation = new();
    private Task _listener = Task.CompletedTask;
    private Task? _disposal;
    private int _refreshQueued;
    private bool _started, _loaded, _working, _syncing, _requestingSync, _settingAutoSync, _settingFilters, _closing;
    private string _port = "45830", _joinEndpoint = "";
    private string _managerStatus = "Loading saved meshes…";
    private string? _notice, _activity, _disconnectHandled;
    private MeshChoice? _selectedSaved, _selectedLocal;

    public event PropertyChangedEventHandler? PropertyChanged;
    public IReadOnlyList<MeshChoice> SavedMeshes { get; private set; } = [];
    public IReadOnlyList<MeshChoice> LocalMeshes { get; private set; } = [];
    public IReadOnlyList<string> Peers { get; private set; } = [];
    public bool EnableNat { get; set; }
    public bool Announce { get; set; } = true;
    public bool IsActive { get; private set; }
    public bool AutoSyncEnabled { get; private set; }
    public bool UseGitIgnore { get; private set; } = true;
    public bool IgnoreHidden { get; private set; } = true;
    public bool IncludeGitDirectory { get; private set; }
    public string ActiveName { get; private set; } = "";
    public string ActiveFolder { get; private set; } = "";
    public string ActiveRole { get; private set; } = "";
    public string LastSync { get; private set; } = "";
    public string Endpoint { get; private set; } = "";
    public string DiscoveryHint { get; private set; } = "Searching the local network…";
    public string Status => _closing ? "Closing connections…" : _activity ?? _notice ?? _managerStatus;
    public bool IsWorking => _working || _syncing || _requestingSync;
    public bool NoSavedMeshes => SavedMeshes.Count == 0;
    public bool NoPeers => Peers.Count == 0;
    public bool CanCopy => !_closing && Endpoint.Length != 0;
    private bool Ready => _loaded && !_closing && !IsWorking;
    public bool CanConnect => Ready && !IsActive;
    public bool CanHost => CanConnect && !InvalidPort;
    public bool CanJoin => CanConnect && HasEndpoint(JoinEndpoint);
    public bool CanUseSaved => CanConnect && SelectedSaved is not null;
    public bool CanHostSaved => CanHost && SelectedSaved is not null;
    public bool CanJoinSaved => CanJoin && SelectedSaved is not null;
    public bool CanStop => _loaded && !_closing && !_working && IsActive;
    public bool CanSync => CanStop && !IsWorking && !NoPeers;
    public bool CanSetAutoSync => CanStop && !_settingAutoSync && _manager.CanSetAutoSync;
    public bool CanSetFilters => CanStop && !_settingFilters && _manager.CanSetFilters;
    public bool CanSetGitDirectory => CanSetFilters && _manager.CanSetGitDirectory;
    public bool GitDirectoryUnavailable => IsActive && !_manager.CanSetGitDirectory;
    public bool InvalidPort => !TryPort(Port, out _);
    public bool InvalidEndpoint => !string.IsNullOrWhiteSpace(JoinEndpoint) && !HasEndpoint(JoinEndpoint);

    public string Port
    {
        get => _port;
        set
        {
            if (_port == value) return;
            _port = value;
            Notify();
            Notify(nameof(InvalidPort));
            Notify(nameof(CanHost));
            Notify(nameof(CanHostSaved));
        }
    }

    public string JoinEndpoint
    {
        get => _joinEndpoint;
        set
        {
            if (_joinEndpoint == value) return;
            _joinEndpoint = value;
            if (SelectedLocal is { } choice && choice.Detail != value) SelectedLocal = null;
            Notify();
            Notify(nameof(InvalidEndpoint));
            Notify(nameof(CanJoin));
            Notify(nameof(CanJoinSaved));
        }
    }

    public MeshChoice? SelectedSaved
    {
        get => _selectedSaved;
        set
        {
            if (ReferenceEquals(_selectedSaved, value)) return;
            _selectedSaved = value;
            Notify();
            Notify(nameof(CanUseSaved));
            Notify(nameof(CanHostSaved));
            Notify(nameof(CanJoinSaved));
        }
    }

    public MeshChoice? SelectedLocal
    {
        get => _selectedLocal;
        set
        {
            if (ReferenceEquals(_selectedLocal, value)) return;
            _selectedLocal = value;
            Notify();
            if (value is not null) JoinEndpoint = value.Detail;
        }
    }

    public async Task InitializeAsync()
    {
        if (_started || _closing) return;
        _started = true;
        _manager.Changed += OnManagerChanged;
        _listener = ListenAsync(_listenerCancellation.Token);
        await RunAsync(_manager.LoadAsync, "Loading saved meshes…");
        _loaded = true;
        NotifyActions();
    }

    public Task HostAsync(Func<Task<string?>> chooseFolder)
    {
        if (!CanHost || !TryPort(Port, out var port)) return Task.CompletedTask;
        var nat = EnableNat;
        var announce = Announce;
        return WithFolderAsync(chooseFolder, folder => _manager.HostAsync(folder, port, nat, announce), "Starting host…");
    }

    public Task JoinAsync(Func<Task<string?>> chooseFolder)
    {
        if (!CanJoin) return Task.CompletedTask;
        var endpoint = JoinEndpoint.Trim();
        return WithFolderAsync(chooseFolder, folder => _manager.JoinAsync(folder, endpoint), $"Joining {endpoint}…");
    }

    public Task HostSavedAsync() => CanHostSaved && SelectedSaved is { } choice
        ? HostAsync(() => Task.FromResult<string?>(choice.Detail)) : Task.CompletedTask;

    public Task JoinSavedAsync() => CanJoinSaved && SelectedSaved is { } choice
        ? JoinAsync(() => Task.FromResult<string?>(choice.Detail)) : Task.CompletedTask;

    private Task WithFolderAsync(Func<Task<string?>> chooseFolder, Func<string, Task> connect, string activity)
        => RunAsync(async () =>
        {
            var folder = await chooseFolder();
            if (folder is not null && !_closing)
                await connect(folder);
        }, activity);

    public Task ReloadAsync() => CanConnect ? RunAsync(_manager.LoadAsync, "Refreshing saved meshes…") : Task.CompletedTask;

    public Task ReopenAsync() => WithSavedMeshAsync(_manager.ReopenAsync, "Reopening mesh…");

    public Task DeleteSavedAsync() => WithSavedMeshAsync(async mesh =>
    {
        await _manager.DeleteAsync(mesh);
        _notice = $"Removed {mesh.Name} from this device. Folder contents were not changed.";
    }, "Deleting saved mesh…");

    private Task WithSavedMeshAsync(Func<MeshSettings, Task> action, string activity)
    {
        if (!CanUseSaved || SelectedSaved is not { } choice) return Task.CompletedTask;
        return RunAsync(() =>
        {
            var mesh = _manager.Meshes.FirstOrDefault(x => x.Folder == choice.Detail)
                ?? throw new InvalidOperationException("This mesh is no longer saved.");
            return action(mesh);
        }, activity);
    }

    public Task StopAsync() => CanStop ? RunAsync(_manager.StopAsync, "Stopping mesh…") : Task.CompletedTask;

    public async Task SetAutoSyncAsync(bool enabled)
    {
        if (!CanSetAutoSync) return;
        _settingAutoSync = true;
        _notice = null;
        Notify(nameof(CanSetAutoSync));
        Notify(nameof(Status));
        try { await _manager.SetAutoSyncAsync(enabled); }
        catch (Exception ex) { if (!_closing && !_working && IsActive) ShowError(ex.GetBaseException().Message); }
        finally
        {
            _settingAutoSync = false;
            if (!_closing) RefreshManager();
        }
    }

    public async Task SetFiltersAsync(bool? useGitIgnore = null, bool? ignoreHidden = null, bool? includeGitDirectory = null)
    {
        if (!CanSetFilters) return;
        _settingFilters = true;
        _notice = null;
        Notify(nameof(CanSetFilters));
        Notify(nameof(CanSetGitDirectory));
        Notify(nameof(Status));
        try { await _manager.SetFiltersAsync(useGitIgnore, ignoreHidden, includeGitDirectory); }
        catch (Exception ex) { if (!_closing && !_working && IsActive) ShowError(ex.GetBaseException().Message); }
        finally
        {
            _settingFilters = false;
            if (!_closing) RefreshManager();
        }
    }

    public async Task SyncAsync()
    {
        if (!CanSync) return;
        _requestingSync = true;
        _notice = null;
        NotifyActions();
        try { await _manager.SyncAsync(); }
        catch (Exception ex) { if (!_closing && !_working && IsActive) ShowError(ex.GetBaseException().Message); }
        finally
        {
            _requestingSync = false;
            if (!_closing) RefreshManager();
        }
    }

    public void ShowError(string message)
    {
        _notice = message;
        Notify(nameof(Status));
    }

    private async Task RunAsync(Func<Task> action, string? activity = null)
    {
        _working = true;
        _notice = null;
        _activity = activity;
        NotifyActions();
        Notify(nameof(Status));
        try { await action(); }
        catch (Exception ex)
        {
            if (!_closing) ShowError(ex.GetBaseException().Message);
        }
        finally
        {
            _working = false;
            _activity = null;
            if (!_closing) RefreshManager();
        }
    }

    private void OnManagerChanged()
    {
        if (Interlocked.Exchange(ref _refreshQueued, 1) != 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _refreshQueued, 0);
            if (!_closing) RefreshManager();
        });
    }

    private void RefreshManager()
    {
        var active = _manager.Active;
        IsActive = active is not null;
        AutoSyncEnabled = IsActive && _manager.AutoSyncEnabled;
        var filters = active?.Filters;
        UseGitIgnore = filters?.UseGitIgnore ?? true;
        IgnoreHidden = filters?.IgnoreHidden ?? true;
        IncludeGitDirectory = filters?.IncludeGitDirectory ?? false;
        ActiveName = active?.Name ?? "";
        ActiveFolder = active?.Folder ?? "";
        ActiveRole = active?.HostEndpoint is null ? "HOSTING THIS SESSION" : "JOINED THIS SESSION";
        LastSync = active?.LastSyncTimeUtc is { } utc
            ? DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToLocalTime().ToString("g")
            : "Not synced yet";
        Endpoint = _manager.Endpoint ?? active?.HostEndpoint ?? "";
        _syncing = _manager.IsBusy;
        _managerStatus = _manager.Status;

        var peers = _manager.Peers.ToArray();
        if (!Peers.SequenceEqual(peers))
        {
            Peers = peers;
            Notify(nameof(Peers));
            Notify(nameof(NoPeers));
        }
        var saved = _manager.Meshes.Select(m => new MeshChoice(
            $"{m.Name} · {(m.HostEndpoint is null ? "last hosted here" : "last joined")}", m.Folder)).ToArray();
        if (!SavedMeshes.SequenceEqual(saved))
        {
            var key = SelectedSaved?.Detail;
            SavedMeshes = saved;
            Notify(nameof(SavedMeshes));
            Notify(nameof(NoSavedMeshes));
            SelectedSaved = saved.FirstOrDefault(x => x.Detail == key) ?? saved.FirstOrDefault();
        }
        // When this session ends, keep its folder selected even if the user
        // started it via the picker or other saved folders sort ahead of it.
        if (active is not null && SelectedSaved?.Detail != active.Folder)
            SelectedSaved = SavedMeshes.FirstOrDefault(x => x.Detail == active.Folder);

        Notify(nameof(IsActive));
        Notify(nameof(AutoSyncEnabled));
        Notify(nameof(UseGitIgnore));
        Notify(nameof(IgnoreHidden));
        Notify(nameof(IncludeGitDirectory));
        Notify(nameof(ActiveName));
        Notify(nameof(ActiveFolder));
        Notify(nameof(ActiveRole));
        Notify(nameof(LastSync));
        Notify(nameof(Endpoint));
        Notify(nameof(Status));
        NotifyActions();

        if (active?.HostEndpoint is not { } address || !NoPeers)
            _disconnectHandled = null;
        else if (!_working && !_closing && _disconnectHandled != active.Folder)
        {
            // A joined session has exactly one connection, to its current
            // coordinator. An empty host, on the other hand, must keep listening.
            _disconnectHandled = active.Folder;
            _ = RunAsync(async () =>
            {
                await _manager.StopAsync();
                _notice = $"Disconnected from {address}. Reopen the last role to retry, host here, or join another address.";
            }, "Closing the disconnected session…");
        }
    }

    private async Task ListenAsync(CancellationToken token)
    {
        try
        {
            var service = new DiscoveryService();
            await service.ListenAsync(meshes =>
            {
                var choices = meshes.Select(m => new MeshChoice(m.Name, m.Endpoint))
                    .OrderBy(x => x.Title, StringComparer.CurrentCultureIgnoreCase)
                    .ThenBy(x => x.Detail, StringComparer.Ordinal).ToArray();
                Dispatcher.UIThread.Post(() => UpdateLocalMeshes(choices, choices.Length == 0
                    ? "No local hosts found. You can still enter an address."
                    : "Select a host to fill in its address."));
            }, token).ConfigureAwait(false);
            if (!token.IsCancellationRequested)
                Dispatcher.UIThread.Post(() => UpdateLocalMeshes([], "LAN discovery stopped. Enter an address below."));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() => UpdateLocalMeshes([], $"LAN discovery unavailable: {ex.Message} Enter an address below."));
        }
    }

    private void UpdateLocalMeshes(MeshChoice[] choices, string hint)
    {
        if (_closing) return;
        if (!LocalMeshes.SequenceEqual(choices))
        {
            var key = SelectedLocal?.Detail;
            LocalMeshes = choices;
            Notify(nameof(LocalMeshes));
            SelectedLocal = choices.FirstOrDefault(x => x.Detail == key);
        }
        if (DiscoveryHint != hint)
        {
            DiscoveryHint = hint;
            Notify(nameof(DiscoveryHint));
        }
    }

    public ValueTask DisposeAsync() => new(_disposal ??= CloseAsync());

    private async Task CloseAsync()
    {
        _closing = true;
        _manager.Changed -= OnManagerChanged;
        NotifyActions();
        Notify(nameof(Status));
        await _listenerCancellation.CancelAsync();
        // The manager serializes disposal with startup/stop and cancels active transfers.
        // A native picker may still return, but its continuation checks _closing.
        try { await _manager.DisposeAsync(); }
        finally
        {
            try { await _listener; }
            finally { _listenerCancellation.Dispose(); }
        }
    }

    private static bool TryPort(string text, out int port) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out port) && port is >= 1 and <= 65535;

    private static bool HasEndpoint(string text) => !string.IsNullOrWhiteSpace(text)
        && IPEndPoint.TryParse(text.Trim(), out var endpoint) && endpoint.Port != 0;

    private void NotifyActions()
    {
        Notify(nameof(IsWorking));
        Notify(nameof(CanConnect));
        Notify(nameof(CanHost));
        Notify(nameof(CanJoin));
        Notify(nameof(CanUseSaved));
        Notify(nameof(CanHostSaved));
        Notify(nameof(CanJoinSaved));
        Notify(nameof(CanCopy));
        Notify(nameof(CanStop));
        Notify(nameof(CanSync));
        Notify(nameof(CanSetAutoSync));
        Notify(nameof(CanSetFilters));
        Notify(nameof(CanSetGitDirectory));
        Notify(nameof(GitDirectoryUnavailable));
    }

    private void Notify([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
