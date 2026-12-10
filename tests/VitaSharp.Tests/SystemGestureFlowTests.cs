using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// SceSystemGesture driven frame by frame with SceTouchData (+0 timestamp, +12 report count, 16-byte reports {id, force,
/// x, y}): primitive touch events (BEGIN 1 / ACTIVE 2 / END 3, 96 bytes each) and the tap, drag, tap-and-hold, pinch and
/// rotation recognizers (144-byte events). The time comes from the touch data's timestamp, so the tests set it.
/// </summary>
[Collection("guest")]
public sealed class SystemGestureFlowTests(GuestMemoryFixture fixture) : IDisposable
{
    // libsystemgesture (FW 3.74) error codes
    private const int INVALID_ARG = unchecked((int)0x80890001), NOT_INITIALIZED = unchecked((int)0x80890003);
    private const int OUT_OF_RANGE = unchecked((int)0x80890004), NOT_FOUND = unchecked((int)0x80890005);
    private const uint BEGIN = 1, ACTIVE = 2, END = 3;

    private readonly HleHarness _harness = new(fixture, "gesture");
    private SystemGesture SystemGesture => _harness.Module<SystemGesture>();
    private ulong _timestamp = 1_000_000_000_000; // far past the process clock, so the touch timestamps rule

    public void Dispose() => _harness.Dispose();

    private uint Touch => _touchBuf ??= _harness.Alloc(16 + 8 * 16);
    private uint? _touchBuf;

    /// <summary>One frame of front touch reports, <paramref name="dtUs"/> after the previous one.</summary>
    private void Frame(ulong dtUs, params (byte Id, short X, short Y)[] reports)
    {
        _timestamp += dtUs;
        uint d = Touch;
        GuestMemory.Fill(d, 0, 16 + 8 * 16);
        GuestMemory.Write(d, _timestamp);
        GuestMemory.W32(d + 12, (uint)reports.Length);
        for (int i = 0; i < reports.Length; i++)
        {
            uint r = d + 16 + (uint)i * 16;
            GuestMemory.Write(r, reports[i].Id);
            GuestMemory.Write(r + 1, (byte)64);
            GuestMemory.Write(r + 2, (ushort)reports[i].X);
            GuestMemory.Write(r + 4, (ushort)reports[i].Y);
        }
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureUpdatePrimitiveTouchRecognizer", d, 0u));
    }

    private uint Recognizer(uint type, short x = 0, short y = 0, short w = 1920, short h = 1088, uint param = 0)
    {
        uint rec = _harness.Alloc(307 * 8), rect = _harness.Alloc(8);
        GuestMemory.Write(rect, x);
        GuestMemory.Write(rect + 2, y);
        GuestMemory.Write(rect + 4, w);
        GuestMemory.Write(rect + 6, h);
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureCreateTouchRecognizer", rec, type, 0u, rect, param));
        return rec;
    }

    private List<byte[]> Events(uint rec)
    {
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureUpdateTouchRecognizer", rec));
        uint buf = _harness.Alloc(144 * 8), n = _harness.Word(0);
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureGetTouchEvents", rec, buf, 8u, new Ptr<uint>(n)));
        Assert.Equal((uint)Call(SystemGesture, "sceSystemGestureGetTouchEventsCount", rec), GuestMemory.R32(n));
        return Enumerable.Range(0, (int)GuestMemory.R32(n)).Select(i => GuestMemory.ReadSpan(buf + (uint)i * 144, 144).ToArray()).ToList();
    }

    private static uint State(byte[] e) => BitConverter.ToUInt32(e, 4);
    private static short S16(byte[] e, int o) => BitConverter.ToInt16(e, o);

    /// <summary>The recognizer state lives in the caller's SceSystemGestureTouchRecognizer buffer, so a copy of the
    /// buffer is the same recognizer and re-creating the scratch buffer it came from does not touch the copy (Assassin's
    /// Creed III Liberation builds each recognizer in one stack buffer and memcpy's it out; with the state keyed by
    /// address the copies answered INVALID_ARG, the game read that error as the event count and looped over 0x80800001
    /// events, overrunning a heap vector).</summary>
    [Fact]
    public void CopiedRecognizerBufferKeepsItsState()
    {
        const uint Size = 307 * 8;
        uint scratch = _harness.Alloc(Size), front = _harness.Alloc(Size), back = _harness.Alloc(Size);
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureInitializePrimitiveTouchRecognizer", 0u));
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureCreateTouchRecognizer", scratch, 2u, 0u, 0u, 0u)); // drag, front
        GuestMemory.Copy(front, scratch, Size);
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureCreateTouchRecognizer", scratch, 2u, 1u, 0u, 0u)); // drag, rear
        GuestMemory.Copy(back, scratch, Size);

        Frame(16_000, (7, 500, 400));
        Assert.Single(Events(front)); // the front touch began a drag
        Assert.Empty(Events(back)); // the rear panel saw nothing
        Assert.Empty(Events(scratch)); // still the last recognizer created there (rear)

        uint stray = _harness.Alloc(Size);
        GuestMemory.Fill(stray, 0, Size);
        Assert.Equal(NOT_INITIALIZED, Call(SystemGesture, "sceSystemGestureUpdateTouchRecognizer", stray)); // never created
        Assert.Equal(NOT_INITIALIZED, Call(SystemGesture, "sceSystemGestureGetTouchEventsCount", stray));
    }

    [Fact]
    public void PrimitiveEventsFollowEachFinger()
    {
        Assert.Equal(NOT_INITIALIZED, Call(SystemGesture, "sceSystemGestureUpdatePrimitiveTouchRecognizer", Touch, 0u));
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureInitializePrimitiveTouchRecognizer", 0u));
        Frame(16_000, (1, 100, 200));
        Assert.Equal(1, Call(SystemGesture, "sceSystemGestureGetPrimitiveTouchEventsCount"));
        uint ev = _harness.Alloc(96 * 4), n = _harness.Word(0);
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureGetPrimitiveTouchEvents", ev, 4u, new Ptr<uint>(n)));
        Assert.Equal(1u, GuestMemory.R32(n));
        Assert.Equal(BEGIN, GuestMemory.R32(ev));
        ushort id = GuestMemory.Read<ushort>(ev + 4);
        Assert.Equal((short)100, GuestMemory.Read<short>(ev + 6));  // press x
        Assert.Equal((short)200, GuestMemory.Read<short>(ev + 8));  // press y

        // the same report id moves: ACTIVE, with the delta and the time since the last frame
        Frame(16_000, (1, 130, 190));
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureGetPrimitiveTouchEventByIndex", 0u, ev));
        Assert.Equal(ACTIVE, GuestMemory.R32(ev));
        Assert.Equal(id, GuestMemory.Read<ushort>(ev + 4));
        Assert.Equal((short)130, GuestMemory.Read<short>(ev + 12));
        Assert.Equal((short)30, GuestMemory.Read<short>(ev + 18));
        Assert.Equal((short)-10, GuestMemory.Read<short>(ev + 20));
        Assert.Equal(16_000ul, GuestMemory.Read<ulong>(ev + 24));
        Assert.Equal(16_000ul, GuestMemory.Read<ulong>(ev + 32)); // since the press

        // a second finger is a new primitive
        Frame(16_000, (1, 130, 190), (2, 800, 600));
        Assert.Equal(2, Call(SystemGesture, "sceSystemGestureGetPrimitiveTouchEventsCount"));
        // the first finger lifts: END for one frame, then gone
        Frame(16_000, (2, 800, 600));
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureGetPrimitiveTouchEventByPrimitiveID", (uint)id, ev));
        Assert.Equal(END, GuestMemory.R32(ev));
        Frame(16_000, (2, 800, 600));
        Assert.Equal(1, Call(SystemGesture, "sceSystemGestureGetPrimitiveTouchEventsCount"));
        Assert.Equal(NOT_FOUND, Call(SystemGesture, "sceSystemGestureGetPrimitiveTouchEventByPrimitiveID", (uint)id, ev));
        Assert.Equal(OUT_OF_RANGE, Call(SystemGesture, "sceSystemGestureGetPrimitiveTouchEventByIndex", 5u, ev));
        Assert.Equal(INVALID_ARG, Call(SystemGesture, "sceSystemGestureGetPrimitiveTouchEventByIndex", 0u, 0u));
        // a NULL buffer is a bad argument (FW 3.74) and the count is not written
        GuestMemory.Write(n, 0xFFFFu);
        Assert.Equal(INVALID_ARG, Call(SystemGesture, "sceSystemGestureGetPrimitiveTouchEvents", 0u, 4u, new Ptr<uint>(n)));
        Assert.Equal(0xFFFFu, GuestMemory.R32(n));
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureResetPrimitiveTouchRecognizer"));
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureGetPrimitiveTouchEventsCount"));
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureFinalizePrimitiveTouchRecognizer"));
        Assert.Equal(NOT_INITIALIZED, Call(SystemGesture, "sceSystemGestureUpdatePrimitiveTouchRecognizer", Touch, 0u));
    }

    [Fact]
    public void TapsAndDoubleTaps()
    {
        Call(SystemGesture, "sceSystemGestureInitializePrimitiveTouchRecognizer", 0u);
        uint param = _harness.Alloc(4);
        GuestMemory.Write(param, (byte)2); // up to double taps
        uint tap = Recognizer(1, 0, 0, 960, 1088, param);
        Frame(16_000, (1, 300, 300));
        Assert.Empty(Events(tap));
        Frame(100_000);
        byte[] e = Assert.Single(Events(tap));
        Assert.Equal(END, State(e));
        Assert.Equal(1u, BitConverter.ToUInt32(e, 8));  // TAP
        Assert.Equal((short)300, S16(e, 26));
        Assert.Equal(1, e[30]);                          // tap count
        // a second tap soon after, nearby: a double tap
        Frame(100_000, (1, 310, 305));
        Events(tap);
        Frame(80_000);
        e = Assert.Single(Events(tap));
        Assert.Equal(2, e[30]);
        // a tap outside the rectangle, a long press and a slide are no taps
        // FW 3.74 locks a sample more than 200 ms after the previous update's: an empty update first
        Frame(450_000);
        Frame(50_000, (1, 1500, 300));
        Frame(50_000);
        Assert.Empty(Events(tap));
        // FW 3.74 locks a sample more than 200 ms after the previous update's: an empty update first
        Frame(450_000);
        Frame(50_000, (1, 300, 300));
        Frame(600_000);
        Assert.Empty(Events(tap));
        // FW 3.74 locks a sample more than 200 ms after the previous update's: an empty update first
        Frame(450_000);
        Frame(50_000, (1, 300, 300));
        Frame(50_000, (1, 400, 300));
        Frame(50_000);
        Events(tap); // the move frame
        Assert.Empty(Events(tap));
        // events by index / id
        // FW 3.74 locks a sample more than 200 ms after the previous update's: an empty update first
        Frame(450_000);
        Frame(50_000, (1, 100, 100));
        Frame(50_000);
        e = Assert.Single(Events(tap));
        uint dst = _harness.Alloc(144);
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureGetTouchEventByIndex", tap, 0u, dst));
        Assert.Equal(BitConverter.ToUInt32(e, 0), GuestMemory.R32(dst));
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureGetTouchEventByEventID", tap, BitConverter.ToUInt32(e, 0), dst));
        Assert.Equal(NOT_FOUND, Call(SystemGesture, "sceSystemGestureGetTouchEventByEventID", tap, 0xFFFFu, dst));
        Assert.Equal(OUT_OF_RANGE, Call(SystemGesture, "sceSystemGestureGetTouchEventByIndex", tap, 1u, dst));
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureResetTouchRecognizer", tap));
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureGetTouchEventsCount", tap));
    }

    [Fact]
    public void DragBeginsAtTouchDownAndEndsOnRelease()
    {
        Call(SystemGesture, "sceSystemGestureInitializePrimitiveTouchRecognizer", 0u);
        uint drag = Recognizer(2);
        Frame(16_000, (1, 100, 100));
        byte[] e = Assert.Single(Events(drag));
        Assert.Equal(BEGIN, State(e));
        uint id = BitConverter.ToUInt32(e, 0);
        Frame(16_000, (1, 150, 120));
        e = Assert.Single(Events(drag));
        Assert.Equal(ACTIVE, State(e));
        Assert.Equal(id, BitConverter.ToUInt32(e, 0));
        Assert.Equal((short)50, S16(e, 26));   // delta
        Assert.Equal((short)150, S16(e, 30));  // current
        Assert.Equal((short)100, S16(e, 34));  // pressed at
        Frame(16_000);
        e = Assert.Single(Events(drag));
        Assert.Equal(END, State(e));
        // pressed and released between two updates: begin and end together
        Frame(16_000, (2, 500, 500));
        Frame(16_000);
        List<byte[]> both = Events(drag);
        Assert.Equal([BEGIN, END], both.Select(State).ToArray());
        Assert.Equal(BitConverter.ToUInt32(both[0], 0), BitConverter.ToUInt32(both[1], 0));
    }

    [Fact]
    public void TapAndHoldNeedsHalfASecondStill()
    {
        Call(SystemGesture, "sceSystemGestureInitializePrimitiveTouchRecognizer", 0u);
        uint hold = Recognizer(4);
        Frame(16_000, (1, 200, 200));
        Assert.Empty(Events(hold));
        // the contact stays down in updates at most 200 ms apart (FW 3.74 locks a later sample)
        Frame(150_000, (1, 202, 201));
        Frame(150_000, (1, 202, 201));
        Assert.Empty(Events(hold));
        Frame(150_000, (1, 203, 201));
        Frame(150_000, (1, 203, 201));
        Assert.Equal(BEGIN, State(Assert.Single(Events(hold))));
        Frame(16_000, (1, 203, 201));
        Assert.Equal(ACTIVE, State(Assert.Single(Events(hold))));
        Frame(16_000, (1, 400, 201)); // moved away: ends
        Assert.Equal(END, State(Assert.Single(Events(hold))));
    }

    [Fact]
    public void PinchAndRotation()
    {
        Call(SystemGesture, "sceSystemGestureInitializePrimitiveTouchRecognizer", 0u);
        uint pinch = Recognizer(8), rot = Recognizer(0x10);
        Frame(16_000, (1, 500, 500), (2, 700, 500));
        Assert.Equal(BEGIN, State(Assert.Single(Events(pinch))));
        Assert.Equal(BEGIN, State(Assert.Single(Events(rot))));
        // spread to twice the distance; turn the second finger a quarter turn around the first
        Frame(16_000, (1, 500, 500), (2, 900, 500));
        byte[] e = Assert.Single(Events(pinch));
        Assert.Equal(ACTIVE, State(e));
        Assert.Equal(2f, BitConverter.ToSingle(e, 24), 3);
        Frame(16_000, (1, 500, 500), (2, 500, 900));
        Events(pinch);
        e = Assert.Single(Events(rot));
        Assert.Equal(MathF.PI / 2, BitConverter.ToSingle(e, 24), 3);
        // a finger lifts: the gesture ends
        Frame(16_000, (1, 500, 500));
        Events(rot);
        List<byte[]> end = Events(pinch);
        Assert.Contains(end, x => State(x) == END);
    }

    private uint _backBuf;

    /// <summary>One frame of front and rear reports (the rear buffer is the second argument of the update).</summary>
    private void FrameBoth(ulong dtUs, (byte Id, short X, short Y)[] front, (byte Id, short X, short Y)[] back)
    {
        if (_backBuf == 0)
        {
            _backBuf = _harness.Alloc(16 + 8 * 16);
        }

        _timestamp += dtUs;
        uint frontData = Touch;
        WriteTouchData(frontData, front);
        WriteTouchData(_backBuf, back);
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureUpdatePrimitiveTouchRecognizer", frontData, _backBuf));
    }

    private void WriteTouchData(uint data, (byte Id, short X, short Y)[] reports)
    {
        GuestMemory.Fill(data, 0, 16 + 8 * 16);
        GuestMemory.Write(data, _timestamp);
        GuestMemory.W32(data + 12, (uint)reports.Length);
        for (int i = 0; i < reports.Length; i++)
        {
            uint report = data + 16 + (uint)i * 16;
            GuestMemory.Write(report, reports[i].Id);
            GuestMemory.Write(report + 1, (byte)64);
            GuestMemory.Write(report + 2, (ushort)reports[i].X);
            GuestMemory.Write(report + 4, (ushort)reports[i].Y);
        }
    }

    /// <summary>The primitive events of the last update: (state, primitiveID, current x).</summary>
    private List<(uint State, ushort Id, short X)> Primitives()
    {
        uint buffer = _harness.Alloc(96 * 16), count = _harness.Word(0);
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureGetPrimitiveTouchEvents", buffer, 16u, new Ptr<uint>(count)));
        var result = new List<(uint State, ushort Id, short X)>();
        for (uint i = 0; i < GuestMemory.R32(count); i++)
        {
            uint ev = buffer + i * 96;
            result.Add((GuestMemory.R32(ev), GuestMemory.Read<ushort>(ev + 4), GuestMemory.Read<short>(ev + 12)));
        }

        return result;
    }

    /// <summary>The primitive with <paramref name="primitiveId"/>: its state, or null when the lookup fails.</summary>
    private uint? StateById(uint primitiveId)
    {
        uint dst = _harness.Alloc(96);
        int result = Call(SystemGesture, "sceSystemGestureGetPrimitiveTouchEventByPrimitiveID", primitiveId, dst);
        if (result != 0)
        {
            return null;
        }

        Assert.Equal((ushort)primitiveId, GuestMemory.Read<ushort>(dst + 4));
        return GuestMemory.R32(dst);
    }

    /// <summary>libsystemgesture (FW 3.74) names a primitive after its touch report: primitiveID = port &lt;&lt; 8 |
    /// report id. Table Football (PCSF00062) takes report[i].id from its sceTouchPeek data and looks for the primitive
    /// event with that primitiveID; with the HLE numbering primitives by its own counter (1, 2, 3...) the id of a
    /// contact the update saw as the 70th host contact never matched, and the OK button never got its tap.</summary>
    [Fact]
    public void PrimitiveIdIsTheTouchReportId()
    {
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureInitializePrimitiveTouchRecognizer", 0u));
        Frame(16_000, (70, 929, 733));
        Assert.Equal([(BEGIN, (ushort)70, (short)929)], Primitives());
        Assert.Equal(BEGIN, StateById(70));
        Frame(16_000, (70, 931, 735));
        Assert.Equal([(ACTIVE, (ushort)70, (short)931)], Primitives());
        Assert.Equal(ACTIVE, StateById(70));
        Frame(16_000);
        Assert.Equal([(END, (ushort)70, (short)931)], Primitives());
        Assert.Equal(END, StateById(70));
        Frame(16_000);
        Assert.Empty(Primitives());
        Assert.Null(StateById(70));
    }

    [Fact]
    public void TwoFingersKeepTheirReportIds()
    {
        Call(SystemGesture, "sceSystemGestureInitializePrimitiveTouchRecognizer", 0u);
        Frame(16_000, (5, 100, 100), (9, 900, 500));
        Assert.Equal(BEGIN, StateById(5));
        Assert.Equal(BEGIN, StateById(9));
        // the fingers swap places in the report array: each keeps its id
        Frame(16_000, (9, 910, 500), (5, 110, 100));
        Assert.Equal(ACTIVE, StateById(5));
        Assert.Equal(ACTIVE, StateById(9));
        Assert.Contains((ACTIVE, (ushort)9, (short)910), Primitives());
        Assert.Contains((ACTIVE, (ushort)5, (short)110), Primitives());
        Frame(16_000, (9, 910, 500));
        Assert.Equal(END, StateById(5));
        Assert.Equal(ACTIVE, StateById(9));
    }

    /// <summary>The rear panel's primitives carry the port in the high byte (0x100 | report id), so the same report
    /// id on both panels is two primitives.</summary>
    [Fact]
    public void RearPanelPrimitiveIdCarriesThePort()
    {
        Call(SystemGesture, "sceSystemGestureInitializePrimitiveTouchRecognizer", 0u);
        FrameBoth(16_000, [(3, 500, 400)], [(3, 800, 600)]);
        Assert.Equal(BEGIN, StateById(3));
        Assert.Equal(BEGIN, StateById(0x103));
        List<(uint State, ushort Id, short X)> events = Primitives();
        Assert.Contains((BEGIN, (ushort)3, (short)500), events);
        Assert.Contains((BEGIN, (ushort)0x103, (short)800), events);
        FrameBoth(16_000, [(3, 500, 400)], []);
        Assert.Equal(ACTIVE, StateById(3));
        Assert.Equal(END, StateById(0x103));
    }

    /// <summary>A report id that comes back after its END is a new contact: BEGIN at the new place, and a
    /// tap-and-hold that ended on the old contact does not carry over to the new one.</summary>
    [Fact]
    public void ReturningReportIdIsANewContact()
    {
        Call(SystemGesture, "sceSystemGestureInitializePrimitiveTouchRecognizer", 0u);
        uint hold = Recognizer(4), drag = Recognizer(2);
        Frame(16_000, (1, 200, 200));
        Events(hold);
        Events(drag);
        // the contact stays down in updates at most 200 ms apart (FW 3.74 locks a later sample)
        Frame(150_000, (1, 200, 200));
        Frame(150_000, (1, 200, 200));
        Frame(150_000, (1, 200, 200));
        Frame(150_000, (1, 200, 200));
        Assert.Equal(BEGIN, State(Assert.Single(Events(hold))));
        Events(drag);
        Frame(16_000);
        Assert.Equal(END, State(Assert.Single(Events(hold))));
        Assert.Equal(END, State(Assert.Single(Events(drag))));
        // the same id presses again at once, elsewhere
        Frame(16_000, (1, 600, 300));
        Assert.Equal([(BEGIN, (ushort)1, (short)600)], Primitives());
        uint dst = _harness.Alloc(96);
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureGetPrimitiveTouchEventByPrimitiveID", 1u, dst));
        Assert.Equal((short)600, GuestMemory.Read<short>(dst + 6)); // pressed at the new place
        Assert.Equal(0ul, GuestMemory.Read<ulong>(dst + 32));      // no time since the press yet
        Assert.Empty(Events(hold));                                  // not held long enough
        byte[] e = Assert.Single(Events(drag));
        Assert.Equal(BEGIN, State(e));
        Assert.Equal((short)600, S16(e, 34));
    }

    /// <summary>The tap and drag events name the primitive by the same id (+24), so a game can match a gesture with
    /// its touch report.</summary>
    [Fact]
    public void RecognizerEventsNameThePrimitiveByReportId()
    {
        Call(SystemGesture, "sceSystemGestureInitializePrimitiveTouchRecognizer", 0u);
        uint tap = Recognizer(1), drag = Recognizer(2);
        Frame(16_000, (42, 300, 300));
        Events(tap);
        Assert.Equal((ushort)42, BitConverter.ToUInt16(Assert.Single(Events(drag)), 24));
        Frame(50_000);
        Assert.Equal((ushort)42, BitConverter.ToUInt16(Assert.Single(Events(tap)), 24));
        Assert.Equal((ushort)42, BitConverter.ToUInt16(Assert.Single(Events(drag)), 24));
    }

    /// <summary>"Gravar tudo": each update that changes the primitives logs them (state, primitiveID, panel and report
    /// id, position), and the session counters name the last change; an update that changes nothing logs nothing.</summary>
    [Fact]
    public void UpdatesAreLoggedForTheCapture()
    {
        Call(SystemGesture, "sceSystemGestureInitializePrimitiveTouchRecognizer", 0u);
        List<string> lines = LogCapture.Lines(VitaSharp.Core.Util.LogLevel.Info, () =>
        {
            Frame(16_000, (70, 929, 733));
            Frame(16_000, (70, 929, 733));
            Frame(16_000, (70, 929, 733));
        });
        var gesture = lines.Where(l => l.Contains("[touch] gesture update", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, gesture.Count); // BEGIN, then ACTIVE; the third frame is the same ACTIVE
        Assert.Contains("1 primitive(s) [BEGIN id 70 <- front report 70 (929,733)]", gesture[0], StringComparison.Ordinal);
        Assert.Contains("[ACTIVE id 70 <- front report 70 (929,733)]", gesture[1], StringComparison.Ordinal);
        Assert.Contains("[ACTIVE id 70 <- front report 70 (929,733)]", VitaSharp.Core.Input.TouchDiagnostics.Describe(), StringComparison.Ordinal);
    }

    /// <summary>The ids follow the reports across Finalize/Initialize (no counter carried over from before).</summary>
    [Fact]
    public void ReinitializeKeepsReportIds()
    {
        Call(SystemGesture, "sceSystemGestureInitializePrimitiveTouchRecognizer", 0u);
        Frame(16_000, (12, 100, 100));
        Frame(16_000);
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureFinalizePrimitiveTouchRecognizer"));
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureInitializePrimitiveTouchRecognizer", 0u));
        Assert.Empty(Primitives());
        Frame(16_000, (12, 100, 100));
        Assert.Equal([(BEGIN, (ushort)12, (short)100)], Primitives());
    }

    [Fact]
    public void RecognizerInformationAndErrors()
    {
        uint rec = Recognizer(2, 10, 20, 300, 400), info = _harness.Alloc(280);
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureGetTouchRecognizerInformation", rec, info));
        Assert.Equal(2u, GuestMemory.R32(info));
        Assert.Equal((short)10, GuestMemory.Read<short>(info + 8));
        Assert.Equal((short)400, GuestMemory.Read<short>(info + 14));
        uint rect = _harness.Alloc(8);
        GuestMemory.Write(rect + 4, (short)50);
        GuestMemory.Write(rect + 6, (short)60);
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureUpdateTouchRecognizerRectangle", rec, rect));
        Call(SystemGesture, "sceSystemGestureGetTouchRecognizerInformation", rec, info);
        Assert.Equal((short)0, GuestMemory.Read<short>(info + 8));
        Assert.Equal((short)60, GuestMemory.Read<short>(info + 14));
        // NULL rectangle: a bad argument (FW 3.74), the rectangle stays as it was
        Assert.Equal(INVALID_ARG, Call(SystemGesture, "sceSystemGestureUpdateTouchRecognizerRectangle", rec, 0u));
        Call(SystemGesture, "sceSystemGestureGetTouchRecognizerInformation", rec, info);
        Assert.Equal((short)50, GuestMemory.Read<short>(info + 12));

        uint unknown = _harness.Alloc(16), n = _harness.Word(5);
        // a buffer Create never filled is "not initialised"; a NULL pointer is a bad argument
        Assert.Equal(NOT_INITIALIZED, Call(SystemGesture, "sceSystemGestureGetTouchRecognizerInformation", unknown, info));
        Assert.Equal(INVALID_ARG, Call(SystemGesture, "sceSystemGestureGetTouchRecognizerInformation", rec, 0u));
        Assert.Equal(INVALID_ARG, Call(SystemGesture, "sceSystemGestureGetTouchRecognizerInformation", 0u, info));
        Assert.Equal(NOT_INITIALIZED, Call(SystemGesture, "sceSystemGestureUpdateTouchRecognizerRectangle", unknown, rect));
        Assert.Equal(NOT_INITIALIZED, Call(SystemGesture, "sceSystemGestureResetTouchRecognizer", unknown));
        Assert.Equal(NOT_INITIALIZED, Call(SystemGesture, "sceSystemGestureUpdateTouchRecognizer", unknown));
        Assert.Equal(INVALID_ARG, Call(SystemGesture, "sceSystemGestureUpdateTouchRecognizer", 0u));
        Assert.Equal(NOT_INITIALIZED, Call(SystemGesture, "sceSystemGestureGetTouchEvents", unknown, 0u, 1u, new Ptr<uint>(n)));
        Assert.Equal(0u, GuestMemory.R32(n));
        Assert.Equal(NOT_INITIALIZED, Call(SystemGesture, "sceSystemGestureGetTouchEventsCount", unknown));
        Assert.Equal(NOT_INITIALIZED, Call(SystemGesture, "sceSystemGestureGetTouchEventByIndex", unknown, 0u, info));
        Assert.Equal(INVALID_ARG, Call(SystemGesture, "sceSystemGestureGetTouchEventByIndex", rec, 0u, 0u));
        Assert.Equal(NOT_INITIALIZED, Call(SystemGesture, "sceSystemGestureGetTouchEventByEventID", unknown, 0u, info));
        Assert.Equal(INVALID_ARG, Call(SystemGesture, "sceSystemGestureGetTouchEventByEventID", rec, 0u, 0u));
    }

    /// <summary>The primitive recognizer answers with libsystemgesture's own codes (0x8089xxxx, FW 3.74): every call
    /// before Initialize (and after Finalize) is "not initialised", an update with neither panel is a bad argument, an
    /// index past the count is out of range and a primitiveID with no event is "not found".</summary>
    [Fact]
    public void PrimitiveRecognizerErrorsAreTheFirmwareCodes()
    {
        uint ev = _harness.Alloc(96), n = _harness.Word(0);
        Assert.Equal(NOT_INITIALIZED, Call(SystemGesture, "sceSystemGestureUpdatePrimitiveTouchRecognizer", Touch, 0u));
        Assert.Equal(NOT_INITIALIZED, Call(SystemGesture, "sceSystemGestureResetPrimitiveTouchRecognizer"));
        Assert.Equal(NOT_INITIALIZED, Call(SystemGesture, "sceSystemGestureGetPrimitiveTouchEventsCount"));
        Assert.Equal(NOT_INITIALIZED, Call(SystemGesture, "sceSystemGestureGetPrimitiveTouchEvents", ev, 1u, new Ptr<uint>(n)));
        Assert.Equal(NOT_INITIALIZED, Call(SystemGesture, "sceSystemGestureGetPrimitiveTouchEventByIndex", 0u, ev));
        Assert.Equal(NOT_INITIALIZED, Call(SystemGesture, "sceSystemGestureGetPrimitiveTouchEventByPrimitiveID", 1u, ev));

        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureInitializePrimitiveTouchRecognizer", 0u));
        Assert.Equal(INVALID_ARG, Call(SystemGesture, "sceSystemGestureUpdatePrimitiveTouchRecognizer", 0u, 0u));
        Frame(16_000, (4, 100, 100));
        Assert.Equal(OUT_OF_RANGE, Call(SystemGesture, "sceSystemGestureGetPrimitiveTouchEventByIndex", 1u, ev));
        Assert.Equal(INVALID_ARG, Call(SystemGesture, "sceSystemGestureGetPrimitiveTouchEventByIndex", 0u, 0u));
        Assert.Equal(NOT_FOUND, Call(SystemGesture, "sceSystemGestureGetPrimitiveTouchEventByPrimitiveID", 0x104u, ev)); // rear 4
        Assert.Equal(INVALID_ARG, Call(SystemGesture, "sceSystemGestureGetPrimitiveTouchEventByPrimitiveID", 4u, 0u));
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureGetPrimitiveTouchEventByPrimitiveID", 4u, ev));

        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureFinalizePrimitiveTouchRecognizer"));
        Assert.Equal(NOT_INITIALIZED, Call(SystemGesture, "sceSystemGestureGetPrimitiveTouchEventsCount"));
    }
}
