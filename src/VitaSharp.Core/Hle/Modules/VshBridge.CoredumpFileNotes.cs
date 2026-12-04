using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;

namespace VitaSharp.Core.Hle.Modules;

// The notes of a .psp2dmp about the dump, the application and the console, and the fibers (os0:bootimage SceCoredump 3.74,
// read in the module, study only):
//   COREFILE_INFO 0x1000 v1 (0x8100173c), the first note: +4 0x13, +8 the kind of dump (2 of a system or root program, else 1).
//   APP_INFO 0x101C v6 (0x81007ae4), the names the request carries: +4 the title ID (10 bytes), +0xE the title (0x80 bytes),
//     +0x8E the application's version ("01.00"), +0x94 the process's word +0x148; 0x100 bytes.
//   HW_INFO 0x101A v4 (0x81001a2c): +4 the product code, +8 the sub code, +0xC the QA flags and +0x1C their name.
//   BUILD_VER_INFO 0x101D v6 (0x81001a14): the 0x200 bytes the module reads from vs0:vsh/etc/index.dat.
//   SYS_DEVICE_INFO 0x102F v0x11 (0x81006d24, 0x81006db8): the game card's and the memory card's information.
//   FIBER_INFO 0x1017 v2 (0x81004fcc): the count and a 0xA8-byte record per fiber or ulthread (+4 its address, +8 its name,
//     +0x28 the rest of SceUlobjMgr's information). A process without any has no note.
// HW_INFO and BUILD_VER_INFO are only of a system or root program, SYS_DEVICE_INFO only of a system program.
public sealed partial class VshBridge
{
    internal const uint NoteCoreFileInfo = 0x1000, NoteAppInfo = 0x101C, NoteHardwareInfo = 0x101A, NoteBuildVersionInfo = 0x101D,
        NoteSystemDeviceInfo = 0x102F, NoteFiberInfo = 0x1017;

    const int FiberRecordSize = 0xA8, FiberInformationSize = 0xA8, AppInfoSize = 0x100, HardwareInfoSize = 0x7C, BuildVersionSize = 0x200;
    const int RequestTitleIdMax = 10, RequestTitleMax = 0x80, FullRequestSize = 0x34;
    const uint UlobjFibers = 1;

    /// <summary>What a dump request says besides the process (the words of a full request, 0x34 bytes).</summary>
    internal sealed record CoredumpRequest(uint Mask, bool RunHandler, byte[] TitleId, byte[] Title, int Version)
    {
        internal static CoredumpRequest Read(uint request, uint defaultMask)
        {
            uint size = GuestMemory.R32(request);
            uint mask = size < 8 ? DumpMaskStacks : GuestMemory.R32(request + 4);
            mask = mask == 0 ? defaultMask : mask;
            if (size < FullRequestSize)
            {
                return new CoredumpRequest(mask, true, [], [], 0);
            }

            // word 10: -1 and -2 leave the process's handler out (0x8100e878)
            return new CoredumpRequest(mask, GuestMemory.R32(request + 0x28) < 0xFFFFFFFE, Text(request + 0x14, RequestTitleIdMax),
                Text(request + 0x1C, RequestTitleMax), (int)GuestMemory.R32(request + 0x24));
        }

        /// <summary>The text of a (length, address) pair.</summary>
        private static byte[] Text(uint pair, int max)
        {
            int length = (int)Math.Min(GuestMemory.R32(pair), (uint)max);
            uint address = GuestMemory.R32(pair + 4);
            return address == 0 || length == 0 ? [] : GuestMemory.ReadSpan(address, length).ToArray();
        }
    }

    private byte[] CoreFileInfo(Emulator process)
    {
        byte[] body = new byte[0x24];
        body[4] = 0x13;
        body[8] = IsSystemOrRootProgram(process) ? (byte)2 : (byte)1;
        return body;
    }

    private bool IsSystemOrRootProgram(Emulator process) =>
        Processmgr.ksceSblACMgrIsSystemProgramThroughEntry(process.Pid) != 0
        || Emu.Hle.Modules.OfType<SystemServicesVsh>().First().ksceSblACMgrIsRootProgramThroughEntry(process.Pid) != 0;

    /// <summary>APP_INFO, then HW_INFO and BUILD_VER_INFO when the process has them.</summary>
    private void AddConsoleNotes(List<byte[]> notes, Emulator process, CoredumpRequest request)
    {
        notes.Add(CoreNote("APP_INFO", NoteAppInfo, 6, AppInfo(process, request)));
        if (IsSystemOrRootProgram(process))
        {
            notes.Add(CoreNote("HW_INFO", NoteHardwareInfo, 4, HardwareInfo()));
            // the module leaves zeros when it cannot read index.dat, which only the security processor deciphers
            notes.Add(CoreNote("BUILD_VER_INFO", NoteBuildVersionInfo, 6, new byte[BuildVersionSize]));
        }
    }

    private byte[] HardwareInfo()
    {
        SystemServicesVsh system = Emu.Hle.Modules.OfType<SystemServicesVsh>().First();
        byte[] body = new byte[HardwareInfoSize];
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(4), system.ksceSblAimgrGetProductCodeThroughEntry());
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(8), system.ksceSblAimgrGetProductSubCodeThroughEntry());
        SystemServicesVsh.QaFlags.CopyTo(body, 0xC);
        return body; // +0x1C: a unit without QA flags has no name for them
    }

    /// <summary>Two records, each with its size, its text, the size and version of its data and whether there is a card.</summary>
    private byte[] SystemDeviceInfo()
    {
        const int GameCardSize = 0x40, MemoryCardSize = 0x70;
        byte[] body = new byte[GameCardSize + MemoryCardSize];
        SystemServicesVsh system = Emu.Hle.Modules.OfType<SystemServicesVsh>().First();
        DeviceRecord(body.AsSpan(0, GameCardSize), "System Device VITA Card Info.", system.CoredumpGameCard());
        DeviceRecord(body.AsSpan(GameCardSize), "System Device Memory Card Info.", system.MsifMediaInfo());
        return body;
    }

    private static void DeviceRecord(Span<byte> record, string title, byte[]? data)
    {
        BinaryPrimitives.WriteInt32LittleEndian(record, record.Length);
        BinaryPrimitives.WriteInt32LittleEndian(record[4..], 0x24);
        Encoding.ASCII.GetBytes(title, record[8..]);
        BinaryPrimitives.WriteUInt16LittleEndian(record[0x28..], (ushort)(record.Length - 0x2C));
        BinaryPrimitives.WriteUInt16LittleEndian(record[0x2A..], 1);
        if (data != null)
        {
            record[0x2C] = 1;
            data.AsSpan(0, Math.Min(data.Length, record.Length - 0x30)).CopyTo(record[0x30..]);
        }
    }

    private byte[] AppInfo(Emulator process, CoredumpRequest request)
    {
        byte[] body = new byte[AppInfoSize];
        request.TitleId.CopyTo(body, 4);
        request.Title.CopyTo(body, 0xE);
        string version = string.Create(CultureInfo.InvariantCulture, $"{request.Version / 100:00}.{request.Version % 100:00}");
        Encoding.ASCII.GetBytes(Truncate(version, 5)).CopyTo(body, 0x8E);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(0x94), Processmgr.DumpWord148(process.Pid));
        return body;
    }

    private static void AddFiberNote(List<byte[]> notes, Emulator process)
    {
        process.Hle.Modules.OfType<Fiber>().FirstOrDefault()?.WriteObjectsForDump();
        DebugPerf objects = process.Hle.Modules.OfType<DebugPerf>().First();
        int count = objects.ksceUlobjMgr_BB11EB2FThroughEntry(process.Pid, 0, 0, 0, UlobjFibers);
        if (count <= 0)
        {
            return;
        }

        uint[] fibers = UlobjList(process, count, (list, max) => objects.ksceUlobjMgr_BB11EB2FThroughEntry(process.Pid, list, max, 0, UlobjFibers));
        byte[] body = new byte[4 + fibers.Length * FiberRecordSize];
        BinaryPrimitives.WriteInt32LittleEndian(body, fibers.Length);
        uint scratch = process.Memory.Alloc(FiberInformationSize, "kernel:coredump-fiber", MemoryRegion.Kernel);
        try
        {
            GuestMemory.Fill(scratch, 0, FiberInformationSize);
            for (int i = 0; i < fibers.Length; i++)
            {
                if (objects.ksceUlobjMgr_8E200387ThroughEntry(process.Pid, fibers[i], scratch) == 0)
                {
                    Span<byte> record = body.AsSpan(4 + i * FiberRecordSize, FiberRecordSize);
                    CopyUlobjRecord(record, scratch, []);
                    ReadOnlySpan<byte> information = GuestMemory.ReadSpan(scratch, FiberInformationSize);
                    information[0x24..0x64].CopyTo(record[0x28..]);
                    information[0x68..0xA8].CopyTo(record[0x68..]);
                }
            }
        }
        finally
        {
            process.Memory.Free(scratch);
        }

        notes.Add(CoreNote("FIBER_INFO", NoteFiberInfo, 2, body));
    }
}
