using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The contact lock of libsystemgesture (FW 3.74, sceSystemGestureUpdatePrimitiveTouchRecognizer, NID 0xDF4C665A): a
/// contact whose report has info 1 (+14 of the SceTouchReport), or every contact of a sample whose status (+8 of the
/// SceTouchData) is 0x10000, is locked. Its live primitive leaves once with state 4 (after the BEGIN, ACTIVE and END
/// ones in the event list), a drag, hold, pinch or rotation it was making ends with state 4, it taps nothing, and its
/// report id begins no primitive until it is missing from one update. Initialize and Reset clear the front panel's
/// locks only. Without a lock (info 0, status 0, what the touch driver of the emulator writes) nothing changes.
/// </summary>
[Collection("guest")]
public sealed class SystemGestureContactLockTests(GuestMemoryFixture fixture) : IDisposable
{
    private const uint BEGIN = 1, ACTIVE = 2, END = 3, LOCKED = 4;
    private const uint StatusHeld = 0x10000;
    private const ushort InfoLocked = 1;

    private readonly HleHarness _harness = new(fixture, "gesturelock");
    private ulong _timestamp = 1_000_000_000_000; // far past the process clock, so the touch timestamps rule
    private uint _front;
    private uint _back;

    private SystemGesture SystemGesture => _harness.Module<SystemGesture>();

    public void Dispose() => _harness.Dispose();

    /// <summary>One update of both panels 16 ms after the previous one; each report may carry an info word.</summary>
    private void Frame((byte Id, short X, short Y, ushort Info)[] front, uint frontStatus = 0,
        (byte Id, short X, short Y, ushort Info)[]? back = null, uint backStatus = 0)
    {
        if (_front == 0)
        {
            _front = _harness.Alloc(16 + 8 * 16);
            _back = _harness.Alloc(16 + 8 * 16);
        }

        _timestamp += 16_000;
        Write(_front, front, frontStatus);
        Write(_back, back ?? [], backStatus);
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureUpdatePrimitiveTouchRecognizer", _front, _back));
    }

    private void Write(uint data, (byte Id, short X, short Y, ushort Info)[] reports, uint status)
    {
        GuestMemory.Fill(data, 0, 16 + 8 * 16);
        GuestMemory.Write(data, _timestamp);
        GuestMemory.W32(data + 8, status);
        GuestMemory.W32(data + 12, (uint)reports.Length);
        for (int i = 0; i < reports.Length; i++)
        {
            uint report = data + 16 + (uint)i * 16;
            GuestMemory.Write(report, reports[i].Id);
            GuestMemory.Write(report + 1, (byte)64);
            GuestMemory.Write(report + 2, (ushort)reports[i].X);
            GuestMemory.Write(report + 4, (ushort)reports[i].Y);
            GuestMemory.Write(report + 14, reports[i].Info);
        }
    }

    /// <summary>The primitive events of the last update: (state, primitiveID).</summary>
    private List<(uint State, ushort Id)> Primitives()
    {
        uint buffer = _harness.Alloc(96 * 16), count = _harness.Word(0);
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureGetPrimitiveTouchEvents", buffer, 16u, new Ptr<uint>(count)));
        Assert.Equal((int)GuestMemory.R32(count), Call(SystemGesture, "sceSystemGestureGetPrimitiveTouchEventsCount"));
        var result = new List<(uint State, ushort Id)>();
        for (uint i = 0; i < GuestMemory.R32(count); i++)
        {
            result.Add((GuestMemory.R32(buffer + i * 96), GuestMemory.Read<ushort>(buffer + i * 96 + 4)));
        }

        return result;
    }

    private uint Recognizer(uint type)
    {
        uint recognizer = _harness.Alloc(307 * 8);
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureCreateTouchRecognizer", recognizer, type, 0u, 0u, 0u));
        return recognizer;
    }

    /// <summary>The recognizer's events of the last update: (event id, state).</summary>
    private List<(uint EventId, uint State)> Events(uint recognizer)
    {
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureUpdateTouchRecognizer", recognizer));
        uint buffer = _harness.Alloc(144 * 8), count = _harness.Word(0);
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureGetTouchEvents", recognizer, buffer, 8u, new Ptr<uint>(count)));
        var result = new List<(uint EventId, uint State)>();
        for (uint i = 0; i < GuestMemory.R32(count); i++)
        {
            result.Add((GuestMemory.R32(buffer + i * 144), GuestMemory.R32(buffer + i * 144 + 4)));
        }

        return result;
    }

    private void Initialize()
    {
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureInitializePrimitiveTouchRecognizer", 0u));
    }

    [Fact]
    public void AContactWithInfoOneLeavesOnceAndBeginsNothingUntilReleased()
    {
        Initialize();
        Frame([(5, 100, 100, 0)]);
        Assert.Equal([(BEGIN, (ushort)5)], Primitives());

        Frame([(5, 102, 100, InfoLocked)]);
        Assert.Equal([(LOCKED, (ushort)5)], Primitives());

        // still touching, the report plain again: no primitive, the id stays locked
        Frame([(5, 104, 100, 0)]);
        Assert.Empty(Primitives());
        Frame([(5, 106, 100, 0)]);
        Assert.Empty(Primitives());

        // released for one update: unlocked, the next press of the id begins
        Frame([]);
        Assert.Empty(Primitives());
        Frame([(5, 300, 300, 0)]);
        Assert.Equal([(BEGIN, (ushort)5)], Primitives());
    }

    [Fact]
    public void ANewContactWithInfoOneBeginsNothing()
    {
        Initialize();
        Frame([(9, 100, 100, InfoLocked)]);
        Assert.Empty(Primitives());
        Frame([(9, 100, 100, 0)]);
        Assert.Empty(Primitives());
        Frame([]);
        Frame([(9, 100, 100, 0)]);
        Assert.Equal([(BEGIN, (ushort)9)], Primitives());
    }

    /// <summary>A held sample (status 0x10000) locks every contact of its panel: the live one leaves in state 4, a new
    /// one begins nothing, and the other panel goes on.</summary>
    [Fact]
    public void AHeldSampleLocksEveryContactOfItsPanelOnly()
    {
        Initialize();
        Frame([(1, 100, 100, 0)], back: [(1, 500, 500, 0)]);
        Assert.Equal([(BEGIN, (ushort)1), (BEGIN, (ushort)0x101)], Primitives());

        Frame([(1, 100, 100, 0), (2, 800, 600, 0)], StatusHeld, back: [(1, 500, 500, 0)]);
        List<(uint State, ushort Id)> events = Primitives();
        Assert.Equal(2, events.Count);
        Assert.Contains((LOCKED, (ushort)1), events);
        Assert.Contains((ACTIVE, (ushort)0x101), events);

        Frame([(1, 100, 100, 0), (2, 800, 600, 0)], back: [(1, 500, 500, 0)]);
        Assert.Equal([(ACTIVE, (ushort)0x101)], Primitives());
    }

    /// <summary>A locked contact is released by its own absence: the other ids keep their lock.</summary>
    [Fact]
    public void EachIdIsReleasedByItsOwnAbsence()
    {
        Initialize();
        Frame([(1, 100, 100, InfoLocked), (2, 200, 200, InfoLocked)]);
        Frame([(2, 200, 200, 0)]);
        Assert.Empty(Primitives());
        Frame([(1, 100, 100, 0), (2, 200, 200, 0)]);
        Assert.Equal([(BEGIN, (ushort)1)], Primitives());
    }

    [Fact]
    public void ADragOfALockedContactEndsInStateFourAndTheIdStartsNoOther()
    {
        Initialize();
        uint drag = Recognizer(2);
        Frame([(3, 100, 100, 0)]);
        (uint eventId, uint state) = Assert.Single(Events(drag));
        Assert.Equal(BEGIN, state);
        Frame([(3, 150, 100, 0)]);
        Assert.Equal([(eventId, ACTIVE)], Events(drag));
        Frame([(3, 160, 100, InfoLocked)]);
        Assert.Equal([(eventId, LOCKED)], Events(drag));
        Frame([(3, 170, 100, 0)]);
        Assert.Empty(Events(drag));
        Frame([]);
        Assert.Empty(Events(drag));
        Frame([(3, 400, 400, 0)]);
        (uint nextId, uint nextState) = Assert.Single(Events(drag));
        Assert.Equal(BEGIN, nextState);
        Assert.NotEqual(eventId, nextId);
    }

    [Fact]
    public void ALockedContactTapsNothing()
    {
        Initialize();
        uint tap = Recognizer(1);
        Frame([(4, 300, 300, 0)]);
        Assert.Empty(Events(tap));
        Frame([(4, 300, 300, InfoLocked)]);
        Assert.Empty(Events(tap));
        Frame([]);
        Assert.Empty(Events(tap));
    }

    [Fact]
    public void AHoldOfALockedContactEndsInStateFour()
    {
        Initialize();
        uint hold = Recognizer(4);
        Frame([(6, 200, 200, 0)]);
        for (int i = 0; i < 40 && Events(hold).Count == 0; i++)
        {
            Frame([(6, 200, 200, 0)]);
        }

        Frame([(6, 200, 200, 0)]);
        (uint eventId, uint state) = Assert.Single(Events(hold));
        Assert.Equal(ACTIVE, state);
        Frame([(6, 200, 200, InfoLocked)]);
        Assert.Equal([(eventId, LOCKED)], Events(hold));
        Frame([(6, 200, 200, 0)]);
        Assert.Empty(Events(hold));
    }

    [Fact]
    public void APinchOfALockedContactEndsInStateFour()
    {
        Initialize();
        uint pinch = Recognizer(8);
        Frame([(1, 100, 100, 0), (2, 500, 500, 0)]);
        (uint eventId, uint state) = Assert.Single(Events(pinch));
        Assert.Equal(BEGIN, state);
        Frame([(1, 100, 100, 0), (2, 600, 600, InfoLocked)]);
        Assert.Equal([(eventId, LOCKED)], Events(pinch));
        Frame([(1, 100, 100, 0), (2, 600, 600, 0)]);
        Assert.Empty(Events(pinch));
    }

    /// <summary>The firmware's reset (also run by Initialize) clears the front panel's lock words, not the rear's.</summary>
    [Fact]
    public void ResetClearsTheFrontLocksOnly()
    {
        Initialize();
        Frame([(7, 100, 100, InfoLocked)], back: [(7, 100, 100, InfoLocked)]);
        Assert.Empty(Primitives());
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureResetPrimitiveTouchRecognizer"));
        Frame([(7, 100, 100, 0)], back: [(7, 100, 100, 0)]);
        Assert.Equal([(BEGIN, (ushort)7)], Primitives());
    }

    /// <summary>The capture names a locked contact: the primitive in state 4, then the id held back.</summary>
    [Fact]
    public void TheCaptureNamesTheLockedContacts()
    {
        Initialize();
        List<string> lines = LogCapture.Lines(VitaSharp.Core.Util.LogLevel.Info, () =>
        {
            Frame([(70, 929, 733, 0)]);
            Frame([(70, 929, 733, InfoLocked)]);
            Frame([(70, 929, 733, 0)]);
        });
        var gesture = lines.Where(l => l.Contains("[touch] gesture update", StringComparison.Ordinal)).ToList();
        Assert.Equal(3, gesture.Count);
        Assert.Contains("[LOCKED id 70 <- front report 70 (929,733)] [locked front report 70]", gesture[1], StringComparison.Ordinal);
        Assert.Contains("0 primitive(s) [locked front report 70]", gesture[2], StringComparison.Ordinal);
    }

    /// <summary>The neighbour that must not change: reports with info 0 in samples with status 0 (all the touch driver
    /// of the emulator writes) follow BEGIN, ACTIVE, END and a drag as before while the updates come at most 200 ms
    /// apart (FW 3.74 locks a panel only past 200 ms: <see cref="APanelSampleMoreThan200msAfterThePreviousUpdateLocksItsContacts"/>).</summary>
    [Fact]
    public void PlainReportsAreNeverLocked()
    {
        Initialize();
        uint drag = Recognizer(2);
        Frame([(5, 100, 100, 0)]);
        Assert.Equal([(BEGIN, (ushort)5)], Primitives());
        Assert.Equal(BEGIN, Assert.Single(Events(drag)).State);
        _timestamp += 184_000; // a long frame of exactly 200 ms: not past the firmware's limit
        Frame([(5, 120, 100, 0)]);
        Assert.Equal([(ACTIVE, (ushort)5)], Primitives());
        Assert.Equal(ACTIVE, Assert.Single(Events(drag)).State);
        Frame([]);
        Assert.Equal([(END, (ushort)5)], Primitives());
        Assert.Equal(END, Assert.Single(Events(drag)).State);
        Frame([(5, 100, 100, 0)]);
        Assert.Equal([(BEGIN, (ushort)5)], Primitives());
    }
}
