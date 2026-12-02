using FFmpeg.AutoGen;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Media;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Hle.Modules;

/// <summary>
/// SceMp4: MP4 demuxer library (units are decoded by the game with SceAvcdec / its own AAC decoder). The API is
/// undocumented; layouts were recovered from F1 2011's movie player:
///  - OpenFile(path, fileCallbacks{arg, open, close, readOffset, size}, memConfig, ...) -> handle
///  - StartFileStreaming(h, int *streamCount, uint64 *duration): the duration in 1/10000 s
///  - GetStreamInfo(h, index, info[0x158]): +0 type (0 video, 1 audio), +4 codec (video 1 = AVC; audio 2 = AAC),
///    video +8 width, +0xC height, +0x30 duration; audio +0x38 sample rate, +0x4C channels; +0x50 language[4]
///  - GetNextUnit(h, unit[0x38]): +0 data, +8 size, +0x10 pts, +0x18 dts, +0x28 sync, +0x2C stream, +0x30 type
/// Timestamps are 90 kHz ticks; TimeToPTS takes 1/10000 s, PTSToTime returns whole seconds (pts / 90000).
/// </summary>
public sealed partial class Mp4 : HleModule
{
    // error values are not documented; games only test for < 0
    const int ERR_INVALID_HANDLE = unchecked((int)0x80630002), ERR_END_OF_STREAM = unchecked((int)0x80630010),
        ERR_NOT_FOUND = unchecked((int)0x80630005), ERR_INVALID_ARG = unchecked((int)0x80630001);
    /// <summary>
    /// What GetNextUnit returns once every enabled stream has been read: libscemp4 (FW 3.74) maps its internal
    /// end-of-stream codes to 1 (0 = a unit, -1 = an error). Players tell the end from an error by it: Need for
    /// Speed Most Wanted's demuxer took a negative value for a read error and stopped without telling its video
    /// decoder thread, which then waited for the stream end forever (black screen after a car preview movie).
    /// </summary>
    const int END_OF_STREAM = 1;

    sealed partial class File
    {
        public IMp4Demuxer Demux = null!;
        public readonly HashSet<int> Enabled = new();
        public DemuxedUnit? Last;
        public uint Buffer, BufferSize;
        public string TempPath = "";

        /// <summary>The path the game opened (log and F8 lines of the movie's open and close).</summary>
        public string GuestPath = "";

        /// <summary>The movie's spool while the streaming thread reads it through the game's callbacks; the demuxer is
        /// opened on it the first time the handle is used (<see cref="OpenDemuxer"/>).</summary>
        public MovieStream? Streaming;

        /// <summary>F8: StartFileStreaming returned, units the game read per stream, the end of stream reached.</summary>
        public bool StreamingStarted;
        public long[] Units = [];
        public bool EndReached;

        /// <summary>F8: "handle 1: StartFileStreaming done, units read video#0 12 audio#1 30".</summary>
        public string Describe(int handle)
        {
            if (Demux == null)
            {
                return $"handle {handle}: demuxer not open yet";
            }

            var text = new System.Text.StringBuilder($"handle {handle}: StartFileStreaming {(StreamingStarted ? "done" : "not called yet")}, units read");
            for (int i = 0; i < Units.Length && i < Demux.Streams.Count; i++)
            {
                text.Append($" {(Demux.Streams[i].Video ? "video" : "audio")}#{i}{(Enabled.Contains(i) ? "" : " (off)")} {Volatile.Read(ref Units[i])}");
            }

            if (EndReached)
            {
                text.Append(", end of stream returned");
            }

            return text.ToString();
        }
    }

    readonly Dictionary<int, File> _files = new();
    int _nextHandle = 1;

    /// <summary>The open movie of handle <paramref name="h"/>, its demuxer opened (null when it is not a movie).</summary>
    File? Get(int h)
    {
        File? f;
        lock (_files)
        {
            f = _files.GetValueOrDefault(h);
        }

        if (f == null)
        {
            return null;
        }

        lock (f)
        {
            return f.Demux != null || OpenDemuxer(f) ? f : null;
        }
    }

    /// <summary>
    /// Opens the demuxer of a movie the streaming thread is still reading: libscemp4 parses the header from the bytes
    /// that thread delivered (StartFileStreaming and the calls after it), it does not wait for the whole file. Reads
    /// past the delivered bytes wait for them (<see cref="GrowingMovieStream"/>).
    /// </summary>
    bool OpenDemuxer(File f)
    {
        if (f.Streaming is not { } movie || f.Demux != null)
        {
            return f.Demux != null;
        }

        IMp4Demuxer? demux = Mp4Demuxers.Open(new GrowingMovieStream(movie), movie.TempPath, movie.WaitComplete);
        if (demux == null)
        {
            Log.Warn($"sceMp4: the movie read through the game's callbacks is not one ({movie.Progress()})");
            return false;
        }

        f.Demux = demux;
        f.Units = new long[demux.Streams.Count];
        for (int i = 0; i < demux.Streams.Count; i++)
        {
            f.Enabled.Add(i);
        }

        return true;
    }

    [Hle]
    int sceMp4OpenFile(string path, uint fileCallbacks, uint memConfig, uint a3, uint a4, uint a5, uint type)
    {
        Log.Debug($"sceMp4OpenFile({path}, cb 0x{fileCallbacks:X8}, mem 0x{memConfig:X8}, {a3:X}, {a4:X}, {a5:X}, {type})");
        string? host = Emu.Vfs.Resolve(path);
        File f;
        if ((host == null || !System.IO.File.Exists(host)) && fileCallbacks != 0)
        {
            // the game's callbacks: only `open` runs here; the streaming thread reads the movie (Mp4.Streaming.cs)
            if (StartStreaming(fileCallbacks, path) is not { } movie)
            {
                Log.Warn($"sceMp4OpenFile: cannot open {path} through the game's callbacks");
                return 0;
            }

            f = new File { Streaming = movie, TempPath = movie.TempPath, HostPath = movie.TempPath };
        }
        else
        {
            IMp4Demuxer? demux = host != null ? Mp4Demuxers.Open(host) : null;
            if (demux == null)
            {
                Log.Warn($"sceMp4OpenFile: cannot open {path}");
                return 0;
            }

            f = new File { Demux = demux, HostPath = host, Units = new long[demux.Streams.Count] };
            for (int i = 0; i < demux.Streams.Count; i++)
            {
                f.Enabled.Add(i);
            }
        }

        lock (_files)
        {
            int handle = _nextHandle++;
            f.GuestPath = path;
            _files[handle] = f;
            // F8/log: when the game opened a movie (a skip shows as its close, see sceMp4CloseFile)
            Log.Info($"[mp4] open handle {handle}: {path}{(f.Streaming != null ? " (read through the game's callbacks)" : "")}");
            if (f.Streaming?.Thread is { } thread)
            {
                // F8: the streaming thread's entry says where the game is in the API for this movie
                MovieStream movie = f.Streaming;
                thread.HostActivity = () => $"{movie.Progress()}; {f.Describe(handle)}";
            }

            return handle;
        }
    }

    /// <summary>
    /// The size of each readOffset call: libscemp4 (FW 3.74, the streaming loop of its reader thread) reads the file
    /// in sequential blocks of at most 0x10000 bytes, and game readers are written for that pattern. Metal Gear Solid
    /// 3's reader serves reads from a 512 KB ring that it keeps filled up to 256 KB past the last offset read, and it
    /// refills only while some bytes past that offset are buffered: reads of 256 KB ran past the filled part of the
    /// ring, and the third one found nothing buffered, so its refill loop waited forever inside sceMp4OpenFile (a
    /// black screen after skipping a cutscene with X).
    /// </summary>
    internal const uint CallbackReadBlock = 0x10000;

    [Hle]
    int sceMp4CloseFile(int h)
    {
        File? f;
        lock (_files)
        {
            if (!_files.Remove(h, out f))
            {
                return ERR_INVALID_HANDLE;
            }
        }

        // F8/log: where the movie was when the game closed it (a skipped cutscene closes before the end of stream)
        string state = f.Describe(h);
        if (f.Streaming is { } movie)
        {
            // the streaming thread stops after the block it is reading, then the spool can go
            movie.Cancel();
            movie.WaitExited();
            state += $"; {movie.Progress()}, streaming thread stopped";
        }

        Log.Info($"[mp4] close handle {h}: {f.GuestPath}, {(f.EndReached ? "after the end of stream" : "before the end of stream")}; {state}");

        f.Demux?.Dispose();
        if (f.Buffer != 0) Emu.Memory.Free(f.Buffer);
        if (f.TempPath.Length > 0) try { System.IO.File.Delete(f.TempPath); } catch (IOException) { }
        return 0;
    }

    [Hle]
    int sceMp4StartFileStreaming(int h, Ptr<int> streamCount, Ptr<ulong> duration)
    {
        if (Get(h) is not { } f) return ERR_INVALID_HANDLE;
        streamCount.TrySet(f.Demux.Streams.Count);
        // the file's duration in 1/10000 s, as libscemp4 computes it (mvhd duration * 10000 / timescale, FW 3.74
        // 0x8100ccee; its sceMp4TimeToPTS takes the same unit: time * 90000 / 10000). In 90 kHz ticks the camera's
        // player showed a 7 s clip as 1:09.
        duration.TrySet((ulong)f.Demux.Duration90k / 9);
        f.StreamingStarted = true;
        return 0;
    }

    [Hle]
    int sceMp4GetStreamInfo(int h, int index, uint info) => WriteStreamInfo(h, index, info, compact: false);

    /// <summary>
    /// The same query in the library's own (compact) layout: libscemp4's GetStreamInfo builds this struct on its
    /// stack and converts it to the 0x158 one, NID D5B26179 hands it to the caller as is (both run the same stream
    /// lookup). Video fields are at the same offsets; audio has sample rate +8, bit rate +0xC and channels +0x1C
    /// (+0x38/+0x3C/+0x4C in the 0x158 layout), and the language moves from +0x50 to +0x38.
    /// </summary>
    [Hle(Nid = 0xD5B26179)]
    int Mp4_D5B26179(int h, int index, uint info) => WriteStreamInfo(h, index, info, compact: true);

    int WriteStreamInfo(int h, int index, uint info, bool compact)
    {
        if (Get(h) is not { } f) return ERR_INVALID_HANDLE;
        if (index < 0 || index >= f.Demux.Streams.Count || info == 0) return ERR_INVALID_ARG;
        var s = f.Demux.Streams[index];
        uint audio = compact ? 0u : 0x30u;
        GuestMemory.Fill(info, 0, compact ? 0x40u : 0x158u);
        GuestMemory.W32(info, s.Video ? 0u : 1u);
        if (s.Video)
        {
            GuestMemory.W32(info + 4, s.Codec == AVCodecID.AV_CODEC_ID_H264 ? 1u : 0u);
            GuestMemory.W32(info + 8, (uint)s.Width);
            GuestMemory.W32(info + 12, (uint)s.Height);
            if (compact)
            {
                // the library's own fields: +0x10/+0x14 AVC profile/level bytes of the SPS (not known here: High,
                // 3.1), +0x20 the largest unit the reader buffers (its default 1 MB), +0x28 the duration
                GuestMemory.W32(info + 0x10, 100);
                GuestMemory.W32(info + 0x14, 31);
                GuestMemory.W32(info + 0x20, 0x100000);
                GuestMemory.Write(info + 0x28, (ulong)s.Duration90k);
            }
            else
            {
                uint fps1000 = (uint)Math.Round(s.FrameRate * 1000);
                GuestMemory.W32(info + 0x10, fps1000 / 1000);
                GuestMemory.W32(info + 0x14, fps1000 % 1000);
                GuestMemory.W32(info + 0x20, 90000);
                GuestMemory.Write(info + 0x30, (ulong)s.Duration90k);
            }
        }
        else
        {
            GuestMemory.W32(info + 4, s.Codec == AVCodecID.AV_CODEC_ID_AAC ? 2u : 0u);
            GuestMemory.W32(info + audio + 8, (uint)s.SampleRate);
            // the compact layout has the sample entry's bits per sample here
            GuestMemory.W32(info + audio + 0xC, compact ? 16u : (uint)s.BitRate);
            GuestMemory.W32(info + audio + 0x1C, (uint)s.Channels);
            if (!compact) GuestMemory.Write(info + 0x30, (ulong)s.Duration90k);
        }
        var lang = System.Text.Encoding.ASCII.GetBytes((s.Language + "\0\0\0\0")[..3] + "\0");
        lang.CopyTo(GuestMemory.Span(info + (compact ? 0x38u : 0x50u), 4));
        return 0;
    }

    [Hle]
    int sceMp4EnableStream(int h, int index, int enable)
    {
        if (Get(h) is not { } f) return ERR_INVALID_HANDLE;
        if (enable != 0) f.Enabled.Add(index); else f.Enabled.Remove(index);
        return 0;
    }

    [Hle]
    int sceMp4Reset(int h)
    {
        if (Get(h) is not { } f) return ERR_INVALID_HANDLE;
        f.Demux.Seek(0);
        return 0;
    }

    [Hle]
    int sceMp4JumpPTS(int h, ulong pts)
    {
        if (Get(h) is not { } f) return ERR_INVALID_HANDLE;
        f.Demux.Seek((long)pts);
        return 0;
    }

    /// <summary>
    /// libscemp4 3.74 (0x810003b0, NID A7C09746): an unsigned 64-bit pts / 90000, nothing else (the result is whole
    /// seconds, not the 1/10000 s of TimeToPTS; the firmware's own asymmetry, kept as is).
    /// </summary>
    [Hle]
    ulong sceMp4PTSToTime(ulong pts)
    {
        return pts / 90000;
    }

    /// <summary>
    /// libscemp4 3.74 (0x810003c2, NID 6B69F900): time in 1/10000 s (the unit of StartFileStreaming's duration) to
    /// 90 kHz ticks, time * 90000 (64-bit, wrapping) / 10000 unsigned.
    /// </summary>
    [Hle]
    ulong sceMp4TimeToPTS(ulong time)
    {
        return unchecked(time * 90000) / 10000;
    }

    [Hle("sceMp4GetNextUnit")]
    [Hle("sceMp4GetNextUnit2Ref")]
    [Hle("sceMp4GetNextUnit3Ref")]
    int sceMp4GetNextUnit(int h, uint unit)
    {
        if (Get(h) is not { } f) return ERR_INVALID_HANDLE;
        var u = f.Demux.Next(s => f.Enabled.Contains(s));
        f.Last = u;
        if (u != null && u.Stream < f.Units.Length)
        {
            Interlocked.Increment(ref f.Units[u.Stream]);
        }

        if (u == null)
        {
            Log.Debug($"sceMp4: end of stream (handle {h})");
            f.EndReached = true;
            return END_OF_STREAM;
        }
        if (f.BufferSize < u.Data.Length)
        {
            if (f.Buffer != 0) Emu.Memory.Free(f.Buffer);
            f.BufferSize = (uint)Math.Max(u.Data.Length, 256 * 1024);
            f.Buffer = Emu.Memory.Alloc(f.BufferSize, "mp4 unit");
        }
        u.Data.CopyTo(GuestMemory.Span(f.Buffer, u.Data.Length));
        // a decoder without its own frame-length probe (Android's MediaCodec) finds the length of raw AAC frames here
        if (AudioFrameDecoders.AacBackend != null && f.Demux.Streams[u.Stream] is { Video: false, Codec: AVCodecID.AV_CODEC_ID_AAC })
            RawAudioFrameLengths.Record(u.Data);
        if (unit != 0)
        {
            GuestMemory.Fill(unit, 0, 0x38);
            GuestMemory.W32(unit, f.Buffer);
            GuestMemory.W32(unit + 8, (uint)u.Data.Length);
            GuestMemory.Write(unit + 0x10, (ulong)u.Pts90k);
            GuestMemory.Write(unit + 0x18, (ulong)u.Dts90k);
            GuestMemory.W32(unit + 0x28, u.Key ? 1u : 0u);
            GuestMemory.W32(unit + 0x2C, (uint)u.Stream);
            GuestMemory.Write(unit + 0x30, (byte)(f.Demux.Streams[u.Stream].Video ? 0 : 1));
        }
        return 0;
    }

    /// <summary>Copies the data of the unit returned by the last GetNextUnit into the caller's buffer.</summary>
    [Hle]
    int sceMp4GetNextUnitData(int h, uint buffer, uint size)
    {
        if (Get(h) is not { } f) return ERR_INVALID_HANDLE;
        if (f.Last == null) return ERR_END_OF_STREAM;
        int n = (int)Math.Min((uint)f.Last.Data.Length, size == 0 ? (uint)f.Last.Data.Length : size);
        if (buffer != 0) f.Last.Data.AsSpan(0, n).CopyTo(GuestMemory.Span(buffer, n));
        return n;
    }

    [Hle] int sceMp4ReleaseBuffer(int h, uint unit) => Get(h) != null ? 0 : ERR_INVALID_HANDLE;

    // exported without known names; F1 2011 calls them with the handle first
    [Hle(Nid = 0x94E1305D)] int Mp4_94E1305D(int h, uint a, uint b) { Log.DebugOnce("mp4-94E1305D", $"sceMp4 NID 94E1305D({h}, {a:X}, {b:X})"); return 0; }
    [Hle(Nid = 0xEFE299C9)] int Mp4_EFE299C9(int h, uint a, uint b) { Log.DebugOnce("mp4-EFE299C9", $"sceMp4 NID EFE299C9({h}, {a:X}, {b:X})"); return 0; }
    [Hle(Nid = 0xA870587F)] int Mp4_A870587F(int h, uint a, uint b) { Log.DebugOnce("mp4-A870587F", $"sceMp4 NID A870587F({h}, {a:X}, {b:X})"); return 0; }
    [Hle(Nid = 0xD2871F1C)] int Mp4_D2871F1C(int h, uint a, uint b) { Log.DebugOnce("mp4-D2871F1C", $"sceMp4 NID D2871F1C({h}, {a:X}, {b:X})"); return 0; }
    [Hle(Nid = 0xCB91CEBC)] int Mp4_CB91CEBC(int h, uint a, uint b) { Log.DebugOnce("mp4-CB91CEBC", $"sceMp4 NID CB91CEBC({h}, {a:X}, {b:X})"); return 0; }
    /// <summary>(handle): the Camera's player calls it like CB91CEBC, only while its file is open (state 2), when
    /// the playback of a recorded video ends; probably the streaming stop that pairs with it. Nothing to stop here.</summary>
    [Hle(Nid = 0xC05DFF01)] int Mp4_C05DFF01(int h) => Get(h) != null ? 0 : ERR_INVALID_HANDLE;
}
