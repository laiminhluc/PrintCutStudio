using PrintCutStudio.Drivers.Utilities;

namespace PrintCutStudio.Drivers.Profiles;

/// <summary>
/// Tier 2 Known-Plaintext Two-File Calibrator.
/// Compares two sample .PLT files exported from an unfamiliar cutter on the same sheet:
///   - File 1: 50 x 50 mm square
///   - File 2: 100 x 100 mm square
/// Uses byte-level diffing and geometric bounding-box ratio (100/50 = 2.0x) to deterministically
/// isolate Header, Footer, Cipher, and exact UnitsPerMm without manual protocol inspection.
/// </summary>
public static class TwoFilePltCalibrator
{
    private static readonly double[] StandardUnitsPerMm = { 1.0, 10.0, 20.0, 39.3701, 40.0, 100.0, 101.6 };

    public static PltAnalysisResult CalibrateFiles(
        string file50Path,
        string file100Path,
        string? profileName = null,
        double size1Mm = 50.0,
        double size2Mm = 100.0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(file50Path);
        ArgumentException.ThrowIfNullOrWhiteSpace(file100Path);

        byte[] bytes50 = File.ReadAllBytes(file50Path);
        byte[] bytes100 = File.ReadAllBytes(file100Path);
        string name = string.IsNullOrWhiteSpace(profileName)
            ? Path.GetFileNameWithoutExtension(file50Path)
            : profileName;

        return CalibrateBytes(bytes50, bytes100, name, size1Mm, size2Mm);
    }

    public static PltAnalysisResult CalibrateBytes(
        byte[] file50Bytes,
        byte[] file100Bytes,
        string? profileName = null,
        double size1Mm = 50.0,
        double size2Mm = 100.0)
    {
        ArgumentNullException.ThrowIfNull(file50Bytes);
        ArgumentNullException.ThrowIfNull(file100Bytes);

        if (file50Bytes.Length == 0 || file100Bytes.Length == 0)
            throw new InvalidOperationException("Một trong 2 file mẫu đang trống (0 bytes).");

        if (size1Mm <= 0 || size2Mm <= size1Mm)
            throw new ArgumentException("Kích thước chuẩn phải thỏa mãn 0 < size1Mm < size2Mm (vd: 50mm và 100mm).");

        var notes = new List<string>
        {
            $"Chế độ Tầng 2: đối chiếu 2 file mẫu ({size1Mm:0.#}×{size1Mm:0.#}mm vs {size2Mm:0.#}×{size2Mm:0.#}mm)."
        };

        // 1. Decode both files using the same cipher (trying Tier 1 on both & ensuring cipher consistency)
        var d50 = PltProfileAnalyzer.TryDecodeSingleFile(file50Bytes, new List<string>());
        var d100 = PltProfileAnalyzer.TryDecodeSingleFile(file100Bytes, new List<string>());

        if (d50 == null || d100 == null)
        {
            throw new InvalidOperationException(
                "Không thể giải mã 2 file mẫu này (có thể định dạng nhị phân thuần hoặc mã hóa phức tạp ngoài phạm vi XOR/Shift).");
        }

        // If one decoded with a specific cipher, verify the same cipher decodes the other cleanly
        if (!string.Equals(d50.PayloadEncoding, d100.PayloadEncoding, StringComparison.OrdinalIgnoreCase) ||
            d50.CipherKey != d100.CipherKey)
        {
            throw new InvalidOperationException(
                "2 file mẫu không cùng một cấu trúc/mã hóa máy cắt. Vui lòng xuất cả 2 file (50×50mm và 100×100mm) từ cùng 1 máy và cùng phần mềm hãng.");
        }

        // 2. Isolate shared Header & Footer via Diff of the two decoded command streams
        int sharedHeaderMoveCount = CountSharedLeadingMoves(d50.Moves, d100.Moves);
        string diffCommonPrefix = LongestCommonPrefix(d50.BodyText, d100.BodyText);
        string diffCommonSuffix = LongestCommonSuffix(d50.BodyText, d100.BodyText);
        notes.Add($"Đối chiếu Diff: phần đầu giống nhau {diffCommonPrefix.Length} ký tự, phần cuối giống nhau {diffCommonSuffix.Length} ký tự.");

        // 3. Extract main square bounding boxes (in raw machine units) after skipping any shared leading frame/blade-tick moves
        var (w50, h50) = MeasureMainCutBoundsUnits(d50.Moves, sharedHeaderMoveCount);
        var (w100, h100) = MeasureMainCutBoundsUnits(d100.Moves, sharedHeaderMoveCount);

        if (w50 <= 0 || h50 <= 0 || w100 <= 0 || h100 <= 0)
        {
            throw new InvalidOperationException(
                "Không tìm thấy hình vuông khép kín hợp lệ trong 1 trong 2 file mẫu. Hãy kiểm tra lại kích thước 50×50mm và 100×100mm.");
        }

        double expectedRatio = size2Mm / size1Mm; // 2.0
        double ratioW = w100 / w50;
        double ratioH = h100 / h50;

        // Validate that File 2 is indeed ~2x the size of File 1
        if (Math.Abs(ratioW - expectedRatio) > 0.30 || Math.Abs(ratioH - expectedRatio) > 0.30)
        {
            throw new InvalidOperationException(
                $"Tỷ lệ kích thước giữa 2 file chưa khớp (tính được W2/W1={ratioW:F2}x, H2/H1={ratioH:F2}x, cần ~{expectedRatio:F2}x). " +
                $"Hãy đảm bảo File 1 đúng hình vuông {size1Mm:0.#}×{size1Mm:0.#}mm và File 2 đúng hình vuông {size2Mm:0.#}×{size2Mm:0.#}mm.");
        }

        // 4. Compute exact UnitsPerMm from the delta (eliminates any constant offset)
        double rawUnitsPerMm = ((w100 - w50) + (h100 - h50)) / (2.0 * (size2Mm - size1Mm));
        double snappedUnitsPerMm = SnapToStandardScale(rawUnitsPerMm);
        notes.Add($"Tự hiệu chuẩn tỷ lệ chính xác từ 2 hình vuông: {rawUnitsPerMm:F3} -> {snappedUnitsPerMm:0.###} units/mm " +
                  $"(File 50mm: {w50:0.#}×{h50:0.#} u | File 100mm: {w100:0.#}×{h100:0.#} u).");

        // 5. Build verified high-confidence MachineProfile using File 2 (100x100mm) + exact Diff header/footer + calibrated UnitsPerMm
        int lastDown100 = d100.Moves.FindLastIndex(m => !m.IsPenUp);
        string rawFooter100 = lastDown100 >= 0
            ? d100.BodyText[(d100.Moves[lastDown100].Index + d100.Moves[lastDown100].Length)..]
            : string.Empty;

        int? headerOverride = sharedHeaderMoveCount > 0 ? sharedHeaderMoveCount : null;

        var result = PltProfileAnalyzer.BuildResultFromDecoded(
            decoded: d100,
            suggestedName: profileName,
            notes: notes,
            calibratedUnitsPerMm: snappedUnitsPerMm,
            forcedHighConfidence: true,
            overrideHeaderEndMoveIndex: headerOverride,
            overrideRawFooter: rawFooter100);

        return result with
        {
            DetectedProtocolFamily = $"{d100.Family} (Hiệu chuẩn 2 file)",
            Confidence = DetectionConfidence.High,
            SuggestTwoFileCalibration = false
        };
    }

    private static int CountSharedLeadingMoves(List<PltMoveCommand> m1, List<PltMoveCommand> m2)
    {
        // Only treat identical leading moves as shared header moves if they are a CCD origin frame or tiny origin blade tick
        int shared = 0;
        if (m1.Count >= 2 && m2.Count >= 2 &&
            PltProfileAnalyzer.IsOriginCcdFrame(m1[0], m1[1], out long w1, out long h1) &&
            PltProfileAnalyzer.IsOriginCcdFrame(m2[0], m2[1], out long w2, out long h2) &&
            w1 == w2 && h1 == h2)
        {
            shared = 2;
            if (m1.Count >= 4 && m2.Count >= 4 &&
                PltProfileAnalyzer.IsOriginBladeTick(m1[2], m1[3]) &&
                PltProfileAnalyzer.IsOriginBladeTick(m2[2], m2[3]))
            {
                shared = 4;
            }
        }
        return shared;
    }

    private static (double WidthUnits, double HeightUnits) MeasureMainCutBoundsUnits(List<PltMoveCommand> moves, int startIndex)
    {
        int lastDown = moves.FindLastIndex(m => !m.IsPenUp);
        if (lastDown < startIndex)
            return (0, 0);

        // Group into sub-paths and measure the largest non-swivel cut path bounding box
        double bestArea = -1;
        double bestW = 0, bestH = 0;
        var pts = new List<(double X, double Y)>();

        void EvaluatePath()
        {
            if (pts.Count < 3)
            {
                pts.Clear();
                return;
            }
            double minX = pts.Min(p => p.X);
            double maxX = pts.Max(p => p.X);
            double minY = pts.Min(p => p.Y);
            double maxY = pts.Max(p => p.Y);
            double w = maxX - minX;
            double h = maxY - minY;
            double area = w * h;
            if (area > bestArea)
            {
                bestArea = area;
                bestW = w;
                bestH = h;
            }
            pts.Clear();
        }

        for (int i = startIndex; i <= lastDown; i++)
        {
            var m = moves[i];
            if (m.IsPenUp)
            {
                EvaluatePath();
                pts.AddRange(m.Points);
            }
            else
            {
                pts.AddRange(m.Points);
            }
        }
        EvaluatePath();

        return (bestW, bestH);
    }

    private static double SnapToStandardScale(double raw)
    {
        foreach (double candidate in StandardUnitsPerMm)
        {
            if (Math.Abs(raw - candidate) / candidate <= 0.015)
                return candidate;
        }
        return Math.Round(raw, 3);
    }

    private static string LongestCommonPrefix(string a, string b)
    {
        int max = Math.Min(a.Length, b.Length);
        int i = 0;
        while (i < max && a[i] == b[i]) i++;
        return a[..i];
    }

    private static string LongestCommonSuffix(string a, string b)
    {
        int max = Math.Min(a.Length, b.Length);
        int i = 0;
        while (i < max && a[a.Length - 1 - i] == b[b.Length - 1 - i]) i++;
        return a[(a.Length - i)..];
    }
}
