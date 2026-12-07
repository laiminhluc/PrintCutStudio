using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using PrintCutStudio.Core.Models;
using PrintCutStudio.Drivers.Models;
using PrintCutStudio.Drivers.Utilities;

namespace PrintCutStudio.Drivers.Profiles;

public enum DetectionConfidence
{
    /// <summary>Known machine family (K8 Pro, B13 Plus) or self-describing scale/header, or calibrated via 2 files.</summary>
    High,
    /// <summary>Commands decoded via Tier 1, but scale/paper was not declared in header (2-file calibration recommended).</summary>
    Medium,
    /// <summary>Unrecognized or unfamiliar PLT structure — requires Tier 2 (2-file calibration).</summary>
    Unknown
}

public sealed record PltAnalysisResult(
    MachineProfile SuggestedProfile,
    CutJob? PreviewCutJob,
    string DetectedProtocolFamily,
    int MoveCommandCount,
    int CutPathCount,
    string DetectedPaperLabel,
    IReadOnlyList<string> DiagnosticNotes,
    DetectionConfidence Confidence = DetectionConfidence.High,
    bool SuggestTwoFileCalibration = false);

internal sealed record DecodedPltBody(
    string BodyText,
    string PayloadEncoding,
    int CipherKey,
    Dictionary<string, string> EncodedSubstitutions,
    string MagicPrefix,
    string PrefixHex,
    string SuffixHex,
    string Family,
    List<PltMoveCommand> Moves,
    double Score);

internal readonly record struct PltMoveCommand(
    bool IsPenUp,
    IReadOnlyList<(double X, double Y)> Points,
    int Index,
    int Length,
    string Verb,
    string Separator,
    string Suffix,
    bool IsGCode = false);

/// <summary>
/// Tier 1 automatic PLT analyzer supporting:
/// - Known high-confidence families: K8 Pro (CCD-PLT U/D), B13 Plus (SWFXR XOR-08), HPGL (PU/PD), GP-GL (M/D), G-Code (G0/G1)
/// - Tier 1 Auto-Cipher Scanner: brute-forces single-byte XOR (0x01..0xFF) and byte Shift (0x01..0xFF)
///   with optional magic prefix (0..8 bytes) and single-character digit substitution repair.
/// </summary>
public static partial class PltProfileAnalyzer
{
    private static readonly (string Name, double WidthMm, double HeightMm)[] StandardPapers =
    {
        ("A4 Landscape (297×210 mm)", 297.0, 210.0),
        ("A4 Portrait (210×297 mm)", 210.0, 297.0),
        ("A3 Landscape (420×297 mm)", 420.0, 297.0),
        ("A3 Portrait (297×420 mm)", 297.0, 420.0),
        ("A3+ (483×329 mm)", 483.0, 329.0),
        ("SRA3 (450×320 mm)", 450.0, 320.0),
        ("Letter Landscape (279.4×215.9 mm)", 279.4, 215.9),
        ("Letter Portrait (215.9×279.4 mm)", 215.9, 279.4)
    };

    private static readonly int[] CandidateMagicPrefixLengths = { 0, 5, 4, 3, 6, 8 };

    public static PltAnalysisResult AnalyzeFile(string filePath, string? profileNameOverride = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        byte[] bytes = File.ReadAllBytes(filePath);
        string defaultName = Path.GetFileNameWithoutExtension(filePath);
        return AnalyzeBytes(bytes, profileNameOverride ?? defaultName);
    }

    public static PltAnalysisResult AnalyzeBytes(byte[] rawBytes, string? suggestedName = null)
    {
        ArgumentNullException.ThrowIfNull(rawBytes);
        if (rawBytes.Length == 0)
            throw new InvalidOperationException("File .PLT trống (0 bytes), không thể phân tích.");

        var notes = new List<string>();
        var decoded = TryDecodeSingleFile(rawBytes, notes);

        if (decoded == null || decoded.Moves.Count < 2)
        {
            throw new UnrecognizedPltException(
                "File .PLT này không thuộc cấu trúc quen thuộc (như K8 Pro, B13 Plus, HPGL, G-Code) hoặc dùng kiểu mã hóa/định dạng lạ. " +
                "Vui lòng chuyển sang chế độ học bằng 2 file mẫu chuẩn (50×50mm và 100×100mm) để phần mềm tự đối chiếu.");
        }

        return BuildResultFromDecoded(decoded, suggestedName, notes, calibratedUnitsPerMm: null, forcedHighConfidence: false);
    }

    internal static DecodedPltBody? TryDecodeSingleFile(byte[] rawBytes, List<string> notes)
    {
        var (bodyStart, bodyEnd, prefixHex, suffixHex) = StripBinaryFraming(rawBytes);
        if (bodyStart >= bodyEnd)
            return null;

        if (!string.IsNullOrEmpty(prefixHex))
            notes.Add($"Phát hiện binary PrefixHex ({bodyStart} B): {prefixHex}");
        if (!string.IsNullOrEmpty(suffixHex))
            notes.Add($"Phát hiện binary SuffixHex ({rawBytes.Length - bodyEnd} B): {suffixHex}");

        ReadOnlySpan<byte> bodySpan = rawBytes.AsSpan(bodyStart, bodyEnd - bodyStart);

        // 1. Fast Path A: SWFXR (B13 Plus)
        if (SwfxrCipher.HasSwfxrMagic(bodySpan))
        {
            string swfxrText = SwfxrCipher.DecodeBody(bodySpan[5..]);
            var (fam, moves, score) = DetectMoveCommands(swfxrText);
            if (moves.Count >= 2)
            {
                notes.Add("Phát hiện định dạng SWFXR (XOR 0x08 — dòng máy B13 Plus).");
                return new DecodedPltBody(
                    BodyText: swfxrText,
                    PayloadEncoding: SwfxrCipher.EncodingId,
                    CipherKey: 0x08,
                    EncodedSubstitutions: new Dictionary<string, string> { ["23"] = "3A" },
                    MagicPrefix: SwfxrCipher.MagicHeader,
                    PrefixHex: prefixHex,
                    SuffixHex: suffixHex,
                    Family: "SWFXR (B13 Plus XOR-08)",
                    Moves: moves,
                    Score: score + 1000);
            }
        }

        // 2. Fast Path B: Plain ASCII (K8 Pro CCD-PLT, HPGL, GP-GL, G-Code)
        string plainText = Encoding.ASCII.GetString(bodySpan);
        if (ComputePrintableRatio(plainText) >= 0.94)
        {
            var (fam, moves, score) = DetectMoveCommands(plainText);
            if (moves.Count >= 2)
            {
                notes.Add($"Nhận diện họ giao thức ASCII: {fam} ({moves.Count} lệnh tọa độ).");
                return new DecodedPltBody(
                    BodyText: plainText,
                    PayloadEncoding: GenericByteCipher.PlainEncoding,
                    CipherKey: 0,
                    EncodedSubstitutions: new Dictionary<string, string>(),
                    MagicPrefix: string.Empty,
                    PrefixHex: prefixHex,
                    SuffixHex: suffixHex,
                    Family: fam,
                    Moves: moves,
                    Score: score + 500);
            }
        }

        // 3. Tier 1 Auto-Cipher Scanner (XOR 0x01..0xFF & SHIFT 0x01..0xFF with optional MagicPrefix 0..8 bytes)
        // Test full rawBytes first (so valid ciphered bytes like ';' ^ 0x2A = 0x11 aren't stripped prematurely),
        // then also test stripped bodySpan (for files with unencoded trailing CR/LF/EOT like 0x0D).
        var crackedFull = AutoScanCipher(rawBytes.AsSpan(), string.Empty, string.Empty);
        var cracked = crackedFull ?? ((bodyStart > 0 || bodyEnd < rawBytes.Length)
            ? AutoScanCipher(bodySpan, prefixHex, suffixHex)
            : null);

        if (cracked != null)
        {
            string subInfo = cracked.EncodedSubstitutions.Count > 0
                ? $", thay thế {string.Join(", ", cracked.EncodedSubstitutions.Select(kv => $"0x{kv.Key}->0x{kv.Value}"))}"
                : string.Empty;
            string magicInfo = string.IsNullOrEmpty(cracked.MagicPrefix) ? string.Empty : $", prefix '{cracked.MagicPrefix}'";
            notes.Add($"Tầng 1 tự giải mã thành công: {cracked.PayloadEncoding} (key=0x{cracked.CipherKey:X2}{magicInfo}{subInfo}) -> {cracked.Family}.");
            return cracked;
        }

        return null;
    }

    internal static DecodedPltBody? AutoScanCipher(ReadOnlySpan<byte> bodySpan, string prefixHex, string suffixHex)
    {
        DecodedPltBody? best = null;
        int sampleLen = Math.Min(bodySpan.Length, 320);

        foreach (int magicLen in CandidateMagicPrefixLengths)
        {
            if (bodySpan.Length <= magicLen + 12)
                continue;

            // Only consider a non-zero magic prefix if all prefix bytes are printable uppercase letters/digits
            if (magicLen > 0 && !IsValidMagicPrefix(bodySpan[..magicLen]))
                continue;

            string magicPrefix = magicLen > 0 ? Encoding.ASCII.GetString(bodySpan[..magicLen]) : string.Empty;
            var payloadSpan = bodySpan[magicLen..];
            int checkLen = Math.Min(payloadSpan.Length, sampleLen);

            // Scan XOR keys 1..255
            for (int key = 1; key <= 255; key++)
            {
                if (!PassesFastPrintableFilter(payloadSpan[..checkLen], isXor: true, (byte)key))
                    continue;

                string candidateText = GenericByteCipher.Decode(payloadSpan, GenericByteCipher.XorEncoding, key);
                var subs = new Dictionary<string, string>();
                var (fam, moves, score) = DetectMoveCommands(candidateText);

                // If printable is great but some single symbol broke digit runs (like '#' for '2' in SWFXR), try auto-repair
                if (moves.Count < 2 || score < 30)
                {
                    var repaired = TryRepairSingleDigitSubstitution(payloadSpan, isXor: true, (byte)key);
                    if (repaired != null && repaired.Value.Score > score)
                    {
                        candidateText = repaired.Value.DecodedText;
                        fam = repaired.Value.Family;
                        moves = repaired.Value.Moves;
                        score = repaired.Value.Score;
                        subs = repaired.Value.Substitutions;
                    }
                }

                if (moves.Count >= 2 && score >= 25 && ComputePrintableRatio(candidateText) >= 0.98)
                {
                    double adjustedScore = score + ScoreHeaderBoundary(candidateText) - magicLen * 0.25;
                    if (best == null || adjustedScore > best.Score)
                    {
                        best = new DecodedPltBody(
                            BodyText: candidateText,
                            PayloadEncoding: GenericByteCipher.XorEncoding,
                            CipherKey: key,
                            EncodedSubstitutions: subs,
                            MagicPrefix: magicPrefix,
                            PrefixHex: prefixHex,
                            SuffixHex: suffixHex,
                            Family: $"Auto-XOR 0x{key:X2} / {fam}",
                            Moves: moves,
                            Score: adjustedScore);
                    }
                }
            }

            // Scan SHIFT keys 1..255
            for (int key = 1; key <= 255; key++)
            {
                if (!PassesFastPrintableFilter(payloadSpan[..checkLen], isXor: false, (byte)key))
                    continue;

                string candidateText = GenericByteCipher.Decode(payloadSpan, GenericByteCipher.ShiftEncoding, key);
                var (fam, moves, score) = DetectMoveCommands(candidateText);

                if (moves.Count >= 2 && score >= 25 && ComputePrintableRatio(candidateText) >= 0.98)
                {
                    double adjustedScore = score + ScoreHeaderBoundary(candidateText) - magicLen * 0.25;
                    if (best == null || adjustedScore > best.Score)
                    {
                        best = new DecodedPltBody(
                            BodyText: candidateText,
                            PayloadEncoding: GenericByteCipher.ShiftEncoding,
                            CipherKey: key,
                            EncodedSubstitutions: new Dictionary<string, string>(),
                            MagicPrefix: magicPrefix,
                            PrefixHex: prefixHex,
                            SuffixHex: suffixHex,
                            Family: $"Auto-SHIFT +{key} / {fam}",
                            Moves: moves,
                            Score: adjustedScore);
                    }
                }
            }
        }

        return best;
    }

    private static double ScoreHeaderBoundary(string decodedText)
    {
        if (string.IsNullOrWhiteSpace(decodedText))
            return 0;

        string trimmed = decodedText.TrimStart();
        string[] knownStarts = { "IN ", "IN;", "FSIZE", "SP", "PU", "PD", "U", "G21", "G90", "G0", "START", "CMD:" };
        foreach (var token in knownStarts)
        {
            if (trimmed.StartsWith(token, StringComparison.OrdinalIgnoreCase))
                return 18.0;
        }
        if (char.IsDigit(trimmed[0]))
            return 10.0;
        return 0;
    }

    private static (string DecodedText, string Family, List<PltMoveCommand> Moves, double Score, Dictionary<string, string> Substitutions)?
        TryRepairSingleDigitSubstitution(ReadOnlySpan<byte> payloadSpan, bool isXor, byte key)
    {
        // Decode raw first and look for a frequent non-alphanumeric symbol embedded inside digit sequences (e.g., 11+40)
        string rawDec = GenericByteCipher.Decode(payloadSpan, isXor ? GenericByteCipher.XorEncoding : GenericByteCipher.ShiftEncoding, key);
        var suspectCounts = new Dictionary<char, int>();

        for (int i = 1; i < rawDec.Length - 1; i++)
        {
            char c = rawDec[i];
            if (char.IsDigit(c) || c == ',' || c == ' ' || c == ';' || c == '.' || c == '-' || char.IsLetter(c))
                continue;

            if (char.IsDigit(rawDec[i - 1]) || char.IsDigit(rawDec[i + 1]))
            {
                suspectCounts[c] = suspectCounts.GetValueOrDefault(c) + 1;
            }
        }

        if (suspectCounts.Count == 0)
            return null;

        char topSuspect = suspectCounts.OrderByDescending(kv => kv.Value).First().Key;
        byte encodedSuspect = isXor ? (byte)(topSuspect ^ key) : (byte)((topSuspect + key) & 0xFF);

        // Find digits missing from rawDec (or test 0..9)
        var missingDigits = Enumerable.Range(0, 10)
            .Select(d => (char)('0' + d))
            .Where(d => !rawDec.Contains(d))
            .ToList();

        var digitsToTest = missingDigits.Count > 0 ? missingDigits : "0123456789".ToList();
        (string DecodedText, string Family, List<PltMoveCommand> Moves, double Score, Dictionary<string, string> Substitutions)? best = null;

        foreach (char digit in digitsToTest)
        {
            byte rawCipherForDigit = isXor ? (byte)(digit ^ key) : (byte)((digit + key) & 0xFF);
            var subMap = new Dictionary<string, string>
            {
                [encodedSuspect.ToString("X2")] = rawCipherForDigit.ToString("X2")
            };

            string candidate = GenericByteCipher.Decode(
                payloadSpan,
                isXor ? GenericByteCipher.XorEncoding : GenericByteCipher.ShiftEncoding,
                key,
                subMap);

            var (fam, moves, score) = DetectMoveCommands(candidate);
            if (moves.Count >= 2 && (best == null || score > best.Value.Score))
            {
                best = (candidate, fam, moves, score, subMap);
            }
        }

        return best;
    }

    internal static PltAnalysisResult BuildResultFromDecoded(
        DecodedPltBody decoded,
        string? suggestedName,
        List<string> notes,
        double? calibratedUnitsPerMm,
        bool forcedHighConfidence,
        int? overrideHeaderEndMoveIndex = null,
        string? overrideRawFooter = null)
    {
        string body = decoded.BodyText;
        var moves = decoded.Moves;

        bool multiPointPenDown = !moves.Any(m => m.IsGCode) && moves.Any(m => !m.IsPenUp && m.Points.Count > 1);
        var sampleUp = moves.FirstOrDefault(m => m.IsPenUp);
        var sampleDown = moves.FirstOrDefault(m => !m.IsPenUp);

        string penUpCmd, penDownCmd;
        if (moves.Any(m => m.IsGCode))
        {
            string upVerb = !string.IsNullOrEmpty(sampleUp.Verb) ? sampleUp.Verb : "G0";
            string downVerb = !string.IsNullOrEmpty(sampleDown.Verb) ? sampleDown.Verb : "G1";
            string suffix = !string.IsNullOrEmpty(sampleDown.Suffix) ? sampleDown.Suffix : "\r\n";
            penUpCmd = $"{upVerb} X{{x}} Y{{y}}{suffix}";
            penDownCmd = $"{downVerb} X{{x}} Y{{y}}{suffix}";
        }
        else
        {
            string upVerb = !string.IsNullOrEmpty(sampleUp.Verb) ? sampleUp.Verb : (decoded.Family.Contains("HPGL") ? "PU" : "U");
            string downVerb = !string.IsNullOrEmpty(sampleDown.Verb) ? sampleDown.Verb : (decoded.Family.Contains("HPGL") ? "PD" : "D");
            string coordSep = !string.IsNullOrEmpty(sampleDown.Separator) ? sampleDown.Separator : ",";
            string cmdSuffix = sampleDown.Length > 0 ? sampleDown.Suffix : sampleUp.Suffix;
            penUpCmd = $"{upVerb}{{x}}{coordSep}{{y}}{cmdSuffix}";
            penDownCmd = $"{downVerb}{{x}}{coordSep}{{y}}{cmdSuffix}";
        }

        int headerEndMoveIndex = overrideHeaderEndMoveIndex ?? 0;
        long? cutWUnits = null, cutHUnits = null;
        long? paperWUnits = null, paperHUnits = null, marginXUnits = null, marginYUnits = null;
        double markDiameterMm = 5.0;

        string initialHeader = body[..moves[0].Index];

        var fsizeMatch = FsizeRegex().Match(initialHeader);
        if (fsizeMatch.Success)
        {
            cutWUnits = long.Parse(fsizeMatch.Groups[1].Value, CultureInfo.InvariantCulture);
            cutHUnits = long.Parse(fsizeMatch.Groups[2].Value, CultureInfo.InvariantCulture);
        }

        var cmd32Match = Cmd32Regex().Match(initialHeader);
        if (cmd32Match.Success)
        {
            paperWUnits = long.Parse(cmd32Match.Groups[1].Value, CultureInfo.InvariantCulture);
            paperHUnits = long.Parse(cmd32Match.Groups[2].Value, CultureInfo.InvariantCulture);
            marginXUnits = long.Parse(cmd32Match.Groups[3].Value, CultureInfo.InvariantCulture);
            marginYUnits = long.Parse(cmd32Match.Groups[4].Value, CultureInfo.InvariantCulture);
        }

        var cmd103Match = Cmd103Regex().Match(initialHeader);
        if (cmd103Match.Success &&
            double.TryParse(cmd103Match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedDia) &&
            parsedDia is >= 1.0 and <= 30.0)
        {
            markDiameterMm = parsedDia;
        }

        var swfxrPaperMatch = SwfxrPaperRegex().Match(initialHeader);
        if (!paperWUnits.HasValue && swfxrPaperMatch.Success)
        {
            paperWUnits = long.Parse(swfxrPaperMatch.Groups[1].Value, CultureInfo.InvariantCulture);
            paperHUnits = long.Parse(swfxrPaperMatch.Groups[2].Value, CultureInfo.InvariantCulture);
        }

        if (!overrideHeaderEndMoveIndex.HasValue &&
            moves.Count >= 2 && IsOriginCcdFrame(moves[0], moves[1], out long frameW, out long frameH))
        {
            cutWUnits ??= frameW;
            cutHUnits ??= frameH;
            headerEndMoveIndex = 2;
            notes.Add($"Phát hiện khung định vị bon CCD: {frameW}×{frameH} units.");

            if (moves.Count >= 4 && IsOriginBladeTick(moves[2], moves[3]))
            {
                headerEndMoveIndex = 4;
                notes.Add("Giữ nét mồi dao tại góc gốc trong HeaderTemplate.");
            }
        }

        if (paperWUnits.HasValue && cutWUnits.HasValue && !marginXUnits.HasValue && paperWUnits > cutWUnits)
            marginXUnits = (paperWUnits.Value - cutWUnits.Value) / 2;
        if (paperHUnits.HasValue && cutHUnits.HasValue && !marginYUnits.HasValue && paperHUnits > cutHUnits)
            marginYUnits = (paperHUnits.Value - cutHUnits.Value) / 2;

        string rawHeader = headerEndMoveIndex < moves.Count
            ? body[..moves[headerEndMoveIndex].Index]
            : initialHeader;

        int lastDownListIdx = moves.FindLastIndex(m => !m.IsPenUp);
        string rawFooter = overrideRawFooter ?? (lastDownListIdx >= 0
            ? body[(moves[lastDownListIdx].Index + moves[lastDownListIdx].Length)..]
            : string.Empty);

        bool isGCode = moves.Any(m => m.IsGCode);
        bool hasExplicitScaleMetadata = paperWUnits.HasValue || cutWUnits.HasValue || (isGCode && initialHeader.Contains("G21", StringComparison.OrdinalIgnoreCase));

        double unitsPerMm;
        double paperWmm, paperHmm;
        string paperLabel;

        if (calibratedUnitsPerMm.HasValue && calibratedUnitsPerMm.Value > 0)
        {
            unitsPerMm = calibratedUnitsPerMm.Value;
            paperWmm = paperWUnits.HasValue ? Math.Round(paperWUnits.Value / unitsPerMm, 1) : 297.0;
            paperHmm = paperHUnits.HasValue ? Math.Round(paperHUnits.Value / unitsPerMm, 1) : 210.0;
            paperLabel = MatchStandardPaperLabel(paperWmm, paperHmm);
        }
        else if (isGCode)
        {
            unitsPerMm = 1.0;
            paperWmm = 297.0;
            paperHmm = 210.0;
            paperLabel = "A4 (297×210 mm)";
            notes.Add("G-Code hệ milimét (1.0 unit/mm).");
        }
        else
        {
            (unitsPerMm, paperWmm, paperHmm, paperLabel) = InferScaleAndPaper(paperWUnits, paperHUnits, cutWUnits, cutHUnits, notes);
        }

        double marginXMm = marginXUnits.HasValue ? Math.Round(marginXUnits.Value / unitsPerMm, 2) : 10.0;
        double marginYMm = marginYUnits.HasValue ? Math.Round(marginYUnits.Value / unitsPerMm, 2) : 10.0;

        string headerTemplate = ParameterizeHeader(rawHeader, cutWUnits, cutHUnits, paperWUnits, paperHUnits, marginXUnits, marginYUnits);
        string footerTemplate = ParameterizeFooter(rawFooter, cutWUnits, cutHUnits, paperWUnits, paperHUnits);

        var (polylines, detectedOvercutMm) = ReconstructPathsAndEstimateOvercut(moves, headerEndMoveIndex, lastDownListIdx, unitsPerMm, notes);

        string cleanProfileName = string.IsNullOrWhiteSpace(suggestedName)
            ? $"Cutter_{DateTime.Now:yyyyMMdd_HHmm}"
            : ProfileRepository.SanitizeFileName(suggestedName);

        bool isSheetFedLandscapeCutter = paperWmm > paperHmm + 1.0 &&
            (decoded.PayloadEncoding == SwfxrCipher.EncodingId || (fsizeMatch.Success && cmd32Match.Success));
        if (isSheetFedLandscapeCutter)
            notes.Add("Tự động bật xoay khổ dọc 270° (Rotate90CW — mép DƯỚI vào máy trước, góc Dưới-Phải là Home X=0, Y=0).");

        var profile = new MachineProfile
        {
            ProfileName = cleanProfileName,
            UnitsPerMm = unitsPerMm,
            Origin = "BottomLeft",
            InvertX = false,
            InvertY = false,
            OvercutMm = detectedOvercutMm,
            PortraitFeedMode = isSheetFedLandscapeCutter ? "Rotate90CW" : "None",
            MaxCarriageWidthMm = isSheetFedLandscapeCutter ? 330.0 : 0.0,
            RegistrationMarks = new RegistrationMarksProfile
            {
                Type = "Circle",
                DiameterMm = markDiameterMm,
                MarginXMm = marginXMm,
                MarginYMm = marginYMm
            },
            Protocol = new ProtocolProfile
            {
                HeaderTemplate = headerTemplate,
                PenUpCmd = penUpCmd,
                PenDownCmd = penDownCmd,
                FooterTemplate = footerTemplate,
                PrefixHex = decoded.PrefixHex,
                SuffixHex = decoded.SuffixHex,
                PayloadEncoding = decoded.PayloadEncoding,
                CipherKey = decoded.CipherKey,
                EncodedSubstitutions = new Dictionary<string, string>(decoded.EncodedSubstitutions),
                MagicPrefix = decoded.MagicPrefix,
                MultiPointPenDown = multiPointPenDown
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

        var previewPaper = new PaperSheet
        {
            Name = paperLabel,
            WidthMm = paperWmm,
            HeightMm = paperHmm,
            MarginXMm = marginXMm,
            MarginYMm = marginYMm
        };

        var previewJob = new CutJob
        {
            Name = cleanProfileName,
            Paper = previewPaper,
            RegistrationMarks = profile.ToRegistrationMarkSpec(),
            CutPaths = polylines
        };

        // Determine confidence: K8 Pro (FSIZE/CMD:32), B13 Plus (SWFXR), or 2-file calibrated => High;
        // unfamiliar machine with no explicit header scale => Medium + recommend 2-file calibration
        bool isKnownSignature = decoded.PayloadEncoding == SwfxrCipher.EncodingId ||
                                (fsizeMatch.Success && cmd32Match.Success);

        var confidence = (forcedHighConfidence || isKnownSignature || hasExplicitScaleMetadata)
            ? DetectionConfidence.High
            : DetectionConfidence.Medium;

        bool suggestTwoFile = confidence != DetectionConfidence.High;

        return new PltAnalysisResult(
            SuggestedProfile: profile,
            PreviewCutJob: previewJob,
            DetectedProtocolFamily: decoded.Family,
            MoveCommandCount: moves.Count,
            CutPathCount: polylines.Count,
            DetectedPaperLabel: paperLabel,
            DiagnosticNotes: notes,
            Confidence: confidence,
            SuggestTwoFileCalibration: suggestTwoFile);
    }

    internal static (int BodyStart, int BodyEnd, string PrefixHex, string SuffixHex) StripBinaryFraming(byte[] rawBytes)
    {
        int bodyStart = 0;
        while (bodyStart < rawBytes.Length)
        {
            byte b = rawBytes[bodyStart];
            if (b == 0x1B)
            {
                bodyStart = Math.Min(rawBytes.Length, bodyStart + 2);
                continue;
            }
            if (!IsBodyByte(b))
            {
                bodyStart++;
                continue;
            }
            break;
        }

        int bodyEnd = rawBytes.Length;
        while (bodyEnd > bodyStart && !IsBodyByte(rawBytes[bodyEnd - 1]))
            bodyEnd--;

        // Only treat leading/trailing bytes as binary framing if they actually look non-printable (e.g. control chars)
        string prefixHex = bodyStart > 0 ? HexFormatter.ToCompactHex(rawBytes.AsSpan(0, bodyStart), bodyStart) : string.Empty;
        string suffixHex = bodyEnd < rawBytes.Length ? HexFormatter.ToCompactHex(rawBytes.AsSpan(bodyEnd), rawBytes.Length - bodyEnd) : string.Empty;
        return (bodyStart, bodyEnd, prefixHex, suffixHex);
    }

    private static bool IsBodyByte(byte b) => b is >= 0x20 and <= 0x7E || b == 0x09;

    private static bool IsValidMagicPrefix(ReadOnlySpan<byte> prefix)
    {
        foreach (byte b in prefix)
        {
            bool ok = (b is >= (byte)'A' and <= (byte)'Z') || (b is >= (byte)'0' and <= (byte)'9') || b == (byte)'_';
            if (!ok) return false;
        }
        return true;
    }

    private static bool PassesFastPrintableFilter(ReadOnlySpan<byte> sample, bool isXor, byte key)
    {
        if (sample.IsEmpty)
            return false;

        int printable = 0;
        for (int i = 0; i < sample.Length; i++)
        {
            byte dec = isXor ? (byte)(sample[i] ^ key) : (byte)((sample[i] - key) & 0xFF);
            if (dec is >= 0x20 and <= 0x7E || dec == 0x0D || dec == 0x0A || dec == 0x09)
                printable++;
        }

        return (double)printable / sample.Length >= 0.94;
    }

    private static double ComputePrintableRatio(string text)
    {
        if (string.IsNullOrEmpty(text))
            return 0;
        int ok = 0;
        foreach (char c in text)
        {
            if (c is >= (char)0x20 and <= (char)0x7E || c == '\r' || c == '\n' || c == '\t')
                ok++;
        }
        return (double)ok / text.Length;
    }

    internal static (string Family, List<PltMoveCommand> Moves, double Score) DetectMoveCommands(string body)
    {
        var hpgl = ParsePairMoves(HpglMultiMoveRegex().Matches(body), upVerb: "PU");
        if (hpgl.Count >= 2)
            return ("HPGL (PU/PD)", hpgl, ScoreMoveList(hpgl, body.Length));

        var ud = ParsePairMoves(UdMultiMoveRegex().Matches(body), upVerb: "U");
        if (ud.Count >= 2)
            return ("CCD-PLT (U/D)", ud, ScoreMoveList(ud, body.Length));

        var gpgl = ParsePairMoves(GpglMultiMoveRegex().Matches(body), upVerb: "M");
        if (gpgl.Count >= 2)
            return ("GP-GL (M/D)", gpgl, ScoreMoveList(gpgl, body.Length));

        var gcode = ParseGCodeMoves(GCodeMoveRegex().Matches(body));
        if (gcode.Count >= 2)
            return ("G-Code (G0/G1)", gcode, ScoreMoveList(gcode, body.Length));

        return ("Unknown", new List<PltMoveCommand>(), 0);
    }

    private static List<PltMoveCommand> ParsePairMoves(MatchCollection matches, string upVerb)
    {
        var list = new List<PltMoveCommand>(matches.Count);
        foreach (Match m in matches)
        {
            string verb = m.Groups[1].Value;
            string coordsRaw = m.Groups[2].Value;
            string suffix = m.Groups[3].Value;

            var nums = NumberRegex().Matches(coordsRaw);
            if (nums.Count < 2 || nums.Count % 2 != 0)
                continue;

            var pts = new List<(double X, double Y)>(nums.Count / 2);
            for (int i = 0; i < nums.Count; i += 2)
            {
                double x = double.Parse(nums[i].Value, CultureInfo.InvariantCulture);
                double y = double.Parse(nums[i + 1].Value, CultureInfo.InvariantCulture);
                pts.Add((x, y));
            }

            bool isUp = verb.Equals(upVerb, StringComparison.OrdinalIgnoreCase);
            list.Add(new PltMoveCommand(
                IsPenUp: isUp,
                Points: pts,
                Index: m.Index,
                Length: m.Length,
                Verb: verb,
                Separator: ",",
                Suffix: suffix));
        }

        return list;
    }

    private static List<PltMoveCommand> ParseGCodeMoves(MatchCollection matches)
    {
        var list = new List<PltMoveCommand>(matches.Count);
        foreach (Match m in matches)
        {
            string verb = m.Groups[1].Value.ToUpperInvariant();
            double x = double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            double y = double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
            string suffix = m.Groups[4].Value;
            bool isUp = verb is "G0" or "G00";

            list.Add(new PltMoveCommand(
                IsPenUp: isUp,
                Points: new[] { (x, y) },
                Index: m.Index,
                Length: m.Length,
                Verb: verb,
                Separator: " ",
                Suffix: string.IsNullOrEmpty(suffix) ? "\r\n" : suffix,
                IsGCode: true));
        }
        return list;
    }

    private static double ScoreMoveList(List<PltMoveCommand> moves, int bodyLength)
    {
        if (moves.Count < 2 || bodyLength <= 0)
            return 0;

        bool hasUp = moves.Any(m => m.IsPenUp);
        bool hasDown = moves.Any(m => !m.IsPenUp);
        if (!hasUp || !hasDown)
            return 0;

        int matchedChars = moves.Sum(m => m.Length);
        double coverage = (double)matchedChars / bodyLength;
        int totalPoints = moves.Sum(m => m.Points.Count);

        return coverage * 100.0 + Math.Min(totalPoints, 50) * 1.5;
    }

    internal static bool IsOriginCcdFrame(PltMoveCommand m0, PltMoveCommand m1, out long widthUnits, out long heightUnits)
    {
        widthUnits = 0;
        heightUnits = 0;
        if (!m0.IsPenUp || m1.IsPenUp || m0.Points.Count != 1 || m1.Points.Count != 4)
            return false;

        var p0 = m0.Points[0];
        if (Math.Abs(p0.X) > 0.01 || Math.Abs(p0.Y) > 0.01)
            return false;

        var last = m1.Points[^1];
        if (Math.Abs(last.X) > 0.01 || Math.Abs(last.Y) > 0.01)
            return false;

        long maxX = (long)Math.Round(m1.Points.Max(p => p.X));
        long maxY = (long)Math.Round(m1.Points.Max(p => p.Y));
        if (maxX < 2000 || maxY < 2000)
            return false;

        bool allCornersAxisAligned = m1.Points.All(p =>
            (Math.Abs(p.X) < 0.01 || Math.Abs(p.X - maxX) < 0.01) &&
            (Math.Abs(p.Y) < 0.01 || Math.Abs(p.Y - maxY) < 0.01));

        if (!allCornersAxisAligned)
            return false;

        widthUnits = maxX;
        heightUnits = maxY;
        return true;
    }

    internal static bool IsOriginBladeTick(PltMoveCommand mUp, PltMoveCommand mDown)
    {
        if (!mUp.IsPenUp || mDown.IsPenUp || mUp.Points.Count != 1 || mDown.Points.Count != 1)
            return false;

        var a = mUp.Points[0];
        var b = mDown.Points[0];
        return Math.Abs(a.X) <= 100 && Math.Abs(a.Y) <= 100 &&
               Math.Abs(b.X - a.X) <= 160 && Math.Abs(b.Y - a.Y) <= 160;
    }

    private static (double UnitsPerMm, double PaperWmm, double PaperHmm, string PaperLabel) InferScaleAndPaper(
        long? paperWUnits,
        long? paperHUnits,
        long? cutWUnits,
        long? cutHUnits,
        List<string> notes)
    {
        double[] commonScales = { 40.0, 20.0, 10.0, 100.0, 101.6, 39.3701 };

        if (paperWUnits is > 0 && paperHUnits is > 0)
        {
            foreach (double scale in commonScales)
            {
                double wMm = paperWUnits.Value / scale;
                double hMm = paperHUnits.Value / scale;

                foreach (var paper in StandardPapers)
                {
                    if (Math.Abs(wMm - paper.WidthMm) <= 1.5 && Math.Abs(hMm - paper.HeightMm) <= 1.5)
                    {
                        notes.Add($"Tự suy luận tỷ lệ: {scale:0.##} units/mm khớp khổ {paper.Name} ({paperWUnits}×{paperHUnits} u).");
                        return (scale, paper.WidthMm, paper.HeightMm, paper.Name);
                    }
                }
            }

            double customW = Math.Round(paperWUnits.Value / 40.0, 1);
            double customH = Math.Round(paperHUnits.Value / 40.0, 1);
            string customLabel = $"Custom ({customW:0.#}×{customH:0.#} mm)";
            notes.Add($"Đọc khổ giấy từ Header (mặc định 40 u/mm): {customLabel}.");
            return (40.0, customW, customH, customLabel);
        }

        if (cutWUnits is > 0 && cutHUnits is > 0)
        {
            double wMm = Math.Round(cutWUnits.Value / 40.0 + 20.0, 1);
            double hMm = Math.Round(cutHUnits.Value / 40.0 + 20.0, 1);
            notes.Add($"Đọc vùng cắt FSIZE={cutWUnits}×{cutHUnits} u (mặc định 40 u/mm).");
            return (40.0, wMm, hMm, $"Custom ({wMm:0.#}×{hMm:0.#} mm)");
        }

        notes.Add("Header không ghi kích thước khổ giấy — tạm dùng 40.0 units/mm (khuyến nghị hiệu chuẩn bằng 2 file mẫu).");
        return (40.0, 297.0, 210.0, "A4 (297×210 mm)");
    }

    internal static string MatchStandardPaperLabel(double widthMm, double heightMm)
    {
        foreach (var paper in StandardPapers)
        {
            if (Math.Abs(widthMm - paper.WidthMm) <= 2.0 && Math.Abs(heightMm - paper.HeightMm) <= 2.0)
                return paper.Name;
        }
        return $"Custom ({widthMm:0.#}×{heightMm:0.#} mm)";
    }

    private static string ParameterizeHeader(
        string rawHeader,
        long? cutW,
        long? cutH,
        long? paperW,
        long? paperH,
        long? marginX,
        long? marginY)
    {
        string result = rawHeader;

        if (cutW.HasValue && cutH.HasValue)
        {
            result = FsizeRegex().Replace(result, "FSIZE{cut_w},{cut_h}");
            result = TbRegex().Replace(result, m => $"{m.Groups[1].Value}{{cut_w}},{{cut_h}}");
        }

        if (paperW.HasValue && paperH.HasValue && marginX.HasValue && marginY.HasValue)
        {
            result = Cmd32Regex().Replace(result, "CMD:32,{paper_w},{paper_h},{margin_x},{margin_y}");
        }

        if (paperW.HasValue && paperH.HasValue)
        {
            result = SwfxrPaperRegex().Replace(result, "{paper_w} {paper_h} ");
        }

        if (cutW.HasValue)
            result = Regex.Replace(result, $@"(?<=[A-Za-z,]){cutW.Value}(?=[,\s;]|$)", "{cut_w}");
        if (cutH.HasValue && cutH.Value != cutW)
            result = Regex.Replace(result, $@"(?<=[A-Za-z,]){cutH.Value}(?=[,\s;]|$)", "{cut_h}");

        return result;
    }

    private static string ParameterizeFooter(
        string rawFooter,
        long? cutW,
        long? cutH,
        long? paperW,
        long? paperH)
    {
        if (string.IsNullOrEmpty(rawFooter))
            return rawFooter;

        string result = rawFooter;
        if (cutW.HasValue)
            result = Regex.Replace(result, $@"(?<=[A-Za-z,]){cutW.Value}(?=[,\s;]|$)", "{cut_w}");
        if (cutH.HasValue && cutH.Value != cutW)
            result = Regex.Replace(result, $@"(?<=[A-Za-z,]){cutH.Value}(?=[,\s;]|$)", "{cut_h}");
        if (paperW.HasValue && paperW.Value != cutW)
            result = Regex.Replace(result, $@"(?<=[A-Za-z,]){paperW.Value}(?=[,\s;]|$)", "{paper_w}");
        if (paperH.HasValue && paperH.Value != cutH)
            result = Regex.Replace(result, $@"(?<=[A-Za-z,]){paperH.Value}(?=[,\s;]|$)", "{paper_h}");

        return result;
    }

    internal static (List<CutPolyline> Paths, double OvercutMm) ReconstructPathsAndEstimateOvercut(
        List<PltMoveCommand> moves,
        int startIndex,
        int lastDownListIdx,
        double unitsPerMm,
        List<string> notes)
    {
        var paths = new List<CutPolyline>();
        var currentPoints = new List<PointMm>();
        var detectedOvercuts = new List<double>();
        int pathIndex = 1;

        int limit = lastDownListIdx >= 0 ? lastDownListIdx : moves.Count - 1;

        void FlushCurrent()
        {
            if (currentPoints.Count < 2)
            {
                currentPoints.Clear();
                return;
            }

            bool isTinyNegativeSwivel = currentPoints.Count == 2 &&
                                        currentPoints.All(p => p.X < 2.5 && p.Y < 2.5) &&
                                        currentPoints[0].DistanceTo(currentPoints[1]) < 2.5;

            if (isTinyNegativeSwivel)
            {
                notes.Add($"Phát hiện nét xoay hướng dao dài {currentPoints[0].DistanceTo(currentPoints[1]):F2} mm ở góc gốc.");
                currentPoints.Clear();
                return;
            }

            bool isClosed = false;
            if (currentPoints.Count >= 4 && currentPoints[^2].IsApproximatelyEqual(currentPoints[0], 0.05))
            {
                double oc = currentPoints[^2].DistanceTo(currentPoints[^1]);
                if (oc is > 0.05 and <= 2.5)
                    detectedOvercuts.Add(oc);
                isClosed = true;
            }
            else if (currentPoints.Count >= 3 && currentPoints[^1].IsApproximatelyEqual(currentPoints[0], 0.05))
            {
                isClosed = true;
            }
            else
            {
                int closeIdx = -1;
                for (int k = currentPoints.Count - 2; k >= 3; k--)
                {
                    if (currentPoints[k].IsApproximatelyEqual(currentPoints[0], 0.05))
                    {
                        closeIdx = k;
                        break;
                    }
                }
                if (closeIdx > 0)
                {
                    isClosed = true;
                    double trailLen = 0;
                    for (int k = closeIdx; k < currentPoints.Count - 1; k++)
                        trailLen += currentPoints[k].DistanceTo(currentPoints[k + 1]);
                    if (trailLen is > 0.05 and <= 3.0)
                        detectedOvercuts.Add(trailLen);
                }
            }

            paths.Add(new CutPolyline
            {
                Name = $"PLT_Path_{pathIndex++}",
                LayerName = "CutContour",
                IsClosed = isClosed,
                IsVisible = true,
                Points = new List<PointMm>(currentPoints)
            });

            currentPoints.Clear();
        }

        for (int i = startIndex; i <= limit; i++)
        {
            var m = moves[i];
            if (m.IsPenUp)
            {
                FlushCurrent();
                foreach (var (x, y) in m.Points)
                    currentPoints.Add(new PointMm(x / unitsPerMm, y / unitsPerMm));
            }
            else
            {
                foreach (var (x, y) in m.Points)
                    currentPoints.Add(new PointMm(x / unitsPerMm, y / unitsPerMm));
            }
        }
        FlushCurrent();

        double overcutMm = detectedOvercuts.Count > 0
            ? Math.Round(Math.Min(detectedOvercuts.Average(), 1.5), 1)
            : 0.4;

        if (detectedOvercuts.Count > 0)
            notes.Add($"Tự đo Overcut từ file mẫu: {overcutMm:0.0} mm.");

        return (paths, overcutMm);
    }

    [GeneratedRegex(@"(?<![A-Za-z])(PU|PD)\s*(-?\d+(?:\s*,\s*-?\d+)+)\s*(;|\s*)")]
    private static partial Regex HpglMultiMoveRegex();

    [GeneratedRegex(@"(?<![A-Za-z])([UD])(-?\d+(?:,-?\d+)+)(\s*)")]
    private static partial Regex UdMultiMoveRegex();

    [GeneratedRegex(@"(?<![A-Za-z])([MD])(-?\d+(?:,-?\d+)+)([;\s]*)")]
    private static partial Regex GpglMultiMoveRegex();

    [GeneratedRegex(@"(?<![A-Za-z])(G0?0|G0?1)\s+X(-?\d+(?:\.\d+)?)\s+Y(-?\d+(?:\.\d+)?)([ \t]*\r?\n?)")]
    private static partial Regex GCodeMoveRegex();

    [GeneratedRegex(@"-?\d+")]
    private static partial Regex NumberRegex();

    [GeneratedRegex(@"FSIZE(\d+),(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex FsizeRegex();

    [GeneratedRegex(@"CMD:32,(\d+),(\d+),(\d+),(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex Cmd32Regex();

    [GeneratedRegex(@"(TB\d+,)(\d+),(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex TbRegex();

    [GeneratedRegex(@"CMD:103,(\d+(?:\.\d+)?)", RegexOptions.IgnoreCase)]
    private static partial Regex Cmd103Regex();

    [GeneratedRegex(@"^\s*(\d{4,6})\s+(\d{4,6})\s+")]
    private static partial Regex SwfxrPaperRegex();
}

/// <summary>
/// Thrown when a single .PLT file does not match any recognizable structure and requires Tier 2 (2-file calibration).
/// </summary>
public sealed class UnrecognizedPltException : InvalidOperationException
{
    public UnrecognizedPltException(string message) : base(message) { }
}
