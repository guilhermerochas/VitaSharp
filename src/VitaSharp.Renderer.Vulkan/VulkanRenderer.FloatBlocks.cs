using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// F8 (debug mode): blocks of floats the CPU can read in targets rendered below native scale. A game that measures its
/// picture packs one float into the four bytes of each pixel of a small block; a pixel the scaled block missed holds
/// the clear colour, 00 00 00 FF = -1.7e38, and one such value ruins the game's sum (Killzone Mercenary's dark game).
/// The report gives each block's size as it arrived in memory: 29x17 where the game drew 30x17 is the missing column.
/// </summary>
public sealed unsafe partial class VulkanRenderer
{
    /// <summary>Small rectangles drawn in the current scene of a scaled target with 4-byte pixels.</summary>
    private readonly List<(uint X, uint Y, uint W, uint H)> _sceneFloatCells = new();

    private long _statFloatBlocks, _statFloatBlockInvalid;
    private string _lastFloatBlock = "";

    /// <summary>The floats of one block as they are in memory: its rectangle inside the words looked at, its values, and
    /// how many of the words around and inside it are NaN, infinite or below -1e30.</summary>
    internal readonly record struct FloatBlock(int X, int Y, int Width, int Height, int Values, int Invalid);

    /// <summary>The block of plausible floats (positive, between 1e-6 and 1e6) among <paramref name="words"/>, rows of
    /// <paramref name="width"/>: at least 16 of them that fill three quarters of their bounding rectangle. Null for
    /// anything else: 8-bit colours read as floats are NaN, huge or tiny.</summary>
    internal static FloatBlock? FindFloatBlock(ReadOnlySpan<uint> words, int width)
    {
        const int LeastValues = 16;
        int left = int.MaxValue;
        int top = int.MaxValue;
        int right = -1;
        int bottom = -1;
        int values = 0;
        int invalid = 0;
        for (int index = 0; index < words.Length; index++)
        {
            float value = BitConverter.UInt32BitsToSingle(words[index]);
            if (!float.IsFinite(value) || value < -1e30f)
            {
                invalid++;
                continue;
            }

            if (value is < 1e-6f or > 1e6f)
            {
                continue;
            }

            values++;
            left = Math.Min(left, index % width);
            right = Math.Max(right, index % width);
            top = Math.Min(top, index / width);
            bottom = Math.Max(bottom, index / width);
        }

        int blockWidth = right - left + 1;
        int blockHeight = bottom - top + 1;
        return values < LeastValues || values * 4 < blockWidth * blockHeight * 3 ? null : new FloatBlock(left, top, blockWidth, blockHeight, values, invalid);
    }

    /// <summary>A draw into a scaled target: its rectangle, when it is a small one.</summary>
    private void NoteFloatCell(in DrawState drawState)
    {
        RenderTarget target = _renderTarget!;
        if (target.Scale >= 1f || _msaaNoDownscale || _sceneFloatCells.Count >= MaxWritebackRegions || Formats.ColorBytesPerPixel(target.ColorFormat) != 4)
        {
            return;
        }

        (int x0, int y0, int x1, int y1) = DrawnRectangle(in drawState, target);
        (uint X, uint Y, uint W, uint H) cell = ((uint)x0, (uint)y0, (uint)(x1 - x0), (uint)(y1 - y0));
        if (cell.W * cell.H != 0 && cell.W * cell.H <= s_writebackRegionMaxPixels && !_sceneFloatCells.Contains(cell))
        {
            _sceneFloatCells.Add(cell);
        }
    }

    /// <summary>The scene's small rectangles that lie in the pixels this writeback carries go with it.</summary>
    private void AttachFloatCells(RtWriteback writeback, RenderTarget target, uint x, uint y, uint width, uint height)
    {
        writeback.FloatCells.Clear();
        foreach ((uint X, uint Y, uint W, uint H) cell in _sceneFloatCells)
        {
            if (cell.X >= x && cell.Y >= y && cell.X + cell.W <= x + width && cell.Y + cell.H <= y + height)
            {
                writeback.FloatCells.Add(cell);
            }
        }

        writeback.FloatTarget = (target.Address, target.Width, target.Height, target.Stride);
    }

    /// <summary>The rows of <paramref name="writeback"/> are in guest memory: looks for floats in its small rectangles.</summary>
    private void CheckFloatCells(RtWriteback writeback)
    {
        (uint address, uint targetWidth, uint targetHeight, uint stride) = writeback.FloatTarget;
        Span<uint> words = stackalloc uint[(int)Math.Min(s_writebackRegionMaxPixels, 4096)];
        foreach ((uint x, uint y, uint width, uint height) in writeback.FloatCells)
        {
            if (width * height > words.Length)
            {
                continue;
            }

            Span<uint> cell = words[..(int)(width * height)];
            for (uint row = 0; row < height; row++)
            {
                ReadOnlySpan<byte> bytes = GuestMemory.ReadSpan(address + ((y + row) * stride + x) * 4, (int)width * 4);
                System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(bytes).CopyTo(cell[(int)(row * width)..]);
            }

            if (FindFloatBlock(cell, (int)width) is not { } block)
            {
                continue;
            }

            _statFloatBlocks++;
            _statFloatBlockInvalid += block.Invalid;
            _lastFloatBlock = $"{block.Width}x{block.Height} at ({x + block.X},{y + block.Y}) of 0x{address:X8} {targetWidth}x{targetHeight}, {block.Values} values, {block.Invalid} NaN, infinite or below -1e30 in the {width}x{height} the draw could write";
        }

        writeback.FloatCells.Clear();
    }

    /// <summary>The report's words on the float blocks of scaled targets ("" without any).</summary>
    private string FloatBlockReport() => _statFloatBlocks == 0
        ? ""
        : $"; float blocks the CPU can read in scaled targets: {_statFloatBlocks} with {_statFloatBlockInvalid} invalid values, last {_lastFloatBlock}";
}
