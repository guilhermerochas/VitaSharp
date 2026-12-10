using System.Globalization;

namespace VitaSharp.Core.Gxm.Shader;

/// <summary>
/// The position range buffer of <see cref="ShaderHints.PositionRange"/> vertex shaders: <see
/// cref="ShaderGenerator.PositionRangeWords"/> words, the minimum and maximum of the clip-space z, w and z/w of every
/// vertex the draw ran, each stored as <see cref="OrderedBits"/> so that unsigned atomicMin/atomicMax order them like
/// the floats (the trick of sorting floats by their bits: a negative float has all its bits flipped, a positive one
/// its sign bit set). Filled with <see cref="Clear"/> before the draw; a word pair left as cleared means no vertex ran.
/// </summary>
public static class PositionRangeBuffer
{
    /// <summary>Word index of the minimum of z (the maximum follows; then w, then z/w).</summary>
    public const int Z = 0, W = 2, ZOverW = 4;

    /// <summary>The value's bits as an unsigned number with the order of the floats (-inf lowest, +inf highest).</summary>
    public static uint OrderedBits(float value)
    {
        uint bits = BitConverter.SingleToUInt32Bits(value);
        return (bits & 0x80000000u) != 0 ? ~bits : bits | 0x80000000u;
    }

    /// <summary>The float whose <see cref="OrderedBits"/> are <paramref name="ordered"/>.</summary>
    public static float FromOrderedBits(uint ordered)
    {
        uint bits = (ordered & 0x80000000u) != 0 ? ordered & 0x7FFFFFFFu : ~ordered;
        return BitConverter.UInt32BitsToSingle(bits);
    }

    /// <summary>The words before a draw: every minimum at the highest value, every maximum at the lowest.</summary>
    public static void Clear(Span<uint> words)
    {
        for (int i = 0; i < ShaderGenerator.PositionRangeWords; i += 2)
        {
            words[i] = uint.MaxValue;
            words[i + 1] = 0;
        }
    }

    /// <summary>What the shader does per vertex, on the host (tests): folds one clip-space position into the words.</summary>
    public static void Add(Span<uint> words, float z, float w)
    {
        Fold(words, Z, z);
        Fold(words, W, w);
        Fold(words, ZOverW, z / w);
    }

    private static void Fold(Span<uint> words, int at, float value)
    {
        uint ordered = OrderedBits(value);
        words[at] = Math.Min(words[at], ordered);
        words[at + 1] = Math.Max(words[at + 1], ordered);
    }

    /// <summary>The range the words hold, or null when no vertex was folded in.</summary>
    public static (float ZMin, float ZMax, float WMin, float WMax, float ZOverWMin, float ZOverWMax)? Read(ReadOnlySpan<uint> words)
    {
        if (words.Length < ShaderGenerator.PositionRangeWords || words[Z] > words[Z + 1])
        {
            return null;
        }

        return (FromOrderedBits(words[Z]), FromOrderedBits(words[Z + 1]), FromOrderedBits(words[W]), FromOrderedBits(words[W + 1]),
            FromOrderedBits(words[ZOverW]), FromOrderedBits(words[ZOverW + 1]));
    }

    /// <summary>"z [min,max] w [min,max] z/w [min,max]" (invariant culture, shortest round-trip floats), or
    /// "z/w range: no vertex" when nothing was folded in.</summary>
    public static string Format(ReadOnlySpan<uint> words)
    {
        if (Read(words) is not { } range)
        {
            return "z/w range: no vertex";
        }

        return string.Create(CultureInfo.InvariantCulture,
            $"z [{range.ZMin:R},{range.ZMax:R}] w [{range.WMin:R},{range.WMax:R}] z/w [{range.ZOverWMin:R},{range.ZOverWMax:R}]");
    }
}
