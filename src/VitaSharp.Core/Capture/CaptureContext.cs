using System.Globalization;
using System.Text;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Capture;

/// <summary>
/// What a "Gravar tudo" capture says about where the player is and what is sounding, so the report answers it without
/// anyone digging through the log: the process in front (game, system app or the shell, and for the shell its lock
/// screen, home screen or which title's LiveArea page), the other processes, and every audio port with the process and
/// thread that opened it, its role and whether it is playing. <see cref="Where"/> is one line (the timeline of screen
/// changes in input.tsv, kind <c>ctx</c>); <see cref="Describe"/> is context.txt, written at the start and the stop.
/// </summary>
public static class CaptureContext
{
    /// <summary>The front-end's routing of the player's touches (Android: which on-screen control or touch panel each
    /// finger went to), a line of context.txt; null: no on-screen controls.</summary>
    public static Func<string>? HostInputInfo { get; set; }

    /// <summary>The front-end's thread placement (Android: which cores each hot thread is pinned to and how often it
    /// moved), lines of context.txt (<see cref="CpuPlacementReport"/>); null: the front-end does not place threads.</summary>
    public static Func<IReadOnlyList<string>>? HostCpuPlacement { get; set; }

    /// <summary>What holds the host back and what its player was told (Android: battery saver, heat, allowed clocks,
    /// notices shown), a line of context.txt and of the session report; null: the front-end does not look.</summary>
    public static Func<string>? HostLimitsInfo { get; set; }

    /// <summary>What the Vita's rear camera shows when it is not a webcam or a picture (the "Ambiente AR virtual" of
    /// "Ativar cartas VR": background, cards on the table, the virtual Vita's pose), a line of context.txt; null: the
    /// camera keeps its own setting.</summary>
    public static Func<string>? RearCameraInfo { get; set; }

    /// <summary>The boot picture of the front-end (the launched app's sce_sys/pic0.png, which the window shows while
    /// the guest's frames are black: VulkanRenderer.BootSplash.cs): whose picture it is and how long it has been shown
    /// over the guest's frames. Null: no boot picture.</summary>
    public sealed record BootPictureSource(string App, Func<double?> SecondsOverFrames);

    /// <summary>The boot picture the window shows (<see cref="BootPictureSource"/>), a line of context.txt while it
    /// covers frames of the guest; null: no boot picture.</summary>
    public static BootPictureSource? BootPicture { get; set; }

    /// <summary>Prefix of context.txt's line of the boot picture shown over the guest's frames.</summary>
    internal const string BootPicturePrefix = "window: ";

    /// <summary>Start of the text of that line after the prefix (CaptureAnalyzer's finding "boot-picture").</summary>
    internal const string BootPictureText = "boot picture of ";

    /// <summary>
    /// context.txt's line of the boot picture shown in place of the guest's frames: whose sce_sys/pic0.png, since when
    /// in the session (seconds since the start of the process, and the clock time the log uses) and for how long. Null
    /// when it is not up, or up but no frame of the guest came yet (then the window shows what the Vita shows while
    /// the process starts, and the frames of the capture are not covered).
    /// </summary>
    internal static string? BootPictureLine(string app, double? secondsOverFrames, double sessionSeconds, DateTime now)
    {
        if (secondsOverFrames is not { } over)
        {
            return null;
        }

        double since = Math.Max(0, sessionSeconds - over);
        string clock = now.AddSeconds(-over).ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        return BootPicturePrefix + BootPictureText + string.Create(CultureInfo.InvariantCulture,
            $"{app} (its sce_sys/pic0.png) shown over the frames since +{since:F1} s ({clock}), {over:F1} s so far: every frame the guest presented since then is black, so the window shows the picture and not the frames of this capture");
    }

    /// <summary>The boot picture's line for the current moment (<see cref="BootPictureLine"/>), or null.</summary>
    internal static string? CurrentBootPictureLine()
    {
        if (BootPicture is not { } source || source.SecondsOverFrames() is not { } over)
        {
            return null;
        }

        DateTime now = DateTime.Now;
        double session = over;
        try
        {
            using var self = System.Diagnostics.Process.GetCurrentProcess();
            session = (now - self.StartTime).TotalSeconds;
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            // no start time on this host: "since" counts from the first frame under the picture
        }

        return BootPictureLine(source.App, over, session, now);
    }

    /// <summary>One line: where the player is now.</summary>
    public static string Where(Emulator emu)
    {
        VitaSystem vitaSystem = emu.Vita;
        Emulator fg = vitaSystem.Foreground ?? emu;
        if (vitaSystem.Shell != null && vitaSystem.ShellImposesSystemUi)
        {
            return "lock screen (the shell's system screen is on top" + (fg.IsShell ? ")" : $"; {Name(fg)} behind it)");
        }

        if (fg.IsShell)
        {
            return vitaSystem.ShellLiveArea is { } la
                ? $"shell: LiveArea page of {la.TitleId} '{la.Title}' (the last LiveArea the shell opened; frames.png shows if it went back to the bubbles)"
                : "shell: home screen (bubble pages; no LiveArea opened yet)";
        }

        return $"{Kind(fg)} {Name(fg)} in front";
    }

    private static string Kind(Emulator emulator) => emulator.IsShell ? "shell" : emulator.IsGameProgram && !emulator.IsSystemProgram ? "game" : emulator.IsSystemProgram ? "system app" : "application";

    /// <summary>Prefix of context.txt's internal resolution line.</summary>
    internal const string ResolutionPrefix = "gpu: internal resolution ";
    internal const string PresentationPrefix = "gpu: presentation ";

    /// <summary>Prefix of context.txt's line of the swapchains made (<see cref="Gpu.IGpuBackend.SwapchainLine"/>).</summary>
    internal const string SwapchainPrefix = "gpu: swapchain ";

    /// <summary>Prefix of context.txt's line of the last movie texture (<see cref="Gpu.IGpuBackend.MovieTextureLine"/>).</summary>
    internal const string MovieTexturePrefix = "gpu: movie texture ";

    /// <summary>context.txt's lines of this session's host fault data aborts (<see cref="Cpu.Native.HostFaultLedger"/>).</summary>
    internal const string HostFaultPrefix = "host-faults: ";

    /// <summary>context.txt's lines of how the previous session ended, when it did not exit in order
    /// (<see cref="NativeCrashRecord"/>).</summary>
    internal const string PreviousSessionPrefix = "previous-session: ";

    /// <summary>context.txt's lines of the hang cause (<see cref="Kernel.HangCause"/>): the verdict, then its details.</summary>
    internal const string HangPrefix = "hang: ";

    /// <summary>The hang cause as context.txt lines ("hang: <verdict>", "hang:   <detail>").</summary>
    internal static List<string> HangLines(Emulator emu)
    {
        var lines = new List<string>();
        try
        {
            foreach (string l in Kernel.HangCause.Lines(emu))
            {
                lines.Add(HangPrefix + (l.StartsWith(Kernel.HangCause.Prefix, StringComparison.Ordinal) ? l[Kernel.HangCause.Prefix.Length..] : l));
            }
        }
        catch (InvalidOperationException e)
        {
            lines.Add($"{HangPrefix}(thread list changed while reading: {e.Message})");
        }

        return lines;
    }

    /// <summary>context.txt's internal resolution line: "gpu: internal resolution 2x (1920x1088)", or "native (960x544)".</summary>
    internal static string ResolutionLine(float scale)
    {
        if (scale == 1f)
        {
            return ResolutionPrefix + "native (960x544)";
        }

        int width = (int)Math.Max(1, MathF.Round(960 * scale));
        int height = (int)Math.Max(1, MathF.Round(544 * scale));
        return ResolutionPrefix + string.Create(CultureInfo.InvariantCulture, $"{scale:0.##}x ({width}x{height})");
    }

    internal static string Name(Emulator emulator) => emulator.Title.Length > 0 ? $"{emulator.TitleId} '{emulator.Title}'" : emulator.TitleId.Length > 0 ? emulator.TitleId : $"process 0x{emulator.Pid:X}";

    /// <summary>Prefix of context.txt's console model line.</summary>
    internal const string ModelPrefix = "model: ";

    /// <summary>context.txt's console model line: the model the unit is (handheld or PS TV, the option "Modelo") and
    /// what changes on it (identity codes, controller ports, HDMI; on the PS TV, whether its own system files are
    /// installed).</summary>
    internal static string ModelLine(Emulator emu)
    {
        string model = ModelPrefix + Hle.ConsoleIdentity.DescribeModel(emu.Options.Model);
        return emu.Options.Model == Hle.ConsoleModel.PsTv ? $"{model}; {Firmware.ModelSystemFiles.Describe(emu.Options.FsRoot)}" : model;
    }

    /// <summary>context.txt's HDMI line (PS TV): the monitor, the resolution applied and what the system's
    /// sceAVConfigHdmiGetMonitorInfo answered (Hle/Modules/AvConfigBbmc.cs).</summary>
    internal static string HdmiLine(Emulator emu)
    {
        Hle.Modules.VshBridge? vsh = emu.Hle.Modules.OfType<Hle.Modules.VshBridge>().FirstOrDefault();
        return vsh?.AvcHdmiCaptureLine() ?? "hdmi: no SceAVConfig";
    }

    /// <summary>Prefix of context.txt's line of the last save state load's module check (<see cref="Emulator.StateModuleCheck"/>):
    /// refused or loaded, the preloads of this build the state did not have and the load unloaded, both module lists.</summary>
    public const string StateModuleCheckPrefix = "state load modules: ";

    /// <summary>Prefix of the line that says which save state the session comes from (<see cref="Emulator.StateOrigin"/>).</summary>
    public const string StateOriginPrefix = "session from save state: ";

    /// <summary>The line of context.txt and info.txt that says whether the session comes from a save state: its slot,
    /// the build and the moment that saved it, or "none".</summary>
    public static string StateOriginLine(Emulator emu) => StateOriginPrefix + (emu.StateOrigin ?? SaveState.StateOrigin.None);

    /// <summary>Prefix of context.txt's save state setup line.</summary>
    public const string StateSetupPrefix = "state setup: ";

    /// <summary>
    /// context.txt's line of what a save state of this moment is saved with: the build, the host system and
    /// architecture, the option "Enable Kernel Plugins" and the system's kernel process (its modules are console
    /// state: a load into a running game of another setup makes the kernel like the state's). With it, a state that
    /// does not load elsewhere is explained from the capture alone.
    /// </summary>
    public static string StateSetupLine(Emulator emu)
    {
        string host = OperatingSystem.IsAndroid() ? "android" : OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : OperatingSystem.IsLinux() ? "linux" : "other";
        string kernel = emu.Vita.KernelProcess is { } kernelProcess
            ? string.Create(CultureInfo.InvariantCulture, $"pid 0x{kernelProcess.Pid:X} with {kernelProcess.Kernel.Modules.Count} kernel modules")
            : "none (no kernel module loaded)";
        return StateSetupPrefix + $"VitaSharp {SaveState.SaveStateFile.EmulatorVersion}, host {host} {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}, "
            + $"kernel plugins {(emu.KernelPluginsEnabled ? "on" : "off")}, kernel process {kernel}";
    }

    /// <summary>context.txt's PERF window: the start section begins it, the stop section's line covers the recording.</summary>
    private static readonly Util.PerfWindow s_captureWindow = new();
    private static readonly GpuSubmitterThread.ReportWindow s_recorderWindow = new();

    /// <summary>The first words of the lines <see cref="HostThreadLines"/> picks.</summary>
    private static readonly string[] s_hostThreadPrefixes = ["PERF clock caps: ", "PERF measure keys: ", "PERF scene recorder ", "PERF clusters ", "PERF clocks ", "PERF core line: ", "PERF core wait: "];

    /// <summary>The lines of a section of context.txt that say which side of each key ran and how the threads got their
    /// cores: report.txt's "Host threads and keys".</summary>
    internal static List<string> HostThreadLines(List<string> section) =>
        section.FindAll(line => Array.Exists(s_hostThreadPrefixes, prefix => line.StartsWith(prefix, StringComparison.Ordinal)));

    /// <summary>context.txt: the screen, the processes and the audio (ports, the BGM port, decoders).</summary>
    public static string Describe(Emulator emu, string when)
    {
        VitaSystem vitaSystem = emu.Vita;
        var sb = new StringBuilder();
        sb.AppendLine($"[{when}]");
        sb.AppendLine($"where: {Where(emu)}");
        // the emulated console model and what differs on it (Hle/ConsoleIdentity.cs)
        sb.AppendLine(ModelLine(emu));
        sb.AppendLine(HdmiLine(emu));
        sb.AppendLine(Kernel.Scheduler.ModeLine());
        sb.AppendLine(Kernel.Scheduler.CoreLossLine());
        if (HostClockCaps.Current?.Describe() is { Length: > 0 } clockCaps)
        {
            sb.AppendLine(clockCaps);
        }

        if (HostLimitsInfo?.Invoke() is { Length: > 0 } hostLimits)
        {
            sb.AppendLine(hostLimits);
        }

        // waiting for the player, loading or busy (Input/InputWaitMonitor.cs): report.txt's "Screen state"
        sb.AppendLine($"screen: {Input.InputWaitMonitor.Describe()}");
        // the keyboard a game opens itself (Hle/Modules/Ime.Capture.cs): report.txt's "Screen state"
        sb.AppendLine(Hle.Modules.Ime.CaptureLine(vitaSystem.Processes));
        // whether SceNpBasic is initialised and the last error its friend and block lists returned (Hle/Modules/NpBasic.Lists.cs)
        if (Hle.Modules.NpSocial.BasicCaptureLine(emu) is { } npBasic)
        {
            sb.AppendLine(npBasic);
        }
        // what the system software is told about the account (Hle/Modules/Np.cs); never whose account, nor its id
        string accountState = Hle.PsnAccount.Current.SignedIn ? "yes" : "no (--psn=on turns it on)";
        sb.AppendLine($"PSN account: {accountState}; account id kept: {(Hle.Np.KeptAccountId.IsKept(emu.LocalPsn.Root) ? "yes" : "no")}");
        // the PSM license each PSM process looks for: unit account none/set, the name the console opens, the files there
        foreach (Emulator program in vitaSystem.Processes)
        {
            string? psmTitle = program.Hle.Modules.OfType<Hle.Modules.AppMgr>().FirstOrDefault()?.PsmTitleId ?? program.PsmLaunchTitleId;
            if (Hle.Modules.SystemServicesVsh.PsmLicenseCaptureLine(psmTitle, program.Options.FsRoot,
                    psmTitle != null ? Hle.Modules.SystemServicesVsh.RifNameKeyFor(program.Options.FsRoot) : null) is { } psmLicense)
            {
                sb.AppendLine(psmLicense);
            }
        }

        if (RearCameraInfo is { } rearCamera)
        {
            sb.AppendLine("rear camera: " + rearCamera());
        }
        // who holds whom (Kernel/HangCause.cs): report.txt's "Hang cause"
        foreach (string l in HangLines(emu))
        {
            sb.AppendLine(l);
        }

        // the libult objects the game's threads wait on (Hle/Modules/DebugPerf.UltWaits.cs): the kernel does not see them
        foreach (Emulator program in vitaSystem.Processes)
        {
            foreach (string l in Hle.Modules.DebugPerf.UltWaitLines(program))
            {
                sb.AppendLine(l);
            }

            // the fiber each thread runs (Hle/Modules/Fiber.Object.cs): its registers are that fiber's, not the thread's own
            foreach (string l in Hle.Modules.Fiber.CaptureLines(program))
            {
                sb.AppendLine(l);
            }
        }

        // where the time to the first frame went (Util/StartupMeter.cs): boot steps, the game's own start, GC
        if (Util.StartupMeter.Current.Split is { } split)
        {
            sb.AppendLine("boot: " + split);
        }

        // the same span by kind of work: the recording starts long after the line was logged, so it is kept here
        if (Util.BootPhases.LastLine is { } bootPhases)
        {
            sb.AppendLine(bootPhases);
        }

        if (HostInputInfo?.Invoke() is { } hostInput)
        {
            sb.AppendLine("input: " + hostInput);
        }

        // the window shows the app's boot picture in place of the guest's black frames (frames.png shows the frames)
        if (CurrentBootPictureLine() is { } bootPicture)
        {
            sb.AppendLine(bootPicture);
        }

        // where the data is (default, portable, chosen in the settings, --data), never the path itself
        sb.AppendLine(Storage.DataFolder.CaptureLine());
        // where the shader and code caches are (Android keeps them in the app's internal storage)
        sb.AppendLine(Storage.DataFolder.CacheLine());
        // whether the launcher keeps a RetroArch's game list, and how the last update went
        sb.AppendLine(RetroArch.RetroArchListKeeper.CaptureLine(Path.GetDirectoryName(Path.GetFullPath(emu.Options.FsRoot)) ?? ""));
        // the block devices exposed (Host/SdstorDevices.cs): an image per device, its size and partitions, never its path
        foreach (string l in Host.SdstorDevices.CaptureLines(emu.Host))
        {
            sb.AppendLine(l);
        }
        // the USB port (Host/UsbMtpHost.cs): cable, host on the other end, MTP session (Content Manager over USB)
        sb.AppendLine(Host.UsbMtpHost.CaptureLine(emu.Host.UsbHost));
        // the PS TV's USB host port (Host/UsbHostPort.cs): how many devices of each kind
        sb.AppendLine(Host.UsbHostPort.CaptureLine(emu.Host.UsbHostPort, emu.Options.Model));
        // the colour the program asked for each port's light bar, and whether the controller there has one
        sb.AppendLine(Host.ControllerLightBars.CaptureLine(emu));
        // the Vita's time zone and summer time against the host's (a clock an hour off is read from here)
        sb.AppendLine(Firmware.SystemTimeZone.ClockLine(Hle.Modules.AppUtil.SystemRegistry(emu)));
        // the firmware's modules this session knows, and whether they are the installed firmware's
        sb.AppendLine(Firmware.FirmwareLibraries.CaptureLine(emu.Options.FsRoot, emu.Options.Model));
        // the home screen's applied theme, then every installed one, official or custom (guest paths only)
        sb.AppendLine(Firmware.SystemTheme.CaptureLine(Hle.Modules.AppUtil.SystemRegistry(emu), emu.Options.FsRoot));
        foreach (string line in Firmware.SystemTheme.InstalledLines(emu.Options.FsRoot))
        {
            sb.AppendLine(line);
        }
        // why an installed theme is or is not in the Settings list
        foreach (string line in Firmware.SystemTheme.ListLines(emu.Options.FsRoot, vitaSystem.ShellDatabase))
        {
            sb.AppendLine(line);
        }
        // what the capture's save states were saved with (another computer loads them: rerun, --load-state)
        sb.AppendLine(StateSetupLine(emu));
        // which state the session's memory comes from: what is wrong only after a load is the state's, not this build's
        sb.AppendLine(StateOriginLine(emu));
        if (Cpu.StateWarmup.Line is { } stateLoad)
        {
            sb.AppendLine(stateLoad);
        }

        // how the last save state load compared the state's modules with this session's (a refused state is explained
        // from the capture alone, without the log)
        if (emu.StateModuleCheck is { } stateModules)
        {
            sb.AppendLine(StateModuleCheckPrefix + stateModules);
        }
        // the internal resolution (report.txt's "Where"): a picture problem may exist only at one scale
        sb.AppendLine(ResolutionLine(emu.Gpu.Backend?.InternalScale ?? 1f));
        // who turns the picture on a turned display: a slow or wrong picture may be the presentation's
        if (emu.Gpu.Backend?.PresentationLine is { } presentation)
        {
            sb.AppendLine(PresentationPrefix + presentation);
        }

        if (emu.Gpu.Backend?.SwapchainLine is { } swapchain)
        {
            sb.AppendLine(SwapchainPrefix + swapchain);
        }

        if (emu.Gpu.Backend?.MovieTextureLine is { } movieTexture)
        {
            sb.AppendLine(MovieTexturePrefix + movieTexture);
        }

        // how the previous session died, if it did (Util/NativeCrashRecord.cs): report.txt's "Previous session"
        foreach (string previous in NativeCrashRecord.PreviousSessionLines)
        {
            sb.AppendLine(PreviousSessionPrefix + previous);
        }
        // a fast fail of these mitigations ends the process with nothing in the log (Util/HostProcessMitigations.cs)
        if (HostProcessMitigations.Line() is { } mitigations)
        {
            sb.AppendLine(mitigations);
        }
        // earlier sessions of this host process still in memory (Util/SessionLifetime.cs): a leak grows every session
        sb.AppendLine(SessionLifetime.Line());
        // what full GCs leave on the managed heap and how it grows (Util/ManagedHeapGrowth.cs): a leak climbs
        sb.AppendLine(ManagedHeapGrowth.Line());
        Emulator fg = vitaSystem.Foreground ?? emu;
        foreach (Emulator p in vitaSystem.Processes)
        {
            string state = ReferenceEquals(p, fg) ? "in front" : p.Suspended ? "suspended (in the background)" : "running in the background";
            sb.AppendLine($"process: {Kind(p)} {Name(p)} pid 0x{p.Pid:X}: {state}");
            // what it takes of its budget's partitions: an allocation that fails shows which one ran out
            Hle.Modules.SysMem.MemoryUse use = Hle.Modules.SysMem.MemoryInUse(p);
            sb.AppendLine($"process memory: pid 0x{p.Pid:X}: main {use.Main >> 10} KB, common dialog {use.Dialog >> 10} KB, contiguous {use.Contiguous >> 10} KB, CDRAM {use.Cdram >> 10} KB");
        }
        sb.AppendLine(vitaSystem.Power.CaptureLine()); // a black picture with the programs running: the display is off
        sb.AppendLine(vitaSystem.VolumeCaptureLine()); // the level heard, the mute, the volume bar and standby
        sb.AppendLine(vitaSystem.Power.Menu.CaptureLine()); // the system's power menu (no shell): open, its choice
        sb.AppendLine(Package.MusicLibrary.Describe(emu.Options.FsRoot));
        foreach (string line in Package.MusicImport.Report())
        {
            sb.AppendLine(line);
        }

        // the videos, their import and how far each decoder got (a video that does not play)
        foreach (string line in Package.VideoLibrary.Describe(emu.Options.FsRoot).Concat(Package.VideoImport.Report()).Concat(Hle.Modules.Videodec.CaptureLines(vitaSystem)))
        {
            sb.AppendLine(line);
        }

        foreach (string l in AudioLines(emu))
        {
            sb.AppendLine(l);
        }

        // the motion sensors and the magnetometer (Hle/Modules/Motion.cs): live or at rest, field stability, driver readers
        sb.AppendLine(Hle.Modules.Sensors.ContextLine(emu));

        // the ad hoc medium and the game's ad hoc sockets (Hle/Modules/NetAdhoc.Lan.cs): instances heard, port, frames
        sb.AppendLine(Hle.Modules.NetAdhoc.ContextLine(emu));

        // the Content Manager's Wi-Fi connection to a PC (Hle/ContentManagerLink.cs): state, last operation and code
        sb.AppendLine(Hle.ContentManagerLink.ContextLine(Hle.NetConfig.Current.Real));

        // and the Wi-Fi state, as the shell (where libmtp runs) sees it
        Emulator mtpProcess = vitaSystem.Processes.FirstOrDefault(p => p.IsShell) ?? emu;
        if (mtpProcess.Hle.Modules.OfType<Hle.Modules.SystemServicesVsh>().FirstOrDefault() is { } wireless)
        {
            sb.AppendLine(wireless.ContentManagerConsoleLine());
        }

        // the Wi-Fi driver's callback slots: Settings and the shell wait for them when airplane mode changes
        sb.AppendLine(vitaSystem.Wlan.CallbackLine());

        // the used space the system software was given (Hle/DeviceCapacity.cs): a backup's size is that space
        sb.AppendLine(Hle.DeviceCapacity.SystemLine());

        // the syscon chip model (Kernel/SysconChip.cs): its state and the commands answered by the model and by the default
        sb.AppendLine(vitaSystem.Syscon.CaptureLine());

        // the CPU phase profile of every guest thread (report.txt's "CPU phases" compares the start and the stop)
        foreach (Kernel.GuestThread t in emu.Kernel.Threads.ToArray())
        {
            sb.AppendLine(t.Core.Phases.ContextLine());
        }

        // the storage model: each thread's read waits against the device time of the same reads (a wait far past the
        // device time is the host waking the thread late)
        foreach (string l in IoTiming.SummaryLines())
        {
            sb.AppendLine(l);
        }

        // the host threads' cores and moves (report.txt's "CPU placement" compares the start and the stop)
        if (HostCpuPlacement?.Invoke() is { } placement)
        {
            foreach (string l in placement)
            {
                sb.AppendLine(l);
            }
        }

        // the keys in effect, who recorded the scenes, the host threads' cores and waits, and the guest threads' waits
        // for an emulated core; at the stop the recorder's and the clusters' windows cover the recording
        sb.AppendLine(MeasureKeys.Line(emu.Gpu.Backend));
        foreach (string ahead in Cpu.AheadCounts.Lines())
        {
            sb.AppendLine(ahead);
        }

        if (s_recorderWindow.Line(System.Diagnostics.Stopwatch.GetTimestamp()) is { } recorder)
        {
            sb.AppendLine(recorder);
        }

        if (HostClusters.CaptureLine() is { } clusters)
        {
            sb.AppendLine(clusters);
        }

        if (HostClusters.ClocksLine(capture: true) is { } clocks)
        {
            sb.AppendLine(clocks);
        }

        sb.AppendLine(Scheduler.StarvedLine());
        sb.AppendLine(Scheduler.LongestWaitLine());

        // the guest clock's time left out for late threads (Util/GuestClock.Lag.cs)
        sb.AppendLine(GuestClock.LagLine());
        sb.AppendLine(VitaSharp.Core.Kernel.WorkClock.Line());
        // the GPU time and the machine's load: at the stop, over the recording (other programs loading the machine)
        sb.AppendLine(s_captureWindow.Line(Hle.Modules.Display.FramesPresented) ?? "PERF window: from here (the stop's line covers the recording)");
        // each process's scenes on the shared GPU (Gpu/GpuQueue.SceneTimes.cs): a process slow next to another one (the
        // shell's keyboard over an application) shows whether its scenes stay open, wait on the worker or wait for the GPU
        if (Gpu.GpuQueue.SceneTimesReport(emu, Hle.Modules.Display.FramesPresented) is { } sceneTimes)
        {
            sb.AppendLine(sceneTimes);
        }

        // the pace each process asks of the display (Hle/Modules/Display.Pace.cs): report.txt's "Display pace"
        foreach (string l in Hle.Modules.Display.PaceLines(emu))
        {
            sb.AppendLine(l);
        }


        // guards or host faults for data aborts: the guards cost generated code time on every thread
        sb.AppendLine(Cpu.Native.HostFaultAborts.ModeLine(emu.Vita.DataAbortHandlerRegistered));
        // the threads the fault handler resumed at another address (Cpu/Native/HostFaultLedger.cs): report.txt's "Host faults"
        foreach (string l in Cpu.Native.HostFaultLedger.Lines())
        {
            sb.AppendLine(HostFaultPrefix + l);
        }

        // why each process ended and who asked (Kernel/ProcessEndLedger.cs): report.txt's "Process ends"
        foreach (string l in emu.Vita.ProcessEnds.Lines())
        {
            sb.AppendLine(l);
        }

        // the applications asked for by name and what became of each (Kernel/AppLaunchLedger.cs): report.txt's
        // "Application requests"
        foreach (string l in emu.Vita.AppRequests.Lines())
        {
            sb.AppendLine(l);
        }

        // a licence dump the program printed was kept out of the log (Hle/GuestOutputRedactor.cs)
        if (emu.GuestOutput.CaptureLine() is { } redacted)
        {
            sb.AppendLine(redacted);
        }

        // the libraries with an HLE stand-in the program loaded (np_message, json, xml, g729): firmware module or HLE, and why
        if (emu.Hle.Modules.OfType<Hle.Modules.SystemMisc>().FirstOrDefault() is { } sysmodules)
        {
            foreach (string l in sysmodules.SysmoduleRouteLines())
            {
                sb.AppendLine(l);
            }
        }

        // the Near service: what the program asked, who answers and the code returned (Hle/Modules/Near.Client.cs)
        if (emu.Hle.Modules.OfType<Hle.Modules.NearUtil>().FirstOrDefault()?.CaptureLine() is { } near)
        {
            sb.AppendLine(near);
        }

        // the in-game store's last empty store check: type, code and *isEmpty (Hle/Modules/NpServices.cs)
        if (emu.Hle.Modules.OfType<Hle.Modules.NpCommerce2>().FirstOrDefault()?.EmptyStoreCheckCaptureLine() is { } store)
        {
            sb.AppendLine(store);
        }

        // CPU exceptions delivered to guest exception handlers (SceExcpmgr chain): kind, pc, handler, outcome
        foreach (string l in emu.Vita.CpuExceptions.Lines())
        {
            sb.AppendLine(l);
        }

        // a title that changed the VFP rounding mode, and from where (Kernel/RoundingModeNotice.cs)
        if (emu.Vita.RoundingMode.Line is { } roundingMode)
        {
            sb.AppendLine(roundingMode);
        }

        // the plugin hooks and their counters (report.txt's "Plugin hooks" compares the start and the stop)
        foreach (string l in Hle.Modules.PluginFramework.HookContextLines(emu))
        {
            sb.AppendLine(l);
        }

        // the codecs the guest asked for, supported or missing (Media/CodecUsage.cs): report.txt's "Codecs"
        foreach (string l in Media.CodecUsage.ContextLines())
        {
            sb.AppendLine(l);
        }

        // GXM transfers into a scene's colour/depth/stencil memory (Gpu/SurfaceTransfers.cs): report.txt's "Transfers
        // into surfaces", also when the capture has no GPU dump
        foreach (string l in Gpu.SurfaceTransfers.ContextLines())
        {
            sb.AppendLine(l);
        }

        foreach (string l in MemBlockLines(emu))
        {
            sb.AppendLine(l);
        }

        return sb.ToString();
    }

    /// <summary>The most memory block lines context.txt holds (a game has a few dozen blocks).</summary>
    private const int MaxMemBlockLines = 400;

    /// <summary>
    /// One line per memory block of every process (sysmem's blocks, user and kernel): its name, address, size and type,
    /// the block it mirrors (the same memory at another address) and whether its pages are mapped (ksceKernelUnmapMemBlock,
    /// a mirror whose source went, a block never mapped), so a capture shows a window like SceCompat's (cached, uncached
    /// and kernel views, the unmapped hole) without the log.
    /// </summary>
    public static List<string> MemBlockLines(Emulator emu)
    {
        var lines = new List<string>();
        var seen = new HashSet<int>();
        var blocks = new List<Hle.Modules.MemBlock>();
        foreach (Emulator process in emu.Vita.Processes)
        {
            foreach (Hle.Modules.MemBlock block in process.Kernel.Objects.All<Hle.Modules.MemBlock>())
            {
                if (seen.Add(block.Uid))
                {
                    blocks.Add(block);
                }
            }
        }

        blocks.Sort((a, b) => a.Address.CompareTo(b.Address));
        var byUid = new Dictionary<int, Hle.Modules.MemBlock>();
        foreach (Hle.Modules.MemBlock block in blocks)
        {
            byUid[block.Uid] = block;
        }

        foreach (Hle.Modules.MemBlock block in blocks)
        {
            if (lines.Count == MaxMemBlockLines)
            {
                lines.Add($"memblock: ... {blocks.Count - MaxMemBlockLines} more");
                break;
            }

            string mirror = "";
            if (block.MirrorOf != 0)
            {
                mirror = byUid.TryGetValue(block.MirrorOf, out Hle.Modules.MemBlock? source)
                    ? $" mirror of '{source.Name}' (uid 0x{source.Uid:X}, 0x{source.Address:X8})"
                    : $" mirror of uid 0x{block.MirrorOf:X} (gone)";
            }

            string mapped = block.IsUnmapped ? "never mapped" : block.MappingRemoved ? "unmapped" : "mapped";
            lines.Add(string.Create(CultureInfo.InvariantCulture,
                $"memblock: '{block.Name}' uid 0x{block.Uid:X} pid 0x{block.OwnerPid:X} 0x{block.Address:X8} size 0x{block.Size:X} type 0x{block.Type:X8}{mirror} {mapped}"));
        }

        return lines;
    }

    /// <summary>One line per audio port (open, or released while the capture ran), the BGM port and the decoders.</summary>
    public static List<string> AudioLines(Emulator emu)
    {
        VitaSystem vitaSystem = emu.Vita;
        var lines = new List<string>();
        // the host backend (rate, period, each stream's buffering and underruns): the phone's AAudio, OpenAL
        string device = AudioDiagnostics.DeviceInfo?.Invoke() ?? "";
        lines.Add(device.Length > 0 ? "audio: device " + device : "audio: device: none (the ports are paced by the clock)");
        List<AudioDiagnostics.PortStats> ports = AudioDiagnostics.AllPorts();
        foreach (AudioDiagnostics.PortStats p in ports)
        {
            if (p.ClosedAt > 0)
            {
                continue;
            }

            double since = AudioDiagnostics.SecondsSinceOutput(p);
            string activity = since < 0 ? "no output yet" : since < 0.5 ? "outputting now" : FormattableString.Invariant($"idle (last output {since:F1} s ago)");
            string muted = p.Type == 1 && p.Owner is { } o && vitaSystem.BgmMuted(o) ? ", muted: another application is in front" : "";
            lines.Add(FormattableString.Invariant($"audio: {p.Name} ({p.DumpName}.wav): {Role(p)}; opened by {(p.Owner is { } ow ? Name(ow) : "?")} thread '{p.OwnerThread}'; {p.Freq} Hz grain {p.Grain}; {activity}{muted}; {AudioDiagnostics.HostState(p)}"));
        }
        if (lines.Count == 1)
        {
            lines.Add("audio: no audio port open");
        }

        Emulator? holder = vitaSystem.BgmHolder(out int prio);
        lines.Add(holder == null ? "audio: BGM: no process (nothing to route it to)"
            : $"audio: BGM routed to {Name(holder)}{(holder.IsShell ? " (the shell's music player, SceShellMusicCore: the home screen / LiveArea music)" : "")}" +
              (prio == Kernel.VitaSystem.BgmNoPriority ? ", as the process in front (no BGM priority set)" : $", BGM priority 0x{prio:X}") +
              string.Concat(vitaSystem.Processes.Where(p => p.BgmPriority > 0).Select(p => $"; {Name(p)} priority 0x{p.BgmPriority:X}{(p.Suspended ? " (suspended: not counted)" : "")}")));
        if (vitaSystem.VoiceOwner != -1 || vitaSystem.SystemChatPid != -1)
        {
            lines.Add(FormattableString.Invariant($"audio: voice ports and microphone: pid 0x{vitaSystem.VoiceOwner:X}, system's chat pid 0x{vitaSystem.SystemChatPid:X}"));
        }

        foreach (string s in AudioDiagnostics.StreamLines())
        {
            lines.Add(s.StartsWith(' ') ? "audio:   " + s.TrimStart() : "audio: decoder/stream " + s);
        }

        return lines;
    }

    /// <summary>What a port is for, from its type and owner.</summary>
    public static string Role(AudioDiagnostics.PortStats p)
    {
        bool shell = p.Owner?.IsShell == true;
        bool system = shell || p.Owner?.IsSystemProgram == true; // the system software: run from vs0:
        return (p.Type, shell, system) switch
        {
            (1, true, _) => "background music (the shell's BGM)",
            (1, _, _) => "background music (BGM port)",
            (2, _, _) => "voice",
            (0, true, _) => "system sounds (the shell's UI sounds)",
            (0, false, true) => "system app sounds",
            (0, false, false) => "game sound",
            _ => "audio",
        };
    }

    /// <summary>"music playing on port N" vs "no continuous audio stream": from the capture's per-port WAVs, a port
    /// whose sound covers most of the recording is a continuous stream (music, ambience, a video's sound).</summary>
    public static string StreamVerdict(IReadOnlyList<(string File, double Seconds, double SoundSeconds)> ports, double recordedSeconds)
    {
        var cont = ports.Where(p => recordedSeconds > 0 && p.SoundSeconds >= 0.6 * recordedSeconds).ToList();
        if (cont.Count == 0)
        {
            return FormattableString.Invariant($"no continuous audio stream (music) during the recording: {(ports.Count == 0 ? "no port output anything" : string.Join(", ", ports.Select(p => FormattableString.Invariant($"{p.File} sounded {p.SoundSeconds:F1} s"))))} of {recordedSeconds:F1} s");
        }

        return string.Join("; ", cont.Select(p => FormattableString.Invariant($"continuous sound (music or a stream) on {p.File}: {p.SoundSeconds:F1} s of {recordedSeconds:F1} s")));
    }
}
