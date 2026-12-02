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
}
