using System.Buffers.Binary;
using System.Text;
using VitaSharp.Core.Compat;
using VitaSharp.Core.Compat.Allegrex;
using VitaSharp.Core.Compat.Ge;

namespace VitaSharp.Tests;

/// <summary>
/// The compat core's memory with SceCompat and ScePspemu's file server on the other side of the shared SRAM and the
/// mailbox: the protocol's own layout (docs/notes/psp-compat.md), files in memory, the console's error codes. It serves a
/// request as its doorbell rings, or when the test says so (<see cref="Answers"/>).
/// </summary>
public sealed class CompatTestHost : IAllegrexBus, IGeMemory
{
    private const uint HandshakeWord = 0x0BD78000;
    private const uint TitlePath = 0x09FF0008;
    private const uint SramBase = CompatSharedSram.PspPhysicalBase;
    private const uint MailboxBase = CompatMailbox.PspPhysicalBase;
    private const int CommandLine = 4;
    private const int AnswerLine = 7;
    private const int SoundSlot = 1;
    private const long NotFound = unchecked((int)0x80010002);
    private const long InvalidArgument = unchecked((int)0x80010016);

    private readonly CompatRamBus _ram = new();
    private readonly CompatSharedSram _sram = new();
    private readonly CompatMailbox _mailbox = new();
    private readonly Dictionary<uint, (string Path, uint Flags, long Position)> _open = [];
    private readonly Dictionary<uint, Queue<string>> _openDirectories = [];
    private readonly Queue<uint> _taken = [];
    private readonly Queue<(long Value, uint First, uint Second)> _answers = [];
    private uint _handshake;
    private uint _padsWritten;
    private uint _lastId = 0x40;
    private bool _answerBlockFree = true;
    private bool _soundAnswerFree = true;

    public CompatTestHost()
    {
        _mailbox.ArmInterrupt = Rung;
    }

    /// <summary>The memory stick's files by path.</summary>
    public Dictionary<string, byte[]> Files { get; } = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<string> Directories { get; } = new(["/"], StringComparer.OrdinalIgnoreCase);

    /// <summary>Every value the handshake word had.</summary>
    public List<uint> Handshake { get; } = [];

    /// <summary>The commands served.</summary>
    public List<uint> Commands { get; } = [];

    /// <summary>The statuses changed: the file's path, the whole status and which fields count.</summary>
    public List<(string Path, byte[] Status, uint Fields)> ChangedStatuses { get; } = [];

    /// <summary>Which server each request went to: 3 the memory stick's, 4 the PSP firmware's files'.</summary>
    public List<uint> Channels { get; } = [];

    /// <summary>The audio server's blocks: 64 frames, left and right.</summary>
    public List<short[]> SoundBlocks { get; } = [];

    /// <summary>The buffers that came with a volume and a rate.</summary>
    public List<(short[] Samples, uint Volume, uint Rate)> SoundBuffers { get; } = [];

    /// <summary>The files the title left open.</summary>
    public int OpenCount => _open.Count + _openDirectories.Count;

    /// <summary>False: the requests wait until <see cref="AnswerAll"/>.</summary>
    public bool Answers { get; set; } = true;

    /// <summary>SceCompat sees the core's "ready" at once.</summary>
    public bool Shakes { get; set; } = true;

    /// <summary>The pad's buttons and sticks, one for each sample the kernel takes; the last one stays.</summary>
    public Queue<(uint Buttons, uint Sticks)> Pads { get; } = [];

    /// <summary>ScePspemu is in the middle of writing this one of the pads (1 the first); 0: none.</summary>
    public int HalfWrittenPad { get; set; }

    public void SetTitle(string path)
    {
        byte[] text = Encoding.ASCII.GetBytes(path + "\0");
        for (int i = 0; i < text.Length; i++)
        {
            _ram.Write8(TitlePath + (uint)i, text[i]);
        }
    }

    /// <summary>SceCompat's half of the handshake, late.</summary>
    public void Shake()
    {
        _handshake = 2;
        Handshake.Add(2);
    }

    /// <summary>A virtual interrupt of ScePspemu's.</summary>
    public void RingVirtual(int line)
    {
        _sram.Write32(CompatSharedSram.VirtualInterrupts + (line * 8), 1);
        _mailbox.ArmRing(0x10 + line);
    }

    /// <summary>ScePspemu may ring this virtual interrupt again.</summary>
    public bool VirtualTaken(int line)
    {
        return _sram.Read32(CompatSharedSram.VirtualInterrupts + (line * 8)) == 0;
    }

    /// <summary>Serves what waits, the last one first: the answers say whose they are.</summary>
    public void AnswerAll()
    {
        foreach (uint request in _taken.Reverse().ToArray())
        {
            Serve(request);
        }

        _taken.Clear();
    }

    public Span<byte> Span(uint physical, int length)
    {
        return _ram.Span(physical, length);
    }

    public byte Read8(uint address)
    {
        return _ram.Read8(address);
    }

    public ushort Read16(uint address)
    {
        return _ram.Read16(address);
    }

    public uint Read32(uint address)
    {
        if (address == HandshakeWord)
        {
            return _handshake;
        }

        if (address == SramBase + CompatSharedSram.ControllerMark)
        {
            WriteNextPad();
        }

        if (address - SramBase < CompatSharedSram.Size)
        {
            return _sram.Read32((int)(address - SramBase));
        }

        return address - MailboxBase < CompatMailbox.Size ? _mailbox.PspRead32(address - MailboxBase) : _ram.Read32(address);
    }

    public void Write8(uint address, byte value)
    {
        _ram.Write8(address, value);
    }

    public void Write16(uint address, ushort value)
    {
        _ram.Write16(address, value);
    }

    public void Write32(uint address, uint value)
    {
        if (address == HandshakeWord)
        {
            _handshake = value;
            Handshake.Add(value);
            if (value == 1 && Shakes)
            {
                Shake();
            }
        }
        else if (address - SramBase < CompatSharedSram.Size)
        {
            _sram.Write32((int)(address - SramBase), value);
        }
        else if (address - MailboxBase < CompatMailbox.Size)
        {
            _mailbox.PspWrite32(address - MailboxBase, value);
        }
        else
        {
            _ram.Write32(address, value);
        }
    }

    /// <summary>sceCompatWriteSharedCtrl, the time first and, with all there, again as the mark.</summary>
    private void WriteNextPad()
    {
        if (!Pads.TryDequeue(out (uint Buttons, uint Sticks) pad))
        {
            return;
        }

        _padsWritten++;
        _sram.Write32(CompatSharedSram.ControllerWords, _padsWritten);
        _sram.Write32(CompatSharedSram.ControllerWords + 4, pad.Buttons);
        _sram.Write32(CompatSharedSram.ControllerWords + 8, pad.Sticks);
        if (_padsWritten != HalfWrittenPad)
        {
            _sram.Write32(CompatSharedSram.ControllerMark, _padsWritten);
        }
    }

    /// <summary>SceCompat's interrupt handlers: a command posted, an answer taken.</summary>
    private void Rung(int line)
    {
        if (line == AnswerLine)
        {
            _answerBlockFree = true;
            SendAnswer();
            return;
        }

        if (line == AnswerLine + SoundSlot)
        {
            _soundAnswerFree = true;
            return;
        }

        if (line == CommandLine + SoundSlot)
        {
            ServeSound();
            return;
        }

        Assert.Equal(CommandLine, line);
        uint channel = _sram.Read32(CompatSharedSram.CommandEntries) >> 16;
        Assert.InRange(channel, 3u, 4u);
        Channels.Add(channel);
        uint request = _sram.Read32(CompatSharedSram.CommandEntries + 4) & AllegrexCore.PhysicalMask;
        _mailbox.ArmAcknowledge(CommandLine);
        _mailbox.ArmRing(CommandLine);
        if (Answers)
        {
            Serve(request);
        }
        else
        {
            _taken.Enqueue(request);
        }
    }

    /// <summary>The audio server takes the samples; its interrupts are the test's.</summary>
    private void ServeSound()
    {
        Assert.True(_soundAnswerFree);
        Assert.Equal(5u << 16, _sram.Read32(CompatSharedSram.CommandEntries + (SoundSlot * 8)));
        uint request = _sram.Read32(CompatSharedSram.CommandEntries + (SoundSlot * 8) + 4) & AllegrexCore.PhysicalMask;
        uint address = _ram.Read32(request + 0x10) & AllegrexCore.PhysicalMask;
        bool isBlock = _ram.Read32(request) == 0x3DF;
        short[] samples = new short[isBlock ? 128 : _ram.Read32(request + 0x18) * 2];
        for (int i = 0; i < samples.Length; i++)
        {
            samples[i] = (short)_ram.Read16(address + (uint)(i * 2));
        }

        if (isBlock)
        {
            SoundBlocks.Add(samples);
        }
        else
        {
            Assert.Equal(0x3E4u, _ram.Read32(request));
            SoundBuffers.Add((samples, _ram.Read32(request + 0x20), _ram.Read32(request + 0x28)));
        }

        _soundAnswerFree = false;
        foreach (int line in new[] { CommandLine, AnswerLine })
        {
            _mailbox.ArmAcknowledge(line + SoundSlot);
            _mailbox.ArmRing(line + SoundSlot);
        }
    }

    private void Serve(uint request)
    {
        uint command = _ram.Read32(request);
        Commands.Add(command);
        _answers.Enqueue((Answer(command, request), _ram.Read32(request + 4), _ram.Read32(request + 8)));
        SendAnswer();
    }

    /// <summary>One answer at a time: the next one waits until the core took the one before.</summary>
    private void SendAnswer()
    {
        if (!_answerBlockFree || !_answers.TryDequeue(out (long Value, uint First, uint Second) answer))
        {
            return;
        }

        _answerBlockFree = false;
        uint[] words = [(uint)answer.Value, (uint)(answer.Value >> 32), answer.First, 0, answer.Second, 0];
        for (int i = 0; i < words.Length; i++)
        {
            _sram.Write32(CompatSharedSram.AnswerBlocks + (i * 4), words[i]);
        }

        _mailbox.ArmAcknowledge(AnswerLine);
        _mailbox.ArmRing(AnswerLine);
    }

    private long Answer(uint command, uint request)
    {
        uint first = _ram.Read32(request + 0x10);
        uint second = _ram.Read32(request + 0x18);
        uint third = _ram.Read32(request + 0x20);
        switch (command)
        {
            case 0xC5D:
                return ChangeStatus(Text(first), second & AllegrexCore.PhysicalMask, third);
            case 0xC5E:
                return Read(first, second & AllegrexCore.PhysicalMask, third);
            case 0xC5F:
                return OpenDirectory(Text(first));
            case 0xC60:
                return ReadSpace(second, request);
            case 0xC6F:
                return FilterNames(first, second, request);
            case 0xC62:
                return Seek(first, (long)(second | ((ulong)_ram.Read32(request + 0x1C) << 32)), third);
            case 0xC64:
                return _openDirectories.Remove(first) ? 0 : InvalidArgument;
            case 0xC65:
                return ReadDirectory(first, second & AllegrexCore.PhysicalMask);
            case 0xC66:
                return Directories.Add(Text(first)) ? 0 : unchecked((int)0x80010011);
            case 0xC67:
                return Open(Text(first), second);
            case 0xC69:
                return GetStatus(Text(first), second & AllegrexCore.PhysicalMask);
            case 0xC6A:
                return Write(first, second & AllegrexCore.PhysicalMask, third);
            case 0xC6B:
                return _open.Remove(first) ? 0 : InvalidArgument;
            case 0xC6C:
                return Files.Remove(Text(first)) ? 0 : NotFound;
            case 0xC68:
                return Rename(Text(first), Text(second));
            default:
                return 0xFF;
        }
    }

    private string Text(uint address)
    {
        StringBuilder text = new();
        for (uint i = address & AllegrexCore.PhysicalMask; _ram.Read8(i) != 0; i++)
        {
            text.Append((char)_ram.Read8(i));
        }

        return text.ToString();
    }

    private long Open(string path, uint flags)
    {
        if ((flags & 0x200) != 0)
        {
            Files.TryAdd(path, []);
        }

        if (!Files.ContainsKey(path))
        {
            return NotFound;
        }

        _open[++_lastId] = (path, flags, 0);
        return _lastId;
    }

    /// <summary>The one device command ScePspemu knows: any other stops it.</summary>
    private long ReadSpace(uint command, uint request)
    {
        Assert.Equal((0x02425818u, 0x14u), (command, _ram.Read32(request + 0x38)));
        uint answer = _ram.Read32(request + 0x30) & AllegrexCore.PhysicalMask;
        for (uint i = 0; i < 5; i++)
        {
            _ram.Write32(answer + (i * 4), 0x1000 + i);
        }

        return 0;
    }

    /// <summary>The one file command ScePspemu knows: any other stops it. Only "*" and an ending here.</summary>
    private long FilterNames(uint id, uint command, uint request)
    {
        Assert.Equal((0x02415050u, 4u), (command, _ram.Read32(request + 0x28)));
        string pattern = Text(_ram.Read32(_ram.Read32(request + 0x20) & AllegrexCore.PhysicalMask));
        _openDirectories[id] = new Queue<string>(_openDirectories[id].Where(name => name.EndsWith(pattern[1..], StringComparison.OrdinalIgnoreCase)));
        return 0;
    }

    private long OpenDirectory(string path)
    {
        if (path.StartsWith("flash0:", StringComparison.Ordinal) && !path.EndsWith('/'))
        {
            return NotFound;
        }

        string name = path.Length > 1 ? path.TrimEnd('/') : path;
        if (!Directories.Contains(name))
        {
            return NotFound;
        }

        string prefix = name.TrimEnd('/') + "/";
        _openDirectories[++_lastId] = new Queue<string>(Files.Keys.Where(file => file.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).Select(file => file[prefix.Length..]));
        return _lastId;
    }

    private long Read(uint id, uint address, uint size)
    {
        (string path, uint flags, long position) = _open[id];
        ReadOnlySpan<byte> rest = Files[path].AsSpan((int)Math.Min(position, Files[path].Length));
        rest = rest[..(int)Math.Min(size, rest.Length)];
        for (int i = 0; i < rest.Length; i++)
        {
            _ram.Write8(address + (uint)i, rest[i]);
        }

        _open[id] = (path, flags, position + rest.Length);
        return rest.Length;
    }

    private long Write(uint id, uint address, uint size)
    {
        (string path, uint flags, long position) = _open[id];
        byte[] content = Files[path];
        Array.Resize(ref content, (int)Math.Max(content.Length, position + size));
        for (uint i = 0; i < size; i++)
        {
            content[position + i] = _ram.Read8(address + i);
        }

        Files[path] = content;
        _open[id] = (path, flags, position + size);
        return size;
    }

    private long Seek(uint id, long offset, uint origin)
    {
        (string path, uint flags, long position) = _open[id];
        long start = origin switch
        {
            0 => 0,
            1 => position,
            _ => Files[path].Length,
        };
        if (start + offset < 0)
        {
            return InvalidArgument;
        }

        _open[id] = (path, flags, start + offset);
        return start + offset;
    }

    private long Rename(string path, string newPath)
    {
        // the new name goes in the old one's directory
        string renamed = path[..(path.LastIndexOf('/') + 1)] + newPath[(newPath.LastIndexOf('/') + 1)..];
        if (!Files.TryGetValue(path, out byte[]? content))
        {
            return NotFound;
        }

        if (!Files.TryAdd(renamed, content))
        {
            return unchecked((int)0x80010011);
        }

        Files.Remove(path);
        return 0;
    }

    private long GetStatus(string path, uint status)
    {
        if (!Files.TryGetValue(path, out byte[]? content) && !Directories.Contains(path))
        {
            return NotFound;
        }

        byte[] bytes = new byte[0x58];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, content != null ? 0x21FFu : 0x11FFu);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), content != null ? 0x20u : 0x10u);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(8), content?.Length ?? 0);
        for (int i = 0; i < bytes.Length; i++)
        {
            _ram.Write8(status + (uint)i, bytes[i]);
        }

        return 0;
    }

    private long ChangeStatus(string path, uint status, uint fields)
    {
        if (!Files.ContainsKey(path))
        {
            return NotFound;
        }

        ChangedStatuses.Add((path, [.. Enumerable.Range(0, 0x58).Select(i => _ram.Read8(status + (uint)i))], fields));
        return 0;
    }

    private long ReadDirectory(uint id, uint entry)
    {
        if (!_openDirectories[id].TryDequeue(out string? name))
        {
            return 0;
        }

        _ram.Write32(entry, 0x21FF);
        _ram.Write32(entry + 4, 0x20);
        for (int i = 0; i <= name.Length; i++)
        {
            _ram.Write8(entry + 0x58 + (uint)i, i < name.Length ? (byte)name[i] : (byte)0);
        }

        return 1;
    }
}
