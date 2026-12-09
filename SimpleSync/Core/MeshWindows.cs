using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SimpleSync.Core;

// Win32 path-based calls have no equivalent of openat. Use the NT handle-
// relative primitives for individual components, including renames. No call
// here requests reparsing through an untrusted intermediate component.
internal static class MeshWindows
{
    private const uint OpenReparsePoint = 0x00200000;
    private const FileShare All = FileShare.Read | FileShare.Write | FileShare.Delete;
    private const uint ReadDirectory = 0x81;
    private const uint DirectoryFile = 1;
    private const uint NonDirectoryFile = 0x40;
    private const int NoSuchFile = unchecked((int)0xC000000F);
    private const int NameNotFound = unchecked((int)0xC0000034);

    internal static SafeFileHandle OpenDirectory(SafeFileHandle? parent, string name, bool create = false, bool exclusive = false)
    {
        if (parent is not null)
            return Open(parent, name, ReadDirectory, FileShare.ReadWrite, create ? (exclusive ? 2u : 3u) : 1u, DirectoryFile)!;
        SafeFileHandle root = CreateFileW(name, ReadDirectory, FileShare.ReadWrite, IntPtr.Zero, 3,
            OpenReparsePoint | 0x02000000, IntPtr.Zero);
        if (!root.IsInvalid)
            return root;
        var ex = new Win32Exception(Marshal.GetLastPInvokeError());
        root.Dispose();
        throw new IOException($"{name}: {ex.Message}", ex);
    }

    internal static SafeFileHandle OpenFile(SafeFileHandle dir, string name, bool create) =>
        Open(dir, name, create ? 0xC0000000 : 0x80000000,
            create ? FileShare.None : FileShare.Read | FileShare.Delete, create ? 2u : 1u, NonDirectoryFile, async: true)!;

    internal static MeshDirectory.Kind Kind(SafeFileHandle dir, string name)
    {
        using SafeFileHandle? h = Open(dir, name, 0x80, All, 1, 0, allowMissing: true);
        if (h is null)
            return MeshDirectory.Kind.Missing;
        return EntryKind(File.GetAttributes(h));
    }

    private static MeshDirectory.Kind EntryKind(FileAttributes attrs)
    {
        if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            return MeshDirectory.Kind.Other;
        return (attrs & FileAttributes.Directory) != 0 ? MeshDirectory.Kind.Directory : MeshDirectory.Kind.File;
    }

    internal static IEnumerable<MeshDirectory.Entry> Entries(SafeFileHandle dir)
    {
        const int size = 16384;
        IntPtr buf = Marshal.AllocHGlobal(size);
        try
        {
            bool restart = true;
            while (GetFileInformationByHandleEx(dir, restart ? 15 : 14, buf, size))
            {
                restart = false;
                int offset = 0;
                while (true)
                {
                    // FILE_FULL_DIR_INFO: names are counted UTF-16, not NUL terminated.
                    IntPtr row = buf + offset;
                    int next = Marshal.ReadInt32(row);
                    string name = Marshal.PtrToStringUni(row + 68, Marshal.ReadInt32(row, 60) / 2)!;
                    if (name is not "." and not "..")
                    {
                        FileAttributes attrs = (FileAttributes)Marshal.ReadInt32(row, 56);
                        yield return new(name, EntryKind(attrs), (attrs & FileAttributes.Hidden) != 0);
                    }
                    if (next == 0) break;
                    offset += next;
                }
            }
            int error = Marshal.GetLastPInvokeError();
            if (error is not 18 and not 2) // NO_MORE_FILES, FILE_NOT_FOUND
                throw new IOException(new Win32Exception(error).Message);
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    internal static void MoveExclusive(SafeFileHandle dir, string from, SafeFileHandle target, string to)
    {
        using SafeFileHandle h = Open(dir, from, 0x10000, All, 1, 0)!; // DELETE
        int names = 2 * IntPtr.Size + 4;
        int size = names + 2 * to.Length;
        IntPtr buf = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.WriteIntPtr(buf, IntPtr.Zero); // ReplaceIfExists = FALSE
            Marshal.WriteIntPtr(buf, IntPtr.Size, target.DangerousGetHandle());
            Marshal.WriteInt32(buf, 2 * IntPtr.Size, to.Length * 2);
            Marshal.Copy(to.ToCharArray(), 0, buf + names, to.Length);
            ThrowStatus(NtSetInformationFile(h, out _, buf, size, 10), from);
            GC.KeepAlive(target);
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    internal static void Unlink(SafeFileHandle dir, string name, bool directory, bool ignoreReadOnly = false)
    {
        using SafeFileHandle? h = Open(dir, name, 0x10000, All, 1,
            directory ? DirectoryFile : NonDirectoryFile, allowMissing: !directory);
        if (h is null) return;
        // FileDispositionInfoEx can unlink a read-only Git object without
        // changing attributes on other hard links to the same object.
        int delete = 1; // FileDispositionInfo
        if (SetFileInformationByHandle(h, 4, ref delete, sizeof(int))) return;
        int error = Marshal.GetLastPInvokeError();
        if (ignoreReadOnly && error == 5) // ERROR_ACCESS_DENIED
        {
            delete = 0x11; // DELETE | IGNORE_READONLY_ATTRIBUTE
            if (SetFileInformationByHandle(h, 21, ref delete, sizeof(int))) return;
            error = Marshal.GetLastPInvokeError();
        }
        throw new IOException($"{name}: {new Win32Exception(error).Message}");
    }

    private static SafeFileHandle? Open(SafeFileHandle parent, string name, uint access, FileShare share,
        uint disposition, uint options, bool allowMissing = false, bool async = false)
    {
        // Marshal a counted, one-component UNICODE_STRING. No environment or
        // current directory is involved.
        IntPtr chars = Marshal.StringToHGlobalUni(name);
        IntPtr counted = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
        try
        {
            ushort length = checked((ushort)(name.Length * 2));
            Marshal.StructureToPtr(new UnicodeString(length, length, chars), counted, false);
            var attr = new ObjectAttributes
            {
                Length = Marshal.SizeOf<ObjectAttributes>(), Root = parent.DangerousGetHandle(),
                Name = counted, Attributes = 0x1040 // OBJ_CASE_INSENSITIVE | OBJ_DONT_REPARSE
            };
            if (!async)
            {
                access |= 0x100000; // SYNCHRONIZE
                options |= 0x20; // FILE_SYNCHRONOUS_IO_NONALERT
            }
            int status = NtCreateFile(out SafeFileHandle h, access, ref attr, out _, IntPtr.Zero,
                0, share, disposition, options | OpenReparsePoint, IntPtr.Zero, 0);
            GC.KeepAlive(parent);
            if (status >= 0) return h;
            h.Dispose();
            if (allowMissing && status is NoSuchFile or NameNotFound) return null;
            ThrowStatus(status, name);
            return null;
        }
        finally { Marshal.FreeHGlobal(counted); Marshal.FreeHGlobal(chars); }
    }

    private static void ThrowStatus(int status, string name)
    {
        if (status >= 0) return;
        var error = new Win32Exception((int)RtlNtStatusToDosError(status));
        throw new IOException($"{name}: {error.Message}", error);
    }

    [StructLayout(LayoutKind.Sequential)] private readonly record struct UnicodeString(ushort Length, ushort Maximum, IntPtr Data);
    [StructLayout(LayoutKind.Sequential)] private struct ObjectAttributes
    {
        public int Length;
        public IntPtr Root, Name;
        public uint Attributes;
        public IntPtr Descriptor, Security;
    }
    [StructLayout(LayoutKind.Sequential)] private struct IoStatus { public IntPtr Status, Information; }

    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32", SetLastError = true)] private static extern bool SetFileInformationByHandle(SafeFileHandle h, int kind, ref int buf, int size);
    [DllImport("kernel32", SetLastError = true)] private static extern bool GetFileInformationByHandleEx(SafeFileHandle h, int kind, IntPtr buf, int size);
    [DllImport("ntdll")] private static extern uint RtlNtStatusToDosError(int status);
    [DllImport("ntdll")] private static extern int NtCreateFile(out SafeFileHandle h, uint access, ref ObjectAttributes attrs, out IoStatus io,
        IntPtr size, uint attributes, FileShare share, uint disposition, uint options, IntPtr extra, uint extraSize);
    [DllImport("ntdll")] private static extern int NtSetInformationFile(SafeFileHandle h, out IoStatus io, IntPtr buf, int size, int kind);
}
