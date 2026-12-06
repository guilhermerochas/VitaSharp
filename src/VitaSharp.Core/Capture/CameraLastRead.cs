using System.Globalization;
using VitaSharp.Core.Media;

namespace VitaSharp.Core.Capture;

/// <summary>
/// The last camera frame each device delivered to the game (sceCameraRead): the bytes the game read, exactly as written
/// into its buffers in its own format, with the frame number. The F8 capture ("Gravar tudo") turns them back into a PNG
/// per device (<c>camera_back_last.png</c>, <c>camera_front_last.png</c>), so what the game's tracker saw can be studied
/// without the game. The planes are copied into buffers kept from read to read (nothing is allocated per read once the
/// size is known).
/// </summary>
public static class CameraLastRead
{
    /// <summary>The device numbers of sceCameraOpen (SCE_CAMERA_DEVICE_FRONT = 0, SCE_CAMERA_DEVICE_BACK = 1).</summary>
    public const int Front = 0, Back = 1;

    private sealed class Frame
    {
        public byte[] I = [], U = [], V = [];
        public int ILength, ULength, VLength;
        public int Format, Width, Height, Stride;
        public bool FullRange;
        public ulong Number;
        public long Reads;
    }

    private static readonly object s_lock = new();
    private static readonly Frame?[] s_frames = new Frame?[2];

    /// <summary>Keeps the frame just delivered on <paramref name="device"/> (called after it is written to the game).</summary>
    public static void Record(int device, int format, int width, int height, int stride, bool fullRange, ulong number,
        ReadOnlySpan<byte> iPlane, ReadOnlySpan<byte> uPlane, ReadOnlySpan<byte> vPlane)
    {
        if ((uint)device >= (uint)s_frames.Length)
        {
            return;
        }

        lock (s_lock)
        {
            Frame frame = s_frames[device] ??= new Frame();
            Keep(ref frame.I, ref frame.ILength, iPlane);
            Keep(ref frame.U, ref frame.ULength, uPlane);
            Keep(ref frame.V, ref frame.VLength, vPlane);
            frame.Format = format;
            frame.Width = width;
            frame.Height = height;
            frame.Stride = stride;
            frame.FullRange = fullRange;
            frame.Number = number;
            frame.Reads++;
        }
    }

    private static void Keep(ref byte[] buffer, ref int length, ReadOnlySpan<byte> plane)
    {
        if (buffer.Length < plane.Length)
        {
            buffer = new byte[plane.Length];
        }

        plane.CopyTo(buffer);
        length = plane.Length;
    }

    /// <summary>Forgets every frame (a new game, tests).</summary>
    public static void Clear()
    {
        lock (s_lock)
        {
            Array.Clear(s_frames);
        }
    }

    /// <summary>The last frame of <paramref name="device"/> as RGBA (decoded from the game's format), with its frame
    /// number and the frames delivered on it so far; null when the game read none.</summary>
    public static (byte[] Rgba, int Width, int Height, int Format, ulong Number, long Reads)? Latest(int device)
    {
        lock (s_lock)
        {
            if ((uint)device >= (uint)s_frames.Length || s_frames[device] is not { } frame)
            {
                return null;
            }

            byte[] rgba = new byte[frame.Width * frame.Height * 4];
            CameraImage.Decode(frame.I.AsSpan(0, frame.ILength), frame.U.AsSpan(0, frame.ULength), frame.V.AsSpan(0, frame.VLength),
                frame.Format, frame.FullRange, frame.Width, frame.Height, frame.Stride, rgba);
            return (rgba, frame.Width, frame.Height, frame.Format, frame.Number, frame.Reads);
        }
    }

    /// <summary>", alpha min..max" of the alpha bytes the game read, for the formats that have one (ARGB, ABGR; the
    /// firmware writes 0xFF in every pixel); empty for the others.</summary>
    private static string AlphaWritten(byte[] rgba, int format)
    {
        if (!VitaCameraFormat.HasAlpha(format) || rgba.Length < 4)
        {
            return string.Empty;
        }

        int lowest = 255;
        int highest = 0;
        for (int i = 3; i < rgba.Length; i += 4)
        {
            lowest = Math.Min(lowest, rgba[i]);
            highest = Math.Max(highest, rgba[i]);
        }

        return string.Create(CultureInfo.InvariantCulture, $", alpha {lowest}..{highest}");
    }

    /// <summary>File name of the PNG of <paramref name="device"/> in a capture.</summary>
    public static string FileName(int device) => device == Front ? "camera_front_last.png" : "camera_back_last.png";

    /// <summary>Writes the PNG of each device the game read (the capture's folder) and returns one line per device for
    /// context.txt; nothing when the game read no camera.</summary>
    public static List<string> WritePngs(string folder)
    {
        var lines = new List<string>();
        foreach (int device in (int[])[Back, Front])
        {
            if (Latest(device) is not { } latest)
            {
                continue;
            }

            string name = FileName(device);
            CapturePng.Write(Path.Combine(folder, name), latest.Rgba, latest.Width, latest.Height);
            lines.Add(string.Create(CultureInfo.InvariantCulture,
                $"{(device == Front ? "front" : "rear")} camera last read: frame {latest.Number} ({latest.Reads} delivered), {latest.Width}x{latest.Height} format={latest.Format} ({VitaCameraFormat.Name(latest.Format)}){AlphaWritten(latest.Rgba, latest.Format)} -> {name}"));
        }

        return lines;
    }
}
