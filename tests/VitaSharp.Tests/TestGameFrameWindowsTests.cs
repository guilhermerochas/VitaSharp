using System.Text.RegularExpressions;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// The test game's automatic run feeds its input by frame number (build/testgame-run.sh: --input=cross@f60, ...,
/// tilt@f320:40:20:60), so a host too busy to present frames in time (a build, the merge gate: a loaded run closed the
/// input window after 20 s at guest frame 80 and failed 16 checks) must not close the input window or the performance
/// window by the host's clock: the window lasts at least the frames the steps need, and a frozen run is cut by a
/// safety limit reported as a timeout, never as buttons nobody pressed. The guest code is C (no host clock to fake in
/// a unit test), so the contract between the script and the windows is checked on the sources the VPK is built from.
/// </summary>
public sealed class TestGameFrameWindowsTests
{
    private static string Source(string relative)
    {
        return File.ReadAllText(Path.Combine(TestRepoRoot.Get(), relative));
    }

    private static int LastFrameTheScriptNeeds()
    {
        string script = Source("build/testgame-run.sh");
        Match line = Regex.Match(script, "INPUT_STEPS='([^']+)'");
        Assert.True(line.Success, "INPUT_STEPS not found in build/testgame-run.sh");
        int last = 0;
        foreach (string step in line.Groups[1].Value.Split(','))
        {
            Match at = Regex.Match(step, @"@f(\d+):(?:[^:]+:)*(\d+)$");
            Assert.True(at.Success, "unreadable step " + step);
            last = Math.Max(last, int.Parse(at.Groups[1].Value) + int.Parse(at.Groups[2].Value));
        }

        return last;
    }

    [Fact]
    public void TheAutomaticInputWindowLastsAsManyFramesAsTheScriptNeeds()
    {
        string main = Source("tests/VitaSharp.TestGame/src/main.c");
        Match call = Regex.Match(main, @"test_input_run_frames\(\s*20\s*,\s*(\d+)\s*\)");
        Assert.True(call.Success, "the automatic run (run_all) must open the input window with test_input_run_frames(20, minFrames)");
        int needed = LastFrameTheScriptNeeds();
        Assert.True(int.Parse(call.Groups[1].Value) >= needed, $"the window must last at least {needed} frames (the last step of build/testgame-run.sh)");
    }

    [Fact]
    public void TheInputWindowLeavesOnlyWhenTheTimeAndTheFramesArePassedAndReportsATimeoutAsOne()
    {
        string input = Source("tests/VitaSharp.TestGame/src/test_input.c");
        Assert.Contains("void test_input_run_frames(int timeoutSeconds, int minFrames)", input, StringComparison.Ordinal);
        Assert.Contains("(int)(gfx_frame_count() - openFrame) >= minFrames", input, StringComparison.Ordinal);
        Assert.Contains("timeout: window cut after", input, StringComparison.Ordinal);
        Assert.Contains("VSTEST input window closed at frame", input, StringComparison.Ordinal);
        string menuCalls = Source("tests/VitaSharp.TestGame/src/main.c");
        Assert.Contains("test_input_run(30)", menuCalls, StringComparison.Ordinal);
        Assert.Contains("test_perf_run(60, true)", menuCalls, StringComparison.Ordinal);
    }

    [Fact]
    public void TheNonInteractivePerformanceWindowGetsItsFramesBeforeTheFrameCheckDecides()
    {
        string perf = Source("tests/VitaSharp.TestGame/src/test_perf.c");
        Assert.Contains("(!interactive && frames <= 10 && time_now_us() < safetyDeadline)", perf, StringComparison.Ordinal);
        Assert.Contains("frames > 10", perf, StringComparison.Ordinal);
    }
}
