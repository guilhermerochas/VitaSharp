using System.Reflection;
using System.Text.RegularExpressions;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// The keys of the measurement builds and of the GLSL compiler that are gone: what they turned on is fixed per system now (PhoneDefaultsTests), or
/// the measurement is closed. A value left in an old config/env.txt must change nothing, so no source names them. The
/// names are built here in two parts: this file is not a reader.
/// </summary>
public sealed class RemovedKeysTests
{
    private const string Prefix = "VITASHARP_";

    private static string[] KeyNames() =>
        [.. typeof(EnvVars).GetFields(BindingFlags.Public | BindingFlags.Static).Select(static field => field.GetRawConstantValue()).OfType<string>()];

    private static bool IsBuildOutput(string file)
    {
        string[] folders = file.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return folders.Contains("obj") || folders.Contains("bin");
    }

    [Theory]
    [InlineData("JIT_SRA")]
    [InlineData("JIT_NFLAGS")]
    [InlineData("JIT_VFP64")]
    [InlineData("GXM_INDEX_SCAN")]
    [InlineData("UB_REUSE")]
    [InlineData("GPU_PREFETCH")]
    [InlineData("GXM_GUEST_BINDINGS")]
    [InlineData("GXM_GUEST_SETALLUB")]
    [InlineData("GXM_HELD_PAGES")]
    [InlineData("SNAPSHOT_SLOTS")]
    [InlineData("COVERED_DEMAND_RUNS")]
    [InlineData("MEASURE_GEOMETRY_ONCE")]
    [InlineData("GC_PACE_NICE")]
    [InlineData("SHADERC_OPT")]
    [InlineData("SHADERC_WARM")]
    [InlineData("INDEX_RANGE_MEMO")]
    [InlineData("VK_DIRECT")]
    [InlineData("VARYING_TRIM")]
    [InlineData("VERTEX_CACHE_SMALL")]
    [InlineData("VERTEX_CACHE_SMALL_MIN")]
    [InlineData("PRECOMPILE_IDLE")]
    [InlineData("ANDROID_HELPERS")]
    [InlineData("IDLE_SAVINGS")]
    [InlineData("JIT_GAME_FIRST")]
    [InlineData("THREAD_SPACES")]
    [InlineData("PREFETCH_SETTLED")]
    [InlineData("INDEX_RANGE_CARRY")]
    public void NothingReadsARemovedKey(string suffix)
    {
        string name = Prefix + suffix;
        Assert.DoesNotContain(name, KeyNames());
        var mention = new Regex(Regex.Escape(name) + "(?![A-Z0-9_])", RegexOptions.CultureInvariant);
        string sources = Path.Combine(TestRepoRoot.Get(), "src");
        string[] readers =
        [
            .. Directory.EnumerateFiles(sources, "*.cs", SearchOption.AllDirectories)
                .Select(file => Path.GetRelativePath(sources, file))
                .Where(file => !IsBuildOutput(file) && mention.IsMatch(File.ReadAllText(Path.Combine(sources, file)))),
        ];
        Assert.Empty(readers);
    }

    /// <summary>The index range memo was measured on the phone with no gain (01/01/2027: 49.3 against 49.6 fps, the same time
    /// per draw with 58% fewer indices read) and is gone: the log's and F8's PERF measure keys and PERF index range lines
    /// no longer name it.</summary>
    [Fact]
    public void TheLogLinesNameNoRemovedMeasureKey()
    {
        string removed = Prefix + "INDEX_RANGE_MEMO";
        Assert.DoesNotContain(removed, MeasureKeys.Line(null));
        Assert.DoesNotContain(removed, VitaSharp.Core.Gpu.IndexRangeStats.Line(1));
    }

    /// <summary>The way back of what Android has on by default, and the diagnostics.</summary>
    [Theory]
    [InlineData("PRESENT_THREAD")]
    [InlineData("ANDROID_GXM_THREAD")]
    [InlineData("SCHED_STARVED_PICK")]
    [InlineData("SCHED_MIN_HOLD")]
    [InlineData("GC_PACE")]
    [InlineData("GC_TRACE")]
    [InlineData("DRAW_STAGES")]
    [InlineData("HLE_SPLIT")]
    [InlineData("MEASURE_RES_SCALE")]
    [InlineData("PRESENT_PREROTATE")]
    public void TheOtherKeysStay(string suffix)
    {
        Assert.Contains(Prefix + suffix, KeyNames());
    }
}
