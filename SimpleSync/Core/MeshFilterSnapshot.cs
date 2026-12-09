using System;
using System.Collections.Frozen;
using System.Collections.Generic;

namespace SimpleSync.Core;

// A round answers questions about other replicas' paths from exactly the rules
// and attributes used for its own inventory. Never consult the live filesystem.
internal sealed class MeshFilterSnapshot
{
    internal sealed class Scope(Scope? parent, GitIgnoreRules rules)
    {
        private readonly Scope? _parent = parent;
        private readonly GitIgnoreRules _rules = rules;

        internal bool Excludes(string path, bool isDirectory)
        {
            for (Scope? scope = this; scope != null; scope = scope._parent)
                if (scope._rules.Match(path, isDirectory) is bool result)
                    return result;
            return false;
        }
    }

    private readonly bool _ignoreHidden;
    private readonly FrozenDictionary<string, Scope> _scopes;
    private readonly FrozenSet<string> _excludedEntries;

    internal MeshFilterSnapshot(bool ignoreHidden, Dictionary<string, Scope> scopes, HashSet<string> excludedEntries)
    {
        _ignoreHidden = ignoreHidden;
        _scopes = scopes.ToFrozenDictionary(StringComparer.Ordinal);
        _excludedEntries = excludedEntries.ToFrozenSet(StringComparer.Ordinal);
    }

    internal bool Excludes(string relativePath, bool isDirectory = false) => Excludes(relativePath, isDirectory, true);

    // A watcher callback must not use a cached Hidden attribute for the entry
    // itself: that very attribute may just have been cleared.
    internal bool ExcludesByName(string relativePath, bool isDirectory = false) => Excludes(relativePath, isDirectory, false);

    private bool Excludes(string relativePath, bool isDirectory, bool observed)
    {
        if (relativePath.Length == 0) return false; // The selected root is not an entry.
        _scopes.TryGetValue("", out Scope? scope);
        for (int start = 0; ; )
        {
            if (_ignoreHidden && relativePath[start] == '.') return true;
            int slash = relativePath.IndexOf('/', start);
            string path = slash < 0 ? relativePath : relativePath[..slash];
            if ((observed && _excludedEntries.Contains(path)) || scope?.Excludes(path, slash >= 0 || isDirectory) == true)
                return true;
            if (slash < 0) return false;
            if (_scopes.TryGetValue(path, out Scope? nested)) scope = nested;
            start = slash + 1;
        }
    }
}
