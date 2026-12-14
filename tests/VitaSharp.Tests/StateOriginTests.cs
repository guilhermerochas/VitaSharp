using VitaSharp.Core.Capture;
using VitaSharp.Core.SaveState;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// The F8 capture (context.txt, report.txt) and info.txt say whether the session comes from a save state, with its slot,
/// build and date, and warn about a state saved before U4U4U4U4 surfaces were stored in the order of their format: a
/// Killzone: Mercenary capture with no HUD texts was read as a bug of the running build because only the log had it.
/// </summary>
[Collection("guest")]
public sealed class StateOriginTests(GuestMemoryFixture fixture)
{
    private sealed class Lines : ILogSink
    {
        public readonly List<(LogLevel Level, string Text)> Written = [];

        public void Write(LogLevel level, string thread, string message)
        {
            lock (Written)
            {
                Written.Add((level, message));
            }
        }

        public List<(LogLevel Level, string Text)> Warnings()
        {
            lock (Written)
            {
                return Written.FindAll(line => line.Text.Contains(StateOrigin.FourBitOrderWarning, StringComparison.Ordinal));
            }
        }
    }

    private static SaveStateHeader Header(DateTime created) => new() { EmulatorVersion = "1.0.0+60d6517ede5e0011", CreatedUtc = created };

    [Theory]
    [InlineData("quick.vss", "the quick save slot")]
    [InlineData("slot3.vss", "slot 3")]
    [InlineData("SLOT12.VSS", "slot 12")]
    [InlineData("slot.vss", "a file outside the slots")]
    [InlineData("slot-1.vss", "a file outside the slots")]
    [InlineData("a name of mine.vss", "a file outside the slots")]
    [InlineData(null, "a state kept by the front-end")]
    public void TheOriginNamesTheSlotAndNeverTheFile(string? file, string expected)
    {
        string? path = file == null ? null : Path.Combine("some folder", file);
        Assert.Equal(expected + ", saved by VitaSharp 1.0.0+60d6517 on 2026-12-20 08:05 UTC",
            StateOrigin.Describe(Header(new DateTime(2026, 12, 20, 8, 5, 0, DateTimeKind.Utc)), path));
    }

    [Fact]
    public void ASlotsFileIsThatSlot()
    {
        for (int slot = 0; slot < 12; slot++)
        {
            Assert.Equal(slot, SaveStates.SlotOf(SaveStates.SlotPath("data", "VSTS00001", slot)));
        }
    }

    /// <summary>The last second of the old order and the first of the new one.</summary>
    [Fact]
    public void OnlyAStateFromBeforeTheFixIsWarnedAbout()
    {
        Assert.Contains(StateOrigin.FourBitOrderWarning, StateOrigin.Describe(Header(StateOrigin.FourBitOrderFixedUtc.AddSeconds(-1)), "slot1.vss"), StringComparison.Ordinal);
        Assert.DoesNotContain(StateOrigin.FourBitOrderWarning, StateOrigin.Describe(Header(StateOrigin.FourBitOrderFixedUtc), "slot1.vss"), StringComparison.Ordinal);
        // a state of the version before the U5U6U5 and U1U5U5U5 orders were kept, then one after
        Assert.Contains("U5U6U5", StateOrigin.Describe(Header(new DateTime(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc)), "slot1.vss"), StringComparison.Ordinal);
        Assert.DoesNotContain("WARNING", StateOrigin.Describe(Header(new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc)), "slot1.vss"), StringComparison.Ordinal);
    }

    /// <summary>A session that started by itself, then one loaded from a new state, then from the same state dated before
    /// the fix: context.txt and info.txt follow, the old one loads all the same and the log has its warning once.</summary>
    [Fact]
    public void TheCaptureAndInfoTxtFollowTheLoads()
    {
        for (uint address = SyntheticTitle.Base; address < SyntheticTitle.Base + 0x0010_0000; address += 0x1000)
        {
            // the title's segment is fixed at the start of user memory: blocks other tests left there go
            if (fixture.Memory.FindBlock(address) is { } leftover)
            {
                fixture.Memory.Free(leftover.Address);
            }
        }

        using var harness = new HleHarness(fixture, "ssorigin");
        harness.Emu.LoadTitle(SyntheticTitle.Install(harness.Root));
        harness.Emu.Start();
        ILogSink? previous = Log.Sink;
        var log = new Lines();
        Log.Sink = log;
        try
        {
            var diagnostics = new Desktop.Diagnostics(harness.Emu, () => null, []);
            void Expect(string origin)
            {
                string line = CaptureContext.StateOriginPrefix + origin + "\n";
                Assert.Contains(line, CaptureContext.Describe(harness.Emu, "stop of the recording").ReplaceLineEndings("\n"), StringComparison.Ordinal);
                Assert.Contains(line, diagnostics.BuildInfo("test", 0, null, null, null).ReplaceLineEndings("\n"), StringComparison.Ordinal);
            }

            Expect(StateOrigin.None);

            string slot = Path.Combine(harness.Root, "slot2.vss");
            SaveStates.Save(harness.Emu, slot, timeoutMs: 60_000);
            SaveStates.Load(harness.Emu, slot);
            SaveStateHeader header = SaveStateFile.ReadHeader(slot);
            string version = SaveStateFile.ShortVersion(header.EmulatorVersion);
            Assert.StartsWith($"slot 2, saved by VitaSharp {version} on ", harness.Emu.StateOrigin, StringComparison.Ordinal);
            Expect(StateOrigin.Describe(header, slot));

            string old = Path.Combine(harness.Root, "quick.vss");
            WriteDated(slot, old, new DateTime(2026, 12, 1, 18, 20, 0, DateTimeKind.Utc));
            int before = log.Warnings().Count;
            SaveStates.Load(harness.Emu, old);
            Assert.StartsWith($"the quick save slot, saved by VitaSharp {version} on 2026-12-01 18:20 UTC; WARNING: {StateOrigin.FourBitOrderWarning}", harness.Emu.StateOrigin, StringComparison.Ordinal);
            Expect(harness.Emu.StateOrigin!);
            List<(LogLevel Level, string Text)> warnings = log.Warnings();
            Assert.Equal(before + 1, warnings.Count);
            Assert.Equal(LogLevel.Warn, warnings[^1].Level);
        }
        finally
        {
            Log.Sink = previous;
            harness.Emu.Stop();
        }
    }

    /// <summary>Copies a state with another date in its header.</summary>
    private static void WriteDated(string from, string to, DateTime created)
    {
        using FileStream input = File.OpenRead(from);
        SaveStateHeader header = SaveStateFile.ReadHeader(input);
        header.CreatedUtc = created;
        using FileStream output = File.Create(to);
        SaveStateFile.WriteHeader(output, header);
        input.CopyTo(output);
    }
}
