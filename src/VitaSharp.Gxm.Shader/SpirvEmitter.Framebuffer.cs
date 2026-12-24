namespace VitaSharp.Core.Gxm.Shader;

/// <summary>The fragment's own pixel (programmable blending) and the pixel interlock, with the instructions, decorations and
/// capabilities glslang gives the same GLSL.</summary>
internal sealed partial class SpirvEmitter
{
    private readonly List<PixelImage> _pixelImages = [];
    private bool _readsSampleId;
    private bool _pixelInterlock;
    private int _interlockImage;
    private bool _sampleIdFlat;

    /// <summary>The depth and stencil tests run before the program.</summary>
    public bool EarlyTests { get; set; }

    public Val ReadPixel(PixelImage image, Val sample)
    {
        var pixel = new Val(image.Kind, 4) { UnpacksHalf = sample.UnpacksHalf };
        if (sample.Node is not { } node)
        {
            return pixel;
        }

        _readsSampleId |= image.Multisampled && node.Op == ShaderOp.BuiltIn;
        return With(pixel, ShaderOp.ReadPixel, [node], (uint)IndexOf(image));
    }

    private int IndexOf(PixelImage image)
    {
        int index = _pixelImages.IndexOf(image);
        if (index < 0)
        {
            index = _pixelImages.Count;
            _pixelImages.Add(image);
        }

        return index;
    }

    public Val Choose(Val condition, Val then, Val otherwise)
    {
        var chosen = new Val(then.K, then.N) { UnpacksHalf = condition.UnpacksHalf || then.UnpacksHalf || otherwise.UnpacksHalf };
        return then.K == otherwise.K && then.N == otherwise.N && Nodes([condition, then, otherwise]) is { } nodes ? With(chosen, ShaderOp.Choose, nodes) : chosen;
    }

    public Val Global(char kind, int count) => With(Name(kind, count), ShaderOp.Global, []);

    public void BeginPixelInterlock()
    {
        _pixelInterlock = true;
        _statements.Add(new Statement(StatementKind.BeginPixelInterlock));
    }

    public void EndPixelInterlock(PixelImage image, Val colour)
    {
        Use(colour);
        _readsSampleId |= image.Multisampled;
        _interlockImage = IndexOf(image);
        _statements.Add(new Statement(StatementKind.EndPixelInterlock, Value: NodeOf(colour, colour.K, colour.N)));
    }

    // ------------------------------------------------------------------ SPIR-V

    private void DeclarePixelAccess()
    {
        const uint StorageImageMultisample = 27, SampleRateShading = 35, InputAttachment = 40;
        const uint FragmentShaderSampleInterlock = 5363, FragmentShaderPixelInterlock = 5378;
        const uint EarlyFragmentTests = 9, PixelInterlockOrdered = 5366, SampleInterlockOrdered = 5368;
        if (_readsSampleId)
        {
            _module.Capability(SampleRateShading);
        }

        if (_pixelImages.Exists(image => image.Access == PixelImageAccess.Subpass))
        {
            _module.Capability(InputAttachment);
        }

        if (_pixelInterlock)
        {
            bool samples = _pixelImages[_interlockImage].Multisampled;
            if (samples)
            {
                _module.Capability(StorageImageMultisample);
            }

            _module.Capability(samples ? FragmentShaderSampleInterlock : FragmentShaderPixelInterlock);
            _module.Extension("SPV_EXT_fragment_shader_interlock"u8);
            _module.ExecutionMode(samples ? SampleInterlockOrdered : PixelInterlockOrdered);
        }

        if (EarlyTests)
        {
            _module.ExecutionMode(EarlyFragmentTests);
        }
    }

    private uint PixelImageType(PixelImage image)
    {
        const uint TwoDimensional = 1, SubpassData = 6, ReadWithSampler = 1, ReadWithoutSampler = 2, UnknownFormat = 0;
        return image.Access switch
        {
            PixelImageAccess.Fetch => _module.ImageType(image.Kind, TwoDimensional, image.Multisampled, ReadWithSampler, UnknownFormat),
            PixelImageAccess.Subpass => _module.ImageType(image.Kind, SubpassData, image.Multisampled, ReadWithoutSampler, UnknownFormat),
            _ => _module.ImageType(image.Kind, TwoDimensional, image.Multisampled, ReadWithoutSampler, (uint)image.Format),
        };
    }

    /// <summary>Loads the image, declared the first time.</summary>
    private uint LoadPixelImage(int index)
    {
        const uint Coherent = 23, Binding = 33, DescriptorSet = 34, InputAttachmentIndex = 43;
        PixelImage image = _pixelImages[index];
        uint type = image.Access == PixelImageAccess.Fetch ? _module.SampledImageType(PixelImageType(image)) : PixelImageType(image);
        (ShaderOp, uint) key = (ShaderOp.ReadPixel, (uint)index);
        if (!_variables.TryGetValue(key, out Variable variable))
        {
            variable = new Variable(_module.GlobalVariable(SpirvStorage.UniformConstant, type), SpirvStorage.UniformConstant);
            _variables.Add(key, variable);
            _module.Decorate(variable.Id, Binding, (uint)image.Binding);
            _module.Decorate(variable.Id, DescriptorSet, 3);
            if (image.Access == PixelImageAccess.Subpass)
            {
                _module.Decorate(variable.Id, InputAttachmentIndex, (uint)image.Attachment);
            }
            else if (image.Access == PixelImageAccess.Storage)
            {
                _module.Decorate(variable.Id, Coherent);
            }
        }

        return _module.Emit(SpirvOp.Load, type, variable.Id);
    }

    /// <summary>The fragment's position as GLSL's <c>ivec2(gl_FragCoord.xy)</c>.</summary>
    private uint PixelCoordinate()
    {
        uint single = _module.Type('f', 1);
        var position = new ShaderExpression(ShaderOp.BuiltIn, 'f', 4, [], (uint)ShaderBuiltIn.FragCoord);
        uint loaded = _module.Emit(SpirvOp.Load, _module.Type('f', 4), VariableOf(position).Id);
        uint x = _module.Emit(SpirvOp.CompositeExtract, single, loaded, 0), y = _module.Emit(SpirvOp.CompositeExtract, single, loaded, 1);
        return _module.Emit(SpirvOp.ConvertFToS, _module.Type('i', 2), _module.Emit(SpirvOp.CompositeConstruct, _module.Type('f', 2), x, y));
    }

    private const uint SampleOperand = 0x40; // image operand

    private uint PixelRead(ShaderExpression read)
    {
        const uint Lod = 2; // image operand
        PixelImage image = _pixelImages[(int)read.Data];
        uint type = _module.Type(read.Kind, read.Count);
        uint loaded = LoadPixelImage((int)read.Data);
        switch (image.Access)
        {
            case PixelImageAccess.Fetch:
                uint coordinate = PixelCoordinate(), sampleOrLevel = SampleIndex(read.Args[0]);
                uint texels = _module.Emit(SpirvOp.Image, PixelImageType(image), loaded);
                return _module.Emit(SpirvOp.ImageFetch, type, texels, coordinate, image.Multisampled ? SampleOperand : Lod, sampleOrLevel);
            case PixelImageAccess.Subpass:
                uint here = _module.RepeatedConstant(_module.Type('i', 2), Index(0), 2);
                return image.Multisampled
                    ? _module.Emit(SpirvOp.ImageRead, type, loaded, here, SampleOperand, SampleIndex(read.Args[0]))
                    : _module.Emit(SpirvOp.ImageRead, type, loaded, here);
            default:
                uint position = PixelCoordinate();
                return image.Multisampled
                    ? _module.Emit(SpirvOp.ImageRead, type, loaded, position, SampleOperand, SampleIndex(read.Args[0]))
                    : _module.Emit(SpirvOp.ImageRead, type, loaded, position);
        }
    }

    /// <summary>The sample a read names; gl_SampleID is flat, as glslang declares it.</summary>
    private uint SampleIndex(ShaderExpression sample)
    {
        const uint Flat = 14;
        if (sample.Op == ShaderOp.BuiltIn && !_sampleIdFlat)
        {
            _sampleIdFlat = true;
            _module.Decorate(VariableOf(sample).Id, Flat);
        }

        return Evaluate(sample);
    }

    /// <summary>GLSL's <c>?:</c> evaluates only the operand it gives: a block for each.</summary>
    private uint Chosen(ShaderExpression choice)
    {
        uint condition = Evaluate(choice.Args[0]);
        uint type = _module.Type(choice.Kind, choice.Count), result = _module.LocalVariable(type);
        Chosen(choice, condition, result);
        return _module.Emit(SpirvOp.Load, type, result);
    }

    /// <summary>result = the choice, written in the block of the operand it gives.</summary>
    private void Chosen(ShaderExpression choice, uint condition, uint result)
    {
        (uint Else, uint Merge, bool InElse) branch = OpenBranch(condition);
        StoreInItsBlock(result, choice.Args[1]);
        _module.EmitStatement(SpirvOp.Branch, branch.Merge);
        _module.StartBlock(branch.Else);
        StoreInItsBlock(result, choice.Args[2]);
        CloseBranch(branch with { InElse = true });
    }

    /// <summary>What is evaluated in a block is not known after it.</summary>
    private void StoreInItsBlock(uint variable, ShaderExpression value)
    {
        KeyValuePair<ShaderExpression, uint>[] before = [.. _values];
        _module.EmitStatement(SpirvOp.Store, variable, Evaluate(value));
        _values.Clear();
        foreach ((ShaderExpression known, uint id) in before)
        {
            _values.Add(known, id);
        }
    }

    /// <summary>The colour stored to the pixel ends the critical section; a fragment that ended before has stored nothing.</summary>
    private void StorePixel(ShaderExpression colour)
    {
        uint image = LoadPixelImage(_interlockImage), coordinate = PixelCoordinate();
        uint value = Evaluate(colour);
        if (_pixelImages[_interlockImage].Multisampled)
        {
            var sample = new ShaderExpression(ShaderOp.BuiltIn, 'i', 1, [], (uint)ShaderBuiltIn.SampleId);
            _module.EmitStatement(SpirvOp.ImageWrite, image, coordinate, value, SampleOperand, SampleIndex(sample));
        }
        else
        {
            _module.EmitStatement(SpirvOp.ImageWrite, image, coordinate, value);
        }

        _module.EmitStatement(SpirvOp.EndInvocationInterlock);
    }
}
