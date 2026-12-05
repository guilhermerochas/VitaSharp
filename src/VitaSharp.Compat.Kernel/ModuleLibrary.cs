namespace VitaSharp.Core.Compat.Kernel;

/// <summary>ModuleMgrForUser: modules the title loads, starts, stops and asks about. Contracts from the open PSPSDK's
/// headers and PPSSPP's measured notes (studied for behaviour only).</summary>
internal static class ModuleLibrary
{
    private const string Name = "ModuleMgrForUser";

    /// <summary>Gives the $gp of the module an address is in; its name is not known.</summary>
    private const uint GetModuleGpByAddressNid = 0xD2FBC957;

    /// <summary>Its NID is not the one of the name the open SDK gives it.</summary>
    private const uint StopUnloadSelfModuleWithStatusNid = 0x8F2DF740;

    // where a load puts the module: the option's fifth word's first byte
    private const uint LoadOptionPosition = 16;
    private const uint LoadOptionSize = 20;
    private const uint PositionLow = 0;
    private const uint PositionHigh = 1;
    private const uint PositionAddress = 2;
    private const uint PositionHighAligned = 4;

    // a start or stop option: size, stack partition, stack size, priority, attributes
    private const uint ThreadOptionSize = 20;
    private const uint ThreadOptionAttributes = 0x00F06000;

    /// <summary>The module information's size with the attributes, the version and the name.</summary>
    private const uint InfoSize = 0x40;
    private const uint LongInfoSize = 0x60;
    private const int InfoSegments = 4;

    public static void Register(CompatLinker linker)
    {
        linker.AddHandler(Name, "sceKernelLoadModule", LoadModule);
        linker.AddHandler(Name, "sceKernelLoadModuleByID", LoadModuleById);
        linker.AddHandler(Name, "sceKernelLoadModuleBufferUsbWlan", LoadModuleBuffer);
        linker.AddHandler(Name, "sceKernelStartModule", StartModule);
        linker.AddHandler(Name, "sceKernelStopModule", StopModule);
        linker.AddHandler(Name, "sceKernelUnloadModule", UnloadModule);
        linker.AddHandler(Name, "sceKernelSelfStopUnloadModule", kernel => StopUnloadSelf(kernel, kernel.Argument(0), 1, 0, 0));
        linker.AddHandler(Name, "sceKernelStopUnloadSelfModule", kernel => StopUnloadSelf(kernel, 0, 0, kernel.Argument(2), kernel.Argument(3)));
        linker.AddHandler(
            Name,
            StopUnloadSelfModuleWithStatusNid,
            "sceKernelStopUnloadSelfModuleWithStatus",
            kernel => StopUnloadSelf(kernel, kernel.Argument(0), 1, kernel.Argument(3), kernel.Argument(4)));
        linker.AddHandler(Name, "sceKernelGetModuleId", kernel => (uint?)kernel.CallingModule()?.Uid ?? CompatKernelError.UnknownModule);
        linker.AddHandler(Name, "sceKernelGetModuleIdByAddress", kernel => (uint?)kernel.FindModuleAt(kernel.Argument(0))?.Uid ?? CompatKernelError.UnknownModule);
        linker.AddHandler(Name, "sceKernelGetModuleIdList", GetModuleIdList);
        linker.AddHandler(Name, "sceKernelQueryModuleInfo", QueryModuleInfo);
        linker.AddHandler(Name, GetModuleGpByAddressNid, "GetModuleGpByAddress", GetModuleGpByAddress);
    }

    /// <summary>(path, flags, option)</summary>
    private static uint LoadModule(CompatKernel kernel)
    {
        uint option = kernel.Argument(2);
        uint problem = FileLibrary.ReadPath(kernel, 0, out string path, out string hostPath);
        return problem != CompatKernelError.Ok
            ? problem
            : kernel.CallHost("LoadModule", path, call => FileLibrary.ReadWholeFile(kernel, call, hostPath, file => LoadRead(kernel, call, file, option)));
    }

    /// <summary>(open file, flags, option): the module is the rest of the file, which stays open.</summary>
    private static uint LoadModuleById(CompatKernel kernel)
    {
        uint option = kernel.Argument(2);
        CompatFile? file = kernel.FindFile(kernel.Argument(0));
        return file is not { CanRead: true, IsStandard: false }
            ? CompatKernelError.BadFileDescriptor
            : kernel.CallHost("LoadModule", file.Path, call => FileLibrary.ReadRest(kernel, call, file.HostId, content => LoadRead(kernel, call, content, option)));
    }

    /// <summary>The file was read (null: it was not, and the call's result is the error).</summary>
    private static void LoadRead(CompatKernel kernel, CompatHostCall call, byte[]? file, uint option)
    {
        if (file != null)
        {
            call.Result = (int)(file.Length == 0 ? CompatKernelError.FileError : Load(kernel, file, option));
        }
    }

    /// <summary>(size, buffer, flags, option)</summary>
    private static uint LoadModuleBuffer(CompatKernel kernel)
    {
        uint size = kernel.Argument(0);
        uint address = kernel.Argument(1);
        if (!CompatKernelMemory.IsUser(address, size))
        {
            return CompatKernelError.IllegalAddress;
        }

        byte[] file = new byte[size];
        kernel.Memory.Read(address, file);
        return Load(kernel, file, kernel.Argument(3));
    }

    private static uint Load(CompatKernel kernel, byte[] file, uint option)
    {
        uint position = PositionLow;
        if (option != 0)
        {
            if (!CompatKernelMemory.IsUser(option, LoadOptionSize))
            {
                return CompatKernelError.IllegalAddress;
            }

            position = kernel.Memory.Read8(option + LoadOptionPosition);
        }

        return position switch
        {
            PositionLow or PositionHigh => kernel.LoadModule(file, position == PositionHigh),
            PositionAddress => CompatKernelError.MemoryBlockAllocationFailed,
            <= PositionHighAligned => CompatKernelError.IllegalAlignment,
            _ => CompatKernelError.IllegalMemoryBlockType,
        };
    }

    /// <summary>(module, argumentSize, arguments, status, option)</summary>
    private static uint StartModule(CompatKernel kernel)
    {
        CompatModule? module = kernel.FindModule((int)kernel.Argument(0));
        uint status = kernel.Argument(3);
        uint problem = ReadCall(kernel, 1, status, kernel.Argument(4), module?.StartThread ?? default, out byte[] arguments, out CompatThreadParameters parameters);
        if (CompatKernelError.IsError(problem))
        {
            return problem;
        }

        if (module == null)
        {
            return CompatKernelError.UnknownModule;
        }

        // only a module that never started can
        if (module.Status != CompatModuleStatus.Loaded)
        {
            return CompatKernelError.Error;
        }

        if (module.Entry != 0)
        {
            return kernel.CallModule(CompatModuleCallKind.Start, module, parameters, arguments, status);
        }

        module.Status = CompatModuleStatus.Started;
        WriteStatus(kernel, status);
        return (uint)module.Uid;
    }

    /// <summary>(module, argumentSize, arguments, status, option)</summary>
    private static uint StopModule(CompatKernel kernel)
    {
        CompatModule? module = kernel.FindModule((int)kernel.Argument(0));
        uint status = kernel.Argument(3);
        uint problem = ReadCall(kernel, 1, status, kernel.Argument(4), module?.StopThread ?? default, out byte[] arguments, out CompatThreadParameters parameters);
        if (CompatKernelError.IsError(problem))
        {
            return problem;
        }

        if (module == null)
        {
            return CompatKernelError.UnknownModule;
        }

        if (module.Status != CompatModuleStatus.Started)
        {
            return StopProblem(module);
        }

        if (module.StopEntry != 0)
        {
            return kernel.CallModule(CompatModuleCallKind.Stop, module, parameters, arguments, status);
        }

        module.Status = CompatModuleStatus.Stopped;
        return CompatKernelError.Ok;
    }

    /// <summary>(module)</summary>
    private static uint UnloadModule(CompatKernel kernel)
    {
        CompatModule? module = kernel.FindModule((int)kernel.Argument(0));
        if (module == null)
        {
            return CompatKernelError.UnknownModule;
        }

        if (module.Status is not CompatModuleStatus.Loaded and not CompatModuleStatus.Stopped)
        {
            return CompatKernelError.NotRemovable;
        }

        kernel.UnloadModule(module);
        return (uint)module.Uid;
    }

    /// <summary>The calling module stops and goes away, and the calling thread ends with <paramref name="exitStatus"/>.
    /// The stop function's arguments are the call's <paramref name="argument"/> and the one after it.</summary>
    private static uint StopUnloadSelf(CompatKernel kernel, uint exitStatus, int argument, uint status, uint option)
    {
        CompatModule? module = kernel.CallingModule();
        uint problem = ReadCall(kernel, argument, status, option, module?.StopThread ?? default, out byte[] arguments, out CompatThreadParameters parameters);
        if (CompatKernelError.IsError(problem))
        {
            return problem;
        }

        // bit 0 of the attributes: a module that stays
        if (module == null || (module.AttributesAndVersion & 1) != 0)
        {
            return CompatKernelError.CannotStop;
        }

        if (module.Status != CompatModuleStatus.Started)
        {
            return StopProblem(module);
        }

        if (module.StopEntry != 0)
        {
            return kernel.CallModule(CompatModuleCallKind.StopAndUnload, module, parameters, arguments, status, exitStatus);
        }

        kernel.UnloadModule(module);
        kernel.EndCurrentThread(exitStatus);
        kernel.DeleteThread(kernel.Current!);
        return CompatKernelError.Ok;
    }

    /// <summary>(buffer, size, count): as many ids as fit, a partial last one included, and how many modules there are.</summary>
    private static uint GetModuleIdList(CompatKernel kernel)
    {
        uint buffer = kernel.Argument(0);
        uint size = kernel.Argument(1);
        uint count = kernel.Argument(2);
        if (!CompatKernelMemory.IsUser(buffer, size) || ((buffer | count) & 3) != 0 || !CompatKernelMemory.IsUser(count, 4))
        {
            return CompatKernelError.IllegalAddress;
        }

        for (int i = 0; i < kernel.Modules.Count && i * 4 < size; i++)
        {
            kernel.Memory.Write32(buffer + ((uint)i * 4), (uint)kernel.Modules[i].Uid);
        }

        kernel.Memory.Write32(count, (uint)kernel.Modules.Count);
        return CompatKernelError.Ok;
    }

    /// <summary>(module, information)</summary>
    private static uint QueryModuleInfo(CompatKernel kernel)
    {
        uint info = kernel.Argument(1);
        if ((info & 3) != 0 || !CompatKernelMemory.IsUser(info, InfoSize))
        {
            return CompatKernelError.IllegalAddress;
        }

        CompatModule? module = kernel.FindModule((int)kernel.Argument(0));
        if (module == null)
        {
            return CompatKernelError.UnknownModule;
        }

        CompatKernelMemory memory = kernel.Memory;
        memory.Write32(info + 4, (uint)module.Segments.Count);
        for (int i = 0; i < InfoSegments; i++)
        {
            CompatModuleSegment segment = i < module.Segments.Count ? module.Segments[i] : default;
            memory.Write32(info + 8 + ((uint)i * 4), segment.Address);
            memory.Write32(info + 24 + ((uint)i * 4), segment.Size);
        }

        memory.Write32(info + 40, module.Entry);
        memory.Write32(info + 44, module.GlobalPointer);
        memory.Write32(info + 48, module.Address);
        memory.Write32(info + 52, module.Sizes.Text);
        memory.Write32(info + 56, module.Sizes.Data);
        memory.Write32(info + 60, module.Sizes.Zeroed);
        if (memory.Read32(info) == LongInfoSize && CompatKernelMemory.IsUser(info, LongInfoSize))
        {
            memory.Write32(info + 64, module.AttributesAndVersion);
            memory.WriteText(info + 68, module.Name, 28);
        }

        return CompatKernelError.Ok;
    }

    /// <summary>(address, result)</summary>
    private static uint GetModuleGpByAddress(CompatKernel kernel)
    {
        uint result = kernel.Argument(1);
        if ((result & 3) != 0 || !CompatKernelMemory.IsUser(result, 4))
        {
            return CompatKernelError.IllegalAddress;
        }

        CompatModule? module = kernel.FindModuleAt(kernel.Argument(0));
        if (module == null)
        {
            return CompatKernelError.UnknownModule;
        }

        kernel.Memory.Write32(result, module.GlobalPointer);
        return CompatKernelError.Ok;
    }

    /// <summary>What stopping a module that is not started answers.</summary>
    private static uint StopProblem(CompatModule module)
    {
        return module.Status switch
        {
            CompatModuleStatus.Loaded => CompatKernelError.NotStarted,
            CompatModuleStatus.Stopped => CompatKernelError.AlreadyStopped,
            _ => CompatKernelError.Error,
        };
    }

    private static void WriteStatus(CompatKernel kernel, uint status)
    {
        if (status != 0)
        {
            kernel.Memory.Write32(status, 0);
        }
    }

    /// <summary>What a start or stop has in common: the function's arguments (their size is argument
    /// <paramref name="argument"/> of the call, their address the next one), where its result goes, and the option, whose
    /// fields win over the module's own thread parameters.</summary>
    private static uint ReadCall(
        CompatKernel kernel, int argument, uint status, uint option, CompatThreadParameters own, out byte[] arguments, out CompatThreadParameters parameters)
    {
        arguments = [];
        parameters = own;
        uint size = kernel.Argument(argument);
        uint address = kernel.Argument(argument + 1);
        if ((status != 0 && ((status & 3) != 0 || !CompatKernelMemory.IsUser(status, 4))) || (option != 0 && !CompatKernelMemory.IsUser(option, ThreadOptionSize)))
        {
            return CompatKernelError.IllegalAddress;
        }

        if (option != 0)
        {
            CompatKernelMemory memory = kernel.Memory;
            uint attributes = memory.Read32(option + 16);
            if ((attributes & ~ThreadOptionAttributes) != 0)
            {
                return CompatKernelError.Error;
            }

            uint stackSize = memory.Read32(option + 8);
            uint priority = memory.Read32(option + 12);
            parameters = new CompatThreadParameters(priority != 0 ? (int)priority : own.Priority, stackSize != 0 ? stackSize : own.StackSize, own.Attributes | attributes);
        }

        if (size == 0 || address == 0)
        {
            return CompatKernelError.Ok;
        }

        // they go onto the new thread's stack
        if (!CompatKernelMemory.IsUser(address, size) || size > CompatKernel.LargestModuleArguments(parameters))
        {
            return CompatKernelError.IllegalAddress;
        }

        arguments = new byte[size];
        kernel.Memory.Read(address, arguments);
        return CompatKernelError.Ok;
    }
}
