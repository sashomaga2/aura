using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AuraMarket.Ingestion.Abstractions;

namespace AuraMarket.Ingestion.Embedding;

/// <summary>
/// Offline deterministic L2-normalized bag-of-word-hashes embedder matching SeedData vector projections.
/// </summary>
public sealed partial class DeterministicHashEmbeddingProvider : IEmbeddingProvider
{
    public const int DefaultDimensions = 384;

    private readonly int _dimensions;

    public DeterministicHashEmbeddingProvider(int dimensions = DefaultDimensions)
    {
        if (dimensions <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(dimensions), "Embedding dimensions must be positive.");
        }

        _dimensions = dimensions;
    }

    public int Dimensions => _dimensions;

    public Task<float[]> EmbedAsync(string text, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(text);

        return Task.FromResult(ComputeVector(text, _dimensions));
    }

    public static float[] ComputeVector(string text, int dimensions = DefaultDimensions)
    {
        if (dimensions <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(dimensions), "Embedding dimensions must be positive.");
        }

        var values = new float[dimensions];
        foreach (Match match in TokenRegex().Matches(text.ToLowerInvariant()))
        {
            var token = match.Value;
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
            var index = (int)(BinaryPrimitives.ReadUInt32LittleEndian(hash) % (uint)dimensions);
            var sign = (hash[4] & 1) == 0 ? 1f : -1f;
            values[index] += sign;
        }

        double normSq = 0;
        for (var i = 0; i < dimensions; i++)
        {
            normSq += values[i] * values[i];
        }

        if (normSq == 0)
        {
            values[0] = 1f;
            return values;
        }

        var norm = (float)Math.Sqrt(normSq);
        for (var i = 0; i < dimensions; i++)
        {
            values[i] /= norm;
        }

        return values;
    }

    [GeneratedRegex(@"[a-z0-9\-]+")]
    private static partial Regex TokenRegex();
}
