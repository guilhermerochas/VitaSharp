using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Gpu;

/// <summary>
/// VITASHARP_INDEX_RANGE_CARRY=1: the kick of a held scene already finds the lowest and highest index of every draw, to
/// know which vertices to copy; the draw takes them along and the GPU worker does not read its indices again.
///
/// The worker reads the indices from the copy, so what the game writes after the kick cannot make the range wrong. A
/// write between the search and the copy can (another thread of the game): the copy then holds indices the search did not
/// see. So the range is kept only when no page of the indices may have been written since a stamp taken before the search,
/// asked after the copy (<see cref="DirtyPages.FindWritten"/>, which also counts the pages marked now and not swept yet,
/// the pages handed out to the HLE and the mirrors). Everything else is left to the worker, as without the switch: draws
/// that read guest memory (no copy), pages written in the same frame, and every draw while the record of handed-out pages
/// is off (VITASHARP_GXM_HELD_PAGES=0).
/// </summary>
public sealed partial class GeometrySnapshot
{
    /// <summary><see cref="EnvVars.IndexRangeCarry"/> at start (tests switch it).</summary>
    public static bool CarryIndexRanges { get; set; } = Environment.GetEnvironmentVariable(EnvVars.IndexRangeCarry)?.Trim() == "1";

    /// <summary>Tests: called by <see cref="Take"/> between the search for the index ranges and the copy (null otherwise).</summary>
    internal static Action? TestAfterIndexSearch { get; set; }

    /// <summary>The kicking thread's scratch arrays: the index buffer of each draw (<see cref="DirtyPages.FindWritten"/>'s
    /// arguments; a draw without indices has -1) and a flag per page.</summary>
    private sealed class IndexScratch
    {
        public uint[] Starts = [], Ends = [];
        public int[] Asked = [];
        public byte[] Written = [];

        public void Reserve(int draws)
        {
            if (Starts.Length >= draws)
            {
                return;
            }

            int length = (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)draws);
            Starts = new uint[length];
            Ends = new uint[length];
            Asked = new int[length];
        }

        public void ReserveFlags(int pages)
        {
            if (Written.Length < pages)
            {
                Written = new byte[(int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)pages)];
            }
        }
    }

    [ThreadStatic]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE1006",
        Justification = "[ThreadStatic]: t_camelCase; .editorconfig cannot select the attribute")]
    private static IndexScratch? t_indexScratch;

    /// <summary>After the copy: the draws whose index pages were not written since <paramref name="stamp"/> (an epoch read
    /// before the first index was) keep the range the search found.</summary>
    private static void KeepIndexRanges(List<DrawCommand> draws, GeometrySnapshot snapshot, uint stamp)
    {
        int count = draws.Count;
        IndexScratch scratch = t_indexScratch ??= new IndexScratch();
        scratch.Reserve(count);
        int pages = 0;
        for (int i = 0; i < count; i++)
        {
            DrawCommand draw = draws[i];
            ulong end = draw.IndexAddress + (ulong)draw.IndexCount * (draw.Index32 ? 4u : 2u);
            bool asked = draw.IndexAddress != 0 && draw.IndexCount != 0 && end <= uint.MaxValue;
            scratch.Asked[i] = asked ? 0 : -1;
            scratch.Starts[i] = draw.IndexAddress;
            scratch.Ends[i] = (uint)end;
            pages += asked ? DirtyPages.PageCount(draw.IndexAddress, (uint)end) : 0;
        }

        scratch.ReserveFlags(pages);
        Span<byte> written = scratch.Written.AsSpan(0, pages);
        DirtyPages.FindWritten(scratch.Starts.AsSpan(0, count), scratch.Ends.AsSpan(0, count), scratch.Asked.AsSpan(0, count), stamp, written);
        int page = 0;
        int rewritten = 0;
        for (int i = 0; i < count; i++)
        {
            if (scratch.Asked[i] < 0)
            {
                continue;
            }

            int length = DirtyPages.PageCount(scratch.Starts[i], scratch.Ends[i]);
            if (written.Slice(page, length).IndexOfAnyExcept((byte)0) < 0)
            {
                draws[i].KeepIndexRange(snapshot);
            }
            else
            {
                rewritten++;
            }

            page += length;
        }

        IndexRangeStats.Written(rewritten);
    }
}
