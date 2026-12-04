using System.Globalization;
using VitaSharp.Core.Capture;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The notes of a .psp2dmp in an F8 capture (kernel_notes_start.txt / kernel_notes_stop.txt): read while the game runs, as text
/// that names nobody, one note's failure not taking the others. Before, only a core dump had them, which suspends the game.
/// </summary>
[Collection("guest")]
public sealed class CaptureKernelNotesTests(GuestMemoryFixture fixture) : IDisposable
{
    private const string UserName = "zelinda";

    private readonly HleHarness _harness = new(fixture, "capnotes");

    public void Dispose() => _harness.Dispose();

    private ThreadMgr User => _harness.Module<ThreadMgr>();

    private string Home => Path.Combine(_harness.Root, "Users", UserName);

    private CapturePrivacy Privacy => new(Path.Combine(Home, "VitaSharp"), Home, UserName, "ZELINDA-DESKTOP");

    private string Live() => SessionCapture.DescribeKernelNotes(_harness.Emu, Privacy);

    private static string Hex(int uid) => "uid=0x" + uid.ToString("X", CultureInfo.InvariantCulture);

    /// <summary>The lines of one note.</summary>
    private static string Section(string notes, string name)
    {
        int start = notes.IndexOf($"[{name}]", StringComparison.Ordinal);
        Assert.True(start >= 0, $"no {name} in the notes");
        int end = notes.IndexOf("\n[", start, StringComparison.Ordinal);
        return end < 0 ? notes[start..] : notes[start..end];
    }

    /// <summary>Records a capture around <paramref name="during"/>; its two files of notes.</summary>
    private string[] Record(Action? during = null)
    {
        IPresentTap? tap = null;
        using var capture = new SessionCapture(_harness.Emu, new SessionCaptureOptions
        {
            Root = Path.Combine(_harness.Root, "captures"),
            SetPresentTap = t => tap = t,
            StartState = false,
            GpuDump = false,
            Zip = false,
            Privacy = Privacy,
        });
        Assert.True(capture.Start("test"));
        Until(() => capture.IsRecording && tap != null, "the recording to start");
        during?.Invoke();
        Assert.True(capture.Stop("test end"));
        Assert.True(capture.Idle.Wait(120_000), "the recording was not saved");
        string[] files = Directory.GetFiles(capture.Dir!, "kernel_notes_*.txt").Order().ToArray();
        Assert.Equal(["kernel_notes_start.txt", "kernel_notes_stop.txt"], files.Select(Path.GetFileName));
        return files.Select(File.ReadAllText).ToArray();
    }

    /// <summary>A waiting thread, the semaphore it waits on and a fiber are in both files, and no name of the person, whole
    /// or cut by the room a note has for a name.</summary>
    [Fact]
    public void ACaptureHasTheNotesOfTheGameAndNamesNobody()
    {
        int sema = 0;
        string cut = new string('x', 31 - 5) + UserName; // the note has room for 31 letters: "zelin" is left
        GuestRun waiter = _harness.Start(_ =>
        {
            sema = Call(User, "sceKernelCreateSema", $"of {UserName}", 0u, 2, 5, 0u); // on its thread: an object of the process
            Call(User, "sceKernelWaitSema", sema, 3, new Ptr<uint>(0));
        }, cut);
        Until(() => waiter.Thread.Status == ThreadStatus.Waiting, "the thread waits");
        uint fiber = _harness.Alloc(0x80);
        uint name = _harness.Str("worker fiber");
        Assert.Equal(0, Call(_harness.Module<Fiber>(), "_sceFiberInitializeImpl", fiber, name, 0x82000001u, 0u, _harness.Alloc(0x1000), 0x1000u, 0u, 0u));

        string[] files = Record();

        Call(User, "sceKernelSignalSema", sema, 3);
        _harness.Join(waiter);
        foreach (string notes in files)
        {
            Assert.DoesNotContain("zelin", notes, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("not read", notes, StringComparison.Ordinal);
            string thread = Section(notes, "THREAD_INFO").Split(Environment.NewLine).Single(line => line.Contains(Hex(waiter.Thread.Uid) + " ", StringComparison.Ordinal));
            Assert.True(thread.StartsWith($"  {Hex(waiter.Thread.Uid)} name='{cut[..26]}<user>' attributes=", StringComparison.Ordinal), thread);
            string semaphore = Section(notes, "SEMAPHORE_INFO");
            Assert.Contains($"{Hex(sema)} name='of <user>' attributes=0x0 initial=0x2 count=0x2 max=0x5 waiting=0x1", semaphore, StringComparison.Ordinal);
            Assert.Contains($"waiting (pid, thread): 0x{_harness.Emu.Pid:X} 0x{waiter.Thread.Uid:X}", semaphore, StringComparison.Ordinal);
            Assert.Contains($"name='worker fiber' address=0x{fiber:X}", Section(notes, "FIBER_INFO"), StringComparison.Ordinal);
            Assert.Contains("[MODULE_INFO]", notes, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void WithoutAGameTheCaptureSaysSo()
    {
        _harness.Emu.IsShell = true;
        Assert.All(Record(), notes => Assert.Equal("(no game open)", notes.Trim()));
    }

    [Fact]
    public void EveryThreadOfManyIsThere()
    {
        List<GuestThread> threads = [];
        for (int i = 0; i < 300; i++)
        {
            threads.Add(_harness.Emu.Kernel.CreateThread($"job {i}", 0x81000000, 0x10000100, 0x1000, 0, 0));
        }

        string notes = Live();
        foreach (string section in new[] { "THREAD_INFO", "THREAD_REG_INFO", "STACK_INFO" })
        {
            string text = Section(notes, section);
            Assert.All(threads, thread => Assert.Contains(Hex(thread.Uid) + " ", text, StringComparison.Ordinal));
        }
    }

    /// <summary>A note that throws says why, without a name of the person, and the others follow.</summary>
    [Fact]
    public void ANoteThatFailsLeavesTheOthers()
    {
        bool thrown = false;
        string notes = _harness.Module<VshBridge>().LiveNotes(_harness.Emu, (text, cut) =>
        {
            if (!thrown)
            {
                thrown = true;
                throw new InvalidDataException("bad " + Home);
            }

            return Privacy.RedactField(text, cut);
        });
        string failed = Section(notes, "PROCESS_INFO");
        Assert.Contains("not read: InvalidDataException: bad <user>", failed, StringComparison.Ordinal);
        Assert.DoesNotContain("not read", Section(notes, "THREAD_INFO"), StringComparison.Ordinal);
        Assert.Contains("[TTY_INFO2]", notes, StringComparison.Ordinal);
    }

    /// <summary>The game goes on while its notes are read: a note does not end until the game's thread made and deleted
    /// more objects, and both recordings of it are whole.</summary>
    [Fact]
    public void TheGameRunsWhileItsNotesAreRead()
    {
        int rounds = 0;
        bool stop = false;
        GuestRun game = _harness.Start(_ =>
        {
            while (!Volatile.Read(ref stop))
            {
                int uid = Call(User, "sceKernelCreateSema", "round", 0u, 1, 1, 0u);
                GuestThread job = _harness.Emu.Kernel.CreateThread("job", 0x81000000, 0x10000100, 0x1000, 0, 0);
                Assert.Equal(0, Call(User, "sceKernelDeleteThread", job.Uid));
                Assert.Equal(0, Call(User, "sceKernelDeleteSema", uid));
                Interlocked.Increment(ref rounds);
            }
        }, "game");
        try
        {
            int sections = 0;
            string notes = _harness.Module<VshBridge>().LiveNotes(_harness.Emu, (text, cut) =>
            {
                if (sections++ == 0)
                {
                    int before = Volatile.Read(ref rounds);
                    Until(() => Volatile.Read(ref rounds) > before + 1, "the game goes on while a note is read");
                }

                return Privacy.RedactField(text, cut);
            });
            Assert.False(_harness.Emu.Suspended);
            Assert.Contains("name='game'", notes, StringComparison.Ordinal);
            Assert.DoesNotContain("not read", notes, StringComparison.Ordinal);
            Assert.All(Record(), file => Assert.DoesNotContain("not read", file, StringComparison.Ordinal));
        }
        finally
        {
            Volatile.Write(ref stop, true);
            _harness.Join(game);
        }
    }
}
