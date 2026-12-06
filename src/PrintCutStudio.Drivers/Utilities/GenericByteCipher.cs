using System.Globalization;
using System.Text;
using PrintCutStudio.Drivers.Models;

namespace PrintCutStudio.Drivers.Utilities;

/// <summary>
/// Data-driven byte cipher supporting Plain, SWFXR_XOR08 (B13 Plus), arbitrary single-byte XOR (0x01..0xFF),
/// and byte Shift (+k / -k) with optional character substitution maps stored directly in MachineProfile JSON.
/// </summary>
public static class GenericByteCipher
{
    public const string PlainEncoding = "Plain";
    public const string XorEncoding = "XOR";
    public const string ShiftEncoding = "SHIFT";

    public static byte[] Encode(string plaintext, ProtocolProfile protocol)
    {
        ArgumentNullException.ThrowIfNull(protocol);
        string mode = protocol.PayloadEncoding?.Trim() ?? PlainEncoding;

        if (mode.Equals(SwfxrCipher.EncodingId, StringComparison.OrdinalIgnoreCase))
            return SwfxrCipher.EncodeBody(plaintext);

        byte[] ascii = Encoding.ASCII.GetBytes(plaintext);

        if (mode.Equals(PlainEncoding, StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(mode))
            return ascii;

        var reverseSub = BuildEncodeSubstitutionMap(protocol.EncodedSubstitutions);
        byte key = (byte)(protocol.CipherKey & 0xFF);
        var output = new byte[ascii.Length];

        if (mode.Equals(XorEncoding, StringComparison.OrdinalIgnoreCase))
        {
            for (int i = 0; i < ascii.Length; i++)
            {
                byte e = (byte)(ascii[i] ^ key);
                if (reverseSub.TryGetValue(e, out byte mapped))
                    e = mapped;
                output[i] = e;
            }
            return output;
        }

        if (mode.Equals(ShiftEncoding, StringComparison.OrdinalIgnoreCase))
        {
            for (int i = 0; i < ascii.Length; i++)
            {
                byte e = (byte)((ascii[i] + key) & 0xFF);
                if (reverseSub.TryGetValue(e, out byte mapped))
                    e = mapped;
                output[i] = e;
            }
            return output;
        }

        return ascii;
    }

    public static string Decode(ReadOnlySpan<byte> encodedBytes, string encodingMode, int cipherKey, IReadOnlyDictionary<string, string>? encodedSubstitutions = null)
    {
        if (encodingMode.Equals(SwfxrCipher.EncodingId, StringComparison.OrdinalIgnoreCase))
            return SwfxrCipher.DecodeBody(encodedBytes);

        if (encodingMode.Equals(PlainEncoding, StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(encodingMode))
            return Encoding.ASCII.GetString(encodedBytes);

        var decodeSub = BuildDecodeSubstitutionMap(encodedSubstitutions);
        byte key = (byte)(cipherKey & 0xFF);
        var chars = new char[encodedBytes.Length];

        if (encodingMode.Equals(XorEncoding, StringComparison.OrdinalIgnoreCase))
        {
            for (int i = 0; i < encodedBytes.Length; i++)
            {
                byte b = encodedBytes[i];
                if (decodeSub.TryGetValue(b, out byte unmapped))
                    b = unmapped;
                chars[i] = (char)(b ^ key);
            }
            return new string(chars);
        }

        if (encodingMode.Equals(ShiftEncoding, StringComparison.OrdinalIgnoreCase))
        {
            for (int i = 0; i < encodedBytes.Length; i++)
            {
                byte b = encodedBytes[i];
                if (decodeSub.TryGetValue(b, out byte unmapped))
                    b = unmapped;
                chars[i] = (char)((b - key) & 0xFF);
            }
            return new string(chars);
        }

        return Encoding.ASCII.GetString(encodedBytes);
    }

    /// <summary>
    /// Map for decoding: EncodedByte -> PreSubstitutionByte (e.g. 0x23 '#' -> 0x3A ':').
    /// </summary>
    private static Dictionary<byte, byte> BuildDecodeSubstitutionMap(IReadOnlyDictionary<string, string>? map)
    {
        var result = new Dictionary<byte, byte>();
        if (map == null)
            return result;

        foreach (var (encHex, rawHex) in map)
        {
            if (byte.TryParse(encHex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte enc) &&
                byte.TryParse(rawHex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte raw))
            {
                result[enc] = raw;
            }
        }
        return result;
    }

    /// <summary>
    /// Inverse map for encoding: PreSubstitutionByte -> EncodedByte (e.g. 0x3A ':' -> 0x23 '#').
    /// </summary>
    private static Dictionary<byte, byte> BuildEncodeSubstitutionMap(IReadOnlyDictionary<string, string>? map)
    {
        var result = new Dictionary<byte, byte>();
        if (map == null)
            return result;

        foreach (var (encHex, rawHex) in map)
        {
            if (byte.TryParse(encHex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte enc) &&
                byte.TryParse(rawHex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte raw))
            {
                result[raw] = enc;
            }
        }
        return result;
    }
}
