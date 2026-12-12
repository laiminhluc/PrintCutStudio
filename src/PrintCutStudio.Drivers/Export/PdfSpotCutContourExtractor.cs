using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using PrintCutStudio.Core.Models;
using PrintCutStudio.Core.Services;

namespace PrintCutStudio.Drivers.Export;

public sealed record PdfSpotCutContourResult(
    List<CutPolyline> ExtractedContoursMm,
    string DetectedSpotName,
    byte[]? CleanPrintPdfBytes);

/// <summary>
/// Pure-C# PDF Spot CutContour extractor &amp; stream sanitizer (paired with bundled PDFium object-stream normalization):
/// - Detects Spot Separation color spaces named CutContour / DieCut / Thru-cut / KissCut / PerfCut / CutLine / CutPath
///   at page level and inside nested Form XObjects.
/// - Extracts 100% native Cubic Bézier / LineTo / Rectangle paths directly into millimeter CutPolylines (zero rasterization).
/// - Produces CleanPrintPdfBytes with those Spot CutContour strokes stripped from print content so cut lines never print.
/// - Also provides exact vector page-clipping (TryApplyNormalizedClipRectToPdfPage) for ClipArtworkToCutBounds imposition.
/// </summary>
public static class PdfSpotCutContourExtractor
{
    private const double MmPerPoint = 25.4 / 72.0;

    private readonly record struct PdfMatrix(double A, double B, double C, double D, double E, double F)
    {
        public static readonly PdfMatrix Identity = new(1, 0, 0, 1, 0, 0);

        // Concatenate new transform M onto existing CTM: [M] * [CTM]
        public PdfMatrix PreMultiply(PdfMatrix m) => new(
            m.A * A + m.B * C,
            m.A * B + m.B * D,
            m.C * A + m.D * C,
            m.C * B + m.D * D,
            m.E * A + m.F * C + E,
            m.E * B + m.F * D + F);

        public (double X, double Y) Transform(double x, double y)
            => (A * x + C * y + E, B * x + D * y + F);
    }

    private sealed class GState
    {
        public PdfMatrix Ctm = PdfMatrix.Identity;
        public string? StrokeSpotName;
        public string? FillSpotName;
        public double StrokeTint = 1.0;
        public double FillTint = 1.0;

        public GState Clone() => new()
        {
            Ctm = Ctm,
            StrokeSpotName = StrokeSpotName,
            FillSpotName = FillSpotName,
            StrokeTint = StrokeTint,
            FillTint = FillTint
        };
    }

    private sealed class PdfObj
    {
        public int Id { get; init; }
        public string BodyText { get; set; } = string.Empty;
        public byte[]? RawStreamBytes { get; set; }
        public bool IsStream { get; init; }
        public string DictPart { get; set; } = string.Empty;
    }

    private readonly record struct Token(string Text, int Start, int Length, bool IsName, bool IsNumber, double NumValue);

    private readonly record struct SubPath(
        (double X, double Y) Start,
        List<(bool IsCubic, (double X, double Y) C1, (double X, double Y) C2, (double X, double Y) End)> Segments,
        bool IsClosed);

    public static PdfSpotCutContourResult ExtractAndStripSpotCutContours(
        byte[] originalPdfBytes,
        int pageIndex,
        double pageWidthMm,
        double pageHeightMm)
    {
        var empty = new PdfSpotCutContourResult(new List<CutPolyline>(), string.Empty, null);
        if (originalPdfBytes == null || originalPdfBytes.Length < 16 || pageIndex < 0)
            return empty;

        try
        {
            // Normalize modern PDF 1.5–2.0 /ObjStm & compressed XRef streams via PDFium into classic `N 0 obj` structure
            byte[]? normalized = PdfiumImpositionComposer.TryNormalizePdfBytes(originalPdfBytes);
            byte[] workingBytes = normalized is { Length: > 16 } ? normalized : originalPdfBytes;

            if (!TryParseClassicPdf(workingBytes, out var objects, out int rootObjId, out int? infoObjId))
                return empty;

            var pageIds = CollectPageObjectIds(objects, rootObjId);
            if (pageIndex >= pageIds.Count)
                return empty;

            int pageObjId = pageIds[pageIndex];
            if (!objects.TryGetValue(pageObjId, out var pageObj))
                return empty;

            var (boxX0, boxY0, boxX1, boxY1) = ResolvePageBox(objects, pageObjId);
            double boxW = Math.Max(1.0, boxX1 - boxX0);
            double boxH = Math.Max(1.0, boxY1 - boxY0);

            // Resolve inherited or local /Resources
            string pageResourcesDict = ResolveResourcesDict(objects, pageObjId);
            var pageSpots = ExtractSpotColorSpaces(objects, pageResourcesDict);
            var pageForms = ExtractFormXObjectRefs(objects, pageResourcesDict);

            // Quick bail-out when neither page nor any nested Form XObject declares a Spot CutContour color space
            if (pageSpots.Count == 0 && !AnyFormContainsSpotCutContour(objects, pageForms, new HashSet<int>()))
                return empty;

            var contentStreamIds = ResolveContentStreamIds(objects, pageObj);
            if (contentStreamIds.Count == 0)
                return empty;

            var extractedPolylines = new List<CutPolyline>();
            string firstDetectedSpot = string.Empty;
            var modifiedStreamBodies = new Dictionary<int, byte[]>();
            var visitedForms = new HashSet<int>();

            // Concatenate page streams only if multiple streams share graphics state; otherwise process cleanly per stream
            var gStack = new Stack<GState>();
            var gState = new GState();

            foreach (int csId in contentStreamIds)
            {
                if (!objects.TryGetValue(csId, out var csObj) || !csObj.IsStream)
                    continue;

                byte[]? decompressed = DecompressStream(csObj);
                if (decompressed == null || decompressed.Length == 0)
                    continue;

                ProcessContentStream(
                    objects,
                    csId,
                    decompressed,
                    pageSpots,
                    pageForms,
                    gStack,
                    ref gState,
                    boxX0,
                    boxY0,
                    boxW,
                    boxH,
                    pageWidthMm,
                    pageHeightMm,
                    extractedPolylines,
                    ref firstDetectedSpot,
                    modifiedStreamBodies,
                    visitedForms);
            }

            if (extractedPolylines.Count == 0)
                return empty;

            byte[]? cleanPdf = modifiedStreamBodies.Count > 0
                ? RebuildPdfWithUpdatedStreams(objects, rootObjId, infoObjId, modifiedStreamBodies)
                : null;

            return new PdfSpotCutContourResult(extractedPolylines, firstDetectedSpot, cleanPdf);
        }
        catch
        {
            return empty;
        }
    }

    /// <summary>
    /// Wraps a single PDF page's content stream in an exact vector clip rectangle (`q cx cy cw ch re W n ... Q`)
    /// preserving 100% native vectors and the page's exact MediaBox coordinate domain.
    /// </summary>
    public static byte[]? TryApplyNormalizedClipRectToPdfPage(
        byte[] pdfBytes,
        int pageIndex,
        double u0,
        double v0,
        double u1,
        double v1)
    {
        if (pdfBytes == null || pdfBytes.Length < 16 || pageIndex < 0 || u1 <= u0 || v1 <= v0)
            return null;

        try
        {
            byte[]? normalized = PdfiumImpositionComposer.TryNormalizePdfBytes(pdfBytes);
            byte[] workingBytes = normalized is { Length: > 16 } ? normalized : pdfBytes;

            if (!TryParseClassicPdf(workingBytes, out var objects, out int rootObjId, out int? infoObjId))
                return null;

            var pageIds = CollectPageObjectIds(objects, rootObjId);
            if (pageIndex >= pageIds.Count)
                return null;

            int pageObjId = pageIds[pageIndex];
            if (!objects.TryGetValue(pageObjId, out var pageObj))
                return null;

            var contentIds = ResolveContentStreamIds(objects, pageObj);
            if (contentIds.Count == 0)
                return null;

            var (boxX0, boxY0, boxX1, boxY1) = ResolvePageBox(objects, pageObjId);
            double w = boxX1 - boxX0;
            double h = boxY1 - boxY0;
            if (w <= 0.1 || h <= 0.1)
                return null;

            double cx = boxX0 + Math.Clamp(u0, 0.0, 1.0) * w;
            double cy = boxY0 + Math.Clamp(v0, 0.0, 1.0) * h;
            double cw = (Math.Clamp(u1, 0.0, 1.0) - Math.Clamp(u0, 0.0, 1.0)) * w;
            double ch = (Math.Clamp(v1, 0.0, 1.0) - Math.Clamp(v0, 0.0, 1.0)) * h;
            if (cw <= 0.1 || ch <= 0.1)
                return null;

            using var combined = new MemoryStream();
            string prefix = string.Format(
                CultureInfo.InvariantCulture,
                "q {0:0.####} {1:0.####} {2:0.####} {3:0.####} re W n\n",
                cx, cy, cw, ch);
            byte[] prefixBytes = Encoding.ASCII.GetBytes(prefix);
            combined.Write(prefixBytes, 0, prefixBytes.Length);

            foreach (int csId in contentIds)
            {
                if (!objects.TryGetValue(csId, out var csObj) || !csObj.IsStream)
                    continue;
                byte[]? raw = DecompressStream(csObj);
                if (raw is { Length: > 0 })
                {
                    combined.Write(raw, 0, raw.Length);
                    combined.WriteByte((byte)'\n');
                }
            }

            byte[] suffixBytes = Encoding.ASCII.GetBytes("Q\n");
            combined.Write(suffixBytes, 0, suffixBytes.Length);

            var modified = new Dictionary<int, byte[]> { [contentIds[0]] = combined.ToArray() };
            for (int i = 1; i < contentIds.Count; i++)
                modified[contentIds[i]] = Array.Empty<byte>();

            return RebuildPdfWithUpdatedStreams(objects, rootObjId, infoObjId, modified);
        }
        catch
        {
            return null;
        }
    }

    public static bool IsSpotCutContourName(string rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
            return false;

        string decoded = DecodePdfName(rawName);
        var sb = new StringBuilder(decoded.Length);
        foreach (char ch in decoded)
        {
            if (char.IsLetterOrDigit(ch))
                sb.Append(char.ToLowerInvariant(ch));
        }
        string norm = sb.ToString();
        if (norm.Length == 0)
            return false;

        return norm.StartsWith("cutcontour", StringComparison.Ordinal) ||
               norm.StartsWith("diecut", StringComparison.Ordinal) ||
               norm.StartsWith("thrucut", StringComparison.Ordinal) ||
               norm.StartsWith("kisscut", StringComparison.Ordinal) ||
               norm.StartsWith("perfcut", StringComparison.Ordinal) ||
               norm.StartsWith("duongbe", StringComparison.Ordinal) ||
               norm.StartsWith("lasercut", StringComparison.Ordinal) ||
               norm.StartsWith("cutdie", StringComparison.Ordinal) ||
               norm is "cut" or "cutline" or "cutpath" or "cutout" or "be" or "contour";
    }

    private static string DecodePdfName(string name)
    {
        string s = name.Trim().TrimStart('/');
        if (!s.Contains('#'))
            return s;

        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '#' && i + 2 < s.Length &&
                byte.TryParse(s.AsSpan(i + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
            {
                sb.Append((char)b);
                i += 2;
            }
            else
            {
                sb.Append(s[i]);
            }
        }
        return sb.ToString();
    }

    private static void ProcessContentStream(
        Dictionary<int, PdfObj> objects,
        int streamObjId,
        byte[] streamBytes,
        Dictionary<string, string> spotColorSpaces,
        Dictionary<string, int> formXObjects,
        Stack<GState> gStack,
        ref GState gState,
        double boxX0,
        double boxY0,
        double boxW,
        double boxH,
        double pageWidthMm,
        double pageHeightMm,
        List<CutPolyline> extractedPolylines,
        ref string firstDetectedSpot,
        Dictionary<int, byte[]> modifiedStreamBodies,
        HashSet<int> visitedForms)
    {
        string text = Encoding.Latin1.GetString(streamBytes);
        var tokens = TokenizeContentStream(text);
        var operands = new List<Token>(16);
        var subPaths = new List<SubPath>();
        (double X, double Y) curPt = (0, 0);
        (double X, double Y) subStart = (0, 0);
        var curSegs = new List<(bool IsCubic, (double X, double Y) C1, (double X, double Y) C2, (double X, double Y) End)>();
        bool hasOpenSubPath = false;

        var replacements = new List<(int Start, int Length, string NewText)>();

        void FlushSubPath(bool close)
        {
            if (!hasOpenSubPath)
                return;
            if (curSegs.Count > 0)
            {
                if (close && Math.Abs(curPt.X - subStart.X) + Math.Abs(curPt.Y - subStart.Y) > 1e-4)
                    curSegs.Add((false, default, default, subStart));
                subPaths.Add(new SubPath(subStart, new List<(bool, (double, double), (double, double), (double, double))>(curSegs), close));
            }
            curSegs.Clear();
            hasOpenSubPath = false;
        }

        double scaleX = pageWidthMm > 0.1 && boxW > 0.1 ? pageWidthMm / boxW : MmPerPoint;
        double scaleY = pageHeightMm > 0.1 && boxH > 0.1 ? pageHeightMm / boxH : MmPerPoint;

        foreach (var tok in tokens)
        {
            if (tok.IsNumber || tok.IsName || tok.Text.StartsWith('(') || tok.Text.StartsWith('<') || tok.Text.StartsWith('['))
            {
                operands.Add(tok);
                continue;
            }

            string op = tok.Text;
            switch (op)
            {
                case "q":
                    gStack.Push(gState.Clone());
                    break;

                case "Q":
                    if (gStack.Count > 0)
                        gState = gStack.Pop();
                    break;

                case "cm":
                    if (operands.Count >= 6 &&
                        operands[^6].IsNumber && operands[^5].IsNumber && operands[^4].IsNumber &&
                        operands[^3].IsNumber && operands[^2].IsNumber && operands[^1].IsNumber)
                    {
                        var m = new PdfMatrix(
                            operands[^6].NumValue, operands[^5].NumValue,
                            operands[^4].NumValue, operands[^3].NumValue,
                            operands[^2].NumValue, operands[^1].NumValue);
                        gState.Ctm = gState.Ctm.PreMultiply(m);
                    }
                    break;

                case "CS":
                    if (operands.Count >= 1 && operands[^1].IsName)
                    {
                        string csName = operands[^1].Text.TrimStart('/');
                        gState.StrokeSpotName = spotColorSpaces.TryGetValue(csName, out var spot) ? spot : null;
                        gState.StrokeTint = 1.0;
                    }
                    break;

                case "cs":
                    if (operands.Count >= 1 && operands[^1].IsName)
                    {
                        string csName = operands[^1].Text.TrimStart('/');
                        gState.FillSpotName = spotColorSpaces.TryGetValue(csName, out var spot) ? spot : null;
                        gState.FillTint = 1.0;
                    }
                    break;

                case "SCN":
                case "SC":
                    if (gState.StrokeSpotName != null && operands.Count >= 1 && operands[^1].IsNumber)
                        gState.StrokeTint = operands[^1].NumValue;
                    break;

                case "scn":
                case "sc":
                    if (gState.FillSpotName != null && operands.Count >= 1 && operands[^1].IsNumber)
                        gState.FillTint = operands[^1].NumValue;
                    break;

                case "G":
                case "RG":
                case "K":
                    gState.StrokeSpotName = null;
                    break;

                case "g":
                case "rg":
                case "k":
                    gState.FillSpotName = null;
                    break;

                case "m":
                    if (operands.Count >= 2 && operands[^2].IsNumber && operands[^1].IsNumber)
                    {
                        FlushSubPath(close: false);
                        subStart = (operands[^2].NumValue, operands[^1].NumValue);
                        curPt = subStart;
                        hasOpenSubPath = true;
                    }
                    break;

                case "l":
                    if (hasOpenSubPath && operands.Count >= 2 && operands[^2].IsNumber && operands[^1].IsNumber)
                    {
                        var end = (operands[^2].NumValue, operands[^1].NumValue);
                        curSegs.Add((false, default, default, end));
                        curPt = end;
                    }
                    break;

                case "c":
                    if (hasOpenSubPath && operands.Count >= 6 &&
                        operands[^6].IsNumber && operands[^5].IsNumber && operands[^4].IsNumber &&
                        operands[^3].IsNumber && operands[^2].IsNumber && operands[^1].IsNumber)
                    {
                        var c1 = (operands[^6].NumValue, operands[^5].NumValue);
                        var c2 = (operands[^4].NumValue, operands[^3].NumValue);
                        var end = (operands[^2].NumValue, operands[^1].NumValue);
                        curSegs.Add((true, c1, c2, end));
                        curPt = end;
                    }
                    break;

                case "v":
                    if (hasOpenSubPath && operands.Count >= 4 &&
                        operands[^4].IsNumber && operands[^3].IsNumber && operands[^2].IsNumber && operands[^1].IsNumber)
                    {
                        var c2 = (operands[^4].NumValue, operands[^3].NumValue);
                        var end = (operands[^2].NumValue, operands[^1].NumValue);
                        curSegs.Add((true, curPt, c2, end));
                        curPt = end;
                    }
                    break;

                case "y":
                    if (hasOpenSubPath && operands.Count >= 4 &&
                        operands[^4].IsNumber && operands[^3].IsNumber && operands[^2].IsNumber && operands[^1].IsNumber)
                    {
                        var c1 = (operands[^4].NumValue, operands[^3].NumValue);
                        var end = (operands[^2].NumValue, operands[^1].NumValue);
                        curSegs.Add((true, c1, end, end));
                        curPt = end;
                    }
                    break;

                case "re":
                    if (operands.Count >= 4 &&
                        operands[^4].IsNumber && operands[^3].IsNumber && operands[^2].IsNumber && operands[^1].IsNumber)
                    {
                        FlushSubPath(close: false);
                        double rx = operands[^4].NumValue;
                        double ry = operands[^3].NumValue;
                        double rw = operands[^2].NumValue;
                        double rh = operands[^1].NumValue;
                        var p0 = (rx, ry);
                        var p1 = (rx + rw, ry);
                        var p2 = (rx + rw, ry + rh);
                        var p3 = (rx, ry + rh);
                        subPaths.Add(new SubPath(p0, new List<(bool, (double, double), (double, double), (double, double))>
                        {
                            (false, default, default, p1),
                            (false, default, default, p2),
                            (false, default, default, p3),
                            (false, default, default, p0)
                        }, IsClosed: true));
                    }
                    break;

                case "h":
                    FlushSubPath(close: true);
                    break;

                case "S":
                case "s":
                case "f":
                case "F":
                case "f*":
                case "B":
                case "b":
                case "B*":
                case "b*":
                case "n":
                {
                    bool closeOp = op is "s" or "b" or "b*" or "f" or "F" or "f*";
                    FlushSubPath(close: closeOp);

                    bool paintsStroke = op is "S" or "s" or "B" or "b" or "B*" or "b*";
                    bool paintsFill = op is "f" or "F" or "f*" or "B" or "b" or "B*" or "b*";
                    bool isSpotStroke = paintsStroke && gState.StrokeSpotName != null && gState.StrokeTint > 0.01;
                    bool isSpotFill = paintsFill && gState.FillSpotName != null && gState.FillTint > 0.01;

                    if ((isSpotStroke || isSpotFill) && subPaths.Count > 0)
                    {
                        string spotName = isSpotStroke ? gState.StrokeSpotName! : gState.FillSpotName!;
                        if (string.IsNullOrEmpty(firstDetectedSpot))
                            firstDetectedSpot = spotName;

                        foreach (var sp in subPaths)
                        {
                            var poly = ConvertSubPathToCutPolylineMm(sp, gState.Ctm, boxX0, boxY0, scaleX, scaleY, spotName, extractedPolylines.Count + 1);
                            if (poly != null)
                                extractedPolylines.Add(poly);
                        }

                        // Strip ONLY the Spot CutContour painting operation from print artwork
                        string replacementOp = op switch
                        {
                            "B" or "b" when isSpotStroke && !isSpotFill => "f",
                            "B*" or "b*" when isSpotStroke && !isSpotFill => "f*",
                            _ => "n"
                        };
                        replacements.Add((tok.Start, tok.Length, replacementOp));
                    }

                    subPaths.Clear();
                    break;
                }

                case "Do":
                    if (operands.Count >= 1 && operands[^1].IsName)
                    {
                        string xName = operands[^1].Text.TrimStart('/');
                        if (formXObjects.TryGetValue(xName, out int formObjId) &&
                            objects.TryGetValue(formObjId, out var formObj) &&
                            formObj.IsStream &&
                            visitedForms.Add(formObjId))
                        {
                            byte[]? formBytes = DecompressStream(formObj);
                            if (formBytes is { Length: > 0 })
                            {
                                string formRes = ResolveResourcesDict(objects, formObjId);
                                var formSpots = MergeDicts(spotColorSpaces, ExtractSpotColorSpaces(objects, formRes));
                                var formSubForms = MergeDicts(formXObjects, ExtractFormXObjectRefs(objects, formRes));

                                var formState = gState.Clone();
                                if (TryParseMatrixEntry(formObj.DictPart, out var fm))
                                    formState.Ctm = formState.Ctm.PreMultiply(fm);

                                var formStack = new Stack<GState>();
                                ProcessContentStream(
                                    objects,
                                    formObjId,
                                    formBytes,
                                    formSpots,
                                    formSubForms,
                                    formStack,
                                    ref formState,
                                    boxX0,
                                    boxY0,
                                    boxW,
                                    boxH,
                                    pageWidthMm,
                                    pageHeightMm,
                                    extractedPolylines,
                                    ref firstDetectedSpot,
                                    modifiedStreamBodies,
                                    visitedForms);
                            }
                            visitedForms.Remove(formObjId);
                        }
                    }
                    break;
            }

            operands.Clear();
        }

        if (replacements.Count > 0)
        {
            var sb = new StringBuilder(text.Length + 32);
            int cursor = 0;
            foreach (var r in replacements.OrderBy(x => x.Start))
            {
                if (r.Start < cursor) continue;
                sb.Append(text, cursor, r.Start - cursor);
                sb.Append(r.NewText);
                cursor = r.Start + r.Length;
            }
            if (cursor < text.Length)
                sb.Append(text, cursor, text.Length - cursor);

            modifiedStreamBodies[streamObjId] = Encoding.Latin1.GetBytes(sb.ToString());
        }
    }

    private static CutPolyline? ConvertSubPathToCutPolylineMm(
        SubPath sp,
        PdfMatrix ctm,
        double boxX0,
        double boxY0,
        double scaleX,
        double scaleY,
        string spotName,
        int index)
    {
        if (sp.Segments.Count == 0)
            return null;

        PointMm ToMm((double X, double Y) pt)
        {
            var (tx, ty) = ctm.Transform(pt.X, pt.Y);
            return new PointMm((tx - boxX0) * scaleX, (ty - boxY0) * scaleY);
        }

        var startMm = ToMm(sp.Start);
        var segs = new List<ContourSegment>(sp.Segments.Count);
        foreach (var s in sp.Segments)
        {
            if (s.IsCubic)
                segs.Add(ContourSegment.CubicTo(ToMm(s.C1), ToMm(s.C2), ToMm(s.End)));
            else
                segs.Add(ContourSegment.LineTo(ToMm(s.End)));
        }

        var flatPts = PotraceVectorizer.FlattenBezierLoopToPolyline(startMm, segs, flatnessMm: 0.015);
        if (flatPts.Count < 3)
            return null;

        double minX = double.MaxValue, maxX = double.MinValue;
        double minY = double.MaxValue, maxY = double.MinValue;
        foreach (var p in flatPts)
        {
            if (p.X < minX) minX = p.X;
            if (p.X > maxX) maxX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.Y > maxY) maxY = p.Y;
        }
        if (maxX - minX < 0.5 && maxY - minY < 0.5)
            return null;

        bool isClosed = sp.IsClosed ||
                        (segs.Count > 0 && segs[^1].End.DistanceTo(startMm) <= 0.05);

        if (!isClosed && maxX - minX < 3.0 && maxY - minY < 3.0)
            return null;

        return new CutPolyline
        {
            Name = $"{spotName}_{index}",
            LayerName = "CutContour",
            IsClosed = isClosed,
            IsVisible = true,
            Points = flatPts,
            BezierStart = startMm,
            BezierSegments = segs
        };
    }

    private static List<Token> TokenizeContentStream(string s)
    {
        var list = new List<Token>(256);
        int n = s.Length;
        int i = 0;

        while (i < n)
        {
            char ch = s[i];

            if (char.IsWhiteSpace(ch))
            {
                i++;
                continue;
            }

            if (ch == '%')
            {
                while (i < n && s[i] != '\n' && s[i] != '\r') i++;
                continue;
            }

            int start = i;

            if (ch == '(')
            {
                int depth = 1;
                i++;
                while (i < n && depth > 0)
                {
                    if (s[i] == '\\' && i + 1 < n) { i += 2; continue; }
                    if (s[i] == '(') depth++;
                    else if (s[i] == ')') depth--;
                    i++;
                }
                list.Add(new Token(s[start..i], start, i - start, false, false, 0));
                continue;
            }

            if (ch == '<')
            {
                if (i + 1 < n && s[i + 1] == '<')
                {
                    int depth = 1;
                    i += 2;
                    while (i + 1 < n && depth > 0)
                    {
                        if (s[i] == '<' && s[i + 1] == '<') { depth++; i += 2; }
                        else if (s[i] == '>' && s[i + 1] == '>') { depth--; i += 2; }
                        else i++;
                    }
                    list.Add(new Token(s[start..Math.Min(i, n)], start, Math.Min(i, n) - start, false, false, 0));
                }
                else
                {
                    i++;
                    while (i < n && s[i] != '>') i++;
                    if (i < n) i++;
                    list.Add(new Token(s[start..i], start, i - start, false, false, 0));
                }
                continue;
            }

            if (ch == '[')
            {
                int depth = 1;
                i++;
                while (i < n && depth > 0)
                {
                    if (s[i] == '(')
                    {
                        int pDepth = 1; i++;
                        while (i < n && pDepth > 0)
                        {
                            if (s[i] == '\\' && i + 1 < n) { i += 2; continue; }
                            if (s[i] == '(') pDepth++; else if (s[i] == ')') pDepth--;
                            i++;
                        }
                        continue;
                    }
                    if (s[i] == '[') depth++;
                    else if (s[i] == ']') depth--;
                    i++;
                }
                list.Add(new Token(s[start..i], start, i - start, false, false, 0));
                continue;
            }

            if (ch == '/')
            {
                i++;
                while (i < n && !char.IsWhiteSpace(s[i]) && s[i] is not ('/' or '[' or ']' or '<' or '>' or '(' or ')' or '{' or '}' or '%'))
                    i++;
                list.Add(new Token(s[start..i], start, i - start, IsName: true, IsNumber: false, 0));
                continue;
            }

            while (i < n && !char.IsWhiteSpace(s[i]) && s[i] is not ('/' or '[' or ']' or '<' or '>' or '(' or ')' or '{' or '}' or '%'))
                i++;

            string tok = s[start..i];
            if (double.TryParse(tok, NumberStyles.Float, CultureInfo.InvariantCulture, out double num))
                list.Add(new Token(tok, start, i - start, IsName: false, IsNumber: true, num));
            else
                list.Add(new Token(tok, start, i - start, IsName: false, IsNumber: false, 0));
        }

        return list;
    }

    // ==================== CLASSIC PDF PARSER & REWRITER ====================

    private static bool TryParseClassicPdf(
        byte[] pdfBytes,
        out Dictionary<int, PdfObj> objects,
        out int rootObjId,
        out int? infoObjId)
    {
        objects = new Dictionary<int, PdfObj>();
        rootObjId = 0;
        infoObjId = null;

        string latin = Encoding.Latin1.GetString(pdfBytes);
        var trailerMatches = Regex.Matches(latin, @"trailer\s*<<(.*?)>>", RegexOptions.Singleline);
        if (trailerMatches.Count == 0)
            return false;

        string trailer = trailerMatches[^1].Groups[1].Value;
        var rootMatch = Regex.Match(trailer, @"/Root\s+(\d+)\s+0\s+R");
        if (!rootMatch.Success)
            return false;
        rootObjId = int.Parse(rootMatch.Groups[1].Value, CultureInfo.InvariantCulture);

        var infoMatch = Regex.Match(trailer, @"/Info\s+(\d+)\s+0\s+R");
        if (infoMatch.Success)
            infoObjId = int.Parse(infoMatch.Groups[1].Value, CultureInfo.InvariantCulture);

        var objHeaderRegex = new Regex(@"(?:^|[\r\n])(\d+)\s+0\s+obj\b", RegexOptions.Compiled);
        var matches = objHeaderRegex.Matches(latin);
        for (int mIdx = 0; mIdx < matches.Count; mIdx++)
        {
            var m = matches[mIdx];
            int id = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            int bodyStart = m.Index + m.Length;
            int searchLimit = mIdx + 1 < matches.Count ? matches[mIdx + 1].Index : latin.Length;
            int endObjIdx = FindEndObjOutsideStream(latin, bodyStart, searchLimit, out int streamKeywordIdx, out int streamDataStart, out int streamDataEnd);
            if (endObjIdx < 0)
                continue;

            if (streamKeywordIdx >= 0 && streamDataStart >= 0 && streamDataEnd >= streamDataStart)
            {
                string dictPart = latin[bodyStart..streamKeywordIdx].Trim();
                int len = streamDataEnd - streamDataStart;
                var raw = new byte[len];
                Buffer.BlockCopy(pdfBytes, streamDataStart, raw, 0, len);
                objects[id] = new PdfObj
                {
                    Id = id,
                    IsStream = true,
                    DictPart = dictPart,
                    RawStreamBytes = raw
                };
            }
            else
            {
                string body = latin[bodyStart..endObjIdx].Trim();
                objects[id] = new PdfObj
                {
                    Id = id,
                    IsStream = false,
                    BodyText = body,
                    DictPart = body
                };
            }
        }

        return objects.ContainsKey(rootObjId);
    }

    private static int FindEndObjOutsideStream(
        string latin,
        int start,
        int limit,
        out int streamKeywordIdx,
        out int streamDataStart,
        out int streamDataEnd)
    {
        streamKeywordIdx = -1;
        streamDataStart = -1;
        streamDataEnd = -1;

        int endObj = latin.IndexOf("endobj", start, limit - start, StringComparison.Ordinal);
        if (endObj < 0)
            return -1;

        // Check if this object contains a stream before endobj (after closing >> of dictionary)
        int dictEnd = FindMatchingDictEnd(latin, start, endObj);
        if (dictEnd >= 0)
        {
            int stIdx = IndexOfKeyword(latin, "stream", dictEnd, endObj);
            if (stIdx >= 0)
            {
                int dataStart = stIdx + 6;
                if (dataStart < limit && latin[dataStart] == '\r') dataStart++;
                if (dataStart < limit && latin[dataStart] == '\n') dataStart++;

                // Search for endstream before the next object header
                int endStreamIdx = latin.IndexOf("endstream", dataStart, limit - dataStart, StringComparison.Ordinal);
                if (endStreamIdx >= dataStart)
                {
                    int dataEnd = endStreamIdx;
                    if (dataEnd > dataStart && latin[dataEnd - 1] == '\n') dataEnd--;
                    if (dataEnd > dataStart && latin[dataEnd - 1] == '\r') dataEnd--;

                    int realEndObj = latin.IndexOf("endobj", endStreamIdx + 9, limit - (endStreamIdx + 9), StringComparison.Ordinal);
                    if (realEndObj >= 0)
                    {
                        streamKeywordIdx = stIdx;
                        streamDataStart = dataStart;
                        streamDataEnd = dataEnd;
                        return realEndObj;
                    }
                }
            }
        }

        return endObj;
    }

    private static int FindMatchingDictEnd(string s, int start, int limit)
    {
        int open = s.IndexOf("<<", start, limit - start, StringComparison.Ordinal);
        if (open < 0) return -1;
        int depth = 1;
        int i = open + 2;
        while (i + 1 < limit && depth > 0)
        {
            if (s[i] == '<' && s[i + 1] == '<') { depth++; i += 2; }
            else if (s[i] == '>' && s[i + 1] == '>') { depth--; i += 2; }
            else i++;
        }
        return depth == 0 ? i : -1;
    }

    private static int IndexOfKeyword(string s, string kw, int start, int limit)
    {
        int idx = start;
        while (idx < limit)
        {
            int f = s.IndexOf(kw, idx, limit - idx, StringComparison.Ordinal);
            if (f < 0) return -1;
            bool leftOk = f == start || char.IsWhiteSpace(s[f - 1]) || s[f - 1] == '>';
            int after = f + kw.Length;
            bool rightOk = after >= limit || s[after] == '\r' || s[after] == '\n';
            if (leftOk && rightOk) return f;
            idx = f + 1;
        }
        return -1;
    }

    private static List<int> CollectPageObjectIds(Dictionary<int, PdfObj> objects, int rootObjId)
    {
        var result = new List<int>();
        if (!objects.TryGetValue(rootObjId, out var root))
            return result;
        var pagesMatch = Regex.Match(root.DictPart, @"/Pages\s+(\d+)\s+0\s+R");
        if (!pagesMatch.Success)
            return result;

        int pagesId = int.Parse(pagesMatch.Groups[1].Value, CultureInfo.InvariantCulture);
        void Walk(int nodeId, HashSet<int> seen)
        {
            if (!seen.Add(nodeId) || !objects.TryGetValue(nodeId, out var node))
                return;
            if (Regex.IsMatch(node.DictPart, @"/Type\s*/Page\b"))
            {
                result.Add(nodeId);
                return;
            }
            var kidsMatch = Regex.Match(node.DictPart, @"/Kids\s*\[(.*?)\]", RegexOptions.Singleline);
            if (!kidsMatch.Success) return;
            foreach (Match km in Regex.Matches(kidsMatch.Groups[1].Value, @"(\d+)\s+0\s+R"))
                Walk(int.Parse(km.Groups[1].Value, CultureInfo.InvariantCulture), seen);
        }

        Walk(pagesId, new HashSet<int>());
        return result;
    }

    private static (double X0, double Y0, double X1, double Y1) ResolvePageBox(Dictionary<int, PdfObj> objects, int pageObjId)
    {
        int cur = pageObjId;
        var seen = new HashSet<int>();
        while (seen.Add(cur) && objects.TryGetValue(cur, out var obj))
        {
            foreach (string key in new[] { "CropBox", "MediaBox" })
            {
                var m = Regex.Match(obj.DictPart, $@"/{key}\s*\[\s*([-\d.]+)\s+([-\d.]+)\s+([-\d.]+)\s+([-\d.]+)\s*\]");
                if (m.Success)
                {
                    return (
                        double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture),
                        double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture),
                        double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture),
                        double.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture));
                }
            }
            var parent = Regex.Match(obj.DictPart, @"/Parent\s+(\d+)\s+0\s+R");
            if (!parent.Success) break;
            cur = int.Parse(parent.Groups[1].Value, CultureInfo.InvariantCulture);
        }
        return (0, 0, 595.28, 841.89);
    }

    private static string ResolveResourcesDict(Dictionary<int, PdfObj> objects, int objId)
    {
        int cur = objId;
        var seen = new HashSet<int>();
        while (seen.Add(cur) && objects.TryGetValue(cur, out var obj))
        {
            var ind = Regex.Match(obj.DictPart, @"/Resources\s+(\d+)\s+0\s+R");
            if (ind.Success)
            {
                int resId = int.Parse(ind.Groups[1].Value, CultureInfo.InvariantCulture);
                return objects.TryGetValue(resId, out var rObj) ? rObj.DictPart : string.Empty;
            }

            int idx = obj.DictPart.IndexOf("/Resources", StringComparison.Ordinal);
            if (idx >= 0)
            {
                int sub = ExtractNestedDict(obj.DictPart, idx + "/Resources".Length, out string dict);
                if (sub >= 0) return dict;
            }

            var parent = Regex.Match(obj.DictPart, @"/Parent\s+(\d+)\s+0\s+R");
            if (!parent.Success) break;
            cur = int.Parse(parent.Groups[1].Value, CultureInfo.InvariantCulture);
        }
        return string.Empty;
    }

    private static Dictionary<string, string> ExtractSpotColorSpaces(Dictionary<int, PdfObj> objects, string resourcesDict)
    {
        var spots = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(resourcesDict))
            return spots;

        string csDict = ExtractSubDictValue(objects, resourcesDict, "/ColorSpace");
        if (string.IsNullOrWhiteSpace(csDict))
            return spots;

        // Strip outer << >>
        string inner = csDict.Trim();
        if (inner.StartsWith("<<") && inner.EndsWith(">>"))
            inner = inner[2..^2];

        // Match either `/Name 12 0 R` or `/Name [ /Separation /SpotName ... ]`
        var refMatches = Regex.Matches(inner, @"/([^\s/\[\]<>()]+)\s+(\d+)\s+0\s+R");
        foreach (Match m in refMatches)
        {
            string key = m.Groups[1].Value;
            int targetId = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            if (objects.TryGetValue(targetId, out var target))
            {
                var sep = Regex.Match(target.DictPart, @"\[\s*/Separation\s*/([^\s/\[\]<>()]+)");
                if (sep.Success && IsSpotCutContourName(sep.Groups[1].Value))
                    spots[key] = DecodePdfName(sep.Groups[1].Value);
            }
        }

        var inlineMatches = Regex.Matches(inner, @"/([^\s/\[\]<>()]+)\s*\[\s*/Separation\s*/([^\s/\[\]<>()]+)");
        foreach (Match m in inlineMatches)
        {
            string key = m.Groups[1].Value;
            string spotRaw = m.Groups[2].Value;
            if (IsSpotCutContourName(spotRaw))
                spots[key] = DecodePdfName(spotRaw);
        }

        return spots;
    }

    private static Dictionary<string, int> ExtractFormXObjectRefs(Dictionary<int, PdfObj> objects, string resourcesDict)
    {
        var forms = new Dictionary<string, int>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(resourcesDict))
            return forms;

        string xobjDict = ExtractSubDictValue(objects, resourcesDict, "/XObject");
        if (string.IsNullOrWhiteSpace(xobjDict))
            return forms;

        foreach (Match m in Regex.Matches(xobjDict, @"/([^\s/\[\]<>()]+)\s+(\d+)\s+0\s+R"))
        {
            int id = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            if (objects.TryGetValue(id, out var obj) && Regex.IsMatch(obj.DictPart, @"/Subtype\s*/Form\b"))
                forms[m.Groups[1].Value] = id;
        }
        return forms;
    }

    private static bool AnyFormContainsSpotCutContour(Dictionary<int, PdfObj> objects, Dictionary<string, int> forms, HashSet<int> seen)
    {
        foreach (int id in forms.Values)
        {
            if (!seen.Add(id)) continue;
            string res = ResolveResourcesDict(objects, id);
            if (ExtractSpotColorSpaces(objects, res).Count > 0)
                return true;
            if (AnyFormContainsSpotCutContour(objects, ExtractFormXObjectRefs(objects, res), seen))
                return true;
        }
        return false;
    }

    private static string ExtractSubDictValue(Dictionary<int, PdfObj> objects, string parentDict, string key)
    {
        var ind = Regex.Match(parentDict, Regex.Escape(key) + @"\s+(\d+)\s+0\s+R");
        if (ind.Success)
        {
            int id = int.Parse(ind.Groups[1].Value, CultureInfo.InvariantCulture);
            return objects.TryGetValue(id, out var obj) ? obj.DictPart : string.Empty;
        }
        int idx = parentDict.IndexOf(key, StringComparison.Ordinal);
        if (idx >= 0 && ExtractNestedDict(parentDict, idx + key.Length, out string dict) >= 0)
            return dict;
        return string.Empty;
    }

    private static int ExtractNestedDict(string s, int start, out string dict)
    {
        dict = string.Empty;
        int open = s.IndexOf("<<", start, StringComparison.Ordinal);
        if (open < 0) return -1;
        // Ensure only whitespace between key and <<
        for (int k = start; k < open; k++)
            if (!char.IsWhiteSpace(s[k])) return -1;

        int end = FindMatchingDictEnd(s, open, s.Length);
        if (end < 0) return -1;
        dict = s[open..end];
        return end;
    }

    private static List<int> ResolveContentStreamIds(Dictionary<int, PdfObj> objects, PdfObj pageObj)
    {
        var ids = new List<int>();
        var single = Regex.Match(pageObj.DictPart, @"/Contents\s+(\d+)\s+0\s+R");
        if (single.Success)
        {
            int cid = int.Parse(single.Groups[1].Value, CultureInfo.InvariantCulture);
            if (objects.TryGetValue(cid, out var cObj) && !cObj.IsStream && cObj.BodyText.TrimStart().StartsWith('['))
            {
                foreach (Match m in Regex.Matches(cObj.BodyText, @"(\d+)\s+0\s+R"))
                    ids.Add(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
            }
            else
            {
                ids.Add(cid);
            }
            return ids;
        }

        var arr = Regex.Match(pageObj.DictPart, @"/Contents\s*\[(.*?)\]", RegexOptions.Singleline);
        if (arr.Success)
        {
            foreach (Match m in Regex.Matches(arr.Groups[1].Value, @"(\d+)\s+0\s+R"))
                ids.Add(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
        }
        return ids;
    }

    private static byte[]? DecompressStream(PdfObj obj)
    {
        if (obj.RawStreamBytes == null)
            return null;

        bool isFlate = Regex.IsMatch(obj.DictPart, @"/Filter\s*(?:\[\s*)?/FlateDecode\b");
        if (!isFlate)
            return obj.RawStreamBytes;

        try
        {
            using var input = new MemoryStream(obj.RawStreamBytes);
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            zlib.CopyTo(output);
            return output.ToArray();
        }
        catch
        {
            // Fallback raw deflate if stream lacked 2-byte zlib header
            try
            {
                using var input = new MemoryStream(obj.RawStreamBytes, 2, Math.Max(0, obj.RawStreamBytes.Length - 2));
                using var def = new DeflateStream(input, CompressionMode.Decompress);
                using var output = new MemoryStream();
                def.CopyTo(output);
                return output.ToArray();
            }
            catch
            {
                return null;
            }
        }
    }

    private static byte[] CompressZlib(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var zlib = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(data, 0, data.Length);
        return ms.ToArray();
    }

    private static bool TryParseMatrixEntry(string dict, out PdfMatrix matrix)
    {
        var m = Regex.Match(dict, @"/Matrix\s*\[\s*([-\d.]+)\s+([-\d.]+)\s+([-\d.]+)\s+([-\d.]+)\s+([-\d.]+)\s+([-\d.]+)\s*\]");
        if (m.Success)
        {
            matrix = new PdfMatrix(
                double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture),
                double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture),
                double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture),
                double.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture),
                double.Parse(m.Groups[5].Value, CultureInfo.InvariantCulture),
                double.Parse(m.Groups[6].Value, CultureInfo.InvariantCulture));
            return true;
        }
        matrix = PdfMatrix.Identity;
        return false;
    }

    private static Dictionary<string, T> MergeDicts<T>(Dictionary<string, T> parent, Dictionary<string, T> child)
    {
        var merged = new Dictionary<string, T>(parent, StringComparer.Ordinal);
        foreach (var kv in child)
            merged[kv.Key] = kv.Value;
        return merged;
    }

    private static string UpdateStreamDictForFlate(string dictPart, int newLength)
    {
        string d = Regex.Replace(dictPart, @"/Length\s+\d+(?:\s+0\s+R)?", string.Empty);
        d = Regex.Replace(d, @"/Filter\s*(?:\[[^\]]*\]|/[A-Za-z0-9]+)", string.Empty);
        d = Regex.Replace(d, @"/DecodeParms\s*(?:<<.*?>>|\d+\s+0\s+R|\[[^\]]*\])", string.Empty, RegexOptions.Singleline);
        int close = d.LastIndexOf(">>", StringComparison.Ordinal);
        if (close < 0)
            return $"<< /Filter /FlateDecode /Length {newLength} >>";
        return d[..close].TrimEnd() + $" /Filter /FlateDecode /Length {newLength} >>";
    }

    private static byte[] RebuildPdfWithUpdatedStreams(
        Dictionary<int, PdfObj> objects,
        int rootObjId,
        int? infoObjId,
        Dictionary<int, byte[]> modifiedStreamBodies)
    {
        int maxId = objects.Keys.Max();
        var offsets = new long[maxId + 1];

        using var ms = new MemoryStream();
        void WriteAscii(string s)
        {
            byte[] b = Encoding.ASCII.GetBytes(s);
            ms.Write(b, 0, b.Length);
        }

        WriteAscii("%PDF-1.4\n");
        ms.Write(new byte[] { (byte)'%', 0xE2, 0xE3, 0xCF, 0xD3, (byte)'\n' }, 0, 6);

        foreach (int id in objects.Keys.OrderBy(k => k))
        {
            var obj = objects[id];
            offsets[id] = ms.Position;
            WriteAscii($"{id} 0 obj\n");

            if (obj.IsStream)
            {
                if (modifiedStreamBodies.TryGetValue(id, out var newPlain))
                {
                    byte[] compressed = CompressZlib(newPlain);
                    string updatedDict = UpdateStreamDictForFlate(obj.DictPart, compressed.Length);
                    WriteAscii(updatedDict);
                    WriteAscii("\nstream\n");
                    ms.Write(compressed, 0, compressed.Length);
                    WriteAscii("\nendstream\n");
                }
                else
                {
                    WriteAscii(obj.DictPart);
                    WriteAscii("\nstream\n");
                    if (obj.RawStreamBytes != null)
                        ms.Write(obj.RawStreamBytes, 0, obj.RawStreamBytes.Length);
                    WriteAscii("\nendstream\n");
                }
            }
            else
            {
                byte[] bodyBytes = Encoding.Latin1.GetBytes(obj.BodyText);
                ms.Write(bodyBytes, 0, bodyBytes.Length);
                WriteAscii("\n");
            }

            WriteAscii("endobj\n");
        }

        long xrefPos = ms.Position;
        WriteAscii($"xref\n0 {maxId + 1}\n");
        WriteAscii("0000000000 65535 f \n");
        for (int i = 1; i <= maxId; i++)
        {
            if (offsets[i] > 0)
                WriteAscii($"{offsets[i]:D10} 00000 n \n");
            else
                WriteAscii("0000000000 65535 f \n");
        }

        string infoPart = infoObjId.HasValue && objects.ContainsKey(infoObjId.Value)
            ? $" /Info {infoObjId.Value} 0 R"
            : string.Empty;
        WriteAscii($"trailer\n<< /Size {maxId + 1} /Root {rootObjId} 0 R{infoPart} >>\n");
        WriteAscii($"startxref\n{xrefPos}\n%%EOF\n");
        return ms.ToArray();
    }
}
