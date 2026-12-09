using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using GitEntry = SimpleSync.Core.GitDirectoryPolicy.Entry;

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

    private readonly MeshFilters _settings;
    private readonly GitEntry _rootPolicy;
    private readonly FrozenDictionary<string, Scope> _scopes;
    private readonly FrozenSet<string> _excludedEntries;

    internal MeshFilterSnapshot(MeshFilters settings, GitEntry rootPolicy, Dictionary<string, Scope> scopes, HashSet<string> excludedEntries)
    {
        _settings = settings;
        _rootPolicy = rootPolicy;
        _scopes = scopes.ToFrozenDictionary(StringComparer.Ordinal);
        _excludedEntries = excludedEntries.ToFrozenSet(StringComparer.Ordinal);
    }

    internal bool Excludes(string relativePath, bool isDirectory = false) => Excludes(relativePath, isDirectory, true);

    // A watcher callback must not use a cached Hidden attribute for the entry
    // itself: that very attribute may just have been cleared.
    internal bool ExcludesByName(string relativePath, bool isDirectory = false) => Excludes(relativePath, isDirectory, false);

    internal bool InsideGitDirectory(ReadOnlySpan<char> path)
    {
        if (!_settings.IncludeGitDirectory) return false;
        if (_rootPolicy == GitEntry.Root) return true;
        foreach (Range part in path.Split('/'))
            if (GitDirectoryPolicy.IsGitName(path[part])) return true;
        return false;
    }

    internal bool ReadsIgnoreFile(string path)
    {
        int slash = path.LastIndexOf('/');
        return !InsideGitDirectory(path) && (slash < 0 || !Excludes(path[..slash], isDirectory: true));
    }

    private bool Excludes(string relativePath, bool isDirectory, bool observed)
    {
        if (relativePath.Length == 0) return false; // The selected root is not an entry.
        _scopes.TryGetValue("", out Scope? scope);
        var git = _rootPolicy;
        for (int start = 0; ; )
        {
            int slash = relativePath.IndexOf('/', start);
            bool directory = slash >= 0 || isDirectory;
            if (_settings.IncludeGitDirectory)
            {
                var name = relativePath.AsSpan(start, (slash < 0 ? relativePath.Length : slash) - start);
                git = GitDirectoryPolicy.Child(git, name, directory);
                if (git == GitEntry.Excluded) return true;
            }
            string path = slash < 0 ? relativePath : relativePath[..slash];
            if ((observed && _excludedEntries.Contains(path)) || (git == GitEntry.Outside &&
                ((_settings.IgnoreHidden && relativePath[start] == '.') || scope?.Excludes(path, directory) == true)))
                return true;
            if (slash < 0) return false;
            if (_scopes.TryGetValue(path, out Scope? nested)) scope = nested;
            start = slash + 1;
        }
    }
}
