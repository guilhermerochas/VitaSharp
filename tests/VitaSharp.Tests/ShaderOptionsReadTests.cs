using System.Buffers.Binary;
using System.Reflection;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// <see cref="GeneratedShader.OptionsRead"/>: the translation records which process-wide generator options it read,
/// and the shader pack keys each shader by those options only (<see cref="VulkanRenderer.ShaderPackKey"/>). The
/// contract: an option a translation did not record cannot change its module (else the pack would hand out a shader made
/// for other options), and an option that only matters to some programs is recorded only by them (else a new GPU
/// quirk rebuilds every shader of a title: 294 shaders and 30 s in God of War II's first session on the phone when
/// AvoidSplitUniformSlots turned SplitUniformSlots off, which only programs with a slot to split read).
/// </summary>
[Collection("guest")]
public sealed class ShaderOptionsReadTests
{
    private const ulong FourWordLoad = 0xE8833084A3C58000;
    private const ulong PositionMoveA = 0x6081000460600003;
    private const ulong PositionMoveB = 0x50C9000A20200180;

    /// <summary>No uniform buffer, and one buffer read through memory loads (laid out as 8 KB: a slot to split).</summary>
    private const uint SmallBuffer = 0, LargeBuffer = 256;

    /// <summary>A program with a four-word load (the load VectorLoadsTests uses) and, unless
    /// <paramref name="bufferBytes"/> is 0, one memory-only uniform buffer of that parameter array size.</summary>
    private static GxpProgram Program(bool fragment, uint bufferBytes)
    {
        ulong[] code = fragment ? [FourWordLoad] : [FourWordLoad, PositionMoveA, PositionMoveB];
        byte[] d = new byte[0x100 + code.Length * 8];
        void W32(int o, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(o), v);
        if (fragment)
        {
            W32(0x14, GxpProgram.FlagFragment);
        }

        W32(0x24, bufferBytes > 0 ? 1u : 0u); // parameter count
        W32(0x28, 0xC0 - 0x28); // parameter table
        W32(0xC0, 0xF0 - 0xC0); // name (empty)
        d[0xC4] = (byte)ParamCategory.UniformBuffer | ((byte)ParamType.Aggregate << 4);
        W32(0xC8, bufferBytes); // array size: bytes of the buffer
        W32(0xCC, 0); // resource index: buffer 0
        W32(0x3C, (uint)code.Length);
        W32(0x40, 0x100 - 0x40);
        for (int i = 0; i < code.Length; i++)
        {
            W32(0x100 + i * 8, (uint)code[i]);
            W32(0x104 + i * 8, (uint)(code[i] >> 32));
        }
        return new GxpProgram(d, 0x81000000);
    }

    private static readonly ShaderHints s_hints = new([], [], 0x00000000, false, 0);

    /// <summary>Runs <paramref name="body"/> with the generator options set by <paramref name="set"/>, then puts the
    /// earlier ones back.</summary>
    private static T WithOptions<T>(Action set, Func<T> body)
    {
        ShaderGenerator.DeviceOptions saved = ShaderGenerator.CaptureDeviceOptions();
        try
        {
            set();
            return body();
        }
        finally
        {
            ShaderGenerator.RestoreDeviceOptions(saved);
        }
    }

    /// <summary>Every value each settable option can take, as a setter.</summary>
    public static TheoryData<string, int> OptionValues()
    {
        var data = new TheoryData<string, int>();
        foreach (string name in new[]
                 {
                     nameof(ShaderOptions.PerSampleFramebufferFetch), nameof(ShaderOptions.LowerDynamicIndexing), nameof(ShaderOptions.VertexStores),
                     nameof(ShaderOptions.FragmentStores), nameof(ShaderOptions.RelaxHalfPrecision), nameof(ShaderOptions.UncheckedUniformLoads),
                     nameof(ShaderOptions.SplitUniformSlots), nameof(ShaderOptions.VectorLoads),
                 })
        {
            data.Add(name, 0);
            data.Add(name, 1);
        }

        data.Add(nameof(ShaderOptions.FarPlane), (int)ShaderGenerator.FarPlaneClip.ClipDistance);
        data.Add(nameof(ShaderOptions.FarPlane), (int)ShaderGenerator.FarPlaneClip.Discard);
        data.Add(nameof(ShaderOptions.FarPlane), (int)ShaderGenerator.FarPlaneClip.Hardware);
        return data;
    }

    private static void SetOption(string name, int value)
    {
        PropertyInfo property = typeof(ShaderGenerator).GetProperty(name, BindingFlags.Public | BindingFlags.Static)!;
        property.SetValue(null, property.PropertyType == typeof(bool) ? value != 0 : Enum.ToObject(property.PropertyType, value));
    }

    private static void SetBaseline()
    {
        ShaderGenerator.RestoreDeviceOptions(new ShaderGenerator.DeviceOptions(true, false, ShaderGenerator.FarPlaneClip.ClipDistance, true, true, false, true, true, true));
    }

    [Theory]
    [MemberData(nameof(OptionValues))]
    public void AnOptionTheTranslationDidNotRecordDoesNotChangeItsShader(string option, int value)
    {
        ulong field = ShaderOptions.All.Single(f => f.Name == option).Mask;
        foreach (bool fragment in new[] { false, true })
        {
            foreach (uint bufferBytes in new uint[] { SmallBuffer, LargeBuffer })
            {
                GxpProgram program = Program(fragment, bufferBytes);
                GeneratedShader baseline = WithOptions(SetBaseline, () => ShaderGenerator.Generate(program, s_hints, ShaderGenerator.CaptureDeviceOptions(), spirvDirect: true));
                GeneratedShader changed = WithOptions(() =>
                {
                    SetBaseline();
                    SetOption(option, value);
                }, () => ShaderGenerator.Generate(program, s_hints, ShaderGenerator.CaptureDeviceOptions(), spirvDirect: true));
                if ((baseline.OptionsRead & field) == 0)
                {
                    Assert.Equal(baseline.Spirv, changed.Spirv);
                    Assert.Equal(baseline.NoModuleReason, changed.NoModuleReason);
                }
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SplitUniformSlotsIsReadOnlyByProgramsWithASlotToSplit(bool fragment)
    {
        (ulong small, string smallOn, string smallOff) = Split(Program(fragment, SmallBuffer));
        (ulong large, string largeOn, string largeOff) = Split(Program(fragment, LargeBuffer));

        Assert.Equal(0ul, small & ShaderOptions.SplitUniformSlots);
        Assert.Equal(smallOn, smallOff);
        Assert.NotEqual(0ul, large & ShaderOptions.SplitUniformSlots);
        Assert.NotEqual(largeOn, largeOff);
    }

    private static (ulong Read, string On, string Off) Split(GxpProgram program)
    {
        GeneratedShader Translated(bool split) => WithOptions(() => ShaderGenerator.SplitUniformSlots = split,
            () => ShaderGenerator.Generate(program, s_hints, ShaderGenerator.CaptureDeviceOptions(), spirvDirect: true));
        GeneratedShader on = Translated(true), off = Translated(false);
        Assert.True(on.Spirv != null && off.Spirv != null, $"{on.NoModuleReason} {off.NoModuleReason}");
        return (on.OptionsRead, Convert.ToHexString(on.Spirv), Convert.ToHexString(off.Spirv));
    }

    [Fact]
    public void TheRecordedValuesAreThoseOfTheReadOptions()
    {
        GeneratedShader shader = WithOptions(() =>
        {
            SetBaseline();
            ShaderGenerator.FarPlane = ShaderGenerator.FarPlaneClip.Discard;
        }, () => ShaderGenerator.Generate(Program(false, LargeBuffer), s_hints));

        Assert.NotEqual(0ul, shader.OptionsRead & ShaderOptions.FarPlane);
        Assert.Equal(0ul, shader.OptionValues & ~shader.OptionsRead);
        Assert.Equal((ulong)ShaderGenerator.FarPlaneClip.Discard << 2, shader.OptionValues & ShaderOptions.FarPlane);
        Assert.Equal(ShaderOptions.SplitUniformSlots, shader.OptionValues & ShaderOptions.SplitUniformSlots);
    }

    [Fact]
    public void ReadsOutsideATranslationAreNotRecorded()
    {
        _ = ShaderGenerator.SplitUniformSlots;
        _ = ShaderGenerator.FarPlane;
        GeneratedShader shader = ShaderGenerator.Generate(Program(true, SmallBuffer), s_hints);

        Assert.Equal(0ul, shader.OptionsRead & ShaderOptions.SplitUniformSlots);
    }

    /// <summary>Every option a renderer sets (<see cref="ShaderGenerator.DeviceOptions"/>) is a field of the option word, so
    /// a new one cannot change the module without being part of the cache key of the shaders that read it.</summary>
    [Fact]
    public void EveryDeviceOptionIsAFieldOfTheOptionWord()
    {
        string[] deviceOptions = typeof(ShaderGenerator.DeviceOptions).GetProperties().Select(p => p.Name).ToArray();
        string[] fields = ShaderOptions.All.Select(f => f.Name).ToArray();

        Assert.NotEmpty(deviceOptions);
        Assert.All(deviceOptions, name => Assert.Contains(name, fields));
        // the fields do not overlap, and the word holds each option's current value
        ulong union = 0;
        foreach ((ulong mask, string _) in ShaderOptions.All)
        {
            Assert.Equal(0ul, union & mask);
            union |= mask;
        }

        WithOptions(() =>
        {
            SetBaseline();
            ShaderGenerator.VectorLoads = false;
            ShaderGenerator.FarPlane = ShaderGenerator.FarPlaneClip.Hardware;
        }, () =>
        {
            string described = ShaderOptions.DescribeWord(ShaderGenerator.CurrentOptionWord());
            Assert.Contains("VectorLoads=off", described);
            Assert.Contains("FarPlane=Hardware", described);
            Assert.Contains("SplitUniformSlots=on", described);
            return 0;
        });
    }

    [Fact]
    public void ChangesAreDescribedPerReadOption()
    {
        ulong before = ShaderOptions.SplitUniformSlots | ShaderOptions.VectorLoads;
        ulong after = ShaderOptions.VectorLoads | (ulong)ShaderGenerator.FarPlaneClip.Discard << 2;

        Assert.Equal("FarPlane ClipDistance->Discard, SplitUniformSlots on->off", ShaderOptions.DescribeChanges(ShaderOptions.FarPlane | ShaderOptions.SplitUniformSlots, before, after));
        Assert.Equal("", ShaderOptions.DescribeChanges(ShaderOptions.VectorLoads, before, after));
    }

    // ---------------------------------------------------------------- shader pack key

    [Fact]
    public void ThePackKeyDependsOnlyOnTheOptionsTheShaderRead()
    {
        const ulong ProgramHash = 0x1234, HintKey = 0x99;
        ulong word = ShaderOptions.SplitUniformSlots | ShaderOptions.VectorLoads;
        ulong mask = ShaderOptions.VectorLoads | ShaderOptions.FarPlane;
        ulong key = VulkanRenderer.ShaderPackKey(ProgramHash, HintKey, mask, word, 0);

        // an option outside the mask (a new quirk turning SplitUniformSlots off) keeps the key
        Assert.Equal(key, VulkanRenderer.ShaderPackKey(ProgramHash, HintKey, mask, word & ~ShaderOptions.SplitUniformSlots, 0));
        Assert.Equal(key, VulkanRenderer.ShaderPackKey(ProgramHash, HintKey, mask, word | ShaderOptions.LowerDynamicIndexing | ShaderOptions.FaceRegister, 0));
        // an option inside it, the shaderc level, the program or the hints change it
        Assert.NotEqual(key, VulkanRenderer.ShaderPackKey(ProgramHash, HintKey, mask, word & ~ShaderOptions.VectorLoads, 0));
        Assert.NotEqual(key, VulkanRenderer.ShaderPackKey(ProgramHash, HintKey, mask, word | (ulong)ShaderGenerator.FarPlaneClip.Hardware << 2, 0));
        Assert.NotEqual(key, VulkanRenderer.ShaderPackKey(ProgramHash, HintKey, mask, word, 2));
        Assert.NotEqual(key, VulkanRenderer.ShaderPackKey(ProgramHash + 1, HintKey, mask, word, 0));
        Assert.NotEqual(key, VulkanRenderer.ShaderPackKey(ProgramHash, HintKey + 1, mask, word, 0));
        // shader records and option records never share a key
        Assert.Equal(0ul, key >> 63);
        Assert.Equal(1ul, VulkanRenderer.ShaderOptionRecordKey(ProgramHash, HintKey) >> 63);
    }
}
