using System.Buffers.Binary;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Input;

/// <summary>One frame the "waiting for input" detector was fed: what it saw, without the pixels (the picture's hash and
/// its luminance grid).</summary>
public readonly record struct InputWaitTraceRecord(long Present, long GuestFrame, long TimeUs, ulong Hash, ActivityCounters Counters, byte[] Grid);

/// <summary>
/// <see cref="EnvVars.InputWaitTrace"/>: every frame fed to the detector appended to a file (present, guest frame,
/// guest µs, picture hash, the 8 counters, the <see cref="InputWaitDetector.GridW"/> x
/// <see cref="InputWaitDetector.GridH"/> luminance grid; little-endian), so the thresholds are calibrated offline by
/// replaying real screens through <see cref="InputWaitDetector.FeedGrid"/>. Off unless the variable names a file.
/// </summary>
public static class InputWaitTrace
{
    private const int Longs = 12;

    /// <summary>Bytes per record.</summary>
    public const int RecordBytes = Longs * sizeof(long) + InputWaitDetector.GridW * InputWaitDetector.GridH;

    private static readonly string? s_path = Environment.GetEnvironmentVariable(EnvVars.InputWaitTrace);
    private static readonly object s_lock = new();
    private static readonly byte[] s_record = new byte[RecordBytes];
    private static FileStream? s_file;

    /// <summary>The trace is on.</summary>
    public static bool Enabled => !string.IsNullOrEmpty(s_path);

    /// <summary>Appends one fed frame.</summary>
    public static void Write(in InputWaitTraceRecord record)
    {
        if (!Enabled)
        {
            return;
        }

        lock (s_lock)
        {
            try
            {
                s_file ??= new FileStream(s_path!, FileMode.Create, FileAccess.Write, FileShare.Read);
                Encode(record, s_record);
                s_file.Write(s_record);
                s_file.Flush();
            }
            catch (IOException ex)
            {
                Log.Warn($"[input-wait] trace: {ex.Message}");
            }
        }
    }

    /// <summary>One record into <paramref name="destination"/> (<see cref="RecordBytes"/> long).</summary>
    public static void Encode(in InputWaitTraceRecord record, Span<byte> destination)
    {
        ActivityCounters c = record.Counters;
        ReadOnlySpan<long> values =
        [
            record.Present, record.GuestFrame, record.TimeUs, (long)record.Hash, c.CtrlReads, c.FrontTouchReads,
            c.RearTouchReads, c.FileBytes, c.FileOpens, c.ModuleLoads, c.ShaderCompiles, c.CodeBlocks,
        ];
        for (int i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteInt64LittleEndian(destination[(i * sizeof(long))..], values[i]);
        }

        record.Grid.AsSpan().CopyTo(destination[(Longs * sizeof(long))..]);
    }

    /// <summary>One record from <paramref name="source"/> (<see cref="RecordBytes"/> long).</summary>
    public static InputWaitTraceRecord Decode(ReadOnlySpan<byte> source)
    {
        Span<long> v = stackalloc long[Longs];
        for (int i = 0; i < Longs; i++)
        {
            v[i] = BinaryPrimitives.ReadInt64LittleEndian(source[(i * sizeof(long))..]);
        }

        ActivityCounters counters = new(v[4], v[5], v[6], v[7], v[8], v[9], v[10], v[11]);
        byte[] grid = source.Slice(Longs * sizeof(long), InputWaitDetector.GridW * InputWaitDetector.GridH).ToArray();
        return new InputWaitTraceRecord(v[0], v[1], v[2], (ulong)v[3], counters, grid);
    }

    /// <summary>Every record of a trace file.</summary>
    public static List<InputWaitTraceRecord> Read(string path)
    {
        byte[] data = File.ReadAllBytes(path);
        List<InputWaitTraceRecord> records = new(data.Length / RecordBytes);
        for (int at = 0; at + RecordBytes <= data.Length; at += RecordBytes)
        {
            records.Add(Decode(data.AsSpan(at, RecordBytes)));
        }

        return records;
    }
}
