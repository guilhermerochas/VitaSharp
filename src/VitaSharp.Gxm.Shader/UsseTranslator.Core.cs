using System.Globalization;
using System.Numerics;

namespace VitaSharp.Core.Gxm.Shader;

public enum Bank { Temp, PrimAttr, Output, SecAttr, FpInternal, Special, Global, FpConstant, Immediate, Index, Indexed1, Indexed2, Predicate, Invalid }

public enum Sw : byte { X, Y, Z, W, Zero, One, Two, Half, Undef }

[Flags]
public enum OpFlags { None = 0, Abs = 1, Neg = 2, Gpi = 4 }

public struct Operand
{
    public int Num;
    public Bank Bank;
    public OpFlags Flags;
    public Sw[] Swizzle;
    public DataType Type;
    public int Index; // 0..2 = src0..src2, 3 = dest (repeat increment tables)
    public bool IndexCountsPairs; // an indexed operand of 64 bits: its index register counts pairs of words

    public static Operand Make(int index) => new() { Num = 0, Bank = Bank.Invalid, Swizzle = [Sw.X, Sw.Y, Sw.Z, Sw.W], Type = DataType.F32, Index = index };

    public readonly bool IsSame(in Operand o, int mask)
    {
        if (o.Bank != Bank || o.Num != Num || o.IndexCountsPairs != IndexCountsPairs)
        {
            return false;
        }

        for (int i = 0; i < 4; i++)
        {
            if ((mask & (1 << i)) != 0 && Swizzle[i] != o.Swizzle[i])
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>A typed GLSL expression: kind f/i/u/b and component count 1..4.</summary>
public readonly record struct Val(string E, char K, int N)
{
    /// <summary>Per component (in order), where the F32 value comes from when it is statically known: an unmodified primary
    /// attribute word or a constant (<see cref="UsseTranslator.PositionSources"/>); null when not known.</summary>
    public ValueSource?[]? Sources { get; init; }

    /// <summary>A variable, a register word, a plain number or components of one: naming it again costs nothing, so a value
    /// used more than once needs no variable of its own.</summary>
    public bool IsName { get; init; }

    /// <summary>The operation behind the text, or null when the value is only GLSL.</summary>
    internal ShaderExpression? Node { get; init; }

    public string GlslType => K switch
    {
        'f' => N == 1 ? "float" : $"vec{N}",
        'i' => N == 1 ? "int" : $"ivec{N}",
        'u' => N == 1 ? "uint" : $"uvec{N}",
        _ => N == 1 ? "bool" : $"bvec{N}",
    };
    public override string ToString() => E;
}

/// <summary>One term of a <see cref="ValueSource"/>: <see cref="Factor"/> times primary attribute word
/// <see cref="AttrWord"/> (when not -1) times secondary-attribute word <see cref="SaWord"/> (when not -1; a word the
/// program reads from a uniform buffer, <see cref="UsseTranslator.SetUniformWord"/>).</summary>
public readonly record struct ValueTerm(int AttrWord, int SaWord, float Factor);

/// <summary>
/// A statically known F32 value: a sum of <see cref="ValueTerm"/>s, each a constant times at most one primary attribute
/// word and at most one uniform word. An unmodified attribute copy is <see cref="Attr"/>, a literal <see cref="Const"/>; a
/// position transformed by a uniform matrix (x = pos.x * m0 + pos.y * m4 + pos.z * m8 + m12) is four terms.
/// </summary>
public readonly struct ValueSource : IEquatable<ValueSource>
{
    /// <summary>Most terms a value keeps (a 4x4 matrix row times a position with w = 1 is 4).</summary>
    public const int MaxTerms = 8;

    private readonly ValueTerm[]? _terms;

    private ValueSource(ValueTerm[] terms) => _terms = terms;

    /// <summary>The terms (empty: the constant 0).</summary>
    public ReadOnlySpan<ValueTerm> Terms => _terms ?? [];

    public static ValueSource Attr(int word) => new([new ValueTerm(word, -1, 1f)]);

    public static ValueSource Const(float value) => value == 0f ? new ValueSource([]) : new ValueSource([new ValueTerm(-1, -1, value)]);

    /// <summary>A uniform word of the secondary-attribute bank.</summary>
    public static ValueSource Uniform(int saWord) => new([new ValueTerm(-1, saWord, 1f)]);

    /// <summary>Only constant terms (no attribute, no uniform).</summary>
    public bool IsConstant => AllTerms(term => term.AttrWord < 0 && term.SaWord < 0);

    /// <summary>The value of a constant (the sum of its terms).</summary>
    public float Constant
    {
        get
        {
            float sum = 0f;
            foreach (ValueTerm term in Terms)
            {
                if (term.AttrWord < 0 && term.SaWord < 0)
                {
                    sum += term.Factor;
                }
            }

            return sum;
        }
    }

    /// <summary>The attribute word of an unmodified attribute copy, else -1.</summary>
    public int AttrWord => Terms.Length == 1 && Terms[0] is { SaWord: < 0, Factor: 1f } only ? only.AttrWord : -1;

    private bool AllTerms(Func<ValueTerm, bool> test)
    {
        foreach (ValueTerm term in Terms)
        {
            if (!test(term))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The product of two known values, when every product of their terms has at most one attribute word and
    /// one uniform word (else null).</summary>
    public static ValueSource? Multiply(ValueSource first, ValueSource second)
    {
        var terms = new List<ValueTerm>(first.Terms.Length * second.Terms.Length);
        foreach (ValueTerm left in first.Terms)
        {
            foreach (ValueTerm right in second.Terms)
            {
                if ((left.AttrWord >= 0 && right.AttrWord >= 0) || (left.SaWord >= 0 && right.SaWord >= 0))
                {
                    return null;
                }

                terms.Add(new ValueTerm(Math.Max(left.AttrWord, right.AttrWord), Math.Max(left.SaWord, right.SaWord), left.Factor * right.Factor));
            }
        }

        return Normalized(terms);
    }

    /// <summary>The sum of two known values (null past <see cref="MaxTerms"/> terms).</summary>
    public static ValueSource? Add(ValueSource first, ValueSource second)
    {
        var terms = new List<ValueTerm>(first.Terms.Length + second.Terms.Length);
        terms.AddRange(first.Terms);
        terms.AddRange(second.Terms);
        return Normalized(terms);
    }

    /// <summary>Like terms merged (their factors added), zero terms dropped, in a fixed order; null past
    /// <see cref="MaxTerms"/> terms.</summary>
    private static ValueSource? Normalized(List<ValueTerm> terms)
    {
        var merged = new List<ValueTerm>(terms.Count);
        foreach (ValueTerm term in terms)
        {
            int index = merged.FindIndex(other => other.AttrWord == term.AttrWord && other.SaWord == term.SaWord);
            if (index < 0)
            {
                merged.Add(term);
            }
            else
            {
                merged[index] = merged[index] with { Factor = merged[index].Factor + term.Factor };
            }
        }

        merged.RemoveAll(term => term.Factor == 0f);
        if (merged.Count > MaxTerms)
        {
            return null;
        }

        merged.Sort((a, b) => a.AttrWord != b.AttrWord ? a.AttrWord.CompareTo(b.AttrWord) : a.SaWord.CompareTo(b.SaWord));
        return new ValueSource(merged.ToArray());
    }

    public bool Equals(ValueSource other) => Terms.SequenceEqual(other.Terms);

    public override bool Equals(object? obj) => obj is ValueSource other && Equals(other);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (ValueTerm term in Terms)
        {
            hash.Add(term);
        }

        return hash.ToHashCode();
    }

    public static bool operator ==(ValueSource left, ValueSource right) => left.Equals(right);

    public static bool operator !=(ValueSource left, ValueSource right) => !left.Equals(right);

    public override string ToString() => Terms.Length == 0 ? "0" : string.Join(" + ", Terms.ToArray().Select(term =>
        string.Join(" * ", new[] { term.Factor.ToString(CultureInfo.InvariantCulture), term.AttrWord >= 0 ? $"pa{term.AttrWord}" : null, term.SaWord >= 0 ? $"sa{term.SaWord}" : null }.Where(part => part != null))));
}

/// <summary>
/// USSE → GLSL translator. The register model follows Vita3K: every bank is an array of vec4 holding raw
/// 32-bit words; typed loads/stores pack and unpack f16/u16/u8/c10 data inside those words.
/// </summary>
public sealed partial class UsseTranslator
{
    private readonly GxpProgram _program;
    private readonly IShaderEmitter _emitter;
    private int _tmp;
    public bool SecondProgram { get; set; }
    public int TextureBufferSaOffset { get; set; } = -1;
    public int LiteralBufferSaOffset { get; set; } = -1;
    public int ThreadBufferSaOffset { get; set; } = -1;
    public int TextureBufferBase { get; set; }
    public int LiteralBufferBase { get; set; }
    public int ThreadBufferBase { get; set; }
    public bool UsesFragDepth { get; private set; }
    /// <summary>The program kills fragments (KILL: a <c>discard</c>): the depth/stencil tests cannot run before it.</summary>
    public bool UsesDiscard { get; private set; }
    public bool UsesThreadBuffer { get; private set; }
    /// <summary>The program stores to memory through a buffer pointer (<c>storeMemory</c>, see
    /// <see cref="ShaderGenerator.MemoryStores"/>).</summary>
    public bool WritesMemory { get; private set; }
    /// <summary>The program loads four words at a time through <c>fetch4</c> (<see cref="ShaderGenerator.VectorLoads"/>).</summary>
    public bool UsesVectorLoads { get; private set; }
    /// <summary>Secondary-attribute words the generator fills with a constant buffer pointer: a memory load through one
    /// with immediate offsets has a compile-time address, which the driver reads as a promoted uniform (no load at
    /// all), so it stays a word load (<see cref="ShaderGenerator.VectorLoads"/> would hide the constant).</summary>
    public HashSet<int> ConstantPointerWords { get; } = new();
    public readonly Dictionary<int, SamplerUse> Samplers = new(); // keyed by SA offset (dependent) or REG_SA_COUNT+index
    public readonly HashSet<string> Warnings = new();

    /// <summary>The program is written as SPIR-V: a texture read GLSL has no function for is written without what makes it
    /// invalid, with a warning. In the GLSL of the other path it stays as it is (its recorded text is the shader cache's).</summary>
    public bool FixesInvalidReads { get; init; }
    /// <summary>The warnings that name an instruction (or an encoding of one) the translator does not implement: the
    /// program runs without it. A subset of <see cref="Warnings"/>, kept apart so tools can tell a missing instruction
    /// from a degraded operand (the shader corpus verdict).</summary>
    public readonly HashSet<string> UnsupportedInstructions = new();
    /// <summary>The global registers (special bank with 0x40) the program reads, by number (log and F8 line:
    /// <see cref="GlobalRegisters.Describe"/>).</summary>
    public readonly SortedSet<int> GlobalRegistersRead = new();

    /// <summary>Records an instruction the translator does not implement (a warning and an unsupported instruction).</summary>
    private void Unsupported(string what)
    {
        Warnings.Add(what);
        UnsupportedInstructions.Add(what);
    }
    /// <summary>Banks accessed at a dynamic word index through the switch helpers (<see cref="ShaderGenerator.LowerDynamicIndexing"/>).</summary>
    public readonly HashSet<Bank> DynBanks = [];

    // repeat state (SMLSI / SMBO can modify the increment tables)
    private readonly int[,] _repeatIncrease = new int[4, 17];
    private readonly int[] _repeatMultiplier = new int[4];

    public int MaxTemp, MaxPa, MaxSa, MaxOut, MaxFi;

    // per-operand colour format control (SETFC, PowerVR SGX DDK usp/hwinst.c USP_FMTCTL_U8_OR_C10): while on, bit 6 of
    // a colour instruction's register number (SOP2, SOP3, SOPWM = SOP2M) selects C10 data instead of U8
    // (sgxdefs.h EURASIA_USE_FMTSELECT 0x40). Programs that never run SETFC use the format bit (Front Wars' sprite
    // programs modulate their C10 colour with SOP2M operands numbered 64 and 66 = C10 pa0 and pa2), so it starts on.
    private bool _colourFormatControl = true;

    /// <summary>
    /// The data type of a colour instruction's operand, from its register number: U8, or C10 when the format control
    /// is on and the number has the format bit (0x40), which is then removed. Only register banks carry the bit
    /// (temporaries, outputs, primary and secondary attributes); constants, immediates, indexed and internal
    /// registers are U8 (usp/hwinst.c: no format control for those register types).
    /// </summary>
    private void ColourOperandFormat(ref Operand operand)
    {
        operand.Type = DataType.UInt8;
        if (!_colourFormatControl || (operand.Num & 0x40) == 0 || operand.Bank is not (Bank.Temp or Bank.Output or Bank.PrimAttr or Bank.SecAttr))
        {
            return;
        }

        operand.Num &= ~0x40;
        operand.Type = DataType.C10;
    }

    /// <summary>Stores a colour instruction's float result in its destination's format: bytes for U8, C10 as is.</summary>
    private void StoreColour(Operand dest, Val value, int mask, int offset = 0)
    {
        Val stored = dest.Type == DataType.C10 ? value : ToInt(value, DataType.UInt8, true);
        Store(dest, stored, mask, offset);
    }

    /// <summary>SETFC (special instruction, MOE control category, operation 5): word 0 bit 8 turns the per-operand
    /// colour format control on or off (sgxdefs.h EURASIA_USE0_MOECTRL_SETFC_COL_SETFMTCTL).</summary>
    private void SetFormatControl(UsseInst inst)
    {
        ulong raw = inst.Raw;
        if ((raw >> 59) == 0x1F && ((raw >> 56) & 7) == 5 && ((raw >> 52) & 3) == 1)
        {
            _colourFormatControl = (raw & 0x100) != 0;
        }
    }

    // data type of the last write to each register word (program order, statically addressed words only). Bit-copy
    // moves carry the source word's type, so a word VPCK'd to U8 stays U8 when moved to the output registers.
    private readonly Dictionary<(Bank, int), DataType> _wordType = new();

    /// <summary>Type of the last translated write to a register word (null: never written or not statically known).</summary>
    public DataType? WordType(Bank bank, int word) => _wordType.TryGetValue((bank, word), out DataType dataType) ? dataType : null;

    // register words that hold an unmodified copy of a secondary-attribute word (program order, statically addressed
    // words only; any later write to the word drops it). A program can copy a dependent sampler's texture state out of
    // the SA bank into temporaries and name those in SMP instead of the SA words.
    private readonly Dictionary<(Bank, int), int> _saCopy = new();

    // register words whose F32 value is statically known (program order, statically addressed words, written outside
    // any predicate, branch or loop block; any later write drops it): an unmodified primary attribute word or a constant
    private readonly Dictionary<(Bank, int), ValueSource> _valueSource = new();

    /// <summary>
    /// Where each component of the vertex program's output position comes from (x, y, z, w; null entries unknown), set
    /// when the position is emitted. A position copied from a vertex attribute (post-processing quads that place
    /// themselves in clip space) lets the renderer know the rectangle a draw writes without running the program.
    /// </summary>
    public ValueSource?[]? PositionSources { get; set; }

    /// <summary>
    /// Marks secondary-attribute word <paramref name="saWord"/> as loaded from a uniform buffer before the program runs
    /// (the generator's copy of register-resident uniform blocks): reading it gives <see cref="ValueSource.Uniform"/>
    /// until the program writes it. A position transformed by a uniform matrix stays known in terms of those words.
    /// </summary>
    public void SetUniformWord(int saWord)
    {
        _valueSource[(Bank.SecAttr, saWord)] = ValueSource.Uniform(saWord);
    }

    /// <summary>The SA word a register word is an unmodified copy of (the word itself for the SA bank), or -1.</summary>
    private int SaWordOf(Bank bank, int word) => bank == Bank.SecAttr ? word : _saCopy.TryGetValue((bank, word), out int sa) ? sa : -1;

    /// <summary>Records that a register word now holds an unmodified copy of SA word <paramref name="saWord"/>.</summary>
    private void SetSaCopy(Bank bank, int word, int saWord)
    {
        if (bank is Bank.Indexed1 or Bank.Indexed2 or Bank.FpInternal or Bank.SecAttr || saWord < 0)
        {
            return;
        }

        _saCopy[(bank, word)] = saWord;
    }

    /// <summary>Records the data a bit-copy move left in a register word (the source word's type).</summary>
    private void SetWordType(Bank bank, int word, DataType type)
    {
        if (bank is Bank.Indexed1 or Bank.Indexed2 or Bank.FpInternal)
        {
            return;
        }

        _wordType[(bank, word)] = type;
    }

    /// <param name="Reinterpreted">a fragment texture that reinterprets a render target at the internal resolution: read
    /// through <see cref="ReinterpretedTexel"/></param>
    public sealed record SamplerUse(string GlslName, uint Index, bool IsCube, DataType ComponentType, int ComponentCount, bool Reinterpreted = false)
    {
        /// <summary>The GLSL helper that reads a <see cref="Reinterpreted"/> texture (<see cref="ShaderGenerator.RtFetchHelper"/>).</summary>
        public string RtFetchName => $"rtfetch_{GlslName}";
    }

    /// <param name="emitter">what the shader is written through (null: GLSL only)</param>
    public UsseTranslator(GxpProgram program, IShaderEmitter? emitter = null)
    {
        _program = program;
        _emitter = emitter ?? new GlslEmitter();
        ResetRepeat();
    }

    public void ResetRepeat()
    {
        for (int i = 0; i < 4; i++)
        {
            for (int j = 0; j < 17; j++)
            {
                _repeatIncrease[i, j] = j;
            }
        }

        ResetRepeatMultiplier();
    }

    private void ResetRepeatMultiplier()
    {
        for (int i = 0; i < 4; i++)
        {
            _repeatMultiplier[i] = 2;
        }
    }
    private void SetRepeatMultiplier(int a, int b, int c, int d)
    {
        _repeatMultiplier[0] = a;
        _repeatMultiplier[1] = b;
        _repeatMultiplier[2] = c;
        _repeatMultiplier[3] = d;
    }

    public IShaderEmitter Emitter => _emitter;
    public string Body => _emitter.Body;
    public void Line(string s) => _emitter.Raw(s);
    public void Open(string s)
    {
        Line(s + " {");
        _emitter.Depth++;
    }
    public void Close()
    {
        _emitter.Depth--;
        Line("}");
    }
    private string Tmp() => "t" + (_tmp++).ToString(CultureInfo.InvariantCulture);

    public static string F(float f)
    {
        // NaN bit patterns are often packed integer data (a U16x2 clear colour 0xFFFFFFFF): keep the exact bits
        if (float.IsNaN(f))
        {
            return $"uintBitsToFloat(0x{BitConverter.SingleToUInt32Bits(f):X8}u)";
        }

        if (float.IsPositiveInfinity(f))
        {
            return "uintBitsToFloat(0x7F800000u)";
        }

        if (float.IsNegativeInfinity(f))
        {
            return "uintBitsToFloat(0xFF800000u)";
        }
        // denormals (often packed f16/u8 data reinterpreted as f32) would be flushed by the compiler: keep exact bits
        if (float.IsSubnormal(f) || (f == 0 && float.IsNegative(f)))
        {
            return $"uintBitsToFloat(0x{BitConverter.SingleToUInt32Bits(f):X8}u)";
        }

        string s = f.ToString("R", CultureInfo.InvariantCulture);
        if (!s.Contains('.') && !s.Contains('E') && !s.Contains('e'))
        {
            s += ".0";
        }

        return s;
    }

    public Val Literal(float value) => _emitter.Constant(F(value), 'f', BitConverter.SingleToUInt32Bits(value), IsPlainNumber(value));

    /// <summary>Whether <see cref="F"/> writes <paramref name="value"/> with digits and a point alone: no sign, no exponent (below
    /// 0.0001 and from 1E+09 on) and not by its bits (-0, NaN, the infinities and the denormals).</summary>
    private static bool IsPlainNumber(float value) => BitConverter.SingleToUInt32Bits(value) == 0 || value is >= 0.0001f and < 1E+09f;

    internal Val Literal(int value) => _emitter.Constant(value.ToString(CultureInfo.InvariantCulture), 'i', (uint)value, isName: value >= 0);

    internal Val Literal(uint value) => _emitter.Constant(value.ToString(CultureInfo.InvariantCulture) + "u", 'u', value);

    private Val Zero(char kind) => kind switch
    {
        'i' => Literal(0),
        'u' => Literal(0u),
        _ => Literal(0f),
    };

    /// <summary><paramref name="value"/> in each of <paramref name="count"/> float components.</summary>
    public Val SplatLiteral(float value, int count) => _emitter.Splat(Literal(value), count);

    private Val Bind(Val v) => v.IsName ? v : _emitter.Declare(v, Tmp()) with { Sources = v.Sources };

    // ------------------------------------------------------------------ register banks

    private void Track(Bank b, int word)
    {
        int v = word >> 2;
        switch (b)
        {
            case Bank.Temp:
                MaxTemp = Math.Max(MaxTemp, v);
                break;
            case Bank.PrimAttr:
                MaxPa = Math.Max(MaxPa, v);
                break;
            case Bank.SecAttr:
                MaxSa = Math.Max(MaxSa, v);
                break;
            case Bank.Output:
                MaxOut = Math.Max(MaxOut, v);
                break;
            case Bank.FpInternal:
                MaxFi = Math.Max(MaxFi, v);
                break;
        }
    }

    private const string Comps = ShaderEmitterText.Components;

    /// <summary>Expression for raw 32-bit word (as float) at constant word index.</summary>
    private Val Word(Bank b, int w)
    {
        Track(b, w);
        return _emitter.Word(b, w);
    }

    // primary attribute registers (groups of four words) written so far: by the program inputs, which the generator
    // stores first, and by the program; a read of a register outside them reads a value nothing ever wrote
    private readonly HashSet<int> _paWrittenRegisters = [];
    private bool _paWrittenDynamically;

    /// <summary>A word read by an instruction: also reports (once per register, in <see cref="Warnings"/>, so the
    /// shader table of an F8 capture flags the program) a primary attribute register nothing wrote: no input fills it
    /// and no instruction before wrote it. Front Wars' SOP2M operands numbered 64 and 66 read pa64/pa66 so, before the
    /// C10 format bit was decoded: the sprites came out with alpha 0.</summary>
    private Val ReadWord(Bank b, int w)
    {
        if (b == Bank.PrimAttr && !_paWrittenDynamically && !_paWrittenRegisters.Contains(w >> 2))
        {
            Warnings.Add($"reads pa{w} (register never written: no input, no earlier instruction)");
        }

        return Word(b, w);
    }

    /// <summary>Expression for a raw word at a dynamic index.</summary>
    private Val WordDyn(Bank b, Val idx)
    {
        Track(b, 255);
        if (ShaderGenerator.LowerDynamicIndexing)
        {
            // Adreno quirk: no dynamic vector component index, a switch helper instead (ShaderGenerator.DynHelpers)
            DynBanks.Add(b);
            return _emitter.WordBySwitch(b, idx);
        }
        return _emitter.WordAt(b, idx);
    }

    /// <summary>The first word an indexed operand names, plus <paramref name="shift"/>: the index register counts registers of the
    /// operand's width, pairs of words for a double (64-bit) operand and single words for a 32-bit one. Jak and Daxter's
    /// alpha test picks one of three words in a row (its result for less, equal and greater) with a 32-bit operand.</summary>
    private Val IndexedBase(in Operand operand, int shift)
    {
        int register = operand.Bank == Bank.Indexed1 ? 0 : 1;
        int offset = IndexedOffset(operand.Num) + shift;
        Val index = _emitter.IndexRegister(register);
        if (!operand.IndexCountsPairs)
        {
            return _emitter.Apply(ShaderOp.Add, 'i', 1, index, Literal(offset)).As($"(idx[{register}] + {offset})");
        }

        return _emitter.Apply(ShaderOp.Add, 'i', 1, _emitter.Apply(ShaderOp.Multiply, 'i', 1, index, Literal(2)), Literal(offset))
            .As($"(idx[{register}] * 2 + {offset})");
    }

    private Val DynamicWord(Val dynBase, int rel) => _emitter.Apply(ShaderOp.Add, 'i', 1, dynBase, Literal(rel)).As($"{dynBase} + {rel}");

    /// <summary>Statement writing <paramref name="value"/> to a word: an assignment, or with
    /// <see cref="ShaderGenerator.LowerDynamicIndexing"/> a dynamically indexed word goes through its switch helper.</summary>
    private void AssignWord(Bank b, Val? dynBase, int baseWord, int rel, Val value)
    {
        if (_valueSource.Count > 0)
        {
            if (dynBase == null)
            {
                _valueSource.Remove((b, baseWord + rel));
            }
            else
            {
                foreach ((Bank, int) key in _valueSource.Keys.Where(key => key.Item1 == b).ToList())
                {
                    _valueSource.Remove(key);
                }
            }
        }
        if (_saCopy.Count > 0)
        {
            if (dynBase == null)
            {
                _saCopy.Remove((b, baseWord + rel));
            }
            else
            {
                foreach ((Bank, int) k in _saCopy.Keys.Where(k => k.Item1 == b).ToList())
                {
                    _saCopy.Remove(k);
                }
            }
        }
        if (b == Bank.PrimAttr)
        {
            if (dynBase == null)
            {
                _paWrittenRegisters.Add((baseWord + rel) >> 2);
            }
            else
            {
                _paWrittenDynamically = true;
            }
        }

        if (dynBase is { } switchBase && ShaderGenerator.LowerDynamicIndexing)
        {
            Track(b, 255);
            DynBanks.Add(b);
            _emitter.AssignBySwitch(b, DynamicWord(switchBase, rel), value);
            return;
        }
        _emitter.Assign(dynBase is { } indexBase ? WordDyn(b, DynamicWord(indexBase, rel)) : Word(b, baseWord + rel), value);
    }

    private const int C10Bits = 10, C10PerWord = 3;

    private static int PackedCount(DataType dataType) => dataType == DataType.C10 ? C10PerWord : 4 / GxpProgram.TypeSize(dataType);

    private static char KindOf(DataType dataType) => GxpProgram.IsSigned(dataType) ? 'i' : GxpProgram.IsUnsigned(dataType) ? 'u' : 'f';

    private Val ConstOf(Sw sw, char kind)
    {
        float v = SwizzleConstant(sw);
        return kind switch
        {
            'f' => Literal(v),
            'i' => Literal((int)v),
            _ => Literal((uint)v),
        };
    }

    private static float SwizzleConstant(Sw sw) => sw switch { Sw.One => 1f, Sw.Two => 2f, Sw.Half => 0.5f, _ => 0f };

    /// <summary>The statically known value of an F32 register word: a primary attribute word itself, or a tracked copy.</summary>
    private ValueSource? KnownSource(Bank bank, int word)
    {
        if (bank == Bank.PrimAttr)
        {
            return ValueSource.Attr(word);
        }

        return _valueSource.TryGetValue((bank, word), out ValueSource known) ? known : null;
    }

    private Val ApplyModifiers(Val v, OpFlags opFlags)
    {
        if ((opFlags & OpFlags.Abs) != 0)
        {
            if (v.K == 'u')
            {
                return v;
            }

            v = _emitter.Apply(ShaderOp.Abs, v.K, v.N, v);
        }
        if ((opFlags & OpFlags.Neg) != 0)
        {
            v = _emitter.Apply(v.K == 'u' ? ShaderOp.NegateUnsigned : ShaderOp.Negate, v.K, v.N, v);
        }

        return v;
    }

    /// <summary>
    /// Component <paramref name="component"/> of a 32-bit global register with the uint value <paramref name="value"/>,
    /// read as the operand's type: the same bits a component has in a word of the other banks. Killzone Mercenary's
    /// luminance pass packs byte 1 of G43 (the tile's y); byte 0 for every component put its light classes in the
    /// wrong tiles. That the byte selects the tile's y is proven by that game; the other types follow the register
    /// layout of the other banks and are ASSUMED, not checked on a Vita.
    /// <para>Also ASSUMED: a component past the register's 32 bits (a 16-bit z, a 32-bit y) reads the register again.
    /// The shader says so in a warning; what the console reads there is not known.</para>
    /// </summary>
    private Val PixelRegisterComponent(in Operand op, Val value, int component)
    {
        int perRegister = op.Type switch
        {
            DataType.UInt8 or DataType.Int8 or DataType.O8 => 4,
            DataType.C10 => 3,
            DataType.UInt16 or DataType.Int16 or DataType.F16 => 2,
            _ => 1,
        };
        if (component >= perRegister)
        {
            Warnings.Add($"Global register {op.Num}: component {component} as {op.Type} lies past its 32 bits (read from its start)");
            component %= perRegister;
        }

        return op.Type switch
        {
            DataType.UInt32 => value,
            DataType.Int32 => _emitter.Convert(value, 'i'),
            DataType.F16 => _emitter.Component(_emitter.Apply(ShaderOp.UnpackHalf, 'f', 2, value), component).As($"unpackHalf2x16({value}).{Comps[component]}"),
            DataType.UInt16 => Bits('u', 16),
            DataType.Int16 => Bits('i', 16),
            DataType.UInt8 or DataType.O8 => Bits('u', 8),
            DataType.Int8 => Bits('i', 8),
            DataType.C10 => UnpackC10(_emitter.Apply(ShaderOp.UintBitsToFloat, 'f', 1, value), component),
            _ => _emitter.Apply(ShaderOp.UintBitsToFloat, 'f', 1, value),
        };

        Val Bits(char kind, int bits) =>
            _emitter.Apply(ShaderOp.ExtractBits, kind, 1, kind == 'i' ? _emitter.Convert(value, 'i') : value, Literal(bits * component), Literal(bits));
    }

    /// <summary>Component <paramref name="component"/> (0-2) of a word of C10 data (<c>unpackC10</c>): ten signed bits, 255 is 1.0.</summary>
    private Val UnpackC10(Val word, int component)
    {
        Val field = _emitter.Apply(ShaderOp.ExtractBits, 'i', 1, _emitter.Apply(ShaderOp.FloatBitsToInt, 'i', 1, word), Literal(C10Bits * component), Literal(C10Bits));
        return _emitter.Apply(ShaderOp.Divide, 'f', 1, _emitter.Convert(field, 'f'), Literal(IntNormRange(DataType.C10)))
            .As($"unpackC10({word}).{Comps[component]}");
    }

    /// <summary>The word of C10 data that holds the three floats of <paramref name="colour"/> (<c>packC10</c>), each kept within
    /// -2 and 2.</summary>
    private Val PackC10(Val colour)
    {
        Val rounded = _emitter.Apply(ShaderOp.QuantizeNormalized, 'f', C10PerWord, colour, SplatLiteral(-2f, C10PerWord), SplatLiteral(2f, C10PerWord),
            SplatLiteral(IntNormRange(DataType.C10), C10PerWord));
        Val fields = _emitter.Convert(_emitter.Convert(rounded, 'i'), 'u');
        Val word = Field(0);
        for (int component = 1; component < C10PerWord; component++)
        {
            word = Bitwise(ShaderOp.Or, word, Bitwise(ShaderOp.ShiftLeft, Field(component), Literal((uint)(C10Bits * component))));
        }

        return _emitter.Apply(ShaderOp.UintBitsToFloat, 'f', 1, word).As($"packC10({colour})");

        Val Field(int component) => Bitwise(ShaderOp.And, Comp(fields, component), Literal((1u << C10Bits) - 1));
    }

    /// <summary>Port of Vita3K utils::load.</summary>
    public Val Load(Operand op, int destMask, int shift = 0)
    {
        if (destMask == 0)
        {
            destMask = 1;
        }

        char kind = KindOf(op.Type);

        if (op.Bank == Bank.FpConstant)
        {
            var cs = new List<Val>();
            var constSources = new List<ValueSource?>();
            for (int i = 0; i < 4; i++)
            {
                if ((destMask & (1 << i)) == 0)
                {
                    continue;
                }

                Sw sw = op.Swizzle[i];
                if (sw >= Sw.Zero)
                {
                    cs.Add(ConstOf(sw, kind));
                    constSources.Add(ValueSource.Const(SwizzleConstant(sw)));
                    continue;
                }
                int s = (int)sw;
                if (op.Type is DataType.F32 or DataType.UInt32 or DataType.Int32)
                {
                    uint[] table = s == 1 ? UsseConstants.F32Bank1 : UsseConstants.F32Bank0;
                    uint raw = op.Num < table.Length ? table[op.Num] : 0;
                    cs.Add(_emitter.Constant(kind == 'f' ? $"uintBitsToFloat({raw}u)" : kind == 'u' ? $"{raw}u" : $"int({raw}u)", kind, raw, isName: kind == 'u'));
                    constSources.Add(op.Type == DataType.F32 ? ValueSource.Const(BitConverter.UInt32BitsToSingle(raw)) : null);
                }
                else
                {
                    float[] table = s switch { 1 => UsseConstants.F16Bank1, 2 => UsseConstants.F16Bank2, 3 => UsseConstants.F16Bank3, _ => UsseConstants.F16Bank0 };
                    float fv = op.Num < table.Length ? table[op.Num] : 0;
                    if (kind == 'f')
                    {
                        cs.Add(Literal(fv));
                    }
                    else
                    {
                        ushort h = BitConverter.HalfToUInt16Bits((Half)fv);
                        cs.Add(kind == 'u' ? Literal((uint)h) : Literal((int)(short)fv));
                    }
                    constSources.Add(null);
                }
            }
            Val constant = _emitter.Compose(cs, kind);
            if (kind == 'f' && op.Type == DataType.F32)
            {
                constant = constant with { Sources = constSources.ToArray() };
            }

            return ApplyModifiers(constant, op.Flags);
        }

        if (op.Bank == Bank.FpInternal)
        {
            op.Type = op.Type switch
            {
                DataType.F16 => DataType.F32,
                DataType.Int16 or DataType.Int8 => DataType.Int32,
                DataType.UInt16 or DataType.UInt8 => DataType.UInt32,
                _ => op.Type,
            };
            kind = KindOf(op.Type);
            op.Num <<= 2;
            shift <<= 2;
        }

        if (op.Bank == Bank.Predicate)
        {
            return _emitter.Predicate(op.Num);
        }

        if (op.Bank == Bank.Index)
        {
            // the USSE has two index registers (numbers 1 and 2: i.l, i.h); any other number names none, reads 0
            if (op.Num is not (1 or 2))
            {
                Warnings.Add($"read of index register {op.Num} (0)");
                return Zero(kind == 'u' ? 'u' : 'i');
            }
            Val index = _emitter.IndexRegister(op.Num - 1);
            int sz = GxpProgram.TypeSize(op.Type);
            if (!GxpProgram.IsFloat(op.Type) && sz < 4)
            {
                int mask = sz == 1 ? 0xFF : 0xFFFF;
                index = _emitter.Apply(ShaderOp.And, 'i', 1, index, Literal(mask)).As($"({index} & {mask})");
            }

            return kind == 'u' ? _emitter.Convert(index, 'u').As($"uint({index})") : index;
        }

        int count = BitOperations.PopCount((uint)destMask);
        bool indexed = op.Bank is Bank.Indexed1 or Bank.Indexed2;
        if (op.Bank == Bank.Global && op.Num == 16 && !_program.IsVertex && ShaderGenerator.FaceRegister != ShaderGenerator.FaceRegisterMode.Zero)
        {
            GlobalRegistersRead.Add(op.Num);
            // G16 in a fragment program: the facing of the primitive. The two-sided lighting of Zero Time Dilemma's
            // HemiRimBump/toon materials tests its low 16 bits (VTST G16 != 0) and negates the normal when it is zero,
            // which points at non-zero on front faces (checked against a real Vita, with culling on). In draws without
            // culling it reads 0: Tearaway's two-sided paper matches the Vita that way (ShaderGenerator.FaceRegister).
            Val front = _emitter.BuiltIn(ShaderBuiltIn.FrontFacing);
            Val face = ShaderGenerator.FaceRegister switch
            {
                ShaderGenerator.FaceRegisterMode.Back => _emitter.Apply(ShaderOp.Not, 'b', 1, front),
                ShaderGenerator.FaceRegisterMode.FrontAlways => front,
                _ => _emitter.Apply(ShaderOp.And, 'b', 1, front, _emitter.Apply(ShaderOp.Greater, 'b', 1, _emitter.RenderInfo(RenderInfoField.FaceCull), Literal(0.5f)))
                    .As("(gl_FrontFacing && rinfo.face_cull > 0.5)"),
            };
            (Val one, Val zero) = kind switch
            {
                'f' => (_emitter.Constant("uintBitsToFloat(0x3C003C00u)", 'f', 0x3C003C00, isName: false), Literal(0f)), // half 1.0 in both halves, a normal float32
                'i' => (Literal(1), Literal(0)),
                _ => (Literal(1u), Literal(0u)),
            };
            Val c = _emitter.Apply(ShaderOp.Select, kind, 1, face, one, zero);
            var cs = new List<Val>();
            for (int i = 0; i < 4; i++)
            {
                if ((destMask & (1 << i)) != 0)
                {
                    cs.Add(op.Swizzle[i] >= Sw.Zero ? ConstOf(op.Swizzle[i], kind) : c);
                }
            }

            return ApplyModifiers(_emitter.Compose(cs, kind), op.Flags);
        }
        if (op.Bank == Bank.Global && !_program.IsVertex && GlobalRegisters.PixelPosition(_emitter, op.Num) is { } pixelValue
            && ShaderGenerator.PixelPositionRegisters)
        {
            // G23/G24/G43 in a fragment program: where the pixel is (GlobalRegisters). Killzone Mercenary's luminance
            // pass stores each pixel's four words at (tile * 16 + offset in the tile) of its buffers; read as 0, every
            // pixel stored to the first one and the tone map that follows got a wrong exposure (a dark game).
            GlobalRegistersRead.Add(op.Num);
            if (op.Type == DataType.O8)
            {
                kind = 'u'; // raw bytes, as from any other bank
            }

            var pixelComponents = new List<Val>();
            for (int i = 0; i < 4; i++)
            {
                if ((destMask & (1 << i)) != 0)
                {
                    pixelComponents.Add(op.Swizzle[i] >= Sw.Zero ? ConstOf(op.Swizzle[i], kind) : PixelRegisterComponent(op, pixelValue, (int)op.Swizzle[i]));
                }
            }

            return ApplyModifiers(_emitter.Compose(pixelComponents, kind), op.Flags);
        }
        if (op.Bank == Bank.Immediate || (!indexed && !ShaderEmitterText.IsRegisterBank(op.Bank)))
        {
            if (op.Bank != Bank.Immediate)
            {
                Warnings.Add($"load from unsupported bank {op.Bank} register {op.Num}");
            }

            if (op.Bank == Bank.Global)
            {
                GlobalRegistersRead.Add(op.Num);
            }

            int imm = op.Bank == Bank.Immediate ? op.Num : 0;
            Val c = kind switch { 'f' => Literal((float)imm), 'i' => Literal(imm), _ => Literal((uint)imm) };
            var cs = new List<Val>();
            for (int i = 0; i < 4; i++)
            {
                if ((destMask & (1 << i)) != 0)
                {
                    cs.Add(op.Swizzle[i] >= Sw.Zero ? ConstOf(op.Swizzle[i], kind) : c);
                }
            }

            return ApplyModifiers(_emitter.Compose(cs, kind), op.Flags);
        }

        Val? dynBase = null;
        int baseWord = op.Num + shift;
        Bank bank = op.Bank;
        if (indexed)
        {
            bank = IndexedBaseBank(op.Num);
            dynBase = IndexedBase(op, shift);
        }

        Val W(int rel) => dynBase is { } indexBase ? WordDyn(bank, DynamicWord(indexBase, rel)) : ReadWord(bank, baseWord + rel);

        Val Bits(char bitKind, int rel) => _emitter.Apply(bitKind == 'u' ? ShaderOp.FloatBitsToUint : ShaderOp.FloatBitsToInt, bitKind, 1, W(rel));

        Val Field(char fieldKind, int bits, int component) =>
            _emitter.Apply(ShaderOp.ExtractBits, fieldKind, 1, Bits(fieldKind, component * bits / 32), Literal(component * bits % 32), Literal(bits));

        var comps = new List<Val>();
        // statically known F32 values: attribute words, copies tracked in _valueSource, constant swizzles
        ValueSource?[]? sources = op.Type == DataType.F32 && dynBase == null ? new ValueSource?[BitOperations.PopCount((uint)destMask)] : null;
        int size = GxpProgram.TypeSize(op.Type);
        for (int i = 0; i < 4; i++)
        {
            if ((destMask & (1 << i)) == 0)
            {
                continue;
            }

            Sw sw = op.Swizzle[i];
            if (sw >= Sw.Zero)
            {
                sources?[comps.Count] = ValueSource.Const(SwizzleConstant(sw));

                comps.Add(ConstOf(sw, kind));
                continue;
            }
            int s = (int)sw;
            switch (op.Type)
            {
                case DataType.F32:
                    sources?[comps.Count] = KnownSource(bank, baseWord + s);

                    comps.Add(W(s));
                    break;
                case DataType.UInt32:
                    comps.Add(Bits('u', s));
                    break;
                case DataType.Int32:
                    comps.Add(Bits('i', s));
                    break;
                case DataType.F16:
                    Val halves = _emitter.Apply(ShaderOp.UnpackHalf, 'f', 2, Bits('u', s / 2));
                    comps.Add(_emitter.Component(halves, s % 2).As($"{halves}.{Comps[s % 2]}"));
                    break;
                case DataType.UInt16:
                    comps.Add(Field('u', 16, s));
                    break;
                case DataType.Int16:
                    comps.Add(Field('i', 16, s));
                    break;
                case DataType.UInt8:
                case DataType.O8:
                    comps.Add(Field('u', 8, s));
                    break;
                case DataType.Int8:
                    comps.Add(Field('i', 8, s));
                    break;
                case DataType.C10:
                    comps.Add(UnpackC10(W(s / C10PerWord), s % C10PerWord));
                    break;
                default:
                    comps.Add(W(s));
                    break;
            }
        }
        if (op.Type == DataType.O8)
        {
            kind = 'u';
        }

        Val loaded = _emitter.Compose(comps, kind);
        if (sources != null)
        {
            loaded = loaded with { Sources = sources };
        }

        return ApplyModifiers(loaded, op.Flags);
    }

    private Val Comp(Val v, int i) => _emitter.Component(v, i);

    /// <summary>Port of Vita3K utils::store.</summary>
    public void Store(Operand dest, Val v, int destMask, int off = 0)
    {
        if (destMask == 0)
        {
            return;
        }

        if (dest.Bank == Bank.Predicate)
        {
            Val first = Comp(v, 0);
            if (v.K != 'b')
            {
                first = _emitter.Apply(ShaderOp.NotEqual, 'b', 1, first, Zero(v.K));
                first = first.As($"({first})");
            }

            _emitter.Assign(_emitter.Predicate(dest.Num), first);
            return;
        }
        if (dest.Bank == Bank.Index)
        {
            Val first = Comp(v, 0);
            Val word = v.K switch
            {
                'f' => _emitter.Apply(ShaderOp.FloatBitsToInt, 'i', 1, first).As($"floatBitsToInt({first})"),
                'u' => _emitter.Convert(first, 'i').As($"int({first})"),
                _ => first,
            };
            // the index registers are 16 bits wide: a 32-bit write keeps only the low half. Compiled programs rely on
            // it (Tearaway's skinning builds the bone offset with a 16-bit VBW into the low half of a temporary and
            // moves the whole word to idx, the upper half being whatever the register held before).
            int sz = GxpProgram.TypeSize(dest.Type);
            int mask = !GxpProgram.IsFloat(dest.Type) && sz == 1 ? 0xFF : 0xFFFF;
            Val masked = _emitter.Apply(ShaderOp.And, 'i', 1, word, Literal(mask)).As($"({word} & {mask})");
            // only the two index registers (1 and 2) exist: a write to another number changes nothing
            if (dest.Num is not (1 or 2))
            {
                Warnings.Add($"write to index register {dest.Num} (dropped)");
                return;
            }
            _emitter.Assign(_emitter.IndexRegister(dest.Num - 1), masked);
            return;
        }
        bool indexed = dest.Bank is Bank.Indexed1 or Bank.Indexed2;
        Bank bank = dest.Bank;
        Val? dynBase = null;
        if (indexed)
        {
            bank = IndexedBaseBank(dest.Num);
            dynBase = IndexedBase(dest, off);
        }
        else if (!ShaderEmitterText.IsRegisterBank(bank))
        {
            Warnings.Add($"store to unsupported bank {dest.Bank}");
            return;
        }

        if (bank == Bank.FpInternal)
        {
            dest.Type = GxpProgram.IsInteger(dest.Type) ? DataType.UInt32 : DataType.F32;
            dest.Num <<= 2;
            off <<= 2;
        }

        v = Bind(v);
        int baseWord = dest.Num + off;
        Val W(int rel) => dynBase is { } indexBase ? WordDyn(bank, DynamicWord(indexBase, rel)) : Word(bank, baseWord + rel);

        // source component cursor
        int taken = 0;
        Val NextSrc()
        {
            Val c = Comp(v, v.N == 1 ? 0 : taken);
            taken++;
            return c;
        }

        Val OneIfTrue(Val c) => _emitter.Apply(ShaderOp.Select, 'f', 1, c, Literal(1f), Literal(0f)).As($"({c} ? 1.0 : 0.0)");
        Val AsF32Bits(Val c) => v.K switch
        {
            'f' => c,
            'u' => _emitter.Apply(ShaderOp.UintBitsToFloat, 'f', 1, c),
            'i' => _emitter.Apply(ShaderOp.IntBitsToFloat, 'f', 1, c),
            _ => OneIfTrue(c),
        };
        Val AsU(Val c) => v.K switch
        {
            'f' => _emitter.Apply(ShaderOp.FloatBitsToUint, 'u', 1, c),
            'u' => c,
            _ => _emitter.Convert(c, 'u'),
        };
        Val AsI(Val c) => v.K switch
        {
            'f' => _emitter.Apply(ShaderOp.FloatBitsToInt, 'i', 1, c),
            'i' => c,
            _ => _emitter.Convert(c, 'i'),
        };
        Val AsF(Val c) => v.K switch
        {
            'f' => c,
            'b' => OneIfTrue(c),
            _ => _emitter.Convert(c, 'f'),
        };

        switch (dest.Type)
        {
            case DataType.F32:
            case DataType.UInt32:
            case DataType.Int32:
                for (int i = 0; i < 4; i++)
                {
                    if ((destMask & (1 << i)) == 0)
                    {
                        continue;
                    }

                    int sourceIndex = v.N == 1 ? 0 : taken;
                    AssignWord(bank, dynBase, baseWord, i, AsF32Bits(NextSrc()));
                    if (dynBase == null)
                    {
                        _wordType[(bank, baseWord + i)] = dest.Type;
                        // a known value written outside any block (predicate, branch, loop) holds from here on
                        if (dest.Type == DataType.F32 && v.K == 'f' && _emitter.Depth == 1 && v.Sources is { } known && sourceIndex < known.Length
                            && known[sourceIndex] is { } source)
                        {
                            _valueSource[(bank, baseWord + i)] = source;
                        }
                    }
                }
                return;
            default:
            {
                int n = PackedCount(dest.Type);
                int bits = dest.Type == DataType.C10 ? C10Bits : 32 / n;
                for (int word = 0; word * n < 4; word++)
                {
                    int any = 0;
                    for (int j = 0; j < n && word * n + j < 4; j++)
                    {
                        if ((destMask & (1 << (word * n + j))) != 0)
                        {
                            any = 1;
                        }
                    }

                    if (any == 0)
                    {
                        continue;
                    }

                    Val w = W(word);
                    if (dynBase == null)
                    {
                        _wordType[(bank, baseWord + word)] = dest.Type;
                    }

                    if (dest.Type == DataType.F16)
                    {
                        Val t = _emitter.Declare(_emitter.Apply(ShaderOp.UnpackHalf, 'f', 2, _emitter.Apply(ShaderOp.FloatBitsToUint, 'u', 1, w)), Tmp());
                        for (int j = 0; j < 2; j++)
                        {
                            if ((destMask & (1 << (word * 2 + j))) != 0)
                            {
                                _emitter.Assign(Comp(t, j), AsF(NextSrc()));
                            }
                        }

                        AssignWord(bank, dynBase, baseWord, word, _emitter.Apply(ShaderOp.UintBitsToFloat, 'f', 1, _emitter.Apply(ShaderOp.PackHalf, 'u', 1, t)));
                    }
                    else if (dest.Type == DataType.C10)
                    {
                        Val kept = _emitter.Compose([.. Enumerable.Range(0, C10PerWord).Select(component => UnpackC10(w, component))], 'f');
                        Val t = _emitter.Declare(kept.As($"unpackC10({w})"), Tmp());
                        for (int j = 0; j < C10PerWord; j++)
                        {
                            if ((destMask & (1 << (word * C10PerWord + j))) != 0)
                            {
                                _emitter.Assign(Comp(t, j), AsF(NextSrc()));
                            }
                        }

                        AssignWord(bank, dynBase, baseWord, word, PackC10(t));
                    }
                    else
                    {
                        Val t = _emitter.Declare(_emitter.Apply(ShaderOp.FloatBitsToUint, 'u', 1, w), Tmp());
                        for (int j = 0; j < n; j++)
                        {
                            if ((destMask & (1 << (word * n + j))) == 0)
                            {
                                continue;
                            }

                            Val src = GxpProgram.IsSigned(dest.Type) ? _emitter.Convert(AsI(NextSrc()), 'u') : AsU(NextSrc());
                            _emitter.Assign(t, _emitter.Apply(ShaderOp.InsertBits, 'u', 1, t, src, Literal(j * bits), Literal(bits)));
                        }
                        AssignWord(bank, dynBase, baseWord, word, _emitter.Apply(ShaderOp.UintBitsToFloat, 'f', 1, t));
                    }
                }
                return;
            }
        }
    }

    // ------------------------------------------------------------------ conversions

    private static float IntNormRange(DataType dataType) => dataType switch
    {
        DataType.UInt8 => 255f,
        DataType.Int8 => 127f,
        DataType.C10 => 255f,
        DataType.UInt16 => 65535f,
        DataType.Int16 => 32767f,
        DataType.UInt32 => 4294967295f,
        DataType.Int32 => 2147483647f,
        _ => 1f,
    };

    public Val ToFloat(Val v, DataType type, bool normalize)
    {
        if (v.K == 'f')
        {
            return v;
        }

        Val value = _emitter.Convert(v, 'f');
        if (normalize)
        {
            value = _emitter.Apply(ShaderOp.Divide, 'f', v.N, value, SplatLiteral(IntNormRange(type), v.N));
            if (v.K == 'i')
            {
                value = _emitter.Apply(ShaderOp.Max, 'f', v.N, value, SplatLiteral(type == DataType.C10 ? -2f : -1f, v.N));
            }
        }
        return value;
    }

    public Val ToInt(Val v, DataType type, bool normalize)
    {
        if (v.K is 'i' or 'u')
        {
            return v;
        }

        bool uns = GxpProgram.IsUnsigned(type) || type == DataType.O8;
        if (normalize)
        {
            bool fx10 = type == DataType.C10;
            float lo = uns ? 0f : (fx10 ? -2f : -1f), hi = fx10 ? 2f : 1f;
            v = _emitter.Apply(ShaderOp.QuantizeNormalized, 'f', v.N, v, SplatLiteral(lo, v.N), SplatLiteral(hi, v.N), SplatLiteral(IntNormRange(type), v.N));
        }

        return _emitter.Convert(v, uns ? 'u' : 'i');
    }

    // ------------------------------------------------------------------ operand decoding (usse_decode_helpers)

    private static void CheckRegInternal(ref Operand r, bool dbl, int regBits)
    {
        int temps = dbl ? 8 : 4;
        int max = 1 << regBits;
        int limit = max - temps;
        if (r.Bank == Bank.Temp && r.Num >= limit)
        {
            r.Num -= limit;
            if (dbl)
            {
                r.Num >>= 1;
            }

            r.Bank = Bank.FpInternal;
        }
    }

    /// <summary>Bit of an indexed operand's canonical number (<see cref="CanonicalIndexed"/>) where its base bank starts.</summary>
    private const int IndexedBankShift = 8;

    /// <summary>
    /// An indexed operand's register field holds the base bank (temporaries, outputs, primary or secondary attributes)
    /// in its two top bits and the offset below them; in a double (64-bit register) operand the field counts in pairs,
    /// so the number, doubled, is <paramref name="regBits"/> wide and the bank sits in its two top bits. The bank bits
    /// therefore move with the field's width: a 6-bit field doubled (VMAD2's sources) has them at bits 5-6, a 7-bit
    /// one doubled (VTST's in its double form) at bits 6-7. The number becomes bank &lt;&lt; <see cref="IndexedBankShift"/>
    /// | offset, so every reader takes the same bank. (Fixed bits 5-6 read a doubled 7-bit secondary-attribute operand
    /// as a primary-attribute one: the reVC vertex lighting loop of GTA: Vice City's port tested its light table in pa
    /// instead of sa, always found 0 and left the lit models black.)
    /// </summary>
    private static void CanonicalIndexed(ref Operand r, bool dbl, int regBits)
    {
        int offsetBits = regBits - 2;
        int enc = (r.Num >> offsetBits) & 3;
        int offset = r.Num & ((1 << offsetBits) - 1);
        r.Num = (enc << IndexedBankShift) | offset;
        r.IndexCountsPairs = dbl;
    }

    private static Bank IndexedBaseBank(int num) => ((num >> IndexedBankShift) & 3) switch
    {
        0 => Bank.Temp,
        1 => Bank.Output,
        2 => Bank.PrimAttr,
        _ => Bank.SecAttr,
    };

    private static int IndexedOffset(int num) => num & ((1 << IndexedBankShift) - 1);

    private void FinalizeRegister(ref Operand r, bool dbl, int regBits)
    {
        if (r.Bank is Bank.Indexed1 or Bank.Indexed2)
        {
            CanonicalIndexed(ref r, dbl, regBits);
        }

        CheckRegInternal(ref r, dbl, regBits);
        if (r.Bank == Bank.Special)
        {
            if ((r.Num & 0x40) != 0)
            {
                r.Num &= ~0x40;
                r.Bank = Bank.Global;
            }
            else
            {
                r.Bank = Bank.FpConstant;
            }
        }
        // a secondary program reads the pixel-position registers too (Killzone Mercenary's luminance pass takes the tile
        // from G43 there): they stay global registers; the others keep the secondary-attribute mapping
        bool pixelRegister = r.Bank == Bank.Global && !_program.IsVertex && GlobalRegisters.PixelPositionValue(r.Num) != null
            && ShaderGenerator.PixelPositionRegisters;
        if (r.Bank != Bank.FpInternal && r.Bank != Bank.FpConstant && r.Bank != Bank.Immediate && SecondProgram && !pixelRegister)
        {
            r.Bank = Bank.SecAttr;
        }
    }

    private static void DoubleReg(ref int num, Bank b)
    {
        if (b != Bank.Special && b != Bank.Immediate)
        {
            num = (num << 1) & 0xFF;
        }
    }

    private Operand DecodeDest(int index, uint n, uint bank, bool ext, bool dbl, int regBits)
    {
        var o = Operand.Make(index);
        o.Num = (int)n;
        o.Bank = ext
            ? bank switch { 0 => Bank.SecAttr, 1 => Bank.Special, 2 => Bank.Index, _ => Bank.Indexed2 }
            : bank switch { 0 => Bank.Temp, 1 => Bank.Output, 2 => Bank.PrimAttr, _ => Bank.Indexed1 };
        if (dbl)
        {
            DoubleReg(ref o.Num, o.Bank);
        }

        FinalizeRegister(ref o, dbl, regBits);
        return o;
    }

    private Operand DecodeSrc12(int index, uint n, uint bank, bool ext, bool dbl, int regBits)
    {
        var o = Operand.Make(index);
        o.Num = (int)n;
        o.Bank = ext
            ? bank switch { 0 => Bank.Indexed1, 1 => Bank.Special, 2 => Bank.Immediate, _ => Bank.Indexed2 }
            : bank switch { 0 => Bank.Temp, 1 => Bank.Output, 2 => Bank.PrimAttr, _ => Bank.SecAttr };
        if (dbl)
        {
            DoubleReg(ref o.Num, o.Bank);
        }

        FinalizeRegister(ref o, dbl, regBits);
        return o;
    }

    private Operand DecodeSrc0(int index, uint n, uint bank, bool ext, bool dbl, int regBits)
    {
        var o = Operand.Make(index);
        o.Num = (int)n;
        o.Bank = ext ? (bank == 0 ? Bank.Output : Bank.SecAttr) : (bank == 0 ? Bank.Temp : Bank.PrimAttr);
        if (dbl)
        {
            DoubleReg(ref o.Num, o.Bank);
        }

        FinalizeRegister(ref o, dbl, regBits);
        return o;
    }

    private static int DecodeWriteMask(Bank destBank, int mask, bool f16)
    {
        bool f16CanNormal = destBank is not (Bank.PrimAttr or Bank.SecAttr or Bank.Output or Bank.FpInternal or Bank.Temp);
        if (destBank == Bank.FpInternal || (f16 && f16CanNormal))
        {
            return mask;
        }

        int nm = 0;
        if (f16)
        {
            if ((mask & 1) != 0)
            {
                nm |= 0b11;
            }

            if ((mask & 4) != 0)
            {
                nm |= 0b1100;
            }
        }
        else
        {
            nm = mask & 0b11;
        }

        return nm;
    }

    private static OpFlags DecodeModifier(uint mod) => mod switch
    {
        1 => OpFlags.Neg,
        2 => OpFlags.Abs,
        3 => OpFlags.Neg | OpFlags.Abs,
        _ => OpFlags.None,
    };

    private static Sw[] S4(string s) => s.Select(c => c switch
    {
        'X' => Sw.X,
        'Y' => Sw.Y,
        'Z' => Sw.Z,
        'W' => Sw.W,
        '0' => Sw.Zero,
        '1' => Sw.One,
        '2' => Sw.Two,
        'H' => Sw.Half,
        _ => Sw.Undef,
    }).ToArray();

    private static Sw[] To4(Sw[] s3) => s3.Length == 4 ? s3 : [s3[0], s3[1], s3[2], Sw.X];

    private static readonly string[] s_v4Std = ["XXXX", "YYYY", "ZZZZ", "WWWW", "XYZW", "YZWW", "XYZZ", "XXYZ", "XYXY", "XYWZ", "ZXYW", "ZWZW", "YZXZ", "XXYY", "XZWW", "XYZ1"];
    private static readonly string[] s_v4Ext = ["YZXW", "ZWXY", "XZWY", "YYWW", "WYZW", "WZWZ", "XYZX", "ZZWW", "XWZX", "YYYX", "YYYZ", "XZYW", "XXXY", "ZYXW", "YYZZ", "ZZZY"];
    private static readonly string[] s_v3Std = ["XXX", "YYY", "ZZZ", "WWW", "XYZ", "YZW", "XXY", "XYX", "YYX", "YYZ", "ZXY", "XZY", "YZX", "ZYX", "ZZY", "XY1"];
    private static readonly string[] s_v3Ext = ["XYY", "YXY", "XXZ", "YXX", "XY0", "X10", "000", "111", "HHH", "222", "X00", "???", "???", "???", "???", "???"];
    private static readonly string[] s_scalarStd = ["XXXX", "YYYY", "ZZZZ", "WWWW", "0000", "1111", "2222", "HHHH", "????", "????", "????", "????", "????", "????", "????", "????"];

    private static Sw[] DecodeVec34Swizzle(uint swz, bool ext, int type) => type switch
    {
        0 => ext ? S4("????") : S4(s_scalarStd[swz]),
        1 => To4(S4(ext ? s_v3Ext[swz] : s_v3Std[swz])),
        2 => S4(ext ? s_v4Ext[swz] : s_v4Std[swz]),
        _ => S4("????"),
    };

    private static readonly string[] s_dualV4Std = ["XXXX", "YYYY", "ZZZZ", "WWWW", "XYZW", "YZWW", "XYZZ", "XXYZ", "XYXY", "XYWZ", "ZXYW", "ZWZW", "0000", "HHHH", "1111", "2222"];
    private static readonly string[] s_dualV4Ext = ["YZXW", "ZWXY", "XZWY", "YYWW", "WYZW", "WZWZ", "XYZX", "ZZWW", "XWZX", "YYYX", "YYYZ", "ZWZW", "YZXZ", "XXYY", "XZWW", "XYZ1"];
    private static readonly string[] s_dualV3Std = ["XXX", "YYY", "ZZZ", "WWW", "XYZ", "YZW", "XXY", "XYX", "YYX", "YYZ", "ZXY", "XZY", "000", "HHH", "111", "222"];
    private static readonly string[] s_dualV3Ext = ["XYY", "YXY", "XXZ", "YXX", "XY0", "X10", "XZY", "YZX", "ZYX", "ZZY", "XY1", "???", "???", "???", "???", "???"];

    private static Sw[] DecodeDualSwizzle(uint swz, bool ext, bool vec4)
        => vec4 ? S4(ext ? s_dualV4Ext[swz] : s_dualV4Std[swz]) : To4(S4(ext ? s_dualV3Ext[swz] : s_dualV3Std[swz]));

    private static Sw[] DecodeSwizzle4(uint enc) =>
    [
        (Sw)(enc & 7), (Sw)((enc >> 3) & 7), (Sw)((enc >> 6) & 7), (Sw)((enc >> 9) & 7),
    ];

    private static readonly Sw[] s_default4 = [Sw.X, Sw.Y, Sw.Z, Sw.W];

    // ------------------------------------------------------------------ repeat offsets

    private enum RepeatMode { External, Internal, Both, Slmsi }

    private int RepeatOffset(in Operand op, int idx, RepeatMode mode)
    {
        if (mode is RepeatMode.Internal or RepeatMode.Both)
        {
            if (op.Bank == Bank.FpInternal)
            {
                return idx;
            }
        }

        if ((op.Flags & OpFlags.Gpi) != 0)
        {
            return 0;
        }

        if (mode == RepeatMode.Both)
        {
            return op.Bank == Bank.FpInternal ? idx : idx * 4;
        }
        // an internal register named through the temporary bank (the top temp numbers, see CheckRegInternal) is an
        // external operand: it advances one register per repeat. Silent Hill: Book of Memories' lighting vertex programs
        // compute two light vectors with one repeated VMAD into fi1/fi2 (only fi1 written: the second light read garbage)
        if (mode == RepeatMode.External)
        {
            return op.Bank == Bank.FpInternal ? idx : idx * 4;
        }

        if (mode == RepeatMode.Slmsi)
        {
            int inc = _repeatIncrease[op.Index, Math.Min(idx, 16)];
            if (op.Bank is >= Bank.Temp and <= Bank.SecAttr or Bank.Predicate or Bank.Indexed1 or Bank.Indexed2)
            {
                inc *= _repeatMultiplier[op.Index];
            }

            return inc;
        }
        return 0;
    }
}
