using System.Buffers.Binary;
using System.Security.Cryptography;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Hle.Modules;

// sceSblDmac5EncDecKeyGen (SceSblDmac5Mgr), as the firmware's backups call it (vs0:vsh/common/backup_restore.suprx 3.74,
// study only): AES-CBC with a key the secure processor derives from the caller's. The real derivation needs a secret of
// the processor, which the emulator does not have and will not carry: the key derived here is VitaSharp's own, the same
// on every run. So a backup made here is opened here; one of a real PS Vita is not (its digest does not match and the
// Content Manager says it could not restore the file), and a real PS Vita does not open one made here.
public sealed partial class SystemServicesVsh
{
    private const uint Dmac5CommandEncryptCbc = 9, Dmac5CommandDecryptCbc = 0xA;

    /// <summary>
    /// sceSblDmac5EncDecKeyGen(const SceSblDmac5EncDecParam *param, SceUInt32 keyId, SceUInt32 command): param is the
    /// input, the output, the size, the key, the key's size in bits and the IV, which gets the chaining value for the next
    /// call. Key id 0 is the key as given. Commands: 9 = encrypt, 0xA = decrypt, the two the firmware uses.
    /// </summary>
    [Hle]
    int sceSblDmac5EncDecKeyGen(uint param, uint keyId, uint command)
    {
        if (!Sbl)
        {
            Log.Warn("sceSblDmac5EncDecKeyGen: refused, the caller is not a program of the system");
            return SBL_ERR_PERM;
        }

        if (param == 0)
        {
            Log.Warn("sceSblDmac5EncDecKeyGen: refused, no parameters (NULL)");
            return Security.SCE_SBL_ERROR_INVALID_ARGUMENT;
        }

        if (command is not (Dmac5CommandEncryptCbc or Dmac5CommandDecryptCbc))
        {
            Log.Warn($"sceSblDmac5EncDecKeyGen: command 0x{command:X} is not one of the backups' (9 encrypt, 0xA decrypt)");
            return KERNEL_ERR_UNSUP;
        }

        uint source = GuestMemory.R32(param), destination = GuestMemory.R32(param + 4), size = GuestMemory.R32(param + 8);
        uint key = GuestMemory.R32(param + 0xC), keyBits = GuestMemory.R32(param + 0x10), vector = GuestMemory.R32(param + 0x14);
        bool knownKeyId = keyId is 0 or 0x10000 or 0x10001 or 0x20000 or 0x20001;
        bool knownSize = keyBits is 0x80 or 0xC0 or 0x100;
        if (source == 0 || destination == 0 || key == 0 || vector == 0 || !knownKeyId || !knownSize || (size & 0xF) != 0 || size > int.MaxValue)
        {
            // a backup the Content Manager says it could not make or restore: what the module asked for
            Log.Warn($"sceSblDmac5EncDecKeyGen: refused (key id 0x{keyId:X}, key of {keyBits} bits, size 0x{size:X}, input {SetOrNull(source)}, "
                     + $"output {SetOrNull(destination)}, key {SetOrNull(key)}, IV {SetOrNull(vector)})");
            return Security.SCE_SBL_ERROR_INVALID_ARGUMENT;
        }

        byte[] given = GuestMemory.ReadSpan(key, (int)keyBits / 8).ToArray();
        Dmac5Cipher(source, destination, size, keyId == 0 ? given : DeriveKey(given, keyId), vector, Dmac5Mode.Cbc, command == Dmac5CommandEncryptCbc);
        return 0;
    }

    /// <summary>Whether an address of the log's line is given; never the address itself.</summary>
    internal static string SetOrNull(uint address) => address == 0 ? "NULL" : "set";

    /// <summary>The emulator's own derivation: the same size as the key given, and different for each key id.</summary>
    private static byte[] DeriveKey(byte[] given, uint keyId)
    {
        byte[] id = new byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32LittleEndian(id, keyId);
        return SHA256.HashData([.. "VitaSharp derived key"u8, .. id, .. given])[..given.Length];
    }
}
