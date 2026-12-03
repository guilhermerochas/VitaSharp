using VitaSharp.Core.Capture;
using VitaSharp.Core.Memory;

namespace VitaSharp.PerfTools.Commands;

/// <summary>
/// <c>arm64-blocks &lt;folder|zip&gt; [--top 30]</c>: what the hot blocks of an F8 capture cost in the ARM64 backend, on
/// any host (docs/notes/cpu-phases.md). Reads the capture and writes nothing.
/// </summary>
internal sealed class Arm64BlocksCommand : IPerfCommand
{
    public string Name => "arm64-blocks";
    public string Summary => "ARM64 instructions of the hot blocks of a Gravar tudo capture";

    public void PrintUsage()
    {
        Console.WriteLine("vitasharp-perf arm64-blocks <capture folder|zip> [--top 30]");
        Console.WriteLine("  per hot block: the ARM64 instructions the phone's backend runs for it, by kind (counted, not timed)");
    }

    public int Run(PerfArgs perfArgs)
    {
        if (perfArgs.Positional.Count < 1)
        {
            throw new PerfArgsException("arm64-blocks: a capture folder (or its .zip) is required");
        }

        string path = Path.GetFullPath(perfArgs.Positional[0]);
        if (!File.Exists(path) && !Directory.Exists(path))
        {
            throw new PerfArgsException($"arm64-blocks: {path} not found");
        }

        try
        {
            Console.Write(CaptureBlockCosts.Report(path, new GuestMemory(), (int)perfArgs.Double("--top", 30)));
            return 0;
        }
        catch (InvalidDataException e)
        {
            throw new PerfArgsException($"arm64-blocks: {e.Message}");
        }
    }
}
