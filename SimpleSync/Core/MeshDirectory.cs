using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SimpleSync.Core;

// Hold the actual directory, not just a previously validated string. On Unix
// all namespace operations are *at the held descriptor. On Windows we use
// handle-relative names with OPEN_REPARSE_POINT and pin against directory moves.
internal sealed class MeshDirectory : IDisposable
{
    internal enum Kind { Missing, File, Directory, Other }
    internal readonly record struct Entry(string Name, Kind Kind, bool Hidden);
    private readonly SafeFileHandle _handle;
    private readonly string _path;
    private List<MeshDirectory>? _ancestors;

    private MeshDirectory(string path, SafeFileHandle handle) => (_path, _handle) = (path, handle);

    public void Dispose()
    {
        _handle.Dispose();
        if (_ancestors is not null)
            for (int i = _ancestors.Count - 1; i >= 0; i--)
                _ancestors[i].Dispose();
    }

    internal static MeshDirectory OpenRoot(string absolute)
    {
        string prefix = Path.GetPathRoot(absolute)!;
        var chain = new List<MeshDirectory>();
        try
        {
            MeshDirectory dir = OpenDirectory(null, prefix);
            foreach (string part in absolute[prefix.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                chain.Add(dir);
                dir = OpenDirectory(dir, part);
            }
            dir._ancestors = chain;
            return dir;
        }
        catch
        {
            foreach (MeshDirectory dir in chain)
                dir.Dispose();
            throw;
        }
    }

    internal MeshDirectory Descend(string relativeDirectory, bool create)
    {
        var chain = new List<MeshDirectory>();
        MeshDirectory dir = this;
        try
        {
            foreach (string part in relativeDirectory.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                if (dir != this)
                    chain.Add(dir);
                dir.CheckSpelling(part);
                if (create && dir.GetKind(part) == Kind.Missing)
                    dir.CreateChildDirectory(part);
                dir = OpenDirectory(dir, part);
            }
            if (dir == this)
                throw new ArgumentException("Expected a non-empty directory path.");
            dir._ancestors = chain;
            return dir;
        }
        catch
        {
            foreach (MeshDirectory ancestor in chain)
                ancestor.Dispose();
            throw;
        }
    }

    private static MeshDirectory OpenDirectory(MeshDirectory? parent, string name)
    {
        string path = parent is null ? name : Path.Combine(parent._path, name);
        SafeFileHandle handle = OperatingSystem.IsWindows()
            ? MeshWindows.OpenDirectory(parent?._handle, name)
            : UnixOpen(parent, name, DirectoryFlag | NoFollow | CloseOnExec);
        try
        {
            FileAttributes attrs = File.GetAttributes(handle);
            if ((attrs & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new IOException($"Not a plain mesh directory: {path}");
            return new(path, handle);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private void CreateChildDirectory(string name, bool exclusive = false)
    {
        // Never call Directory.CreateDirectory: it can recreate a lost mesh
        // root. These primitives create exactly one child of the held parent.
        if (OperatingSystem.IsWindows())
        {
            using SafeFileHandle h = MeshWindows.OpenDirectory(_handle, name, create: true, exclusive);
        }
        else if (mkdirat(Fd, name, exclusive ? 0x1C0u : 0x1FFu) < 0 && (exclusive || Marshal.GetLastPInvokeError() != 17))
            throw Error(name);
    }

    internal MeshDirectory CreateBackupDirectory(string name)
    {
        CreateChildDirectory(name, exclusive: true);
        return OpenDirectory(this, name);
    }

    internal void RemoveEmptyDirectory(string name)
    {
        if (OperatingSystem.IsWindows())
            MeshWindows.Unlink(_handle, name, directory: true);
        else if (unlinkat(Fd, name, OperatingSystem.IsMacOS() ? 0x80 : 0x200) < 0)
            throw Error(name);
    }

    internal void CheckSpelling(string name)
    {
        string key = name.Normalize();
        bool exact = false;
        foreach (string actual in Names())
        {
            if (actual == name)
                exact = true;
            else if (string.Equals(key, actual.Normalize(), StringComparison.OrdinalIgnoreCase))
                throw new IOException($"Ambiguous spelling '{actual}' / '{name}'.");
        }
        // An existing name absent from enumeration can also be an NTFS 8.3
        // alias, or an equivalence not covered by ordinal Unicode case folding.
        if (!exact && GetKind(name) != Kind.Missing)
            throw new IOException($"Mesh path is not a literal directory entry: {name}");
    }

    internal IEnumerable<string> Names()
    {
        if (OperatingSystem.IsWindows())
        {
            foreach (Entry entry in MeshWindows.Entries(_handle))
                yield return entry.Name;
            yield break;
        }

        // A new open description gets its own directory enumeration offset.
        using SafeFileHandle fd = UnixOpen(this, ".", DirectoryFlag | CloseOnExec);
        IntPtr stream = fdopendir((int)fd.DangerousGetHandle());
        if (stream == IntPtr.Zero)
            throw Error(_path);
        fd.SetHandleAsInvalid(); // closedir now owns the fd.
        try
        {
            while (true)
            {
                // readdir returns null on both EOF and error. libc does not
                // clear errno on EOF (.NET clears it before SetLastError calls).
                IntPtr entry = OperatingSystem.IsMacOS()
                    ? (RuntimeInformation.ProcessArchitecture == Architecture.X64 ? MacReadDir64(stream) : UnixReadDir(stream))
                    : (Environment.Is64BitProcess ? UnixReadDir(stream) : LinuxReadDir64(stream));
                if (entry == IntPtr.Zero)
                {
                    if (Marshal.GetLastPInvokeError() != 0)
                        throw Error(_path);
                    break;
                }
                int offset = OperatingSystem.IsMacOS() ? 21 : 19;
                IntPtr raw = entry + offset;
                int length = 0;
                while (Marshal.ReadByte(raw, length) != 0)
                    length++;
                byte[] bytes = new byte[length];
                Marshal.Copy(raw, bytes, 0, length);
                string name = s_utf8.GetString(bytes);
                if (name is not "." and not "..")
                    yield return name;
            }
        }
        finally { closedir(stream); }
    }

    internal Kind GetKind(string name)
    {
        if (OperatingSystem.IsWindows())
            return MeshWindows.Kind(_handle, name);
        return UnixKind(Fd, name, byHandle: false, out _);
    }

    internal IEnumerable<Entry> Entries()
    {
        if (OperatingSystem.IsWindows())
        {
            foreach (Entry entry in MeshWindows.Entries(_handle))
                yield return entry;
        }
        else
        {
            foreach (string name in Names())
            {
                Kind kind = UnixKind(Fd, name, byHandle: false, out bool hidden);
                yield return new(name, kind, hidden);
            }
        }
    }

    internal FileStream OpenFile(string name, bool create = false)
    {
        string path = Path.Combine(_path, name);
        SafeFileHandle handle = OperatingSystem.IsWindows()
            ? MeshWindows.OpenFile(_handle, name, create)
            : UnixOpen(this, name, NoFollow | CloseOnExec | NonBlock | (create ? CreateExclusive | 2 : 0));
        try
        {
            if (OperatingSystem.IsWindows()
                ? (File.GetAttributes(handle) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0
                : UnixKind((int)handle.DangerousGetHandle(), "", byHandle: true, out _) != Kind.File)
                throw new IOException($"Not a plain mesh file: {path}");
            return new FileStream(handle, create ? FileAccess.ReadWrite : FileAccess.Read, 65536, isAsync: OperatingSystem.IsWindows());
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal void MoveExclusive(string from, string to, MeshDirectory? target = null)
    {
        target ??= this;
        if (OperatingSystem.IsWindows())
            MeshWindows.MoveExclusive(_handle, from, target._handle, to);
        else if ((OperatingSystem.IsMacOS()
            ? renameatx_np(Fd, from, target.Fd, to, 4)
            : renameat2(Fd, from, target.Fd, to, 1)) < 0)
            throw Error($"{from} -> {to}");
    }

    // POSIX keeps a descriptor valid even after its directory has been moved.
    // Before publishing a snapshot/change verify that the path still names it.
    internal void VerifyBinding()
    {
        if (OperatingSystem.IsWindows())
            return; // Windows ancestor handles exclude renames and deletion.
        using MeshDirectory current = OpenRoot(_path);
        if (Identity(Fd) != Identity(current.Fd))
            throw new IOException($"Mesh directory changed during sync: {_path}");
    }

    private static (ulong, ulong) Identity(int fd)
    {
        Span<byte> data = stackalloc byte[256];
        if (OperatingSystem.IsMacOS())
        {
            if ((RuntimeInformation.ProcessArchitecture == Architecture.X64
                ? MacFStat64(fd, ref data[0]) : MacFStat(fd, ref data[0])) < 0)
                throw Error("fstat");
            return (BitConverter.ToUInt32(data), BitConverter.ToUInt64(data[8..]));
        }
        if (statx(fd, "", 0x1000, 0x7FF, ref data[0]) < 0)
            throw Error("statx");
        return (BitConverter.ToUInt64(data[136..]), BitConverter.ToUInt64(data[32..]));
    }

    internal void Unlink(string name, bool ignoreReadOnly = false)
    {
        if (OperatingSystem.IsWindows())
            MeshWindows.Unlink(_handle, name, directory: false, ignoreReadOnly);
        else if (unlinkat(Fd, name, 0) < 0 && Marshal.GetLastPInvokeError() != 2)
            throw Error(name);
    }

    // Darwin's stat64 ABI and Linux's architecture-independent statx ABI.
    // Do not treat FIFOs/devices as files. Darwin also supports UF_HIDDEN;
    // on Linux hidden names are a dot-prefix convention, not a file attribute.
    private static Kind UnixKind(int fd, string name, bool byHandle, out bool hidden)
    {
        Span<byte> data = stackalloc byte[256];
        hidden = false;
        int rc;
        if (OperatingSystem.IsMacOS())
        {
            bool intel = RuntimeInformation.ProcessArchitecture == Architecture.X64;
            rc = byHandle
                ? (intel ? MacFStat64(fd, ref data[0]) : MacFStat(fd, ref data[0]))
                : (intel ? MacStatAt64(fd, name, ref data[0], 0x20) : MacStatAt(fd, name, ref data[0], 0x20));
        }
        else
            rc = statx(fd, name, byHandle ? 0x1000 : 0x100, 1, ref data[0]);
        if (rc < 0)
        {
            if (!byHandle && Marshal.GetLastPInvokeError() == 2)
                return Kind.Missing;
            throw Error(name);
        }
        if (OperatingSystem.IsMacOS())
            hidden = (BitConverter.ToUInt32(data[116..]) & 0x8000) != 0; // st_flags & UF_HIDDEN
        int mode = BitConverter.ToUInt16(data[(OperatingSystem.IsMacOS() ? 4 : 28)..]);
        return (mode & 0xF000) switch { 0x8000 => Kind.File, 0x4000 => Kind.Directory, _ => Kind.Other };
    }

    private int Fd => (int)_handle.DangerousGetHandle();
    private static readonly UTF8Encoding s_utf8 = new(false, true);
    private static bool Arm => RuntimeInformation.ProcessArchitecture is Architecture.Arm or Architecture.Arm64;
    private static int DirectoryFlag => OperatingSystem.IsMacOS() ? 0x100000 : (Arm ? 0x4000 : 0x10000);
    private static int NoFollow => OperatingSystem.IsMacOS() ? 0x100 : (Arm ? 0x8000 : 0x20000);
    private static int CloseOnExec => OperatingSystem.IsMacOS() ? 0x1000000 : 0x80000;
    private static int NonBlock => OperatingSystem.IsMacOS() ? 4 : 0x800;
    private static int CreateExclusive => OperatingSystem.IsMacOS() ? 0xA00 : 0xC0;

    private static IOException Error(string path)
    {
        var err = new Win32Exception(Marshal.GetLastPInvokeError());
        return new IOException($"{path}: {err.Message}", err);
    }

    private static SafeFileHandle UnixOpen(MeshDirectory? parent, string name, int flags)
    {
        // Darwin arm64 passes variadic arguments on the stack, unlike fixed
        // arguments. Supply padding for openat's optional mode on that ABI.
        int fd = parent?.Fd ?? (OperatingSystem.IsMacOS() ? -2 : -100);
        int result = OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? MacOpenAt(fd, name, flags, 0, 0, 0, 0, 0, 0x180)
            : openat(fd, name, flags, 0x180);
        if (result < 0)
            throw Error(name);
        return new((IntPtr)result, ownsHandle: true);
    }

    [DllImport("libc", SetLastError = true)] private static extern int openat(int fd, string path, int flags, uint mode);
    [DllImport("libc", EntryPoint = "openat", SetLastError = true)] private static extern int MacOpenAt(int fd, string path, int flags, long p3, long p4, long p5, long p6, long p7, uint mode);
    [DllImport("libc", SetLastError = true)] private static extern int mkdirat(int fd, string path, uint mode);
    [DllImport("libc", SetLastError = true)] private static extern int unlinkat(int fd, string path, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int renameat2(int fd, string from, int destFd, string to, uint flags);
    [DllImport("libc", SetLastError = true)] private static extern int renameatx_np(int fd, string from, int destFd, string to, uint flags);
    [DllImport("libc", SetLastError = true)] private static extern int statx(int fd, string name, int flags, uint mask, ref byte data);
    [DllImport("libc", EntryPoint = "fstatat$INODE64", SetLastError = true)] private static extern int MacStatAt64(int fd, string name, ref byte data, int flags);
    [DllImport("libc", EntryPoint = "fstatat", SetLastError = true)] private static extern int MacStatAt(int fd, string name, ref byte data, int flags);
    [DllImport("libc", EntryPoint = "fstat$INODE64", SetLastError = true)] private static extern int MacFStat64(int fd, ref byte data);
    [DllImport("libc", EntryPoint = "fstat", SetLastError = true)] private static extern int MacFStat(int fd, ref byte data);
    [DllImport("libc", SetLastError = true)] private static extern IntPtr fdopendir(int fd);
    [DllImport("libc", SetLastError = true)] private static extern int closedir(IntPtr dir);
    [DllImport("libc", EntryPoint = "readdir64", SetLastError = true)] private static extern IntPtr LinuxReadDir64(IntPtr dir);
    [DllImport("libc", EntryPoint = "readdir$INODE64", SetLastError = true)] private static extern IntPtr MacReadDir64(IntPtr dir);
    [DllImport("libc", EntryPoint = "readdir", SetLastError = true)] private static extern IntPtr UnixReadDir(IntPtr dir);
}
