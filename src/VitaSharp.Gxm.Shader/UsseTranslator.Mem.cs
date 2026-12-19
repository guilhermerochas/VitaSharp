namespace VitaSharp.Core.Gxm.Shader;

public sealed partial class UsseTranslator
{
    public const int RegSaCount = 32 * 4;

    /// <summary>Byte layout of uniform buffers inside the per-stage storage buffer: (gxm index, base byte offset, size bytes).</summary>
    public readonly List<(int Index, int Base, int Size)> BufferLayout = new();

    private static readonly DataType[] s_smpDestFmt = [DataType.Unk, DataType.Unk, DataType.F16, DataType.F32];

    /// <summary>By texture unit, the <see cref="ShaderGenerator.RtReinterpretHint"/> of the textures read through
    /// <see cref="ReinterpretedTexel"/>.</summary>
    internal readonly Dictionary<uint, uint> ReinterpretHints = [];

    /// <summary>A read at <paramref name="uv"/> through the function <see cref="ShaderGenerator.RtFetchHelper"/> writes: the
    /// same operations, one for each of its statements (there is why), with its names.</summary>
    internal Val ReinterpretedTexel(SamplerUse sampler, Val uv)
    {
        uint hint = ReinterpretHints[sampler.Index];
        int scale = (int)Math.Max(1, hint & 0xF), ratio = (int)Math.Max(1, (hint >> 4) & 0xF);
        Val Pair(Val value) => _emitter.Splat(value, 2);
        Val Float(ShaderOp op, Val left, Val right) => _emitter.Apply(op, 'f', 2, left, right);
        Val Int(ShaderOp op, Val left, Val right) => _emitter.Apply(op, 'i', 1, left, right);
        Val FloorToInt(Val value) => _emitter.Convert(_emitter.Apply(ShaderOp.Floor, 'f', 2, value), 'i');

        Val zero = Pair(Literal(0)), one = Pair(Literal(1)), half = SplatLiteral(0.5f, 2);
        Val size = _emitter.Sample(ShaderOp.QuerySize, sampler, 0, Literal(0)).As("sz", isName: true);
        Val nativeSize = _emitter.Convert(_emitter.Apply(ShaderOp.Divide, 'i', 2, size, Pair(Literal(scale))), 'f').As("nsz", isName: true);
        Val place = Float(ShaderOp.Multiply, uv, nativeSize).As("p", isName: true);
        Val multiplier = Pair(_emitter.RenderInfo(RenderInfoField.ResMultiplier)).As("m", isName: true);
        Val pixel = Float(ShaderOp.Divide, _emitter.Swizzle(_emitter.BuiltIn(ShaderBuiltIn.FragCoord), "xy"), multiplier);
        Val offset = Float(ShaderOp.Subtract, _emitter.Apply(ShaderOp.Fract, 'f', 2, pixel), half).As("d", isName: true);
        Val across = Float(ShaderOp.Multiply, _emitter.Apply(ShaderOp.DerivativeX, 'f', 2, place), Pair(Comp(offset, 0)));
        Val down = Float(ShaderOp.Multiply, _emitter.Apply(ShaderOp.DerivativeY, 'f', 2, place), Pair(Comp(offset, 1)));
        Val centre = Float(ShaderOp.Subtract, place, Float(ShaderOp.Multiply, Float(ShaderOp.Add, across, down), multiplier)).As("pc", isName: true);
        Val lastNative = _emitter.Apply(ShaderOp.Subtract, 'i', 2, _emitter.Convert(nativeSize, 'i'), one);
        Val texel = _emitter.Apply(ShaderOp.Clamp, 'i', 2, FloorToInt(centre), zero, lastNative).As("t", isName: true);
        if (scale != 1)
        {
            Val texelsPerPixel = _emitter.Compose([Literal((float)ratio), Literal(1f)], 'f');
            Val inside = Float(ShaderOp.Divide, Float(ShaderOp.Subtract, place, centre), texelsPerPixel).As("ds", isName: true);
            Val copy = FloorToInt(Float(ShaderOp.Multiply, Float(ShaderOp.Add, inside, half), SplatLiteral(scale, 2)));
            Val sub = _emitter.Apply(ShaderOp.Clamp, 'i', 2, copy, zero, Pair(Literal(scale - 1))).As("sub", isName: true);
            Val column = Int(ShaderOp.Add, Int(ShaderOp.Multiply, Int(ShaderOp.Divide, Comp(texel, 0), Literal(ratio)), Literal(scale)), Comp(sub, 0));
            Val x = Int(ShaderOp.Add, Int(ShaderOp.Multiply, column, Literal(ratio)), Int(ShaderOp.Remainder, Comp(texel, 0), Literal(ratio)));
            Val y = Int(ShaderOp.Add, Int(ShaderOp.Multiply, Comp(texel, 1), Literal(scale)), Comp(sub, 1));
            texel = _emitter.Apply(ShaderOp.Clamp, 'i', 2, _emitter.Compose([x, y], 'i'), zero, _emitter.Apply(ShaderOp.Subtract, 'i', 2, size, one));
        }

        return _emitter.Sample(ShaderOp.FetchTexel, sampler, 0, texel, Literal(0)).As($"{sampler.RtFetchName}({uv})");
    }

    /// <summary>A texture fetch (port of do_fetch_texture).</summary>
    private Val FetchTexture(SamplerUse samplerUse, Val coords, DataType destType, int lodMode, Val extra1, Val extra2, int gatherComp = -1)
    {
        Val v;
        // a reinterpreted render target above native: one texel at the native mapping (ShaderGenerator.RtFetchHelper)
        if (samplerUse.Reinterpreted && gatherComp < 0 && !samplerUse.IsCube)
        {
            v = ReinterpretedTexel(samplerUse, _emitter.Swizzle(coords, "xy").As($"({coords}).xy"));
        }
        else if (gatherComp >= 0)
        {
            v = _emitter.Sample(ShaderOp.SampleGather, samplerUse, gatherComp, coords);
        }
        else
        {
            v = lodMode switch
            {
                1 when FixesInvalidReads && _program.IsVertex => _emitter.Sample(ShaderOp.SampleLod, samplerUse, 0, coords, extra1), // over level 0
                1 => _emitter.Sample(ShaderOp.SampleBias, samplerUse, 0, coords, extra1),
                2 => _emitter.Sample(ShaderOp.SampleLod, samplerUse, 0, coords, extra1),
                3 => _emitter.Sample(ShaderOp.SampleGradients, samplerUse, 0, coords, extra1, extra2),
                _ => _emitter.Sample(ShaderOp.Sample, samplerUse, 0, coords),
            };
        }

        return GxpProgram.IsInteger(destType) ? ToInt(v, destType, true) : v;
    }

    /// <summary>The level of detail a read at <paramref name="coords"/> takes.</summary>
    private Val SampledLevel(SamplerUse sampler, Val coords)
    {
        if (FixesInvalidReads && _program.IsVertex)
        {
            return Literal(0f); // no derivatives: the level of a vertex program's plain read
        }

        Val query = _emitter.Sample(ShaderOp.QueryLod, sampler, 0, coords);
        return Comp(query, 0).As($"{query}.x");
    }

    /// <summary>Where <paramref name="coords"/> falls between the four texels a linear filter reads at level <paramref name="lod"/>.</summary>
    private Val TexelFraction(SamplerUse sampler, Val coords, Val lod)
    {
        Val size = _emitter.Convert(_emitter.Sample(ShaderOp.QuerySize, sampler, 0, _emitter.Convert(lod, 'i')), 'f');
        Val texel = _emitter.Apply(ShaderOp.Multiply, 'f', 2, _emitter.Swizzle(coords, "xy"), size);
        Val corner = _emitter.Apply(ShaderOp.Subtract, 'f', 2, texel, SplatLiteral(0.5f, 2));
        return _emitter.Apply(ShaderOp.Fract, 'f', 2, corner).As($"fract({coords}.xy * {size} - vec2(0.5))");
    }

    /// <summary>The registers of a read that cannot be made: zero, with the stores of the read itself.</summary>
    private void StoreZeroRead(Operand dest, uint mode, int componentCount)
    {
        Val zero = SplatLiteral(0f, 4);
        Val Zeros(DataType type) => GxpProgram.IsInteger(type) ? ToInt(zero, type, true) : zero;
        switch (mode)
        {
            case 0:
                Store(dest, Zeros(dest.Type), (1 << componentCount) - 1);
                return;
            case 2:
                dest.Type = DataType.UInt8;
                Store(dest, Zeros(dest.Type), 0b1111);
                return;
        }

        int step = GxpProgram.TypeSize(dest.Type);
        for (int pixels = 0; pixels < componentCount; pixels++)
        {
            Store(dest, Zeros(dest.Type), 0b1111);
            dest.Num += step;
        }

        if (mode == 3)
        {
            dest.Type = DataType.F16;
            Store(dest, zero, 0b1111);
        }
    }

    private void Smp(UsseInst i)
    {
        // "11100pppsn-ymrceffaaddlltbbggkhhiijjoooooooqqqqqqquuuuuuuvvvvvvv"
        Operand src0 = DecodeSrc0(0, i['q'], i['k'], i.Bit('r'), true, 8);
        uint src0Type = i['g'];
        src0.Type = src0Type == 0 ? DataType.F32 : src0Type == 1 ? DataType.F16 : DataType.C10;
        Operand src1 = DecodeSrc12(1, i['u'], i['i'], i.Bit('c'), true, 8);
        src0.Swizzle = (Sw[])s_default4.Clone();
        // the texture state normally sits in the dependent sampler's SA words; a program can also copy those words into
        // temporaries first and name the copy (Silent Hill: Book of Memories' blur passes); any other operand keeps its
        // register number as the SA offset
        int stateSa = src1.Bank is Bank.Indexed1 or Bank.Indexed2 ? -1 : SaWordOf(src1.Bank, src1.Num);
        if (stateSa < 0 || !Samplers.ContainsKey(stateSa))
        {
            stateSa = src1.Num;
        }

        if (!Samplers.TryGetValue(stateSa, out SamplerUse? sampler))
        {
            Warnings.Add($"SMP: no sampler bound at SA {src1.Num} (texture buffer path not supported)");
            return;
        }
        uint fconv = i['f'];
        var dest = Operand.Make(3);
        bool usePa = i.Bit('t');
        dest.Bank = usePa ? (SecondProgram ? Bank.SecAttr : Bank.PrimAttr) : Bank.Temp;
        dest.Num = (int)i['o'];
        dest.Type = s_smpDestFmt[fconv];
        if (dest.Type == DataType.Unk)
        {
            dest.Type = sampler.ComponentType;
        }

        int dim = (int)i['d'] + 1;
        int coordMask = dim == 3 ? 0b0111 : dim == 1 ? 0b0001 : 0b0011;
        uint sbMode = i['b'];
        int lodMode = (int)i['l'];
        int compCount = Math.Clamp(sampler.ComponentCount, 1, 4);
        if (FixesInvalidReads && dim == 4)
        {
            Warnings.Add("SMP: reserved number of coordinates (the read gives 0)");
            StoreZeroRead(dest, sbMode, compCount);
            return;
        }

        Val c = Load(src0, coordMask);
        if (dim == 1)
        {
            c = _emitter.Compose([c, Literal(0f)], 'f').As($"vec2({c}, 0.0)");
            dim = 2;
        }
        if (sampler.IsCube && dim == 2)
        {
            Warnings.Add("cube sampled with 2D coords");
            c = _emitter.Compose([Comp(c, 0), Comp(c, 1), Literal(1f)], 'f').As($"vec3({c}, 1.0)");
        }
        // a reinterpreted target's texel is fetched by x and y: that read was always written
        bool dropsThird = FixesInvalidReads && dim == 3 && !sampler.IsCube && !(sampler.Reinterpreted && sbMode == 0);
        if (dropsThird)
        {
            Warnings.Add("SMP: 2D texture read with 3 coordinates (the third is not used)");
            c = _emitter.Swizzle(c, "xy").As($"({c}).xy");
        }

        c = Bind(c with { N = sampler.IsCube ? 3 : dropsThird ? 2 : dim, Sources = null });

        if (sbMode == 2)
        {
            // info query: (u, v fractional, trilinear fraction, lod)
            Val lod = Bind(SampledLevel(sampler, c));
            Val uv = TexelFraction(sampler, c, lod);
            Val position = ToInt(uv, DataType.UInt8, true);
            Val between = _emitter.Apply(ShaderOp.Multiply, 'f', 1, _emitter.Apply(ShaderOp.Fract, 'f', 1, lod), Literal(255f));
            Val trilinear = _emitter.Convert(_emitter.Apply(ShaderOp.Round, 'f', 1, between), 'u');
            Val v = _emitter.Compose([Comp(position, 0), Comp(position, 1), trilinear, _emitter.Convert(lod, 'u')], 'u');
            dest.Type = DataType.UInt8;
            Store(dest, v.As($"uvec4(uvec2(round(clamp({uv}, 0.0, 1.0) * 255.0)), uint(round(fract({lod}) * 255.0)), uint({lod}))"), 0b1111);
            return;
        }

        Val e1 = default, e2 = default;
        if (lodMode != 0)
        {
            Operand src2 = DecodeSrc12(2, i['v'], i['j'], i.Bit('e'), true, 8);
            src2.Type = src0.Type;
            switch (lodMode)
            {
                case 1:
                case 2:
                    e1 = Bind(Load(src2, 0b1));
                    break;
                case 3:
                    if (dim == 2)
                    {
                        e1 = Bind(Load(src2, 0b0011));
                        e2 = Bind(Load(src2, 0b1100));
                    }
                    else
                    {
                        e1 = Bind(Load(src2, 0b0111));
                        e2 = Bind(Load(src2, 0b0111, 1));
                    }

                    if (dropsThird)
                    {
                        e1 = _emitter.Swizzle(e1, "xy");
                        e2 = _emitter.Swizzle(e2, "xy");
                    }
                    else if (FixesInvalidReads && sampler.IsCube && dim == 2 && sbMode == 0)
                    {
                        // the third coordinate is the constant 1: it does not change from pixel to pixel
                        e1 = Bind(_emitter.Compose([Comp(e1, 0), Comp(e1, 1), Literal(0f)], 'f'));
                        e2 = Bind(_emitter.Compose([Comp(e2, 0), Comp(e2, 1), Literal(0f)], 'f'));
                    }
                    break;
            }
        }
        if (sbMode == 0)
        {
            Val res = FetchTexture(sampler, c, dest.Type, lodMode, e1, e2);
            Store(dest, res, (1 << compCount) - 1);
        }
        else
        {
            // gather4: per-component gathers, interleaved by pixel
            var gathers = new List<Val>();
            for (int comp = 0; comp < compCount; comp++)
            {
                gathers.Add(Bind(FetchTexture(sampler, c, dest.Type, lodMode, e1, e2, comp)));
            }

            int step = GxpProgram.TypeSize(dest.Type);
            if (compCount == 1)
            {
                Store(dest, gathers[0], 0b1111);
                dest.Num += step;
            }
            else
            {
                var all = new List<Val>();
                for (int px = 0; px < 4; px++)
                {
                    for (int comp = 0; comp < compCount; comp++)
                    {
                        all.Add(Comp(gathers[comp], px));
                    }
                }

                for (int idx = 0; idx + 3 < all.Count; idx += 4)
                {
                    Store(dest, _emitter.Compose(all.GetRange(idx, 4), gathers[0].K), 0b1111);
                    dest.Num += step;
                }
            }
            if (sbMode == 3)
            {
                Val uv = Bind(TexelFraction(sampler, c, SampledLevel(sampler, c)));
                Val right = Comp(uv, 0), bottom = Comp(uv, 1);
                Val left = _emitter.Apply(ShaderOp.Subtract, 'f', 1, Literal(1f), right), top = _emitter.Apply(ShaderOp.Subtract, 'f', 1, Literal(1f), bottom);
                Val Weight(Val horizontal, Val vertical) => _emitter.Apply(ShaderOp.Multiply, 'f', 1, horizontal, vertical);
                Val coeffs = _emitter.Compose([Weight(left, top), Weight(right, top), Weight(right, bottom), Weight(left, bottom)], 'f')
                    .As($"vec4(vec2(1.0 - {uv}.x, {uv}.x) * {uv}.y, vec2(1.0 - {uv}.x, {uv}.x) * (1.0 - {uv}.y)).zwyx");
                dest.Type = DataType.F16;
                Store(dest, coeffs, 0b1111);
            }
        }
    }

    // ===================================================================== memory loads/stores

    private void Vldst(UsseInst i)
    {
        // "111oopppsnmycrbakkkkddeetgffihjlqquuvvvvvvvwwwwwwwxxxxxxxzzzzzzz"
        uint op1 = i['o'];
        if (op1 != 1 && op1 != 2)
        {
            Unsupported($"vldst op {op1}");
            return;
        }
        bool isStore = op1 == 2;
        DataType type = i['f'] switch
        {
            0 => DataType.F32,
            1 => DataType.Int16,
            2 => DataType.Int8,
            _ => DataType.Unk
        };
        int maskCount = (int)i['k'];
        int total = maskCount + 1;
        int totalBytes = GxpProgram.TypeSize(type) * total;
        Operand src0 = DecodeSrc0(0, i['w'], i['h'], i.Bit('r'), false, 7);
        Operand src1 = DecodeSrc12(1, i['x'], i['q'], i.Bit('b'), false, 7);
        Operand src2 = DecodeSrc12(2, i['z'], i['u'], i.Bit('a'), false, 7);
        src0.Type = src1.Type = src2.Type = DataType.Int32;
        Operand toStore;
        if (isStore)
        {
            src2.Type = type;
            toStore = src2;
        }
        else
        {
            toStore = Operand.Make(3);
            toStore.Bank = SecondProgram ? Bank.SecAttr : (i.Bit('t') ? Bank.PrimAttr : Bank.Temp);
            toStore.Num = (int)i['v'];
            toStore.Type = DataType.F32;
        }
        if (src1.Bank == Bank.Immediate)
        {
            src1.Num *= GxpProgram.TypeSize(type);
        }

        bool moeExpand = i.Bit('m');

        // Literal / texture buffers are resolved at translation time
        if (src0.Bank == Bank.SecAttr && src0.Num == LiteralBufferSaOffset && !isStore && src1.Bank == Bank.Immediate && src2.Bank == Bank.Immediate)
        {
            int off = LiteralBufferBase + src1.Num + src2.Num;
            float lit = off + 4 <= _program.Data.Length - _program.LiteralBufferData ? BitConverter.ToSingle(_program.Data, _program.LiteralBufferData + off) : 0;
            Store(toStore, Literal(lit), 1);
            return;
        }
        if (src0.Bank == Bank.SecAttr && src0.Num == TextureBufferSaOffset)
        {
            int off = (TextureBufferBase + src1.Num + src2.Num) / 4;
            toStore.Type = DataType.Int32;
            Store(toStore, Literal(off / 4), 1);
            return;
        }

        int repeats = isStore ? maskCount + 1 : 1;
        SetRepeatMultiplier(1, 1, 1, 1);
        bool thread = src0.Bank == Bank.SecAttr && src0.Num == ThreadBufferSaOffset;
        for (int r = 0; r < repeats; r++)
        {
            int storeOff = isStore ? RepeatOffset(src2, r, RepeatMode.Slmsi) : 0;
            int s0off = isStore ? RepeatOffset(src0, r, RepeatMode.Slmsi) : 0;
            int s1off = isStore ? RepeatOffset(Operand.Make(3), r, RepeatMode.Slmsi) : 0;
            Val b0 = Load(src0, 1, s0off);
            Val b1 = Load(src1, 1, s1off);
            Val addr = Int(b1);
            int regIndexBase = thread ? 0x1000000 : 0x10000;
            if (src1.Bank != Bank.Immediate)
            {
                addr = _emitter.Apply(ShaderOp.Subtract, 'i', 1, addr, Literal(regIndexBase)).As($"({addr} - {regIndexBase})");
            }

            if (!moeExpand)
            {
                addr = Plus(addr, Literal(4), "4");
            }

            if (!isStore)
            {
                Val offset = Int(Load(src2, 1));
                addr = Plus(addr, offset, offset.E);
            }

            if (thread)
            {
                UsesThreadBuffer = true;
                Val index = _emitter.Apply(ShaderOp.ShiftRight, 'i', 1, Plus(addr, Literal(ThreadBufferBase), $"{ThreadBufferBase}"), Literal(2));
                index = index.As($"(({addr} + {ThreadBufferBase}) >> 2)");
                if (isStore)
                {
                    _emitter.Assign(_emitter.ThreadWord(index), Load(toStore, 1, storeOff));
                }
                else
                {
                    Store(toStore, _emitter.ThreadWord(index), 1);
                }

                continue;
            }
            Val baseAddr = Bind(Plus(Int(b0), addr, addr.E));
            if (isStore)
            {
                // memory written by the program (Croixleur Sigma skins its meshes in a vertex program that stores the
                // vertices for later draws): only through a mapped slot's pointer, into the renderer's mirror of
                // guest memory; 32-bit words, and 16/8-bit values merged into their word (storeMemory16/8)
                if (!ShaderGenerator.MemoryStores(_program.IsVertex) || type == DataType.Unk)
                {
                    Warnings.Add(type == DataType.Unk ? "buffer store of an unknown data type" : "buffer store unsupported (no shader stores on this device)");
                    continue;
                }
                WritesMemory = true;
                Val value = Load(toStore, 1, storeOff);
                _emitter.StoreMemory(baseAddr, type == DataType.F32 ? value : Int(value), type switch { DataType.Int16 => 16, DataType.Int8 => 8, _ => 32 });

                continue;
            }
            int words = totalBytes / 4;
            int k = 0;
            bool constantAddress = src0.Bank == Bank.SecAttr && ConstantPointerWords.Contains(src0.Num + s0off)
                                   && src1.Bank == Bank.Immediate && src2.Bank == Bank.Immediate;
            // (the option is read only where it can change the loads: a constant address stays word loads either way)
            if (!constantAddress && words >= 4 && ShaderGenerator.VectorLoads)
            {
                // four words with one 128-bit load where the address is 16-byte aligned (fetch4 falls back to four
                // word loads otherwise): the Mali load/store unit takes one cycle per load, whatever its width.
                // Compile-time addresses stay word loads: the driver promotes those to uniform registers
                for (; k + 4 <= words; k += 4)
                {
                    Val quad = Bind(_emitter.MemoryQuad(Plus(baseAddr, Literal(4 * k), $"{4 * k}", parenthesised: false)));
                    UsesVectorLoads = true;
                    for (int c = 0; c < 4; c++)
                    {
                        Store(toStore, _emitter.Component(quad, c).As($"{quad}.{"xyzw"[c]}", quad.IsName), 1);
                        toStore.Num += 1;
                    }
                }
            }

            for (; k < words; k++)
            {
                Store(toStore, _emitter.MemoryWord(Plus(baseAddr, Literal(4 * k), $"{4 * k}", parenthesised: false)), 1);
                toStore.Num += 1;
            }
        }
        ResetRepeatMultiplier();
    }

    /// <summary><c>int(value)</c>, the text a memory address or a narrow stored value has.</summary>
    private Val Int(Val value) => _emitter.Convert(value, 'i').As($"int({value})");

    /// <summary>first + second, written <c>(first + text)</c> (or without the parentheses).</summary>
    private Val Plus(Val first, Val second, string text, bool parenthesised = true) =>
        _emitter.Apply(ShaderOp.Add, 'i', 1, first, second).As(parenthesised ? $"({first} + {text})" : $"{first} + {text}");
}
