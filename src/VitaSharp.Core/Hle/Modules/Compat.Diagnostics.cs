using System.Globalization;
using VitaSharp.Core.Compat;
using VitaSharp.Core.Compat.Psp;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Hle.Modules;

/// <summary>The PSP compat core's state for the F8 capture (compat_core.txt): read from the capture's thread while the
/// core may run, so each value is a recent sample, not a consistent snapshot.</summary>
public sealed partial class Compat
{
    /// <summary>The file the capture writes.</summary>
    public const string DiagnosticsFileName = "compat_core.txt";

    /// <summary>The state lines: SceCompat's status, the PSP kernel chosen and how far its boot went, the reimplemented kernel when it is the one in use (its modules and the calls nothing answers), the pcff table, the open boot's pcff and btcnf stages (and the chosen mode), the Allegrex (PC, Status, Cause, halted, instructions, IL
    /// regions), the runner's cycles and time, the PSP interrupt lines, the mailbox, the GE, the LCD DMA, the last
    /// suspend and KIRK.</summary>
    public IReadOnlyList<string> DiagnosticLines()
    {
        CultureInfo inv = CultureInfo.InvariantCulture;
        List<string> lines =
        [
            string.Create(inv, $"SceCompat status {_status} (0 after InitEx, 2 running, 1 stopped); window 0x{_window:X8}"),
        ];
        lines.Add(_kernelChoice.DiagnosticLine());
        lines.Add(BootProgressLine());
        if (_reimplementedKernel is { } kernel)
        {
            lines.AddRange(kernel.DiagnosticLines());
        }

        lines.Add(_kernelDecrypt);
        PcffPackage pcff = _pcff;
        lines.AddRange(pcff.DiagnosticLines());
        lines.Add("boot: open " + pcff.BootStage());
        PspBootConfig btcnf = _btcnf;
        BtcnfSelection selection = _btcnfSelection ?? btcnf.Select(0);
        lines.Add("boot: open " + btcnf.BootStage(selection));
        if (selection.Mode != null)
        {
            lines.Add(PspBootConfig.DiagnosticLine(selection));
        }

        ICompatCore? core = _core;
        if (core == null)
        {
            lines.Add("core: not taken (InitEx did not load the firmware, or no core)");
        }
        else if (core is AllegrexCompatCore allegrex)
        {
            VitaSharp.Core.Compat.Allegrex.AllegrexCore cpu = allegrex.Core;
            lines.Add(string.Create(inv, $"allegrex: pc 0x{cpu.Pc:X8} status 0x{cpu.Status:X8} cause 0x{cpu.Cause:X8} halted {cpu.Halted} stopped {cpu.Stopped} instructions {cpu.ExecutedInstructions} il-regions {cpu.CompiledBlocks}"));
            long executed = Math.Max(1, cpu.ExecutedInstructions);
            lines.Add(string.Create(inv, $"il tier: {(VitaSharp.Core.Compat.Allegrex.AllegrexCore.IlTierSupported ? "on" : "not supported (Native AOT)")}, instructions in compiled code {cpu.IlInstructions} ({100.0 * cpu.IlInstructions / executed:F1}%), hot blocks not compiled {cpu.IlRejectedBlocks}, first blockers: {cpu.IlBlockerSummary(6)}; handed to the interpreter inside compiled code {cpu.IlInterpretedInstructions}: {cpu.IlInterpretedSummary(6)}; vfpu vectors done lane by lane {cpu.VfpuLaneByLaneInstructions}, regions left at entry for vfpu prefixes {cpu.IlVfpuPrefixExits}"));
        }
        else
        {
            lines.Add("core: " + core.GetType().Name + (core.Halted ? " (halted)" : ""));
        }

        CompatCoreRunner? runner = _runner;
        if (runner != null)
        {
            lines.Add(string.Create(inv, $"runner: cycles {runner.Cycles} core time {runner.CoreTimeNs / 1_000_000.0:F3} ms{(runner.Failure != null ? " failure: " + runner.Failure.Message : "")}"));
        }

        PspInterruptController interrupts = _hardware.Interrupts;
        lines.Add(string.Create(inv, $"psp interrupts: pending 0x{interrupts.Pending:X16} enabled 0x{interrupts.Enabled:X16} output (IP2) {interrupts.Output}"));
        lines.Add(string.Create(inv, $"mailbox: pending for the core 0x{_mailbox.PspPending:X8}, for the ARM 0x{_mailbox.ArmPending:X8}"));
        if (_hardware.Ge != null)
        {
            lines.Add(string.Create(inv, $"ge: running {_hardware.Ge.Running} vertex 0x{_hardware.Ge.VertexAddress:X8} index 0x{_hardware.Ge.IndexAddress:X8}"));
        }

        lines.Add(string.Create(inv, $"lcd dma: running {_lcdDma.Running} frames {_lcdDma.Frames} ended by a suspend {_lcdDma.FramesEnded}"));
        lines.Add(string.Create(inv, $"suspend: notices {_suspendNotices}, last: {_lastSuspend}; resume token 0x{_suspendToken:X8}; semaphores suspend {_suspendSema} resume {_resumeSema}"));
        if (_hardware.Kirk != null)
        {
            PspKirk kirk = _hardware.Kirk;
            lines.Add(string.Create(inv, $"kirk: commands {kirk.Commands} last command 0x{kirk.Read32(PspKirk.CommandRegister):X2} result 0x{kirk.Read32(PspKirk.ResultRegister):X} keys {kirk.Keys.Count}"));
        }

        return lines;
    }

    /// <summary>How far ScePspemu's boot of the core went: the kernel source and what each call answered.</summary>
    string BootProgressLine()
    {
        return $"psp boot: kernel {PspKernelChoice.SourceName(_kernelChoice.Source)}, InitEx {BootStep(_initResult)}, Start {BootStep(_startResult)}, handshake {BootStep(_handshakeResult)}";
    }

    static string BootStep(int? result)
    {
        return result switch
        {
            null => "not called",
            0 => "ok",
            _ => string.Create(CultureInfo.InvariantCulture, $"0x{result.Value:X8}"),
        };
    }

    void LogBootProgress()
    {
        Log.Info($"SceCompat: {BootProgressLine()}");
    }
}
