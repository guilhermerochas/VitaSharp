namespace VitaSharp.Core.Gxm.Shader;

/// <summary>What memory loads and stores add to the module: the storage buffers and their views.</summary>
internal sealed partial class SpirvModuleBuilder
{
    /// <summary>The storage buffer at <paramref name="binding"/> of set 0 as an array of <paramref name="components"/>-uint
    /// elements (1: uints, 4: the 16-byte view of the same memory), read only unless <paramref name="writable"/>.</summary>
    public uint StorageBuffer(int binding, int components, bool writable)
    {
        const uint BufferBlock = 3, ArrayStride = 6, Restrict = 19, NonWritable = 24, Binding = 33, DescriptorSet = 34, Offset = 35;
        uint element = Type('u', components);
        var arrayDeclaration = new Declaration(SpirvOp.TypeRuntimeArray, 0, element);
        var block = new Declaration(SpirvOp.TypeStruct, 0, (uint)SpirvOp.TypeRuntimeArray, (uint)components | (writable ? 0x100u : 0));
        if (!_declared.TryGetValue(block, out uint type))
        {
            bool newArray = !_declared.ContainsKey(arrayDeclaration);
            uint array = Declare(arrayDeclaration, element);
            if (newArray)
            {
                Decorate(array, ArrayStride, (uint)(components * sizeof(uint)));
            }

            type = Declare(block, array);
            Decorate(type, BufferBlock);
            if (!writable)
            {
                _decorations.Write(SpirvOp.MemberDecorate, [type, 0, NonWritable]);
            }

            _decorations.Write(SpirvOp.MemberDecorate, [type, 0, Offset, 0]);
        }

        uint variable = GlobalVariable(SpirvStorage.Uniform, type);
        Decorate(variable, Restrict);
        Decorate(variable, DescriptorSet, 0);
        Decorate(variable, Binding, (uint)binding);
        return variable;
    }
}
