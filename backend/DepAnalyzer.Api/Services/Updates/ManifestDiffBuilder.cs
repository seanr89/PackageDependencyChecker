using System.Text;
using DepAnalyzer.Api.Models;

namespace DepAnalyzer.Api.Services.Updates;

public static class ManifestDiffBuilder
{
    private const int DefaultContextLines = 3;
    private const int MaxMiddleRegionLines = 2000;

    public static ManifestFileDiff? BuildDiff(
        string relativeFilePath,
        Ecosystem ecosystem,
        string originalContent,
        string updatedContent,
        int contextLines = DefaultContextLines)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativeFilePath);
        ArgumentNullException.ThrowIfNull(originalContent);
        ArgumentNullException.ThrowIfNull(updatedContent);

        var normalizedOld = NormalizeNewlines(originalContent);
        var normalizedNew = NormalizeNewlines(updatedContent);

        if (string.Equals(normalizedOld, normalizedNew, StringComparison.Ordinal))
        {
            return null;
        }

        var oldLines = SplitLines(normalizedOld);
        var newLines = SplitLines(normalizedNew);

        var rawOps = ComputeEditScript(oldLines, newLines);
        var hunks = GroupIntoHunks(rawOps, Math.Max(0, contextLines));
        if (hunks.Count == 0)
        {
            return null;
        }

        var normalizedPath = relativeFilePath.Replace('\\', '/');
        var unifiedBuilder = new StringBuilder();
        unifiedBuilder.Append("--- a/").Append(normalizedPath).Append('\n');
        unifiedBuilder.Append("+++ b/").Append(normalizedPath).Append('\n');

        var diffLines = new List<DiffLine>();
        var additions = 0;
        var deletions = 0;

        foreach (var hunk in hunks)
        {
            var oldStart = hunk[0].OldLineNumber ?? FindFirstLineNumber(hunk, isOld: true);
            var newStart = hunk[0].NewLineNumber ?? FindFirstLineNumber(hunk, isOld: false);
            var oldCount = hunk.Count(op => op.Kind != DiffLineKind.Added);
            var newCount = hunk.Count(op => op.Kind != DiffLineKind.Removed);

            if (oldCount == 0 && oldStart > 0)
            {
                oldStart -= 1;
            }

            if (newCount == 0 && newStart > 0)
            {
                newStart -= 1;
            }

            unifiedBuilder
                .Append("@@ -")
                .Append(oldStart)
                .Append(',')
                .Append(oldCount)
                .Append(" +")
                .Append(newStart)
                .Append(',')
                .Append(newCount)
                .Append(" @@\n");

            foreach (var op in hunk)
            {
                diffLines.Add(op);
                var prefix = op.Kind switch
                {
                    DiffLineKind.Added => '+',
                    DiffLineKind.Removed => '-',
                    _ => ' '
                };

                if (op.Kind == DiffLineKind.Added)
                {
                    additions++;
                }
                else if (op.Kind == DiffLineKind.Removed)
                {
                    deletions++;
                }

                unifiedBuilder.Append(prefix).Append(op.Content).Append('\n');
            }
        }

        return new ManifestFileDiff(
            FilePath: normalizedPath,
            Ecosystem: ecosystem,
            UnifiedDiff: unifiedBuilder.ToString().TrimEnd('\n'),
            Lines: diffLines,
            Additions: additions,
            Deletions: deletions);
    }

    private static string NormalizeNewlines(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');

    private static string[] SplitLines(string normalized)
    {
        if (normalized.Length == 0)
        {
            return [];
        }

        // Ignore a single trailing newline so we don't invent a phantom blank line at EOF.
        var trimmed = normalized.EndsWith('\n')
            ? normalized[..^1]
            : normalized;

        return trimmed.Length == 0 ? [] : trimmed.Split('\n');
    }

    private static List<DiffLine> ComputeEditScript(string[] oldLines, string[] newLines)
    {
        var prefix = 0;
        var maxPrefix = Math.Min(oldLines.Length, newLines.Length);
        while (prefix < maxPrefix && string.Equals(oldLines[prefix], newLines[prefix], StringComparison.Ordinal))
        {
            prefix++;
        }

        var oldEnd = oldLines.Length;
        var newEnd = newLines.Length;
        while (oldEnd > prefix && newEnd > prefix &&
               string.Equals(oldLines[oldEnd - 1], newLines[newEnd - 1], StringComparison.Ordinal))
        {
            oldEnd--;
            newEnd--;
        }

        var ops = new List<DiffLine>(oldLines.Length + newLines.Length - prefix);

        for (var i = 0; i < prefix; i++)
        {
            ops.Add(new DiffLine(DiffLineKind.Context, i + 1, i + 1, oldLines[i]));
        }

        var oldMidLen = oldEnd - prefix;
        var newMidLen = newEnd - prefix;

        if (oldMidLen == 0)
        {
            for (var j = 0; j < newMidLen; j++)
            {
                ops.Add(new DiffLine(DiffLineKind.Added, null, prefix + j + 1, newLines[prefix + j]));
            }
        }
        else if (newMidLen == 0)
        {
            for (var i = 0; i < oldMidLen; i++)
            {
                ops.Add(new DiffLine(DiffLineKind.Removed, prefix + i + 1, null, oldLines[prefix + i]));
            }
        }
        else if (oldMidLen > MaxMiddleRegionLines || newMidLen > MaxMiddleRegionLines)
        {
            // Bound memory for extraordinarily large middle regions.
            for (var i = 0; i < oldMidLen; i++)
            {
                ops.Add(new DiffLine(DiffLineKind.Removed, prefix + i + 1, null, oldLines[prefix + i]));
            }

            for (var j = 0; j < newMidLen; j++)
            {
                ops.Add(new DiffLine(DiffLineKind.Added, null, prefix + j + 1, newLines[prefix + j]));
            }
        }
        else
        {
            ComputeLcsDiff(oldLines, newLines, prefix, oldMidLen, newMidLen, ops);
        }

        var suffixCount = oldLines.Length - oldEnd;
        for (var k = 0; k < suffixCount; k++)
        {
            ops.Add(new DiffLine(
                DiffLineKind.Context,
                oldEnd + k + 1,
                newEnd + k + 1,
                oldLines[oldEnd + k]));
        }

        return ops;
    }

    private static void ComputeLcsDiff(
        string[] oldLines,
        string[] newLines,
        int offset,
        int oldLen,
        int newLen,
        List<DiffLine> ops)
    {
        var dp = new int[oldLen + 1, newLen + 1];

        for (var i = oldLen - 1; i >= 0; i--)
        {
            for (var j = newLen - 1; j >= 0; j--)
            {
                if (string.Equals(oldLines[offset + i], newLines[offset + j], StringComparison.Ordinal))
                {
                    dp[i, j] = dp[i + 1, j + 1] + 1;
                }
                else
                {
                    dp[i, j] = Math.Max(dp[i + 1, j], dp[i, j + 1]);
                }
            }
        }

        var oi = 0;
        var ni = 0;
        while (oi < oldLen && ni < newLen)
        {
            if (string.Equals(oldLines[offset + oi], newLines[offset + ni], StringComparison.Ordinal))
            {
                ops.Add(new DiffLine(
                    DiffLineKind.Context,
                    offset + oi + 1,
                    offset + ni + 1,
                    oldLines[offset + oi]));
                oi++;
                ni++;
            }
            else if (dp[oi + 1, ni] >= dp[oi, ni + 1])
            {
                ops.Add(new DiffLine(
                    DiffLineKind.Removed,
                    offset + oi + 1,
                    null,
                    oldLines[offset + oi]));
                oi++;
            }
            else
            {
                ops.Add(new DiffLine(
                    DiffLineKind.Added,
                    null,
                    offset + ni + 1,
                    newLines[offset + ni]));
                ni++;
            }
        }

        while (oi < oldLen)
        {
            ops.Add(new DiffLine(
                DiffLineKind.Removed,
                offset + oi + 1,
                null,
                oldLines[offset + oi]));
            oi++;
        }

        while (ni < newLen)
        {
            ops.Add(new DiffLine(
                DiffLineKind.Added,
                null,
                offset + ni + 1,
                newLines[offset + ni]));
            ni++;
        }
    }

    private static List<List<DiffLine>> GroupIntoHunks(List<DiffLine> ops, int contextLines)
    {
        var changedIndices = new List<int>();
        for (var i = 0; i < ops.Count; i++)
        {
            if (ops[i].Kind != DiffLineKind.Context)
            {
                changedIndices.Add(i);
            }
        }

        if (changedIndices.Count == 0)
        {
            return [];
        }

        var hunks = new List<List<DiffLine>>();
        var rangeStart = Math.Max(0, changedIndices[0] - contextLines);
        var rangeEnd = Math.Min(ops.Count - 1, changedIndices[0] + contextLines);

        for (var idx = 1; idx < changedIndices.Count; idx++)
        {
            var nextStart = Math.Max(0, changedIndices[idx] - contextLines);
            var nextEnd = Math.Min(ops.Count - 1, changedIndices[idx] + contextLines);

            if (nextStart <= rangeEnd + 1)
            {
                rangeEnd = Math.Max(rangeEnd, nextEnd);
            }
            else
            {
                hunks.Add(ops.GetRange(rangeStart, rangeEnd - rangeStart + 1));
                rangeStart = nextStart;
                rangeEnd = nextEnd;
            }
        }

        hunks.Add(ops.GetRange(rangeStart, rangeEnd - rangeStart + 1));
        return hunks;
    }

    private static int FindFirstLineNumber(List<DiffLine> hunk, bool isOld)
    {
        foreach (var op in hunk)
        {
            var value = isOld ? op.OldLineNumber : op.NewLineNumber;
            if (value.HasValue)
            {
                return value.Value;
            }
        }

        return 0;
    }
}
