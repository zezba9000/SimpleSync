using SimpleSync.Core;
using Xunit;

namespace SimpleSync.Tests;

public sealed class GitIgnoreRulesTests
{
    [Fact]
    public void ReadsBomCrLfCommentsAndLastMatchingRule()
    {
        var rules = new GitIgnoreRules("", "\uFEFF# comment\r\n\r\n*.log   \r\n!keep*.log\r\nkeep-old.log");
        Assert.Null(rules.Match("# comment", false));
        Assert.True(rules.Match("deep/debug.log", false));
        Assert.False(rules.Match("deep/keep1.log", false));
        Assert.True(rules.Match("keep-old.log", false));
        Assert.Null(rules.Match("debug.LOG", false));
    }

    [Fact]
    public void BareCarriageReturnInsidePatternDoesNotStartANewRule()
    {
        var rules = new GitIgnoreRules("", "prefix\r*.log\n");
        Assert.Null(rules.Match("example.log", false));
    }

    [Theory]
    [InlineData(@"\!important", "!important", true)]
    [InlineData(@"\#notes", "#notes", true)]
    [InlineData(@"hello\ world", "hello world", true)]
    [InlineData(@"end\   ", "end ", true)]
    [InlineData(@"end\   ", "end", null)]
    [InlineData(@"end\\ ", @"end\", true)]
    [InlineData(@"a\*b\?c\[d", "a*b?c[d", true)]
    [InlineData(" #literal", " #literal", true)]
    [InlineData("!example", "example", false)]
    public void PreservesEscapedLiterals(string pattern, string path, bool? expected) =>
        Assert.Equal(expected, new GitIgnoreRules("", pattern).Match(path, false));

    [Fact]
    public void OnlyMatchesDescendantsInScopeAndUsesRuleDirectoryAsAnchor()
    {
        var rules = new GitIgnoreRules("src/pkg", "/file\na/b\n!README\nbuild/");
        Assert.True(rules.Match("src/pkg/file", false));
        Assert.Null(rules.Match("src/pkg/other/file", false));
        Assert.True(rules.Match("src/pkg/a/b", false));
        Assert.Null(rules.Match("src/pkg/other/a/b", false));
        Assert.False(rules.Match("src/pkg/other/README", false));
        Assert.True(rules.Match("src/pkg/other/build", true));
        Assert.Null(rules.Match("src/pkg/build", false));
        Assert.Null(rules.Match("src/pkg/other/build/output", false)); // caller checks ancestors
        Assert.Null(rules.Match("src/pkgOther/README", false));
        Assert.Null(rules.Match("SRC/pkg/README", false));
        Assert.Null(new GitIgnoreRules("src/pkg", "*").Match("src/pkg", true));
    }

    [Fact]
    public void RootedDirectoryNegationOverridesMatchingDirectoryRuleOnly()
    {
        var rules = new GitIgnoreRules("", "cache/\n!/cache/");
        Assert.False(rules.Match("cache", true));
        Assert.True(rules.Match("sub/cache", true));
        Assert.Null(rules.Match("cache", false));
        Assert.Null(rules.Match("sub/cache", false));
    }

    [Theory]
    [InlineData("dir/*", "dir/.hidden", true)]
    [InlineData("dir/*", "dir/sub/file", null)]
    [InlineData("dir/?.c", "dir/x.c", true)]
    [InlineData("dir/?.c", "dir/xy.c", null)]
    [InlineData("**/file", "file", true)]
    [InlineData("**/file", "deep/sub/file", true)]
    [InlineData("a/**/b", "a/b", true)]
    [InlineData("a/**/b", "a/deep/sub/b", true)]
    [InlineData("a/**/b", "a/sub/otherb", null)]
    [InlineData("a/**", "a", null)]
    [InlineData("a/**", "a/x/y", true)]
    [InlineData("a/**/b*/**/c?", "a/bbb/c1", true)]
    [InlineData("a/**/b*/**/c?", "a/first/b/c/d/bc/x/y/c1", true)]
    [InlineData("a/**/b*/**/c?", "a/x/bb/y/c123", null)]
    [InlineData("ab**cd/x", "ab_cd/x", true)]
    [InlineData("ab**cd/x", "ab/cd/x", null)]
    [InlineData("a/[!0-9].txt", "a/k.txt", true)]
    [InlineData("a/[!0-9].txt", "a/2.txt", null)]
    [InlineData("a/[a-zA-Z][3-6]", "a/Q4", true)]
    [InlineData("a/[^q]", "a/q", null)]
    [InlineData("[]-]", "]", true)]
    [InlineData(@"[\]]", "]", true)]
    [InlineData("file[[:digit:]]", "file7", true)]
    [InlineData("file[[:digit:]]", "filex", null)]
    [InlineData("café/*.txt", "café/résumé.txt", true)]
    [InlineData("café/*.txt", "cafe\u0301/résumé.txt", null)]
    [InlineData("?.txt", "é.txt", null)]
    [InlineData("??.txt", "é.txt", true)]
    public void MatchesGitWildcards(string pattern, string path, bool? expected) =>
        Assert.Equal(expected, new GitIgnoreRules("", pattern).Match(path, false));

    [Theory]
    [InlineData("open[")]
    [InlineData("open[a-")]
    [InlineData("open[[:invalid:]]")]
    [InlineData("open\\")]
    public void MalformedRuleDoesNotThrowOrDisableOtherRules(string malformed)
    {
        var rules = new GitIgnoreRules("", $"*.tmp\n!{malformed}\n/");
        Assert.True(rules.Match("open.tmp", false));
        Assert.Null(rules.Match(malformed, false));
    }

    [Fact]
    public void ManyOverlappingStarsAndAlternativesDoNotBacktrack()
    {
        string prefix = string.Concat(Enumerable.Repeat("*a", 70));
        var rules = new GitIgnoreRules("", $"{prefix}*b*");
        Assert.Null(rules.Match(new string('a', 250), false));
        Assert.True(rules.Match(new string('a', 249) + 'b', false));
    }
}
