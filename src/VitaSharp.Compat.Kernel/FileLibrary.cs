namespace VitaSharp.Core.Compat.Kernel;

/// <summary>IoFileMgrForUser and StdioForUser: the standard output is the kernel's; files and directories are
/// ScePspemu's, which answers with the console's error codes. What the kernel checks itself answers as a PSP does (the
/// pspautotests recordings of io/file).</summary>
internal static class FileLibrary
{
    private const string Name = "IoFileMgrForUser";
    private const string StandardName = "StdioForUser";

    private const uint FlagRead = 1;
    public const uint SeekEnd = 2;

    /// <summary>Up to this SDK version a file closes with an asynchronous operation under way.</summary>
    private const uint CloseWhileBusySdk = 0x02060010;

    /// <summary>Before this SDK version a title closes the standard files too.</summary>
    private const uint OwnCloseSdk = 0x03050010;

    /// <summary>A file's status; its last 0x18 bytes are the driver's and the title's stay as they were.</summary>
    private const uint StatusSize = 0x58;
    private const int WrittenStatusSize = 0x40;

    /// <summary>A directory entry: the status, the name and the title's pointer to room for the short name.</summary>
    private const uint EntrySize = 0x160;
    private const int EntryNameSize = 0x100;
    private const uint EntryPointerOffset = 0x158;

    public static void Register(CompatLinker linker)
    {
        linker.AddHandler(StandardName, "sceKernelStdin", _ => 0);
        linker.AddHandler(StandardName, "sceKernelStdout", _ => 1);
        linker.AddHandler(StandardName, "sceKernelStderr", _ => 2);
        linker.AddHandler(Name, "sceIoOpen", kernel => Open(kernel, CompatHostCommand.Open, kernel.Argument(1), kernel.Argument(2)));
        linker.AddHandler(Name, "sceIoClose", kernel => Close(kernel, CompatHostCommand.Close));
        linker.AddHandler(Name, "sceIoRead", Read);
        linker.AddHandler(Name, "sceIoWrite", Write);
        linker.AddHandler(Name, "sceIoLseek", Seek);
        linker.AddHandler(Name, "sceIoLseek32", kernel => Seek(kernel, (int)kernel.Argument(1), kernel.Argument(2)));
        linker.AddHandler(Name, "sceIoRemove", kernel => CallWithPath(kernel, CompatHostCommand.Remove));
        linker.AddHandler(Name, "sceIoMkdir", kernel => CallWithPath(kernel, CompatHostCommand.MakeDirectory, kernel.Argument(1)));
        linker.AddHandler(Name, "sceIoRmdir", kernel => CallWithPath(kernel, CompatHostCommand.RemoveDirectory));
        linker.AddHandler(Name, "sceIoRename", Rename);
        linker.AddHandler(Name, "sceIoChdir", ChangeDirectory);
        linker.AddHandler(Name, "sceIoGetstat", GetStatus);
        linker.AddHandler(Name, "sceIoChstat", ChangeStatus);
        linker.AddHandler(Name, "sceIoDopen", kernel => Open(kernel, CompatHostCommand.OpenDirectory, 0, 0));
        linker.AddHandler(Name, "sceIoDread", ReadDirectory);
        linker.AddHandler(Name, "sceIoDclose", kernel => Close(kernel, CompatHostCommand.CloseDirectory));
    }

    /// <summary>The steps that read a whole file; <paramref name="done"/> gets its bytes, or null with the error in the
    /// call's result, and may set the result.</summary>
    public static IEnumerator<CompatHostRequest> ReadWholeFile(CompatKernel kernel, CompatHostCall call, string path, Action<byte[]?> done)
    {
        yield return new CompatHostRequest(CompatHostCommand.Open, kernel.WritePath(call.Path, path), FlagRead);
        if (call.Answer < 0)
        {
            done(null);
            yield break;
        }

        uint file = (uint)call.Answer;
        byte[]? content = null;
        IEnumerator<CompatHostRequest> reads = ReadRest(kernel, call, file, read => content = read);
        while (reads.MoveNext())
        {
            yield return reads.Current;
        }

        long lastRead = call.Answer;
        yield return new CompatHostRequest(CompatHostCommand.Close, file);
        call.Result = lastRead;
        done(content);
    }

    /// <summary>The same for what is left of an open file, which stays open.</summary>
    public static IEnumerator<CompatHostRequest> ReadRest(CompatKernel kernel, CompatHostCall call, uint file, Action<byte[]?> done)
    {
        using MemoryStream content = new();
        do
        {
            yield return new CompatHostRequest(CompatHostCommand.Read, file, call.Data, CompatHostCall.DataSize);
            byte[] piece = new byte[Math.Max(0, call.Answer)];
            kernel.Memory.Read(call.Data, piece);
            content.Write(piece);
        }
        while (call.Answer > 0);

        done(call.Answer < 0 ? null : content.ToArray());
    }

    /// <summary>Reads the path an argument of the call points at: whole, and as the file server calls it; or the error.</summary>
    public static uint ReadPath(CompatKernel kernel, int argument, out string path, out string hostPath)
    {
        path = "";
        hostPath = "";
        string? text = kernel.Memory.ReadText(kernel.Argument(argument), CompatHostCall.PathSize);
        if (text == null)
        {
            return CompatKernelError.IllegalAddress;
        }

        path = kernel.FullPath(text);
        return kernel.ResolvePath(text, out hostPath);
    }

    /// <summary>The file of an id; or the error: there is none, an interrupt handler asks, it is busy with an asynchronous
    /// operation (its result not taken yet), or it does not allow the call.</summary>
    public static uint FindFile(CompatKernel kernel, uint id, CompatFileRights right, bool busyToo, out CompatFile file)
    {
        file = kernel.FindFile(id)!;
        if (file == null)
        {
            return CompatKernelError.BadFileDescriptor;
        }

        if (kernel.InInterrupt)
        {
            return CompatKernelError.IllegalContext;
        }

        if (!busyToo && IsBusy(kernel, file))
        {
            return CompatKernelError.AsyncBusy;
        }

        return (file.Rights & right) != 0 ? CompatKernelError.Ok : CompatKernelError.IllegalPermission;
    }

    /// <summary>The right a title needs to close a file.</summary>
    public static CompatFileRights CloseRight(CompatKernel kernel)
    {
        return kernel.CompiledSdkVersion < OwnCloseSdk ? CompatFileRights.All : CompatFileRights.Close;
    }

    private static bool IsBusy(CompatKernel kernel, CompatFile file)
    {
        return kernel.OperationOf(file) is { State: not CompatFileOperationState.None };
    }

    /// <summary>An asynchronous operation's thread asks ScePspemu for it.</summary>
    public static uint StartOperation(CompatKernel kernel, CompatFileOperation operation)
    {
        CompatFile file = kernel.FindFile((uint)operation.FileId)!;
        if (operation.Command is CompatHostCommand.Read or CompatHostCommand.Write && operation.First == 0)
        {
            return CompatKernelError.InvalidArgument;
        }

        return operation.Command switch
        {
            CompatHostCommand.Open => kernel.CallHost(nameof(CompatHostCommand.Open), file.Path, OpenSteps),
            CompatHostCommand.ControlFile => DeviceControlLibrary.ControlFile(kernel, file, CompatControl.Unpack(operation)),
            _ => Use(kernel, file, operation.Command, operation.First, operation.Second),
        };

        IEnumerator<CompatHostRequest> OpenSteps(CompatHostCall call)
        {
            yield return new CompatHostRequest(CompatHostCommand.Open, kernel.WritePath(call.Path, operation.HostPath!), file.Flags, operation.First);
            if (call.Answer >= 0)
            {
                file.HostId = (uint)call.Answer;
                file.IsOpen = true;
                call.Result = file.Id;
            }
        }
    }

    /// <summary>One request for an open file, or the standard files' driver, which keeps nothing: only what is written goes
    /// somewhere.</summary>
    private static uint Use(CompatKernel kernel, CompatFile file, CompatHostCommand command, ulong first, ulong second)
    {
        if (!file.IsStandard)
        {
            return kernel.CallHost(command.ToString(), file.Path, Steps);
        }

        if (command != CompatHostCommand.Write)
        {
            return CompatKernelError.Ok;
        }

        byte[] data = new byte[second];
        kernel.Memory.Read((uint)first, data);
        kernel.StandardOutput.Write(data);
        return (uint)second;

        IEnumerator<CompatHostRequest> Steps(CompatHostCall call)
        {
            yield return new CompatHostRequest(command, file.HostId, first, second);
            if (command == CompatHostCommand.Read && call.Answer > 0)
            {
                // it may be code
                kernel.Memory.CodeWritten((uint)first, (uint)call.Answer);
            }
        }
    }

    /// <summary>(path, flags, mode), or a directory's (path)</summary>
    private static uint Open(CompatKernel kernel, CompatHostCommand command, uint flags, uint mode)
    {
        uint problem = ReadPath(kernel, 0, out string path, out string hostPath);
        if (problem != CompatKernelError.Ok)
        {
            return problem;
        }

        if (command == CompatHostCommand.OpenDirectory && CompatKernel.IsFlash(path) && !hostPath.EndsWith('/'))
        {
            // the only form that server knows a directory by
            hostPath += "/";
        }

        return kernel.HasRoomForFile ? kernel.CallHost(command.ToString(), path, Steps) : CompatKernelError.TooManyFiles;

        IEnumerator<CompatHostRequest> Steps(CompatHostCall call)
        {
            yield return new CompatHostRequest(command, kernel.WritePath(call.Path, hostPath), flags, mode);
            if (call.Answer >= 0)
            {
                call.Result = kernel.AddFile((uint)call.Answer, path, flags, command == CompatHostCommand.OpenDirectory).Id;
            }
        }
    }

    /// <summary>(file)</summary>
    private static uint Close(CompatKernel kernel, CompatHostCommand command)
    {
        CompatFile? file = kernel.FindFile(kernel.Argument(0));
        if (file == null || file.IsDirectory != (command == CompatHostCommand.CloseDirectory))
        {
            return CompatKernelError.BadFileDescriptor;
        }

        if ((file.Rights & CloseRight(kernel)) == 0)
        {
            return CompatKernelError.IllegalPermission;
        }

        CompatFileOperation? operation = kernel.OperationOf(file);
        if (operation is { State: not CompatFileOperationState.None } && kernel.CompiledSdkVersion > CloseWhileBusySdk)
        {
            return kernel.InInterrupt ? CompatKernelError.IllegalContext : CompatKernelError.AsyncBusy;
        }

        if (!file.IsOpen && operation is not { State: CompatFileOperationState.Running })
        {
            // it was closed asynchronously, or not opened yet
            if (kernel.WaitError == CompatKernelError.Ok)
            {
                kernel.RemoveFile(file);
            }

            return kernel.WaitError;
        }

        return kernel.CallHost(command.ToString(), file.Path, Steps, operation);

        IEnumerator<CompatHostRequest> Steps(CompatHostCall call)
        {
            if (kernel.FindFile((uint)file.Id) != file)
            {
                call.Result = unchecked((int)CompatKernelError.BadFileDescriptor);
                yield break;
            }

            // nobody finds it meanwhile
            kernel.RemoveFile(file);
            if (file.IsOpen)
            {
                yield return new CompatHostRequest(command, file.HostId);
            }
        }
    }

    /// <summary>(file, data, size): straight into the title's memory.</summary>
    private static uint Read(CompatKernel kernel)
    {
        uint address = kernel.Argument(1);
        uint size = kernel.Argument(2);
        uint problem = FindFile(kernel, kernel.Argument(0), CompatFileRights.Read, busyToo: false, out CompatFile file);
        if (problem != CompatKernelError.Ok)
        {
            return problem;
        }

        if (!file.CanRead)
        {
            return CompatKernelError.BadFileDescriptor;
        }

        problem = BufferProblem(address, size);
        return problem != CompatKernelError.Ok
            ? problem
            : Use(kernel, file, CompatHostCommand.Read, address, size);
    }

    /// <summary>(file, data, size)</summary>
    private static uint Write(CompatKernel kernel)
    {
        uint address = kernel.Argument(1);
        uint size = kernel.Argument(2);
        uint problem = FindFile(kernel, kernel.Argument(0), CompatFileRights.Write, busyToo: false, out CompatFile file);
        if (problem != CompatKernelError.Ok)
        {
            return problem;
        }

        if (!file.CanWrite)
        {
            return CompatKernelError.BadFileDescriptor;
        }

        problem = BufferProblem(address, size);
        return problem != CompatKernelError.Ok ? problem : Use(kernel, file, CompatHostCommand.Write, address, size);
    }

    /// <summary>(file, 64-bit offset in $a2 and $a3, from where): the new place, 64 bits.</summary>
    private static uint Seek(CompatKernel kernel)
    {
        // an error is 64 bits too
        kernel.WideResult(-1);
        return Seek(kernel, (long)kernel.WideArgument(2), kernel.Argument(4));
    }

    private static uint Seek(CompatKernel kernel, long offset, uint origin)
    {
        uint problem = FindFile(kernel, kernel.Argument(0), CompatFileRights.Read, busyToo: false, out CompatFile file);
        if (problem != CompatKernelError.Ok)
        {
            return problem;
        }

        if (file.IsDirectory)
        {
            return CompatKernelError.BadFileDescriptor;
        }

        return origin > SeekEnd
            ? CompatKernelError.InvalidSeek
            : Use(kernel, file, CompatHostCommand.Seek, (ulong)offset, origin);
    }

    /// <summary>(path, argument)</summary>
    private static uint CallWithPath(CompatKernel kernel, CompatHostCommand command, uint argument = 0)
    {
        uint problem = ReadPath(kernel, 0, out string path, out string hostPath);
        return problem != CompatKernelError.Ok
            ? problem
            : kernel.CallHost(command.ToString(), path, call => One(new CompatHostRequest(command, kernel.WritePath(call.Path, hostPath), argument)));
    }

    /// <summary>(old path, new path)</summary>
    private static uint Rename(CompatKernel kernel)
    {
        uint problem = ReadPath(kernel, 0, out string path, out string hostPath);
        if (problem != CompatKernelError.Ok)
        {
            return problem;
        }

        problem = ReadPath(kernel, 1, out string newPath, out string newHostPath);
        if (problem == CompatKernelError.Ok && CompatKernel.IsFlash(path) != CompatKernel.IsFlash(newPath))
        {
            return CompatKernelError.OtherDevice;
        }

        return problem != CompatKernelError.Ok
            ? problem
            : kernel.CallHost("Rename", path, call => One(
                new CompatHostRequest(CompatHostCommand.Rename, kernel.WritePath(call.Path, hostPath), kernel.WritePath(call.SecondPath, newHostPath))));
    }

    /// <summary>(path): only the device has to be there (uOFW's xx_dir).</summary>
    private static uint ChangeDirectory(CompatKernel kernel)
    {
        uint problem = ReadPath(kernel, 0, out string path, out _);
        if (problem != CompatKernelError.Ok)
        {
            return problem;
        }

        kernel.CurrentDirectory = CompatKernel.NormalizePath(path);
        return CompatKernelError.Ok;
    }

    /// <summary>(path, status)</summary>
    private static uint GetStatus(CompatKernel kernel)
    {
        uint status = kernel.Argument(1);
        uint problem = ReadPath(kernel, 0, out string path, out string hostPath);
        if (problem != CompatKernelError.Ok)
        {
            return problem;
        }

        return CompatKernelMemory.IsUser(status, StatusSize) ? kernel.CallHost("GetStatus", path, Steps) : CompatKernelError.IllegalAddress;

        IEnumerator<CompatHostRequest> Steps(CompatHostCall call)
        {
            yield return new CompatHostRequest(CompatHostCommand.GetStatus, kernel.WritePath(call.Path, hostPath), call.Data);
            if (call.Answer >= 0)
            {
                Copy(kernel, call.Data, status, WrittenStatusSize);
            }
        }
    }

    /// <summary>(path, status, which of its fields to change)</summary>
    private static uint ChangeStatus(CompatKernel kernel)
    {
        uint status = kernel.Argument(1);
        uint fields = kernel.Argument(2);
        uint problem = ReadPath(kernel, 0, out string path, out string hostPath);
        if (problem != CompatKernelError.Ok)
        {
            return problem;
        }

        return CompatKernelMemory.IsUser(status, StatusSize) ? kernel.CallHost("ChangeStatus", path, Steps) : CompatKernelError.IllegalAddress;

        IEnumerator<CompatHostRequest> Steps(CompatHostCall call)
        {
            Copy(kernel, status, call.Data, (int)StatusSize);
            yield return new CompatHostRequest(CompatHostCommand.ChangeStatus, kernel.WritePath(call.Path, hostPath), call.Data, fields);
        }
    }

    /// <summary>(directory, entry)</summary>
    private static uint ReadDirectory(CompatKernel kernel)
    {
        uint entry = kernel.Argument(1);
        CompatFile? directory = kernel.FindFile(kernel.Argument(0));
        if (directory is not { IsDirectory: true })
        {
            return CompatKernelError.BadFileDescriptor;
        }

        return CompatKernelMemory.IsUser(entry, EntrySize) ? kernel.CallHost("ReadDirectory", directory.Path, Steps) : CompatKernelError.IllegalAddress;

        IEnumerator<CompatHostRequest> Steps(CompatHostCall call)
        {
            // the file server writes the short name itself
            kernel.Memory.Write32(call.Data + EntryPointerOffset, kernel.Memory.ReadUnaligned32(entry + EntryPointerOffset));
            yield return new CompatHostRequest(CompatHostCommand.ReadDirectory, directory.HostId, call.Data);
            if (call.Answer > 0)
            {
                Copy(kernel, call.Data, entry, WrittenStatusSize);
                Copy(kernel, call.Data + StatusSize, entry + StatusSize, EntryNameSize);
            }
        }
    }

    private static uint BufferProblem(uint address, uint size)
    {
        if (address == 0)
        {
            return CompatKernelError.InvalidArgument;
        }

        return CompatKernelMemory.IsUser(address, size) ? CompatKernelError.Ok : CompatKernelError.IllegalAddress;
    }

    private static void Copy(CompatKernel kernel, uint from, uint to, int length)
    {
        byte[] bytes = new byte[length];
        kernel.Memory.Read(from, bytes);
        kernel.Memory.Write(to, bytes);
    }

    private static IEnumerator<CompatHostRequest> One(CompatHostRequest request)
    {
        yield return request;
    }
}
