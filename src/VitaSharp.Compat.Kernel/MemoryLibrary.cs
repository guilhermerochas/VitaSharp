namespace VitaSharp.Core.Compat.Kernel;

/// <summary>SysMemUserForUser: blocks of the user partition.</summary>
internal static class MemoryLibrary
{
    private const string Name = "SysMemUserForUser";

    /// <summary>The user partition has two numbers.</summary>
    private const uint UserPartitionId = 2;
    private const uint UserPartitionMirrorId = 6;

    private const uint TypeLow = 0;
    private const uint TypeHigh = 1;
    private const uint TypeAddress = 2;
    private const uint TypeLowAligned = 3;
    private const uint TypeHighAligned = 4;

    /// <summary>The development kits with a call of their own to say which one it was.</summary>
    private static readonly string[] s_sdkVersions = ["", "370", "380_390", "395", "401_402", "500_505", "507", "600_602", "603_605", "606"];

    public static void Register(CompatLinker linker)
    {
        linker.AddHandler(Name, "sceKernelAllocPartitionMemory", AllocPartitionMemory);
        linker.AddHandler(Name, "sceKernelFreePartitionMemory", FreePartitionMemory);
        linker.AddHandler(Name, "sceKernelGetBlockHeadAddr", GetBlockHeadAddress);
        linker.AddHandler(Name, "sceKernelMaxFreeMemSize", kernel => kernel.UserPartition.LargestFreeBytes);
        linker.AddHandler(Name, "sceKernelTotalFreeMemSize", kernel => kernel.UserPartition.FreeBytes);
        linker.AddHandler(Name, "sceKernelGetCompiledSdkVersion", kernel => kernel.CompiledSdkVersion);
        foreach (string versions in s_sdkVersions)
        {
            linker.AddHandler(Name, "sceKernelSetCompiledSdkVersion" + versions, SetCompiledSdkVersion);
        }
    }

    /// <summary>What a pool in a partition answers when the title may not have memory there.</summary>
    public static uint CheckPoolPartition(uint partition)
    {
        return partition switch
        {
            UserPartitionId or UserPartitionMirrorId => CompatKernelError.Ok,
            0 or > UserPartitionMirrorId => CompatKernelError.IllegalArgument,
            _ => CompatKernelError.IllegalPermission,
        };
    }

    /// <summary>(version): what the title was built with.</summary>
    private static uint SetCompiledSdkVersion(CompatKernel kernel)
    {
        kernel.CompiledSdkVersion = kernel.Argument(0);
        return CompatKernelError.Ok;
    }

    /// <summary>(partition, name, type, size, address or alignment)</summary>
    private static uint AllocPartitionMemory(CompatKernel kernel)
    {
        uint type = kernel.Argument(2);
        uint size = kernel.Argument(3);
        uint place = kernel.Argument(4);
        if (type > TypeHighAligned)
        {
            return CompatKernelError.IllegalMemoryBlockType;
        }

        bool aligned = type is TypeLowAligned or TypeHighAligned;
        if (aligned && !uint.IsPow2(place))
        {
            return CompatKernelError.IllegalAlignment;
        }

        if (kernel.Argument(0) is not UserPartitionId and not UserPartitionMirrorId)
        {
            return CompatKernelError.IllegalArgument;
        }

        if (kernel.Argument(1) == 0)
        {
            return CompatKernelError.Error;
        }

        uint address = place / CompatMemoryPartition.Granularity * CompatMemoryPartition.Granularity;
        bool allocated = type == TypeAddress
            ? kernel.UserPartition.TryAllocateAt(address, size)
            : kernel.UserPartition.TryAllocate(size, type is TypeHigh or TypeHighAligned, aligned ? place : CompatMemoryPartition.Granularity, out address);
        return allocated ? (uint)kernel.AddMemoryBlock(address) : CompatKernelError.MemoryBlockAllocationFailed;
    }

    /// <summary>(block)</summary>
    private static uint FreePartitionMemory(CompatKernel kernel)
    {
        return kernel.RemoveMemoryBlock((int)kernel.Argument(0)) ? CompatKernelError.Ok : CompatKernelError.UnknownUid;
    }

    /// <summary>(block)</summary>
    private static uint GetBlockHeadAddress(CompatKernel kernel)
    {
        return kernel.MemoryBlockAddress((int)kernel.Argument(0)) ?? CompatKernelError.UnknownUid;
    }
}
