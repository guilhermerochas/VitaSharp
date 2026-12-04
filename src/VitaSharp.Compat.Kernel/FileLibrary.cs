namespace VitaSharp.Core.Compat.Kernel;

/// <summary>IoFileMgrForUser and StdioForUser: the standard output is the kernel's; files and directories are
/// ScePspemu's, which answers with the console's error codes. What the kernel checks itself answers as a PSP does (the
/// pspautotests recordings of io/file).</summary>
internal static class FileLibrary
{
    private const string Name = "IoFileMgrForUser";
    private const string StandardName = "StdioForUser";
    private const uint StandardInput = 0;
    private const uint StandardOutput = 1;
    private const uint StandardError = 2;

    private const uint FlagRead = 1;
    private const uint SeekEnd = 2;

    /// <summary>A file's status; its last 0x18 bytes are the driver's and the title's stay as they were.</summary>
    private const uint StatusSize = 0x58;
    private const int WrittenStatusSize = 0x40;

    /// <summary>A directory entry: the status, the name and the title's pointer to room for the short name.</summary>
    private const uint EntrySize = 0x160;
    private const int EntryNameSize = 0x100;
    private const uint EntryPointerOffset = 0x158;

    public static void Register(CompatLinker linker)
    {
        linker.AddHandler(StandardName, "sceKernelStdin", _ => StandardInput);
        linker.AddHandler(StandardName, "sceKernelStdout", _ => StandardOutput);
        linker.AddHandler(StandardName, "sceKernelStderr", _ => StandardError);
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

    /// <summary>(path, flags, mode), or a directory's (path)</summary>
    private static uint Open(CompatKernel kernel, CompatHostCommand command, uint flags, uint mode)
    {
        uint problem = ReadPath(kernel, 0, out string path, out string hostPath);
        if (problem != CompatKernelError.Ok)
        {
            return problem;
        }

        return kernel.HasRoomForFile ? kernel.CallHost($"{command} {path}", Steps) : CompatKernelError.TooManyFiles;

        IEnumerator<CompatHostRequest> Steps(CompatHostCall call)
        {
            yield return new CompatHostRequest(command, kernel.WritePath(call.Path, hostPath), flags, mode);
            if (call.Answer >= 0)
            {
                call.Result = kernel.AddFile((uint)call.Answer, path, flags, command == CompatHostCommand.OpenDirectory);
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

        return kernel.CallHost($"{command} {file.Path}", Steps);

        IEnumerator<CompatHostRequest> Steps(CompatHostCall call)
        {
            // nobody finds it meanwhile
            kernel.RemoveFile(file);
            yield return new CompatHostRequest(command, file.HostId);
        }
    }

    /// <summary>(file, data, size): straight into the title's memory.</summary>
    private static uint Read(CompatKernel kernel)
    {
        uint address = kernel.Argument(1);
        uint size = kernel.Argument(2);
        CompatFile? file = kernel.FindFile(kernel.Argument(0));
        if (file is not { CanRead: true })
        {
            return CompatKernelError.BadFileDescriptor;
        }

        uint problem = BufferProblem(address, size);
        return problem != CompatKernelError.Ok ? problem : kernel.CallHost("Read " + file.Path, Steps);

        IEnumerator<CompatHostRequest> Steps(CompatHostCall call)
        {
            yield return new CompatHostRequest(CompatHostCommand.Read, file.HostId, address, size);
            if (call.Answer > 0)
            {
                // it may be code
                kernel.Memory.CodeWritten(address, (uint)call.Answer);
            }
        }
    }

    /// <summary>(file, data, size)</summary>
    private static uint Write(CompatKernel kernel)
    {
        uint id = kernel.Argument(0);
        uint address = kernel.Argument(1);
        uint size = kernel.Argument(2);
        CompatFile? file = kernel.FindFile(id);
        if (id is not StandardOutput and not StandardError && file is not { CanWrite: true })
        {
            return CompatKernelError.BadFileDescriptor;
        }

        uint problem = BufferProblem(address, size);
        if (problem != CompatKernelError.Ok)
        {
            return problem;
        }

        if (file != null)
        {
            return kernel.CallHost("Write " + file.Path, _ => One(new CompatHostRequest(CompatHostCommand.Write, file.HostId, address, size)));
        }

        byte[] data = new byte[size];
        kernel.Memory.Read(address, data);
        kernel.StandardOutput.Write(data);
        return size;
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
        CompatFile? file = kernel.FindFile(kernel.Argument(0));
        if (file is not { IsDirectory: false })
        {
            return CompatKernelError.BadFileDescriptor;
        }

        return origin > SeekEnd
            ? CompatKernelError.InvalidSeek
            : kernel.CallHost("Seek " + file.Path, _ => One(new CompatHostRequest(CompatHostCommand.Seek, file.HostId, (ulong)offset, origin)));
    }

    /// <summary>(path, argument)</summary>
    private static uint CallWithPath(CompatKernel kernel, CompatHostCommand command, uint argument = 0)
    {
        uint problem = ReadPath(kernel, 0, out string path, out string hostPath);
        return problem != CompatKernelError.Ok
            ? problem
            : kernel.CallHost($"{command} {path}", call => One(new CompatHostRequest(command, kernel.WritePath(call.Path, hostPath), argument)));
    }

    /// <summary>(old path, new path)</summary>
    private static uint Rename(CompatKernel kernel)
    {
        uint problem = ReadPath(kernel, 0, out string path, out string hostPath);
        if (problem != CompatKernelError.Ok)
        {
            return problem;
        }

        problem = ReadPath(kernel, 1, out _, out string newHostPath);
        return problem != CompatKernelError.Ok
            ? problem
            : kernel.CallHost("Rename " + path, call => One(
                new CompatHostRequest(CompatHostCommand.Rename, kernel.WritePath(call.Path, hostPath), kernel.WritePath(call.SecondPath, newHostPath))));
    }

    /// <summary>(path): the directory must be there.</summary>
    private static uint ChangeDirectory(CompatKernel kernel)
    {
        uint problem = ReadPath(kernel, 0, out string path, out _);
        if (problem != CompatKernelError.Ok)
        {
            return problem;
        }

        string directory = CompatKernel.NormalizePath(path);
        problem = kernel.ResolvePath(directory + "/", out string hostPath);
        return problem != CompatKernelError.Ok ? problem : kernel.CallHost("ChangeDirectory " + directory, Steps);

        IEnumerator<CompatHostRequest> Steps(CompatHostCall call)
        {
            yield return new CompatHostRequest(CompatHostCommand.OpenDirectory, kernel.WritePath(call.Path, hostPath));
            if (call.Answer >= 0)
            {
                kernel.CurrentDirectory = directory;
                yield return new CompatHostRequest(CompatHostCommand.CloseDirectory, (uint)call.Answer);
                call.Result = CompatKernelError.Ok;
            }
        }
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

        return CompatKernelMemory.IsUser(status, StatusSize) ? kernel.CallHost("GetStatus " + path, Steps) : CompatKernelError.IllegalAddress;

        IEnumerator<CompatHostRequest> Steps(CompatHostCall call)
        {
            yield return new CompatHostRequest(CompatHostCommand.GetStatus, kernel.WritePath(call.Path, hostPath), call.Data);
            if (call.Answer >= 0)
            {
                Copy(kernel, call.Data, status, WrittenStatusSize);
            }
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

        return CompatKernelMemory.IsUser(entry, EntrySize) ? kernel.CallHost("ReadDirectory " + directory.Path, Steps) : CompatKernelError.IllegalAddress;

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
