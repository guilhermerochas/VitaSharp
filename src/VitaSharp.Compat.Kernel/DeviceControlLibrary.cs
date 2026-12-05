namespace VitaSharp.Core.Compat.Kernel;

/// <summary>What sceIoDevctl and sceIoIoctl ask a driver: a command and its two buffers.</summary>
internal readonly record struct CompatControl(uint Command, uint Input, uint InputSize, uint Output, uint OutputSize)
{
    /// <summary>The titles' programs may not use these.</summary>
    private const uint KernelOnly = 0x8000;

    private const uint KernelAddress = 0x80000000;

    /// <summary>How an asynchronous operation keeps it.</summary>
    public ulong PackedInput => Command | ((ulong)Input << 32);

    public ulong PackedSizes => InputSize | ((ulong)OutputSize << 32);

    /// <summary>The command's number and the sizes, for the F8.</summary>
    public string Description => FormattableString.Invariant($"0x{Command:X8}, input {InputSize} bytes, output {OutputSize} bytes");

    /// <summary>From the calling thread's second argument on.</summary>
    public static CompatControl Read(CompatKernel kernel)
    {
        return new CompatControl(kernel.Argument(1), kernel.Argument(2), kernel.Argument(3), kernel.Argument(4), kernel.Argument(5));
    }

    public static CompatControl Unpack(CompatFileOperation operation)
    {
        return new CompatControl((uint)operation.First, (uint)(operation.First >> 32), (uint)operation.Second, 0, (uint)(operation.Second >> 32));
    }

    /// <summary>What the file manager refuses before any driver sees it.</summary>
    public uint Problem()
    {
        uint addresses = Input | InputSize | (Input + InputSize) | Output | OutputSize | (Output + OutputSize);
        if ((addresses & KernelAddress) != 0)
        {
            return CompatKernelError.IllegalAddress;
        }

        return (Command & KernelOnly) != 0 ? CompatKernelError.IllegalPermission : CompatKernelError.Ok;
    }

    public bool HasInput(uint size)
    {
        return InputSize >= size && CompatKernelMemory.IsUser(Input, size);
    }

    public bool HasOutput(uint size)
    {
        return OutputSize >= size && CompatKernelMemory.IsUser(Output, size);
    }
}

/// <summary>
/// IoFileMgrForUser's sceIoDevctl and sceIoIoctl. The memory stick's drivers answer almost everything themselves (PPSSPP's
/// notes, pspautotests' mstick and io/fatmsdevctl): the stick is always in. ScePspemu's file server knows one device command
/// and one file command (NPXS10028 3.74) and stops the emulation at any other, so no other one goes there.
/// </summary>
internal static class DeviceControlLibrary
{
    private const string Name = "IoFileMgrForUser";

    private const uint ReadDriverState = 0x02025801;
    private const uint ReadInserted = 0x02025806;
    private const uint RegisterCardCallback = 0x02015804;
    private const uint UnregisterCardCallback = 0x02015805;
    private const uint RegisterCallback = 0x02415821;
    private const uint UnregisterCallback = 0x02415822;
    private const uint ReadAssigned = 0x02425823;
    private const uint ReadWriteProtected = 0x02425824;
    private const uint ReadSpace = 0x02425818;

    /// <summary>A directory's entries are only the ones whose name fits a pattern ("*.txt").</summary>
    private const uint SetNameFilter = 0x02415050;

    private const uint StateWithStick = 4;
    private const uint Inserted = 1;

    /// <summary>Clusters, free ones, free ones again, a sector's bytes, a cluster's sectors.</summary>
    private const int SpaceSize = 0x14;

    private const uint WordSize = sizeof(uint);
    private const int PatternSize = 0x100;

    /// <summary>The filters ScePspemu keeps; one more stops it.</summary>
    private const int MostFilters = 32;

    public static void Register(CompatLinker linker)
    {
        linker.AddHandler(Name, "sceIoDevctl", ControlDevice);
        linker.AddHandler(Name, "sceIoIoctl", ControlOpenFile);
    }

    /// <summary>(file, command, input, its size, output, its size): the checks the asynchronous call has too.</summary>
    public static uint ReadFileControl(CompatKernel kernel, out CompatFile file, out CompatControl control)
    {
        control = CompatControl.Read(kernel);
        file = null!;
        uint problem = control.Problem();
        return problem != CompatKernelError.Ok ? problem : FileLibrary.FindFile(kernel, kernel.Argument(0), CompatFileRights.Write, busyToo: false, out file);
    }

    public static uint ControlFile(CompatKernel kernel, CompatFile file, CompatControl control)
    {
        if (file.IsStandard)
        {
            return CompatKernelError.Ok;
        }

        return control.Command == SetNameFilter && file.IsDirectory && !CompatKernel.IsFlash(file.Path)
            ? FilterNames(kernel, file, control)
            : kernel.RefuseControl(file.Path, control, CompatKernelError.FunctionNotSupported);
    }

    private static uint ControlOpenFile(CompatKernel kernel)
    {
        uint problem = ReadFileControl(kernel, out CompatFile file, out CompatControl control);
        return problem != CompatKernelError.Ok ? problem : ControlFile(kernel, file, control);
    }

    /// <summary>(the pattern's address, 4 bytes): the first one counts until the directory closes.</summary>
    private static uint FilterNames(CompatKernel kernel, CompatFile directory, CompatControl control)
    {
        string? pattern = control.InputSize == WordSize && control.HasInput(WordSize)
            ? kernel.Memory.ReadText(kernel.Memory.ReadUnaligned32(control.Input), PatternSize - 1)
            : null;
        if (pattern == null)
        {
            return CompatKernelError.InvalidArgument;
        }

        if (directory.IsFiltered)
        {
            return CompatKernelError.Ok;
        }

        return kernel.FilteredDirectories < MostFilters ? kernel.CallHost("ControlFile", directory.Path, Steps) : CompatKernelError.TooManyFiles;

        IEnumerator<CompatHostRequest> Steps(CompatHostCall call)
        {
            directory.IsFiltered = true;
            kernel.Memory.Write32(call.Data, kernel.WritePath(call.Path, pattern));
            yield return new CompatHostRequest(CompatHostCommand.ControlFile, directory.HostId, SetNameFilter, call.Data, WordSize);
        }
    }

    /// <summary>(device, command, input, its size, output, its size)</summary>
    private static uint ControlDevice(CompatKernel kernel)
    {
        string? text = kernel.Memory.ReadText(kernel.Argument(0), CompatHostCall.PathSize);
        CompatControl control = CompatControl.Read(kernel);
        uint problem = text == null ? CompatKernelError.IllegalAddress : control.Problem();
        if (problem != CompatKernelError.Ok)
        {
            return problem;
        }

        if (kernel.InInterrupt)
        {
            return CompatKernelError.IllegalContext;
        }

        // the PSP's own names of its drivers
        string path = kernel.FullPath(text!);
        int device = path.IndexOf(':', StringComparison.Ordinal);
        switch (device < 0 ? "" : path[..device].ToUpperInvariant())
        {
            case "":
                return CompatKernelError.NoCurrentDirectory;
            case "MS0":
            case "MEMSTICK":
            case "MSCMHC0":
                return ControlCard(kernel, control) ?? ControlFileSystem(kernel, path, control);
            case "FATMS0":
                return ControlFileSystem(kernel, path, control);
            case "FLASH0":
                return kernel.RefuseControl(path, control, CompatKernelError.UnsupportedOperation);
            default:
                return kernel.RefuseControl(path, control, CompatKernelError.NoDevice);
        }
    }

    /// <summary>The stick's slot; null: not one of its commands.</summary>
    private static uint? ControlCard(CompatKernel kernel, CompatControl control)
    {
        switch (control.Command)
        {
            case ReadDriverState:
                return Answer(kernel, control, StateWithStick, CompatKernelError.StickBadParameters);
            case ReadInserted:
                return Answer(kernel, control, Inserted, CompatKernelError.StickBadParameters);
            case RegisterCardCallback:
                return control.Output == 0 ? AddCallback(kernel, control, CompatKernelError.StickBadParameters) : CompatKernelError.StickBadParameters;
            case UnregisterCardCallback:
                return RemoveCallback(kernel, control, CompatKernelError.StickBadParameters);
            default:
                return null;
        }
    }

    /// <summary>The stick's file system.</summary>
    private static uint ControlFileSystem(CompatKernel kernel, string path, CompatControl control)
    {
        switch (control.Command)
        {
            case RegisterCallback:
                return AddCallback(kernel, control, CompatKernelError.InvalidArgument);
            case UnregisterCallback:
                return RemoveCallback(kernel, control, CompatKernelError.InvalidArgument);
            case ReadAssigned:
                // whatever size the title says
                return Answer(kernel, control with { OutputSize = WordSize }, Inserted, CompatKernelError.InvalidArgument);
            case ReadWriteProtected:
                return Answer(kernel, control, 0, CompatKernelError.InvalidArgument);
            case ReadSpace:
                return AnswerSpace(kernel, path, control);
            default:
                return kernel.RefuseControl(path, control, CompatKernelError.UnsupportedOperation);
        }
    }

    private static uint Answer(CompatKernel kernel, CompatControl control, uint value, uint problem)
    {
        if (!control.HasOutput(WordSize))
        {
            return problem;
        }

        kernel.Memory.Write(control.Output, BitConverter.GetBytes(value));
        return CompatKernelError.Ok;
    }

    /// <summary>(the callback's id): it is told at once that the stick is in.</summary>
    private static uint AddCallback(CompatKernel kernel, CompatControl control, uint problem)
    {
        if (!control.HasInput(WordSize))
        {
            return problem;
        }

        CompatCallback? callback = kernel.FindCallback(kernel.Memory.ReadUnaligned32(control.Input));
        if (callback == null || !kernel.AddStickCallback(callback))
        {
            return CompatKernelError.InvalidArgument;
        }

        callback.NotifyCount++;
        callback.NotifyArgument = Inserted;
        return CompatKernelError.Ok;
    }

    private static uint RemoveCallback(CompatKernel kernel, CompatControl control, uint problem)
    {
        if (!control.HasInput(WordSize))
        {
            return problem;
        }

        return kernel.RemoveStickCallback(kernel.Memory.ReadUnaligned32(control.Input)) ? CompatKernelError.Ok : CompatKernelError.InvalidArgument;
    }

    /// <summary>(the address of where the answer's address is): ScePspemu's answer, the Vita's own space.</summary>
    private static uint AnswerSpace(CompatKernel kernel, string path, CompatControl control)
    {
        uint place = control.HasInput(WordSize) ? kernel.Memory.ReadUnaligned32(control.Input) : 0;
        return CompatKernelMemory.IsUser(place, SpaceSize) ? kernel.CallHost("ControlDevice", path, Steps) : CompatKernelError.InvalidArgument;

        IEnumerator<CompatHostRequest> Steps(CompatHostCall call)
        {
            yield return new CompatHostRequest(CompatHostCommand.ControlDevice, kernel.WritePath(call.Path, ""), ReadSpace, 0, 0, call.Data, SpaceSize);
            if (call.Answer >= 0)
            {
                byte[] space = new byte[SpaceSize];
                kernel.Memory.Read(call.Data, space);
                kernel.Memory.Write(place, space);
            }
        }
    }
}
