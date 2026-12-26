using System.Text;

namespace VitaSharp.Core.Gxm.Shader;

/// <summary>
/// The process-wide generator options (set by the renderer from its device and switches) that change the module of some
/// shaders, as fields of one option word. <see cref="ShaderGenerator.Generate"/> records which of them the translation
/// of a program actually read (<see cref="GeneratedShader.OptionsRead"/>): a shader cache keys each shader by the
/// values of those options only, so a new or changed option that a shader never reads keeps its cached SPIR-V (the
/// way Ryujinx and yuzu version their disk shader caches per shader instead of per build).
/// </summary>
public static class ShaderOptions
{
    // bit fields of the option word (ShaderGenerator.CurrentOptionWord): one bit per boolean option, two per enum
    public const ulong PerSampleFramebufferFetch = 1ul << 0;
    public const ulong LowerDynamicIndexing = 1ul << 1;
    public const ulong FarPlane = 3ul << 2;
    public const ulong VertexStores = 1ul << 4;
    public const ulong FragmentStores = 1ul << 5;
    public const ulong RelaxHalfPrecision = 1ul << 6;
    public const ulong UncheckedUniformLoads = 1ul << 7;
    public const ulong SplitUniformSlots = 1ul << 8;
    public const ulong VectorLoads = 1ul << 9;
    public const ulong FaceRegister = 3ul << 10;
    // bit 12 is retired: it meant the pixel-position registers read with byte 0 for every component (Killzone's light
    // classes in the wrong tiles); a pack record with it predates the bit below and only those shaders are rebuilt
    public const ulong EarlyTestsWithStores = 1ul << 13;
    // bit 14 is retired the same way: below native scale the registers held the attachment's pixel, not the guest's
    public const ulong PixelPositionRegisters = 1ul << 15;

    /// <summary>Every field of the option word, with its name.</summary>
    public static readonly (ulong Mask, string Name)[] All =
    [
        (PerSampleFramebufferFetch, nameof(PerSampleFramebufferFetch)),
        (LowerDynamicIndexing, nameof(LowerDynamicIndexing)),
        (FarPlane, nameof(FarPlane)),
        (VertexStores, nameof(VertexStores)),
        (FragmentStores, nameof(FragmentStores)),
        (RelaxHalfPrecision, nameof(RelaxHalfPrecision)),
        (UncheckedUniformLoads, nameof(UncheckedUniformLoads)),
        (SplitUniformSlots, nameof(SplitUniformSlots)),
        (VectorLoads, nameof(VectorLoads)),
        (FaceRegister, nameof(FaceRegister)),
        (PixelPositionRegisters, nameof(PixelPositionRegisters)),
        (EarlyTestsWithStores, nameof(EarlyTestsWithStores)),
    ];

    [ThreadStatic]
    private static ulong s_read;

    /// <summary>Translations recording now, on any thread: with none, a read (every draw asks for the uniform layout) has
    /// nobody to tell and costs no thread-static lookup. A thread sees its own recording in it whatever the others do.</summary>
    private static int s_recording;

    /// <summary>Records that the current thread's translation read the option(s) in <paramref name="mask"/>.</summary>
    internal static void NoteRead(ulong mask)
    {
        if (s_recording != 0)
        {
            s_read |= mask;
        }
    }

    /// <summary>Starts recording the options this thread reads (a translation runs on one thread).</summary>
    internal static void BeginTracking()
    {
        Interlocked.Increment(ref s_recording);
        s_read = 0;
    }

    /// <summary>The options read since <see cref="BeginTracking"/>.</summary>
    internal static ulong EndTracking()
    {
        ulong read = s_read;
        s_read = 0;
        Interlocked.Decrement(ref s_recording);
        return read;
    }

    /// <summary>The fields of <paramref name="mask"/> whose value differs between two option words, as
    /// "Name before-&gt;after" items (log and F8 report), or "" when none does.</summary>
    public static string DescribeChanges(ulong mask, ulong before, ulong after)
    {
        var text = new StringBuilder();
        foreach ((ulong field, string name) in All)
        {
            if ((mask & field) == 0 || (before & field) == (after & field))
            {
                continue;
            }

            if (text.Length > 0)
            {
                text.Append(", ");
            }

            text.Append(name).Append(' ').Append(ValueName(field, before)).Append("->").Append(ValueName(field, after));
        }

        return text.ToString();
    }

    /// <summary>Every field of an option word with its value, "Name=value, ..." (F8 report).</summary>
    public static string DescribeWord(ulong word)
    {
        var text = new StringBuilder();
        foreach ((ulong field, string name) in All)
        {
            if (text.Length > 0)
            {
                text.Append(", ");
            }

            text.Append(name).Append('=').Append(ValueName(field, word));
        }

        return text.ToString();
    }

    private static string ValueName(ulong field, ulong word)
    {
        int shift = System.Numerics.BitOperations.TrailingZeroCount(field);
        int value = (int)((word & field) >> shift);
        if (field == FarPlane)
        {
            return ((ShaderGenerator.FarPlaneClip)value).ToString();
        }

        if (field == FaceRegister)
        {
            return ((ShaderGenerator.FaceRegisterMode)value).ToString();
        }

        return value != 0 ? "on" : "off";
    }
}
