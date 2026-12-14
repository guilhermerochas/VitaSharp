using System.IO.Hashing;
using System.Runtime.InteropServices;
using VitaSharp.Core.Util;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>Shader-pack records written before the pixel-position option bit: not handled yet (the record's mask is
/// used as is).</summary>
internal sealed class ShaderPackPixelRegisters
{
    private const ulong MarkerTag = 0x50495845_4C524547; // "PIXELREG"

    public int Refreshed => 0;

    internal static ulong MarkerKey(ulong programHash, ulong optionRecordKeyBit)
    {
        Span<ulong> k = stackalloc ulong[2] { programHash, MarkerTag };
        return XxHash64.HashToUInt64(MemoryMarshal.AsBytes(k)) | optionRecordKeyBit;
    }

    public ulong Mask(BlobPack pack, ulong programHash, bool vertex, ulong recordMask, ulong optionRecordKeyBit, Func<bool?>? readsPixelRegisters) => recordMask;

    public void Stored(BlobPack pack, ulong programHash, bool vertex, ulong optionsRead, ulong optionRecordKeyBit)
    {
    }
}
