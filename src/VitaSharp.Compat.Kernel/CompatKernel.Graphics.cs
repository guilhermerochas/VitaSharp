using System.Globalization;
using VitaSharp.Core.Compat.Ge;
using VitaSharp.Core.Compat.Psp;

namespace VitaSharp.Core.Compat.Kernel;

/// <summary>
/// The compat kernel's display lists on the emulated GE. The GE stops at every SIGNAL and FINISH, and interrupt 25 gets it
/// going again: on the same list, or on the next one after the title's finish function ran. The answers are the ones
/// pspautotests' gpu/ge and gpu/signals recorded on a PSP.
/// </summary>
public sealed partial class CompatKernel
{
    internal const int DisplayListCount = 64;

    /// <summary>Titles built before these versions get other answers.</summary>
    internal const uint OldQueueSdk = 0x01FFFFFF;
    internal const uint OldSignalSdk = 0x02000010;

    private const int FirstDisplayListId = 0x35000000;

    /// <summary>The GE's addresses: no segment, no cache bit.</summary>
    private const uint GraphicsAddressMask = 0x0FFFFFFC;

    private const uint GeExec = GeEngine.PhysicalBase + 0x100;
    private const uint GeList = GeEngine.PhysicalBase + 0x108;
    private const uint GeStall = GeEngine.PhysicalBase + 0x10C;
    private const uint GeInterruptStatus = GeEngine.PhysicalBase + 0x304;
    private const uint GeInterruptEnable = GeEngine.PhysicalBase + 0x308;
    private const uint GeInterruptAcknowledge = GeEngine.PhysicalBase + 0x310;
    private const uint AllGeInterrupts = GeEngine.InterruptSignal | GeEngine.InterruptEnd | GeEngine.InterruptFinish | GeEngine.InterruptError;

    /// <summary>The GE's work is done as it starts; the title hears of it this much later.</summary>
    private const long GraphicsUs = 10;

    /// <summary>The CPU's cycles a command of the list takes (PPSSPP's GPUCommon::UpdatePC).</summary>
    private const long CyclesPerCommand = 2;

    /// <summary>How often a list that waits for its memory to change is looked at.</summary>
    private const long GraphicsWaitUs = 100;

    /// <summary>The stops without a function of the title's that are taken at once (a list can jump to itself for good).</summary>
    private const int StopsAtOnce = 4096;

    private readonly CompatDisplayList?[] _displayLists = new CompatDisplayList?[DisplayListCount];
    private readonly List<CompatDisplayList> _displayQueue = [];
    private int _nextDisplayList;

    /// <summary>The sets of functions the title has, a bit each.</summary>
    private uint _graphicsCallbacks;

    /// <summary>When interrupt 25 of a GE that stopped is taken, or a list too long to run at once goes on; null: neither.</summary>
    private long? _graphicsDueUs;

    /// <summary>The development kit the title was built with; 0 until it says so.</summary>
    internal uint CompiledSdkVersion { get; set; }

    /// <summary>The width the GE's memory is seen with; the console starts with 1024.</summary>
    internal uint EdramTranslation { get; set; } = 0x400;

    /// <summary>The lists the GE still has to end, the one it is on first.</summary>
    internal IReadOnlyList<CompatDisplayList> DisplayQueue => _displayQueue;

    /// <summary>The first list that did not reach its end; null: none.</summary>
    internal CompatDisplayList? ListBeingDrawn => _displayQueue.Find(static list => list.State != CompatDisplayListState.Completed);

    /// <summary>The GE is at the stall address of the list it is on.</summary>
    internal bool GraphicsStalled => _hardware.Ge is { Running: true } ge && ge.ListAddress == ge.Read32(GeStall);

    /// <summary>The GE is in the middle of a list too long to run at once.</summary>
    private bool GraphicsHasMore => _hardware.Ge is { Running: true } && !GraphicsStalled;

    private bool GraphicsInterrupted => (_hardware.Interrupts.Pending & (1ul << PspInterrupt.Ge)) != 0;

    /// <summary>A set of functions for the title; negative: none is left.</summary>
    internal int TakeGraphicsCallbacks()
    {
        int id = System.Numerics.BitOperations.TrailingZeroCount(~_graphicsCallbacks);
        if (id >= 16)
        {
            return -1;
        }

        _graphicsCallbacks |= 1u << id;
        return id;
    }

    /// <summary>False: the title did not have the set.</summary>
    internal bool GiveGraphicsCallbacksBack(int id)
    {
        bool had = (_graphicsCallbacks & (1u << id)) != 0;
        _graphicsCallbacks &= ~(1u << id);
        return had;
    }

    /// <summary>An id a list may have.</summary>
    internal static bool IsDisplayListId(uint id)
    {
        return id - FirstDisplayListId < DisplayListCount;
    }

    /// <summary>The list of an id; null for an id that is not one.</summary>
    internal CompatDisplayList? FindDisplayList(uint id)
    {
        uint index = id - FirstDisplayListId;
        return index < DisplayListCount && _displayLists[index] is { State: not CompatDisplayListState.None } list ? list : null;
    }

    /// <summary>Puts a list at the end or the head of the queue; its id, or the error.</summary>
    internal uint AddDisplayList(uint start, uint stall, int callbacks, uint context, uint stack, bool head)
    {
        start &= GraphicsAddressMask;
        if (CompiledSdkVersion > OldQueueSdk && _displayQueue.Exists(other => Collides(other, start, stack)))
        {
            return CompatKernelError.Busy;
        }

        CompatDisplayList? first = _displayQueue.Count != 0 ? _displayQueue[0] : null;
        if (head && first is not null and not { State: CompatDisplayListState.Paused, Mark: CompatDisplayListMark.None })
        {
            return CompatKernelError.InvalidValue;
        }

        int index = FreeDisplayList();
        if (index < 0)
        {
            return CompatKernelError.OutOfMemory;
        }

        _nextDisplayList = (index + 1) % DisplayListCount;
        CompatDisplayList list = new(FirstDisplayListId + index, start, stall & GraphicsAddressMask, callbacks, context, stack)
        {
            State = head ? CompatDisplayListState.Paused : CompatDisplayListState.Queued,
        };
        if (head && first != null)
        {
            first.State = CompatDisplayListState.Queued;
            first.Mark = CompatDisplayListMark.None;
        }

        lock (_tablesLock)
        {
            _displayLists[index] = list;
            _displayQueue.Insert(head ? 0 : _displayQueue.Count, list);
        }

        if (first == null)
        {
            StartNextDisplayList();
        }

        return (uint)list.Id;
    }

    /// <summary>Takes a list that never ran off the queue.</summary>
    internal void RemoveDisplayList(CompatDisplayList list)
    {
        bool first = _displayQueue[0] == list;
        Dequeue(list);
        list.State = CompatDisplayListState.None;
        if (first)
        {
            StartNextDisplayList();
        }

        WakeDrawing(CompatWaitKind.DisplayList, list.Id);
    }

    internal void MoveStall(CompatDisplayList list, uint stall)
    {
        list.Stall = stall & GraphicsAddressMask;
        if (list.State == CompatDisplayListState.Running)
        {
            _hardware.Ge!.Write32(GeStall, list.Stall);
            GraphicsRan();
        }
    }

    /// <summary>Stops the GE where it is; the list it was on goes on from there when continued.</summary>
    internal void PauseDisplayList(CompatDisplayList list)
    {
        if (list.State == CompatDisplayListState.Running)
        {
            GeEngine ge = _hardware.Ge!;
            bool stopped = !ge.Running;
            ge.Write32(GeExec, 0);
            list.Address = ge.ListAddress;
            list.Registers = CompatGraphicsRegisters.Read(ge);
            if (_graphicsDueUs != null)
            {
                // a stop nobody heard of happens again
                list.Address -= stopped ? 8u : 0;
                ForgetGraphicsStop();
            }

            list.Start = list.Address;
        }

        list.State = CompatDisplayListState.Paused;
        list.Mark = CompatDisplayListMark.None;
    }

    internal void ContinueDisplayList(CompatDisplayList list)
    {
        list.State = CompatDisplayListState.Queued;
        StartNextDisplayList();
    }

    /// <summary>Forgets every list; whoever waits for one goes on waiting.</summary>
    internal void ClearDisplayLists()
    {
        _hardware.Ge!.Write32(GeExec, 0);
        ForgetGraphicsStop();
        lock (_tablesLock)
        {
            _displayQueue.Clear();
            foreach (CompatDisplayList? list in _displayLists)
            {
                list?.State = CompatDisplayListState.None;
            }
        }

        _nextDisplayList = 0;
    }

    /// <summary>The ids of the lists that ended are free.</summary>
    internal void ForgetCompletedLists()
    {
        foreach (CompatDisplayList? list in _displayLists)
        {
            if (list is { State: CompatDisplayListState.Completed } && !_displayQueue.Contains(list))
            {
                list.State = CompatDisplayListState.None;
            }
        }
    }

    /// <summary>The title's function for a signal or a list's end returned.</summary>
    internal void AfterDisplayListFunction(CompatDisplayList list)
    {
        if (!_displayQueue.Contains(list))
        {
            return;
        }

        if (list.State == CompatDisplayListState.Completed)
        {
            EndDisplayList(list);
        }
        else if (list.Mark == CompatDisplayListMark.SignalFunction)
        {
            list.Mark = CompatDisplayListMark.None;
            list.State = CompatDisplayListState.Running;
            RunGraphics(list, list.Address);
        }
    }

    private static string DescribeDisplayList(CompatDisplayList list)
    {
        string more = list.Mark == CompatDisplayListMark.None ? "" : ", " + list.Mark;
        if (list is { State: CompatDisplayListState.Paused, Mark: CompatDisplayListMark.None })
        {
            more = ", until sceGeContinue";
        }

        if (list.Calls.Count != 0)
        {
            more += string.Create(CultureInfo.InvariantCulture, $", {list.Calls.Count} calls deep");
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"compat kernel: display list 0x{list.Id:X8}: {list.State}, at 0x{list.Address:X8}, stall 0x{list.Stall:X8}, functions {(list.Callbacks < 0 ? "none" : list.Callbacks)}{more}");
    }

    /// <summary>The SIGNAL or FINISH the GE stopped at, while the kernel did not take it.</summary>
    private string DescribeGraphicsStop(GeEngine ge)
    {
        if (_graphicsDueUs == null || ge.Running || !GraphicsInterrupted)
        {
            return "";
        }

        uint command = ge.Memory.Read32(ge.ListAddress - 8);
        return command >> 24 == GeCommand.Signal
            ? string.Create(CultureInfo.InvariantCulture, $", signal 0x{(command >> 16) & 0xFF:X2} pending")
            : ", end pending";
    }

    private bool Collides(CompatDisplayList other, uint start, uint stack)
    {
        // a list at its FINISH is done for the title, though nobody told it yet
        if (other.State == CompatDisplayListState.Running && _graphicsDueUs != null && (_hardware.Ge!.Read32(GeInterruptStatus) & GeEngine.InterruptFinish) != 0)
        {
            return false;
        }

        return other.Start == start || (stack != 0 && other.Stack == stack && other.Started);
    }

    /// <summary>A place for a new list: the next one nobody has, else one whose list ended; negative: none.</summary>
    private int FreeDisplayList()
    {
        int ended = -1;
        for (int i = 0; i < DisplayListCount; i++)
        {
            int index = (_nextDisplayList + i) % DisplayListCount;
            CompatDisplayList? list = _displayLists[index];
            if (list is not { State: not CompatDisplayListState.None })
            {
                return index;
            }

            if (ended < 0 && list.State == CompatDisplayListState.Completed && !_displayQueue.Contains(list))
            {
                ended = index;
            }
        }

        return ended;
    }

    private void Dequeue(CompatDisplayList list)
    {
        lock (_tablesLock)
        {
            _displayQueue.Remove(list);
        }
    }

    /// <summary>The GE goes on with the head of the queue, unless that is paused or the GE's last stop is not over.</summary>
    private void StartNextDisplayList()
    {
        if (_displayQueue.Count == 0 || _displayQueue[0] is not { State: CompatDisplayListState.Queued } list)
        {
            return;
        }

        if (!list.Started)
        {
            list.Started = true;
            if (list.Context != 0)
            {
                CompatGraphicsContext.Save(_hardware.Ge!, Memory, list.Context);
            }
        }

        list.State = CompatDisplayListState.Running;
        list.Registers.Write(_hardware.Ge!);
        RunGraphics(list, list.Address, list.Registers.Exec);
    }

    /// <summary>The GE goes on at an address, as deep in plain calls as it is unless told otherwise.</summary>
    private void RunGraphics(CompatDisplayList list, uint address, uint? exec = null)
    {
        GeEngine ge = _hardware.Ge!;
        ge.Write32(GeExec, 0);
        ge.Write32(GeInterruptEnable, AllGeInterrupts);
        ge.Write32(GeList, address);
        ge.Write32(GeStall, list.Stall);
        ge.Write32(GeExec, (exec ?? ge.Read32(GeExec)) | GeEngine.ExecRunning);
        GraphicsRan();
    }

    /// <summary>The GE may have stopped with interrupt 25, or have more to run.</summary>
    private void GraphicsRan()
    {
        bool hasMore = GraphicsHasMore;
        if (_graphicsDueUs == null && (hasMore || GraphicsInterrupted))
        {
            long moreUs = _hardware.Ge!.Waits ? GraphicsWaitUs : GeEngine.CommandBudget * CyclesPerCommand / _clockMhz;
            _graphicsDueUs = TimeUs + (hasMore ? moreUs : GraphicsUs);

            // the core's run was cut for the events known before this one
            _core.Stop();
        }
    }

    private void ForgetGraphicsStop()
    {
        _graphicsDueUs = null;
        _hardware.Ge!.Write32(GeInterruptAcknowledge, AllGeInterrupts);
    }

    /// <summary>Takes the GE's stops that are due, up to one that has a function of the title's to run.</summary>
    private void TakeGraphicsStops()
    {
        for (int i = 0; _graphicsDueUs <= TimeUs && _pendingInterrupts.Count == 0; i++)
        {
            if (i == StopsAtOnce)
            {
                _graphicsDueUs = TimeUs + GraphicsUs;
                return;
            }

            GeEngine ge = _hardware.Ge!;
            if (GraphicsHasMore || !GraphicsInterrupted)
            {
                _graphicsDueUs = null;
                ge.Continue();
                GraphicsRan();
                continue;
            }

            bool failed = (ge.Read32(GeInterruptStatus) & GeEngine.InterruptError) != 0;
            ForgetGraphicsStop();
            TakeGraphicsStop(ge, _displayQueue[0], failed);
        }
    }

    private void TakeGraphicsStop(GeEngine ge, CompatDisplayList list, bool failed)
    {
        uint next = ge.ListAddress;
        uint command = ge.Memory.Read32(next - 8);
        uint token = command & 0xFFFF;
        list.Address = next;
        if (failed)
        {
            list.State = CompatDisplayListState.Completed;
            EndDisplayList(list);
        }
        else if (command >> 24 == GeCommand.Signal)
        {
            TakeSignal(ge, list, command, next);
        }
        else if (command >> 24 != GeCommand.Finish || list.Mark == CompatDisplayListMark.Synchronizing)
        {
            list.Mark = CompatDisplayListMark.None;
            RunGraphics(list, next);
        }
        else if (list.Mark == CompatDisplayListMark.Pausing)
        {
            list.Mark = CompatDisplayListMark.None;
            list.Registers = CompatGraphicsRegisters.Read(ge);
            RunFunction(list, GraphicsLibrary.SignalFunction, list.PauseToken, next);
        }
        else
        {
            list.State = CompatDisplayListState.Completed;
            RunFunction(list, GraphicsLibrary.FinishFunction, token, next);
        }
    }

    private void TakeSignal(GeEngine ge, CompatDisplayList list, uint command, uint next)
    {
        uint end = ge.Memory.Read32(next - 4);
        uint target = (command << 16) | (end & 0xFFFF);
        uint signal = (command >> 16) & 0xFF;
        uint? exec = null;
        switch (signal)
        {
            case 0x01:
            case 0x02:
                // the GE waits for the title's function in both: what that prepares is there for the list
                list.Mark = CompatDisplayListMark.SignalFunction;
                if (CompiledSdkVersion <= OldSignalSdk)
                {
                    list.State = CompatDisplayListState.Paused;
                }

                RunFunction(list, GraphicsLibrary.SignalFunction, command & 0xFFFF, next);
                return;
            case 0x03:
                list.State = CompatDisplayListState.Paused;
                list.Mark = CompatDisplayListMark.Pausing;
                list.PauseToken = command & 0xFFFF;
                break;
            case 0x08:
                list.Mark = CompatDisplayListMark.Synchronizing;
                break;
            case 0x10:
                next = target;
                break;
            case 0x11:
                exec = Call(ge, list, next);
                next = target;
                break;
            case 0x12:
                (next, exec) = ReturnTo(ge, list, next);
                break;
            case 0x13:
                next += target - 8;
                break;
            case 0x14:
                exec = Call(ge, list, next);
                next += target - 8;
                break;
            case 0x15:
                next = FromOrigin(ge, target);
                break;
            case 0x16:
                exec = Call(ge, list, next);
                next = FromOrigin(ge, target);
                break;
            case (>= 0x20 and <= 0x30) or 0x38:
                next -= 8;
                WriteAddressCommands(ge, next, signal, target, end);
                break;
        }

        RunGraphics(list, next & GraphicsAddressMask, exec);
    }

    /// <summary>The signals for a texture's (0x20 to 0x2F) or the CLUT's address (0x30, 0x38), from the signal itself or, with
    /// bit 3, from the origin: the commands that set it take the signal's place in the list, and the GE goes on with them
    /// (uofw's _sceGeListInterrupt).</summary>
    private static void WriteAddressCommands(GeEngine ge, uint place, uint signal, uint target, uint end)
    {
        uint address = target + ((signal & 8) != 0 ? CompatGraphicsRegisters.Read(ge).Origin : place);
        uint upper = ((address >> 24) & 0xF) << 16;
        bool isClut = signal >= 0x30;
        uint first = isClut ? GeCommand.ClutAddress : GeCommand.TextureAddress0 + (signal & 7);
        uint second = isClut ? GeCommand.ClutAddressUpper : GeCommand.TextureBufferWidth0 + (signal & 7);
        uint width = isClut ? 0 : (end >> 16) & 0xFF;
        ge.Memory.Write32(place, (first << 24) | (address & 0x00FFFFFF));
        ge.Memory.Write32(place + 4, (second << 24) | upper | width);
    }

    /// <summary>The routine's own plain calls start from none.</summary>
    private static uint Call(GeEngine ge, CompatDisplayList list, uint next)
    {
        list.Calls.Push(new CompatDisplayListCall(next, CompatGraphicsRegisters.Read(ge)));
        return 0;
    }

    /// <summary>An address as the GE's own jumps take it: BASE's bits above it, plus the origin.</summary>
    private static uint FromOrigin(GeEngine ge, uint target)
    {
        CompatGraphicsRegisters registers = CompatGraphicsRegisters.Read(ge);
        return registers.Origin + (((registers.Base & 0x000F0000) << 8) | (target & 0x00FFFFFF));
    }

    /// <summary>Where the last software call goes on; a return without a call goes on after itself.</summary>
    private static (uint Address, uint? Exec) ReturnTo(GeEngine ge, CompatDisplayList list, uint next)
    {
        if (!list.Calls.TryPop(out CompatDisplayListCall call))
        {
            return (next, null);
        }

        call.Registers.Write(ge);
        return (call.Address, call.Registers.Exec);
    }

    private void RunFunction(CompatDisplayList list, uint which, uint token, uint next)
    {
        CompatSubInterrupt? function = list.Callbacks < 0 ? null : FindSubInterrupt(PspInterrupt.Ge, GraphicsLibrary.SubInterrupt(list.Callbacks, which));
        if (function is { Enabled: true } && function.Entry != 0)
        {
            Queue(new CompatDisplayListHandler(list, function, token, next));
        }
        else
        {
            AfterDisplayListFunction(list);
        }
    }

    /// <summary>A list that reached its end leaves the queue and the next one starts; whoever waits for all of them wakes
    /// before whoever waits for this one.</summary>
    private void EndDisplayList(CompatDisplayList list)
    {
        if (list.Context != 0)
        {
            CompatGraphicsContext.Restore(_hardware.Ge!, Memory, list.Context);
        }

        Dequeue(list);
        StartNextDisplayList();
        if (_displayQueue.Count == 0 && WakeDrawing(CompatWaitKind.Drawing, 0))
        {
            ForgetCompletedLists();
        }

        WakeDrawing(CompatWaitKind.DisplayList, list.Id);
    }

    private bool WakeDrawing(CompatWaitKind kind, int id)
    {
        bool woken = false;
        foreach (CompatThread thread in _threads.Values)
        {
            if (thread.Status == CompatThreadStatus.Waiting && thread.Wait.Kind == kind && thread.Wait.Uid == id)
            {
                Wake(thread, CompatKernelError.Ok);
                woken = true;
            }
        }

        return woken;
    }

    /// <summary>The F8's lines: what the GE does and the lists, those that ended too while their id is theirs.</summary>
    private void AddGraphicsLines(List<string> lines)
    {
        if (_hardware.Ge is not { } ge)
        {
            return;
        }

        lock (_tablesLock)
        {
            string queue = _displayQueue.Count == 0 ? "none" : string.Join(", ", _displayQueue.Select(list => string.Create(CultureInfo.InvariantCulture, $"0x{list.Id:X8}")));
            string state = GraphicsStalled ? "stalled" : ge.Running ? "running" : "stopped";
            lines.Add(string.Create(CultureInfo.InvariantCulture, $"compat kernel: GE {state} at 0x{ge.ListAddress:X8}, queue {queue}{DescribeGraphicsStop(ge)}"));
            lines.AddRange(_displayLists.Where(list => list is { State: not CompatDisplayListState.None }).Select(list => DescribeDisplayList(list!)));
        }
    }
}
