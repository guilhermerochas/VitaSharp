namespace VitaSharp.Core.Gxm.Shader;

/// <summary>
/// What the translator writes a shader through: typed values and the statements that use them. <see cref="GlslEmitter"/>
/// writes GLSL; <see cref="SpirvEmitter"/> also keeps the operations, to write SPIR-V without a GLSL compiler. What has no
/// method here yet is GLSL text (<see cref="Raw"/>, or a <see cref="Val"/> built from text): only shaderc compiles it.
/// </summary>
public interface IShaderEmitter
{
    /// <summary>The GLSL statements so far.</summary>
    string Body { get; }

    /// <summary>Nesting of the current statement (1: the top level of main).</summary>
    int Depth { get; set; }

    /// <summary>What is being translated, the reason reported when the shader needs GLSL.</summary>
    string Context { get; set; }

    /// <param name="isName">the GLSL is a plain number or word (<see cref="Val.IsName"/>), not one with a sign, an exponent or a
    /// conversion</param>
    Val Constant(string glsl, char kind, uint bits, bool isName = true);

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

    Val Input(string name, int location, char kind, int count, bool centroid);

    Val Output(string name, int location, char kind = 'f', int count = 4);

    /// <summary>The one variable declared outside main that is neither input nor output: the colour while it is not (or not
    /// only) the stage's output.</summary>
    Val Global(string name, char kind, int count);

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

    /// <summary>The <paramref name="word"/>-th uint of the storage buffer at <paramref name="binding"/> of set 0, which the GLSL
    /// names <paramref name="glsl"/>.</summary>
    Val BufferWord(string glsl, int binding, int word);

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
    /// buffer at <paramref name="binding"/> of set 0, which the GLSL names <paramref name="glsl"/>, as one atomic operation. A
    /// shader has one such buffer at most.</summary>
    void UpdateWord(string glsl, int binding, Val index, Val value, WordUpdate update);

    /// <summary>Declares a local variable holding <paramref name="value"/>.</summary>
    Val Declare(Val value, string name);

    /// <summary>Writes a variable, a register word or a component of either.</summary>
    void Assign(Val target, Val value);

    void ClearBank(Bank bank);

    void ClearIndexRegisters();

    void If(Val condition);

    /// <param name="sameLine">the GLSL closes the first part on the line of the <c>else</c></param>
    void Else(bool sameLine = false);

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

    void Comment(string text);

    /// <summary>Copies uniform words to consecutive secondary attribute words from <paramref name="firstWord"/> on;
    /// <paramref name="glsl"/> is the statement that does it.</summary>
    void CopyUniforms(string glsl, int firstWord, IReadOnlyList<UniformWord> words);

    /// <summary>A GLSL statement the module does without: what it does is in the values that follow.</summary>
    void GlslOnly(string glsl);

    /// <summary>A GLSL statement as text.</summary>
    /// <param name="reason">what it is, when that is not the <see cref="Context"/></param>
    void Raw(string glsl, string? reason = null);

    /// <summary>A value as GLSL text: <paramref name="reason"/> is why the shader needs GLSL.</summary>
    Val Text(string glsl, char kind, int count, string reason);
}

/// <summary>How <see cref="IShaderEmitter.UpdateWord"/> combines a value with the word in the buffer.</summary>
public enum WordUpdate : byte
{
    Lowest,
    Highest,
    Add,
    Or,
}

/// <summary>The register banks' names and the text helpers both emitters share.</summary>
internal static class ShaderEmitterText
{
    public const string Components = "xyzw";

    public const int LoopLimit = 65536;

    public static string BankName(Bank bank) => bank switch
    {
        Bank.Temp => "r",
        Bank.PrimAttr => "pa",
        Bank.Output => "o",
        Bank.SecAttr => "sa",
        Bank.FpInternal => "fi",
        _ => "",
    };

    /// <summary>The banks a program can write to by number or index: the arrays of words of the shader (those with a
    /// <see cref="BankName"/>).</summary>
    public static bool IsRegisterBank(Bank bank) => bank is Bank.Temp or Bank.PrimAttr or Bank.Output or Bank.SecAttr or Bank.FpInternal;

    /// <summary>GLSL's <c>value.components</c>.</summary>
    public static Val Swizzle(this IShaderEmitter emitter, Val value, string components) =>
        emitter.Compose([.. components.Select(component => emitter.Component(value, Components.IndexOf(component)))], value.K).As($"{value}.{components}", value.IsName);

    /// <summary>The same value with the GLSL text the shader always had, where it differs from the operators' own.</summary>
    /// <param name="isName">the text is still a name or components of one (<see cref="Val.IsName"/>)</param>
    public static Val As(this Val value, string glsl, bool isName = false) => value with { E = glsl, IsName = isName };
}
