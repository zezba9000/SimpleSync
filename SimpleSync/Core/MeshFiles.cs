using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GitEntry = SimpleSync.Core.GitDirectoryPolicy.Entry;

namespace SimpleSync.Core;

public sealed class MeshFiles(string root)
{
    private readonly string _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    private bool IsGitRoot => GitDirectoryPolicy.IsGitName(Path.GetFileName(_root));

    public async Task<FileEntry[]> ScanAsync(CancellationToken ct) =>
        (await ScanAsync(new MeshFilters(false, false), ct).ConfigureAwait(false)).Files;

    internal Task<(FileEntry[] Files, MeshFilterSnapshot Filter)> ScanAsync(MeshFilters settings, CancellationToken ct) => Task.Run(async () =>
    {
        using MeshDirectory rootDir = MeshDirectory.OpenRoot(_root);
        var files = new List<FileEntry>();
        var names = new MeshPaths.NameTree();
        var scopes = new Dictionary<string, MeshFilterSnapshot.Scope>(StringComparer.Ordinal);
        var excluded = new HashSet<string>(StringComparer.Ordinal);
        GitEntry rootPolicy = settings.IncludeGitDirectory && IsGitRoot ? GitEntry.Root : GitEntry.Outside;
        var pending = new Stack<(string Directory, MeshFilterSnapshot.Scope? ParentRules, GitEntry Git)>();
        pending.Push(("", null, rootPolicy));
        while (pending.TryPop(out var next))
        {
            ct.ThrowIfCancellationRequested();
            var (prefix, scope, git) = next;
            using MeshDirectory? child = prefix.Length == 0 ? null : rootDir.Descend(prefix, create: false);
            MeshDirectory dir = child ?? rootDir;
            const string ignoreFile = ".gitignore";
            if (git == GitEntry.Outside && settings.UseGitIgnore && dir.GetKind(ignoreFile) == MeshDirectory.Kind.File &&
                dir.Names().Contains(ignoreFile, StringComparer.Ordinal))
            {
                // Only an actual, literal, regular .gitignore supplies rules.
                // OpenFile rechecks the type on the no-follow handle after open.
                dir.CheckSpelling(ignoreFile);
                using FileStream file = dir.OpenFile(ignoreFile);
                using var reader = new StreamReader(file);
                string text = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
                scope = new(scope, new GitIgnoreRules(prefix, text));
                scopes.Add(prefix, scope);
            }
            foreach (MeshDirectory.Entry entry in dir.Entries())
            {
                ct.ThrowIfCancellationRequested();
                string name = entry.Name;
                if (MeshPaths.IsInternal(name))
                {
                    if (dir.GetKind(name) is MeshDirectory.Kind.Directory or MeshDirectory.Kind.Other)
                        throw new IOException($"Reserved staging name is not a plain file: {name}");
                    continue;
                }
                if (MeshPaths.IsBackup(name))
                    throw new IOException($"Unfinished sync in '{prefix}/{name}'. Inspect its original file before syncing again.");
                string path = prefix.Length == 0 ? name : prefix + "/" + name;
                bool directory = entry.Kind == MeshDirectory.Kind.Directory;
                GitEntry childGit = settings.IncludeGitDirectory ? GitDirectoryPolicy.Child(git, name, directory) : GitEntry.Outside;
                if (childGit == GitEntry.File && entry.Kind == MeshDirectory.Kind.Other) childGit = GitEntry.Excluded;
                if (childGit == GitEntry.Outside && settings.IgnoreHidden && name[0] == '.') continue;
                if (childGit == GitEntry.Excluded || (childGit == GitEntry.Outside &&
                    ((settings.IgnoreHidden && entry.Hidden) || scope?.Excludes(path, directory) == true)))
                {
                    // Remember the observed type's exclusion even for a remote
                    // candidate of a different type at (or beneath) this name.
                    excluded.Add(path);
                    continue;
                }
                MeshPaths.Validate(path);
                names.Add(path, directory);
                switch (entry.Kind)
                {
                    case MeshDirectory.Kind.Directory:
                        pending.Push((path, scope, childGit));
                        break;
                    case MeshDirectory.Kind.File:
                        using (FileStream file = dir.OpenFile(name))
                            files.Add(Describe(file, path));
                        break;
                    default:
                        // Never advertise a link, unreadable subtree or
                        // disappearing file as a successful deletion.
                        throw new IOException($"Not a stable regular file or directory: {path}");
                }
            }
            dir.VerifyBinding();
        }
        files.Sort(static (a, b) => string.CompareOrdinal(a.Path, b.Path));
        return (files.ToArray(), new MeshFilterSnapshot(settings, rootPolicy, scopes, excluded));
    }, ct);

    // Git requires these two directories even when all refs are in packed-refs
    // or an unborn branch has no objects yet. Normal mesh manifests contain only files.
    internal void EnsureGitLayout(IEnumerable<FileEntry> verified, CancellationToken ct)
    {
        foreach (var file in verified)
        {
            string path = file.Path;
            if (path == "HEAD" ? !IsGitRoot : !path.EndsWith("/HEAD", StringComparison.Ordinal)) continue;
            if (path != "HEAD")
            {
                var parent = path.AsSpan(0, path.Length - "/HEAD".Length);
                if (!GitDirectoryPolicy.IsGitName(parent[(parent.LastIndexOf('/') + 1)..])) continue;
            }
            ct.ThrowIfCancellationRequested();
            using var root = MeshDirectory.OpenRoot(_root);
            using var sub = OpenParent(root, path, create: false, out _);
            var git = sub ?? root;
            using var objects = git.Descend("objects", create: true);
            using var refs = git.Descend("refs", create: true);
            git.VerifyBinding();
        }
    }

    public async Task SendAsync(FileEntry entry, Stream destination, CancellationToken ct)
    {
        MeshPaths.Validate(entry);
        ArgumentNullException.ThrowIfNull(destination);
        ct.ThrowIfCancellationRequested();
        using MeshDirectory rootDir = MeshDirectory.OpenRoot(_root);
        using MeshDirectory? sub = OpenParent(rootDir, entry.Path, create: false, out string name);
        MeshDirectory dir = sub ?? rootDir;
        dir.CheckSpelling(name);
        RequireKind(dir, name, MeshDirectory.Kind.File);
        using FileStream file = dir.OpenFile(name);
        Check(file, entry);
        await CopyExactlyAsync(file, destination, entry.Size, ct).ConfigureAwait(false);
        Check(file, entry);
        // A path may have been replaced while the old handle was streaming.
        dir.VerifyBinding();
        CheckCurrent(dir, name, entry);
    }

    public Task ReceiveAsync(FileEntry entry, FileEntry? expected, Stream source, CancellationToken ct) =>
        ReceiveAsync(entry, expected, source, ct, false);

    internal async Task ReceiveAsync(FileEntry entry, FileEntry? expected, Stream source, CancellationToken ct, bool includeGitDirectory)
    {
        MeshPaths.Validate(entry);
        ArgumentNullException.ThrowIfNull(source);
        if (expected is not null)
        {
            MeshPaths.Validate(expected);
            if (expected.Path != entry.Path)
                throw new InvalidDataException("Receive precondition names a different file.");
        }
        ct.ThrowIfCancellationRequested();
        using MeshDirectory rootDir = MeshDirectory.OpenRoot(_root);
        using MeshDirectory? sub = OpenParent(rootDir, entry.Path, create: expected is null, out string name);
        MeshDirectory dir = sub ?? rootDir;
        CheckCurrent(dir, name, expected);

        string stage = MeshPaths.TempName();
        bool ownStage = false;
        try
        {
            using (FileStream file = dir.OpenFile(stage, create: true))
            {
                ownStage = true;
                await CopyExactlyAsync(source, file, entry.Size, ct).ConfigureAwait(false);
                await file.FlushAsync(ct).ConfigureAwait(false);
                File.SetLastWriteTimeUtc(file.SafeFileHandle, entry.LastWriteUtc);
            }
            using FileStream staged = dir.OpenFile(stage);
            Check(staged, entry);
            ct.ThrowIfCancellationRequested();
            dir.VerifyBinding();
            CheckCurrent(dir, name, expected);
            if (expected is null)
                dir.MoveExclusive(stage, name);
            else
                ChangeExisting(dir, name, expected, stage, includeGitDirectory);
            ownStage = false;
        }
        finally
        {
            if (ownStage)
                dir.Unlink(stage);
        }
    }

    public Task DeleteAsync(FileEntry expected, CancellationToken ct) => DeleteAsync(expected, ct, false);

    internal Task DeleteAsync(FileEntry expected, CancellationToken ct, bool includeGitDirectory) => Task.Run(() =>
    {
        MeshPaths.Validate(expected);
        ct.ThrowIfCancellationRequested();
        using MeshDirectory rootDir = MeshDirectory.OpenRoot(_root);
        using MeshDirectory? sub = OpenParent(rootDir, expected.Path, create: false, out string name);
        MeshDirectory dir = sub ?? rootDir;
        CheckCurrent(dir, name, expected);
        dir.VerifyBinding();
        ChangeExisting(dir, name, expected, stage: null, includeGitDirectory);
    }, ct);

    private static MeshDirectory? OpenParent(MeshDirectory root, string path, bool create, out string name)
    {
        int slash = path.LastIndexOf('/');
        name = path[(slash + 1)..];
        return slash == -1 ? null : root.Descend(path[..slash], create);
    }

    private static FileEntry Describe(FileStream file, string path) =>
        new(path, RandomAccess.GetLength(file.SafeFileHandle), File.GetLastWriteTimeUtc(file.SafeFileHandle));

    private static void Check(FileStream file, FileEntry expected)
    {
        if (Describe(file, expected.Path) != expected)
            throw new IOException($"File changed since inventory: {expected.Path}");
    }

    private static void RequireKind(MeshDirectory dir, string name, MeshDirectory.Kind expected)
    {
        if (dir.GetKind(name) != expected)
            throw new IOException($"Mesh path changed or is not a plain file: {name}");
    }

    private static void CheckCurrent(MeshDirectory dir, string name, FileEntry? expected)
    {
        dir.CheckSpelling(name);
        RequireKind(dir, name, expected is null ? MeshDirectory.Kind.Missing : MeshDirectory.Kind.File);
        if (expected is null)
            return;
        using FileStream file = dir.OpenFile(name);
        Check(file, expected);
    }

    // A check followed by Move(overwrite:true) or Delete(path) can destroy a
    // different file. Claim by rename, validate what was actually claimed, and
    // publish with a no-replace rename. If another creator wins, never overwrite
    // them, not even during rollback. The backup retains the original basename.
    private void ChangeExisting(MeshDirectory dir, string name, FileEntry expected, string? stage, bool includeGitDirectory)
    {
        string backupName = MeshPaths.BackupName();
        bool ownBackup = false;
        bool claimed = false;
        try
        {
            using MeshDirectory backup = dir.CreateBackupDirectory(backupName);
            ownBackup = true;
            dir.MoveExclusive(name, name, backup);
            claimed = true;
            try
            {
                using FileStream original = backup.OpenFile(name);
                Check(original, expected);
                if (stage is not null)
                    dir.MoveExclusive(stage, name);
                // Unix permits writers to keep using the old inode after a
                // rename. Catch edits through such handles during publication.
                Check(original, expected);
                // Git for Windows marks its immutable objects read-only. Repacking on
                // a peer retires these files; unlink only our already-verified backup.
                backup.Unlink(name, ignoreReadOnly: OperatingSystem.IsWindows() && includeGitDirectory &&
                    GitDirectoryPolicy.IsObjectFile(expected.Path, IsGitRoot));
                claimed = false;
            }
            catch (Exception failure)
            {
                try
                {
                    backup.MoveExclusive(name, name, dir);
                    claimed = false;
                }
                catch (Exception restore)
                {
                    throw new IOException($"Concurrent change at '{expected.Path}'. Original retained in '{backupName}/{name}'.",
                        new AggregateException(failure, restore));
                }
                throw;
            }
        }
        finally
        {
            if (ownBackup && !claimed)
                dir.RemoveEmptyDirectory(backupName);
        }
    }

    private static async Task CopyExactlyAsync(Stream from, Stream to, long remaining, CancellationToken ct)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            while (remaining > 0)
            {
                ct.ThrowIfCancellationRequested();
                int count = await from.ReadAsync(buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length)), ct).ConfigureAwait(false);
                if (count == 0)
                    throw new EndOfStreamException("File data ended before its advertised size.");
                await to.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                remaining -= count;
            }
            ct.ThrowIfCancellationRequested();
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}
