using System.Globalization;

namespace VitaSharp.Core.Compat.Kernel;

/// <summary>The pad at one moment: the kernel's time, the buttons and the sticks (left x, left y, right x, right y, one byte
/// each).</summary>
internal readonly record struct CompatPadSample(uint TimeUs, uint Buttons, uint Sticks)
{
    /// <summary>Both sticks in the middle.</summary>
    public const uint CentredSticks = 0x80808080;
}

/// <summary>
/// The compat kernel's controller. ScePspemu leaves the pad in the shared SRAM (sceCompatWriteSharedCtrl); the kernel takes a
/// sample of it at each vertical blank, after the title's own handlers, or at the title's sampling cycle.
/// </summary>
public sealed partial class CompatKernel
{
    /// <summary>The samples the kernel keeps; one fewer can wait to be read.</summary>
    internal const int PadSampleCount = 64;

    /// <summary>The system's own buttons are above these.</summary>
    private const uint PadButtonMask = 0x00FFFFFF;

    private const uint PadWords = CompatSharedSram.PspPhysicalBase + CompatSharedSram.ControllerWords;
    private const uint PadMark = CompatSharedSram.PspPhysicalBase + CompatSharedSram.ControllerMark;

    private readonly CompatPadSample[] _padSamples = NewPadSamples();
    private int _nextPadSample;
    private bool _padSampleDue;
    private long _nextPadSampleUs = long.MaxValue;
    private CompatPadSample _pad = new(0, 0, CompatPadSample.CentredSticks);
    private CompatPadSample? _lastPadRead;

    /// <summary>The samples no call has read yet; a title finds one when it starts.</summary>
    internal int UnreadPadSamples { get; private set; } = 1;

    /// <summary>The time between two samples; 0: the vertical blank.</summary>
    internal uint PadCycleUs { get; private set; }

    /// <summary>The samples have the sticks; else they stay in the middle.</summary>
    internal bool PadHasSticks { get; set; }

    /// <summary>The stick's idle thresholds as the title set them; -1: none.</summary>
    internal (int Reset, int Back) PadIdleThresholds { get; set; } = (-1, -1);

    /// <summary>The buttons that went down, went up, were down and were up since the latch was read, and in how many
    /// samples.</summary>
    internal CompatPadLatch PadLatch { get; set; } = new(0, 0, 0, uint.MaxValue, 0);

    internal void SetPadCycle(uint microseconds)
    {
        PadCycleUs = microseconds;
        _nextPadSampleUs = microseconds == 0 ? long.MaxValue : TimeUs + microseconds;

        // the core's run was cut for the events known before this one
        _core.Stop();
    }

    /// <summary>Gives the title the newest <paramref name="count"/> samples, the oldest of them first.</summary>
    internal void WritePadSamples(uint address, int count, bool negative)
    {
        for (int i = 0; i < count; i++)
        {
            CompatPadSample sample = _padSamples[(_nextPadSample - count + i + PadSampleCount) % PadSampleCount];
            uint entry = address + ((uint)i * ControllerLibrary.SampleSize);
            Memory.Write32(entry, sample.TimeUs);
            Memory.Write32(entry + 4, negative ? ~sample.Buttons : sample.Buttons);
            Memory.Write32(entry + 8, sample.Sticks);
            Memory.Write32(entry + 12, 0);
        }

        if (count > 0)
        {
            lock (_tablesLock)
            {
                _lastPadRead = _padSamples[(_nextPadSample - 1 + PadSampleCount) % PadSampleCount];
            }
        }
    }

    /// <summary>No sample waits to be read any more.</summary>
    internal void TakeUnreadPadSamples()
    {
        UnreadPadSamples = 0;
    }

    /// <summary>The running thread waits for the next sample, which goes to <paramref name="address"/>.</summary>
    internal void WaitForPadSample(uint address, bool negative)
    {
        Wait(CompatWaitKind.Controller, 0, null);
        _current!.Wait.ResultAddress = address;
        _current.Wait.Mode = negative ? 1u : 0u;
    }

    private static CompatPadSample[] NewPadSamples()
    {
        CompatPadSample[] samples = new CompatPadSample[PadSampleCount];
        Array.Fill(samples, new CompatPadSample(0, 0, CompatPadSample.CentredSticks));
        return samples;
    }

    /// <summary>A sample is due when its time came.</summary>
    private void CheckPadCycle()
    {
        long now = TimeUs;
        while (_nextPadSampleUs <= now)
        {
            _nextPadSampleUs += PadCycleUs;
            _padSampleDue = true;
        }
    }

    /// <summary>Takes the sample that is due; the thread that waited longest for one gets it.</summary>
    private void SamplePad()
    {
        if (!_padSampleDue)
        {
            return;
        }

        _padSampleDue = false;
        ReadSharedPad();
        uint before = _padSamples[(_nextPadSample - 1 + PadSampleCount) % PadSampleCount].Buttons;
        uint buttons = _pad.Buttons;
        _padSamples[_nextPadSample] = new CompatPadSample((uint)TimeUs, buttons, PadHasSticks ? _pad.Sticks : CompatPadSample.CentredSticks);
        _nextPadSample = (_nextPadSample + 1) % PadSampleCount;
        UnreadPadSamples = Math.Min(UnreadPadSamples + 1, PadSampleCount - 1);
        CompatPadLatch latch = PadLatch;
        PadLatch = new CompatPadLatch(latch.Made | (buttons & ~before), latch.Broken | (before & ~buttons), latch.Pressed | buttons, latch.Released | ~buttons, latch.Samples + 1);

        CompatThread? reader = null;
        foreach (CompatThread thread in _threads.Values)
        {
            if (thread.Status == CompatThreadStatus.Waiting && thread.Wait.Kind == CompatWaitKind.Controller && (reader == null || thread.Wait.Order < reader.Wait.Order))
            {
                reader = thread;
            }
        }

        if (reader != null)
        {
            TakeUnreadPadSamples();
            WritePadSamples(reader.Wait.ResultAddress, 1, reader.Wait.Mode != 0);
            Wake(reader, 1);
        }
    }

    /// <summary>The pad as ScePspemu left it: its time, the buttons, the sticks, and the time again when all is there. While
    /// it is being written the pad stays as it was.</summary>
    private void ReadSharedPad()
    {
        if (_hostState == CompatHostState.None)
        {
            return;
        }

        uint mark = Memory.Read32(PadMark);
        CompatPadSample shared = new(mark, Memory.Read32(PadWords + 4) & PadButtonMask, Memory.Read32(PadWords + 8));

        // a mark of 0: nothing was written yet
        if (mark != 0 && Memory.Read32(PadWords) == mark)
        {
            _pad = shared;
        }
    }

    private void AddPadLine(List<string> lines)
    {
        lock (_tablesLock)
        {
            lines.Add(_lastPadRead is not { } read
                ? "compat kernel: controller: never read"
                : string.Create(CultureInfo.InvariantCulture, $"compat kernel: controller: buttons 0x{read.Buttons:X}, sticks {read.Sticks & 0xFF},{(read.Sticks >> 8) & 0xFF} {(read.Sticks >> 16) & 0xFF},{read.Sticks >> 24}, sampled at {read.TimeUs} us of {TimeUs} us"));
        }
    }
}

/// <summary>What happened to the buttons over several samples.</summary>
internal readonly record struct CompatPadLatch(uint Made, uint Broken, uint Pressed, uint Released, uint Samples);
