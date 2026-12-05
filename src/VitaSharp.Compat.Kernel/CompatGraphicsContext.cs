using VitaSharp.Core.Compat.Ge;

namespace VitaSharp.Core.Compat.Kernel;

/// <summary>The GE's state in a title's memory: 512 words, EXEC and the address registers in words 0 to 9 (uofw's ge_int.h;
/// the vertex, index and origin addresses as pspautotests' gpu/ge/break shows), then the commands' last words and the matrices.
/// The CLUT is not in it: as on the console its LOADCLUT runs again, on what its memory has by then.</summary>
internal static class CompatGraphicsContext
{
    public const uint Size = 512 * 4;

    /// <summary>LISTADDR to the second saved origin.</summary>
    private const uint AddressWords = 1;
    private const uint AddressCount = 9;
    private const uint StateWords = 16;

    private const uint FirstCommand = GeEngine.PhysicalBase + 0x800;

    /// <summary>The commands, then the matrices.</summary>
    private const uint StateCount = (0xE50 - 0x800) / 4;

    private const uint Exec = GeEngine.PhysicalBase + 0x100;
    private const uint FirstAddress = GeEngine.PhysicalBase + 0x108;
    private const uint ListAddress = FirstAddress;
    private const uint StallAddress = GeEngine.PhysicalBase + 0x10C;
    private const uint InterruptStatus = GeEngine.PhysicalBase + 0x304;
    private const uint InterruptAcknowledge = GeEngine.PhysicalBase + 0x310;

    /// <summary>A list of two commands: LOADCLUT, if its address is one, and END.</summary>
    private const uint ListWords = StateWords + StateCount;

    public static void Save(GeEngine ge, CompatKernelMemory memory, uint address)
    {
        memory.Write32(address, ge.Read32(Exec));
        for (uint i = 0; i < AddressCount; i++)
        {
            memory.Write32(address + ((AddressWords + i) * 4), ge.Read32(FirstAddress + (i * 4)));
        }

        for (uint i = 0; i < StateCount; i++)
        {
            memory.Write32(address + ((StateWords + i) * 4), ge.Read32(FirstCommand + (i * 4)));
        }

        uint clut = (ge.Command(GeCommand.ClutAddress) & 0x00FFFFFF) | ((ge.Command(GeCommand.ClutAddressUpper) << 8) & 0xFF000000);
        memory.Write32(address + (ListWords * 4), GraphicsLibrary.IsGraphicsMemory(clut) ? ge.Command(GeCommand.LoadClut) : 0);
    }

    public static void Restore(GeEngine ge, CompatKernelMemory memory, uint address)
    {
        for (uint i = 0; i < StateCount; i++)
        {
            ge.Write32(FirstCommand + (i * 4), memory.Read32(address + ((StateWords + i) * 4)));
        }

        RunList(ge, memory, address);
        for (uint i = 0; i < AddressCount; i++)
        {
            ge.Write32(FirstAddress + (i * 4), memory.Read32(address + ((AddressWords + i) * 4)));
        }
    }

    /// <summary>Runs the state's own list, which nobody hears of; it leaves EXEC as it was when the state was saved.</summary>
    private static void RunList(GeEngine ge, CompatKernelMemory memory, uint address)
    {
        uint before = ge.Read32(InterruptStatus);
        memory.Write32(address + ((ListWords + 1) * 4), (uint)GeCommand.End << 24);
        ge.Write32(ListAddress, address + (ListWords * 4));
        ge.Write32(StallAddress, 0);
        ge.Write32(Exec, memory.Read32(address) | GeEngine.ExecRunning);
        ge.Write32(InterruptAcknowledge, ge.Read32(InterruptStatus) & ~before);
    }
}
