using System.Collections.Concurrent;
using System.IO.Hashing;
using System.Runtime.InteropServices;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Util;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// Shader-pack records written before the generator read the pixel-position global registers (G23/G24/G43,
/// <see cref="GlobalRegisters"/>, option bit <see cref="ShaderOptions.PixelPositionRegisters"/>): their option record
/// has no such bit, so their key still matched and the pack kept serving the old SPIR-V that read the registers as 0
/// (Killzone Mercenary's luminance pass, a dark game). Only the fragment programs that read those registers get the
/// bit in their key, at the lookup and at the store; every other shader keeps its key (no pack-wide rebuild: a quirk
/// that entered every key once retranslated 294 shaders, 30 s).
/// <para>Whether a program reads them is known from its translation (<see cref="GeneratedShader.OptionsRead"/>): kept
/// per program hash in memory and in the pack (a one-byte marker record), so a program is checked once per pack: by
/// its store, or, for a record that predates the bit, by one translation without compilation.</para>
/// </summary>
internal sealed class ShaderPackPixelRegisters
{
    private const ulong MarkerTag = 0x50495845_4C524547; // "PIXELREG"

    private readonly ConcurrentDictionary<ulong, bool> _readers = new();
    private int _refreshed;

    /// <summary>Fragment programs found reading the registers in a record that predates the bit (rebuilt once).</summary>
    public int Refreshed => Volatile.Read(ref _refreshed);

    /// <summary>Key of a program's marker record (an option-record key: not counted as a shader).</summary>
    internal static ulong MarkerKey(ulong programHash, ulong optionRecordKeyBit)
    {
        Span<ulong> k = stackalloc ulong[2] { programHash, MarkerTag };
        return XxHash64.HashToUInt64(MemoryMarshal.AsBytes(k)) | optionRecordKeyBit;
    }

    /// <summary>
    /// The option mask to key a shader with: the record's own mask, plus the pixel-position bit when the record
    /// predates it and the fragment program reads those registers. <paramref name="readsPixelRegisters"/> translates
    /// the program (true when it reads them; null when it cannot tell, which counts as a reader: rebuilt once, and the
    /// store then records the real answer); it runs at most once per program and pack. Without it (the boot check) an
    /// unchecked program keeps the record's mask and is checked at its first load.
    /// </summary>
    public ulong Mask(BlobPack pack, ulong programHash, bool vertex, ulong recordMask, ulong optionRecordKeyBit, Func<bool?>? readsPixelRegisters)
    {
        if (vertex || (recordMask & ShaderOptions.PixelPositionRegisters) != 0)
        {
            return recordMask;
        }

        if (!_readers.TryGetValue(programHash, out bool reads))
        {
            byte[]? marker = pack.TryRead(MarkerKey(programHash, optionRecordKeyBit));
            if (marker is { Length: 1 })
            {
                reads = marker[0] != 0;
            }
            else if (readsPixelRegisters == null)
            {
                return recordMask;
            }
            else
            {
                reads = readsPixelRegisters() ?? true;
                if (reads)
                {
                    Interlocked.Increment(ref _refreshed);
                }
                else
                {
                    WriteMarker(pack, programHash, false, optionRecordKeyBit);
                }
            }

            _readers.TryAdd(programHash, reads);
        }

        return reads ? recordMask | ShaderOptions.PixelPositionRegisters : recordMask;
    }

    /// <summary>A fragment shader stored in the pack: its translation says whether the program reads the registers.</summary>
    public void Stored(BlobPack pack, ulong programHash, bool vertex, ulong optionsRead, ulong optionRecordKeyBit)
    {
        if (vertex)
        {
            return;
        }

        bool reads = (optionsRead & ShaderOptions.PixelPositionRegisters) != 0;
        _readers[programHash] = reads;
        if (pack.TryRead(MarkerKey(programHash, optionRecordKeyBit)) is not { Length: 1 } marker || (marker[0] != 0) != reads)
        {
            WriteMarker(pack, programHash, reads, optionRecordKeyBit);
        }
    }

    private static void WriteMarker(BlobPack pack, ulong programHash, bool reads, ulong optionRecordKeyBit)
    {
        if (pack.IsReadOnly)
        {
            return;
        }

        ReadOnlySpan<byte> value = [reads ? (byte)1 : (byte)0];
        pack.Replace(MarkerKey(programHash, optionRecordKeyBit), value);
    }
}
