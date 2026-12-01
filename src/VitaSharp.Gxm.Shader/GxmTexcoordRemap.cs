namespace VitaSharp.Core.Gxm;

/// <summary>
/// The 10-entry texture coordinate remap of sceGxmShaderPatcherCreateFragmentProgramForGles packed in a ulong: entry i
/// (the vertex TEXCOORD that fragment TEXCOORDi reads) is nibble i xor i, so the identity packs to 0 and every other
/// table, including all zeros, to a non-zero value.
/// </summary>
public static class GxmTexcoordRemap
{
    /// <summary>Entries of the table (TEXCOORD0-9).</summary>
    public const int Length = 10;

    /// <summary>The packed table; every entry must be below <see cref="Length"/>.</summary>
    public static ulong Pack(ReadOnlySpan<byte> table)
    {
        ulong packed = 0;
        for (int i = 0; i < Length; i++)
        {
            packed |= (ulong)(table[i] ^ i) << (4 * i);
        }

        return packed;
    }

    /// <summary>The vertex texture coordinate fragment coordinate <paramref name="index"/> reads.</summary>
    public static int Source(ulong packed, int index) => (int)((packed >> (4 * index)) & 0xF) ^ index;
}
