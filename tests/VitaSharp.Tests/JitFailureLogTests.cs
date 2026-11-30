using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Backends;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// A block the JIT cannot compile stays interpreted, and the failure is in the log (so in the F8 report): the JIT
/// worker and the code precompilation wrote it only to the console, which no capture keeps.
/// </summary>
[Collection("guest")]
public sealed class JitFailureLogTests(GuestMemoryFixture fixture)
{
    /// <summary>A failure type only these tests throw (the log says each type once per process).</summary>
    private sealed class WorkerCompileFailure(string message) : Exception(message)
    {
    }

    private sealed class PrecompileFailure(string message) : Exception(message)
    {
    }

    /// <summary>Collects the messages while installed, passing them on to the sink it replaced.</summary>
    private sealed class CollectingSink(ILogSink? next) : ILogSink
    {
        private readonly List<string> _messages = [];

        public void Write(LogLevel level, string thread, string message)
        {
            lock (_messages)
            {
                _messages.Add(message);
            }

            next?.Write(level, thread, message);
        }

        public bool Contains(string text)
        {
            lock (_messages)
            {
                return _messages.Exists(m => m.Contains(text, StringComparison.Ordinal));
            }
        }
    }

    private uint WriteBlock()
    {
        uint code = fixture.Memory.Alloc(16, "jit failure block");
        GuestMemory.W32(code, 0xE2800001); // add r0, r0, #1
        GuestMemory.W32(code + 4, 0xEF000002); // svc #2
        return code;
    }

    [Fact]
    public void AWorkerCompileFailureLeavesTheBlockInterpretedAndIsInTheLog()
    {
        Block block = new BlockCache().Get(WriteBlock(), false);
        ILogSink? saved = Log.Sink;
        var sink = new CollectingSink(saved);
        Log.Sink = sink;
        try
        {
            Jit.CompileOnWorker(block, _ => throw new WorkerCompileFailure("injected backend failure"));
        }
        finally
        {
            Log.Sink = saved;
        }

        Assert.Equal(3, block.JitState);
        Assert.True(sink.Contains("WorkerCompileFailure injected backend failure"), "the worker's compile failure is not in the log");
    }

    [Fact]
    public void APrecompileFailureIsInTheLog()
    {
        if (!NativeX64Compiler.Instance.IsSupported && !NativeArm64Compiler.Instance.IsSupported)
        {
            return;
        }

        uint code = WriteBlock();
        using JitTestState.Scope jitOn = JitTestState.Enable();
        string oldMode = Jit.Mode;
        var budget = new CodePrecompiler.BackgroundBudget(1)
        {
            Translating = () => throw new PrecompileFailure("injected translation failure"),
        };
        ILogSink? saved = Log.Sink;
        var sink = new CollectingSink(saved);
        Log.Sink = sink;
        CodePrecompiler? run = null;
        try
        {
            Assert.True(Jit.Select("native"));
            List<((uint Pc, bool Thumb) Target, CodePrecompiler.Priority Priority)> seeds = [((code, false), CodePrecompiler.Priority.Frontier)];
            run = CodePrecompiler.Run(new BlockCache(), AddressSpace.Current, seeds, null, null, 1, null, CancellationToken.None, budget: budget);
            Assert.True(run.WaitFinished(TimeSpan.FromMinutes(1)), "the precompilation did not finish");
        }
        finally
        {
            Log.Sink = saved;
            run?.Stop();
            Jit.Select(oldMode);
        }

        Assert.True(sink.Contains("PrecompileFailure injected translation failure"), "the precompile failure is not in the log");
    }
}
