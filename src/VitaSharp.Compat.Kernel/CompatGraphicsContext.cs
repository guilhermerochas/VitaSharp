using VitaSharp.Core.Compat.Ge;

namespace VitaSharp.Core.Compat.Kernel;

/// <summary>The GE's state in a title's memory: 512 words, the vertex, index and origin addresses in words 5 to 7 (as
/// pspautotests' gpu/ge/break shows), then the commands' last words and the matrices.</summary>
internal static class CompatGraphicsContext
{
    public const uint Size = 512 * 4;

    private const uint AddressWords = 5;
    private const uint AddressCount = 3;
    private const uint StateWords = 16;

    private const uint FirstCommand = GeEngine.PhysicalBase + 0x800;

    /// <summary>The commands, then the matrices.</summary>
    private const uint StateCount = (0xE50 - 0x800) / 4;

    private const uint VertexAddress = GeEngine.PhysicalBase + 0x118;

    public static void Save(GeEngine ge, CompatKernelMemory memory, uint address)
    {
        for (uint i = 0; i < AddressCount; i++)
        {
            memory.Write32(address + ((AddressWords + i) * 4), ge.Read32(VertexAddress + (i * 4)));
        }

        for (uint i = 0; i < StateCount; i++)
        {
            memory.Write32(address + ((StateWords + i) * 4), ge.Read32(FirstCommand + (i * 4)));
        }
    }

    public static void Restore(GeEngine ge, CompatKernelMemory memory, uint address)
    {
        for (uint i = 0; i < AddressCount; i++)
        {
            ge.Write32(VertexAddress + (i * 4), memory.Read32(address + ((AddressWords + i) * 4)));
        }

        for (uint i = 0; i < StateCount; i++)
        {
            ge.Write32(FirstCommand + (i * 4), memory.Read32(address + ((StateWords + i) * 4)));
        }
    }
}
