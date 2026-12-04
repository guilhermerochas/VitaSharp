using VitaSharp.Core.Firmware;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Loader;
using VitaSharp.Core.Memory;

namespace VitaSharp.Core.Hle.Modules;

// The memory of a .psp2dmp (os0:bootimage SceCoredump 3.74, read in the module, study only): the entries 0x4002 and 0x4003
// of the module's table are PT_LOAD segments, not notes. The request's mask (its word 1) chooses one of them (0x8100e3c8):
//   0x1EF0: entry 0x4003, the process's memory blocks.
//   any other: entry 0x4002, what a stack trace needs: the pages of each module's exception tables (0x81010650), the
//     threads' stacks (at most 500 threads) and the memory around the addresses in the crashed thread's registers and in
//     the first 0x200 bytes of its stack (0x810109c0: at most 16 windows of 0x2000 bytes).
// A request without a mask takes 0x1EF0 when /CONFIG/COREDUMP/dump_level is 1, else 0xF (0x81006a34). No note but
// SYSTEM_INFO2 looks at the mask. (In a 0x1EF0 dump the module also writes the segments of 0x4002, as PT_NULL: the same
// bytes a second time, left out here.)
public sealed partial class VshBridge
{
    internal const uint DumpMaskStacks = 0xF, DumpMaskBlocks = 0x1EF0;

    const uint SegmentStacks = 0x4002, SegmentBlocks = 0x4003;
    const uint DumpPage = 0x1000, PointerWindow = 0x2000, PointerStackBytes = 0x200;
    const int MaxDumpedStacks = 500, MaxPointerWindows = 16;

    /// <summary>The memory a dump carries: the table's entry that chose it and its segments, in the order of the file.</summary>
    internal sealed record CoredumpMemory(uint Type, IReadOnlyList<(uint Address, uint Size)> Segments)
    {
        internal uint Size => (uint)Segments.Sum(segment => (long)segment.Size);
    }

    /// <summary>The mask of a request that names none.</summary>
    private uint DefaultDumpMask() =>
        Registry.For(Emu.Options.FsRoot).TryGetInt("/CONFIG/COREDUMP", "dump_level", out int level) && level == 1 ? DumpMaskBlocks : DumpMaskStacks;

    private CoredumpMemory DumpedMemory(Emulator process, IReadOnlyList<GuestMemory.Block> blocks, uint mask)
    {
        if (mask == DumpMaskBlocks)
        {
            return new CoredumpMemory(SegmentBlocks, blocks.Select(block => (block.Address, block.Size)).ToList());
        }

        List<(uint Address, uint Size)> segments = [];
        foreach (LoadedModule module in UserModules(process))
        {
            AddExceptionTables(segments, module);
        }

        using (AddressSpace.Use(process.Space))
        {
            List<GuestThread> threads = process.Kernel.Threads.OrderBy(t => t.Uid).ToList();
            foreach (GuestThread thread in threads.Take(MaxDumpedStacks))
            {
                AddStack(segments, thread);
            }

            if (threads.Find(thread => CrashRecord(process.Pid, thread.Uid) != null) is { } crashed)
            {
                AddPointerWindows(segments, crashed, blocks);
            }
        }

        return new CoredumpMemory(SegmentStacks, segments);
    }

    /// <summary>The pages of a module's exception index and tables; one segment when they touch the same pages.</summary>
    private static void AddExceptionTables(List<(uint Address, uint Size)> segments, LoadedModule module)
    {
        (uint Start, uint End) index = Pages(module.ExidxTop, module.ExidxEnd);
        (uint Start, uint End) table = Pages(module.ExtabTop, module.ExtabEnd);
        if (index.End != 0 && table.End != 0 && table.Start < index.End && index.Start < table.End)
        {
            index = (Math.Min(index.Start, table.Start), Math.Max(index.End, table.End));
            table = default;
        }

        AddRange(segments, index);
        AddRange(segments, table);
    }

    /// <summary>The whole pages from <paramref name="start"/> to <paramref name="end"/>; none for an empty range.</summary>
    private static (uint Start, uint End) Pages(uint start, uint end) =>
        start == 0 || start >= end ? default : (start & ~(DumpPage - 1), GuestMemory.AlignUp(end, DumpPage));

    private static void AddRange(List<(uint Address, uint Size)> segments, (uint Start, uint End) range)
    {
        if (range.End != 0 && !segments.Contains((range.Start, range.End - range.Start)))
        {
            segments.Add((range.Start, range.End - range.Start));
        }
    }

    /// <summary>The stack the thread runs on when its TLS words 2 and 3 (top and bottom) name one that holds its stack
    /// pointer (0x810015ec), then its own.</summary>
    private static unsafe void AddStack(List<(uint Address, uint Size)> segments, GuestThread thread)
    {
        uint top = GuestMemory.R32(thread.TlsBase + 2 * 4);
        uint bottom = GuestMemory.R32(thread.TlsBase + 3 * 4);
        uint stackPointer = thread.Core.State->R[13];
        if (bottom < top && bottom <= stackPointer && stackPointer <= top && GuestMemory.IsMapped(bottom))
        {
            AddRange(segments, Pages(bottom, top));
        }

        AddRange(segments, (thread.StackAddr, thread.StackAddr + thread.StackSize));
    }

    private static unsafe void AddPointerWindows(List<(uint Address, uint Size)> segments, GuestThread thread, IReadOnlyList<GuestMemory.Block> blocks)
    {
        List<uint> pointers = [];
        for (int register = 0; register < 16; register++)
        {
            pointers.Add(thread.Core.State->R[register]);
        }

        uint stackPointer = thread.Core.State->R[13];
        uint stackEnd = Math.Min(thread.StackAddr + thread.StackSize, stackPointer + PointerStackBytes);
        for (uint address = stackPointer; address >= thread.StackAddr && address + 4 <= stackEnd; address += 4)
        {
            pointers.Add(GuestMemory.R32(address));
        }

        SortedDictionary<uint, uint> windows = new();
        foreach (GuestMemory.Block block in blocks)
        {
            foreach (uint pointer in pointers)
            {
                if (pointer - block.Address < block.Size && windows.Count < MaxPointerWindows)
                {
                    uint middle = (pointer + DumpPage / 2) & ~(DumpPage - 1);
                    uint start = Math.Max(middle - PointerWindow / 2, block.Address);
                    windows.TryAdd(start, Math.Min(PointerWindow, block.Address + block.Size - start));
                }
            }
        }

        (uint Start, uint End) merged = default;
        foreach ((uint start, uint size) in windows)
        {
            if (merged.End != 0 && start <= merged.End)
            {
                merged.End = Math.Max(merged.End, start + size);
                continue;
            }

            AddRange(segments, merged);
            merged = (start, start + size);
        }

        AddRange(segments, merged);
    }
}
