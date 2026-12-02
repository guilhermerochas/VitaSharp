using System.IO.Hashing;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Gxm.Shader;

/// <summary>
/// programs.pack: the version-independent shader record of a title (see <see cref="ShaderRecipe"/>), a
/// <see cref="BlobPack"/> holding two kinds of blobs: GXP program bytes (tag 1, once per program, verified against
/// the program hash on read) and recipes (tag 2, one per (program, hint key), in first-use order).
/// </summary>
public sealed class ShaderRecipeStore : IDisposable
{
    /// <summary>Bump when the blob layout changes (the generator version is deliberately not part of it).</summary>
    public const uint FormatVersion = 1;
    private const uint FileVersion = 0x52430000 | FormatVersion; // "RC" + format
    private const byte ProgramTag = 1;

    private readonly BlobPack _pack;

    private ShaderRecipeStore(BlobPack pack)
    {
        _pack = pack;
    }

    public string Path => _pack.Path;
    public bool IsReadOnly => _pack.IsReadOnly;

    public static ShaderRecipeStore? Open(string path) => BlobPack.Open(path, FileVersion) is { } p ? new ShaderRecipeStore(p) : null;

    private static ulong ProgramKey(ulong programHash) => Mix(programHash, 0x50524F47); // "PROG"
    private static ulong RecipeKey(ulong programHash, ulong hintKey) => Mix(Mix(programHash, 0x52435045), hintKey); // "RCPE"

    private static ulong Mix(ulong a, ulong b)
    {
        Span<ulong> k = stackalloc ulong[2] { a, b };
        return XxHash64.HashToUInt64(System.Runtime.InteropServices.MemoryMarshal.AsBytes(k));
    }

    public bool Has(ulong programHash, ulong hintKey) => _pack.Contains(RecipeKey(programHash, hintKey));

    /// <summary>Records a shader (program bytes first, so a recipe never refers to a program that was not written).</summary>
    public void Add(GxpProgram program, ulong hintKey, ShaderHints hints)
    {
        ulong pk = ProgramKey(program.Hash);
        if (!_pack.Contains(pk))
        {
            byte[] b = new byte[1 + program.Data.Length];
            b[0] = ProgramTag;
            program.Data.CopyTo(b, 1);
            _pack.Add(pk, b);
        }
        _pack.Add(RecipeKey(program.Hash, hintKey), new ShaderRecipe(program.Hash, hintKey, program.IsVertex, hints).Encode());
    }

    /// <summary>Every readable recipe in first-use order (corrupted or malformed records are skipped).</summary>
    public List<ShaderRecipe> Recipes(out int corrupted)
    {
        var list = new List<ShaderRecipe>();
        corrupted = 0;
        foreach (ulong key in _pack.Keys())
        {
            byte[]? data = _pack.TryRead(key);
            if (data == null)
            {
                corrupted++;
                continue;
            }
            if (data.Length > 0 && data[0] == ProgramTag)
            {
                continue;
            }

            var r = ShaderRecipe.Decode(data);
            if (r == null || RecipeKey(r.ProgramHash, r.HintKey) != key)
            {
                corrupted++;
                continue;
            }
            list.Add(r);
        }
        return list;
    }

    /// <summary>The program's bytes, or null when missing or corrupted (verified against the hash).</summary>
    public byte[]? ProgramBytes(ulong programHash)
    {
        byte[]? data = _pack.TryRead(ProgramKey(programHash));
        if (data == null || data.Length < 2 || data[0] != ProgramTag)
        {
            return null;
        }

        Span<byte> bytes = data.AsSpan(1);
        return XxHash64.HashToUInt64(bytes) == programHash ? bytes.ToArray() : null;
    }

    public void Dispose() => _pack.Dispose();
}
