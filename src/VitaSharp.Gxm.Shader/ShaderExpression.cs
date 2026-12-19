namespace VitaSharp.Core.Gxm.Shader;

/// <summary>The operations an <see cref="IShaderEmitter"/> builds values from. The GLSL text of the operators is in
/// <see cref="GlslEmitter"/>, their SPIR-V in <see cref="SpirvEmitter"/>.</summary>
public enum ShaderOp : byte
{
    // leaves and constructors (built by their own emitter methods)
    Constant,
    Word,
    Predicate,
    Temporary,
    Input,
    Output,
    Global,
    BuiltIn,
    ClipDistance,
    RenderInfo,
    BufferWord,
    Component,
    Compose,
    Splat,
    Convert,
    // operators (IShaderEmitter.Apply)
    Abs,
    Negate,
    NegateUnsigned,
    Add,
    Subtract,
    Multiply,
    Divide,
    MultiplyAdd,
    FusedMultiplyAdd,
    Dot,
    Min,
    Max,
    Clamp,
    Power,
    Floor,
    Remainder,
    Fract,
    Round,
    SubtractFloor,
    DerivativeX,
    DerivativeY,
    Reciprocal,
    InverseSqrt,
    Log2,
    Exp2,
    Exp2OrOne,
    Exp2OrOneByComponent,
    Equal,
    NotEqual,
    LessOrEqual,
    Greater,
    GreaterOrEqual,
    Not,
    Complement,
    Select,
    And,
    Or,
    Xor,
    ShiftLeft,
    ShiftRight,
    SignedShiftRight,
    SignedSubtract,
    FloatBitsToUint,
    FloatBitsToInt,
    UintBitsToFloat,
    IntBitsToFloat,
    UnpackHalf,
    PackHalf,
    ExtractBits,
    InsertBits,
    QuantizeNormalized,
    Less,
    Choose,
    // index registers, memory (the emitters' own methods)
    IndexRegister,
    DynamicWord,
    ThreadWord,
    MemoryWord,
    MemoryQuad,
    SwitchedWord,
    // the images of the fragment's own pixel (IShaderEmitter.ReadPixel)
    ReadPixel,
    // texture reads and queries (IShaderEmitter.Sample), kept last
    Sample,
    SampleBias,
    SampleLod,
    SampleGradients,
    SampleProjected,
    SampleGather,
    QueryLod,
    QuerySize,
    FetchTexel,
}

/// <summary>The stage built-ins the direct path knows (the values are SPIR-V's BuiltIn numbers).</summary>
public enum ShaderBuiltIn
{
    Position = 0,
    PointSize = 1,
    FragCoord = 15,
    PointCoord = 16,
    FrontFacing = 17,
    SampleId = 18,
    FragDepth = 22,
    VertexIndex = 42,
    InstanceIndex = 43,
}

/// <summary>The fields of the push-constant block (<c>rinfo</c>), in order: each is one float.</summary>
public enum RenderInfoField
{
    ViewportFlag,
    ScreenWidth,
    ScreenHeight,
    ZOffset,
    ZScale,
    ResMultiplier,
    DrawId,
    FbSamples,
    FaceCull,
}

/// <summary>Where one word of a uniform block is: the <paramref name="Word"/>-th uint of the storage buffer at
/// <paramref name="Binding"/> of set 0.</summary>
/// <param name="Checked">outside the bound buffer the word reads 0 (the buffer's length is asked)</param>
/// <param name="Missing">the word is known to be outside its slot: it is 0</param>
public readonly record struct UniformWord(int Binding, int Word, bool Checked, bool Missing);

/// <summary>
/// The operation behind a <see cref="Val"/>. Evaluated where the statement that uses it stands, as the GLSL text is: a
/// register named by two statements is read by each of them. Never changed after it is built.
/// </summary>
/// <param name="Kind">f/i/u/b, as <see cref="Val.K"/></param>
/// <param name="Count">components, as <see cref="Val.N"/></param>
/// <param name="Data">the constant's bits, the register bank, the location, the built-in or the buffer's binding</param>
/// <param name="Index">the register word, the buffer's word or the component</param>
internal sealed record ShaderExpression(ShaderOp Op, char Kind, int Count, ShaderExpression[] Args, uint Data = 0, int Index = 0)
{
    // a node is itself only: the emitter remembers each node's value within a statement
    public bool Equals(ShaderExpression? other) => ReferenceEquals(this, other);

    public override int GetHashCode() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);
}
