using VitaSharp.Core.Util;
using System.Diagnostics;
using VitaSharp.Core.Host;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;

namespace VitaSharp.Core.Hle.Modules;

/// <summary>SceAudioOut: ports feed host audio streams; Output() blocks to pace the guest like the real hardware.</summary>
public sealed partial class Audio : HleModule
{
    const int ERR_INVALID_PORT = unchecked((int)0x80260003), ERR_INVALID_POINTER = unchecked((int)0x80260004),
        ERR_PORT_FULL = unchecked((int)0x80260005), ERR_INVALID_SIZE = unchecked((int)0x80260006), ERR_INVALID_FORMAT = unchecked((int)0x80260007),
        ERR_INVALID_SAMPLE_FREQ = unchecked((int)0x80260008), ERR_INVALID_PORT_TYPE = unchecked((int)0x8026000A), ERR_INVALID_CONF_TYPE = unchecked((int)0x8026000C);

    sealed class Port
    {
        public int Type, Grain, Freq, Channels;
        public IAudioStream? Stream;
        public AudioDiagnostics.PortStats? Stats;
        public float[] Volume = [1, 1];
        public double NextDeadline, LastOutput;
        public short[] Buffer = [];
        public AudioDump.Writer? Dump;
        /// <summary>The dump writer's name and the <see cref="AudioDump.Generation"/> it was opened for: a dump started
        /// or stopped while the port is open (developer capture) reopens or closes it at the next grain.</summary>
        public string DumpName = "";
        public int DumpGen;
        /// <summary>Held by the call that uses the port, also while its output waits (<see cref="PortTurn"/>).</summary>
        public readonly object Lock = new();
        /// <summary>The host stream is asked or replaced under it; nothing waits for guest time holding it.</summary>
        public readonly object StreamLock = new();
    }

    /// <summary>
    /// A port's lock, held by one call at a time. The holder sleeps and takes a core back inside it (an output, a microphone
    /// grain), so a thread that finds it taken waits without its own core: the holder may need that one.
    /// </summary>
    readonly ref struct PortTurn
    {
        static readonly Func<string> s_waiting = () => "waiting for another thread's call on the audio port";

        readonly object _sync;

        public PortTurn(object sync)
        {
            _sync = sync;
            if (!Monitor.TryEnter(sync))
            {
                Wait(sync);
            }
        }

        static void Wait(object sync)
        {
            GuestThread? self = GuestThread.Current;
            Func<string>? previous = self?.HostActivity;
            if (self != null)
            {
                self.HostActivity = s_waiting; // F8 thread list
            }

            using (Scheduler.Block())
            {
                Monitor.Enter(sync);
            }

            if (self != null)
            {
                self.HostActivity = previous;
            }
        }

        public void Dispose()
        {
            Monitor.Exit(_sync);
        }
    }

    readonly Dictionary<int, Port> _ports = new();

    /// <summary>SCE_AUDIO_OUT_PORT_TYPE_VOICE.</summary>
    const int VoicePortType = 2;

    /// <summary>Port handles are positive, as on the hardware and in Vita3K (next_port_id starts at 1): Wwise
    /// (Silent Hill: Book of Memories) treats a handle &lt;= 0 as a failed open and never starts its sound engine.
    /// Normal ports use 1..8; the extended MAIN port (sceAudioOutOpenExtPort) is the ninth handle.</summary>
    const int FirstPortId = 1, MaxPorts = 8, ExtPortId = FirstPortId + MaxPorts;

    /// <summary>Opens the host stream of a port (null without a host audio device). A host that cannot open one (no
    /// device, a driver error) leaves the port silent, as before, but the reason goes to the log (and so to the F8
    /// capture) instead of being swallowed: a game with no sound then shows why. A module without an emulator (unit
    /// tests) has no backend: the old bare catch hid the NullReferenceException of that case.</summary>
    internal static IAudioStream? OpenHostStream(IAudioBackend? backend, int sampleRate, int channels, int grainSamples, string what)
    {
        if (backend == null)
        {
            return null;
        }

        try
        {
            return backend.OpenStream(sampleRate, channels, grainSamples);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Log.Warn($"[audio] {what}: the host stream ({sampleRate} Hz, {channels} ch, grain {grainSamples}) did not open, the output is silent: {e.GetType().Name}: {e.Message}");
            return null;
        }
    }

    [Hle(Cost = HleCost.SchedulerWait)]
    int sceAudioOutOpenPort(int type, int len, int freq, int mode)
    {
        if (type is < 0 or > 2) return ERR_INVALID_PORT_TYPE;
        if (type == 0 && freq != 48000)
        {
            // the game gets no port: whatever it outputs next is lost (silent stream)
            Log.WarnOnce($"aout-freq-{freq}", $"Audio: sceAudioOutOpenPort(MAIN, {len}, {freq} Hz) rejected: MAIN ports are 48000 Hz only (the stream that wanted it stays silent)");
            return ERR_INVALID_SAMPLE_FREQ;
        }
        int port = OpenPort(type, len, freq, mode, ext: false);
        if (port > 0 && type == VoicePortType)
        {
            UpdateVoicePort();
        }

        return port;
    }

    /// <summary>The process's extended MAIN port (48 kHz), a ninth port next to the eight normal ones.</summary>
    [Hle(Cost = HleCost.SchedulerWait)]
    int sceAudioOutOpenExtPort(int len, int mode) => OpenPort(0, len, 48000, mode, ext: true);

    int OpenPort(int type, int len, int freq, int mode, bool ext)
    {
        if (len <= 0 || len > 65472 || (len & 63) != 0) return ERR_INVALID_SIZE;
        if (mode is not (0 or 1)) return ERR_INVALID_FORMAT;
        lock (_ports)
        {
            int id;
            if (ext) { if (_ports.ContainsKey(ExtPortId)) return ERR_PORT_FULL; id = ExtPortId; }
            else
            {
                id = -1;
                for (int i = FirstPortId; i < ExtPortId; i++) if (!_ports.ContainsKey(i)) { id = i; break; } // lowest free handle
                if (id < 0) return ERR_PORT_FULL;
            }
            var p = new Port { Type = type, Grain = len, Freq = freq <= 0 ? 48000 : freq, Channels = mode == 0 ? 1 : 2 };
            p.Stream = OpenHostStream(Emu?.Host.Audio, p.Freq, 2, len, $"sceAudioOutOpenPort port {id}");
            p.Stats = AudioDiagnostics.OpenPort($"port {id} {TypeName(type)}{(ext ? " (ext)" : "")}", p.Grain, p.Freq, p.Channels, p.Stream);
            p.Stats.Owner = Emu;
            p.Stats.OwnerThread = GuestThread.Current?.Name ?? "";
            p.Stats.Type = type;
            p.Stats.DumpName = $"port{id}_{TypeName(type)}";
            p.DumpName = $"port{id}_{TypeName(type)}";
            p.Dump = AudioDump.Open(p.DumpName, p.Freq);
            p.DumpGen = AudioDump.Generation;
            _ports[id] = p;
            return id;
        }
    }

    [Hle(Cost = HleCost.SchedulerWait)]
    int sceAudioOutReleasePort(int port)
    {
        Port? p;
        lock (_ports) { if (!_ports.Remove(port, out p)) return ERR_INVALID_PORT; }
        if (p.Type == VoicePortType)
        {
            UpdateVoicePort();
        }

        if (p.Stats != null) AudioDiagnostics.ClosePort(p.Stats);
        p.Stream?.Dispose();
        using (new PortTurn(p.Lock))
        {
            p.Dump?.Dispose();
            p.Dump = null;
        }

        return 0;
    }

    /// <summary>The driver tells SceAppMgr about the voice ports (its open and release callbacks): the application that
    /// talks is chosen again.</summary>
    void UpdateVoicePort()
    {
        bool open;
        lock (_ports)
        {
            open = _ports.Values.Any(p => p.Type == VoicePortType);
        }

        if (Emu != null)
        {
            Emu.HasVoicePort = open;
            Emu.Vita.RouteVoice();
        }
    }

    static string TypeName(int type) => type switch { 0 => "MAIN", 1 => "BGM", 2 => "VOICE", _ => $"type{type}" };

    Port? Get(int port) { lock (_ports) return _ports.GetValueOrDefault(port); }

    /// <summary>Whether a grain of <paramref name="samples"/> 16-bit samples at <paramref name="buf"/> has any non-zero
    /// sample (a null buffer is silence, as the hardware outputs for it).</summary>
    internal static bool HasSound(uint buf, int samples)
    {
        if (buf == 0)
        {
            return false;
        }

        ReadOnlySpan<short> src = GuestMemory.ReadSpan<short>(buf, samples);
        return src.IndexOfAnyExcept((short)0) >= 0;
    }

    [Hle(Cost = HleCost.SchedulerWait)]
    int sceAudioOutOutput(int port, uint buf)
    {
        var p = Get(port);
        if (p == null) return ERR_INVALID_PORT;
        using (new PortTurn(p.Lock))
        {
            if (p.DumpGen != AudioDump.Generation)
            {
                p.Dump?.Dispose();
                p.Dump = AudioDump.Open(p.DumpName, p.Freq);
                p.DumpGen = AudioDump.Generation;
            }
            if (p.Stream != null || p.Dump != null)

            {
                int n = p.Grain * 2;
                if (p.Buffer.Length != n) p.Buffer = new short[n];
                int any = 0; // OR of the guest samples: 0 = a silent (zero-filled) grain
                if (buf == 0) Array.Clear(p.Buffer);
                else if (p.Channels == 2)
                {
                    var src = GuestMemory.Span<short>(buf, n);
                    float g = ProfileGain(p.Type), l = p.Volume[0] * g, r = p.Volume[1] * g;
                    for (int i = 0; i < n; i += 2)
                    {
                        any |= (ushort)(src[i] | src[i + 1]);
                        p.Buffer[i] = (short)Math.Clamp(src[i] * l, short.MinValue, short.MaxValue);
                        p.Buffer[i + 1] = (short)Math.Clamp(src[i + 1] * r, short.MinValue, short.MaxValue);
                    }
                }
                else
                {
                    var src = GuestMemory.Span<short>(buf, p.Grain);
                    float v = p.Volume[0] * ProfileGain(p.Type);
                    for (int i = 0; i < p.Grain; i++)
                    {
                        any |= (ushort)src[i];
                        p.Buffer[2 * i] = p.Buffer[2 * i + 1] = (short)Math.Clamp(src[i] * v, short.MinValue, short.MaxValue);
                    }
                }
                p.Dump?.Write(p.Buffer);
                if (p.Stream != null)
                {
                    if (p.Stats != null) AudioDiagnostics.Output(p.Stats, any != 0);
                    using (Scheduler.Block()) p.Stream.Submit(p.Buffer); // blocks while the host buffer is full: not CPU time
                    SpaceOutputs(p);
                    if (p.Stats != null) AudioDiagnostics.AfterSubmit(p.Stats);
                    return p.Grain;
                }
            }
            {
                if (p.Stats != null)
                {
                    // no host stream (headless, no device): the grain's samples still say whether the game output
                    // sound; counting only a null buffer as silent reported zero-filled grains as sound
                    AudioDiagnostics.Output(p.Stats, HasSound(buf, p.Grain * p.Channels));
                }
                // no audio device: keep real-time pacing so games run at the right speed (none in turbo mode)
                if (GuestClock.Turbo) return p.Grain;
                double now = GuestClock.Seconds;
                double period = (double)p.Grain / p.Freq;
                if (p.NextDeadline < now - 0.1) p.NextDeadline = now;
                p.NextDeadline += period;
                double wait = p.NextDeadline - now - period; // allow one grain of latency
                if (wait > 0.001) { using var blocked = Scheduler.Block(); PreciseSleep.Microseconds((long)(wait * 1_000_000)); }
            }
        }
        return p.Grain; // samples registered with the driver (Vita3K returns the grain too)
    }

    [Hle(Cost = HleCost.SchedulerWait)]
    int sceAudioOutSetVolume(int port, uint flag, uint vols)
    {
        var p = Get(port);
        if (p == null) return ERR_INVALID_PORT;
        if (vols == 0) return ERR_INVALID_POINTER;
        if ((flag & 1) != 0) p.Volume[0] = Math.Clamp(GuestMemory.R32(vols) / 32768f, 0, 1);
        if ((flag & 2) != 0) p.Volume[1] = Math.Clamp(GuestMemory.R32(vols + 4) / 32768f, 0, 1);
        if (p.Stats is { } st) { st.VolumeL = p.Volume[0]; st.VolumeR = p.Volume[1]; }
        return 0;
    }

    [Hle(Cost = HleCost.SchedulerWait)]
    int sceAudioOutSetConfig(int port, int len, int freq, int mode)
    {
        var p = Get(port);
        if (p == null) return ERR_INVALID_PORT;
        using (new PortTurn(p.Lock))
        {
            if (len > 0) p.Grain = len;
            // the dump's WAV header has the rate it was opened with: a new rate starts a new file (the shell's music
            // player opens its BGM port at 44.1 kHz and sets 48 kHz before playing)
            if (freq > 0 && freq != p.Freq && p.Dump != null)
            {
                p.Dump.Dispose();
                p.Dump = AudioDump.Open(p.DumpName, freq);
            }
            if (freq > 0) p.Freq = freq;
            if (mode >= 0) p.Channels = mode == 0 ? 1 : 2;
            if (len > 0 || freq > 0)
            {
                lock (p.StreamLock)
                {
                    p.Stream?.Dispose();
                    p.Stream = OpenHostStream(Emu?.Host.Audio, p.Freq, 2, p.Grain, $"sceAudioOutSetConfig port {port}");
                }
            }
            if (p.Stats != null) AudioDiagnostics.Reconfigure(p.Stats, p.Grain, p.Freq, p.Channels, p.Stream);
        }
        return 0;
    }

    [Hle(Cost = HleCost.SchedulerWait)]
    int sceAudioOutGetConfig(int port, int type)
    {
        var p = Get(port);
        if (p == null) return ERR_INVALID_PORT;
        return type switch { 0 => p.Grain, 1 => p.Freq, 2 => p.Channels == 1 ? 0 : 1, _ => ERR_INVALID_CONF_TYPE };
    }

    /// <summary>
    /// Keeps the grains of a port with a host device apart in time, as the hardware's double buffer does (one grain
    /// returns per grain played). The host device frees its buffers in whole mix updates (OpenAL Soft: 1024 frames =
    /// two 512-sample grains), so without this the guest's audio thread got its two grains back at once and ran two
    /// mixes back to back, then waited a whole update: Ninja Gaiden Sigma 2 Plus mixes its music stream into an NGS
    /// voice from the swap callback of each tick, and the second tick of each pair found no new stream data and played
    /// 512 frames of silence (~40% of the grains: the "noise" in its menu music). Like Vita3K's audio_output: when
    /// this grain comes less than a grain after the previous one, wait half of the rest (half, because the host and
    /// Vita clocks never match exactly and a full wait would let the host buffer run dry).
    /// </summary>
    static void SpaceOutputs(Port p)
    {
        if (GuestClock.Turbo || OutputSpacing <= 0) return;
        double now = GuestClock.Seconds, period = (double)p.Grain / p.Freq, since = now - p.LastOutput;
        double rest = period - since;
        if (since >= 0 && rest > 0.001)
        {
            using (Scheduler.Block()) PreciseSleep.Microseconds((long)(rest * OutputSpacing * 1_000_000));
            now = GuestClock.Seconds;
        }
        p.LastOutput = now;
    }

    /// <summary>Fraction of the rest of a grain <see cref="SpaceOutputs"/> waits (VITASHARP_AUDIO_SPACING, default
    /// 0.5 as Vita3K; 0 = off).</summary>
    static readonly double OutputSpacing = double.TryParse(Environment.GetEnvironmentVariable(EnvVars.AudioSpacing),
        System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var sp) ? Math.Clamp(sp, 0, 1) : 0.5;

    /// <summary>Samples queued on the port and not yet played. Bink-style players poll this to pace and sync their
    /// output; a constant 0 made God of War restart its video audio port every 100 ms.</summary>
    [Hle(Cost = HleCost.SchedulerWait)]
    int sceAudioOutGetRestSample(int port)
    {
        var p = Get(port);
        if (p == null) return ERR_INVALID_PORT;
        // not the port's turn: the driver answers while an output sleeps
        lock (p.StreamLock)
        {
            // the hardware port is double-buffered: at most one grain waits behind the one playing. The host queue is
            // deeper to survive scheduling jitter, so report the hardware-visible amount.
            if (p.Stream != null) return Math.Min(p.Stream.PendingSamples, p.Grain * 2);
            double pending = (p.NextDeadline - GuestClock.Seconds) * p.Freq;
            return (int)Math.Clamp(pending, 0, p.Grain * 2);
        }
    }
    // ---- adoption, compression and per-profile gain (MAIN 0, BGM 1, VOICE 2)

    readonly bool[] _adopted = [true, true, true];
    readonly int[] _profileGain = [256, 256, 256];
    int _adoptMode;
    const int ERR_INVALID_VOLUME = unchecked((int)0x80260009);

    /// <summary>The profile gain of a port type; 0 for the BGM ports of a background BGM holder (<see cref="VitaSystem.BgmMuted"/>).</summary>
    float ProfileGain(int type) => (type == 1 && Emu.Vita.BgmMuted(Emu) ? 0f : type is >= 0 and <= 2 ? _profileGain[type] / 256f : 1f) * Emu.Vita.SystemVolumeGain;

    [Hle(Cost = HleCost.SchedulerWait)] int sceAudioOutGetAdopt(int type) => type is >= 0 and <= 2 && !_adopted[type] ? 0 : 1;

    [Hle(Cost = HleCost.SchedulerWait)]
    int sceAudioOutSetAdopt_forUser(int type, int adopt, int rampLength, int waitForCompletion)
    {
        if (type is < 0 or > 2) return ERR_INVALID_PORT_TYPE;
        _adopted[type] = adopt != 0;
        return 0;
    }

    [Hle(Cost = HleCost.SchedulerWait)] int sceAudioOutSetAdoptMode(int mode) { _adoptMode = mode; return 0; }

    /// <summary>Compressed external-codec profile for BGM/VOICE ports: no audible effect on the host.</summary>
    [Hle(Cost = HleCost.SchedulerWait)]
    int sceAudioOutSetCompress(int port, int enable)
    {
        var p = Get(port);
        if (p == null) return ERR_INVALID_PORT;
        if (p.Type == 0) return ERR_INVALID_PORT_TYPE; // MAIN has no compressed profile (code unconfirmed)
        return 0;
    }

    /// <summary>Private 0..256 gain per profile, selected by mask (MAIN 2, BGM 4, VOICE 8); applied on top of the
    /// per-channel volume. The ramp is not emulated.</summary>
    [Hle(Cost = HleCost.SchedulerWait)]
    int sceAudioOutSetPortVolume_forUser(int portMask, uint volume, int rampLength)
    {
        if (volume > 256) return ERR_INVALID_VOLUME;
        for (int t = 0; t < 3; t++)
            if ((portMask & (2 << t)) != 0) _profileGain[t] = (int)volume;
        return 0;
    }

    [Hle(Cost = HleCost.SchedulerWait)] int sceAudioOutGetPortVolume_forUser(int type) => type is >= 0 and <= 2 ? _profileGain[type] : ERR_INVALID_PORT_TYPE;

    [Hle(Cost = HleCost.SchedulerWait)] int sceAudioOutSetAlcMode(int mode) => 0;
    [Hle(Cost = HleCost.SchedulerWait)] int sceAudioOutSetEffectType(int type) => 0;
}
