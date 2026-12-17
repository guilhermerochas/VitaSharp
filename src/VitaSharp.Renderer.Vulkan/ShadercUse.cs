using Silk.NET.Shaderc;
using System.Diagnostics;
using System.Globalization;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>Who needs shaderc: the hash of the program (0: the hash of its GLSL is used) and why its SPIR-V is not made
/// without shaderc.</summary>
public readonly record struct ShadercNeed(ulong Hash, string? Reason);

/// <summary>Whether this process loaded shaderc, when and for what, for the log's session line and the F8 report. Any
/// thread.</summary>
internal sealed class ShadercUse
{
    private string? _loaded;
    private string? _failure;
    private string? _firstShader;

    /// <summary>This process's.</summary>
    public static ShadercUse Current { get; } = new();

    /// <summary>Loads the library for <paramref name="user"/> and remembers the first load, or why it failed.</summary>
    public Shaderc Load(string user, Func<Shaderc> load)
    {
        try
        {
            Shaderc api = load();
            Interlocked.CompareExchange(ref _loaded, $"at {Now()} by {user}", null);
            return api;
        }
        catch (Exception e)
        {
            Interlocked.CompareExchange(ref _failure, $"{e.Message} (needed at {Now()} by {user})", null);
            throw;
        }
    }

    /// <summary>A shader of the game was compiled in <paramref name="ticks"/>; only the first one is remembered.</summary>
    public void CountShader(string shader, long ticks)
    {
        if (_firstShader == null)
        {
            string text = string.Create(CultureInfo.InvariantCulture,
                $"{shader} at {Now()} on thread \"{Thread.CurrentThread.Name ?? "unnamed"}\", {ticks * 1000.0 / Stopwatch.Frequency:F1} ms");
            Interlocked.CompareExchange(ref _firstShader, text, null);
        }
    }

    public string Describe()
    {
        if (_loaded is { } loaded)
        {
            return $"shaderc library: loaded {loaded}; first shader that needed it: {_firstShader ?? "none"}";
        }

        return _failure is { } failure ? $"shaderc library: could not be loaded: {failure}" : "shaderc library: not loaded";
    }

    // the log's clock
    private static string Now() => DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
}
