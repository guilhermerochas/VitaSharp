using VitaSharp.Core.Capture;
using VitaSharp.Core.Gpu;
using VitaSharp.Desktop;

namespace VitaSharp.Tests;

/// <summary>
/// The local GPU-dump regression run (<c>framecorpus</c>, FifoCI locally) and the capture's per-present hash table
/// (<c>frames.tsv</c>): the hash of a picture, the comparison of two tables, and on the software Vulkan device a
/// synthetic dump (the <see cref="FlashScene"/>) replayed, hashed, set against the previous table and changed by a
/// renderer switch.
/// </summary>
[Collection("guest")]
public sealed class FrameCorpusTests(GuestMemoryFixture fx)
{
    private static byte[] Picture(int w, int h, byte value)
    {
        var rgba = new byte[w * h * 4];
        Array.Fill(rgba, value);
        return rgba;
    }

    [Fact]
    public void TheHashIgnoresAlphaAndSeesEveryColourAndTheSize()
    {
        byte[] a = Picture(40, 30, 0x80);
        ulong hash = FrameHash.Of(a, 40, 30);
        byte[] alpha = (byte[])a.Clone();
        alpha[3] = 0;
        alpha[a.Length - 1] = 7;
        Assert.Equal(hash, FrameHash.Of(alpha, 40, 30));
        for (int channel = 0; channel < 3; channel++)
        {
            byte[] last = (byte[])a.Clone();
            last[a.Length - 4 + channel] ^= 1; // the last pixel, past the first block of 1024
            Assert.NotEqual(hash, FrameHash.Of(last, 40, 30));
        }

        Assert.NotEqual(hash, FrameHash.Of(a, 30, 40));
    }

    [Fact]
    public void TheCapturesTableIsReadBackByPresent()
    {
        string path = Path.Combine(Path.GetTempPath(), "vitasharp-frames-" + Guid.NewGuid().ToString("N") + ".tsv");
        try
        {
            FrameHash.Write(path, [new FrameHash.Row(10, 3, true, 64, 64, 0x1234), new FrameHash.Row(11, 4, false, 64, 64, 0xFEDCBA9876543210)]);
            Dictionary<long, (int Width, int Height, ulong Hash)> read = FrameHash.Read(path);
            Assert.Equal((64, 64, 0x1234UL), read[10]);
            Assert.Equal(0xFEDCBA9876543210UL, read[11].Hash);
            Assert.Equal("yes", FrameCorpus.AsRecorded(read, 10, 64, 64, 0x1234));
            Assert.Equal("no", FrameCorpus.AsRecorded(read, 10, 64, 64, 0x1235));
            Assert.Equal("size", FrameCorpus.AsRecorded(read, 10, 960, 544, 0x1234));
            Assert.Equal("-", FrameCorpus.AsRecorded(read, 12, 64, 64, 0x1234));
            Assert.Empty(FrameHash.Read(path + ".absent"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ReportLineSaysHowManyPresentedPicturesAreFramesOfTheDump()
    {
        var dump = new Dictionary<long, int> { [5] = 1, [6] = 2, [7] = 3 };
        string line = CaptureAnalyzer.PresentedHashesLine(dump, [new FrameHash.Row(4, 1, true, 1, 1, 1), new FrameHash.Row(5, 2, false, 1, 1, 2), new FrameHash.Row(6, 3, false, 1, 1, 3)]);
        Assert.Equal("gpu dump frames: 3, presented hashes in frames.tsv (xxh3 per present: 3 pictures, 2 of them frames of the dump)", line);
    }

    private static FrameCorpus.Table Table(string device, params FrameCorpus.Entry[] rows)
    {
        var t = new FrameCorpus.Table { Comment = $"framecorpus 2026-11-30 00:00:00; device {device}; runs 2" };
        t.Rows.AddRange(rows);
        return t;
    }

    private static FrameCorpus.Entry E(string dump, long frame, string hash, bool stable = true, string dumpHash = "d1") => new("PCSA00000", dump, dumpHash, frame, hash, stable, "-");

    [Fact]
    public void TheComparisonListsChangedMissingAndNewFramesAndLeavesUnstableOnesOut()
    {
        FrameCorpus.Table old = Table("sw", E("a/gpu.vsgd", 1, "11"), E("a/gpu.vsgd", 2, "22"), E("a/gpu.vsgd", 3, "33", stable: false), E("a/gpu.vsgd", 4, "44"),
            E("gone/gpu.vsgd", 1, "aa"), E("b/gpu.vsgd", 1, "bb"));
        FrameCorpus.Table same = Table("sw", E("a/gpu.vsgd", 1, "11"), E("a/gpu.vsgd", 2, "22"), E("a/gpu.vsgd", 3, "39"), E("a/gpu.vsgd", 4, "44"), E("b/gpu.vsgd", 1, "bb"));
        FrameCorpus.Comparison unchanged = FrameCorpus.Compare(old, same);
        Assert.False(unchanged.Changed, unchanged.Describe("old"));
        Assert.Equal(4, unchanged.Same);
        Assert.Equal(1, unchanged.Unstable);
        Assert.Equal(["gone/gpu.vsgd"], unchanged.RemovedDumps);

        FrameCorpus.Table changed = Table("sw", E("a/gpu.vsgd", 1, "11"), E("a/gpu.vsgd", 2, "2f"), E("a/gpu.vsgd", 3, "33"), E("a/gpu.vsgd", 5, "55"),
            E("b/gpu.vsgd", 1, "b0", dumpHash: "d2"), E("c/gpu.vsgd", 1, "cc"));
        FrameCorpus.Comparison result = FrameCorpus.Compare(old, changed);
        Assert.True(result.Changed);
        (FrameCorpus.Entry o, FrameCorpus.Entry n) = Assert.Single(result.ChangedFrames);
        Assert.Equal((2L, "22", "2f"), (n.Frame, o.Hash, n.Hash));
        Assert.Equal(4L, Assert.Single(result.MissingFrames).Frame);
        Assert.Equal(5L, Assert.Single(result.NewFrames).Frame);
        Assert.Equal(["b/gpu.vsgd"], result.ReplacedDumps); // a new dump file: its frames are not the renderer's change
        Assert.Equal(["c/gpu.vsgd"], result.NewDumps);
        Assert.Null(result.DeviceNote);
        string text = result.Describe("old.tsv");
        Assert.Contains("changed PCSA00000 a/gpu.vsgd frame 2: 22 -> 2f", text, StringComparison.Ordinal);
        Assert.Contains("-> CHANGED", text, StringComparison.Ordinal);

        Assert.NotNull(FrameCorpus.Compare(old, Table("other", E("a/gpu.vsgd", 1, "11"))).DeviceNote);
    }

    [Fact]
    public void ATableIsWrittenAndReadBack()
    {
        string path = Path.Combine(Path.GetTempPath(), "vitasharp-corpus-" + Guid.NewGuid().ToString("N") + ".tsv");
        try
        {
            FrameCorpus.Table t = Table("sw", E("a/gpu.vsgd", 1, "11"), E("a/gpu.vsgd", 2, "22", stable: false), E("x.vsgd", -1, "replay-failed"));
            t.Write(path);
            FrameCorpus.Table read = FrameCorpus.Table.Read(path);
            Assert.Equal(t.Comment, read.Comment);
            Assert.Equal(t.Rows, read.Rows);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static List<FlashScene.Hud> Steady() => Enumerable.Repeat(FlashScene.Hud.Drawn, 8).ToList();

    /// <summary>The capture's analysis writes frames.tsv (one hash per presented picture) and the report says so.</summary>
    [SoftwareVulkanFact]
    public void TheCaptureAnalysisWritesThePresentedHashes()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        using var h = new HleHarness(fx, "framecorpus1");
        string capture = Path.Combine(h.Root, "PCSA00000_20261130_000000_tudo");
        FlashScene.CaptureFolder(h, capture, Steady());
        string report = CaptureAnalyzer.Analyze(capture, quiet: true);
        Assert.Contains("gpu dump frames: ", report, StringComparison.Ordinal);
        Assert.Contains("presented hashes in frames.tsv", report, StringComparison.Ordinal);
        Dictionary<long, (int Width, int Height, ulong Hash)> hashes = FrameHash.Read(Path.Combine(capture, FrameHash.FileName));
        Assert.True(hashes.Count >= 8, $"{hashes.Count} hashes");
        // the same picture over the steady frames: one hash for all but the first frames
        Assert.True(hashes.Values.Select(v => v.Hash).Distinct().Count() <= 2, string.Join(",", hashes.Values.Select(v => FrameHash.Format(v.Hash))));
    }

    /// <summary>framecorpus over a corpus folder holding one synthetic capture: the first run is the baseline (exit 0,
    /// every frame stable over its 2 replays), a second run of the same build is the same (exit 0), and a run with a
    /// renderer switch that paints the scene's fragment program one colour lists the changed frames (exit 1).</summary>
    [SoftwareVulkanFact]
    public void TheCorpusRunFindsTheFramesARendererChangeChanged()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        using var h = new HleHarness(fx, "framecorpus2");
        string corpus = Path.Combine(h.Root, "corpus"), tables = Path.Combine(h.Root, "tables");
        string capture = Path.Combine(corpus, "PCSA00000_20261130_000001_tudo");
        FlashScene.CaptureFolder(h, capture, Steady());
        CaptureAnalyzer.Analyze(capture, quiet: true); // frames.tsv: the as_recorded column
        ulong fragmentHash = 0;
        using (var reader = new GpuDumpReader(Path.Combine(capture, "gpu.vsgd")))
        {
            while (fragmentHash == 0 && reader.Next())
            {
                if (reader.Command is DrawCommand { FragmentProgram.Info: { } info })
                {
                    fragmentHash = info.Program.Hash;
                }
            }
        }

        Assert.NotEqual(0UL, fragmentHash);
        string[] common = ["framecorpus", $"--corpus={corpus}", $"--out={tables}"];
        DesktopProcess.Result first = DesktopProcess.Run(h.Root, [.. common, "--runs=2"], timeoutMs: 300_000);
        Assert.True(first.ExitCode == 0, first.Output);
        Assert.Contains("this one is the baseline", first.Output, StringComparison.Ordinal);
        string baseline = Assert.Single(Directory.GetFiles(tables, "*.tsv"));
        FrameCorpus.Table table = FrameCorpus.Table.Read(baseline);
        Assert.True(table.Rows.Count >= 8, first.Output);
        Assert.All(table.Rows, e => Assert.True(e.Stable && e.Frame >= 0 && e.Dump == "PCSA00000_20261130_000001_tudo/gpu.vsgd", e.ToString()));
        Assert.Contains(table.Rows, e => e.AsRecorded != "-");

        DesktopProcess.Result again = DesktopProcess.Run(h.Root, [.. common, "--runs=1"], timeoutMs: 300_000);
        Assert.True(again.ExitCode == 0, again.Output);
        Assert.Contains("0 changed, 0 missing, 0 new", again.Output, StringComparison.Ordinal);

        string solid = $"--env={VitaSharp.Core.Util.EnvVars.DebugFs}={fragmentHash:X16}:vec4(0.0, 1.0, 0.0, 1.0)";
        DesktopProcess.Result changed = DesktopProcess.Run(h.Root, [.. common, "--runs=1", solid], timeoutMs: 300_000);
        Assert.True(changed.ExitCode == 1, changed.Output);
        Assert.Contains("-> CHANGED", changed.Output, StringComparison.Ordinal);
        Assert.Contains("changed PCSA00000 PCSA00000_20261130_000001_tudo/gpu.vsgd frame ", changed.Output, StringComparison.Ordinal);
        Assert.Equal(3, Directory.GetFiles(tables, "*.tsv").Length);
    }
}
