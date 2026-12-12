using System.Text;
using System.Text.RegularExpressions;
using AuraMarket.Ingestion.Abstractions;

namespace AuraMarket.Ingestion.Chunking;

/// <summary>
/// Deterministic Markdown chunker that splits by paragraph, keeps headings attached to
/// their following paragraph when within the chunk budget, and caps slices around 600 characters.
/// </summary>
public sealed partial class MarkdownPolicyChunker : IPolicyChunker
{
    public const int DefaultMaxChunkLength = 600;

    private readonly int _maxChunkLength;

    public MarkdownPolicyChunker(int maxChunkLength = DefaultMaxChunkLength)
    {
        if (maxChunkLength <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxChunkLength), "Max chunk length must be positive.");
        }

        _maxChunkLength = maxChunkLength;
    }

    public IReadOnlyList<ChunkSlice> Chunk(string markdownContent)
    {
        if (string.IsNullOrWhiteSpace(markdownContent))
        {
            return [];
        }

        var normalized = markdownContent.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        var rawBlocks = BlankLineSplitRegex()
            .Split(normalized)
            .Select(b => b.Trim())
            .Where(b => !string.IsNullOrWhiteSpace(b))
            .ToList();

        var rawSlices = new List<string>();
        string? pendingHeading = null;

        foreach (var block in rawBlocks)
        {
            if (IsHeadingBlock(block))
            {
                if (pendingHeading is null)
                {
                    pendingHeading = block;
                }
                else if (pendingHeading.Length + 2 + block.Length <= _maxChunkLength)
                {
                    pendingHeading = $"{pendingHeading}\n\n{block}";
                }
                else
                {
                    EmitText(pendingHeading, rawSlices);
                    pendingHeading = block;
                }

                continue;
            }

            if (pendingHeading is not null)
            {
                var combined = $"{pendingHeading}\n\n{block}";
                if (combined.Length <= _maxChunkLength)
                {
                    rawSlices.Add(combined);
                }
                else
                {
                    var remainingBudget = _maxChunkLength - pendingHeading.Length - 2;
                    if (remainingBudget >= 80)
                    {
                        var segments = SplitOversizedBlock(block, remainingBudget, _maxChunkLength);
                        rawSlices.Add($"{pendingHeading}\n\n{segments[0]}");
                        for (var i = 1; i < segments.Count; i++)
                        {
                            rawSlices.Add(segments[i]);
                        }
                    }
                    else
                    {
                        EmitText(pendingHeading, rawSlices);
                        EmitText(block, rawSlices);
                    }
                }

                pendingHeading = null;
                continue;
            }

            EmitText(block, rawSlices);
        }

        if (pendingHeading is not null)
        {
            EmitText(pendingHeading, rawSlices);
        }

        var result = new List<ChunkSlice>(rawSlices.Count);
        for (var i = 0; i < rawSlices.Count; i++)
        {
            result.Add(new ChunkSlice(i + 1, rawSlices[i]));
        }

        return result;
    }

    private void EmitText(string text, List<string> target)
    {
        if (text.Length <= _maxChunkLength)
        {
            target.Add(text);
            return;
        }

        target.AddRange(SplitOversizedBlock(text, _maxChunkLength, _maxChunkLength));
    }

    private static List<string> SplitOversizedBlock(string text, int firstLimit, int subsequentLimit)
    {
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length > 1)
        {
            return PackPieces(lines, "\n", firstLimit, subsequentLimit);
        }

        var sentences = SentenceSplitRegex()
            .Split(text)
            .Select(s => s.Trim())
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToArray();
        if (sentences.Length > 1)
        {
            return PackPieces(sentences, " ", firstLimit, subsequentLimit);
        }

        var words = WhitespaceSplitRegex()
            .Split(text)
            .Where(w => !string.IsNullOrWhiteSpace(w))
            .ToArray();
        if (words.Length > 1)
        {
            return PackPieces(words, " ", firstLimit, subsequentLimit);
        }

        return HardSlice(text, firstLimit, subsequentLimit);
    }

    private static List<string> PackPieces(
        string[] pieces,
        string separator,
        int firstLimit,
        int subsequentLimit)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        var currentLimit = firstLimit;

        foreach (var piece in pieces)
        {
            if (piece.Length > currentLimit)
            {
                if (current.Length > 0)
                {
                    result.Add(current.ToString());
                    current.Clear();
                    currentLimit = subsequentLimit;
                }

                if (piece.Length > currentLimit)
                {
                    var subPieces = piece.Contains(' ')
                        ? SplitOnWordsOrHard(piece, currentLimit, subsequentLimit)
                        : HardSlice(piece, currentLimit, subsequentLimit);
                    result.AddRange(subPieces);
                    currentLimit = subsequentLimit;
                    continue;
                }
            }

            if (current.Length == 0)
            {
                current.Append(piece);
            }
            else if (current.Length + separator.Length + piece.Length <= currentLimit)
            {
                current.Append(separator).Append(piece);
            }
            else
            {
                result.Add(current.ToString());
                current.Clear();
                currentLimit = subsequentLimit;
                current.Append(piece);
            }
        }

        if (current.Length > 0)
        {
            result.Add(current.ToString());
        }

        return result;
    }

    private static List<string> SplitOnWordsOrHard(string text, int firstLimit, int subsequentLimit)
    {
        var words = WhitespaceSplitRegex()
            .Split(text)
            .Where(w => !string.IsNullOrWhiteSpace(w))
            .ToArray();

        if (words.Length <= 1)
        {
            return HardSlice(text, firstLimit, subsequentLimit);
        }

        var result = new List<string>();
        var current = new StringBuilder();
        var currentLimit = firstLimit;

        foreach (var word in words)
        {
            if (word.Length > currentLimit)
            {
                if (current.Length > 0)
                {
                    result.Add(current.ToString());
                    current.Clear();
                    currentLimit = subsequentLimit;
                }

                result.AddRange(HardSlice(word, currentLimit, subsequentLimit));
                currentLimit = subsequentLimit;
                continue;
            }

            if (current.Length == 0)
            {
                current.Append(word);
            }
            else if (current.Length + 1 + word.Length <= currentLimit)
            {
                current.Append(' ').Append(word);
            }
            else
            {
                result.Add(current.ToString());
                current.Clear();
                currentLimit = subsequentLimit;
                current.Append(word);
            }
        }

        if (current.Length > 0)
        {
            result.Add(current.ToString());
        }

        return result;
    }

    private static List<string> HardSlice(string text, int firstLimit, int subsequentLimit)
    {
        var result = new List<string>();
        var offset = 0;
        var limit = firstLimit;

        while (offset < text.Length)
        {
            var len = Math.Min(limit, text.Length - offset);
            result.Add(text.Substring(offset, len));
            offset += len;
            limit = subsequentLimit;
        }

        return result;
    }

    private static bool IsHeadingBlock(string block) =>
        !block.Contains('\n', StringComparison.Ordinal) && HeadingLineRegex().IsMatch(block);

    [GeneratedRegex(@"\n\s*\n")]
    private static partial Regex BlankLineSplitRegex();

    [GeneratedRegex(@"^#{1,6}\s+\S")]
    private static partial Regex HeadingLineRegex();

    [GeneratedRegex(@"(?<=[.!?])\s+")]
    private static partial Regex SentenceSplitRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceSplitRegex();
}
