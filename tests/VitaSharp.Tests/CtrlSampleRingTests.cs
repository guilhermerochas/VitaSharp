using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Host;
using VitaSharp.Core.Memory;
using VitaSharp.Core.SaveState;
using VitaSharp.Core.Util;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The controller driver's sample ring (SceCtrl 3.74): the sampler writes one sample per vblank into a 64-entry ring
/// per process and port (at most 63 unread); sceCtrlReadBuffer* (SceCtrlForDriver 0x9B96A1AA) waits only when no
/// sample came since the port's previous read and hands over min(n, unread) samples, the newest of them, oldest first,
/// each with its own timestamp, moving the cursor to the head; sceCtrlPeekBuffer* (0xEA1D3A34) copies the newest n,
/// oldest first. A game that reads 8 samples at 30 Hz (FIFA's sceCtrlReadBufferPositive n=8) gets 2 per call, as on the
/// Vita, not 8 copies of the same state. Guest time is the test's (<see cref="ControlledGuestClock"/>).
/// </summary>
[Collection("guest")]
public sealed class CtrlSampleRingTests : IDisposable
{
    private sealed class ScriptedInput : IInputBackend
    {
        public ControllerState Pad = ControllerState.Neutral;
        public ControllerState GetController(int port) => Pad;
        public IReadOnlyList<TouchPoint> GetTouches(bool back) => [];
    }

    private const int SampleSize = 32;

    private readonly HleHarness _harness;
    private readonly ControlledGuestClock _clock;
    private readonly ScriptedInput _input = new();
    private readonly Ctrl _ctrl;
    private readonly uint _buf;

    public CtrlSampleRingTests(GuestMemoryFixture fixture)
    {
        _harness = new HleHarness(fixture, "ctrlring");
        _clock = ControlledGuestClock.Stop();
        _harness.Emu.Host.Input = _input;
        _ctrl = _harness.Module<Ctrl>();
        _buf = _harness.Alloc(SampleSize * 64);
        Vblanks(1);
    }

    public void Dispose()
    {
        _clock.Dispose();
        _harness.Dispose();
    }

    /// <summary>Moves guest time on by <paramref name="count"/> vblanks (just past the boundary).</summary>
    private void Vblanks(int count)
    {
        long target = VBlank.Count + count;
        while (VBlank.Count < target)
        {
            _clock.Advance(500);
        }
    }

    private ulong Stamp(int sample) => GuestMemory.Read<ulong>(_buf + (uint)(sample * SampleSize));

    private uint Buttons(int sample) => GuestMemory.R32(_buf + (uint)(sample * SampleSize) + 8);

    private void AssertOldestFirst(int samples)
    {
        for (int i = 1; i < samples; i++)
        {
            Assert.True(Stamp(i - 1) < Stamp(i), $"sample {i - 1} ({Stamp(i - 1)}) is not older than sample {i} ({Stamp(i)})");
        }
    }

    [Fact]
    public void AReadOfEightTwoVblanksAfterTheLastGetsTheTwoNewSamplesOldestFirst()
    {
        int first = 0;
        int second = 0;
        _harness.OnGuest(_ =>
        {
            first = Call(_ctrl, "sceCtrlReadBufferPositive", 0, _buf, 8u);
            Vblanks(2);
            second = Call(_ctrl, "sceCtrlReadBufferPositive", 0, _buf, 8u);
        });

        Assert.Equal(8, first);
        Assert.Equal(2, second);
        AssertOldestFirst(2);
    }

    [Fact]
    public void AReadOfOneGetsTheNewestSampleAndSkipsTheOlderUnreadOnes()
    {
        int returned = 0;
        ulong readStamp = 0;
        _harness.OnGuest(_ =>
        {
            Call(_ctrl, "sceCtrlReadBufferPositive", 0, _buf, 1u);
            Vblanks(3);
            returned = Call(_ctrl, "sceCtrlReadBufferPositive", 0, _buf, 1u);
            readStamp = Stamp(0);
        });

        Assert.Equal(1, returned);
        Assert.Equal(3, Call(_ctrl, "sceCtrlPeekBufferPositive", 0, _buf, 3u));
        Assert.Equal(readStamp, Stamp(2)); // the newest of the ring
    }

    [Fact]
    public void ASecondReadInTheSameVblankWaitsForTheNextSampleAndGetsOne()
    {
        int second = 0;
        long readAt = 0;
        long returnedAt = 0;
        bool firstDone = false;
        GuestRun run = _harness.Start(_ =>
        {
            Call(_ctrl, "sceCtrlReadBufferPositive", 0, _buf, 8u);
            readAt = VBlank.Count;
            Volatile.Write(ref firstDone, true);
            second = Call(_ctrl, "sceCtrlReadBufferPositive", 0, _buf, 8u);
            returnedAt = VBlank.Count;
        });
        Until(() => Volatile.Read(ref firstDone), "the first read");
        Vblanks(1);
        _harness.Join(run);

        Assert.Equal(1, second);
        Assert.True(returnedAt > readAt, $"the second read returned at vblank {returnedAt}, the first's {readAt}");
    }

    [Fact]
    public void AReadAfterSeventyVblanksGetsAtMostSixtyThreeSamples()
    {
        int returned = 0;
        _harness.OnGuest(_ =>
        {
            Call(_ctrl, "sceCtrlReadBufferPositive", 0, _buf, 8u);
            Vblanks(70);
            returned = Call(_ctrl, "sceCtrlReadBufferPositive", 0, _buf, 64u);
        });

        Assert.Equal(63, returned);
        AssertOldestFirst(63);
    }

    [Fact]
    public void APeekGetsTheNewestSamplesOldestFirstAndLeavesTheReadCursor()
    {
        int peeked = 0;
        int read = 0;
        _harness.OnGuest(_ =>
        {
            Call(_ctrl, "sceCtrlReadBufferPositive", 0, _buf, 8u);
            Vblanks(2);
            peeked = Call(_ctrl, "sceCtrlPeekBufferPositive", 0, _buf, 3u);
            AssertOldestFirst(3);
            read = Call(_ctrl, "sceCtrlReadBufferPositive", 0, _buf, 8u);
        });

        Assert.Equal(3, peeked);
        Assert.Equal(2, read); // the peek moved nothing: both new samples are still unread
    }

    [Fact]
    public void RapidFireAlternatesFromOneSampleToTheNext()
    {
        // Mask, Trigger, Target = CROSS; no delay; on for one sample, off for one
        uint rule = _harness.Alloc(24);
        uint cross = (uint)VitaButtons.Cross;
        GuestMemory.W32(rule, cross);
        GuestMemory.W32(rule + 4, cross);
        GuestMemory.W32(rule + 8, cross);
        GuestMemory.W32(rule + 12, 0);
        GuestMemory.W32(rule + 16, 1);
        GuestMemory.W32(rule + 20, 1);
        Assert.Equal(0, Call(_ctrl, "sceCtrlSetRapidFire", 0, 0, rule));
        _input.Pad = new ControllerState { Buttons = VitaButtons.Cross, Lx = 128, Ly = 128, Rx = 128, Ry = 128 };

        Assert.Equal(4, Call(_ctrl, "sceCtrlPeekBufferPositive", 0, _buf, 4u));
        for (int i = 1; i < 4; i++)
        {
            Assert.NotEqual(Buttons(i - 1) & cross, Buttons(i) & cross);
        }
    }

    [Fact]
    public void ReadsOfPortsZeroAndOneInTurnDoNotWaitForEachOther()
    {
        int port0 = 0;
        int port1 = 0;
        long before = 0;
        long after = 0;
        _harness.OnGuest(_ =>
        {
            before = VBlank.Count;
            port0 = Call(_ctrl, "sceCtrlReadBufferPositive", 0, _buf, 8u);
            port1 = Call(_ctrl, "sceCtrlReadBufferPositive", 1, _buf, 8u);
            after = VBlank.Count;
        });

        Assert.Equal((8, 8), (port0, port1));
        Assert.Equal(before, after); // no wait: each port has its own ring and flag
    }

    [Fact]
    public void ReadsGoOnAfterAStateLoad()
    {
        byte[] saved = [];
        int afterLoad = 0;
        _harness.OnGuest(_ =>
        {
            Call(_ctrl, "sceCtrlReadBufferPositive", 0, _buf, 8u);
            var writer = new SnapshotWriter();
            ((ISnapshotState)_ctrl).SaveState(writer);
            saved = writer.Data.ToArray();
            Vblanks(2);
            Assert.Equal(2, Call(_ctrl, "sceCtrlReadBufferPositive", 0, _buf, 8u));
            ((ISnapshotState)_ctrl).LoadState(new SnapshotReader(saved));
            Vblanks(1);
            afterLoad = Call(_ctrl, "sceCtrlReadBufferPositive", 0, _buf, 8u);
        });

        Assert.InRange(afterLoad, 1, 8);
        AssertOldestFirst(afterLoad);
        var again = new SnapshotWriter();
        ((ISnapshotState)_ctrl).SaveState(again);
        Assert.Equal(saved.Length, again.Data.ToArray().Length); // the ring is not part of the state
    }
}
