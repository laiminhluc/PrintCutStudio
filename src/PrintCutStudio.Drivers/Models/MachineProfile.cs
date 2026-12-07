using System.Text.Json;
using System.Text.Json.Serialization;
using PrintCutStudio.Core.Models;

namespace PrintCutStudio.Drivers.Models;

/// <summary>
/// Dynamic machine cutter profile stored as JSON under Profiles/*.json.
/// Supports independent protocol configurations for Circle marks and Corner-L marks within the same machine.
/// </summary>
public sealed class MachineProfile
{
    public string ProfileName { get; set; } = "Default_CCD_Cutter_A4";
    public bool IsDefault { get; set; }
    public double UnitsPerMm { get; set; } = 40.0;

    [JsonIgnore]
    public string DisplayNameWithDefault => IsDefault ? $"★ {ProfileName} [Mặc định]" : ProfileName;

    [JsonIgnore]
    public string ToolbarDisplayName => IsDefault ? $"★ {ProfileName}" : ProfileName;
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
