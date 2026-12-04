using System.Buffers.Binary;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;

namespace VitaSharp.Core.Hle.Modules;

// The libult note of a .psp2dmp (os0:bootimage SceCoredump 3.74, read in the module, study only). The data comes from
// SceUlobjMgrForDriver, which reads the objects the process's libult put in its table:
//   ULT_INFO 0x1018 v2 (0x8100958c): the runtime count, then per runtime a 0x34-byte record (0x81005118: +4 the
//     runtime, +8 its name, +0x28 and +0x2C the information's +0x24 and +0x28, +0x30 its live ulthreads) followed by a
//     0x44-byte record per ulthread (0x810051fc: +4 the ulthread, +8 its name, +0x28 its state and the rest of the
//     information). An object that cannot be read has a zero record. A process without runtimes has no note.
public sealed partial class VshBridge
{
    internal const uint NoteUltInfo = 0x1018;

    const int UltRuntimeRecordSize = 0x34, UltThreadRecordSize = 0x44, UlobjInfoSize = 0x40;
    const uint UlobjRuntimes = 3;

    private static void AddUltNotes(List<byte[]> notes, Emulator process)
    {
        DebugPerf objects = process.Hle.Modules.OfType<DebugPerf>().First();
        int count = objects.ksceUlobjMgr_BB11EB2FThroughEntry(process.Pid, 0, 0, 0, UlobjRuntimes);
        if (count > 0)
        {
            notes.Add(CoreNote("ULT_INFO", NoteUltInfo, 2, UltInfo(objects, process, count)));
        }
    }

    private static byte[] UltInfo(DebugPerf objects, Emulator process, int count, List<int>? runtimes = null)
    {
        using var body = new MemoryStream();
        using var writer = new BinaryWriter(body);
        writer.Write(count);
        uint scratch = process.Memory.Alloc(UlobjInfoSize, "kernel:coredump-ulobj", MemoryRegion.Kernel);
        try
        {
            foreach (uint runtime in UlobjList(process, count, (list, max) => objects.ksceUlobjMgr_BB11EB2FThroughEntry(process.Pid, list, max, 0, UlobjRuntimes)))
            {
                int threads = Math.Max(0, objects.ksceUlobjMgr_3D6E2EF3ThroughEntry(process.Pid, runtime, 0, 0, 0));
                byte[] record = new byte[UltRuntimeRecordSize];
                if (objects.ksceUlobjMgr_525A9BDBThroughEntry(process.Pid, runtime, scratch) == 0)
                {
                    CopyUlobjRecord(record, scratch, [0x24, 0x28]);
                    BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(0x30), threads);
                }

                writer.Flush();
                runtimes?.Add((int)body.Position);
                writer.Write(record);
                foreach (uint thread in UlobjList(process, threads, (list, max) => objects.ksceUlobjMgr_3D6E2EF3ThroughEntry(process.Pid, runtime, list, max, 0)))
                {
                    record = new byte[UltThreadRecordSize];
                    if (objects.ksceUlobjMgr_FFC8C811ThroughEntry(process.Pid, thread, runtime, scratch) == 0)
                    {
                        CopyUlobjRecord(record, scratch, [0x2C, 0x30, 0x38, 0x34, 0x3C, 0x28]);
                    }

                    writer.Write(record);
                }
            }
        }
        finally
        {
            process.Memory.Free(scratch);
        }

        writer.Flush();
        return body.ToArray();
    }

    /// <summary>The record of an object's information: +4 the object, +8 its name (at most 31 bytes), then from +0x28 the
    /// information's words at <paramref name="words"/>.</summary>
    private static void CopyUlobjRecord(Span<byte> record, uint information, ReadOnlySpan<int> words)
    {
        ReadOnlySpan<byte> source = GuestMemory.ReadSpan(information, UlobjInfoSize);
        source.Slice(0x20, 4).CopyTo(record[4..]);
        ReadOnlySpan<byte> name = source[..0x1F];
        int length = name.IndexOf((byte)0);
        name[..(length < 0 ? name.Length : length)].CopyTo(record[8..]);
        for (int i = 0; i < words.Length; i++)
        {
            source.Slice(words[i], 4).CopyTo(record[(0x28 + i * 4)..]);
        }
    }

    /// <summary>The addresses a SceUlobjMgr list call writes, at most <paramref name="count"/>.</summary>
    private static uint[] UlobjList(Emulator process, int count, Func<uint, uint, int> read)
    {
        if (count == 0)
        {
            return [];
        }

        uint list = process.Memory.Alloc((uint)count * 4, "kernel:coredump-ulobj", MemoryRegion.Kernel);
        try
        {
            uint[] addresses = new uint[Math.Clamp(read(list, (uint)count), 0, count)];
            for (int i = 0; i < addresses.Length; i++)
            {
                addresses[i] = GuestMemory.R32(list + (uint)i * 4);
            }

            return addresses;
        }
        finally
        {
            process.Memory.Free(list);
        }
    }
}
