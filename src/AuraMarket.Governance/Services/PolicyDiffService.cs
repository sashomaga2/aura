using AuraMarket.Contracts;

namespace AuraMarket.Governance.Services;

/// <summary>
/// Computes a deterministic line-based diff between an optional active policy version and a candidate version.
/// </summary>
public sealed class PolicyDiffService
{
    private const long MaxLcsCells = 2_000_000;

    public IReadOnlyList<DiffLineDto> ComputeUnifiedDiff(string? activeContent, string candidateContent)
    {
        ArgumentNullException.ThrowIfNull(candidateContent);

        var oldLines = SplitLines(activeContent);
        var newLines = SplitLines(candidateContent);

        var result = new List<DiffLineDto>(Math.Max(oldLines.Length, newLines.Length));

        var prefix = 0;
        while (prefix < oldLines.Length &&
               prefix < newLines.Length &&
               string.Equals(oldLines[prefix], newLines[prefix], StringComparison.Ordinal))
        {
            result.Add(new DiffLineDto(DiffLineKind.Unchanged, oldLines[prefix], prefix + 1, prefix + 1));
            prefix++;
        }

        var oldRemaining = oldLines.Length - prefix;
        var newRemaining = newLines.Length - prefix;
        var suffix = 0;
        while (suffix < oldRemaining &&
               suffix < newRemaining &&
               string.Equals(
                   oldLines[oldLines.Length - 1 - suffix],
                   newLines[newLines.Length - 1 - suffix],
                   StringComparison.Ordinal))
        {
            suffix++;
        }

        var oldMidCount = oldRemaining - suffix;
        var newMidCount = newRemaining - suffix;

        AppendMiddleDiff(result, oldLines, newLines, prefix, oldMidCount, newMidCount);

        for (var k = 0; k < suffix; k++)
        {
            var oldIndex = oldLines.Length - suffix + k;
            var newIndex = newLines.Length - suffix + k;
            result.Add(new DiffLineDto(DiffLineKind.Unchanged, oldLines[oldIndex], oldIndex + 1, newIndex + 1));
        }

        return result;
    }

    private static void AppendMiddleDiff(
        List<DiffLineDto> result,
        string[] oldLines,
        string[] newLines,
        int prefix,
        int oldMidCount,
        int newMidCount)
    {
        if (oldMidCount == 0 && newMidCount == 0)
        {
            return;
        }

        if (oldMidCount == 0)
        {
            for (var j = 0; j < newMidCount; j++)
            {
                var newIndex = prefix + j;
                result.Add(new DiffLineDto(DiffLineKind.Added, newLines[newIndex], null, newIndex + 1));
            }
            return;
        }

        if (newMidCount == 0)
        {
            for (var i = 0; i < oldMidCount; i++)
            {
                var oldIndex = prefix + i;
                result.Add(new DiffLineDto(DiffLineKind.Removed, oldLines[oldIndex], oldIndex + 1, null));
            }
            return;
        }

        if ((long)oldMidCount * newMidCount > MaxLcsCells)
        {
            for (var i = 0; i < oldMidCount; i++)
            {
                var oldIndex = prefix + i;
                result.Add(new DiffLineDto(DiffLineKind.Removed, oldLines[oldIndex], oldIndex + 1, null));
            }

            for (var j = 0; j < newMidCount; j++)
            {
                var newIndex = prefix + j;
                result.Add(new DiffLineDto(DiffLineKind.Added, newLines[newIndex], null, newIndex + 1));
            }
            return;
        }

        var lcs = new int[oldMidCount + 1, newMidCount + 1];
        for (var i = oldMidCount - 1; i >= 0; i--)
        {
            for (var j = newMidCount - 1; j >= 0; j--)
            {
                lcs[i, j] = string.Equals(oldLines[prefix + i], newLines[prefix + j], StringComparison.Ordinal)
                    ? 1 + lcs[i + 1, j + 1]
                    : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
            }
        }

        var row = 0;
        var col = 0;
        while (row < oldMidCount || col < newMidCount)
        {
            var oldIndex = prefix + row;
            var newIndex = prefix + col;

            if (row < oldMidCount &&
                col < newMidCount &&
                string.Equals(oldLines[oldIndex], newLines[newIndex], StringComparison.Ordinal))
            {
                result.Add(new DiffLineDto(DiffLineKind.Unchanged, oldLines[oldIndex], oldIndex + 1, newIndex + 1));
                row++;
                col++;
            }
            else if (row < oldMidCount && (col == newMidCount || lcs[row + 1, col] >= lcs[row, col + 1]))
            {
                result.Add(new DiffLineDto(DiffLineKind.Removed, oldLines[oldIndex], oldIndex + 1, null));
                row++;
            }
            else
            {
                result.Add(new DiffLineDto(DiffLineKind.Added, newLines[newIndex], null, newIndex + 1));
                col++;
            }
        }
    }

    private static string[] SplitLines(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        return text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("\r", "\n", StringComparison.Ordinal)
            .Split('\n');
    }
}
