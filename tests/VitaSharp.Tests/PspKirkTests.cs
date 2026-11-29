using System.Buffers.Binary;
using System.Security.Cryptography;
using VitaSharp.Core.Compat.Psp;
using static VitaSharp.Tests.AllegrexAsm;

namespace VitaSharp.Tests;

/// <summary>
/// The KIRK engine (0xBDE00000, interrupt 24) driven by synthetic MIPS programs the way the PSP kernel's semaphore
/// driver drives it: source, destination and command, start, poll the status, read the result, acknowledge. The keys
/// are test keys made up here (the real ones are the user's and never in the repository).
/// </summary>
public sealed class PspKirkTests
{
    private const uint Source = PspHardwareRig.DataBase + 0x100;
    private const uint Destination = PspHardwareRig.DataBase + 0x800;

    private static readonly byte[] s_testKirk1 = Convert.FromHexString("00112233445566778899AABBCCDDEEFF");
    private static readonly byte[] s_testSeedKey = Convert.FromHexString("0F1E2D3C4B5A69788796A5B4C3D2E1F0");

    /// <summary>The program: KIRK command <paramref name="command"/> from <see cref="Source"/> to
    /// <see cref="Destination"/>, waits for phase 1, data[0] = the result, data[1] = 1 after the acknowledge.</summary>
    private static uint[] Program(uint command)
    {
        return
        [
            Lui(T0, 0xBDE0),
            .. PspHardwareRig.LoadImmediate(T1, Source),
            Sw(T1, T0, (int)PspKirk.SourceRegister),
            .. PspHardwareRig.LoadImmediate(T1, Destination),
            Sw(T1, T0, (int)PspKirk.DestinationRegister),
            Ori(T1, Zero, (int)command),
            Sw(T1, T0, (int)PspKirk.CommandRegister),
            Ori(T1, Zero, 1),
            Sw(T1, T0, (int)PspKirk.StartRegister),
            Lw(T2, T0, (int)PspKirk.StatusRegister),
            Beq(T2, Zero, -2),
            Nop,
            Lw(T2, T0, (int)PspKirk.ResultRegister),
            .. PspHardwareRig.LoadImmediate(A0, PspHardwareRig.DataBase),
            Sw(T2, A0, 0),
            Ori(T1, Zero, 1),
            Sw(T1, T0, (int)PspKirk.EndRegister),
            Sw(T1, A0, 4),
            .. PspHardwareRig.IdleLoop(),
        ];
    }

    private static PspHardwareRig Run(uint command, ReadOnlySpan<byte> input, KirkKeys? keys = null)
    {
        PspHardwareRig rig = new(Program(command));
        rig.Hardware.Kirk!.Keys = keys ?? KirkKeys.Empty;
        Write(rig, Source, input);
        rig.Run(400);
        Assert.Equal(1u, rig.Data(1));
        return rig;
    }

    private static void Write(PspHardwareRig rig, uint address, ReadOnlySpan<byte> bytes)
    {
        for (int i = 0; i < bytes.Length; i++)
        {
            rig.Memory.Write8(address + (uint)i, bytes[i]);
        }
    }

    private static byte[] Read(PspHardwareRig rig, uint address, int length)
    {
        byte[] bytes = new byte[length];
        for (int i = 0; i < length; i++)
        {
            bytes[i] = rig.Memory.Read8(address + (uint)i);
        }

        return bytes;
    }

    private static KirkKeys TestKeys()
    {
        KirkKeys keys = KirkKeys.Empty;
        keys.Set("kirk1", s_testKirk1);
        keys.Set("kirk7.03", s_testSeedKey);
        return keys;
    }

    [Fact]
    public void SignatureAndVersionIdentifyTheEngine()
    {
        PspHardwareRig rig = new(PspHardwareRig.IdleLoop());
        PspKirk kirk = rig.Hardware.Kirk!;
        Assert.Same(kirk, rig.Hardware.Find(PspKirk.Base));
        Assert.Equal(0x4B52494Bu, kirk.Read32(PspKirk.SignatureRegister));
        Assert.Equal(0x30313030u, kirk.Read32(PspKirk.VersionRegister));
    }

    [Fact]
    public void Sha1OfTheSourceGoesToTheDestination()
    {
        byte[] data = "the compat core's KIRK hashes this"u8.ToArray();
        byte[] input = new byte[4 + data.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(input, (uint)data.Length);
        data.CopyTo(input, 4);
        PspHardwareRig rig = Run(PspKirk.CommandSha1, input);
        Assert.Equal(PspKirk.ResultSuccess, rig.Data(0));
        Assert.Equal(SHA1.HashData(data), Read(rig, Destination, 20));
    }

    [Fact]
    public void Sha1OfNothingIsDataSizeZero()
    {
        PspHardwareRig rig = Run(PspKirk.CommandSha1, new byte[4]);
        Assert.Equal(PspKirk.ResultDataSizeZero, rig.Data(0));
    }

    /// <summary>Phase 1 raises interrupt 24 until the end register acknowledges it; the status keeps "completed".</summary>
    [Fact]
    public void CompletionRaisesInterrupt24UntilTheEndWrite()
    {
        PspHardware hardware = new PspHardwareRig(PspHardwareRig.IdleLoop()).Hardware;
        PspKirk kirk = hardware.Kirk!;
        kirk.Write32(PspKirk.CommandRegister, PspKirk.CommandInit);
        kirk.Write32(PspKirk.StartRegister, 1);
        Assert.NotEqual(0ul, hardware.Interrupts.Pending & (1ul << PspInterrupt.Memlmd));
        Assert.Equal(PspKirk.StatusPhase1Completed, kirk.Read32(PspKirk.StatusRegister));
        kirk.Write32(PspKirk.EndRegister, 1);
        Assert.Equal(0ul, hardware.Interrupts.Pending & (1ul << PspInterrupt.Memlmd));
        Assert.Equal(PspKirk.StatusPhase1Completed, kirk.Read32(PspKirk.StatusRegister));
    }

    [Fact]
    public void Iv0EncryptThenDecryptRoundTripsWithTheSeedKey()
    {
        byte[] plain = new byte[0x20];
        for (int i = 0; i < plain.Length; i++)
        {
            plain[i] = (byte)(i * 7 + 1);
        }

        byte[] header = new byte[PspKirk.AesHeaderSize];
        BinaryPrimitives.WriteUInt32LittleEndian(header, PspKirk.ModeEncryptCbc);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0xC), 3);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x10), (uint)plain.Length);
        PspHardwareRig rig = Run(PspKirk.CommandEncryptIv0, [.. header, .. plain], TestKeys());
        Assert.Equal(PspKirk.ResultSuccess, rig.Data(0));

        byte[] encrypted = Read(rig, Destination, PspKirk.AesHeaderSize + plain.Length);
        Assert.Equal(PspKirk.ModeDecryptCbc, BinaryPrimitives.ReadUInt32LittleEndian(encrypted));
        using var aes = Aes.Create();
        aes.Key = s_testSeedKey;
        Assert.Equal(aes.EncryptCbc(plain, new byte[16], PaddingMode.None), encrypted[PspKirk.AesHeaderSize..]);

        PspHardwareRig back = Run(PspKirk.CommandDecryptIv0, encrypted, TestKeys());
        Assert.Equal(PspKirk.ResultSuccess, back.Data(0));
        Assert.Equal(plain, Read(back, Destination, plain.Length));
    }

    [Fact]
    public void Iv0WithTheWrongModeOrNoKey()
    {
        byte[] header = new byte[PspKirk.AesHeaderSize + 16];
        BinaryPrimitives.WriteUInt32LittleEndian(header, PspKirk.ModeDecryptCbc);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0xC), 3);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x10), 16);
        Assert.Equal(PspKirk.ResultInvalidMode, Run(PspKirk.CommandEncryptIv0, header, TestKeys()).Data(0));

        // key seed 0x44 is not in the file: the engine cannot run it
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0xC), 0x44);
        PspHardwareRig rig = new(Program(PspKirk.CommandDecryptIv0));
        string? missing = null;
        rig.Hardware.Kirk!.Keys = TestKeys();
        rig.Hardware.Kirk.KeyMissing = name => missing = name;
        Write(rig, Source, header);
        rig.Run(400);
        Assert.Equal(PspKirk.ResultNotEnabled, rig.Data(0));
        Assert.Equal("kirk7.44", missing);
    }

    /// <summary>A command 1 block made with the test kirk1 key: the AES and CMAC keys wrapped in the header, the header
    /// CMAC over 0x60..0x90 and the data CMAC over 0x60 to the data's end.</summary>
    private static byte[] Command1Block(byte[] plain, int dataOffset, bool breakDataHash = false)
    {
        byte[] aesKey = Convert.FromHexString("A0A1A2A3A4A5A6A7A8A9AAABACADAEAF");
        byte[] cmacKey = Convert.FromHexString("B0B1B2B3B4B5B6B7B8B9BABBBCBDBEBF");
        byte[] block = new byte[PspKirk.Command1HeaderSize + dataOffset + plain.Length];
        using var wrap = Aes.Create();
        wrap.Key = s_testKirk1;
        wrap.EncryptCbc((byte[])[.. aesKey, .. cmacKey], new byte[16], PaddingMode.None).CopyTo(block, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(0x60), PspKirk.ModeCommand1);
        BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(0x70), (uint)plain.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(0x74), (uint)dataOffset);
        using var data = Aes.Create();
        data.Key = aesKey;
        data.EncryptCbc(plain, new byte[16], PaddingMode.None).CopyTo(block, PspKirk.Command1HeaderSize + dataOffset);
        using var cmac = Aes.Create();
        cmac.Key = cmacKey;
        PspKirk.Cmac(cmac, block.AsSpan(0x60, 0x30), block.AsSpan(0x20, 16));
        PspKirk.Cmac(cmac, block.AsSpan(0x60), block.AsSpan(0x30, 16));
        if (breakDataHash)
        {
            block[^1] ^= 1;
        }

        return block;
    }

    [Fact]
    public void DecryptPrivateChecksBothCmacsAndDecryptsTheData()
    {
        byte[] plain = new byte[0x40];
        for (int i = 0; i < plain.Length; i++)
        {
            plain[i] = (byte)(0xC0 ^ i);
        }

        PspHardwareRig rig = Run(PspKirk.CommandDecryptPrivate, Command1Block(plain, 0x10), TestKeys());
        Assert.Equal(PspKirk.ResultSuccess, rig.Data(0));
        Assert.Equal(plain, Read(rig, Destination, plain.Length));

        // the signature check alone: same answer, nothing written
        PspHardwareRig check = Run(PspKirk.CommandPrivateSignatureCheck, Command1Block(plain, 0x10), TestKeys());
        Assert.Equal(PspKirk.ResultSuccess, check.Data(0));
        Assert.Equal(new byte[plain.Length], Read(check, Destination, plain.Length));
    }

    [Fact]
    public void DecryptPrivateRefusesABrokenHashOrAMissingKey()
    {
        byte[] plain = new byte[0x20];
        Assert.Equal(PspKirk.ResultDataHashInvalid, Run(PspKirk.CommandDecryptPrivate, Command1Block(plain, 0, breakDataHash: true), TestKeys()).Data(0));

        byte[] headerBroken = Command1Block(plain, 0);
        headerBroken[0x70] ^= 0x10; // the size is inside the header's CMAC
        Assert.Equal(PspKirk.ResultHeaderHashInvalid, Run(PspKirk.CommandDecryptPrivate, headerBroken, TestKeys()).Data(0));

        Assert.Equal(PspKirk.ResultNotEnabled, Run(PspKirk.CommandDecryptPrivate, Command1Block(plain, 0)).Data(0));
    }

    [Fact]
    public void PrngIsDeterministicFromReset()
    {
        byte[] first = Read(Run(PspKirk.CommandPrng, []), Destination, 0x14);
        byte[] second = Read(Run(PspKirk.CommandPrng, []), Destination, 0x14);
        Assert.Equal(first, second);
        Assert.NotEqual(new byte[0x14], first);
    }

    [Fact]
    public void UnknownCommandIsInvalidOperation()
    {
        Assert.Equal(PspKirk.ResultInvalidOperation, Run(0x11, new byte[0x64]).Data(0));
    }

    /// <summary>AES-CMAC against the RFC 4493 test vectors (empty, one block, 40 bytes, four blocks).</summary>
    [Theory]
    [InlineData(0, "bb1d6929e95937287fa37d129b756746")]
    [InlineData(16, "070a16b46b4d4144f79bdd9dd04a287c")]
    [InlineData(40, "dfa66747de9ae63030ca32611497c827")]
    [InlineData(64, "51f0bebf7e3b9d92fc49741779363cfe")]
    public void CmacMatchesRfc4493(int length, string expected)
    {
        byte[] message = Convert.FromHexString(
            "6bc1bee22e409f96e93d7e117393172aae2d8a571e03ac9c9eb76fac45af8e5130c81c46a35ce411e5fbc1191a0a52eff69f2445df4f9b17ad2b417be66c3710");
        using var aes = Aes.Create();
        aes.Key = Convert.FromHexString("2b7e151628aed2a6abf7158809cf4f3c");
        byte[] mac = new byte[16];
        PspKirk.Cmac(aes, message.AsSpan(0, length), mac);
        Assert.Equal(expected, Convert.ToHexString(mac).ToLowerInvariant());
    }

    [Fact]
    public void KeyFileParsesNamesAndSkipsTheRest()
    {
        var keys = KirkKeys.FromText("# the user's keys\r\nkirk1 = 00112233445566778899AABBCCDDEEFF\nkirk7.03=0F1E2D3C4B5A69788796A5B4C3D2E1F0 # seed 3\nbad = 12\n");
        Assert.Equal(2, keys.Count);
        Assert.Equal(s_testKirk1, keys.Kirk1);
        Assert.Equal(s_testSeedKey, keys.ForSeed(3));
        Assert.Null(keys.ForSeed(4));
        Assert.Equal(0, KirkKeys.Load(Path.Combine(Path.GetTempPath(), "vitasharp-no-such-kirk-file.txt")).Count);
    }
}
