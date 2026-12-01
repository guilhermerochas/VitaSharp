namespace VitaSharp.Core.Gxm;

// GXM program state shared by VitaSharp.Core and the shader translator, defined here because this project cannot
// reference VitaSharp.Core: the vertex layout of a vertex program (SceGxmVertexAttribute / SceGxmVertexStream, part of
// a pipeline recipe) and the SceGxmBlendInfo of a fragment program (read from guest memory by GxmBlendInfoReader).

public readonly record struct GxmVertexAttribute(ushort StreamIndex, ushort Offset, byte Format, byte ComponentCount, ushort RegIndex);
public readonly record struct GxmVertexStream(ushort Stride, ushort IndexSource);

public readonly record struct GxmBlendInfo(byte ColorMask, byte ColorFunc, byte AlphaFunc, byte ColorSrc, byte ColorDst, byte AlphaSrc, byte AlphaDst)
{
    /// <summary>The blend info packed in a SceGxmBlendInfo word.</summary>
    public static GxmBlendInfo FromWord(uint v) =>
        new((byte)(v & 0xFF), (byte)((v >> 8) & 0xF), (byte)((v >> 12) & 0xF), (byte)((v >> 16) & 0xF),
            (byte)((v >> 20) & 0xF), (byte)((v >> 24) & 0xF), (byte)((v >> 28) & 0xF));
}
