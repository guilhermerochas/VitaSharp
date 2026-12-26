using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Hashing;
using System.Runtime.InteropServices;
using Silk.NET.Vulkan;
using VitaSharp.Core.Util;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>Where the driver's cache data comes from (vkGetPipelineCacheData; a test gives its own).</summary>
internal unsafe interface IDriverCacheSource
{
    /// <summary>As vkGetPipelineCacheData: with no <paramref name="data"/> the size, else the data and its size.</summary>
    Result Read(ref nuint size, byte* data);
}

/// <summary>The GPU and driver a cache file belongs to.</summary>
internal sealed record DriverCacheOwner(uint Vendor, uint Device, uint DriverVersion, byte[] CacheUuid);

/// <summary>
/// The file of a title's driver pipeline cache (vk_&lt;vendor&gt;_&lt;device&gt;.cache): a header with the GPU, the driver
/// and a checksum, then the driver's data.
/// </summary>
/// <param name="path">the file</param>
/// <param name="owner">the GPU and driver in use</param>
/// <param name="source">the driver's cache</param>
internal sealed unsafe class DriverCacheFile(string path, DriverCacheOwner owner, IDriverCacheSource source)
{
    public const int HeaderSize = 48;

    /// <summary>The largest cache written.</summary>
    public const int MaxBytes = int.MaxValue / 2;

    private const uint Magic = 0x43505356; // "VSPC"
    private const uint FormatVersion = 1;
    private const uint NvidiaVendor = 0x10DE;

    private bool _limitReported;
    private long _heldBytes;
    private int _writes;
    private long _writeTicks;
    private string? _lastWrite;
    private long _savedBytes = -1;
    private int _unchanged;

    /// <summary>Where the lines go (the log; a test reads them).</summary>
    public Action<string> Info { get; init; } = Log.Info;

    public Action<string> Warn { get; init; } = Log.Warn;

    /// <summary>Memory kept for the copy of the driver's data (0 between two writes).</summary>
    public long HeldBytes => Interlocked.Read(ref _heldBytes);

    /// <summary>The file was read and given to the driver, whose cache now has <paramref name="driverBytes"/>: until it
    /// grows there is nothing new to write.</summary>
    public void Loaded(long driverBytes) => _savedBytes = driverBytes;

    /// <summary>Null when <paramref name="file"/> was written by this GPU and driver and is whole, else why it is not
    /// used (Vulkan validates the driver's own header too, but some drivers misbehave on foreign data).</summary>
    public static string? WhyDiscarded(ReadOnlySpan<byte> file, DriverCacheOwner owner)
    {
        if (file.Length < HeaderSize || BinaryPrimitives.ReadUInt32LittleEndian(file) != Magic || BinaryPrimitives.ReadUInt32LittleEndian(file[4..]) != FormatVersion)
        {
            return "discarded (bad header)";
        }

        if (BinaryPrimitives.ReadUInt32LittleEndian(file[8..]) != owner.Vendor || BinaryPrimitives.ReadUInt32LittleEndian(file[12..]) != owner.Device)
        {
            return "discarded (other GPU)";
        }

        if (BinaryPrimitives.ReadUInt32LittleEndian(file[16..]) != owner.DriverVersion || !file.Slice(20, 16).SequenceEqual(owner.CacheUuid))
        {
            return "discarded (driver changed)";
        }

        int length = BinaryPrimitives.ReadInt32LittleEndian(file[36..]);
        if (length <= 0 || length != file.Length - HeaderSize || XxHash64.HashToUInt64(file[HeaderSize..]) != BinaryPrimitives.ReadUInt64LittleEndian(file[40..]))
        {
            return "discarded (corrupted)";
        }

        ReadOnlySpan<byte> data = file[HeaderSize..];
        // the driver's own header: length, version ONE, vendor, device, pipeline cache UUID
        if (data.Length < 32 || BinaryPrimitives.ReadUInt32LittleEndian(data) < 32 || BinaryPrimitives.ReadUInt32LittleEndian(data[4..]) != 1
            || BinaryPrimitives.ReadUInt32LittleEndian(data[8..]) != owner.Vendor || BinaryPrimitives.ReadUInt32LittleEndian(data[12..]) != owner.Device
            || !data.Slice(16, 16).SequenceEqual(owner.CacheUuid))
        {
            return "discarded (driver header mismatch)";
        }

        return null;
    }

    /// <summary>Writes the driver's cache atomically (temporary file, then rename) and logs the size, the time and
    /// <paramref name="reason"/>. The caller serialises the calls.</summary>
    public void Write(string reason)
    {
        long start = Stopwatch.GetTimestamp();
        byte* buffer = null;
        try
        {
            // the shader workers may add pipelines between the size query and the copy: retry on VK_INCOMPLETE
            // (truncated data is not guaranteed to be a valid cache)
            for (int attempt = 0; attempt < 4; attempt++)
            {
                nuint size = 0;
                if (source.Read(ref size, null) != Result.Success || size == 0)
                {
                    return;
                }

                // NVIDIA 546.17 answers "not found" for every pipeline, also for those it makes in 0.3 ms, so its answer
                // alone would write the same 520 MB again. Its cache keeps its size when it has nothing new (measured:
                // the same byte count after 2,468 recorded pipelines); other drivers were not measured
                if (owner.Vendor == NvidiaVendor && (long)size == _savedBytes && File.Exists(path))
                {
                    _unchanged++;
                    return;
                }

                if (size > MaxBytes)
                {
                    ReportLimit(size);
                    return;
                }

                size += size / 8; // headroom for concurrent additions
                // native memory, given back at the end: a managed array this large stays until a full collection
                NativeMemory.Free(buffer);
                buffer = null;
                buffer = (byte*)NativeMemory.Alloc(HeaderSize + size);
                Interlocked.Exchange(ref _heldBytes, HeaderSize + (long)size);
                Result result = source.Read(ref size, buffer + HeaderSize);
                if (result == Result.Success)
                {
                    WriteFile(new Span<byte>(buffer, HeaderSize + (int)size));
                    _savedBytes = (long)size;
                    ReportWrite((long)size, Stopwatch.GetTimestamp() - start, reason);
                    return;
                }

                if (result != Result.Incomplete)
                {
                    return;
                }
            }
        }
        catch (Exception e)
        {
            Log.WarnOnce("vkcache-save", $"[shadercache] saving the driver pipeline cache failed: {e.Message}");
        }
        finally
        {
            NativeMemory.Free(buffer);
            Interlocked.Exchange(ref _heldBytes, 0);
        }
    }

    /// <summary>The writes of the session so far, for the log and the F8 report.</summary>
    public string Describe()
    {
        string writes = _writes == 0
            ? "driver cache not written"
            : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"driver cache written {_writes}x ({TicksToMs(_writeTicks):F0} ms in all; last: {_lastWrite})");
        return _unchanged == 0 ? writes : $"{writes}, {_unchanged}x skipped (nothing new in it)";
    }

    private void WriteFile(Span<byte> file)
    {
        Span<byte> data = file[HeaderSize..];
        BinaryPrimitives.WriteUInt32LittleEndian(file, Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(file[4..], FormatVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(file[8..], owner.Vendor);
        BinaryPrimitives.WriteUInt32LittleEndian(file[12..], owner.Device);
        BinaryPrimitives.WriteUInt32LittleEndian(file[16..], owner.DriverVersion);
        owner.CacheUuid.CopyTo(file[20..]);
        BinaryPrimitives.WriteInt32LittleEndian(file[36..], data.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(file[40..], XxHash64.HashToUInt64(data));
        string temporary = path + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(file);
            stream.Flush(true);
        }

        File.Move(temporary, path, true);
    }

    private void ReportWrite(long bytes, long ticks, string reason)
    {
        _writes++;
        _writeTicks += ticks;
        _lastWrite = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{bytes / 1024} KB in {TicksToMs(ticks):F0} ms, {reason}");
        Info($"[shadercache] driver cache written: {_lastWrite}");
    }

    private void ReportLimit(nuint size)
    {
        if (_limitReported)
        {
            return;
        }

        _limitReported = true;
        Warn($"[shadercache] driver cache not written: {size >> 20} MB is over the limit of {MaxBytes >> 20} MB; the file keeps its earlier pipelines and the new ones are compiled again next time");
    }

    private static double TicksToMs(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
}
