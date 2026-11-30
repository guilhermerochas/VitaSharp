using System.Buffers.Binary;

namespace VitaSharp.Core.Media;

/// <summary>
/// An <c>.at9</c> file: RIFF WAVE with a WAVEFORMATEXTENSIBLE fmt chunk whose sub-format is ATRAC9
/// (47E142D2-36BA-4D8D-88FC-61654F8C836C) and whose extension ends with the version (4 bytes), the 4-byte ATRAC9
/// configuration and 4 reserved bytes; the data chunk is whole superframes. Layout: the PS Vita SDK's at9tool output as
/// FFmpeg's WAV demuxer (libavformat/wavdec.c, riffdec.c) and VGAudio's At9Reader read it.
/// </summary>
/// <param name="Config">the 4-byte ATRAC9 configuration</param>
/// <param name="DataOffset">where the data chunk's bytes start in the file</param>
/// <param name="DataLength">the data chunk's length</param>
public sealed record At9File(byte[] Config, int DataOffset, int DataLength)
{
    private static readonly Guid s_atrac9 = new("47E142D2-36BA-4D8D-88FC-61654F8C836C");

    /// <summary>The ATRAC9 stream of an <c>.at9</c> file, or null when <paramref name="file"/> is not one.</summary>
    public static At9File? Parse(ReadOnlySpan<byte> file)
    {
        if (file.Length < 12 || !file[..4].SequenceEqual("RIFF"u8) || !file[8..12].SequenceEqual("WAVE"u8))
        {
            return null;
        }

        byte[]? config = null;
        int at = 12;
        while (at + 8 <= file.Length)
        {
            ReadOnlySpan<byte> id = file.Slice(at, 4);
            int size = BinaryPrimitives.ReadInt32LittleEndian(file[(at + 4)..]);
            int body = at + 8;
            if (size < 0 || body + (long)size > file.Length)
            {
                size = file.Length - body;
            }

            if (id.SequenceEqual("fmt "u8))
            {
                // WAVEFORMATEX (18) + valid bits (2) + channel mask (4) + sub-format GUID (16) + version, config
                const ushort Extensible = 0xFFFE;
                if (size < 52 || BinaryPrimitives.ReadUInt16LittleEndian(file[body..]) != Extensible
                    || new Guid(file.Slice(body + 24, 16)) != s_atrac9)
                {
                    return null;
                }

                config = file.Slice(body + 44, 4).ToArray();
            }
            else if (id.SequenceEqual("data"u8))
            {
                return config == null ? null : new At9File(config, body, size);
            }

            at = body + size + (size & 1);
        }

        return null;
    }
}
