namespace VitaSharp.Core.Kernel;

/// <summary>
/// Says once, in the log and in the F8 capture, that guest code took the VFP out of round to nearest: the title, the
/// place of the VMSR and the mode. Few titles do (no known game; a C library's fesetround does), and a capture of one
/// shows the operations after it round toward that mode (Vfp: VfpExact runs them).
/// </summary>
public sealed class RoundingModeNotice
{
    private int _reported;

    /// <summary>The line of the first change, null while every thread rounds to nearest.</summary>
    public string? Line { get; private set; }

    /// <summary>A VMSR at <paramref name="pc"/> of the calling guest thread selected the mode of <paramref name="fpscr"/>.</summary>
    public static void Report(uint pc, uint fpscr)
    {
        if (GuestThread.Current is { } thread)
        {
            thread.Process.Vita.RoundingMode.Record(thread.Process, pc, fpscr);
        }
    }

    public void Record(Emulator process, uint pc, uint fpscr)
    {
        if (Volatile.Read(ref _reported) != 0 || Interlocked.Exchange(ref _reported, 1) != 0)
        {
            return;
        }

        string mode = ((fpscr >> 22) & 3) switch
        {
            1 => "toward +infinity",
            2 => "toward -infinity",
            3 => "toward zero",
            _ => "nearest",
        };
        Line = $"vfp rounding: {process.Describe()} changed the mode to {mode} at {process.Kernel.Symbolize(pc)}";
        Util.Log.Info(Line);
    }
}
