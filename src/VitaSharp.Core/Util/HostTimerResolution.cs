using System.Diagnostics;
using System.Runtime.InteropServices;

namespace VitaSharp.Core.Util;

/// <summary>
/// The host system timer while a game runs. Guest wait timeouts, the audio output's blocking and vsync pacing use
/// millisecond host waits (<c>Thread.Sleep</c>, <c>Monitor.Wait</c>, wait handles), which follow the system timer:
/// 15.6 ms by default on Windows, 1 ms with <c>timeBeginPeriod(1)</c>.
/// <para>Windows 11 drops a process's <c>timeBeginPeriod</c> request once the process owns a window that is minimized,
/// fully occluded or invisible (and it plays no audio): measured on the reference PC (29/11/2026), <c>Sleep(1)</c> in a
/// process with a minimized window went from 2.0 ms to 15.6 ms about 20 s after minimizing, and back to 2.0 ms with the
/// opt-out below (a console process without a window keeps 2.0 ms). The opt-out is
/// <c>SetProcessInformation(ProcessPowerThrottling)</c> with <c>PROCESS_POWER_THROTTLING_IGNORE_TIMER_RESOLUTION</c>
/// in the control mask and cleared in the state mask: "always honor timer resolution requests"
/// (learn.microsoft.com, SetProcessInformation, and the Remarks of timeBeginPeriod). Windows 10 does not know the flag
/// (the call fails, and it never drops the request there).</para>
/// <para><see cref="Line"/> ("PERF timer") reports the request, the opt-out as the system reads it back, the global
/// timer resolution and a short measurement of <c>Thread.Sleep(1)</c> (the effective timer of this process).</para>
/// </summary>
public static class HostTimerResolution
{
    /// <summary>The timer period requested while a game runs, in ms.</summary>
    public const uint RequestedMs = 1;

    // PROCESS_INFORMATION_CLASS.ProcessPowerThrottling and PROCESS_POWER_THROTTLING_* (processthreadsapi.h)
    private const int ProcessPowerThrottling = 4;
    private const uint PowerThrottlingCurrentVersion = 1;
    /// <summary>PROCESS_POWER_THROTTLING_IGNORE_TIMER_RESOLUTION.</summary>
    public const uint IgnoreTimerResolution = 0x4;

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    private static readonly TimerOptOut s_optOut = new(QueryThrottling, SetThrottling);
    private static int s_requests;

    /// <summary>The result of the last opt-out call: null before any (or off Windows), else the Win32 error (0 = done).</summary>
    public static int? OptOutError { get; private set; }

    /// <summary>True when the last <see cref="Begin"/> left the opt-out out because VITASHARP_TIMER_OPTOUT=0 asked for it
    /// (an A/B of the behaviour before it): the PERF timer line says so, so a log or an F8 capture tells it apart.</summary>
    public static bool OptOutOffByEnvironment { get; private set; }

    /// <summary>
    /// Starts the 1 ms timer for a game session and asks Windows to honour it whatever the window state
    /// (<see cref="OptOutOfTimerThrottling"/>). Windows only; nothing elsewhere. Pair with <see cref="End"/>.
    /// </summary>
    public static void Begin()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        timeBeginPeriod(RequestedMs);
        Interlocked.Increment(ref s_requests);
        OptOutOffByEnvironment = Environment.GetEnvironmentVariable(EnvVars.TimerOptOut) is "0" or "off";
        if (!OptOutOffByEnvironment)
        {
            OptOutOfTimerThrottling();
        }
    }

    /// <summary>Ends the request of <see cref="Begin"/>; the last one also puts the process's opt-out back as it was.</summary>
    public static void End()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        timeEndPeriod(RequestedMs);
        Interlocked.Decrement(ref s_requests);
        s_optOut.End();
    }

    /// <summary>
    /// <c>SetProcessInformation(ProcessPowerThrottling, {ControlMask = IGNORE_TIMER_RESOLUTION, StateMask = 0})</c>:
    /// the system keeps honouring this process's timer requests when its window is hidden or minimized (Windows 10
    /// answers ERROR_INVALID_PARAMETER and needs nothing).
    /// </summary>
    private static void OptOutOfTimerThrottling()
    {
        int error = s_optOut.Begin();
        OptOutError = error;
        if (error != 0)
        {
            Log.Debug($"Timer: the system does not take the timer-resolution opt-out (error {error}); Windows 10 never drops the request");
        }
    }

    private static int SetThrottling(uint controlMask, uint stateMask)
    {
        PowerThrottlingState state = new() { Version = PowerThrottlingCurrentVersion, ControlMask = controlMask, StateMask = stateMask };
        return SetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling, ref state, Marshal.SizeOf<PowerThrottlingState>())
            ? 0
            : Marshal.GetLastPInvokeError();
    }

    /// <summary>The process's power throttling masks as the system reads them back (GetProcessInformation), null when
    /// unavailable (not Windows, or a Windows that does not answer for this class).</summary>
    public static (uint ControlMask, uint StateMask)? QueryThrottling()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        PowerThrottlingState state = new() { Version = PowerThrottlingCurrentVersion };
        if (!GetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling, ref state, Marshal.SizeOf<PowerThrottlingState>()))
        {
            return null;
        }

        return (state.ControlMask, state.StateMask);
    }

    /// <summary>True when the process has the opt-out on: IGNORE_TIMER_RESOLUTION controlled and not set (the system
    /// honours the timer request whatever the window state).</summary>
    public static bool? TimerOptOutOn => QueryThrottling() is { } masks
        ? (masks.ControlMask & IgnoreTimerResolution) != 0 && (masks.StateMask & IgnoreTimerResolution) == 0
        : null;

    /// <summary>The global system timer resolution in ms (NtQueryTimerResolution: coarsest, finest, current), null off
    /// Windows. The current value is the finest any process asked for, not what this process gets when Windows drops
    /// its request: <see cref="MeasureSleep1"/> gives that.</summary>
    public static (double CoarsestMs, double FinestMs, double CurrentMs)? SystemResolution()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            if (NtQueryTimerResolution(out uint coarsest, out uint finest, out uint current) != 0)
            {
                return null;
            }

            return (coarsest / 10000.0, finest / 10000.0, current / 10000.0);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>The median of <paramref name="samples"/> <c>Thread.Sleep(1)</c> calls on the calling thread, in ms:
    /// what a 1 ms host wait of this process lasts now (2 ms with the 1 ms timer on Windows, 15.6 ms without).</summary>
    public static double MeasureSleep1(int samples = 5)
    {
        Span<double> durations = stackalloc double[Math.Clamp(samples, 1, 32)];
        for (int i = 0; i < durations.Length; i++)
        {
            long start = Stopwatch.GetTimestamp();
            Thread.Sleep(1);
            durations[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }

        durations.Sort();
        return durations[durations.Length / 2];
    }

    /// <summary>"PERF timer: ..." (start of the run, debug-mode periodic lines, F8 context.txt). Takes ~10 ms (the
    /// Sleep(1) measurement; ~80 ms when Windows dropped the request).</summary>
    public static string Line()
    {
        var text = new System.Text.StringBuilder("PERF timer: ");
        if (OperatingSystem.IsWindows())
        {
            text.Append(Volatile.Read(ref s_requests) > 0 ? $"requested {RequestedMs} ms (timeBeginPeriod)" : "no request (timeBeginPeriod not active)");
            text.Append(OptOutText(TimerOptOutOn, OptOutError, OptOutOffByEnvironment));
            if (SystemResolution() is { } resolution)
            {
                text.Append($", system resolution {resolution.CurrentMs:F3} ms (range {resolution.FinestMs:F3}-{resolution.CoarsestMs:F3})");
            }
        }
        else
        {
            text.Append("no system timer request on this OS");
        }

        text.Append($", Sleep(1) p50 {MeasureSleep1():F2} ms");
        return text.ToString();
    }

    /// <summary>The opt-out part of the PERF timer line: the state the system reads back (<paramref name="on"/>, null when
    /// not readable), the error of the call and whether VITASHARP_TIMER_OPTOUT=0 left it out.</summary>
    public static string OptOutText(bool? on, int? error, bool offByEnvironment)
    {
        string forced = offByEnvironment ? $" ({EnvVars.TimerOptOut}=0)" : "";
        return on switch
        {
            true => ", ignore-timer-resolution opt-out on",
            false => error is { } failed and not 0 ? $", ignore-timer-resolution opt-out not taken (error {failed})" : $", ignore-timer-resolution opt-out off{forced}",
            null => error is { } result ? $", opt-out call {(result == 0 ? "done" : $"error {result}")} (state not readable)" : $", opt-out state not readable{forced}",
        };
    }

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint ms);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint ms);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessInformation(nint process, int informationClass, ref PowerThrottlingState information, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessInformation(nint process, int informationClass, ref PowerThrottlingState information, int size);

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("ntdll.dll")]
    private static extern int NtQueryTimerResolution(out uint coarsest, out uint finest, out uint current);
}
