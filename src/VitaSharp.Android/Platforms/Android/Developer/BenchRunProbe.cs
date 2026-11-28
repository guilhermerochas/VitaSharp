#if VITASHARP_DEVELOPER
using System.Diagnostics;
using VitaSharp.Core;
using VitaSharp.Core.Input;
using VitaSharp.Core.Util;
using VitaSharp.Core.Util.Developer;
using VitaSharp.Mobile.Core.Developer;

namespace VitaSharp.Android.Developer;

/// <summary>
/// Developer APK only: the game side of one bench matrix boot (<see cref="BenchMatrix"/>; the runner is
/// <see cref="BenchActivity"/>). env.txt's VITASHARP_BENCH_RUN names the row file; its first line is the probe spec
/// the runner wrote. Every 250 ms the game's counters (frames shown, the input-wait state, black frames, the audio
/// ports, the lag clock) go into a <see cref="BenchProbe"/>; when it is done, a screenshot of the next present is
/// written next to the row file, then the row and a "done" line are appended. The runner then ends the process.
/// </summary>
public static class BenchRunProbe
{
    /// <summary>Starts the probe when env.txt asks for it; <paramref name="requestShot"/> asks the renderer for a
    /// screenshot of the next present into a PNG path.</summary>
    public static void StartIfRequested(Action<string> requestShot)
    {
        if (System.Environment.GetEnvironmentVariable(BenchProbe.RunVariable) is not { Length: > 0 } rowPath || !File.Exists(rowPath))
        {
            return;
        }

        string spec = File.ReadLines(rowPath).FirstOrDefault() ?? "";
        BenchProbe probe = BenchProbe.FromSpec(spec, out Dictionary<string, string> fields);
        InputWaitMonitor.Retain();
        AutoCapture.Observe();
        Log.Info($"[bench-matrix] boot {fields.GetValueOrDefault("run")}: {spec.Replace('\t', ' ')}");
        var thread = new Thread(() => Run(probe, rowPath, requestShot)) { IsBackground = true, Name = "bench matrix probe", Priority = ThreadPriority.BelowNormal };
        thread.Start();
    }

    private static void Run(BenchProbe probe, string rowPath, Action<string> requestShot)
    {
        string note = "";
        try
        {
            while (!probe.Feed(Sample()))
            {
                Thread.Sleep(250);
            }
        }
        catch (Exception e)
        {
            note = "probe failed: " + e.Message;
            Log.Warn($"[bench-matrix] {note}");
        }

        string shot = Path.ChangeExtension(rowPath, ".png");
        requestShot(shot);
        for (int i = 0; i < 30 && !File.Exists(shot); i++)
        {
            Thread.Sleep(100);
        }

        if (probe.NoGameplay)
        {
            note = (note.Length > 0 ? note + "; " : "") + "no gameplay: " + InputWaitMonitor.Describe();
        }

        string row = probe.Row(File.Exists(shot) ? Path.GetFileName(shot) : "", note);
        Log.Info($"[bench-matrix] row: {row.Replace('\t', ' ')}");
        foreach (string line in GuestClock.LagLine().Split('\n'))
        {
            Log.Info(line);
        }

        foreach (string line in AudioDiagnostics.SummaryLines())
        {
            Log.Info(line);
        }

        Log.Flush();
        File.AppendAllText(rowPath, row + "\ndone\n");
    }

    private static BenchSample Sample()
    {
        var ports = new List<BenchPortSample>();
        foreach (AudioDiagnostics.PortStats port in AudioDiagnostics.OpenPorts())
        {
            ports.Add(new BenchPortSample(port.Name, port.Outputs, port.Underruns, AudioDiagnostics.SecondsSinceOutput(port), port.ExpectedPerSecond));
        }

        return new BenchSample(EmulationPause.ActiveHostTicks / (double)Stopwatch.Frequency, Core.Hle.Modules.Display.FramesShown,
            AutoCapture.FramesSeen, AutoCapture.BlackFramesSeen, GuestClock.LagTotalTicks * 1000.0 / Stopwatch.Frequency,
            InputWaitMonitor.State, ports.ToArray());
    }
}
#endif
