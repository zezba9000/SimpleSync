using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace SimpleSync.Core;

public sealed class MeshManager : IAsyncDisposable
{
    private readonly MeshStore _store;
    private readonly int _httpPort;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private volatile MeshSession? _session;
    private volatile MeshSettings[] _meshes = [];
    private bool _disposed;
    public event Action? Changed;

    public MeshManager() : this(MeshStore.DefaultDirectory) { }
    public MeshManager(string settingsDirectory) : this(settingsDirectory, 45832) { }
    internal MeshManager(string settingsDirectory, int httpPort)
    {
        _store = new MeshStore(settingsDirectory);
        _httpPort = httpPort;
    }
    public IReadOnlyList<MeshSettings> Meshes => _meshes;
    public MeshSettings? Active => _session?.Settings;
    public string? Endpoint => _session?.Endpoint;
    internal string? LocalHttpEndpoint => _session?.LocalHttpEndpoint;
    public IReadOnlyList<string> Peers => _session?.Peers ?? [];
    public bool IsBusy => _session?.IsBusy ?? false;
    public bool AutoSyncEnabled => _session?.AutoSyncEnabled ?? false;
    public bool CanSetAutoSync => _session?.CanSetAutoSync ?? false;
    public bool CanSetFilters => _session?.CanSetFilters ?? false;
    public bool CanSetGitDirectory => _session?.CanSetGitDirectory ?? false;
    public string Status => _session?.Status ?? "Choose a folder to host or join a mesh.";

    public async Task LoadAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_session != null) throw new InvalidOperationException("Stop the active mesh before reloading.");
            _meshes = [.. (await _store.LoadAsync().ConfigureAwait(false)).OrderBy(m => m.Name).ThenBy(m => m.Folder)];
            Notify();
        }
        finally { _lifecycle.Release(); }
    }

    public Task HostAsync(string folder, int port, bool enableNat, bool discovery)
        => StartAsync(folder, null, port, enableNat, discovery, null);

    public Task JoinAsync(string folder, string endpoint)
        => StartAsync(folder, ParseEndpoint(endpoint), 0, false, false, null);

    public Task ReopenAsync(MeshSettings mesh)
        => StartAsync(mesh.Folder, mesh.HostEndpoint == null ? null : ParseEndpoint(mesh.HostEndpoint),
            mesh.Port, mesh.EnableNat, mesh.Discovery, mesh.MeshId);

    public async Task DeleteAsync(MeshSettings mesh)
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_session != null) throw new InvalidOperationException("Stop the session before deleting a saved mesh.");
            await _store.DeleteAsync(mesh).ConfigureAwait(false);
            _meshes = [.. _meshes.Where(m => !MeshStore.FolderComparer.Equals(m.Folder, mesh.Folder))];
            Notify();
        }
        finally { _lifecycle.Release(); }
    }

    private static IPEndPoint ParseEndpoint(string value)
    {
        if (!IPEndPoint.TryParse(value.Trim(), out IPEndPoint? endpoint) || endpoint.Port == 0)
            throw new FormatException("Enter an IP address and port, for example 192.168.1.10:45830.");
        return endpoint;
    }

    private async Task StartAsync(string folder, IPEndPoint? remote, int port, bool nat, bool discovery, Guid? reopen)
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_session != null) throw new InvalidOperationException("Stop the active mesh first.");
            if (port is < 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
            folder = _store.NormalizeFolder(folder);
            FileStream lease = _store.LockFolder(folder);
            MeshSession? session = null;
            try
            {
                MeshSettings? previous = await _store.FindAsync(folder).ConfigureAwait(false);
                bool same = previous != null && previous.HostEndpoint == remote?.ToString();
                if (reopen != null && (!same || previous!.MeshId != reopen))
                    throw new InvalidOperationException("The saved folder association changed. Reload the mesh list.");
                var settings = new MeshSettings
                {
                    Name = previous?.Name ?? new DirectoryInfo(folder).Name,
                    Folder = folder,
                    MeshId = previous?.MeshId ?? (remote == null ? Guid.NewGuid() : Guid.Empty),
                    ReplicaId = previous?.ReplicaId ?? Guid.NewGuid(),
                    HostEndpoint = remote?.ToString(),
                    Port = remote == null ? port : previous?.Port ?? 45830,
                    Discovery = remote == null ? discovery : previous?.Discovery ?? true,
                    EnableNat = remote == null ? nat : previous?.EnableNat ?? false,
                    Filters = previous?.Filters ?? new(),
                    LastSyncTimeUtc = previous?.LastSyncTimeUtc,
                    KnownPaths = previous?.KnownPaths ?? [],
                    BaselineFiles = previous?.BaselineFiles,
                    UntrackedAt = previous?.UntrackedAt
                };
                session = new MeshSession(settings, _store, lease, Remember, Notify, _httpPort);
                await session.StartAsync(remote).ConfigureAwait(false);
                _session = session;
                Notify();
            }
            catch
            {
                if (session != null) await session.DisposeAsync().ConfigureAwait(false);
                else lease.Dispose();
                throw;
            }
        }
        finally { _lifecycle.Release(); }
    }

    private void Remember(MeshSettings value)
    {
        _meshes = [.. _meshes.Where(m => !MeshStore.FolderComparer.Equals(m.Folder, value.Folder)).Append(value)
            .OrderBy(m => m.Name).ThenBy(m => m.Folder)];
        Notify();
    }

    private void Notify() => Changed?.Invoke();

    public Task SyncAsync() => (_session ?? throw new InvalidOperationException("Open a mesh first.")).SyncAsync();
    public Task SetAutoSyncAsync(bool enabled) =>
        (_session ?? throw new InvalidOperationException("Open a mesh first.")).SetAutoSyncAsync(enabled);
    public Task SetFiltersAsync(bool? useGitIgnore = null, bool? ignoreHidden = null, bool? includeGitDirectory = null) =>
        (_session ?? throw new InvalidOperationException("Open a mesh first.")).SetFiltersAsync(useGitIgnore, ignoreHidden, includeGitDirectory);

    public async Task StopAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try { await StopCoreAsync().ConfigureAwait(false); }
        finally { _lifecycle.Release(); }
    }

    private async Task StopCoreAsync()
    {
        try { if (_session != null) await _session.DisposeAsync().ConfigureAwait(false); }
        finally { _session = null; Notify(); }
    }

    public async ValueTask DisposeAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try { _disposed = true; await StopCoreAsync().ConfigureAwait(false); }
        finally { _lifecycle.Release(); }
    }
}
