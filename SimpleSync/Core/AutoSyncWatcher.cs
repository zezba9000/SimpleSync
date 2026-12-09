using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace SimpleSync.Core;

// One sleeping consumer per session; the OS watcher only exists while enabled.
// Events are hints, not file operations. In particular a dropped notification
// must trigger reconciliation, never a guess about which file to delete.
internal sealed class AutoSyncWatcher : IAsyncDisposable
{
    private readonly string _folder;
    private readonly Func<long, CancellationToken, Task> _reconcile;
    private readonly Func<long, Exception, Task> _watchFailed;
    private readonly Action<string> _report;
    private readonly Func<string, WatcherChangeTypes, bool> _ignore;
    private readonly object _gate = new();
    private readonly Channel<long> _dirty = Channel.CreateBounded<long>(new BoundedChannelOptions(1)
    {
        SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest
    });
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _worker;
    private FileSystemWatcher? _watcher;
    private bool _restartWatcher;
    private bool _inRound, _localDirty, _requested;
    private long _localSequence;
    private long? _verifiedThrough;
    private long _version;

    public AutoSyncWatcher(string folder, Func<long, CancellationToken, Task> reconcile,
        Func<long, Exception, Task> watchFailed, Action<string> report, Func<string, WatcherChangeTypes, bool> ignore)
    {
        _folder = folder;
        _reconcile = reconcile;
        _watchFailed = watchFailed;
        _report = report;
        _ignore = ignore;
        _worker = RunAsync();
    }

    public bool Enabled { get { lock (_gate) return _watcher != null; } }
    public bool IsCurrent(long version) { lock (_gate) return _watcher != null && version == _version; }

    public void Set(bool enabled, long version)
    {
        FileSystemWatcher? old;
        lock (_gate)
        {
            if (_stop.IsCancellationRequested) return;
            if (_version == version && enabled == (_watcher != null)) return;
            old = _watcher;
            _watcher = enabled ? StartWatcher() : null;
            _version = version;
            _restartWatcher = _localDirty = _requested = false;
        }
        old?.Dispose();
    }

    private FileSystemWatcher StartWatcher()
    {
        var watcher = new FileSystemWatcher(_folder)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.Attributes
        };
        try
        {
            watcher.Created += OnChange;
            watcher.Changed += OnChange;
            watcher.Deleted += OnChange;
            watcher.Renamed += OnChange;
            watcher.Error += OnError;
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch { watcher.Dispose(); throw; }
    }

    private static bool IsInternal(string? relative)
        => relative != null && Array.Exists(relative.Split(Path.DirectorySeparatorChar),
            part => MeshPaths.IsInternal(part) || MeshPaths.IsBackup(part));

    private void OnChange(object sender, FileSystemEventArgs e)
    {
        bool Ignored(string? name) => IsInternal(name) || (name != null && _ignore(name.Replace(Path.DirectorySeparatorChar, '/'), e.ChangeType));
        if (Ignored(e.Name) && (e is not RenamedEventArgs rename || Ignored(rename.OldName))) return;
        lock (_gate)
        {
            if (!ReferenceEquals(sender, _watcher)) return;
            _localSequence++;
            _localDirty = true;
            WakeIfNeeded();
        }
    }

    private void OnError(object sender, ErrorEventArgs e)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(sender, _watcher)) return;
            Trace.TraceWarning("mesh.watch.error reason={0}", e.GetException().Message);
            _restartWatcher = true;
            WakeIfNeeded();
        }
    }

    public void Signal()
    {
        lock (_gate)
        {
            if (_watcher == null) return;
            _requested = true;
            WakeIfNeeded();
        }
    }

    private void WakeIfNeeded()
    {
        if (!_inRound && _watcher != null && (_localDirty || _requested || _restartWatcher))
            _dirty.Writer.TryWrite(_version);
    }

    public void BeginRound()
    {
        lock (_gate) { _inRound = true; _verifiedThrough = null; }
    }

    public long LocalSequence { get { lock (_gate) return _localSequence; } }
    public void VerifiedThrough(long sequence) { lock (_gate) _verifiedThrough = sequence; }

    public void EndRound(bool committed)
    {
        lock (_gate)
        {
            // Staging/publishing our own files generates real OS notifications.
            // A successful verification covers events *before* that scan, not
            // edits during verification/commit or a peer's request for a round.
            if (committed && _verifiedThrough == _localSequence) _localDirty = false;
            _inRound = false;
            WakeIfNeeded();
        }
    }

    private async Task RunAsync()
    {
        CancellationToken ct = _stop.Token;
        try
        {
            while (await _dirty.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                if (!_dirty.Reader.TryRead(out long version)) continue;
                // Wait for a quiet interval, with a bound so continuous edits cannot starve the mesh.
                long start = Environment.TickCount64;
                do
                {
                    await Task.Delay(300, ct).ConfigureAwait(false);
                    if (!_dirty.Reader.TryRead(out long latest)) break;
                    version = latest;
                } while (Environment.TickCount64 - start < 2000);

                FileSystemWatcher? old = null;
                try
                {
                    lock (_gate)
                    {
                        if (_watcher == null || version != _version || _inRound ||
                            !(_localDirty || _requested || _restartWatcher)) continue;
                        _localDirty = _requested = false;
                        if (_restartWatcher)
                        {
                            old = _watcher;
                            _watcher = StartWatcher();
                            _restartWatcher = false;
                        }
                    }
                }
                catch (Exception ex)
                {
                    try { await _watchFailed(version, ex).ConfigureAwait(false); }
                    catch (Exception notifyError) when (!ct.IsCancellationRequested)
                    {
                        _report($"Could not report watcher failure: {notifyError.Message}");
                    }
                    continue;
                }
                finally { old?.Dispose(); }

                for (int attempt = 0; IsCurrent(version); attempt++)
                {
                    try { await _reconcile(version, ct).ConfigureAwait(false); break; }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        if (attempt != 0 || ex is not (IOException or UnauthorizedAccessException))
                        {
                            _report($"Auto-sync incomplete: {ex.Message}");
                            break;
                        }
                        // Editors sometimes still hold the file when the OS notifies us.
                        await Task.Delay(900, ct).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        FileSystemWatcher? old;
        lock (_gate) { old = _watcher; _watcher = null; }
        old?.Dispose();
        _dirty.Writer.TryComplete();
        await _worker.ConfigureAwait(false);
        _stop.Dispose();
    }
}
