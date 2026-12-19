using VitaSharp.Core.Media;
using VitaSharp.Core.Memory;
using VitaSharp.Core.SaveState;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Hle.Modules;

// MPEG-4 part 2 (M4vdec, the Videos application's MPEG-4 files), decoded by FFmpeg through the code of the H.264 calls.
// The contract is SceAvcodec's (os0:bootimage 3.74, read in the module, study only):
//  - the codec type is 0x1002. Of the library calls only the Internal ones take it (the public and Nongameapp ones are
//    H.264's), with the library's errors 0x806208xx; the M4vdec calls answer 0x806209xx.
//  - the decoder query is {width, height, bytes of the bitstream buffer}: the third word is not a count of pictures.
//  - the picture is 0x5C bytes: the frame block of H.264's at +4, then a shorter information block with the pts at +0x54.
public sealed partial class Videodec
{
    const uint TYPE_HW_M4VDEC = 0x1002;
    const int ERR_LIBRARY_PARAM = unchecked((int)0x80620802), ERR_LIBRARY_POINTER = unchecked((int)0x80620809), ERR_LIBRARY_SIZE = unchecked((int)0x8062080E);
    const int ERR_M4V_PARAM = unchecked((int)0x80620902), ERR_M4V_POINTER = unchecked((int)0x80620909);
    const uint LibraryInfoBytes = 0x14;
    const uint Mpeg4MaxWidth = 0x500, Mpeg4MaxHeight = 0x2D0, Mpeg4MaxBitstream = 0x17C000;

    /// <summary>The frame memory of the MPEG-4 library: the most reference pictures follow from it.</summary>
    const uint Mpeg4FrameMemory = 0x697800;

    /// <summary>The most sceM4vdecDecodeAvailableSize reports.</summary>
    const int Mpeg4MaxAvailable = 0xA8C00;

    const uint Mpeg4PicturePtsOffset = 0x54;

    /// <summary>The handles of the MPEG-4 decoders, so a save state load makes the right codec again.</summary>
    [SnapshotMissing] // states of builds before it: H.264 decoders only
    readonly HashSet<uint> _mpeg4Decoders = [];

    // ---- the library, Internal forms: H.264 as the public ones, and MPEG-4
    [Hle("sceVideodecInitLibraryInternal")]
    [Hle("_sceVideodecInitLibraryInternal")]
    int InitLibraryInternal(uint codecType, uint initInfo)
        => codecType == TYPE_HW_M4VDEC ? CheckMpeg4Library(initInfo) : InitAvcLibrary(codecType, initInfo);

    [Hle("sceVideodecInitLibraryWithUnmapMemInternal")]
    [Hle("_sceVideodecInitLibraryWithUnmapMemInternal")]
    int InitLibraryWithUnmapMemInternal(uint codecType, uint initInfo, uint memInfo)
        => codecType == TYPE_HW_M4VDEC ? CheckMpeg4Library(initInfo) : InitAvcLibrary(codecType, initInfo);

    [Hle("sceVideodecQueryMemSizeInternal")]
    [Hle("_sceVideodecQueryMemSizeInternal")]
    int QueryMemSizeInternal(uint codecType, uint initInfo, uint memInfo)
    {
        if (codecType != TYPE_HW_M4VDEC)
        {
            return QueryAvcLibraryMemory(codecType, memInfo);
        }

        if (memInfo == 0)
        {
            return ERR_LIBRARY_POINTER;
        }

        int result = CheckMpeg4Library(initInfo);
        if (result == 0)
        {
            GuestMemory.W32(memInfo, LibraryMemory);
        }

        return result;
    }

    /// <summary>The module's checks of SceVideodecQueryInitInfo {size 0x14, width, height, reference pictures, streams}
    /// for MPEG-4; a count of 0 is 1.</summary>
    static int CheckMpeg4Library(uint initInfo)
    {
        if (initInfo == 0)
        {
            return ERR_LIBRARY_POINTER;
        }

        if (GuestMemory.R32(initInfo) != LibraryInfoBytes)
        {
            return ERR_LIBRARY_SIZE;
        }

        uint width = GuestMemory.R32(initInfo + 4), height = GuestMemory.R32(initInfo + 8);
        uint references = Math.Max(GuestMemory.R32(initInfo + 12), 1), streams = GuestMemory.R32(initInfo + 16);
        if (width is < 0x40 or > Mpeg4MaxWidth || height is < 0x40 or > Mpeg4MaxHeight)
        {
            return ERR_LIBRARY_PARAM;
        }

        uint mostReferences = Math.Min(Mpeg4FrameMemory / (width * height * 3 / 2), 16);
        return references > mostReferences || streams > 4 ? ERR_LIBRARY_PARAM : 0;
    }

    // ---- the decoder
    [Hle("sceM4vdecQueryDecoderMemSize")]
    [Hle("_sceM4vdecQueryDecoderMemSize")]
    int M4vQueryDecoderMemSize(uint codecType, uint query, uint info) => QueryMpeg4Memory(codecType, query, info, checkLimits: true);

    [Hle("sceM4vdecQueryDecoderMemSizeInternal")]
    [Hle("_sceM4vdecQueryDecoderMemSizeInternal")]
    int M4vQueryDecoderMemSizeInternal(uint codecType, uint query, uint info) => QueryMpeg4Memory(codecType, query, info, checkLimits: false);

    static int QueryMpeg4Memory(uint codecType, uint query, uint info, bool checkLimits)
    {
        int result = CheckMpeg4Query(codecType, query, info, checkLimits, out uint width, out uint height);
        if (result == 0)
        {
            GuestMemory.W32(info, (width * height * 3 / 2 * 2 + 0x3FFFF) & ~0x3FFFFu);
        }

        return result;
    }

    /// <summary>The order of the module: the type, the pointers, the limits. The Internal calls state no limits of their
    /// own; a picture larger than any the Vita decodes is still refused there.</summary>
    static int CheckMpeg4Query(uint codecType, uint query, uint output, bool checkLimits, out uint width, out uint height)
    {
        width = 0;
        height = 0;
        if (codecType != TYPE_HW_M4VDEC)
        {
            return ERR_M4V_PARAM;
        }

        if (query == 0 || output == 0)
        {
            return ERR_M4V_POINTER;
        }

        width = GuestMemory.R32(query);
        height = GuestMemory.R32(query + 4);
        bool withinLimits = checkLimits
            ? width <= Mpeg4MaxWidth && height <= Mpeg4MaxHeight && GuestMemory.R32(query + 8) <= Mpeg4MaxBitstream
            : width <= 1920 && height <= 1088;
        return withinLimits ? 0 : ERR_M4V_PARAM;
    }

    [Hle("_sceM4vdecCreateDecoder")]
    int M4vCreateDecoder(uint codecType, uint ctrl, uint query) => CreateMpeg4Decoder(codecType, ctrl, query, checkLimits: true);

    [Hle("sceM4vdecCreateDecoderInternal")]
    [Hle("_sceM4vdecCreateDecoderInternal")]
    int M4vCreateDecoderInternal(uint codecType, uint ctrl, uint query) => CreateMpeg4Decoder(codecType, ctrl, query, checkLimits: false);

    int CreateMpeg4Decoder(uint codecType, uint ctrl, uint query, bool checkLimits)
    {
        int result = CheckMpeg4Query(codecType, query, ctrl, checkLimits, out uint width, out uint height);
        if (result != 0)
        {
            return result;
        }

        var decoder = new Decoder { Mpeg4 = true, Codec = CreateMpeg4Codec(), MaxWidth = width, MaxHeight = height };
        if (decoder.Codec == null)
        {
            Log.WarnOnce("m4vdec-noffmpeg", "sceM4vdec: FFmpeg is unavailable, MPEG-4 videos will be black");
        }

        lock (_decoders)
        {
            uint handle = _nextHandle++;
            _decoders[handle] = decoder;
            _mpeg4Decoders.Add(handle);
            GuestMemory.W32(ctrl, handle);
        }

        return 0;
    }

    static IVideoDecoder? CreateMpeg4Codec()
        => FFmpegVideoDecoder.Create(FFmpeg.AutoGen.AVCodecID.AV_CODEC_ID_MPEG4, FFmpeg.AutoGen.AVHWDeviceType.AV_HWDEVICE_TYPE_NONE);

    /// <summary>The M4vdec form of an H.264 call's error (the same number from 0x80620900 on).</summary>
    static int Mpeg4Result(int result) => (result & unchecked((int)0xFFFFFF00)) == unchecked((int)0x80620000) ? result + 0x900 : result;

    /// <summary>An array for more than one picture is refused (one picture per call).</summary>
    static bool MoreThanOnePicture(uint array) => array != 0 && GuestMemory.R32(array + 4) > 1;

    [Hle("sceM4vdecDecode")]
    [Hle("_sceM4vdecDecode")]
    int M4vDecode(uint ctrl, uint au, uint array)
        => MoreThanOnePicture(array) ? ERR_M4V_PARAM : Mpeg4Result(sceAvcdecDecodeThroughEntry(ctrl, au, array));

    [Hle("sceM4vdecDecodeWithWorkPicture")]
    [Hle("_sceM4vdecDecodeWithWorkPicture")]
    int M4vDecodeWithWork(uint ctrl, uint au, uint array, uint work)
        => MoreThanOnePicture(array) ? ERR_M4V_PARAM : Mpeg4Result(sceAvcdecDecodeThroughEntry(ctrl, au, array));

    [Hle("_sceM4vdecDecodeStop")]
    int M4vDecodeStop(uint ctrl, uint array)
        => array == 0 ? ERR_M4V_POINTER : Mpeg4Result(sceAvcdecDecodeStopThroughEntry(ctrl, array));

    [Hle("sceM4vdecDecodeStopWithWorkPicture")]
    [Hle("_sceM4vdecDecodeStopWithWorkPicture")]
    int M4vDecodeStopWithWork(uint ctrl, uint array, uint work)
        => array == 0 ? ERR_M4V_POINTER : Mpeg4Result(sceAvcdecDecodeStopThroughEntry(ctrl, array));

    [Hle("sceM4vdecDecodeFlush")]
    [Hle("_sceM4vdecDecodeFlush")]
    int M4vDecodeFlush(uint ctrl) => Mpeg4Result(sceAvcdecDecodeFlushThroughEntry(ctrl));

    [Hle("sceM4vdecDecodeAvailableSize")]
    [Hle("_sceM4vdecDecodeAvailableSize")]
    int M4vDecodeAvailableSize(uint ctrl) => Math.Min(Mpeg4Result(sceAvcdecDecodeAvailableSizeThroughEntry(ctrl)), Mpeg4MaxAvailable);

    [Hle("sceM4vdecDeleteDecoder")]
    [Hle("_sceM4vdecDeleteDecoder")]
    int M4vDeleteDecoder(uint ctrl) => Mpeg4Result(sceAvcdecDeleteDecoderThroughEntry(ctrl));

    // ---- the stream
    /// <summary>Feeds one MPEG-4 unit. The headers (the configuration a player puts before its first unit) and the units
    /// since the last I picture are kept for a save state, as for H.264.</summary>
    static void SendMpeg4(Decoder d, uint es, uint size, long pts)
    {
        if (d.Codec == null || es == 0 || size == 0)
        {
            return;
        }

        ReadOnlySpan<byte> unit = GuestMemory.ReadSpan(es, (int)size);
        if (Mpeg4Headers(unit) is { } headers)
        {
            d.ParamSets = headers;
        }

        d.Remember(unit, pts);
        d.Codec.Send(d.ResendParamSets ? WithMpeg4Headers(d, unit) : unit, pts);
        d.ResendParamSets = false;
        d.AuPts = pts;
    }

    static byte[] WithMpeg4Headers(Decoder d, ReadOnlySpan<byte> unit)
        => d.ParamSets == null || Mpeg4Headers(unit) != null ? unit.ToArray() : [.. d.ParamSets, .. unit];

    /// <summary>Start code values: a picture (VOP) and the video object layer headers.</summary>
    const byte VopStartCode = 0xB6, FirstLayerStartCode = 0x20, LastLayerStartCode = 0x2F;

    /// <summary>Where the unit's picture (VOP) start code is, or -1; and whether a layer header comes before it.</summary>
    static int FindVop(ReadOnlySpan<byte> unit, out bool layerHeader)
    {
        layerHeader = false;
        int at = 0;
        while (true)
        {
            int start = unit[at..].IndexOf(StartCode);
            if (start < 0 || at + start + 3 >= unit.Length)
            {
                return -1;
            }

            byte value = unit[at + start + 3];
            if (value == VopStartCode)
            {
                return at + start;
            }

            layerHeader |= value is >= FirstLayerStartCode and <= LastLayerStartCode;
            at += start + 3;
        }
    }

    /// <summary>The headers before the unit's picture when they hold a video object layer header, else null.</summary>
    internal static byte[]? Mpeg4Headers(ReadOnlySpan<byte> unit)
    {
        int vop = FindVop(unit, out bool layerHeader);
        return layerHeader ? unit[..(vop < 0 ? unit.Length : vop)].ToArray() : null;
    }

    /// <summary>True when the unit's picture is an I picture (vop_coding_type 0, the two bits after the start code).</summary>
    internal static bool StartsIntraVop(ReadOnlySpan<byte> unit)
    {
        int vop = FindVop(unit, out _);
        return vop >= 0 && vop + 4 < unit.Length && unit[vop + 4] >> 6 == 0;
    }
}
