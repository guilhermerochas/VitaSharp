using System.Numerics;
using VitaSharp.Core.Gxm;

namespace VitaSharp.Core.Gpu;

/// <summary>
/// Which draws ask the backend's prefetch for something it was not asked before (the prefetch on the GPU
/// worker, GpuQueue.Prefetch.cs). The prefetch starts work only for the first draw of each combination of programs, texture
/// formats, colour surface and drawing state; the others repeat its key computation and find everything requested.
/// This is a cheap mark of the combinations already asked: no allocation, a few multiplications and one cache line.
/// A wrong answer never changes what is drawn: a combination taken for new is asked again, one taken for known is still
/// prefetched by the GPU worker before its draw runs. The marks belong to one backend (a new one starts empty), and a
/// program is known by the number its object got when it was created, so one created again (also by a save state load),
/// at the same address or not, is new.
/// </summary>
internal sealed class PrefetchRequests
{
    /// <summary>Marks in a set (a 64-byte cache line) and number of sets.</summary>
    private const int Ways = 8, Sets = 512;

    private const ulong Prime = 0x9E3779B97F4A7C15;

    private readonly ulong[] _marks = new ulong[Ways * Sets];

    /// <summary>What <see cref="Ask"/> found: a combination never asked for, one asked for, one that needs no more
    /// prefetch (<see cref="Settle"/>).</summary>
    public enum Answer
    {
        New, Known, Settled
    }

    /// <summary>True the first time a draw with this key is asked for, and marks it. Several threads may call: a lost
    /// mark only means one more request.</summary>
    public bool FirstTime(ulong key) => Ask(key) == Answer.New;

    /// <summary>A settled mark is the key without its low bit, which every key has set (<see cref="TryKey"/>).</summary>
    private static ulong SettledMark(ulong key) => key & ~1UL;

    /// <summary>The worker prefetched a draw with this key with nothing pending before or after: another one would start
    /// nothing. Of a mark lost meanwhile nothing is recorded: the next draw asks again.</summary>
    public void Settle(ulong key)
    {
        Span<ulong> marks = _marks.AsSpan((int)(key >> 55) * Ways, Ways);
        for (int i = 0; i < marks.Length; i++)
        {
            if (Interlocked.CompareExchange(ref marks[i], SettledMark(key), key) == key)
            {
                return;
            }
        }
    }

    /// <summary>Asks for a draw with this key and marks a new one.</summary>
    public Answer Ask(ulong key)
    {
        int set = (int)(key >> 55) * Ways; // the top 9 bits: the set
        Span<ulong> marks = _marks.AsSpan(set, Ways);
        int free = -1;
        for (int i = 0; i < marks.Length; i++)
        {
            ulong mark = marks[i];
            if (mark == key)
            {
                return Answer.Known;
            }

            if (mark != 0 && mark == SettledMark(key))
            {
                return Answer.Settled;
            }

            if (mark == 0)
            {
                free = i;
                break;
            }
        }

        marks[free >= 0 ? free : (int)(key & (Ways - 1))] = key;
        return Answer.New;
    }

    /// <summary>The part of a draw's key its scene gives: the colour surface's format, gamma, multisampling and downscale.</summary>
    public static ulong SceneKey(BeginSceneCommand scene) => scene.Color is { } color
        ? Mix(Mix(1, color.ColorFormat), color.GammaMode | (ulong)scene.Multisample << 32 | (color.Downscale ? 1UL << 40 : 0))
        : 0;

    /// <summary>Everything a prefetch of <paramref name="draw"/> depends on: the scene, the two programs, the formats of the
    /// textures they read and the state a pipeline may contain. Never 0 (an empty mark). False for a draw the prefetch
    /// ignores (nothing drawn, a mask update, a program without code).</summary>
    public static bool TryKey(DrawCommand draw, ulong sceneKey, out ulong key)
    {
        key = 0;
        GxmVertexProgram? vertex = draw.VertexProgram;
        GxmFragmentProgram? fragment = draw.FragmentProgram;
        if (draw.IndexCount == 0 || fragment == null || fragment.IsMaskUpdate || fragment.Info == null || vertex?.Info == null)
        {
            return false;
        }

        ulong hash = Mix(sceneKey, (ulong)vertex.CreationId << 32 | fragment.CreationId);
        ref readonly DrawState state = ref draw.State;
        hash = Mix(hash, draw.PrimitiveType | (ulong)state.Front.PolygonMode << 8 | (state.Front.FragmentEnabled ? 1UL << 16 : 0)
            | (state.TwoSided ? 1UL << 17 : 0) | (ulong)state.CullMode << 24 | (ulong)state.Front.DepthFunc << 32 | (state.Front.DepthWrite ? 1UL << 40 : 0));
        hash = Mix(hash, StencilKey(state.Front.Stencil) | (state.TwoSided ? StencilKey(state.Back.Stencil) << 32 : 0));
        hash = Formats(hash, draw.VertexTextures, vertex.Info.TexturesUsed);
        hash = Formats(hash, draw.FragmentTextures, fragment.Info.TexturesUsed);
        key = hash | 1;
        return true;
    }

    private static ulong Formats(ulong hash, GxmTextureDesc[] textures, uint used)
    {
        for (uint left = used & 0xFFFF; left != 0; left &= left - 1)
        {
            hash = Mix(hash, textures[BitOperations.TrailingZeroCount(left)].Format);
        }

        return hash;
    }

    /// <summary>The stencil function and operations; the masks and the reference are dynamic state.</summary>
    private static ulong StencilKey(in StencilState stencil) =>
        stencil.Func | (uint)stencil.StencilFail << 8 | (uint)stencil.DepthFail << 16 | (uint)stencil.DepthPass << 24;

    private static ulong Mix(ulong hash, ulong value)
    {
        ulong mixed = (hash ^ value) * Prime;
        return mixed ^ (mixed >> 32);
    }
}
