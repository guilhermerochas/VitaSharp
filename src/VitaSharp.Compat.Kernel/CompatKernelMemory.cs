using System.Buffers.Binary;
using System.Text;
using VitaSharp.Core.Compat.Allegrex;

namespace VitaSharp.Core.Compat.Kernel;

/// <summary>The compat kernel's view of the Allegrex's memory: user addresses checked before use, over the same bus
/// the core runs on. Code written here is dropped from the core's decoded blocks (<see cref="CodeWritten"/>).</summary>
public sealed class CompatKernelMemory(AllegrexCore core)
{
    /// <summary>The user partition: what a title's pointers may name.</summary>
    public const uint UserStart = 0x08800000;

    public const uint UserEnd = 0x0A000000;

    /// <summary>The bytes of a kernel object's name, its end included.</summary>
    private const int NameLength = 32;

    private readonly IAllegrexBus _bus = core.Bus;

    /// <summary>The uncached mirror of the user memory.</summary>
    private const uint UncachedBit = 0x40000000;

    /// <summary>True when every byte of [address, address + length) is user memory (its uncached mirror included).</summary>
    public static bool IsUser(uint address, uint length)
    {
        uint cached = address & ~UncachedBit;
        return cached >= UserStart && (ulong)cached + length <= UserEnd;
    }

    public byte Read8(uint address)
    {
        return _bus.Read8(address & AllegrexCore.PhysicalMask);
    }

    public ushort Read16(uint address)
    {
        return _bus.Read16(address & AllegrexCore.PhysicalMask);
    }

    public uint Read32(uint address)
    {
        return _bus.Read32(address & AllegrexCore.PhysicalMask);
    }

    public void Write32(uint address, uint value)
    {
        _bus.Write32(address & AllegrexCore.PhysicalMask, value);
    }

    public ulong Read64(uint address)
    {
        return Read32(address) | ((ulong)Read32(address + 4) << 32);
    }

    public void Write64(uint address, ulong value)
    {
        Write32(address, (uint)value);
        Write32(address + 4, (uint)(value >> 32));
    }

    /// <summary>Writes a status without a name: its size, then the fields the title's size has room for.</summary>
    public uint WriteFields(uint address, ReadOnlySpan<uint> fields)
    {
        uint size = 4 + ((uint)fields.Length * 4);
        if ((address & 3) != 0 || !IsUser(address, size))
        {
            return CompatKernelError.IllegalAddress;
        }

        uint room = Read32(address);
        if (room != 0)
        {
            Write32(address, size);
        }

        for (int i = 0; i < fields.Length && 4 + (i * 4) < room; i++)
        {
            Write32(address + 4 + ((uint)i * 4), fields[i]);
        }

        return CompatKernelError.Ok;
    }

    /// <summary>A word at any address (a relocated pointer need not be aligned).</summary>
    public uint ReadUnaligned32(uint address)
    {
        Span<byte> bytes = stackalloc byte[4];
        Read(address, bytes);
        return BinaryPrimitives.ReadUInt32LittleEndian(bytes);
    }

    public void WriteUnaligned32(uint address, uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        Write(address, bytes);
    }

    public void Read(uint address, Span<byte> destination)
    {
        for (int i = 0; i < destination.Length; i++)
        {
            destination[i] = Read8(address + (uint)i);
        }
    }

    public void Write(uint address, ReadOnlySpan<byte> source)
    {
        for (int i = 0; i < source.Length; i++)
        {
            _bus.Write8((address + (uint)i) & AllegrexCore.PhysicalMask, source[i]);
        }
    }

    /// <summary>Copies inside the memory, from the first byte on.</summary>
    public void Copy(uint source, uint destination, uint length)
    {
        for (uint i = 0; i < length; i++)
        {
            _bus.Write8((destination + i) & AllegrexCore.PhysicalMask, Read8(source + i));
        }
    }

    public void Fill(uint address, byte value, uint length)
    {
        uint word = value * 0x01010101u;
        uint i = 0;
        for (; (address & 3) == 0 && i + 4 <= length; i += 4)
        {
            Write32(address + i, word);
        }

        for (; i < length; i++)
        {
            _bus.Write8((address + i) & AllegrexCore.PhysicalMask, value);
        }
    }

    /// <summary>The text at a user address up to its end or <paramref name="limit"/> bytes; null when the address is not
    /// user memory.</summary>
    public string? ReadText(uint address, int limit = 256)
    {
        StringBuilder text = new();
        for (uint i = 0; i < limit; i++)
        {
            if (!IsUser(address + i, 1))
            {
                return null;
            }

            byte character = Read8(address + i);
            if (character == 0)
            {
                break;
            }

            text.Append((char)character);
        }

        return text.ToString();
    }

    /// <summary>A kernel object's name; null when the address is not user memory.</summary>
    public string? ReadName(uint address)
    {
        return ReadText(address, NameLength - 1);
    }

    /// <summary>Writes a word the title may not want: an address that is not an aligned user one is left alone.</summary>
    public void TryWrite32(uint address, uint value)
    {
        if ((address & 3) == 0 && IsUser(address, 4))
        {
            Write32(address, value);
        }
    }

    /// <summary>Writes a kernel object's status: its size (the title's; 0: nothing is written), the name's 32 bytes, then
    /// <paramref name="values"/>.</summary>
    public uint WriteStatus(uint address, string name, ReadOnlySpan<uint> values)
    {
        uint valuesAddress = address + 4 + NameLength;
        uint size = 4 + NameLength + ((uint)values.Length * 4);
        if ((address & 3) != 0 || !IsUser(address, size))
        {
            return CompatKernelError.IllegalAddress;
        }

        if (Read32(address) != 0)
        {
            Write32(address, size);
            WriteText(address + 4, name, NameLength);
            for (int i = 0; i < values.Length; i++)
            {
                Write32(valuesAddress + ((uint)i * 4), values[i]);
            }
        }

        return CompatKernelError.Ok;
    }

    /// <summary>Writes a text in a field of <paramref name="length"/> bytes, the rest zeroed.</summary>
    public void WriteText(uint address, string text, int length)
    {
        byte[] field = new byte[length];
        Encoding.ASCII.GetBytes(text.AsSpan(0, Math.Min(text.Length, length)), field);
        Write(address, field);
    }

    /// <summary>The core's decoded blocks of [address, address + length) are dropped: the kernel wrote code there.</summary>
    public void CodeWritten(uint address, uint length)
    {
        core.InvalidateCode(address, (int)length);
    }
}
