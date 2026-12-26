using System.Buffers.Binary;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Desktop;

namespace VitaSharp.Tests;

/// <summary>The check of a module of the translator: its structure, and what is inside it with spirv-val, where it is
/// installed (<see cref="SpirvValidator"/>; the CI has it on Linux and macOS).</summary>
internal static class ModuleCheck
{
    /// <summary>The module's first error, or null.</summary>
    public static string? Error(byte[] module) => ShaderCorpusTable.ModuleError(module) ?? SpirvValidator.Check()?.Invoke(module);

    /// <summary>The error of each module, in their order; each different module is checked once.</summary>
    public static string?[] Errors(IReadOnlyList<byte[]> modules)
    {
        string[] keys = [.. modules.Select(Convert.ToHexString)];
        var errors = keys.Distinct().AsParallel().WithDegreeOfParallelism(4)
            .Select(key => (Key: key, Error: Error(Convert.FromHexString(key)))).ToDictionary(checkedModule => checkedModule.Key, checkedModule => checkedModule.Error);
        return [.. keys.Select(key => errors[key])];
    }

    /// <summary>The module with its first store writing the pointer itself: every instruction is still whole and every id
    /// defined, but the value has the wrong type.</summary>
    public static byte[] WithAStoreOfTheWrongType(byte[] module)
    {
        const uint Store = 62;
        const int HeaderBytes = 20;
        byte[] changed = [.. module];
        for (int at = HeaderBytes; at < changed.Length;)
        {
            uint word = BinaryPrimitives.ReadUInt32LittleEndian(changed.AsSpan(at));
            if ((word & 0xFFFF) == Store)
            {
                changed.AsSpan(at + 4, 4).CopyTo(changed.AsSpan(at + 8, 4));
                return changed;
            }

            at += (int)(word >> 16) * sizeof(uint);
        }

        throw new InvalidOperationException("the module stores nothing");
    }
}
