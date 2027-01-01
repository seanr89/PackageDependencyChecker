using DepAnalyzer.Api.Models;
using DepAnalyzer.Api.Services.Updates;

namespace DepAnalyzer.Tests.Updates;

public sealed class ManifestDiffBuilderTests
{
    [Fact]
    public void BuildDiff_IdenticalContent_ReturnsNull()
    {
        var diff = ManifestDiffBuilder.BuildDiff("package.json", Ecosystem.Npm, "{\n  \"a\": 1\n}\n", "{\n  \"a\": 1\n}\n");
        Assert.Null(diff);
    }

    [Fact]
    public void BuildDiff_CrlfVsLfOnly_ReturnsNull()
    {
        var diff = ManifestDiffBuilder.BuildDiff("package.json", Ecosystem.Npm, "{\r\n  \"a\": 1\r\n}\r\n", "{\n  \"a\": 1\n}\n");
        Assert.Null(diff);
    }

    [Fact]
    public void BuildDiff_SingleLineReplacement_ProducesUnifiedDiffWithContextAndCounts()
    {
        const string original = """
            {
              "name": "demo",
              "version": "1.0.0",
              "dependencies": {
                "lodash": "^4.17.20"
              },
              "private": true
            }
            """;

        const string updated = """
            {
              "name": "demo",
              "version": "1.0.0",
              "dependencies": {
                "lodash": "^4.17.21"
              },
              "private": true
            }
            """;

        var diff = ManifestDiffBuilder.BuildDiff("web/package.json", Ecosystem.Npm, original, updated);
        Assert.NotNull(diff);
        Assert.Equal("web/package.json", diff.FilePath);
        Assert.Equal(Ecosystem.Npm, diff.Ecosystem);
        Assert.Equal(1, diff.Additions);
        Assert.Equal(1, diff.Deletions);
        Assert.Contains("--- a/web/package.json", diff.UnifiedDiff);
        Assert.Contains("+++ b/web/package.json", diff.UnifiedDiff);
        Assert.Contains("@@ -2,7 +2,7 @@", diff.UnifiedDiff);
        Assert.Contains("-\"lodash\": \"^4.17.20\"", diff.UnifiedDiff.Replace("    ", ""));

        var removed = Assert.Single(diff.Lines, l => l.Kind == DiffLineKind.Removed);
        Assert.Equal(5, removed.OldLineNumber);
        Assert.Null(removed.NewLineNumber);

        var added = Assert.Single(diff.Lines, l => l.Kind == DiffLineKind.Added);
        Assert.Null(added.OldLineNumber);
        Assert.Equal(5, added.NewLineNumber);
    }

    [Fact]
    public void BuildDiff_DistantChanges_ProducesMultipleHunks()
    {
        var oldLines = Enumerable.Range(1, 20).Select(i => $"line {i}").ToArray();
        var newLines = oldLines.ToArray();
        newLines[1] = "line 2 updated";
        newLines[18] = "line 19 updated";

        var diff = ManifestDiffBuilder.BuildDiff(
            "Api.csproj",
            Ecosystem.NuGet,
            string.Join('\n', oldLines),
            string.Join('\n', newLines),
            contextLines: 2);

        Assert.NotNull(diff);
        Assert.Equal(2, diff.Additions);
        Assert.Equal(2, diff.Deletions);
        var hunkHeaders = diff.UnifiedDiff.Split('\n').Where(l => l.StartsWith("@@ ", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, hunkHeaders.Count);
    }

    [Fact]
    public void BuildDiff_AdditionsOnly_CountsOnlyAdditions()
    {
        const string original = "a\nb\n";
        const string updated = "a\nb\nc\nd\n";

        var diff = ManifestDiffBuilder.BuildDiff("Dockerfile", Ecosystem.Docker, original, updated);
        Assert.NotNull(diff);
        Assert.Equal(2, diff.Additions);
        Assert.Equal(0, diff.Deletions);
    }

    [Fact]
    public void BuildDiff_DeletionsOnly_CountsOnlyDeletions()
    {
        const string original = "a\nb\nc\n";
        const string updated = "a\n";

        var diff = ManifestDiffBuilder.BuildDiff("Dockerfile", Ecosystem.Docker, original, updated);
        Assert.NotNull(diff);
        Assert.Equal(0, diff.Additions);
        Assert.Equal(2, diff.Deletions);
    }
}
