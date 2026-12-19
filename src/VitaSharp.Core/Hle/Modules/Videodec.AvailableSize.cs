using VitaSharp.Core.Memory;
using VitaSharp.Core.SaveState;

namespace VitaSharp.Core.Hle.Modules;

// sceAvcdecDecodeAvailableSize (SceAvcodec over SceCodecEngineWrapper 3.74, read in the modules, study only): the free bytes
// of the decoder's stream buffer less 0x400, at most 0xA8C00 (for a decoder above 1280x720: width * height * 3 / 4).
//  - The stream buffer is sized when the library starts, from the largest picture and reference count given there, not from
//    the decoder's own: 0x80000, 0x100000 or 0x200000 bytes for each decoder.
//  - On the console a unit takes its bytes from the buffer until the hardware has read it. Here a call decodes its unit before
//    it returns, so between calls the buffer is always empty: the room never stays low and a player that waits for it goes on.
public sealed partial class Videodec
{
    const uint SmallStreamBuffer = 0x80000, MediumStreamBuffer = 0x100000, LargeStreamBuffer = 0x200000;

    /// <summary>The most bytes of one picture, and of all the reference pictures, the small and the medium buffer serve.</summary>
    const ulong SmallPictureBytes = 0x4A400, SmallFrameBytes = 0x1BD800, MediumPictureBytes = 0x151800, MediumFrameBytes = 0x697800;

    /// <summary>Bytes of the stream buffer the module never offers.</summary>
    const uint StreamBufferReserve = 0x400;

    /// <summary>The most the module reports for a decoder of up to 1280x720.</summary>
    const uint UsualAvailableLimit = 0xA8C00;
    const uint UsualPicturePixels = 1280 * 720;

    /// <summary>The largest picture and the reference count the H.264 library was started with (0: not stated).</summary>
    [SnapshotMissing] // states of builds before it: not known, the decoder's own size stands for it
    uint _libraryWidth;
    [SnapshotMissing]
    uint _libraryHeight;
    [SnapshotMissing]
    uint _libraryReferences;

    /// <summary>Reads SceVideodecQueryInitInfoHwAvcdec {size 0x14, width, height, reference pictures, streams}; a block the
    /// module would refuse states nothing.</summary>
    void KeepLibraryPicture(uint initInfo)
    {
        ForgetLibraryPicture();
        if (initInfo == 0 || GuestMemory.R32(initInfo) != LibraryInfoBytes)
        {
            return;
        }

        uint width = GuestMemory.R32(initInfo + 4), height = GuestMemory.R32(initInfo + 8);
        if (width is < 0x40 or > 1920 || height is < 0x40 or > 1088)
        {
            return;
        }

        _libraryWidth = width;
        _libraryHeight = height;
        _libraryReferences = GuestMemory.R32(initInfo + 12);
    }

    void ForgetLibraryPicture()
    {
        _libraryWidth = 0;
        _libraryHeight = 0;
        _libraryReferences = 0;
    }

    uint StreamBufferBytes(Decoder decoder)
    {
        bool stated = _libraryWidth != 0;
        ulong width = stated ? _libraryWidth : decoder.MaxWidth, height = stated ? _libraryHeight : decoder.MaxHeight;
        ulong pictureBytes = width * height * 3 / 2;
        ulong frameBytes = pictureBytes * Math.Max(_libraryReferences, 1);
        if (pictureBytes <= SmallPictureBytes && frameBytes <= SmallFrameBytes)
        {
            return SmallStreamBuffer;
        }

        return pictureBytes <= MediumPictureBytes && frameBytes <= MediumFrameBytes ? MediumStreamBuffer : LargeStreamBuffer;
    }

    /// <summary>What sceAvcdecDecodeAvailableSize answers for the decoder. MPEG-4 keeps its own number
    /// (<see cref="M4vDecodeAvailableSize"/> limits it): its buffer comes from the decoder's query.</summary>
    int AvailableBytes(Decoder decoder)
    {
        uint pixels = decoder.MaxWidth * decoder.MaxHeight;
        if (decoder.Mpeg4)
        {
            return (int)(pixels * 3 / 2);
        }

        uint limit = pixels <= UsualPicturePixels ? UsualAvailableLimit : pixels * 3 / 4;
        return (int)Math.Min(StreamBufferBytes(decoder) - StreamBufferReserve, limit);
    }
}
