using VitaSharp.Core.Hle;
using VitaSharp.Core.Kernel;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// A hang that still presents frames (<see cref="FramesWithoutProgress"/>, the desktop watchdog's second STALL kind):
/// Metal Gear Solid 3 stuck at the collection logo kept presenting 30 frames a second while main polled
/// sceKernelGetProcessTime in its update loop (33 million calls) with every FIOS thread idle, and no dump was ever
/// written. A thread in a busy loop is reported after <see cref="FramesWithoutProgress.StallMs"/> of the same loop, again
/// at 30 s and 120 s, and a wait starts it over. The host time is passed in (no clock) and the calls are made in a forced
/// order.
/// </summary>
[Collection("guest")]
public sealed class FramesWithoutProgressTests(GuestMemoryFixture fixture) : IDisposable
{
    private readonly HleHarness _h = new(fixture, "frames-without-progress");

    public void Dispose() => _h.Dispose();

    [Fact]
    public void ABusyLoopWhileFramesComeIsReportedAfterFiveSecondsAndAgainLater()
    {
        var timeCall = new HleFunction { Nid = 0, Name = "sceTestGetTime", Library = "test", CostClass = HleCost.UserLibrary };
        var callbackCall = new HleFunction { Nid = 1, Name = "sceTestCheckCallback", Library = "test", CostClass = HleCost.KernelEntry };
        var waitCall = new HleFunction { Nid = 2, Name = "sceTestWait", Library = "test", CostClass = HleCost.SchedulerWait };
        _h.OnGuest(main =>
        {
            using var step = new SemaphoreSlim(0);
            using var done = new SemaphoreSlim(0);
            int phase = 0;

            void Poll(GuestThread self, long calls)
            {
                for (long i = 0; i < calls; i++)
                {
                    self.SplitAtHleEntry();
                    HleFunction call = (i & 1) == 0 ? timeCall : callbackCall;
                    self.NoteHleCallForLoop(call, 0, (i & 1) == 0 ? 0x81000010u : 0x81000020u);
                    self.SplitAtHleReturn(call);
                }
            }

            GuestRun spinner = _h.Start(self =>
            {
                while (true)
                {
                    step.Wait();
                    switch (Volatile.Read(ref phase))
                    {
                        case 0:
                            Poll(self, HangCause.BusyLoopCalls);
                            break;
                        case 1:
                            Poll(self, 1);
                            break;
                        case 2:
                            self.NoteHleCallForLoop(waitCall, 0, 0x81000030u);
                            self.SplitAtHleReturn(waitCall);
                            break;
                        case 3:
                            Poll(self, HangCause.BusyLoopCalls + 1);
                            break;
                        default:
                            return;
                    }

                    done.Release();
                }
            }, "fwp-spinner");

            void Run(int next)
            {
                Volatile.Write(ref phase, next);
                step.Release();
                done.Wait();
            }

            try
            {
                var watch = new FramesWithoutProgress();
                GuestThread[] threads = [main, spinner.Thread];

                // exactly the busy-loop limit is no busy loop: nothing is tracked even long after
                Run(0);
                Assert.Null(watch.Check(threads, 100, 0));
                Assert.Null(watch.Check(threads, 100, 60_000));

                // one call more: the loop starts at this check and is reported once it has lasted StallMs
                Run(1);
                Assert.Null(watch.Check(threads, 100, 100_000));
                Assert.Null(watch.Check(threads, 130, 100_000 + FramesWithoutProgress.StallMs - 1));
                string? first = watch.Check(threads, 250, 100_000 + FramesWithoutProgress.StallMs);
                Assert.NotNull(first);
                Assert.StartsWith($"frames presented but the game does not advance: {WaitGraph.Named(spinner.Thread)} has been in a busy loop for 5 s ({HangCause.BusyLoopCalls + 1} HLE calls with no wait, pc=0x", first);
                Assert.Contains("calling sceTestGetTime(0x00000000) lr=0x81000010 and sceTestCheckCallback(0x00000000) lr=0x81000020", first, StringComparison.Ordinal);
                Assert.EndsWith("(frame 250)", first, StringComparison.Ordinal);

                // once per threshold: nothing until 30 s, then 30 s, then 120 s, then never again
                Assert.Null(watch.Check(threads, 300, 110_000));
                Assert.Contains("for 30 s", watch.Check(threads, 400, 130_000), StringComparison.Ordinal);
                Assert.Null(watch.Check(threads, 500, 200_000));
                Assert.Contains("for 120 s", watch.Check(threads, 600, 220_000), StringComparison.Ordinal);
                Assert.Null(watch.Check(threads, 700, 900_000));

                // a wait ends the loop; a new loop is timed from the check that first sees it
                Run(2);
                Assert.Null(watch.Check(threads, 800, 1_000_000));
                Run(3);
                Assert.Null(watch.Check(threads, 900, 1_000_100));
                Assert.Null(watch.Check(threads, 900, 1_000_100 + FramesWithoutProgress.StallMs - 1));
                Assert.Contains("for 5 s", watch.Check(threads, 950, 1_000_100 + FramesWithoutProgress.StallMs), StringComparison.Ordinal);
            }
            finally
            {
                Volatile.Write(ref phase, 4);
                step.Release();
                _h.Join(spinner);
            }
        });
    }

    /// <summary>
    /// The hot loop that still waits every frame (Metal Gear Solid 3 at the collection logo: main polls an FIOS
    /// operation about 15,000 times between its 3-4 waits of each frame, so its count since the last wait never nears
    /// <see cref="HangCause.BusyLoopCalls"/>). Frames and host time are simulated: each check closes a window of one
    /// frame. A thread born in the loop (no established average) is reported by the floor alone after
    /// <see cref="FramesWithoutProgress.StallMs"/>; a thread with an average is reported at
    /// <see cref="FramesWithoutProgress.HotFactor"/> times it, not at 6 times; nothing under
    /// <see cref="FramesWithoutProgress.HotCallsPerFrame"/> is hot; one quiet window starts the loop over; slow loading
    /// windows (under <see cref="FramesWithoutProgress.MinFramesPerSecond"/>) are neither hot nor averaged.
    /// </summary>
    [Fact]
    public void AHotLoopThatWaitsEveryFrameIsReportedAfterFiveSeconds()
    {
        var timeCall = new HleFunction { Nid = 0, Name = "sceTestGetTime", Library = "test", CostClass = HleCost.UserLibrary };
        var waitCall = new HleFunction { Nid = 2, Name = "sceTestWait", Library = "test", CostClass = HleCost.SchedulerWait };
        _h.OnGuest(main =>
        {
            using var step = new SemaphoreSlim(0);
            using var done = new SemaphoreSlim(0);
            long callsPerFrame = 0;
            bool stop = false;

            GuestRun spinner = _h.Start(self =>
            {
                while (true)
                {
                    step.Wait();
                    if (Volatile.Read(ref stop))
                    {
                        return;
                    }

                    // one frame: the polling calls split by 3 waits, as main does between its waits for the display
                    long calls = Volatile.Read(ref callsPerFrame);
                    for (int wait = 0; wait < 3; wait++)
                    {
                        for (long i = 0; i < calls / 3; i++)
                        {
                            self.SplitAtHleEntry();
                            self.NoteHleCallForLoop(timeCall, 0, 0x81000010u);
                            self.SplitAtHleReturn(timeCall);
                        }

                        self.SplitAtHleEntry();
                        self.NoteHleCallForLoop(waitCall, 0, 0x81000030u);
                        self.SplitAtHleReturn(waitCall);
                    }

                    done.Release();
                }
            }, "fwp-hot");

            long frame = 0;
            long now = 0;

            // one window of one frame: 50 host ms (20 frames a second) unless a slow window is asked for
            string? Frame(FramesWithoutProgress watch, GuestThread[] threads, long calls, long ms = 50)
            {
                Volatile.Write(ref callsPerFrame, calls);
                step.Release();
                done.Wait();
                frame++;
                now += ms;
                return watch.Check(threads, frame, now);
            }

            string? Run(FramesWithoutProgress watch, GuestThread[] threads, long calls, int windows)
            {
                string? line = null;
                for (int i = 0; i < windows && line == null; i++)
                {
                    line = Frame(watch, threads, calls);
                }

                return line;
            }

            try
            {
                GuestThread[] threads = [main, spinner.Thread];

                // born in the loop: 6,000 calls a frame from the first window, 3 waits a frame, never a busy loop
                var watch = new FramesWithoutProgress();
                Assert.Null(watch.Check(threads, frame, now));
                long start = now;
                string? line = Run(watch, threads, 6000, 1000);
                Assert.NotNull(line);
                Assert.Equal(start + FramesWithoutProgress.StallMs, now);
                Assert.False(HangCause.IsBusyLoop(spinner.Thread));
                Assert.StartsWith($"frames presented but the game does not advance: {WaitGraph.Named(spinner.Thread)} has been in a hot loop for 5 s (6000 HLE calls per frame, no established average, 3 waits per frame, pc=0x", line);
                Assert.Contains("calling sceTestWait(0x00000000) lr=0x81000030 and sceTestGetTime(0x00000000) lr=0x81000010", line, StringComparison.Ordinal);

                // with an average of 600 (8 quiet windows), 10 times it is hot; one quiet window starts the loop over
                watch = new FramesWithoutProgress();
                Assert.Null(watch.Check(threads, frame, now));
                Assert.Null(Run(watch, threads, 600, 8));
                Assert.Null(Run(watch, threads, 6000, 99));
                Assert.Null(Frame(watch, threads, 600));
                Assert.Null(Run(watch, threads, 6000, 99));
                line = Frame(watch, threads, 6000);
                Assert.NotNull(line);
                Assert.Contains("hot loop for 5 s (6000 HLE calls per frame, 10x its average of 600, 3 waits per frame", line, StringComparison.Ordinal);

                // 6 times an established average is no hot loop, and nor is anything under the floor
                watch = new FramesWithoutProgress();
                Assert.Null(watch.Check(threads, frame, now));
                Assert.Null(Run(watch, threads, 1200, 8));
                Assert.Null(Run(watch, threads, 7200, 150));
                watch = new FramesWithoutProgress();
                Assert.Null(watch.Check(threads, frame, now));
                Assert.Null(Run(watch, threads, 4700, 150)); // under HotCallsPerFrame

                // loading windows (13,000-17,000 calls a frame at a few frames a second) neither count as hot nor raise
                // the average: after them a loop at 15,000 calls a frame is still reported
                watch = new FramesWithoutProgress();
                Assert.Null(watch.Check(threads, frame, now));
                for (int i = 0; i < 10; i++)
                {
                    Assert.Null(Frame(watch, threads, 15000, ms: 1000));
                }

                Assert.Null(Run(watch, threads, 600, 8));
                start = now;
                line = Run(watch, threads, 15000, 1000);
                Assert.NotNull(line);
                Assert.Equal(start + FramesWithoutProgress.StallMs, now);
                Assert.Contains("(15000 HLE calls per frame, 25x its average of 600", line, StringComparison.Ordinal);
            }
            finally
            {
                VitaSharp.Core.Cpu.LoopReads.Stop();
                Volatile.Write(ref stop, true);
                step.Release();
                _h.Join(spinner);
            }
        });
    }

    /// <summary>
    /// A hot loop that is mostly a frame pacing spin on its own stack (Metal Gear Solid 3 stuck at the logo: main calls
    /// sceKernelGetProcessTime and sceCtrlPeekBufferPositive about 19,000 times a frame and its 8 most read words all
    /// sit in its stack) still names what the code around the spin polls once a frame: the STALL line gives the share of
    /// its reads in its own stack and the most read words outside it, with the memory around them (an FIOS operation's
    /// done word and the operation before it). A loop that reads only its stack says so and has no outside list. The
    /// sample's reads are fed directly (<see cref="VitaSharp.Core.Cpu.LoopReads"/>'s load hook); frames and host time
    /// are simulated.
    /// </summary>
    [Fact]
    public void AHotLoopOnItsStackNamesTheWordsItReadsOutsideIt()
    {
        var timeCall = new HleFunction { Nid = 0, Name = "sceTestGetTime", Library = "test", CostClass = HleCost.UserLibrary };
        var waitCall = new HleFunction { Nid = 2, Name = "sceTestWait", Library = "test", CostClass = HleCost.SchedulerWait };
        _h.OnGuest(main =>
        {
            using var step = new SemaphoreSlim(0);
            using var done = new SemaphoreSlim(0);
            bool stop = false;

            GuestRun spinner = _h.Start(self =>
            {
                while (true)
                {
                    step.Wait();
                    if (Volatile.Read(ref stop))
                    {
                        return;
                    }

                    // one frame: 6,000 calls split by 3 waits
                    for (int wait = 0; wait < 3; wait++)
                    {
                        for (int i = 0; i < 2000; i++)
                        {
                            self.SplitAtHleEntry();
                            self.NoteHleCallForLoop(timeCall, 0, 0x81000010u);
                            self.SplitAtHleReturn(timeCall);
                        }

                        self.SplitAtHleEntry();
                        self.NoteHleCallForLoop(waitCall, 0, 0x81000030u);
                        self.SplitAtHleReturn(waitCall);
                    }

                    done.Release();
                }
            }, "fwp-self");

            long frame = 0;
            long now = 0;

            // 100 windows of one frame at 20 frames a second, each with 10 loads of the spin in its stack and
            // outsideReads loads of a word outside it; the first line returned, if any
            string? Run(FramesWithoutProgress watch, GuestThread[] threads, int outsideReads)
            {
                uint stackWord = spinner.Thread.StackAddr + spinner.Thread.StackSize - 0x40;
                uint outsideWord = spinner.Thread.StackAddr + spinner.Thread.StackSize + 0x6C; // just past the stack
                for (int window = 0; window < 100; window++)
                {
                    step.Release();
                    done.Wait();
                    for (int i = 0; i < 10; i++)
                    {
                        Load(spinner.Thread, stackWord);
                    }

                    for (int i = 0; i < outsideReads; i++)
                    {
                        Load(spinner.Thread, outsideWord);
                    }

                    frame++;
                    now += 50;
                    if (watch.Check(threads, frame, now) is { } line)
                    {
                        return line;
                    }
                }

                return null;
            }

            try
            {
                GuestThread[] threads = [main, spinner.Thread];

                uint polled = spinner.Thread.StackAddr + spinner.Thread.StackSize + 0x6C;

                // the spin with one outside read a frame: its stack words lead, the outside word is still named
                var watch = new FramesWithoutProgress();
                Assert.Null(watch.Check(threads, frame, now));
                string? line = Run(watch, threads, 1);
                Assert.NotNull(line);
                Assert.Contains("hot loop for 5 s", line, StringComparison.Ordinal);
                Assert.Contains($"reads most: 0x{spinner.Thread.StackAddr + spinner.Thread.StackSize - 0x40:X8}=", line, StringComparison.Ordinal);
                Assert.Contains("; 90% of its reads in its own stack; outside its stack: 0x", line, StringComparison.Ordinal);
                Assert.Contains($"outside its stack: 0x{polled:X8}=", line, StringComparison.Ordinal);
                Assert.Contains($"; around 0x{polled:X8}: 0x{polled - VitaSharp.Core.Cpu.LoopReads.AroundBefore:X8}:", line, StringComparison.Ordinal);

                // a spin that reads only its stack: reported, with no outside list
                VitaSharp.Core.Cpu.LoopReads.Stop();
                watch = new FramesWithoutProgress();
                Assert.Null(watch.Check(threads, frame, now));
                line = Run(watch, threads, 0);
                Assert.NotNull(line);
                Assert.Contains("; 100% of its reads in its own stack", line, StringComparison.Ordinal);
                Assert.DoesNotContain("outside its stack", line, StringComparison.Ordinal);
            }
            finally
            {
                VitaSharp.Core.Cpu.LoopReads.Stop();
                Volatile.Write(ref stop, true);
                step.Release();
                _h.Join(spinner);
            }
        });
    }

    /// <summary>
    /// A thread that makes thousands of HLE calls every frame while the frames keep coming (Jak and Daxter
    /// Collection's F3DPlaybackThread on its menus: about 9,100 calls a frame at 20 frames a second) is sampled at
    /// most once, and not again right after. The sample interprets the thread; the frame rate fell under
    /// <see cref="FramesWithoutProgress.MinFramesPerSecond"/>, that slow window ended the loop, the next hot window
    /// started a new sample, and the game stayed at 7-13 frames a second. A loop of another thread is still sampled.
    /// Counted: the samples started (<see cref="VitaSharp.Core.Cpu.CpuCore.BlockHook"/> going from unset to set) over
    /// simulated windows, never the host clock.
    /// </summary>
    [Fact]
    public void AHotLoopIsSampledOnceAndNotAgainRightAfter()
    {
        var timeCall = new HleFunction { Nid = 0, Name = "sceTestGetTime", Library = "test", CostClass = HleCost.UserLibrary };
        var waitCall = new HleFunction { Nid = 2, Name = "sceTestWait", Library = "test", CostClass = HleCost.SchedulerWait };
        _h.OnGuest(main =>
        {
            using var stepA = new SemaphoreSlim(0);
            using var stepB = new SemaphoreSlim(0);
            using var done = new SemaphoreSlim(0);
            long[] callsPerFrame = [0, 0];
            bool stop = false;

            GuestRun Spinner(int index, SemaphoreSlim step, string name) => _h.Start(self =>
            {
                while (true)
                {
                    step.Wait();
                    if (Volatile.Read(ref stop))
                    {
                        return;
                    }

                    // one frame: the polling calls split by 3 waits
                    long calls = Volatile.Read(ref callsPerFrame[index]);
                    for (int wait = 0; wait < 3; wait++)
                    {
                        for (long i = 0; i < calls / 3; i++)
                        {
                            self.SplitAtHleEntry();
                            self.NoteHleCallForLoop(timeCall, 0, 0x81000010u);
                            self.SplitAtHleReturn(timeCall);
                        }

                        self.SplitAtHleEntry();
                        self.NoteHleCallForLoop(waitCall, 0, 0x81000030u);
                        self.SplitAtHleReturn(waitCall);
                    }

                    done.Release();
                }
            }, name);

            GuestRun a = Spinner(0, stepA, "fwp-jak-a");
            GuestRun b = Spinner(1, stepB, "fwp-jak-b");
            long frame = 0;
            long now = 0;
            int starts = 0;
            var notes = new List<string>();

            // windows of one frame each (50 host ms, or a slow one); counts every sample that starts
            void Windows(FramesWithoutProgress watch, GuestThread[] threads, long callsA, long callsB, int windows, long ms = 50)
            {
                for (int window = 0; window < windows; window++)
                {
                    Volatile.Write(ref callsPerFrame[0], callsA);
                    Volatile.Write(ref callsPerFrame[1], callsB);
                    stepA.Release();
                    stepB.Release();
                    done.Wait();
                    done.Wait();
                    frame++;
                    now += ms;
                    bool before = VitaSharp.Core.Cpu.CpuCore.BlockHook != null;
                    watch.Check(threads, frame, now);
                    if (!before && VitaSharp.Core.Cpu.CpuCore.BlockHook != null)
                    {
                        starts++;
                    }

                    if (watch.TakeSampleNote() is { } note)
                    {
                        notes.Add(note);
                    }
                }
            }

            try
            {
                VitaSharp.Core.Cpu.LoopReads.Stop(); // a sample left by an earlier test would hide the starts
                GuestThread[] threads = [main, a.Thread, b.Thread];
                var watch = new FramesWithoutProgress();
                Assert.Null(watch.Check(threads, frame, now));

                // B settles at 600 calls a frame (its average); A is born at 9,000 a frame (no average)
                Windows(watch, threads, 600, 600, 1);
                Windows(watch, threads, 9000, 600, 10);

                // three rounds of 4 s hot and one slow window (the sample's own slowdown): one sample in all
                for (int round = 0; round < 3; round++)
                {
                    Windows(watch, threads, 9000, 600, 80);
                    Windows(watch, threads, 9000, 600, 1, ms: 1000);
                }

                Assert.Equal(1, starts);

                // the log says when, which thread and why: sampled once, then not again as the loop came back
                Assert.Equal(3, notes.Count);
                Assert.StartsWith($"loop sample: {WaitGraph.Named(a.Thread)} in a hot loop for 3 s (9000 HLE calls per frame), pc=0x", notes[0]);
                Assert.EndsWith($"its reads counted for up to {FramesWithoutProgress.HotSampleBlocks} blocks or 2 s, in the interpreter; the other threads keep their code", notes[0]);
                Assert.Contains(": not sampled again, sampled ", notes[1], StringComparison.Ordinal);
                Assert.Contains(": not sampled again, sampled ", notes[2], StringComparison.Ordinal);

                // a new loop, of another thread: sampled
                Windows(watch, threads, 600, 9000, 80);
                Assert.Equal(2, starts);
                Assert.StartsWith($"loop sample: {WaitGraph.Named(b.Thread)} in a hot loop for 3 s", notes[^1]);
            }
            finally
            {
                VitaSharp.Core.Cpu.LoopReads.Stop();
                Volatile.Write(ref stop, true);
                stepA.Release();
                stepB.Release();
                _h.Join(a);
                _h.Join(b);
            }
        });
    }

    /// <summary>
    /// A thread that makes thousands of HLE calls a frame because it draws (Jak and Daxter Collection's
    /// F3DPlaybackThread on its menus: 29,000-36,000 calls a frame, mostly sceGxmDraw and its uniform reservations, 49
    /// times its own average) is no hang: no STALL line (each came with a state dump at 5, 30 and 120 s). The same
    /// calls without draws stay a hot loop (Metal Gear Solid 3's main polling the clock: the test above). Frames and
    /// host time are simulated; the draws go through the real sceGxmDraw entry (an invalid context: nothing is drawn).
    /// </summary>
    [Fact]
    public void AThreadThatDrawsEveryFrameIsNoHotLoop()
    {
        var timeCall = new HleFunction { Nid = 0, Name = "sceTestGetTime", Library = "test", CostClass = HleCost.UserLibrary };
        var drawCall = new HleFunction { Nid = 3, Name = "sceGxmDraw", Library = "test", CostClass = HleCost.KernelEntry };
        var waitCall = new HleFunction { Nid = 2, Name = "sceTestWait", Library = "test", CostClass = HleCost.SchedulerWait };
        VitaSharp.Core.Hle.Modules.Gxm gxm = _h.Module<VitaSharp.Core.Hle.Modules.Gxm>();
        _h.OnGuest(main =>
        {
            using var step = new SemaphoreSlim(0);
            using var done = new SemaphoreSlim(0);
            long callsPerFrame = 0;
            bool stop = false;

            GuestRun drawer = _h.Start(self =>
            {
                while (true)
                {
                    step.Wait();
                    if (Volatile.Read(ref stop))
                    {
                        return;
                    }

                    // one frame: every third call a draw, split by 4 waits
                    long calls = Volatile.Read(ref callsPerFrame);
                    for (int wait = 0; wait < 4; wait++)
                    {
                        for (long i = 0; i < calls / 4; i++)
                        {
                            self.SplitAtHleEntry();
                            if (i % 3 == 0)
                            {
                                self.NoteHleCallForLoop(drawCall, 0, 0x8103FFF7u);
                                Call(gxm, "sceGxmDraw", 0u, 0u, 0u, 0u, 0u);
                                self.SplitAtHleReturn(drawCall);
                            }
                            else
                            {
                                self.NoteHleCallForLoop(timeCall, 0, 0x81000010u);
                                self.SplitAtHleReturn(timeCall);
                            }
                        }

                        self.SplitAtHleEntry();
                        self.NoteHleCallForLoop(waitCall, 0, 0x81000030u);
                        self.SplitAtHleReturn(waitCall);
                    }

                    done.Release();
                }
            }, "fwp-drawer");

            long frame = 0;
            long now = 0;

            try
            {
                VitaSharp.Core.Cpu.LoopReads.Stop();
                GuestThread[] threads = [main, drawer.Thread];
                var watch = new FramesWithoutProgress();
                Assert.Null(watch.Check(threads, frame, now));

                // an average of 600 calls a frame, then 30,000 a frame for 10 s at 20 frames a second
                var lines = new List<string>();
                var notes = new List<string>();
                for (int window = 0; window < 208; window++)
                {
                    Volatile.Write(ref callsPerFrame, window < 8 ? 600 : 30_000);
                    step.Release();
                    done.Wait();
                    frame++;
                    now += 50;
                    if (watch.Check(threads, frame, now) is { } line)
                    {
                        lines.Add(line);
                    }

                    if (watch.TakeDrawingNote() is { } note)
                    {
                        notes.Add(note);
                    }
                }

                Assert.Empty(lines);
                // the log says why: once, as the thread became busy
                string drawing = Assert.Single(notes);
                Assert.StartsWith($"busy but presenting 20 frames/s: {WaitGraph.Named(drawer.Thread)} makes ", drawing);
                Assert.EndsWith(" HLE calls per frame, 10000 of them draws: no hot loop, no STALL", drawing);
                Assert.Null(VitaSharp.Core.Cpu.CpuCore.BlockHook); // not sampled either
            }
            finally
            {
                VitaSharp.Core.Cpu.LoopReads.Stop();
                Volatile.Write(ref stop, true);
                step.Release();
                _h.Join(drawer);
            }
        });
    }

    private static unsafe void Load(GuestThread thread, uint address)
    {
        VitaSharp.Core.Cpu.LoopReads.Hit(thread.Core.State, address);
    }
}
