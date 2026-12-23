using System.Security.Cryptography;
using VitaSharp.Core.Hle;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Loader.Self;
using VitaSharp.Core.Memory;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The two calls of SceSblDmac5Mgr the firmware's backups go through (vs0:vsh/common/backup_restore.suprx 3.74), in the
/// way that module makes them: a SHA-256 of the file so far after each block of 0x8000 bytes, and AES-CBC with a key the
/// secure processor derives, whose chaining value goes on from one block to the next.
/// </summary>
[Collection("guest")]
public sealed class BackupCryptoTests(GuestMemoryFixture fixture) : IDisposable
{
    private const uint Sha256Command = 0x13, KeepState = 0x400, FromState = 0x800, EncryptCbc = 9, DecryptCbc = 0xA, BackupKey = 0x10000;
    private const uint StateSize = 0x28, DigestSize = 0x20, BlockSize = 0x8000;
    private const int NotSystemProgram = unchecked((int)0x80010058), Unsupported = unchecked((int)0x80020004), Invalid = unchecked((int)0x800F0016);

    private readonly HleHarness _harness = new(fixture, "backup-crypto");

    public void Dispose() => _harness.Dispose();

    private void RunAs(bool systemProgram)
    {
        byte[] capability = new byte[ProgramAccess.CapabilitySize];
        capability[0] = (byte)(systemProgram ? 0x40 : 0);
        _harness.Emu.Access = new ProgramAccess(systemProgram ? 0x2800000000000025UL : 0x210000101CC404D8UL, capability, false);
        _harness.Emu.IsSystemProgram = systemProgram;
        Assert.Equal(systemProgram, _harness.Emu.Access.IsSystemProgram);
    }

    private uint Bytes(ReadOnlySpan<byte> content)
    {
        uint address = _harness.Alloc((uint)content.Length);
        content.CopyTo(GuestMemory.Span(address, content.Length));
        return address;
    }

    /// <summary>SceSblDmac5HashTransformParam: the input, the digest, the size, a key and its size, the state.</summary>
    private int Hash(uint input, uint digest, uint size, uint state, uint flags)
    {
        uint parameters = _harness.Alloc(0x18);
        uint[] values = [input, digest, size, 0, 0, state];
        for (int i = 0; i < values.Length; i++)
        {
            GuestMemory.W32(parameters + ((uint)i * 4), values[i]);
        }

        return Call(_harness.Module<Security>(), "sceSblDmac5HashTransform", parameters, Sha256Command, flags);
    }

    /// <summary>SceSblDmac5EncDecParam: the input, the output, the size, the key and its size in bits, the IV.</summary>
    private int Cipher(uint input, uint output, uint size, uint key, uint keyBits, uint vector, uint keyId, uint command)
    {
        HleBinding entry = HleBindings.Modules.SelectMany(module => module.Bindings()).Single(binding => (binding.Name ?? binding.Method) == "sceSblDmac5EncDecKeyGen");
        Assert.False(entry.Default, "sceSblDmac5EncDecKeyGen has only its default answer");
        uint parameters = _harness.Alloc(0x18);
        uint[] values = [input, output, size, key, keyBits, vector];
        for (int i = 0; i < values.Length; i++)
        {
            GuestMemory.W32(parameters + ((uint)i * 4), values[i]);
        }

        return Call(_harness.Module<SystemServicesVsh>(), "sceSblDmac5EncDecKeyGen", parameters, keyId, command);
    }

    /// <summary>Each block is hashed twice, as the module does: to go on from (no digest asked), and from the state before
    /// it to the digest of the file so far.</summary>
    [Theory]
    [InlineData((int)BlockSize)]
    [InlineData(((int)BlockSize * 3) + 0x410)]
    [InlineData(((int)BlockSize * 2) + 0x37)]
    [InlineData(0x38)]
    public void TheDigestOfTheFileSoFarFollowsEachBlock(int length)
    {
        byte[] file = RandomNumberGenerator.GetBytes(length);
        uint input = _harness.Alloc(BlockSize), digest = _harness.Alloc(DigestSize), state = _harness.Alloc(StateSize), before = _harness.Alloc(StateSize);
        for (int position = 0; position < length; position += (int)BlockSize)
        {
            int size = Math.Min((int)BlockSize, length - position);
            file.AsSpan(position, size).CopyTo(GuestMemory.Span(input, size));
            GuestMemory.ReadSpan(state, (int)StateSize).CopyTo(GuestMemory.Span(before, (int)StateSize));
            uint goOn = position == 0 ? 0 : FromState;
            Assert.Equal(0, Hash(input, 0, (uint)size, state, goOn | KeepState));
            Assert.Equal(0, Hash(input, digest, (uint)size, before, goOn));
            Assert.Equal(SHA256.HashData(file.AsSpan(0, position + size)), GuestMemory.ReadSpan(digest, (int)DigestSize).ToArray());
        }
    }

    [Fact]
    public void AHashThatGoesOnNeedsItsState()
    {
        uint input = _harness.Alloc(0x40), digest = _harness.Alloc(DigestSize);
        Assert.Equal(Invalid, Hash(input, 0, 0x40, 0, KeepState));
        Assert.Equal(Invalid, Hash(input, digest, 0x40, 0, FromState));
        Assert.Equal(Invalid, Hash(input, 0, 0x40, 0, 0)); // neither a digest nor a state to write
    }

    /// <summary>A part that is not whole blocks leaves its last bytes out of the state, which has no room for them: the
    /// module's last block does so and never goes on from it. A hash that would go on from such a state is refused and
    /// says why, instead of a digest without those bytes; one that goes on from whole blocks gives the digest of all.</summary>
    [Fact]
    public void AHashDoesNotGoOnFromAPartOfABlock()
    {
        byte[] message = RandomNumberGenerator.GetBytes(100);
        uint input = Bytes(message), digest = _harness.Alloc(DigestSize), state = _harness.Alloc(StateSize), whole = _harness.Alloc(StateSize);
        Assert.Equal(0, Hash(input, 0, 100, state, KeepState));
        AssertWarned("sceSblDmac5HashTransform: SHA-256 in parts refused (flags 0x800, size 0x40, input set, digest set, state set): its state was saved with 0x24 bytes of a block not hashed",
            () => Hash(input, digest, 0x40, state, FromState));
        AssertWarned("sceSblDmac5HashTransform: SHA-256 in parts refused (flags 0xC00, size 0x40, input set, digest NULL, state set): its state was saved with 0x24 bytes of a block not hashed",
            () => Hash(input, 0, 0x40, state, FromState | KeepState));

        Assert.Equal(0, Hash(input, 0, 0x40, whole, KeepState));
        Assert.Equal(0, Hash(input + 0x40, digest, 100 - 0x40, whole, FromState));
        Assert.Equal(SHA256.HashData(message), GuestMemory.ReadSpan(digest, (int)DigestSize).ToArray());
    }

    /// <summary>The first 16 bytes of a backup are its random vector, ciphered too; the blocks after it go on from the
    /// last one, and the same key gives the file back.</summary>
    [Fact]
    public void ABackupIsCipheredInBlocksAndComesBack()
    {
        RunAs(systemProgram: true);
        byte[] file = RandomNumberGenerator.GetBytes(0x10 + ((int)BlockSize * 2) + 0x410);
        uint text = Bytes(file), coded = _harness.Alloc((uint)file.Length), back = _harness.Alloc((uint)file.Length);
        uint key = Bytes(SHA256.HashData("a key of this test"u8)), vector = _harness.Alloc(0x10);
        Run(text, coded, EncryptCbc);
        byte[] ciphered = GuestMemory.ReadSpan(coded, file.Length).ToArray();
        Assert.NotEqual(file, ciphered);
        Run(coded, back, DecryptCbc);
        Assert.Equal(file, GuestMemory.ReadSpan(back, file.Length).ToArray());

        // one call over the whole file is the same cipher
        GuestMemory.Span(vector, 0x10).Clear();
        Assert.Equal(0, Cipher(text, back, (uint)file.Length, key, 0x100, vector, BackupKey, EncryptCbc));
        Assert.Equal(ciphered, GuestMemory.ReadSpan(back, file.Length).ToArray());

        void Run(uint from, uint to, uint command)
        {
            GuestMemory.Span(vector, 0x10).Clear();
            uint position = 0;
            foreach (uint size in new uint[] { 0x10, BlockSize, BlockSize, 0x410 })
            {
                Assert.Equal(0, Cipher(from + position, to + position, size, key, 0x100, vector, BackupKey, command));
                position += size;
            }
        }
    }

    /// <summary>A backup restored with the wrong key (one made on a real PS Vita, or under another key): the restore is the
    /// firmware's own (backup_restore.suprx runs as it is), and the emulator's part, the cipher, writes only the output
    /// buffer it is given, never a file of a device. What comes out is not the file, so its SHA-256 is not the one the
    /// backup keeps, and the firmware refuses the file on that digest; nothing of the emulator wrote it on the way.</summary>
    [Fact]
    public void AWrongKeyGivesAnotherDigestAndWritesNoFile()
    {
        RunAs(systemProgram: true);
        string card = _harness.Emu.Vfs.Resolve("ux0:")!;
        string[] before = Directory.GetFileSystemEntries(card, "*", SearchOption.AllDirectories);
        byte[] file = SHA256.HashData("a file of a backup"u8);
        uint plain = Bytes(file), sealedFile = _harness.Alloc(0x20), opened = _harness.Alloc(0x20);
        uint right = Bytes(SHA256.HashData("the backup's key"u8)), wrong = Bytes(SHA256.HashData("another key"u8));
        Assert.Equal(0, Cipher(plain, sealedFile, 0x20, right, 0x100, _harness.Alloc(0x10), BackupKey, EncryptCbc));

        Assert.Equal(0, Cipher(sealedFile, opened, 0x20, wrong, 0x100, _harness.Alloc(0x10), BackupKey, DecryptCbc));

        Assert.NotEqual(SHA256.HashData(file), SHA256.HashData(GuestMemory.ReadSpan(opened, 0x20)));
        Assert.Equal(before, Directory.GetFileSystemEntries(card, "*", SearchOption.AllDirectories));
    }

    /// <summary>The key is never the one given, and another key or another key id does not open the file.</summary>
    [Fact]
    public void TheKeyIsDerivedFromTheKeyAndItsId()
    {
        RunAs(systemProgram: true);
        byte[] givenKey = SHA256.HashData("a key of this test"u8);
        uint text = Bytes(new byte[0x20]), key = Bytes(givenKey), other = Bytes(SHA256.HashData("another key"u8));
        using var aes = Aes.Create();
        aes.Key = givenKey;
        string asGiven = Convert.ToHexString(aes.EncryptCbc(new byte[0x20], new byte[0x10], PaddingMode.None));
        Assert.Equal(asGiven, Coded(key, 0));
        string[] all = [asGiven, Coded(key, BackupKey), Coded(key, 0x10001), Coded(other, BackupKey)];
        Assert.Equal(all.Length, all.Distinct().Count());
        Assert.Equal(all[1], Coded(key, BackupKey)); // the same every time: a backup is opened in another session

        string Coded(uint with, uint keyId)
        {
            uint output = _harness.Alloc(0x20);
            Assert.Equal(0, Cipher(text, output, 0x20, with, 0x100, _harness.Alloc(0x10), keyId, EncryptCbc));
            return Convert.ToHexString(GuestMemory.ReadSpan(output, 0x20));
        }
    }

    [Fact]
    public void WhatTheModuleDoesNotAskForIsRefused()
    {
        uint text = _harness.Alloc(0x20), key = _harness.Alloc(0x20), vector = _harness.Alloc(0x10);
        RunAs(systemProgram: false);
        Assert.Equal(NotSystemProgram, Cipher(text, text, 0x20, key, 0x100, vector, BackupKey, EncryptCbc));
        RunAs(systemProgram: true);
        Assert.Equal(Unsupported, Cipher(text, text, 0x20, key, 0x100, vector, BackupKey, 0x41));
        Assert.Equal(Invalid, Cipher(text, text, 0x20, key, 0x100, vector, 5, EncryptCbc));
        Assert.Equal(Invalid, Cipher(text, text, 0x20, 0, 0x100, vector, BackupKey, EncryptCbc));
        Assert.Equal(Invalid, Cipher(text, text, 0x20, key, 0x100, 0, BackupKey, EncryptCbc));
        Assert.Equal(Invalid, Cipher(text, text, 0x18, key, 0x100, vector, BackupKey, EncryptCbc));
        Assert.Equal(Invalid, Cipher(text, text, 0x20, key, 0x101, vector, BackupKey, EncryptCbc));
        Assert.Equal(Invalid, Call(_harness.Module<SystemServicesVsh>(), "sceSblDmac5EncDecKeyGen", 0u, BackupKey, EncryptCbc));
    }

    /// <summary>A refused call says why in the log (the F8 capture has it): the Content Manager only shows that the backup
    /// could not be made or restored.</summary>
    [Fact]
    public void ARefusedCallSaysWhyInTheLog()
    {
        uint text = _harness.Alloc(0x20), key = _harness.Alloc(0x20), vector = _harness.Alloc(0x10);
        RunAs(systemProgram: false);
        AssertWarned("sceSblDmac5EncDecKeyGen: refused, the caller is not a program of the system", () => Cipher(text, text, 0x20, key, 0x100, vector, BackupKey, EncryptCbc));
        RunAs(systemProgram: true);
        AssertWarned("sceSblDmac5EncDecKeyGen: command 0x41 is not one of the backups' (9 encrypt, 0xA decrypt)", () => Cipher(text, text, 0x20, key, 0x100, vector, BackupKey, 0x41));
        AssertWarned("sceSblDmac5EncDecKeyGen: refused (key id 0x5, key of 256 bits, size 0x20, input set, output set, key set, IV set)",
            () => Cipher(text, text, 0x20, key, 0x100, vector, 5, EncryptCbc));
        AssertWarned("sceSblDmac5EncDecKeyGen: refused (key id 0x10000, key of 256 bits, size 0x18, input set, output set, key set, IV set)",
            () => Cipher(text, text, 0x18, key, 0x100, vector, BackupKey, EncryptCbc));
        AssertWarned("sceSblDmac5EncDecKeyGen: refused (key id 0x10000, key of 257 bits, size 0x20, input set, output set, key NULL, IV NULL)",
            () => Cipher(text, text, 0x20, 0, 0x101, 0, BackupKey, EncryptCbc));
        AssertWarned("sceSblDmac5HashTransform: SHA-256 in parts refused (flags 0x400, size 0x40, input set, digest NULL, state NULL)",
            () => Hash(text, 0, 0x40, 0, KeepState));
        AssertWarned("sceSblDmac5HashTransform: SHA-256 in parts refused (flags 0x800, size 0x40, input set, digest NULL, state set)",
            () => Hash(text, 0, 0x40, _harness.Alloc(StateSize), FromState));
    }

    private static void AssertWarned(string expected, Func<int> call)
    {
        int result = 0;
        List<string> warnings = LogCapture.Warnings(() => result = call());
        Assert.True(result < 0, $"0x{result:X8}");
        Assert.Contains(warnings, line => line.Contains(expected, StringComparison.Ordinal));
    }
}
