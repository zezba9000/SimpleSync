using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SimpleSync.Core;

public sealed record MeshFilters(bool UseGitIgnore = true, bool IgnoreHidden = true, bool IncludeGitDirectory = false)
{
    // Independent of the file checkpoint: changing a setting is not a successful sync.
    public long Revision { get; init; }
    public Guid Writer { get; init; }
    internal bool Enabled => UseGitIgnore || IgnoreHidden || IncludeGitDirectory;
    internal bool IsNewerThan(MeshFilters other) => Revision > other.Revision ||
        (Revision == other.Revision && Writer.CompareTo(other.Writer) > 0);
}

public sealed record MeshSettings
{
    public required string Folder { get; init; }
    public required string Name { get; init; }
    public required Guid MeshId { get; init; }
    public Guid ReplicaId { get; init; } = Guid.NewGuid();
    public string? HostEndpoint { get; init; }
    public int Port { get; init; } = 45830;
    public bool EnableNat { get; init; }
    public bool Discovery { get; init; } = true;
    public MeshFilters Filters { get; init; } = new();
    public DateTime? LastSyncTimeUtc { get; init; }

    // Keep previously synchronized paths, including deletions, for offline replicas.
    public string[] KnownPaths { get; init; } = [];
    public FileEntry[]? BaselineFiles { get; init; }
    public Dictionary<string, DateTime>? UntrackedAt { get; init; }
}

internal sealed class MeshStore(string directory)
{
    public static string DefaultDirectory => Path.Combine(OperatingSystem.IsMacOS()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support")
        : Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SimpleSync", "meshes");

    private readonly string _directory = Path.GetFullPath(directory);
    internal static readonly StringComparer FolderComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public string NormalizeFolder(string folder)
    {
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException($"Mesh folder not found: {full}");
        if (Contains(full, _directory) || Contains(_directory, full))
            throw new IOException("The mesh folder and SimpleSync settings directory cannot overlap.");
        return full;
    }

    private static bool Contains(string root, string path)
    {
        string relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal);
    }

    private string Key(string folder)
    {
        string key = OperatingSystem.IsWindows() ? folder.ToUpperInvariant() : folder;
        return Path.Combine(_directory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))));
    }

    // Different app instances can host/join different folders without clobbering one index.
    public FileStream LockFolder(string folder)
    {
        Directory.CreateDirectory(_directory);
        return new FileStream(Key(folder) + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    public async Task<MeshSettings?> FindAsync(string folder)
    {
        string path = Key(folder) + ".json";
        return File.Exists(path) ? await ReadAsync(path).ConfigureAwait(false) : null;
    }

    public async Task DeleteAsync(MeshSettings mesh)
    {
        // Lock the saved association, not the sync root: the folder might be
        // offline or gone, or another instance might currently be syncing it.
        using FileStream lease = LockFolder(mesh.Folder);
        MeshSettings? current = await FindAsync(mesh.Folder).ConfigureAwait(false);
        if (current != null && (current.MeshId != mesh.MeshId || current.ReplicaId != mesh.ReplicaId))
            throw new InvalidOperationException("This folder now belongs to a different replica. Refresh the mesh list.");
        File.Delete(Key(mesh.Folder) + ".json");
    }

    private static async Task<MeshSettings> ReadAsync(string path)
    {
        using FileStream stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return await JsonSerializer.DeserializeAsync<MeshSettings>(stream).ConfigureAwait(false)
            ?? throw new InvalidDataException($"Empty mesh settings: {path}");
    }

    public async Task<List<MeshSettings>> LoadAsync()
    {
        List<MeshSettings> result = [];
        if (Directory.Exists(_directory))
        {
            foreach (string path in Directory.EnumerateFiles(_directory, "*.json"))
            {
                try { result.Add(await ReadAsync(path).ConfigureAwait(false)); }
                catch (FileNotFoundException) { } // Another instance removed the mesh during enumeration.
            }
        }
        return result;
    }

    public async Task SaveAsync(MeshSettings mesh, CancellationToken ct)
    {
        Directory.CreateDirectory(_directory);
        string path = Key(mesh.Folder) + ".json";
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true))
                await JsonSerializer.SerializeAsync(stream, mesh, cancellationToken: ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }
}
