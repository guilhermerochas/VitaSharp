using System.Collections;
using System.Reflection;
using VitaSharp.Core.Compat.Allegrex;
using VitaSharp.Core.Compat.Kernel;
using VitaSharp.Core.SaveState;
using static VitaSharp.Tests.AllegrexAsm;

namespace VitaSharp.Tests;

/// <summary>Save states of the compat core's kernel.</summary>
public partial class CompatKernelTests
{
    /// <summary>The kernel goes on in a new one, from its save state, again and again.</summary>
    protected bool Reloads { get; init; }

    /// <summary>The first stops are all reloaded, then one in many: some programs stop a hundred thousand times.</summary>
    private const int ReloadedStops = 60;
    private const int StopsBetweenReloads = 2000;

    private int _stops;

    private static byte[] Save(CompatKernel kernel)
    {
        SnapshotWriter writer = new();
        ((ISnapshotState)(object)kernel).SaveState(writer);
        return writer.Data.ToArray();
    }

    private void LoadState(byte[] state)
    {
        AllegrexCore core = new(_host);
        CompatKernel kernel = new(core, 333, _kernel.Hardware) { StandardOutput = _output };
        ((ISnapshotState)(object)kernel).LoadState(new SnapshotReader(state));
        (_core, _kernel) = (core, kernel);
    }

    private void Reload()
    {
        if (++_stops > ReloadedStops && _stops % StopsBetweenReloads != 0)
        {
            return;
        }

        byte[] state;
        try
        {
            state = Save(_kernel);
        }
        catch (SnapshotRetryException)
        {
            // ScePspemu has a request of the title's
            return;
        }

        CompatKernel before = _kernel;
        LoadState(state);
        CompatStateComparer.AssertSame(before, _kernel);
    }

    /// <summary>A title that plays, with a vblank handler and a thread asleep, up to its busy loop; the handler's count.</summary>
    private CompatPrxBuilder StartBusyTitle()
    {
        CompatPrxBuilder program = new("busy");
        program.Set(A0, 30).Set(A1, 0).Address(A2, "handler").Set(A3, 0).Call("InterruptManager", "sceKernelRegisterSubIntrHandler");
        program.Set(A0, 30).Set(A1, 0).Call("InterruptManager", "sceKernelEnableSubIntr");
        StartThread(program, "worker", 0x18);
        program.Set(A0, 0).Set(A1, 4096).Set(A2, 0).Call("sceAudio", "sceAudioChReserve");
        program.Set(A0, 0).Set(A1, 0x8000).Address(A2, "tone").Call("sceAudio", "sceAudioOutput");
        program.Code(Beq(Zero, Zero, -1), Nop);
        program.Label("handler").Address(T0, "count").Code(Lw(T1, T0, 0), Addiu(T1, T1, 1), Sw(T1, T0, 0), RType(0x08, 0, Ra, 0), Addiu(V0, Zero, 0));
        program.Label("worker").Set(A0, 5000).Call(Threads, "sceKernelDelayThread").Call(Threads, "sceKernelSleepThread");
        program.Text("name", "worker").Data("count", new byte[4]).Data("tone", new byte[4096 * 4]);
        Run(program, 333 * 1000);
        Assert.Contains("compat kernel: sound: mixer running", string.Join('\n', _kernel.DiagnosticLines()), StringComparison.Ordinal);
        return program;
    }

    /// <summary>One state loaded twice goes on the same way both times, with sound in the queue and interrupts to come.</summary>
    [Fact]
    public void AStateCanBeLoadedTwice()
    {
        CompatPrxBuilder program = StartBusyTitle();
        byte[] state = Save(_kernel);
        SnapshotWriter hardware = new();
        ((ISnapshotState)_kernel.Hardware).SaveState(hardware);
        byte[] memory = _host.Span(0x08000000, 0x2000000).ToArray();
        _kernel.Run(333 * 40_000);
        (long, uint, string) first = (_kernel.TimeUs, Word(program, "count"), string.Join('\n', _kernel.DiagnosticLines()));
        Assert.Equal(2u, first.Item2);

        for (int i = 0; i < 2; i++)
        {
            memory.CopyTo(_host.Span(0x08000000, memory.Length));
            ((ISnapshotState)_kernel.Hardware).LoadState(new SnapshotReader(hardware.Data.ToArray()));
            LoadState(state);
            _kernel.Run(333 * 40_000);
            Assert.Equal(first, (_kernel.TimeUs, Word(program, "count"), string.Join('\n', _kernel.DiagnosticLines())));
        }
    }

    /// <summary>A state cut anywhere is refused: the title stops and the F8 says why; a good one loads after it.</summary>
    [Fact]
    public void ADamagedStateIsRefused()
    {
        StartBusyTitle();
        byte[] state = Save(_kernel);
        for (int length = 0; length < state.Length; length += 1 + (state.Length / 50))
        {
            CompatKernel kernel = new(new AllegrexCore(_host), 333, _kernel.Hardware);
            Assert.ThrowsAny<SnapshotException>(() => ((ISnapshotState)(object)kernel).LoadState(new SnapshotReader(state[..length])));
            Assert.Equal(CompatKernelState.Failed, kernel.State);
            Assert.Contains("save state not loaded: ", kernel.DiagnosticLines()[0], StringComparison.Ordinal);
            Assert.Equal(0, kernel.Run(1000));
            ((ISnapshotState)(object)kernel).LoadState(new SnapshotReader(state));
            Assert.Equal(CompatKernelState.Running, kernel.State);
        }

        state[0]++;
        SnapshotException other = Assert.ThrowsAny<SnapshotException>(() => LoadState(state));
        Assert.Contains("version 4", other.Message, StringComparison.Ordinal);
    }

    /// <summary>With a request ScePspemu did not answer the save waits, and says for what.</summary>
    [Fact]
    public void APendingRequestHoldsTheSaveBack()
    {
        _host.Answers = false;
        StartTitle(ExitGame(new CompatPrxBuilder("title")).Build());

        SnapshotRetryException refused = Assert.Throws<SnapshotRetryException>(() => Save(_kernel));
        Assert.Contains("start ms0:/PSP/GAME/TEST/EBOOT.PBP", refused.Message, StringComparison.Ordinal);

        _host.AnswerAll();
        _host.Answers = true;
        RunKernel(1_000_000);
        Save(_kernel);
        Assert.Equal(CompatKernelState.Exited, _kernel.State);
    }

    /// <summary>The kernel's run; with <see cref="Reloads"/> in pieces, each on a kernel of its own, stopped also while every
    /// thread waits.</summary>
    private int RunKernel(int cycles)
    {
        if (!Reloads)
        {
            return _kernel.Run(cycles);
        }

        int done = 0;
        int piece = 1;
        for (int halts = 0; halts < 3000 && _kernel.State == CompatKernelState.Running;)
        {
            Reload();
            _kernel.HaltsWhenWaiting = true;
            int ran = _kernel.Run(Math.Min(piece, cycles - done));
            done += ran;
            piece = Math.Max(piece + 7, done / 8);
            if (done >= cycles)
            {
                break;
            }

            if (ran == 0)
            {
                halts++;
                // the title's own halt: until the hardware's next interrupt, in the kernel's whole microseconds
                long wake = _core.Halted ? Math.Min(_kernel.WakeNs, (_kernel.Hardware.NextEventNs + 999) / 1000 * 1000) : _kernel.WakeNs;
                if (wake == long.MaxValue)
                {
                    // ScePspemu's turn
                    break;
                }

                _kernel.Hardware.Advance(wake);
            }
        }

        Reload();
        return done;
    }
}

/// <summary>Every test of the kernel again, saved and loaded into a new kernel in the middle of all it does: each program must
/// end as if nothing happened.</summary>
public sealed class CompatKernelReloadTests : CompatKernelTests
{
    public CompatKernelReloadTests()
    {
        Reloads = true;
    }
}

/// <summary>Walks two kernels side by side: every field a save state has to bring back. A field that is forgotten in the
/// state differs here, with its name.</summary>
internal static class CompatStateComparer
{
    /// <summary>Set anew at each system call or not the title's.</summary>
    private static readonly HashSet<string> s_ignored = ["_refusedWait", "<HaltsWhenWaiting>k__BackingField", "<StandardOutput>k__BackingField", "_hardware", "_core"];

    public static void AssertSame(CompatKernel expected, CompatKernel actual)
    {
        Compare(expected, actual, "kernel", new Dictionary<object, object>(ReferenceEqualityComparer.Instance));
    }

    private static void Compare(object? expected, object? actual, string path, Dictionary<object, object> seen)
    {
        if (expected == null || actual == null)
        {
            Assert.True(expected == null && actual == null, $"{path}: {expected ?? "null"}, loaded {actual ?? "null"}");
            return;
        }

        Type type = expected.GetType();
        Assert.True(type == actual.GetType(), $"{path}: {type}, loaded {actual.GetType()}");
        if (type.IsPrimitive || type.IsEnum || expected is string)
        {
            Assert.True(expected.Equals(actual), $"{path}: {expected}, loaded {actual}");
            return;
        }

        if (!type.IsValueType)
        {
            if (seen.TryGetValue(expected, out object? known))
            {
                Assert.True(ReferenceEquals(known, actual), $"{path}: another object");
                return;
            }

            seen.Add(expected, actual);
        }

        if (expected is IEnumerable expectedItems)
        {
            object?[] left = [.. expectedItems.Cast<object?>()];
            object?[] right = [.. ((IEnumerable)actual).Cast<object?>()];
            Assert.True(left.Length == right.Length, $"{path}: {left.Length} items, loaded {right.Length}");
            for (int i = 0; i < left.Length; i++)
            {
                Compare(left[i], right[i], $"{path}[{i}]", seen);
            }

            return;
        }

        for (Type? declaring = type; declaring != null && declaring != typeof(object); declaring = declaring.BaseType)
        {
            foreach (FieldInfo field in declaring.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (!s_ignored.Contains(field.Name) && field.FieldType != typeof(object) && field.FieldType != typeof(CompatKernelMemory) && !typeof(Delegate).IsAssignableFrom(field.FieldType))
                {
                    Compare(field.GetValue(expected), field.GetValue(actual), $"{path}.{field.Name}", seen);
                }
            }
        }
    }
}
