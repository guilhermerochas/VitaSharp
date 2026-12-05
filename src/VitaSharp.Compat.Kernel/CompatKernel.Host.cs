using System.Globalization;
using System.Text;

namespace VitaSharp.Core.Compat.Kernel;

/// <summary>How far the kernel and ScePspemu are with each other.</summary>
internal enum CompatHostState
{
    /// <summary>There is no ScePspemu: the kernel runs alone.</summary>
    None,

    /// <summary>The kernel said it is ready and waits for the answer.</summary>
    Ready,

    Running,
}

/// <summary>What the kernel asks ScePspemu's file server for (the request's command word).</summary>
internal enum CompatHostCommand
{
    ChangeStatus = 0xC5D,
    Read = 0xC5E,
    OpenDirectory = 0xC5F,
    ControlDevice = 0xC60,
    RemoveDirectory = 0xC61,
    Seek = 0xC62,
    CloseDirectory = 0xC64,
    ReadDirectory = 0xC65,
    MakeDirectory = 0xC66,
    Open = 0xC67,
    Rename = 0xC68,
    GetStatus = 0xC69,
    Write = 0xC6A,
    Close = 0xC6B,
    Remove = 0xC6C,
    ControlFile = 0xC6F,
}

/// <summary>One request: a command and its arguments.</summary>
internal readonly record struct CompatHostRequest(
    CompatHostCommand Command,
    ulong First,
    ulong Second = 0,
    ulong Third = 0,
    ulong Fourth = 0,
    ulong Fifth = 0,
    ulong Sixth = 0);

/// <summary>One call of the title's that ScePspemu serves, in one or more requests; <paramref name="thread"/> waits for it
/// (null: the kernel's own start of the title).</summary>
internal sealed class CompatHostCall(int uid, CompatThread? thread, uint area, string action, string path, long startedUs)
{
    /// <summary>The kernel memory each call has: the request, two paths, and room for a structure or file data.</summary>
    public const uint AreaSize = 0x10000;

    /// <summary>The longest path, its end included.</summary>
    public const int PathSize = 0x400;

    public const uint DataSize = AreaSize - DataOffset;

    /// <summary>ScePspemu's two file servers: the memory stick and the PSP firmware's files. Their commands and answers take
    /// slot 0 of the three.</summary>
    private const uint FileChannel = 3;
    private const uint FlashChannel = 4;

    private const uint PathOffset = 0x100;
    private const uint DataOffset = 0x1000;

    public int Uid => uid;

    public CompatThread? Thread => thread;

    /// <summary>The request, as the core sees it.</summary>
    public uint Area => area;

    /// <summary>What the F8 calls it.</summary>
    public string Description => action + " " + path;

    /// <summary>The server of the path's device.</summary>
    public uint Channel => CompatKernel.IsFlash(path) ? FlashChannel : FileChannel;

    public long StartedUs => startedUs;

    public uint Path => area + PathOffset;

    public uint SecondPath => Path + PathSize;

    public uint Data => area + DataOffset;

    /// <summary>The requests still to make.</summary>
    public IEnumerator<CompatHostRequest>? Steps { get; set; }

    /// <summary>What the last request answered.</summary>
    public long Answer { get; set; }

    /// <summary>What the title's call returns: the last answer, unless the steps say otherwise.</summary>
    public long Result { get; set; }
}

/// <summary>
/// The compat kernel's side of ScePspemu, the ARM program that serves the title (docs/notes/psp-compat.md "Protocol with
/// ScePspemu"): the boot handshake's word, the requests it posts through the shared SRAM and the mailbox, and the answers.
/// A thread whose call needs a request waits; the answer, a doorbell, ends the wait.
/// </summary>
public sealed partial class CompatKernel
{
    /// <summary>The boot handshake's word: 1 the kernel is ready, 2 SceCompat saw it, 3 the kernel runs.</summary>
    private const uint HandshakeWord = 0x8BD78000;
    private const uint HandshakeReady = 1;
    private const uint HandshakeSeen = 2;
    private const uint HandshakeRunning = 3;

    /// <summary>Nobody rings for the handshake: how often the kernel looks.</summary>
    private const long HandshakePollUs = 100;

    /// <summary>The path of the title in the parameters ScePspemu leaves for the kernel.</summary>
    private const uint TitlePathParameter = 0x89FF0008;
    private const int TitlePathLength = 0x40;

    /// <summary>Kernel memory of the calls, between the kernel's first pages and the random seed (PSP 0x883FFF00).</summary>
    private const uint FirstHostArea = 0x88010000;
    private const uint HostAreasEnd = 0x883F0000;

    /// <summary>Slot 0 of the commands and of the answers.</summary>
    private const uint CommandEntry = CompatSharedSram.PspPhysicalBase + CompatSharedSram.CommandEntries;
    private const uint AnswerBlock = CompatSharedSram.PspPhysicalBase + CompatSharedSram.AnswerBlocks;
    private const uint VirtualInterruptSlots = CompatSharedSram.PspPhysicalBase + CompatSharedSram.VirtualInterrupts;

    /// <summary>The doorbells: a command of slot 0, its answer, and the first virtual interrupt.</summary>
    private const uint CommandBell = 1u << 4;
    private const uint AnswerBell = 1u << 7;
    private const int VirtualBell = 0x10;
    private const int VirtualBells = 16;

    private readonly Dictionary<int, CompatHostCall> _hostCalls = [];
    private readonly Queue<CompatHostCall> _unpostedCalls = [];
    private readonly Stack<uint> _freeHostAreas = [];
    private uint _nextHostArea = FirstHostArea;
    private bool _commandSlotFull;
    private CompatHostState _hostState;
    private long _hostRequests;
    private long _hostAnswers;
    private string? _titlePath;
    private string? _lastHostError;

    /// <summary>The kernel begins with ScePspemu on the other side: the handshake, then the title it names is read and
    /// runs. The core must be on a bus with the shared SRAM and the mailbox.</summary>
    public void ConnectToHost()
    {
        Boot();

        // the parameters are in the title's own memory: taken before anything goes there
        byte[] path = new byte[TitlePathLength];
        Memory.Read(TitlePathParameter, path);
        int end = Array.IndexOf(path, (byte)0);
        _titlePath = Encoding.UTF8.GetString(path, 0, end < 0 ? path.Length : end);
        _hostState = CompatHostState.Ready;
        State = CompatKernelState.Running;
        Memory.Write32(HandshakeWord, HandshakeReady);
    }

    /// <summary>The running thread's call needs ScePspemu: it waits while <paramref name="steps"/> makes its requests,
    /// the first once ScePspemu is done with <paramref name="before"/>. Returns what the call answers when it cannot.</summary>
    internal uint CallHost(string action, string path, Func<CompatHostCall, IEnumerator<CompatHostRequest>> steps, CompatFileOperation? before = null)
    {
        if (WaitError != CompatKernelError.Ok)
        {
            return WaitError;
        }

        if (_hostState != CompatHostState.Running)
        {
            return CompatKernelError.NoDevice;
        }

        CompatHostCall? call = StartHostCall(_current, action, path, steps, before);
        if (call == null)
        {
            return CompatKernelError.NoMemory;
        }

        Wait(CompatWaitKind.Host, call.Uid, null);
        return CompatKernelError.Ok;
    }

    /// <summary>Puts a path where ScePspemu reads it.</summary>
    internal uint WritePath(uint address, string path)
    {
        Memory.Write(address, Encoding.UTF8.GetBytes(path + "\0"));
        return address;
    }

    private CompatHostCall? StartHostCall(
        CompatThread? thread,
        string action,
        string path,
        Func<CompatHostCall, IEnumerator<CompatHostRequest>> steps,
        CompatFileOperation? before = null)
    {
        if (!_freeHostAreas.TryPop(out uint area))
        {
            if (_nextHostArea >= HostAreasEnd)
            {
                return null;
            }

            area = _nextHostArea;
            _nextHostArea += CompatHostCall.AreaSize;
        }

        CompatHostCall call = new(NewUid(), thread, area, action, path, TimeUs);
        call.Steps = steps(call);
        lock (_tablesLock)
        {
            _hostCalls[call.Uid] = call;
        }

        if (before is { State: CompatFileOperationState.Running })
        {
            before.CallsBehind.Enqueue(call);
        }
        else
        {
            Advance(call);
        }

        return call;
    }

    /// <summary>Makes a call's next request; without one the call is over and its thread goes on.</summary>
    private void Advance(CompatHostCall call)
    {
        if (call.Steps!.MoveNext())
        {
            CompatHostRequest request = call.Steps.Current;
            Memory.Write32(call.Area, (uint)request.Command);

            // these two come back with the answer
            Memory.Write32(call.Area + 4, (uint)call.Uid);
            Memory.Write32(call.Area + 8, call.Area);
            Memory.Write64(call.Area + 0x10, request.First);
            Memory.Write64(call.Area + 0x18, request.Second);
            Memory.Write64(call.Area + 0x20, request.Third);
            Memory.Write64(call.Area + 0x28, request.Fourth);
            Memory.Write64(call.Area + 0x30, request.Fifth);
            Memory.Write64(call.Area + 0x38, request.Sixth);
            _unpostedCalls.Enqueue(call);
            PostRequest();
            return;
        }

        lock (_tablesLock)
        {
            _hostCalls.Remove(call.Uid);
            if (call.Result < 0)
            {
                _lastHostError = string.Create(CultureInfo.InvariantCulture, $"{call.Description}: 0x{(uint)call.Result:X8}");
            }
        }

        _freeHostAreas.Push(call.Area);
        if (call.Thread is { Status: CompatThreadStatus.Waiting, Wait.Kind: CompatWaitKind.Host } waiting && waiting.Wait.Uid == call.Uid)
        {
            waiting.Gpr[3] = (uint)(call.Result >> 32);
            Wake(waiting, (uint)call.Result);
        }
    }

    /// <summary>The next request goes into the shared SRAM and its doorbell rings, once SceCompat took the one before.</summary>
    private void PostRequest()
    {
        if (_commandSlotFull || !_unpostedCalls.TryDequeue(out CompatHostCall? call))
        {
            return;
        }

        _commandSlotFull = true;
        _hostRequests++;
        Memory.Write32(CommandEntry, call.Channel << 16);
        Memory.Write32(CommandEntry + 4, call.Area);
        RingHost(CommandBell);
    }

    /// <summary>A bell rings as its bit goes from 0 to 1.</summary>
    private void RingHost(uint bell)
    {
        Memory.Write32(CompatMailbox.PspPhysicalBase + CompatMailbox.RingRegister, 0);
        Memory.Write32(CompatMailbox.PspPhysicalBase + CompatMailbox.RingRegister, bell);
    }

    /// <summary>Takes what ScePspemu's side did since the last time; false when it did nothing.</summary>
    private bool TakeHostEvents()
    {
        switch (_hostState)
        {
            case CompatHostState.Ready when Memory.Read32(HandshakeWord) == HandshakeSeen:
                _hostState = CompatHostState.Running;
                Memory.Write32(HandshakeWord, HandshakeRunning);
                StartTitle();
                return true;
            case CompatHostState.Running:
                return TakeBells();
            default:
                return false;
        }
    }

    private bool TakeBells()
    {
        uint bells = Memory.Read32(CompatMailbox.PspPhysicalBase + CompatMailbox.PspPendingRegister);
        if (bells == 0)
        {
            return false;
        }

        // all of them: one left pending would hold the line and hide the next one
        Memory.Write32(CompatMailbox.PspPhysicalBase + CompatMailbox.PspAcknowledgeRegister, bells);
        if ((bells & CommandBell) != 0)
        {
            _commandSlotFull = false;
            PostRequest();
        }

        if ((bells & AnswerBell) != 0)
        {
            TakeAnswer();
        }

        if ((bells & (CommandBell << SoundSlot)) != 0)
        {
            _soundSlotFull = false;
            SendSound();
        }

        if ((bells & (AnswerBell << SoundSlot)) != 0)
        {
            // it says nothing new: the block is free for the next answer
            RingHost(AnswerBell << SoundSlot);
        }

        for (int line = 1; line < VirtualBells; line++)
        {
            if ((bells & (1u << (VirtualBell + line))) != 0)
            {
                // taken: ScePspemu may ring it again
                Memory.Write32(VirtualInterruptSlots + ((uint)line * 8), 0);
                TakeSoundInterrupt(line);
            }
        }

        return true;
    }

    private void TakeAnswer()
    {
        long answer = (long)Memory.Read64(AnswerBlock);
        int uid = (int)Memory.Read32(AnswerBlock + 8);

        // the block is free for the next answer
        RingHost(AnswerBell);
        _hostAnswers++;
        if (_hostCalls.TryGetValue(uid, out CompatHostCall? call))
        {
            call.Answer = answer;
            call.Result = answer;
            Advance(call);
        }
    }

    /// <summary>Reads the program ScePspemu named and starts it.</summary>
    private void StartTitle()
    {
        string path = _titlePath!;
        CurrentDirectory = path[..Math.Max(path.LastIndexOf('/'), path.IndexOf(':', StringComparison.Ordinal) + 1)];
        uint problem = ResolvePath(path, out string hostPath);
        if (problem != CompatKernelError.Ok)
        {
            TitleRefused(problem);
            return;
        }

        StartHostCall(null, "start", path, call => FileLibrary.ReadWholeFile(this, call, hostPath, file =>
        {
            uint result = file == null ? (uint)call.Result : LoadModule(file);
            result = CompatKernelError.IsError(result) ? result : StartRootThread(result, Encoding.UTF8.GetBytes(path + "\0"));
            call.Result = (int)result;
            if (CompatKernelError.IsError(result))
            {
                TitleRefused(result);
            }
        }));
    }

    private void TitleRefused(uint error)
    {
        Failure = string.Create(CultureInfo.InvariantCulture, $"title {_titlePath} not started: 0x{error:X8}");
        CompatLog.Warn("compat kernel: " + Failure);
        StopWith(CompatKernelState.Failed);
    }

    /// <summary>The F8's lines: the handshake, the requests ScePspemu has and the open files, by the title's own paths.</summary>
    private void AddHostLines(List<string> lines)
    {
        if (_hostState == CompatHostState.None)
        {
            return;
        }

        CultureInfo invariant = CultureInfo.InvariantCulture;
        lock (_tablesLock)
        {
            lines.Add(string.Create(invariant, $"compat kernel: ScePspemu: handshake {_hostState}, title {_titlePath}, requests {_hostRequests}, answers {_hostAnswers}, last error {_lastHostError ?? "none"}"));
            foreach (CompatHostCall call in _hostCalls.Values)
            {
                lines.Add(string.Create(invariant, $"compat kernel: pending request {call.Description}: thread {call.Thread?.Name ?? "none"}, since {call.StartedUs} us of {TimeUs} us"));
            }

            foreach (string control in _refusedControls)
            {
                lines.Add("compat kernel: control refused: " + control);
            }

            foreach (CompatFile file in _files.Values.Where(file => !file.IsStandard))
            {
                lines.Add(string.Create(invariant, $"compat kernel: open {(file.IsDirectory ? "directory" : "file")} {file.Id}: {file.Path}, flags 0x{file.Flags:X}"));
            }
        }
    }
}
