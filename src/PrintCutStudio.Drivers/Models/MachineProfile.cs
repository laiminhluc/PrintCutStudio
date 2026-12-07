using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using PrintCutStudio.Core.Models;

namespace PrintCutStudio.Drivers.Models;

/// <summary>
/// Dynamic machine cutter profile stored as JSON under Profiles/*.json.
/// Supports independent protocol configurations for Circle marks and Corner-L marks within the same machine.
/// </summary>
public sealed class MachineProfile
{
    public string ProfileName { get; set; } = "Default_CCD_Cutter_A4";
    public string GroupName { get; set; } = string.Empty;
    public bool IsDefault { get; set; }
    public double UnitsPerMm { get; set; } = 40.0;

    [JsonIgnore]
    public string EffectiveGroupName => string.IsNullOrWhiteSpace(GroupName) ? "Mặc định" : GroupName.Trim();

    [JsonIgnore]
    public string DisplayNameWithDefault
    {
        get
        {
            string grp = string.IsNullOrWhiteSpace(GroupName) ? "" : $" [{GroupName.Trim()}]";
            return IsDefault ? $"★ {ProfileName}{grp} [Mặc định]" : $"{ProfileName}{grp}";
        }
    }

    [JsonIgnore]
    public string ToolbarDisplayName => IsDefault ? $"★ {ProfileName}" : ProfileName;

    [JsonIgnore]
    public string EndpointDisplayText => (Connection.Type ?? "TCP").Trim().ToUpperInvariant() switch
    {
        "COM" or "SERIAL" or "USB-COM" => $"COM {Connection.ComPort}",
        "RAW_PRINTER" or "RAW" or "PRINTER" or "USB_RAW" => string.IsNullOrWhiteSpace(Connection.WindowsPrinterName) ? "USB RAW Printer" : Connection.WindowsPrinterName,
        _ => $"{Connection.IpAddress?.Trim()}:{Connection.Port}"
    };
    public string Origin { get; set; } = "BottomLeft";
    public bool InvertX { get; set; } = false;
    public bool InvertY { get; set; } = false;
    public double OvercutMm { get; set; } = 0.4;

    /// <summary>
    /// Controls automatic 90° rotation of Portrait sheets (HeightMm &gt; WidthMm) into the cutter's
    /// physical feed axis (Long side = X feed, Short side = Y carriage) during PLT generation without
    /// altering the Canvas layout or printed PDF.
    /// Values: "None" (default), "Rotate90CCW" (feed Top edge first), "Rotate90CW" (feed Bottom edge first).
    /// </summary>
    public string PortraitFeedMode { get; set; } = "None";

    /// <summary>
    /// Optional physical carriage-width limit along machine Y-axis (mm), e.g., 330 mm for K8 Pro / B13 Plus.
    /// 0 disables the width warning (for unspecified/wide-format cutters).
    /// </summary>
    public double MaxCarriageWidthMm { get; set; } = 0.0;

    /// <summary>
    /// Optional maximum cutting / sheet-feed length along machine X-axis (mm), e.g., 490 mm for A3+ sheet-fed cutters.
    /// 0 disables the length limit (for roll-fed vinyl cutters or unlimited length).
    /// </summary>
    public double MaxFeedLengthMm { get; set; } = 0.0;

    public RegistrationMarksProfile RegistrationMarks { get; set; } = new();

    /// <summary>
    /// Primary/legacy protocol field (kept for 100% backward compatibility with existing B13 Plus &amp; K8 Pro JSON files).
    /// Treated as the Circle-mark protocol when CircleMarkProtocol is null.
    /// </summary>
    public ProtocolProfile Protocol { get; set; } = new();

    /// <summary>
    /// Protocol learned from a Circle-mark .PLT sample (e.g. 4 black Ø5mm circles).
    /// </summary>
    public ProtocolProfile? CircleMarkProtocol { get; set; }

    /// <summary>
    /// Protocol learned from a Corner-L mark .PLT sample (4 L-shaped corner registration marks).
    /// </summary>
    public ProtocolProfile? CornerLMarkProtocol { get; set; }

    public ConnectionProfile Connection { get; set; } = new();

    public bool HasProtocolForMarkType(RegistrationMarkType markType)
    {
        if (markType == RegistrationMarkType.CornerL)
            return CornerLMarkProtocol != null && !string.IsNullOrWhiteSpace(CornerLMarkProtocol.PenDownCmd);

        var circleProto = CircleMarkProtocol ?? Protocol;
        return circleProto != null && !string.IsNullOrWhiteSpace(circleProto.PenDownCmd);
    }

    public ProtocolProfile GetProtocolForMarkType(RegistrationMarkType markType)
    {
        if (markType == RegistrationMarkType.CornerL)
        {
            if (CornerLMarkProtocol != null && !string.IsNullOrWhiteSpace(CornerLMarkProtocol.PenDownCmd))
                return CornerLMarkProtocol;

            throw new InvalidOperationException(
                $"Máy '{ProfileName}' chưa có cấu hình cho Bon chữ L. Vui lòng nạp 1 file .PLT mẫu được xuất với bon chữ L để kích hoạt.");
        }

        return CircleMarkProtocol ?? Protocol;
    }

    public void SetProtocolForMarkType(RegistrationMarkType markType, ProtocolProfile protocol)
    {
        ArgumentNullException.ThrowIfNull(protocol);
        if (markType == RegistrationMarkType.CornerL)
        {
            CornerLMarkProtocol = protocol;
        }
        else
        {
            CircleMarkProtocol = protocol;
            Protocol = protocol;
        }
    }

    public RegistrationMarkSpec ToRegistrationMarkSpec()
    {
        var type = RegistrationMarks.Type?.Trim().ToLowerInvariant() switch
        {
            "cross" => RegistrationMarkType.Cross,
            "cornerl" or "corner_l" or "l" => RegistrationMarkType.CornerL,
            _ => RegistrationMarkType.Circle
        };

        return new RegistrationMarkSpec
        {
            Type = type,
            DiameterMm = RegistrationMarks.DiameterMm > 0 ? RegistrationMarks.DiameterMm : 5.0,
            MarginTopMm = RegistrationMarks.MarginTopMm ?? RegistrationMarks.MarginYMm,
            MarginBottomMm = RegistrationMarks.MarginBottomMm ?? RegistrationMarks.MarginYMm,
            MarginLeftMm = RegistrationMarks.MarginLeftMm ?? RegistrationMarks.MarginXMm,
            MarginRightMm = RegistrationMarks.MarginRightMm ?? RegistrationMarks.MarginXMm
        };
    }

    public string GetNormalizedEndpointKey()
    {
        string type = (Connection.Type ?? "TCP").Trim().ToUpperInvariant();
        return type switch
        {
            "COM" or "SERIAL" or "USB-COM" => $"COM:{(Connection.ComPort ?? string.Empty).Trim().ToUpperInvariant()}",
            "RAW_PRINTER" or "RAW" or "PRINTER" or "USB_RAW" => $"RAW:{(Connection.WindowsPrinterName ?? string.Empty).Trim().ToUpperInvariant()}",
            _ => $"TCP:{(Connection.IpAddress ?? string.Empty).Trim().ToUpperInvariant()}:{Connection.Port}"
        };
    }

    /// <summary>
    /// Evaluates a transformed machine-space paper sheet (WidthMm = X feed length, HeightMm = Y carriage width)
    /// against this cutter's customer-configured MaxCarriageWidthMm and MaxFeedLengthMm limits.
    /// </summary>
    public (bool ExceedsWidth, bool ExceedsLength, double CarriageWidthMm, double FeedLengthMm, string WarningText) EvaluateMachineSheetLimits(PaperSheet machinePaper)
    {
        double carriageW = machinePaper.HeightMm;
        double feedL = machinePaper.WidthMm;
        bool overW = MaxCarriageWidthMm > 1.0 && carriageW > MaxCarriageWidthMm + 0.5;
        bool overL = MaxFeedLengthMm > 1.0 && feedL > MaxFeedLengthMm + 0.5;

        if (!overW && !overL)
            return (false, false, carriageW, feedL, string.Empty);

        if (overW && overL)
        {
            return (true, true, carriageW, feedL,
                $"Vượt khổ ngang ({carriageW:0.#} > {MaxCarriageWidthMm:0.#} mm) & chiều dài ({feedL:0.#} > {MaxFeedLengthMm:0.#} mm)");
        }

        if (overW)
        {
            return (true, false, carriageW, feedL,
                $"Vượt khổ ngang thanh dao ({carriageW:0.#} > {MaxCarriageWidthMm:0.#} mm)");
        }

        return (false, true, carriageW, feedL,
            $"Vượt chiều dài cắt tối đa ({feedL:0.#} > {MaxFeedLengthMm:0.#} mm)");
    }

    /// <summary>
    /// Clones this profile (keeping both Circle &amp; Corner-L protocols, coordinate reference system, group, and max cutting size)
    /// while auto-incrementing the machine name (e.g. "K8 Pro 01" -> "K8 Pro 02") and IPv4 last octet (.201 -> .202)
    /// so print shops can add dozens of cutters of the same model in seconds.
    /// </summary>
    public MachineProfile CreateIncrementedClone(IReadOnlyCollection<MachineProfile> existingProfiles)
    {
        var clone = Clone();
        clone.IsDefault = false;

        var usedNames = new HashSet<string>(
            existingProfiles.Select(p => p.ProfileName.Trim()),
            StringComparer.OrdinalIgnoreCase);

        string rawName = string.IsNullOrWhiteSpace(ProfileName) ? "Machine" : ProfileName.Trim();
        var nameMatch = Regex.Match(rawName, @"^(.*?)(?:[\s_#-]+)(\d+)$");
        string baseName;
        int nextNum;
        int padDigits;

        if (nameMatch.Success && !string.IsNullOrWhiteSpace(nameMatch.Groups[1].Value))
        {
            baseName = nameMatch.Groups[1].Value.Trim();
            string numStr = nameMatch.Groups[2].Value;
            padDigits = numStr.Length;
            nextNum = int.TryParse(numStr, out int parsed) ? parsed + 1 : 2;
        }
        else
        {
            baseName = rawName;
            padDigits = 2;
            nextNum = 2;
        }

        string candidateName;
        do
        {
            string formattedNum = nextNum.ToString().PadLeft(padDigits, '0');
            candidateName = $"{baseName} {formattedNum}";
            nextNum++;
        }
        while (usedNames.Contains(candidateName));

        clone.ProfileName = candidateName;

        // Auto-increment last IPv4 octet when using TCP so the cloned machine doesn't collide with existing machines' IP:Port
        if (string.Equals(clone.Connection.Type, "TCP", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(clone.Connection.IpAddress))
        {
            var parts = clone.Connection.IpAddress.Trim().Split('.');
            if (parts.Length == 4 &&
                int.TryParse(parts[0], out int o0) && o0 is >= 1 and <= 255 &&
                int.TryParse(parts[1], out int o1) && o1 is >= 0 and <= 255 &&
                int.TryParse(parts[2], out int o2) && o2 is >= 0 and <= 255 &&
                int.TryParse(parts[3], out int o3) && o3 is >= 1 and <= 253)
            {
                string prefix = $"{o0}.{o1}.{o2}.";
                int port = clone.Connection.Port;
                var usedEndpoints = new HashSet<string>(
                    existingProfiles.Select(p => p.GetNormalizedEndpointKey()),
                    StringComparer.OrdinalIgnoreCase);

                for (int candOctet = o3 + 1; candOctet <= 254; candOctet++)
                {
                    string candIp = prefix + candOctet;
                    if (!usedEndpoints.Contains($"TCP:{candIp}:{port}"))
                    {
                        clone.Connection.IpAddress = candIp;
                        break;
                    }
                }
            }
        }

        return clone;
    }

    public MachineProfile Clone()
    {
        var json = JsonSerializer.Serialize(this);
        return JsonSerializer.Deserialize<MachineProfile>(json) ?? new MachineProfile();
    }

    public static MachineProfile CreateDefaultCcdA4Profile() => new()
    {
        ProfileName = "Default_CCD_Cutter_A4",
        UnitsPerMm = 40.0,
        Origin = "BottomLeft",
        InvertX = false,
        InvertY = false,
        OvercutMm = 0.4,
        RegistrationMarks = new RegistrationMarksProfile
        {
            Type = "Circle",
            DiameterMm = 5.0,
            MarginXMm = 10.0,
            MarginYMm = 10.0,
            MarginTopMm = 10.0,
            MarginBottomMm = 10.0,
            MarginLeftMm = 10.0,
            MarginRightMm = 10.0
        },
        Protocol = new ProtocolProfile
        {
            HeaderTemplate = "IN FSIZE{cut_w},{cut_h} CMD:32,{paper_w},{paper_h},{margin_x},{margin_y};CMD:18,1;CMD:103,5;CMD:35,2,1,0;TB26,{cut_w},{cut_h} ",
            PenUpCmd = "U{x},{y} ",
            PenDownCmd = "D{x},{y} ",
            FooterTemplate = "U{cut_w},0 @ @ ",
            PrefixHex = "",
            SuffixHex = ""
        },
        Connection = new ConnectionProfile
        {
            Type = "TCP",
            IpAddress = "192.168.1.100",
            Port = 9100,
            ComPort = "COM3",
            BaudRate = 9600,
            WindowsPrinterName = ""
        }
    };

    public static MachineProfile CreateStandardHpglProfile() => new()
    {
        ProfileName = "Standard_HPGL_Plotter",
        UnitsPerMm = 40.0,
        Origin = "BottomLeft",
        InvertX = false,
        InvertY = false,
        OvercutMm = 0.3,
        RegistrationMarks = new RegistrationMarksProfile
        {
            Type = "CornerL",
            DiameterMm = 5.0,
            MarginXMm = 10.0,
            MarginYMm = 10.0,
            MarginTopMm = 10.0,
            MarginBottomMm = 10.0,
            MarginLeftMm = 10.0,
            MarginRightMm = 10.0
        },
        Protocol = new ProtocolProfile
        {
            HeaderTemplate = "IN;SP1;",
            PenUpCmd = "PU{x},{y};",
            PenDownCmd = "PD{x},{y};",
            FooterTemplate = "PU0,0;SP0;",
            PrefixHex = "",
            SuffixHex = ""
        },
        Connection = new ConnectionProfile
        {
            Type = "COM",
            IpAddress = "192.168.1.101",
            Port = 9100,
            ComPort = "COM3",
            BaudRate = 9600,
            WindowsPrinterName = ""
        }
    };

    public override string ToString() => ProfileName;
}

public sealed class RegistrationMarksProfile
{
    public string Type { get; set; } = "Circle";
    public double DiameterMm { get; set; } = 5.0;
    public double MarginXMm { get; set; } = 10.0;
    public double MarginYMm { get; set; } = 10.0;
    public double? MarginTopMm { get; set; }
    public double? MarginBottomMm { get; set; }
    public double? MarginLeftMm { get; set; }
    public double? MarginRightMm { get; set; }
}

public sealed class ProtocolProfile
{
    public string HeaderTemplate { get; set; } =
        "IN FSIZE{cut_w},{cut_h} CMD:32,{paper_w},{paper_h},{margin_x},{margin_y};CMD:18,1;CMD:103,5;CMD:35,2,1,0;TB26,{cut_w},{cut_h} ";
    public string PenUpCmd { get; set; } = "U{x},{y} ";
    public string PenDownCmd { get; set; } = "D{x},{y} ";
    public string FooterTemplate { get; set; } = "U{cut_w},0 @ @ ";
    public string PrefixHex { get; set; } = "";
    public string SuffixHex { get; set; } = "";
    public string PayloadEncoding { get; set; } = "Plain";
    public int CipherKey { get; set; } = 0;
    public Dictionary<string, string> EncodedSubstitutions { get; set; } = new();
    public string MagicPrefix { get; set; } = "";
    public bool MultiPointPenDown { get; set; } = false;
}

public sealed class ConnectionProfile
{
    /// <summary>
    /// Supported values: "TCP", "COM", "RAW_PRINTER".
    /// </summary>
    public string Type { get; set; } = "TCP";
    public string IpAddress { get; set; } = "192.168.1.100";
    public int Port { get; set; } = 9100;
    public string ComPort { get; set; } = "COM3";
    public int BaudRate { get; set; } = 9600;
    public string WindowsPrinterName { get; set; } = "";
}
