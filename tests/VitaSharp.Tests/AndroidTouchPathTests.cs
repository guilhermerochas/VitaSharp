using VitaSharp.Core.Capture;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Host;
using VitaSharp.Core.Input;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;
using VitaSharp.Mobile.Core.Input;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The touch path of the phone, end to end: fingers fed to the on-screen pad as the app's MotionEvents give them (the
/// pointer ids Android reuses, the historical points of a move, the event times) and read back through SceTouch the
/// way libpaf (FW 3.74) reads it: sceTouchPeekRegion with 16 buffers every frame, every sample newer than the last
/// one it saw processed in order, press/move/release decided by the report id. The Vita's driver samples the panel at
/// every vblank into that ring, so a tap shorter than one of the shell's frames still reaches it.
/// </summary>
[Collection("guest")]
public sealed class AndroidTouchPathTests : IDisposable
{
    private const int Buffers = 16, BufferSize = 0x90;

    private readonly HleHarness _harness;
    private readonly ControlledGuestClock _clock;
    private long _hostUs = 1_000_000;
    private readonly OnScreenPad _pad;
    private readonly Touch _touch;
    private readonly uint _data;
    // libpaf's state: the newest timestamp it processed and the report ids down
    private ulong _lastStamp;
    private readonly HashSet<byte> _down = [];
    private readonly List<string> _events = [];

    public AndroidTouchPathTests(GuestMemoryFixture fixture)
    {
        _harness = new HleHarness(fixture, "andtouch");
        _clock = ControlledGuestClock.Stop();
        _pad = new OnScreenPad(() => _hostUs);
        _harness.Emu.Host.Input = new AndroidInput(_pad, new AndroidGamepads());
        _touch = _harness.Module<Touch>();
        _data = _harness.Alloc(BufferSize * Buffers);
        TouchDiagnostics.Reset();
        Assert.Equal(0, Call(_touch, "sceTouchSetSamplingState", 0, 1u));
    }

    public void Dispose()
    {
        _clock.Dispose();
        _harness.Dispose();
    }

    /// <summary>Host and guest time move together (the guest runs at real speed).</summary>
    private void Wait(long ms)
    {
        _hostUs += ms * 1000;
        _clock.Advance(ms * 1000);
    }

    /// <summary>A finger at (x, y) of the image (0..1), pointer id <paramref name="pointer"/>, as of now.</summary>
    private (int, float, float) Finger(int pointer, float x, float y)
    {
        (float X, float Y, float Width, float Height) image = _pad.Image;
        return (pointer, image.X + x * image.Width, image.Y + y * image.Height);
    }

    private void Down(int pointer, float x, float y) => _pad.Update([Finger(pointer, x, y)], _hostUs);

    private void Up() => _pad.Update([], _hostUs);

    /// <summary>One libpaf frame: peek 16 buffers, process the samples newer than the last one seen. Returns how
    /// many new samples there were.</summary>
    private int Frame()
    {
        int buffers = Call(_touch, "sceTouchPeekRegion", 0, _data, (uint)Buffers, 0);
        Assert.InRange(buffers, 1, Buffers);
        int fresh = 0;
        for (int b = 0; b < buffers; b++)
        {
            uint buffer = _data + (uint)(b * BufferSize);
            ulong stamp = GuestMemory.Read<ulong>(buffer);
            if (stamp <= _lastStamp)
            {
                continue;
            }

            _lastStamp = stamp;
            fresh++;
            int reports = (int)GuestMemory.R32(buffer + 12);
            var now = new HashSet<byte>();
            for (int r = 0; r < reports; r++)
            {
                uint report = buffer + 16 + (uint)(r * 16);
                byte id = GuestMemory.Read<byte>(report);
                ushort x = GuestMemory.Read<ushort>(report + 2);
                now.Add(id);
                _events.Add(_down.Contains(id) ? $"move {id} {(int)Math.Round(x / 191.9)}" : $"press {id} {(int)Math.Round(x / 191.9)}");
            }

            foreach (byte id in _down)
            {
                if (!now.Contains(id))
                {
                    _events.Add($"release {id}");
                }
            }

            _down.Clear();
            _down.UnionWith(now);
        }

        return fresh;
    }

    private string[] Kinds() => [.. _events.Select(e => e.Split(' ')[0])];

    [Fact]
    public void ATapShorterThanTheShellsFrameIsAPressAndARelease()
    {
        // the shell at 8 fps (125 ms a frame); a 50 ms tap between two of its frames
        Frame();
        Wait(30);
        Down(0, 0.5f, 0.5f);
        Wait(50);
        Up();
        Wait(45);
        Assert.True(Frame() >= 2);
        Assert.Equal(["press", "release"], Kinds().Where(k => k != "move"));
        Assert.StartsWith("press ", _events[0]);
        Assert.Equal("5", _events[0].Split(' ')[2]); // x 0.5 of the panel (tenths)
        Frame();
        Assert.Empty(_down);
    }

    /// <summary>SceTouch 3.74 keeps, per vblank, only the contacts down in that sample: a tap of 20 ms is in one at every
    /// phase of the sampling. One of 2 ms between two vblanks is in none, as on the Vita, and the log says how long it
    /// lasted, so it is not taken for a tap the driver lost.</summary>
    [Fact]
    public void ATapLongerThanAVblankIsDeliveredAtEveryPhaseAndTheLogTellsAShorterOne()
    {
        int missed = 0;
        List<string> lines = LogCapture.Lines(LogLevel.Info, () =>
        {
            for (int phase = 0; phase < 34; phase++)
            {
                _events.Clear();
                Frame();
                Wait(17 + phase);
                Down(0, 0.5f, 0.5f);
                Wait(20);
                Up();
                Wait(100);
                Frame();
                Assert.True(Kinds().Where(k => k != "move").SequenceEqual(["press", "release"]), $"phase {phase}: {string.Join(", ", _events)}");

                _events.Clear();
                Wait(17 + phase);
                Down(0, 0.5f, 0.5f);
                Wait(2);
                Up();
                Wait(100);
                Frame();
                missed += _events.Count == 0 ? 1 : 0;
            }
        });
        Assert.InRange(missed, 1, 34);
        Assert.Equal(34, lines.Count(l => l.Contains("[touch] host contact ", StringComparison.Ordinal) && l.Contains("lasted 2.0 ms", StringComparison.Ordinal)));
        Assert.Equal(34, lines.Count(l => l.Contains("lasted 20.0 ms", StringComparison.Ordinal)));
    }

    [Fact]
    public void TwoQuickTapsWithTheSamePointerIdAreTwoContacts()
    {
        // Android gives each first finger pointer id 0: two taps in one shell frame, on the left and on the right
        Frame();
        Wait(20);
        Down(0, 0.2f, 0.5f);
        Wait(40);
        Up();
        Wait(20);
        Down(0, 0.8f, 0.5f);
        Wait(40);
        Up();
        Wait(20);
        Frame();
        Assert.Equal(["press", "release", "press", "release"], Kinds().Where(k => k != "move"));
        string[] presses = [.. _events.Where(e => e.StartsWith("press ", StringComparison.Ordinal))];
        Assert.NotEqual(presses[0].Split(' ')[1], presses[1].Split(' ')[1]); // a new report id for the second tap
        Assert.Equal("2", presses[0].Split(' ')[2]);
        Assert.Equal("8", presses[1].Split(' ')[2]);
        // never one finger sliding from the first tap to the second
        Assert.DoesNotContain(_events, e => e.StartsWith("move ", StringComparison.Ordinal) && e.EndsWith(" 8", StringComparison.Ordinal) && e.Contains(presses[0].Split(' ')[1] + " ", StringComparison.Ordinal));
    }

    [Fact]
    public void ADragKeepsThePointsBetweenFramesInOrder()
    {
        // a swipe of 120 ms from left to right in one MotionEvent batch per frame: the historical points carry it
        Frame();
        Down(0, 0.1f, 0.5f);
        Frame();
        long start = _hostUs;
        for (int step = 1; step <= 6; step++)
        {
            Wait(20);
            _pad.Update([Finger(0, 0.1f + step * 0.13f, 0.5f)], start + step * 20_000);
        }

        Frame();
        string[] moves = [.. _events.Where(e => e.StartsWith("move ", StringComparison.Ordinal))];
        Assert.True(moves.Length >= 5, string.Join(", ", _events));
        int[] xs = [.. moves.Select(m => int.Parse(m.Split(' ')[2], System.Globalization.CultureInfo.InvariantCulture))];
        Assert.Equal(xs.OrderBy(x => x), xs); // left to right, never back
        Assert.Single(moves.Select(m => m.Split(' ')[1]).Distinct()); // one contact
        Up();
        Wait(20);
        Frame();
        Assert.Equal("release", Kinds()[^1]);
    }

    [Fact]
    public void TimestampsRiseAndAPeekOfOneGetsTheNewest()
    {
        Frame();
        Wait(50);
        Down(0, 0.5f, 0.5f);
        Wait(50);
        int buffers = Call(_touch, "sceTouchPeekRegion", 0, _data, (uint)Buffers, 0);
        ulong previous = 0;
        for (int b = 0; b < buffers; b++)
        {
            ulong stamp = GuestMemory.Read<ulong>(_data + (uint)(b * BufferSize));
            Assert.True(stamp > previous, $"buffer {b}: {stamp} after {previous}");
            previous = stamp;
        }

        // a game that peeks one buffer sees the finger of now
        Assert.Equal(1, Call(_touch, "sceTouchPeek", 0, _data, 1u));
        Assert.Equal(1u, GuestMemory.R32(_data + 12));
        Assert.True(GuestMemory.Read<ulong>(_data) > previous);
    }

    /// <summary>The samples a read handed over, oldest first: (timestamp, reportNum).</summary>
    private (ulong Stamp, uint Reports)[] Samples(int buffers)
    {
        var samples = new (ulong, uint)[buffers];
        for (int b = 0; b < buffers; b++)
        {
            uint buffer = _data + (uint)(b * BufferSize);
            samples[b] = (GuestMemory.Read<ulong>(buffer), GuestMemory.R32(buffer + 12));
        }

        return samples;
    }

    /// <summary>
    /// SceTouch 3.74 samples each panel at every vblank into a 64-sample ring per process; sceTouchRead copies the
    /// newest min(nBufs, unread) samples, oldest first, and moves the process's cursor to the newest: a tap that went
    /// down and up between two reads of a busy process reaches it as a sample with the contact and a later one
    /// without, and the "Gravar tudo" log counts it as delivered.
    /// </summary>
    [Fact]
    public void AReadOfEightHandsOverATapThatWentDownAndUpBetweenTwoReads()
    {
        int returned = 0;
        (ulong Stamp, uint Reports)[] samples = [];
        _harness.OnGuest(_ =>
        {
            Assert.Equal(1, Call(_touch, "sceTouchRead", 0, _data, 8u));
            Wait(20);
            Down(0, 0.5f, 0.5f);
            Wait(40);
            Up();
            Wait(40);
            returned = Call(_touch, "sceTouchRead", 0, _data, 8u);
            samples = Samples(returned);
        });
        Assert.InRange(returned, 2, 8);
        Assert.Contains(samples, s => s.Reports == 1);
        int pressedAt = Array.FindIndex(samples, s => s.Reports == 1);
        Assert.Contains(samples.Skip(pressedAt), s => s.Reports == 0); // the release, after the press
        Assert.Equal(samples.Select(s => s.Stamp).Order(), samples.Select(s => s.Stamp)); // oldest first
        Assert.Equal(samples.Length, samples.Select(s => s.Stamp).Distinct().Count());
        Touch.TouchAccounting a = _touch.Accounting(0);
        Assert.Equal((1L, 1L, 1L, 1L, 0L, 0L), (a.HostPresses, a.HostReleases, a.DeliveredPresses, a.DeliveredReleases, a.LostPresses, a.LostReleases));
        Assert.Equal((8u, returned), (a.ReadAsked, a.ReadReturned));
    }

    /// <summary>A Read with a smaller nBufs than the unread samples gets the newest ones and the driver's cursor moves
    /// past the rest (SceTouch 3.74): a tap in the skipped samples never reaches the process, and the log says so.</summary>
    [Fact]
    public void AReadOfFewerBuffersThanUnreadSkipsTheOlderSamplesAndCountsTheTapLost()
    {
        int returned = 0, after = 0;
        List<string> lines = LogCapture.Lines(LogLevel.Info, () => _harness.OnGuest(_ =>
        {
            Call(_touch, "sceTouchRead", 0, _data, 8u);
            Wait(5);
            Down(0, 0.5f, 0.5f);
            Wait(40);
            Up();
            Wait(80);
            returned = Call(_touch, "sceTouchRead", 0, _data, 2u);
            Wait(20);
            after = Call(_touch, "sceTouchRead", 0, _data, 8u);
        }));
        Assert.Equal(2, returned);
        Assert.InRange(after, 1, 3); // only the vblanks of the 20 ms since and the read: the skipped ones are gone
        Touch.TouchAccounting a = _touch.Accounting(0);
        Assert.Equal((1L, 1L, 0L, 0L, 1L, 1L), (a.HostPresses, a.HostReleases, a.DeliveredPresses, a.DeliveredReleases, a.LostPresses, a.LostReleases));
        Assert.True(a.SkippedByReadCount >= 3, $"skipped {a.SkippedByReadCount}");
        Assert.Contains(lines, l => l.Contains("[touch] lost ", StringComparison.Ordinal) && l.Contains("skipped by sceTouchRead nBufs", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("[touch] route ", StringComparison.Ordinal) && l.Contains("lost presses 1 releases 1", StringComparison.Ordinal) && l.Contains("read nBufs 2 -> 2", StringComparison.Ordinal));
    }

    /// <summary>sceTouchPeek hands over the newest nBufs samples and moves no cursor: a process that peeks one buffer
    /// per slow frame sees only the newest sample, so a tap between its frames is never handed over; it counts as lost
    /// once the driver writes over its samples (64 vblanks later). A peek of 16 per frame (libpaf) gets it.</summary>
    [Fact]
    public void APeekOfOneMissesATapBetweenFramesAndTheLogCountsItLostWhenOverwritten()
    {
        Assert.Equal(1, Call(_touch, "sceTouchPeek", 0, _data, 1u));
        Wait(20);
        Down(0, 0.5f, 0.5f);
        Wait(40);
        Up();
        Wait(40);
        Assert.Equal(1, Call(_touch, "sceTouchPeek", 0, _data, 1u));
        Assert.Equal(0u, GuestMemory.R32(_data + 12)); // the newest: no contact
        Assert.Equal(0L, _touch.Accounting(0).DeliveredPresses);
        Assert.Equal(0L, _touch.Accounting(0).LostPresses); // still in the ring: a bigger peek could get it
        for (int frame = 0; frame < 12; frame++)
        {
            Wait(100);
            Call(_touch, "sceTouchPeek", 0, _data, 1u);
        }

        Touch.TouchAccounting a = _touch.Accounting(0);
        Assert.Equal((1L, 1L, 0L, 0L), (a.LostPresses, a.LostReleases, a.DeliveredPresses, a.DeliveredReleases));
        Assert.True(a.Overwritten > 0);
        Assert.Equal((1u, 1), (a.PeekAsked, a.PeekReturned));
    }

    /// <summary>A process that only peeks one buffer per frame sees a held finger without ever getting the sample in
    /// which it began, so the per-sample delivered counts stay 0 (Table Football's log read "delivered presses 0" with
    /// every tap seen by the game). The route line also counts the contacts the peeks showed come and go.</summary>
    [Fact]
    public void PeekOnlyProcessCountsTheContactsItsPeeksSaw()
    {
        List<string> lines = LogCapture.Lines(LogLevel.Info, () =>
        {
            Assert.Equal(1, Call(_touch, "sceTouchPeek", 0, _data, 1u));
            Wait(20);
            Down(0, 0.5f, 0.5f);
            Wait(50);
            Assert.Equal(1, Call(_touch, "sceTouchPeek", 0, _data, 1u));
            Assert.Equal(1u, GuestMemory.R32(_data + 12)); // the game sees the finger
            Wait(17);
            Call(_touch, "sceTouchPeek", 0, _data, 1u);
            Up();
            Wait(50);
            Assert.Equal(1, Call(_touch, "sceTouchPeek", 0, _data, 1u));
            Assert.Equal(0u, GuestMemory.R32(_data + 12));
        });
        Touch.TouchAccounting a = _touch.Accounting(0);
        Assert.Equal((0L, 0L), (a.DeliveredPresses, a.DeliveredReleases)); // the press and release samples were skipped
        Assert.Equal((1L, 1L), (a.PeekSawPresses, a.PeekSawReleases));
        Assert.Contains(lines, l => l.Contains("[touch] route ", StringComparison.Ordinal) && l.Contains("peeks saw presses 1 releases 1", StringComparison.Ordinal));
    }

    /// <summary>The ring keeps 64 samples (SceTouch 3.74: 64 entries of 0xD0 bytes, the writer moves the cursor past
    /// the oldest when it catches up): a process that does not read for two seconds gets at most 63 unread samples,
    /// the newest, oldest first, and Read never hands over more than nBufs (1..64).</summary>
    [Fact]
    public void AfterTwoSecondsWithoutAReadTheRingHoldsTheNewestSamples()
    {
        int returned = 0;
        (ulong Stamp, uint Reports)[] samples = [];
        _harness.OnGuest(_ =>
        {
            Call(_touch, "sceTouchRead", 0, _data, 8u);
            Wait(2000);
            Down(0, 0.5f, 0.5f);
            Wait(40);
            returned = Call(_touch, "sceTouchRead", 0, _data, 64u);
            samples = Samples(returned);
        });
        Assert.Equal(63, returned); // never more than 63 unread, even with nBufs 64
        Assert.Equal(samples.Select(s => s.Stamp).Order(), samples.Select(s => s.Stamp));
        Assert.Equal(1u, samples[^1].Reports); // the newest has the finger
        Assert.Equal(0u, samples[0].Reports);
        Assert.Equal(-0x7FCAFFFF, Call(_touch, "sceTouchPeek", 0, _data, 65u)); // SCE_TOUCH_ERROR_INVALID_ARG
    }

    /// <summary>Each process has its own ring and cursor (SceTouch 3.74 keeps them in the process's local storage and
    /// the sampler writes every registered process's ring): one process reading does not take the samples of another,
    /// so both get the tap.</summary>
    [Fact]
    public void TwoProcessesReadingEachGetTheTap()
    {
        var other = new Touch { Emu = _harness.Emu };
        int mine = 0, theirs = 0;
        _harness.OnGuest(_ =>
        {
            Assert.Equal(0, Call(other, "sceTouchSetSamplingState", 0, 1u));
            Call(_touch, "sceTouchRead", 0, _data, 16u);
            Call(other, "sceTouchRead", 0, _data, 16u);
            Wait(20);
            Down(0, 0.5f, 0.5f);
            Wait(40);
            Up();
            Wait(40);
            mine = Call(_touch, "sceTouchRead", 0, _data, 16u);
            theirs = Call(other, "sceTouchRead", 0, _data, 16u);
        });
        Assert.True(mine >= 2 && theirs >= 2, $"{mine} {theirs}");
        Assert.Equal((1L, 1L), (_touch.Accounting(0).DeliveredPresses, _touch.Accounting(0).DeliveredReleases));
        Assert.Equal((1L, 1L), (other.Accounting(0).DeliveredPresses, other.Accounting(0).DeliveredReleases));
    }

    [Fact]
    public void TheGuestPausedSamplesNothingInBetween()
    {
        // host time passes while the guest clock stands (the emulation paused): no samples for that time
        Frame();
        _hostUs += 500_000;
        Down(0, 0.5f, 0.5f);
        _hostUs += 100_000;
        Up();
        Assert.Equal(1, Frame()); // only the read itself
        Assert.Empty(_events);
    }

    [Fact]
    public void ReadHandsOverOnlyWhatItHasNotRead()
    {
        int first = 0, second = 0, third = 0;
        _harness.OnGuest(_ =>
        {
            first = Call(_touch, "sceTouchRead", 0, _data, (uint)Buffers);
            Wait(100);
            second = Call(_touch, "sceTouchRead", 0, _data, (uint)Buffers);
            Wait(20);
            third = Call(_touch, "sceTouchRead", 0, _data, 2u);
        });
        Assert.Equal(1, first);
        Assert.InRange(second, 5, 7); // the six vblanks of 100 ms and the read
        Assert.InRange(third, 1, 2);
        Assert.Contains("front reads=3", TouchDiagnostics.Describe(), StringComparison.Ordinal);
    }

    [Fact]
    public void ThePanelsReportSixContactsOnTheFrontAndFourOnTheRear()
    {
        // SceTouch 3.74 configures the front panel for 6 contacts and the rear one for 4
        (int, float, float)[] fingers = [.. Enumerable.Range(0, 7).Select(i => Finger(i, 0.1f + i * 0.1f, 0.5f))];
        _pad.Update(fingers, _hostUs);
        Assert.Equal(1, Call(_touch, "sceTouchPeek", 0, _data, 1u));
        Assert.Equal(6u, GuestMemory.R32(_data + 12));
        _pad.Update([], _hostUs);
        _pad.RearTouch = true;
        _pad.Update(fingers[..5], _hostUs);
        Assert.Equal(0, Call(_touch, "sceTouchSetSamplingState", 1, 1u));
        Assert.Equal(1, Call(_touch, "sceTouchPeek", 1, _data, 1u));
        Assert.Equal(4u, GuestMemory.R32(_data + 12));
        Assert.Equal(1, Call(_touch, "sceTouchPeek", 0, _data, 1u));
        Assert.Equal(0u, GuestMemory.R32(_data + 12));
    }

    private sealed class EightFingers : IInputBackend
    {
        public ControllerState GetController(int port) => ControllerState.Neutral;

        public IReadOnlyList<TouchPoint> GetTouches(bool back) => [.. Enumerable.Range(1, 8).Select(i => new TouchPoint(i, i / 10f, 0.5f))];
    }

    [Fact]
    public void TheDriverReportsNoMoreContactsThanThePanelWhateverTheHostGives()
    {
        _harness.Emu.Host.Input = new EightFingers();
        Assert.Equal(1, Call(_touch, "sceTouchPeek", 0, _data, 1u));
        Assert.Equal(6u, GuestMemory.R32(_data + 12));
        Assert.Equal(0, Call(_touch, "sceTouchSetSamplingState", 1, 1u));
        Assert.Equal(1, Call(_touch, "sceTouchPeek", 1, _data, 1u));
        Assert.Equal(4u, GuestMemory.R32(_data + 12));
    }

    /// <summary>Two taps and a drag between slow shell frames, as <see cref="Frame"/> sees them.</summary>
    private void TapsAndADrag()
    {
        Frame();
        Wait(20);
        Down(0, 0.2f, 0.5f);
        Wait(40);
        Up();
        Wait(20);
        Down(0, 0.8f, 0.5f);
        Wait(40);
        Up();
        Wait(20);
        Frame();
        Down(0, 0.1f, 0.3f);
        long start = _hostUs;
        for (int step = 1; step <= 5; step++)
        {
            Wait(20);
            _pad.Update([Finger(0, 0.1f + step * 0.15f, 0.3f)], start + step * 20_000);
        }

        Up();
        Wait(30);
        Frame();
    }

    [Fact]
    public void AReRunHandsOverTheSamplesTakenBetweenReads()
    {
        // record: the capture's input recorder wraps the phone's input
        var recorded = new List<InputEvent>();
        var recorder = new InputRecorder(_harness.Emu.Host.Input, null, recorded.Add);
        _harness.Emu.Host.Input = recorder;
        TapsAndADrag();
        string[] live = Normalized(_events);
        Assert.Contains(recorded, e => e.Kind == InputRecorder.TouchSampleKind);

        // re-run: the same reads (the read count goes on from the recording's, as a state loaded at its start
        // would have it) get the recording's samples, the host's fingers are not looked at
        long reads = recorded.Select(e => ReadOf(e.Data)).Max();
        var playback = new InputPlayback(recorded.Select(e => e with { Data = ShiftRead(e.Data, reads) }));
        playback.Activate(0);
        _harness.Emu.Host.Input = playback;
        _events.Clear();
        _down.Clear();
        Frame(); // the re-run's first read: the recording's first
        Wait(140);
        Frame();
        Wait(130);
        Frame();
        Assert.Equal(live, Normalized(_events));
    }

    /// <summary>The events with the report ids replaced by their order of appearance (a re-run's driver hands out
    /// ids from where its counter is).</summary>
    private static string[] Normalized(List<string> events)
    {
        var order = new Dictionary<string, int>();
        return [.. events.Select(e =>
        {
            string[] f = e.Split(' ');
            if (!order.TryGetValue(f[1], out int n))
            {
                order[f[1]] = n = order.Count;
            }

            f[1] = n.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return string.Join(' ', f);
        })];
    }

    private static long ReadOf(string data)
    {
        int at = data.IndexOf(InputRecorder.ReadToken, StringComparison.Ordinal);
        return at < 0 ? 0 : long.Parse(data.AsSpan(at + InputRecorder.ReadToken.Length), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string ShiftRead(string data, long by)
    {
        int at = data.IndexOf(InputRecorder.ReadToken, StringComparison.Ordinal);
        return at < 0 ? data : data[..at] + InputRecorder.ReadToken + (ReadOf(data) + by).ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    [Fact]
    public void ThePauseChipHidesAndATouchOnItsPlaceStaysTheGames()
    {
        var chrome = new ChromeAutoHide(1000);
        Assert.True(chrome.Visible(1000));
        Assert.False(chrome.Visible(1000 + ChromeAutoHide.HideAfterMs)); // left alone: hidden, the bar is the game's
        long now = 1000 + ChromeAutoHide.HideAfterMs + 500;
        chrome.FingerDown(now, onChip: true); // a tap on the Vita's status bar where the chip was
        Assert.False(chrome.Visible(now));
        chrome.FingerDown(now, onChip: false); // a touch elsewhere brings it back
        Assert.True(chrome.Visible(now + ChromeAutoHide.HideAfterMs - 1));
        chrome.FingerDown(now + 100, onChip: true); // shown: a tap on it is the chip's, and keeps it
        Assert.Equal(now + 100 + ChromeAutoHide.HideAfterMs, chrome.HidesAtMs);
        Assert.False(chrome.Visible(now + 100 + ChromeAutoHide.HideAfterMs));
    }

    [Fact]
    public async Task ConcurrentReadsOfOnePanelNeverInterleave()
    {
        // four guest threads peek the front panel at once while the fingers move and guest time passes (the
        // driver's mutex per panel): every read gets samples in time order, none torn or repeated
        const int Readers = 4, Peeks = 400;
        uint[] buffers = [.. Enumerable.Range(0, Readers).Select(_ => _harness.Alloc(BufferSize * Buffers))];
        var failures = new System.Collections.Concurrent.ConcurrentBag<string>();
        Frame();
        using var stop = new CancellationTokenSource();
        var mover = Task.Run(() =>
        {
            for (int step = 0; !stop.IsCancellationRequested; step++)
            {
                lock (_pad)
                {
                    _hostUs += 4000;
                    _clock.Advance(4000);
                    _pad.Update(step % 3 == 2 ? [] : [Finger(step % 2, (step % 10) / 10f, 0.5f)], _hostUs);
                }

                Thread.Yield();
            }
        });
        Parallel.For(0, Readers, new ParallelOptions { MaxDegreeOfParallelism = Readers }, reader =>
        {
            uint data = buffers[reader];
            for (int i = 0; i < Peeks; i++)
            {
                int n = Call(_touch, "sceTouchPeek", 0, data, (uint)Buffers);
                ulong previous = 0;
                for (int b = 0; b < n; b++)
                {
                    uint buffer = data + (uint)(b * BufferSize);
                    ulong stamp = GuestMemory.Read<ulong>(buffer);
                    uint reports = GuestMemory.R32(buffer + 12);
                    if (stamp <= previous || reports > 6)
                    {
                        failures.Add($"reader {reader} peek {i} buffer {b}: stamp {stamp} after {previous}, {reports} reports");
                    }

                    previous = stamp;
                }
            }
        });
        stop.Cancel();
        await mover;
        Assert.Empty(failures);
    }

    /// <summary>One read of a panel as a guest call makes it (Peek or Read with 16 buffers); returns the buffers written.</summary>
    private int ReadPanel(string kind, int port, uint data)
        => Call(_touch, kind == "read" ? "sceTouchRead" : "sceTouchPeek", port, data, (uint)Buffers);

    /// <summary>The timestamps of the <paramref name="count"/> buffers a read wrote are in time order.</summary>
    private static void AssertInOrder(uint data, int count, string who)
    {
        ulong previous = 0;
        for (int b = 0; b < count; b++)
        {
            ulong stamp = GuestMemory.Read<ulong>(data + (uint)(b * BufferSize));
            Assert.True(stamp > previous, $"{who}: buffer {b} stamp {stamp} after {previous}");
            previous = stamp;
        }
    }

    /// <summary>
    /// The driver's mutex per panel (SceTouch 3.74), with the order forced: the first reader is stopped between taking
    /// its samples and copying them (<see cref="Touch.SamplesTakenForTest"/>), the second reader of the same panel
    /// arrives, and it does not take or copy samples until the first has finished: Peek and Peek, Read and Peek, Peek
    /// and Read, on either panel (a second Read would wait for the next vblank first, holding nothing).
    /// A read of the other panel meanwhile is not held (one mutex per panel).
    /// </summary>
    [Theory]
    [InlineData("peek", "peek", 0)]
    [InlineData("read", "peek", 0)]
    [InlineData("peek", "read", 0)]
    [InlineData("peek", "peek", 1)]
    [InlineData("read", "peek", 1)]
    public void ASecondReaderOfAPanelWaitsUntilTheFirstHasCopied(string first, string second, int port)
    {
        Assert.Equal(0, Call(_touch, "sceTouchSetSamplingState", 1, 1u));
        for (int step = 0; step < 6; step++)
        {
            Down(0, step / 10f, 0.5f);
            Wait(17);
        }

        uint firstData = _harness.Alloc(BufferSize * Buffers);
        uint secondData = _harness.Alloc(BufferSize * Buffers);
        uint otherData = _harness.Alloc(BufferSize * Buffers);
        using var firstInside = new ManualResetEventSlim();
        using var releaseFirst = new ManualResetEventSlim();
        int inside = 0;
        int blocker = 0;
        var overlaps = new System.Collections.Concurrent.ConcurrentBag<string>();
        Touch.SamplesTakenForTest = panel =>
        {
            if (panel != port)
            {
                return;
            }

            if (Interlocked.Increment(ref inside) > 1)
            {
                overlaps.Add($"a second reader of panel {panel} took its samples while the first had not copied");
            }

            if (Interlocked.CompareExchange(ref blocker, Environment.CurrentManagedThreadId, 0) == 0)
            {
                firstInside.Set();
                releaseFirst.Wait();
            }

            Interlocked.Decrement(ref inside);
        };
        try
        {
            int firstCount = 0;
            int secondCount = 0;
            bool secondStarted = false;
            bool secondDone = false;
            var firstThread = new Thread(() => firstCount = ReadPanel(first, port, firstData)) { IsBackground = true };
            firstThread.Start();
            Assert.True(firstInside.Wait(120_000), "the first reader never took its samples");
            var secondThread = new Thread(() =>
            {
                Volatile.Write(ref secondStarted, true);
                secondCount = ReadPanel(second, port, secondData);
                Volatile.Write(ref secondDone, true);
            })
            { IsBackground = true };
            secondThread.Start();
            // the second reader is blocked on the panel (or, without the mutex, ran through the first's copy)
            Until(() => Volatile.Read(ref secondStarted)
                && (Volatile.Read(ref secondDone) || (secondThread.ThreadState & ThreadState.WaitSleepJoin) != 0), "the second reader at the panel");
            // the other panel is not held by this one's reader
            int other = ReadPanel("peek", 1 - port, otherData);
            Assert.InRange(other, 1, Buffers);
            Assert.False(Volatile.Read(ref secondDone), "the second reader finished while the first held the panel");
            releaseFirst.Set();
            Assert.True(firstThread.Join(120_000) && secondThread.Join(120_000), "a reader did not finish");
            Assert.Empty(overlaps);
            // a peek returns 0 when a read of the same vblank has taken its samples (here the second reader's read)
            Assert.InRange(firstCount, 0, Buffers);
            Assert.InRange(secondCount, 0, Buffers);
            AssertInOrder(firstData, firstCount, "first reader");
            AssertInOrder(secondData, secondCount, "second reader");
        }
        finally
        {
            releaseFirst.Set();
            Touch.SamplesTakenForTest = null;
        }
    }

    /// <summary>Waits for the script's own thread to reach a state (a deadline only against a hang: the result is
    /// decided by the state, never by the time).</summary>
    private static void WaitUntil(Func<bool> done)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(60);
        while (!done())
        {
            Assert.True(DateTime.UtcNow < deadline, "the navigation script did not get there");
            Thread.Sleep(2);
        }
    }

    [Fact]
    public void ANavScriptSwipeReachesTheGuestWithItsPointsBetweenReads()
    {
        // a headless navigation script swipes over 6 presented frames of 33 ms while the shell reads every third
        string dir = Path.Combine(Path.GetTempPath(), "vitasharp-navtouch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string file = Path.Combine(dir, "nav.txt");
        File.WriteAllText(file, "swipe 0.1 0.5 0.9 0.5 6" + Environment.NewLine);
        var ro = new VitaSharp.Renderer.Vulkan.VulkanRendererOptions();
        var nav = new VitaSharp.Desktop.NavScript(file, false, dir, ro, () => _hostUs);
        try
        {
            _harness.Emu.Host.Input = nav;
            Frame();
            WaitUntil(() => nav.GetTouches(false).Count == 1);
            for (int frame = 1; frame <= 9; frame++)
            {
                Wait(33);
                Display.FramesPresented++;
                ro.FrameSink!(Display.FramesPresented, new byte[4], 1, 1);
                if (frame == 6)
                {
                    WaitUntil(() => nav.GetTouches(false).Count == 0); // the script lifts the finger
                }

                if (frame % 3 == 0)
                {
                    Frame();
                }
            }

            string[] moves = [.. _events.Where(e => e.StartsWith("move ", StringComparison.Ordinal))];
            Assert.True(moves.Length >= 4, string.Join(", ", _events));
            int[] xs = [.. moves.Select(m => int.Parse(m.Split(' ')[2], System.Globalization.CultureInfo.InvariantCulture))];
            Assert.Equal(xs.OrderBy(x => x), xs);
            Assert.StartsWith("press ", _events[0]);
            Assert.Equal("release", Kinds()[^1]);
        }
        finally
        {
            nav.Quit = true;
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void TheSamplerGivesEachContactItsOwnIdAndForgetsTheOldest()
    {
        long now = 0;
        var sampler = new TouchSampler(() => now);
        Span<TouchPoint> dest = stackalloc TouchPoint[8];
        sampler.Record([new TouchPoint(0, 0.1f, 0.1f)]);
        Assert.Equal(1, sampler.Current(dest));
        int first = dest[0].Id;
        now += 10;
        sampler.Record([new TouchPoint(0, 0.2f, 0.1f)]);
        sampler.Current(dest);
        Assert.Equal(first, dest[0].Id); // the same finger moving
        now += 10;
        sampler.Record([]);
        now += 10;
        sampler.Record([new TouchPoint(0, 0.9f, 0.9f)]);
        sampler.Current(dest);
        Assert.NotEqual(first, dest[0].Id); // pointer id 0 again, a new contact
        // the past: 15 us ago the finger was up; before the first change nothing was down
        Assert.Equal(0, sampler.At(5, dest));
        Assert.Equal(1, sampler.At(25, dest));
        Assert.Equal(0, sampler.At(1000, dest));
        for (int i = 0; i < TouchSampler.Capacity; i++)
        {
            now += 10;
            sampler.Record([new TouchPoint(1, 0.5f, 0.5f)]);
        }

        Assert.Equal(-1, sampler.At(TouchSampler.Capacity * 10 + 100, dest)); // older than the history kept
    }
}
