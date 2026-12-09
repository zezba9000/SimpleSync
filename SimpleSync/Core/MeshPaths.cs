using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace SimpleSync.Core;

internal static class MeshPaths
{
    private const string TempPrefix = ".simplesync-";
    private static readonly UTF8Encoding s_utf8 = new(false, true);

    internal static string TempName() => TempPrefix + Guid.NewGuid().ToString("N") + ".tmp";

    internal static string BackupName() => TempPrefix + Guid.NewGuid().ToString("N") + ".bak";
    internal static bool IsBackup(string name) => IsReserved(name, ".bak");
    internal static bool IsInternal(string name) => IsReserved(name, ".tmp");
    private static bool IsReserved(string name, string suffix) =>
        name.Length == TempPrefix.Length + 32 + suffix.Length &&
        name.StartsWith(TempPrefix, StringComparison.OrdinalIgnoreCase) &&
        name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) &&
        Guid.TryParseExact(name.AsSpan(TempPrefix.Length, 32), "N", out _);

    internal static void Validate(FileEntry? entry)
    {
        if (entry is null || entry.Size < 0 || entry.LastWriteUtc.Kind != DateTimeKind.Utc)
            throw new InvalidDataException("Invalid file length or non-UTC file timestamp.");
        Validate(entry.Path);
    }

    internal static void Validate(string? path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > 4096)
            throw new InvalidDataException("Empty or overlong mesh path.");
        foreach (string part in path.Split('/'))
            ValidateComponent(part);
    }

    internal static void ValidateComponent(string part)
    {
        // Use the portable intersection even on Unix. In particular '\\' is not
        // a second accepted wire separator, and ':' must never open an NTFS stream.
        if (part.Length is 0 or > 255 || part[^1] is ' ' or '.' ||
            part.IndexOfAny(['\\', '/', ':', '*', '?', '"', '<', '>', '|']) >= 0 ||
            IsInternal(part) || IsBackup(part))
            throw new InvalidDataException($"Unsafe mesh path component: '{part}'.");

        foreach (char c in part)
        {
            if (char.IsControl(c))
                throw new InvalidDataException("Control character in mesh path.");
        }

        try
        {
            if (s_utf8.GetByteCount(part) > 255)
                throw new InvalidDataException("Mesh filename exceeds 255 UTF-8 bytes.");
        }
        catch (EncoderFallbackException ex)
        {
            throw new InvalidDataException("Malformed Unicode in mesh path.", ex);
        }

        int dot = part.IndexOf('.');
        string stem = (dot < 0 ? part : part[..dot]).TrimEnd(' ').ToUpperInvariant();
        if (stem is "CON" or "NUL" or "AUX" or "PRN" or "CONIN$" or "CONOUT$" or "CLOCK$" ||
            (stem.Length == 4 && (stem[..3] is "COM" or "LPT") && "0123456789¹²³".Contains(stem[3])))
            throw new InvalidDataException($"Reserved mesh filename: '{part}'.");
    }

    // Ordinal spellings remain the wire identity. Don't silently collapse
    // names just because one peer's filesystem happens to alias them.
    internal sealed class NameTree
    {
        private readonly Dictionary<string, NameTree> _children = new(StringComparer.OrdinalIgnoreCase);
        private string? _spelling;
        private bool _directory;

        internal void Add(string path, bool directory)
        {
            NameTree node = this;
            string[] parts = path.Split('/');
            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i];
                string key = part.Normalize();
                bool dir = i != parts.Length - 1 || directory;
                if (!node._children.TryGetValue(key, out NameTree? next))
                {
                    next = new() { _spelling = part, _directory = dir };
                    node._children.Add(key, next);
                }
                else if (next._spelling != part || next._directory != dir)
                {
                    throw new InvalidDataException($"Ambiguous name or file/directory conflict: '{path}'.");
                }
                node = next;
            }
        }
    }
}
