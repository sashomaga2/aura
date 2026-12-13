using System.Globalization;
using System.Text;

namespace AuraMarket.Infrastructure.Persistence;

internal static class VectorLiteralFormatter
{
    public static string Format(ReadOnlySpan<float> coords)
    {
        var sb = new StringBuilder(coords.Length * 10 + 2);
        sb.Append('[');

        for (var i = 0; i < coords.Length; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            var value = coords[i];
            if (!float.IsFinite(value))
            {
                throw new InvalidOperationException($"Embedding coordinate at index {i} is not finite.");
            }

            sb.Append(value.ToString("R", CultureInfo.InvariantCulture));
        }

        sb.Append(']');
        return sb.ToString();
    }
}
