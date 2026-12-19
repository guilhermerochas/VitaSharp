namespace VitaSharp.Core.Gxm.Shader;

/// <summary>The words of the storage buffers.</summary>
internal sealed partial class SpirvEmitter
{
    public Val BufferWord(string glsl, int binding, int word) => With(_glsl.BufferWord(glsl, binding, word), ShaderOp.BufferWord, [], (uint)binding, word);

    /// <summary>The storage buffer at <paramref name="binding"/>, declared the first time.</summary>
    private (uint Variable, uint Length) BufferAt(int binding)
    {
        if (!_uniformBuffers.TryGetValue(binding, out (uint Variable, uint Length) buffer))
        {
            // the mapped memory of a program that stores to it is writable, for its loads too (one block in the GLSL)
            bool writable = binding == _extremesBinding || (_storesMemory && _hasMapped && binding == MappedBinding);
            buffer = (_module.StorageBuffer(binding, 1, writable), 0);
            _uniformBuffers.Add(binding, buffer);
        }

        return buffer;
    }

    private uint LoadBufferWord(uint buffer, int word)
    {
        uint type = _module.Type('u', 1);
        uint pointer = _module.Emit(SpirvOp.AccessChain, _module.PointerType(SpirvStorage.Uniform, type), buffer, Index(0), Index(word));
        return _module.Emit(SpirvOp.Load, type, pointer);
    }
}
