using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;

namespace SimpleSync.Core;

public sealed record FileEntry(string Path, long Size, DateTime LastWriteUtc);
[method: JsonConstructor]
public sealed record Inventory(FileEntry[] Files, DateTime? LastSyncTimeUtc, string[] KnownPaths)
{
    // Optional on the wire and in saved state. Legacy three-field inventories
    // retain their constructor, deconstruction and conservative deletion rules.
    public FileEntry[]? BaselineFiles { get; init; }
    // Older inventories may still know a path that was subsequently removed
    // from tracking by a filter. That history is not proof of a later deletion.
    public Dictionary<string, DateTime>? UntrackedAt { get; init; }

    public Inventory(FileEntry[] Files, DateTime? LastSyncTimeUtc, string[] KnownPaths, FileEntry[]? BaselineFiles)
        : this(Files, LastSyncTimeUtc, KnownPaths) => this.BaselineFiles = BaselineFiles;

    internal void ValidateUntrackedHistory()
    {
        if (UntrackedAt == null) return;
        foreach (var (path, stamp) in UntrackedAt)
        {
            MeshPaths.Validate(path);
            if (stamp.Kind != DateTimeKind.Utc || LastSyncTimeUtc == null || stamp > LastSyncTimeUtc)
                throw new InvalidDataException("Invalid untracked path checkpoint.");
        }
    }
}
public sealed record SyncChange(string Path, int Source, int[] Targets);

public static class SyncEngine
{
    /// <summary>
    /// Peer zero coordinates transfers, but its files/history have no precedence.
    /// Resolve equal timestamps by length; identical timestamps and lengths are
    /// indistinguishable without a content digest.
    /// </summary>
    public static IReadOnlyList<SyncChange> Plan(IReadOnlyList<Inventory> peers)
    {
        ArgumentNullException.ThrowIfNull(peers);
        var files = new Dictionary<string, FileEntry>[peers.Count];
        var known = new HashSet<string>[peers.Count];
        var baseline = new Dictionary<string, FileEntry>?[peers.Count];
        var latest = new Dictionary<string, (DateTime Time, bool Deleted)>(StringComparer.Ordinal);
        var paths = new SortedSet<string>(StringComparer.Ordinal);
        var liveNames = new MeshPaths.NameTree();
        for (int i = 0; i < peers.Count; i++)
        {
            Inventory peer = peers[i] ?? throw new InvalidDataException("Null inventory.");
            if (peer.Files is null || peer.KnownPaths is null ||
                peer.LastSyncTimeUtc is { Kind: not DateTimeKind.Utc })
            {
                throw new InvalidDataException("Invalid inventory or non-UTC sync timestamp.");
            }

            files[i] = new(StringComparer.Ordinal);
            foreach (FileEntry entry in peer.Files)
            {
                MeshPaths.Validate(entry);
                if (!files[i].TryAdd(entry.Path, entry))
                    throw new InvalidDataException($"Duplicate inventory entry: {entry.Path}");
                if (paths.Add(entry.Path))
                    liveNames.Add(entry.Path, directory: false);
            }

            known[i] = new(StringComparer.Ordinal);
            foreach (string path in peer.KnownPaths)
            {
                MeshPaths.Validate(path);
                if (!known[i].Add(path))
                    throw new InvalidDataException($"Duplicate baseline entry: {path}");
                // This is history, not a simultaneous file tree. For example
                // both 'docs' and 'docs/index' can have existed over time.
            }
            if (peer.BaselineFiles is { } saved)
            {
                var previous = new Dictionary<string, FileEntry>(StringComparer.Ordinal);
                var previousNames = new MeshPaths.NameTree();
                foreach (FileEntry file in saved)
                {
                    MeshPaths.Validate(file);
                    if (!known[i].Contains(file.Path) || !previous.TryAdd(file.Path, file))
                        throw new InvalidDataException("Inconsistent checkpoint manifest.");
                    previousNames.Add(file.Path, directory: false);
                }
                baseline[i] = previous;
                if (peer.LastSyncTimeUtc is DateTime time)
                {
                    foreach (string path in known[i])
                    {
                        bool deleted = !previous.ContainsKey(path);
                        if (!latest.TryGetValue(path, out var savedState) || time > savedState.Time ||
                            (time == savedState.Time && !deleted))
                            latest[path] = (time, deleted);
                    }
                }
            }
        }

        var changes = new List<SyncChange>();
        foreach (string path in paths)
        {
            int source = -1;
            FileEntry? winner = null;
            DateTime? deletionCutoff = null;
            for (int i = 0; i < peers.Count; i++)
            {
                if (files[i].TryGetValue(path, out FileEntry? entry))
                {
                    if (winner is null || entry.LastWriteUtc > winner.LastWriteUtc ||
                        (entry.LastWriteUtc == winner.LastWriteUtc && entry.Size > winner.Size))
                    {
                        winner = entry;
                        source = i;
                    }
                }
                else if (known[i].Contains(path) && peers[i].LastSyncTimeUtc is DateTime cutoff)
                {
                    // A missing formerly-live file is a new deletion. A previously
                    // recorded deletion is stale if a newer checkpoint restored it.
                    if (baseline[i] is { } previous && !previous.ContainsKey(path))
                    {
                        if (!latest[path].Deleted) continue;
                        // Other replicas' checkpoints may disprove this
                        // tombstone, but cannot extend this missing peer's
                        // cutoff past its own last successful sync.
                    }
                    if (deletionCutoff is null || cutoff > deletionCutoff) deletionCutoff = cutoff;
                }
            }

            // An offline writer didn't participate in intervening rounds. Compare
            // its actual edit with its own checkpoint before discarding it.
            if (deletionCutoff.HasValue)
            {
                for (int i = 0; i < peers.Count; i++)
                {
                    if (files[i].GetValueOrDefault(path) == winner && peers[i].LastSyncTimeUtc is DateTime own &&
                        own < deletionCutoff && baseline[i] is { } previous && previous.GetValueOrDefault(path) != winner)
                        deletionCutoff = own;
                }
            }
            bool delete = deletionCutoff >= winner!.LastWriteUtc;
            var targets = new List<int>();
            for (int i = 0; i < peers.Count; i++)
            {
                files[i].TryGetValue(path, out FileEntry? current);
                if (delete ? current is not null : current != winner)
                    targets.Add(i);
            }

            if (targets.Count != 0)
                changes.Add(new(path, delete ? -1 : source, targets.ToArray()));
        }

        return changes;
    }

    internal static DateTime NextCheckpoint(IEnumerable<Inventory> peers)
    {
        DateTime newest = peers.Max(p => p.LastSyncTimeUtc) ?? DateTime.UnixEpoch;
        DateTime now = DateTime.UtcNow;
        return now > newest ? now : newest.AddTicks(1);
    }
}
