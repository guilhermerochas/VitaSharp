using System.Buffers;
using System.Globalization;

namespace VitaSharp.Core.Util;

/// <summary>
/// Hex text from user and data files (keys, registry values, patches) parsed without exceptions: a bad line is the
/// expected case there, so it is a false return, not a thrown <see cref="FormatException"/> or
/// <see cref="OverflowException"/> (which <see cref="Convert.FromHexString(string)"/> and
/// <see cref="Convert.ToUInt32(string, int)"/> throw).
/// </summary>
public static class HexText
{
    /// <summary>Decodes an even-length run of hex digits (no prefix, no spaces); false on any other text.</summary>
    public static bool TryDecode(ReadOnlySpan<char> text, out byte[] bytes)
    {
        bytes = [];
        if (text.Length % 2 != 0)
        {
            return false;
        }

        byte[] decoded = new byte[text.Length / 2];
        OperationStatus status = Convert.FromHexString(text, decoded, out int charsConsumed, out int bytesWritten);
        if (status != OperationStatus.Done || charsConsumed != text.Length || bytesWritten != decoded.Length)
        {
            return false;
        }

        bytes = decoded;
        return true;
    }

    /// <summary>Parses an unsigned 32-bit hex number the way <see cref="Convert.ToUInt32(string, int)"/> with base 16
    /// reads it (an optional "+" sign, then an optional "0x"/"0X" prefix, at most 8 digits); false instead of its
    /// exceptions.</summary>
    public static bool TryParseUInt32(ReadOnlySpan<char> text, out uint value)
    {
        if (text.Length >= 2 && text[0] == '+')
        {
            text = text[1..];
        }

        if (text.Length >= 2 && text[0] == '0' && (text[1] == 'x' || text[1] == 'X'))
        {
            text = text[2..];
        }

        return uint.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);
    }
}
