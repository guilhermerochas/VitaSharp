namespace VitaSharp.Core.Compat.Kernel;

/// <summary>A pool of blocks of one size.</summary>
internal sealed class CompatFixedPool(string name, uint attributes, uint address, uint blockSize, uint spacing, int blockCount)
    : CompatWaitObject(name, attributes)
{
    private readonly bool[] _taken = new bool[blockCount];
    private int _next;

    public override string TypeName => "fixed pool";

    public uint Address => address;

    public uint BlockSize => blockSize;

    public uint BlockCount => (uint)blockCount;

    /// <summary>From one block to the next.</summary>
    public uint Spacing => spacing;

    public uint FreeCount => (uint)_taken.Count(taken => !taken);

    public override void Transfer(CompatStateStream stream)
    {
        base.Transfer(stream);
        stream.Fixed(_taken);
        _next = stream.Value(_next);
    }

    /// <summary>The next free block after the last one given, so that a freed one rests.</summary>
    public override bool TryGive(CompatKernel kernel, CompatThread thread)
    {
        for (int i = 0; i < blockCount; i++)
        {
            int block = (_next + i) % blockCount;
            if (!_taken[block])
            {
                _taken[block] = true;
                _next = block + 1;
                kernel.Memory.TryWrite32(thread.Wait.ResultAddress, address + ((uint)block * spacing));
                return true;
            }
        }

        return false;
    }

    /// <summary>Takes a block back; false when it is none of the taken ones.</summary>
    public bool Free(uint block)
    {
        uint index = (block - address) / spacing;
        if (block < address || index >= blockCount || !_taken[index])
        {
            return false;
        }

        _taken[index] = false;
        return true;
    }
}

/// <summary>ThreadManForUser's fixed pools. Contracts from the open PSPSDK's headers and PPSSPP's measured notes (studied
/// for behaviour only).</summary>
internal static class FixedPoolLibrary
{
    private const string Name = "ThreadManForUser";
    private const uint AttributeHigh = 0x4000;
    private const uint AttributesKnown = 0xFF | CompatWaitObject.AttributeByPriority | AttributeHigh;
    private const uint SmallestAlignment = 4;
    private const uint OptionSize = 8;

    public static void Register(CompatLinker linker)
    {
        linker.AddHandler(Name, "sceKernelCreateFpl", Create);
        linker.AddHandler(Name, "sceKernelDeleteFpl", Delete);
        linker.AddHandler(Name, "sceKernelAllocateFpl", kernel => Allocate(kernel, callbacks: false));
        linker.AddHandler(Name, "sceKernelAllocateFplCB", kernel => Allocate(kernel, callbacks: true));
        linker.AddHandler(Name, "sceKernelTryAllocateFpl", TryAllocate);
        linker.AddHandler(Name, "sceKernelFreeFpl", Free);
        linker.AddHandler(Name, "sceKernelCancelFpl", Cancel);
        linker.AddHandler(Name, "sceKernelReferFplStatus", GetStatus);
    }

    /// <summary>(name, partition, attributes, block size, blocks, option)</summary>
    private static uint Create(CompatKernel kernel)
    {
        string? name = kernel.Memory.ReadName(kernel.Argument(0));
        if (name == null)
        {
            return CompatKernelError.NoMemory;
        }

        uint problem = MemoryLibrary.CheckPoolPartition(kernel.Argument(1));
        if (problem != CompatKernelError.Ok)
        {
            return problem;
        }

        uint attributes = kernel.Argument(2);
        if ((attributes & ~AttributesKnown) != 0)
        {
            return CompatKernelError.IllegalAttributes;
        }

        uint blockSize = kernel.Argument(3);
        uint blocks = kernel.Argument(4);
        if (blockSize == 0 || blocks == 0)
        {
            return CompatKernelError.IllegalMemorySize;
        }

        uint alignment = ReadAlignment(kernel, kernel.Argument(5));
        if (!uint.IsPow2(alignment))
        {
            return CompatKernelError.IllegalArgument;
        }

        ulong spacing = ((ulong)blockSize + alignment - 1) / alignment * alignment;
        if (spacing > uint.MaxValue || spacing * blocks > uint.MaxValue)
        {
            return CompatKernelError.IllegalMemorySize;
        }

        bool allocated = kernel.UserPartition.TryAllocate((uint)spacing * blocks, (attributes & AttributeHigh) != 0, CompatMemoryPartition.Granularity, out uint address);
        return allocated
            ? kernel.AddObject(new CompatFixedPool(name, attributes, address, blockSize, (uint)spacing, (int)blocks))
            : CompatKernelError.NoMemory;
    }

    /// <summary>The blocks' alignment: the option's (size, alignment), at least a word.</summary>
    private static uint ReadAlignment(CompatKernel kernel, uint option)
    {
        bool given = (option & 3) == 0 && CompatKernelMemory.IsUser(option, OptionSize) && kernel.Memory.Read32(option) >= 4;
        uint alignment = given ? kernel.Memory.Read32(option + 4) : 0;
        return alignment is 0 or 1 or 2 ? SmallestAlignment : alignment;
    }

    /// <summary>(pool)</summary>
    private static uint Delete(CompatKernel kernel)
    {
        CompatFixedPool? pool = kernel.FindObject<CompatFixedPool>(kernel.Argument(0));
        if (pool == null)
        {
            return CompatKernelError.UnknownFixedPoolId;
        }

        kernel.UserPartition.Free(pool.Address);
        return kernel.DeleteObject(pool);
    }

    /// <summary>(pool, where the block's address goes, timeout)</summary>
    private static uint Allocate(CompatKernel kernel, bool callbacks)
    {
        CompatFixedPool? pool = kernel.FindObject<CompatFixedPool>(kernel.Argument(0));
        return pool == null
            ? CompatKernelError.UnknownFixedPoolId
            : kernel.TakeOrWait(pool, 0, kernel.Argument(1), kernel.Argument(2), callbacks);
    }

    /// <summary>(pool, where the block's address goes)</summary>
    private static uint TryAllocate(CompatKernel kernel)
    {
        CompatFixedPool? pool = kernel.FindObject<CompatFixedPool>(kernel.Argument(0));
        if (pool == null)
        {
            return CompatKernelError.UnknownFixedPoolId;
        }

        return kernel.TryTake(pool, 0, kernel.Argument(1)) ? CompatKernelError.Ok : CompatKernelError.NoMemory;
    }

    /// <summary>(pool, block)</summary>
    private static uint Free(CompatKernel kernel)
    {
        CompatFixedPool? pool = kernel.FindObject<CompatFixedPool>(kernel.Argument(0));
        if (kernel.Argument(1) > CompatKernelMemory.UserEnd)
        {
            return CompatKernelError.IllegalAddress;
        }

        if (pool == null)
        {
            return CompatKernelError.UnknownFixedPoolId;
        }

        if (!pool.Free(kernel.Argument(1)))
        {
            return CompatKernelError.IllegalMemoryBlock;
        }

        kernel.Serve(pool);
        return CompatKernelError.Ok;
    }

    /// <summary>(pool, number of waiting threads)</summary>
    private static uint Cancel(CompatKernel kernel)
    {
        CompatFixedPool? pool = kernel.FindObject<CompatFixedPool>(kernel.Argument(0));
        return pool == null ? CompatKernelError.UnknownFixedPoolId : kernel.CancelWaits(pool, kernel.Argument(1));
    }

    /// <summary>(pool, status)</summary>
    private static uint GetStatus(CompatKernel kernel)
    {
        CompatFixedPool? pool = kernel.FindObject<CompatFixedPool>(kernel.Argument(0));
        return pool == null
            ? CompatKernelError.UnknownFixedPoolId
            : kernel.Memory.WriteStatus(
                kernel.Argument(1), pool.Name, [pool.Attributes, pool.BlockSize, pool.BlockCount, pool.FreeCount, kernel.WaiterCount(pool)]);
    }
}
