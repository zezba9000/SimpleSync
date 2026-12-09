using System;

namespace SimpleSync.Core;

// Follow gitrepository-layout(5), git-worktree(1) and the pack/reftable formats.
// Only enter known repository data. New Git caches or tool-specific files should
// not silently become mesh data just because they were created inside .git.
internal static class GitDirectoryPolicy
{
    internal enum Entry { Outside, Root, Refs, RefNames, Objects, Loose, Pack, Reftable, File, Excluded }

    internal static bool IsGitName(ReadOnlySpan<char> name) => name.Equals(".git", StringComparison.OrdinalIgnoreCase);

    internal static bool IsObjectFile(ReadOnlySpan<char> path, bool gitRoot)
    {
        var parent = gitRoot ? Entry.Root : Entry.Outside;
        foreach (Range part in path.Split('/'))
        {
            bool last = part.End.Value == path.Length;
            var entry = Child(parent, path[part], !last);
            if (last) return parent is Entry.Loose or Entry.Pack && entry == Entry.File;
            parent = entry;
        }
        return false;
    }

    internal static Entry Child(Entry parent, ReadOnlySpan<char> name, bool directory)
    {
        switch (parent)
        {
            case Entry.Outside:
                // A gitfile points into this machine's submodule/worktree storage.
                if (IsGitName(name)) return directory ? Entry.Root : Entry.Excluded;
                // Project controls, not user-wide .gitconfig/.git-credentials or
                // an arbitrary .git* file. Nested .gitignore and .gitattributes count.
                if (!directory && name is ".gitignore" or ".gitattributes" or ".gitmodules" or ".mailmap" or
                    ".git-blame-ignore-revs" or ".lfsconfig" or ".gitkeep" or ".git_archival.txt" or ".gitreview")
                    return Entry.File;
                return Entry.Outside;
            case Entry.Root:
                if (!directory) return name is "HEAD" or "packed-refs" or "shallow" ? Entry.File : Entry.Excluded;
                return name switch
                {
                    "objects" => Entry.Objects,
                    "refs" => Entry.Refs,
                    "reftable" => Entry.Reftable,
                    _ => Entry.Excluded
                };
            case Entry.Objects:
                if (directory && name.SequenceEqual("pack")) return Entry.Pack;
                return directory && name.Length == 2 && IsHex(name) ? Entry.Loose : Entry.Excluded;
            case Entry.Loose:
                // SHA-1 or SHA-256, minus the two hex digits in the fanout directory.
                return !directory && name.Length is 38 or 62 && IsHex(name) ? Entry.File : Entry.Excluded;
            case Entry.Pack:
                if (!directory && name.StartsWith("pack-", StringComparison.Ordinal))
                {
                    int dot = name.IndexOf('.');
                    if (dot is 45 or 69 && IsHex(name[5..dot]) && name[dot..] is ".pack" or ".idx" or ".mtimes")
                        return Entry.File; // .mtimes preserves cruft-pack retention.
                }
                return Entry.Excluded;
            case Entry.Refs:
                if (name is "bisect" or "rewritten" or "worktree") return Entry.Excluded;
                goto case Entry.RefNames;
            case Entry.RefNames:
                // Validate components, not guessed "temp" suffixes: e.g. release.tmp
                // is a perfectly valid branch. Git lock files cannot be ref names.
                if (name.IsEmpty || name[0] == '.' || name[^1] == '.' ||
                    name.EndsWith(".lock", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("..", StringComparison.Ordinal) || name.Contains("@{", StringComparison.Ordinal) ||
                    name.IndexOfAny(" ~^:?*[\\") >= 0)
                    return Entry.Excluded;
                foreach (char c in name)
                    if (char.IsControl(c)) return Entry.Excluded;
                return directory ? Entry.RefNames : Entry.File;
            case Entry.Reftable:
                // tables.list can reference both ref and log tables; copying only
                // .ref files would leave a broken stack. Writer temporaries have no such suffix.
                return !directory && (name.SequenceEqual("tables.list") || name.EndsWith(".ref", StringComparison.Ordinal) ||
                    name.EndsWith(".log", StringComparison.Ordinal)) ? Entry.File : Entry.Excluded;
            default:
                return Entry.Excluded;
        }
    }

    private static bool IsHex(ReadOnlySpan<char> value) => !value.ContainsAnyExcept("0123456789abcdef");
}
