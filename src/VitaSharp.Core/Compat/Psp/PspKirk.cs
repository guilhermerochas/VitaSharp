using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using VitaSharp.Core.Compat.Allegrex;

namespace VitaSharp.Core.Compat.Psp;

/// <summary>
/// The KIRK crypto engine (PSP 0xBDE00000, interrupt 24): the hardware the PSP kernel's memlmd/semaphore drivers use to
/// decrypt every <c>~PSP</c> module and the DRM data. It is hardware of the compat core (the pcff kernel carries the
/// PSP's own memlmd, which drives it directly; no kermit channel serves it), so VitaSharp emulates the block, with the
/// keys from the user's file (<see cref="KirkKeys"/>).
/// <list type="table">
/// <item><term>0x00 / 0x04</term><description>signature "KIRK" and version "0010" (read only).</description></item>
/// <item><term>0x08</term><description>error (stored).</description></item>
/// <item><term>0x0C</term><description>start: 1 runs the command (phase 1); 2 the second phase (not modelled).</description></item>
/// <item><term>0x10</term><description>the command.</description></item>
/// <item><term>0x14</term><description>the command's result (<c>Result*</c>).</description></item>
/// <item><term>0x1C</term><description>status: bit 0 phase 1 completed, bit 4 phase 1 error, bits 1/5 phase 2.</description></item>
/// <item><term>0x20 / 0x24</term><description>the asynchronous status words (stored).</description></item>
/// <item><term>0x28</term><description>end: 1 acknowledges the interrupt of phase 1.</description></item>
/// <item><term>0x2C / 0x30</term><description>the source and destination (PSP physical addresses).</description></item>
/// </list>
/// Commands: 1 (decrypt a private header: the AES and CMAC keys wrapped by the kirk1 key, the header and data CMACs
/// checked, the data decrypted with AES-128-CBC, IV 0), 4 / 7 (AES-128-CBC with IV 0 under the key seed's key), 10
/// (command 1's checks without output), 11 (SHA-1), 14 (20 random bytes), 15 (initialisation). The others (the fuse
/// and user key variants, the DNAS commands, the ECDSA group) answer <see cref="ResultInvalidOperation"/>; a missing
/// key answers <see cref="ResultNotEnabled"/>. A command completes at once on the core's time. Sources: Jpcsp
/// <c>MMIOHandlerKirk</c> (registers, status bits, sizes), the KIRK command set and result codes as documented by the
/// PSP scene (libkirk's <c>kirk_engine.h</c>), RFC 4493 (AES-CMAC).
/// </summary>
public sealed partial class PspKirk : IPspMmioDevice
{
    /// <summary>PSP physical 0xBDE00000.</summary>
    public const uint Base = 0x1DE00000;

    public const uint BlockSize = 0x34;

    public const uint SignatureRegister = 0x00;
    public const uint VersionRegister = 0x04;
    public const uint ErrorRegister = 0x08;
    public const uint StartRegister = 0x0C;
    public const uint CommandRegister = 0x10;
    public const uint ResultRegister = 0x14;
    public const uint StatusRegister = 0x1C;
    public const uint AsyncStatusRegister = 0x20;
    public const uint AsyncEndRegister = 0x24;
    public const uint EndRegister = 0x28;
    public const uint SourceRegister = 0x2C;
    public const uint DestinationRegister = 0x30;

    /// <summary>"KIRK" read as a little-endian word.</summary>
    public const uint Signature = 0x4B52494B;

    /// <summary>"0010" read as a little-endian word.</summary>
    public const uint Version = 0x30313030;

    public const uint StatusPhase1Completed = 0x01;
    public const uint StatusPhase1Error = 0x10;

    public const uint CommandDecryptPrivate = 0x01;
    public const uint CommandEncryptIv0 = 0x04;
    public const uint CommandDecryptIv0 = 0x07;
    public const uint CommandPrivateSignatureCheck = 0x0A;
    public const uint CommandSha1 = 0x0B;
    public const uint CommandPrng = 0x0E;
    public const uint CommandInit = 0x0F;

    public const uint ResultSuccess = 0;
    public const uint ResultNotEnabled = 1;
    public const uint ResultInvalidMode = 2;
    public const uint ResultHeaderHashInvalid = 3;
    public const uint ResultDataHashInvalid = 4;
    public const uint ResultSignatureCheckInvalid = 5;
    public const uint ResultInvalidOperation = 0xD;
    public const uint ResultInvalidSize = 0xF;
    public const uint ResultDataSizeZero = 0x10;

    /// <summary>The header modes.</summary>
    public const uint ModeCommand1 = 1;
    public const uint ModeEncryptCbc = 4;
    public const uint ModeDecryptCbc = 5;

    /// <summary>The header of commands 4/7: mode, two words, the key seed, the data size.</summary>
    public const int AesHeaderSize = 0x14;

    /// <summary>The header of commands 1/10.</summary>
    public const int Command1HeaderSize = 0x90;

    /// <summary>The largest input a command takes (the PSP's user RAM).</summary>
    public const int MaxDataSize = 0x01800000;

    private const int Sha1Length = 20;
    private const int PrngLength = 0x14;

    private readonly PspInterruptController _interrupts;
    private readonly IAllegrexBus _memory;
    private uint _error;
    private uint _command;
    private uint _result;
    private uint _status;
    private uint _asyncStatus;
    private uint _asyncEnd;
    private uint _source;
    private uint _destination;
    private ulong _prngState;

    public PspKirk(PspInterruptController interrupts, IAllegrexBus memory)
    {
        _interrupts = interrupts;
        _memory = memory;
        Reset();
    }

    public uint PhysicalBase => Base;

    public uint Size => BlockSize;

    /// <summary>The engine's keys (the session's: not saved).</summary>
    public KirkKeys Keys { get; set; } = KirkKeys.Empty;

    /// <summary>The engine wrote <c>(address, length)</c> of PSP memory (the core's decoded blocks there are stale).</summary>
    public Action<uint, int>? CodeWritten { get; set; }

    /// <summary>A key the command needed is not in the user's file (name of the key).</summary>
    public Action<string>? KeyMissing { get; set; }

    /// <summary>The commands run so far.</summary>
    public int Commands { get; private set; }

    public uint Read32(uint offset)
    {
        switch (offset)
        {
            case SignatureRegister:
                return Signature;
            case VersionRegister:
                return Version;
            case ErrorRegister:
                return _error;
            case CommandRegister:
                return _command;
            case ResultRegister:
                return _result;
            case StatusRegister:
                return _status;
            case AsyncStatusRegister:
                return _asyncStatus;
            case AsyncEndRegister:
                return _asyncEnd;
            case SourceRegister:
                return _source;
            case DestinationRegister:
                return _destination;
            default:
                return 0;
        }
    }

    public void Write32(uint offset, uint value)
    {
        switch (offset)
        {
            case ErrorRegister:
                _error = value;
                break;
            case StartRegister:
                if (value == 1)
                {
                    RunPhase1();
                }
                else if (value == 2)
                {
                    _status &= ~0x22u;
                }

                break;
            case CommandRegister:
                _command = value;
                break;
            case ResultRegister:
                _result = value;
                break;
            case StatusRegister:
                _status = value;
                break;
            case AsyncStatusRegister:
                _asyncStatus = value;
                break;
            case AsyncEndRegister:
                _asyncEnd = value;
                break;
            case EndRegister:
                if ((value & 1) != 0)
                {
                    _interrupts.SetLine(PspInterrupt.Memlmd, false);
                }

                break;
            case SourceRegister:
                _source = value;
                break;
            case DestinationRegister:
                _destination = value;
                break;
        }
    }

    public void Reset()
    {
        _error = 0;
        _command = 0;
        _result = ResultSuccess;
        _status = 0;
        _asyncStatus = 0;
        _asyncEnd = 0;
        _source = 0;
        _destination = 0;
        _prngState = 0x4B49524B_30303130UL;
        Commands = 0;
        _interrupts.SetLine(PspInterrupt.Memlmd, false);
    }

    private void RunPhase1()
    {
        _status &= ~(StatusPhase1Completed | StatusPhase1Error);
        _result = Execute(_command, _source & AllegrexCore.PhysicalMask, _destination & AllegrexCore.PhysicalMask);
        Commands++;
        _status |= StatusPhase1Completed;
        _interrupts.SetLine(PspInterrupt.Memlmd, true);
    }

    private uint Execute(uint command, uint source, uint destination)
    {
        switch (command)
        {
            case CommandDecryptPrivate:
                return DecryptPrivate(source, destination, writeOutput: true);
            case CommandPrivateSignatureCheck:
                return DecryptPrivate(source, destination, writeOutput: false);
            case CommandEncryptIv0:
                return AesIv0(source, destination, encrypt: true);
            case CommandDecryptIv0:
                return AesIv0(source, destination, encrypt: false);
            case CommandSha1:
                return Sha1(source, destination);
            case CommandPrng:
                return Prng(destination);
            case CommandInit:
                return ResultSuccess;
            default:
                return ResultInvalidOperation;
        }
    }

    private uint Sha1(uint source, uint destination)
    {
        uint length = _memory.Read32(source);
        if (length == 0)
        {
            return ResultDataSizeZero;
        }

        if (length > MaxDataSize)
        {
            return ResultInvalidSize;
        }

        byte[] data = ArrayPool<byte>.Shared.Rent((int)length);
        try
        {
            ReadMemory(source + 4, data.AsSpan(0, (int)length));
            Span<byte> hash = stackalloc byte[Sha1Length];
            SHA1.HashData(data.AsSpan(0, (int)length), hash);
            WriteMemory(destination, hash);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(data);
        }

        return ResultSuccess;
    }

    private uint Prng(uint destination)
    {
        Span<byte> output = stackalloc byte[PrngLength];
        for (int i = 0; i < PrngLength; i += 4)
        {
            // xorshift64*: deterministic on the core's state, so a replay or a save state gives the same bytes
            _prngState ^= _prngState >> 12;
            _prngState ^= _prngState << 25;
            _prngState ^= _prngState >> 27;
            uint word = (uint)((_prngState * 0x2545F4914F6CDD1DUL) >> 32);
            BinaryPrimitives.WriteUInt32LittleEndian(output[i..], word);
        }

        WriteMemory(destination, output);
        return ResultSuccess;
    }

    private uint AesIv0(uint source, uint destination, bool encrypt)
    {
        uint mode = _memory.Read32(source);
        if (mode != (encrypt ? ModeEncryptCbc : ModeDecryptCbc))
        {
            return ResultInvalidMode;
        }

        uint seed = _memory.Read32(source + 0xC);
        uint size = _memory.Read32(source + 0x10);
        if (size == 0)
        {
            return ResultDataSizeZero;
        }

        if (size > MaxDataSize)
        {
            return ResultInvalidSize;
        }

        byte[]? key = Keys.ForSeed(seed);
        if (key == null)
        {
            KeyMissing?.Invoke($"kirk7.{seed:X2}");
            return ResultNotEnabled;
        }

        int length = (int)Align16(size);
        byte[] data = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            Span<byte> block = data.AsSpan(0, length);
            ReadMemory(source + AesHeaderSize, block);
            using var aes = Aes.Create();
            aes.Key = key;
            Span<byte> iv = stackalloc byte[16];
            iv.Clear();
            if (encrypt)
            {
                aes.EncryptCbc(block, iv, block, PaddingMode.None);

                // the output starts with the header, its mode now "decrypt"
                Span<byte> header = stackalloc byte[AesHeaderSize];
                ReadMemory(source, header);
                BinaryPrimitives.WriteUInt32LittleEndian(header, ModeDecryptCbc);
                WriteMemory(destination, header);
                WriteMemory(destination + AesHeaderSize, block);
            }
            else
            {
                aes.DecryptCbc(block, iv, block, PaddingMode.None);
                WriteMemory(destination, block);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(data);
        }

        return ResultSuccess;
    }

    private uint DecryptPrivate(uint source, uint destination, bool writeOutput)
    {
        Span<byte> header = stackalloc byte[Command1HeaderSize];
        ReadMemory(source, header);
        if (BinaryPrimitives.ReadUInt32LittleEndian(header[0x60..]) != ModeCommand1)
        {
            return ResultInvalidMode;
        }

        if (header[0x64] != 0)
        {
            // the ECDSA-signed variant: its signature check is not modelled
            return ResultSignatureCheckInvalid;
        }

        uint size = BinaryPrimitives.ReadUInt32LittleEndian(header[0x70..]);
        uint dataOffset = BinaryPrimitives.ReadUInt32LittleEndian(header[0x74..]);
        if (size == 0)
        {
            return ResultDataSizeZero;
        }

        if (size > MaxDataSize || dataOffset > MaxDataSize)
        {
            return ResultInvalidSize;
        }

        byte[]? kirk1 = Keys.Kirk1;
        if (kirk1 == null)
        {
            KeyMissing?.Invoke("kirk1");
            return ResultNotEnabled;
        }

        int aligned = (int)Align16(size);
        int blockLength = Command1HeaderSize + (int)dataOffset + aligned;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(blockLength);
        try
        {
            Span<byte> block = buffer.AsSpan(0, blockLength);
            ReadMemory(source, block);
            uint result = DecryptPrivateBlock(block, kirk1, writeOutput);
            if (result == ResultSuccess && writeOutput)
            {
                WriteMemory(destination, block.Slice(Command1HeaderSize + (int)dataOffset, aligned));
            }

            return result;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Command 1 (or 10 without <paramref name="decrypt"/>) over a block in host memory: the 0x90-byte header, the
    /// data offset's bytes and the 16-aligned data. The header's AES and CMAC keys are unwrapped with
    /// <paramref name="kirk1"/>, the header CMAC (header + 0x60..0x90) and the data CMAC (header + 0x60 to the end) are
    /// checked, and with <paramref name="decrypt"/> the data is decrypted in place (AES-128-CBC, IV 0). The engine's
    /// result code. The same check the PSP kernel's memlmd asks the engine for at the end of every <c>~PSP</c> module
    /// (<see cref="PspModuleDecrypter"/>).
    /// </summary>
    public static uint DecryptPrivateBlock(Span<byte> block, byte[] kirk1, bool decrypt)
    {
        if (block.Length < Command1HeaderSize)
        {
            return ResultInvalidSize;
        }

        ReadOnlySpan<byte> header = block[..Command1HeaderSize];
        if (BinaryPrimitives.ReadUInt32LittleEndian(header[0x60..]) != ModeCommand1)
        {
            return ResultInvalidMode;
        }

        if (header[0x64] != 0)
        {
            // the ECDSA-signed variant: its signature check is not modelled
            return ResultSignatureCheckInvalid;
        }

        uint size = BinaryPrimitives.ReadUInt32LittleEndian(header[0x70..]);
        uint dataOffset = BinaryPrimitives.ReadUInt32LittleEndian(header[0x74..]);
        if (size == 0)
        {
            return ResultDataSizeZero;
        }

        int aligned = (int)Align16(size);
        if (size > MaxDataSize || dataOffset > MaxDataSize || Command1HeaderSize + (long)dataOffset + aligned > block.Length)
        {
            return ResultInvalidSize;
        }

        using var wrap = Aes.Create();
        wrap.Key = kirk1;
        Span<byte> iv = stackalloc byte[16];
        iv.Clear();
        Span<byte> keys = stackalloc byte[32];
        wrap.DecryptCbc(header[..32], iv, keys, PaddingMode.None);

        using var cmacAes = Aes.Create();
        cmacAes.Key = keys[16..32].ToArray();
        Span<byte> mac = stackalloc byte[16];
        Cmac(cmacAes, header[0x60..Command1HeaderSize], mac);
        if (!mac.SequenceEqual(header[0x20..0x30]))
        {
            return ResultHeaderHashInvalid;
        }

        int signedLength = 0x30 + (int)dataOffset + aligned;
        Cmac(cmacAes, block.Slice(0x60, signedLength), mac);
        if (!mac.SequenceEqual(header[0x30..0x40]))
        {
            return ResultDataHashInvalid;
        }

        if (decrypt)
        {
            Span<byte> data = block.Slice(Command1HeaderSize + (int)dataOffset, aligned);
            using var dataAes = Aes.Create();
            dataAes.Key = keys[..16].ToArray();
            dataAes.DecryptCbc(data, iv, data, PaddingMode.None);
        }

        return ResultSuccess;
    }

    /// <summary>AES-CMAC (RFC 4493) of <paramref name="message"/> under <paramref name="aes"/>'s key.</summary>
    internal static void Cmac(Aes aes, ReadOnlySpan<byte> message, Span<byte> mac)
    {
        Span<byte> subkey1 = stackalloc byte[16];
        Span<byte> subkey2 = stackalloc byte[16];
        Span<byte> zero = stackalloc byte[16];
        zero.Clear();
        aes.EncryptEcb(zero, subkey1, PaddingMode.None);
        DoubleInField(subkey1);
        subkey1.CopyTo(subkey2);
        DoubleInField(subkey2);

        int blocks = Math.Max(1, (message.Length + 15) / 16);
        bool complete = message.Length > 0 && message.Length % 16 == 0;
        Span<byte> state = stackalloc byte[16];
        state.Clear();
        Span<byte> block = stackalloc byte[16];
        for (int i = 0; i < blocks; i++)
        {
            int start = i * 16;
            if (i < blocks - 1)
            {
                message.Slice(start, 16).CopyTo(block);
            }
            else
            {
                block.Clear();
                ReadOnlySpan<byte> last = message[start..];
                last.CopyTo(block);
                if (complete)
                {
                    Xor(block, subkey1);
                }
                else
                {
                    block[last.Length] = 0x80;
                    Xor(block, subkey2);
                }
            }

            Xor(state, block);
            aes.EncryptEcb(state, state, PaddingMode.None);
        }

        state.CopyTo(mac);
    }

    private static void DoubleInField(Span<byte> value)
    {
        bool carry = (value[0] & 0x80) != 0;
        for (int i = 0; i < 15; i++)
        {
            value[i] = (byte)((value[i] << 1) | (value[i + 1] >> 7));
        }

        value[15] = (byte)(value[15] << 1);
        if (carry)
        {
            value[15] ^= 0x87;
        }
    }

    private static void Xor(Span<byte> target, ReadOnlySpan<byte> other)
    {
        for (int i = 0; i < 16; i++)
        {
            target[i] ^= other[i];
        }
    }

    private static uint Align16(uint size)
    {
        return (size + 15) & ~15u;
    }

    private void ReadMemory(uint address, Span<byte> target)
    {
        for (int i = 0; i < target.Length; i++)
        {
            target[i] = _memory.Read8(address + (uint)i);
        }
    }

    private void WriteMemory(uint address, ReadOnlySpan<byte> source)
    {
        for (int i = 0; i < source.Length; i++)
        {
            _memory.Write8(address + (uint)i, source[i]);
        }

        CodeWritten?.Invoke(address, source.Length);
    }
}
