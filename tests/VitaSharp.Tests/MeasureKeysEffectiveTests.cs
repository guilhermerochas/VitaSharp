using VitaSharp.Core.Capture;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>The PERF measure keys line of the log and of an F8 capture: the turn made by the renderer, the geometry kept,
/// the surface's size and the internal resolution in effect, then the value asked for. All fail without the fix: the line
/// did not name these keys.</summary>
[Collection("guest")]
public sealed class MeasureKeysEffectiveTests(GuestMemoryFixture fixture) : IDisposable
{
    private static readonly string[] s_keys =
        [EnvVars.PresentPrerotate, EnvVars.MeasureGeometryOnce, EnvVars.AndroidSurfaceSize, EnvVars.MeasureResScale];

    private readonly string?[] _saved = [.. s_keys.Select(Environment.GetEnvironmentVariable)];

    public void Dispose()
    {
        Ask(_saved);
    }

    private static void Ask(params string?[] values)
    {
        for (int i = 0; i < s_keys.Length; i++)
        {
            Environment.SetEnvironmentVariable(s_keys[i], values[i]);
        }
    }

    private sealed class Display(string? turn, bool once, float scale) : IGpuBackend
    {
        public long PresentCount => 0;

        public string? PresentTurn => turn;

        public bool GeometryOnce => once;

        public float InternalScale => scale;

        public byte[]? ExportDumpState() => null;

        public void Execute(GpuCommand command)
        {
        }

        public void Dispose()
        {
        }
    }

    private void KeysSay(IGpuBackend? backend, string expected)
    {
        using var harness = new HleHarness(fixture, "measurekeys");
        harness.Emu.Gpu.Backend = backend;
        try
        {
            string[] log = [.. SessionReport.PeriodicLines(harness.Emu)];
            string[] context = CaptureContext.Describe(harness.Emu, "stop").Split('\n');
            Assert.Contains(log, l => l.StartsWith("PERF measure keys: ", StringComparison.Ordinal) && l.Contains(expected, StringComparison.Ordinal));
            Assert.Contains(context, l => l.StartsWith("PERF measure keys: ", StringComparison.Ordinal) && l.Contains(expected, StringComparison.Ordinal));
        }
        finally
        {
            harness.Emu.Gpu.Backend = null;
        }
    }

    [Fact]
    public void WithoutTheKeysTheLineSaysTheDefaults()
    {
        Ask(null, null, null, null);
        KeysSay(new Display("off", false, 1f), ", VITASHARP_PRESENT_PREROTATE off, VITASHARP_MEASURE_GEOMETRY_ONCE off, "
            + "VITASHARP_ANDROID_SURFACE_SIZE the window's own, VITASHARP_MEASURE_RES_SCALE 1x, ");
        KeysSay(null, ", VITASHARP_PRESENT_PREROTATE no window, VITASHARP_MEASURE_GEOMETRY_ONCE off, "
            + "VITASHARP_ANDROID_SURFACE_SIZE the window's own, VITASHARP_MEASURE_RES_SCALE no renderer, ");
    }

    [Fact]
    public void TheLineSaysTheStateInEffect()
    {
        Ask("1", "1", null, "0.5");
        KeysSay(new Display("on, 90 degrees", true, 0.5f), ", VITASHARP_PRESENT_PREROTATE on, 90 degrees (asked 1), "
            + "VITASHARP_MEASURE_GEOMETRY_ONCE on (asked 1), VITASHARP_ANDROID_SURFACE_SIZE the window's own, VITASHARP_MEASURE_RES_SCALE 0.5x (asked 0.5), ");
    }

    /// <summary>Asked for and not in effect: an upright display, a host without the surface's key, and a resolution
    /// chosen in the menu afterwards.</summary>
    [Fact]
    public void AKeyThatIsNotInEffectIsSaidSo()
    {
        Ask("1", "yes", "game", "0.5");
        KeysSay(new Display("off: the display is not turned", false, 2f), ", VITASHARP_PRESENT_PREROTATE off: the display is not turned (asked 1), "
            + "VITASHARP_MEASURE_GEOMETRY_ONCE off (asked yes), VITASHARP_ANDROID_SURFACE_SIZE the window's own (asked game), "
            + "VITASHARP_MEASURE_RES_SCALE 2x (asked 0.5), ");
    }
}
