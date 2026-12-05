namespace VitaSharp.Core.Compat.Kernel;

/// <summary>IoFileMgrForUser's asynchronous calls: each file does one operation at a time, and keeps its 64-bit result
/// until it is taken. The answers are the ones pspautotests' io/async recorded on a PSP, the order of the checks uOFW's
/// iofilemgr (studied for behaviour only).</summary>
internal static class AsyncFileLibrary
{
    private const string Name = "IoFileMgrForUser";

    /// <summary>From this SDK version on a result has to have somewhere to go.</summary>
    private const uint ResultNeededSdk = 0x05070000;

    private const int BestPriority = 0x08;
    private const int WorstPriority = 0x77;
    private const uint EveryFile = 0xFFFFFFFF;
    private const uint StillBusy = 1;

    public static void Register(CompatLinker linker)
    {
        linker.AddHandler(Name, "sceIoOpenAsync", Open);
        linker.AddHandler(Name, "sceIoCloseAsync", Close);
        linker.AddHandler(Name, "sceIoReadAsync", kernel => Transfer(kernel, CompatHostCommand.Read));
        linker.AddHandler(Name, "sceIoWriteAsync", kernel => Transfer(kernel, CompatHostCommand.Write));
        linker.AddHandler(Name, "sceIoLseekAsync", kernel => kernel.WideResult((int)Seek(kernel, kernel.WideArgument(2), kernel.Argument(4))));
        linker.AddHandler(Name, "sceIoLseek32Async", kernel => Seek(kernel, (ulong)(int)kernel.Argument(1), kernel.Argument(2)));
        linker.AddHandler(Name, "sceIoWaitAsync", kernel => TakeResult(kernel, kernel.Argument(1), waits: true));
        linker.AddHandler(Name, "sceIoWaitAsyncCB", kernel => TakeResult(kernel, kernel.Argument(1), waits: true, callbacks: true));
        linker.AddHandler(Name, "sceIoPollAsync", kernel => TakeResult(kernel, kernel.Argument(1), waits: false));
        linker.AddHandler(Name, "sceIoGetAsyncStat", kernel => TakeResult(kernel, kernel.Argument(2), waits: kernel.Argument(1) == 0));
        linker.AddHandler(Name, "sceIoSetAsyncCallback", SetCallback);
        linker.AddHandler(Name, "sceIoChangeAsyncPriority", ChangePriority);
        linker.AddHandler(Name, "sceIoCancel", Cancel);
        linker.AddHandler(Name, "sceIoIoctlAsync", Control);
    }

    /// <summary>(path, flags, mode): the file has its id at once.</summary>
    private static uint Open(CompatKernel kernel)
    {
        uint problem = FileLibrary.ReadPath(kernel, 0, out string path, out string hostPath);
        if (problem != CompatKernelError.Ok)
        {
            return problem;
        }

        if (kernel.InInterrupt)
        {
            return CompatKernelError.IllegalContext;
        }

        if (!kernel.HasRoomForFile)
        {
            return CompatKernelError.TooManyFiles;
        }

        CompatFile file = kernel.AddFile(null, path, kernel.Argument(1), isDirectory: false);
        kernel.QueueFileOperation(file, CompatHostCommand.Open, kernel.Argument(2), hostPath: hostPath);
        return (uint)file.Id;
    }

    /// <summary>(file)</summary>
    private static uint Close(CompatKernel kernel)
    {
        uint problem = FindFreeFile(kernel, FileLibrary.CloseRight(kernel), out CompatFile file);
        if (problem == CompatKernelError.Ok)
        {
            kernel.QueueFileOperation(file, CompatHostCommand.Close);
        }

        return problem;
    }

    /// <summary>(file, data, size)</summary>
    private static uint Transfer(CompatKernel kernel, CompatHostCommand command)
    {
        uint address = kernel.Argument(1);
        uint size = kernel.Argument(2);
        if (address != 0 && !CompatKernelMemory.IsUser(address, size))
        {
            return CompatKernelError.IllegalAddress;
        }

        uint problem = FindFreeFile(kernel, command == CompatHostCommand.Read ? CompatFileRights.Read : CompatFileRights.Write, out CompatFile file);
        if (problem != CompatKernelError.Ok)
        {
            return problem;
        }

        if (!(command == CompatHostCommand.Read ? file.CanRead : file.CanWrite))
        {
            return CompatKernelError.BadFileDescriptor;
        }

        kernel.QueueFileOperation(file, command, address, size);
        return CompatKernelError.Ok;
    }

    /// <summary>(file, offset, from where)</summary>
    private static uint Seek(CompatKernel kernel, ulong offset, uint origin)
    {
        uint problem = FindFreeFile(kernel, CompatFileRights.Read, out CompatFile file);
        if (problem != CompatKernelError.Ok)
        {
            return problem;
        }

        if (origin > FileLibrary.SeekEnd)
        {
            return CompatKernelError.InvalidSeek;
        }

        kernel.QueueFileOperation(file, CompatHostCommand.Seek, offset, origin);
        return CompatKernelError.Ok;
    }

    /// <summary>(file, command, input, its size, output, its size)</summary>
    private static uint Control(CompatKernel kernel)
    {
        uint problem = DeviceControlLibrary.ReadFileControl(kernel, out CompatFile file, out CompatControl control);
        if (problem == CompatKernelError.Ok)
        {
            kernel.QueueFileOperation(file, CompatHostCommand.ControlFile, control.PackedInput, control.PackedSizes);
        }

        return problem;
    }

    /// <summary>(file, ...): the result of its operation goes to <paramref name="result"/>. One that is there is taken even
    /// where a thread may not wait, and before any callback.</summary>
    private static uint TakeResult(CompatKernel kernel, uint result, bool waits, bool callbacks = false)
    {
        bool hasPlace = result == 0 ? kernel.CompiledSdkVersion < ResultNeededSdk : CompatKernelMemory.IsUser(result, sizeof(ulong));
        if (!hasPlace)
        {
            return CompatKernelError.IllegalAddress;
        }

        uint problem = FileLibrary.FindFile(kernel, kernel.Argument(0), CompatFileRights.Read, busyToo: true, out CompatFile file);
        if (problem != CompatKernelError.Ok)
        {
            return problem;
        }

        CompatFileOperation? operation = kernel.OperationOf(file);
        if (operation is not { State: not CompatFileOperationState.None })
        {
            return CompatKernelError.NoAsyncOperation;
        }

        if (kernel.TryTake(operation, 0, result))
        {
            return CompatKernelError.Ok;
        }

        if (!waits)
        {
            return StillBusy;
        }

        kernel.WaitFor(CompatWaitKind.Object, operation.Uid, 0, callbacks);
        return CompatKernelError.Ok;
    }

    /// <summary>(file, callback, argument)</summary>
    private static uint SetCallback(CompatKernel kernel)
    {
        CompatCallback? callback = kernel.FindCallback(kernel.Argument(1));
        if (callback == null)
        {
            return CompatKernelError.IllegalArgument;
        }

        uint problem = FileLibrary.FindFile(kernel, kernel.Argument(0), CompatFileRights.Write, busyToo: true, out CompatFile file);
        if (problem == CompatKernelError.Ok)
        {
            file.CallbackUid = callback.Uid;
            file.CallbackArgument = kernel.Argument(2);
        }

        return problem;
    }

    /// <summary>(file, priority): -1 is every file opened from now on; the priority -1 is the asking thread's.</summary>
    private static uint ChangePriority(CompatKernel kernel)
    {
        int priority = (int)kernel.Argument(1);
        if (priority is not -1 and (< BestPriority or > WorstPriority))
        {
            return CompatKernelError.IllegalPriority;
        }

        if (kernel.Argument(0) == EveryFile)
        {
            kernel.AsyncPriority = priority;
            return CompatKernelError.Ok;
        }

        uint problem = FileLibrary.FindFile(kernel, kernel.Argument(0), CompatFileRights.Write, busyToo: true, out CompatFile file);
        if (problem == CompatKernelError.Ok)
        {
            kernel.ChangeAsyncPriority(file, priority);
        }

        return problem;
    }

    /// <summary>(file): the memory stick cannot.</summary>
    private static uint Cancel(CompatKernel kernel)
    {
        uint problem = FileLibrary.FindFile(kernel, kernel.Argument(0), CompatFileRights.Cancel, busyToo: true, out _);
        return problem != CompatKernelError.Ok ? problem : CompatKernelError.UnsupportedOperation;
    }

    private static uint FindFreeFile(CompatKernel kernel, CompatFileRights right, out CompatFile file)
    {
        uint problem = FileLibrary.FindFile(kernel, kernel.Argument(0), right, busyToo: false, out file);
        return problem == CompatKernelError.Ok && file.IsDirectory ? CompatKernelError.BadFileDescriptor : problem;
    }
}
