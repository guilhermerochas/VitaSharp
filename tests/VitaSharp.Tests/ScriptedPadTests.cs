using VitaSharp.Core.Host;
using VitaSharp.Mobile.Core.Input;

namespace VitaSharp.Tests;

/// <summary>
/// The Android app's scripted input (Mobile.Core/Input/ScriptedPad.cs, VITASHARP_ANDROID_INPUT and the live file): a
/// <c>savestate</c>/<c>loadstate</c> step fires exactly once even when several guest threads read the pad at the same
/// time (a game polls it from more than one thread). A step fired twice ran a second load right after the first one on
/// the phone (Killzone, "thread 'PadThread' did not stop").
/// </summary>
public sealed class ScriptedPadTests
{
    private const int Threads = 8;

    [Fact]
    public void StateStepsFireOnceWithManyThreadsPollingThePad()
    {
        const int StepCount = 64;
        string script = string.Join(",", Enumerable.Range(0, StepCount).Select(i => $"loadstate@0:{(i % 9) + 1}"));
        for (int round = 0; round < 50; round++)
        {
            var pad = new ScriptedPad(script);
            int fired = 0;
            pad.StateRequested += (_, _) => Interlocked.Increment(ref fired);
            PollFromManyThreads(pad);
            Assert.Equal(StepCount, fired);
        }
    }

    [Fact]
    public void LiveFileStepsAreTakenOnceWithManyThreadsPollingThePad()
    {
        string folder = Path.Combine(Path.GetTempPath(), "vitasharp-scriptedpad-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            for (int round = 0; round < 50; round++)
            {
                string live = Path.Combine(folder, $"input_live_{round}");
                File.WriteAllText(live, "loadstate@0:1\nsavestate@0:2\nloadstate@0:3\n");
                var pad = new ScriptedPad("") { LivePath = live };
                int fired = 0;
                pad.StateRequested += (_, _) => Interlocked.Increment(ref fired);
                PollFromManyThreads(pad);
                Assert.Equal(3, fired);
                Assert.False(File.Exists(live));
            }
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    /// <summary>A bad live file (a number out of range, a step without its arguments) is refused with the reason in the
    /// log and the pad keeps working: an OverflowException from int.Parse used to leave PollLive and reach the game's
    /// pad read (the guest thread that polls the controller).</summary>
    [Theory]
    [InlineData("savestate@0:99999999999")]
    [InlineData("lstick@0:x:1")]
    [InlineData("cross@zero")]
    [InlineData("jump@0")]
    [InlineData("cross")]
    public void ABadLiveFileIsRefusedWithItsReasonAndThePadKeepsWorking(string text)
    {
        string folder = Path.Combine(Path.GetTempPath(), "vitasharp-scriptedpad-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string live = Path.Combine(folder, "input_live");
            File.WriteAllText(live, text + Environment.NewLine);
            var pad = new ScriptedPad("") { LivePath = live };
            ControllerState state = pad.Apply(default(ControllerState));
            Assert.Equal(default(ControllerState).Buttons, state.Buttons);
            Assert.False(File.Exists(live));
            Assert.NotNull(pad.LastLiveError);
            Assert.Contains(text, pad.LastLiveError);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    /// <summary>A good live file after a refused one is still taken, and an empty one is no error.</summary>
    [Fact]
    public void AGoodOrEmptyLiveFileIsNoError()
    {
        string folder = Path.Combine(Path.GetTempPath(), "vitasharp-scriptedpad-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string live = Path.Combine(folder, "input_live");
            File.WriteAllText(live, "");
            var pad = new ScriptedPad("") { LivePath = live };
            pad.Apply(default(ControllerState));
            Assert.Null(pad.LastLiveError);
            Assert.False(File.Exists(live));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    /// <summary>The start script reports every bad step as a FormatException (the app shows it), also a number out of
    /// range (it was an OverflowException).</summary>
    [Theory]
    [InlineData("savestate@0:99999999999")]
    [InlineData("loadstate@0:-99999999999")]
    [InlineData("cross@1,5")]
    [InlineData("tap@0:0.5")]
    [InlineData("cross@")]
    [InlineData("cross@1:")]
    public void ABadScriptIsAFormatException(string script)
    {
        Assert.Throws<FormatException>(() => new ScriptedPad(script));
    }

    /// <summary>The numbers keep the invariant syntax the scripts use (exponent, sign).</summary>
    [Fact]
    public void ScriptNumbersKeepTheInvariantSyntax()
    {
        var pad = new ScriptedPad("cross@0:1e3,circle@-0.5:2,loadstate@0:+7");
        int slot = 0;
        pad.StateRequested += (_, requested) => slot = requested;
        ControllerState state = pad.Apply(default(ControllerState));
        Assert.Equal(2, pad.Count);
        Assert.Equal(7, slot);
        Assert.True((state.Buttons & VitaButtons.Cross) != 0);
    }

    /// <summary>Every thread starts polling at the same moment (a barrier), like guest threads reading the pad.</summary>
    private static void PollFromManyThreads(ScriptedPad pad)
    {
        using var start = new Barrier(Threads);
        var workers = new Thread[Threads];
        for (int i = 0; i < Threads; i++)
        {
            workers[i] = new Thread(() =>
            {
                start.SignalAndWait();
                for (int poll = 0; poll < 200; poll++)
                {
                    pad.Apply(default(ControllerState));
                }
            });
            workers[i].Start();
        }

        foreach (Thread worker in workers)
        {
            worker.Join();
        }
    }
}
