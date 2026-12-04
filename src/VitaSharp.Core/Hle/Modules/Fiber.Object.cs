using System.Globalization;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;

namespace VitaSharp.Core.Hle.Modules;

// The SceFiber object as libfiber 3.74 lays it out in the game's memory (read in the module, study only): the core dump
// and the debugger read it there through SceUlobjMgr. 0x80 bytes:
//   +0 the XOR of the words from +8, +4 the state, +8 the entry and +0xC its argument (each with a key), +0x10 the context
//   area and +0x14 its size, +0x18 the name (with a key), +0x38 the registers saved at the last switch out, +0x3C the thread
//   that runs it, +0x40 the flags, +0x44 its index in the process's table of objects (with a key), +0x48 the context area's
//   end and +0x4C its start.
// The saved registers (0x70 bytes) are on the fiber's own stack: sp, r4-r11, lr, d8-d15, fpscr. VitaSharp keeps the contexts
// in the host, so a switch writes nothing here: the state and the registers are put in the object when a dump is written.
public sealed unsafe partial class Fiber
{
    /// <summary>Prefix of context.txt's lines of the fibers the threads run.</summary>
    internal const string CapturePrefix = "fiber: ";

    const uint ObjectIdle = 0x5A5A5A5A, ObjectRunning = 0x5AA55AA5, ObjectFinalized = 0xA5A5A5A5;
    const uint EntryKey = 0x963C5AA5, ArgumentKey = 0xA5369C5A, IndexKey = 0xA5694C5A;
    const uint ObjectSize = 0x80, SavedRegistersSize = 0x70, SavedRegistersBelowStack = 0x98;
    const uint FlagNotInTable = 1, FlagSizeCheck = 0x10;
    const int MaxCaptureLines = 32;

    /// <summary>The process's table of user-level objects (found at the first fiber).</summary>
    DebugPerf? _objects;

    DebugPerf? Objects => _objects ??= FindObjects();

    DebugPerf? FindObjects()
    {
        foreach (HleModule module in Emu.Hle.Modules)
        {
            if (module is DebugPerf objects)
            {
                return objects;
            }
        }

        return null;
    }

    /// <summary>A new fiber's object, in the process's table (an index above it when the table is full).</summary>
    void CreateObject(FiberObj fiber, uint flags)
    {
        uint index = DebugPerf.UlobjNoIndex;
        if ((flags & FlagNotInTable) == 0)
        {
            Objects?.AddUserObject(fiber.Address, 0, out index);
        }

        GuestMemory.Fill(fiber.Address, 0, ObjectSize);
        GuestMemory.W32(fiber.Address + 0x40, _sizeCheck ? flags | FlagSizeCheck : flags);
        GuestMemory.W32(fiber.Address + 0x44, index ^ IndexKey);
        WriteObject(fiber, ObjectIdle, 0, 0);
    }

    /// <summary>Takes a finalized fiber out of the table. An object of a save state of a build without the layout has no
    /// index.</summary>
    void DeleteObject(uint address)
    {
        if (HasObject(address))
        {
            GuestMemory.W32(address + 4, ObjectFinalized);
            Objects?.RemoveUserObject(GuestMemory.R32(address + 0x44) ^ IndexKey);
        }
    }

    static bool HasObject(uint address) => GuestMemory.R32(address + 4) is ObjectIdle or ObjectRunning;

    static void WriteObject(FiberObj fiber, uint state, uint savedRegisters, uint thread)
    {
        uint address = fiber.Address;
        GuestMemory.W32(address + 8, fiber.Entry ^ EntryKey);
        GuestMemory.W32(address + 0xC, fiber.ArgOnInitialize ^ ArgumentKey);
        GuestMemory.W32(address + 0x10, fiber.ContextAddr);
        GuestMemory.W32(address + 0x14, fiber.ContextSize);
        WriteObjectName(address, fiber.Name);
        GuestMemory.W32(address + 0x38, savedRegisters);
        GuestMemory.W32(address + 0x3C, thread);
        GuestMemory.W32(address + 0x48, fiber.ContextAddr + fiber.ContextSize);
        GuestMemory.W32(address + 0x4C, fiber.ContextAddr);
        WriteChecksum(address);
        GuestMemory.W32(address + 4, state);
    }

    static void WriteObjectName(uint address, string name)
    {
        Span<byte> text = GuestMemory.Span(address + 0x18, 0x20);
        text.Clear();
        System.Text.Unicode.Utf8.FromUtf16(name, text[..0x1F], out _, out _);
        for (uint index = 0; index < 8; index++)
        {
            uint word = address + 0x18 + index * 4;
            GuestMemory.W32(word, GuestMemory.R32(word) ^ DebugPerf.UlobjNameKey((int)index));
        }
    }

    static void WriteChecksum(uint address)
    {
        uint checksum = 0;
        for (uint offset = 8; offset < ObjectSize; offset += 4)
        {
            checksum ^= GuestMemory.R32(address + offset);
        }

        GuestMemory.W32(address, checksum);
    }

    /// <summary>Puts every fiber's state in its object, as libfiber has it: the thread that runs it, or the registers of one
    /// that switched out (below its stack pointer, where libfiber's own frame is). The process is suspended.</summary>
    internal void WriteObjectsForDump()
    {
        lock (_fibers)
        {
            using (AddressSpace.Use(Emu.Space))
            {
                foreach (FiberObj fiber in _fibers.Values)
                {
                    if (!GuestMemory.IsMapped(fiber.Address) || !GuestMemory.IsMapped(fiber.Address + ObjectSize - 1) || !HasObject(fiber.Address))
                    {
                        continue;
                    }

                    if (fiber.Status == Status.Running)
                    {
                        WriteObject(fiber, ObjectRunning, 0, (uint)(RunningThread(fiber)?.Uid ?? 0));
                    }
                    else
                    {
                        WriteObject(fiber, ObjectIdle, WriteSavedRegisters(fiber), 0);
                    }
                }
            }
        }
    }

    GuestThread? RunningThread(FiberObj fiber)
    {
        foreach ((GuestThread thread, ThreadFibers fibers) in _threads)
        {
            if (ReferenceEquals(fibers.Current, fiber))
            {
                return thread;
            }
        }

        return null;
    }

    /// <summary>The address of the registers; 0 for a fiber that starts at its entry when it runs.</summary>
    static uint WriteSavedRegisters(FiberObj fiber)
    {
        uint address = fiber.Context.R[13] - SavedRegistersBelowStack;
        if (fiber.Status != Status.Suspended || fiber.ContextAddr == 0
            || !GuestMemory.IsMapped(address) || !GuestMemory.IsMapped(address + SavedRegistersSize - 1))
        {
            return 0;
        }

        GuestMemory.W32(address, fiber.Context.R[13]);
        for (uint register = 4; register <= 11; register++)
        {
            GuestMemory.W32(address + (register - 3) * 4, fiber.Context.R[(int)register]);
        }

        GuestMemory.W32(address + 0x24, fiber.Context.R[15] | fiber.Context.Thumb);
        for (uint register = 8; register <= 15; register++)
        {
            GuestMemory.Write(address + 0x28 + (register - 8) * 8, fiber.Context.D[(int)register]);
        }

        GuestMemory.W32(address + 0x68, fiber.Context.Fpscr);
        GuestMemory.W32(address + 0x6C, 0);
        return address;
    }

    /// <summary>Every fiber's name and state, for the notes of the F8 capture: read from here and not from the objects in the
    /// game's memory, which only a dump of a suspended process may bring up to date.</summary>
    internal List<(string Name, string State)> FibersForCapture()
    {
        lock (_fibers)
        {
            return _fibers.Values.Select(fiber => (fiber.Name, string.Create(CultureInfo.InvariantCulture,
                $"address=0x{fiber.Address:X} {fiber.Status} entry=0x{fiber.Entry:X} context=0x{fiber.ContextAddr:X} context-size=0x{fiber.ContextSize:X}"))).ToList();
        }
    }

    /// <summary>The F8 capture's lines: the fiber each thread runs and how many wait for their turn. Empty without
    /// fibers.</summary>
    internal static List<string> CaptureLines(Emulator process)
    {
        List<string> lines = [];
        if (process.Hle.Modules.OfType<Fiber>().FirstOrDefault() is not { } module)
        {
            return lines;
        }

        lock (module._fibers)
        {
            foreach ((GuestThread thread, ThreadFibers fibers) in module._threads.OrderBy(t => t.Key.Uid))
            {
                if (fibers.Current is { } fiber && lines.Count < MaxCaptureLines)
                {
                    lines.Add(string.Create(CultureInfo.InvariantCulture,
                        $"{CapturePrefix}thread {thread.Name} (0x{thread.Uid:X}) runs '{fiber.Name}' at 0x{fiber.Address:X8}, entry 0x{fiber.Entry:X8}"));
                }
            }

            if (module._fibers.Count > 0)
            {
                int suspended = module._fibers.Values.Count(f => f.Status == Status.Suspended);
                lines.Add(string.Create(CultureInfo.InvariantCulture, $"{CapturePrefix}{module._fibers.Count} fibers, {suspended} switched out"));
            }

            foreach (FiberObj fiber in module._fibers.Values)
            {
                if (fiber.StackOverflowed && lines.Count < MaxCaptureLines)
                {
                    lines.Add(string.Create(CultureInfo.InvariantCulture,
                        $"{CapturePrefix}the stack of '{fiber.Name}' at 0x{fiber.ContextAddr:X8} ({fiber.ContextSize} bytes) overflowed"));
                }
            }
        }

        return lines;
    }
}
