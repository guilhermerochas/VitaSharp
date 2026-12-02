using System.Buffers;
using System.Buffers.Text;
using System.Text;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Cpu.Native;

/// <summary>
/// Profiling aid (<see cref="EnvVars.NativeMap"/>=file): one line per piece of generated code,
/// <c>host-address size guest-pc arm|thumb hex-bytes</c>, so the samples a CPU profiler (simpleperf on a phone, perf on
/// Linux) puts in the anonymous code arena can be attributed to guest blocks and disassembled on another machine.
/// The lines are formatted into one reused buffer and written through a buffered file (<see cref="NativeCodeMapWriter"/>):
/// no allocation per block (a string per code byte and a flush per line made FIFA 13 allocate 4.9 MB per frame on the
/// phone, with the GC pausing 25% of the time, and the game was gone before the profiler started).
/// </summary>
public static unsafe class NativeCodeMap
{
    private static readonly NativeCodeMapWriter? s_writer = Open();
    private static readonly PerfMapWriter? s_perfMap = OpenPerfMap();

    public static bool Enabled => s_writer != null || s_perfMap != null;

    static NativeCodeMap()
    {
        if (s_writer != null || s_perfMap != null)
        {
            // the timer flushes once a second: without this a run shorter than that (a test, a crash-free exit right
            // after the last blocks) leaves the last lines in the stream's buffer and the map short or empty
            AppDomain.CurrentDomain.ProcessExit += (_, _) => FlushAll();
        }
    }

    /// <summary>Writes the buffered lines of both maps to their files.</summary>
    public static void FlushAll()
    {
        s_writer?.Flush();
        s_perfMap?.Flush();
    }

    /// <summary>The perf map being written (<see cref="EnvVars.PerfMap"/>), or null.</summary>
    public static string? PerfMapPath { get; private set; }

    /// <summary>
    /// <see cref="EnvVars.PerfMap"/>=1 on Linux/macOS: /tmp/perf-&lt;pid&gt;.map, the file perf (and the profilers that read
    /// its format) uses to name addresses in anonymous executable memory. The .NET runtime writes the same file when
    /// DOTNET_PerfMapEnabled is on and truncates it at start-up, without appending; two writers of one file would
    /// overwrite each other's lines, so the blocks then go to /tmp/perf-&lt;pid&gt;-vitasharp.map, to be appended to the
    /// runtime's map before the report (perf reads the map when it reports, not when it records).
    /// </summary>
    private static PerfMapWriter? OpenPerfMap()
    {
        if (OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable(EnvVars.PerfMap) != "1")
        {
            return null;
        }

        string? runtimeMap = Environment.GetEnvironmentVariable("DOTNET_PerfMapEnabled");
        bool runtimeWritesTheMap = runtimeMap is { Length: > 0 } && runtimeMap != "0";
        string path = PerfMapWriter.PathFor(Environment.ProcessId, runtimeWritesTheMap);
        try
        {
            var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16);
            Log.Info($"Perf map: {path}");
            PerfMapPath = path;
            return new PerfMapWriter(file, flushPeriodMs: 1000);
        }
        catch (Exception e)
        {
            Log.Warn($"Perf map {path}: {e.Message}");
            return null;
        }
    }

    private static NativeCodeMapWriter? Open()
    {
        if (Environment.GetEnvironmentVariable(EnvVars.NativeMap) is not { Length: > 0 } path)
        {
            return null;
        }

        try
        {
            var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 20);
            Log.Info($"Native code map: {path}");
            return new NativeCodeMapWriter(file, flushPeriodMs: 1000);
        }
        catch (Exception e)
        {
            Log.Warn($"Native code map {path}: {e.Message}");
            return null;
        }
    }

    /// <summary>Records code at <paramref name="code"/> (<paramref name="size"/> bytes) for <paramref name="guestPc"/>
    /// (0 for runtime stubs, <paramref name="name"/> then says which).</summary>
    public static void Add(nint code, int size, uint guestPc, bool thumb, string? name = null)
    {
        s_writer?.Add(new ReadOnlySpan<byte>((void*)code, size), (ulong)code, guestPc, thumb, name);
        s_perfMap?.Add((ulong)code, size, guestPc, thumb, name);
    }
}

/// <summary>
/// Writes perf map lines (<c>start size name</c>, hexadecimal without prefix: the format perf's
/// <c>tools/perf/Documentation/jit-interface.txt</c> defines for /tmp/perf-&lt;pid&gt;.map) without allocating per line:
/// one reused buffer, a buffered stream flushed by a timer (like <see cref="NativeCodeMapWriter"/>). Blocks are named
/// <c>vita_&lt;guest pc&gt;_arm|thumb</c>, runtime stubs <c>vita_&lt;name&gt;</c>.
/// </summary>
public sealed class PerfMapWriter : IDisposable
{
    private readonly object _lock = new();
    private readonly Stream _stream;
    private readonly Timer? _flushTimer;
    private readonly byte[] _line = new byte[256];
    private bool _dirty;

    public PerfMapWriter(Stream stream, int flushPeriodMs)
    {
        _stream = stream;
        if (flushPeriodMs > 0)
        {
            _flushTimer = new Timer(_ => Flush(), null, flushPeriodMs, flushPeriodMs);
        }
    }

    /// <summary>The map perf reads for process <paramref name="processId"/>, or the side file when the .NET runtime
    /// writes that one (<see cref="NativeCodeMap"/>).</summary>
    public static string PathFor(int processId, bool runtimeWritesTheMap)
    {
        return runtimeWritesTheMap ? $"/tmp/perf-{processId}-vitasharp.map" : $"/tmp/perf-{processId}.map";
    }

    /// <summary>One line for <paramref name="size"/> bytes of code at <paramref name="hostAddress"/>.</summary>
    public void Add(ulong hostAddress, int size, uint guestPc, bool thumb, string? name = null)
    {
        lock (_lock)
        {
            Span<byte> line = _line;
            int n = 0;
            Utf8Formatter.TryFormat(hostAddress, line, out int written, new StandardFormat('x'));
            n += written;
            line[n++] = (byte)' ';
            Utf8Formatter.TryFormat(size, line[n..], out written, new StandardFormat('x'));
            n += written;
            line[n++] = (byte)' ';
            "vita_"u8.CopyTo(line[n..]);
            n += 5;
            if (name != null)
            {
                int length = Math.Min(name.Length, line.Length - n - 1);
                n += Encoding.ASCII.GetBytes(name.AsSpan(0, length), line[n..]);
            }
            else
            {
                Utf8Formatter.TryFormat(guestPc, line[n..], out written, new StandardFormat('X', 8));
                n += written;
                ReadOnlySpan<byte> kind = thumb ? "_thumb"u8 : "_arm"u8;
                kind.CopyTo(line[n..]);
                n += kind.Length;
            }

            line[n++] = (byte)'\n';
            _stream.Write(line[..n]);
            _dirty = true;
        }
    }

    /// <summary>Writes the buffered lines to the underlying file.</summary>
    public void Flush()
    {
        lock (_lock)
        {
            if (!_dirty)
            {
                return;
            }

            _dirty = false;
            try
            {
                _stream.Flush();
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException)
            {
                Log.Warn($"Perf map: {e.Message}");
            }
        }
    }

    public void Dispose()
    {
        _flushTimer?.Dispose();
        Flush();
        _stream.Dispose();
    }
}

/// <summary>
/// Writes native code map lines to a stream without allocating per line: each line is formatted into a reused byte
/// buffer (grown only for a larger block) and written to the stream, which buffers it. A timer flushes the stream
/// every <c>flushPeriodMs</c> (0: never; <see cref="Flush"/> does it), so a process that is killed (the profiling
/// scripts stop the app before pulling the map) loses at most that much of the map.
/// </summary>
public sealed class NativeCodeMapWriter : IDisposable
{
    private static ReadOnlySpan<byte> HexDigits => "0123456789ABCDEF"u8;

    private readonly object _lock = new();
    private readonly Stream _stream;
    private readonly Timer? _flushTimer;
    private byte[] _line = new byte[4096];
    private bool _dirty;

    public NativeCodeMapWriter(Stream stream, int flushPeriodMs)
    {
        _stream = stream;
        if (flushPeriodMs > 0)
        {
            _flushTimer = new Timer(_ => Flush(), null, flushPeriodMs, flushPeriodMs);
        }
    }

    /// <summary>One line: host address, size, guest pc, <paramref name="name"/> or arm/thumb, the code's bytes in hex.</summary>
    public void Add(ReadOnlySpan<byte> code, ulong hostAddress, uint guestPc, bool thumb, string? name = null)
    {
        string kind = name ?? (thumb ? "thumb" : "arm");
        lock (_lock)
        {
            int need = 64 + kind.Length + code.Length * 2;
            if (_line.Length < need)
            {
                _line = new byte[Math.Max(need, _line.Length * 2)];
            }

            Span<byte> line = _line;
            int n = 0;
            Utf8Formatter.TryFormat(hostAddress, line, out int written, new StandardFormat('X'));
            n += written;
            line[n++] = (byte)' ';
            Utf8Formatter.TryFormat(code.Length, line[n..], out written);
            n += written;
            line[n++] = (byte)' ';
            Utf8Formatter.TryFormat(guestPc, line[n..], out written, new StandardFormat('X', 8));
            n += written;
            line[n++] = (byte)' ';
            n += Encoding.ASCII.GetBytes(kind, line[n..]);
            line[n++] = (byte)' ';
            foreach (byte b in code)
            {
                line[n++] = HexDigits[b >> 4];
                line[n++] = HexDigits[b & 0xF];
            }

            line[n++] = (byte)'\n';
            _stream.Write(line[..n]);
            _dirty = true;
        }
    }

    /// <summary>Writes the buffered lines to the underlying file.</summary>
    public void Flush()
    {
        lock (_lock)
        {
            if (!_dirty)
            {
                return;
            }

            _dirty = false;
            try
            {
                _stream.Flush();
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException)
            {
                Log.Warn($"Native code map: {e.Message}");
            }
        }
    }

    public void Dispose()
    {
        _flushTimer?.Dispose();
        Flush();
        _stream.Dispose();
    }
}
