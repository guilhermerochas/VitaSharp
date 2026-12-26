using System.Buffers.Binary;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Host;
using VitaSharp.Core.Input;
using VitaSharp.Core.Media;
using VitaSharp.Mobile.Core.Input;

namespace VitaSharp.Tests;

/// <summary>
/// What the first real-device run (Mali-G57 MC2, Redmi Note 14) needed: the GXM far plane without shaderClipDistance
/// (GpuQuirk.FarPlaneDiscard: a varying plus a fragment discard; the desktop GLSL unchanged), the raw AAC frame lengths
/// SceMp4 hands out (MediaCodec reports no bytes consumed), and the scripted pad of unattended device runs.
/// </summary>
[Collection("guest")]
public class MaliDeviceTests
{
    /// <summary>Offset of the vertex program's varyings block (zeroed header bytes after the last header field).</summary>
    private const int VaryingsBlock = 0xC0;

    // a vertex program (position is always an output) and an empty fragment program
    internal static GxpProgram Program(bool fragment)
    {
        ulong[] code = fragment ? [] : [0x6081000460600003, 0x50C9000A20200180];
        byte[] d = new byte[0x100 + code.Length * 8];
        void W32(int o, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(o), v);
        if (fragment)
        {
            W32(0x14, GxpProgram.FlagFragment);
        }
        else
        {
            // The varyings block: with its offset left 0 it overlapped the header, so vertex_outputs1 read the
            // instruction count (2 = user clip plane 1) and the "program without user clip planes" wrote one. It is
            // a zeroed block now (vo1 0: no plane, no extra output) whose vertex_outputs2 keeps the word it always read
            // (0xC0, TEXCOORD2), so the rest of the GLSL stays the same.
            W32(0x2C, VaryingsBlock - 0x2C);
            W32(VaryingsBlock + 20, 0x100 - 0x40);
        }

        W32(0x3C, (uint)code.Length);
        W32(0x40, 0x100 - 0x40);
        for (int i = 0; i < code.Length; i++)
        {
            W32(0x100 + i * 8, (uint)code[i]);
            W32(0x104 + i * 8, (uint)(code[i] >> 32));
        }
        return new GxpProgram(d, 0x81000000);
    }

    private static SpirvReader Module(bool fragment, ShaderGenerator.FarPlaneClip mode)
    {
        ShaderGenerator.FarPlaneClip saved = ShaderGenerator.FarPlane;
        ShaderGenerator.FarPlane = mode;
        try
        {
            return SpirvModules.Read(Program(fragment), new ShaderHints([], [], 0x00000000, false, 0));
        }
        finally
        {
            ShaderGenerator.FarPlane = saved;
        }
    }

    /// <summary>The synthetic vertex program the epilogue tests (NearPlaneClipTests, RendererNearPlaneTests) read as
    /// "a program without user clip planes" declares none (vo1 bits 0-7 clear) and keeps its TEXCOORD2 output.</summary>
    [Fact]
    public void TheSyntheticVertexProgramDeclaresNoUserClipPlane()
    {
        GxpProgram program = Program(false);
        Assert.Equal(0u, program.VertexOutputs1 & 0xFF);
        Assert.Equal(0xC0u, program.VertexOutputs2);
        Assert.Equal(2u, program.PrimaryInstrCount);
    }

    [Fact]
    public void ClipDistanceIsTheDefaultAndUnchanged()
    {
        Assert.Equal(ShaderGenerator.FarPlaneClip.ClipDistance, ShaderGenerator.FarPlane);
        SpirvReader vertex = Module(false, ShaderGenerator.FarPlaneClip.ClipDistance);
        Assert.Equal([SpirvModules.FarDistance], vertex.ValuesOf("ClipDistance[0]"));
        Assert.DoesNotContain("out14", vertex.Variables().Keys);
        SpirvReader fragment = Module(true, ShaderGenerator.FarPlaneClip.ClipDistance);
        Assert.DoesNotContain("in14", fragment.Variables().Keys);
        Assert.Empty(fragment.Find(SpirvOp.Kill));
    }

    [Fact]
    public void DiscardPassesTheDistanceAndDiscardsLast()
    {
        SpirvReader vertex = Module(false, ShaderGenerator.FarPlaneClip.Discard);
        Assert.DoesNotContain("ClipDistance", vertex.Variables().Keys);
        Assert.Equal("float", vertex.Variables()["out14"]);
        Assert.Equal(["0", SpirvModules.FarDistance], vertex.ValuesOf("out14"));
        SpirvReader fragment = Module(true, ShaderGenerator.FarPlaneClip.Discard);
        Assert.Equal("float", fragment.Variables()["in14"]);
        // after the colour output: texture derivatives stay in uniform control flow
        SpirvInstruction discard = Assert.Single(fragment.Discards());
        Assert.Equal("FOrdLessThan(in14, 0)", fragment.ConditionOf(discard));
        SpirvInstruction[] colours = [.. fragment.StoresTo("out0")];
        Assert.NotEmpty(colours);
        Assert.All(colours, colour => Assert.True(fragment.RunsBefore(colour, discard)));
    }

    [Fact]
    public void HardwareClipWritesNoDistance()
    {
        Dictionary<string, string> variables = Module(false, ShaderGenerator.FarPlaneClip.Hardware).Variables();
        Assert.DoesNotContain("ClipDistance", variables.Keys);
        Assert.DoesNotContain("out14", variables.Keys);
    }

    [Fact]
    public void RawAacFrameLengthsComeFromSceMp4Units()
    {
        RawAudioFrameLengths.Clear();
        byte[] big = [.. Enumerable.Range(0, 300).Select(i => (byte)(i * 7 + 3))];
        byte[] small = [0x21, 0x10, 0x05, 0x00, 0xA0, 0x19, 0x33, 0x87, 0x00]; // F1 2011's 9-byte silent frames
        byte[] tiny = [0x21, 0x10, 0x05];
        RawAudioFrameLengths.Record(big);
        RawAudioFrameLengths.Record(small);
        RawAudioFrameLengths.Record(tiny);
        // a frame in a game's slot: stale bytes follow it
        Assert.Equal(300, RawAudioFrameLengths.Find([.. big, .. new byte[200]]));
        Assert.Equal(9, RawAudioFrameLengths.Find([.. small, 0x55, 0x66, 0x77]));
        Assert.Equal(3, RawAudioFrameLengths.Find([.. tiny, 0x99, 0x99]));
        Assert.Equal(0, RawAudioFrameLengths.Find([1, 2, 3, 4, 5, 6, 7, 8, 9]));
        Assert.Equal(0, RawAudioFrameLengths.Find(big.AsSpan(0, 299)));
        RawAudioFrameLengths.Clear();
    }

    [Fact]
    public void ScriptedPadPressesButtonsAndSticks()
    {
        var pad = new ScriptedPad("cross@0:100, lstick@0:1:-1:100, start@50");
        Assert.Equal(3, pad.Count);
        ControllerState s = pad.Apply(ControllerState.Neutral);
        Assert.Equal(VitaButtons.Cross, s.Buttons);
        Assert.Equal(255, s.Lx);
        Assert.Equal(1, s.Ly);
        Assert.Equal(128, s.Rx);
        var taps = new ScriptedPad("tap@0:0.25:0.75:100,btap@0:0.5:0.5:100,tap@50:0.1:0.1");
        MappedInput m = VitaSharp.Core.Input.MappedInput.Neutral;
        taps.AddTouches(ref m);
        Assert.Equal(1, m.FrontCount);
        Assert.Equal(1, m.BackCount);
        Assert.Equal(0.25f, m.Front[0].X);
        Assert.NotEqual(m.Front[0].Id, m.Back[0].Id);
        Assert.Throws<FormatException>(() => new ScriptedPad("tap@1:0.5"));
        Assert.Throws<FormatException>(() => new ScriptedPad("jump@1"));
        Assert.Throws<FormatException>(() => new ScriptedPad("cross"));
    }

    [Fact]
    public void ScriptedPadRaisesStateSteps()
    {
        var pad = new ScriptedPad("savestate@0:2,cross@0:100,loadstate@50");
        var got = new List<(bool, int)>();
        pad.StateRequested += (save, slot) => got.Add((save, slot));
        Assert.Equal(1, pad.Count); // only the button is a pad step
        Assert.Equal(VitaButtons.Cross, pad.Apply(ControllerState.Neutral).Buttons);
        pad.Apply(ControllerState.Neutral);
        Assert.Equal([(true, 2)], got); // once, not on every poll; the load is not due yet
    }

    [Fact]
    public void ScriptedPadReadsLiveSteps()
    {
        ReadLiveSteps(() => Thread.Sleep(20));
    }

    /// <summary>Longer than the 5 s of host time the live-file wait used to allow: the host stops running the test
    /// thread for this long (a loaded machine, a long collection).</summary>
    private const int HostStallMs = 5_250;

    /// <summary>The live file is read on the pad's clock, so the test's result never depends on the host clock: a
    /// stall of the test thread between two looks at the pad (<see cref="HostStallMs"/>) still ends with the file
    /// read.</summary>
    [Fact]
    public void ScriptedPadReadsLiveStepsAfterAHostStall()
    {
        bool stalled = false;
        ReadLiveSteps(() =>
        {
            Thread.Sleep(stalled ? 20 : HostStallMs);
            stalled = true;
        });
    }

    /// <summary>Writes a live file and looks at the pad until it is read, running <paramref name="betweenLooks"/>
    /// between two looks.</summary>
    private static void ReadLiveSteps(Action betweenLooks)
    {
        string path = Path.Combine(Path.GetTempPath(), $"vs_live_{Environment.ProcessId}_{Guid.NewGuid():N}.txt");
        var pad = new ScriptedPad("") { LivePath = path };
        Assert.Equal(VitaButtons.None, pad.Apply(ControllerState.Neutral).Buttons);
        File.WriteAllText(path, "circle@0:100" + Environment.NewLine + "start@50");
        // the file is polled every 0.25 s of the pad's clock; the host time only guards against a hang (a 5 s limit
        // could run out on a loaded machine before the poll came)
        HleHarness.Until(() =>
        {
            pad.Apply(ControllerState.Neutral);
            if (pad.Count > 0)
            {
                return true;
            }

            betweenLooks();
            return false;
        }, "the live file to be read");
        Assert.Equal(2, pad.Count);
        Assert.False(File.Exists(path));
        Assert.Equal(VitaButtons.Circle, pad.Apply(ControllerState.Neutral).Buttons);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(33)]
    [InlineData(1000)]
    public void IndexMinMaxMatchesScalar(int n)
    {
        var rng = new Random(n);
        ushort[] u16 = new ushort[n];
        uint[] u32 = new uint[n];
        for (int i = 0; i < n; i++)
        {
            u16[i] = (ushort)rng.Next(1, 65536);
            u32[i] = (uint)rng.NextInt64(1, uint.MaxValue);
        }
        if (n > 0)
        {
            u16[n / 2] = 0;
            u16[n - 1] = 65535;
            u32[n - 1] = uint.MaxValue;
        }
        (uint Min, uint Max) r16 = VitaSharp.Renderer.Vulkan.VulkanRenderer.MinMax((ReadOnlySpan<ushort>)u16);
        (uint Min, uint Max) r32 = VitaSharp.Renderer.Vulkan.VulkanRenderer.MinMax((ReadOnlySpan<uint>)u32);
        if (n == 0)
        {
            Assert.Equal((uint)ushort.MaxValue, r16.Min);
            return;
        }
        Assert.Equal(((uint)u16.Min(), (uint)u16.Max()), r16);
        Assert.Equal((u32.Min(), u32.Max()), r32);
    }

    // God of War Collection on Mali: F16 attributes at offsets 3 and 11 of a 19-byte stride (Vulkan requires the
    // component size alignment; such attributes are fetched as bytes, ShaderGenerator.ByteFetchFlag)
    [Theory]
    [InlineData(8, 3, 19, true)]   // F16 at an odd offset
    [InlineData(8, 0, 19, true)]   // F16 at 0, odd stride: every other vertex misaligned
    [InlineData(8, 4, 20, false)]
    [InlineData(5, 0, 19, false)]  // S8N: bytes need no alignment
    [InlineData(9, 6, 24, true)]   // F32 at offset 6
    [InlineData(9, 8, 24, false)]
    [InlineData(10, 2, 16, true)]  // untyped words
    public void MisalignedAttributesAreFetchedAsBytes(byte format, int offset, int stride, bool misaligned)
    {
        Assert.Equal(misaligned, ShaderGenerator.AttributeMisaligned(format, offset, stride));
    }
}
