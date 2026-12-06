using System.Text;

namespace PrintCutStudio.Drivers.Utilities;

/// <summary>
/// Helpers for parsing binary hex frames and formatting raw cutter traffic as Hex and safe ASCII text.
/// </summary>
public static class HexFormatter
{
    public static byte[] ParseHexString(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex))
            return Array.Empty<byte>();

        var cleaned = new StringBuilder(hex.Length);
        var tokens = hex.Split(new[] { ' ', '\t', '\r', '\n', ',', ';', '-' }, StringSplitOptions.RemoveEmptyEntries);

        foreach (var rawToken in tokens)
        {
            var token = rawToken.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? rawToken[2..]
                : rawToken;
            cleaned.Append(token);
        }

        string hexDigits = cleaned.ToString();
        if (hexDigits.Length % 2 != 0)
            throw new FormatException($"Chuỗi Hex không hợp lệ (số ký tự lẻ): '{hex}'.");

        var bytes = new byte[hexDigits.Length / 2];
        for (int i = 0; i < bytes.Length; i++)
        {
            bytes[i] = Convert.ToByte(hexDigits.Substring(i * 2, 2), 16);
        }

        return bytes;
    }

    public static string ToCompactHex(ReadOnlySpan<byte> data, int maxBytes = 512)
    {
        if (data.IsEmpty)
            return string.Empty;

        int count = Math.Min(data.Length, maxBytes);
        var sb = new StringBuilder(count * 3 + 32);

        for (int i = 0; i < count; i++)
        {
            if (i > 0) sb.Append(' ');
            sb.Append(data[i].ToString("X2"));
        }

        if (data.Length > maxBytes)
            sb.Append($" ... (+{data.Length - maxBytes} bytes)");

        return sb.ToString();
    }

    public static string ToHexDump(ReadOnlySpan<byte> data, int maxBytes = 4096)
    {
        if (data.IsEmpty)
            return "(empty)";

        int count = Math.Min(data.Length, maxBytes);
        var sb = new StringBuilder(count * 4 + 64);

        for (int offset = 0; offset < count; offset += 16)
        {
            int lineLen = Math.Min(16, count - offset);
            sb.Append(offset.ToString("X4"));
            sb.Append(": ");

            for (int j = 0; j < 16; j++)
            {
                if (j < lineLen)
                    sb.Append(data[offset + j].ToString("X2")).Append(' ');
                else
                    sb.Append("   ");

                if (j == 7)
                    sb.Append(' ');
            }

            sb.Append(" | ");
            for (int j = 0; j < lineLen; j++)
            {
                byte b = data[offset + j];
                sb.Append(b is >= 0x20 and <= 0x7E ? (char)b : '.');
            }

            if (offset + 16 < count)
                sb.AppendLine();
        }

        if (data.Length > maxBytes)
        {
            sb.AppendLine();
            sb.Append($"... (truncated, total {data.Length} bytes)");
        }

        return sb.ToString();
    }

    public static string ToSafeAsciiText(ReadOnlySpan<byte> data, int maxBytes = 4096)
    {
        if (data.IsEmpty)
            return "(empty)";

        int count = Math.Min(data.Length, maxBytes);
        var sb = new StringBuilder(count + 32);

        for (int i = 0; i < count; i++)
        {
            byte b = data[i];
            switch (b)
            {
                case >= 0x20 and <= 0x7E:
                    sb.Append((char)b);
                    break;
                case 0x0D:
                    sb.Append("<CR>");
                    break;
                case 0x0A:
                    sb.Append("<LF>");
                    break;
                case 0x09:
                    sb.Append("<TAB>");
                    break;
                case 0x1B:
                    sb.Append("<ESC>");
                    break;
                case 0x00:
                    sb.Append("<NUL>");
                    break;
                default:
                    sb.Append($"<0x{b:X2}>");
                    break;
            }
        }

        if (data.Length > maxBytes)
            sb.Append($" ... (+{data.Length - maxBytes} bytes)");

        return sb.ToString();
    }
}
