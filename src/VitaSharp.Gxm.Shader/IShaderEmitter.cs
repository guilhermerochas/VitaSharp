namespace VitaSharp.Core.Gxm.Shader;

/// <summary>
/// What the translator writes a shader through: typed values and the statements that use them. <see cref="SpirvEmitter"/>
/// keeps their operations and writes them as SPIR-V.
/// </summary>
public interface IShaderEmitter
{
    /// <summary>Nesting of the current statement (1: the top level of main).</summary>
    int Depth { get; }

    /// <summary>What is being translated, named in the warnings.</summary>
    string Context { get; set; }

    /// <param name="isName">see <see cref="Val.IsName"/>: false for a number with a sign, an exponent or a conversion</param>
    Val Constant(char kind, uint bits, bool isName = true);

    /// <summary>One operator of <see cref="ShaderOp"/> (<see cref="ShaderOp.Abs"/> and after).</summary>
    Val Apply(ShaderOp op, char kind, int count, params ReadOnlySpan<Val> args);

    Val Convert(Val value, char kind);

    Val Splat(Val scalar, int count);

    Val Compose(IReadOnlyList<Val> components, char kind);

    /// <summary>One component of a value (a scalar gives itself, whatever the index).</summary>
    Val Component(Val value, int index);

    /// <summary>A 32-bit register word, as a float.</summary>
    Val Word(Bank bank, int word);

    /// <summary>Predicate register <paramref name="index"/> (0-3), a bool.</summary>
    Val Predicate(int index);

    Val Input(int location, char kind, int count, bool centroid);

    Val Output(int location, char kind = 'f', int count = 4);

    /// <summary>The one variable declared outside main that is neither input nor output: the colour while it is not (or not
    /// only) the stage's output.</summary>
    Val Global(char kind, int count);

    Val BuiltIn(ShaderBuiltIn builtIn);

    Val ClipDistance(int index);

    Val RenderInfo(RenderInfoField field);

    /// <summary>A texture read or query (<see cref="ShaderOp.Sample"/> and after).</summary>
    /// <param name="component">the texture component a <see cref="ShaderOp.SampleGather"/> reads, else 0</param>
    /// <param name="args">the coordinate and what follows it: the bias, the level or the two gradients; for
    /// <see cref="ShaderOp.QuerySize"/> only the level; for <see cref="ShaderOp.FetchTexel"/> the texel (two ints) and the level</param>
    Val Sample(ShaderOp op, UsseTranslator.SamplerUse sampler, int component, params ReadOnlySpan<Val> args);

    /// <summary>The pixel the fragment program shades, as earlier fragments left it.</summary>
    /// <param name="sample">the sample of a multisampled image, else 0</param>
    Val ReadPixel(PixelImage image, Val sample);

    /// <summary>GLSL's <c>?:</c> with a scalar condition.</summary>
    Val Choose(Val condition, Val then, Val otherwise);

    /// <summary>Starts, before every other statement, the critical section of the storage image (<see cref="PixelImage.Storage"/>).</summary>
    void BeginPixelInterlock();

    /// <summary>Stores <paramref name="colour"/> to the storage image and ends the critical section, after every other
    /// statement.</summary>
    void EndPixelInterlock(PixelImage image, Val colour);

    /// <summary>The <paramref name="word"/>-th uint of the storage buffer at <paramref name="binding"/> of set 0.</summary>
    Val BufferWord(int binding, int word);

    /// <summary>Index register <paramref name="index"/> (0 or 1, <c>idx</c>), an int.</summary>
    Val IndexRegister(int index);

    /// <summary>The word of <paramref name="bank"/> at the int <paramref name="word"/> the program computes.</summary>
    Val WordAt(Bank bank, Val word);

    /// <summary><see cref="WordAt"/> for a driver whose dynamic vector component index is broken
    /// (<see cref="ShaderGenerator.LowerDynamicIndexing"/>): a switch picks the component.</summary>
    Val WordBySwitch(Bank bank, Val word);

    /// <summary>Writes the word of <paramref name="bank"/> at the int <paramref name="word"/>, picking the component as
    /// <see cref="WordBySwitch"/> does.</summary>
    void AssignBySwitch(Bank bank, Val word, Val value);

    /// <summary>The float of the thread buffer at the int <paramref name="index"/>.</summary>
    Val ThreadWord(Val index);

    /// <summary>The word at the byte address <paramref name="address"/> (an int) of the uniform data, a split slot or the
    /// mapped memory (<c>fetchMemory</c>); 0 outside them.</summary>
    Val MemoryWord(Val address);

    /// <summary>The four words from <paramref name="address"/> on, as <see cref="MemoryWord"/> reads them (<c>fetch4</c>).</summary>
    Val MemoryQuad(Val address);

    /// <summary>Stores <paramref name="value"/> (a float; an int of <paramref name="bits"/> 16 or 8) at
    /// <paramref name="address"/> of the mapped memory (<c>storeMemory</c>).</summary>
    void StoreMemory(Val address, Val value, int bits);

    /// <summary>Combines the uint <paramref name="value"/> into the <paramref name="index"/>-th uint of the writable storage
    /// buffer at <paramref name="binding"/> of set 0, as one atomic operation. A shader has one such buffer at most.</summary>
    void UpdateWord(int binding, Val index, Val value, WordUpdate update);

    /// <summary>Declares a local variable holding <paramref name="value"/>.</summary>
    Val Declare(Val value);

    /// <summary>Writes a variable, a register word or a component of either.</summary>
    void Assign(Val target, Val value);

    void ClearBank(Bank bank);

    void ClearIndexRegisters();

    void If(Val condition);

    void Else();

    void EndIf();

    /// <summary>Repeats what follows, up to <see cref="EndLoop"/>, until a <see cref="Break"/>; a program that never leaves
    /// is stopped after <see cref="ShaderEmitterText.LoopLimit"/> rounds.</summary>
    void Loop();

    void EndLoop();

    /// <summary>Leaves the innermost loop, when <paramref name="condition"/> holds (null: always).</summary>
    void Break(Val? condition = null);

    /// <summary>Starts the next round of the innermost loop, when <paramref name="condition"/> holds (null: always).</summary>
    void Continue(Val? condition = null);

    /// <summary>Ends the fragment without its outputs, when <paramref name="condition"/> holds (null: always).</summary>
    void Discard(Val? condition = null);

    /// <summary>Copies uniform words to consecutive secondary attribute words from <paramref name="firstWord"/> on.</summary>
    void CopyUniforms(int firstWord, IReadOnlyList<UniformWord> words);
}

/// <summary>How <see cref="IShaderEmitter.UpdateWord"/> combines a value with the word in the buffer.</summary>
public enum WordUpdate : byte
{
    Lowest,
    Highest,
    Add,
    Or,
    /// <summary>Same result as <see cref="Lowest"/>: the word is read first and the atomic minimum only runs when the
    /// value is below it. A word that only ever goes down (cleared before the draw, then only minimums) ends with
    /// the same value; the vertices that would not change it skip the atomic, which serializes on one address.</summary>
    LowestIfBelow,
    /// <summary>Same result as <see cref="Highest"/>, with the read first (see <see cref="LowestIfBelow"/>).</summary>
    HighestIfAbove,
}

/// <summary>The helpers of the translator and its emitter.</summary>
internal static class ShaderEmitterText
{
    public const string Components = "xyzw";

    public const int LoopLimit = 65536;

    /// <summary>The banks a program can write to by number or index: the arrays of words of the shader.</summary>
    public static bool IsRegisterBank(Bank bank) => bank is Bank.Temp or Bank.PrimAttr or Bank.Output or Bank.SecAttr or Bank.FpInternal;

    /// <summary>The <paramref name="components"/> (of <c>xyzw</c>) of <paramref name="value"/>, a name when it is one.</summary>
    public static Val Swizzle(this IShaderEmitter emitter, Val value, string components) =>
        emitter.Compose([.. components.Select(component => emitter.Component(value, Components.IndexOf(component)))], value.K) with { IsName = value.IsName };
}
