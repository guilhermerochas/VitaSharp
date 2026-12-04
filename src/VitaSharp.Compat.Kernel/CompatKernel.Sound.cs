using System.Buffers.Binary;
using System.Globalization;

namespace VitaSharp.Core.Compat.Kernel;

/// <summary>One of the mixer's channels.</summary>
internal sealed class CompatSoundChannel(int number)
{
    /// <summary>The bytes of a frame with both sides.</summary>
    public const uint StereoFrameSize = 4;

    public int Number => number;

    /// <summary>The frames of each buffer; 0: the channel is not reserved.</summary>
    public uint Frames { get; set; }

    public bool IsMono { get; set; }

    /// <summary>The volumes, 0x8000 the buffer's own.</summary>
    public uint Left { get; set; }

    public uint Right { get; set; }

    /// <summary>What is still to play; 0: nothing.</summary>
    public uint Buffer { get; set; }

    /// <summary>The frames still to play. A buffer of 0 has them too, without playing.</summary>
    public uint Rest { get; set; }

    public void Transfer(CompatStateStream stream)
    {
        Frames = stream.Value(Frames);
        IsMono = stream.Value(IsMono);
        Left = stream.Value(Left);
        Right = stream.Value(Right);
        Buffer = stream.Value(Buffer);
        Rest = stream.Value(Rest);
    }

    public uint FrameSize => IsMono ? StereoFrameSize / 2 : StereoFrameSize;
}

/// <summary>A buffer for the channel with a sampling rate of its own.</summary>
internal readonly record struct CompatSoundBuffer(uint Address, uint Frames, uint Volume);

/// <summary>
/// The compat kernel's sound: eight channels mixed into blocks of 64 frames at 44100 Hz, and one more channel with its own
/// rate. ScePspemu's audio server plays both; its virtual interrupts say when it takes the next ones, so the title goes at the
/// pace of the Vita's output. Without ScePspemu the kernel's own time does.
/// </summary>
public sealed partial class CompatKernel
{
    internal const int SoundChannelCount = 8;
    internal const uint SoundRate = 44100;

    private const uint BlockFrames = 64;
    private const uint BlockSize = BlockFrames * CompatSoundChannel.StereoFrameSize;

    /// <summary>A volume of 1 is 0x8000: the bits each product loses before the sum, and the sum after it.</summary>
    private const int ProductShift = 7;
    private const int SumShift = 8;

    /// <summary>What a thread waits for that waits for the channel with its own rate; the others have their numbers.</summary>
    private const int SourceWait = SoundChannelCount;

    /// <summary>ScePspemu's audio server: its channel, which takes slot 1, its two commands and its two interrupts.</summary>
    private const uint SoundServer = 5;
    private const int SoundSlot = 1;
    private const uint PlayBlockCommand = 0x3DF;
    private const uint PlaySourceCommand = 0x3E4;
    private const int BlockInterrupt = 1;
    private const int SourceInterrupt = 2;

    /// <summary>The two requests and the mixed block, below the other calls' memory.</summary>
    private const uint BlockRequest = FirstHostArea - 0x1000;
    private const uint SourceRequest = BlockRequest + 0x80;
    private const uint MixedBlock = BlockRequest + 0x100;

    private readonly CompatSoundChannel[] _soundChannels = [.. Enumerable.Range(0, SoundChannelCount).Select(number => new CompatSoundChannel(number))];
    private readonly Queue<uint> _unpostedSound = [];
    private bool _soundSlotFull;

    /// <summary>The mixer makes blocks; it stops at the first one nothing is in.</summary>
    private bool _mixing;
    private long _mixStartUs;
    private long _mixedBlocks;
    private long _nextBlockUs = long.MaxValue;

    private CompatSoundBuffer _nextSource;
    private int _sourceBuffers;
    private long _sourceEndUs = long.MaxValue;

    /// <summary>The frames of each buffer of the channel with its own rate, and the rate; 0: not reserved.</summary>
    internal uint SourceFrames { get; set; }

    internal uint SourceRate { get; private set; }

    /// <summary>Its buffers that did not end yet: one plays and one may wait.</summary>
    internal int SourceBuffers => _sourceBuffers;

    /// <summary>The mixer's clock and the other channel's without ScePspemu.</summary>
    private long NextSoundUs => Math.Min(_nextBlockUs, _sourceEndUs);

    /// <summary>ScePspemu will say when it goes on.</summary>
    private bool HostPlaysSound => _hostState == CompatHostState.Running && (_mixing || _sourceBuffers != 0);

    internal CompatSoundChannel? FindSoundChannel(uint number)
    {
        return number < SoundChannelCount ? _soundChannels[number] : null;
    }

    /// <summary>The free channel a title gets that names none; one that still plays is not free.</summary>
    internal CompatSoundChannel? FindFreeSoundChannel()
    {
        return Array.FindLast(_soundChannels, channel => channel is { Frames: 0, Buffer: 0 });
    }

    /// <summary>A thread waits for the channel's buffer to end.</summary>
    internal bool HasSoundWaiter(CompatSoundChannel channel)
    {
        return FindSoundWaiter(channel.Number) != null;
    }

    /// <summary>Gives a channel its next buffer (0: none, the channel only becomes free); a negative volume stays as it was.
    /// With <paramref name="waits"/> the running thread waits until the one before ended, if no other does.</summary>
    internal uint PlaySound(CompatSoundChannel channel, uint left, uint right, uint buffer, bool waits)
    {
        if (channel.Frames == 0)
        {
            return CompatKernelError.SoundNotInitialized;
        }

        if (channel.Buffer == 0)
        {
            SetBuffer(channel, left, right, buffer);
            return channel.Frames;
        }

        if (!waits || HasSoundWaiter(channel))
        {
            return CompatKernelError.SoundBusy;
        }

        Wait(CompatWaitKind.Sound, channel.Number, null);
        CompatWait wait = _current!.Wait;
        wait.Value = left;
        wait.Mode = right;
        wait.BufferAddress = buffer;
        return CompatKernelError.Ok;
    }

    internal void ReserveSource(uint frames, uint rate)
    {
        SourceFrames = frames;
        SourceRate = rate;
    }

    /// <summary>The next buffer of the channel with its own rate; the running thread waits until the one before ended, with
    /// a buffer of 0 for nothing else.</summary>
    internal uint PlaySource(uint volume, uint buffer)
    {
        if (_sourceBuffers == 2)
        {
            return CompatKernelError.SoundBusy;
        }

        bool waits = _sourceBuffers != 0;
        uint result = buffer == 0 ? 0 : SourceFrames;
        if (buffer != 0)
        {
            _nextSource = new CompatSoundBuffer(buffer, SourceFrames, volume);
            _sourceBuffers++;
            if (!waits)
            {
                StartSource(TimeUs);
                _core.Stop();
            }
        }

        if (waits)
        {
            Wait(CompatWaitKind.Sound, SourceWait, null);
            _current!.Wait.Value = result;
        }

        return result;
    }

    private CompatThread? FindSoundWaiter(int number)
    {
        foreach (CompatThread thread in _threads.Values)
        {
            if (thread.Status == CompatThreadStatus.Waiting && thread.Wait.Kind == CompatWaitKind.Sound && thread.Wait.Uid == number)
            {
                return thread;
            }
        }

        return null;
    }

    private void SetBuffer(CompatSoundChannel channel, uint left, uint right, uint buffer)
    {
        channel.Left = (int)left >= 0 ? left : channel.Left;
        channel.Right = (int)right >= 0 ? right : channel.Right;
        channel.Rest = channel.Frames;
        channel.Buffer = buffer;
        if (buffer != 0 && !_mixing)
        {
            // the first block is taken at once
            _mixing = true;
            _mixStartUs = TimeUs;
            _mixedBlocks = 0;
            MixBlock();

            // the core's run was cut for the events known before this one
            _core.Stop();
        }
    }

    /// <summary>Without ScePspemu: what ended by now.</summary>
    private void CheckSoundClock()
    {
        long now = TimeUs;
        while (_nextBlockUs <= now)
        {
            MixBlock();
        }

        while (_sourceEndUs <= now)
        {
            EndSource(_sourceEndUs);
        }
    }

    /// <summary>The next 64 frames of every channel go to the output; whoever waited for a buffer that ended goes on.</summary>
    private void MixBlock()
    {
        Span<int> sums = stackalloc int[(int)BlockFrames * 2];
        sums.Clear();
        bool plays = false;
        foreach (CompatSoundChannel channel in _soundChannels)
        {
            if (channel.Buffer != 0)
            {
                plays = true;
                AddFrames(channel, sums);
            }
        }

        if (!plays)
        {
            _mixing = false;
            _nextBlockUs = long.MaxValue;
            return;
        }

        _mixedBlocks++;
        if (_hostState == CompatHostState.Running)
        {
            PostBlock(sums);
        }
        else
        {
            _nextBlockUs = _mixStartUs + (_mixedBlocks * BlockFrames * 1_000_000 / SoundRate);
        }

        foreach (CompatSoundChannel channel in _soundChannels)
        {
            if (channel.Buffer == 0 && FindSoundWaiter(channel.Number) is { } waiting)
            {
                SetBuffer(channel, waiting.Wait.Value, waiting.Wait.Mode, waiting.Wait.BufferAddress);
                Wake(waiting, channel.Frames);
            }
        }
    }

    private void AddFrames(CompatSoundChannel channel, Span<int> sums)
    {
        uint frames = Math.Min(channel.Rest, BlockFrames);
        Span<byte> bytes = stackalloc byte[(int)BlockSize];
        bytes = bytes[..(int)(frames * channel.FrameSize)];
        Memory.Read(channel.Buffer, bytes);
        for (int i = 0; i < frames; i++)
        {
            ReadOnlySpan<byte> frame = bytes[(i * (int)channel.FrameSize)..];
            int left = BinaryPrimitives.ReadInt16LittleEndian(frame);
            int right = channel.IsMono ? left : BinaryPrimitives.ReadInt16LittleEndian(frame[2..]);
            sums[i * 2] += (left * (int)channel.Left) >> ProductShift;
            sums[(i * 2) + 1] += (right * (int)channel.Right) >> ProductShift;
        }

        channel.Rest -= frames;
        channel.Buffer = channel.Rest == 0 ? 0 : channel.Buffer + (uint)bytes.Length;
    }

    private void PostBlock(ReadOnlySpan<int> sums)
    {
        Span<byte> block = stackalloc byte[(int)BlockSize];
        for (int i = 0; i < sums.Length; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(block[(i * 2)..], (short)Math.Clamp(sums[i] >> SumShift, short.MinValue, short.MaxValue));
        }

        Memory.Write(MixedBlock, block);
        Memory.Write64(BlockRequest + 0x10, MixedBlock);
        PostSound(BlockRequest, PlayBlockCommand);
    }

    private void StartSource(long timeUs)
    {
        if (_hostState == CompatHostState.Running)
        {
            Memory.Write64(SourceRequest + 0x10, _nextSource.Address);
            Memory.Write64(SourceRequest + 0x18, _nextSource.Frames);
            Memory.Write64(SourceRequest + 0x20, _nextSource.Volume);
            Memory.Write64(SourceRequest + 0x28, SourceRate);
            PostSound(SourceRequest, PlaySourceCommand);
        }
        else
        {
            _sourceEndUs = timeUs + (_nextSource.Frames * 1_000_000L / SourceRate);
        }
    }

    /// <summary>A buffer ended: the one that waits is next, and the threads go on.</summary>
    private void EndSource(long timeUs)
    {
        _sourceEndUs = long.MaxValue;
        if (_sourceBuffers == 0)
        {
            return;
        }

        _sourceBuffers--;
        if (_sourceBuffers != 0)
        {
            StartSource(timeUs);
        }

        while (FindSoundWaiter(SourceWait) is { } waiting)
        {
            Wake(waiting, waiting.Wait.Value);
        }
    }

    /// <summary>The audio server took the block before, or the other channel's buffer.</summary>
    private void TakeSoundInterrupt(int line)
    {
        if (line == BlockInterrupt && _mixing)
        {
            MixBlock();
        }
        else if (line == SourceInterrupt)
        {
            EndSource(TimeUs);
        }
    }

    private void PostSound(uint request, uint command)
    {
        Memory.Write32(request, command);
        _unpostedSound.Enqueue(request);
        SendSound();
    }

    /// <summary>The next request goes to the audio server, once SceCompat took the one before.</summary>
    private void SendSound()
    {
        if (_soundSlotFull || !_unpostedSound.TryDequeue(out uint request))
        {
            return;
        }

        _soundSlotFull = true;
        Memory.Write32(CommandEntry + (SoundSlot * 8), SoundServer << 16);
        Memory.Write32(CommandEntry + (SoundSlot * 8) + 4, request);
        RingHost(CommandBell << SoundSlot);
    }

    /// <summary>The F8's lines: the mixer, the channels in use and who waits for them.</summary>
    private void AddSoundLines(List<string> lines)
    {
        CultureInfo invariant = CultureInfo.InvariantCulture;
        lock (_tablesLock)
        {
            lines.Add(string.Create(invariant, $"compat kernel: sound: mixer {(_mixing ? "running" : "stopped")}, blocks {_mixedBlocks} since {_mixStartUs} us of {TimeUs} us"));
            foreach (CompatSoundChannel channel in _soundChannels)
            {
                if (channel.Frames != 0 || channel.Buffer != 0)
                {
                    lines.Add(string.Create(invariant, $"compat kernel: sound channel {channel.Number}: {(channel.Frames == 0 ? "released" : "reserved")}, {(channel.IsMono ? "mono" : "stereo")}, {channel.Frames} frames, volume 0x{channel.Left:X} 0x{channel.Right:X}, left {(channel.Buffer == 0 ? 0 : channel.Rest)}, waiting {FindSoundWaiter(channel.Number)?.Name ?? "none"}"));
                }
            }

            if (SourceRate != 0)
            {
                lines.Add(string.Create(invariant, $"compat kernel: sound channel SRC: stereo, {SourceFrames} frames at {SourceRate} Hz, buffers {_sourceBuffers}, waiting {FindSoundWaiter(SourceWait)?.Name ?? "none"}"));
            }
        }
    }
}
