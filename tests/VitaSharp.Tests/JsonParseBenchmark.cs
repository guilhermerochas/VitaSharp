using System.Diagnostics;
using System.Text;
using Xunit.Abstractions;

namespace VitaSharp.Tests;

/// <summary>
/// The sceJson parse of a document of about 1,000 values (integers, reals, strings, small objects and arrays) through
/// the HLE, on a guest thread with the test MemAllocator, as <see cref="JsonHleTests"/> runs it: prints the median time
/// per parse over several runs. Used to compare the parse path's stack-mark handling (a try/finally per value or one at
/// the entry). Prints the numbers, asserts only that every parse succeeded. Slow: not in the default suite.
/// </summary>
[Collection("guest")]
[Trait("Category", "Slow")]
public sealed class JsonParseBenchmark(GuestMemoryFixture fixture, ITestOutputHelper output)
{
    private const int Runs = 12;
    private const int ParsesPerRun = 30;

    private static string Document()
    {
        var text = new StringBuilder("[");
        for (int i = 0; i < 200; i++)
        {
            if (i > 0)
            {
                text.Append(',');
            }

            text.Append($"{i},-{i * 7},{i}.25e1,\"s{i}\",{{\"k\":[{i},true,null]}}");
        }

        return text.Append(']').ToString();
    }

    [Fact]
    public void ParseOfAThousandValues()
    {
        byte[] document = Encoding.UTF8.GetBytes(Document());
        var perParse = new List<double>();
        using var harness = new JsonHarness(fixture, null);
        for (int run = 0; run < Runs; run++)
        {
            harness.Run(useLle: false, d =>
            {
                d.Init();
                uint text = harness.GameCString(document);
                var watch = new Stopwatch();
                for (int i = 0; i < ParsesPerRun; i++)
                {
                    uint value = d.NewValue();
                    watch.Restart();
                    uint result = d.Call(JsonDriver.ParseBuf, value, text, (uint)document.Length);
                    watch.Stop();
                    Assert.True(result == 0, $"parse {i} of run {run}: 0x{result:X8}");
                    perParse.Add(watch.Elapsed.TotalMicroseconds);
                }

                // each run starts from a cleared arena: the library ends with it
                d.Terminate();
            });
        }

        perParse.Sort();
        output.WriteLine($"json parse of ~1000 values: median {perParse[perParse.Count / 2]:F1} us, p10 {perParse[perParse.Count / 10]:F1} us, p90 {perParse[perParse.Count * 9 / 10]:F1} us over {perParse.Count} parses");
    }
}
