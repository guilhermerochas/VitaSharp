using System.Buffers.Binary;
using System.Text;

namespace VitaSharp.Core.Gxm.Shader;

public enum DataType : byte
{
    Int8, Int16, Int32, C10, F16, F32, UInt8, UInt16, UInt32, O8, Unk
}

public enum ParamCategory : byte
{
    Attribute, Uniform, Sampler, AuxiliarySurface, UniformBuffer
}

public enum ParamType : byte
{
    F32, F16, C10, U32, S32, U16, S16, U8, S8, Aggregate
}

public sealed record GxpParameter(int Index, string RawName, ParamCategory Category, ParamType Type, int ComponentCount,
    int ContainerIndex, byte Semantic, byte SemanticIndex, uint ArraySize, uint ResourceIndex, uint Offset)
{
    public string Name => RawName.Replace('.', '_').Replace('[', '_').Replace(']', '_');
    public bool IsSamplerCube => ((SemanticIndex >> 4) & 1) != 0;
}

public sealed record GxpContainer(ushort Index, ushort BaseSaOffset, ushort SizeInF32);
public sealed record GxpLiteral(uint Offset, float Data);
public sealed record GxpUniformBufferInfo(ushort ResideBuffer, ushort LdstBaseOffset, int LdstBaseValue);
public sealed record GxpDependentSampler(ushort ResourceIndexLayoutOffset, ushort SaOffset);
public sealed record GxpAttributeDescriptor(uint AttributeInfo, uint ResourceIndex, uint Size, uint ComponentInfo);

/// <summary>Parsed view of a GXP (SceGxmProgram) binary.</summary>
public sealed class GxpProgram
{
    public const uint FlagFragment = 1, FlagFragColorDeclared = 1 << 2, FlagDiscardUsed = 1 << 3, FlagDepthUsed = 1 << 4, FlagSpriteCoordUsed = 1 << 5,
        FlagNativeColorUsed = 1 << 6, FlagFragColorUsed = 1 << 7, FlagOutputUndefined = 1 << 16, FlagIndexUsed = 1 << 17, FlagInstanceUsed = 1 << 18;

    public byte[] Data { get; }
    public uint GuestAddress { get; }
    public ulong Hash { get; }

    public uint Flags => U32(0x14);
    public bool IsFragment => (Flags & FlagFragment) != 0;
    public bool IsVertex => !IsFragment;
    public bool IsNativeColor => (Flags & FlagNativeColorUsed) != 0;
    public bool IsFragColorUsed => (Flags & FlagFragColorUsed) != 0;
    /// <summary>
    /// A native-colour program that reads the fragment colour in its declared output type (flag 0x4, inferred, not in
    /// the SDK headers): the colour fetch converts the pixel to that type instead of loading it in the output register
    /// format. Without it the program reads the register-format bits. In Tearaway every program with the flag
    /// starts on o0 with F16 instructions (the pause cross-fade, the intro's camera sky) and every native-colour
    /// program without it copies o0 and unpacks it as bytes (VBW + SOP2/VPCK U8).
    /// </summary>
    public bool IsFragColorDeclared => (Flags & FlagFragColorDeclared) != 0;
    /// <summary>The program writes no colour (SCE_GXM_PROGRAM_FLAG_OUTPUT_UNDEFINED): its output registers hold undefined values.</summary>
    public bool IsOutputUndefined => (Flags & FlagOutputUndefined) != 0;
    public uint TexunitFlags0 => U32(0x1C);
    public uint TexunitFlags1 => U32(0x20);
    public uint ParameterCount => U32(0x24);
    public ushort PrimaryRegCount => U16(0x30);
    public ushort SecondaryRegCount => U16(0x32);
    public uint PrimaryInstrCount => U32(0x3C);
    public uint ThreadBufferCount => U32(0x54);
    public uint LiteralBufferCount => U32(0x58);
    public uint TextureBufferCount => U32(0x60);
    public uint DefaultUniformBufferCount => U32(0x64);
    public uint LiteralsCount => U32(0x70);
    public uint UniformBufferCount => U32(0x78);
    public uint DependentSamplerCount => U32(0x80);
    public uint ContainerCount => U32(0x90);

    public int PrimaryProgramStart => Rel(0x40);
    public int SecondaryProgramStart => Rel(0x48);
    public int SecondaryProgramEnd => Rel(0x4C);
    public int LiteralBufferData => Rel(0x68);

    // varyings
    private int Varyings => Rel(0x2C);
    public ulong UntypedPaRegs => U64(Varyings + 8);
    public byte FragmentOutputStart => Data[Varyings + 8];
    public ParamType OutputParamType => (ParamType)Data[Varyings + 10];
    public byte OutputCompCount => Data[Varyings + 11];
    public ushort VaryingsCount => U16(Varyings + 12);
    public uint VertexOutputs1 => U32(Varyings + 16);
    public uint VertexOutputs2 => U32(Varyings + 20);
    public ushort SemanticIndexOffset => U16(Varyings + 28);
    public ushort SemanticInstanceOffset => U16(Varyings + 30);

    public IReadOnlyList<GxpParameter> Parameters { get; }
    public IReadOnlyList<GxpContainer> Containers { get; }
    public IReadOnlyList<GxpLiteral> Literals { get; }
    public IReadOnlyList<GxpUniformBufferInfo> UniformBuffers { get; }
    public IReadOnlyList<GxpDependentSampler> DependentSamplers { get; }

    public GxpProgram(byte[] data, uint guestAddress)
    {
        Data = data;
        GuestAddress = guestAddress;
        Hash = System.IO.Hashing.XxHash64.HashToUInt64(data);

        int pbase = Rel(0x28);
        var ps = new List<GxpParameter>();
        int parameterCount = Fit(ParameterCount, pbase, 16);
        for (int i = 0; i < parameterCount; i++)
        {
            int p = pbase + i * 16;
            int nameOff = (int)U32(p);
            byte b4 = U8(p + 4), b5 = U8(p + 5);
            ps.Add(new GxpParameter(i, CString(p + nameOff), (ParamCategory)(b4 & 0xF), (ParamType)(b4 >> 4), b5 & 0xF, b5 >> 4,
                U8(p + 6), U8(p + 7), U32(p + 8), U32(p + 12), (uint)p));
        }
        Parameters = ps;

        var cs = new List<GxpContainer>();
        int cbase = Rel(0x94);
        int containerCount = Fit(ContainerCount, cbase, 8);
        for (int i = 0; i < containerCount; i++)
        {
            cs.Add(new GxpContainer(U16(cbase + i * 8), U16(cbase + i * 8 + 4), U16(cbase + i * 8 + 6)));
        }

        Containers = cs;

        var ls = new List<GxpLiteral>();
        int lbase = Rel(0x74);
        int literalCount = Fit(LiteralsCount, lbase, 8);
        for (int i = 0; i < literalCount; i++)
        {
            ls.Add(new GxpLiteral(U32(lbase + i * 8), F32(lbase + i * 8 + 4)));
        }

        Literals = ls;

        var ub = new List<GxpUniformBufferInfo>();
        int ubase = Rel(0x7C);
        int uniformBufferCount = Fit(UniformBufferCount, ubase, 8);
        for (int i = 0; i < uniformBufferCount; i++)
        {
            ub.Add(new GxpUniformBufferInfo(U16(ubase + i * 8), U16(ubase + i * 8 + 2), (int)U32(ubase + i * 8 + 4)));
        }

        UniformBuffers = ub;

        var ds = new List<GxpDependentSampler>();
        int dbase = Rel(0x84);
        int dependentSamplerCount = Fit(DependentSamplerCount, dbase, 4);
        for (int i = 0; i < dependentSamplerCount; i++)
        {
            ds.Add(new GxpDependentSampler(U16(dbase + i * 4), U16(dbase + i * 4 + 2)));
        }

        DependentSamplers = ds;
    }

    /// <summary>
    /// The entries of a table at <paramref name="tableStart"/> that lie inside the program: a count field is never
    /// trusted past the program's own size. A program whose header holds garbage there (a test's synthetic program, a
    /// program read from memory that does not hold one) made lists of millions of zero entries: ~500 MB per program,
    /// kept by the program cache.
    /// </summary>
    private int Fit(uint count, int tableStart, int entryBytes)
    {
        if (tableStart < 0 || tableStart >= Data.Length)
        {
            return 0;
        }

        return (int)Math.Min(count, (uint)((Data.Length - tableStart) / entryBytes));
    }

    public IEnumerable<GxpAttributeDescriptor> FragmentAttributeDescriptors()
    {
        int field = Varyings + 16;
        int baseOff = field + (int)VertexOutputs1;
        for (int i = 0; i < VaryingsCount; i++)
        {
            int p = baseOff + i * 16;
            yield return new GxpAttributeDescriptor(U32(p), U32(p + 4), U32(p + 8), U32(p + 12));
        }
    }

    public GxpContainer? ContainerByIndex(int idx) => Containers.FirstOrDefault(c => c.Index == idx);

    public ulong ReadInstruction(int offset, int index) => U64(offset + index * 8);

    public int SecondaryInstrCount => Math.Max(0, (SecondaryProgramEnd - SecondaryProgramStart) / 8);

    /// <summary>Bitmask of texture units (0..15) referenced as samplers.</summary>
    public uint TexturesUsed()
    {
        uint m = 0;
        foreach (GxpParameter gxpParameter in Parameters)
        {
            if (gxpParameter.Category == ParamCategory.Sampler && gxpParameter.ResourceIndex < 16)
            {
                m |= 1u << (int)gxpParameter.ResourceIndex;
            }
        }
        // symbols may be stripped: a non-dependent texture read is described only by its fragment varying
        // descriptor (gxp::get_textures_used in Vita3K; ShaderGenerator samples these units too)
        if (IsFragment)
        {
            foreach (GxpAttributeDescriptor gxpAttributeDescriptor in FragmentAttributeDescriptors())
            {
                if ((gxpAttributeDescriptor.AttributeInfo & 0x40F) != 0xF && gxpAttributeDescriptor.ResourceIndex < 16)
                {
                    m |= 1u << (int)gxpAttributeDescriptor.ResourceIndex;
                }
            }
        }

        foreach (GxpDependentSampler gxpDependentSampler in DependentSamplers)
        {
            m |= 1u << (gxpDependentSampler.ResourceIndexLayoutOffset / 4);
        }

        return m;
    }

    /// <summary>Bitmask of texture units (0..15) whose sampler parameter is a samplerCube.</summary>
    public uint CubeSamplers()
    {
        uint m = 0;
        foreach (GxpParameter gxpParameter in Parameters)
        {
            if (gxpParameter.Category == ParamCategory.Sampler && gxpParameter.ResourceIndex < 16 && gxpParameter.IsSamplerCube)
            {
                m |= 1u << (int)gxpParameter.ResourceIndex;
            }
        }

        return m;
    }

    /// <summary>The texture units there are.</summary>
    public const int TextureUnits = 16;

    /// <summary>Bitmask of texture units (0..15) no parameter names (a program without symbols) that every SMP of the code
    /// reads with three coordinates: cubes, the only GXM texture that has a third one (gxm.h: SceGxmTextureType is 2D or
    /// CUBE). An SMP that names a copy of the state (Silent Hill: Book of Memories) does not say which unit it reads: the
    /// units no SMP names directly are cubes when every such read has three coordinates.</summary>
    public uint UnnamedCubeSamplers
    {
        get
        {
            // (computed once; two threads at the same time compute the same value)
            if (_unnamedCubeSamplers < 0)
            {
                _unnamedCubeSamplers = (int)FindUnnamedCubeSamplers();
            }

            return (uint)_unnamedCubeSamplers;
        }
    }

    private int _unnamedCubeSamplers = -1;

    private uint FindUnnamedCubeSamplers()
    {
        const int DependentSamplerContainer = 19;
        if (DependentSamplers.Count == 0)
        {
            return 0;
        }

        int baseWord = ContainerByIndex(DependentSamplerContainer)?.BaseSaOffset ?? 0;
        var reads = new SamplerReads();
        AddSamplerReads(PrimaryProgramStart, (int)PrimaryInstrCount, baseWord, ref reads);
        AddSamplerReads(SecondaryProgramStart, SecondaryInstrCount, baseWord, ref reads);
        uint named = 0;
        foreach (GxpParameter parameter in Parameters)
        {
            if (parameter.Category == ParamCategory.Sampler && parameter.ResourceIndex < TextureUnits)
            {
                named |= 1u << (int)parameter.ResourceIndex;
            }
        }

        uint cubes = reads.Cubes;
        if (reads.CopiedCube && !reads.CopiedFlat && named == 0)
        {
            cubes |= DependentUnits() & ~InputReadUnits();
        }

        return cubes & ~(reads.Flat | named);
    }

    /// <summary>How the SMP instructions read the texture units: by the units they name, and whether the ones that name a copy
    /// of a state have three coordinates or fewer.</summary>
    private record struct SamplerReads(uint Cubes, uint Flat, bool CopiedCube, bool CopiedFlat);

    private uint DependentUnits()
    {
        uint units = 0;
        foreach (GxpDependentSampler sampler in DependentSamplers)
        {
            int unit = sampler.ResourceIndexLayoutOffset / 4;
            units |= unit < TextureUnits ? 1u << unit : 0;
        }

        return units;
    }

    /// <summary>The units the fragment inputs read (no instruction names them).</summary>
    private uint InputReadUnits()
    {
        uint units = 0;
        if (!IsVertex)
        {
            foreach (GxpAttributeDescriptor input in FragmentAttributeDescriptors())
            {
                bool reads = (input.AttributeInfo & 0x40F) != 0xF && input.ResourceIndex < TextureUnits;
                units |= reads ? 1u << (int)input.ResourceIndex : 0;
            }
        }

        return units;
    }

    /// <summary>Adds what the SMP instructions read, named by the secondary attribute that holds the texture's state:
    /// "11100pppsn-ymrceffaaddlltbbggkhhiijjoooooooqqqqqqquuuuuuuvvvvvvv", c 0 and i 3 the bank, u half the register, d the
    /// coordinates less one.</summary>
    private void AddSamplerReads(int start, int count, int baseWord, ref SamplerReads reads)
    {
        const uint Smp = 0b11100, SecondaryAttributes = 3, ThreeCoordinates = 2, Reserved = 3;
        // a block that is not a real program can claim instructions outside its bytes (ShaderGenerator.ReadCode)
        if (count <= 0 || start < 0 || (long)start + (long)count * 8 > Data.Length)
        {
            return;
        }

        for (int i = 0; i < count; i++)
        {
            ulong instruction = ReadInstruction(start, i);
            uint coordinates = (uint)(instruction >> 42) & 3;
            if (instruction >> 59 != Smp || coordinates == Reserved)
            {
                continue;
            }

            bool cube = coordinates == ThreeCoordinates;
            bool namesState = (instruction >> 49 & 1) == 0 && (instruction >> 30 & 3) == SecondaryAttributes;
            if (!namesState)
            {
                reads.CopiedCube |= cube;
                reads.CopiedFlat |= !cube;
                continue;
            }

            int word = (int)(instruction >> 7 & 0x7F) << 1;
            foreach (GxpDependentSampler sampler in DependentSamplers)
            {
                int unit = sampler.ResourceIndexLayoutOffset / 4;
                if (baseWord + sampler.SaOffset != word || unit >= TextureUnits)
                {
                    continue;
                }

                if (cube)
                {
                    reads.Cubes |= 1u << unit;
                }
                else
                {
                    reads.Flat |= 1u << unit;
                }
            }
        }
    }

    // ---- vertex outputs (gxp::get_vertex_outputs)
    public const int OutPosition = 1 << 0, OutFog = 1 << 1, OutColor0 = 1 << 2, OutColor1 = 1 << 3, OutTexcoord0 = 1 << 4, OutPsize = 1 << 14;

    /// <summary>A fragment program with a DEPTHF instruction (it writes its own depth), known without translating it:
    /// the DEPTHF encoding ("11111011s-11...", the only 11111011 opcode with bits 52-53 set) among its instructions.
    /// Read from the code, not from <see cref="FlagDepthUsed"/>, as the translation (gl_FragDepth) does.</summary>
    public bool WritesFragmentDepth
    {
        get
        {
            // (computed once; two threads at the same time compute the same value)
            if (_writesFragmentDepth == 0)
            {
                _writesFragmentDepth = !IsVertex && (HasDepthf(PrimaryProgramStart, (int)PrimaryInstrCount) || HasDepthf(SecondaryProgramStart, SecondaryInstrCount)) ? (byte)2 : (byte)1;
            }

            return _writesFragmentDepth == 2;
        }
    }

    private byte _writesFragmentDepth;

    private bool HasDepthf(int start, int count)
    {
        // a block that is not a real program can claim instructions outside its bytes (ShaderGenerator.ReadCode)
        if (count <= 0 || start < 0 || (long)start + (long)count * 8 > Data.Length)
        {
            return false;
        }

        for (int i = 0; i < count; i++)
        {
            if ((ReadInstruction(start, i) >> 52 & 0xFF3) == 0xFB3)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>A vertex program that writes gl_PointSize (point sprites).</summary>
    public bool WritesPointSize => IsVertex && (VertexOutputs1 & 0x100) != 0;

    public int VertexOutputs(out byte[] coordInfos)
    {
        coordInfos = new byte[10];
        if (!IsVertex)
        {
            return 0;
        }

        uint vo1 = VertexOutputs1, vo2 = VertexOutputs2;
        int res = OutPosition;
        if ((vo1 & 0x200) != 0)
        {
            res |= OutFog;
        }

        if ((vo1 & 0x800) != 0)
        {
            res |= OutColor0;
        }

        if ((vo1 & 0x400) != 0)
        {
            res |= OutColor1;
        }

        for (int i = 0; i < 10; i++)
        {
            uint info = (vo2 >> (i * 3)) & 7;
            if (info != 0)
            {
                res |= OutTexcoord0 << i;
                coordInfos[i] = (byte)info;
            }
        }
        if ((vo1 & 0x100) != 0)
        {
            res |= OutPsize;
        }

        for (int i = 0; i < 8; i++)
        {
            if ((vo1 & (1u << i)) != 0)
            {
                res |= 1 << (15 + i);
            }
        }

        return res;
    }

    // ---- raw access helpers (offsets are relative to the field position for *_offset fields)
    private int Rel(int field) => field + (int)U32(field);
    // out-of-range reads give 0, so a damaged program parses (Validate reports what is wrong with it)
    public uint U32(int o) => o >= 0 && o + 4 <= Data.Length ? BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(o)) : 0;
    public ushort U16(int o) => o >= 0 && o + 2 <= Data.Length ? BinaryPrimitives.ReadUInt16LittleEndian(Data.AsSpan(o)) : (ushort)0;
    public ulong U64(int o) => o >= 0 && o + 8 <= Data.Length ? BinaryPrimitives.ReadUInt64LittleEndian(Data.AsSpan(o)) : 0;
    private byte U8(int o) => o >= 0 && o < Data.Length ? Data[o] : (byte)0;
    private float F32(int o) => BitConverter.UInt32BitsToSingle(U32(o));

    /// <summary>
    /// Checks that the header's tables (parameters, containers, literals, uniform buffers, dependent samplers) and the
    /// primary program lie inside <paramref name="data"/>; returns what is wrong, or null for a well-formed program.
    /// The "GXP\0" magic also turns up in data that is not a plain program: Tearaway's shaders/*.mofo files keep their
    /// programs inside the game's own serialisation (a SAND file, not the plain GXP bytes), and the shadertest scan of the game finds 574 blocks
    /// with shifted header fields, 569 of them with a table far past their end.
    /// </summary>
    public static string? Validate(ReadOnlySpan<byte> data)
    {
        const int Header = 0x98;
        if (data.Length < Header)
        {
            return $"size 0x{data.Length:X} is smaller than the 0x{Header:X}-byte header";
        }

        return Table(data, "parameter", 0x24, 0x28, 16) ?? Table(data, "container", 0x90, 0x94, 8) ?? Table(data, "literal", 0x70, 0x74, 8)
            ?? Table(data, "uniform buffer", 0x78, 0x7C, 8) ?? Table(data, "dependent sampler", 0x80, 0x84, 4)
            ?? Table(data, "primary program", 0x3C, 0x40, 8) ?? Secondary(data);
    }

    /// <summary>The secondary program runs from the offset at 0x48 to the one at 0x4C (each relative to its field).</summary>
    private static string? Secondary(ReadOnlySpan<byte> d)
    {
        long start = 0x48 + (long)BinaryPrimitives.ReadInt32LittleEndian(d[0x48..]), end = 0x4C + (long)BinaryPrimitives.ReadInt32LittleEndian(d[0x4C..]);
        if (end <= start)
        {
            return null; // none
        }

        return start < 0 || end > d.Length ? $"secondary program (0x{start:X}..0x{end:X}) is outside the 0x{d.Length:X}-byte program" : null;
    }

    private static string? Table(ReadOnlySpan<byte> d, string what, int countField, int offsetField, int entrySize)
    {
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(d[countField..]);
        if (count == 0)
        {
            return null;
        }

        long start = offsetField + (long)BinaryPrimitives.ReadInt32LittleEndian(d[offsetField..]), end = start + (long)count * entrySize;
        return start < 0 || end > d.Length ? $"{what} table ({count} x {entrySize} bytes at 0x{start:X}) is outside the 0x{d.Length:X}-byte program" : null;
    }

    private string CString(int o)
    {
        if (o < 0 || o >= Data.Length)
        {
            return "";
        }

        int e = Array.IndexOf(Data, (byte)0, o);
        return Encoding.ASCII.GetString(Data, o, (e < 0 ? Data.Length : e) - o);
    }

    public static DataType StoreType(ParamType paramType) => paramType switch
    {
        ParamType.F32 => DataType.F32,
        ParamType.F16 => DataType.F16,
        ParamType.U16 => DataType.UInt16,
        ParamType.S16 => DataType.Int16,
        ParamType.U8 => DataType.UInt8,
        ParamType.S8 => DataType.Int8,
        ParamType.C10 => DataType.C10,
        ParamType.U32 => DataType.UInt32,
        ParamType.S32 => DataType.Int32,
        _ => DataType.Unk,
    };

    public static int TypeSize(DataType dataType) => dataType switch
    {
        DataType.Int8 or DataType.UInt8 or DataType.O8 or DataType.C10 => 1,
        DataType.Int16 or DataType.UInt16 or DataType.F16 => 2,
        _ => 4,
    };

    public static bool IsFloat(DataType dataType) => dataType is DataType.C10 or DataType.F16 or DataType.F32;
    public static bool IsUnsigned(DataType dataType) => dataType is DataType.UInt8 or DataType.UInt16 or DataType.UInt32;
    public static bool IsSigned(DataType dataType) => dataType is DataType.Int8 or DataType.Int16 or DataType.Int32;
    public static bool IsInteger(DataType dataType) => IsUnsigned(dataType) || IsSigned(dataType);
}

// ---------------------------------------------------------------------------------- program inputs

public enum InputBank
{
    PrimAttr, SecAttr
}

public abstract record InputSource;
public sealed record UniformBufferInputSource(uint Base, uint Index) : InputSource;
public sealed record LiteralInputSource(float Data) : InputSource;
public sealed record AttributeInputSource(string Name, uint Index, byte Semantic, bool RegFormat) : InputSource;
public sealed record DependentSamplerInputSource(string Name, uint Index, uint LayoutPosition) : InputSource;

public sealed record ProgramInputItem(InputBank Bank, DataType Type, uint Offset, uint ComponentCount, uint ArraySize, InputSource Source);
public sealed record SamplerDesc(string Name, uint Index, bool IsCube);

public sealed class UniformBufferDesc
{
    public uint Index;
    public uint Size;          // in 32-bit words
    public uint RegStartOffset;
    public uint RegBlockSize;
    /// <summary>The buffer ends with an array (bone palettes, light tables). Hardware does no bounds checks on uniform
    /// buffer loads and shaders do index such arrays past their declared length (Uncharted declares
    /// g_mSkinTransforms[96] and reads entry 147; FIFA 13 declares Joint[180], 60 bones, and reads bones up to 255),
    /// so the buffer is read as far as the next buffer / mapped memory, up to
    /// <see cref="ProgramInput.MaxUbArrayInFloat"/>.</summary>
    public bool EndsWithArray;
}

public sealed class ProgramInput
{
    public const uint TextureBuffer = 15, LiteralBuffer = 16, ThreadBuffer = 18, DefaultUniformBuffer = 14, MaxUbInFloat = 2048;
    /// <summary>Words read from a buffer that ends with an array: a palette indexed by a U8 bone index spans 256 3x4
    /// matrices (12 KB). FIFA 13's player bodies index bones up to 255; at 8 KB bones 171-255 read the next buffer
    /// (or nothing) and the skinned vertices were stretched across the screen.</summary>
    public const uint MaxUbArrayInFloat = 4096;
    /// <summary>Debug (VITASHARP_UB_UNBOUNDED=1): size every indexed uniform buffer as unbounded (read up to the next buffer).</summary>
    private static readonly bool s_unboundedUbs = Environment.GetEnvironmentVariable(ShaderEnvVars.UbUnbounded) == "1";
    public static bool UnboundedUbsActive => s_unboundedUbs;

    public List<ProgramInputItem> Inputs { get; } = new();
    public List<SamplerDesc> Samplers { get; } = new();
    public List<UniformBufferDesc> UniformBuffers { get; } = new();

    /// <summary>Port of Vita3K shader::get_program_input.</summary>
    public static ProgramInput From(GxpProgram program)
    {
        var pi = new ProgramInput();
        var ubs = new SortedDictionary<uint, UniformBufferDesc>();
        uint investigated = 0;
        bool symbolsStripped = program.PrimaryRegCount == 0;

        foreach (GxpParameter gxpParameter in program.Parameters)
        {
            switch (gxpParameter.Category)
            {
                case ParamCategory.Uniform:
                case ParamCategory.Attribute:
                {
                    bool isUniform = gxpParameter.Category == ParamCategory.Uniform;
                    GxpContainer? container = program.ContainerByIndex(gxpParameter.ContainerIndex);
                    uint offset = gxpParameter.ResourceIndex;
                    if (container != null && isUniform)
                    {
                        offset = container.BaseSaOffset + gxpParameter.ResourceIndex;
                    }

                    DataType storeType = GxpProgram.StoreType(gxpParameter.Type);
                    if (!isUniform)
                    {
                        bool regformat = (program.UntypedPaRegs & (1ul << (int)gxpParameter.ResourceIndex)) != 0;
                        pi.Inputs.Add(new ProgramInputItem(InputBank.PrimAttr, storeType, offset, (uint)gxpParameter.ComponentCount, gxpParameter.ArraySize,
                            new AttributeInputSource(gxpParameter.Name, gxpParameter.ResourceIndex, gxpParameter.Semantic, regformat)));
                    }
                    else
                    {
                        uint vecSize = (uint)(gxpParameter.ComponentCount * GxpProgram.TypeSize(storeType));
                        if (gxpParameter.ArraySize != 1)
                        {
                            vecSize = GxpProgram.IsFloat(storeType) && gxpParameter.ComponentCount != 1 ? (vecSize + 7) & ~7u : (vecSize + 3) & ~3u;
                        }

                        uint paramSizeF32 = (gxpParameter.ArraySize * vecSize + 3) / 4;
                        investigated |= 1u << gxpParameter.ContainerIndex;
                        uint ci = (uint)gxpParameter.ContainerIndex;
                        if (!ubs.TryGetValue(ci, out UniformBufferDesc? b))
                        {
                            b = new UniformBufferDesc
                            {
                                Index = ci,
                                RegBlockSize = container?.SizeInF32 ?? 0,
                                RegStartOffset = container != null ? container.BaseSaOffset : offset,
                                Size = gxpParameter.ResourceIndex + paramSizeF32,
                                EndsWithArray = gxpParameter.ArraySize > 1,
                            };
                            ubs[ci] = b;
                        }
                        else
                        {
                            uint end = gxpParameter.ResourceIndex + paramSizeF32;
                            if (end > b.Size)
                            {
                                b.Size = end;
                                b.EndsWithArray = gxpParameter.ArraySize > 1;
                            }
                            else if (end == b.Size && gxpParameter.ArraySize > 1)
                            {
                                b.EndsWithArray = true;
                            }

                            if (container == null)
                            {
                                b.RegStartOffset = Math.Min(b.RegStartOffset, offset);
                            }
                        }
                    }
                    break;
                }
                case ParamCategory.Sampler:
                    pi.Samplers.Add(new SamplerDesc(gxpParameter.Name, gxpParameter.ResourceIndex, gxpParameter.IsSamplerCube));
                    break;
                case ParamCategory.UniformBuffer:
                    if (!ubs.TryGetValue(gxpParameter.ResourceIndex, out UniformBufferDesc? ub))
                    {
                        ubs[gxpParameter.ResourceIndex] = new UniformBufferDesc { Index = gxpParameter.ResourceIndex, Size = (gxpParameter.ArraySize + 3) / 4 };
                    }
                    else
                    {
                        ub.Size = Math.Max((gxpParameter.ArraySize + 3) / 4, ub.Size);
                    }

                    break;
            }
        }

        // A buffer declared only as a whole (UNIFORM_BUFFER parameter, no uniform parameters inside it) can still be
        // register resident: its container gives the secondary attribute registers the driver preloads with the
        // buffer's first words. Killzone Mercenary's lit programs keep the packed light indices of a draw in buffer 4
        // (container 4: SA 0, one word) and read SA 0 without any load; left unset, SA 0 held whatever the host
        // register contained, the light table was indexed with garbage and the HDR scene got blocks of +-65504.
        // Vita3K's get_program_input leaves these with reg_block_size 0 as well.
        foreach ((uint idx, UniformBufferDesc? b) in ubs)
        {
            if (b.RegBlockSize != 0 || idx >= TextureBuffer)
            {
                continue;
            }

            if (program.ContainerByIndex((int)idx) is { SizeInF32: > 0 } c)
            {
                b.RegBlockSize = c.SizeInF32;
                b.RegStartOffset = c.BaseSaOffset;
                b.Size = Math.Max(b.Size, c.SizeInF32);
            }
        }

        foreach ((uint idx, UniformBufferDesc? b) in ubs)
        {
            if ((((investigated & (1u << (int)idx)) == 0) && symbolsStripped) || b.Size == 1024)
            {
                b.Size = MaxUbInFloat;
            }
            else if ((s_unboundedUbs || b.EndsWithArray) && idx < DefaultUniformBuffer)
            {
                b.Size = Math.Max(b.Size, MaxUbArrayInFloat);
            }

            pi.UniformBuffers.Add(b);
        }

        if (!pi.UniformBuffers.Any(b => b.Index == DefaultUniformBuffer) && program.DefaultUniformBufferCount != 0)
        {
            var b = new UniformBufferDesc { Index = DefaultUniformBuffer, RegBlockSize = program.DefaultUniformBufferCount, Size = program.DefaultUniformBufferCount };
            pi.UniformBuffers.Add(b);
            ubs[DefaultUniformBuffer] = b;
        }

        GxpContainer? c19 = program.ContainerByIndex(19);
        uint baseOffset = c19?.BaseSaOffset ?? 0;
        foreach (GxpUniformBufferInfo info in program.UniformBuffers)
        {
            uint offset = baseOffset + info.LdstBaseOffset;
            if (info.ResideBuffer >= 15)
            {
                var b = new UniformBufferDesc { Index = info.ResideBuffer };
                b.Size = (uint)info.ResideBuffer switch
                {
                    TextureBuffer => program.TextureBufferCount,
                    LiteralBuffer => program.LiteralBufferCount,
                    ThreadBuffer => program.ThreadBufferCount,
                    _ => 0,
                };
                if (b.Size == 0)
                {
                    continue;
                }

                pi.UniformBuffers.Add(b);
                ubs[info.ResideBuffer] = b;
            }
            if (ubs.TryGetValue(info.ResideBuffer, out UniformBufferDesc? found))
            {
                pi.Inputs.Add(new ProgramInputItem(InputBank.SecAttr, DataType.UInt32, offset, 1, 1, new UniformBufferInputSource((uint)info.LdstBaseValue, found.Index)));
            }
        }

        if (c19 != null)
        {
            foreach (GxpDependentSampler gxpDependentSampler in program.DependentSamplers)
            {
                uint rsc = gxpDependentSampler.ResourceIndexLayoutOffset / 4u;
                SamplerDesc? samplerDesc = pi.Samplers.FirstOrDefault(x => x.Index == rsc);
                string name;
                if (samplerDesc == null)
                {
                    name = $"anonymousSampler{rsc}";
                    pi.Samplers.Add(new SamplerDesc(name, rsc, false));
                }
                else
                {
                    name = samplerDesc.Name;
                }

                pi.Inputs.Add(new ProgramInputItem(InputBank.SecAttr, DataType.UInt32, (uint)(c19.BaseSaOffset + gxpDependentSampler.SaOffset), 1, 1,
                    new DependentSamplerInputSource(name, rsc, gxpDependentSampler.ResourceIndexLayoutOffset % 4u)));
            }
        }

        GxpContainer? lc = program.ContainerByIndex(16) ?? c19;
        if (lc != null)
        {
            foreach (GxpLiteral gxpLiteral in program.Literals)
            {
                pi.Inputs.Add(new ProgramInputItem(InputBank.SecAttr, DataType.F32, lc.BaseSaOffset + gxpLiteral.Offset, 1, 1, new LiteralInputSource(gxpLiteral.Data)));
            }
        }

        if (program.IsVertex)
        {
            if ((program.Flags & GxpProgram.FlagIndexUsed) != 0)
            {
                pi.Inputs.Add(new ProgramInputItem(InputBank.PrimAttr, DataType.UInt32, program.SemanticIndexOffset, 1, 1,
                    new AttributeInputSource("gl_VertexIndex", 0, 15, false)));
            }

            if ((program.Flags & GxpProgram.FlagInstanceUsed) != 0)
            {
                pi.Inputs.Add(new ProgramInputItem(InputBank.PrimAttr, DataType.UInt32, program.SemanticInstanceOffset, 1, 1,
                    new AttributeInputSource("gl_InstanceIndex", 0, 16, false)));
            }
        }
        return pi;
    }
}
