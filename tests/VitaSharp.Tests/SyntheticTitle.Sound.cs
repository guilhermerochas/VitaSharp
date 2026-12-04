namespace VitaSharp.Tests;

/// <summary>
/// The variant that plays sound: it opens a SceAudioOut port and outputs grains whose samples count up, each stereo sample
/// a 32-bit number one higher than the last (the left channel is its low half), so a lost, repeated or moved one shows.
/// </summary>
public static partial class SyntheticTitle
{
    /// <summary>The first stereo sample of the variant that plays sound (never zero: that is silence).</summary>
    public const uint FirstSample = 0x0100_0000;

    /// <summary><see cref="Install"/> with the variant that plays sound.</summary>
    /// <param name="type">The port: 0 = MAIN, 1 = BGM.</param>
    /// <param name="grain">Samples of one output.</param>
    /// <param name="rate">The port's rate, Hz.</param>
    public static string InstallSound(string fsRoot, uint type = 0, uint grain = 256, uint rate = 48000)
    {
        string app = Install(fsRoot);
        File.WriteAllBytes(Path.Combine(app, "eboot.bin"), SoundElf(type, grain, rate));
        return app;
    }

    private static byte[] SoundElf(uint type, uint grain, uint rate)
    {
        const uint CodeOff = 0x200, SegmentSize = 0x400, GrainAddress = Base + 0x1000;
        byte[] seg = new byte[SegmentSize];
        Dictionary<string, uint> stubOf = ModuleInfo(seg, new()
        {
            ["sceAudioOutOpenPort"] = ("SceAudio", 0x438BB957, 0x5BC341E4),
            ["sceAudioOutOutput"] = ("SceAudio", 0x438BB957, 0x02DB3F5F),
        }, CodeOff);

        var a = new ArmCode(Base + CodeOff);
        a.LdrLiteral(0, type);
        a.LdrLiteral(1, grain);
        a.LdrLiteral(2, rate);
        a.Emit(0xE3A03001);                 // mov r3, #1          stereo
        a.Bl(stubOf["sceAudioOutOpenPort"]);
        a.Emit(0xE1A04000);                 // mov r4, r0          port
        a.LdrLiteral(5, FirstSample);
        a.Label("loop");
        a.LdrLiteral(1, GrainAddress);
        a.LdrLiteral(2, grain);
        a.Label("fill");
        a.Emit(0xE4815004);                 // str r5, [r1], #4
        a.Emit(0xE2855001);                 // add r5, r5, #1
        a.Emit(0xE2522001);                 // subs r2, r2, #1
        a.Branch("fill", 0x1);              // bne fill
        a.Emit(0xE1A00004);                 // mov r0, r4
        a.LdrLiteral(1, GrainAddress);
        a.Bl(stubOf["sceAudioOutOutput"]);
        a.Branch("loop", 0xE);
        a.Assemble().CopyTo(seg, (int)CodeOff);
        return WriteElf(seg, 0x1000 + grain * 4);
    }
}
