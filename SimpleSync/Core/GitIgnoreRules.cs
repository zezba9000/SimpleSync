using System;
using System.Collections.Generic;
using System.Text;

namespace SimpleSync.Core;

/// <summary>Rules from one .gitignore. The caller handles parent directories and other rule files.</summary>
internal sealed class GitIgnoreRules
{
    private readonly string _prefix;
    private readonly List<Rule> _rules = new();

    public GitIgnoreRules(string directory, string text)
    {
        _prefix = directory.Length == 0 ? "" : directory + "/";
        // Only a BOM at the start of the file is a signature.
        if (text.StartsWith('\uFEFF'))
            text = text[1..];
        foreach (Range range in text.AsSpan().Split('\n'))
        {
            var line = text.AsSpan(range);
            if (!line.IsEmpty && line[^1] == '\r')
                line = line[..^1];
            if (Parse(line) is { } rule)
                _rules.Add(rule);
        }
    }

    /// <returns>True to ignore this entry, false to include it, null if no rule applies.</returns>
    public bool? Match(string path, bool isDirectory)
    {
        if (_rules.Count == 0 || path.Length <= _prefix.Length ||
            !path.StartsWith(_prefix, StringComparison.Ordinal))
            return null;

        var relative = path.AsSpan(_prefix.Length);
        if (!Ascii.IsValid(relative))
            relative = ByteString(relative);
        int basename = relative.LastIndexOf('/') + 1;
        for (int i = _rules.Count - 1; i >= 0; --i)
        {
            var rule = _rules[i];
            if ((!rule.DirectoryOnly || isDirectory) &&
                Matches(rule.Pattern, relative[(rule.BasenameOnly ? basename : 0)..]))
                return rule.Ignore;
        }
        return null;
    }

    // Git's wildmatch operates on bytes: '?' consumes one UTF-8 byte, not one
    // UTF-16 code unit. A Latin-1 view keeps ordinary glob syntax readable.
    private static string ByteString(ReadOnlySpan<char> text) =>
        Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(text.ToString()));

    private enum Kind { Literal, Any, Set, Star, TreeStar, Directories }
    private readonly record struct Token(Kind Kind, char Value = default, bool[]? Set = null)
    {
        public bool Accepts(char c) => Kind switch
        {
            Kind.Literal => Value == c,
            Kind.Any => c != '/',
            Kind.Set => Set![c],
            _ => false
        };
        public bool Repeats => Kind is Kind.Star or Kind.TreeStar or Kind.Directories;
    }

    private sealed record Rule(Token[] Pattern, bool Ignore, bool DirectoryOnly, bool BasenameOnly);

    private static Rule? Parse(ReadOnlySpan<char> line)
    {
        if (line.IsEmpty || line[0] == '#')
            return null;
        int end = line.Length;
        while (end > 0 && line[end - 1] == ' ')
        {
            int escapes = 0;
            for (int i = end - 2; i >= 0 && line[i] == '\\'; --i)
                escapes++;
            if ((escapes & 1) != 0)
                break;
            end--;
        }
        bool ignore = line[0] != '!';
        int start = ignore ? 0 : 1;
        bool directoryOnly = end > start && line[end - 1] == '/';
        if (directoryOnly)
            end--;
        if (end <= start)
            return null;
        bool basenameOnly = !line[start..end].Contains('/');
        if (line[start] == '/')
            start++;
        if (start == end)
            return null;

        var source = line[start..end];
        string pattern = Ascii.IsValid(source) ? source.ToString() : ByteString(source);
        var tokens = new List<Token>();
        for (int i = 0; i < pattern.Length;)
        {
            char c = pattern[i++];
            switch (c)
            {
                case '*':
                    int first = i - 1;
                    while (i < pattern.Length && pattern[i] == '*')
                        i++;
                    if (i - first >= 2 && (first == 0 || pattern[first - 1] == '/') &&
                        (i == pattern.Length || pattern[i] == '/'))
                    {
                        // '**/' includes its slash and can match zero directories.
                        tokens.Add(new(i == pattern.Length ? Kind.TreeStar : Kind.Directories));
                        if (i < pattern.Length)
                            i++;
                    }
                    else
                        tokens.Add(new(Kind.Star));
                    break;
                case '?':
                    tokens.Add(new(Kind.Any));
                    break;
                case '[':
                    if (ReadSet(pattern, ref i) is not { } set)
                        return null;
                    tokens.Add(new(Kind.Set, Set: set));
                    break;
                case '\\':
                    if (i == pattern.Length)
                        return null;
                    tokens.Add(new(Kind.Literal, pattern[i++]));
                    break;
                default:
                    tokens.Add(new(Kind.Literal, c));
                    break;
            }
        }
        return new(tokens.ToArray(), ignore, directoryOnly, basenameOnly);
    }

    private static bool[]? ReadSet(string pattern, ref int i)
    {
        bool negate = i < pattern.Length && pattern[i] is '!' or '^';
        if (negate)
            i++;
        var set = new bool[256];
        bool first = true;
        char? previous = null;
        while (i < pattern.Length)
        {
            char c = pattern[i++];
            if (c == ']' && !first)
            {
                if (negate)
                    for (int b = 0; b < set.Length; b++)
                        set[b] = !set[b];
                set['/'] = false;
                return set;
            }
            first = false;
            if (c == '\\')
            {
                if (i == pattern.Length)
                    return null;
                c = pattern[i++];
            }
            else if (c == '-' && previous is { } lo && i < pattern.Length && pattern[i] != ']')
            {
                c = pattern[i++];
                if (c == '\\')
                {
                    if (i == pattern.Length)
                        return null;
                    c = pattern[i++];
                }
                for (int b = lo; b <= c; b++)
                    set[b] = true;
                previous = null;
                continue;
            }
            else if (c == '[' && i < pattern.Length && pattern[i] == ':')
            {
                int close = pattern.IndexOf(":]", i + 1, StringComparison.Ordinal);
                if (close < 0 || PosixClass(pattern[(i + 1)..close]) is not { } accepts)
                    return null;
                for (char b = '\0'; b < 128; b++)
                    set[b] |= accepts(b);
                i = close + 2;
                previous = null;
                continue;
            }
            set[c] = true;
            previous = c;
        }
        return null; // Unterminated bracket expression never matches.
    }

    private static Func<char, bool>? PosixClass(string name) => name switch
    {
        "alnum" => char.IsAsciiLetterOrDigit, "alpha" => char.IsAsciiLetter,
        "digit" => char.IsAsciiDigit, "xdigit" => char.IsAsciiHexDigit,
        "lower" => char.IsAsciiLetterLower, "upper" => char.IsAsciiLetterUpper,
        "blank" => c => c is ' ' or '\t', "space" => c => c == ' ' || c is >= '\t' and <= '\r',
        "cntrl" => c => c < 32 || c == 127, "print" => c => c is >= ' ' and <= '~',
        "graph" => c => c is >= '!' and <= '~',
        "punct" => c => c is >= '!' and <= '~' && !char.IsAsciiLetterOrDigit(c),
        _ => null
    };

    private static bool Matches(ReadOnlySpan<Token> pattern, ReadOnlySpan<char> path)
    {
        // Consume fixed ends first: literal paths, "*.ext" and "dir/**" need no table.
        while (!pattern.IsEmpty && !pattern[0].Repeats)
        {
            if (path.IsEmpty || !pattern[0].Accepts(path[0]))
                return false;
            pattern = pattern[1..];
            path = path[1..];
        }
        while (!pattern.IsEmpty && !pattern[^1].Repeats)
        {
            if (path.IsEmpty || !pattern[^1].Accepts(path[^1]))
                return false;
            pattern = pattern[..^1];
            path = path[..^1];
        }
        if (pattern.IsEmpty)
            return path.IsEmpty;
        if (pattern.Length == 1)
            return pattern[0].Kind switch
            {
                Kind.Star => !path.Contains('/'),
                Kind.Directories => path.IsEmpty || path[^1] == '/',
                _ => true // TreeStar
            };

        // reachable[p] means the tokens processed so far match path[..p].
        // One row of dynamic programming; O(tokens * bytes), no backtracking/recursion.
        Span<bool> reachable = path.Length < 512 ? stackalloc bool[path.Length + 1] : new bool[path.Length + 1];
        reachable.Clear();
        reachable[0] = true;
        foreach (var token in pattern)
        {
            if (token.Kind is Kind.Star or Kind.TreeStar)
            {
                for (int p = 1; p < reachable.Length; p++)
                    reachable[p] |= reachable[p - 1] && (token.Kind == Kind.TreeStar || path[p - 1] != '/');
            }
            else if (token.Kind == Kind.Directories)
            {
                bool started = false;
                for (int p = 1; p < reachable.Length; p++)
                {
                    started |= reachable[p - 1];
                    reachable[p] |= started && path[p - 1] == '/';
                }
            }
            else
            {
                for (int p = path.Length; p > 0; p--)
                    reachable[p] = reachable[p - 1] && token.Accepts(path[p - 1]);
                reachable[0] = false;
            }
        }
        return reachable[^1];
    }
}
