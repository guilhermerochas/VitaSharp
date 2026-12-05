namespace VitaSharp.Core.Compat.Kernel;

/// <summary>How far a file's asynchronous operation is.</summary>
internal enum CompatFileOperationState
{
    None,

    /// <summary>Its thread did not start it yet.</summary>
    Queued,

    /// <summary>ScePspemu has it.</summary>
    Running,

    /// <summary>Nobody took its result yet.</summary>
    Done,
}

/// <summary>What an open file does asynchronously, one thing at a time: threads wait for its result.</summary>
internal sealed class CompatFileOperation(string path, int fileId, int threadUid) : CompatWaitObject(path, 0)
{
    public override string TypeName => "file operation";

    public override string Contents => $", {Command} of file {fileId} {State}";

    public int FileId => fileId;

    /// <summary>The kernel's own thread that does it.</summary>
    public int ThreadUid => threadUid;

    public CompatFileOperationState State { get; set; }

    public CompatHostCommand Command { get; set; }

    /// <summary>The data's address, a new place's offset, or the mode of a new file.</summary>
    public ulong First { get; set; }

    /// <summary>The data's size, or where the offset counts from.</summary>
    public uint Second { get; set; }

    /// <summary>What the file server calls the file to open.</summary>
    public string? HostPath { get; set; }

    public long Result { get; set; }

    /// <summary>With its result taken the file is no more: it was closed, or never opened.</summary>
    public bool EndsFile => (Command == CompatHostCommand.Close && Result >= 0) || (Command == CompatHostCommand.Open && Result < 0);

    /// <summary>The calls that go on once ScePspemu is done with the file.</summary>
    public Queue<CompatHostCall> CallsBehind { get; } = [];

    public override void Transfer(CompatStateStream stream)
    {
        base.Transfer(stream);
        State = stream.Value(State);
        Command = stream.Value(Command);
        First = stream.Value(First);
        Second = stream.Value(Second);
        HostPath = stream.Text(HostPath);
        Result = stream.Value(Result);
    }

    /// <summary>One thread gets the result, 64 bits; one whose callback is due runs that first.</summary>
    public override bool TryGive(CompatKernel kernel, CompatThread thread)
    {
        if (State != CompatFileOperationState.Done || CompatKernel.CanRunCallback(thread))
        {
            return false;
        }

        if (thread.Wait.ResultAddress != 0)
        {
            kernel.Memory.Write(thread.Wait.ResultAddress, BitConverter.GetBytes(Result));
        }

        State = CompatFileOperationState.None;
        if (EndsFile)
        {
            kernel.RemoveFile(kernel.FindFile((uint)fileId)!);
        }

        return true;
    }
}

/// <summary>
/// The compat kernel's asynchronous file operations, as a PSP does them: each file that uses them has a kernel thread
/// ("SceIofileAsync"), so when an operation starts and ends goes by that thread's priority. Its code is a system call in a loop.
/// </summary>
public sealed partial class CompatKernel
{
    /// <summary>From this SDK version on an operation runs at the priority of the thread that asks for it.</summary>
    private const uint AsyncPrioritySdk = 0x04020000;

    private const uint FileThreadAddress = InterruptReturnAddress + 0x10;
    private const uint InstructionBranchBack = 0x1000FFFE;

    /// <summary>The priority of the operations of files opened from now on; negative: the asking thread's.</summary>
    internal int AsyncPriority { get; set; } = -1;

    /// <summary>What a file does asynchronously; null when it never did.</summary>
    internal CompatFileOperation? OperationOf(CompatFile file)
    {
        return FindObject<CompatFileOperation>((uint)file.OperationUid);
    }

    /// <summary>The running thread asks for an operation of a file that has none.</summary>
    internal void QueueFileOperation(CompatFile file, CompatHostCommand command, ulong first = 0, uint second = 0, string? hostPath = null)
    {
        CompatFileOperation operation = OperationOf(file) ?? StartFileThread(file);
        CompatThread thread = FindThread(operation.ThreadUid)!;
        if (file.AsyncPriority < 0 && CompiledSdkVersion >= AsyncPrioritySdk)
        {
            thread.Priority = _current!.Priority;
        }

        operation.Command = command;
        operation.First = first;
        operation.Second = second;
        operation.HostPath = hostPath;
        operation.State = CompatFileOperationState.Queued;
        if (thread.Status == CompatThreadStatus.Waiting)
        {
            Wake(thread, CompatKernelError.Ok);
        }
    }

    internal void ChangeAsyncPriority(CompatFile file, int priority)
    {
        file.AsyncPriority = priority;
        if (OperationOf(file) is { } operation)
        {
            FindThread(operation.ThreadUid)!.Priority = priority < 0 ? _current!.Priority : priority;
        }
    }

    private CompatFileOperation StartFileThread(CompatFile file)
    {
        int priority = file.AsyncPriority < 0 ? _current!.Priority : file.AsyncPriority;
        CompatThread thread = new(NewUid(), "SceIofileAsync", FileThreadAddress, priority, 0, 0, CompatThread.AttributeNoFillStack, 0);
        thread.ResetContext(0, 0, 0);
        lock (_tablesLock)
        {
            _threads[thread.Uid] = thread;
        }

        MakeReady(thread);

        // a thread that starts ends this, as on the console
        _dispatchSuspendedBy = null;
        CompatFileOperation operation = new(file.Path, file.Id, thread.Uid);
        file.OperationUid = (int)AddObject(operation);
        return operation;
    }

    private void EndFileThread(CompatFileOperation operation)
    {
        DeleteObject(operation);
        CompatThread thread = FindThread(operation.ThreadUid)!;
        EndThread(thread, CompatKernelError.Ok);
        DeleteThread(thread);
    }

    /// <summary>The system call of the threads' loop: ends the operation ScePspemu answered, starts the next, or waits.</summary>
    private static uint RunFileThread(CompatKernel kernel)
    {
        CompatThread thread = kernel._current!;
        CompatFileOperation? operation = kernel._objects.Values.OfType<CompatFileOperation>().FirstOrDefault(kept => kept.ThreadUid == thread.Uid);
        if (operation == null)
        {
            return CompatKernelError.IllegalContext;
        }

        if (operation.State == CompatFileOperationState.Running)
        {
            // what the last system call answered
            kernel.EndFileOperation(operation, (long)(kernel._core.Gpr[2] | ((ulong)kernel._core.Gpr[3] << 32)));
        }
        else if (operation.State == CompatFileOperationState.Queued)
        {
            operation.State = CompatFileOperationState.Running;
            return kernel.WideResult((int)FileLibrary.StartOperation(kernel, operation));
        }

        if (thread.Status == CompatThreadStatus.Running)
        {
            kernel.Wait(CompatWaitKind.FileOperation, operation.Uid, null);
        }

        return CompatKernelError.Ok;
    }

    private void EndFileOperation(CompatFileOperation operation, long result)
    {
        CompatFile file = FindFile((uint)operation.FileId)!;
        operation.Result = result;
        operation.State = CompatFileOperationState.Done;
        if (operation.EndsFile)
        {
            file.IsOpen = false;
        }

        if (FindCallback((uint)file.CallbackUid) is { } callback)
        {
            callback.NotifyCount++;
            callback.NotifyArgument = file.CallbackArgument;
        }

        Serve(operation);
        while (operation.CallsBehind.TryDequeue(out CompatHostCall? call))
        {
            Advance(call);
        }
    }
}
