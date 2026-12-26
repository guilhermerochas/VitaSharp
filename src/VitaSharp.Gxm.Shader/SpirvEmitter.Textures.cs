namespace VitaSharp.Core.Gxm.Shader;

/// <summary>Texture reads and queries, with the instructions and decorations glslang gives the same GLSL.</summary>
internal sealed partial class SpirvEmitter
{
    /// <summary>In the <see cref="ShaderExpression.Data"/> of a read, over the texture unit: the sampler is a samplerCube.</summary>
    private const uint CubeSampler = 0x100;

    private bool _queriesTextures;

    /// <summary>A vertex program: textures are in their own descriptor set and there is no implicit level of detail.</summary>
    public bool Vertex { get; init; }

    public Val Sample(ShaderOp op, UsseTranslator.SamplerUse sampler, int component, params ReadOnlySpan<Val> args)
    {
        var result = new Val(op == ShaderOp.QuerySize ? 'i' : 'f', op is ShaderOp.QueryLod or ShaderOp.QuerySize ? 2 : 4) { UnpacksHalf = AnyUnpacksHalf(args) };
        // what no instruction reads has no operation
        int coordinates = sampler.IsCube ? 3 : 2;
        bool valid = op switch
        {
            ShaderOp.QuerySize => true,
            ShaderOp.FetchTexel => !sampler.IsCube && args[0] is { N: 2, K: 'i' },
            ShaderOp.SampleProjected => !Vertex && !sampler.IsCube && args[0].N == 3,
            ShaderOp.SampleBias or ShaderOp.QueryLod => !Vertex && args[0].N == coordinates,
            ShaderOp.SampleGradients => args[0].N == coordinates && args[1].N == coordinates && args[2].N == coordinates,
            _ => args[0].N == coordinates,
        };
        if (!valid || Nodes(args) is not { } nodes)
        {
            return result;
        }

        _queriesTextures |= op is ShaderOp.QueryLod or ShaderOp.QuerySize;
        return With(result, op, nodes, sampler.Index | (sampler.IsCube ? CubeSampler : 0), component);
    }

    private void DeclareImageQueries()
    {
        const uint ImageQuery = 50;
        if (_queriesTextures)
        {
            _module.Capability(ImageQuery);
        }
    }

    private uint SamplerVariable(uint data, uint type)
    {
        const uint Binding = 33, DescriptorSet = 34;
        if (!_variables.TryGetValue((ShaderOp.Sample, data), out Variable variable))
        {
            variable = new Variable(_module.GlobalVariable(SpirvStorage.UniformConstant, type), SpirvStorage.UniformConstant);
            _variables.Add((ShaderOp.Sample, data), variable);
            _module.Decorate(variable.Id, Binding, data & ~CubeSampler);
            _module.Decorate(variable.Id, DescriptorSet, Vertex ? 1u : 2u);
        }

        return variable.Id;
    }

    private uint TextureOperation(ShaderExpression read)
    {
        const uint Bias = 1, Lod = 2, Grad = 4; // image operands
        Span<uint> a = stackalloc uint[3];
        for (int i = 0; i < read.Args.Length; i++)
        {
            a[i] = Evaluate(read.Args[i]);
        }

        bool cube = (read.Data & CubeSampler) != 0;
        uint type = _module.Type(read.Kind, read.Count);
        uint samplerType = _module.SampledImageType(cube);
        uint sampler = _module.Emit(SpirvOp.Load, samplerType, SamplerVariable(read.Data, samplerType));
        return read.Op switch
        {
            ShaderOp.Sample when Vertex => _module.Emit(SpirvOp.ImageSampleExplicitLod, type, sampler, a[0], Lod, _module.Constant('f', 0)),
            ShaderOp.Sample => _module.Emit(SpirvOp.ImageSampleImplicitLod, type, sampler, a[0]),
            ShaderOp.SampleBias => _module.Emit(SpirvOp.ImageSampleImplicitLod, type, sampler, a[0], Bias, a[1]),
            ShaderOp.SampleLod => _module.Emit(SpirvOp.ImageSampleExplicitLod, type, sampler, a[0], Lod, a[1]),
            ShaderOp.SampleGradients => _module.Emit(SpirvOp.ImageSampleExplicitLod, type, sampler, a[0], Grad, a[1], a[2]),
            ShaderOp.SampleProjected => _module.Emit(SpirvOp.ImageSampleProjImplicitLod, type, sampler, a[0]),
            ShaderOp.SampleGather => _module.Emit(SpirvOp.ImageGather, type, sampler, a[0], Index(read.Index)),
            ShaderOp.QueryLod => _module.Emit(SpirvOp.ImageQueryLod, type, sampler, a[0]),
            ShaderOp.FetchTexel => _module.Emit(SpirvOp.ImageFetch, type, _module.Emit(SpirvOp.Image, _module.ImageType(cube), sampler), a[0], Lod, a[1]),
            _ => _module.Emit(SpirvOp.ImageQuerySizeLod, type, _module.Emit(SpirvOp.Image, _module.ImageType(cube), sampler), a[0]),
        };
    }
}
