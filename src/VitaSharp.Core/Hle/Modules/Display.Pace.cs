using System.Globalization;
using System.Text;
using VitaSharp.Core.SaveState;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Hle.Modules;

/// <summary>
/// The pace a process asks of the display: how many vblanks each sceDisplayWaitSetFrameBuf* waited for (the vcount it
/// asked: 1 for the plain waits, the count of the Multi ones) and how many vblanks passed between its flips. On the
/// Vita a game picks its own frame rate this way (Jak and Daxter Collection asks 3: 20 frames a second); the F8
/// report (context.txt "display-pace:", report.txt "Display pace") and the end-of-run log (PERF display pace) give
/// both histograms per process, so a game that chose 20 fps is not taken for a slow emulator. Host statistics of
/// this session: not saved.
/// </summary>
public sealed partial class Display
{
    /// <summary>Prefix of each process's line in context.txt's stop section.</summary>
    public const string PacePrefix = "display-pace: ";

    /// <summary>Histogram buckets: 0 to <see cref="PaceBuckets"/> - 2 vblanks, the last one for more.</summary>
    private const int PaceBuckets = 9;

    [SnapshotIgnore]
    private readonly long[] _paceAsked = new long[PaceBuckets];

    [SnapshotIgnore]
    private readonly long[] _paceIntervals = new long[PaceBuckets];

    [SnapshotIgnore]
    private long _paceFlips;

    [SnapshotIgnore]
    private long _paceLastFlip = -1;

    /// <summary>The vblanks between flips at the last end-of-run or periodic report.</summary>
    [SnapshotIgnore]
    private readonly TotalsWindow _paceWindow = new(PaceBuckets);

    /// <summary>"since the last line: 1 x5, 2 x1" (the flips since the last call), "since the last line: none" without
    /// one.</summary>
    private string PaceSinceLast()
    {
        var sb = new StringBuilder("since the last line: ");
        AppendHistogram(sb, _paceWindow.Advance(_paceIntervals));
        return sb.ToString();
    }

    /// <summary>A sceDisplayWaitSetFrameBuf* asked for <paramref name="vcount"/> vblanks.</summary>
    private void NotePaceWait(uint vcount)
    {
        _paceAsked[Math.Min(vcount, PaceBuckets - 1)]++;
    }

    /// <summary>A flip at vblank <paramref name="vblank"/>: the vblanks since the last one.</summary>
    private void NotePaceFlip(long vblank)
    {
        _paceFlips++;
        if (_paceLastFlip >= 0)
        {
            _paceIntervals[Math.Clamp(vblank - _paceLastFlip, 0, PaceBuckets - 1)]++;
        }

        _paceLastFlip = vblank;
    }

    /// <summary>"vcount asked by sceDisplayWaitSetFrameBuf* 3 x1200; flips 1200, vblanks between flips 3 x1150, 4 x40",
    /// null when the process neither waited nor flipped.</summary>
    internal string? PaceText()
    {
        long asked = 0;
        foreach (long count in _paceAsked)
        {
            asked += count;
        }

        if (asked == 0 && _paceFlips == 0)
        {
            return null;
        }

        var sb = new StringBuilder("vcount asked by sceDisplayWaitSetFrameBuf* ");
        AppendHistogram(sb, _paceAsked);
        sb.Append(CultureInfo.InvariantCulture, $"; flips {_paceFlips}, vblanks between flips ");
        AppendHistogram(sb, _paceIntervals);
        return sb.ToString();
    }

    private static void AppendHistogram(StringBuilder sb, long[] buckets)
    {
        bool any = false;
        for (int bucket = 0; bucket < buckets.Length; bucket++)
        {
            if (buckets[bucket] == 0)
            {
                continue;
            }

            if (any)
            {
                sb.Append(", ");
            }

            string more = bucket == buckets.Length - 1 ? "+" : "";
            sb.Append(CultureInfo.InvariantCulture, $"{bucket}{more} x{buckets[bucket]}");
            any = true;
        }

        if (!any)
        {
            sb.Append("none");
        }
    }

    /// <summary>One "display-pace: pid 0x.. TITLE: ..." line per process of <paramref name="emu"/>'s Vita that waited
    /// or flipped, by pid.</summary>
    public static List<string> PaceLines(Emulator emu) => PaceLines(emu, sinceLastLine: false);

    /// <summary><see cref="PaceLines(Emulator)"/>; with <paramref name="sinceLastLine"/> (the log's reports, not a
    /// capture's context.txt) each process gets a second line with the flips since the last report.</summary>
    internal static List<string> PaceLines(Emulator emu, bool sinceLastLine)
    {
        var processes = new List<Emulator>(emu.Vita.Processes);
        if (!processes.Contains(emu))
        {
            processes.Add(emu);
        }

        processes.Sort((x, y) => x.Pid.CompareTo(y.Pid));
        var lines = new List<string>();
        foreach (Emulator process in processes)
        {
            Display? display = process.Hle.Modules.OfType<Display>().FirstOrDefault();
            if (display?.PaceText() is not { } text)
            {
                continue;
            }

            string name = process.TitleId.Length > 0 ? " " + process.TitleId : "";
            lines.Add(string.Create(CultureInfo.InvariantCulture, $"{PacePrefix}pid 0x{process.Pid:X}{name}: {text}"));
            if (sinceLastLine)
            {
                lines.Add(string.Create(CultureInfo.InvariantCulture, $"{PacePrefix}pid 0x{process.Pid:X}{name}: vblanks between flips {display.PaceSinceLast()}"));
            }
        }

        return lines;
    }
}
