namespace VitaSharp.Core.Compat.Kernel;

/// <summary>A pool of pieces of any size: units of 8 bytes, each piece with one unit in front of it. A piece comes from the
/// end of the next free run that fits, after the last one used.</summary>
internal sealed class CompatVariablePool : CompatWaitObject
{
    public const uint Unit = 8;

    /// <summary>The console's own words at the two ends of the pool.</summary>
    public const uint Overhead = 0x20;

    private const uint FirstRunOffset = 0x18;
    private const uint AttributeOrderMask = 0x300;

    private readonly uint _end;
    private readonly List<(uint Address, uint Units)> _free;
    private readonly Dictionary<uint, uint> _taken = [];

    /// <summary>The free run the search starts after.</summary>
    private uint _last;

    public CompatVariablePool(string name, uint attributes, uint address, uint size)
        : base(name, attributes)
    {
        Address = address;
        Size = size - Overhead;
        _end = address + size - Unit;
        _last = address + FirstRunOffset;
        _free = [(_last, Size / Unit)];
    }

    public override string TypeName => "variable pool";

    public uint Address { get; }

    /// <summary>The bytes the pieces may take, their units in front included.</summary>
    public uint Size { get; }

    public uint FreeBytes => Size - ((uint)_taken.Values.Sum(units => units) * Unit);

    /// <summary>First come, first served, and nobody goes past one that waits.</summary>
    public bool InOrder => (Attributes & AttributeOrderMask) == 0;

    public override void Transfer(CompatStateStream stream)
    {
        base.Transfer(stream);
        stream.Values(_free);
        stream.Values(_taken);
        _last = stream.Value(_last);
    }

    public override bool TryGive(CompatKernel kernel, CompatThread thread)
    {
        uint units = ((thread.Wait.Value + Unit - 1) / Unit) + 1;
        int after = _free.FindIndex(run => run.Address > _last);
        int first = after < 0 ? 0 : after;
        for (int i = 0; i < _free.Count; i++)
        {
            int index = (first + i) % _free.Count;
            (uint address, uint runUnits) = _free[index];
            if (runUnits < units)
            {
                continue;
            }

            _last = index == 0 ? _end : _free[index - 1].Address;
            if (runUnits == units)
            {
                _free.RemoveAt(index);
            }
            else
            {
                _free[index] = (address, runUnits - units);
            }

            uint piece = address + ((runUnits - units) * Unit) + Unit;
            _taken[piece] = units;
            kernel.Memory.TryWrite32(thread.Wait.ResultAddress, piece);
            return true;
        }

        return false;
    }

    /// <summary>Takes a piece back; false when it is none of the pool's.</summary>
    public bool Free(uint piece)
    {
        if (!_taken.Remove(piece, out uint units))
        {
            return false;
        }

        uint address = piece - Unit;
        int after = _free.FindIndex(run => run.Address > address);
        int index = after < 0 ? _free.Count : after;
        _last = index == 0 ? _end : _free[index - 1].Address;
        if (index < _free.Count && address + (units * Unit) == _free[index].Address)
        {
            units += _free[index].Units;
            _free.RemoveAt(index);
        }

        if (index > 0 && _free[index - 1].Address + (_free[index - 1].Units * Unit) == address)
        {
            _free[index - 1] = (_free[index - 1].Address, _free[index - 1].Units + units);
        }
        else
        {
            _free.Insert(index, (address, units));
        }

        return true;
    }

    /// <summary>The first in the queue gave up: the ones behind it may have what they want.</summary>
    public override void QueueMoved(CompatKernel kernel)
    {
        if (InOrder)
        {
            kernel.Serve(this, inOrder: true);
        }
    }
}

/// <summary>ThreadManForUser's variable pools. Contracts from the open PSPSDK's headers and PPSSPP's measured notes
/// (studied for behaviour only).</summary>
internal static class VariablePoolLibrary
{
    private const string Name = "ThreadManForUser";
    private const uint AttributeHigh = 0x4000;
    private const uint AttributesKnown = 0x3FF | AttributeHigh;
    private const uint TooSmall = 0x30;
    private const uint SizeForTooSmall = 0x1000;
    private const uint TooLarge = 0x80000000;

    public static void Register(CompatLinker linker)
    {
        linker.AddHandler(Name, "sceKernelCreateVpl", Create);
        linker.AddHandler(Name, "sceKernelDeleteVpl", Delete);
        linker.AddHandler(Name, "sceKernelAllocateVpl", kernel => Allocate(kernel, callbacks: false));
        linker.AddHandler(Name, "sceKernelAllocateVplCB", kernel => Allocate(kernel, callbacks: true));
        linker.AddHandler(Name, "sceKernelTryAllocateVpl", TryAllocate);
        linker.AddHandler(Name, "sceKernelFreeVpl", Free);
        linker.AddHandler(Name, "sceKernelCancelVpl", Cancel);
        linker.AddHandler(Name, "sceKernelReferVplStatus", GetStatus);
    }

    /// <summary>(name, partition, attributes, size, option)</summary>
    private static uint Create(CompatKernel kernel)
    {
        string? name = kernel.Memory.ReadName(kernel.Argument(0));
        if (name == null)
        {
            return CompatKernelError.Error;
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

        uint size = kernel.Argument(3);
        if (size is 0 or >= TooLarge)
        {
            return size == 0 ? CompatKernelError.IllegalMemorySize : CompatKernelError.NoMemory;
        }

        size = size <= TooSmall ? SizeForTooSmall : (size + CompatVariablePool.Unit - 1) / CompatVariablePool.Unit * CompatVariablePool.Unit;
        bool allocated = kernel.UserPartition.TryAllocate(size, (attributes & AttributeHigh) != 0, CompatMemoryPartition.Granularity, out uint address);
        return allocated ? kernel.AddObject(new CompatVariablePool(name, attributes, address, size)) : CompatKernelError.NoMemory;
    }

    /// <summary>(pool)</summary>
    private static uint Delete(CompatKernel kernel)
    {
        CompatVariablePool? pool = kernel.FindObject<CompatVariablePool>(kernel.Argument(0));
        if (pool == null)
        {
            return CompatKernelError.UnknownVariablePoolId;
        }

        kernel.UserPartition.Free(pool.Address);
        return kernel.DeleteObject(pool);
    }

    /// <summary>(pool, size, where the piece's address goes, timeout)</summary>
    private static uint Allocate(CompatKernel kernel, bool callbacks)
    {
        uint problem = Check(kernel, out CompatVariablePool? pool);
        return pool == null || problem != CompatKernelError.Ok
            ? problem
            : kernel.TakeOrWait(pool, kernel.Argument(1), kernel.Argument(2), kernel.Argument(3), callbacks, pool.InOrder);
    }

    /// <summary>(pool, size, where the piece's address goes): this one does go past the ones that wait.</summary>
    private static uint TryAllocate(CompatKernel kernel)
    {
        uint problem = Check(kernel, out CompatVariablePool? pool);
        if (pool == null || problem != CompatKernelError.Ok)
        {
            return problem;
        }

        return kernel.TryTake(pool, kernel.Argument(1), kernel.Argument(2)) ? CompatKernelError.Ok : CompatKernelError.NoMemory;
    }

    /// <summary>(pool, piece)</summary>
    private static uint Free(CompatKernel kernel)
    {
        uint piece = kernel.Argument(1);
        if (piece != 0 && !CompatKernelMemory.IsUser(piece, 1))
        {
            return CompatKernelError.IllegalAddress;
        }

        CompatVariablePool? pool = kernel.FindObject<CompatVariablePool>(kernel.Argument(0));
        if (pool == null)
        {
            return CompatKernelError.UnknownVariablePoolId;
        }

        if (!pool.Free(piece))
        {
            return CompatKernelError.IllegalMemoryBlock;
        }

        kernel.Serve(pool, pool.InOrder);
        return CompatKernelError.Ok;
    }

    /// <summary>(pool, number of waiting threads)</summary>
    private static uint Cancel(CompatKernel kernel)
    {
        CompatVariablePool? pool = kernel.FindObject<CompatVariablePool>(kernel.Argument(0));
        return pool == null ? CompatKernelError.UnknownVariablePoolId : kernel.CancelWaits(pool, kernel.Argument(1));
    }

    /// <summary>(pool, status)</summary>
    private static uint GetStatus(CompatKernel kernel)
    {
        CompatVariablePool? pool = kernel.FindObject<CompatVariablePool>(kernel.Argument(0));
        return pool == null
            ? CompatKernelError.UnknownVariablePoolId
            : kernel.Memory.WriteStatus(kernel.Argument(1), pool.Name, [pool.Attributes, pool.Size, pool.FreeBytes, kernel.WaiterCount(pool)]);
    }

    private static uint Check(CompatKernel kernel, out CompatVariablePool? pool)
    {
        pool = kernel.FindObject<CompatVariablePool>(kernel.Argument(0));
        if (pool == null)
        {
            return CompatKernelError.UnknownVariablePoolId;
        }

        return kernel.Argument(1) == 0 || kernel.Argument(1) > pool.Size ? CompatKernelError.IllegalMemorySize : CompatKernelError.Ok;
    }
}
