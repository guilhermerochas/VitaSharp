using System.Globalization;
using System.Text;

namespace VitaSharp.Core.Gxm.Shader;

/// <summary>Writes the GLSL text of the translator's values and statements.</summary>
internal sealed class GlslEmitter : IShaderEmitter
{
    private readonly StringBuilder _text = new();

    public string Body => _text.ToString();
    public int Depth { get; set; } = 1;
    public string Context { get; set; } = "";

    private static Val Name(string glsl, char kind, int count) => new(glsl, kind, count) { IsName = true };

    public Val Constant(string glsl, char kind, uint bits, bool isName = true) => new(glsl, kind, 1) { IsName = isName };

    public Val Apply(ShaderOp op, char kind, int count, params ReadOnlySpan<Val> args)
    {
        string a = args[0].E;
        string b = args.Length > 1 ? args[1].E : "";
        string c = args.Length > 2 ? args[2].E : "";
        string d = args.Length > 3 ? args[3].E : "";
        string text = op switch
        {
            ShaderOp.Abs => $"abs({a})",
            ShaderOp.Negate => $"(-{a})",
            ShaderOp.NegateUnsigned => $"(0u - {a})",
            ShaderOp.Add => $"({a} + {b})",
            ShaderOp.Subtract => $"({a} - {b})",
            ShaderOp.Multiply => $"({a} * {b})",
            ShaderOp.Divide => $"({a} / {b})",
            ShaderOp.MultiplyAdd => $"({a} * {b} + {c})",
            ShaderOp.FusedMultiplyAdd => $"fma({a}, {b}, {c})",
            ShaderOp.Dot => $"dot({a}, {b})",
            ShaderOp.Min => $"min({a}, {b})",
            ShaderOp.Max => $"max({a}, {b})",
            ShaderOp.Clamp => $"clamp({a}, {b}, {c})",
            ShaderOp.Power => $"pow({a}, {b})",
            ShaderOp.Floor => $"floor({a})",
            ShaderOp.Remainder => $"({a} % {b})",
            ShaderOp.Fract => $"fract({a})",
            ShaderOp.Round => $"round({a})",
            ShaderOp.SubtractFloor => $"({a} - floor({b}))",
            ShaderOp.DerivativeX => $"dFdx({a})",
            ShaderOp.DerivativeY => $"dFdy({a})",
            ShaderOp.Reciprocal => $"(1.0 / {a})",
            ShaderOp.InverseSqrt => $"inversesqrt({a})",
            ShaderOp.Log2 => $"log2({a})",
            ShaderOp.Exp2 => $"exp2({a})",
            ShaderOp.Exp2OrOne => $"(isnan({a}) ? 1.0 : exp2({a}))",
            ShaderOp.Exp2OrOneByComponent => $"mix(exp2({a}), {b}, isnan(exp2({a})))",
            ShaderOp.And => $"({a} & {b})",
            ShaderOp.Or => $"({a} | {b})",
            ShaderOp.Xor => $"({a} ^ {b})",
            ShaderOp.ShiftLeft => $"({a} << {b})",
            ShaderOp.ShiftRight => $"({a} >> {b})",
            ShaderOp.SignedShiftRight => $"(int({a}) >> int({b}))",
            ShaderOp.SignedSubtract => $"(int({a}) - int({b}))",
            ShaderOp.FloatBitsToUint => $"floatBitsToUint({a})",
            ShaderOp.FloatBitsToInt => $"floatBitsToInt({a})",
            ShaderOp.UintBitsToFloat => $"uintBitsToFloat({a})",
            ShaderOp.IntBitsToFloat => $"intBitsToFloat({a})",
            ShaderOp.UnpackHalf => $"unpackHalf2x16({a})",
            ShaderOp.PackHalf => $"packHalf2x16({a})",
            ShaderOp.ExtractBits => $"bitfieldExtract({a}, {b}, {c})",
            ShaderOp.InsertBits => $"bitfieldInsert({a}, {b}, {c}, {d})",
            ShaderOp.QuantizeNormalized => $"round(clamp({a}, {b}, {c}) * {d})",
            ShaderOp.Less => count == 1 ? $"{a} < {b}" : $"lessThan({a}, {b})",
            ShaderOp.Equal => count == 1 ? $"{a} == {b}" : $"equal({a}, {b})",
            ShaderOp.NotEqual => count == 1 ? $"{a} != {b}" : $"notEqual({a}, {b})",
            ShaderOp.LessOrEqual => count == 1 ? $"{a} <= {b}" : $"lessThanEqual({a}, {b})",
            ShaderOp.Greater => count == 1 ? $"{a} > {b}" : $"greaterThan({a}, {b})",
            ShaderOp.GreaterOrEqual => count == 1 ? $"{a} >= {b}" : $"greaterThanEqual({a}, {b})",
            ShaderOp.Not => $"!{a}",
            ShaderOp.Complement => $"~{a}",
            ShaderOp.Select => count == 1 ? $"({a} ? {b} : {c})" : $"mix({c}, {b}, {a})",
            _ => throw new ArgumentOutOfRangeException(nameof(op), op, "not an operator"),
        };
        return new Val(text, kind, count);
    }

    public Val Convert(Val value, char kind) => Call(value.E, kind, value.N);

    public Val Splat(Val scalar, int count) => count == 1 ? scalar : Call(scalar.E, scalar.K, count);

    public Val Compose(IReadOnlyList<Val> components, char kind) =>
        components.Count == 1 ? new Val(components[0].E, kind, 1) { IsName = components[0].IsName } : Call(string.Join(", ", components.Select(component => component.E)), kind, components.Count);

    private static Val Call(string arguments, char kind, int count)
    {
        var value = new Val("", kind, count);
        return value with { E = $"{value.GlslType}({arguments})" };
    }

    public Val Component(Val value, int index) => value.N == 1
        ? value
        : new Val($"{(value.IsName ? value.E : $"({value.E})")}.{ShaderEmitterText.Components[Math.Min(index, value.N - 1)]}", value.K, 1) { IsName = value.IsName };

    public Val Word(Bank bank, int word) => Name($"{ShaderEmitterText.BankName(bank)}[{word >> 2}].{ShaderEmitterText.Components[word & 3]}", 'f', 1);

    public Val Predicate(int index) => Name($"p[{index}]", 'b', 1);

    public Val Input(string name, int location, char kind, int count, bool centroid) => Name(name, kind, count);

    public Val Output(string name, int location, char kind = 'f', int count = 4) => Name(name, kind, count);

    public Val Global(string name, char kind, int count) => Name(name, kind, count);

    public Val BuiltIn(ShaderBuiltIn builtIn) => builtIn switch
    {
        ShaderBuiltIn.Position => Name("gl_Position", 'f', 4),
        ShaderBuiltIn.PointSize => Name("gl_PointSize", 'f', 1),
        ShaderBuiltIn.FragCoord => Name("gl_FragCoord", 'f', 4),
        ShaderBuiltIn.SampleId => Name("gl_SampleID", 'i', 1),
        ShaderBuiltIn.PointCoord => Name("gl_PointCoord", 'f', 2),
        ShaderBuiltIn.FrontFacing => Name("gl_FrontFacing", 'b', 1),
        ShaderBuiltIn.FragDepth => Name("gl_FragDepth", 'f', 1),
        ShaderBuiltIn.VertexIndex => Name("gl_VertexIndex", 'i', 1),
        _ => Name("gl_InstanceIndex", 'i', 1),
    };

    public Val ClipDistance(int index) => Name($"gl_ClipDistance[{index.ToString(CultureInfo.InvariantCulture)}]", 'f', 1);

    public Val RenderInfo(RenderInfoField field) => Name(field switch
    {
        RenderInfoField.ViewportFlag => "rinfo.viewport_flag",
        RenderInfoField.ScreenWidth => "rinfo.screen_width",
        RenderInfoField.ScreenHeight => "rinfo.screen_height",
        RenderInfoField.ZOffset => "rinfo.z_offset",
        RenderInfoField.ZScale => "rinfo.z_scale",
        RenderInfoField.ResMultiplier => "rinfo.res_multiplier",
        RenderInfoField.DrawId => "rinfo.draw_id",
        RenderInfoField.FbSamples => "rinfo.fb_samples",
        _ => "rinfo.face_cull",
    }, 'f', 1);

    public Val Sample(ShaderOp op, UsseTranslator.SamplerUse sampler, int component, params ReadOnlySpan<Val> args)
    {
        (string function, char kind, int count) = op switch
        {
            ShaderOp.SampleLod => ("textureLod", 'f', 4),
            ShaderOp.SampleGradients => ("textureGrad", 'f', 4),
            ShaderOp.SampleProjected => ("textureProj", 'f', 4),
            ShaderOp.SampleGather => ("textureGather", 'f', 4),
            ShaderOp.QueryLod => ("textureQueryLod", 'f', 2),
            ShaderOp.QuerySize => ("textureSize", 'i', 2),
            ShaderOp.FetchTexel => ("texelFetch", 'f', 4),
            _ => ("texture", 'f', 4),
        };
        string arguments = string.Join(", ", args.ToArray());
        return new Val($"{function}({sampler.GlslName}, {arguments}{(op == ShaderOp.SampleGather ? $", {component}" : "")})", kind, count);
    }

    public Val ReadPixel(PixelImage image, Val sample)
    {
        const string Position = "ivec2(gl_FragCoord.xy)";
        string text = image.Access switch
        {
            PixelImageAccess.Fetch => $"texelFetch({image.Name}, {Position}, {sample})",
            PixelImageAccess.Subpass => image.Multisampled ? $"subpassLoad({image.Name}, {sample})" : $"subpassLoad({image.Name})",
            _ => image.Multisampled ? $"imageLoad({image.Name}, {Position}, {sample})" : $"imageLoad({image.Name}, {Position})",
        };
        return new Val(text, image.Kind, 4);
    }

    public Val Choose(Val condition, Val then, Val otherwise) => new($"({condition} ? {then} : {otherwise})", then.K, then.N);

    public void BeginPixelInterlock() => _text.AppendLine("beginInvocationInterlockARB();");

    public void EndPixelInterlock(PixelImage image, Val colour) =>
        _text.AppendLine($"imageStore({image.Name}, ivec2(gl_FragCoord.xy){(image.Multisampled ? ", gl_SampleID" : "")}, {colour});").AppendLine("endInvocationInterlockARB();");

    public Val BufferWord(string glsl, int binding, int word) => Name(glsl, 'u', 1);

    public Val IndexRegister(int index) => Name($"idx[{index}]", 'i', 1);

    public Val WordAt(Bank bank, Val word) => new($"{ShaderEmitterText.BankName(bank)}[({word.E}) >> 2][({word.E}) & 3]", 'f', 1);

    public Val WordBySwitch(Bank bank, Val word) => new($"dynR_{ShaderEmitterText.BankName(bank)}({word.E})", 'f', 1);

    public void AssignBySwitch(Bank bank, Val word, Val value) => Raw($"dynW_{ShaderEmitterText.BankName(bank)}({word.E}, {value.E});");

    public Val ThreadWord(Val index) => new($"thread_buffer[{index.E}]", 'f', 1);

    public Val MemoryWord(Val address) => new($"fetchMemory({address.E})", 'f', 1);

    public Val MemoryQuad(Val address) => new($"fetch4({address.E})", 'f', 4);

    public void StoreMemory(Val address, Val value, int bits) =>
        Raw($"{bits switch { 16 => "storeMemory16", 8 => "storeMemory8", _ => "storeMemory" }}({address.E}, {value.E});");

    public void UpdateWord(string glsl, int binding, Val index, Val value, WordUpdate update) =>
        Raw($"{update switch { WordUpdate.Lowest => "atomicMin", WordUpdate.Highest => "atomicMax", WordUpdate.Add => "atomicAdd", _ => "atomicOr" }}({glsl}[{index.E}], {value.E});");

    public Val Declare(Val value, string name)
    {
        Raw($"{value.GlslType} {name} = {value.E};");
        return Name(name, value.K, value.N);
    }

    public void Assign(Val target, Val value) => Raw($"{target.E} = {value.E};");

    public void ClearBank(Bank bank)
    {
        string name = ShaderEmitterText.BankName(bank);
        Raw($"for (int k = 0; k < {name}.length(); k++) {name}[k] = vec4(0.0);");
    }

    public void ClearIndexRegisters() => Raw("idx[0] = 0; idx[1] = 0;");

    public void If(Val condition)
    {
        Raw($"if ({condition.E}) {{");
        Depth++;
    }

    public void Else(bool sameLine = false)
    {
        if (sameLine)
        {
            Depth--;
            Raw("} else {");
        }
        else
        {
            EndIf();
            Raw("else {");
        }

        Depth++;
    }

    public void EndIf()
    {
        Depth--;
        Raw("}");
    }

    public void Loop()
    {
        Raw($"for (int loop_guard = 0; loop_guard < {ShaderEmitterText.LoopLimit}; loop_guard++) {{");
        Depth++;
    }

    public void EndLoop() => EndIf();

    public void Break(Val? condition = null) => Jump("break;", condition);

    public void Continue(Val? condition = null) => Jump("continue;", condition);

    public void Discard(Val? condition = null) => Jump("discard;", condition);

    private void Jump(string jump, Val? condition) => Raw(condition is { } test ? $"if ({test.E}) {jump}" : jump);

    public void CopyUniforms(string glsl, int firstWord, IReadOnlyList<UniformWord> words) => Raw(glsl);

    public void Comment(string text) => Raw("// " + text);

    public Val Text(string glsl, char kind, int count, string reason) => new(glsl, kind, count);

    public void GlslOnly(string glsl) => Raw(glsl);

    public void Raw(string glsl, string? reason = null) => _text.Append(' ', Depth * 4).AppendLine(glsl);
}
