using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The panel delay lock of libsystemgesture (FW 3.74, sceSystemGestureUpdatePrimitiveTouchRecognizer, NID 0xDF4C665A):
/// each update keeps the last SceTouchData of each panel it was given, and a panel whose sample comes more than
/// 200000 us (SceTouchData.timeStamp) after the one kept locks every contact of that sample, as status 0x10000 does.
/// The first sample after Initialize (none kept yet) never locks; Reset keeps the samples; a panel passed as NULL keeps
/// its old one. The emulator measures the gap on the guest's clock less what only the host spent (a shader compile,
/// a pipeline build, the pause), which the console never spends: a host stall alone locks nothing. And only when the
/// game presented two or more frames between the samples: a game the host runs slowly but that updates every frame
/// never locks. The timestamps, the host stall and the presented frames are the test's, never the host's clock.
/// </summary>
[Collection("guest")]
public sealed class SystemGesturePanelDelayTests(GuestMemoryFixture fixture) : IDisposable
{
    private const uint BEGIN = 1, ACTIVE = 2, END = 3, LOCKED = 4;

    private readonly HleHarness _harness = new(fixture, "gesturedelay");
    private ulong _timestamp = 1_000_000_000_000; // far past the process clock, so the touch timestamps rule
    private ulong _hostStall;
    private long _frames;
    private uint _front;
    private uint _back;

    private SystemGesture SystemGesture => _harness.Module<SystemGesture>();

    public void Dispose() => _harness.Dispose();

    /// <summary>Initialize, with the host stall of the module read from the test.</summary>
    private void Initialize()
    {
        SystemGesture.HostStallMicroseconds = () => _hostStall;
        SystemGesture.PresentedFrames = () => _frames;
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureInitializePrimitiveTouchRecognizer", 0u));
    }

    /// <summary>One update <paramref name="gapUs"/> and <paramref name="frames"/> presented frames after the previous one;
    /// a panel given as null is passed as NULL.</summary>
    private void Frame(ulong gapUs, (byte Id, short X, short Y)[]? front, (byte Id, short X, short Y)[]? back = null, long frames = 1)
    {
        if (_front == 0)
        {
            _front = _harness.Alloc(16 + 8 * 16);
            _back = _harness.Alloc(16 + 8 * 16);
        }

        _timestamp += gapUs;
        _frames += frames;
        if (front != null)
        {
            Write(_front, front);
        }

        if (back != null)
        {
            Write(_back, back);
        }

        uint frontArgument = front != null ? _front : 0;
        uint backArgument = back != null ? _back : 0;
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureUpdatePrimitiveTouchRecognizer", frontArgument, backArgument));
    }

    private void Write(uint data, (byte Id, short X, short Y)[] reports)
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

    /// <summary>The primitive events of the last update: (state, primitiveID).</summary>
    private List<(uint State, ushort Id)> Primitives()
    {
        uint buffer = _harness.Alloc(96 * 16), count = _harness.Word(0);
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureGetPrimitiveTouchEvents", buffer, 16u, new Ptr<uint>(count)));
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

    /// <summary>A sample 250 ms after the previous update's locks its panel: the live primitive leaves once in state 4,
    /// the drag it made ends in state 4, the id begins nothing while it stays down, and one update without it frees it.</summary>
    [Fact]
    public void APanelSampleMoreThan200msAfterThePreviousUpdateLocksItsContacts()
    {
        Initialize();
        uint drag = Recognizer(2);
        Frame(16_000, [(5, 100, 100)]);
        Assert.Equal([(BEGIN, (ushort)5)], Primitives());
        (uint eventId, uint state) = Assert.Single(Events(drag));
        Assert.Equal(BEGIN, state);

        Frame(250_000, [(5, 120, 100)], frames: 15);
        Assert.Equal([(LOCKED, (ushort)5)], Primitives());
        Assert.Equal([(eventId, LOCKED)], Events(drag));

        Frame(16_000, [(5, 140, 100)]);
        Assert.Empty(Primitives());
        Frame(16_000, []);
        Assert.Empty(Primitives());
        Frame(16_000, [(5, 300, 300)]);
        Assert.Equal([(BEGIN, (ushort)5)], Primitives());
    }

    /// <summary>A contact that first appears in a late sample begins nothing until released.</summary>
    [Fact]
    public void ANewContactInALateSampleBeginsNothing()
    {
        Initialize();
        Frame(16_000, []);
        Frame(300_000, [(9, 100, 100)], frames: 15);
        Assert.Empty(Primitives());
        Frame(16_000, [(9, 100, 100)]);
        Assert.Empty(Primitives());
        Frame(16_000, []);
        Frame(16_000, [(9, 100, 100)]);
        Assert.Equal([(BEGIN, (ushort)9)], Primitives());
    }

    /// <summary>199 ms and exactly 200 ms are not past the limit: the contact goes on.</summary>
    [Theory]
    [InlineData(199_000UL)]
    [InlineData(200_000UL)]
    public void AGapUpTo200msDoesNotLock(ulong gapUs)
    {
        Initialize();
        Frame(16_000, [(5, 100, 100)]);
        Frame(gapUs, [(5, 120, 100)], frames: 15);
        Assert.Equal([(ACTIVE, (ushort)5)], Primitives());
        Frame(16_000, []);
        Assert.Equal([(END, (ushort)5)], Primitives());
    }

    /// <summary>Nothing kept yet (the first update after Initialize, which clears the kept samples): no lock, however
    /// far the timestamp; a later Initialize forgets the previous sample too.</summary>
    [Fact]
    public void TheFirstUpdateAfterInitializeNeverLocks()
    {
        Initialize();
        Frame(10_000_000, [(5, 100, 100)], frames: 600);
        Assert.Equal([(BEGIN, (ushort)5)], Primitives());
        Frame(16_000, []);
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureFinalizePrimitiveTouchRecognizer"));
        Initialize();
        Frame(5_000_000, [(6, 100, 100)], frames: 300);
        Assert.Equal([(BEGIN, (ushort)6)], Primitives());
    }

    /// <summary>Reset (unlike Initialize) keeps the kept samples: a sample 250 ms after the one before the reset locks.</summary>
    [Fact]
    public void ResetKeepsThePreviousSample()
    {
        Initialize();
        Frame(16_000, []);
        Assert.Equal(0, Call(SystemGesture, "sceSystemGestureResetPrimitiveTouchRecognizer"));
        Frame(250_000, [(5, 100, 100)], frames: 15);
        Assert.Empty(Primitives());
    }

    /// <summary>Each panel compares with its own last sample: a rear panel passed as NULL for 300 ms locks when it comes
    /// back, while the front, updated every frame, goes on.</summary>
    [Fact]
    public void EachPanelComparesWithItsOwnPreviousSample()
    {
        Initialize();
        Frame(16_000, [(1, 100, 100)], back: []);
        for (int i = 0; i < 20; i++)
        {
            Frame(16_000, [(1, 100, 100)]);
        }

        Frame(16_000, [(1, 100, 100)], back: [(2, 500, 500)]);
        Assert.Equal([(ACTIVE, (ushort)1)], Primitives());
    }

    /// <summary>What the host alone spent between the updates (a shader compile the guest waited for) is not the
    /// game's: 300 ms of guest time with 300 ms of host stall locks nothing.</summary>
    [Fact]
    public void AHostShaderStallBetweenUpdatesDoesNotLock()
    {
        Initialize();
        Frame(16_000, [(5, 100, 100)]);
        _hostStall += 300_000;
        Frame(316_000, [(5, 120, 100)], frames: 15);
        Assert.Equal([(ACTIVE, (ushort)5)], Primitives());
    }

    /// <summary>Only the host's part is taken away: 316 ms with 100 ms of host stall leaves 216 ms of the game's, past the
    /// limit, and the panel locks.</summary>
    [Fact]
    public void TheGameTimeLeftAfterAHostStallStillLocks()
    {
        Initialize();
        Frame(16_000, [(5, 100, 100)]);
        _hostStall += 100_000;
        Frame(316_000, [(5, 120, 100)], frames: 15);
        Assert.Equal([(LOCKED, (ushort)5)], Primitives());
    }

    /// <summary>A game the host runs at 3 fps that updates every frame (one frame between updates, 300 ms of guest time
    /// each): on the console it runs at its speed, so nothing locks.</summary>
    [Fact]
    public void AnUpdateEveryFrameOfASlowHostNeverLocks()
    {
        Initialize();
        Frame(16_000, [(5, 100, 100)]);
        for (int i = 0; i < 5; i++)
        {
            Frame(300_000, [(5, (short)(110 + i), 100)], frames: 1);
            Assert.Equal([(ACTIVE, (ushort)5)], Primitives());
        }
    }

    /// <summary>The console's case: the game stopped calling the update while its frames went on (2 or 15 frames, 250
    /// ms), and the panel locks.</summary>
    [Theory]
    [InlineData(2L)]
    [InlineData(15L)]
    public void FramesWithoutAnUpdateLock(long frames)
    {
        Initialize();
        Frame(16_000, [(5, 100, 100)]);
        Frame(250_000, [(5, 120, 100)], frames: frames);
        Assert.Equal([(LOCKED, (ushort)5)], Primitives());
    }

    /// <summary>"Gravar tudo": a panel locked by the delay says so, with the game's time between its samples.</summary>
    [Fact]
    public void TheCaptureNamesAPanelLockedByTheDelay()
    {
        Initialize();
        List<string> lines = LogCapture.Lines(VitaSharp.Core.Util.LogLevel.Info, () =>
        {
            Frame(16_000, [(5, 100, 100)]);
            _hostStall += 50_000;
            Frame(300_000, [(5, 120, 100)], frames: 15);
        });
        Assert.Contains(lines, line => line.Contains("gesture: panel 0 locked after 250 ms (guest)", StringComparison.Ordinal));
    }
}
