using System.Runtime.InteropServices;
using VitaSharp.Core.Compat.Kernel;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Host;
using VitaSharp.Core.Memory;
using static VitaSharp.Tests.AllegrexAsm;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>A title on the reimplemented kernel plays a tone: it reaches the Vita's sound output.</summary>
public sealed partial class PspKernelSourceTests
{
    /// <summary>A sound device that keeps what it is given.</summary>
    private sealed class KeepingAudio : IAudioBackend, IAudioStream
    {
        public List<short> Samples { get; } = [];

        public float Volume { get; set; } = 1;

        public int PendingSamples => 0;

        public IAudioStream OpenStream(int sampleRate, int channels, int grainSamples)
        {
            Assert.Equal((44100, 2, 64), (sampleRate, channels, grainSamples));
            return this;
        }

        public void Submit(ReadOnlySpan<short> interleaved)
        {
            Samples.AddRange(interleaved);
        }

        public void Dispose()
        {
        }
    }

    /// <summary>ScePspemu's audio threads, as here: a request on channel 5 and slot 1, its block to the port it opened (its own
    /// arguments), the answer, the interrupt for the next block.</summary>
    [Fact]
    public void ATitlesToneReachesTheSoundOutput()
    {
        const int Blocks = 4;
        short[] tone = [.. Enumerable.Range(0, Blocks * 64).SelectMany(frame => new[] { (short)(8000 * Math.Sin(frame * Math.Tau / 64)), (short)(frame * 10) })];
        CompatPrxBuilder program = new CompatPrxBuilder("tone").Set(A0, 0).Set(A1, Blocks * 64).Set(A2, 0).Call("sceAudio", "sceAudioChReserve");
        program.Set(A0, 0).Set(A1, 0x8000).Address(A2, "tone").Call("sceAudio", "sceAudioOutputBlocking").Call("ThreadManForUser", "sceKernelSleepThread");
        program.Data("tone", MemoryMarshal.AsBytes<short>(tone).ToArray());
        using KeepingAudio device = new();
        IAudioBackend? before = _harness.Emu.Host.Audio;
        _harness.Emu.Host.Audio = device;
        try
        {
            _harness.OnGuest(_ =>
            {
                Audio audio = _harness.Module<Audio>();
                int port = Call(audio, "sceAudioOutOpenPort", 1, 64, 44100, 1);
                uint window = StartTitle(program.Build());
                uint info = _harness.Alloc(8);
                for (int i = 0; i < Blocks; i++)
                {
                    uint request = window + (((uint)Call(Compat, "sceCompatWaitAndGetRequest", 5u, 1u) << 1) & 0x3FFFFFF);
                    Assert.Equal(0x3DFu, GuestMemory.R32(request));
                    Assert.Equal(64, Call(audio, "sceAudioOutOutput", port, window + (GuestMemory.R32(request + 0x10) & 0x3FFFFFF)));
                    Assert.Equal(0, Call(Compat, "sceCompatWaitIntr", 1u));
                    GuestMemory.W32(info, GuestMemory.R32(request + 4));
                    GuestMemory.W32(info + 4, GuestMemory.R32(request + 8));
                    Assert.Equal(0, Call(Compat, "sceCompatReturnValueEx", 1u, info, 0ul));
                    Assert.Equal(0, Call(Compat, "sceCompatInterrupt", 1));
                }

                // the last block's interrupt finds nothing more to play
                CompatKernel kernel = Compat.ReimplementedKernel!;
                Assert.True(Compat.Runner!.WaitUntil(() => kernel.State == CompatKernelState.Idle, 5_000_000, () => false), $"{kernel.State} {kernel.Failure}");
                Assert.Equal(0, Call(audio, "sceAudioOutReleasePort", port));
                Assert.Equal(0, Call(Compat, "sceCompatStop"));
            });
        }
        finally
        {
            _harness.Emu.Host.Audio = before;
        }

        Assert.Equal(tone, device.Samples);
    }
}
