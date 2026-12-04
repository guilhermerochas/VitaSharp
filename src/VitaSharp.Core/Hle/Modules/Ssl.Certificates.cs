using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Hle.Modules;

/// <summary>
/// The system's certificate authorities as libssl (vs0:sys/external/libssl.suprx, FW 3.74) hands them out: the PEM blocks
/// of vs0:data/external/cert/CA_LIST.cer (69 roots in 3.74, each "-----BEGIN CERTIFICATE-----" through the CRLF after
/// "-----END CERTIFICATE-----", the "#name" comment lines left out). The WebKit process (ScePsp2Compat) asks for all of
/// them once (category 0: 68 of the 69, see sceSslInternalGetCertificateAuthority), size first, and concatenates the
/// texts into the root store its TLS verification uses: without them every HTTPS page asks "the system did not receive
/// a root CA certificate" and its sub-resources (images) never load. Only the roots are served; the verification itself
/// stays with the guest's TLS code.
/// </summary>
public sealed partial class Ssl
{
    const int ERR_NO_MEMORY = unchecked((int)0x8001000C), ERR_NO_ENTRY = unchecked((int)0x80010002);
    const string CaListPath = "vs0:data/external/cert/CA_LIST.cer";

    /// <summary>The parsed CA_LIST.cer: a cache of the firmware's file, read again after a load.</summary>
    [VitaSharp.Core.SaveState.SnapshotIgnore]
    byte[][]? _caCerts;

    /// <summary>The PEM blocks of CA_LIST.cer in file order.</summary>
    internal static byte[][] ParseCaList(ReadOnlySpan<byte> file)
    {
        ReadOnlySpan<byte> begin = "-----BEGIN CERTIFICATE-----"u8;
        ReadOnlySpan<byte> end = "-----END CERTIFICATE-----"u8;
        var certs = new List<byte[]>();
        int position = 0;
        while (position < file.Length)
        {
            int blockStart = file[position..].IndexOf(begin);
            if (blockStart < 0)
            {
                break;
            }

            blockStart += position;
            int blockEnd = file[blockStart..].IndexOf(end);
            if (blockEnd < 0)
            {
                break;
            }

            blockEnd += blockStart + end.Length;
            if (blockEnd < file.Length && file[blockEnd] == '\r')
            {
                blockEnd++;
            }

            if (blockEnd < file.Length && file[blockEnd] == '\n')
            {
                blockEnd++;
            }

            certs.Add(file[blockStart..blockEnd].ToArray());
            position = blockEnd;
        }

        return certs.ToArray();
    }

    /// <summary>The roots of the installed firmware's CA_LIST.cer (null when it is not there).</summary>
    byte[][]? CaCerts()
    {
        if (_caCerts != null)
        {
            return _caCerts;
        }

        _caCerts = ReadCaList(Emu);
        return _caCerts;
    }

    static byte[][]? ReadCaList(Emulator? emulator)
    {
        string? host = emulator?.Vfs.Resolve(CaListPath);
        return host == null || !File.Exists(host) ? null : ParseCaList(File.ReadAllBytes(host));
    }

    /// <summary>The category libssl 3.74 does not look for a server's root in (SceSslInternal 3746501F, firmware above 3.70).</summary>
    const int CaCategoryNotForServers = 12;

    /// <summary>Adds to <paramref name="roots"/> the installed firmware's roots that libhttp accepts a server by: those of its
    /// table (<see cref="CaCategories"/>), but for one category. None without the firmware; a damaged one is left out.</summary>
    internal static void AddServerRoots(Emulator emulator, X509Certificate2Collection roots)
    {
        byte[][] certificates;
        try
        {
            certificates = ReadCaList(emulator) ?? [];
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"SceSsl: the system's certificate authorities could not be read: {failure.Message}");
            return;
        }

        for (int i = 0; i < Math.Min(certificates.Length, CaCategories.Length); i++)
        {
            if (CaCategories[i] == CaCategoryNotForServers)
            {
                continue;
            }

            try
            {
                roots.Add(X509CertificateLoader.LoadCertificate(certificates[i]));
            }
            catch (CryptographicException)
            {
            }
        }
    }

    /// <summary>Bytes one certificate takes in the caller's buffer: its text and a NUL, padded to 4, then the 8-byte node.</summary>
    static uint EntrySize(byte[] cert) => (((uint)cert.Length + 1 + 3) & ~3u) + 8;

    /// <summary>
    /// libssl 3.74's table of the CA_LIST.cer roots, by position in the file: the issuer category of each root (1-20,
    /// the SCE_SSLCERT_ISSUER_* groups). A category's roots are chosen by bit (<see cref="CaBits"/>).
    /// </summary>
    static ReadOnlySpan<byte> CaCategories =>
    [
        1, 1, 1, 1, 1, 7, 7, 7, 3, 3, 3, 8, 8, 8, 8, 6, 6, 4, 4, 2, 2, 2, 2, 2, 5, 5, 5, 9, 9, 9, 10, 10, 10, 10, 10, 10,
        11, 11, 4, 12, 12, 10, 13, 13, 13, 3, 14, 15, 15, 15, 6, 17, 16, 4, 3, 3, 2, 20, 5, 13, 6, 9, 9, 9, 18, 18, 19, 5,
        5,
    ];

    /// <summary>The bit (as a shift) that picks each root of <see cref="CaCategories"/> inside its category's mask.</summary>
    static ReadOnlySpan<byte> CaBits =>
    [
        0, 1, 2, 3, 4, 1, 0, 2, 0, 1, 2, 0, 1, 2, 3, 0, 1, 0, 1, 0, 1, 2, 3, 4, 0, 1, 2, 0, 1, 2, 0, 1, 2, 3, 4, 5, 0, 1, 2,
        0, 1, 6, 0, 1, 2, 3, 0, 0, 1, 2, 2, 0, 0, 3, 4, 5, 5, 0, 3, 3, 3, 3, 4, 5, 0, 1, 0, 4, 5,
    ];

    /// <summary>
    /// The categories a 3.74 system knows, in the order category 0 walks them, with the mask bits each one accepts
    /// (FW 3.71+ has 19; category 20 exists only in 3.65-3.70: its root is never served).
    /// </summary>
    static ReadOnlySpan<byte> CaAllowedMasks =>
    [
        0, 0x1F, 0x3F, 0x3F, 0x0F, 0x3F, 0x0F, 0x07, 0x0F, 0x3F, 0x7F, 0x03, 0x01, 0x0F, 0x01, 0x07, 0x01, 0x01, 0x03, 0x01,
    ];

    const int CaLastCategory = 19;
    const int ERR_NOT_SUPPORTED = unchecked((int)0x80010086), ERR_CERT_MISMATCH = unchecked((int)0x804351FE);

    /// <summary>What mask 0xFFFFFFFF means for a single category on 3.74 (not always every bit it accepts: categories
    /// without an entry get 0, so nothing).</summary>
    static uint CaDefaultMask(int category) => category switch
    {
        1 => 0x1F,
        2 or 3 or 5 => 0x3F,
        4 or 13 => 0x0F,
        6 => 0x07,
        10 => 0x7F,
        _ => 0,
    };

    /// <summary>
    /// int sceSslInternalGetCertificateAuthority(int category, uint mask, SceSslCaNode **list, void *buf, uint size,
    /// uint *usedSize), as libssl 3.74 does it: *list (when there is a buffer) and *usedSize start at 0. Category 0
    /// walks categories 1-19 with the mask as given (the system asks (0, 0xFFFFFFFF): every root but category 20's);
    /// another category must exist (above 19: 0x80010086) and, with mask 0xFFFFFFFF, gets its default mask
    /// (<see cref="CaDefaultMask"/>); a bit it does not accept is 0x80010086. In each category the roots go by ascending
    /// bit; bits no root has are ignored. Without <paramref name="list"/> or <paramref name="buf"/> only the size is
    /// counted. Otherwise each root's text is copied into <paramref name="buf"/>, NUL-terminated, followed (4-aligned) by
    /// its node {const char *pem; node *next}, the nodes chained in that order; 0x8001000C when <paramref name="size"/> is
    /// too small (the categories already done stay in the list). Without the firmware's CA_LIST.cer, 0x80010002; a file
    /// without the root a bit names, libssl's hash mismatch 0x804351FE. Returns the number of roots, and *usedSize the
    /// bytes they take. libssl reads each root at a fixed offset and length and checks its SHA-1; on the 3.74 file the
    /// n-th PEM block of <see cref="ParseCaList"/> is byte for byte that range.
    /// </summary>
    [Hle]
    int sceSslInternalGetCertificateAuthority(int category, uint mask, uint list, uint buf, uint size, uint usedSize)
    {
        bool fill = list != 0 && buf != 0;
        if (fill)
        {
            GuestMemory.W32(list, 0);
        }

        if (usedSize != 0)
        {
            GuestMemory.W32(usedSize, 0);
        }

        if ((uint)category > CaLastCategory)
        {
            return ERR_NOT_SUPPORTED;
        }

        if (category != 0)
        {
            if (mask == 0xFFFFFFFF)
            {
                mask = CaDefaultMask(category);
            }

            if ((mask & ~(uint)CaAllowedMasks[category]) != 0)
            {
                return ERR_NOT_SUPPORTED;
            }
        }

        int count = 0;
        uint total = 0;
        int firstCategory = category == 0 ? 1 : category;
        int lastCategory = category == 0 ? CaLastCategory : category;
        for (int current = firstCategory; current <= lastCategory; current++)
        {
            int served = CaCategoryRoots(current, mask, list, buf, size, fill, ref total);
            if (served < 0)
            {
                return served;
            }

            count += served;
        }

        if (usedSize != 0)
        {
            GuestMemory.W32(usedSize, total);
        }

        Log.Debug($"sceSslInternalGetCertificateAuthority({category}, 0x{mask:X}): {count} roots, {total} bytes{(fill ? "" : " (size)")}");
        return count;
    }

    /// <summary>One category's roots of <paramref name="mask"/>, by ascending bit, after the <paramref name="total"/>
    /// bytes already used; its nodes join *list once the whole category is in. Returns how many, or the error.</summary>
    int CaCategoryRoots(int category, uint mask, uint list, uint buf, uint size, bool fill, ref uint total)
    {
        byte[][]? certs = CaCerts();
        if (certs == null)
        {
            return ERR_NO_ENTRY;
        }

        int count = 0;
        uint first = 0;
        uint last = 0;
        for (int bit = 0; bit < 32; bit++)
        {
            if ((mask & (1u << bit)) == 0)
            {
                continue;
            }

            int index = CaRootIndex(category, bit);
            if (index < 0)
            {
                continue;
            }

            if (index >= certs.Length)
            {
                return ERR_CERT_MISMATCH;
            }

            byte[] cert = certs[index];
            uint need = EntrySize(cert);
            if (fill)
            {
                if (size - total < need)
                {
                    return ERR_NO_MEMORY;
                }

                uint text = buf + total;
                cert.CopyTo(GuestMemory.Span(text, cert.Length));
                GuestMemory.Write<byte>(text + (uint)cert.Length, 0);
                uint node = text + need - 8;
                GuestMemory.W32(node, text);
                GuestMemory.W32(node + 4, 0);
                if (last == 0)
                {
                    first = node;
                }
                else
                {
                    GuestMemory.W32(last + 4, node);
                }

                last = node;
            }

            total += need;
            count++;
        }

        if (fill && first != 0)
        {
            uint tail = 0;
            for (uint node = GuestMemory.R32(list); node != 0; node = GuestMemory.R32(node + 4))
            {
                tail = node;
            }

            GuestMemory.W32(tail == 0 ? list : tail + 4, first);
        }

        return count;
    }

    /// <summary>The CA_LIST.cer position of the root of <paramref name="category"/> and bit (-1: none).</summary>
    static int CaRootIndex(int category, int bit)
    {
        ReadOnlySpan<byte> categories = CaCategories;
        ReadOnlySpan<byte> bits = CaBits;
        for (int i = 0; i < categories.Length; i++)
        {
            if (categories[i] == category && bits[i] == bit)
            {
                return i;
            }
        }

        return -1;
    }
}
