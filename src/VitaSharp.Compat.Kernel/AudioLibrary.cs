namespace VitaSharp.Core.Compat.Kernel;

/// <summary>sceAudio: the output. Answers as pspautotests' audio tests recorded on a PSP; the rest of the contract from uOFW's
/// audio driver and PPSSPP (studied for behaviour only).</summary>
internal static class AudioLibrary
{
    private const string Name = "sceAudio";
    private const uint Stereo = 0;
    private const uint Mono = 0x10;
    private const int LoudestVolume = 0xFFFF;
    private const uint LoudestSourceVolume = 0xFFFFF;
    private const uint FrameStep = 64;
    private const uint MostFrames = 0xFFC0;
    private const int FewestSourceFrames = 17;
    private const int MostSourceFrames = 4111;

    /// <summary>The kits before it know no drained channel: what it had left keeps it busy.</summary>
    private const uint DrainSdk = 0x02000000;

    public static void Register(CompatLinker linker)
    {
        linker.AddHandler(Name, "sceAudioChReserve", Reserve);
        linker.AddHandler(Name, "sceAudioChRelease", kernel => WithChannel(kernel, Release));
        linker.AddHandler(Name, "sceAudioOutput", kernel => Output(kernel, panned: false, waits: false));
        linker.AddHandler(Name, "sceAudioOutputBlocking", kernel => Output(kernel, panned: false, waits: true));
        linker.AddHandler(Name, "sceAudioOutputPanned", kernel => Output(kernel, panned: true, waits: false));
        linker.AddHandler(Name, "sceAudioOutputPannedBlocking", kernel => Output(kernel, panned: true, waits: true));
        linker.AddHandler(Name, "sceAudioSetChannelDataLen", kernel => WithChannel(kernel, SetLength));
        linker.AddHandler(Name, "sceAudioChangeChannelConfig", kernel => WithChannel(kernel, ChangeFormat));
        linker.AddHandler(Name, "sceAudioChangeChannelVolume", ChangeVolume);
        linker.AddHandler(Name, "sceAudioGetChannelRestLen", kernel => WithChannel(kernel, static (owner, channel) => channel.Rest + WaitingFrames(owner, channel)));
        linker.AddHandler(Name, "sceAudioGetChannelRestLength", kernel => WithChannel(kernel, static (owner, channel) => (channel.Buffer == 0 ? 0 : channel.Rest) + WaitingFrames(owner, channel)));
        linker.AddHandler(Name, "sceAudioOutput2Reserve", kernel => ReserveSource(kernel, CompatKernel.SoundRate));
        linker.AddHandler(Name, "sceAudioOutput2Release", ReleaseSource);
        linker.AddHandler(Name, "sceAudioOutput2OutputBlocking", OutputSource);
        linker.AddHandler(Name, "sceAudioOutput2ChangeLength", ChangeSourceLength);
        linker.AddHandler(Name, "sceAudioOutput2GetRestSample", GetSourceRest);
        linker.AddHandler(Name, "sceAudioSRCChReserve", ReserveSourceWithRate);
        linker.AddHandler(Name, "sceAudioSRCChRelease", ReleaseSource);
        linker.AddHandler(Name, "sceAudioSRCOutputBlocking", OutputSource);
    }

    /// <summary>The calls that name a channel first.</summary>
    private static uint WithChannel(CompatKernel kernel, Func<CompatKernel, CompatSoundChannel, uint> function)
    {
        CompatSoundChannel? channel = kernel.FindSoundChannel(kernel.Argument(0));
        return channel == null ? CompatKernelError.SoundInvalidChannel : function(kernel, channel);
    }

    private static bool IsLength(uint frames)
    {
        return frames is > 0 and <= MostFrames && frames % FrameStep == 0;
    }

    private static uint WaitingFrames(CompatKernel kernel, CompatSoundChannel channel)
    {
        return kernel.HasSoundWaiter(channel) ? channel.Frames : 0;
    }

    /// <summary>The kernel's memory is not a title's to play.</summary>
    private static bool IsTitleBuffer(uint address, uint size)
    {
        return (int)(address | (address + size)) >= 0;
    }

    /// <summary>(channel, or a negative number for a free one; frames, format)</summary>
    private static uint Reserve(CompatKernel kernel)
    {
        uint number = kernel.Argument(0);
        CompatSoundChannel? channel;
        if ((int)number < 0)
        {
            channel = kernel.FindFreeSoundChannel();
            if (channel == null)
            {
                return CompatKernelError.SoundNoChannel;
            }
        }
        else
        {
            channel = kernel.FindSoundChannel(number);
            if (channel is not { Frames: 0 })
            {
                return CompatKernelError.SoundInvalidChannel;
            }
        }

        uint frames = kernel.Argument(1);
        uint format = kernel.Argument(2);
        if (!IsLength(frames))
        {
            return CompatKernelError.SoundInvalidSize;
        }

        if (format is not Stereo and not Mono)
        {
            return CompatKernelError.SoundInvalidFormat;
        }

        channel.IsMono = format == Mono;
        channel.Frames = frames;
        channel.Left = 0;
        channel.Right = 0;
        return (uint)channel.Number;
    }

    /// <summary>What plays goes on to its end.</summary>
    private static uint Release(CompatKernel kernel, CompatSoundChannel channel)
    {
        if (channel.Frames == 0)
        {
            return CompatKernelError.SoundNotReserved;
        }

        if (kernel.HasSoundWaiter(channel))
        {
            return CompatKernelError.SoundBusy;
        }

        channel.Frames = 0;
        return CompatKernelError.Ok;
    }

    /// <summary>(channel, volume, buffer), or (channel, left, right, buffer). A negative volume leaves the channel's, but not in
    /// the panned call that waits.</summary>
    private static uint Output(CompatKernel kernel, bool panned, bool waits)
    {
        uint left = kernel.Argument(1);
        uint right = panned ? kernel.Argument(2) : left;
        uint buffer = kernel.Argument(panned ? 3 : 2);
        bool negative = (int)(left | right) < 0;
        if ((int)left > LoudestVolume || (int)right > LoudestVolume || (panned && waits && negative))
        {
            return CompatKernelError.SoundInvalidVolume;
        }

        CompatSoundChannel? channel = kernel.FindSoundChannel(kernel.Argument(0));
        if (channel == null)
        {
            return CompatKernelError.SoundInvalidChannel;
        }

        return IsTitleBuffer(buffer, channel.Frames * CompatSoundChannel.StereoFrameSize)
            ? kernel.PlaySound(channel, left, right, buffer, waits)
            : CompatKernelError.SoundPrivilegeRequired;
    }

    /// <summary>(channel, frames)</summary>
    private static uint SetLength(CompatKernel kernel, CompatSoundChannel channel)
    {
        uint frames = kernel.Argument(1);
        if (!IsLength(frames))
        {
            return CompatKernelError.SoundInvalidSize;
        }

        if (kernel.HasSoundWaiter(channel))
        {
            return CompatKernelError.SoundBusy;
        }

        if (channel.Frames == 0)
        {
            return CompatKernelError.SoundNotInitialized;
        }

        channel.Frames = frames;
        return CompatKernelError.Ok;
    }

    /// <summary>(channel, format)</summary>
    private static uint ChangeFormat(CompatKernel kernel, CompatSoundChannel channel)
    {
        bool plays = channel.Rest != 0 && (channel.Buffer != 0 || kernel.CompiledSdkVersion < DrainSdk);
        if (plays || kernel.HasSoundWaiter(channel))
        {
            return CompatKernelError.SoundBusy;
        }

        if (channel.Frames == 0)
        {
            return CompatKernelError.SoundNotReserved;
        }

        uint format = kernel.Argument(1);
        if (format is not Stereo and not Mono)
        {
            return CompatKernelError.SoundInvalidFormat;
        }

        channel.IsMono = format == Mono;
        return CompatKernelError.Ok;
    }

    /// <summary>(channel, left, right); a negative one stays.</summary>
    private static uint ChangeVolume(CompatKernel kernel)
    {
        int left = (int)kernel.Argument(1);
        int right = (int)kernel.Argument(2);
        if (left > LoudestVolume || right > LoudestVolume)
        {
            return CompatKernelError.SoundInvalidVolume;
        }

        CompatSoundChannel? channel = kernel.FindSoundChannel(kernel.Argument(0));
        if (channel == null)
        {
            return CompatKernelError.SoundInvalidChannel;
        }

        channel.Left = left >= 0 ? (uint)left : channel.Left;
        channel.Right = right >= 0 ? (uint)right : channel.Right;
        return CompatKernelError.Ok;
    }

    /// <summary>(frames, rate or 0, sides: only 2)</summary>
    private static uint ReserveSourceWithRate(CompatKernel kernel)
    {
        uint sides = kernel.Argument(2);
        if (sides != 2)
        {
            return sides == 4 ? CompatKernelError.NotImplemented : CompatKernelError.InvalidSize;
        }

        return ReserveSource(kernel, kernel.Argument(1) == 0 ? CompatKernel.SoundRate : kernel.Argument(1));
    }

    private static uint ReserveSource(CompatKernel kernel, uint rate)
    {
        // the driver counts both sides in 32 bits
        uint frames = kernel.Argument(0);
        if ((int)(frames * 2) / 2 is < FewestSourceFrames or > MostSourceFrames)
        {
            return CompatKernelError.InvalidSize;
        }

        if (rate is not (8000 or 11025 or 12000 or 16000 or 22050 or 24000 or 32000 or CompatKernel.SoundRate or 48000))
        {
            return CompatKernelError.SoundInvalidRate;
        }

        if (kernel.SourceRate != 0)
        {
            return CompatKernelError.SoundSourceBusy;
        }

        kernel.ReserveSource((ushort)frames, rate);
        return CompatKernelError.Ok;
    }

    private static uint ReleaseSource(CompatKernel kernel)
    {
        if (kernel.SourceRate == 0)
        {
            return CompatKernelError.SoundNotReserved;
        }

        if (kernel.SourceBuffers != 0)
        {
            return CompatKernelError.SoundSourceBusy;
        }

        kernel.ReserveSource(0, 0);
        return CompatKernelError.Ok;
    }

    /// <summary>(volume, buffer)</summary>
    private static uint OutputSource(CompatKernel kernel)
    {
        if (kernel.Argument(0) > LoudestSourceVolume)
        {
            return CompatKernelError.SoundInvalidVolume;
        }

        if (!IsTitleBuffer(kernel.Argument(1), kernel.SourceFrames * CompatSoundChannel.StereoFrameSize))
        {
            return CompatKernelError.SoundPrivilegeRequired;
        }

        return kernel.SourceRate == 0 ? CompatKernelError.SoundNotReserved : kernel.PlaySource(kernel.Argument(0), kernel.Argument(1));
    }

    /// <summary>(frames)</summary>
    private static uint ChangeSourceLength(CompatKernel kernel)
    {
        uint frames = kernel.Argument(0);
        if (frames is < FewestSourceFrames or > MostSourceFrames)
        {
            return CompatKernelError.SoundInvalidSize;
        }

        if (kernel.SourceRate == 0)
        {
            return CompatKernelError.SoundNotReserved;
        }

        kernel.SourceFrames = frames;
        return CompatKernelError.Ok;
    }

    /// <summary>Whole buffers, in the frames they have now.</summary>
    private static uint GetSourceRest(CompatKernel kernel)
    {
        return kernel.SourceRate == 0 ? CompatKernelError.SoundNotReserved : (uint)kernel.SourceBuffers * kernel.SourceFrames;
    }
}
