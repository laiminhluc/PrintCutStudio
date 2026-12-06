using System.Text;

namespace PrintCutStudio.Drivers.Utilities;

/// <summary>
/// Encoder/decoder for SWFXR encrypted cutter PLT payloads (e.g., B13 Plus sheet-fed cutters).
/// Format: literal ASCII "SWFXR" prefix + body transformed by (byte ^ 0x08) with 0x3A (':') mapped to 0x23 ('#').
/// </summary>
public static class SwfxrCipher
{
    public const string MagicHeader = "SWFXR";
    public const string EncodingId = "SWFXR_XOR08";

    public static bool HasSwfxrMagic(ReadOnlySpan<byte> data)
    {
        return data.Length >= 5 &&
               data[0] == (byte)'S' &&
               data[1] == (byte)'W' &&
               data[2] == (byte)'F' &&
               data[3] == (byte)'X' &&
               data[4] == (byte)'R';
    }

    public static string DecodeBody(ReadOnlySpan<byte> encodedBody)
    {
        var chars = new char[encodedBody.Length];
        for (int i = 0; i < encodedBody.Length; i++)
        {
            byte c = encodedBody[i];
            if (c == 0x23) // '#' -> ':' before XOR 0x08 -> '2'
                c = 0x3A;
            chars[i] = (char)(c ^ 0x08);
        }
        return new string(chars);
    }

    public static byte[] EncodeBody(string plaintext)
    {
        byte[] ascii = Encoding.ASCII.GetBytes(plaintext);
        var encoded = new byte[ascii.Length];
        for (int i = 0; i < ascii.Length; i++)
        {
            byte e = (byte)(ascii[i] ^ 0x08);
            if (e == 0x3A) // ':' -> '#'
                e = 0x23;
            encoded[i] = e;
        }
        return encoded;
    }
}
