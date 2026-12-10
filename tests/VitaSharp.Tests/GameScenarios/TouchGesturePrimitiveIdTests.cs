using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Host;
using VitaSharp.Core.Input;
using VitaSharp.Core.Memory;
using Xunit;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests.GameScenarios;

/// <summary>
/// Game scenario (catalogue: .claude/banco-jogos/cenarios.md, "Table Football", PCSF00062): the OK button of the
/// "IMPORTANT INFORMATION" screen is read through SceSystemGesture's primitive events, matched to the touch report by
/// id. Each frame the game calls sceTouchPeek(0, data, 1), sceSystemGestureUpdatePrimitiveTouchRecognizer(data, NULL)
/// and sceSystemGestureGetPrimitiveTouchEvents(events, 24, &amp;n), takes report[i].id from its touch data and looks for
/// the primitive event whose primitiveID (u16 at +4 of the 96-byte event) equals it; no match = no touch on the button.
/// On the console libsystemgesture (FW 3.74, sceSystemGestureUpdatePrimitiveTouchRecognizer) names the primitive after
/// the report: primitiveID = port &lt;&lt; 8 | report id. The touch driver gives every new contact the next id (1..127),
/// including contacts made while the game was on screens that never call the update, so the ids the update sees start
/// wherever the panel's numbering is. The HLE once numbered primitives with its own counter that only moved on contacts
/// the update saw: after 69 contacts on other screens the OK button's touch had report id 70 and primitive 1, and the
/// game never found it. Fix frozen: 79f9787b + 4cd41bdc (fix/tfbgesture). The touches come from the host input through
/// SceTouch, as in the game; no game data.
/// </summary>
[Collection("guest")]
public sealed class TouchGesturePrimitiveIdTests(GuestMemoryFixture fixture) : IDisposable
{
    private const uint TouchDataSize = 16 + 8 * 16;
    private const uint EventSize = 96, EventCapacity = 24;
    private const uint Begin = 1, Active = 2, End = 3;
    private const int NotFound = unchecked((int)0x80890005);

    private readonly HleHarness _harness = new(fixture, "gstfb");

    /// <summary>The guest's time is the test's: each game frame is one 60 Hz frame of guest time, and the peeks of the
    /// screens in between take none, so libsystemgesture's 200 ms panel delay lock (FW 3.74) never depends on how fast
    /// the host runs the steps.</summary>
    private readonly ControlledGuestClock _clock = ControlledGuestClock.Stop();
    private readonly ScriptedInput _input = new();
    private int _hostContact = 100;

    public void Dispose()
    {
        _clock.Dispose();
        _harness.Dispose();
    }

    private sealed class ScriptedInput : IInputBackend
    {
        public List<TouchPoint> Front = [];
        public List<TouchPoint> Back = [];
        public ControllerState GetController(int port) => ControllerState.Neutral;
        public IReadOnlyList<TouchPoint> GetTouches(bool back) => back ? Back : Front;
    }

    private Touch TouchModule => _harness.Module<Touch>();
    private SystemGesture Gesture => _harness.Module<SystemGesture>();

    /// <summary>The game's per-frame touch state for one report: what its lookup of report.id found.</summary>
    private readonly record struct Lookup(byte ReportId, uint? State);

    /// <summary>
    /// One frame of the game: peek one buffer of <paramref name="port"/>, update the primitive recognizer (front data,
    /// or rear data as the second argument), get the primitive events and, for each report of the touch data, look for
    /// the event with primitiveID = (port &lt;&lt; 8) | report.id, as Table Football's 0x8103A4AC does.
    /// </summary>
    private List<Lookup> GameFrame(uint data, uint events, int port = 0)
    {
        _clock.Advance(16_667);
        Assert.Equal(1, Call(TouchModule, "sceTouchPeek", port, data, 1u));
        uint front = port == 0 ? data : 0;
        uint back = port == 1 ? data : 0;
        Assert.Equal(0, Call(Gesture, "sceSystemGestureUpdatePrimitiveTouchRecognizer", front, back));
        uint count = _harness.Word(0);
        Assert.Equal(0, Call(Gesture, "sceSystemGestureGetPrimitiveTouchEvents", events, EventCapacity, new Ptr<uint>(count)));
        var found = new List<Lookup>();
        uint reports = GuestMemory.R32(data + 12);
        for (uint i = 0; i < reports; i++)
        {
            byte reportId = GuestMemory.Read<byte>(data + 16 + 16 * i);
            ushort wanted = (ushort)((port << 8) | reportId);
            uint? state = null;
            for (uint e = 0; e < GuestMemory.R32(count); e++)
            {
                if (GuestMemory.Read<ushort>(events + e * EventSize + 4) == wanted)
                {
                    state = GuestMemory.R32(events + e * EventSize);
                }
            }

            found.Add(new Lookup(reportId, state));
        }

        return found;
    }

    /// <summary>Taps made while the game is on screens that only peek the panel (no gesture update): each is a new
    /// contact, so the panel's report ids move on.</summary>
    private void TapsTheUpdateNeverSees(uint data, int taps, bool rear = false)
    {
        int port = rear ? 1 : 0;
        for (int i = 0; i < taps; i++)
        {
            List<TouchPoint> panel = rear ? _input.Back : _input.Front;
            panel.Add(new TouchPoint(_hostContact++, 0.2f, 0.2f));
            Call(TouchModule, "sceTouchPeek", port, data, 1u);
            panel.Clear();
            Call(TouchModule, "sceTouchPeek", port, data, 1u);
        }
    }

    private (uint Data, uint Events) StartGame()
    {
        _harness.Emu.Host.Input = _input;
        TouchDiagnostics.Reset();
        Assert.Equal(0, Call(TouchModule, "sceTouchSetSamplingState", 0, 1u));
        Assert.Equal(0, Call(TouchModule, "sceTouchSetSamplingState", 1, 1u));
        return (_harness.Alloc(TouchDataSize), _harness.Alloc(EventSize * EventCapacity));
    }

    /// <summary>
    /// The game's screen: a finger on the OK button for three frames, then lifted. Every frame the game finds the
    /// primitive of its report (BEGIN, ACTIVE, ACTIVE), and the frame after the lift the remembered id is END, so the
    /// button gets its tap. <paramref name="unseenTaps"/>: contacts on earlier screens that never called the update
    /// (69 = the capture's report id 70); <paramref name="seenTaps"/>: contacts an earlier screen did run through the
    /// update (the old counter moved only on those).
    /// </summary>
    [Theory]
    [InlineData(69, 0)]
    [InlineData(69, 3)]
    [InlineData(0, 0)]
    [InlineData(130, 2)]
    public void TheOkButtonsTouchIsFoundByItsReportIdAfterTapsTheUpdateNeverSaw(int unseenTaps, int seenTaps)
    {
        (uint data, uint events) = StartGame();
        Assert.Equal(0, Call(Gesture, "sceSystemGestureInitializePrimitiveTouchRecognizer", 0u));
        for (int i = 0; i < seenTaps; i++)
        {
            _input.Front.Add(new TouchPoint(_hostContact++, 0.8f, 0.8f));
            GameFrame(data, events);
            _input.Front.Clear();
            GameFrame(data, events);
            GameFrame(data, events);
        }

        TapsTheUpdateNeverSees(data, unseenTaps);

        _input.Front.Add(new TouchPoint(_hostContact++, 0.5f, 0.7f)); // the OK button
        var states = new List<uint?>();
        byte okId = 0;
        for (int frame = 0; frame < 3; frame++)
        {
            Lookup lookup = Assert.Single(GameFrame(data, events));
            okId = lookup.ReportId;
            states.Add(lookup.State);
        }

        _input.Front.Clear();
        Assert.Empty(GameFrame(data, events));
        uint byId = _harness.Alloc(EventSize);
        int result = Call(Gesture, "sceSystemGestureGetPrimitiveTouchEventByPrimitiveID", (uint)okId, byId);

        Assert.True(states.SequenceEqual(new uint?[] { Begin, Active, Active }),
            $"the game's lookup of report id {okId} found [{string.Join(", ", states.Select(s => s?.ToString() ?? "nothing"))}] "
            + "(want BEGIN, ACTIVE, ACTIVE; nothing = the primitive has another id, Table Football's OK never gets the touch)");
        Assert.Equal(0, result);
        Assert.Equal(End, GuestMemory.R32(byId));
        Assert.Equal((ushort)okId, GuestMemory.Read<ushort>(byId + 4));
        int expectedId = (seenTaps + unseenTaps) % 127 + 1;
        Assert.Equal(expectedId, okId); // the panel numbered every contact, seen or not
    }

    /// <summary>The neighbour on the rear panel: its primitives carry the port (0x100 | report id), also after contacts
    /// the update never saw, and a front lookup of the bare report id finds nothing.</summary>
    [Fact]
    public void TheRearPanelsTouchIsFoundByPortAndReportIdAfterUnseenTaps()
    {
        (uint data, uint events) = StartGame();
        Assert.Equal(0, Call(Gesture, "sceSystemGestureInitializePrimitiveTouchRecognizer", 0u));
        TapsTheUpdateNeverSees(data, 40, rear: true);
        _input.Back.Add(new TouchPoint(_hostContact++, 0.5f, 0.5f));
        Lookup lookup = Assert.Single(GameFrame(data, events, port: 1));
        Assert.Equal((byte)41, lookup.ReportId);
        Assert.Equal(Begin, lookup.State);
        uint byId = _harness.Alloc(EventSize);
        Assert.Equal(NotFound, Call(Gesture, "sceSystemGestureGetPrimitiveTouchEventByPrimitiveID", (uint)lookup.ReportId, byId));
        Assert.Equal(0, Call(Gesture, "sceSystemGestureGetPrimitiveTouchEventByPrimitiveID", 0x100u | lookup.ReportId, byId));
        Assert.Equal(Begin, GuestMemory.R32(byId));
    }

    /// <summary>The neighbour with two fingers (a game that reads more than one report): each report's lookup finds its
    /// own primitive, after unseen taps too.</summary>
    [Fact]
    public void TwoFingersAfterUnseenTapsEachFindTheirOwnPrimitive()
    {
        (uint data, uint events) = StartGame();
        Assert.Equal(0, Call(Gesture, "sceSystemGestureInitializePrimitiveTouchRecognizer", 0u));
        TapsTheUpdateNeverSees(data, 20);
        _input.Front.Add(new TouchPoint(_hostContact++, 0.3f, 0.5f));
        _input.Front.Add(new TouchPoint(_hostContact++, 0.7f, 0.5f));
        List<Lookup> first = GameFrame(data, events);
        Assert.Equal(2, first.Count);
        Assert.All(first, lookup => Assert.Equal(Begin, lookup.State));
        Assert.NotEqual(first[0].ReportId, first[1].ReportId);
        List<Lookup> second = GameFrame(data, events);
        Assert.All(second, lookup => Assert.Equal(Active, lookup.State));
    }
}
