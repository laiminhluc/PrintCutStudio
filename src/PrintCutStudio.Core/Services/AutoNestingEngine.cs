using System.Diagnostics;
using Clipper2Lib;
using PrintCutStudio.Core.Models;

namespace PrintCutStudio.Core.Services;

/// <summary>
/// Multi-sheet Auto-Nesting engine with:
/// - Separate Paper Print Margins (default 5 mm) vs Registration Mark Offsets (default 10 mm)
/// - Localized 4-corner Registration Mark Avoidance (protects the 4 corner marks without deleting whole rows/columns)
/// - Two selectable modes: RectangularMaxRects and TrueShapeSaving (bit-packed polygon occupancy)
/// - Two quantity modes: FillSingleSheet (auto-fill 1 sheet) and ExactQuantity (multi-sheet)
/// </summary>
public static class AutoNestingEngine
{
    private const double ClipperScale = 1000.0;

    private readonly record struct RectMm(double X, double Y, double W, double H);

    /// <summary>
    /// Exact geometric keep-out representation of a single corner registration mark in Printable-Area local mm:
    /// - Circle mark: exact circle (CenterX, CenterY, Radius = Diameter/2 + clearance)
    /// - CornerL / Cross mark: exact 2 perpendicular arms expanded by clearance (NOT a giant empty corner box)
    /// </summary>
    private sealed class MarkKeepOutShape
    {
        public required RectMm Bounds { get; init; }
        public bool IsCircle { get; init; }
        public double CenterX { get; init; }
        public double CenterY { get; init; }
        public double Radius { get; init; }
        public RectMm Arm1 { get; init; }
        public RectMm Arm2 { get; init; }

        public bool ContainsPoint(double x, double y)
        {
            if (IsCircle)
            {
                double dx = x - CenterX;
                double dy = y - CenterY;
                return dx * dx + dy * dy <= Radius * Radius;
            }

            return PointInRect(x, y, Arm1) || PointInRect(x, y, Arm2);
        }

        private static bool PointInRect(double x, double y, RectMm r)
            => r.W > 0 && r.H > 0 && x >= r.X && x <= r.X + r.W && y >= r.Y && y <= r.Y + r.H;
    }

    private sealed class PreparedDesignVariant
    {
        public required StickerDesign Design { get; init; }
        public required double RotationDegrees { get; init; }
        public required double BoxMinX { get; init; }
        public required double BoxMinY { get; init; }
        public required double BoxWidthMm { get; init; }
        public required double BoxHeightMm { get; init; }
        public required double PolygonAreaMm2 { get; init; }
        public required List<List<PointMm>> NormalizedPolygonsMm { get; init; }
        public int MaskGridW { get; set; }
        public int MaskGridH { get; set; }
        public ulong[][]? BitMaskRows { get; set; }
    }

    public static NestingResult Nest(
        IReadOnlyList<StickerDesign> designs,
        NestingOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(designs);
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();

        var paper = options.Paper.Clone();
        var marks = options.RegistrationMarks.Clone();
        paper.MarginTopMm = marks.MarginTopMm;
        paper.MarginBottomMm = marks.MarginBottomMm;
        paper.MarginLeftMm = marks.MarginLeftMm;
        paper.MarginRightMm = marks.MarginRightMm;

        // Printable / nesting area is governed by Paper Print Margins (default 5mm), independent of Mark Margins (default 10mm)
        double printW = paper.PrintableWidthMm;
        double printH = paper.PrintableHeightMm;
        double spacing = Math.Max(0.0, options.SpacingMm);

        // Offset from Printable-Area origin (PrintMarginLeft, PrintMarginBottom) to Cutter Cut-Area origin (MarkMarginLeft, MarkMarginBottom)
        double printToCutOffsetX = paper.PrintMarginLeftMm - paper.MarginLeftMm;
        double printToCutOffsetY = paper.PrintMarginBottomMm - paper.MarginBottomMm;

        if (printW <= 1 || printH <= 1)
        {
            return new NestingResult(
                new List<NestedSheet>(),
                designs.Sum(d => Math.Max(0, d.Quantity)),
                0,
                designs.Sum(d => Math.Max(0, d.Quantity)),
                0,
                "Vùng in quá nhỏ (kiểm tra lại khổ giấy và lề giấy).");
        }

        // Compute exact geometric keep-out shapes (Circle / Corner-L / Cross) for the 4 corner registration marks
        // in Printable-Area local coordinates [0..printW] x [0..printH]
        var markKeepOutShapes = options.AvoidRegistrationMarks && marks.IsVisible
            ? BuildMarkKeepOutShapes(paper, marks, options.MarkAvoidanceClearanceMm, printW, printH)
            : new List<MarkKeepOutShape>(0);

        double[] allowedRotations = options.RotationMode switch
        {
            NestingRotationMode.Fixed0 => new[] { 0.0 },
            NestingRotationMode.Orthogonal0Or90 => new[] { 0.0, 90.0 },
            _ => new[] { 0.0, 90.0, 180.0, 270.0 }
        };

        var variantCache = new Dictionary<Guid, List<PreparedDesignVariant>>();
        double gridCellMm = ChooseGridCellMm(printW, printH);
        int padCells = options.Mode == NestingMode.TrueShapeSaving
            ? Math.Max(0, (int)Math.Ceiling((spacing * 0.5) / gridCellMm))
            : 0;

        var activeDesigns = designs.Where(d => d.Quantity > 0).ToList();
        if (activeDesigns.Count == 0)
        {
            var emptySheet = new NestedSheet
            {
                SheetIndex = 1,
                Paper = paper.Clone(),
                RegistrationMarks = marks.Clone(),
                Placements = new List<NestedPlacement>(),
                UtilizationPercent = 0
            };
            return new NestingResult(new List<NestedSheet> { emptySheet }, 0, 0, 0, 0, "Chưa có tem nào để xếp.");
        }

        foreach (var design in activeDesigns)
        {
            if (!variantCache.ContainsKey(design.Id))
            {
                variantCache[design.Id] = BuildVariants(design, allowedRotations, options.Mode, spacing, gridCellMm, padCells);
            }
        }

        NestingResult result;

        if (options.FillSingleSheet)
        {
            if (options.Mode == NestingMode.TrueShapeSaving)
            {
                var trueRes = FillSingleSheetTrueShape(activeDesigns, variantCache, paper, marks, printW, printH, printToCutOffsetX, printToCutOffsetY, markKeepOutShapes, gridCellMm, padCells, cancellationToken);
                var rectRes = FillSingleSheetMaxRects(activeDesigns, variantCache, paper, marks, printW, printH, printToCutOffsetX, printToCutOffsetY, markKeepOutShapes, spacing);
                // Mathematical guarantee: True-Shape paper-saving mode NEVER places fewer stickers than Rectangular Grid!
                result = trueRes.TotalPlacedCount >= rectRes.TotalPlacedCount
                    ? trueRes
                    : rectRes with { Summary = rectRes.Summary.Replace("Khung chữ nhật", "Tiết kiệm giấy (Tối ưu lưới)") };
            }
            else
            {
                result = FillSingleSheetMaxRects(activeDesigns, variantCache, paper, marks, printW, printH, printToCutOffsetX, printToCutOffsetY, markKeepOutShapes, spacing);
            }
        }
        else
        {
            var instances = new List<(StickerDesign Design, List<PreparedDesignVariant> Variants, double SortArea)>();
            foreach (var design in activeDesigns)
            {
                var variants = variantCache[design.Id];
                double sortArea = variants.Count > 0 ? variants[0].PolygonAreaMm2 : (design.WidthMm * design.HeightMm);
                for (int q = 0; q < design.Quantity; q++)
                {
                    instances.Add((design, variants, sortArea));
                }
            }

            instances.Sort((a, b) => b.SortArea.CompareTo(a.SortArea));

            result = options.Mode == NestingMode.TrueShapeSaving
                ? NestTrueShape(instances, paper, marks, printW, printH, printToCutOffsetX, printToCutOffsetY, markKeepOutShapes, gridCellMm, padCells, spacing, cancellationToken)
                : NestMaxRects(instances, paper, marks, printW, printH, printToCutOffsetX, printToCutOffsetY, markKeepOutShapes, spacing);
        }

        // Unified post-pass: center EVERY sheet's content inside the Printable Area [PrintMarginLeft..Width-PrintMarginRight]
        // x [PrintMarginBottom..Height-PrintMarginTop] (strictly independent of registration mark margins).
        CenterAllSheetsInPrintArea(result, variantCache, printW, printH, printToCutOffsetX, printToCutOffsetY, markKeepOutShapes);

        bool wantSLine = options.Mode != NestingMode.GridSharedCut &&
                         (options.EnableSLineCut || options.Mode == NestingMode.SLineContinuous);
        var recordedMode = options.Mode == NestingMode.SLineContinuous
            ? NestingMode.RectangularMaxRects
            : options.Mode;

        foreach (var sheet in result.Sheets)
        {
            sheet.GeneratedMode = recordedMode;
            sheet.IsSLineEnabled = false;
        }

        // Legacy Straight Grid-Cut Mode (RESTORED 100% INTACT: independent straight cuts with pen-up per row/col)
        if (options.Mode == NestingMode.GridSharedCut)
        {
            double extendMm = Math.Max(0.0, options.GridCutExtendMm);
            int totalLines = 0;

            foreach (var sheet in result.Sheets)
            {
                sheet.SharedCutPathsMm = BuildSharedGridCutPathsForSubset(
                    sheet.Paper,
                    sheet.Placements,
                    sheet.Placements,
                    spacing,
                    extendMm,
                    markKeepOutShapes,
                    printToCutOffsetX,
                    printToCutOffsetY);
                totalLines += sheet.SharedCutPathsMm.Count;
            }

            string markSuffix = markKeepOutShapes.Count > 0 ? " · tự né 4 bon" : "";
            string extSuffix = extendMm > 0.005 ? $" · lố rìa +{extendMm:0.#} mm" : "";
            string summary = result.UnplacedCount > 0
                ? $"[Kẻ ô cắt thẳng] Đã xếp {result.TotalPlacedCount}/{result.TotalRequestedCount} tem trên {result.Sheets.Count} tờ · {totalLines} đường cắt thẳng ({result.UnplacedCount} tem không vừa khổ{extSuffix})."
                : $"[Kẻ ô cắt thẳng] Đã xếp {result.TotalPlacedCount} tem trên {result.Sheets.Count} tờ · {totalLines} đường cắt thẳng (phủ giấy {result.AverageUtilizationPercent:0.#}%{extSuffix}{markSuffix}).";
            result = result with { Summary = summary };
        }
        // Orthogonal S-Line Continuous Toolpath Post-Pass (works with ANY nesting mode — RectangularMaxRects or TrueShapeSaving honeycomb — with 0.00 mm shift!)
        else if (wantSLine)
        {
            double extendMm = Math.Max(0.0, options.Mode == NestingMode.SLineContinuous ? options.GridCutExtendMm : options.SLineExtendMm);
            var designLookup = designs.ToDictionary(d => d.Id, d => d);
            int totalPaths = 0;
            int totalSharp = 0;
            int totalCurvedLoops = 0;

            foreach (var sheet in result.Sheets)
            {
                var sline = BuildSLineForSheetCore(
                    sheet,
                    designLookup,
                    spacing,
                    extendMm,
                    markKeepOutShapes,
                    printToCutOffsetX,
                    printToCutOffsetY);

                sheet.SharedCutPathsMm = sline.Paths;
                sheet.IsSLineEnabled = true;
                totalPaths += sline.Paths.Count;
                totalSharp += sline.SharpRectCount;
                totalCurvedLoops += sline.CurvedLoopCount;
            }

            string extNote = totalSharp > 0 && extendMm > 0.005 ? $", lố góc +{extendMm:0.#} mm" : "";
            string loopNote = totalCurvedLoops > 0 ? $", {totalCurvedLoops} vòng ∞" : "";
            result = result with
            {
                Summary = $"{result.Summary.TrimEnd('.')} · S-Line: {totalPaths} nét liền{loopNote}{extNote}."
            };
        }

        return result;
    }

    private static List<MarkKeepOutShape> BuildMarkKeepOutShapes(
        PaperSheet paper,
        RegistrationMarkSpec marks,
        double clearanceMm,
        double printW,
        double printH)
    {
        double c = Math.Max(0.0, clearanceMm);
        var centers = marks.GetMarkCentersOnSheet(paper);
        var shapes = new List<MarkKeepOutShape>(4);

        for (int i = 0; i < centers.Count; i++)
        {
            double cx = centers[i].X - paper.PrintMarginLeftMm;
            double cy = centers[i].Y - paper.PrintMarginBottomMm;

            if (marks.Type == RegistrationMarkType.Circle)
            {
                double r = Math.Max(0.5, marks.DiameterMm * 0.5) + c;
                double rx0 = Math.Clamp(cx - r, 0.0, printW);
                double ry0 = Math.Clamp(cy - r, 0.0, printH);
                double rx1 = Math.Clamp(cx + r, 0.0, printW);
                double ry1 = Math.Clamp(cy + r, 0.0, printH);
                if (rx1 - rx0 > 0.1 && ry1 - ry0 > 0.1)
                {
                    shapes.Add(new MarkKeepOutShape
                    {
                        IsCircle = true,
                        CenterX = cx,
                        CenterY = cy,
                        Radius = r,
                        Bounds = new RectMm(rx0, ry0, rx1 - rx0, ry1 - ry0)
                    });
                }
            }
            else if (marks.Type == RegistrationMarkType.CornerL)
            {
                double armLen = Math.Max(2.0, marks.CornerLLengthMm);
                double halfThick = Math.Max(0.4, marks.CornerLThicknessMm * 0.5) + c;

                // Corner order: 0=BL, 1=BR, 2=TR, 3=TL (matches PrintPdfExporter.DrawRegistrationMarks)
                double sx = (i == 1 || i == 2) ? -1.0 : 1.0;
                double sy = (i == 2 || i == 3) ? -1.0 : 1.0;

                double hx0 = sx > 0 ? cx - halfThick : cx - armLen - halfThick;
                double hx1 = sx > 0 ? cx + armLen + halfThick : cx + halfThick;
                var armH = new RectMm(hx0, cy - halfThick, hx1 - hx0, halfThick * 2.0);

                double vy0 = sy > 0 ? cy - halfThick : cy - armLen - halfThick;
                double vy1 = sy > 0 ? cy + armLen + halfThick : cy + halfThick;
                var armV = new RectMm(cx - halfThick, vy0, halfThick * 2.0, vy1 - vy0);

                double bx0 = Math.Clamp(Math.Min(armH.X, armV.X), 0.0, printW);
                double by0 = Math.Clamp(Math.Min(armH.Y, armV.Y), 0.0, printH);
                double bx1 = Math.Clamp(Math.Max(armH.X + armH.W, armV.X + armV.W), 0.0, printW);
                double by1 = Math.Clamp(Math.Max(armH.Y + armH.H, armV.Y + armV.H), 0.0, printH);
                if (bx1 - bx0 > 0.1 && by1 - by0 > 0.1)
                {
                    shapes.Add(new MarkKeepOutShape
                    {
                        IsCircle = false,
                        CenterX = cx,
                        CenterY = cy,
                        Arm1 = armH,
                        Arm2 = armV,
                        Bounds = new RectMm(bx0, by0, bx1 - bx0, by1 - by0)
                    });
                }
            }
            else // Cross
            {
                double halfArm = Math.Max(1.0, marks.DiameterMm * 0.65) + c;
                double halfThick = Math.Max(0.5, marks.CornerLThicknessMm * 0.5) + c;
                var armH = new RectMm(cx - halfArm, cy - halfThick, halfArm * 2.0, halfThick * 2.0);
                var armV = new RectMm(cx - halfThick, cy - halfArm, halfThick * 2.0, halfArm * 2.0);

                double bx0 = Math.Clamp(cx - halfArm, 0.0, printW);
                double by0 = Math.Clamp(cy - halfArm, 0.0, printH);
                double bx1 = Math.Clamp(cx + halfArm, 0.0, printW);
                double by1 = Math.Clamp(cy + halfArm, 0.0, printH);
                if (bx1 - bx0 > 0.1 && by1 - by0 > 0.1)
                {
                    shapes.Add(new MarkKeepOutShape
                    {
                        IsCircle = false,
                        CenterX = cx,
                        CenterY = cy,
                        Arm1 = armH,
                        Arm2 = armV,
                        Bounds = new RectMm(bx0, by0, bx1 - bx0, by1 - by0)
                    });
                }
            }
        }

        return shapes;
    }

    /// <summary>
    /// Creates a clean True-Shape occupancy bitboard with virtual padding of <paramref name="padCells"/>
    /// on all four sides so inflated spacing halos never waste printable border space.
    /// Mark keep-out zones are verified directly against real visible pixels & actual contours.
    /// </summary>
    private static ulong[][] CreateInitialBitboard(int gridW, int gridH, int padCells)
    {
        return AllocateBoard(gridW + 2 * padCells + 4, gridH + 2 * padCells + 4);
    }

    /// <summary>
    /// Pixel-exact & contour-exact corner registration mark avoidance:
    /// Returns true ONLY when the sticker's actual visible (non-transparent) pixels OR actual cut contour
    /// enters the exact geometric keep-out zone (Circle / Corner-L / Cross) of a registration mark.
    /// Transparent PNG/SVG/PDF corners next to unobstructed marks are KEPT intact!
    /// </summary>
    private static bool OverlapsMarkZones(PreparedDesignVariant variant, double px, double py, List<MarkKeepOutShape> markZones)
        => FindBlockingMarkZone(variant, px, py, markZones) != null;

    private static MarkKeepOutShape? FindBlockingMarkZone(PreparedDesignVariant variant, double px, double py, List<MarkKeepOutShape> markZones)
    {
        if (markZones.Count == 0)
            return null;

        var box = new RectMm(px, py, variant.BoxWidthMm, variant.BoxHeightMm);
        for (int m = 0; m < markZones.Count; m++)
        {
            var mz = markZones[m];
            if (!RectsIntersect(box, mz.Bounds))
                continue;

            // 1. Pixel-accurate ink check: inspects ONLY visible non-transparent pixels inside the mark's exact shape
            if (OpaquePixelsOverlapMark(variant, px, py, mz))
                return mz;

            // 2. Exact cut-contour vs exact mark-shape (Circle / Corner-L / Cross) check
            if (mz.IsCircle)
            {
                if (PolygonsIntersectCircle(variant.NormalizedPolygonsMm, px, py, mz.CenterX, mz.CenterY, mz.Radius))
                    return mz;
            }
            else
            {
                if (PolygonsIntersectRect(variant.NormalizedPolygonsMm, px, py, mz.Arm1) ||
                    PolygonsIntersectRect(variant.NormalizedPolygonsMm, px, py, mz.Arm2))
                    return mz;
            }
        }

        return null;
    }

    /// <summary>
    /// Samples only the tiny intersection between the rotated artwork rectangle and the mark keep-out shape
    /// against StickerDesign.OpaquePixelMask. Transparent corners (mask == 0) do NOT trigger false removal!
    /// </summary>
    private static bool OpaquePixelsOverlapMark(PreparedDesignVariant variant, double boxPlaceX, double boxPlaceY, MarkKeepOutShape mark)
    {
        var design = variant.Design;
        var mask = design.OpaquePixelMask;
        int maskW = design.OpaquePixelMaskWidth;
        int maskH = design.OpaquePixelMaskHeight;
        if (mask == null || maskW <= 0 || maskH <= 0 || mask.Length < maskW * maskH)
            return false;

        double artW = Math.Max(0.1, design.WidthMm);
        double artH = Math.Max(0.1, design.HeightMm);
        double artOriginX = boxPlaceX - variant.BoxMinX;
        double artOriginY = boxPlaceY - variant.BoxMinY;
        var (rotW, rotH) = NestedPlacement.GetRotatedBoxSize(artW, artH, variant.RotationDegrees);

        // Intersect rotated artwork rect [artOriginX..artOriginX+rotW] with mark outer bounds
        double ox0 = Math.Max(artOriginX, mark.Bounds.X);
        double oy0 = Math.Max(artOriginY, mark.Bounds.Y);
        double ox1 = Math.Min(artOriginX + rotW, mark.Bounds.X + mark.Bounds.W);
        double oy1 = Math.Min(artOriginY + rotH, mark.Bounds.Y + mark.Bounds.H);
        if (ox1 <= ox0 + 1e-6 || oy1 <= oy0 + 1e-6)
            return false;

        int deg = (((int)Math.Round(variant.RotationDegrees)) % 360 + 360) % 360;
        double stepX = Math.Clamp(rotW / Math.Max(1, deg is 90 or 270 ? maskH : maskW), 0.15, 0.5);
        double stepY = Math.Clamp(rotH / Math.Max(1, deg is 90 or 270 ? maskW : maskH), 0.15, 0.5);

        for (double sy = oy0 + stepY * 0.5; sy < oy1; sy += stepY)
        {
            for (double sx = ox0 + stepX * 0.5; sx < ox1; sx += stepX)
            {
                if (!mark.ContainsPoint(sx, sy))
                    continue;

                // Exact inverse of NestedPlacement.TransformLocalToCutArea
                double rx = sx - artOriginX;
                double ry = sy - artOriginY;
                double localX, localY;
                switch (deg)
                {
                    case 90:
                        localX = ry;
                        localY = artH - rx;
                        break;
                    case 180:
                        localX = artW - rx;
                        localY = artH - ry;
                        break;
                    case 270:
                        localX = artW - ry;
                        localY = rx;
                        break;
                    default:
                        localX = rx;
                        localY = ry;
                        break;
                }

                if (localX < 0 || localX >= artW || localY < 0 || localY >= artH)
                    continue;

                int ix = Math.Clamp((int)(localX / artW * maskW), 0, maskW - 1);
                int iy = Math.Clamp((int)((1.0 - localY / artH) * maskH), 0, maskH - 1);
                if (mask[iy * maskW + ix] != 0)
                    return true;
            }
        }

        return false;
    }

    private static bool PolygonsIntersectCircle(List<List<PointMm>> polys, double offsetX, double offsetY, double cx, double cy, double radius)
    {
        double rSq = radius * radius;
        foreach (var poly in polys)
        {
            int n = poly.Count;
            if (n < 3) continue;

            // 1. Circle center inside polygon?
            if (PointInPolygon(cx, cy, poly, offsetX, offsetY))
                return true;

            // 2. Any polygon edge within 'radius' of circle center?
            for (int i = 0; i < n; i++)
            {
                var a = poly[i];
                var b = poly[(i + 1) % n];
                double distSq = PointToSegmentDistanceSquared(cx, cy, a.X + offsetX, a.Y + offsetY, b.X + offsetX, b.Y + offsetY);
                if (distSq <= rSq)
                    return true;
            }
        }

        return false;
    }

    private static double PointToSegmentDistanceSquared(double px, double py, double ax, double ay, double bx, double by)
    {
        double abx = bx - ax;
        double aby = by - ay;
        double lenSq = abx * abx + aby * aby;
        if (lenSq < 1e-12)
        {
            double dx0 = px - ax;
            double dy0 = py - ay;
            return dx0 * dx0 + dy0 * dy0;
        }

        double t = Math.Clamp(((px - ax) * abx + (py - ay) * aby) / lenSq, 0.0, 1.0);
        double projX = ax + t * abx;
        double projY = ay + t * aby;
        double dx = px - projX;
        double dy = py - projY;
        return dx * dx + dy * dy;
    }

    private static bool PolygonsIntersectRect(List<List<PointMm>> polys, double offsetX, double offsetY, RectMm r)
    {
        double rx0 = r.X, ry0 = r.Y, rx1 = r.X + r.W, ry1 = r.Y + r.H;

        foreach (var poly in polys)
        {
            int n = poly.Count;
            if (n < 3) continue;

            // 1. Any polygon vertex inside rect?
            for (int i = 0; i < n; i++)
            {
                double vx = poly[i].X + offsetX;
                double vy = poly[i].Y + offsetY;
                if (vx > rx0 + 1e-6 && vx < rx1 - 1e-6 && vy > ry0 + 1e-6 && vy < ry1 - 1e-6)
                    return true;
            }

            // 2. Any rect corner (or center) inside polygon?
            if (PointInPolygon(rx0, ry0, poly, offsetX, offsetY) ||
                PointInPolygon(rx1, ry0, poly, offsetX, offsetY) ||
                PointInPolygon(rx1, ry1, poly, offsetX, offsetY) ||
                PointInPolygon(rx0, ry1, poly, offsetX, offsetY) ||
                PointInPolygon((rx0 + rx1) * 0.5, (ry0 + ry1) * 0.5, poly, offsetX, offsetY))
                return true;

            // 3. Any polygon edge intersects any rect edge?
            for (int i = 0; i < n; i++)
            {
                var a = poly[i];
                var b = poly[(i + 1) % n];
                double ax = a.X + offsetX, ay = a.Y + offsetY;
                double bx = b.X + offsetX, by = b.Y + offsetY;
                if (SegmentIntersectsRect(ax, ay, bx, by, rx0, ry0, rx1, ry1))
                    return true;
            }
        }

        return false;
    }

    private static bool PointInPolygon(double px, double py, List<PointMm> poly, double ox, double oy)
    {
        bool inside = false;
        int n = poly.Count;
        for (int i = 0, j = n - 1; i < n; j = i++)
        {
            double xi = poly[i].X + ox, yi = poly[i].Y + oy;
            double xj = poly[j].X + ox, yj = poly[j].Y + oy;
            if (((yi > py) != (yj > py)) &&
                (px < (xj - xi) * (py - yi) / (yj - yi) + xi))
            {
                inside = !inside;
            }
        }
        return inside;
    }

    private static bool SegmentIntersectsRect(double x0, double y0, double x1, double y1, double rx0, double ry0, double rx1, double ry1)
    {
        // Liang-Barsky line clipping against [rx0, rx1] x [ry0, ry1]
        double dx = x1 - x0;
        double dy = y1 - y0;
        double t0 = 0.0, t1 = 1.0;

        bool Clip(double p, double q)
        {
            if (Math.Abs(p) < 1e-12)
                return q >= 0;
            double t = q / p;
            if (p < 0)
            {
                if (t > t1) return false;
                if (t > t0) t0 = t;
            }
            else
            {
                if (t < t0) return false;
                if (t < t1) t1 = t;
            }
            return true;
        }

        return Clip(-dx, x0 - rx0) &&
               Clip(dx, rx1 - x0) &&
               Clip(-dy, y0 - ry0) &&
               Clip(dy, ry1 - y0) &&
               t0 <= t1;
    }

    private static NestingResult FillSingleSheetMaxRects(
        List<StickerDesign> designs,
        Dictionary<Guid, List<PreparedDesignVariant>> variantCache,
        PaperSheet paper,
        RegistrationMarkSpec marks,
        double printW,
        double printH,
        double offsetX,
        double offsetY,
        List<MarkKeepOutShape> markZones,
        double spacing)
    {
        // Single design (most common shop workflow): clean uniform grid + optional single neat residual strip
        if (designs.Count == 1)
        {
            var variants = variantCache[designs[0].Id];
            var (placements, usedArea) = BuildBestUniformGridLayout(variants, printW, printH, offsetX, offsetY, markZones, spacing, maxItems: 5000);
            return FinalizeResult(
                new List<(List<NestedPlacement>, double)> { (placements, usedArea) },
                paper,
                marks,
                placements.Count,
                placements.Count == 0 ? 1 : 0,
                "Khung chữ nhật · Xếp đầy 1 tờ",
                markAvoidanceActive: markZones.Count > 0);
        }

        // Multiple designs: clean row-by-row shelf fill (keeps every row aligned, skips only corner mark cells)
        var ordered = designs
            .OrderByDescending(d => variantCache[d.Id][0].PolygonAreaMm2)
            .ToList();

        var shelfPlacements = new List<NestedPlacement>();
        double totalUsedArea = 0;
        double curY = 0;
        const int maxSafetyItems = 5000;
        int designCursor = 0;

        while (curY < printH - 1e-6 && shelfPlacements.Count < maxSafetyItems)
        {
            // Pick primary variant (upright 0° preferred) for current row height
            var rowCandidates = ordered
                .Select(d => PickPreferredVariantForShelf(variantCache[d.Id], printW, printH - curY))
                .Where(v => v != null)
                .Cast<PreparedDesignVariant>()
                .ToList();

            if (rowCandidates.Count == 0)
                break;

            double rowHeight = rowCandidates.Max(v => v.BoxHeightMm);
            double curX = 0;
            bool placedInRow = false;

            while (curX < printW - 1e-6 && shelfPlacements.Count < maxSafetyItems)
            {
                PreparedDesignVariant? chosen = null;
                for (int k = 0; k < ordered.Count; k++)
                {
                    var d = ordered[(designCursor + k) % ordered.Count];
                    var v = PickPreferredVariantForShelf(variantCache[d.Id], printW - curX, printH - curY);
                    if (v != null && v.BoxHeightMm <= rowHeight + 1e-6 && curX + v.BoxWidthMm <= printW + 1e-6)
                    {
                        chosen = v;
                        designCursor = (designCursor + k + 1) % ordered.Count;
                        break;
                    }
                }

                if (chosen == null)
                    break;

                var blocker = FindBlockingMarkZone(chosen, curX, curY, markZones);
                if (blocker != null)
                {
                    // Skip ONLY past this corner mark along the same row (never drop the whole row!)
                    curX = Math.Max(curX + 1.0, blocker.Bounds.X + blocker.Bounds.W);
                    continue;
                }

                shelfPlacements.Add(CreatePlacement(chosen, curX + offsetX, curY + offsetY));
                totalUsedArea += chosen.PolygonAreaMm2;
                curX += chosen.BoxWidthMm + spacing;
                placedInRow = true;
            }

            if (!placedInRow)
            {
                // Advance past bottom corner mark if it blocked the whole first strip
                var yBlocker = markZones
                    .Where(mz => curY < mz.Bounds.Y + mz.Bounds.H - 1e-6 && curY + rowHeight > mz.Bounds.Y + 1e-6)
                    .OrderBy(mz => mz.Bounds.Y + mz.Bounds.H)
                    .FirstOrDefault();
                if (yBlocker != null)
                    curY = yBlocker.Bounds.Y + yBlocker.Bounds.H;
                else
                    break;
            }
            else
            {
                curY += rowHeight + spacing;
            }
        }

        return FinalizeResult(
            new List<(List<NestedPlacement>, double)> { (shelfPlacements, totalUsedArea) },
            paper,
            marks,
            shelfPlacements.Count,
            shelfPlacements.Count == 0 ? 1 : 0,
            "Khung chữ nhật · Xếp đầy 1 tờ");
    }

    /// <summary>
    /// Builds a crisp, uniform row/column grid layout for a single sticker design.
    /// Compares upright (0°) grid vs rotated (90°) grid (+ at most 1 neat residual edge strip if space allows),
    /// omits ONLY individual cells overlapping the 4 corner mark keep-out zones, and centers cleanly.
    /// </summary>
    private static (List<NestedPlacement> Placements, double UsedArea) BuildBestUniformGridLayout(
        List<PreparedDesignVariant> variants,
        double printW,
        double printH,
        double offsetX,
        double offsetY,
        List<MarkKeepOutShape> markZones,
        double spacing,
        int maxItems)
    {
        var v0 = variants.FirstOrDefault(v => Math.Abs(v.RotationDegrees) < 0.5) ?? variants[0];
        var v90 = variants.FirstOrDefault(v => Math.Abs(v.RotationDegrees - 90.0) < 0.5);

        var candidates = new List<(List<(PreparedDesignVariant Var, double X, double Y)> Cells, bool HasResidualStrip, int Priority)>();

        // 1. Pure upright (0°) uniform grid
        candidates.Add((GenerateUniformGridCells(v0, null, printW, printH, markZones, spacing, centerBlock: true), false, 0));

        // 2. Upright (0°) uniform grid + 1 clean right/top residual 90° strip (only if rotation 90° allowed)
        if (v90 != null)
        {
            candidates.Add((GenerateUniformGridCells(v0, v90, printW, printH, markZones, spacing, centerBlock: false), true, 1));
            // 3. Pure rotated (90°) uniform grid
            candidates.Add((GenerateUniformGridCells(v90, null, printW, printH, markZones, spacing, centerBlock: true), false, 2));
            // 4. Rotated (90°) uniform grid + 1 clean right/top residual 0° strip
            candidates.Add((GenerateUniformGridCells(v90, v0, printW, printH, markZones, spacing, centerBlock: false), true, 3));
        }

        // Choose layout with the highest sticker count; on ties, prefer pure uniform grid (no mixed orientation!)
        var best = candidates
            .OrderByDescending(c => Math.Min(c.Cells.Count, maxItems))
            .ThenBy(c => c.HasResidualStrip ? 1 : 0)
            .ThenBy(c => c.Priority)
            .First();

        var placements = new List<NestedPlacement>(Math.Min(best.Cells.Count, maxItems));
        double usedArea = 0;

        foreach (var cell in best.Cells.Take(maxItems))
        {
            placements.Add(CreatePlacement(cell.Var, cell.X + offsetX, cell.Y + offsetY));
            usedArea += cell.Var.PolygonAreaMm2;
        }

        return (placements, usedArea);
    }

    private static List<(PreparedDesignVariant Var, double X, double Y)> GenerateUniformGridCells(
        PreparedDesignVariant mainVar,
        PreparedDesignVariant? residualVar,
        double printW,
        double printH,
        List<MarkKeepOutShape> markZones,
        double spacing,
        bool centerBlock)
    {
        var cells = new List<(PreparedDesignVariant Var, double X, double Y)>();
        double w = mainVar.BoxWidthMm;
        double h = mainVar.BoxHeightMm;

        if (w > printW + 1e-6 || h > printH + 1e-6)
            return cells;

        int cols = (int)Math.Floor((printW + spacing + 1e-6) / (w + spacing));
        int rows = (int)Math.Floor((printH + spacing + 1e-6) / (h + spacing));
        if (cols <= 0 || rows <= 0)
            return cells;

        double mainBlockW = cols * w + (cols - 1) * spacing;
        double mainBlockH = rows * h + (rows - 1) * spacing;

        // Check if a clean residual strip fits on the right or top
        double remRightW = printW - mainBlockW - spacing;
        double remTopH = printH - mainBlockH - spacing;
        bool useRightStrip = residualVar != null && remRightW >= residualVar.BoxWidthMm - 1e-6 && printH >= residualVar.BoxHeightMm - 1e-6;
        bool useTopStrip = residualVar != null && !useRightStrip && remTopH >= residualVar.BoxHeightMm - 1e-6 && printW >= residualVar.BoxWidthMm - 1e-6;

        // If both could fit, pick whichever residual strip adds more aligned items
        if (residualVar != null && remRightW >= residualVar.BoxWidthMm - 1e-6 && remTopH >= residualVar.BoxHeightMm - 1e-6)
        {
            int rightCols = (int)Math.Floor((remRightW + spacing + 1e-6) / (residualVar.BoxWidthMm + spacing));
            int rightRows = (int)Math.Floor((printH + spacing + 1e-6) / (residualVar.BoxHeightMm + spacing));
            int topCols = (int)Math.Floor((printW + spacing + 1e-6) / (residualVar.BoxWidthMm + spacing));
            int topRows = (int)Math.Floor((remTopH + spacing + 1e-6) / (residualVar.BoxHeightMm + spacing));
            useRightStrip = (rightCols * rightRows) >= (topCols * topRows);
            useTopStrip = !useRightStrip;
        }

        double totalW = mainBlockW;
        double totalH = mainBlockH;
        int rStripCols = 0, rStripRows = 0, tStripCols = 0, tStripRows = 0;

        if (useRightStrip && residualVar != null)
        {
            rStripCols = (int)Math.Floor((remRightW + spacing + 1e-6) / (residualVar.BoxWidthMm + spacing));
            rStripRows = (int)Math.Floor((printH + spacing + 1e-6) / (residualVar.BoxHeightMm + spacing));
            if (rStripCols > 0 && rStripRows > 0)
                totalW = mainBlockW + spacing + rStripCols * residualVar.BoxWidthMm + (rStripCols - 1) * spacing;
            else
                useRightStrip = false;
        }
        else if (useTopStrip && residualVar != null)
        {
            tStripCols = (int)Math.Floor((printW + spacing + 1e-6) / (residualVar.BoxWidthMm + spacing));
            tStripRows = (int)Math.Floor((remTopH + spacing + 1e-6) / (residualVar.BoxHeightMm + spacing));
            if (tStripCols > 0 && tStripRows > 0)
                totalH = mainBlockH + spacing + tStripRows * residualVar.BoxHeightMm + (tStripRows - 1) * spacing;
            else
                useTopStrip = false;
        }

        double originX = centerBlock ? Math.Max(0.0, (printW - totalW) * 0.5) : Math.Max(0.0, (printW - totalW) * 0.5);
        double originY = centerBlock ? Math.Max(0.0, (printH - totalH) * 0.5) : Math.Max(0.0, (printH - totalH) * 0.5);

        // 1. Place main uniform grid (bottom-to-top, left-to-right); omit ONLY individual cells whose real pixels/contour cover a corner mark!
        for (int r = 0; r < rows; r++)
        {
            double y = originY + r * (h + spacing);
            for (int c = 0; c < cols; c++)
            {
                double x = originX + c * (w + spacing);
                if (!OverlapsMarkZones(mainVar, x, y, markZones))
                    cells.Add((mainVar, x, y));
            }
        }

        // 2. Place optional clean residual strip (aligned neatly along the right or top edge)
        if (useRightStrip && residualVar != null)
        {
            double stripStartX = originX + mainBlockW + spacing;
            double stripBlockH = rStripRows * residualVar.BoxHeightMm + (rStripRows - 1) * spacing;
            double stripOriginY = Math.Max(0.0, (printH - stripBlockH) * 0.5);

            for (int r = 0; r < rStripRows; r++)
            {
                double y = stripOriginY + r * (residualVar.BoxHeightMm + spacing);
                for (int c = 0; c < rStripCols; c++)
                {
                    double x = stripStartX + c * (residualVar.BoxWidthMm + spacing);
                    if (x + residualVar.BoxWidthMm <= printW + 1e-6 &&
                        y + residualVar.BoxHeightMm <= printH + 1e-6 &&
                        !OverlapsMarkZones(residualVar, x, y, markZones))
                    {
                        cells.Add((residualVar, x, y));
                    }
                }
            }
        }
        else if (useTopStrip && residualVar != null)
        {
            double stripStartY = originY + mainBlockH + spacing;
            double stripBlockW = tStripCols * residualVar.BoxWidthMm + (tStripCols - 1) * spacing;
            double stripOriginX = Math.Max(0.0, (printW - stripBlockW) * 0.5);

            for (int r = 0; r < tStripRows; r++)
            {
                double y = stripStartY + r * (residualVar.BoxHeightMm + spacing);
                for (int c = 0; c < tStripCols; c++)
                {
                    double x = stripOriginX + c * (residualVar.BoxWidthMm + spacing);
                    if (x + residualVar.BoxWidthMm <= printW + 1e-6 &&
                        y + residualVar.BoxHeightMm <= printH + 1e-6 &&
                        !OverlapsMarkZones(residualVar, x, y, markZones))
                    {
                        cells.Add((residualVar, x, y));
                    }
                }
            }
        }

        return cells;
    }

    private static PreparedDesignVariant? PickPreferredVariantForShelf(
        List<PreparedDesignVariant> variants,
        double availW,
        double availH)
    {
        // Always prefer upright (0°) first so rows look orderly; fall back to 90° only if 0° doesn't fit
        var v0 = variants.FirstOrDefault(v => Math.Abs(v.RotationDegrees) < 0.5);
        if (v0 != null && v0.BoxWidthMm <= availW + 1e-6 && v0.BoxHeightMm <= availH + 1e-6)
            return v0;

        return variants.FirstOrDefault(v => v.BoxWidthMm <= availW + 1e-6 && v.BoxHeightMm <= availH + 1e-6);
    }

    private static NestingResult FillSingleSheetTrueShape(
        List<StickerDesign> designs,
        Dictionary<Guid, List<PreparedDesignVariant>> variantCache,
        PaperSheet paper,
        RegistrationMarkSpec marks,
        double printW,
        double printH,
        double offsetX,
        double offsetY,
        List<MarkKeepOutShape> markZones,
        double gridCellMm,
        int padCells,
        CancellationToken cancellationToken)
    {
        var (bestPlacements, bestUsedArea) = BuildBestTrueShapeSingleSheet(
            designs, variantCache, printW, printH, offsetX, offsetY, markZones, gridCellMm, padCells, maxItems: 5000, cancellationToken);

        return FinalizeResult(
            new List<(List<NestedPlacement>, double)> { (bestPlacements, bestUsedArea) },
            paper,
            marks,
            bestPlacements.Count,
            bestPlacements.Count == 0 ? 1 : 0,
            "Tiết kiệm giấy · Xếp đầy 1 tờ",
            markAvoidanceActive: markZones.Count > 0);
    }

    private static (List<NestedPlacement> Placements, double UsedArea) BuildBestTrueShapeSingleSheet(
        List<StickerDesign> designs,
        Dictionary<Guid, List<PreparedDesignVariant>> variantCache,
        double printW,
        double printH,
        double offsetX,
        double offsetY,
        List<MarkKeepOutShape> markZones,
        double gridCellMm,
        int padCells,
        int maxItems,
        CancellationToken cancellationToken)
    {
        int gridW = Math.Max(1, (int)Math.Ceiling(printW / gridCellMm));
        int gridH = Math.Max(1, (int)Math.Ceiling(printH / gridCellMm));

        var ordered = designs
            .OrderByDescending(d => variantCache[d.Id][0].PolygonAreaMm2)
            .ToList();

        var bestPlacements = new List<NestedPlacement>();
        double bestUsedArea = 0;

        void ConsiderCandidate(List<NestedPlacement> candPlacements, double candArea)
        {
            if (candPlacements.Count > bestPlacements.Count ||
                (candPlacements.Count == bestPlacements.Count && candArea > bestUsedArea + 0.1))
            {
                bestPlacements = candPlacements;
                bestUsedArea = candArea;
            }
        }

        double minBoxArea = ordered
            .SelectMany(d => variantCache[d.Id])
            .Select(v => Math.Max(1.0, v.BoxWidthMm * v.BoxHeightMm))
            .DefaultIfEmpty(100.0)
            .Min();
        int estimatedMaxItems = (int)Math.Min(maxItems, (printW * printH) / minBoxArea);

        // Single-design high-density interlocked pair-tiling strategies:
        // Phase 1: Run all 6 ultra-fast O(N) pure interlocked tilings (< 10 ms even for 1,600 tiny stickers on A3).
        // Phase 2: Run residual bitboard fill ONLY on the best horizontal winner + best vertical winner (fast monotonic scan).
        if (ordered.Count == 1)
        {
            var variants = variantCache[ordered[0].Id];
            var v0 = variants.FirstOrDefault(v => Math.Abs(v.RotationDegrees) < 0.5) ?? variants[0];
            var v180 = variants.FirstOrDefault(v => Math.Abs(v.RotationDegrees - 180.0) < 0.5);
            var v90 = variants.FirstOrDefault(v => Math.Abs(v.RotationDegrees - 90.0) < 0.5);
            var v270 = variants.FirstOrDefault(v => Math.Abs(v.RotationDegrees - 270.0) < 0.5);

            var horizCandidates = new List<(ulong[][] Board, List<NestedPlacement> Placements, double UsedArea, bool IsCentered)>(6);
            if (v180 != null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                horizCandidates.Add(RunInterlockedRowTilingPure(
                    v0, v180, gridW, gridH, padCells, printW, printH, offsetX, offsetY, markZones, gridCellMm, maxItems, centerLattice: true));
                horizCandidates.Add(RunInterlockedRowTilingPure(
                    v0, v180, gridW, gridH, padCells, printW, printH, offsetX, offsetY, markZones, gridCellMm, maxItems, centerLattice: false));
                horizCandidates.Add(RunInterlockedRowTilingPure(
                    v180, v0, gridW, gridH, padCells, printW, printH, offsetX, offsetY, markZones, gridCellMm, maxItems, centerLattice: true));
                horizCandidates.Add(RunInterlockedRowTilingPure(
                    v180, v0, gridW, gridH, padCells, printW, printH, offsetX, offsetY, markZones, gridCellMm, maxItems, centerLattice: false));
            }

            cancellationToken.ThrowIfCancellationRequested();
            horizCandidates.Add(RunInterlockedRowTilingPure(
                v0, v0, gridW, gridH, padCells, printW, printH, offsetX, offsetY, markZones, gridCellMm, maxItems, centerLattice: true));
            horizCandidates.Add(RunInterlockedRowTilingPure(
                v0, v0, gridW, gridH, padCells, printW, printH, offsetX, offsetY, markZones, gridCellMm, maxItems, centerLattice: false));

            var bestHoriz = horizCandidates
                .OrderByDescending(c => c.Placements.Count)
                .ThenByDescending(c => c.IsCentered ? 1 : 0)
                .ThenByDescending(c => c.UsedArea)
                .FirstOrDefault();

            if (bestHoriz.Board != null)
            {
                double hArea = bestHoriz.UsedArea;
                FillResidualBitboard(bestHoriz.Board, variants, gridW, gridH, printW, printH, offsetX, offsetY, markZones, gridCellMm,
                    bestHoriz.Placements, ref hArea, maxItems, budgetMs: 120, cancellationToken);
                ConsiderCandidate(bestHoriz.Placements, hArea);
            }

            if (v90 != null)
            {
                var vertCandidates = new List<(ulong[][] Board, List<NestedPlacement> Placements, double UsedArea, bool IsCentered)>(6);
                if (v270 != null)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    vertCandidates.Add(RunInterlockedColumnTilingPure(
                        v90, v270, gridW, gridH, padCells, printW, printH, offsetX, offsetY, markZones, gridCellMm, maxItems, centerLattice: true));
                    vertCandidates.Add(RunInterlockedColumnTilingPure(
                        v90, v270, gridW, gridH, padCells, printW, printH, offsetX, offsetY, markZones, gridCellMm, maxItems, centerLattice: false));
                    vertCandidates.Add(RunInterlockedColumnTilingPure(
                        v270, v90, gridW, gridH, padCells, printW, printH, offsetX, offsetY, markZones, gridCellMm, maxItems, centerLattice: true));
                    vertCandidates.Add(RunInterlockedColumnTilingPure(
                        v270, v90, gridW, gridH, padCells, printW, printH, offsetX, offsetY, markZones, gridCellMm, maxItems, centerLattice: false));
                }

                cancellationToken.ThrowIfCancellationRequested();
                vertCandidates.Add(RunInterlockedColumnTilingPure(
                    v90, v90, gridW, gridH, padCells, printW, printH, offsetX, offsetY, markZones, gridCellMm, maxItems, centerLattice: true));
                vertCandidates.Add(RunInterlockedColumnTilingPure(
                    v90, v90, gridW, gridH, padCells, printW, printH, offsetX, offsetY, markZones, gridCellMm, maxItems, centerLattice: false));

                var bestVert = vertCandidates
                    .OrderByDescending(c => c.Placements.Count)
                    .ThenByDescending(c => c.IsCentered ? 1 : 0)
                    .ThenByDescending(c => c.UsedArea)
                    .FirstOrDefault();

                if (bestVert.Board != null)
                {
                    double vArea = bestVert.UsedArea;
                    FillResidualBitboard(bestVert.Board, variants, gridW, gridH, printW, printH, offsetX, offsetY, markZones, gridCellMm,
                        bestVert.Placements, ref vArea, maxItems, budgetMs: 120, cancellationToken);
                    ConsiderCandidate(bestVert.Placements, vArea);
                }
            }
        }

        // Greedy Bitboard fallbacks:
        // Always run for multi-design sheets; for single-design sheets only run when item count is modest (<= 160),
        // since on dense sheets (e.g. 1,000+ 10x7mm stickers on A3) interlocked tiling already dominates by orders of magnitude.
        if (ordered.Count > 1 || estimatedMaxItems <= 160)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (blPlacements, blArea) = RunGreedyBitboardFill(
                ordered, variantCache, gridW, gridH, padCells, printW, printH, offsetX, offsetY, markZones, gridCellMm,
                leftFirst: false, maxItems, budgetMs: 250, cancellationToken);
            ConsiderCandidate(blPlacements, blArea);

            cancellationToken.ThrowIfCancellationRequested();
            var (lbPlacements, lbArea) = RunGreedyBitboardFill(
                ordered, variantCache, gridW, gridH, padCells, printW, printH, offsetX, offsetY, markZones, gridCellMm,
                leftFirst: true, maxItems, budgetMs: 250, cancellationToken);
            ConsiderCandidate(lbPlacements, lbArea);
        }

        return (bestPlacements, bestUsedArea);
    }

    private static (List<NestedPlacement> Placements, double UsedArea) RunGreedyBitboardFill(
        List<StickerDesign> ordered,
        Dictionary<Guid, List<PreparedDesignVariant>> variantCache,
        int gridW,
        int gridH,
        int padCells,
        double printW,
        double printH,
        double offsetX,
        double offsetY,
        List<MarkKeepOutShape> markZones,
        double gridCellMm,
        bool leftFirst,
        int maxItems,
        int budgetMs,
        CancellationToken cancellationToken)
    {
        var board = CreateInitialBitboard(gridW, gridH, padCells);
        var placements = new List<NestedPlacement>();
        double usedArea = 0;
        var sw = Stopwatch.StartNew();

        // Monotonic scan cursor per design & variant: eliminates O(N * W * H) rescanning!
        var cursors = ordered.ToDictionary(d => d.Id, d => new int[variantCache[d.Id].Count]);

        bool placedAny = true;
        while (placedAny && placements.Count < maxItems)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (sw.ElapsedMilliseconds >= budgetMs)
                break;

            placedAny = false;
            foreach (var d in ordered)
            {
                if (sw.ElapsedMilliseconds >= budgetMs)
                    break;

                var variants = variantCache[d.Id];
                var minStarts = cursors[d.Id];
                if (TryFindBestBitboardSlot(board, gridW, gridH, variants, printW, printH, gridCellMm, markZones, leftFirst,
                    minStarts, cancellationToken, out var bestVar, out int bestGx, out int bestGy))
                {
                    StampBitMask(board, bestVar.BitMaskRows!, bestGx, bestGy);
                    placements.Add(CreatePlacement(bestVar, bestGx * gridCellMm + offsetX, bestGy * gridCellMm + offsetY));
                    usedArea += bestVar.PolygonAreaMm2;
                    placedAny = true;
                    if (placements.Count >= maxItems)
                        break;
                }
            }
        }

        return (placements, usedArea);
    }

    /// <summary>
    /// Strategy A: Interlocks alternating horizontal rows (varA + varB) at sheet-count-optimal pitch with zero wave drift.
    /// Supports both pre-centered lattice placement (balanced margins + avoids corner marks naturally) and bottom-left placement.
    /// Runs in O(N) time (< 2 ms even for 1,600+ stickers on A3).
    /// </summary>
    private static (ulong[][] Board, List<NestedPlacement> Placements, double UsedArea, bool IsCentered) RunInterlockedRowTilingPure(
        PreparedDesignVariant varA,
        PreparedDesignVariant varB,
        int gridW,
        int gridH,
        int padCells,
        double printW,
        double printH,
        double offsetX,
        double offsetY,
        List<MarkKeepOutShape> markZones,
        double cellMm,
        int maxItems,
        bool centerLattice)
    {
        var board = CreateInitialBitboard(gridW, gridH, padCells);
        var placements = new List<NestedPlacement>();
        double usedArea = 0;

        if (varA.BitMaskRows == null || varB.BitMaskRows == null)
            return (board, placements, 0, centerLattice);

        int maxGxA = (int)Math.Floor((printW - varA.BoxWidthMm) / cellMm);
        int maxGxB = (int)Math.Floor((printW - varB.BoxWidthMm) / cellMm);
        int maxGyA = (int)Math.Floor((printH - varA.BoxHeightMm) / cellMm);
        int maxGyB = (int)Math.Floor((printH - varB.BoxHeightMm) / cellMm);
        if (maxGxA < 0 || maxGyA < 0)
            return (board, placements, 0, centerLattice);

        int stepX = FindTightHorizontalStep(varA);
        var (shiftX_B, stepY_AB, stepY_BA) = FindTightInterlockedRowPitch(varA, varB, stepX, maxGxA, maxGxB, maxGyA, maxGyB);

        int originGx = 0;
        int originGy = 0;
        if (centerLattice)
        {
            double maxEndX = 0;
            double maxEndY = 0;
            int simY = 0;
            bool simRowB = false;
            while (true)
            {
                var v = simRowB ? varB : varA;
                int limY = simRowB ? maxGyB : maxGyA;
                int limX = simRowB ? maxGxB : maxGxA;
                if (simY > limY) break;

                int sx = simRowB ? shiftX_B : 0;
                if (sx <= limX)
                {
                    int cols = (limX - sx) / stepX + 1;
                    double rowEndX = (sx + (cols - 1) * stepX) * cellMm + v.BoxWidthMm;
                    if (rowEndX > maxEndX) maxEndX = rowEndX;
                    double rowEndY = simY * cellMm + v.BoxHeightMm;
                    if (rowEndY > maxEndY) maxEndY = rowEndY;
                }

                simY += simRowB ? stepY_BA : stepY_AB;
                simRowB = !simRowB;
            }

            if (maxEndX > 0 && maxEndY > 0)
            {
                originGx = Math.Max(0, (int)Math.Floor((printW - maxEndX) * 0.5 / cellMm));
                originGy = Math.Max(0, (int)Math.Floor((printH - maxEndY) * 0.5 / cellMm));
            }
        }

        int curY = originGy;
        bool isRowB = false;

        while (placements.Count < maxItems)
        {
            var curVar = isRowB ? varB : varA;
            int curMaxGy = isRowB ? maxGyB : maxGyA;
            int curMaxGx = isRowB ? maxGxB : maxGxA;
            if (curY > curMaxGy)
                break;

            int startX = originGx + (isRowB ? shiftX_B : 0);
            for (int gx = startX; gx <= curMaxGx && placements.Count < maxItems; gx += stepX)
            {
                double px = gx * cellMm;
                double py = curY * cellMm;
                if (OverlapsMarkZones(curVar, px, py, markZones))
                    continue;

                if (!CollidesBitMask(board, curVar.BitMaskRows!, gx, curY))
                {
                    StampBitMask(board, curVar.BitMaskRows!, gx, curY);
                    placements.Add(CreatePlacement(curVar, px + offsetX, py + offsetY));
                    usedArea += curVar.PolygonAreaMm2;
                }
            }

            curY += isRowB ? stepY_BA : stepY_AB;
            isRowB = !isRowB;
        }

        return (board, placements, usedArea, centerLattice);
    }

    /// <summary>
    /// Strategy B: Interlocks alternating vertical columns (varA + varB) at sheet-count-optimal pitch with zero wave drift.
    /// Supports both pre-centered lattice placement and bottom-left placement.
    /// Runs in O(N) time (< 2 ms even for 1,600+ stickers on A3).
    /// </summary>
    private static (ulong[][] Board, List<NestedPlacement> Placements, double UsedArea, bool IsCentered) RunInterlockedColumnTilingPure(
        PreparedDesignVariant varA,
        PreparedDesignVariant varB,
        int gridW,
        int gridH,
        int padCells,
        double printW,
        double printH,
        double offsetX,
        double offsetY,
        List<MarkKeepOutShape> markZones,
        double cellMm,
        int maxItems,
        bool centerLattice)
    {
        var board = CreateInitialBitboard(gridW, gridH, padCells);
        var placements = new List<NestedPlacement>();
        double usedArea = 0;

        if (varA.BitMaskRows == null || varB.BitMaskRows == null)
            return (board, placements, 0, centerLattice);

        int maxGxA = (int)Math.Floor((printW - varA.BoxWidthMm) / cellMm);
        int maxGxB = (int)Math.Floor((printW - varB.BoxWidthMm) / cellMm);
        int maxGyA = (int)Math.Floor((printH - varA.BoxHeightMm) / cellMm);
        int maxGyB = (int)Math.Floor((printH - varB.BoxHeightMm) / cellMm);
        if (maxGxA < 0 || maxGyA < 0)
            return (board, placements, 0, centerLattice);

        int stepY = FindTightVerticalStep(varA);
        var (shiftY_B, stepX_AB, stepX_BA) = FindTightInterlockedColumnPitch(varA, varB, stepY, maxGxA, maxGxB, maxGyA, maxGyB);

        int originGx = 0;
        int originGy = 0;
        if (centerLattice)
        {
            double maxEndX = 0;
            double maxEndY = 0;
            int simX = 0;
            bool simColB = false;
            while (true)
            {
                var v = simColB ? varB : varA;
                int limX = simColB ? maxGxB : maxGxA;
                int limY = simColB ? maxGyB : maxGyA;
                if (simX > limX) break;

                int sy = simColB ? shiftY_B : 0;
                if (sy <= limY)
                {
                    int rows = (limY - sy) / stepY + 1;
                    double colEndX = simX * cellMm + v.BoxWidthMm;
                    if (colEndX > maxEndX) maxEndX = colEndX;
                    double colEndY = (sy + (rows - 1) * stepY) * cellMm + v.BoxHeightMm;
                    if (colEndY > maxEndY) maxEndY = colEndY;
                }

                simX += simColB ? stepX_BA : stepX_AB;
                simColB = !simColB;
            }

            if (maxEndX > 0 && maxEndY > 0)
            {
                originGx = Math.Max(0, (int)Math.Floor((printW - maxEndX) * 0.5 / cellMm));
                originGy = Math.Max(0, (int)Math.Floor((printH - maxEndY) * 0.5 / cellMm));
            }
        }

        int curX = originGx;
        bool isColB = false;

        while (placements.Count < maxItems)
        {
            var curVar = isColB ? varB : varA;
            int curMaxGx = isColB ? maxGxB : maxGxA;
            int curMaxGy = isColB ? maxGyB : maxGyA;
            if (curX > curMaxGx)
                break;

            int startY = originGy + (isColB ? shiftY_B : 0);
            for (int gy = startY; gy <= curMaxGy && placements.Count < maxItems; gy += stepY)
            {
                double px = curX * cellMm;
                double py = gy * cellMm;
                if (OverlapsMarkZones(curVar, px, py, markZones))
                    continue;

                if (!CollidesBitMask(board, curVar.BitMaskRows!, curX, gy))
                {
                    StampBitMask(board, curVar.BitMaskRows!, curX, gy);
                    placements.Add(CreatePlacement(curVar, px + offsetX, py + offsetY));
                    usedArea += curVar.PolygonAreaMm2;
                }
            }

            curX += isColB ? stepX_BA : stepX_AB;
            isColB = !isColB;
        }

        return (board, placements, usedArea, centerLattice);
    }

    private static void CenterAllSheetsInPrintArea(
        NestingResult result,
        Dictionary<Guid, List<PreparedDesignVariant>> variantCache,
        double printW,
        double printH,
        double offsetX,
        double offsetY,
        List<MarkKeepOutShape> markZones)
    {
        foreach (var sheet in result.Sheets)
        {
            if (sheet.Placements.Count == 0)
                continue;

            var centered = CenterPlacementsInPrintArea(
                sheet.Placements, variantCache, printW, printH, offsetX, offsetY, markZones);

            if (!ReferenceEquals(centered, sheet.Placements))
            {
                sheet.Placements.Clear();
                sheet.Placements.AddRange(centered);
            }
        }
    }

    /// <summary>
    /// Centers a finished sheet's entire content symmetrically inside the Printable Area [0..printW] x [0..printH]
    /// (governed strictly by PrintMargin*, independent of registration mark margins).
    /// When mark avoidance is active, guarantees zero collisions with all 4 corner marks while moving as close to exact center as possible.
    /// </summary>
    private static List<NestedPlacement> CenterPlacementsInPrintArea(
        List<NestedPlacement> placements,
        Dictionary<Guid, List<PreparedDesignVariant>> variantCache,
        double printW,
        double printH,
        double offsetX,
        double offsetY,
        List<MarkKeepOutShape> markZones)
    {
        if (placements.Count == 0)
            return placements;

        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;

        var matchedVariants = new PreparedDesignVariant?[placements.Count];
        var boxOrigins = new (double Bx, double By)[placements.Count];

        for (int i = 0; i < placements.Count; i++)
        {
            var pl = placements[i];
            PreparedDesignVariant? variant = null;
            if (variantCache.TryGetValue(pl.DesignId, out var list))
            {
                variant = list.FirstOrDefault(v => Math.Abs(v.RotationDegrees - pl.RotationDegrees) < 0.5) ?? list[0];
            }
            matchedVariants[i] = variant;

            if (variant != null)
            {
                double bx = (pl.ArtworkXMm + variant.BoxMinX) - offsetX;
                double by = (pl.ArtworkYMm + variant.BoxMinY) - offsetY;
                boxOrigins[i] = (bx, by);
                if (bx < minX) minX = bx;
                if (by < minY) minY = by;
                if (bx + variant.BoxWidthMm > maxX) maxX = bx + variant.BoxWidthMm;
                if (by + variant.BoxHeightMm > maxY) maxY = by + variant.BoxHeightMm;
            }
            else
            {
                var (rw, rh) = NestedPlacement.GetRotatedBoxSize(pl.ArtworkWidthMm, pl.ArtworkHeightMm, pl.RotationDegrees);
                double bx = pl.ArtworkXMm - offsetX;
                double by = pl.ArtworkYMm - offsetY;
                boxOrigins[i] = (bx, by);
                if (bx < minX) minX = bx;
                if (by < minY) minY = by;
                if (bx + rw > maxX) maxX = bx + rw;
                if (by + rh > maxY) maxY = by + rh;
            }
        }

        if (minX > maxX || minY > maxY)
            return placements;

        double blockW = maxX - minX;
        double blockH = maxY - minY;
        double targetDx = Math.Max(0.0, (printW - blockW) * 0.5) - minX;
        double targetDy = Math.Max(0.0, (printH - blockH) * 0.5) - minY;

        if (Math.Abs(targetDx) < 0.05 && Math.Abs(targetDy) < 0.05)
            return placements;

        bool IsShiftSafe(double dx, double dy)
        {
            if (minX + dx < -1e-4 || maxX + dx > printW + 1e-4 ||
                minY + dy < -1e-4 || maxY + dy > printH + 1e-4)
                return false;

            if (markZones.Count == 0)
                return true;

            for (int i = 0; i < placements.Count; i++)
            {
                var v = matchedVariants[i];
                if (v == null) continue;
                var (bx, by) = boxOrigins[i];
                if (OverlapsMarkZones(v, bx + dx, by + dy, markZones))
                    return false;
            }
            return true;
        }

        double FindMaxSafeScale(double baseDx, double baseDy, double stepDx, double stepDy)
        {
            if (Math.Abs(stepDx) < 1e-5 && Math.Abs(stepDy) < 1e-5)
                return 0.0;
            if (IsShiftSafe(baseDx + stepDx, baseDy + stepDy))
                return 1.0;

            double lo = 0.0, hi = 1.0;
            for (int iter = 0; iter < 8; iter++)
            {
                double mid = (lo + hi) * 0.5;
                if (IsShiftSafe(baseDx + mid * stepDx, baseDy + mid * stepDy))
                    lo = mid;
                else
                    hi = mid;
            }
            return lo;
        }

        double applyDx = 0.0, applyDy = 0.0;
        if (IsShiftSafe(targetDx, targetDy))
        {
            applyDx = targetDx;
            applyDy = targetDy;
        }
        else
        {
            // Evaluate 3 mark-safe paths toward exact print-area center and pick closest to (targetDx, targetDy)
            double bestErrSq = targetDx * targetDx + targetDy * targetDy;

            void TryCandidate(double cx, double cy)
            {
                if (Math.Abs(cx) < 0.05 && Math.Abs(cy) < 0.05)
                    return;
                if (!IsShiftSafe(cx, cy))
                    return;
                double ex = cx - targetDx;
                double ey = cy - targetDy;
                double errSq = ex * ex + ey * ey;
                if (errSq < bestErrSq - 1e-6)
                {
                    bestErrSq = errSq;
                    applyDx = cx;
                    applyDy = cy;
                }
            }

            // A: Proportional shift toward center
            double tProp = FindMaxSafeScale(0.0, 0.0, targetDx, targetDy);
            TryCandidate(tProp * targetDx, tProp * targetDy);

            // B: Center Y first, then X
            double dyB = FindMaxSafeScale(0.0, 0.0, 0.0, targetDy) * targetDy;
            double dxB = FindMaxSafeScale(0.0, dyB, targetDx, 0.0) * targetDx;
            TryCandidate(dxB, dyB);

            // C: Center X first, then Y
            double dxC = FindMaxSafeScale(0.0, 0.0, targetDx, 0.0) * targetDx;
            double dyC = FindMaxSafeScale(dxC, 0.0, 0.0, targetDy) * targetDy;
            TryCandidate(dxC, dyC);

            if (Math.Abs(applyDx) < 0.05 && Math.Abs(applyDy) < 0.05)
                return placements;
        }

        var shifted = new List<NestedPlacement>(placements.Count);
        foreach (var pl in placements)
        {
            var shiftedPaths = new List<CutPolyline>(pl.CutPathsMm.Count);
            foreach (var cp in pl.CutPathsMm)
            {
                shiftedPaths.Add(new CutPolyline
                {
                    Name = cp.Name,
                    LayerName = cp.LayerName,
                    IsClosed = cp.IsClosed,
                    IsVisible = cp.IsVisible,
                    Points = cp.Points.Select(p => new PointMm(p.X + applyDx, p.Y + applyDy)).ToList(),
                    BezierStart = new PointMm(cp.BezierStart.X + applyDx, cp.BezierStart.Y + applyDy),
                    BezierSegments = cp.BezierSegments?
                        .Select(s => s.Transform(p => new PointMm(p.X + applyDx, p.Y + applyDy)))
                        .ToList()
                });
            }

            shifted.Add(new NestedPlacement
            {
                DesignId = pl.DesignId,
                DesignName = pl.DesignName,
                ArtworkXMm = pl.ArtworkXMm + applyDx,
                ArtworkYMm = pl.ArtworkYMm + applyDy,
                ArtworkWidthMm = pl.ArtworkWidthMm,
                ArtworkHeightMm = pl.ArtworkHeightMm,
                RotationDegrees = pl.RotationDegrees,
                CutPathsMm = shiftedPaths
            });
        }

        return shifted;
    }

    private static void FillResidualBitboard(
        ulong[][] board,
        List<PreparedDesignVariant> allVariants,
        int gridW,
        int gridH,
        double printW,
        double printH,
        double offsetX,
        double offsetY,
        List<MarkKeepOutShape> markZones,
        double cellMm,
        List<NestedPlacement> placements,
        ref double usedArea,
        int maxItems,
        int budgetMs,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var minStarts = new int[allVariants.Count];

        while (placements.Count < maxItems && sw.ElapsedMilliseconds < budgetMs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryFindBestBitboardSlot(board, gridW, gridH, allVariants, printW, printH, cellMm, markZones, leftFirst: false,
                    minStarts, cancellationToken, out var bestVar, out int bestGx, out int bestGy))
                break;

            StampBitMask(board, bestVar.BitMaskRows!, bestGx, bestGy);
            placements.Add(CreatePlacement(bestVar, bestGx * cellMm + offsetX, bestGy * cellMm + offsetY));
            usedArea += bestVar.PolygonAreaMm2;
        }
    }

    private static int FindTightHorizontalStep(PreparedDesignVariant v)
    {
        int w = v.MaskGridW;
        int h = v.MaskGridH;
        int testW = w * 2 + 4;
        var scratch = AllocateBoard(testW, h);
        StampBitMask(scratch, v.BitMaskRows!, 0, 0);

        for (int dx = Math.Max(1, w / 2); dx <= w; dx++)
        {
            if (!CollidesBitMask(scratch, v.BitMaskRows!, dx, 0))
                return dx;
        }
        return w;
    }

    private static int FindTightVerticalStep(PreparedDesignVariant v)
    {
        int w = v.MaskGridW;
        int h = v.MaskGridH;
        int testH = h * 2 + 4;
        var scratch = AllocateBoard(w, testH);
        StampBitMask(scratch, v.BitMaskRows!, 0, 0);

        for (int dy = Math.Max(1, h / 2); dy <= h; dy++)
        {
            if (!CollidesBitMask(scratch, v.BitMaskRows!, 0, dy))
                return dy;
        }
        return h;
    }

    private static (int ShiftXB, int StepYAB, int StepYBA) FindTightInterlockedRowPitch(
        PreparedDesignVariant varA,
        PreparedDesignVariant varB,
        int stepX,
        int maxGxA,
        int maxGxB,
        int maxGyA,
        int maxGyB)
    {
        int w = Math.Max(varA.MaskGridW, varB.MaskGridW);
        int h = Math.Max(varA.MaskGridH, varB.MaskGridH);
        int testW = stepX * 3 + w + 8;
        int testH = h * 3 + 8;
        var rowABoard = AllocateBoard(testW, testH);

        // Stamp 3 copies of row A so periodic collision across neighbors is exact
        StampBitMask(rowABoard, varA.BitMaskRows!, 0, 0);
        StampBitMask(rowABoard, varA.BitMaskRows!, stepX, 0);
        StampBitMask(rowABoard, varA.BitMaskRows!, stepX * 2, 0);

        int countA = maxGxA >= 0 ? (maxGxA / stepX) + 1 : 0;

        int bestShiftX = 0;
        int bestStepAB = h;
        int bestStepBA = h;
        int bestSheetCount = -1;
        int bestUsedH = int.MaxValue;

        var candidateShifts = BuildCandidateShifts(stepX);
        foreach (int shift in candidateShifts)
        {
            int minDyAB = h;
            for (int dy = Math.Max(1, h / 4); dy <= h; dy++)
            {
                if (!CollidesBitMask(rowABoard, varB.BitMaskRows!, stepX + shift, dy))
                {
                    minDyAB = dy;
                    break;
                }
            }

            // Now measure tightest next row A above row B
            var rowBBoard = AllocateBoard(testW, testH);
            StampBitMask(rowBBoard, varB.BitMaskRows!, shift, 0);
            StampBitMask(rowBBoard, varB.BitMaskRows!, stepX + shift, 0);
            StampBitMask(rowBBoard, varB.BitMaskRows!, stepX * 2 + shift, 0);

            int minDyBA = h;
            for (int dy = Math.Max(1, h / 4); dy <= h; dy++)
            {
                if (!CollidesBitMask(rowBBoard, varA.BitMaskRows!, stepX, dy))
                {
                    minDyBA = dy;
                    break;
                }
            }

            // Evaluate ACTUAL total stickers placed on the real sheet dimensions!
            int countB = shift <= maxGxB ? ((maxGxB - shift) / stepX) + 1 : 0;
            int totalItems = 0;
            int y = 0;
            bool rowB = false;
            int lastEndY = 0;
            while (true)
            {
                int limitY = rowB ? maxGyB : maxGyA;
                if (y > limitY)
                    break;
                totalItems += rowB ? countB : countA;
                lastEndY = y + (rowB ? varB.MaskGridH : varA.MaskGridH);
                y += rowB ? minDyBA : minDyAB;
                rowB = !rowB;
            }

            if (totalItems > bestSheetCount ||
                (totalItems == bestSheetCount && lastEndY < bestUsedH))
            {
                bestSheetCount = totalItems;
                bestUsedH = lastEndY;
                bestShiftX = shift;
                bestStepAB = minDyAB;
                bestStepBA = minDyBA;
            }
        }

        return (bestShiftX, bestStepAB, bestStepBA);
    }

    private static (int ShiftYB, int StepXAB, int StepXBA) FindTightInterlockedColumnPitch(
        PreparedDesignVariant varA,
        PreparedDesignVariant varB,
        int stepY,
        int maxGxA,
        int maxGxB,
        int maxGyA,
        int maxGyB)
    {
        int w = Math.Max(varA.MaskGridW, varB.MaskGridW);
        int h = Math.Max(varA.MaskGridH, varB.MaskGridH);
        int testW = w * 3 + 8;
        int testH = stepY * 3 + h + 8;
        var colABoard = AllocateBoard(testW, testH);

        StampBitMask(colABoard, varA.BitMaskRows!, 0, 0);
        StampBitMask(colABoard, varA.BitMaskRows!, 0, stepY);
        StampBitMask(colABoard, varA.BitMaskRows!, 0, stepY * 2);

        int countA = maxGyA >= 0 ? (maxGyA / stepY) + 1 : 0;

        int bestShiftY = 0;
        int bestStepAB = w;
        int bestStepBA = w;
        int bestSheetCount = -1;
        int bestUsedW = int.MaxValue;

        var candidateShifts = BuildCandidateShifts(stepY);
        foreach (int shift in candidateShifts)
        {
            int minDxAB = w;
            for (int dx = Math.Max(1, w / 4); dx <= w; dx++)
            {
                if (!CollidesBitMask(colABoard, varB.BitMaskRows!, dx, stepY + shift))
                {
                    minDxAB = dx;
                    break;
                }
            }

            var colBBoard = AllocateBoard(testW, testH);
            StampBitMask(colBBoard, varB.BitMaskRows!, 0, shift);
            StampBitMask(colBBoard, varB.BitMaskRows!, 0, stepY + shift);
            StampBitMask(colBBoard, varB.BitMaskRows!, 0, stepY * 2 + shift);

            int minDxBA = w;
            for (int dx = Math.Max(1, w / 4); dx <= w; dx++)
            {
                if (!CollidesBitMask(colBBoard, varA.BitMaskRows!, dx, stepY))
                {
                    minDxBA = dx;
                    break;
                }
            }

            int countB = shift <= maxGyB ? ((maxGyB - shift) / stepY) + 1 : 0;
            int totalItems = 0;
            int x = 0;
            bool colB = false;
            int lastEndX = 0;
            while (true)
            {
                int limitX = colB ? maxGxB : maxGxA;
                if (x > limitX)
                    break;
                totalItems += colB ? countB : countA;
                lastEndX = x + (colB ? varB.MaskGridW : varA.MaskGridW);
                x += colB ? minDxBA : minDxAB;
                colB = !colB;
            }

            if (totalItems > bestSheetCount ||
                (totalItems == bestSheetCount && lastEndX < bestUsedW))
            {
                bestSheetCount = totalItems;
                bestUsedW = lastEndX;
                bestShiftY = shift;
                bestStepAB = minDxAB;
                bestStepBA = minDxBA;
            }
        }

        return (bestShiftY, bestStepAB, bestStepBA);
    }

    private static List<int> BuildCandidateShifts(int period)
    {
        var shifts = new SortedSet<int> { 0, period / 2 };
        int stride = Math.Max(1, period / 20);
        for (int s = 0; s < period; s += stride)
            shifts.Add(s);
        return shifts.ToList();
    }

    private static ulong[][] AllocateBoard(int gridW, int gridH)
    {
        int words = (gridW + 63) / 64 + 1;
        var board = new ulong[gridH][];
        for (int y = 0; y < gridH; y++)
            board[y] = new ulong[words];
        return board;
    }

    private static NestingResult NestMaxRects(
        List<(StickerDesign Design, List<PreparedDesignVariant> Variants, double SortArea)> instances,
        PaperSheet paper,
        RegistrationMarkSpec marks,
        double printW,
        double printH,
        double offsetX,
        double offsetY,
        List<MarkKeepOutShape> markZones,
        double spacing)
    {
        // Fast path: if all requested stickers are the same design, fill clean uniform grids sheet-by-sheet!
        var distinctDesignIds = instances.Select(i => i.Design.Id).Distinct().ToList();
        if (distinctDesignIds.Count == 1)
        {
            var variants = instances[0].Variants;
            int remaining = instances.Count;
            var rawSheets = new List<(List<NestedPlacement>, double)>();

            while (remaining > 0)
            {
                var (sheetPlacements, usedArea) = BuildBestUniformGridLayout(variants, printW, printH, offsetX, offsetY, markZones, spacing, remaining);
                if (sheetPlacements.Count == 0)
                    break;
                rawSheets.Add((sheetPlacements, usedArea));
                remaining -= sheetPlacements.Count;
            }

            if (rawSheets.Count == 0)
                rawSheets.Add((new List<NestedPlacement>(), 0));

            return FinalizeResult(rawSheets, paper, marks, instances.Count, remaining, "Khung chữ nhật (Gọn hàng lối)");
        }

        // Mixed designs: clean row-by-row Shelf Packing across sheets (orderly rows, skips only corner marks)
        var sheets = new List<(List<NestedPlacement> Placements, double UsedArea, double CurY, double CurX, double RowH)>();
        int unplaced = 0;

        void AddNewSheet() => sheets.Add((new List<NestedPlacement>(), 0.0, 0.0, 0.0, 0.0));
        AddNewSheet();

        foreach (var (_, variants, _) in instances)
        {
            bool placed = false;

            for (int attempt = 0; attempt < 2 && !placed; attempt++)
            {
                int startSheet = attempt == 0 ? 0 : sheets.Count - 1;
                for (int s = startSheet; s < sheets.Count; s++)
                {
                    var st = sheets[s];
                    if (TryPlaceOnShelf(variants, ref st.CurX, ref st.CurY, ref st.RowH, printW, printH, markZones, spacing, out var chosen, out double px, out double py))
                    {
                        st.Placements.Add(CreatePlacement(chosen, px + offsetX, py + offsetY));
                        sheets[s] = (st.Placements, st.UsedArea + chosen.PolygonAreaMm2, st.CurY, st.CurX, st.RowH);
                        placed = true;
                        break;
                    }
                }

                if (!placed && attempt == 0)
                {
                    double testX = 0, testY = 0, testRowH = 0;
                    if (TryPlaceOnShelf(variants, ref testX, ref testY, ref testRowH, printW, printH, markZones, spacing, out _, out _, out _))
                        AddNewSheet();
                    else
                        break;
                }
            }

            if (!placed)
                unplaced++;
        }

        return FinalizeResult(sheets.Select(s => (s.Placements, s.UsedArea)).ToList(), paper, marks, instances.Count, unplaced, "Khung chữ nhật (Gọn hàng lối)");
    }

    private static bool TryPlaceOnShelf(
        List<PreparedDesignVariant> variants,
        ref double curX,
        ref double curY,
        ref double rowH,
        double printW,
        double printH,
        List<MarkKeepOutShape> markZones,
        double spacing,
        out PreparedDesignVariant chosenVariant,
        out double placeX,
        out double placeY)
    {
        chosenVariant = variants[0];
        placeX = 0;
        placeY = 0;

        double x = curX;
        double y = curY;
        double hRow = rowH;

        for (int guard = 0; guard < 120 && y < printH - 1e-6; guard++)
        {
            var v = PickPreferredVariantForShelf(variants, printW - x, printH - y);
            if (v == null)
            {
                // Start next row cleanly
                if (hRow <= 0)
                {
                    v = PickPreferredVariantForShelf(variants, printW, printH - y);
                    if (v == null) return false;
                    hRow = v.BoxHeightMm;
                }
                y += hRow + spacing;
                x = 0;
                hRow = 0;
                continue;
            }

            var blocker = FindBlockingMarkZone(v, x, y, markZones);
            if (blocker != null)
            {
                // Skip past ONLY this corner mark along the same row
                double nextX = Math.Max(x + 1.0, blocker.Bounds.X + blocker.Bounds.W);
                if (nextX + v.BoxWidthMm <= printW + 1e-6)
                {
                    x = nextX;
                    hRow = Math.Max(hRow, v.BoxHeightMm);
                }
                else
                {
                    // No more space on this row -> move cleanly to next row
                    y += Math.Max(hRow, Math.Min(v.BoxHeightMm, blocker.Bounds.Y + blocker.Bounds.H - y)) + (hRow > 0 ? spacing : 0);
                    x = 0;
                    hRow = 0;
                }
                continue;
            }

            chosenVariant = v;
            placeX = x;
            placeY = y;
            curX = x + v.BoxWidthMm + spacing;
            curY = y;
            rowH = Math.Max(hRow, v.BoxHeightMm);
            return true;
        }

        return false;
    }

    private static bool RectsIntersect(RectMm a, RectMm b)
        => a.X < b.X + b.W - 1e-6 && a.X + a.W > b.X + 1e-6 &&
           a.Y < b.Y + b.H - 1e-6 && a.Y + a.H > b.Y + 1e-6;

    private static NestingResult NestTrueShape(
        List<(StickerDesign Design, List<PreparedDesignVariant> Variants, double SortArea)> instances,
        PaperSheet paper,
        RegistrationMarkSpec marks,
        double printW,
        double printH,
        double offsetX,
        double offsetY,
        List<MarkKeepOutShape> markZones,
        double gridCellMm,
        int padCells,
        double spacing,
        CancellationToken cancellationToken)
    {
        // Single-design fast & optimal path: reuse the exact high-density interlocked single-sheet solver sheet-by-sheet!
        var distinctDesignIds = instances.Select(i => i.Design.Id).Distinct().ToList();
        if (distinctDesignIds.Count == 1)
        {
            var singleDesign = instances[0].Design;
            var variants = instances[0].Variants;
            var singleCache = new Dictionary<Guid, List<PreparedDesignVariant>> { [singleDesign.Id] = variants };
            var singleList = new List<StickerDesign> { singleDesign };

            int remaining = instances.Count;
            var rawSheets = new List<(List<NestedPlacement>, double)>();

            // Compute best full-sheet layout ONCE, then slice per sheet (ensuring >= UniformGrid per full sheet!)
            int sheetCap = Math.Min(remaining, 5000);
            var (fullTruePlacements, _) = BuildBestTrueShapeSingleSheet(
                singleList, singleCache, printW, printH, offsetX, offsetY, markZones, gridCellMm, padCells, maxItems: sheetCap, cancellationToken);
            var (fullGridPlacements, _) = BuildBestUniformGridLayout(
                variants, printW, printH, offsetX, offsetY, markZones, spacing, maxItems: sheetCap);

            var templatePlacements = fullTruePlacements.Count >= fullGridPlacements.Count
                ? fullTruePlacements
                : fullGridPlacements;

            if (templatePlacements.Count > 0)
            {
                while (remaining > 0)
                {
                    int take = Math.Min(remaining, templatePlacements.Count);
                    var slice = templatePlacements.Take(take).ToList();
                    double area = slice.Count * variants[0].PolygonAreaMm2;
                    rawSheets.Add((slice, area));
                    remaining -= take;
                }
            }
            else
            {
                rawSheets.Add((new List<NestedPlacement>(), 0));
            }

            return FinalizeResult(rawSheets, paper, marks, instances.Count, remaining, "Tiết kiệm giấy (Biên dạng thật)");
        }

        int gridW = Math.Max(1, (int)Math.Ceiling(printW / gridCellMm));
        int gridH = Math.Max(1, (int)Math.Ceiling(printH / gridCellMm));

        var sheets = new List<(ulong[][] Board, List<NestedPlacement> Placements, double UsedArea, Dictionary<Guid, int[]> Cursors)>();
        int unplaced = 0;

        void AddSheet()
        {
            sheets.Add((CreateInitialBitboard(gridW, gridH, padCells), new List<NestedPlacement>(), 0.0, new Dictionary<Guid, int[]>()));
        }

        AddSheet();

        foreach (var (design, variants, _) in instances)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool placed = false;

            for (int attempt = 0; attempt < 2 && !placed; attempt++)
            {
                int startSheet = attempt == 0 ? 0 : sheets.Count - 1;
                for (int s = startSheet; s < sheets.Count; s++)
                {
                    if (!sheets[s].Cursors.TryGetValue(design.Id, out var minStarts))
                    {
                        minStarts = new int[variants.Count];
                        sheets[s].Cursors[design.Id] = minStarts;
                    }

                    if (TryFindBestBitboardSlot(sheets[s].Board, gridW, gridH, variants, printW, printH, gridCellMm, markZones, leftFirst: false,
                        minStarts, cancellationToken, out var bestVar, out int bestGx, out int bestGy))
                    {
                        StampBitMask(sheets[s].Board, bestVar.BitMaskRows!, bestGx, bestGy);
                        double px = bestGx * gridCellMm + offsetX;
                        double py = bestGy * gridCellMm + offsetY;

                        sheets[s].Placements.Add(CreatePlacement(bestVar, px, py));
                        sheets[s] = (sheets[s].Board, sheets[s].Placements, sheets[s].UsedArea + bestVar.PolygonAreaMm2, sheets[s].Cursors);
                        placed = true;
                        break;
                    }
                }

                if (!placed && attempt == 0)
                {
                    var probeBoard = CreateInitialBitboard(gridW, gridH, padCells);
                    if (TryFindBestBitboardSlot(probeBoard, gridW, gridH, variants, printW, printH, gridCellMm, markZones, leftFirst: false, null, cancellationToken, out _, out _, out _))
                        AddSheet();
                    else
                        break;
                }
            }

            if (!placed)
                unplaced++;
        }

        return FinalizeResult(sheets.Select(s => (s.Placements, s.UsedArea)).ToList(), paper, marks, instances.Count, unplaced, "Tiết kiệm giấy (Biên dạng thật)");
    }

    private static bool TryFindBestBitboardSlot(
        ulong[][] board,
        int gridW,
        int gridH,
        List<PreparedDesignVariant> variants,
        double printW,
        double printH,
        double gridCellMm,
        List<MarkKeepOutShape> markZones,
        bool leftFirst,
        int[]? minStartByVariant,
        CancellationToken cancellationToken,
        out PreparedDesignVariant bestVariant,
        out int bestGx,
        out int bestGy)
    {
        bestVariant = variants[0];
        bestGx = 0;
        bestGy = 0;
        double bestScore = double.MaxValue;
        bool found = false;
        bool isLargeGrid = (long)gridW * gridH > 200_000;

        for (int vi = 0; vi < variants.Count; vi++)
        {
            var v = variants[vi];
            if (v.BitMaskRows == null || v.BoxWidthMm > printW + 1e-6 || v.BoxHeightMm > printH + 1e-6)
                continue;

            int startCursor = minStartByVariant != null ? minStartByVariant[vi] : 0;
            if (startCursor == int.MaxValue)
                continue;

            int maxGx = Math.Min(gridW, (int)Math.Floor((printW - v.BoxWidthMm) / gridCellMm));
            int maxGy = Math.Min(gridH, (int)Math.Floor((printH - v.BoxHeightMm) / gridCellMm));
            if (maxGx < 0 || maxGy < 0)
            {
                if (minStartByVariant != null) minStartByVariant[vi] = int.MaxValue;
                continue;
            }

            int baseStep = Math.Max(1, Math.Min(3, Math.Min(v.MaskGridW, v.MaskGridH) / 14));
            int step = isLargeGrid ? Math.Max(2, baseStep) : baseStep;

            if (!leftFirst)
            {
                bool foundForVariant = false;
                bool stoppedEarlyByScore = false;
                int scannedUpTo = startCursor;

                for (int gy = startCursor; gy <= maxGy; gy += step)
                {
                    if ((gy & 31) == 0)
                        cancellationToken.ThrowIfCancellationRequested();

                    double topY = gy * gridCellMm + v.BoxHeightMm;
                    if (topY > bestScore)
                    {
                        stoppedEarlyByScore = true;
                        break;
                    }

                    scannedUpTo = gy;

                    for (int gx = 0; gx <= maxGx; gx += step)
                    {
                        if (!CollidesBitMask(board, v.BitMaskRows, gx, gy) &&
                            !OverlapsMarkZones(v, gx * gridCellMm, gy * gridCellMm, markZones))
                        {
                            int rx = gx, ry = gy;
                            while (ry > 0 &&
                                   !CollidesBitMask(board, v.BitMaskRows, rx, ry - 1) &&
                                   !OverlapsMarkZones(v, rx * gridCellMm, (ry - 1) * gridCellMm, markZones))
                                ry--;
                            while (rx > 0 &&
                                   !CollidesBitMask(board, v.BitMaskRows, rx - 1, ry) &&
                                   !OverlapsMarkZones(v, (rx - 1) * gridCellMm, ry * gridCellMm, markZones))
                                rx--;

                            double score = ry * gridCellMm + v.BoxHeightMm + rx * gridCellMm * 0.001;
                            if (score < bestScore)
                            {
                                bestScore = score;
                                bestVariant = v;
                                bestGx = rx;
                                bestGy = ry;
                                found = true;
                            }

                            if (minStartByVariant != null)
                                minStartByVariant[vi] = Math.Max(minStartByVariant[vi], Math.Max(0, gy - step));

                            foundForVariant = true;
                            break;
                        }
                    }

                    if (foundForVariant)
                        break;
                }

                if (!foundForVariant && minStartByVariant != null)
                {
                    minStartByVariant[vi] = stoppedEarlyByScore
                        ? Math.Max(minStartByVariant[vi], Math.Max(0, scannedUpTo - step))
                        : int.MaxValue;
                }
            }
            else
            {
                bool foundForVariant = false;
                bool stoppedEarlyByScore = false;
                int scannedUpTo = startCursor;

                for (int gx = startCursor; gx <= maxGx; gx += step)
                {
                    if ((gx & 31) == 0)
                        cancellationToken.ThrowIfCancellationRequested();

                    double rightX = gx * gridCellMm + v.BoxWidthMm;
                    if (rightX > bestScore)
                    {
                        stoppedEarlyByScore = true;
                        break;
                    }

                    scannedUpTo = gx;

                    for (int gy = 0; gy <= maxGy; gy += step)
                    {
                        if (!CollidesBitMask(board, v.BitMaskRows, gx, gy) &&
                            !OverlapsMarkZones(v, gx * gridCellMm, gy * gridCellMm, markZones))
                        {
                            int rx = gx, ry = gy;
                            while (rx > 0 &&
                                   !CollidesBitMask(board, v.BitMaskRows, rx - 1, ry) &&
                                   !OverlapsMarkZones(v, (rx - 1) * gridCellMm, ry * gridCellMm, markZones))
                                rx--;
                            while (ry > 0 &&
                                   !CollidesBitMask(board, v.BitMaskRows, rx, ry - 1) &&
                                   !OverlapsMarkZones(v, rx * gridCellMm, (ry - 1) * gridCellMm, markZones))
                                ry--;

                            double score = rx * gridCellMm + v.BoxWidthMm + ry * gridCellMm * 0.001;
                            if (score < bestScore)
                            {
                                bestScore = score;
                                bestVariant = v;
                                bestGx = rx;
                                bestGy = ry;
                                found = true;
                            }

                            if (minStartByVariant != null)
                                minStartByVariant[vi] = Math.Max(minStartByVariant[vi], Math.Max(0, gx - step));

                            foundForVariant = true;
                            break;
                        }
                    }

                    if (foundForVariant)
                        break;
                }

                if (!foundForVariant && minStartByVariant != null)
                {
                    minStartByVariant[vi] = stoppedEarlyByScore
                        ? Math.Max(minStartByVariant[vi], Math.Max(0, scannedUpTo - step))
                        : int.MaxValue;
                }
            }
        }

        return found;
    }

    private static bool CollidesBitMask(ulong[][] board, ulong[][] maskRows, int gx, int gy)
    {
        int wordShift = gx >> 6;
        int bitShift = gx & 63;

        for (int my = 0; my < maskRows.Length; my++)
        {
            ulong[] bRow = board[gy + my];
            ulong[] mRow = maskRows[my];

            for (int w = 0; w < mRow.Length; w++)
            {
                ulong bits = mRow[w];
                if (bits == 0)
                    continue;

                int targetWord = wordShift + w;
                if (bitShift == 0)
                {
                    if ((bRow[targetWord] & bits) != 0)
                        return true;
                }
                else
                {
                    if ((bRow[targetWord] & (bits << bitShift)) != 0)
                        return true;

                    ulong carry = bits >> (64 - bitShift);
                    if (carry != 0 && targetWord + 1 < bRow.Length && (bRow[targetWord + 1] & carry) != 0)
                        return true;
                }
            }
        }

        return false;
    }

    private static void StampBitMask(ulong[][] board, ulong[][] maskRows, int gx, int gy)
    {
        int wordShift = gx >> 6;
        int bitShift = gx & 63;

        for (int my = 0; my < maskRows.Length; my++)
        {
            ulong[] bRow = board[gy + my];
            ulong[] mRow = maskRows[my];

            for (int w = 0; w < mRow.Length; w++)
            {
                ulong bits = mRow[w];
                if (bits == 0)
                    continue;

                int targetWord = wordShift + w;
                if (bitShift == 0)
                {
                    bRow[targetWord] |= bits;
                }
                else
                {
                    bRow[targetWord] |= bits << bitShift;
                    ulong carry = bits >> (64 - bitShift);
                    if (carry != 0 && targetWord + 1 < bRow.Length)
                        bRow[targetWord + 1] |= carry;
                }
            }
        }
    }

    private static List<PreparedDesignVariant> BuildVariants(
        StickerDesign design,
        double[] rotations,
        NestingMode mode,
        double spacingMm,
        double gridCellMm,
        int padCells)
    {
        var result = new List<PreparedDesignVariant>(rotations.Length);

        var sourcePaths = design.CutContoursMm.Count > 0
            ? design.CutContoursMm
            : AutoContourEngine.CreateFallbackRectangle(design.WidthMm, design.HeightMm, design.ContourOffsetMm, design.Name);

        foreach (double deg in rotations)
        {
            var (rotArtW, rotArtH) = NestedPlacement.GetRotatedBoxSize(design.WidthMm, design.HeightMm, deg);
            double minX = 0, minY = 0, maxX = rotArtW, maxY = rotArtH;

            var rotatedPolys = new List<List<PointMm>>(sourcePaths.Count);
            foreach (var poly in sourcePaths)
            {
                var pts = new List<PointMm>(poly.Points.Count);
                foreach (var p in poly.Points)
                {
                    var rp = NestedPlacement.TransformLocalToCutArea(p, design.WidthMm, design.HeightMm, deg, 0, 0);
                    if (rp.X < minX) minX = rp.X;
                    if (rp.X > maxX) maxX = rp.X;
                    if (rp.Y < minY) minY = rp.Y;
                    if (rp.Y > maxY) maxY = rp.Y;
                    pts.Add(rp);
                }
                rotatedPolys.Add(pts);
            }

            double boxW = Math.Max(0.5, maxX - minX);
            double boxH = Math.Max(0.5, maxY - minY);

            var normPolys = new List<List<PointMm>>(rotatedPolys.Count);
            double areaSum = 0;
            foreach (var rp in rotatedPolys)
            {
                var shifted = rp.Select(p => new PointMm(p.X - minX, p.Y - minY)).ToList();
                normPolys.Add(shifted);
                areaSum += Math.Abs(PolygonAreaMm2(shifted));
            }
            if (areaSum <= 0.1)
                areaSum = boxW * boxH;

            var variant = new PreparedDesignVariant
            {
                Design = design,
                RotationDegrees = deg,
                BoxMinX = minX,
                BoxMinY = minY,
                BoxWidthMm = boxW,
                BoxHeightMm = boxH,
                PolygonAreaMm2 = areaSum,
                NormalizedPolygonsMm = normPolys
            };

            if (mode == NestingMode.TrueShapeSaving)
                RasterizeVariantBitMask(variant, spacingMm, gridCellMm, padCells);

            result.Add(variant);
        }

        return result;
    }

    private static void RasterizeVariantBitMask(PreparedDesignVariant variant, double spacingMm, double cellMm, int padCells)
    {
        var inflatedPolys = InflatePolygonsMm(variant.NormalizedPolygonsMm, spacingMm * 0.5);

        int gw = Math.Max(1, (int)Math.Ceiling(variant.BoxWidthMm / cellMm) + 2 * padCells);
        int gh = Math.Max(1, (int)Math.Ceiling(variant.BoxHeightMm / cellMm) + 2 * padCells);
        int words = (gw + 63) / 64;

        var rows = new ulong[gh][];
        for (int y = 0; y < gh; y++)
            rows[y] = new ulong[words];

        for (int gy = 0; gy < gh; gy++)
        {
            double sampleY = (gy - padCells + 0.5) * cellMm;
            var intersections = new List<double>(16);

            foreach (var poly in inflatedPolys)
            {
                int n = poly.Count;
                for (int i = 0; i < n; i++)
                {
                    var a = poly[i];
                    var b = poly[(i + 1) % n];
                    if ((a.Y <= sampleY && b.Y > sampleY) || (b.Y <= sampleY && a.Y > sampleY))
                    {
                        double t = (sampleY - a.Y) / (b.Y - a.Y);
                        intersections.Add(a.X + t * (b.X - a.X));
                    }
                }
            }

            intersections.Sort();
            for (int k = 0; k + 1 < intersections.Count; k += 2)
            {
                int xStart = Math.Clamp((int)Math.Floor(intersections[k] / cellMm + padCells), 0, gw - 1);
                int xEnd = Math.Clamp((int)Math.Ceiling(intersections[k + 1] / cellMm + padCells) - 1, xStart, gw - 1);
                for (int gx = xStart; gx <= xEnd; gx++)
                {
                    rows[gy][gx >> 6] |= 1UL << (gx & 63);
                }
            }
        }

        variant.MaskGridW = gw;
        variant.MaskGridH = gh;
        variant.BitMaskRows = rows;
    }

    private static List<List<PointMm>> InflatePolygonsMm(List<List<PointMm>> polys, double deltaMm)
    {
        if (deltaMm <= 0.01)
            return polys;

        var subject = new Paths64();
        foreach (var poly in polys)
        {
            if (poly.Count < 3) continue;
            var p64 = new Path64(poly.Count);
            foreach (var pt in poly)
                p64.Add(new Point64((long)Math.Round(pt.X * ClipperScale), (long)Math.Round(pt.Y * ClipperScale)));
            subject.Add(p64);
        }

        var inflated = Clipper.InflatePaths(subject, deltaMm * ClipperScale, JoinType.Round, EndType.Polygon);
        var res = new List<List<PointMm>>(inflated.Count);
        foreach (var p64 in inflated)
        {
            if (p64.Count < 3) continue;
            res.Add(p64.Select(p => new PointMm(p.X / ClipperScale, p.Y / ClipperScale)).ToList());
        }

        return res.Count > 0 ? res : polys;
    }

    private static NestedPlacement CreatePlacement(PreparedDesignVariant variant, double boxPlaceCutX, double boxPlaceCutY)
    {
        double artOriginX = boxPlaceCutX - variant.BoxMinX;
        double artOriginY = boxPlaceCutY - variant.BoxMinY;

        var sourcePaths = variant.Design.CutContoursMm.Count > 0
            ? variant.Design.CutContoursMm
            : AutoContourEngine.CreateFallbackRectangle(variant.Design.WidthMm, variant.Design.HeightMm, variant.Design.ContourOffsetMm, variant.Design.Name);

        var cutPaths = new List<CutPolyline>(sourcePaths.Count);
        foreach (var poly in sourcePaths)
        {
            PointMm Xform(PointMm pt) => NestedPlacement.TransformLocalToCutArea(
                pt, variant.Design.WidthMm, variant.Design.HeightMm, variant.RotationDegrees, artOriginX, artOriginY);

            var transformedPts = poly.Points.Select(Xform).ToList();
            var transformedSegs = poly.BezierSegments?.Select(s => s.Transform(Xform)).ToList();

            cutPaths.Add(new CutPolyline
            {
                Name = poly.Name,
                LayerName = poly.LayerName,
                IsClosed = poly.IsClosed,
                IsVisible = poly.IsVisible,
                Points = transformedPts,
                BezierStart = poly.HasBezierCurve ? Xform(poly.BezierStart) : default,
                BezierSegments = transformedSegs
            });
        }

        return new NestedPlacement
        {
            DesignId = variant.Design.Id,
            DesignName = variant.Design.Name,
            ArtworkXMm = artOriginX,
            ArtworkYMm = artOriginY,
            ArtworkWidthMm = variant.Design.WidthMm,
            ArtworkHeightMm = variant.Design.HeightMm,
            RotationDegrees = variant.RotationDegrees,
            CutPathsMm = cutPaths
        };
    }

    private static NestingResult FinalizeResult(
        List<(List<NestedPlacement> Placements, double UsedArea)> rawSheets,
        PaperSheet paper,
        RegistrationMarkSpec marks,
        int totalRequested,
        int unplaced,
        string modeLabel,
        bool markAvoidanceActive = true)
    {
        double printableArea = Math.Max(1.0, paper.PrintableWidthMm * paper.PrintableHeightMm);
        var sheets = new List<NestedSheet>(rawSheets.Count);

        for (int i = 0; i < rawSheets.Count; i++)
        {
            if (rawSheets[i].Placements.Count == 0 && rawSheets.Count > 1)
                continue;

            double util = Math.Min(100.0, rawSheets[i].UsedArea / printableArea * 100.0);
            sheets.Add(new NestedSheet
            {
                SheetIndex = sheets.Count + 1,
                Paper = paper.Clone(),
                RegistrationMarks = marks.Clone(),
                Placements = rawSheets[i].Placements,
                UtilizationPercent = Math.Round(util, 1)
            });
        }

        int placed = totalRequested - unplaced;
        double avgUtil = sheets.Count > 0 ? Math.Round(sheets.Average(s => s.UtilizationPercent), 1) : 0;
        string markSuffix = markAvoidanceActive ? " · tự né 4 bon" : "";
        string summary = unplaced > 0
            ? $"[{modeLabel}] Đã xếp {placed}/{totalRequested} tem trên {sheets.Count} tờ (phủ giấy {avgUtil:0.#}%, {unplaced} tem không vừa khổ)."
            : $"[{modeLabel}] Đã xếp {placed} tem trên {sheets.Count} tờ (phủ giấy {avgUtil:0.#}%{markSuffix}).";

        return new NestingResult(sheets, totalRequested, placed, unplaced, avgUtil, summary);
    }

    private static double ChooseGridCellMm(double printW, double printH)
    {
        double maxDim = Math.Max(printW, printH);
        if (maxDim <= 500) return 0.5;
        if (maxDim <= 900) return 1.0;
        return 2.0;
    }

    private static double PolygonAreaMm2(List<PointMm> pts)
    {
        double sum = 0;
        int n = pts.Count;
        for (int i = 0; i < n; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % n];
            sum += a.X * b.Y - b.X * a.Y;
        }
        return 0.5 * sum;
    }

    // ==================== SHARED-EDGE GRID CUT GENERATOR ====================

    private readonly record struct CutBoundsMm(double MinX, double MinY, double MaxX, double MaxY);

    private static List<CutPolyline> BuildSharedGridCutPathsForSubset(
        PaperSheet paper,
        IReadOnlyList<NestedPlacement> sharpPlacements,
        IReadOnlyList<NestedPlacement> allSheetPlacements,
        double spacingMm,
        double extendMm,
        List<MarkKeepOutShape> markZones,
        double printToCutOffsetX,
        double printToCutOffsetY)
    {
        if (sharpPlacements.Count == 0)
            return new List<CutPolyline>();

        const double clusterTol = 0.05;
        const double interiorEps = 0.08;

        // Collect cut bounds of ALL placements on the sheet so outer ExtendMm NEVER penetrates any neighboring sticker
        var allCutRects = new List<CutBoundsMm>(allSheetPlacements.Count);
        foreach (var pl in allSheetPlacements)
        {
            var r = GetPlacementCutBoundsMm(pl);
            if (r.MaxX - r.MinX >= 0.2 && r.MaxY - r.MinY >= 0.2)
                allCutRects.Add(r);
        }

        // Collect straight edges strictly from sharp rectangular placements
        var vEdges = new List<(double Coord, double Start, double End)>(sharpPlacements.Count * 2);
        var hEdges = new List<(double Coord, double Start, double End)>(sharpPlacements.Count * 2);

        foreach (var pl in sharpPlacements)
        {
            var rect = GetPlacementCutBoundsMm(pl);
            if (rect.MaxX - rect.MinX < 0.2 || rect.MaxY - rect.MinY < 0.2)
                continue;

            vEdges.Add((rect.MinX, rect.MinY, rect.MaxY));
            vEdges.Add((rect.MaxX, rect.MinY, rect.MaxY));
            hEdges.Add((rect.MinY, rect.MinX, rect.MaxX));
            hEdges.Add((rect.MaxY, rect.MinX, rect.MaxX));
        }

        // Physical paper limits in Cut-Area mm coordinates (with 0.2 mm safety inset)
        double paperMinX = -paper.MarginLeftMm + 0.2;
        double paperMaxX = paper.WidthMm - paper.MarginLeftMm - 0.2;
        double paperMinY = -paper.MarginBottomMm + 0.2;
        double paperMaxY = paper.HeightMm - paper.MarginBottomMm - 0.2;

        // 2. Cluster collinear vertical & horizontal edges, merge touching/gutter intervals, and apply safe ExtendMm
        var verticalLines = ClusterAndMergeAxisLines(
            vEdges, isVertical: true, clusterTol, spacingMm, extendMm, interiorEps,
            allCutRects, markZones, printToCutOffsetX, printToCutOffsetY, paperMinY, paperMaxY);

        var horizontalLines = ClusterAndMergeAxisLines(
            hEdges, isVertical: false, clusterTol, spacingMm, extendMm, interiorEps,
            allCutRects, markZones, printToCutOffsetX, printToCutOffsetY, paperMinX, paperMaxX);

        // 3. Emit bidirectional zig-zag open straight lines (vertical L->R, then horizontal B->T)
        var result = new List<CutPolyline>(verticalLines.Sum(l => l.Segments.Count) + horizontalLines.Sum(l => l.Segments.Count));
        int vIdx = 1;
        for (int i = 0; i < verticalLines.Count; i++)
        {
            var (x, segs) = verticalLines[i];
            bool reverse = (i % 2) == 1;
            if (!reverse)
            {
                for (int s = 0; s < segs.Count; s++)
                    result.Add(CreateOpenStraightCutLine($"GridV_{vIdx++}", new PointMm(x, segs[s].Start), new PointMm(x, segs[s].End)));
            }
            else
            {
                for (int s = segs.Count - 1; s >= 0; s--)
                    result.Add(CreateOpenStraightCutLine($"GridV_{vIdx++}", new PointMm(x, segs[s].End), new PointMm(x, segs[s].Start)));
            }
        }

        int hIdx = 1;
        for (int i = 0; i < horizontalLines.Count; i++)
        {
            var (y, segs) = horizontalLines[i];
            bool reverse = (i % 2) == 1;
            if (!reverse)
            {
                for (int s = 0; s < segs.Count; s++)
                    result.Add(CreateOpenStraightCutLine($"GridH_{hIdx++}", new PointMm(segs[s].Start, y), new PointMm(segs[s].End, y)));
            }
            else
            {
                for (int s = segs.Count - 1; s >= 0; s--)
                    result.Add(CreateOpenStraightCutLine($"GridH_{hIdx++}", new PointMm(segs[s].End, y), new PointMm(segs[s].Start, y)));
            }
        }

        return result;
    }

    /// <summary>
    /// Recomputes (or clears) continuous S-Line toolpaths directly on an ALREADY-NESTED sheet in &lt; 5 ms
    /// WITHOUT shifting any sticker's (ArtworkXMm, ArtworkYMm) or CutPathsMm by 0.00 mm!
    /// Safe to toggle before OR after printing PDF.
    /// </summary>
    public static SLineBuildResult? RebuildSheetSLinePaths(
        NestedSheet sheet,
        IReadOnlyDictionary<Guid, StickerDesign> designLookup,
        bool enableSLine,
        double sharpExtendMm = 1.5,
        double spacingHintMm = 3.0,
        bool avoidRegistrationMarks = true,
        double markAvoidanceClearanceMm = 2.5)
    {
        ArgumentNullException.ThrowIfNull(sheet);
        ArgumentNullException.ThrowIfNull(designLookup);

        // Do not overwrite legacy GridSharedCut sheets unless user explicitly switched out of GridSharedCut
        if (sheet.GeneratedMode == NestingMode.GridSharedCut)
            return null;

        if (!enableSLine)
        {
            sheet.SharedCutPathsMm = null;
            sheet.IsSLineEnabled = false;
            return null;
        }

        var sline = ComputeSLineForExistingSheet(
            sheet, designLookup, sharpExtendMm, spacingHintMm, avoidRegistrationMarks, markAvoidanceClearanceMm);
        sheet.SharedCutPathsMm = sline.Paths;
        sheet.IsSLineEnabled = true;
        return sline;
    }

    /// <summary>
    /// Builds a transient S-Line <see cref="CutJob"/> on the fly inside the Cut Dispatch Window without mutating
    /// <paramref name="sheet"/> (so even password-locked / already-printed separate-contour sheets can switch S-Line ON at cut time!).
    /// </summary>
    public static CutJob BuildTransientSLineCutJob(
        NestedSheet sheet,
        IReadOnlyDictionary<Guid, StickerDesign>? designLookup,
        double sharpExtendMm = 1.5,
        double spacingHintMm = 3.0,
        bool avoidRegistrationMarks = true,
        double markAvoidanceClearanceMm = 2.5,
        string? jobName = null)
    {
        ArgumentNullException.ThrowIfNull(sheet);
        var lookup = designLookup ?? new Dictionary<Guid, StickerDesign>();

        var sline = ComputeSLineForExistingSheet(
            sheet, lookup, sharpExtendMm, spacingHintMm, avoidRegistrationMarks, markAvoidanceClearanceMm);

        return new CutJob
        {
            Name = jobName ?? $"Sheet_{sheet.SheetIndex}",
            Paper = sheet.Paper.Clone(),
            RegistrationMarks = sheet.RegistrationMarks.Clone(),
            CutPaths = sline.Paths
        };
    }

    private static SLineBuildResult ComputeSLineForExistingSheet(
        NestedSheet sheet,
        IReadOnlyDictionary<Guid, StickerDesign> designLookup,
        double sharpExtendMm,
        double spacingHintMm,
        bool avoidRegistrationMarks,
        double markAvoidanceClearanceMm)
    {
        var paper = sheet.Paper;
        var marks = sheet.RegistrationMarks;
        double printW = paper.PrintableWidthMm;
        double printH = paper.PrintableHeightMm;
        double printToCutOffsetX = paper.PrintMarginLeftMm - paper.MarginLeftMm;
        double printToCutOffsetY = paper.PrintMarginBottomMm - paper.MarginBottomMm;

        var markZones = avoidRegistrationMarks && marks.IsVisible && printW > 1 && printH > 1
            ? BuildMarkKeepOutShapes(paper, marks, markAvoidanceClearanceMm, printW, printH)
            : new List<MarkKeepOutShape>(0);

        return BuildSLineForSheetCore(
            sheet,
            designLookup,
            Math.Max(0.0, spacingHintMm),
            Math.Max(0.0, sharpExtendMm),
            markZones,
            printToCutOffsetX,
            printToCutOffsetY);
    }

    private static SLineBuildResult BuildSLineForSheetCore(
        NestedSheet sheet,
        IReadOnlyDictionary<Guid, StickerDesign> designLookup,
        double spacingMm,
        double extendMm,
        List<MarkKeepOutShape> markZones,
        double printToCutOffsetX,
        double printToCutOffsetY)
    {
        double sharpBridgeGap = Math.Max(spacingMm, SLineCutPathBuilder.DefaultMaxBridgeGapMm);

        bool IsWastePointOutsideMarks(PointMm cutAreaPt)
        {
            if (markZones.Count == 0)
                return true;
            double px = cutAreaPt.X - printToCutOffsetX;
            double py = cutAreaPt.Y - printToCutOffsetY;
            for (int i = 0; i < markZones.Count; i++)
            {
                if (markZones[i].ContainsPoint(px, py))
                    return false;
            }
            return true;
        }

        return SLineCutPathBuilder.Build(
            sheet,
            designLookup,
            extendMm,
            (sharpSubset, allPlacements) => BuildSharpSerpentineSLinePathsForSubset(
                sheet.Paper,
                sharpSubset,
                allPlacements,
                sharpBridgeGap,
                extendMm,
                markZones,
                printToCutOffsetX,
                printToCutOffsetY),
            IsWastePointOutsideMarks,
            SLineCutPathBuilder.DefaultMaxBridgeGapMm);
    }

    private static CutBoundsMm GetPlacementCutBoundsMm(NestedPlacement pl)
    {
        var (minX, minY, maxX, maxY) = pl.GetCutBoundsMm();
        return new CutBoundsMm(minX, minY, maxX, maxY);
    }

    /// <summary>
    /// True continuous serpentine S-Line generator for sharp rectangular grids:
    /// - Stitches consecutive horizontal lines into 1 unbroken continuous serpentine path (Phase A / Red)
    ///   with 90° turnarounds along the outer +extendMm margin (no pen-up between rows!).
    /// - Stitches consecutive vertical lines into 1 unbroken continuous serpentine path (Phase B / Blue)
    ///   with 90° turnarounds along the outer +extendMm margin (no pen-up between columns!).
    /// - Automatically breaks cleanly with a pen-up whenever a turnaround would enter a corner registration mark zone,
    ///   penetrate any sticker interior, double-cut an internal T-junction seam, or leave physical paper bounds.
    /// </summary>
    private static List<CutPolyline> BuildSharpSerpentineSLinePathsForSubset(
        PaperSheet paper,
        IReadOnlyList<NestedPlacement> sharpPlacements,
        IReadOnlyList<NestedPlacement> allSheetPlacements,
        double spacingMm,
        double extendMm,
        List<MarkKeepOutShape> markZones,
        double printToCutOffsetX,
        double printToCutOffsetY)
    {
        if (sharpPlacements.Count == 0)
            return new List<CutPolyline>();

        const double clusterTol = 0.05;
        const double interiorEps = 0.08;

        var allCutRects = new List<CutBoundsMm>(allSheetPlacements.Count);
        foreach (var pl in allSheetPlacements)
        {
            var r = GetPlacementCutBoundsMm(pl);
            if (r.MaxX - r.MinX >= 0.2 && r.MaxY - r.MinY >= 0.2)
                allCutRects.Add(r);
        }

        var vEdges = new List<(double Coord, double Start, double End)>(sharpPlacements.Count * 2);
        var hEdges = new List<(double Coord, double Start, double End)>(sharpPlacements.Count * 2);

        foreach (var pl in sharpPlacements)
        {
            var rect = GetPlacementCutBoundsMm(pl);
            if (rect.MaxX - rect.MinX < 0.2 || rect.MaxY - rect.MinY < 0.2)
                continue;

            vEdges.Add((rect.MinX, rect.MinY, rect.MaxY));
            vEdges.Add((rect.MaxX, rect.MinY, rect.MaxY));
            hEdges.Add((rect.MinY, rect.MinX, rect.MaxX));
            hEdges.Add((rect.MaxY, rect.MinX, rect.MaxX));
        }

        double paperMinX = -paper.MarginLeftMm + 0.2;
        double paperMaxX = paper.WidthMm - paper.MarginLeftMm - 0.2;
        double paperMinY = -paper.MarginBottomMm + 0.2;
        double paperMaxY = paper.HeightMm - paper.MarginBottomMm - 0.2;

        var horizontalLines = ClusterAndMergeAxisLines(
            hEdges, isVertical: false, clusterTol, spacingMm, extendMm, interiorEps,
            allCutRects, markZones, printToCutOffsetX, printToCutOffsetY, paperMinX, paperMaxX);

        var verticalLines = ClusterAndMergeAxisLines(
            vEdges, isVertical: true, clusterTol, spacingMm, extendMm, interiorEps,
            allCutRects, markZones, printToCutOffsetX, printToCutOffsetY, paperMinY, paperMaxY);

        var result = new List<CutPolyline>(4);

        // Pass 1 (Phase A - Red): Horizontal serpentine(s) first (sweeps carriage Y while feeding paper X monotonically forward on Rotate90CW machines!)
        StitchAxisLinesIntoSerpentine(
            horizontalLines,
            isVertical: false,
            namePrefix: "SLine_RectH",
            layerName: SLineCutPathBuilder.LayerPhaseA,
            interiorEps,
            allCutRects,
            markZones,
            printToCutOffsetX,
            printToCutOffsetY,
            uPaperMin: paperMinX,
            uPaperMax: paperMaxX,
            vPaperMin: paperMinY,
            vPaperMax: paperMaxY,
            result);

        // Pass 2 (Phase B - Blue): Vertical serpentine(s)
        StitchAxisLinesIntoSerpentine(
            verticalLines,
            isVertical: true,
            namePrefix: "SLine_RectV",
            layerName: SLineCutPathBuilder.LayerPhaseB,
            interiorEps,
            allCutRects,
            markZones,
            printToCutOffsetX,
            printToCutOffsetY,
            uPaperMin: paperMinY,
            uPaperMax: paperMaxY,
            vPaperMin: paperMinX,
            vPaperMax: paperMaxX,
            result);

        return result;
    }

    private sealed class SerpentineSpanNode
    {
        public required int LineIndex { get; init; }
        public required double V { get; init; }
        public required double UStart { get; init; }
        public required double UEnd { get; init; }
        public bool Consumed { get; set; }
    }

    private static void StitchAxisLinesIntoSerpentine(
        List<(double Coord, List<(double Start, double End)> Segments)> lines,
        bool isVertical,
        string namePrefix,
        string layerName,
        double interiorEps,
        List<CutBoundsMm> allCutRects,
        List<MarkKeepOutShape> markZones,
        double printToCutOffsetX,
        double printToCutOffsetY,
        double uPaperMin,
        double uPaperMax,
        double vPaperMin,
        double vPaperMax,
        List<CutPolyline> output)
    {
        if (lines.Count == 0)
            return;

        var byLine = new List<List<SerpentineSpanNode>>(lines.Count);
        var flatNodes = new List<SerpentineSpanNode>();

        for (int li = 0; li < lines.Count; li++)
        {
            double v = lines[li].Coord;
            var segs = lines[li].Segments;
            var rowNodes = new List<SerpentineSpanNode>(segs.Count);
            for (int si = 0; si < segs.Count; si++)
            {
                var node = new SerpentineSpanNode
                {
                    LineIndex = li,
                    V = v,
                    UStart = segs[si].Start,
                    UEnd = segs[si].End
                };
                rowNodes.Add(node);
                flatNodes.Add(node);
            }
            byLine.Add(rowNodes);
        }

        PointMm MakePt(double u, double v) => isVertical ? new PointMm(v, u) : new PointMm(u, v);

        int chainNumber = 0;
        for (int startIdx = 0; startIdx < flatNodes.Count; startIdx++)
        {
            var seed = flatNodes[startIdx];
            if (seed.Consumed)
                continue;

            seed.Consumed = true;
            chainNumber++;

            var pts = new List<PointMm>(lines.Count * 2 + 2);
            int dir = +1; // +1: UStart -> UEnd; -1: UEnd -> UStart
            double uEntry = seed.UStart;
            double uCurr = seed.UEnd;
            double vCurr = seed.V;
            int currLine = seed.LineIndex;

            pts.Add(MakePt(uEntry, vCurr));
            pts.Add(MakePt(uCurr, vCurr));

            while (currLine + 1 < byLine.Count)
            {
                int nextLine = currLine + 1;
                SerpentineSpanNode? match = null;
                double uTurnChosen = 0.0;

                foreach (var cand in byLine[nextLine])
                {
                    if (cand.Consumed)
                        continue;

                    double uCandSameSide = dir > 0 ? cand.UEnd : cand.UStart;
                    if (Math.Abs(uCurr - uCandSameSide) > 0.15)
                        continue;

                    double uTurn = dir > 0 ? Math.Max(uCurr, uCandSameSide) : Math.Min(uCurr, uCandSameSide);
                    if (!IsSerpentineTurnaroundSafe(
                            uTurn, vCurr, cand.V, dir, isVertical, interiorEps,
                            allCutRects, markZones, printToCutOffsetX, printToCutOffsetY,
                            uPaperMin, uPaperMax, vPaperMin, vPaperMax))
                    {
                        continue;
                    }

                    match = cand;
                    uTurnChosen = uTurn;
                    break;
                }

                if (match == null)
                    break;

                match.Consumed = true;
                double vNext = match.V;
                double uNextExit = dir > 0 ? match.UStart : match.UEnd;

                // Ensure pure orthogonal 90° outer turnaround without cutting any corner
                if (Math.Abs(uTurnChosen - uCurr) > 1e-4)
                    pts[^1] = MakePt(uTurnChosen, vCurr);

                pts.Add(MakePt(uTurnChosen, vNext));
                pts.Add(MakePt(uNextExit, vNext));

                dir = -dir;
                uCurr = uNextExit;
                vCurr = vNext;
                currLine = nextLine;
            }

            if (pts.Count >= 2)
            {
                output.Add(new CutPolyline
                {
                    Name = $"{namePrefix}_{chainNumber}",
                    LayerName = layerName,
                    IsClosed = false,
                    IsVisible = true,
                    Points = pts
                });
            }
        }
    }

    private static bool IsSerpentineTurnaroundSafe(
        double uTurn,
        double vA,
        double vB,
        int dir,
        bool isVertical,
        double interiorEps,
        List<CutBoundsMm> allCutRects,
        List<MarkKeepOutShape> markZones,
        double printToCutOffsetX,
        double printToCutOffsetY,
        double uPaperMin,
        double uPaperMax,
        double vPaperMin,
        double vPaperMax)
    {
        double v0 = Math.Min(vA, vB);
        double v1 = Math.Max(vA, vB);
        if (v1 - v0 <= 1e-4)
            return false;

        if (uTurn < uPaperMin || uTurn > uPaperMax || v0 < vPaperMin || v1 > vPaperMax)
            return false;

        double vEps = Math.Min(interiorEps, 0.25 * (v1 - v0));
        foreach (var r in allCutRects)
        {
            double rMinU = isVertical ? r.MinY : r.MinX;
            double rMaxU = isVertical ? r.MaxY : r.MaxX;
            double rMinV = isVertical ? r.MinX : r.MinY;
            double rMaxV = isVertical ? r.MaxX : r.MaxY;

            if (rMaxV <= v0 + vEps || rMinV >= v1 - vEps)
                continue;

            // 1. Never slice through any sticker interior
            if (uTurn > rMinU + interiorEps && uTurn < rMaxU - interiorEps)
                return false;

            // 2. Must be a true outer boundary (no neighboring sticker lying on the outward side of uTurn)
            if (dir > 0 && rMaxU > uTurn + interiorEps)
                return false;
            if (dir < 0 && rMinU < uTurn - interiorEps)
                return false;
        }

        // 3. Never enter any corner registration mark keep-out zone
        // (For horizontal cut lines [!isVertical], the turnaround segment at X = uTurn from Y = v0..v1 IS vertical!)
        return !AxisSegmentHitsMarkZones(
            lineCoord: uTurn,
            s0: v0,
            s1: v1,
            isVertical: !isVertical,
            markZones,
            printToCutOffsetX,
            printToCutOffsetY);
    }

    private static List<(double Coord, List<(double Start, double End)> Segments)> ClusterAndMergeAxisLines(
        List<(double Coord, double Start, double End)> rawEdges,
        bool isVertical,
        double clusterTol,
        double spacingMm,
        double extendMm,
        double interiorEps,
        List<CutBoundsMm> cutRects,
        List<MarkKeepOutShape> markZones,
        double printToCutOffsetX,
        double printToCutOffsetY,
        double axisMinPaper,
        double axisMaxPaper)
    {
        rawEdges.Sort((a, b) => a.Coord.CompareTo(b.Coord));
        var result = new List<(double Coord, List<(double Start, double End)> Segments)>();

        int i = 0;
        while (i < rawEdges.Count)
        {
            double anchor = rawEdges[i].Coord;
            double sumCoord = 0.0;
            int count = 0;
            var intervals = new List<(double Start, double End)>();

            while (i < rawEdges.Count && Math.Abs(rawEdges[i].Coord - anchor) <= clusterTol)
            {
                sumCoord += rawEdges[i].Coord;
                count++;
                double s0 = Math.Min(rawEdges[i].Start, rawEdges[i].End);
                double s1 = Math.Max(rawEdges[i].Start, rawEdges[i].End);
                if (s1 - s0 > 1e-4)
                    intervals.Add((s0, s1));
                i++;
            }

            if (intervals.Count == 0)
                continue;

            double lineCoord = sumCoord / count;
            intervals.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : a.End.CompareTo(b.End));

            // Pass 1: merge touching & overlapping intervals (shared edges at Spacing = 0 become 1 continuous cut!)
            var merged = new List<(double Start, double End)> { intervals[0] };
            for (int k = 1; k < intervals.Count; k++)
            {
                var prev = merged[^1];
                var curr = intervals[k];
                if (curr.Start <= prev.End + clusterTol)
                {
                    merged[^1] = (prev.Start, Math.Max(prev.End, curr.End));
                }
                else
                {
                    merged.Add(curr);
                }
            }

            // Pass 2: when Spacing > 0 (bleed gutters), bridge normal inter-sticker gutters into one continuous line
            // while STOPPING cleanly before omitted corner cells (gap > spacing) or mark keep-out zones!
            if (spacingMm > clusterTol && merged.Count > 1)
            {
                double maxBridgeGap = spacingMm + 0.08;
                var bridged = new List<(double Start, double End)> { merged[0] };
                for (int k = 1; k < merged.Count; k++)
                {
                    var prev = bridged[^1];
                    var curr = merged[k];
                    double gap = curr.Start - prev.End;
                    if (gap <= maxBridgeGap &&
                        IsAxisSpanSafe(lineCoord, prev.End, curr.Start, isVertical, interiorEps, cutRects, markZones, printToCutOffsetX, printToCutOffsetY))
                    {
                        bridged[^1] = (prev.Start, curr.End);
                    }
                    else
                    {
                        bridged.Add(curr);
                    }
                }
                merged = bridged;
            }

            // Pass 3: apply safe outer ExtendMm at both endpoints (clamped against neighboring sticker interiors,
            // adjacent segments on the same line, paper borders, and registration mark keep-out zones)
            var extended = new List<(double Start, double End)>(merged.Count);
            for (int k = 0; k < merged.Count; k++)
            {
                var seg = merged[k];
                double minLimit = k > 0 ? Math.Max(axisMinPaper, (merged[k - 1].End + seg.Start) * 0.5) : axisMinPaper;
                double maxLimit = k + 1 < merged.Count ? Math.Min(axisMaxPaper, (seg.End + merged[k + 1].Start) * 0.5) : axisMaxPaper;

                double extStart = ComputeSafeAxisExtension(
                    lineCoord, seg.Start, direction: -1, extendMm, minLimit, isVertical, interiorEps,
                    cutRects, markZones, printToCutOffsetX, printToCutOffsetY);
                double extEnd = ComputeSafeAxisExtension(
                    lineCoord, seg.End, direction: +1, extendMm, maxLimit, isVertical, interiorEps,
                    cutRects, markZones, printToCutOffsetX, printToCutOffsetY);

                extended.Add((seg.Start - extStart, seg.End + extEnd));
            }

            result.Add((lineCoord, extended));
        }

        return result;
    }

    private static bool IsAxisSpanSafe(
        double lineCoord,
        double spanStart,
        double spanEnd,
        bool isVertical,
        double interiorEps,
        List<CutBoundsMm> cutRects,
        List<MarkKeepOutShape> markZones,
        double printToCutOffsetX,
        double printToCutOffsetY)
    {
        // Reject if bridging cuts through the interior of any sticker
        foreach (var r in cutRects)
        {
            if (isVertical)
            {
                if (lineCoord > r.MinX + interiorEps && lineCoord < r.MaxX - interiorEps &&
                    spanEnd > r.MinY + interiorEps && spanStart < r.MaxY - interiorEps)
                    return false;
            }
            else
            {
                if (lineCoord > r.MinY + interiorEps && lineCoord < r.MaxY - interiorEps &&
                    spanEnd > r.MinX + interiorEps && spanStart < r.MaxX - interiorEps)
                    return false;
            }
        }

        // Reject if bridging enters any corner registration mark keep-out zone
        return !AxisSegmentHitsMarkZones(lineCoord, spanStart, spanEnd, isVertical, markZones, printToCutOffsetX, printToCutOffsetY);
    }

    private static double ComputeSafeAxisExtension(
        double lineCoord,
        double endpoint,
        int direction,
        double requestedExtendMm,
        double hardLimit,
        bool isVertical,
        double interiorEps,
        List<CutBoundsMm> cutRects,
        List<MarkKeepOutShape> markZones,
        double printToCutOffsetX,
        double printToCutOffsetY)
    {
        if (requestedExtendMm <= 1e-4)
            return 0.0;

        double maxAllowed = direction < 0
            ? Math.Max(0.0, endpoint - hardLimit)
            : Math.Max(0.0, hardLimit - endpoint);
        maxAllowed = Math.Min(requestedExtendMm, maxAllowed);
        if (maxAllowed <= 1e-4)
            return 0.0;

        // 1. Interior-sticker penetration guard (CRITICAL for internal T-junctions against 90°-rotated strips!)
        foreach (var r in cutRects)
        {
            if (isVertical)
            {
                if (lineCoord <= r.MinX + interiorEps || lineCoord >= r.MaxX - interiorEps)
                    continue;

                if (direction < 0)
                {
                    if (r.MaxY <= endpoint + interiorEps)
                        maxAllowed = Math.Min(maxAllowed, Math.Max(0.0, endpoint - r.MaxY));
                    else if (r.MinY < endpoint - interiorEps)
                        return 0.0;
                }
                else
                {
                    if (r.MinY >= endpoint - interiorEps)
                        maxAllowed = Math.Min(maxAllowed, Math.Max(0.0, r.MinY - endpoint));
                    else if (r.MaxY > endpoint + interiorEps)
                        return 0.0;
                }
            }
            else
            {
                if (lineCoord <= r.MinY + interiorEps || lineCoord >= r.MaxY - interiorEps)
                    continue;

                if (direction < 0)
                {
                    if (r.MaxX <= endpoint + interiorEps)
                        maxAllowed = Math.Min(maxAllowed, Math.Max(0.0, endpoint - r.MaxX));
                    else if (r.MinX < endpoint - interiorEps)
                        return 0.0;
                }
                else
                {
                    if (r.MinX >= endpoint - interiorEps)
                        maxAllowed = Math.Min(maxAllowed, Math.Max(0.0, r.MinX - endpoint));
                    else if (r.MaxX > endpoint + interiorEps)
                        return 0.0;
                }
            }

            if (maxAllowed <= 1e-4)
                return 0.0;
        }

        // 2. Registration mark keep-out guard (binary-search down if full extension would clip a mark zone)
        if (markZones.Count > 0)
        {
            bool HitsAt(double ext)
            {
                double a = direction < 0 ? endpoint - ext : endpoint;
                double b = direction < 0 ? endpoint : endpoint + ext;
                return AxisSegmentHitsMarkZones(lineCoord, a, b, isVertical, markZones, printToCutOffsetX, printToCutOffsetY);
            }

            if (HitsAt(maxAllowed))
            {
                if (HitsAt(0.02))
                    return 0.0;

                double lo = 0.0, hi = maxAllowed;
                for (int iter = 0; iter < 10; iter++)
                {
                    double mid = 0.5 * (lo + hi);
                    if (HitsAt(mid)) hi = mid;
                    else lo = mid;
                }
                maxAllowed = lo;
            }
        }

        return Math.Max(0.0, maxAllowed);
    }

    private static bool AxisSegmentHitsMarkZones(
        double lineCoord,
        double s0,
        double s1,
        bool isVertical,
        List<MarkKeepOutShape> markZones,
        double printToCutOffsetX,
        double printToCutOffsetY)
    {
        if (markZones.Count == 0)
            return false;

        double ax = (isVertical ? lineCoord : s0) - printToCutOffsetX;
        double ay = (isVertical ? s0 : lineCoord) - printToCutOffsetY;
        double bx = (isVertical ? lineCoord : s1) - printToCutOffsetX;
        double by = (isVertical ? s1 : lineCoord) - printToCutOffsetY;

        for (int m = 0; m < markZones.Count; m++)
        {
            var mz = markZones[m];
            if (mz.IsCircle)
            {
                if (PointToSegmentDistanceSquared(mz.CenterX, mz.CenterY, ax, ay, bx, by) <= mz.Radius * mz.Radius)
                    return true;
            }
            else
            {
                if (SegmentIntersectsRect(ax, ay, bx, by, mz.Arm1.X, mz.Arm1.Y, mz.Arm1.X + mz.Arm1.W, mz.Arm1.Y + mz.Arm1.H) ||
                    SegmentIntersectsRect(ax, ay, bx, by, mz.Arm2.X, mz.Arm2.Y, mz.Arm2.X + mz.Arm2.W, mz.Arm2.Y + mz.Arm2.H))
                    return true;
            }
        }

        return false;
    }

    private static CutPolyline CreateOpenStraightCutLine(string name, PointMm start, PointMm end) => new()
    {
        Name = name,
        LayerName = "CutContour",
        IsClosed = false,
        IsVisible = true,
        Points = new List<PointMm> { start, end },
        BezierStart = start,
        BezierSegments = new List<ContourSegment> { ContourSegment.LineTo(end) }
    };
}
