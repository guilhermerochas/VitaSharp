using System.Globalization;
using System.IO.Hashing;
using System.Text;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Capture;

/// <summary>
/// Offline analysis of a session capture (<c>vitasharp-perf capture DIR</c>, and automatically at the end of every
/// recording): black frames and black screens, one-frame flashes (whole picture or a part of it), repeated and
/// out-of-order presents, stalls with their cause, audio gaps and clicks. Every finding is lined up with the GPU dump
/// (which dump frame shows it, or that it happened in the pre-roll, before the dump) and with the input the guest read
/// just before. Writes report.txt and, under findings/, a strip of the frames around each finding.
/// </summary>
public static class CaptureAnalyzer
{
    /// <summary>One finding: its kind ("flash", "black-flash", "stall"...), the index of its frame in the frames given,
    /// how many frames it spans and the report's text. <see cref="Present"/> is the frame's renderer present number;
    /// <see cref="Cell"/> the cell of the 4x4 grid a part-picture flash is in (0-15, row by row), -1 for the whole
    /// picture, -2 when the kind has no place in the picture.</summary>
    public sealed record Finding(string Kind, int Index, int Count, string Detail)
    {
        public long Present { get; init; }
        public int Cell { get; init; } = -2;
        /// <summary>A finding the report marks "(info)": not a problem by itself.</summary>
        public bool Info => Detail.StartsWith("(info)", StringComparison.Ordinal);
    }

    /// <summary>The report's line on frames.tsv: how many frames the GPU dump holds and how many presented pictures
    /// have their hash in frames.tsv (and of those, how many are frames of the dump, the ones a replay can redo).</summary>
    internal static string PresentedHashesLine(IReadOnlyDictionary<long, int> dumpPresents, IReadOnlyList<FrameHash.Row> presented)
    {
        int inDump = 0;
        foreach (FrameHash.Row row in presented)
        {
            if (dumpPresents.ContainsKey(row.Present))
            {
                inDump++;
            }
        }

        return $"gpu dump frames: {dumpPresents.Count}, presented hashes in {FrameHash.FileName} (xxh3 per present: {presented.Count} pictures, {inDump} of them frames of the dump)";
    }

    internal sealed class FrameStat
    {
        public FramesFile.Frame F = null!;
        public double Luma, Dark;
        public ulong Hash;
        public byte[]? Thumb; // 96x54 RGBA
    }

    internal const int TW = VulkanThumbW, TH = VulkanThumbH;
    private const int VulkanThumbW = 96, VulkanThumbH = 54;

    /// <param name="progress">fraction done (0-1) while it runs (the "saving NN%" badge)</param>
    /// <param name="cancel">stops it (OperationCanceledException): the window closes while a recording is saved</param>
    /// <param name="expectedFrames">frames in frames.vsfr when known (progress)</param>
    public static string Analyze(string dir, bool quiet = false, double threshold = 6, Action<double>? progress = null,
        CancellationToken cancel = default, int expectedFrames = 0)
    {
        dir = Path.GetFullPath(dir);
        string framesPath = Path.Combine(dir, "frames.vsfr");
        Dictionary<string, string> session = ReadSession(Path.Combine(dir, "session.txt"));
        long startNs = long.TryParse(session.GetValueOrDefault("start-ns"), out long sn) ? sn : 0;
        var sb = new StringBuilder();
        sb.AppendLine($"VitaSharp capture report: {Path.GetFileName(dir)}");
        sb.AppendLine($"title: {session.GetValueOrDefault("title-id", "?")} {session.GetValueOrDefault("title", "")}");
        if (session.GetValueOrDefault("recorded") is { } rec)
        {
            sb.AppendLine($"recorded: {rec}");
        }

        // a capture closed after its process died: how it ended comes first
        List<string> crashLines = CrashSection(dir);
        if (crashLines.Count > 0)
        {
            sb.AppendLine();
            foreach (string l in crashLines)
            {
                sb.AppendLine(l);
            }

            sb.AppendLine();
        }

#if VITASHARP_DEVELOPER
        // developer builds: a capture that started by itself (Util/Developer/AutoCapture.cs) says why
        foreach (InputEvent mark in ReadInput(dir))
        {
            if (mark.Kind == "mark" && mark.Data.StartsWith("start auto: ", StringComparison.Ordinal))
            {
                sb.AppendLine("auto capture: " + mark.Data["start auto: ".Length..]);
            }
        }
#endif

        var findings = new List<Finding>();
        var stats = new List<FrameStat>();
        (byte[] Rgba, int W, int H)? lastPicture = null;
        // the contact sheet: SheetCells frames spread over the recording, picked by index from the frame count
        int total = CountFrames(dir, expectedFrames);
        HashSet<int> sheetAt = SheetIndices(total, SheetCells);
        var sheet = new SortedDictionary<int, byte[]>();
        // the hash of every presented picture (frames.tsv): a replay of the GPU dump on another build is set against
        // what the player saw (framecorpus' as_recorded column)
        var presentedHashes = new List<FrameHash.Row>();
        if (File.Exists(framesPath))
        {
            foreach ((FramesFile.Frame? f, (byte[] Rgba, int W, int H)? pic) in FramesFile.ReadAll(framesPath))
            {
                cancel.ThrowIfCancellationRequested();
                if (expectedFrames > 0 && (stats.Count & 63) == 0)
                {
                    progress?.Invoke(0.6 * Math.Min(1.0, stats.Count / (double)expectedFrames));
                }

                var st = new FrameStat { F = f };
                if (pic is { } pv)
                {
                    (byte[]? px, int w, int h) = pv;
                    lastPicture = pv;
                    st.Hash = XxHash64.HashToUInt64(px);
                    presentedHashes.Add(new FrameHash.Row(f.Info.Present, f.Info.Flip, f.PreRoll, w, h, FrameHash.Of(px, w, h)));
                    (st.Luma, st.Dark) = Brightness(px);
                    st.Thumb = Downscale(px, w, h, TW, TH);
                    if (sheetAt.Contains(stats.Count))
                    {
                        sheet[stats.Count] = Downscale(px, w, h, SheetW, SheetH);
                    }
                }
                stats.Add(st);
            }
            FindFrames(stats, findings, threshold, ReadInput(dir));
            if (stats.Count > 0)
            {
                FindBootPicture(ContextSection(dir, stop: true), ContextSection(dir, stop: false), stats.Count, stats[0].F.Info.Present, findings);
            }
            if (presentedHashes.Count > 0)
            {
                FrameHash.Write(Path.Combine(dir, FrameHash.FileName), presentedHashes);
            }
        }
        else
        {
            sb.AppendLine("no frames.vsfr: no presented frames in this capture");
        }

        // the GPU dump's presents
        var dumpPresents = new Dictionary<long, int>();
        GpuDumpHeader? dumpSummary = null;
        string dumpPath = Path.Combine(dir, "gpu" + GpuDumpFormat.Extension);
        if (File.Exists(dumpPath))
        {
            try
            {
                var fs = new FileStream(dumpPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
                using var r = new GpuDumpReader(fs);
                double len = Math.Max(1, fs.Length);
                int k = 0;
                while (r.Next())
                {
                    if (r.Kind == GpuDumpRecord.Present)
                    {
                        dumpPresents[r.PresentInfo.Present] = ++k;
                        cancel.ThrowIfCancellationRequested();
                        if ((k & 15) == 0)
                        {
                            progress?.Invoke(0.6 + 0.3 * Math.Min(1.0, fs.Position / len));
                        }
                    }
                }
                dumpSummary = r.Summary;
            }
            catch (Exception e) when (e is IOException or InvalidDataException or EndOfStreamException)
            {
                sb.AppendLine($"GPU dump unreadable past frame {dumpPresents.Count}: {e.Message}");
            }
        }

        List<InputEvent> input = ReadInput(dir);


        // overview
        if (stats.Count > 0)
        {
            var live = stats.Where(s => !s.F.PreRoll).ToList();
            int pre = stats.Count - live.Count;
            var iv = stats.Skip(1).Select((s, i) => (s.F.Info.PresentNs - stats[i].F.Info.PresentNs) / 1e6).Where(v => v > 0).OrderBy(v => v).ToList();
            double med = iv.Count > 0 ? iv[iv.Count / 2] : 0;
            int restarts = stats.Skip(1).Select((s, i) => s.F.Info.Present < stats[i].F.Info.Present ? 1 : 0).Sum();
            double span = (stats[^1].F.Info.PresentNs - stats[0].F.Info.PresentNs) / 1e9;
            sb.AppendLine(FormattableString.Invariant($"frames: {stats.Count} presented ({pre} in the pre-roll, before the recording start), {span:F1} s, median interval {med:F1} ms ({(med > 0 ? 1000 / med : 0):F1} fps), presents {stats[0].F.Info.Present}-{stats[^1].F.Info.Present}{(restarts > 0 ? $" (the renderer restarted {restarts} times: LoadExec or state loads; present numbers count again from 1)" : "")}, flips {stats[0].F.Info.Flip}-{stats[^1].F.Info.Flip}"));
            sb.AppendLine(dumpPresents.Count > 0
                ? $"GPU dump: {dumpPresents.Count} frames, presents {dumpPresents.Keys.Min()}-{dumpPresents.Keys.Max()}"
                : "GPU dump: none");
            if (presentedHashes.Count > 0)
            {
                sb.AppendLine(PresentedHashesLine(dumpPresents, presentedHashes));
            }
            if (dumpPresents.Count > 0 && DumpCostNote(dumpSummary, med) is { } costNote)
            {
                sb.AppendLine(costNote);
            }
            sb.AppendLine($"input: {input.Count(e => e.Kind == "pad")} pad, {input.Count(e => e.Kind == "touch")} touch, {input.Count(e => e.Kind == "motion")} motion, {input.Count(e => e.Kind == "rng")} random, {input.Count(e => e.Kind == "key")} hotkey events, {input.Count(e => e.Kind == SessionCapture.HostKeyKind)} host key events");
            sb.AppendLine(FpsLine(stats));
        }
        else
        {
            // said, not left out: a recording in which the screen never changed (a program waiting for input over a
            // framebuffer it drew once) read as a capture whose frames line was lost
            sb.AppendLine("frames: 0 presented (the screen did not change during the recording: no flip and no change in the memory of the framebuffer shown)");
            sb.AppendLine(dumpPresents.Count > 0 ? $"GPU dump: {dumpPresents.Count} frames" : "GPU dump: none");
            sb.AppendLine($"input: {input.Count(e => e.Kind == "pad")} pad, {input.Count(e => e.Kind == "touch")} touch, {input.Count(e => e.Kind == "motion")} motion, {input.Count(e => e.Kind == "rng")} random, {input.Count(e => e.Kind == "key")} hotkey events, {input.Count(e => e.Kind == SessionCapture.HostKeyKind)} host key events");
        }

        // a lost GPU device ends what the game shows: said first, with where it happened (a capture saved by itself at
        // the failure, SessionCapture.SaveOnFailure, said nothing of why it was saved)
        foreach (string l in GpuFailureLines(dir))
        {
            sb.AppendLine(l);
        }
        // the colour targets the GPU dump starts with that hold one value (rendered before the recording, VulkanRenderer.GpuDump.cs)
        foreach (string l in DumpTargetContentLines(dir))
        {
            sb.AppendLine(l);
        }

        // a title the system could not start during the session (the shell's launch, a LoadExec): which step of the
        // launch stopped it and why, before the player wonders why it closed or never opened
        foreach (string l in LaunchFailureLines(dir))
        {
            sb.AppendLine(l);
        }

        // where the player is, what the screen showed, what they did just before
        sb.AppendLine();
        foreach (string l in ContextLines(dir, input, startNs, stats, sheet))
        {
            sb.AppendLine(l);
        }

        // the player's marks of the problem (Shift+F8 / the pause menu), each with a save state of that moment
        foreach (InputEvent mark in input.Where(e => e.Kind == "mark" && e.Data.StartsWith("bug ", StringComparison.Ordinal)))
        {
            string[] words = mark.Data.Split(' ');
            string name = words.Length > 1 ? CaptureStates.Mark(int.TryParse(words[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ? n : 0) : "mark0";
            bool hasState = CaptureStates.IsValid(name) && File.Exists(Path.Combine(dir, CaptureStates.FileName(name)));
            sb.AppendLine(FormattableString.Invariant($"marked by the player at {(mark.Ns - startNs) / 1e9:+0.000;-0.000} s (guest frame {mark.Flip}){(hasState ? $": {CaptureStates.FileName(name)}, re-run from it with rerun --from={name}" : ": no save state")}"));
        }

        // the [hitch] lines of the recording (Util/FrameLedger.cs): what the host did in each long present interval
        foreach (string l in HitchLines(dir))
        {
            sb.AppendLine(l);
        }

        // where the GPU time goes: per surface (VulkanRenderer.PassTime.cs) and why renderings ended mid-scene
        foreach (string l in GpuTimeLines(dir))
        {
            sb.AppendLine(l);
        }

        // primitives before/after clipping and fragments per scene (VulkanRenderer.ClipStats.cs): fully clipped draws
        foreach (string l in ClipLines(dir))
        {
            sb.AppendLine(l);
        }

        // the z/w range of the vertices of the draws whose vertex program had a fully clipped draw (VulkanRenderer.ClipZw.cs)
        foreach (string l in ClipZwLines(dir))
        {
            sb.AppendLine(l);
        }

        sb.AppendLine();
        sb.AppendLine($"Findings ({findings.Count}):");
        if (findings.Count == 0)
        {
            sb.AppendLine("  none in the presented frames");
        }

        string findDir = Path.Combine(dir, "findings");
        if (Directory.Exists(findDir))
        {
            foreach (string old in Directory.GetFiles(findDir, "*.png"))
            {
                File.Delete(old);
            }
        }

        var strips = new List<(Finding F, string Path)>();
        foreach (Finding? f in findings.OrderBy(f => f.Index))
        {
            FrameStat frameStat = stats[f.Index];
            PresentInfo presentInfo = frameStat.F.Info;
            double atS = (presentInfo.PresentNs - startNs) / 1e9;
            // present numbers restart with a new renderer (LoadExec, state load): pre-roll frames never match the dump
            string where = !frameStat.F.PreRoll && dumpPresents.TryGetValue(presentInfo.Present, out int dk) ? $"GPU dump frame {dk} (replay-gpu --frame={dk})"
                : frameStat.F.PreRoll ? "pre-roll, before the GPU dump: re-run from state_preroll.vss to reproduce it"
                : dumpPresents.Count > 0 && presentInfo.Present > dumpPresents.Keys.Max() ? "after the GPU dump ended"
                : "not in the GPU dump";
            sb.AppendLine(FormattableString.Invariant($"  [{f.Kind}] present {presentInfo.Present} flip {presentInfo.Flip} at {atS:+0.000;-0.000} s{(f.Count > 1 ? $", {f.Count} frames" : "")}: {f.Detail}"));
            sb.AppendLine($"      {where}");
            if (f.Kind == "stall" && f.Index > 0)
            {
                long a = stats[f.Index - 1].F.Info.PresentNs;
                var during = input.Where(e => e.Kind is "mark" or "key" && e.Ns > a - 150_000_000 && e.Ns <= presentInfo.PresentNs).Select(e => $"{e.Kind} {e.Data}").ToList();
                if (during.Count > 0)
                {
                    sb.AppendLine($"      during: {string.Join(", ", during)} (an emulator action, not the game)");
                }
            }
            if (NearInput(input, presentInfo.PresentNs) is { } ni)
            {
                sb.AppendLine($"      input: {ni}");
            }

            if (frameStat.Thumb != null && strips.Count < 40)
            {
                strips.Add((f, Path.Combine(findDir, $"{f.Kind}_p{presentInfo.Present}.png")));
            }
        }

        if (strips.Count > 0)
        {
            Directory.CreateDirectory(findDir);
            progress?.Invoke(0.9);
            WriteStrips(framesPath, strips, cancel);
        }

        // audio
        string audioDir = Path.Combine(dir, "audio");
        List<string> wavs = Directory.Exists(audioDir) ? Directory.GetFiles(audioDir, "*.wav").OrderBy(x => x).ToList() : new List<string>();
        if (File.Exists(Path.Combine(dir, "audio_mix.wav")))
        {
            wavs.Insert(0, Path.Combine(dir, "audio_mix.wav"));
        }

        sb.AppendLine();
        sb.AppendLine($"Audio ({wavs.Count} files):");
        Dictionary<string, string> owners = PortOwners(dir);
        var portSound = new List<(string File, double Seconds, double SoundSeconds)>();
        foreach (string? w in wavs.Take(64))
        {
            try
            {
                CaptureAudio.Check c = CaptureAudio.Analyze(w);
                string name = Path.GetFileName(w);
                bool port = name.Contains("_port", StringComparison.Ordinal) && !name.Contains("ngs_voice", StringComparison.Ordinal);
                if (port)
                {
                    portSound.Add((c.File, c.Seconds, c.SoundSeconds));
                }

                sb.Append(FormattableString.Invariant($"  {c.File}: {c.Seconds:F1} s at {c.Rate} Hz, sound {c.SoundSeconds:F1} s, peak {c.PeakDb:F1} dBFS, rms {c.RmsDb:F1} dBFS"));
                if (owners.FirstOrDefault(o => name.Contains("_" + o.Key + "_", StringComparison.Ordinal)).Value is { } who)
                {
                    sb.Append($" [{who}]");
                }

                if (c.ClippedPct > 0.01)
                {
                    sb.Append(FormattableString.Invariant($", CLIPPED {c.ClippedPct:F2}%"));
                }

                if (c.Gaps > 0)
                {
                    sb.Append(FormattableString.Invariant($", {c.Gaps} silent gaps inside the sound (longest {c.LongestGapMs:F0} ms; at {string.Join(" ", c.GapTimesS.Take(8).Select(t => t.ToString("F2", CultureInfo.InvariantCulture)))} s)"));
                }

                if (c.Clicks > 0)
                {
                    sb.Append(FormattableString.Invariant($", {c.Clicks} clicks (at {string.Join(" ", c.ClickTimesS.Take(8).Select(t => t.ToString("F2", CultureInfo.InvariantCulture)))} s)"));
                }

                if (c.RmsDb < -90)
                {
                    sb.Append(", SILENT");
                }

                sb.AppendLine();
            }
            catch (Exception e) when (e is IOException or InvalidDataException)
            {
                sb.AppendLine($"  {Path.GetFileName(w)}: {e.Message}");
            }
        }
        // session.txt is written after the analysis of a new recording: the frames' span then gives the length
        double recorded = ParseSeconds(session.GetValueOrDefault("recorded"));
        if (recorded <= 0 && stats.Count > 1)
        {
            recorded = (stats[^1].F.Info.PresentNs - stats[0].F.Info.PresentNs) / 1e9;
        }

        sb.AppendLine("  " + CaptureContext.StreamVerdict(portSound, recorded));
        List<string> ctxStop = ContextSection(dir, stop: true);
        if (ctxStop.Count > 0)
        {
            sb.AppendLine("  at the stop of the recording (context.txt):");
        }

        foreach (string? l in ctxStop.Where(l => l.StartsWith("audio: ", StringComparison.Ordinal)))
        {
            sb.AppendLine("    " + l["audio: ".Length..]);
        }

        List<string> previousLines = PreviousSessionSection(ctxStop.Count > 0 ? ctxStop : ContextSection(dir, stop: false));
        if (previousLines.Count > 0)
        {
            sb.AppendLine();
            foreach (string l in previousLines)
            {
                sb.AppendLine(l);
            }
        }

        List<string> faultLines = HostFaultSection(ctxStop);
        if (faultLines.Count > 0)
        {
            sb.AppendLine();
            foreach (string l in faultLines)
            {
                sb.AppendLine(l);
            }
        }

        List<string> endLines = ProcessEndsSection(ctxStop);
        if (endLines.Count > 0)
        {
            sb.AppendLine();
            foreach (string l in endLines)
            {
                sb.AppendLine(l);
            }
        }

        List<string> paceLines = DisplayPaceSection(ctxStop);
        if (paceLines.Count > 0)
        {
            sb.AppendLine();
            foreach (string l in paceLines)
            {
                sb.AppendLine(l);
            }
        }

        List<string> hangLines = HangCauseSection(dir, ctxStop);
        if (hangLines.Count > 0)
        {
            sb.AppendLine();
            foreach (string l in hangLines)
            {
                sb.AppendLine(l);
            }
        }

        List<string> screenLines = ScreenStateSection(dir, ctxStop);
        // the text on the last frame (what the screen says: "SECURITY SCAN", "Press X"): Capture/ScreenText.cs
        if (lastPicture is { } last && !cancel.IsCancellationRequested)
        {
            screenLines.Add("");
            screenLines.AddRange(ScreenTextSection(last.Rgba, last.W, last.H));
        }

        if (screenLines.Count > 0)
        {
            sb.AppendLine();
            foreach (string l in screenLines)
            {
                sb.AppendLine(l);
            }
        }

        List<string> phaseLines = CpuPhasesSection(dir, ContextSection(dir, stop: false), ctxStop);
        if (phaseLines.Count > 0)
        {
            sb.AppendLine();
            foreach (string l in phaseLines)
            {
                sb.AppendLine(l);
            }
        }

        List<string> hostThreadLines = CaptureContext.HostThreadLines(ctxStop);
        if (hostThreadLines.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Host threads and keys at the stop (the state in effect; scene recorder and clusters over the recording):");
            foreach (string l in hostThreadLines)
            {
                sb.AppendLine("  " + l);
            }
        }

        List<string> placementLines = CpuPlacementReport.Section(ContextSection(dir, stop: false), ctxStop);
        if (placementLines.Count > 0)
        {
            sb.AppendLine();
            foreach (string l in placementLines)
            {
                sb.AppendLine(l);
            }
        }

        List<string> fileLines = CaptureFileRecorder.ReportSection(dir);
        if (fileLines.Count > 0)
        {
            sb.AppendLine();
            foreach (string l in fileLines)
            {
                sb.AppendLine(l);
            }
        }

        List<string> shaderLines = Gxm.Shader.ShaderCorpusTable.ReportSection(Path.Combine(dir, SessionCapture.ShadersFile));
        if (shaderLines.Count > 0)
        {
            sb.AppendLine();
            foreach (string l in shaderLines)
            {
                sb.AppendLine(l);
            }
        }

        List<string> codecLines = VitaSharp.Core.Media.CodecUsage.ReportSection(ContextSection(dir, stop: false), ctxStop);
        if (codecLines.Count > 0)
        {
            sb.AppendLine();
            foreach (string l in codecLines)
            {
                sb.AppendLine(l);
            }
        }

        List<string> transferLines = Gpu.SurfaceTransfers.ReportSection(ContextSection(dir, stop: false), ctxStop);
        if (transferLines.Count > 0)
        {
            sb.AppendLine();
            foreach (string l in transferLines)
            {
                sb.AppendLine(l);
            }
        }

        List<string> hooks = VitaSharp.Core.Hle.Modules.PluginHookStats.ReportSection(ContextSection(dir, stop: false), ctxStop);
        if (hooks.Count > 0)
        {
            sb.AppendLine();
            foreach (string l in hooks)
            {
                sb.AppendLine(l);
            }
        }

        List<string> jitBlocks = Cpu.JitBlockProfile.ReportSection(dir);
        if (jitBlocks.Count > 0)
        {
            sb.AppendLine();
            foreach (string l in jitBlocks)
            {
                sb.AppendLine(l);
            }
        }

        sb.AppendLine();
        sb.AppendLine("Re-run (desktop, headless): VitaSharp.Desktop rerun \"" + dir + "\"" +
                      (File.Exists(Path.Combine(dir, "state_preroll.vss")) ? "   (--from=start to begin at the recording start instead of the pre-roll)" : ""));
        if (File.Exists(dumpPath))
        {
            sb.AppendLine($"GPU replay: VitaSharp.Desktop replay-gpu \"{dumpPath}\"");
        }

        string text = sb.ToString();
        File.WriteAllText(Path.Combine(dir, "report.txt"), text);
        if (!quiet)
        {
            Console.Write(text);
        }

        return text;
    }

    /// <summary>
    /// A re-run against the capture it re-ran: each original frame from the re-run's start on is paired with the
    /// re-run frame presented closest to the same guest time, and the pictures compared (mean channel difference of
    /// 96x54 thumbnails). Writes compare.txt into the re-run folder and returns its summary line.
    /// </summary>
    public static string Compare(string original, string rerun, double threshold = 6, long? rerunFirstFlip = null)
    {
        // A capture recorded without the frames stream ("Gravar tudo" with pictures off, an input-only capture)
        // has nothing to compare against: say so instead of throwing, so the re-run still ends and prints its summary.
        if (!File.Exists(Path.Combine(original, "frames.vsfr")))
        {
            return "compare: skipped, the original capture has no frames.vsfr (no recorded frames)";
        }

        if (!File.Exists(Path.Combine(rerun, "frames.vsfr")))
        {
            return "compare: skipped, the re-run recorded no frames.vsfr";
        }

        // every presented frame (a frame without a picture still says which guest frame it was)
        static List<(long Us, long Present, long Flip, byte[]? T)> Load(string dir) =>
            FramesFile.ReadAll(Path.Combine(dir, "frames.vsfr"))
                .Where(x => x.Frame.Info.Flip >= 0)
                .Select(x => (x.Frame.Info.GuestUs, x.Frame.Info.Present, x.Frame.Info.Flip,
                    x.Picture is { } picture ? Downscale(picture.Rgba, picture.W, picture.H, TW, TH) : null))
                .ToList();
        List<(long Us, long Present, long Flip, byte[]? T)> a = Load(original);
        List<(long Us, long Present, long Flip, byte[]? T)> b = Load(rerun);
        var sb = new StringBuilder("# originalPresent rerunPresent guestTimeS dtMs diff\n");
        if (a.Count(f => f.T != null) == 0 || b.Count(f => f.T != null) == 0)
        {
            return "compare: no frames";
        }

        // The re-run hands each input change to the same read of the guest as the recording (IGuestReadInput), so its
        // k-th frame from the state is the recording's k-th: frames are paired by guest frame from the state. Paired by
        // guest time instead (captures that do not say where their re-run started), a re-run whose host ran at another
        // pace met the neighbouring frame around every change.
        Dictionary<long, int> rerunByFlip = new();
        for (int k = 0; k < b.Count; k++)
        {
            rerunByFlip.TryAdd(b[k].Flip, k);
        }

        (long Original, long Rerun)? flips = FlipsAtTheState(original, rerun, a, rerunFirstFlip);
        int n = 0, same = 0;
        long from = long.MaxValue, to = long.MinValue;
        double firstDiverge = double.NaN;
        var diffs = new List<double>();
        int j = 0;
        foreach ((long us, long present, long flip, byte[]? t) in a)
        {
            if (t == null)
            {
                continue;
            }

            (long Us, long Present, long Flip, byte[]? T) other;
            if (flips is { } at)
            {
                if (flip < at.Original || !rerunByFlip.TryGetValue(at.Rerun + flip - at.Original, out int k) || b[k].T == null)
                {
                    continue;
                }

                other = b[k];
            }
            else
            {
                if (us < b[0].Us || us > b[^1].Us)
                {
                    continue;
                }

                while (j + 1 < b.Count && (b[j].T == null || Math.Abs(b[j + 1].Us - us) <= Math.Abs(b[j].Us - us)))
                {
                    j++;
                }

                if (b[j].T == null)
                {
                    continue;
                }

                other = b[j];
            }

            from = Math.Min(from, us);
            to = Math.Max(to, us);
            double d = Diff(t, other.T);
            n++;
            diffs.Add(d);
            if (d < threshold)
            {
                same++;
            }
            else if (double.IsNaN(firstDiverge))
            {
                firstDiverge = us / 1e6;
            }

            sb.AppendLine(FormattableString.Invariant($"{present} {other.Present} {us / 1e6:F3} {(other.Us - us) / 1000.0:F1} {d:F2}"));
        }
        diffs.Sort();
        string summary = n == 0 ? "compare: the re-run does not overlap the capture in guest time"
            : FormattableString.Invariant($"compare: {n} original frames from guest time {from / 1e6:F2} s to {to / 1e6:F2} s; {100.0 * same / n:F0}% look the same in the re-run (mean difference < {threshold}), median difference {diffs[n / 2]:F2}; ") +
              (double.IsNaN(firstDiverge) ? "no divergence" : FormattableString.Invariant($"first different picture at guest time {firstDiverge:F2} s"));
        summary += "\n" + CompareCalls(original, rerun);
        sb.Insert(0, "# " + summary.Replace("\n", "\n# ", StringComparison.Ordinal) + "\n");
        File.WriteAllText(Path.Combine(rerun, "compare.txt"), sb.ToString());
        return summary;
    }

    /// <summary>
    /// The guest frame numbers (frames.vsfr's flips) of the first frame after the state the re-run started from, in the
    /// capture and in the re-run: the state's guest time is the capture's (session.txt start-state / preroll-state;
    /// the re-run names which one in its --capture-playback option), and the re-run's recording starts when that
    /// state is loaded (<paramref name="rerunFirstFlip"/> from the load itself, else its own "start" frame). Null when
    /// the folders do not say it.
    /// </summary>
    private static (long Original, long Rerun)? FlipsAtTheState(string original, string rerun, List<(long Us, long Present, long Flip, byte[]? T)> originalFrames, long? rerunFirstFlip)
    {
        Dictionary<string, string> rerunSession = ReadSession(Path.Combine(rerun, "session.txt"));
        if (StateGuestUs(original, rerun) is not { } stateUs)
        {
            return null;
        }

        long rerunFlip;
        if (rerunFirstFlip is { } given)
        {
            rerunFlip = given;
        }
        else
        {
            System.Text.RegularExpressions.Match start = System.Text.RegularExpressions.Regex.Match(rerunSession.GetValueOrDefault("start", ""), @"guest frame (\d+)");
            if (!start.Success || !long.TryParse(start.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out rerunFlip))
            {
                return null;
            }
        }

        // the frame after the last one before the state (the first one after it may have been dropped by the renderer)
        long? before = null, after = null;
        foreach ((long us, long _, long flip, byte[]? _) in originalFrames)
        {
            if (us < stateUs)
            {
                before = Math.Max(before ?? long.MinValue, flip);
            }
            else
            {
                after = Math.Min(after ?? long.MaxValue, flip);
            }
        }

        long? originalFlip = before is { } last ? last + 1 : after;
        return originalFlip is { } first ? (first, rerunFlip) : null;
    }

    /// <summary>The guest time (µs) of the capture's state the re-run started from (session.txt start-state /
    /// preroll-state; the re-run names which in its --capture-playback option), or null.</summary>
    private static long? StateGuestUs(string original, string rerun)
    {
        string options = ReadSession(Path.Combine(rerun, "session.txt")).GetValueOrDefault("options", "");
        int playback = options.IndexOf("--capture-playback=", StringComparison.Ordinal);
        if (playback < 0)
        {
            return null;
        }

        int end = options.IndexOf('\t', playback);
        string spec = end < 0 ? options[playback..] : options[playback..end];
        string from = spec.LastIndexOf('@') is int at and >= 0 ? spec[(at + 1)..] : "preroll";
        string key = CaptureStates.IsValid(from) ? CaptureStates.SessionKey(from) : "preroll-state";
        string[] state = ReadSession(Path.Combine(original, "session.txt")).GetValueOrDefault(key, "").Split(' ');
        int usAt = Array.IndexOf(state, "guest-us");
        if (usAt < 0 || usAt + 1 >= state.Length || !long.TryParse(state[usAt + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long stateUs))
        {
            return null;
        }

        return stateUs;
    }

    /// <summary>The HLE calls of a capture and its re-run (<see cref="HleCallTrace"/>): the first call where a
    /// thread did something else, or got another result, from the state the re-run started from on.</summary>
    public static string CompareCalls(string original, string rerun)
    {
        string a = Path.Combine(original, HleCallTrace.FileName), b = Path.Combine(rerun, HleCallTrace.FileName);
        if (!File.Exists(a) || !File.Exists(b))
        {
            return $"HLE calls: not compared ({(File.Exists(a) ? "the re-run" : "the capture")} has no {HleCallTrace.FileName})";
        }

        return HleCallTrace.FirstDifference(a, b, StateGuestUs(original, rerun)) is { } difference
            ? $"HLE calls: first difference: {difference}"
            : "HLE calls: the same calls and results in every thread";
    }

    private static List<InputEvent> ReadInput(string dir) => File.Exists(Path.Combine(dir, "input.tsv"))
        ? File.ReadLines(Path.Combine(dir, "input.tsv")).Select(InputEvent.Parse).Where(e => e != null).Select(e => e!.Value).ToList()
        : new List<InputEvent>();

    private static Dictionary<string, string> ReadSession(string path)
    {
        var d = new Dictionary<string, string>();
        if (!File.Exists(path))
        {
            return d;
        }

        foreach (string line in File.ReadLines(path))
        {
            int c = line.IndexOf(": ", StringComparison.Ordinal);
            if (c > 0 && !line.StartsWith(' '))
            {
                d.TryAdd(line[..c], line[(c + 2)..]);
            }
        }
        return d;
    }

    /// <summary>Mean luma (0-255) and the fraction of pixels darker than 16.</summary>
    internal static (double Luma, double Dark) Brightness(byte[] px)
    {
        long sum = 0, dark = 0, n = 0;
        for (int i = 0; i < px.Length; i += 8) // every other pixel
        {
            int l = (px[i] * 77 + px[i + 1] * 150 + px[i + 2] * 29) >> 8;
            sum += l;
            if (l < 16)
            {
                dark++;
            }

            n++;
        }
        return (n == 0 ? 0 : sum / (double)n, n == 0 ? 0 : dark / (double)n);
    }

    internal static byte[] Downscale(byte[] src, int w, int h, int tw, int th)
    {
        byte[] dst = new byte[tw * th * 4];
        for (int y = 0; y < th; y++)
        {
            for (int x = 0; x < tw; x++)
            {
                int x0 = x * w / tw, x1 = Math.Max(x0 + 1, (x + 1) * w / tw), y0 = y * h / th, y1 = Math.Max(y0 + 1, (y + 1) * h / th);
                int r = 0, g = 0, b = 0, n = 0;
                for (int sy = y0; sy < y1; sy++)
                {
                    for (int sx = x0; sx < x1; sx++)
                    {
                        int o = (sy * w + sx) * 4;
                        r += src[o];
                        g += src[o + 1];
                        b += src[o + 2];
                        n++;
                    }
                }

                int d = (y * tw + x) * 4;
                dst[d] = (byte)(r / n);
                dst[d + 1] = (byte)(g / n);
                dst[d + 2] = (byte)(b / n);
                dst[d + 3] = 255;
            }
        }

        return dst;
    }

    private static double Diff(byte[]? a, byte[]? b)
    {
        if (a == null || b == null || a.Length != b.Length)
        {
            return -1;
        }

        long s = 0;
        for (int i = 0; i < a.Length; i += 4)
        {
            s += Math.Abs(a[i] - b[i]) + Math.Abs(a[i + 1] - b[i + 1]) + Math.Abs(a[i + 2] - b[i + 2]);
        }

        return s / (3.0 * a.Length / 4);
    }

    internal static bool IsBlack(FrameStat frameStat) => frameStat.Thumb != null && frameStat.Luma < 10 && frameStat.Dark > 0.97;

    internal static void FindFrames(List<FrameStat> frameStats, List<Finding> findings, double threshold, IReadOnlyList<InputEvent> input)
    {
        int first = findings.Count;
        FindFramesCore(frameStats, findings, threshold, input);
        for (int i = first; i < findings.Count; i++)
        {
            findings[i] = findings[i] with { Present = frameStats[findings[i].Index].F.Info.Present };
        }
    }

    /// <summary>
    /// The finding "boot-picture": context.txt says the window showed the app's boot picture (sce_sys/pic0.png) in
    /// place of the guest's frames, which were all black (VulkanRenderer.BootSplash.cs): the player saw the picture
    /// while the frames of the capture are black. The stop section's line wins (it was still up at the stop), else the
    /// start section's. Spans every frame of the capture.
    /// </summary>
    internal static void FindBootPicture(IReadOnlyList<string> stopContext, IReadOnlyList<string> startContext, int frames, long firstPresent, List<Finding> findings)
    {
        string prefix = CaptureContext.BootPicturePrefix + CaptureContext.BootPictureText;
        foreach (IReadOnlyList<string> section in new[] { stopContext, startContext })
        {
            foreach (string line in section)
            {
                if (line.StartsWith(prefix, StringComparison.Ordinal))
                {
                    string where = section == stopContext ? "" : " (at the start of the recording; it was gone at the stop)";
                    findings.Add(new Finding("boot-picture", 0, frames, line[CaptureContext.BootPicturePrefix.Length..] + where) { Present = firstPresent });
                    return;
                }
            }
        }
    }

    private static void FindFramesCore(List<FrameStat> frameStats, List<Finding> findings, double threshold, IReadOnlyList<InputEvent> input)
    {
        int n = frameStats.Count;
        // black frames: a run of 1-3 between normal frames is a black flash, a longer run a black screen
        for (int i = 0; i < n;)
        {
            if (!IsBlack(frameStats[i]))
            {
                i++;
                continue;
            }
            int j = i;
            while (j + 1 < n && IsBlack(frameStats[j + 1]))
            {
                j++;
            }

            int count = j - i + 1;
            bool before = i > 0 && !IsBlack(frameStats[i - 1]) && frameStats[i - 1].Thumb != null, after = j + 1 < n && frameStats[j + 1].Thumb != null;
            double ms = (frameStats[j].F.Info.PresentNs - frameStats[i].F.Info.PresentNs) / 1e6 + frameStats[j].F.Info.IntervalMs;
            if (count <= 3 && before && after)
            {
                findings.Add(new Finding("black-flash", i, count, FormattableString.Invariant($"{count} black frame(s) between normal pictures (luma {frameStats[i].Luma:F1})")));
            }
            else if (ms < 1000 && before && after)
            {
                findings.Add(new Finding("black-transition", i, count, FormattableString.Invariant($"(info) black for {count} frames ({ms / 1000:F2} s) between pictures: a fade or a loading cut, unless it should not be there")));
            }
            else
            {
                findings.Add(new Finding("black-screen", i, count, FormattableString.Invariant($"black for {count} frames ({ms / 1000:F2} s){(i == 0 ? ", from the first captured frame" : "")}{(j == n - 1 ? ", to the last captured frame" : "")}")));
            }

            i = j + 1;
        }

        // one-frame flashes (the whole picture or one cell of a 4x4 grid): the rule of vitasharp-perf flicker
        var det = new FlickerDetector(threshold);
        for (int i = 0; i < n; i++)
        {
            if (frameStats[i].Thumb is not { } t)
            {
                continue;
            }

            if (det.Add(i, t, TW, TH) is { } f)
            {
                int k = (int)f.Frame;
                if (IsBlack(frameStats[k]))
                {
                    continue; // reported as a black flash
                }

                findings.Add(new Finding("flash", k, 1, $"differs from both neighbours, which match each other: {det.Describe(f).Replace($"frame {f.Frame}: ", "")}") { Cell = f.Cell });
            }
        }

        // presentation order: guest flip numbers going back, a flip presented twice, flips the renderer skipped
        for (int i = 1; i < n; i++)
        {
            PresentInfo a = frameStats[i - 1].F.Info;
            PresentInfo b = frameStats[i].F.Info;
            if (a.Flip < 0 || b.Flip < 0)
            {
                continue;
            }

            if (b.Flip < a.Flip)
            {
                findings.Add(new Finding("out-of-order", i, 1, $"guest flip {b.Flip} presented after flip {a.Flip}"));
            }
            else if (b.Flip == a.Flip)
            {
                findings.Add(new Finding("re-presented", i, 1, $"guest flip {b.Flip} presented twice (renderer presents {a.Present} and {b.Present})"));
            }
            else if (b.Flip > a.Flip + 1 && b.Present == a.Present + 1)
            {
                findings.Add(new Finding("flips-skipped", i, (int)(b.Flip - a.Flip - 1), $"guest flips {a.Flip + 1}-{b.Flip - 1} never reached the screen"));
            }
        }

        // pictures out of order: swapping frames i and i+1 makes the sequence much smoother (a decode-order or
        // buffer-order bug), while the frames do move
        for (int i = 1; i + 2 < n; i++)
        {
            double d01 = Diff(frameStats[i - 1].Thumb, frameStats[i].Thumb), d12 = Diff(frameStats[i].Thumb, frameStats[i + 1].Thumb), d23 = Diff(frameStats[i + 1].Thumb, frameStats[i + 2].Thumb);
            double d02 = Diff(frameStats[i - 1].Thumb, frameStats[i + 1].Thumb), d13 = Diff(frameStats[i].Thumb, frameStats[i + 2].Thumb);
            if (d01 < 0 || d12 < 0 || d23 < 0 || d02 < 0 || d13 < 0)
            {
                continue;
            }

            double asIs = d01 + d12 + d23, swapped = d02 + d12 + d13;
            if (asIs > 3 * threshold && swapped < 0.6 * asIs && d02 < d01 * 0.5 && d13 < d23 * 0.5)
            {
                findings.Add(new Finding("picture-order", i, 2, FormattableString.Invariant($"presents {frameStats[i].F.Info.Present} and {frameStats[i + 1].F.Info.Present} look swapped (path {asIs:F1} as shown, {swapped:F1} swapped)")));
                i++;
            }
        }

        // the same picture for a long time while flips go on (a frozen picture), and stalls (a long present interval)
        for (int i = 0; i < n;)
        {
            int j = i;
            while (j + 1 < n && frameStats[j + 1].Thumb != null && frameStats[i].Thumb != null && frameStats[j + 1].Hash == frameStats[i].Hash)
            {
                j++;
            }

            double ms = (frameStats[j].F.Info.PresentNs - frameStats[i].F.Info.PresentNs) / 1e6;
            if (ms >= 1500 && !IsBlack(frameStats[i]) && frameStats[j].F.Info.Flip - frameStats[i].F.Info.Flip >= 30)
            {
                long a = frameStats[i].F.Info.PresentNs, b = frameStats[j].F.Info.PresentNs;
                int presses = input.Count(e => e.Kind is "pad" or "touch" && e.Ns > a && e.Ns < b);
                findings.Add(presses > 0
                    ? new Finding("frozen-picture", i, j - i + 1, FormattableString.Invariant($"the same picture for {ms / 1000:F1} s while the guest flipped {frameStats[j].F.Info.Flip - frameStats[i].F.Info.Flip} times and read {presses} input changes: the game ignored the input, or it does not draw what changed"))
                    : new Finding("static-picture", i, j - i + 1, FormattableString.Invariant($"(info) the same picture for {ms / 1000:F1} s ({frameStats[j].F.Info.Flip - frameStats[i].F.Info.Flip} flips), no input meanwhile")));
            }
            i = j + 1;
        }
        var iv = new List<double>();
        for (int i = 1; i < n; i++)
        {
            iv.Add((frameStats[i].F.Info.PresentNs - frameStats[i - 1].F.Info.PresentNs) / 1e6);
        }

        var sorted = iv.Where(v => v > 0).OrderBy(v => v).ToList();
        double med = sorted.Count > 0 ? sorted[sorted.Count / 2] : 16.7;
        double limit = Math.Max(3 * med, med + 50);
        for (int i = 1; i < n; i++)
        {
            double d = iv[i - 1];
            if (d < limit)
            {
                continue;
            }

            PresentInfo p = frameStats[i].F.Info;
            // the emulation paused (pause menu, a save state): the interval is the emulator's, not a stall of the game
            // (a guest wait on the GPU that spans the pause shows up as a long "guestGpuWait")
            double pausedMs = PausedNs(input, frameStats[i - 1].F.Info.PresentNs, p.PresentNs) / 1e6;
            if (pausedMs > 0 && d - pausedMs < limit)
            {
                findings.Add(new Finding("paused", i, 1, FormattableString.Invariant($"(info) {d:F0} ms between presents, {pausedMs:F0} ms of them with the emulation paused (pause menu or a save state): not a stall of the game")));
                continue;
            }

            bool restarted = p.Present < frameStats[i - 1].F.Info.Present;
            // a cause longer than the interval is a ledger total carried over a renderer change, not this frame's
            string cause = restarted ? "the renderer was replaced here (LoadExec or a state load): boot of the new process or the load itself"
                : string.IsNullOrEmpty(p.Hitch) || p.HitchMs > d + 50 ? "no stall cause recorded on the GPU worker (the guest itself was slow, or the host)"
                : p.Hitch == "guestGpuWait" ? FormattableString.Invariant($"the guest waited for the GPU {p.HitchMs:F1} ms (GPU work or the renderer's thread was slow)")
                : FormattableString.Invariant($"{p.Hitch} {p.HitchMs:F1} ms");
            findings.Add(new Finding("stall", i, 1, FormattableString.Invariant($"{d:F0} ms between presents (median {med:F1} ms); GPU {p.GpuMs:F1} ms, {p.Draws} draws, new shaders {p.NewShaders}, new pipelines {p.NewPipelines}; cause: {cause}")));
        }
    }

    /// <summary>Host time in (<paramref name="fromNs"/>, <paramref name="toNs"/>] the emulation spent paused, from the
    /// pause and resume marks (a resume without a pause before it: paused since before the input starts).</summary>
    /// <summary>GPU worker time of the dump's recorder per frame (its end summary) from which the report warns that the
    /// recording's fps is not the game's: it is a share of the frame budget the worker spends on the dump only.</summary>
    internal const double DumpCostWarnMs = 4;

    /// <summary>
    /// The GPU dump recorder's cost per frame on the GPU worker, from the dump's end summary, and, when it reaches
    /// <see cref="DumpCostWarnMs"/>, that the fps and stalls of the recording are lowered by the dump itself. The
    /// recorder runs on the GPU worker (each command encoded, each guest page the backend reads compared): in the
    /// Assassin's Creed III Liberation captures it took 21-28 ms per frame on top of the worker's ~12 ms, and the game,
    /// at 30 fps before and after, showed 21-27 fps while recording. Null without a summary (a dump cut short).
    /// </summary>
    internal static string? DumpCostNote(GpuDumpHeader? summary, double medianIntervalMs)
    {
        if (summary == null
            || !long.TryParse(summary["frames"], NumberStyles.Integer, CultureInfo.InvariantCulture, out long frames)
            || frames <= 0
            || !double.TryParse(summary["recorder-worker-ms"], NumberStyles.Float, CultureInfo.InvariantCulture, out double workerMs))
        {
            return null;
        }

        double perFrame = workerMs / frames;
        string line = FormattableString.Invariant($"  dump recorder: {perFrame:F1} ms/frame on the GPU worker");
        // dumps recorded before the summary had the waits only have the recorder's own time
        if (double.TryParse(summary["recorder-wait-ms"], NumberStyles.Float, CultureInfo.InvariantCulture, out double waitMs))
        {
            // the writer's compression or the disk: compressors that fall behind do not stop the worker (the writer
            // compresses those chunks itself), so a dump without the split says only "the writer"
            line += FormattableString.Invariant($" + {waitMs / frames:F1} waiting for the writer");
            if (double.TryParse(summary["recorder-wait-compress-ms"], NumberStyles.Float, CultureInfo.InvariantCulture, out double compressMs)
                && double.TryParse(summary["recorder-wait-disk-ms"], NumberStyles.Float, CultureInfo.InvariantCulture, out double diskMs))
            {
                line += FormattableString.Invariant($" ({compressMs / frames:F1} compressing, {diskMs / frames:F1} on the disk)");
            }

            perFrame += waitMs / frames;
        }

        // who compressed the chunks (the compressors, or the writer when they were behind) and the uncompressed ones
        // (a larger dump)
        if (long.TryParse(summary["chunks"], NumberStyles.Integer, CultureInfo.InvariantCulture, out long chunks)
            && long.TryParse(summary["chunks-writer"], NumberStyles.Integer, CultureInfo.InvariantCulture, out long writerChunks)
            && long.TryParse(summary["chunks-stored"], NumberStyles.Integer, CultureInfo.InvariantCulture, out long storedChunks))
        {
            // the codec while recording: Brotli at the quality (dumps before the fast codec), or the fast codec
            string codec = summary["recording-codec"] ?? "brotli q" + (summary["quality"] ?? "?");
            line += FormattableString.Invariant(
                $"; chunks ({codec}) {chunks - writerChunks - storedChunks} by the compressors, {writerChunks} by the writer, {storedChunks} uncompressed");
        }

        // what the compression went through, per frame and by kind, and the recompression of the file at the stop
        if (long.TryParse(summary["raw-bytes"], NumberStyles.Integer, CultureInfo.InvariantCulture, out long rawBytes)
            && long.TryParse(summary["memory-bytes"], NumberStyles.Integer, CultureInfo.InvariantCulture, out long memoryBytes)
            && long.TryParse(summary["uniform-bytes"], NumberStyles.Integer, CultureInfo.InvariantCulture, out long uniformBytes)
            && long.TryParse(summary["command-bytes"], NumberStyles.Integer, CultureInfo.InvariantCulture, out long commandBytes)
            && long.TryParse(summary["program-bytes"], NumberStyles.Integer, CultureInfo.InvariantCulture, out long programBytes))
        {
            const double MB = 1048576.0;
            line += FormattableString.Invariant(
                $"; records {rawBytes / MB / frames:F2} MB/frame (guest memory {memoryBytes / MB / frames:F2}, uniform blocks {uniformBytes / MB / frames:F2}, other commands {Math.Max(0, commandBytes - uniformBytes) / MB / frames:F2}, programs {programBytes / 1024.0 / frames:F1} KB)");
        }

        if (long.TryParse(summary["recorded-bytes"], NumberStyles.Integer, CultureInfo.InvariantCulture, out long recordedBytes)
            && double.TryParse(summary["recompress-ms"], NumberStyles.Float, CultureInfo.InvariantCulture, out double recompressMs))
        {
            line += FormattableString.Invariant(
                $"; recorded {recordedBytes / 1048576.0 / frames:F2} MB/frame, recompressed to brotli q{summary["recompress-quality"] ?? "?"} at the stop in {recompressMs / 1000:F1} s");
        }

        if (perFrame < DumpCostWarnMs)
        {
            return line;
        }

        string share = medianIntervalMs > 0 ? FormattableString.Invariant($" ({100 * perFrame / medianIntervalMs:F0}% of the median interval)") : "";
        return line + share + ": the fps and stalls of this recording include the dump's own cost, not only the game's;"
            + " the game's speed is the session log's FPS lines outside the recording, or a re-run without --rerun-gpu-dump";
    }

    internal static long PausedNs(IReadOnlyList<InputEvent> input, long fromNs, long toNs)
    {
        long total = 0;
        long? pausedSince = null;
        bool seenPause = false;
        foreach (InputEvent inputEvent in input)
        {
            if (inputEvent.Kind != "mark")
            {
                continue;
            }

            if (CaptureMarks.IsPause(inputEvent.Data))
            {
                seenPause = true;
                pausedSince ??= inputEvent.Ns;
            }
            else if (inputEvent.Data == CaptureMarks.Resumed)
            {
                long start = pausedSince ?? (seenPause ? inputEvent.Ns : long.MinValue);
                seenPause = true;
                total += Overlap(start, inputEvent.Ns, fromNs, toNs);
                pausedSince = null;
            }
        }
        if (pausedSince is { } open)
        {
            total += Overlap(open, toNs, fromNs, toNs);
        }

        return total;
    }

    private static long Overlap(long a0, long a1, long b0, long b1)
    {
        long lo = Math.Max(a0, b0);
        long hi = Math.Min(a1, b1);
        return hi > lo ? hi - lo : 0;
    }

    private static string FpsLine(List<FrameStat> frameStats)
    {
        // frames presented in each second (the dips)
        long t0 = frameStats[0].F.Info.PresentNs;
        var perSecond = frameStats.GroupBy(s => (s.F.Info.PresentNs - t0) / 1_000_000_000).OrderBy(g => g.Key).Select(g => g.Count()).ToList();
        if (perSecond.Count > 2)
        {
            perSecond = perSecond.Skip(1).SkipLast(1).ToList();
        }

        if (perSecond.Count == 0)
        {
            return "fps per second: -";
        }

        return $"fps per second: min {perSecond.Min()}, median {perSecond.OrderBy(x => x).ElementAt(perSecond.Count / 2)}, max {perSecond.Max()}: {string.Join(' ', perSecond.Take(120))}";
    }

    private static string? NearInput(List<InputEvent> input, long ns)
    {
        InputEvent? best = null;
        foreach (InputEvent inputEvent in input)
        {
            if (inputEvent.Kind is "motion" or "rng")
            {
                continue;
            }

            if (inputEvent.Ns > ns)
            {
                break;
            }

            if (ns - inputEvent.Ns <= 2_000_000_000)
            {
                best = inputEvent;
            }
        }
        if (best is not { } b)
        {
            return null;
        }

        return FormattableString.Invariant($"{(ns - b.Ns) / 1e6:F0} ms after {b.Kind} {DescribeInput(b)} (guest frame {b.Flip})");
    }

    private static string DescribeInput(InputEvent inputEvent)
    {
        if (inputEvent.Kind != "pad")
        {
            return inputEvent.Data;
        }

        string[] p = inputEvent.Data.Split(' ');
        if (p.Length < 6 || !uint.TryParse(p[1], NumberStyles.HexNumber, null, out uint btn))
        {
            return inputEvent.Data;
        }

        IEnumerable<string> names = Enum.GetValues<Host.VitaButtons>().Where(v => v != 0 && ((uint)v & ((uint)v - 1)) == 0 && (btn & (uint)v) != 0).Select(v => v.ToString()).Distinct();
        return $"port {p[0]} buttons [{string.Join(' ', names)}] sticks {p[2]},{p[3]} {p[4]},{p[5]}";
    }

    // ------------------------------------------------------------------ context (where, contact sheet, input before)

    private const int SheetCells = 12, SheetCols = 4, SheetW = 240, SheetH = 136;

    /// <summary>The frames in the capture: timeline.tsv's lines (written before the analysis), else the caller's count.</summary>
    private static int CountFrames(string dir, int expected)
    {
        string t = Path.Combine(dir, "timeline.tsv");
        if (!File.Exists(t))
        {
            // a capture whose process died while it recorded has no timeline.tsv (the stop writes it): the frames on
            // disk, read to the last complete record, give the count, so its contact sheet shows what was recorded
            return expected > 0 ? expected : FramesOnDisk(Path.Combine(dir, "frames.vsfr"));
        }

        try
        {
            return File.ReadLines(t).Count(l => l.Length > 0 && l[0] != '#');
        }
        catch (IOException)
        {
            return expected;
        }
    }

    /// <summary>The complete records of a frames.vsfr (0 when it is missing or not readable).</summary>
    private static int FramesOnDisk(string framesPath)
    {
        if (!File.Exists(framesPath))
        {
            return 0;
        }

        try
        {
            return FramesFile.ReadIndex(framesPath).Count;
        }
        catch (Exception e) when (e is IOException or InvalidDataException)
        {
            return 0;
        }
    }

    /// <summary><paramref name="cells"/> frame indices spread evenly from the first to the last frame.</summary>
    internal static HashSet<int> SheetIndices(int total, int cells)
    {
        var s = new HashSet<int>();
        if (total <= 0)
        {
            return s;
        }

        for (int i = 0; i < cells; i++)
        {
            s.Add((int)Math.Round(i * (total - 1) / (double)Math.Max(1, cells - 1)));
        }

        return s;
    }

    /// <summary>context.txt's lines of the start or the stop section ("[start of the recording]" / "[stop ...]").</summary>
    internal static List<string> ContextSection(string dir, bool stop)
    {
        string p = Path.Combine(dir, "context.txt");
        var lines = new List<string>();
        if (!File.Exists(p))
        {
            return lines;
        }

        bool inside = false;
        foreach (string l in File.ReadLines(p))
        {
            if (l.StartsWith('['))
            {
                inside = l.StartsWith(stop ? "[stop" : "[start", StringComparison.Ordinal);
                continue;
            }
            if (inside && l.Length > 0)
            {
                lines.Add(l);
            }
        }
        return lines;
    }

    /// <summary>The log's markers of a launch that failed: the launch's own step (Emulator.Launch: "the launch stopped
    /// at app0's mount, step N of 4 (...)", with the image, the licence and its kind, and the error), the shell's
    /// launch that got the loader's error (SystemSoftware), and the loader's refusal of an executable that is no SELF
    /// (SelfDecryptor.NotSelfMessage: its first bytes).</summary>
    private static readonly string[] s_launchFailureMarkers =
    [
        " the launch stopped at ",
        "): the executable could not be loaded: ",
        "Not a SELF/ELF file",
    ];

    /// <summary>The most launch failure lines the report lists (the first ones of the session).</summary>
    private const int MaxLaunchFailureLines = 10;

    /// <summary>
    /// "Launch failures": the lines of log.txt where the system could not start a title (which step of the launch
    /// stopped, which image and licence, and the error; or the executable that is no SELF and what it starts with), the
    /// first <see cref="MaxLaunchFailureLines"/> of the session without repeats. Empty when every launch worked.
    /// </summary>
    internal static List<string> LaunchFailureLines(string dir)
    {
        var lines = new List<string>();
        string log = Path.Combine(dir, "log.txt");
        if (!File.Exists(log))
        {
            return lines;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string l in File.ReadLines(log))
        {
            bool marked = false;
            foreach (string marker in s_launchFailureMarkers)
            {
                if (l.Contains(marker, StringComparison.Ordinal))
                {
                    marked = true;
                    break;
                }
            }

            if (!marked)
            {
                continue;
            }

            // the timestamp, level and thread differ between repeats of the same failure; the text after them does not
            string body = l.Trim();
            while (body.StartsWith('[') && body.IndexOf("] ", StringComparison.Ordinal) is var close and > 0)
            {
                body = body[(close + 2)..].TrimStart();
            }

            if (seen.Add(body))
            {
                lines.Add("  " + l.Trim());
            }

            if (lines.Count == MaxLaunchFailureLines)
            {
                break;
            }
        }

        if (lines.Count > 0)
        {
            lines.Insert(0, $"Launch failures ({lines.Count}{(lines.Count == MaxLaunchFailureLines ? " or more" : "")}, log.txt: a title the system could not start, the step that stopped it and why):");
        }

        return lines;
    }

    /// <summary>
    /// The renderer's summary of the colour targets the GPU dump starts with (VulkanRenderer.GpuDump.cs
    /// TargetContentLines, the last one in log.txt): surfaces rendered before the recording and holding a single value,
    /// with who rendered them last. A texture read from such a surface is blank in the whole dump.
    /// </summary>
    internal static List<string> DumpTargetContentLines(string dir)
    {
        var lines = new List<string>();
        string log = Path.Combine(dir, "log.txt");
        if (!File.Exists(log))
        {
            return lines;
        }

        const string Head = "[gpudump] target content at ";
        const string Group = "[gpudump]   ";
        foreach (string l in File.ReadLines(log))
        {
            int head = l.IndexOf(Head, StringComparison.Ordinal);
            if (head >= 0)
            {
                lines.Clear();
                lines.Add("  dump start, render targets: " + l[(head + Head.Length)..]);
                continue;
            }

            int group = l.IndexOf(Group, StringComparison.Ordinal);
            if (group >= 0 && lines.Count > 0)
            {
                lines.Add("    " + l[(group + Group.Length)..]);
            }
        }

        return lines;
    }

    /// <summary>The <c>[hitch]</c> lines of the capture's log (a present long after the previous one, by cause; at most
    /// 20, the longest first), or nothing.</summary>
    /// <summary>
    /// "GPU device lost": the renderer's VK_ERROR_DEVICE_LOST report in log.txt (VulkanRenderer.ReportDeviceLost: the
    /// Vulkan call, the present and guest frame, then the renderer's state) with the state line under it. Empty when the
    /// device was not lost.
    /// </summary>
    internal static List<string> GpuFailureLines(string dir)
    {
        var lines = new List<string>();
        string log = Path.Combine(dir, "log.txt");
        if (!File.Exists(log))
        {
            return lines;
        }

        const string Marker = "[gpu] VULKAN DEVICE LOST in ";
        // after the marker: the renderer's state line, then (VulkanRenderer.LostDraws.cs) "programs in flight:" and its
        // indented lines, the work the GPU was running; the report ends at the next timestamped log line
        bool inReport = false, inPrograms = false;
        foreach (string l in File.ReadLines(log))
        {
            if (inReport)
            {
                if (l.StartsWith('[') || l.StartsWith("last frames:", StringComparison.Ordinal) && inPrograms)
                {
                    break;
                }

                if (l.StartsWith("renderer: ", StringComparison.Ordinal))
                {
                    lines.Add("  " + l);
                }
                else if (l.StartsWith("programs in flight:", StringComparison.Ordinal))
                {
                    inPrograms = true;
                    lines.Add("  programs the GPU was running (vertex/fragment program, surface, uniform bytes, draws):");
                }
                else if (inPrograms && l.Length > 0)
                {
                    lines.Add("    " + l.TrimStart());
                }

                continue;
            }

            int at = l.IndexOf(Marker, StringComparison.Ordinal);
            if (at >= 0)
            {
                lines.Add("GPU DEVICE LOST (the game draws nothing after it; the capture may have been saved by itself here): in " + l[(at + Marker.Length)..]);
                inReport = true;
            }
        }

        return lines;
    }

    /// <summary>
    /// "GPU time by surface" from the last PERF gpu passes line of the recording's log (the costliest surfaces: ms per
    /// frame, size, MSAA, loads/stores, renderings ended mid-scene) and the scene breaks by caller and cause from the
    /// last PERF gpu line, so a GPU-bound capture says which pass to attack first without a re-run.
    /// </summary>
    internal static List<string> GpuTimeLines(string dir)
    {
        var lines = new List<string>();
        string log = Path.Combine(dir, "log.txt");
        if (!File.Exists(log))
        {
            return lines;
        }

        const string PassesMarker = "PERF gpu passes ";
        const string GpuMarker = "PERF gpu: ";
        const string BreaksMarker = "mid-scene breaks: ";
        string? passes = null;
        string? breaks = null;
        foreach (string l in File.ReadLines(log))
        {
            int at = l.IndexOf(PassesMarker, StringComparison.Ordinal);
            if (at >= 0)
            {
                passes = l[(at + PassesMarker.Length)..];
                continue;
            }

            if (!l.Contains(GpuMarker, StringComparison.Ordinal))
            {
                continue;
            }

            int b = l.IndexOf(BreaksMarker, StringComparison.Ordinal);
            if (b >= 0)
            {
                int end = l.IndexOf("; region copies reused", b, StringComparison.Ordinal);
                breaks = end > b ? l[(b + BreaksMarker.Length)..end] : l[(b + BreaksMarker.Length)..];
            }
        }

        if (passes == null && breaks == null)
        {
            return lines;
        }

        lines.Add("");
        lines.Add("GPU time by surface (the last PERF gpu passes line; VITASHARP_GPU_PASS_TIME=1 if missing):");
        lines.Add("  " + (passes ?? "not recorded (pass timing off)"));
        if (breaks != null)
        {
            lines.Add("  mid-scene breaks by caller (and why they could not be hoisted): " + breaks);
        }

        return lines;
    }

    /// <summary>
    /// "Clipping and fragments by scene" from the "[clip]" lines of the recording's log (VulkanRenderer.ClipStats.cs):
    /// first the alert with the draws that kept no primitive after clipping (fully clipped) and the ones rasterized
    /// with no fragment over the whole recording, then every line (one per 60 presents) with its scene targets and the
    /// fully clipped draws by present and draw id. Empty when the log has no such line (a capture of an older build).
    /// </summary>
    /// <summary>
    /// "Vertex z/w range of the measured draws" from the "[clip-zw]" lines of the recording's log
    /// (VulkanRenderer.ClipZw.cs): the clip-space z, w and z/w of the vertices of the draws whose vertex program had a
    /// fully clipped draw, by present and draw id. Empty when the log has no such line.
    /// </summary>
    internal static List<string> ClipZwLines(string dir)
    {
        var lines = new List<string>();
        string log = Path.Combine(dir, "log.txt");
        if (!File.Exists(log))
        {
            return lines;
        }

        const string Marker = "[clip-zw] ";
        double costMs = 0;
        long costPresents = 0;
        foreach (string l in File.ReadLines(log))
        {
            int at = l.IndexOf(Marker, StringComparison.Ordinal);
            if (at < 0)
            {
                continue;
            }

            if (lines.Count == 0)
            {
                lines.Add("");
                lines.Add("Vertex z/w range of the measured draws (clip space, the draws of vertex programs with a fully clipped draw; [clip-zw] lines of log.txt):");
            }

            string line = l[(at + Marker.Length)..];
            lines.Add("  " + line);
            if (ClipZwCostOf(line) is { } cost)
            {
                costMs += cost.MsPerFrame * cost.Presents;
                costPresents += cost.Presents;
            }
        }

        if (costPresents > 0)
        {
            // what the capture's own measurement costs the frame, apart from the game
            lines.Insert(2, FormattableString.Invariant($"  Capture cost: clip z/w measuring draws {costMs / costPresents:F2} ms/frame on the GPU (the time each measuring draw added after the game's draw it measures; the pipeline statistics queries of the clipping section run inside the game's draws and have no time of their own)"));
        }

        return lines;
    }

    /// <summary>The ", measuring draws X ms of GPU per frame" of a "[clip-zw] presents #A-#B: ..." line, with its
    /// presents (null: a line without it, from an older build or a device without timestamps).</summary>
    internal static (double MsPerFrame, long Presents)? ClipZwCostOf(string line)
    {
        System.Text.RegularExpressions.Match window = System.Text.RegularExpressions.Regex.Match(line, @"^presents #(\d+)-#(\d+):");
        System.Text.RegularExpressions.Match cost = System.Text.RegularExpressions.Regex.Match(line, @", measuring draws ([0-9.]+) ms of GPU per frame");
        if (!window.Success || !cost.Success)
        {
            return null;
        }

        long presents = long.Parse(window.Groups[2].Value, CultureInfo.InvariantCulture) - long.Parse(window.Groups[1].Value, CultureInfo.InvariantCulture) + 1;
        return (double.Parse(cost.Groups[1].Value, CultureInfo.InvariantCulture), Math.Max(presents, 1));
    }

    internal static List<string> ClipLines(string dir)
    {
        var lines = new List<string>();
        string log = Path.Combine(dir, "log.txt");
        if (!File.Exists(log))
        {
            return lines;
        }

        const string Marker = "[clip] ";
        const string ZeroMarker = "draws with 0 fragments ";
        const string ClippedMarker = " (fully clipped ";
        var found = new List<string>();
        long zeroFragments = 0, fullyClipped = 0, windows = 0;
        string? notMeasured = null;
        foreach (string l in File.ReadLines(log))
        {
            int at = l.IndexOf(Marker, StringComparison.Ordinal);
            if (at < 0)
            {
                continue;
            }

            string line = l[(at + Marker.Length)..];
            if (line.StartsWith("not measured", StringComparison.Ordinal))
            {
                notMeasured ??= line;
                continue;
            }

            found.Add(line);
            int zero = line.IndexOf(ZeroMarker, StringComparison.Ordinal);
            if (zero < 0)
            {
                continue;
            }

            int zeroStart = zero + ZeroMarker.Length;
            int clipped = line.IndexOf(ClippedMarker, zeroStart, StringComparison.Ordinal);
            if (clipped < 0)
            {
                continue;
            }

            int clippedStart = clipped + ClippedMarker.Length;
            int clippedEnd = clippedStart;
            while (clippedEnd < line.Length && char.IsAsciiDigit(line[clippedEnd]))
            {
                clippedEnd++;
            }

            if (long.TryParse(line.AsSpan(zeroStart, clipped - zeroStart), NumberStyles.None, CultureInfo.InvariantCulture, out long zeroCount)
                && long.TryParse(line.AsSpan(clippedStart, clippedEnd - clippedStart), NumberStyles.None, CultureInfo.InvariantCulture, out long clippedCount))
            {
                zeroFragments += zeroCount;
                fullyClipped += clippedCount;
                windows++;
            }
        }

        if (found.Count == 0 && notMeasured == null)
        {
            return lines;
        }

        lines.Add("");
        lines.Add("Clipping and fragments by scene (pipeline statistics while the capture recorded; [clip] lines of log.txt):");
        if (found.Count == 0)
        {
            lines.Add("  " + notMeasured);
            return lines;
        }

        if (fullyClipped > 0 || zeroFragments > 0)
        {
            lines.Add(FormattableString.Invariant($"  ALERT: {fullyClipped} draws fully clipped (no primitive left after clipping: outside the view volume, behind the near or past the far plane) and {zeroFragments - fullyClipped} more rasterized with no fragment, in {windows} windows; the draws are named below as p<present>#<draw id>@<surface> (drawring/frame_<present>.txt)"));
        }
        else
        {
            lines.Add(FormattableString.Invariant($"  no draw lost all its primitives to clipping and every draw made fragments ({windows} windows)"));
        }

        foreach (string line in found)
        {
            lines.Add("  " + line);
        }

        return lines;
    }

    /// <summary>"; 2 of them name time that is not the game's: frontendAway 1, dumpWait 1" (FrameLedger's causes after
    /// <see cref="Util.FrameLedger.Cat.FrontendAway"/>: the frontend away, the capture's dump writer, the GC while paused),
    /// empty when none does.</summary>
    private static string NotTheGamesCount(List<(double Ms, string Text)> hitches)
    {
        const string Marker = "not the game's:";
        int first = (int)Util.FrameLedger.Cat.FrontendAway;
        int[] byCause = new int[(int)Util.FrameLedger.Cat.Count - first];
        int lines = 0;
        foreach ((double _, string text) in hitches)
        {
            int at = text.IndexOf(Marker, StringComparison.Ordinal);
            if (at < 0)
            {
                continue;
            }

            lines++;
            string causes = text[(at + Marker.Length)..];
            for (int i = 0; i < byCause.Length; i++)
            {
                if (causes.Contains(" " + Util.FrameLedger.Names[first + i] + " ", StringComparison.Ordinal))
                {
                    byCause[i]++;
                }
            }
        }

        if (lines == 0)
        {
            return "";
        }

        var parts = new List<string>();
        for (int i = 0; i < byCause.Length; i++)
        {
            if (byCause[i] > 0)
            {
                parts.Add($"{Util.FrameLedger.Names[first + i]} {byCause[i]}");
            }
        }

        return $"; {lines} of them name time that is not the game's: {string.Join(", ", parts)}";
    }

    internal static List<string> HitchLines(string dir)
    {
        var lines = new List<string>();
        string log = Path.Combine(dir, "log.txt");
        if (!File.Exists(log))
        {
            return lines;
        }

        var hitches = new List<(double Ms, string Text)>();
        var stalls = new List<string>();
        string? allocators = null;
        string? gcWindow = null;
        string? gcPhases = null;
        string? exceptions = null;
        foreach (string l in File.ReadLines(log))
        {
            int thrown = l.IndexOf("PERF exceptions: ", StringComparison.Ordinal);
            if (thrown >= 0)
            {
                exceptions = l[(thrown + "PERF exceptions: ".Length)..];
                continue;
            }

            int alloc = l.IndexOf("PERF allocators: ", StringComparison.Ordinal);
            if (alloc >= 0)
            {
                allocators = l[(alloc + "PERF allocators: ".Length)..];
                continue;
            }

            int window = l.IndexOf("PERF gc window ", StringComparison.Ordinal);
            if (window >= 0)
            {
                gcWindow = l[(window + "PERF gc window ".Length)..];
                continue;
            }

            int phases = l.IndexOf("PERF gc phases (", StringComparison.Ordinal);
            if (phases >= 0)
            {
                gcPhases = l[(phases + "PERF gc phases ".Length)..];
                continue;
            }

            int stall = l.IndexOf("[shadercache] present ", StringComparison.Ordinal);
            if (stall >= 0 && l.Contains(" by shader/pipeline work", StringComparison.Ordinal))
            {
                stalls.Add(l[(stall + "[shadercache] ".Length)..]);
                continue;
            }

            int at = l.IndexOf("[hitch] ", StringComparison.Ordinal);
            if (at < 0)
            {
                continue;
            }

            string text = l[(at + "[hitch] ".Length)..];
            int colon = text.IndexOf(": ", StringComparison.Ordinal);
            int msEnd = colon < 0 ? -1 : text.IndexOf(" ms since", colon, StringComparison.Ordinal);
            double ms = msEnd > colon && double.TryParse(text[(colon + 2)..msEnd], NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : 0;
            hitches.Add((ms, text));
        }

        if (hitches.Count == 0 && stalls.Count == 0 && allocators == null && gcWindow == null && gcPhases == null && exceptions == null)
        {
            return lines;
        }

        lines.Add("");
        lines.Add($"Hitches in the log ({hitches.Count}, a present more than VITASHARP_HITCH_MS after the previous one; the host time of the interval by cause{NotTheGamesCount(hitches)}):");
        foreach ((double _, string text) in hitches.OrderByDescending(h => h.Ms).Take(20))
        {
            lines.Add("  " + text);
        }

        if (stalls.Count > 0)
        {
            lines.Add($"  shader/pipeline stalls of the GPU thread ({stalls.Count}; what it waited for):");
            foreach (string st in stalls.Take(20))
            {
                lines.Add("    " + st);
            }
        }

        if (allocators != null)
        {
            // the young collections a hitch line names come from these
            lines.Add("  who allocates managed memory (the last PERF allocators line, KB per frame): " + allocators);
        }

        if (gcWindow != null)
        {
            // since the previous report, boot excluded: the PERF allocated line counts from the start of the process
            lines.Add("  GC over the last report's stretch (the last PERF gc window line): " + gcWindow);
        }

        if (gcPhases != null)
        {
            // VITASHARP_GC_TRACE=1: suspension, marking by root kind and promotion of each generation's GCs
            lines.Add("  GC phases over the last report's stretch (the last PERF gc phases line): " + gcPhases);
        }

        if (exceptions != null)
        {
            // a throw costs microseconds: thousands per second on a hot path are a stutter of their own
            lines.Add("  managed exceptions thrown (the last PERF exceptions line): " + exceptions);
        }

        return lines;
    }

    /// <summary>"Host faults": the data aborts whose thread was resumed at another address, up to the stop of the
    /// recording (context.txt "host-faults:", Cpu/Native/HostFaultLedger.cs).</summary>
    internal static List<string> HostFaultSection(List<string> ctxStop)
    {
        var lines = new List<string>();
        foreach (string l in ctxStop)
        {
            if (l.StartsWith(CaptureContext.HostFaultPrefix, StringComparison.Ordinal))
            {
                lines.Add("  " + l[CaptureContext.HostFaultPrefix.Length..]);
            }
        }

        if (lines.Count > 0)
        {
            lines.Insert(0, "Host faults (this session, up to the stop):");
        }

        return lines;
    }

    /// <summary>
    /// "Crash": a capture whose process died while it recorded, closed afterwards from the files on disk
    /// (<see cref="CaptureCrashSalvage"/>): the exit code, the reason (the crash reporter's line), the module and offset,
    /// and the last log lines, from crash.txt. Empty for a capture stopped in order (no crash.txt).
    /// </summary>
    internal static List<string> CrashSection(string dir)
    {
        string path = Path.Combine(dir, CaptureCrashSalvage.CrashFile);
        var lines = new List<string>();
        if (!File.Exists(path))
        {
            return lines;
        }

        bool lastLines = false;
        foreach (string l in File.ReadLines(path))
        {
            if (l.StartsWith("last log lines", StringComparison.Ordinal))
            {
                lastLines = true;
            }

            if (lastLines || l.StartsWith("exit: ", StringComparison.Ordinal) || l.StartsWith("reason: ", StringComparison.Ordinal)
                || l.StartsWith("where: ", StringComparison.Ordinal))
            {
                lines.Add("  " + l);
            }
        }

        lines.Insert(0, $"Crash ({CaptureCrashSalvage.SalvagedWords}: the game process died while recording; {CaptureCrashSalvage.CrashFile} has its crash record):");
        return lines;
    }

    /// <summary>
    /// "Previous session": how the session before this one ended when it did not exit in order, as its record was read
    /// at this start (context.txt "previous-session:", Util/NativeCrashRecord.cs): a native crash with the signal, the
    /// host pc and its guest block, the fault address, the registers and the guest R15 (Linux, Android, macOS), or an end
    /// no handler saw; then its last log lines and its host fault data aborts.
    /// </summary>
    internal static List<string> PreviousSessionSection(List<string> context)
    {
        var lines = new List<string>();
        foreach (string l in context)
        {
            if (l.StartsWith(CaptureContext.PreviousSessionPrefix, StringComparison.Ordinal))
            {
                lines.Add("  " + l[CaptureContext.PreviousSessionPrefix.Length..]);
            }
        }

        if (lines.Count > 0)
        {
            lines.Insert(0, "Previous session (its record, read at this start):");
        }

        return lines;
    }

    /// <summary>
    /// "Display pace": each process's line of context.txt's stop section ("display-pace:",
    /// Hle/Modules/Display.Pace.cs): the vcount its sceDisplayWaitSetFrameBuf* asked and the vblanks between its flips.
    /// A game that picks 20 frames a second (vcount 3) reads as such here, not as a slow emulator.
    /// </summary>
    internal static List<string> DisplayPaceSection(List<string> ctxStop)
    {
        var lines = new List<string>();
        foreach (string l in ctxStop)
        {
            if (l.StartsWith(Hle.Modules.Display.PacePrefix, StringComparison.Ordinal))
            {
                lines.Add("  " + l[Hle.Modules.Display.PacePrefix.Length..]);
            }
        }

        if (lines.Count > 0)
        {
            lines.Insert(0, "Display pace (per process since it started: the vcount each sceDisplayWaitSetFrameBuf* asked, the vblanks between flips):");
        }

        return lines;
    }

    /// <summary>
    /// "Process ends": every process that ended before the stop of the recording (context.txt "process-end:",
    /// Kernel/ProcessEndLedger.cs): how it ended (its own exit with its status, or ended by which call), and who asked:
    /// the guest thread, its process and the module+offset of the calling code. A title that closes as soon as it opens
    /// is read here.
    /// </summary>
    internal static List<string> ProcessEndsSection(List<string> ctxStop)
    {
        var lines = new List<string>();
        foreach (string l in ctxStop)
        {
            if (l.StartsWith(Kernel.ProcessEndLedger.Prefix, StringComparison.Ordinal))
            {
                lines.Add("  " + l[Kernel.ProcessEndLedger.Prefix.Length..]);
            }
        }

        if (lines.Count > 0)
        {
            lines.Insert(0, "Process ends (who ended each process, from which module, with which code):");
        }

        int requests = lines.Count;
        foreach (string l in ctxStop)
        {
            if (l.StartsWith(Kernel.AppLaunchLedger.Prefix, StringComparison.Ordinal))
            {
                lines.Add("  " + l[Kernel.AppLaunchLedger.Prefix.Length..]);
            }
        }

        if (lines.Count > requests)
        {
            lines.Insert(requests, "Application requests (how many times each was asked for, what replaced it, how it ended):");
        }

        return lines;
    }

    /// <summary>
    /// "Hang cause": who holds whom (Kernel/HangCause.cs) at the stop of the recording (context.txt "hang:") and in the
    /// last stall dump of the log (log.txt: the watchdog's or the Android session's STALL, its "hang cause:" line and
    /// the indented details after it): a deadlock, a probable impasse, every thread waiting (on what, signalled last by
    /// whom) or the threads that run.
    /// </summary>
    internal static List<string> HangCauseSection(string dir, List<string> ctxStop)
    {
        var lines = new List<string>();
        foreach (string l in ctxStop)
        {
            if (l.StartsWith(CaptureContext.HangPrefix, StringComparison.Ordinal))
            {
                string text = l[CaptureContext.HangPrefix.Length..];
                lines.Add(lines.Count == 0 ? "  at the stop: " + text : "    " + text.TrimStart());
            }
        }

        string log = Path.Combine(dir, "log.txt");
        if (File.Exists(log))
        {
            List<string>? last = null;
            List<string>? current = null;
            foreach (string l in File.ReadLines(log))
            {
                if (l.StartsWith(Kernel.HangCause.Prefix, StringComparison.Ordinal))
                {
                    current = [l[Kernel.HangCause.Prefix.Length..]];
                    last = current;
                }
                else if (current != null && l.StartsWith("  ", StringComparison.Ordinal))
                {
                    current.Add(l.TrimStart());
                }
                else
                {
                    current = null;
                }
            }

            if (last != null)
            {
                lines.Add("  the last stall in the log (log.txt): " + last[0]);
                for (int i = 1; i < last.Count; i++)
                {
                    lines.Add("    " + last[i]);
                }
            }
        }

        if (lines.Count > 0)
        {
            lines.Insert(0, "Hang cause (who holds whom):");
        }

        return lines;
    }

    /// <summary>
    /// "Screen state": whether the game waits for the player (and which input it reads), loads or is busy, at the stop
    /// of the recording (context.txt "screen:") and the detector's last changes (log.txt "[input-wait]"), so a still
    /// picture is not taken for a loading screen (docs/notes/screens.md).
    /// </summary>
    internal static List<string> ScreenStateSection(string dir, List<string> ctxStop)
    {
        var lines = new List<string>();
        foreach (string l in ctxStop)
        {
            if (l.StartsWith("screen: ", StringComparison.Ordinal))
            {
                lines.Add("  at the stop: " + l["screen: ".Length..]);
            }
            else if (l.StartsWith(Hle.Modules.Ime.CapturePrefix, StringComparison.Ordinal))
            {
                lines.Add("  " + l);
            }
        }

        string log = Path.Combine(dir, "log.txt");
        if (File.Exists(log))
        {
            var changes = new Queue<string>();
            foreach (string l in File.ReadLines(log))
            {
                int at = l.IndexOf("[input-wait] ", StringComparison.Ordinal);
                if (at < 0)
                {
                    continue;
                }

                changes.Enqueue(l[(at + "[input-wait] ".Length)..]);
                while (changes.Count > 8)
                {
                    changes.Dequeue();
                }
            }

            if (changes.Count > 0)
            {
                lines.Add("  last changes (log.txt [input-wait]):");
                foreach (string c in changes)
                {
                    lines.Add("    " + c);
                }
            }
        }

        if (lines.Count > 0)
        {
            lines.Insert(0, "Screen state (waiting for input / loading / busy):");
        }

        return lines;
    }

    /// <summary>
    /// "CPU phases": for every guest thread, where its host time went during the recording (context.txt "cpu-phases:"
    /// at the start and the stop, Cpu/PhaseProfile.cs): ns of host time per guest cycle by dispatcher phase, HLE and
    /// pacing time, blocks decoded and compiled on the thread, and the last budget alerts (log.txt "[phase-alert]").
    /// A thread that started during the recording counts from zero.
    /// </summary>
    internal static List<string> CpuPhasesSection(string dir, List<string> ctxStart, List<string> ctxStop)
    {
        const string Prefix = "cpu-phases: ";
        var start = new Dictionary<string, long[]>();
        var seen = new Dictionary<string, int>();
        foreach (string l in ctxStart)
        {
            if (l.StartsWith(Prefix, StringComparison.Ordinal) && Cpu.PhaseProfile.ParseContextLine(l[Prefix.Length..]) is { } parsed)
            {
                int n = seen[parsed.Thread] = seen.GetValueOrDefault(parsed.Thread) + 1;
                start[$"{parsed.Thread}#{n}"] = parsed.Counters;
            }
        }

        seen.Clear();
        var rows = new List<(long Cycles, string Line)>();
        foreach (string l in ctxStop)
        {
            if (!l.StartsWith(Prefix, StringComparison.Ordinal) || Cpu.PhaseProfile.ParseContextLine(l[Prefix.Length..]) is not { } parsed)
            {
                continue;
            }

            int n = seen[parsed.Thread] = seen.GetValueOrDefault(parsed.Thread) + 1;
            long[] before = start.GetValueOrDefault($"{parsed.Thread}#{n}") ?? new long[Cpu.PhaseProfile.SnapshotLength];
            long[] delta = Cpu.PhaseProfile.Delta(parsed.Counters, before);
            long cycles = Cpu.PhaseProfile.TotalCycles(delta);
            if (cycles > 0)
            {
                rows.Add((cycles, "  " + Cpu.PhaseProfile.Format(parsed.Thread, delta, parsed.Frequency)));
            }
        }

        var lines = new List<string>();
        foreach ((long _, string line) in rows.OrderByDescending(r => r.Cycles))
        {
            lines.Add(line);
        }

        string log = Path.Combine(dir, "log.txt");
        if (File.Exists(log))
        {
            var alerts = new Queue<string>();
            foreach (string l in File.ReadLines(log))
            {
                int at = l.IndexOf("[phase-alert] ", StringComparison.Ordinal);
                if (at < 0)
                {
                    continue;
                }

                alerts.Enqueue(l[(at + "[phase-alert] ".Length)..]);
                while (alerts.Count > 12)
                {
                    alerts.Dequeue();
                }
            }

            if (alerts.Count > 0)
            {
                lines.Add("  last budget alerts (log.txt [phase-alert]):");
                foreach (string a in alerts)
                {
                    lines.Add("    " + a);
                }
            }
        }

        if (lines.Count > 0)
        {
            lines.Insert(0, "CPU phases (per guest thread, during the recording; host time per guest cycle, Cpu/PhaseProfile.cs):");
        }

        return lines;
    }

    /// <summary>"Screen text (last frame)": the OCR's lines with their boxes, or why there is no OCR here.</summary>
    internal static List<string> ScreenTextSection(byte[] rgba, int width, int height)
    {
        var lines = new List<string>();
        ScreenTextResult result;
        try
        {
            result = ScreenText.Recognize(rgba, width, height, timeoutMs: 30000);
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            result = new ScreenTextResult("ocr", [], e.Message);
        }

        lines.Add($"Screen text (last frame, {width}x{height}, {result.Backend}):");
        lines.AddRange(ScreenText.Format(result));
        return lines;
    }

    /// <summary>Port WAV name (portN_TYPE) -> "role, opened by X thread 'Y'" from context.txt (both sections; a
    /// handle used by two processes lists both).</summary>
    private static Dictionary<string, string> PortOwners(string dir)
    {
        var d = new Dictionary<string, string>();
        foreach (string? l in ContextSection(dir, false).Concat(ContextSection(dir, true)))
        {
            // audio: port 1 MAIN (port1_MAIN.wav): role; opened by X thread 'Y'; ...
            int a = l.IndexOf(" (port", StringComparison.Ordinal), b = l.IndexOf(".wav): ", StringComparison.Ordinal);
            if (!l.StartsWith("audio: port", StringComparison.Ordinal) || a < 0 || b < a)
            {
                continue;
            }

            string key = l[(a + 2)..b];
            string[] parts = l[(b + 7)..].Split("; ");
            string who = parts.Length >= 2 ? $"{parts[0]}, {parts[1]}" : parts[0];
            d[key] = d.TryGetValue(key, out string? old) && old != who ? $"{old} / {who}" : who;
        }
        return d;
    }

    private static double ParseSeconds(string? recorded) =>
        recorded != null && double.TryParse(recorded.Split(' ')[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double s) ? s : 0;

    /// <summary>
    /// The internal resolution of the recording from context.txt's start and stop sections ("2x (1920x1088)", or
    /// "native (960x544) at the start, 2x (1920x1088) at the stop" when it changed); null for a capture from an older
    /// build. A picture problem reported at one scale is then replayed at that scale (replay-gpu --res-scale=).
    /// </summary>
    internal static string? ResolutionText(List<string> start, List<string> stop)
    {
        string? atStart = start.FirstOrDefault(l => l.StartsWith(CaptureContext.ResolutionPrefix, StringComparison.Ordinal))?[CaptureContext.ResolutionPrefix.Length..];
        string? atStop = stop.FirstOrDefault(l => l.StartsWith(CaptureContext.ResolutionPrefix, StringComparison.Ordinal))?[CaptureContext.ResolutionPrefix.Length..];
        if (atStart == null || atStop == null || atStart == atStop)
        {
            return atStart ?? atStop;
        }

        return $"{atStart} at the start, {atStop} at the stop";
    }

    /// <summary>The report's "Where" part: the screen at the start and every change (input.tsv kind ctx), the
    /// processes, the contact sheet (frames.png) and the last input before the recording (input_before.tsv).</summary>
    private static List<string> ContextLines(string dir, List<InputEvent> input, long startNs, List<FrameStat> stats, SortedDictionary<int, byte[]> sheet)
    {
        var o = new List<string>();
        // times from the recording's start mark (start-ns of session.txt is the capture clock's origin)
        if (input.FirstOrDefault(e => e.Kind == "mark" && e.Data.StartsWith("start", StringComparison.Ordinal)) is { Kind: not null } m)
        {
            startNs = m.Ns;
        }

        List<string> start = ContextSection(dir, false);
        var ctx = input.Where(e => e.Kind == "ctx").ToList();
        o.Add("Where:");
        if (start.Count == 0 && ctx.Count == 0)
        {
            o.Add("  (no context.txt: a capture from an older build)");
        }

        foreach (InputEvent e in ctx)
        {
            o.Add(FormattableString.Invariant($"  {(e.Ns - startNs) / 1e9:+0.0;-0.0} s: {e.Data}"));
        }

        foreach (string? l in start.Where(l => l.StartsWith("process: ", StringComparison.Ordinal)))
        {
            o.Add("  " + l);
        }

        List<string> stop = ContextSection(dir, true);
        string? stopWhere = stop.FirstOrDefault(l => l.StartsWith("where: ", StringComparison.Ordinal));
        if (stopWhere != null)
        {
            o.Add($"  at the stop: {stopWhere["where: ".Length..]}");
        }

        if (ResolutionText(start, stop) is { } resolution)
        {
            o.Add("  internal resolution: " + resolution);
        }

        if (start.FirstOrDefault(l => l.StartsWith(CaptureContext.PresentationPrefix, StringComparison.Ordinal)) is { } presentation)
        {
            o.Add("  presentation: " + presentation[CaptureContext.PresentationPrefix.Length..]);
        }

        // the stop's: it has the ones made during the recording
        if ((stop.FirstOrDefault(l => l.StartsWith(CaptureContext.SwapchainPrefix, StringComparison.Ordinal))
                ?? start.FirstOrDefault(l => l.StartsWith(CaptureContext.SwapchainPrefix, StringComparison.Ordinal))) is { } swapchain)
        {
            o.Add("  swapchain: " + swapchain[CaptureContext.SwapchainPrefix.Length..]);
        }

        if ((stop.FirstOrDefault(l => l.StartsWith(CaptureContext.MovieTexturePrefix, StringComparison.Ordinal))
                ?? start.FirstOrDefault(l => l.StartsWith(CaptureContext.MovieTexturePrefix, StringComparison.Ordinal))) is { } movieTexture)
        {
            o.Add("  movie texture: " + movieTexture[CaptureContext.MovieTexturePrefix.Length..]);
        }

        // what the capture's save state (state_start.vss) was saved with: a state that does not load on another
        // computer is explained from the report alone
        if (start.FirstOrDefault(l => l.StartsWith(CaptureContext.StateSetupPrefix, StringComparison.Ordinal)) is { } setup)
        {
            o.Add("  save state setup: " + setup[CaptureContext.StateSetupPrefix.Length..]);
        }

        // the save state the session comes from, at the stop if a load happened during the recording, else at the start
        if ((stop.LastOrDefault(l => l.StartsWith(CaptureContext.StateOriginPrefix, StringComparison.Ordinal))
                ?? start.LastOrDefault(l => l.StartsWith(CaptureContext.StateOriginPrefix, StringComparison.Ordinal))) is { } origin)
        {
            o.Add("  " + origin);
        }

        // the last save state load's module check (refused, or loaded after unloading preloads the state did not have),
        // at the stop if a load happened during the recording, else at the start
        if ((stop.LastOrDefault(l => l.StartsWith(CaptureContext.StateModuleCheckPrefix, StringComparison.Ordinal))
                ?? start.LastOrDefault(l => l.StartsWith(CaptureContext.StateModuleCheckPrefix, StringComparison.Ordinal))) is { } stateModules)
        {
            o.Add("  last save state load: " + stateModules[CaptureContext.StateModuleCheckPrefix.Length..]);
        }

        if (sheet.Count > 0)
        {
            int rows = (sheet.Count + SheetCols - 1) / SheetCols;
            byte[] img = new byte[SheetW * SheetCols * SheetH * rows * 4];
            int k = 0;
            var times = new List<string>();
            foreach ((int idx, byte[]? cell) in sheet)
            {
                int cx = k % SheetCols, cy = k / SheetCols;
                for (int y = 0; y < SheetH; y++)
                {
                    cell.AsSpan(y * SheetW * 4, SheetW * 4).CopyTo(img.AsSpan(((cy * SheetH + y) * SheetW * SheetCols + cx * SheetW) * 4));
                }

                times.Add(FormattableString.Invariant($"{(stats[idx].F.Info.PresentNs - startNs) / 1e9:+0.0;-0.0}"));
                k++;
            }
            try
            {
                CapturePng.Write(Path.Combine(dir, "frames.png"), img, SheetW * SheetCols, SheetH * rows);
                o.Add($"  contact sheet: frames.png ({sheet.Count} frames across the recording, left to right then down, at {string.Join(" ", times)} s)");
            }
            catch (IOException e)
            {
                o.Add($"  contact sheet not written: {e.Message}");
            }
        }

        string before = Path.Combine(dir, "input_before.tsv");
        if (File.Exists(before))
        {
            var ev = File.ReadLines(before).Select(InputEvent.Parse).OfType<InputEvent>().ToList();
            o.Add(ev.Count == 0 ? "  input before the recording: none (no button or touch change since the game started)" : "  input before the recording (the last changes, input_before.tsv):");
            foreach (InputEvent e in ev.TakeLast(8))
            {
                o.Add(FormattableString.Invariant($"    {(e.Ns - startNs) / 1e9:+0.0;-0.0} s: {e.Kind} {DescribeInput(e)}"));
            }
        }
        return o;
    }

    /// <summary>Each finding's frame with two before and two after, side by side (240x136 each), the finding in the
    /// middle with a red border. One pass over the file decodes the pictures needed.</summary>
    private static void WriteStrips(string framesPath, List<(Finding F, string Path)> strips, CancellationToken cancel)
    {
        const int CellWidth = 240, CellHeight = 136, Columns = 5;
        var need = new HashSet<int>(strips.SelectMany(s => Enumerable.Range(s.F.Index - 2, Columns)));
        var cells = new Dictionary<int, byte[]>();
        int i = 0;
        int last = need.Max();
        foreach ((FramesFile.Frame _, (byte[] Rgba, int W, int H)? pic) in FramesFile.ReadAll(framesPath))
        {
            cancel.ThrowIfCancellationRequested();
            if (i > last)
            {
                break; // the pictures after the last finding are not needed
            }

            if (need.Contains(i) && pic is { } p)
            {
                cells[i] = Downscale(p.Rgba, p.W, p.H, CellWidth, CellHeight);
            }

            i++;
        }
        foreach ((Finding? f, string? path) in strips)
        {
            byte[] img = new byte[CellWidth * Columns * CellHeight * 4];
            for (int c = 0; c < Columns; c++)
            {
                if (!cells.TryGetValue(f.Index - 2 + c, out byte[]? cell))
                {
                    continue;
                }

                for (int y = 0; y < CellHeight; y++)
                {
                    cell.AsSpan(y * CellWidth * 4, CellWidth * 4).CopyTo(img.AsSpan((y * CellWidth * Columns + c * CellWidth) * 4));
                }

                if (c == 2)
                {
                    for (int y = 0; y < CellHeight; y++)
                    {
                        for (int x = 0; x < CellWidth; x++)
                        {
                            if (y < 3 || y >= CellHeight - 3 || x < 3 || x >= CellWidth - 3)
                            {
                                int o = (y * CellWidth * Columns + c * CellWidth + x) * 4;
                                img[o] = 255;
                                img[o + 1] = 0;
                                img[o + 2] = 0;
                            }
                        }
                    }
                }
            }
            CapturePng.Write(path, img, CellWidth * Columns, CellHeight);
        }
    }
}
