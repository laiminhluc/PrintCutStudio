using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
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
    private const double HighPrecScale = 10000.0;
    private const double PageEdgeClipInsetMm = 3.0;
    private const double MarkCutMinClearanceMm = 1.0;
    private const double MarkBleedReserveMm = 0.5;
    private const double NeighborMicroTrapMm = 0.02;
    private const int ProxyVertexThreshold = 120;
    private const double ProxySimplifyEpsilonMm = 0.03;
    private const double ExactCleanEpsilonMm = 0.004;

    private readonly record struct RectMm(double X, double Y, double W, double H);

    /// <summary>
    /// Exact geometric keep-out representation of a single corner registration mark in Printable-Area local mm:
    /// - Ink keep-out (Bounds/Radius/Arm1/Arm2): mark ink + user ClearanceMm (highest priority — no sticker ink allowed).
    /// - Cut keep-out (CutBounds/CutRadius/CutArm1/CutArm2): mark ink + fixed 1.0 mm minimum clearance for cut contours.
    /// </summary>
    private sealed class MarkKeepOutShape
    {
        public required RectMm Bounds { get; init; }
        public required RectMm CutBounds { get; init; }
        public bool IsCircle { get; init; }
        public double CenterX { get; init; }
        public double CenterY { get; init; }
        public double Radius { get; init; }
        public double CutRadius { get; init; }
        public RectMm Arm1 { get; init; }
        public RectMm Arm2 { get; init; }
        public RectMm CutArm1 { get; init; }
        public RectMm CutArm2 { get; init; }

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

    private readonly record struct EnvelopeSeg(double A0, double A1, double V0, double V1, double Slope);

    private sealed class PolygonContactEnvelopes
    {
        public required EnvelopeSeg[] UpperX { get; init; }
        public required EnvelopeSeg[] LowerX { get; init; }
        public required EnvelopeSeg[] RightY { get; init; }
        public required EnvelopeSeg[] LeftY { get; init; }
        public required double MinX { get; init; }
        public required double MaxX { get; init; }
        public required double MinY { get; init; }
        public required double MaxY { get; init; }
    }

    private readonly record struct PolyEdgeChunk(double MinX, double MaxX, double MinY, double MaxY, int StartEdge, int EdgeCount);

    private sealed class IndexedPolyRing
    {
        public required PointMm[] Vertices { get; init; }
        public required double MinX { get; init; }
        public required double MaxX { get; init; }
        public required double MinY { get; init; }
        public required double MaxY { get; init; }
        public required PolyEdgeChunk[] Chunks { get; init; }
    }

    private sealed class PreparedDesignVariant
    {
        public required StickerDesign Design { get; init; }
        public required double RotationDegrees { get; init; }
        public required double BoxMinX { get; init; }
        public required double BoxMinY { get; init; }
        public required double BoxWidthMm { get; init; }
        public required double BoxHeightMm { get; init; }
        public required double RotArtWidthMm { get; init; }
        public required double RotArtHeightMm { get; init; }
        public required double PolygonAreaMm2 { get; init; }
        public required List<List<PointMm>> NormalizedPolygonsMm { get; init; }
        public required List<List<PointMm>> SpacingPolygonsMm { get; init; }
        public required List<List<PointMm>> ExactSpacingPolygonsMm { get; init; }
        public required List<List<PointMm>> MarkReservePolygonsMm { get; init; }
        public double SpacingPolygonAreaMm2 { get; init; }
        public IndexedPolyRing[]? NormPolyIndex { get; set; }
        public IndexedPolyRing[]? MarkReservePolyIndex { get; set; }
        public byte[]? MarkReserveOpaqueMask { get; set; }
        public int MarkReserveMaskW { get; set; }
        public int MarkReserveMaskH { get; set; }
        public int MarkReserveMinCx { get; set; }
        public int MarkReserveMaxCx { get; set; } = -1;
        public int MarkReserveMinCy { get; set; }
        public int MarkReserveMaxCy { get; set; } = -1;
        public PolygonContactEnvelopes? SpacingEnvelopes { get; set; }
        public PolygonContactEnvelopes? ExactSpacingEnvelopes { get; set; }
        public int MaskGridW { get; set; }
        public int MaskGridH { get; set; }
        public int MaskPopCount { get; set; }
        public ulong[][]? BitMaskRows { get; set; }
        public (int My, int FirstWord, int LastWord)[]? MaskRowCheckOrder { get; set; }
        public int ProbeX0 { get; set; } = -1;
        public int ProbeY0 { get; set; } = -1;
        public int ProbeX1 { get; set; } = -1;
        public int ProbeY1 { get; set; } = -1;
        public int ProbeX2 { get; set; } = -1;
        public int ProbeY2 { get; set; } = -1;

        public ContourShapeMode EffectiveShape
            => Design.ShapeMode != ContourShapeMode.AutoDetect ? Design.ShapeMode : Design.DetectedShape;

        public bool IsBasicPrimitive => EffectiveShape != ContourShapeMode.Freeform;
    }

    public static NestingResult Nest(
        IReadOnlyList<StickerDesign> designs,
        NestingOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(designs);
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();

        var totalSw = Stopwatch.StartNew();
        int workerCount = ComputeConcurrencyPolicy.ResolveWorkerCount(options.MaxDegreeOfParallelism);
        var parallelOptions = ComputeConcurrencyPolicy.CreateParallelOptions(workerCount, cancellationToken);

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
            totalSw.Stop();
            return new NestingResult(
                new List<NestedSheet>(),
                designs.Sum(d => Math.Max(0, d.Quantity)),
                0,
                designs.Sum(d => Math.Max(0, d.Quantity)),
                0,
                "Vùng in quá nhỏ (kiểm tra lại khổ giấy và lề giấy).",
                WorkerThreadsUsed: workerCount,
                ElapsedMilliseconds: totalSw.ElapsedMilliseconds);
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
            totalSw.Stop();
            return new NestingResult(
                new List<NestedSheet> { emptySheet },
                0, 0, 0, 0,
                "Chưa có tem nào để xếp.",
                WorkerThreadsUsed: workerCount,
                ElapsedMilliseconds: totalSw.ElapsedMilliseconds);
        }

        var uniqueDesigns = new List<StickerDesign>(activeDesigns.Count);
        var seenDesignIds = new HashSet<Guid>();
        foreach (var design in activeDesigns)
        {
            if (seenDesignIds.Add(design.Id))
                uniqueDesigns.Add(design);
        }

        var variantTasks = new List<(int DesignIdx, StickerDesign Design, IReadOnlyList<CutPolyline> SourcePaths, int RotIdx, double Deg)>(
            uniqueDesigns.Count * allowedRotations.Length);
        for (int di = 0; di < uniqueDesigns.Count; di++)
        {
            var d = uniqueDesigns[di];
            var sourcePaths = d.CutContoursMm.Count > 0
                ? d.CutContoursMm
                : AutoContourEngine.CreateFallbackRectangle(d.WidthMm, d.HeightMm, d.ContourOffsetMm, d.Name);
            for (int ri = 0; ri < allowedRotations.Length; ri++)
                variantTasks.Add((di, d, sourcePaths, ri, allowedRotations[ri]));
        }

        var phaseSw = Stopwatch.StartNew();
        var builtVariants = new PreparedDesignVariant[variantTasks.Count];
        if (workerCount > 1 && variantTasks.Count > 1)
        {
            Parallel.For(0, variantTasks.Count, parallelOptions, idx =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var t = variantTasks[idx];
                builtVariants[idx] = BuildSingleVariant(
                    t.Design, t.SourcePaths, t.Deg, options.Mode, spacing, gridCellMm, padCells, options.EnableSpeedOptimization);
            });
        }
        else
        {
            for (int idx = 0; idx < variantTasks.Count; idx++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var t = variantTasks[idx];
                builtVariants[idx] = BuildSingleVariant(
                    t.Design, t.SourcePaths, t.Deg, options.Mode, spacing, gridCellMm, padCells, options.EnableSpeedOptimization);
            }
        }

        for (int di = 0; di < uniqueDesigns.Count; di++)
            variantCache[uniqueDesigns[di].Id] = new List<PreparedDesignVariant>(allowedRotations.Length);
        for (int idx = 0; idx < variantTasks.Count; idx++)
            variantCache[variantTasks[idx].Design.Id].Add(builtVariants[idx]);
        long prepElapsedMs = phaseSw.ElapsedMilliseconds;
        phaseSw.Restart();

        NestingResult result;

        if (options.FillSingleSheet)
        {
            if (options.Mode == NestingMode.TrueShapeSaving)
            {
                var trueRes = FillSingleSheetTrueShape(activeDesigns, variantCache, paper, marks, printW, printH, printToCutOffsetX, printToCutOffsetY, markKeepOutShapes, gridCellMm, padCells, spacing, workerCount, cancellationToken);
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
                ? NestTrueShape(instances, paper, marks, printW, printH, printToCutOffsetX, printToCutOffsetY, markKeepOutShapes, gridCellMm, padCells, spacing, workerCount, cancellationToken)
                : NestMaxRects(instances, paper, marks, printW, printH, printToCutOffsetX, printToCutOffsetY, markKeepOutShapes, spacing);
        }

        // Unified post-pass: center EVERY sheet's content inside the Printable Area [PrintMarginLeft..Width-PrintMarginRight]
        // x [PrintMarginBottom..Height-PrintMarginTop] (strictly independent of registration mark margins).
        CenterAllSheetsInPrintArea(result, variantCache, printW, printH, printToCutOffsetX, printToCutOffsetY, markKeepOutShapes, workerCount, cancellationToken);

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

            if (workerCount > 1 && result.Sheets.Count > 1)
            {
                var gridPathsBySheet = new List<CutPolyline>[result.Sheets.Count];
                Parallel.For(0, result.Sheets.Count, parallelOptions, s =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var sheet = result.Sheets[s];
                    gridPathsBySheet[s] = BuildSharedGridCutPathsForSubset(
                        sheet.Paper,
                        sheet.Placements,
                        sheet.Placements,
                        spacing,
                        extendMm,
                        markKeepOutShapes,
                        printToCutOffsetX,
                        printToCutOffsetY);
                });

                for (int s = 0; s < result.Sheets.Count; s++)
                {
                    result.Sheets[s].SharedCutPathsMm = gridPathsBySheet[s];
                    totalLines += gridPathsBySheet[s].Count;
                }
            }
            else
            {
                foreach (var sheet in result.Sheets)
                {
                    cancellationToken.ThrowIfCancellationRequested();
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

            if (workerCount > 1 && result.Sheets.Count > 1)
            {
                var slineResults = new SLineBuildResult[result.Sheets.Count];
                Parallel.For(0, result.Sheets.Count, parallelOptions, s =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    slineResults[s] = BuildSLineForSheetCore(
                        result.Sheets[s],
                        designLookup,
                        spacing,
                        extendMm,
                        markKeepOutShapes,
                        printToCutOffsetX,
                        printToCutOffsetY);
                });

                for (int s = 0; s < result.Sheets.Count; s++)
                {
                    var sline = slineResults[s];
                    result.Sheets[s].SharedCutPathsMm = sline.Paths;
                    result.Sheets[s].IsSLineEnabled = true;
                    totalPaths += sline.Paths.Count;
                    totalSharp += sline.SharpRectCount;
                    totalCurvedLoops += sline.CurvedLoopCount;
                }
            }
            else
            {
                foreach (var sheet in result.Sheets)
                {
                    cancellationToken.ThrowIfCancellationRequested();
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
            }

            string extNote = totalSharp > 0 && extendMm > 0.005 ? $", lố góc +{extendMm:0.#} mm" : "";
            string loopNote = totalCurvedLoops > 0 ? $", {totalCurvedLoops} vòng ∞" : "";
            result = result with
            {
                Summary = $"{result.Summary.TrimEnd('.')} · S-Line: {totalPaths} nét liền{loopNote}{extNote}."
            };
        }

        long layoutElapsedMs = phaseSw.ElapsedMilliseconds;
        phaseSw.Restart();

        // Unified Artwork Clipping post-pass:
        // 1) Crop artwork overflow beyond physical paper edge inset 3.0 mm (non-bleed printer margin)
        // 2) Crop outer artwork entering registration mark keep-out zones (preserving >= 0.5 mm bleed reserve)
        // 3) When AutoClipNeighborIntrusion is enabled (default), partition overlapping neighbor artwork 50/50
        //    along the exact midline / Voronoi bisector with 0.02 mm micro-trapping to prevent anti-aliasing seams
        var designMap = activeDesigns.ToDictionary(d => d.Id, d => d);
        var clipStats = ApplyUnifiedArtworkClipping(
            result.Sheets,
            designMap,
            markKeepOutShapes,
            printToCutOffsetX,
            printToCutOffsetY,
            spacing,
            options.AutoClipNeighborIntrusion,
            options.EnableSpeedOptimization,
            workerCount,
            cancellationToken);

        long clippingElapsedMs = phaseSw.ElapsedMilliseconds;

        if (clipStats.Notice != null)
        {
            result = result with
            {
                ClippedPageEdgeCount = clipStats.ClippedPageEdgeCount,
                ClippedMarkZoneCount = clipStats.ClippedMarkZoneCount,
                ClippedNeighborCount = clipStats.ClippedNeighborCount,
                AutoClipNotice = clipStats.Notice
            };
        }

        // Only emit legacy intrusion warning when auto-clip for neighbor intrusion is explicitly turned OFF
        if (!options.AutoClipNeighborIntrusion)
        {
            var intrusion = DetectNeighborCutContourIntrusion(result.Sheets, designMap, spacing);
            if (intrusion.HasIntrusion)
            {
                result = result with
                {
                    HasContourIntrusion = true,
                    MaxContourIntrusionMm = intrusion.MaxIntrusionMm,
                    RecommendedMinSpacingMm = intrusion.RecommendedSpacingMm,
                    IntrusionWarning = intrusion.WarningMessage
                };
            }
        }

        totalSw.Stop();
        return result with
        {
            WorkerThreadsUsed = workerCount,
            ElapsedMilliseconds = totalSw.ElapsedMilliseconds,
            PrepElapsedMs = prepElapsedMs,
            LayoutElapsedMs = layoutElapsedMs,
            ClippingElapsedMs = clippingElapsedMs,
            UsedSpeedOptimization = options.EnableSpeedOptimization
        };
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
                double baseR = Math.Max(0.5, marks.DiameterMm * 0.5);
                double r = baseR + c;
                double cutR = baseR + MarkCutMinClearanceMm;
                double rx0 = Math.Clamp(cx - r, 0.0, printW);
                double ry0 = Math.Clamp(cy - r, 0.0, printH);
                double rx1 = Math.Clamp(cx + r, 0.0, printW);
                double ry1 = Math.Clamp(cy + r, 0.0, printH);
                double crx0 = Math.Clamp(cx - cutR, 0.0, printW);
                double cry0 = Math.Clamp(cy - cutR, 0.0, printH);
                double crx1 = Math.Clamp(cx + cutR, 0.0, printW);
                double cry1 = Math.Clamp(cy + cutR, 0.0, printH);
                if ((rx1 - rx0 > 0.1 && ry1 - ry0 > 0.1) || (crx1 - crx0 > 0.1 && cry1 - cry0 > 0.1))
                {
                    shapes.Add(new MarkKeepOutShape
                    {
                        IsCircle = true,
                        CenterX = cx,
                        CenterY = cy,
                        Radius = r,
                        CutRadius = cutR,
                        Bounds = new RectMm(rx0, ry0, Math.Max(0.0, rx1 - rx0), Math.Max(0.0, ry1 - ry0)),
                        CutBounds = new RectMm(crx0, cry0, Math.Max(0.0, crx1 - crx0), Math.Max(0.0, cry1 - cry0))
                    });
                }
            }
            else if (marks.Type == RegistrationMarkType.CornerL)
            {
                double armLen = Math.Max(2.0, marks.CornerLLengthMm);
                double baseHalfThick = Math.Max(0.4, marks.CornerLThicknessMm * 0.5);
                double halfThick = baseHalfThick + c;
                double cutHalfThick = baseHalfThick + MarkCutMinClearanceMm;

                // Corner order: 0=BL, 1=BR, 2=TR, 3=TL (matches PrintPdfExporter.DrawRegistrationMarks)
                double sx = (i == 1 || i == 2) ? -1.0 : 1.0;
                double sy = (i == 2 || i == 3) ? -1.0 : 1.0;

                double hx0 = sx > 0 ? cx - halfThick : cx - armLen - halfThick;
                double hx1 = sx > 0 ? cx + armLen + halfThick : cx + halfThick;
                var armH = new RectMm(hx0, cy - halfThick, hx1 - hx0, halfThick * 2.0);

                double vy0 = sy > 0 ? cy - halfThick : cy - armLen - halfThick;
                double vy1 = sy > 0 ? cy + armLen + halfThick : cy + halfThick;
                var armV = new RectMm(cx - halfThick, vy0, halfThick * 2.0, vy1 - vy0);

                double chx0 = sx > 0 ? cx - cutHalfThick : cx - armLen - cutHalfThick;
                double chx1 = sx > 0 ? cx + armLen + cutHalfThick : cx + cutHalfThick;
                var cutArmH = new RectMm(chx0, cy - cutHalfThick, chx1 - chx0, cutHalfThick * 2.0);

                double cvy0 = sy > 0 ? cy - cutHalfThick : cy - armLen - cutHalfThick;
                double cvy1 = sy > 0 ? cy + armLen + cutHalfThick : cy + cutHalfThick;
                var cutArmV = new RectMm(cx - cutHalfThick, cvy0, cutHalfThick * 2.0, cvy1 - cvy0);

                double bx0 = Math.Clamp(Math.Min(armH.X, armV.X), 0.0, printW);
                double by0 = Math.Clamp(Math.Min(armH.Y, armV.Y), 0.0, printH);
                double bx1 = Math.Clamp(Math.Max(armH.X + armH.W, armV.X + armV.W), 0.0, printW);
                double by1 = Math.Clamp(Math.Max(armH.Y + armH.H, armV.Y + armV.H), 0.0, printH);

                double cbx0 = Math.Clamp(Math.Min(cutArmH.X, cutArmV.X), 0.0, printW);
                double cby0 = Math.Clamp(Math.Min(cutArmH.Y, cutArmV.Y), 0.0, printH);
                double cbx1 = Math.Clamp(Math.Max(cutArmH.X + cutArmH.W, cutArmV.X + cutArmV.W), 0.0, printW);
                double cby1 = Math.Clamp(Math.Max(cutArmH.Y + cutArmH.H, cutArmV.Y + cutArmV.H), 0.0, printH);

                if ((bx1 - bx0 > 0.1 && by1 - by0 > 0.1) || (cbx1 - cbx0 > 0.1 && cby1 - cby0 > 0.1))
                {
                    shapes.Add(new MarkKeepOutShape
                    {
                        IsCircle = false,
                        CenterX = cx,
                        CenterY = cy,
                        Arm1 = armH,
                        Arm2 = armV,
                        CutArm1 = cutArmH,
                        CutArm2 = cutArmV,
                        Bounds = new RectMm(bx0, by0, Math.Max(0.0, bx1 - bx0), Math.Max(0.0, by1 - by0)),
                        CutBounds = new RectMm(cbx0, cby0, Math.Max(0.0, cbx1 - cbx0), Math.Max(0.0, cby1 - cby0))
                    });
                }
            }
            else // Cross
            {
                double baseHalfArm = Math.Max(1.0, marks.DiameterMm * 0.65);
                double baseHalfThick = Math.Max(0.5, marks.CornerLThicknessMm * 0.5);
                double halfArm = baseHalfArm + c;
                double halfThick = baseHalfThick + c;
                var armH = new RectMm(cx - halfArm, cy - halfThick, halfArm * 2.0, halfThick * 2.0);
                var armV = new RectMm(cx - halfThick, cy - halfArm, halfThick * 2.0, halfArm * 2.0);

                double cutHalfArm = baseHalfArm + MarkCutMinClearanceMm;
                double cutHalfThick = baseHalfThick + MarkCutMinClearanceMm;
                var cutArmH = new RectMm(cx - cutHalfArm, cy - cutHalfThick, cutHalfArm * 2.0, cutHalfThick * 2.0);
                var cutArmV = new RectMm(cx - cutHalfThick, cy - cutHalfArm, cutHalfThick * 2.0, cutHalfArm * 2.0);

                double bx0 = Math.Clamp(cx - halfArm, 0.0, printW);
                double by0 = Math.Clamp(cy - halfArm, 0.0, printH);
                double bx1 = Math.Clamp(cx + halfArm, 0.0, printW);
                double by1 = Math.Clamp(cy + halfArm, 0.0, printH);

                double cbx0 = Math.Clamp(cx - cutHalfArm, 0.0, printW);
                double cby0 = Math.Clamp(cy - cutHalfArm, 0.0, printH);
                double cbx1 = Math.Clamp(cx + cutHalfArm, 0.0, printW);
                double cby1 = Math.Clamp(cy + cutHalfArm, 0.0, printH);

                if ((bx1 - bx0 > 0.1 && by1 - by0 > 0.1) || (cbx1 - cbx0 > 0.1 && cby1 - cby0 > 0.1))
                {
                    shapes.Add(new MarkKeepOutShape
                    {
                        IsCircle = false,
                        CenterX = cx,
                        CenterY = cy,
                        Arm1 = armH,
                        Arm2 = armV,
                        CutArm1 = cutArmH,
                        CutArm2 = cutArmV,
                        Bounds = new RectMm(bx0, by0, Math.Max(0.0, bx1 - bx0), Math.Max(0.0, by1 - by0)),
                        CutBounds = new RectMm(cbx0, cby0, Math.Max(0.0, cbx1 - cbx0), Math.Max(0.0, cby1 - cby0))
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

        var cutBox = new RectMm(px, py, variant.BoxWidthMm, variant.BoxHeightMm);
        var reserveBox = new RectMm(px - MarkBleedReserveMm, py - MarkBleedReserveMm, variant.BoxWidthMm + 2.0 * MarkBleedReserveMm, variant.BoxHeightMm + 2.0 * MarkBleedReserveMm);
        var artBox = new RectMm(px - variant.BoxMinX, py - variant.BoxMinY, variant.RotArtWidthMm, variant.RotArtHeightMm);
        bool hasOpaqueMask = variant.Design.OpaquePixelMask is { Length: > 0 } &&
                             variant.Design.OpaquePixelMaskWidth > 0 &&
                             variant.Design.OpaquePixelMaskHeight > 0;

        for (int m = 0; m < markZones.Count; m++)
        {
            var mz = markZones[m];

            // 1. Cut contour must stay at least fixed 1.0 mm away from the physical mark ink
            if (RectsIntersect(cutBox, mz.CutBounds))
            {
                if (variant.NormPolyIndex != null)
                {
                    if (mz.IsCircle)
                    {
                        if (IndexedRingsIntersectCircle(variant.NormPolyIndex, px, py, mz.CenterX, mz.CenterY, mz.CutRadius))
                            return mz;
                    }
                    else
                    {
                        if (IndexedRingsIntersectRect(variant.NormPolyIndex, px, py, mz.CutArm1) ||
                            IndexedRingsIntersectRect(variant.NormPolyIndex, px, py, mz.CutArm2))
                            return mz;
                    }
                }
                else
                {
                    if (mz.IsCircle)
                    {
                        if (PolygonsIntersectCircle(variant.NormalizedPolygonsMm, px, py, mz.CenterX, mz.CenterY, mz.CutRadius))
                            return mz;
                    }
                    else
                    {
                        if (PolygonsIntersectRect(variant.NormalizedPolygonsMm, px, py, mz.CutArm1) ||
                            PolygonsIntersectRect(variant.NormalizedPolygonsMm, px, py, mz.CutArm2))
                            return mz;
                    }
                }
            }

            // 2. Highest priority: Registration mark ink keep-out zone (mark + ClearanceMm) must stay 100% ink-free,
            //    while preserving at least 0.5 mm bleed reserve around the cut contour.
            //    Outer artwork beyond (Cut + 0.5 mm) is NOT rejected here — it will be cleanly cropped at mz boundary!
            if (RectsIntersect(reserveBox, mz.Bounds) && RectsIntersect(artBox, mz.Bounds))
            {
                if (hasOpaqueMask)
                {
                    if (OpaquePixelsOverlapMark(variant, px, py, mz))
                        return mz;
                }
                else if (variant.MarkReservePolyIndex != null)
                {
                    // Pure geometric fallback (no raster pixel mask): protect (Cut + 0.5 mm) ∩ ArtBox against mark ink keep-out
                    if (mz.IsCircle)
                    {
                        if (IndexedRingsIntersectCircle(variant.MarkReservePolyIndex, px, py, mz.CenterX, mz.CenterY, mz.Radius))
                            return mz;
                    }
                    else
                    {
                        if (IndexedRingsIntersectRect(variant.MarkReservePolyIndex, px, py, mz.Arm1) ||
                            IndexedRingsIntersectRect(variant.MarkReservePolyIndex, px, py, mz.Arm2))
                            return mz;
                    }
                }
                else
                {
                    if (mz.IsCircle)
                    {
                        if (PolygonsIntersectCircle(variant.MarkReservePolygonsMm, px, py, mz.CenterX, mz.CenterY, mz.Radius))
                            return mz;
                    }
                    else
                    {
                        if (PolygonsIntersectRect(variant.MarkReservePolygonsMm, px, py, mz.Arm1) ||
                            PolygonsIntersectRect(variant.MarkReservePolygonsMm, px, py, mz.Arm2))
                            return mz;
                    }
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Samples only the intersection between the sticker's (Cut + 0.5 mm bleed reserve) ∩ rotated artwork rectangle
    /// and the mark ink keep-out shape against StickerDesign.OpaquePixelMask.
    /// Outer excess artwork beyond 0.5 mm from the cut contour is allowed to be cropped at the mark keep-out edge instead of omitting the sticker.
    /// </summary>
    private static bool OpaquePixelsOverlapMark(PreparedDesignVariant variant, double boxPlaceX, double boxPlaceY, MarkKeepOutShape mark)
    {
        double artOriginX = boxPlaceX - variant.BoxMinX;
        double artOriginY = boxPlaceY - variant.BoxMinY;

        var preMask = variant.MarkReserveOpaqueMask;
        if (preMask != null)
        {
            if (variant.MarkReserveMaxCx < variant.MarkReserveMinCx)
                return false;

            int rmW = variant.MarkReserveMaskW;
            int rmH = variant.MarkReserveMaskH;
            double cellW = variant.RotArtWidthMm / rmW;
            double cellH = variant.RotArtHeightMm / rmH;

            double ox0 = Math.Max(Math.Max(artOriginX, boxPlaceX - MarkBleedReserveMm), mark.Bounds.X);
            double oy0 = Math.Max(Math.Max(artOriginY, boxPlaceY - MarkBleedReserveMm), mark.Bounds.Y);
            double ox1 = Math.Min(Math.Min(artOriginX + variant.RotArtWidthMm, boxPlaceX + variant.BoxWidthMm + MarkBleedReserveMm), mark.Bounds.X + mark.Bounds.W);
            double oy1 = Math.Min(Math.Min(artOriginY + variant.RotArtHeightMm, boxPlaceY + variant.BoxHeightMm + MarkBleedReserveMm), mark.Bounds.Y + mark.Bounds.H);
            if (ox1 <= ox0 + 1e-6 || oy1 <= oy0 + 1e-6)
                return false;

            int cx0 = Math.Max(variant.MarkReserveMinCx, (int)Math.Floor((ox0 - artOriginX) / cellW));
            int cx1 = Math.Min(variant.MarkReserveMaxCx, (int)Math.Floor((ox1 - artOriginX) / cellW));
            int cy0 = Math.Max(variant.MarkReserveMinCy, (int)Math.Floor((oy0 - artOriginY) / cellH));
            int cy1 = Math.Min(variant.MarkReserveMaxCy, (int)Math.Floor((oy1 - artOriginY) / cellH));
            if (cx1 < cx0 || cy1 < cy0)
                return false;

            for (int cy = cy0; cy <= cy1; cy++)
            {
                double sy = artOriginY + (cy + 0.5) * cellH;
                int rowOff = cy * rmW;
                for (int cx = cx0; cx <= cx1; cx++)
                {
                    if (preMask[rowOff + cx] != 0 && mark.ContainsPoint(artOriginX + (cx + 0.5) * cellW, sy))
                        return true;
                }
            }

            return false;
        }

        var design = variant.Design;
        var mask = design.OpaquePixelMask;
        int maskW = design.OpaquePixelMaskWidth;
        int maskH = design.OpaquePixelMaskHeight;
        if (mask == null || maskW <= 0 || maskH <= 0 || mask.Length < maskW * maskH)
            return false;

        double artW = Math.Max(0.1, design.WidthMm);
        double artH = Math.Max(0.1, design.HeightMm);
        var (rotW, rotH) = NestedPlacement.GetRotatedBoxSize(artW, artH, variant.RotationDegrees);

        // Intersect rotated artwork rect, (Cut + 0.5 mm) reserve box, and mark outer bounds
        double fx0 = Math.Max(Math.Max(artOriginX, boxPlaceX - MarkBleedReserveMm), mark.Bounds.X);
        double fy0 = Math.Max(Math.Max(artOriginY, boxPlaceY - MarkBleedReserveMm), mark.Bounds.Y);
        double fx1 = Math.Min(Math.Min(artOriginX + rotW, boxPlaceX + variant.BoxWidthMm + MarkBleedReserveMm), mark.Bounds.X + mark.Bounds.W);
        double fy1 = Math.Min(Math.Min(artOriginY + rotH, boxPlaceY + variant.BoxHeightMm + MarkBleedReserveMm), mark.Bounds.Y + mark.Bounds.H);
        if (fx1 <= fx0 + 1e-6 || fy1 <= fy0 + 1e-6)
            return false;

        int deg = (((int)Math.Round(variant.RotationDegrees)) % 360 + 360) % 360;
        double stepX = Math.Clamp(rotW / Math.Max(1, deg is 90 or 270 ? maskH : maskW), 0.15, 0.5);
        double stepY = Math.Clamp(rotH / Math.Max(1, deg is 90 or 270 ? maskW : maskH), 0.15, 0.5);

        for (double sy = fy0 + stepY * 0.5; sy < fy1; sy += stepY)
        {
            for (double sx = fx0 + stepX * 0.5; sx < fx1; sx += stepX)
            {
                if (!mark.ContainsPoint(sx, sy))
                    continue;

                if (!PointInAnyPolygon(sx, sy, variant.MarkReservePolygonsMm, boxPlaceX, boxPlaceY))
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

    private static IndexedPolyRing[] BuildIndexedPolyRings(List<List<PointMm>> polys)
    {
        const int chunkEdges = 16;
        var rings = new List<IndexedPolyRing>(polys.Count);
        foreach (var poly in polys)
        {
            int n = poly.Count;
            if (n < 3) continue;

            var verts = new PointMm[n + 1];
            double rMinX = double.MaxValue, rMaxX = double.MinValue;
            double rMinY = double.MaxValue, rMaxY = double.MinValue;
            for (int i = 0; i < n; i++)
            {
                var p = poly[i];
                verts[i] = p;
                if (p.X < rMinX) rMinX = p.X;
                if (p.X > rMaxX) rMaxX = p.X;
                if (p.Y < rMinY) rMinY = p.Y;
                if (p.Y > rMaxY) rMaxY = p.Y;
            }
            verts[n] = poly[0];

            int chunkCount = (n + chunkEdges - 1) / chunkEdges;
            var chunks = new PolyEdgeChunk[chunkCount];
            for (int c = 0; c < chunkCount; c++)
            {
                int start = c * chunkEdges;
                int count = Math.Min(chunkEdges, n - start);
                double cMinX = double.MaxValue, cMaxX = double.MinValue;
                double cMinY = double.MaxValue, cMaxY = double.MinValue;
                for (int k = start; k <= start + count; k++)
                {
                    var p = verts[k];
                    if (p.X < cMinX) cMinX = p.X;
                    if (p.X > cMaxX) cMaxX = p.X;
                    if (p.Y < cMinY) cMinY = p.Y;
                    if (p.Y > cMaxY) cMaxY = p.Y;
                }
                chunks[c] = new PolyEdgeChunk(cMinX, cMaxX, cMinY, cMaxY, start, count);
            }

            rings.Add(new IndexedPolyRing
            {
                Vertices = verts,
                MinX = rMinX,
                MaxX = rMaxX,
                MinY = rMinY,
                MaxY = rMaxY,
                Chunks = chunks
            });
        }
        return rings.ToArray();
    }

    private static bool PointInIndexedRing(double lx, double ly, IndexedPolyRing ring)
    {
        if (lx < ring.MinX || lx > ring.MaxX || ly < ring.MinY || ly > ring.MaxY)
            return false;

        bool inside = false;
        var verts = ring.Vertices;
        var chunks = ring.Chunks;
        for (int c = 0; c < chunks.Length; c++)
        {
            var ch = chunks[c];
            if (ly < ch.MinY || ly > ch.MaxY || ch.MaxX < lx)
                continue;

            int end = ch.StartEdge + ch.EdgeCount;
            for (int i = ch.StartEdge; i < end; i++)
            {
                var a = verts[i];
                var b = verts[i + 1];
                if (((a.Y > ly) != (b.Y > ly)) &&
                    (lx < (b.X - a.X) * (ly - a.Y) / (b.Y - a.Y) + a.X))
                {
                    inside = !inside;
                }
            }
        }
        return inside;
    }

    private static bool IndexedRingsIntersectCircle(IndexedPolyRing[] rings, double offsetX, double offsetY, double cx, double cy, double radius)
    {
        double lx = cx - offsetX;
        double ly = cy - offsetY;
        double rSq = radius * radius;

        for (int ri = 0; ri < rings.Length; ri++)
        {
            var ring = rings[ri];
            if (lx < ring.MinX - radius || lx > ring.MaxX + radius ||
                ly < ring.MinY - radius || ly > ring.MaxY + radius)
                continue;

            if (PointInIndexedRing(lx, ly, ring))
                return true;

            var verts = ring.Vertices;
            var chunks = ring.Chunks;
            for (int c = 0; c < chunks.Length; c++)
            {
                var ch = chunks[c];
                if (lx < ch.MinX - radius || lx > ch.MaxX + radius ||
                    ly < ch.MinY - radius || ly > ch.MaxY + radius)
                    continue;

                int end = ch.StartEdge + ch.EdgeCount;
                for (int i = ch.StartEdge; i < end; i++)
                {
                    var a = verts[i];
                    var b = verts[i + 1];
                    if (PointToSegmentDistanceSquared(lx, ly, a.X, a.Y, b.X, b.Y) <= rSq)
                        return true;
                }
            }
        }

        return false;
    }

    private static bool IndexedRingsIntersectRect(IndexedPolyRing[] rings, double offsetX, double offsetY, RectMm r)
    {
        double rx0 = r.X - offsetX, ry0 = r.Y - offsetY;
        double rx1 = rx0 + r.W, ry1 = ry0 + r.H;

        for (int ri = 0; ri < rings.Length; ri++)
        {
            var ring = rings[ri];
            if (rx1 < ring.MinX || rx0 > ring.MaxX || ry1 < ring.MinY || ry0 > ring.MaxY)
                continue;

            var verts = ring.Vertices;
            var chunks = ring.Chunks;

            // 1. Any polygon vertex inside rect?
            for (int c = 0; c < chunks.Length; c++)
            {
                var ch = chunks[c];
                if (ch.MaxX < rx0 || ch.MinX > rx1 || ch.MaxY < ry0 || ch.MinY > ry1)
                    continue;

                int end = ch.StartEdge + ch.EdgeCount;
                for (int i = ch.StartEdge; i < end; i++)
                {
                    var v = verts[i];
                    if (v.X > rx0 + 1e-6 && v.X < rx1 - 1e-6 && v.Y > ry0 + 1e-6 && v.Y < ry1 - 1e-6)
                        return true;
                }
            }

            // 2. Any rect corner (or center) inside polygon?
            if (PointInIndexedRing(rx0, ry0, ring) ||
                PointInIndexedRing(rx1, ry0, ring) ||
                PointInIndexedRing(rx1, ry1, ring) ||
                PointInIndexedRing(rx0, ry1, ring) ||
                PointInIndexedRing((rx0 + rx1) * 0.5, (ry0 + ry1) * 0.5, ring))
                return true;

            // 3. Any polygon edge intersects any rect edge?
            for (int c = 0; c < chunks.Length; c++)
            {
                var ch = chunks[c];
                if (ch.MaxX < rx0 || ch.MinX > rx1 || ch.MaxY < ry0 || ch.MinY > ry1)
                    continue;

                int end = ch.StartEdge + ch.EdgeCount;
                for (int i = ch.StartEdge; i < end; i++)
                {
                    var a = verts[i];
                    var b = verts[i + 1];
                    if (SegmentIntersectsRect(a.X, a.Y, b.X, b.Y, rx0, ry0, rx1, ry1))
                        return true;
                }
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
        double spacingMm,
        int workerCount,
        CancellationToken cancellationToken)
    {
        var (bestPlacements, bestUsedArea) = BuildBestTrueShapeSingleSheet(
            designs, variantCache, printW, printH, offsetX, offsetY, markZones, gridCellMm, padCells, spacingMm, maxItems: 5000, workerCount, cancellationToken);

        return FinalizeResult(
            new List<(List<NestedPlacement>, double)> { (bestPlacements, bestUsedArea) },
            paper,
            marks,
            bestPlacements.Count,
            bestPlacements.Count == 0 ? 1 : 0,
            "Tiết kiệm giấy · Xếp đầy 1 tờ",
            markAvoidanceActive: markZones.Count > 0);
    }

    private sealed record ContinuousLatticeResult(
        List<NestedPlacement> Placements,
        List<(PreparedDesignVariant Variant, double Px, double Py)> PlacedCoords,
        double UsedArea,
        double LatticeExtentMm,
        bool IsCentered,
        bool IsSameOrientation,
        bool IsUpright0,
        bool IsTightNoRelaxation = true);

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
        double spacingMm,
        int maxItems,
        int workerCount,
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

        ContourShapeProfile? singleProfile = null;

        // Single-design 3-Tier Contour-First Architecture:
        // Step 0: Classify 1-sticker cut contour (BoxFill, Solidity, Symmetry180, Is90Distinct) -> prune futile rotations.
        // Tier 1: Coupled 2D (gap relaxation δ, stagger shift) lattice via 1D contact profile + dual-phase 4-mark avoidance.
        // Tier 2: Pairwise 0°+180° Super-Tile builder for asymmetric concave/waisted shapes (L-shapes, crescents, bottles).
        // Tier 3: Continuous staggered 90° orthogonal remainder strip (including holdback-1) + bitboard fallback.
        if (ordered.Count == 1)
        {
            var variants = variantCache[ordered[0].Id];
            var v0 = variants.FirstOrDefault(v => Math.Abs(v.RotationDegrees) < 0.5) ?? variants[0];
            var v180 = variants.FirstOrDefault(v => Math.Abs(v.RotationDegrees - 180.0) < 0.5);
            var v90 = variants.FirstOrDefault(v => Math.Abs(v.RotationDegrees - 90.0) < 0.5);
            var v270 = variants.FirstOrDefault(v => Math.Abs(v.RotationDegrees - 270.0) < 0.5);

            var profile = AnalyzeContourShapeProfile(v0, v90);
            singleProfile = profile;
            bool isSharpRect = profile.Group == ContourRoutingGroup.SharpRect;
            bool allow180 = !profile.Is180Symmetric && v180 != null;
            bool allow90 = profile.Is90Distinct && v90 != null;
            bool allow270 = allow90 && !profile.Is180Symmetric && v270 != null;
            PreparedDesignVariant? orthoFor0 = allow90 ? v90 : null;
            PreparedDesignVariant? orthoFor90 = allow90 ? v0 : null;
            bool needFreeformResidual = !v0.IsBasicPrimitive && !isSharpRect && !profile.Is180Symmetric;

            var jobs = new List<(bool IsSuperTile, Func<ContinuousLatticeResult> Run)>(16);
            var profileCache = new ConcurrentDictionary<(PolygonContactEnvelopes A, PolygonContactEnvelopes B, bool Vertical), ContactProfile1D>();

            // Tier 1 (Row-interlocked coupled 2D lattices)
            jobs.Add((false, () => RunInterlockedRowTilingContinuous(
                v0, v0, orthoFor0, printW, printH, offsetX, offsetY, markZones, spacingMm, maxItems,
                isUpright0: true, isSharpRect: isSharpRect, allowOrthoRemainder: allow90, profileCache)));

            if (allow180)
            {
                jobs.Add((false, () => RunInterlockedRowTilingContinuous(
                    v0, v180!, orthoFor0, printW, printH, offsetX, offsetY, markZones, spacingMm, maxItems,
                    isUpright0: true, isSharpRect: false, allowOrthoRemainder: allow90, profileCache)));
                jobs.Add((false, () => RunInterlockedRowTilingContinuous(
                    v180!, v0, orthoFor0, printW, printH, offsetX, offsetY, markZones, spacingMm, maxItems,
                    isUpright0: false, isSharpRect: false, allowOrthoRemainder: allow90, profileCache)));
            }

            if (allow90)
            {
                jobs.Add((false, () => RunInterlockedRowTilingContinuous(
                    v90!, v90!, orthoFor90, printW, printH, offsetX, offsetY, markZones, spacingMm, maxItems,
                    isUpright0: false, isSharpRect: isSharpRect, allowOrthoRemainder: true, profileCache)));

                if (allow270)
                {
                    jobs.Add((false, () => RunInterlockedRowTilingContinuous(
                        v90!, v270!, orthoFor90, printW, printH, offsetX, offsetY, markZones, spacingMm, maxItems,
                        isUpright0: false, isSharpRect: false, allowOrthoRemainder: true, profileCache)));
                    jobs.Add((false, () => RunInterlockedRowTilingContinuous(
                        v270!, v90!, orthoFor90, printW, printH, offsetX, offsetY, markZones, spacingMm, maxItems,
                        isUpright0: false, isSharpRect: false, allowOrthoRemainder: true, profileCache)));
                }
            }

            // Tier 1 (Column-interlocked coupled 2D lattices — skipped for SharpRect since Row tiling is identical)
            if (!isSharpRect)
            {
                jobs.Add((false, () => RunInterlockedColumnTilingContinuous(
                    v0, v0, orthoFor0, printW, printH, offsetX, offsetY, markZones, spacingMm, maxItems,
                    isUpright0: true, isSharpRect: false, allowOrthoRemainder: allow90, profileCache)));

                if (allow180)
                {
                    jobs.Add((false, () => RunInterlockedColumnTilingContinuous(
                        v0, v180!, orthoFor0, printW, printH, offsetX, offsetY, markZones, spacingMm, maxItems,
                        isUpright0: true, isSharpRect: false, allowOrthoRemainder: allow90, profileCache)));
                    jobs.Add((false, () => RunInterlockedColumnTilingContinuous(
                        v180!, v0, orthoFor0, printW, printH, offsetX, offsetY, markZones, spacingMm, maxItems,
                        isUpright0: false, isSharpRect: false, allowOrthoRemainder: allow90, profileCache)));
                }

                if (allow90)
                {
                    jobs.Add((false, () => RunInterlockedColumnTilingContinuous(
                        v90!, v90!, orthoFor90, printW, printH, offsetX, offsetY, markZones, spacingMm, maxItems,
                        isUpright0: false, isSharpRect: false, allowOrthoRemainder: true, profileCache)));

                    if (allow270)
                    {
                        jobs.Add((false, () => RunInterlockedColumnTilingContinuous(
                            v90!, v270!, orthoFor90, printW, printH, offsetX, offsetY, markZones, spacingMm, maxItems,
                            isUpright0: false, isSharpRect: false, allowOrthoRemainder: true, profileCache)));
                        jobs.Add((false, () => RunInterlockedColumnTilingContinuous(
                            v270!, v90!, orthoFor90, printW, printH, offsetX, offsetY, markZones, spacingMm, maxItems,
                            isUpright0: false, isSharpRect: false, allowOrthoRemainder: true, profileCache)));
                    }
                }
            }

            // Tier 2: Pairwise 0°+180° (and 90°+270°) Super-Tile for asymmetric contours
            if (allow180)
            {
                jobs.Add((true, () => RunPairwiseSuperTileNesting(
                    v0, v180!, orthoFor0, printW, printH, offsetX, offsetY, markZones, spacingMm, maxItems, isUpright0: true, profileCache)));
            }

            if (allow270)
            {
                jobs.Add((true, () => RunPairwiseSuperTileNesting(
                    v90!, v270!, orthoFor90, printW, printH, offsetX, offsetY, markZones, spacingMm, maxItems, isUpright0: false, profileCache)));
            }

            var jobResults = new ContinuousLatticeResult[jobs.Count];
            if (workerCount > 1 && jobs.Count > 1)
            {
                var pOpts = ComputeConcurrencyPolicy.CreateParallelOptions(workerCount, cancellationToken);
                Parallel.For(0, jobs.Count, pOpts, i =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    jobResults[i] = jobs[i].Run();
                });
            }
            else
            {
                for (int i = 0; i < jobs.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    jobResults[i] = jobs[i].Run();
                }
            }

            var allCandidates = new List<ContinuousLatticeResult>(jobs.Count);
            for (int i = 0; i < jobs.Count; i++)
            {
                if (jobs[i].IsSuperTile && jobResults[i].Placements.Count == 0)
                    continue;
                allCandidates.Add(jobResults[i]);
            }

            // Selection priority (user-approved):
            // 1) Highest mark-safe sticker count
            // 2) Tight equidistant (δ == 0) preferred on count ties
            // 3) Same orientation preferred over flipped 0°+180°
            // 4) Upright 0° preferred over 90°/180°
            // 5) Centered & most compact lattice extent
            var bestContinuous = allCandidates
                .OrderByDescending(c => c.Placements.Count)
                .ThenByDescending(c => c.IsTightNoRelaxation ? 1 : 0)
                .ThenByDescending(c => c.IsSameOrientation ? 1 : 0)
                .ThenByDescending(c => c.IsUpright0 ? 1 : 0)
                .ThenByDescending(c => c.IsCentered ? 1 : 0)
                .ThenBy(c => c.LatticeExtentMm)
                .First();

            double bestContArea = bestContinuous.UsedArea;
            if (needFreeformResidual && bestContinuous.Placements.Count < maxItems)
            {
                var board = BuildStampedBoardFromContinuous(bestContinuous.PlacedCoords, gridW, gridH, padCells, gridCellMm);
                FillResidualBitboard(board, variants, gridW, gridH, printW, printH, offsetX, offsetY, markZones, gridCellMm,
                    bestContinuous.Placements, ref bestContArea, maxItems, budgetMs: 120, cancellationToken);
            }

            ConsiderCandidate(bestContinuous.Placements, bestContArea);
        }

        // Tier 3 Multi-Design & Asymmetric Concave Bitboard Fallback:
        // Runs always for multi-design; for single-design only when asymmetric, concave (Solidity < 0.96),
        // small/medium sheet (<= 160), AND continuous fill left spare capacity or low count where greedy can still win.
        bool singleNeedsGreedyRescue = false;
        if (ordered.Count == 1 &&
            singleProfile.HasValue &&
            !singleProfile.Value.Is180Symmetric &&
            singleProfile.Value.Solidity < 0.96 &&
            !variantCache[ordered[0].Id][0].IsBasicPrimitive &&
            estimatedMaxItems <= 160)
        {
            var v0 = variantCache[ordered[0].Id][0];
            double v0SpacingArea = Math.Max(v0.PolygonAreaMm2, v0.SpacingPolygonAreaMm2);
            double contSpacingFill = bestPlacements.Count * v0SpacingArea / Math.Max(1.0, printW * printH);
            singleNeedsGreedyRescue = bestPlacements.Count <= 35 || contSpacingFill < 0.74;
        }
        bool allowGreedyBitboard = ordered.Count > 1 || singleNeedsGreedyRescue;
        if (allowGreedyBitboard)
        {
            int beatTargetCount = ordered.Count == 1 ? bestPlacements.Count : 0;
            cancellationToken.ThrowIfCancellationRequested();
            (List<NestedPlacement> Placements, double UsedArea) blRes = (new List<NestedPlacement>(), 0.0);
            (List<NestedPlacement> Placements, double UsedArea) lbRes = (new List<NestedPlacement>(), 0.0);

            if (workerCount > 1)
            {
                int perDirParallelism = workerCount >= 4 ? Math.Max(1, workerCount / 2) : 1;
                Parallel.Invoke(
                    ComputeConcurrencyPolicy.CreateParallelOptions(2, cancellationToken),
                    () => blRes = RunGreedyBitboardFill(
                        ordered, variantCache, gridW, gridH, padCells, printW, printH, offsetX, offsetY, markZones, gridCellMm,
                        leftFirst: false, maxItems, budgetMs: 250, cancellationToken, beatTargetCount, spacingMm, perDirParallelism),
                    () => lbRes = RunGreedyBitboardFill(
                        ordered, variantCache, gridW, gridH, padCells, printW, printH, offsetX, offsetY, markZones, gridCellMm,
                        leftFirst: true, maxItems, budgetMs: 250, cancellationToken, beatTargetCount, spacingMm, perDirParallelism));
            }
            else
            {
                blRes = RunGreedyBitboardFill(
                    ordered, variantCache, gridW, gridH, padCells, printW, printH, offsetX, offsetY, markZones, gridCellMm,
                    leftFirst: false, maxItems, budgetMs: 250, cancellationToken, beatTargetCount, spacingMm, variantParallelism: 1);
                cancellationToken.ThrowIfCancellationRequested();
                lbRes = RunGreedyBitboardFill(
                    ordered, variantCache, gridW, gridH, padCells, printW, printH, offsetX, offsetY, markZones, gridCellMm,
                    leftFirst: true, maxItems, budgetMs: 250, cancellationToken, beatTargetCount, spacingMm, variantParallelism: 1);
            }

            ConsiderCandidate(blRes.Placements, blRes.UsedArea);
            ConsiderCandidate(lbRes.Placements, lbRes.UsedArea);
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
        CancellationToken cancellationToken,
        int beatTargetCount = 0,
        double spacingMm = 0.0,
        int variantParallelism = 1)
    {
        var board = CreateInitialBitboard(gridW, gridH, padCells);
        var coords = new List<(PreparedDesignVariant Variant, double Px, double Py)>();
        double usedArea = 0;
        var sw = Stopwatch.StartNew();

        // Monotonic scan cursor per design & variant: eliminates O(N * W * H) rescanning!
        var cursors = ordered.ToDictionary(d => d.Id, d => new int[variantCache[d.Id].Count]);
        double singleSpacingArea = beatTargetCount > 0 && ordered.Count == 1
            ? Math.Max(1e-3, Math.Max(variantCache[ordered[0].Id][0].PolygonAreaMm2, variantCache[ordered[0].Id][0].SpacingPolygonAreaMm2))
            : 0.0;

        bool placedAny = true;
        while (placedAny && coords.Count < maxItems)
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
                    minStarts, cancellationToken, out var bestVar, out int bestGx, out int bestGy, variantParallelism))
                {
                    StampBitMask(board, bestVar.BitMaskRows!, bestGx, bestGy);
                    coords.Add((bestVar, bestGx * gridCellMm + offsetX, bestGy * gridCellMm + offsetY));
                    usedArea += bestVar.PolygonAreaMm2;
                    placedAny = true;
                    if (coords.Count >= maxItems)
                        break;

                    if (singleSpacingArea > 0)
                    {
                        int minCursor = int.MaxValue;
                        for (int ci = 0; ci < minStarts.Length; ci++)
                        {
                            if (minStarts[ci] < minCursor)
                                minCursor = minStarts[ci];
                        }
                        if (minCursor == int.MaxValue)
                            return (new List<NestedPlacement>(), 0.0);

                        double remCoord = Math.Max(0.0, minCursor * gridCellMm);
                        double remArea = leftFirst
                            ? Math.Max(0.0, printW - remCoord + spacingMm) * (printH + spacingMm)
                            : (printW + spacingMm) * Math.Max(0.0, printH - remCoord + spacingMm);
                        int upperBound = coords.Count + (int)Math.Floor(remArea / singleSpacingArea) + 2;
                        if (upperBound <= beatTargetCount)
                            return (new List<NestedPlacement>(), 0.0);
                    }
                }
            }
        }

        if (beatTargetCount > 0 && coords.Count < beatTargetCount)
            return (new List<NestedPlacement>(), 0.0);

        var placements = new List<NestedPlacement>(coords.Count);
        for (int i = 0; i < coords.Count; i++)
        {
            var (v, px, py) = coords[i];
            placements.Add(CreatePlacement(v, px, py));
        }

        return (placements, usedArea);
    }

    /// <summary>
    /// Tier 1 Row-Interlocked Coupled 2D Lattice + Tier 3 Orthogonal 90° Continuous Remainder Sub-Lattice:
    /// Simultaneously optimizes (column pitch relaxation δx, row stagger shiftX) and evaluates both even/odd
    /// stagger phases against the 4 corner marks, then tests appending a staggered 90° strip on the right/top margin
    /// (including holding back 1 main column/row if total placed count increases by >= 1).
    /// </summary>
    private static ContinuousLatticeResult RunInterlockedRowTilingContinuous(
        PreparedDesignVariant varA,
        PreparedDesignVariant varB,
        PreparedDesignVariant? orthoResidualVar,
        double printW,
        double printH,
        double offsetX,
        double offsetY,
        List<MarkKeepOutShape> markZones,
        double spacingMm,
        int maxItems,
        bool isUpright0,
        bool isSharpRect,
        bool allowOrthoRemainder,
        ConcurrentDictionary<(PolygonContactEnvelopes A, PolygonContactEnvelopes B, bool Vertical), ContactProfile1D>? profileCache = null)
    {
        bool sameOrient = Math.Abs(varA.RotationDegrees - varB.RotationDegrees) < 0.5;
        if (printW - varA.BoxWidthMm < -1e-6 || printH - varA.BoxHeightMm < -1e-6)
        {
            return new ContinuousLatticeResult(
                new List<NestedPlacement>(), new List<(PreparedDesignVariant, double, double)>(),
                0, double.MaxValue, true, sameOrient, isUpright0, true);
        }

        var spec = FindBestCoupledRowLattice(varA, varB, printW, printH, markZones, spacingMm, maxItems, isSharpRect, profileCache);
        var best = MaterializeRowLattice(
            varA, varB, spec.StepX, spec.ShiftXB, spec.StepYAB, spec.StepYBA,
            spec.StartRowB, spec.CenterLattice, maxColsOverride: 0, maxRowsOverride: 0,
            printW, printH, offsetX, offsetY, markZones, maxItems);

        var winner = new ContinuousLatticeResult(
            best.Placements, best.Coords, best.UsedArea,
            best.MaxEndX + best.MaxEndY, spec.CenterLattice, sameOrient, isUpright0, spec.IsTightNoRelaxation);

        if (allowOrthoRemainder && orthoResidualVar != null && winner.Placements.Count < maxItems)
        {
            var mixed = TryAugmentRowLatticeWithOrthoStrip(
                varA, varB, orthoResidualVar, spec, winner.Placements.Count,
                printW, printH, offsetX, offsetY, markZones, spacingMm, maxItems, isUpright0, isSharpRect, profileCache);
            if (mixed != null && mixed.Placements.Count > winner.Placements.Count)
                winner = mixed;
        }

        return winner;
    }

    /// <summary>
    /// Tier 1 Column-Interlocked Coupled 2D Lattice + Tier 3 Orthogonal 90° Continuous Remainder Sub-Lattice:
    /// Exact vertical dual of <see cref="RunInterlockedRowTilingContinuous"/>.
    /// </summary>
    private static ContinuousLatticeResult RunInterlockedColumnTilingContinuous(
        PreparedDesignVariant varA,
        PreparedDesignVariant varB,
        PreparedDesignVariant? orthoResidualVar,
        double printW,
        double printH,
        double offsetX,
        double offsetY,
        List<MarkKeepOutShape> markZones,
        double spacingMm,
        int maxItems,
        bool isUpright0,
        bool isSharpRect,
        bool allowOrthoRemainder,
        ConcurrentDictionary<(PolygonContactEnvelopes A, PolygonContactEnvelopes B, bool Vertical), ContactProfile1D>? profileCache = null)
    {
        bool sameOrient = Math.Abs(varA.RotationDegrees - varB.RotationDegrees) < 0.5;
        if (printW - varA.BoxWidthMm < -1e-6 || printH - varA.BoxHeightMm < -1e-6)
        {
            return new ContinuousLatticeResult(
                new List<NestedPlacement>(), new List<(PreparedDesignVariant, double, double)>(),
                0, double.MaxValue, true, sameOrient, isUpright0, true);
        }

        var spec = FindBestCoupledColumnLattice(varA, varB, printW, printH, markZones, spacingMm, maxItems, isSharpRect, profileCache);
        var best = MaterializeColumnLattice(
            varA, varB, spec.StepY, spec.ShiftYB, spec.StepXAB, spec.StepXBA,
            spec.StartColB, spec.CenterLattice, maxColsOverride: 0, maxRowsOverride: 0,
            printW, printH, offsetX, offsetY, markZones, maxItems);

        var winner = new ContinuousLatticeResult(
            best.Placements, best.Coords, best.UsedArea,
            best.MaxEndX + best.MaxEndY, spec.CenterLattice, sameOrient, isUpright0, spec.IsTightNoRelaxation);

        if (allowOrthoRemainder && orthoResidualVar != null && winner.Placements.Count < maxItems)
        {
            var mixed = TryAugmentColumnLatticeWithOrthoStrip(
                varA, varB, orthoResidualVar, spec, winner.Placements.Count,
                printW, printH, offsetX, offsetY, markZones, spacingMm, maxItems, isUpright0, isSharpRect, profileCache);
            if (mixed != null && mixed.Placements.Count > winner.Placements.Count)
                winner = mixed;
        }

        return winner;
    }

    private static ulong[][] BuildStampedBoardFromContinuous(
        List<(PreparedDesignVariant Variant, double Px, double Py)> coords,
        int gridW,
        int gridH,
        int padCells,
        double cellMm)
    {
        var board = CreateInitialBitboard(gridW, gridH, padCells);
        foreach (var (v, px, py) in coords)
        {
            if (v.BitMaskRows == null)
                continue;
            int gx0 = Math.Clamp((int)Math.Floor(px / cellMm), 0, gridW);
            int gx1 = Math.Clamp((int)Math.Ceiling(px / cellMm), 0, gridW);
            int gy0 = Math.Clamp((int)Math.Floor(py / cellMm), 0, gridH);
            int gy1 = Math.Clamp((int)Math.Ceiling(py / cellMm), 0, gridH);
            StampBitMask(board, v.BitMaskRows, gx0, gy0);
            if (gx1 != gx0 || gy1 != gy0)
                StampBitMask(board, v.BitMaskRows, gx1, gy1);
        }
        return board;
    }

    private static void CenterAllSheetsInPrintArea(
        NestingResult result,
        Dictionary<Guid, List<PreparedDesignVariant>> variantCache,
        double printW,
        double printH,
        double offsetX,
        double offsetY,
        List<MarkKeepOutShape> markZones,
        int workerCount = 1,
        CancellationToken cancellationToken = default)
    {
        if (workerCount > 1 && result.Sheets.Count > 1)
        {
            var pOpts = ComputeConcurrencyPolicy.CreateParallelOptions(workerCount, cancellationToken);
            Parallel.For(0, result.Sheets.Count, pOpts, s =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var sheet = result.Sheets[s];
                if (sheet.Placements.Count == 0)
                    return;

                var centered = CenterPlacementsInPrintArea(
                    sheet.Placements, variantCache, printW, printH, offsetX, offsetY, markZones);

                if (!ReferenceEquals(centered, sheet.Placements))
                {
                    sheet.Placements.Clear();
                    sheet.Placements.AddRange(centered);
                }
            });
            return;
        }

        foreach (var sheet in result.Sheets)
        {
            cancellationToken.ThrowIfCancellationRequested();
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
                double mx = bx + dx;
                double my = by + dy;
                if (AnyMarkOverlapsY(v, my, markZones) &&
                    AnyMarkOverlapsX(v, mx, markZones) &&
                    OverlapsMarkZones(v, mx, my, markZones))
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
        double minPolyArea = double.MaxValue;
        for (int vi = 0; vi < allVariants.Count; vi++)
        {
            if (allVariants[vi].BitMaskRows != null && allVariants[vi].PolygonAreaMm2 > 0 && allVariants[vi].PolygonAreaMm2 < minPolyArea)
                minPolyArea = allVariants[vi].PolygonAreaMm2;
        }

        if (minPolyArea < double.MaxValue)
        {
            int minCutCells = (int)Math.Floor((minPolyArea / (cellMm * cellMm)) * 0.8);
            int padCells = Math.Max(0, (board.Length - gridH - 4) / 2);
            int freeCells = CountFreeInteriorBitboardCells(board, gridW, gridH, padCells);
            if (freeCells < minCutCells)
                return;
        }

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

    private static int CountFreeInteriorBitboardCells(ulong[][] board, int gridW, int gridH, int padCells)
    {
        int startBit = padCells;
        int endBitExcl = padCells + gridW;
        int wFirst = startBit >> 6;
        int wLast = (endBitExcl - 1) >> 6;
        ulong firstMask = ulong.MaxValue << (startBit & 63);
        int endRem = endBitExcl & 63;
        ulong lastMask = endRem == 0 ? ulong.MaxValue : (1UL << endRem) - 1UL;

        int setCount = 0;
        for (int gy = 0; gy < gridH; gy++)
        {
            ulong[] row = board[gy + padCells];
            if (wFirst == wLast)
            {
                setCount += BitOperations.PopCount(row[wFirst] & firstMask & lastMask);
            }
            else
            {
                setCount += BitOperations.PopCount(row[wFirst] & firstMask);
                for (int w = wFirst + 1; w < wLast; w++)
                    setCount += BitOperations.PopCount(row[w]);
                setCount += BitOperations.PopCount(row[wLast] & lastMask);
            }
        }
        return Math.Max(0, gridW * gridH - setCount);
    }

    // ==================== 3-TIER CONTOUR-FIRST NESTING ARCHITECTURE ====================

    private enum ContourRoutingGroup
    {
        SharpRect,
        Symmetric180,
        Asymmetric
    }

    private readonly record struct ContourShapeProfile(
        double BoxFillRatio,
        double Solidity,
        bool Is180Symmetric,
        bool Is90Distinct,
        ContourRoutingGroup Group);

    /// <summary>
    /// Step 0: Classifies a single sticker's cut contour (&lt; 0.05 ms) to prune redundant rotations
    /// (e.g. 180°/270° on centrally symmetric shapes like circles, hexagons, dumbbells) and route
    /// directly to the matching nesting tier.
    /// </summary>
    private static ContourShapeProfile AnalyzeContourShapeProfile(PreparedDesignVariant v0, PreparedDesignVariant? v90)
    {
        double boxArea = Math.Max(1e-6, v0.BoxWidthMm * v0.BoxHeightMm);
        double boxFill = Math.Clamp(v0.PolygonAreaMm2 / boxArea, 0.0, 1.0);

        if (boxFill >= 0.985)
        {
            bool rect90Distinct = Math.Abs(v0.BoxWidthMm - v0.BoxHeightMm) / Math.Max(1e-6, Math.Max(v0.BoxWidthMm, v0.BoxHeightMm)) >= 0.04;
            return new ContourShapeProfile(boxFill, 1.0, Is180Symmetric: true, Is90Distinct: rect90Distinct, ContourRoutingGroup.SharpRect);
        }

        var hullPolys = v0.NormalizedPolygonsMm;
        int totalVerts = 0;
        for (int i = 0; i < hullPolys.Count; i++)
            totalVerts += hullPolys[i].Count;

        var simPolys = hullPolys;
        if (totalVerts >= ProxyVertexThreshold)
        {
            var simplified = new List<List<PointMm>>(hullPolys.Count);
            for (int i = 0; i < hullPolys.Count; i++)
                simplified.Add(SimplifyClosedPolygonMm(hullPolys[i], epsilonMm: 0.05, minVertices: 8));
            simPolys = simplified;
        }

        var allPts = new List<PointMm>();
        foreach (var poly in simPolys)
            allPts.AddRange(poly);

        double hullArea = allPts.Count >= 3 ? Math.Abs(PolygonAreaMm2(ComputeConvexHullMm(allPts))) : boxArea;
        double solidity = hullArea > 1e-6 ? Math.Clamp(v0.PolygonAreaMm2 / hullArea, 0.0, 1.0) : 1.0;

        // 180° rotational symmetry around tight cut-contour box center
        var rot180Polys = new List<List<PointMm>>(simPolys.Count);
        foreach (var poly in simPolys)
        {
            var rp = new List<PointMm>(poly.Count);
            foreach (var p in poly)
                rp.Add(new PointMm(v0.BoxWidthMm - p.X, v0.BoxHeightMm - p.Y));
            rot180Polys.Add(rp);
        }
        double sym180Ratio = ComputeClipperPolygonOverlapRatio(simPolys, rot180Polys);
        bool is180Sym = sym180Ratio >= 0.975;

        double aspectDiff = Math.Abs(v0.BoxWidthMm - v0.BoxHeightMm) / Math.Max(1e-6, Math.Max(v0.BoxWidthMm, v0.BoxHeightMm));
        bool is90Distinct = aspectDiff >= 0.04;
        if (!is90Distinct && v90 != null)
        {
            var sim90 = totalVerts >= ProxyVertexThreshold
                ? v90.NormalizedPolygonsMm.Select(r => SimplifyClosedPolygonMm(r, epsilonMm: 0.05, minVertices: 8)).ToList()
                : v90.NormalizedPolygonsMm;
            double sym90Ratio = ComputeClipperPolygonOverlapRatio(simPolys, sim90);
            is90Distinct = sym90Ratio < 0.975;
        }

        var group = is180Sym ? ContourRoutingGroup.Symmetric180 : ContourRoutingGroup.Asymmetric;
        return new ContourShapeProfile(boxFill, solidity, is180Sym, is90Distinct, group);
    }

    private static List<PointMm> ComputeConvexHullMm(List<PointMm> pts)
    {
        if (pts.Count <= 3)
            return new List<PointMm>(pts);

        var sorted = pts.OrderBy(p => p.X).ThenBy(p => p.Y).ToList();
        var hull = new List<PointMm>(sorted.Count);

        static double Cross(PointMm o, PointMm a, PointMm b)
            => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);

        foreach (var p in sorted)
        {
            while (hull.Count >= 2 && Cross(hull[^2], hull[^1], p) <= 0)
                hull.RemoveAt(hull.Count - 1);
            hull.Add(p);
        }

        int lowerCount = hull.Count;
        for (int i = sorted.Count - 2; i >= 0; i--)
        {
            var p = sorted[i];
            while (hull.Count > lowerCount && Cross(hull[^2], hull[^1], p) <= 0)
                hull.RemoveAt(hull.Count - 1);
            hull.Add(p);
        }

        if (hull.Count > 1)
            hull.RemoveAt(hull.Count - 1);
        return hull;
    }

    private static double ComputeClipperPolygonOverlapRatio(
        IReadOnlyList<List<PointMm>> polysA,
        IReadOnlyList<List<PointMm>> polysB)
    {
        static Paths64 ToCcwPaths(IReadOnlyList<List<PointMm>> polys)
        {
            var paths = new Paths64(polys.Count);
            foreach (var poly in polys)
            {
                if (poly.Count < 3) continue;
                var p64 = new Path64(poly.Count);
                foreach (var pt in poly)
                    p64.Add(new Point64((long)Math.Round(pt.X * ClipperScale), (long)Math.Round(pt.Y * ClipperScale)));
                if (Clipper.Area(p64) < 0)
                    p64.Reverse();
                paths.Add(p64);
            }
            return Clipper.Union(paths, FillRule.Positive);
        }

        var unionA = ToCcwPaths(polysA);
        if (unionA.Count == 0) return 0.0;
        double areaA = 0;
        foreach (var p in unionA) areaA += Math.Abs(Clipper.Area(p));
        if (areaA <= 1e-3) return 0.0;

        var unionB = ToCcwPaths(polysB);
        if (unionB.Count == 0) return 0.0;

        var inter = Clipper.Intersect(unionA, unionB, FillRule.Positive);
        double interArea = 0;
        foreach (var p in inter) interArea += Math.Abs(Clipper.Area(p));
        return Math.Clamp(interArea / areaA, 0.0, 1.0);
    }

    /// <summary>
    /// Fast 1D discretized contact profile (0.25 mm resolution, ~0.25 ms build, O(1) query)
    /// used to scan thousands of coupled (gap relaxation δ, stagger shift) pairs before exact piecewise-linear polish.
    /// </summary>
    private sealed class ContactProfile1D
    {
        private readonly double _res;
        private readonly double _bMinMinusAMin;
        private readonly int _kMin;
        private readonly double[] _values;

        public double MinU { get; }
        public double MaxU { get; }

        public ContactProfile1D(double res, double bMinMinusAMin, int kMin, double[] values, double minU, double maxU)
        {
            _res = res;
            _bMinMinusAMin = bMinMinusAMin;
            _kMin = kMin;
            _values = values;
            MinU = minU;
            MaxU = maxU;
        }

        public double Query(double u)
        {
            if (_values.Length == 0 || u < MinU - _res || u > MaxU + _res)
                return 0.0;

            double kf = (u + _bMinMinusAMin) / _res;
            int idx0 = (int)Math.Floor(kf) - _kMin;
            int idx1 = idx0 + 1;
            double v0 = (uint)idx0 < (uint)_values.Length ? _values[idx0] : 0.0;
            double v1 = (uint)idx1 < (uint)_values.Length ? _values[idx1] : 0.0;
            return v0 >= v1 ? v0 : v1;
        }
    }

    private static ContactProfile1D GetOrBuildContactProfile(
        ConcurrentDictionary<(PolygonContactEnvelopes A, PolygonContactEnvelopes B, bool Vertical), ContactProfile1D>? cache,
        PolygonContactEnvelopes a,
        PolygonContactEnvelopes b,
        bool vertical,
        double res = 0.25)
    {
        if (cache == null)
            return vertical
                ? BuildVerticalContactProfile1DFromEnvelopes(a, b, res)
                : BuildHorizontalContactProfile1DFromEnvelopes(a, b, res);

        return cache.GetOrAdd((a, b, vertical), static (key, r) =>
            key.Vertical
                ? BuildVerticalContactProfile1DFromEnvelopes(key.A, key.B, r)
                : BuildHorizontalContactProfile1DFromEnvelopes(key.A, key.B, r), res);
    }

    private static ContactProfile1D BuildVerticalContactProfile1D(
        IReadOnlyList<List<PointMm>> bottomPolys,
        IReadOnlyList<List<PointMm>> topPolys,
        double res = 0.25)
        => BuildVerticalContactProfile1DFromEnvelopes(
            BuildPolygonContactEnvelopes(bottomPolys),
            BuildPolygonContactEnvelopes(topPolys),
            res);

    private static ContactProfile1D BuildHorizontalContactProfile1D(
        IReadOnlyList<List<PointMm>> leftPolys,
        IReadOnlyList<List<PointMm>> rightPolys,
        double res = 0.25)
        => BuildHorizontalContactProfile1DFromEnvelopes(
            BuildPolygonContactEnvelopes(leftPolys),
            BuildPolygonContactEnvelopes(rightPolys),
            res);

    private static ContactProfile1D BuildVerticalContactProfile1DFromEnvelopes(
        PolygonContactEnvelopes bottom,
        PolygonContactEnvelopes top,
        double res = 0.25)
    {
        var upperSegs = bottom.UpperX;
        var lowerSegs = top.LowerX;
        double aMinX = bottom.MinX, aMaxX = bottom.MaxX;
        double bMinX = top.MinX, bMaxX = top.MaxX;
        if (upperSegs.Length == 0 || lowerSegs.Length == 0 || aMinX >= aMaxX || bMinX >= bMaxX)
            return new ContactProfile1D(res, 0, 0, Array.Empty<double>(), 0, 0);

        int nA = Math.Max(1, (int)Math.Ceiling((aMaxX - aMinX) / res));
        int nB = Math.Max(1, (int)Math.Ceiling((bMaxX - bMinX) / res));
        var upperA = new double[nA];
        var lowerB = new double[nB];
        Array.Fill(upperA, double.NegativeInfinity);
        Array.Fill(lowerB, double.PositiveInfinity);

        for (int i = 0; i < upperSegs.Length; i++)
        {
            var seg = upperSegs[i];
            int b0 = Math.Clamp((int)Math.Floor((seg.A0 - aMinX) / res), 0, nA - 1);
            int b1 = Math.Clamp((int)Math.Floor((seg.A1 - aMinX) / res), 0, nA - 1);
            for (int b = b0; b <= b1; b++)
            {
                double s0 = Math.Max(seg.A0, aMinX + b * res);
                double s1 = Math.Min(seg.A1, aMinX + (b + 1) * res);
                double y0 = seg.V0 + (s0 - seg.A0) * seg.Slope;
                double y1 = seg.V0 + (s1 - seg.A0) * seg.Slope;
                double yMax = y0 >= y1 ? y0 : y1;
                if (yMax > upperA[b]) upperA[b] = yMax;
            }
        }

        for (int i = 0; i < lowerSegs.Length; i++)
        {
            var seg = lowerSegs[i];
            int b0 = Math.Clamp((int)Math.Floor((seg.A0 - bMinX) / res), 0, nB - 1);
            int b1 = Math.Clamp((int)Math.Floor((seg.A1 - bMinX) / res), 0, nB - 1);
            for (int b = b0; b <= b1; b++)
            {
                double s0 = Math.Max(seg.A0, bMinX + b * res);
                double s1 = Math.Min(seg.A1, bMinX + (b + 1) * res);
                double y0 = seg.V0 + (s0 - seg.A0) * seg.Slope;
                double y1 = seg.V0 + (s1 - seg.A0) * seg.Slope;
                double yMin = y0 <= y1 ? y0 : y1;
                if (yMin < lowerB[b]) lowerB[b] = yMin;
            }
        }

        int kMin = -(nB - 1);
        int kMax = nA - 1;
        var profile = new double[kMax - kMin + 1];

        for (int k = kMin; k <= kMax; k++)
        {
            int jStart = Math.Max(0, -k);
            int jEnd = Math.Min(nB - 1, nA - 1 - k);
            double best = 0.0;
            for (int j = jStart; j <= jEnd; j++)
            {
                double u = upperA[j + k];
                double l = lowerB[j];
                if (!double.IsNegativeInfinity(u) && !double.IsPositiveInfinity(l))
                {
                    double dy = u - l;
                    if (dy > best) best = dy;
                }
            }
            profile[k - kMin] = best;
        }

        return new ContactProfile1D(res, bMinX - aMinX, kMin, profile, aMinX - bMaxX, aMaxX - bMinX);
    }

    private static ContactProfile1D BuildHorizontalContactProfile1DFromEnvelopes(
        PolygonContactEnvelopes left,
        PolygonContactEnvelopes right,
        double res = 0.25)
    {
        var rightSegs = left.RightY;
        var leftSegs = right.LeftY;
        double aMinY = left.MinY, aMaxY = left.MaxY;
        double bMinY = right.MinY, bMaxY = right.MaxY;
        if (rightSegs.Length == 0 || leftSegs.Length == 0 || aMinY >= aMaxY || bMinY >= bMaxY)
            return new ContactProfile1D(res, 0, 0, Array.Empty<double>(), 0, 0);

        int nA = Math.Max(1, (int)Math.Ceiling((aMaxY - aMinY) / res));
        int nB = Math.Max(1, (int)Math.Ceiling((bMaxY - bMinY) / res));
        var rightA = new double[nA];
        var leftB = new double[nB];
        Array.Fill(rightA, double.NegativeInfinity);
        Array.Fill(leftB, double.PositiveInfinity);

        for (int i = 0; i < rightSegs.Length; i++)
        {
            var seg = rightSegs[i];
            int b0 = Math.Clamp((int)Math.Floor((seg.A0 - aMinY) / res), 0, nA - 1);
            int b1 = Math.Clamp((int)Math.Floor((seg.A1 - aMinY) / res), 0, nA - 1);
            for (int b = b0; b <= b1; b++)
            {
                double s0 = Math.Max(seg.A0, aMinY + b * res);
                double s1 = Math.Min(seg.A1, aMinY + (b + 1) * res);
                double x0 = seg.V0 + (s0 - seg.A0) * seg.Slope;
                double x1 = seg.V0 + (s1 - seg.A0) * seg.Slope;
                double xMax = x0 >= x1 ? x0 : x1;
                if (xMax > rightA[b]) rightA[b] = xMax;
            }
        }

        for (int i = 0; i < leftSegs.Length; i++)
        {
            var seg = leftSegs[i];
            int b0 = Math.Clamp((int)Math.Floor((seg.A0 - bMinY) / res), 0, nB - 1);
            int b1 = Math.Clamp((int)Math.Floor((seg.A1 - bMinY) / res), 0, nB - 1);
            for (int b = b0; b <= b1; b++)
            {
                double s0 = Math.Max(seg.A0, bMinY + b * res);
                double s1 = Math.Min(seg.A1, bMinY + (b + 1) * res);
                double x0 = seg.V0 + (s0 - seg.A0) * seg.Slope;
                double x1 = seg.V0 + (s1 - seg.A0) * seg.Slope;
                double xMin = x0 <= x1 ? x0 : x1;
                if (xMin < leftB[b]) leftB[b] = xMin;
            }
        }

        int kMin = -(nB - 1);
        int kMax = nA - 1;
        var profile = new double[kMax - kMin + 1];

        for (int k = kMin; k <= kMax; k++)
        {
            int jStart = Math.Max(0, -k);
            int jEnd = Math.Min(nB - 1, nA - 1 - k);
            double best = 0.0;
            for (int j = jStart; j <= jEnd; j++)
            {
                double r = rightA[j + k];
                double l = leftB[j];
                if (!double.IsNegativeInfinity(r) && !double.IsPositiveInfinity(l))
                {
                    double dx = r - l;
                    if (dx > best) best = dx;
                }
            }
            profile[k - kMin] = best;
        }

        return new ContactProfile1D(res, bMinY - aMinY, kMin, profile, aMinY - bMaxY, aMaxY - bMinY);
    }

    private static double EvalProfileLatticeContact(ContactProfile1D prof, double step, double shift)
    {
        double best = 0.0;
        int mMin = (int)Math.Floor((prof.MinU - shift) / step) - 1;
        int mMax = (int)Math.Ceiling((prof.MaxU - shift) / step) + 1;
        for (int m = mMin; m <= mMax; m++)
        {
            double d = prof.Query(shift + m * step);
            if (d > best) best = d;
        }
        return best;
    }

    private static double EvalExactRowContact(
        PolygonContactEnvelopes bottomEnv,
        PolygonContactEnvelopes topEnv,
        double bottomW,
        double topW,
        double spacingMm,
        double stepX,
        double shiftX)
    {
        double dy = 0.0;
        double minU = -(topW + spacingMm + 0.15);
        double maxU = bottomW + spacingMm + 0.15;
        int mMin = (int)Math.Floor((minU - shiftX) / stepX) - 1;
        int mMax = (int)Math.Ceiling((maxU - shiftX) / stepX) + 1;
        for (int m = mMin; m <= mMax; m++)
        {
            double u = shiftX + m * stepX;
            if (u < minU || u > maxU) continue;
            double d = ComputeMinEnvelopeContactMm(bottomEnv.UpperX, topEnv.LowerX, u);
            if (d > dy) dy = d;
        }
        return dy;
    }

    private static double EvalExactColumnContact(
        PolygonContactEnvelopes leftEnv,
        PolygonContactEnvelopes rightEnv,
        double leftH,
        double rightH,
        double spacingMm,
        double stepY,
        double shiftY)
    {
        double dx = 0.0;
        double minV = -(rightH + spacingMm + 0.15);
        double maxV = leftH + spacingMm + 0.15;
        int mMin = (int)Math.Floor((minV - shiftY) / stepY) - 1;
        int mMax = (int)Math.Ceiling((maxV - shiftY) / stepY) + 1;
        for (int m = mMin; m <= mMax; m++)
        {
            double v = shiftY + m * stepY;
            if (v < minV || v > maxV) continue;
            double d = ComputeMinEnvelopeContactMm(leftEnv.RightY, rightEnv.LeftY, v);
            if (d > dx) dx = d;
        }
        return dx;
    }

    private static double EvalExactRowContact(
        IReadOnlyList<List<PointMm>> bottomPolys,
        IReadOnlyList<List<PointMm>> topPolys,
        double bottomW,
        double topW,
        double spacingMm,
        double stepX,
        double shiftX)
        => EvalExactRowContact(
            BuildPolygonContactEnvelopes(bottomPolys),
            BuildPolygonContactEnvelopes(topPolys),
            bottomW, topW, spacingMm, stepX, shiftX);

    private static double EvalExactColumnContact(
        IReadOnlyList<List<PointMm>> leftPolys,
        IReadOnlyList<List<PointMm>> rightPolys,
        double leftH,
        double rightH,
        double spacingMm,
        double stepY,
        double shiftY)
        => EvalExactColumnContact(
            BuildPolygonContactEnvelopes(leftPolys),
            BuildPolygonContactEnvelopes(rightPolys),
            leftH, rightH, spacingMm, stepY, shiftY);

    private readonly record struct CoupledRowLatticeSpec(
        double StepX,
        double ShiftXB,
        double StepYAB,
        double StepYBA,
        bool StartRowB,
        bool CenterLattice,
        bool IsTightNoRelaxation,
        int FullCols,
        int FullRows);

    private readonly record struct CoupledColLatticeSpec(
        double StepY,
        double ShiftYB,
        double StepXAB,
        double StepXBA,
        bool StartColB,
        bool CenterLattice,
        bool IsTightNoRelaxation,
        int FullCols,
        int FullRows);

    private static (int Count, double Extent) SimulateRowLatticeRaw(
        double wA, double hA, double wB, double hB,
        double stepX, double shiftXB, double stepYAB, double stepYBA,
        bool startRowB, double printW, double printH)
    {
        double pairStep = stepYAB + stepYBA;
        if (pairStep < 1e-6)
        {
            // Degenerate zero-advance fallback (0-2 rows before break)
            int totalFb = 0;
            double maxEndXFb = 0, maxEndYFb = 0, curY = 0;
            bool isRowB = startRowB;
            for (int g = 0; g < 4; g++)
            {
                double w = isRowB ? wB : wA;
                double h = isRowB ? hB : hA;
                if (curY + h > printH + 1e-6) break;
                double sx = isRowB ? shiftXB : 0.0;
                if (sx + w <= printW + 1e-6)
                {
                    int cols = (int)Math.Floor((printW - w - sx + 1e-6) / stepX) + 1;
                    if (cols > 0)
                    {
                        totalFb += cols;
                        maxEndXFb = Math.Max(maxEndXFb, sx + (cols - 1) * stepX + w);
                        maxEndYFb = Math.Max(maxEndYFb, curY + h);
                    }
                }
                double dy = isRowB ? stepYBA : stepYAB;
                if (!isRowB && dy < 1e-6 && stepYBA < 1e-6) break;
                curY += dy;
                isRowB = !isRowB;
            }
            return (totalFb, maxEndXFb + maxEndYFb);
        }

        double w0 = startRowB ? wB : wA;
        double h0 = startRowB ? hB : hA;
        double sx0 = startRowB ? shiftXB : 0.0;
        double step0 = startRowB ? stepYBA : stepYAB;

        double w1 = startRowB ? wA : wB;
        double h1 = startRowB ? hA : hB;
        double sx1 = startRowB ? 0.0 : shiftXB;

        int rawN0 = h0 <= printH + 1e-6 ? (int)Math.Floor((printH - h0 + 1e-6) / pairStep) + 1 : 0;
        int rawN1 = rawN0 > 0 && step0 + h1 <= printH + 1e-6
            ? (int)Math.Floor((printH - h1 - step0 + 1e-6) / pairStep) + 1
            : 0;

        int n0 = Math.Min(rawN0, rawN1 + 1);
        int n1 = Math.Min(rawN1, n0);
        if (n0 + n1 > 10000)
        {
            n0 = 5000;
            n1 = 5000;
        }

        int cols0 = n0 > 0 && sx0 + w0 <= printW + 1e-6
            ? Math.Max(0, (int)Math.Floor((printW - w0 - sx0 + 1e-6) / stepX) + 1)
            : 0;
        int cols1 = n1 > 0 && sx1 + w1 <= printW + 1e-6
            ? Math.Max(0, (int)Math.Floor((printW - w1 - sx1 + 1e-6) / stepX) + 1)
            : 0;

        int total = n0 * cols0 + n1 * cols1;
        double maxEndX = 0, maxEndY = 0;
        if (cols0 > 0)
        {
            maxEndX = sx0 + (cols0 - 1) * stepX + w0;
            maxEndY = (n0 - 1) * pairStep + h0;
        }
        if (cols1 > 0)
        {
            double ex1 = sx1 + (cols1 - 1) * stepX + w1;
            double ey1 = step0 + (n1 - 1) * pairStep + h1;
            if (ex1 > maxEndX) maxEndX = ex1;
            if (ey1 > maxEndY) maxEndY = ey1;
        }
        return (total, maxEndX + maxEndY);
    }

    private static (int Count, double Extent) SimulateColLatticeRaw(
        double wA, double hA, double wB, double hB,
        double stepY, double shiftYB, double stepXAB, double stepXBA,
        bool startColB, double printW, double printH)
    {
        double pairStep = stepXAB + stepXBA;
        if (pairStep < 1e-6)
        {
            int totalFb = 0;
            double maxEndXFb = 0, maxEndYFb = 0, curX = 0;
            bool isColB = startColB;
            for (int g = 0; g < 4; g++)
            {
                double w = isColB ? wB : wA;
                double h = isColB ? hB : hA;
                if (curX + w > printW + 1e-6) break;
                double sy = isColB ? shiftYB : 0.0;
                if (sy + h <= printH + 1e-6)
                {
                    int rows = (int)Math.Floor((printH - h - sy + 1e-6) / stepY) + 1;
                    if (rows > 0)
                    {
                        totalFb += rows;
                        maxEndXFb = Math.Max(maxEndXFb, curX + w);
                        maxEndYFb = Math.Max(maxEndYFb, sy + (rows - 1) * stepY + h);
                    }
                }
                double dx = isColB ? stepXBA : stepXAB;
                if (!isColB && dx < 1e-6 && stepXBA < 1e-6) break;
                curX += dx;
                isColB = !isColB;
            }
            return (totalFb, maxEndXFb + maxEndYFb);
        }

        double w0 = startColB ? wB : wA;
        double h0 = startColB ? hB : hA;
        double sy0 = startColB ? shiftYB : 0.0;
        double step0 = startColB ? stepXBA : stepXAB;

        double w1 = startColB ? wA : wB;
        double h1 = startColB ? hA : hB;
        double sy1 = startColB ? 0.0 : shiftYB;

        int rawN0 = w0 <= printW + 1e-6 ? (int)Math.Floor((printW - w0 + 1e-6) / pairStep) + 1 : 0;
        int rawN1 = rawN0 > 0 && step0 + w1 <= printW + 1e-6
            ? (int)Math.Floor((printW - w1 - step0 + 1e-6) / pairStep) + 1
            : 0;

        int n0 = Math.Min(rawN0, rawN1 + 1);
        int n1 = Math.Min(rawN1, n0);
        if (n0 + n1 > 10000)
        {
            n0 = 5000;
            n1 = 5000;
        }

        int rows0 = n0 > 0 && sy0 + h0 <= printH + 1e-6
            ? Math.Max(0, (int)Math.Floor((printH - h0 - sy0 + 1e-6) / stepY) + 1)
            : 0;
        int rows1 = n1 > 0 && sy1 + h1 <= printH + 1e-6
            ? Math.Max(0, (int)Math.Floor((printH - h1 - sy1 + 1e-6) / stepY) + 1)
            : 0;

        int total = n0 * rows0 + n1 * rows1;
        double maxEndX = 0, maxEndY = 0;
        if (rows0 > 0)
        {
            maxEndX = (n0 - 1) * pairStep + w0;
            maxEndY = sy0 + (rows0 - 1) * stepY + h0;
        }
        if (rows1 > 0)
        {
            double ex1 = step0 + (n1 - 1) * pairStep + w1;
            double ey1 = sy1 + (rows1 - 1) * stepY + h1;
            if (ex1 > maxEndX) maxEndX = ex1;
            if (ey1 > maxEndY) maxEndY = ey1;
        }
        return (total, maxEndX + maxEndY);
    }

    private static bool AnyMarkOverlapsY(PreparedDesignVariant curVar, double curY, List<MarkKeepOutShape> markZones)
    {
        double cutY0 = curY, cutY1 = curY + curVar.BoxHeightMm;
        double resY0 = curY - MarkBleedReserveMm, resY1 = curY + curVar.BoxHeightMm + MarkBleedReserveMm;
        double artY0 = curY - curVar.BoxMinY, artY1 = artY0 + curVar.RotArtHeightMm;
        double rY0 = resY0 < artY0 ? resY0 : artY0;
        double rY1 = resY1 > artY1 ? resY1 : artY1;

        for (int m = 0; m < markZones.Count; m++)
        {
            var mz = markZones[m];
            if ((cutY0 < mz.CutBounds.Y + mz.CutBounds.H - 1e-6 && cutY1 > mz.CutBounds.Y + 1e-6) ||
                (rY0 < mz.Bounds.Y + mz.Bounds.H - 1e-6 && rY1 > mz.Bounds.Y + 1e-6))
                return true;
        }
        return false;
    }

    private static bool AnyMarkOverlapsX(PreparedDesignVariant curVar, double curX, List<MarkKeepOutShape> markZones)
    {
        double cutX0 = curX, cutX1 = curX + curVar.BoxWidthMm;
        double resX0 = curX - MarkBleedReserveMm, resX1 = curX + curVar.BoxWidthMm + MarkBleedReserveMm;
        double artX0 = curX - curVar.BoxMinX, artX1 = artX0 + curVar.RotArtWidthMm;
        double rX0 = resX0 < artX0 ? resX0 : artX0;
        double rX1 = resX1 > artX1 ? resX1 : artX1;

        for (int m = 0; m < markZones.Count; m++)
        {
            var mz = markZones[m];
            if ((cutX0 < mz.CutBounds.X + mz.CutBounds.W - 1e-6 && cutX1 > mz.CutBounds.X + 1e-6) ||
                (rX0 < mz.Bounds.X + mz.Bounds.W - 1e-6 && rX1 > mz.Bounds.X + 1e-6))
                return true;
        }
        return false;
    }

    private static (int PlacedCount, double MaxEndX, double MaxEndY, int FullCols, int FullRows)
        EvaluateRowLatticeMarkSafeCount(
            PreparedDesignVariant varA,
            PreparedDesignVariant varB,
            double stepX,
            double shiftXB,
            double stepYAB,
            double stepYBA,
            bool startRowB,
            bool centerLattice,
            double printW,
            double printH,
            List<MarkKeepOutShape> markZones,
            int maxItems,
            int maxColsOverride = 0,
            int maxRowsOverride = 0)
    {
        double maxEndX = 0, maxEndY = 0;
        int fullCols = 0, fullRows = 0;
        int rowLimit = maxRowsOverride > 0 ? maxRowsOverride : 10000;
        {
            double simY = 0;
            bool simRowB = startRowB;
            int guard = 0;
            while (guard++ < rowLimit)
            {
                var v = simRowB ? varB : varA;
                if (simY + v.BoxHeightMm > printH + 1e-6)
                    break;
                double sx = simRowB ? shiftXB : 0.0;
                if (sx + v.BoxWidthMm <= printW + 1e-6)
                {
                    int cols = (int)Math.Floor((printW - v.BoxWidthMm - sx + 1e-6) / stepX) + 1;
                    if (maxColsOverride > 0 && cols > maxColsOverride)
                        cols = maxColsOverride;
                    if (cols > 0)
                    {
                        if (cols > fullCols) fullCols = cols;
                        fullRows++;
                        double endX = sx + (cols - 1) * stepX + v.BoxWidthMm;
                        if (endX > maxEndX) maxEndX = endX;
                        double endY = simY + v.BoxHeightMm;
                        if (endY > maxEndY) maxEndY = endY;
                    }
                }
                double dy = simRowB ? stepYBA : stepYAB;
                if (!simRowB && dy < 1e-6 && stepYBA < 1e-6)
                    break;
                simY += dy;
                simRowB = !simRowB;
            }
        }

        bool hasMarks = markZones.Count > 0;
        if (!hasMarks && maxColsOverride == 0 && maxRowsOverride == 0)
        {
            var (rawCount, _) = SimulateRowLatticeRaw(
                varA.BoxWidthMm, varA.BoxHeightMm, varB.BoxWidthMm, varB.BoxHeightMm,
                stepX, shiftXB, stepYAB, stepYBA, startRowB, printW, printH);
            return (Math.Min(maxItems, rawCount), maxEndX, maxEndY, fullCols, fullRows);
        }

        double originX = centerLattice && maxEndX > 0 ? Math.Max(0.0, (printW - maxEndX) * 0.5) : 0.0;
        double originY = centerLattice && maxEndY > 0 ? Math.Max(0.0, (printH - maxEndY) * 0.5) : 0.0;

        int placed = 0;
        double curY = originY;
        bool isRowB = startRowB;
        int rowGuard = 0;
        while (placed < maxItems && rowGuard++ < rowLimit)
        {
            var curVar = isRowB ? varB : varA;
            if (curY + curVar.BoxHeightMm > printH + 1e-6)
                break;
            double startX = originX + (isRowB ? shiftXB : 0.0);
            if (startX + curVar.BoxWidthMm <= printW + 1e-6)
            {
                int rowCols = (int)Math.Floor((printW - curVar.BoxWidthMm - startX + 1e-6) / stepX) + 1;
                if (maxColsOverride > 0 && rowCols > maxColsOverride)
                    rowCols = maxColsOverride;

                if (rowCols > 0)
                {
                    if (!hasMarks || !AnyMarkOverlapsY(curVar, curY, markZones))
                    {
                        placed = Math.Min(maxItems, placed + rowCols);
                    }
                    else
                    {
                        for (int c = 0; c < rowCols && placed < maxItems; c++)
                        {
                            double px = startX + c * stepX;
                            if (!AnyMarkOverlapsX(curVar, px, markZones) || !OverlapsMarkZones(curVar, px, curY, markZones))
                                placed++;
                        }
                    }
                }
            }
            double dy = isRowB ? stepYBA : stepYAB;
            if (!isRowB && dy < 1e-6 && stepYBA < 1e-6)
                break;
            curY += dy;
            isRowB = !isRowB;
        }

        return (placed, maxEndX, maxEndY, fullCols, fullRows);
    }

    private static (int PlacedCount, double MaxEndX, double MaxEndY, int FullCols, int FullRows)
        EvaluateColLatticeMarkSafeCount(
            PreparedDesignVariant varA,
            PreparedDesignVariant varB,
            double stepY,
            double shiftYB,
            double stepXAB,
            double stepXBA,
            bool startColB,
            bool centerLattice,
            double printW,
            double printH,
            List<MarkKeepOutShape> markZones,
            int maxItems,
            int maxColsOverride = 0,
            int maxRowsOverride = 0)
    {
        double maxEndX = 0, maxEndY = 0;
        int fullCols = 0, fullRows = 0;
        int colLimit = maxColsOverride > 0 ? maxColsOverride : 10000;
        {
            double simX = 0;
            bool simColB = startColB;
            int guard = 0;
            while (guard++ < colLimit)
            {
                var v = simColB ? varB : varA;
                if (simX + v.BoxWidthMm > printW + 1e-6)
                    break;
                double sy = simColB ? shiftYB : 0.0;
                if (sy + v.BoxHeightMm <= printH + 1e-6)
                {
                    int rows = (int)Math.Floor((printH - v.BoxHeightMm - sy + 1e-6) / stepY) + 1;
                    if (maxRowsOverride > 0 && rows > maxRowsOverride)
                        rows = maxRowsOverride;
                    if (rows > 0)
                    {
                        if (rows > fullRows) fullRows = rows;
                        fullCols++;
                        double endX = simX + v.BoxWidthMm;
                        if (endX > maxEndX) maxEndX = endX;
                        double endY = sy + (rows - 1) * stepY + v.BoxHeightMm;
                        if (endY > maxEndY) maxEndY = endY;
                    }
                }
                double dx = simColB ? stepXBA : stepXAB;
                if (!simColB && dx < 1e-6 && stepXBA < 1e-6)
                    break;
                simX += dx;
                simColB = !simColB;
            }
        }

        bool hasMarks = markZones.Count > 0;
        if (!hasMarks && maxColsOverride == 0 && maxRowsOverride == 0)
        {
            var (rawCount, _) = SimulateColLatticeRaw(
                varA.BoxWidthMm, varA.BoxHeightMm, varB.BoxWidthMm, varB.BoxHeightMm,
                stepY, shiftYB, stepXAB, stepXBA, startColB, printW, printH);
            return (Math.Min(maxItems, rawCount), maxEndX, maxEndY, fullCols, fullRows);
        }

        double originX = centerLattice && maxEndX > 0 ? Math.Max(0.0, (printW - maxEndX) * 0.5) : 0.0;
        double originY = centerLattice && maxEndY > 0 ? Math.Max(0.0, (printH - maxEndY) * 0.5) : 0.0;

        int placed = 0;
        double curX = originX;
        bool isColB = startColB;
        int colGuard = 0;
        while (placed < maxItems && colGuard++ < colLimit)
        {
            var curVar = isColB ? varB : varA;
            if (curX + curVar.BoxWidthMm > printW + 1e-6)
                break;
            double startY = originY + (isColB ? shiftYB : 0.0);
            if (startY + curVar.BoxHeightMm <= printH + 1e-6)
            {
                int colRows = (int)Math.Floor((printH - curVar.BoxHeightMm - startY + 1e-6) / stepY) + 1;
                if (maxRowsOverride > 0 && colRows > maxRowsOverride)
                    colRows = maxRowsOverride;

                if (colRows > 0)
                {
                    if (!hasMarks || !AnyMarkOverlapsX(curVar, curX, markZones))
                    {
                        placed = Math.Min(maxItems, placed + colRows);
                    }
                    else
                    {
                        for (int r = 0; r < colRows && placed < maxItems; r++)
                        {
                            double py = startY + r * stepY;
                            if (!AnyMarkOverlapsY(curVar, py, markZones) || !OverlapsMarkZones(curVar, curX, py, markZones))
                                placed++;
                        }
                    }
                }
            }
            double dx = isColB ? stepXBA : stepXAB;
            if (!isColB && dx < 1e-6 && stepXBA < 1e-6)
                break;
            curX += dx;
            isColB = !isColB;
        }

        return (placed, maxEndX, maxEndY, fullCols, fullRows);
    }

    private static CoupledRowLatticeSpec FindBestCoupledRowLattice(
        PreparedDesignVariant varA,
        PreparedDesignVariant varB,
        double printW,
        double printH,
        List<MarkKeepOutShape> markZones,
        double spacingMm,
        int maxItems,
        bool isSharpRect,
        ConcurrentDictionary<(PolygonContactEnvelopes A, PolygonContactEnvelopes B, bool Vertical), ContactProfile1D>? profileCache = null)
    {
        bool sameVar = ReferenceEquals(varA, varB);
        var envA = varA.SpacingEnvelopes ??= BuildPolygonContactEnvelopes(varA.SpacingPolygonsMm);
        var envB = sameVar ? envA : (varB.SpacingEnvelopes ??= BuildPolygonContactEnvelopes(varB.SpacingPolygonsMm));

        double baseStepX = Math.Max(1e-3, Math.Max(
            ComputeMinEnvelopeContactMm(envA.RightY, envA.LeftY, 0.0),
            sameVar ? 0.0 : ComputeMinEnvelopeContactMm(envB.RightY, envB.LeftY, 0.0)));
        double minSameRowY = Math.Max(1e-3, Math.Max(
            ComputeMinEnvelopeContactMm(envA.UpperX, envA.LowerX, 0.0),
            sameVar ? 0.0 : ComputeMinEnvelopeContactMm(envB.UpperX, envB.LowerX, 0.0)));

        // Fast O(1) path for SharpRect (no stagger or relaxation needed)
        if (isSharpRect && sameVar)
        {
            var cTrue = EvaluateRowLatticeMarkSafeCount(varA, varB, baseStepX, 0.0, minSameRowY, minSameRowY, false, true, printW, printH, markZones, maxItems);
            if (markZones.Count > 0)
            {
                var cFalse = EvaluateRowLatticeMarkSafeCount(varA, varB, baseStepX, 0.0, minSameRowY, minSameRowY, false, false, printW, printH, markZones, maxItems);
                if (cFalse.PlacedCount > cTrue.PlacedCount)
                    return new CoupledRowLatticeSpec(baseStepX, 0.0, minSameRowY, minSameRowY, false, false, true, cFalse.FullCols, cFalse.FullRows);
            }
            return new CoupledRowLatticeSpec(baseStepX, 0.0, minSameRowY, minSameRowY, false, true, true, cTrue.FullCols, cTrue.FullRows);
        }

        var profAB = GetOrBuildContactProfile(profileCache, envA, envB, vertical: true, 0.25);
        var profBA = sameVar ? profAB : GetOrBuildContactProfile(profileCache, envB, envA, vertical: true, 0.25);

        double maxW = Math.Max(varA.BoxWidthMm, varB.BoxWidthMm);
        double minW = Math.Min(varA.BoxWidthMm, varB.BoxWidthMm);
        int cMax = Math.Max(1, (int)Math.Floor((printW - maxW + 1e-6) / baseStepX) + 1);

        var shortlist = new List<(double StepX, double ShiftX, bool IsTight, int EstCount, double EstExtent)>(24);
        int pruneMinLooseCount = 0;

        void RecordRoughCandidate(double stepX, double shiftX, bool isTight)
        {
            double dyAB = EvalProfileLatticeContact(profAB, stepX, shiftX);
            double dyBA = EvalProfileLatticeContact(profBA, stepX, -shiftX);
            double dySum = dyAB + dyBA;
            if (dySum < minSameRowY)
            {
                double add = (minSameRowY - dySum) * 0.5;
                dyAB += add;
                dyBA += add;
            }
            if (dyAB < 1e-4 && dyBA < 1e-4)
                return;

            var (cnt0, ext0) = SimulateRowLatticeRaw(varA.BoxWidthMm, varA.BoxHeightMm, varB.BoxWidthMm, varB.BoxHeightMm,
                stepX, shiftX, dyAB, dyBA, startRowB: false, printW, printH);
            int cnt = cnt0;
            double ext = ext0;
            if (shiftX > 1e-4 || !sameVar)
            {
                var (cnt1, ext1) = SimulateRowLatticeRaw(varA.BoxWidthMm, varA.BoxHeightMm, varB.BoxWidthMm, varB.BoxHeightMm,
                    stepX, shiftX, dyAB, dyBA, startRowB: true, printW, printH);
                if (cnt1 > cnt || (cnt1 == cnt && ext1 < ext))
                {
                    cnt = cnt1;
                    ext = ext1;
                }
            }

            if (cnt <= 0 || (!isTight && cnt < pruneMinLooseCount))
                return;

            for (int i = 0; i < shortlist.Count; i++)
            {
                var existing = shortlist[i];
                if (existing.IsTight == isTight &&
                    Math.Abs(existing.StepX - stepX) < 0.75 &&
                    Math.Abs(existing.ShiftX - shiftX) < 0.75)
                {
                    if (cnt > existing.EstCount || (cnt == existing.EstCount && ext < existing.EstExtent))
                        shortlist[i] = (stepX, shiftX, isTight, cnt, ext);
                    return;
                }
            }

            shortlist.Add((stepX, shiftX, isTight, cnt, ext));
            if (shortlist.Count > 24)
            {
                // Keep top tight candidates + top overall candidates
                shortlist.Sort((a, b) =>
                {
                    int cmp = b.EstCount.CompareTo(a.EstCount);
                    if (cmp != 0) return cmp;
                    cmp = b.IsTight.CompareTo(a.IsTight);
                    if (cmp != 0) return cmp;
                    return a.EstExtent.CompareTo(b.EstExtent);
                });
                // Preserve best tight candidate even if a relaxed candidate has higher estCount
                var bestTightIdx = shortlist.FindIndex(x => x.IsTight);
                var bestTight = bestTightIdx >= 0 ? shortlist[bestTightIdx] : shortlist[0];
                shortlist.RemoveRange(16, shortlist.Count - 16);
                if (bestTightIdx >= 16)
                    shortlist[^1] = bestTight;
                pruneMinLooseCount = shortlist[14].EstCount;
            }
        }

        // Always seed canonical tight (δ == 0) lattice shifts
        RecordRoughCandidate(baseStepX, 0.0, isTight: true);
        RecordRoughCandidate(baseStepX, baseStepX * 0.5, isTight: true);

        int cMin = cMax >= 2 ? cMax - 1 : 1;
        for (int c = cMax; c >= cMin; c--)
        {
            double slack = printW - ((c - 1) * baseStepX + maxW);
            if (slack < -1e-6) continue;
            double maxDeltaX = c > 1 ? Math.Max(0.0, slack / (c - 1)) : 0.0;
            // Limit relaxation search range on huge sheets when c == cMax - 1 so we don't scan absurd gaps
            double effectiveMaxDelta = Math.Min(maxDeltaX, maxW + spacingMm);
            double dStep = effectiveMaxDelta > 0.05 ? Math.Max(0.25, effectiveMaxDelta / 64.0) : 1.0;

            var deltas = new List<double>(70) { 0.0 };
            if (effectiveMaxDelta > 0.05)
            {
                for (double d = dStep; d < effectiveMaxDelta - 1e-4; d += dStep)
                    deltas.Add(d);
                deltas.Add(effectiveMaxDelta * 0.5);
                deltas.Add(effectiveMaxDelta);
            }

            foreach (double deltaX in deltas)
            {
                bool isTight = deltaX <= 1e-6;
                double stepX = baseStepX + deltaX;
                double remW = Math.Max(0.0, printW - ((c - 1) * stepX + maxW));

                // Always pin exact geometric boundaries (0, 0.5*stepX, exact sheet edge remW)
                RecordRoughCandidate(stepX, 0.0, isTight);
                RecordRoughCandidate(stepX, stepX * 0.5, isTight);
                if (remW > 1e-4)
                {
                    RecordRoughCandidate(stepX, remW, isTight);
                    RecordRoughCandidate(stepX, remW * 0.5, isTight);
                    if (remW < stepX * 0.5)
                        RecordRoughCandidate(stepX, Math.Min(remW, stepX * 0.5), isTight);

                    double sStep = Math.Max(0.5, remW / 24.0);
                    for (double sx = sStep; sx < remW - 1e-4; sx += sStep)
                        RecordRoughCandidate(stepX, sx, isTight);
                }

                // Sweep full stagger period [0, stepX) to catch (C, C-1) honeycombs & asymmetric teeth
                double maxUsefulShift = c == 1 ? Math.Min(stepX, Math.Max(0.0, printW - minW)) : stepX;
                double fullStep = Math.Max(1.0, stepX / 24.0);
                for (double sx = fullStep; sx < maxUsefulShift - 1e-4; sx += fullStep)
                    RecordRoughCandidate(stepX, sx, isTight);
            }
        }

        // Local 0.15 mm refinement around top 3 rough candidates so narrow minimax valleys (e.g. dumbbell 28-sticker sweet spot) are never straddled
        shortlist.Sort((a, b) =>
        {
            int cmp = b.EstCount.CompareTo(a.EstCount);
            if (cmp != 0) return cmp;
            cmp = b.IsTight.CompareTo(a.IsTight);
            if (cmp != 0) return cmp;
            return a.EstExtent.CompareTo(b.EstExtent);
        });
        int refineCount = Math.Min(3, shortlist.Count);
        var refineSeeds = shortlist.Take(refineCount).ToList();
        foreach (var seed in refineSeeds)
        {
            if (seed.IsTight) continue;
            for (int ds = -3; ds <= 3; ds++)
            {
                double sxStep = Math.Max(baseStepX, seed.StepX + ds * 0.15);
                int colsFit = Math.Max(1, (int)Math.Floor((printW - maxW + 1e-6) / sxStep) + 1);
                double remW = Math.Max(0.0, printW - ((colsFit - 1) * sxStep + maxW));
                RecordRoughCandidate(sxStep, remW, isTight: false);
                for (int dt = -2; dt <= 2; dt++)
                {
                    double sh = Math.Clamp(seed.ShiftX + dt * 0.15, 0.0, sxStep - 1e-4);
                    RecordRoughCandidate(sxStep, sh, isTight: false);
                }
            }
        }

        // Exact polish top shortlisted candidates + best tight candidate + flush-baseline interlock (if !sameVar)
        shortlist.Sort((a, b) =>
        {
            int cmp = b.EstCount.CompareTo(a.EstCount);
            if (cmp != 0) return cmp;
            cmp = b.IsTight.CompareTo(a.IsTight);
            if (cmp != 0) return cmp;
            return a.EstExtent.CompareTo(b.EstExtent);
        });

        var exactPool = new List<(double StepX, double ShiftX, double StepYAB, double StepYBA, bool IsTight)>(16);
        int takeExact = Math.Min(10, shortlist.Count);
        for (int i = 0; i < takeExact; i++)
        {
            var c = shortlist[i];
            AddExactRowCandidate(exactPool, varA, varB, envA, envB, sameVar, spacingMm, c.StepX, c.ShiftX, c.IsTight);
        }

        // Ensure canonical tight candidates (shift=0, shift=0.5*baseStepX, and best tight) are always exact-evaluated
        int tightIdx = shortlist.FindIndex(x => x.IsTight);
        if (tightIdx >= takeExact)
            AddExactRowCandidate(exactPool, varA, varB, envA, envB, sameVar, spacingMm, shortlist[tightIdx].StepX, shortlist[tightIdx].ShiftX, isTight: true);
        AddExactRowCandidate(exactPool, varA, varB, envA, envB, sameVar, spacingMm, baseStepX, 0.0, isTight: true);
        AddExactRowCandidate(exactPool, varA, varB, envA, envB, sameVar, spacingMm, baseStepX, baseStepX * 0.5, isTight: true);

        // Flush-baseline interlock (e.g. ▲▼ triangles sharing the exact same Y baseline with stepYAB == 0)
        if (!sameVar)
        {
            double dxAB = ComputeMinEnvelopeContactMm(envA.RightY, envB.LeftY, 0.0);
            double dxBA = ComputeMinEnvelopeContactMm(envB.RightY, envA.LeftY, 0.0);
            double flushStepX = Math.Max(baseStepX, dxAB + dxBA);
            if (flushStepX > 1e-3 && dxAB >= 0.0 && dxAB < flushStepX)
            {
                double fyAA = EvalExactRowContact(envA, envA, varA.BoxWidthMm, varA.BoxWidthMm, spacingMm, flushStepX, 0.0);
                double fyBB = EvalExactRowContact(envB, envB, varB.BoxWidthMm, varB.BoxWidthMm, spacingMm, flushStepX, 0.0);
                double fyAB = EvalExactRowContact(envA, envB, varA.BoxWidthMm, varB.BoxWidthMm, spacingMm, flushStepX, dxAB);
                double fyBA = EvalExactRowContact(envB, envA, varB.BoxWidthMm, varA.BoxWidthMm, spacingMm, flushStepX, -dxAB);
                double flushStepYBA = Math.Max(Math.Max(fyAA, fyBB), Math.Max(fyAB, fyBA));
                if (flushStepYBA > 1e-3)
                    exactPool.Add((flushStepX, dxAB, 0.0, flushStepYBA, true));
            }
        }

        // Dual-phase (Phase 0 / Phase 1) & centered/uncentered mark-safe evaluation
        CoupledRowLatticeSpec bestSpec = new(baseStepX, 0.0, minSameRowY, minSameRowY, false, true, true, 1, 1);
        int bestPlaced = -1;
        double bestExtent = double.MaxValue;

        foreach (var cand in exactPool)
        {
            bool canFlipPhase = cand.StepYAB > 1e-6 && (cand.ShiftX > 1e-4 || !sameVar);
            for (int phase = 0; phase < (canFlipPhase ? 2 : 1); phase++)
            {
                bool startB = phase == 1;
                for (int cMode = 0; cMode < (markZones.Count > 0 ? 2 : 1); cMode++)
                {
                    bool centered = cMode == 0;
                    var eval = EvaluateRowLatticeMarkSafeCount(
                        varA, varB, cand.StepX, cand.ShiftX, cand.StepYAB, cand.StepYBA,
                        startB, centered, printW, printH, markZones, maxItems);
                    double extent = eval.MaxEndX + eval.MaxEndY;

                    bool isBetter =
                        eval.PlacedCount > bestPlaced ||
                        (eval.PlacedCount == bestPlaced && cand.IsTight && !bestSpec.IsTightNoRelaxation) ||
                        (eval.PlacedCount == bestPlaced && cand.IsTight == bestSpec.IsTightNoRelaxation && centered && !bestSpec.CenterLattice) ||
                        (eval.PlacedCount == bestPlaced && cand.IsTight == bestSpec.IsTightNoRelaxation && centered == bestSpec.CenterLattice && extent < bestExtent - 0.05);

                    if (isBetter)
                    {
                        bestPlaced = eval.PlacedCount;
                        bestExtent = extent;
                        bestSpec = new CoupledRowLatticeSpec(
                            cand.StepX, cand.ShiftX, cand.StepYAB, cand.StepYBA,
                            startB, centered, cand.IsTight, eval.FullCols, eval.FullRows);
                    }
                }
            }
        }

        // Single-winner exact polish: refine the winning proxy pitch once on ExactSpacingPolygonsMm
        if (!ReferenceEquals(varA.SpacingPolygonsMm, varA.ExactSpacingPolygonsMm) ||
            !ReferenceEquals(varB.SpacingPolygonsMm, varB.ExactSpacingPolygonsMm))
        {
            var exEnvA = varA.ExactSpacingEnvelopes ??= BuildPolygonContactEnvelopes(varA.ExactSpacingPolygonsMm);
            var exEnvB = sameVar ? exEnvA : (varB.ExactSpacingEnvelopes ??= BuildPolygonContactEnvelopes(varB.ExactSpacingPolygonsMm));

            double exactStepX = bestSpec.IsTightNoRelaxation
                ? Math.Max(1e-3, Math.Max(
                    ComputeMinEnvelopeContactMm(exEnvA.RightY, exEnvA.LeftY, 0.0),
                    sameVar ? 0.0 : ComputeMinEnvelopeContactMm(exEnvB.RightY, exEnvB.LeftY, 0.0)))
                : bestSpec.StepX;

            double dyAB = EvalExactRowContact(exEnvA, exEnvB, varA.BoxWidthMm, varB.BoxWidthMm, spacingMm, exactStepX, bestSpec.ShiftXB);
            double dyBA = sameVar && Math.Abs(bestSpec.ShiftXB) < 1e-6
                ? dyAB
                : EvalExactRowContact(exEnvB, exEnvA, varB.BoxWidthMm, varA.BoxWidthMm, spacingMm, exactStepX, -bestSpec.ShiftXB);
            double sameParityY = Math.Max(
                EvalExactRowContact(exEnvA, exEnvA, varA.BoxWidthMm, varA.BoxWidthMm, spacingMm, exactStepX, 0.0),
                sameVar ? 0.0 : EvalExactRowContact(exEnvB, exEnvB, varB.BoxWidthMm, varB.BoxWidthMm, spacingMm, exactStepX, 0.0));

            if (dyAB + dyBA < sameParityY)
            {
                double add = (sameParityY - (dyAB + dyBA)) * 0.5;
                dyAB += add;
                dyBA += add;
            }

            if (dyAB > 1e-5 || dyBA > 1e-5)
            {
                var exactEval = EvaluateRowLatticeMarkSafeCount(
                    varA, varB, exactStepX, bestSpec.ShiftXB, dyAB, dyBA,
                    bestSpec.StartRowB, bestSpec.CenterLattice, printW, printH, markZones, maxItems);
                if (exactEval.PlacedCount >= bestPlaced)
                {
                    bestSpec = new CoupledRowLatticeSpec(
                        exactStepX, bestSpec.ShiftXB, dyAB, dyBA,
                        bestSpec.StartRowB, bestSpec.CenterLattice, bestSpec.IsTightNoRelaxation, exactEval.FullCols, exactEval.FullRows);
                }
            }
        }

        return bestSpec;
    }

    private static void AddExactRowCandidate(
        List<(double StepX, double ShiftX, double StepYAB, double StepYBA, bool IsTight)> pool,
        PreparedDesignVariant varA,
        PreparedDesignVariant varB,
        PolygonContactEnvelopes envA,
        PolygonContactEnvelopes envB,
        bool sameVar,
        double spacingMm,
        double stepX,
        double shiftX,
        bool isTight)
    {
        for (int i = 0; i < pool.Count; i++)
        {
            if (pool[i].IsTight == isTight &&
                Math.Abs(pool[i].StepX - stepX) < 1e-3 &&
                Math.Abs(pool[i].ShiftX - shiftX) < 1e-3)
                return;
        }

        double dyAB = EvalExactRowContact(envA, envB, varA.BoxWidthMm, varB.BoxWidthMm, spacingMm, stepX, shiftX);
        double dyBA = sameVar && Math.Abs(shiftX) < 1e-6
            ? dyAB
            : EvalExactRowContact(envB, envA, varB.BoxWidthMm, varA.BoxWidthMm, spacingMm, stepX, -shiftX);
        double sameParityY = Math.Max(
            EvalExactRowContact(envA, envA, varA.BoxWidthMm, varA.BoxWidthMm, spacingMm, stepX, 0.0),
            sameVar ? 0.0 : EvalExactRowContact(envB, envB, varB.BoxWidthMm, varB.BoxWidthMm, spacingMm, stepX, 0.0));

        if (dyAB + dyBA < sameParityY)
        {
            double add = (sameParityY - (dyAB + dyBA)) * 0.5;
            dyAB += add;
            dyBA += add;
        }

        if (dyAB > 1e-5 || dyBA > 1e-5)
            pool.Add((stepX, shiftX, dyAB, dyBA, isTight));
    }

    private static CoupledColLatticeSpec FindBestCoupledColumnLattice(
        PreparedDesignVariant varA,
        PreparedDesignVariant varB,
        double printW,
        double printH,
        List<MarkKeepOutShape> markZones,
        double spacingMm,
        int maxItems,
        bool isSharpRect,
        ConcurrentDictionary<(PolygonContactEnvelopes A, PolygonContactEnvelopes B, bool Vertical), ContactProfile1D>? profileCache = null)
    {
        bool sameVar = ReferenceEquals(varA, varB);
        var envA = varA.SpacingEnvelopes ??= BuildPolygonContactEnvelopes(varA.SpacingPolygonsMm);
        var envB = sameVar ? envA : (varB.SpacingEnvelopes ??= BuildPolygonContactEnvelopes(varB.SpacingPolygonsMm));

        double baseStepY = Math.Max(1e-3, Math.Max(
            ComputeMinEnvelopeContactMm(envA.UpperX, envA.LowerX, 0.0),
            sameVar ? 0.0 : ComputeMinEnvelopeContactMm(envB.UpperX, envB.LowerX, 0.0)));
        double minSameColX = Math.Max(1e-3, Math.Max(
            ComputeMinEnvelopeContactMm(envA.RightY, envA.LeftY, 0.0),
            sameVar ? 0.0 : ComputeMinEnvelopeContactMm(envB.RightY, envB.LeftY, 0.0)));

        if (isSharpRect && sameVar)
        {
            var cTrue = EvaluateColLatticeMarkSafeCount(varA, varB, baseStepY, 0.0, minSameColX, minSameColX, false, true, printW, printH, markZones, maxItems);
            if (markZones.Count > 0)
            {
                var cFalse = EvaluateColLatticeMarkSafeCount(varA, varB, baseStepY, 0.0, minSameColX, minSameColX, false, false, printW, printH, markZones, maxItems);
                if (cFalse.PlacedCount > cTrue.PlacedCount)
                    return new CoupledColLatticeSpec(baseStepY, 0.0, minSameColX, minSameColX, false, false, true, cFalse.FullCols, cFalse.FullRows);
            }
            return new CoupledColLatticeSpec(baseStepY, 0.0, minSameColX, minSameColX, false, true, true, cTrue.FullCols, cTrue.FullRows);
        }

        var profAB = GetOrBuildContactProfile(profileCache, envA, envB, vertical: false, 0.25);
        var profBA = sameVar ? profAB : GetOrBuildContactProfile(profileCache, envB, envA, vertical: false, 0.25);

        double maxH = Math.Max(varA.BoxHeightMm, varB.BoxHeightMm);
        double minH = Math.Min(varA.BoxHeightMm, varB.BoxHeightMm);
        int rMax = Math.Max(1, (int)Math.Floor((printH - maxH + 1e-6) / baseStepY) + 1);

        var shortlist = new List<(double StepY, double ShiftY, bool IsTight, int EstCount, double EstExtent)>(24);
        int pruneMinLooseCount = 0;

        void RecordRoughCandidate(double stepY, double shiftY, bool isTight)
        {
            double dxAB = EvalProfileLatticeContact(profAB, stepY, shiftY);
            double dxBA = EvalProfileLatticeContact(profBA, stepY, -shiftY);
            double dxSum = dxAB + dxBA;
            if (dxSum < minSameColX)
            {
                double add = (minSameColX - dxSum) * 0.5;
                dxAB += add;
                dxBA += add;
            }
            if (dxAB < 1e-4 && dxBA < 1e-4)
                return;

            var (cnt0, ext0) = SimulateColLatticeRaw(varA.BoxWidthMm, varA.BoxHeightMm, varB.BoxWidthMm, varB.BoxHeightMm,
                stepY, shiftY, dxAB, dxBA, startColB: false, printW, printH);
            int cnt = cnt0;
            double ext = ext0;
            if (shiftY > 1e-4 || !sameVar)
            {
                var (cnt1, ext1) = SimulateColLatticeRaw(varA.BoxWidthMm, varA.BoxHeightMm, varB.BoxWidthMm, varB.BoxHeightMm,
                    stepY, shiftY, dxAB, dxBA, startColB: true, printW, printH);
                if (cnt1 > cnt || (cnt1 == cnt && ext1 < ext))
                {
                    cnt = cnt1;
                    ext = ext1;
                }
            }

            if (cnt <= 0 || (!isTight && cnt < pruneMinLooseCount))
                return;

            for (int i = 0; i < shortlist.Count; i++)
            {
                var existing = shortlist[i];
                if (existing.IsTight == isTight &&
                    Math.Abs(existing.StepY - stepY) < 0.75 &&
                    Math.Abs(existing.ShiftY - shiftY) < 0.75)
                {
                    if (cnt > existing.EstCount || (cnt == existing.EstCount && ext < existing.EstExtent))
                        shortlist[i] = (stepY, shiftY, isTight, cnt, ext);
                    return;
                }
            }

            shortlist.Add((stepY, shiftY, isTight, cnt, ext));
            if (shortlist.Count > 24)
            {
                shortlist.Sort((a, b) =>
                {
                    int cmp = b.EstCount.CompareTo(a.EstCount);
                    if (cmp != 0) return cmp;
                    cmp = b.IsTight.CompareTo(a.IsTight);
                    if (cmp != 0) return cmp;
                    return a.EstExtent.CompareTo(b.EstExtent);
                });
                var bestTightIdx = shortlist.FindIndex(x => x.IsTight);
                var bestTight = bestTightIdx >= 0 ? shortlist[bestTightIdx] : shortlist[0];
                shortlist.RemoveRange(16, shortlist.Count - 16);
                if (bestTightIdx >= 16)
                    shortlist[^1] = bestTight;
                pruneMinLooseCount = shortlist[14].EstCount;
            }
        }

        RecordRoughCandidate(baseStepY, 0.0, isTight: true);
        RecordRoughCandidate(baseStepY, baseStepY * 0.5, isTight: true);

        int rMin = rMax >= 2 ? rMax - 1 : 1;
        for (int r = rMax; r >= rMin; r--)
        {
            double slack = printH - ((r - 1) * baseStepY + maxH);
            if (slack < -1e-6) continue;
            double maxDeltaY = r > 1 ? Math.Max(0.0, slack / (r - 1)) : 0.0;
            double effectiveMaxDelta = Math.Min(maxDeltaY, maxH + spacingMm);
            double dStep = effectiveMaxDelta > 0.05 ? Math.Max(0.25, effectiveMaxDelta / 64.0) : 1.0;

            var deltas = new List<double>(70) { 0.0 };
            if (effectiveMaxDelta > 0.05)
            {
                for (double d = dStep; d < effectiveMaxDelta - 1e-4; d += dStep)
                    deltas.Add(d);
                deltas.Add(effectiveMaxDelta * 0.5);
                deltas.Add(effectiveMaxDelta);
            }

            foreach (double deltaY in deltas)
            {
                bool isTight = deltaY <= 1e-6;
                double stepY = baseStepY + deltaY;
                double remH = Math.Max(0.0, printH - ((r - 1) * stepY + maxH));

                RecordRoughCandidate(stepY, 0.0, isTight);
                RecordRoughCandidate(stepY, stepY * 0.5, isTight);
                if (remH > 1e-4)
                {
                    RecordRoughCandidate(stepY, remH, isTight);
                    RecordRoughCandidate(stepY, remH * 0.5, isTight);
                    if (remH < stepY * 0.5)
                        RecordRoughCandidate(stepY, Math.Min(remH, stepY * 0.5), isTight);

                    double sStep = Math.Max(0.5, remH / 24.0);
                    for (double sy = sStep; sy < remH - 1e-4; sy += sStep)
                        RecordRoughCandidate(stepY, sy, isTight);
                }

                double maxUsefulShift = r == 1 ? Math.Min(stepY, Math.Max(0.0, printH - minH)) : stepY;
                double fullStep = Math.Max(1.0, stepY / 24.0);
                for (double sy = fullStep; sy < maxUsefulShift - 1e-4; sy += fullStep)
                    RecordRoughCandidate(stepY, sy, isTight);
            }
        }

        shortlist.Sort((a, b) =>
        {
            int cmp = b.EstCount.CompareTo(a.EstCount);
            if (cmp != 0) return cmp;
            cmp = b.IsTight.CompareTo(a.IsTight);
            if (cmp != 0) return cmp;
            return a.EstExtent.CompareTo(b.EstExtent);
        });
        int refineCount = Math.Min(3, shortlist.Count);
        var refineSeeds = shortlist.Take(refineCount).ToList();
        foreach (var seed in refineSeeds)
        {
            if (seed.IsTight) continue;
            for (int ds = -3; ds <= 3; ds++)
            {
                double syStep = Math.Max(baseStepY, seed.StepY + ds * 0.15);
                int rowsFit = Math.Max(1, (int)Math.Floor((printH - maxH + 1e-6) / syStep) + 1);
                double remH = Math.Max(0.0, printH - ((rowsFit - 1) * syStep + maxH));
                RecordRoughCandidate(syStep, remH, isTight: false);
                for (int dt = -2; dt <= 2; dt++)
                {
                    double sh = Math.Clamp(seed.ShiftY + dt * 0.15, 0.0, syStep - 1e-4);
                    RecordRoughCandidate(syStep, sh, isTight: false);
                }
            }
        }

        shortlist.Sort((a, b) =>
        {
            int cmp = b.EstCount.CompareTo(a.EstCount);
            if (cmp != 0) return cmp;
            cmp = b.IsTight.CompareTo(a.IsTight);
            if (cmp != 0) return cmp;
            return a.EstExtent.CompareTo(b.EstExtent);
        });

        var exactPool = new List<(double StepY, double ShiftY, double StepXAB, double StepXBA, bool IsTight)>(16);
        int takeExact = Math.Min(10, shortlist.Count);
        for (int i = 0; i < takeExact; i++)
        {
            var c = shortlist[i];
            AddExactColCandidate(exactPool, varA, varB, envA, envB, sameVar, spacingMm, c.StepY, c.ShiftY, c.IsTight);
        }

        int tightIdx = shortlist.FindIndex(x => x.IsTight);
        if (tightIdx >= takeExact)
            AddExactColCandidate(exactPool, varA, varB, envA, envB, sameVar, spacingMm, shortlist[tightIdx].StepY, shortlist[tightIdx].ShiftY, isTight: true);
        AddExactColCandidate(exactPool, varA, varB, envA, envB, sameVar, spacingMm, baseStepY, 0.0, isTight: true);
        AddExactColCandidate(exactPool, varA, varB, envA, envB, sameVar, spacingMm, baseStepY, baseStepY * 0.5, isTight: true);

        // Flush-baseline vertical interlock (e.g. rotated triangles sharing the same X column baseline)
        if (!sameVar)
        {
            double dyAB = ComputeMinEnvelopeContactMm(envA.UpperX, envB.LowerX, 0.0);
            double dyBA = ComputeMinEnvelopeContactMm(envB.UpperX, envA.LowerX, 0.0);
            double flushStepY = Math.Max(baseStepY, dyAB + dyBA);
            if (flushStepY > 1e-3 && dyAB >= 0.0 && dyAB < flushStepY)
            {
                double fxAA = EvalExactColumnContact(envA, envA, varA.BoxHeightMm, varA.BoxHeightMm, spacingMm, flushStepY, 0.0);
                double fxBB = EvalExactColumnContact(envB, envB, varB.BoxHeightMm, varB.BoxHeightMm, spacingMm, flushStepY, 0.0);
                double fxAB = EvalExactColumnContact(envA, envB, varA.BoxHeightMm, varB.BoxHeightMm, spacingMm, flushStepY, dyAB);
                double fxBA = EvalExactColumnContact(envB, envA, varB.BoxHeightMm, varA.BoxHeightMm, spacingMm, flushStepY, -dyAB);
                double flushStepXBA = Math.Max(Math.Max(fxAA, fxBB), Math.Max(fxAB, fxBA));
                if (flushStepXBA > 1e-3)
                    exactPool.Add((flushStepY, dyAB, 0.0, flushStepXBA, true));
            }
        }

        CoupledColLatticeSpec bestSpec = new(baseStepY, 0.0, minSameColX, minSameColX, false, true, true, 1, 1);
        int bestPlaced = -1;
        double bestExtent = double.MaxValue;

        foreach (var cand in exactPool)
        {
            bool canFlipPhase = cand.StepXAB > 1e-6 && (cand.ShiftY > 1e-4 || !sameVar);
            for (int phase = 0; phase < (canFlipPhase ? 2 : 1); phase++)
            {
                bool startB = phase == 1;
                for (int cMode = 0; cMode < (markZones.Count > 0 ? 2 : 1); cMode++)
                {
                    bool centered = cMode == 0;
                    var eval = EvaluateColLatticeMarkSafeCount(
                        varA, varB, cand.StepY, cand.ShiftY, cand.StepXAB, cand.StepXBA,
                        startB, centered, printW, printH, markZones, maxItems);
                    double extent = eval.MaxEndX + eval.MaxEndY;

                    bool isBetter =
                        eval.PlacedCount > bestPlaced ||
                        (eval.PlacedCount == bestPlaced && cand.IsTight && !bestSpec.IsTightNoRelaxation) ||
                        (eval.PlacedCount == bestPlaced && cand.IsTight == bestSpec.IsTightNoRelaxation && centered && !bestSpec.CenterLattice) ||
                        (eval.PlacedCount == bestPlaced && cand.IsTight == bestSpec.IsTightNoRelaxation && centered == bestSpec.CenterLattice && extent < bestExtent - 0.05);

                    if (isBetter)
                    {
                        bestPlaced = eval.PlacedCount;
                        bestExtent = extent;
                        bestSpec = new CoupledColLatticeSpec(
                            cand.StepY, cand.ShiftY, cand.StepXAB, cand.StepXBA,
                            startB, centered, cand.IsTight, eval.FullCols, eval.FullRows);
                    }
                }
            }
        }

        // Single-winner exact polish: refine the winning proxy pitch once on ExactSpacingPolygonsMm
        if (!ReferenceEquals(varA.SpacingPolygonsMm, varA.ExactSpacingPolygonsMm) ||
            !ReferenceEquals(varB.SpacingPolygonsMm, varB.ExactSpacingPolygonsMm))
        {
            var exEnvA = varA.ExactSpacingEnvelopes ??= BuildPolygonContactEnvelopes(varA.ExactSpacingPolygonsMm);
            var exEnvB = sameVar ? exEnvA : (varB.ExactSpacingEnvelopes ??= BuildPolygonContactEnvelopes(varB.ExactSpacingPolygonsMm));

            double exactStepY = bestSpec.IsTightNoRelaxation
                ? Math.Max(1e-3, Math.Max(
                    ComputeMinEnvelopeContactMm(exEnvA.UpperX, exEnvA.LowerX, 0.0),
                    sameVar ? 0.0 : ComputeMinEnvelopeContactMm(exEnvB.UpperX, exEnvB.LowerX, 0.0)))
                : bestSpec.StepY;

            double dxAB = EvalExactColumnContact(exEnvA, exEnvB, varA.BoxHeightMm, varB.BoxHeightMm, spacingMm, exactStepY, bestSpec.ShiftYB);
            double dxBA = sameVar && Math.Abs(bestSpec.ShiftYB) < 1e-6
                ? dxAB
                : EvalExactColumnContact(exEnvB, exEnvA, varB.BoxHeightMm, varA.BoxHeightMm, spacingMm, exactStepY, -bestSpec.ShiftYB);
            double sameParityX = Math.Max(
                EvalExactColumnContact(exEnvA, exEnvA, varA.BoxHeightMm, varA.BoxHeightMm, spacingMm, exactStepY, 0.0),
                sameVar ? 0.0 : EvalExactColumnContact(exEnvB, exEnvB, varB.BoxHeightMm, varB.BoxHeightMm, spacingMm, exactStepY, 0.0));

            if (dxAB + dxBA < sameParityX)
            {
                double add = (sameParityX - (dxAB + dxBA)) * 0.5;
                dxAB += add;
                dxBA += add;
            }

            if (dxAB > 1e-5 || dxBA > 1e-5)
            {
                var exactEval = EvaluateColLatticeMarkSafeCount(
                    varA, varB, exactStepY, bestSpec.ShiftYB, dxAB, dxBA,
                    bestSpec.StartColB, bestSpec.CenterLattice, printW, printH, markZones, maxItems);
                if (exactEval.PlacedCount >= bestPlaced)
                {
                    bestSpec = new CoupledColLatticeSpec(
                        exactStepY, bestSpec.ShiftYB, dxAB, dxBA,
                        bestSpec.StartColB, bestSpec.CenterLattice, bestSpec.IsTightNoRelaxation, exactEval.FullCols, exactEval.FullRows);
                }
            }
        }

        return bestSpec;
    }

    private static void AddExactColCandidate(
        List<(double StepY, double ShiftY, double StepXAB, double StepXBA, bool IsTight)> pool,
        PreparedDesignVariant varA,
        PreparedDesignVariant varB,
        PolygonContactEnvelopes envA,
        PolygonContactEnvelopes envB,
        bool sameVar,
        double spacingMm,
        double stepY,
        double shiftY,
        bool isTight)
    {
        for (int i = 0; i < pool.Count; i++)
        {
            if (pool[i].IsTight == isTight &&
                Math.Abs(pool[i].StepY - stepY) < 1e-3 &&
                Math.Abs(pool[i].ShiftY - shiftY) < 1e-3)
                return;
        }

        double dxAB = EvalExactColumnContact(envA, envB, varA.BoxHeightMm, varB.BoxHeightMm, spacingMm, stepY, shiftY);
        double dxBA = sameVar && Math.Abs(shiftY) < 1e-6
            ? dxAB
            : EvalExactColumnContact(envB, envA, varB.BoxHeightMm, varA.BoxHeightMm, spacingMm, stepY, -shiftY);
        double sameParityX = Math.Max(
            EvalExactColumnContact(envA, envA, varA.BoxHeightMm, varA.BoxHeightMm, spacingMm, stepY, 0.0),
            sameVar ? 0.0 : EvalExactColumnContact(envB, envB, varB.BoxHeightMm, varB.BoxHeightMm, spacingMm, stepY, 0.0));

        if (dxAB + dxBA < sameParityX)
        {
            double add = (sameParityX - (dxAB + dxBA)) * 0.5;
            dxAB += add;
            dxBA += add;
        }

        if (dxAB > 1e-5 || dxBA > 1e-5)
            pool.Add((stepY, shiftY, dxAB, dxBA, isTight));
    }

    private static (List<NestedPlacement> Placements, List<(PreparedDesignVariant Variant, double Px, double Py)> Coords, double UsedArea, double MaxEndX, double MaxEndY)
        MaterializeRowLattice(
            PreparedDesignVariant varA,
            PreparedDesignVariant varB,
            double stepX,
            double shiftXB,
            double stepYAB,
            double stepYBA,
            bool startRowB,
            bool centerLattice,
            int maxColsOverride,
            int maxRowsOverride,
            double printW,
            double printH,
            double offsetX,
            double offsetY,
            List<MarkKeepOutShape> markZones,
            int maxItems)
    {
        var placements = new List<NestedPlacement>();
        var coords = new List<(PreparedDesignVariant, double, double)>();
        double usedArea = 0;

        int rowLimit = maxRowsOverride > 0 ? maxRowsOverride : 10000;
        double maxEndX = 0, maxEndY = 0;
        {
            double simY = 0;
            bool simRowB = startRowB;
            int rowIdx = 0;
            while (rowIdx < rowLimit)
            {
                var v = simRowB ? varB : varA;
                if (simY + v.BoxHeightMm > printH + 1e-6)
                    break;
                double sx = simRowB ? shiftXB : 0.0;
                if (sx + v.BoxWidthMm <= printW + 1e-6)
                {
                    int cols = (int)Math.Floor((printW - v.BoxWidthMm - sx + 1e-6) / stepX) + 1;
                    if (maxColsOverride > 0 && cols > maxColsOverride)
                        cols = maxColsOverride;
                    if (cols > 0)
                    {
                        double endX = sx + (cols - 1) * stepX + v.BoxWidthMm;
                        if (endX > maxEndX) maxEndX = endX;
                        double endY = simY + v.BoxHeightMm;
                        if (endY > maxEndY) maxEndY = endY;
                    }
                }
                double dy = simRowB ? stepYBA : stepYAB;
                if (!simRowB && dy < 1e-6 && stepYBA < 1e-6)
                    break;
                simY += dy;
                simRowB = !simRowB;
                rowIdx++;
            }
        }

        double originX = centerLattice && maxEndX > 0 ? Math.Max(0.0, (printW - maxEndX) * 0.5) : 0.0;
        double originY = centerLattice && maxEndY > 0 ? Math.Max(0.0, (printH - maxEndY) * 0.5) : 0.0;

        bool hasMarks = markZones.Count > 0;
        double curY = originY;
        bool isRowB = startRowB;
        int placedRowIdx = 0;
        while (placements.Count < maxItems && placedRowIdx < rowLimit)
        {
            var curVar = isRowB ? varB : varA;
            if (curY + curVar.BoxHeightMm > printH + 1e-6)
                break;

            double startX = originX + (isRowB ? shiftXB : 0.0);
            double curMaxX = printW - curVar.BoxWidthMm + 1e-6;
            bool rowHitsMarkY = hasMarks && AnyMarkOverlapsY(curVar, curY, markZones);
            int colCount = 0;
            for (double px = startX; px <= curMaxX && placements.Count < maxItems; px += stepX)
            {
                if (maxColsOverride > 0 && colCount >= maxColsOverride)
                    break;
                colCount++;
                if (rowHitsMarkY && AnyMarkOverlapsX(curVar, px, markZones) && OverlapsMarkZones(curVar, px, curY, markZones))
                    continue;

                placements.Add(CreatePlacement(curVar, px + offsetX, curY + offsetY));
                coords.Add((curVar, px, curY));
                usedArea += curVar.PolygonAreaMm2;
            }

            double dy = isRowB ? stepYBA : stepYAB;
            if (!isRowB && dy < 1e-6 && stepYBA < 1e-6)
                break;
            curY += dy;
            isRowB = !isRowB;
            placedRowIdx++;
        }

        return (placements, coords, usedArea, maxEndX, maxEndY);
    }

    private static (List<NestedPlacement> Placements, List<(PreparedDesignVariant Variant, double Px, double Py)> Coords, double UsedArea, double MaxEndX, double MaxEndY)
        MaterializeColumnLattice(
            PreparedDesignVariant varA,
            PreparedDesignVariant varB,
            double stepY,
            double shiftYB,
            double stepXAB,
            double stepXBA,
            bool startColB,
            bool centerLattice,
            int maxColsOverride,
            int maxRowsOverride,
            double printW,
            double printH,
            double offsetX,
            double offsetY,
            List<MarkKeepOutShape> markZones,
            int maxItems)
    {
        var placements = new List<NestedPlacement>();
        var coords = new List<(PreparedDesignVariant, double, double)>();
        double usedArea = 0;

        int colLimit = maxColsOverride > 0 ? maxColsOverride : 10000;
        double maxEndX = 0, maxEndY = 0;
        {
            double simX = 0;
            bool simColB = startColB;
            int colIdx = 0;
            while (colIdx < colLimit)
            {
                var v = simColB ? varB : varA;
                if (simX + v.BoxWidthMm > printW + 1e-6)
                    break;
                double sy = simColB ? shiftYB : 0.0;
                if (sy + v.BoxHeightMm <= printH + 1e-6)
                {
                    int rows = (int)Math.Floor((printH - v.BoxHeightMm - sy + 1e-6) / stepY) + 1;
                    if (maxRowsOverride > 0 && rows > maxRowsOverride)
                        rows = maxRowsOverride;
                    if (rows > 0)
                    {
                        double endX = simX + v.BoxWidthMm;
                        if (endX > maxEndX) maxEndX = endX;
                        double endY = sy + (rows - 1) * stepY + v.BoxHeightMm;
                        if (endY > maxEndY) maxEndY = endY;
                    }
                }
                double dx = simColB ? stepXBA : stepXAB;
                if (!simColB && dx < 1e-6 && stepXBA < 1e-6)
                    break;
                simX += dx;
                simColB = !simColB;
                colIdx++;
            }
        }

        double originX = centerLattice && maxEndX > 0 ? Math.Max(0.0, (printW - maxEndX) * 0.5) : 0.0;
        double originY = centerLattice && maxEndY > 0 ? Math.Max(0.0, (printH - maxEndY) * 0.5) : 0.0;

        bool hasMarks = markZones.Count > 0;
        double curX = originX;
        bool isColB = startColB;
        int placedColIdx = 0;
        while (placements.Count < maxItems && placedColIdx < colLimit)
        {
            var curVar = isColB ? varB : varA;
            if (curX + curVar.BoxWidthMm > printW + 1e-6)
                break;

            double startY = originY + (isColB ? shiftYB : 0.0);
            double curMaxY = printH - curVar.BoxHeightMm + 1e-6;
            bool colHitsMarkX = hasMarks && AnyMarkOverlapsX(curVar, curX, markZones);
            int rowCount = 0;
            for (double py = startY; py <= curMaxY && placements.Count < maxItems; py += stepY)
            {
                if (maxRowsOverride > 0 && rowCount >= maxRowsOverride)
                    break;
                rowCount++;
                if (colHitsMarkX && AnyMarkOverlapsY(curVar, py, markZones) && OverlapsMarkZones(curVar, curX, py, markZones))
                    continue;

                placements.Add(CreatePlacement(curVar, curX + offsetX, py + offsetY));
                coords.Add((curVar, curX, py));
                usedArea += curVar.PolygonAreaMm2;
            }

            double dx = isColB ? stepXBA : stepXAB;
            if (!isColB && dx < 1e-6 && stepXBA < 1e-6)
                break;
            curX += dx;
            isColB = !isColB;
            placedColIdx++;
        }

        return (placements, coords, usedArea, maxEndX, maxEndY);
    }

    private static List<MarkKeepOutShape> TranslateMarkZones(List<MarkKeepOutShape> markZones, double dx, double dy)
    {
        if (markZones.Count == 0)
            return markZones;

        var shifted = new List<MarkKeepOutShape>(markZones.Count);
        foreach (var m in markZones)
        {
            shifted.Add(new MarkKeepOutShape
            {
                Bounds = new RectMm(m.Bounds.X + dx, m.Bounds.Y + dy, m.Bounds.W, m.Bounds.H),
                CutBounds = new RectMm(m.CutBounds.X + dx, m.CutBounds.Y + dy, m.CutBounds.W, m.CutBounds.H),
                IsCircle = m.IsCircle,
                CenterX = m.CenterX + dx,
                CenterY = m.CenterY + dy,
                Radius = m.Radius,
                CutRadius = m.CutRadius,
                Arm1 = new RectMm(m.Arm1.X + dx, m.Arm1.Y + dy, m.Arm1.W, m.Arm1.H),
                Arm2 = new RectMm(m.Arm2.X + dx, m.Arm2.Y + dy, m.Arm2.W, m.Arm2.H),
                CutArm1 = new RectMm(m.CutArm1.X + dx, m.CutArm1.Y + dy, m.CutArm1.W, m.CutArm1.H),
                CutArm2 = new RectMm(m.CutArm2.X + dx, m.CutArm2.Y + dy, m.CutArm2.W, m.CutArm2.H)
            });
        }
        return shifted;
    }

    private static ContinuousLatticeResult BuildBestOrthoSubStrip(
        PreparedDesignVariant orthoVar,
        double stripW,
        double stripH,
        double stripOffsetX,
        double stripOffsetY,
        List<MarkKeepOutShape> stripMarks,
        double spacingMm,
        int remainingMaxItems,
        bool isSharpRect,
        ConcurrentDictionary<(PolygonContactEnvelopes A, PolygonContactEnvelopes B, bool Vertical), ContactProfile1D>? profileCache = null)
    {
        var rowRes = RunInterlockedRowTilingContinuous(
            orthoVar, orthoVar, null, stripW, stripH, stripOffsetX, stripOffsetY, stripMarks, spacingMm, remainingMaxItems,
            isUpright0: false, isSharpRect: isSharpRect, allowOrthoRemainder: false, profileCache);
        if (isSharpRect)
            return rowRes;

        var colRes = RunInterlockedColumnTilingContinuous(
            orthoVar, orthoVar, null, stripW, stripH, stripOffsetX, stripOffsetY, stripMarks, spacingMm, remainingMaxItems,
            isUpright0: false, isSharpRect: false, allowOrthoRemainder: false, profileCache);

        return colRes.Placements.Count > rowRes.Placements.Count ||
               (colRes.Placements.Count == rowRes.Placements.Count && colRes.LatticeExtentMm < rowRes.LatticeExtentMm)
            ? colRes
            : rowRes;
    }

    /// <summary>
    /// Tier 3: Tests appending a continuous staggered 90° sub-lattice on the right or top margin
    /// (including holding back 1 main column or 1 main row to widen the 90° strip), accepting strictly when total count rises by >= 1.
    /// </summary>
    private static ContinuousLatticeResult? TryAugmentRowLatticeWithOrthoStrip(
        PreparedDesignVariant varA,
        PreparedDesignVariant varB,
        PreparedDesignVariant orthoVar,
        CoupledRowLatticeSpec spec,
        int baselineCount,
        double printW,
        double printH,
        double offsetX,
        double offsetY,
        List<MarkKeepOutShape> markZones,
        double spacingMm,
        int maxItems,
        bool isUpright0,
        bool isSharpRect,
        ConcurrentDictionary<(PolygonContactEnvelopes A, PolygonContactEnvelopes B, bool Vertical), ContactProfile1D>? profileCache = null)
    {
        ContinuousLatticeResult? bestMixed = null;
        int bestCount = baselineCount;
        double orthoArea = Math.Max(1e-3, orthoVar.PolygonAreaMm2);

        void TryCombo(int maxColsOverride, int maxRowsOverride, bool rightStrip)
        {
            var mainEval = EvaluateRowLatticeMarkSafeCount(
                varA, varB, spec.StepX, spec.ShiftXB, spec.StepYAB, spec.StepYBA,
                spec.StartRowB, centerLattice: false, printW, printH, markZones, maxItems,
                maxColsOverride, maxRowsOverride);
            if (mainEval.PlacedCount == 0 || mainEval.PlacedCount >= maxItems)
                return;

            int remCap = maxItems - mainEval.PlacedCount;
            if (rightStrip)
            {
                double stripX0 = mainEval.MaxEndX + spacingMm;
                double remW = printW - stripX0;
                if (remW < orthoVar.BoxWidthMm - 1e-6 || printH < orthoVar.BoxHeightMm - 1e-6)
                    return;

                int stripAreaCap = Math.Min(remCap, (int)Math.Floor((remW * printH) / orthoArea) + 1);
                if (mainEval.PlacedCount + stripAreaCap <= bestCount)
                    return;

                var stripMarks = TranslateMarkZones(markZones, -stripX0, 0.0);
                var strip = BuildBestOrthoSubStrip(orthoVar, remW, printH, offsetX + stripX0, offsetY, stripMarks, spacingMm, remCap, isSharpRect, profileCache);
                int totalCount = mainEval.PlacedCount + strip.Placements.Count;
                if (strip.Placements.Count > 0 && totalCount > bestCount)
                {
                    var main = MaterializeRowLattice(
                        varA, varB, spec.StepX, spec.ShiftXB, spec.StepYAB, spec.StepYBA,
                        spec.StartRowB, centerLattice: false, maxColsOverride, maxRowsOverride,
                        printW, printH, offsetX, offsetY, markZones, maxItems);
                    totalCount = main.Placements.Count + strip.Placements.Count;
                    if (totalCount <= bestCount)
                        return;

                    bestCount = totalCount;
                    var combinedP = new List<NestedPlacement>(totalCount);
                    combinedP.AddRange(main.Placements);
                    combinedP.AddRange(strip.Placements);
                    var combinedC = new List<(PreparedDesignVariant, double, double)>(totalCount);
                    combinedC.AddRange(main.Coords);
                    foreach (var (v, px, py) in strip.PlacedCoords)
                        combinedC.Add((v, px + stripX0, py));
                    bestMixed = new ContinuousLatticeResult(
                        combinedP, combinedC, main.UsedArea + strip.UsedArea,
                        printW + printH, false, IsSameOrientation: false, isUpright0, spec.IsTightNoRelaxation);
                }
            }
            else
            {
                double stripY0 = mainEval.MaxEndY + spacingMm;
                double remH = printH - stripY0;
                if (remH < orthoVar.BoxHeightMm - 1e-6 || printW < orthoVar.BoxWidthMm - 1e-6)
                    return;

                int stripAreaCap = Math.Min(remCap, (int)Math.Floor((printW * remH) / orthoArea) + 1);
                if (mainEval.PlacedCount + stripAreaCap <= bestCount)
                    return;

                var stripMarks = TranslateMarkZones(markZones, 0.0, -stripY0);
                var strip = BuildBestOrthoSubStrip(orthoVar, printW, remH, offsetX, offsetY + stripY0, stripMarks, spacingMm, remCap, isSharpRect, profileCache);
                int totalCount = mainEval.PlacedCount + strip.Placements.Count;
                if (strip.Placements.Count > 0 && totalCount > bestCount)
                {
                    var main = MaterializeRowLattice(
                        varA, varB, spec.StepX, spec.ShiftXB, spec.StepYAB, spec.StepYBA,
                        spec.StartRowB, centerLattice: false, maxColsOverride, maxRowsOverride,
                        printW, printH, offsetX, offsetY, markZones, maxItems);
                    totalCount = main.Placements.Count + strip.Placements.Count;
                    if (totalCount <= bestCount)
                        return;

                    bestCount = totalCount;
                    var combinedP = new List<NestedPlacement>(totalCount);
                    combinedP.AddRange(main.Placements);
                    combinedP.AddRange(strip.Placements);
                    var combinedC = new List<(PreparedDesignVariant, double, double)>(totalCount);
                    combinedC.AddRange(main.Coords);
                    foreach (var (v, px, py) in strip.PlacedCoords)
                        combinedC.Add((v, px, py + stripY0));
                    bestMixed = new ContinuousLatticeResult(
                        combinedP, combinedC, main.UsedArea + strip.UsedArea,
                        printW + printH, false, IsSameOrientation: false, isUpright0, spec.IsTightNoRelaxation);
                }
            }
        }

        // 1. Natural leftover margin after full main block
        TryCombo(0, 0, rightStrip: true);
        TryCombo(0, 0, rightStrip: false);

        // 2. Hold back 1 main column/row to open wider 90° strip if it gains >= +1 sticker
        if (spec.FullCols >= 2)
            TryCombo(spec.FullCols - 1, 0, rightStrip: true);

        int holdBackRows = spec.StepYAB <= 1e-6 ? spec.FullRows - 2 : spec.FullRows - 1;
        if (holdBackRows >= 1)
            TryCombo(0, holdBackRows, rightStrip: false);

        return bestMixed;
    }

    private static ContinuousLatticeResult? TryAugmentColumnLatticeWithOrthoStrip(
        PreparedDesignVariant varA,
        PreparedDesignVariant varB,
        PreparedDesignVariant orthoVar,
        CoupledColLatticeSpec spec,
        int baselineCount,
        double printW,
        double printH,
        double offsetX,
        double offsetY,
        List<MarkKeepOutShape> markZones,
        double spacingMm,
        int maxItems,
        bool isUpright0,
        bool isSharpRect,
        ConcurrentDictionary<(PolygonContactEnvelopes A, PolygonContactEnvelopes B, bool Vertical), ContactProfile1D>? profileCache = null)
    {
        ContinuousLatticeResult? bestMixed = null;
        int bestCount = baselineCount;
        double orthoArea = Math.Max(1e-3, orthoVar.PolygonAreaMm2);

        void TryCombo(int maxColsOverride, int maxRowsOverride, bool rightStrip)
        {
            var mainEval = EvaluateColLatticeMarkSafeCount(
                varA, varB, spec.StepY, spec.ShiftYB, spec.StepXAB, spec.StepXBA,
                spec.StartColB, centerLattice: false, printW, printH, markZones, maxItems,
                maxColsOverride, maxRowsOverride);
            if (mainEval.PlacedCount == 0 || mainEval.PlacedCount >= maxItems)
                return;

            int remCap = maxItems - mainEval.PlacedCount;
            if (rightStrip)
            {
                double stripX0 = mainEval.MaxEndX + spacingMm;
                double remW = printW - stripX0;
                if (remW < orthoVar.BoxWidthMm - 1e-6 || printH < orthoVar.BoxHeightMm - 1e-6)
                    return;

                int stripAreaCap = Math.Min(remCap, (int)Math.Floor((remW * printH) / orthoArea) + 1);
                if (mainEval.PlacedCount + stripAreaCap <= bestCount)
                    return;

                var stripMarks = TranslateMarkZones(markZones, -stripX0, 0.0);
                var strip = BuildBestOrthoSubStrip(orthoVar, remW, printH, offsetX + stripX0, offsetY, stripMarks, spacingMm, remCap, isSharpRect, profileCache);
                int totalCount = mainEval.PlacedCount + strip.Placements.Count;
                if (strip.Placements.Count > 0 && totalCount > bestCount)
                {
                    var main = MaterializeColumnLattice(
                        varA, varB, spec.StepY, spec.ShiftYB, spec.StepXAB, spec.StepXBA,
                        spec.StartColB, centerLattice: false, maxColsOverride, maxRowsOverride,
                        printW, printH, offsetX, offsetY, markZones, maxItems);
                    totalCount = main.Placements.Count + strip.Placements.Count;
                    if (totalCount <= bestCount)
                        return;

                    bestCount = totalCount;
                    var combinedP = new List<NestedPlacement>(totalCount);
                    combinedP.AddRange(main.Placements);
                    combinedP.AddRange(strip.Placements);
                    var combinedC = new List<(PreparedDesignVariant, double, double)>(totalCount);
                    combinedC.AddRange(main.Coords);
                    foreach (var (v, px, py) in strip.PlacedCoords)
                        combinedC.Add((v, px + stripX0, py));
                    bestMixed = new ContinuousLatticeResult(
                        combinedP, combinedC, main.UsedArea + strip.UsedArea,
                        printW + printH, false, IsSameOrientation: false, isUpright0, spec.IsTightNoRelaxation);
                }
            }
            else
            {
                double stripY0 = mainEval.MaxEndY + spacingMm;
                double remH = printH - stripY0;
                if (remH < orthoVar.BoxHeightMm - 1e-6 || printW < orthoVar.BoxWidthMm - 1e-6)
                    return;

                int stripAreaCap = Math.Min(remCap, (int)Math.Floor((printW * remH) / orthoArea) + 1);
                if (mainEval.PlacedCount + stripAreaCap <= bestCount)
                    return;

                var stripMarks = TranslateMarkZones(markZones, 0.0, -stripY0);
                var strip = BuildBestOrthoSubStrip(orthoVar, printW, remH, offsetX, offsetY + stripY0, stripMarks, spacingMm, remCap, isSharpRect, profileCache);
                int totalCount = mainEval.PlacedCount + strip.Placements.Count;
                if (strip.Placements.Count > 0 && totalCount > bestCount)
                {
                    var main = MaterializeColumnLattice(
                        varA, varB, spec.StepY, spec.ShiftYB, spec.StepXAB, spec.StepXBA,
                        spec.StartColB, centerLattice: false, maxColsOverride, maxRowsOverride,
                        printW, printH, offsetX, offsetY, markZones, maxItems);
                    totalCount = main.Placements.Count + strip.Placements.Count;
                    if (totalCount <= bestCount)
                        return;

                    bestCount = totalCount;
                    var combinedP = new List<NestedPlacement>(totalCount);
                    combinedP.AddRange(main.Placements);
                    combinedP.AddRange(strip.Placements);
                    var combinedC = new List<(PreparedDesignVariant, double, double)>(totalCount);
                    combinedC.AddRange(main.Coords);
                    foreach (var (v, px, py) in strip.PlacedCoords)
                        combinedC.Add((v, px, py + stripY0));
                    bestMixed = new ContinuousLatticeResult(
                        combinedP, combinedC, main.UsedArea + strip.UsedArea,
                        printW + printH, false, IsSameOrientation: false, isUpright0, spec.IsTightNoRelaxation);
                }
            }
        }

        TryCombo(0, 0, rightStrip: true);
        TryCombo(0, 0, rightStrip: false);

        int holdBackCols = spec.StepXAB <= 1e-6 ? spec.FullCols - 2 : spec.FullCols - 1;
        if (holdBackCols >= 1)
            TryCombo(holdBackCols, 0, rightStrip: true);

        if (spec.FullRows >= 2)
            TryCombo(0, spec.FullRows - 1, rightStrip: false);

        return bestMixed;
    }

    /// <summary>
    /// Tier 2: Pairwise 0°+180° Super-Tile builder for asymmetric contours (L-shapes, crescents, bottles, shoes).
    /// Finds the tightest vertical-contact and horizontal-contact (v0 + v180) pair, wraps each qualifying pair
    /// into a composite tile tiled by Tier 1 coupled lattices, recovers valid single half-tiles at sheet edges/marks,
    /// and optionally fills leftover right/top margin with a Tier 3 90° strip.
    /// </summary>
    private static ContinuousLatticeResult RunPairwiseSuperTileNesting(
        PreparedDesignVariant var0,
        PreparedDesignVariant var180,
        PreparedDesignVariant? orthoResidualVar,
        double printW,
        double printH,
        double offsetX,
        double offsetY,
        List<MarkKeepOutShape> markZones,
        double spacingMm,
        int maxItems,
        bool isUpright0,
        ConcurrentDictionary<(PolygonContactEnvelopes A, PolygonContactEnvelopes B, bool Vertical), ContactProfile1D>? profileCache = null)
    {
        var empty = new ContinuousLatticeResult(
            new List<NestedPlacement>(), new List<(PreparedDesignVariant, double, double)>(),
            0, double.MaxValue, true, IsSameOrientation: false, isUpright0, IsTightNoRelaxation: false);

        var env0 = var0.SpacingEnvelopes ??= BuildPolygonContactEnvelopes(var0.SpacingPolygonsMm);
        var env180 = var180.SpacingEnvelopes ??= BuildPolygonContactEnvelopes(var180.SpacingPolygonsMm);
        var exEnv0 = var0.ExactSpacingEnvelopes ??= BuildPolygonContactEnvelopes(var0.ExactSpacingPolygonsMm);
        var exEnv180 = var180.ExactSpacingEnvelopes ??= BuildPolygonContactEnvelopes(var180.ExactSpacingPolygonsMm);

        double singleBoxArea = var0.BoxWidthMm * var0.BoxHeightMm;
        double maxQualifyingPairArea = 1.88 * singleBoxArea;

        var candidatePairs = new List<(double Dx, double Dy, double Area)>(2);

        // 1) Best Vertical-contact pair (v180 seated above/into v0)
        {
            var profV = GetOrBuildContactProfile(profileCache, env0, env180, vertical: true, 0.25);
            double minDx = -var180.BoxWidthMm;
            double maxDx = var0.BoxWidthMm;
            double step = Math.Max(0.5, (maxDx - minDx) / 96.0);
            var rough = new List<(double Dx, double Area)>(4);

            void ProbeV(double dx)
            {
                double dy = profV.Query(dx);
                double pw = Math.Max(var0.BoxWidthMm, dx + var180.BoxWidthMm) - Math.Min(0.0, dx);
                double ph = Math.Max(var0.BoxHeightMm, dy + var180.BoxHeightMm) - Math.Min(0.0, dy);
                double area = pw * ph;
                rough.Add((dx, area));
            }

            ProbeV(0.0);
            for (double dx = minDx; dx <= maxDx + 1e-4; dx += step)
                ProbeV(dx);

            double bestDx = 0, bestDy = 0, bestArea = double.MaxValue;
            foreach (var r in rough.OrderBy(x => x.Area).Take(5))
            {
                double proxyDy = ComputeMinEnvelopeContactMm(env0.UpperX, env180.LowerX, r.Dx);
                double pw = Math.Max(var0.BoxWidthMm, r.Dx + var180.BoxWidthMm) - Math.Min(0.0, r.Dx);
                double ph = Math.Max(var0.BoxHeightMm, proxyDy + var180.BoxHeightMm) - Math.Min(0.0, proxyDy);
                double area = pw * ph;
                if (area < bestArea)
                {
                    bestArea = area;
                    bestDx = r.Dx;
                    bestDy = proxyDy;
                }
            }

            if (bestArea < maxQualifyingPairArea)
            {
                if (!ReferenceEquals(var0.SpacingPolygonsMm, var0.ExactSpacingPolygonsMm) ||
                    !ReferenceEquals(var180.SpacingPolygonsMm, var180.ExactSpacingPolygonsMm))
                {
                    bestDy = ComputeMinEnvelopeContactMm(exEnv0.UpperX, exEnv180.LowerX, bestDx);
                    double pw = Math.Max(var0.BoxWidthMm, bestDx + var180.BoxWidthMm) - Math.Min(0.0, bestDx);
                    double ph = Math.Max(var0.BoxHeightMm, bestDy + var180.BoxHeightMm) - Math.Min(0.0, bestDy);
                    bestArea = pw * ph;
                }
                candidatePairs.Add((bestDx, bestDy, bestArea));
            }
        }

        // 2) Best Horizontal-contact pair (v180 seated right/into v0)
        {
            var profH = GetOrBuildContactProfile(profileCache, env0, env180, vertical: false, 0.25);
            double minDy = -var180.BoxHeightMm;
            double maxDy = var0.BoxHeightMm;
            double step = Math.Max(0.5, (maxDy - minDy) / 96.0);
            var rough = new List<(double Dy, double Area)>(4);

            void ProbeH(double dy)
            {
                double dx = profH.Query(dy);
                double pw = Math.Max(var0.BoxWidthMm, dx + var180.BoxWidthMm) - Math.Min(0.0, dx);
                double ph = Math.Max(var0.BoxHeightMm, dy + var180.BoxHeightMm) - Math.Min(0.0, dy);
                double area = pw * ph;
                rough.Add((dy, area));
            }

            ProbeH(0.0);
            for (double dy = minDy; dy <= maxDy + 1e-4; dy += step)
                ProbeH(dy);

            double bestDx = 0, bestDy = 0, bestArea = double.MaxValue;
            foreach (var r in rough.OrderBy(x => x.Area).Take(5))
            {
                double proxyDx = ComputeMinEnvelopeContactMm(env0.RightY, env180.LeftY, r.Dy);
                double pw = Math.Max(var0.BoxWidthMm, proxyDx + var180.BoxWidthMm) - Math.Min(0.0, proxyDx);
                double ph = Math.Max(var0.BoxHeightMm, r.Dy + var180.BoxHeightMm) - Math.Min(0.0, r.Dy);
                double area = pw * ph;
                if (area < bestArea)
                {
                    bestArea = area;
                    bestDx = proxyDx;
                    bestDy = r.Dy;
                }
            }

            if (bestArea < maxQualifyingPairArea &&
                (candidatePairs.Count == 0 ||
                 Math.Abs(candidatePairs[0].Dx - bestDx) > 1.0 ||
                 Math.Abs(candidatePairs[0].Dy - bestDy) > 1.0))
            {
                if (!ReferenceEquals(var0.SpacingPolygonsMm, var0.ExactSpacingPolygonsMm) ||
                    !ReferenceEquals(var180.SpacingPolygonsMm, var180.ExactSpacingPolygonsMm))
                {
                    bestDx = ComputeMinEnvelopeContactMm(exEnv0.RightY, exEnv180.LeftY, bestDy);
                    double pw = Math.Max(var0.BoxWidthMm, bestDx + var180.BoxWidthMm) - Math.Min(0.0, bestDx);
                    double ph = Math.Max(var0.BoxHeightMm, bestDy + var180.BoxHeightMm) - Math.Min(0.0, bestDy);
                    bestArea = pw * ph;
                }
                candidatePairs.Add((bestDx, bestDy, bestArea));
            }
        }

        if (candidatePairs.Count == 0)
            return empty;

        ContinuousLatticeResult bestResult = empty;

        foreach (var (dxPair, dyPair, _) in candidatePairs)
        {
            double m0x = -Math.Min(0.0, dxPair);
            double m0y = -Math.Min(0.0, dyPair);
            double m1x = dxPair + m0x;
            double m1y = dyPair + m0y;
            double tileW = Math.Max(m0x + var0.BoxWidthMm, m1x + var180.BoxWidthMm);
            double tileH = Math.Max(m0y + var0.BoxHeightMm, m1y + var180.BoxHeightMm);

            var combinedSpacing = BuildSuperTileSpacingPolygons(var0.SpacingPolygonsMm, m0x, m0y, var180.SpacingPolygonsMm, m1x, m1y);
            if (combinedSpacing.Count == 0)
                continue;

            var combinedExactSpacing =
                ReferenceEquals(var0.SpacingPolygonsMm, var0.ExactSpacingPolygonsMm) &&
                ReferenceEquals(var180.SpacingPolygonsMm, var180.ExactSpacingPolygonsMm)
                    ? combinedSpacing
                    : BuildSuperTileSpacingPolygons(var0.ExactSpacingPolygonsMm, m0x, m0y, var180.ExactSpacingPolygonsMm, m1x, m1y);
            if (combinedExactSpacing.Count == 0)
                combinedExactSpacing = combinedSpacing;

            var superEnv = BuildPolygonContactEnvelopes(combinedSpacing);
            var superExEnv = ReferenceEquals(combinedSpacing, combinedExactSpacing)
                ? superEnv
                : BuildPolygonContactEnvelopes(combinedExactSpacing);

            var superVar = new PreparedDesignVariant
            {
                Design = var0.Design,
                RotationDegrees = var0.RotationDegrees,
                BoxMinX = 0,
                BoxMinY = 0,
                BoxWidthMm = tileW,
                BoxHeightMm = tileH,
                RotArtWidthMm = tileW,
                RotArtHeightMm = tileH,
                PolygonAreaMm2 = var0.PolygonAreaMm2 + var180.PolygonAreaMm2,
                SpacingPolygonAreaMm2 = var0.SpacingPolygonAreaMm2 + var180.SpacingPolygonAreaMm2,
                NormalizedPolygonsMm = combinedSpacing,
                SpacingPolygonsMm = combinedSpacing,
                ExactSpacingPolygonsMm = combinedExactSpacing,
                MarkReservePolygonsMm = combinedSpacing,
                SpacingEnvelopes = superEnv,
                ExactSpacingEnvelopes = superExEnv
            };

            // Evaluate row-tiled and column-tiled lattices of the SuperTile
            var rowSpec = FindBestCoupledRowLattice(superVar, superVar, printW, printH, markZones, spacingMm, maxItems, isSharpRect: false, profileCache);
            var colSpec = FindBestCoupledColumnLattice(superVar, superVar, printW, printH, markZones, spacingMm, maxItems, isSharpRect: false, profileCache);

            void EvalSuperRow(bool center)
            {
                var res = MaterializeSuperTileRowLattice(
                    var0, var180, m0x, m0y, m1x, m1y, tileW, tileH,
                    rowSpec, center, orthoResidualVar, printW, printH, offsetX, offsetY, markZones, spacingMm, maxItems, isUpright0, profileCache);
                if (res.Placements.Count > bestResult.Placements.Count ||
                    (res.Placements.Count == bestResult.Placements.Count && res.LatticeExtentMm < bestResult.LatticeExtentMm - 0.05))
                {
                    bestResult = res;
                }
            }

            void EvalSuperCol(bool center)
            {
                var res = MaterializeSuperTileColLattice(
                    var0, var180, m0x, m0y, m1x, m1y, tileW, tileH,
                    colSpec, center, orthoResidualVar, printW, printH, offsetX, offsetY, markZones, spacingMm, maxItems, isUpright0, profileCache);
                if (res.Placements.Count > bestResult.Placements.Count ||
                    (res.Placements.Count == bestResult.Placements.Count && res.LatticeExtentMm < bestResult.LatticeExtentMm - 0.05))
                {
                    bestResult = res;
                }
            }

            EvalSuperRow(center: true);
            EvalSuperRow(center: false);
            EvalSuperCol(center: true);
            EvalSuperCol(center: false);
        }

        return bestResult;
    }

    private static List<List<PointMm>> BuildSuperTileSpacingPolygons(
        List<List<PointMm>> polys0, double dx0, double dy0,
        List<List<PointMm>> polys1, double dx1, double dy1)
    {
        var subject = new Paths64(polys0.Count + polys1.Count);
        static void AddShifted(Paths64 target, List<List<PointMm>> polys, double dx, double dy)
        {
            foreach (var poly in polys)
            {
                if (poly.Count < 3) continue;
                var p64 = new Path64(poly.Count);
                foreach (var pt in poly)
                    p64.Add(new Point64((long)Math.Round((pt.X + dx) * HighPrecScale), (long)Math.Round((pt.Y + dy) * HighPrecScale)));
                if (Clipper.Area(p64) < 0)
                    p64.Reverse();
                target.Add(p64);
            }
        }

        AddShifted(subject, polys0, dx0, dy0);
        AddShifted(subject, polys1, dx1, dy1);
        if (subject.Count == 0)
            return new List<List<PointMm>>();

        var unioned = Clipper.Union(subject, FillRule.Positive);
        var result = new List<List<PointMm>>(unioned.Count);
        foreach (var path in unioned)
        {
            if (path.Count < 3 || Clipper.Area(path) <= 0)
                continue;
            var pts = new List<PointMm>(path.Count);
            foreach (var pt in path)
                pts.Add(new PointMm(pt.X / HighPrecScale, pt.Y / HighPrecScale));
            result.Add(pts);
        }
        return result;
    }

    private static ContinuousLatticeResult MaterializeSuperTileRowLattice(
        PreparedDesignVariant var0,
        PreparedDesignVariant var180,
        double m0x, double m0y,
        double m1x, double m1y,
        double tileW, double tileH,
        CoupledRowLatticeSpec spec,
        bool centerLattice,
        PreparedDesignVariant? orthoResidualVar,
        double printW,
        double printH,
        double offsetX,
        double offsetY,
        List<MarkKeepOutShape> markZones,
        double spacingMm,
        int maxItems,
        bool isUpright0,
        ConcurrentDictionary<(PolygonContactEnvelopes A, PolygonContactEnvelopes B, bool Vertical), ContactProfile1D>? profileCache = null)
    {
        var placements = new List<NestedPlacement>();
        var coords = new List<(PreparedDesignVariant, double, double)>();
        double usedArea = 0;

        // Compute main lattice extent for centering
        double simMaxX = 0, simMaxY = 0;
        {
            double sy = 0;
            bool rowB = spec.StartRowB;
            int g = 0;
            while (g++ < 2000 && sy + tileH <= printH + 1e-6)
            {
                double sx = rowB ? spec.ShiftXB : 0.0;
                if (sx + tileW <= printW + 1e-6)
                {
                    int cols = (int)Math.Floor((printW - tileW - sx + 1e-6) / spec.StepX) + 1;
                    simMaxX = Math.Max(simMaxX, sx + (cols - 1) * spec.StepX + tileW);
                    simMaxY = Math.Max(simMaxY, sy + tileH);
                }
                double dy = rowB ? spec.StepYBA : spec.StepYAB;
                if (dy < 1e-6) break;
                sy += dy;
                rowB = !rowB;
            }
        }

        double originX = centerLattice && simMaxX > 0 ? Math.Max(0.0, (printW - simMaxX) * 0.5) : 0.0;
        double originY = centerLattice && simMaxY > 0 ? Math.Max(0.0, (printH - simMaxY) * 0.5) : 0.0;
        double actualMaxX = 0, actualMaxY = 0;

        void TryAddMember(PreparedDesignVariant mv, double mx, double my)
        {
            if (placements.Count >= maxItems) return;
            if (mx < -1e-6 || my < -1e-6 || mx + mv.BoxWidthMm > printW + 1e-6 || my + mv.BoxHeightMm > printH + 1e-6)
                return;
            double cmx = Math.Max(0.0, mx);
            double cmy = Math.Max(0.0, my);
            if (OverlapsMarkZones(mv, cmx, cmy, markZones))
                return;
            placements.Add(CreatePlacement(mv, cmx + offsetX, cmy + offsetY));
            coords.Add((mv, cmx, cmy));
            usedArea += mv.PolygonAreaMm2;
            actualMaxX = Math.Max(actualMaxX, cmx + mv.BoxWidthMm);
            actualMaxY = Math.Max(actualMaxY, cmy + mv.BoxHeightMm);
        }

        // Extend by 1 tile before/after sheet bounds so single valid half-tiles at edges are recovered cleanly
        double prevStepY = spec.StartRowB ? spec.StepYAB : spec.StepYBA;
        double curY = originY - prevStepY;
        bool isRowB = !spec.StartRowB;
        int guard = 0;
        while (placements.Count < maxItems && guard++ < 2000 && curY <= printH + 1e-6)
        {
            double baseX = originX + (isRowB ? spec.ShiftXB : 0.0);
            for (double tx = baseX - spec.StepX; tx <= printW + 1e-6 && placements.Count < maxItems; tx += spec.StepX)
            {
                TryAddMember(var0, tx + m0x, curY + m0y);
                TryAddMember(var180, tx + m1x, curY + m1y);
            }

            double dy = isRowB ? spec.StepYBA : spec.StepYAB;
            if (dy < 1e-6) break;
            curY += dy;
            isRowB = !isRowB;
        }

        if (!centerLattice && orthoResidualVar != null && placements.Count > 0 && placements.Count < maxItems)
            AppendBestOrthoRemainderStrip(orthoResidualVar, actualMaxX, actualMaxY, printW, printH, offsetX, offsetY, markZones, spacingMm, maxItems, placements, coords, ref usedArea, profileCache);

        return new ContinuousLatticeResult(
            placements, coords, usedArea, actualMaxX + actualMaxY, centerLattice, IsSameOrientation: false, isUpright0, IsTightNoRelaxation: false);
    }

    private static ContinuousLatticeResult MaterializeSuperTileColLattice(
        PreparedDesignVariant var0,
        PreparedDesignVariant var180,
        double m0x, double m0y,
        double m1x, double m1y,
        double tileW, double tileH,
        CoupledColLatticeSpec spec,
        bool centerLattice,
        PreparedDesignVariant? orthoResidualVar,
        double printW,
        double printH,
        double offsetX,
        double offsetY,
        List<MarkKeepOutShape> markZones,
        double spacingMm,
        int maxItems,
        bool isUpright0,
        ConcurrentDictionary<(PolygonContactEnvelopes A, PolygonContactEnvelopes B, bool Vertical), ContactProfile1D>? profileCache = null)
    {
        var placements = new List<NestedPlacement>();
        var coords = new List<(PreparedDesignVariant, double, double)>();
        double usedArea = 0;

        double simMaxX = 0, simMaxY = 0;
        {
            double sx = 0;
            bool colB = spec.StartColB;
            int g = 0;
            while (g++ < 2000 && sx + tileW <= printW + 1e-6)
            {
                double sy = colB ? spec.ShiftYB : 0.0;
                if (sy + tileH <= printH + 1e-6)
                {
                    int rows = (int)Math.Floor((printH - tileH - sy + 1e-6) / spec.StepY) + 1;
                    simMaxX = Math.Max(simMaxX, sx + tileW);
                    simMaxY = Math.Max(simMaxY, sy + (rows - 1) * spec.StepY + tileH);
                }
                double dx = colB ? spec.StepXBA : spec.StepXAB;
                if (dx < 1e-6) break;
                sx += dx;
                colB = !colB;
            }
        }

        double originX = centerLattice && simMaxX > 0 ? Math.Max(0.0, (printW - simMaxX) * 0.5) : 0.0;
        double originY = centerLattice && simMaxY > 0 ? Math.Max(0.0, (printH - simMaxY) * 0.5) : 0.0;
        double actualMaxX = 0, actualMaxY = 0;

        void TryAddMember(PreparedDesignVariant mv, double mx, double my)
        {
            if (placements.Count >= maxItems) return;
            if (mx < -1e-6 || my < -1e-6 || mx + mv.BoxWidthMm > printW + 1e-6 || my + mv.BoxHeightMm > printH + 1e-6)
                return;
            double cmx = Math.Max(0.0, mx);
            double cmy = Math.Max(0.0, my);
            if (OverlapsMarkZones(mv, cmx, cmy, markZones))
                return;
            placements.Add(CreatePlacement(mv, cmx + offsetX, cmy + offsetY));
            coords.Add((mv, cmx, cmy));
            usedArea += mv.PolygonAreaMm2;
            actualMaxX = Math.Max(actualMaxX, cmx + mv.BoxWidthMm);
            actualMaxY = Math.Max(actualMaxY, cmy + mv.BoxHeightMm);
        }

        double prevStepX = spec.StartColB ? spec.StepXAB : spec.StepXBA;
        double curX = originX - prevStepX;
        bool isColB = !spec.StartColB;
        int guard = 0;
        while (placements.Count < maxItems && guard++ < 2000 && curX <= printW + 1e-6)
        {
            double baseY = originY + (isColB ? spec.ShiftYB : 0.0);
            for (double ty = baseY - spec.StepY; ty <= printH + 1e-6 && placements.Count < maxItems; ty += spec.StepY)
            {
                TryAddMember(var0, curX + m0x, ty + m0y);
                TryAddMember(var180, curX + m1x, ty + m1y);
            }

            double dx = isColB ? spec.StepXBA : spec.StepXAB;
            if (dx < 1e-6) break;
            curX += dx;
            isColB = !isColB;
        }

        if (!centerLattice && orthoResidualVar != null && placements.Count > 0 && placements.Count < maxItems)
            AppendBestOrthoRemainderStrip(orthoResidualVar, actualMaxX, actualMaxY, printW, printH, offsetX, offsetY, markZones, spacingMm, maxItems, placements, coords, ref usedArea, profileCache);

        return new ContinuousLatticeResult(
            placements, coords, usedArea, actualMaxX + actualMaxY, centerLattice, IsSameOrientation: false, isUpright0, IsTightNoRelaxation: false);
    }

    private static void AppendBestOrthoRemainderStrip(
        PreparedDesignVariant orthoVar,
        double actualMaxX,
        double actualMaxY,
        double printW,
        double printH,
        double offsetX,
        double offsetY,
        List<MarkKeepOutShape> markZones,
        double spacingMm,
        int maxItems,
        List<NestedPlacement> placements,
        List<(PreparedDesignVariant Variant, double Px, double Py)> coords,
        ref double usedArea,
        ConcurrentDictionary<(PolygonContactEnvelopes A, PolygonContactEnvelopes B, bool Vertical), ContactProfile1D>? profileCache = null)
    {
        int remCap = maxItems - placements.Count;
        if (remCap <= 0) return;

        ContinuousLatticeResult? rightStrip = null;
        double stripX0 = actualMaxX + spacingMm;
        if (printW - stripX0 >= orthoVar.BoxWidthMm - 1e-6 && printH >= orthoVar.BoxHeightMm - 1e-6)
        {
            var rMarks = TranslateMarkZones(markZones, -stripX0, 0.0);
            rightStrip = BuildBestOrthoSubStrip(orthoVar, printW - stripX0, printH, offsetX + stripX0, offsetY, rMarks, spacingMm, remCap, isSharpRect: false, profileCache);
        }

        ContinuousLatticeResult? topStrip = null;
        double stripY0 = actualMaxY + spacingMm;
        if (printH - stripY0 >= orthoVar.BoxHeightMm - 1e-6 && printW >= orthoVar.BoxWidthMm - 1e-6)
        {
            var tMarks = TranslateMarkZones(markZones, 0.0, -stripY0);
            topStrip = BuildBestOrthoSubStrip(orthoVar, printW, printH - stripY0, offsetX, offsetY + stripY0, tMarks, spacingMm, remCap, isSharpRect: false, profileCache);
        }

        int rCount = rightStrip?.Placements.Count ?? 0;
        int tCount = topStrip?.Placements.Count ?? 0;
        if (rCount == 0 && tCount == 0) return;

        if (rCount >= tCount && rightStrip != null)
        {
            placements.AddRange(rightStrip.Placements);
            foreach (var (v, px, py) in rightStrip.PlacedCoords)
                coords.Add((v, px + stripX0, py));
            usedArea += rightStrip.UsedArea;
        }
        else if (topStrip != null)
        {
            placements.AddRange(topStrip.Placements);
            foreach (var (v, px, py) in topStrip.PlacedCoords)
                coords.Add((v, px, py + stripY0));
            usedArea += topStrip.UsedArea;
        }
    }

    private static PolygonContactEnvelopes BuildPolygonContactEnvelopes(IReadOnlyList<List<PointMm>> polys)
    {
        double minX = double.MaxValue, maxX = double.MinValue;
        double minY = double.MaxValue, maxY = double.MinValue;

        var xSegs = new List<(double A0, double A1, double V0, double V1, double Slope)>();
        var ySegs = new List<(double A0, double A1, double V0, double V1, double Slope)>();
        const double eps = 1e-7;

        for (int pi = 0; pi < polys.Count; pi++)
        {
            var poly = polys[pi];
            int n = poly.Count;
            if (n < 3) continue;

            for (int i = 0; i < n; i++)
            {
                var p0 = poly[i];
                var p1 = poly[(i + 1) % n];

                if (p0.X < minX) minX = p0.X;
                if (p0.X > maxX) maxX = p0.X;
                if (p0.Y < minY) minY = p0.Y;
                if (p0.Y > maxY) maxY = p0.Y;

                double dx = p1.X - p0.X;
                if (Math.Abs(dx) > eps)
                {
                    if (dx > 0)
                        xSegs.Add((p0.X, p1.X, p0.Y, p1.Y, (p1.Y - p0.Y) / dx));
                    else
                        xSegs.Add((p1.X, p0.X, p1.Y, p0.Y, (p0.Y - p1.Y) / (-dx)));
                }

                double dy = p1.Y - p0.Y;
                if (Math.Abs(dy) > eps)
                {
                    if (dy > 0)
                        ySegs.Add((p0.Y, p1.Y, p0.X, p1.X, (p1.X - p0.X) / dy));
                    else
                        ySegs.Add((p1.Y, p0.Y, p1.X, p0.X, (p0.X - p1.X) / (-dy)));
                }
            }
        }

        if (minX > maxX)
            return new PolygonContactEnvelopes
            {
                UpperX = Array.Empty<EnvelopeSeg>(),
                LowerX = Array.Empty<EnvelopeSeg>(),
                RightY = Array.Empty<EnvelopeSeg>(),
                LeftY = Array.Empty<EnvelopeSeg>(),
                MinX = 0,
                MaxX = 0,
                MinY = 0,
                MaxY = 0
            };

        var (upperX, lowerX) = BuildAxisEnvelopePair(xSegs);
        var (rightY, leftY) = BuildAxisEnvelopePair(ySegs);

        return new PolygonContactEnvelopes
        {
            UpperX = upperX,
            LowerX = lowerX,
            RightY = rightY,
            LeftY = leftY,
            MinX = minX,
            MaxX = maxX,
            MinY = minY,
            MaxY = maxY
        };
    }

    private static (EnvelopeSeg[] Upper, EnvelopeSeg[] Lower) BuildAxisEnvelopePair(
        List<(double A0, double A1, double V0, double V1, double Slope)> segs)
    {
        if (segs.Count == 0)
            return (Array.Empty<EnvelopeSeg>(), Array.Empty<EnvelopeSeg>());

        static double EvalSeg(in (double A0, double A1, double V0, double V1, double Slope) s, double a)
        {
            if (a <= s.A0) return s.V0;
            if (a >= s.A1) return s.V1;
            return s.V0 + (a - s.A0) * s.Slope;
        }

        segs.Sort(static (a, b) => a.A0.CompareTo(b.A0));

        var coords = new double[segs.Count * 2];
        for (int i = 0; i < segs.Count; i++)
        {
            coords[2 * i] = segs[i].A0;
            coords[2 * i + 1] = segs[i].A1;
        }
        Array.Sort(coords);

        var upperOut = new List<(EnvelopeSeg Seg, int SrcIdx)>(segs.Count);
        var lowerOut = new List<(EnvelopeSeg Seg, int SrcIdx)>(segs.Count);

        static void AppendPiece(List<(EnvelopeSeg Seg, int SrcIdx)> dst, double a0, double a1, double v0, double v1, double slope, int srcIdx)
        {
            if (a1 - a0 <= 1e-9)
                return;

            if (dst.Count > 0 && dst[^1].SrcIdx == srcIdx && srcIdx >= 0 && Math.Abs(dst[^1].Seg.A1 - a0) <= 1e-10)
            {
                var prev = dst[^1].Seg;
                dst[^1] = (new EnvelopeSeg(prev.A0, a1, prev.V0, v1, prev.Slope), srcIdx);
            }
            else
            {
                dst.Add((new EnvelopeSeg(a0, a1, v0, v1, slope), srcIdx));
            }
        }

        var active = new List<int>(16);
        int nextSeg = 0;

        for (int c = 0; c + 1 < coords.Length; c++)
        {
            double slabLo = coords[c];
            double slabHi = coords[c + 1];
            if (slabHi - slabLo <= 1e-9)
                continue;

            double slabMid = 0.5 * (slabLo + slabHi);
            while (nextSeg < segs.Count && segs[nextSeg].A0 <= slabMid)
            {
                if (segs[nextSeg].A1 >= slabMid)
                    active.Add(nextSeg);
                nextSeg++;
            }

            for (int i = active.Count - 1; i >= 0; i--)
            {
                if (segs[active[i]].A1 < slabMid)
                {
                    active[i] = active[^1];
                    active.RemoveAt(active.Count - 1);
                }
            }

            int k = active.Count;
            if (k == 0)
                continue;

            if (k == 1)
            {
                int id = active[0];
                var s = segs[id];
                double vLo = EvalSeg(s, slabLo);
                double vHi = EvalSeg(s, slabHi);
                AppendPiece(upperOut, slabLo, slabHi, vLo, vHi, s.Slope, id);
                AppendPiece(lowerOut, slabLo, slabHi, vLo, vHi, s.Slope, id);
                continue;
            }

            // Fast O(K) single-winner dominance check for Upper & Lower envelopes
            int winMaxMid = active[0];
            int winMinMid = active[0];
            double bestMaxMid = EvalSeg(segs[winMaxMid], slabMid);
            double bestMinMid = bestMaxMid;
            for (int i = 1; i < k; i++)
            {
                int id = active[i];
                double vm = EvalSeg(segs[id], slabMid);
                if (vm > bestMaxMid) { bestMaxMid = vm; winMaxMid = id; }
                if (vm < bestMinMid) { bestMinMid = vm; winMinMid = id; }
            }

            var sMax = segs[winMaxMid];
            double uMaxLo = EvalSeg(sMax, slabLo);
            double uMaxHi = EvalSeg(sMax, slabHi);
            bool maxDominates = true;
            for (int i = 0; i < k; i++)
            {
                int id = active[i];
                if (id == winMaxMid) continue;
                var o = segs[id];
                if (EvalSeg(o, slabLo) > uMaxLo + 1e-10 || EvalSeg(o, slabHi) > uMaxHi + 1e-10)
                {
                    maxDominates = false;
                    break;
                }
            }

            if (maxDominates)
                AppendPiece(upperOut, slabLo, slabHi, uMaxLo, uMaxHi, sMax.Slope, winMaxMid);
            else
                AppendHullEnvelopeOnSlab(segs, active, slabLo, slabHi, upper: true, upperOut);

            var sMin = segs[winMinMid];
            double lMinLo = EvalSeg(sMin, slabLo);
            double lMinHi = EvalSeg(sMin, slabHi);
            bool minDominates = true;
            for (int i = 0; i < k; i++)
            {
                int id = active[i];
                if (id == winMinMid) continue;
                var o = segs[id];
                if (EvalSeg(o, slabLo) < lMinLo - 1e-10 || EvalSeg(o, slabHi) < lMinHi - 1e-10)
                {
                    minDominates = false;
                    break;
                }
            }

            if (minDominates)
                AppendPiece(lowerOut, slabLo, slabHi, lMinLo, lMinHi, sMin.Slope, winMinMid);
            else
                AppendHullEnvelopeOnSlab(segs, active, slabLo, slabHi, upper: false, lowerOut);
        }

        static EnvelopeSeg[] ToArray(List<(EnvelopeSeg Seg, int SrcIdx)> list)
        {
            var arr = new EnvelopeSeg[list.Count];
            for (int i = 0; i < list.Count; i++)
                arr[i] = list[i].Seg;
            return arr;
        }

        return (ToArray(upperOut), ToArray(lowerOut));
    }

    private static void AppendHullEnvelopeOnSlab(
        List<(double A0, double A1, double V0, double V1, double Slope)> segs,
        List<int> active,
        double slabLo,
        double slabHi,
        bool upper,
        List<(EnvelopeSeg Seg, int SrcIdx)> dst)
    {
        double slabW = slabHi - slabLo;
        double slabMid = 0.5 * (slabLo + slabHi);
        var lines = new List<(int SrcIdx, double Y0, double Slope)>(active.Count);
        for (int i = 0; i < active.Count; i++)
        {
            int id = active[i];
            var s = segs[id];
            double y0 = slabLo <= s.A0 ? s.V0 : (slabLo >= s.A1 ? s.V1 : s.V0 + (slabLo - s.A0) * s.Slope);
            lines.Add((id, y0, s.Slope));
        }

        // Upper: ascending slope (hull moves up as t increases). Lower: descending slope.
        lines.Sort((a, b) =>
        {
            int cmp = upper ? a.Slope.CompareTo(b.Slope) : b.Slope.CompareTo(a.Slope);
            if (cmp != 0) return cmp;
            double ya = a.Y0 + a.Slope * (slabMid - slabLo);
            double yb = b.Y0 + b.Slope * (slabMid - slabLo);
            return upper ? yb.CompareTo(ya) : ya.CompareTo(yb);
        });

        static double IntersectT((int SrcIdx, double Y0, double Slope) a, (int SrcIdx, double Y0, double Slope) b)
            => (a.Y0 - b.Y0) / (b.Slope - a.Slope);

        var hull = new List<(int SrcIdx, double Y0, double Slope)>(lines.Count);
        foreach (var line in lines)
        {
            if (hull.Count > 0 && Math.Abs(hull[^1].Slope - line.Slope) <= 1e-12)
                continue;

            while (hull.Count >= 2)
            {
                double tPrev = IntersectT(hull[^2], hull[^1]);
                double tNew = IntersectT(hull[^1], line);
                if (tNew <= tPrev + 1e-11)
                    hull.RemoveAt(hull.Count - 1);
                else
                    break;
            }
            hull.Add(line);
        }

        // Advance to the line active at t = 0
        int start = 0;
        while (start + 1 < hull.Count && IntersectT(hull[start], hull[start + 1]) <= 1e-11)
            start++;

        double curT = 0.0;
        for (int i = start; i < hull.Count && curT < slabW - 1e-9; i++)
        {
            var cur = hull[i];
            double nextT = slabW;
            if (i + 1 < hull.Count)
            {
                double tCross = IntersectT(cur, hull[i + 1]);
                if (tCross < nextT) nextT = tCross;
            }

            if (nextT > curT + 1e-9)
            {
                double a0 = slabLo + curT;
                double a1 = slabLo + nextT;
                double v0 = cur.Y0 + cur.Slope * curT;
                double v1 = cur.Y0 + cur.Slope * nextT;
                if (dst.Count > 0 && dst[^1].SrcIdx == cur.SrcIdx && Math.Abs(dst[^1].Seg.A1 - a0) <= 1e-10)
                {
                    var prev = dst[^1].Seg;
                    dst[^1] = (new EnvelopeSeg(prev.A0, a1, prev.V0, v1, prev.Slope), cur.SrcIdx);
                }
                else
                {
                    dst.Add((new EnvelopeSeg(a0, a1, v0, v1, cur.Slope), cur.SrcIdx));
                }
                curT = nextT;
            }
        }
    }

    private static double ComputeMinEnvelopeContactMm(
        EnvelopeSeg[] maxEnvA,
        EnvelopeSeg[] minEnvB,
        double offsetB)
    {
        int nA = maxEnvA.Length;
        int nB = minEnvB.Length;
        if (nA == 0 || nB == 0)
            return 0.0;

        const double eps = 1e-7;
        if (maxEnvA[^1].A1 <= minEnvB[0].A0 + offsetB + eps ||
            minEnvB[^1].A1 + offsetB <= maxEnvA[0].A0 + eps)
            return 0.0;

        double maxD = 0.0;
        int i = 0, j = 0;

        while (i < nA && j < nB)
        {
            var a = maxEnvA[i];
            var b = minEnvB[j];
            double b0 = b.A0 + offsetB;
            double b1 = b.A1 + offsetB;

            double lo = a.A0 > b0 ? a.A0 : b0;
            double hi = a.A1 < b1 ? a.A1 : b1;

            if (hi - lo > eps)
            {
                double aLo = lo == a.A0 ? a.V0 : a.V0 + (lo - a.A0) * a.Slope;
                double bLo = lo == b0 ? b.V0 : b.V0 + (lo - b0) * b.Slope;
                double dLo = aLo - bLo;
                if (dLo > maxD) maxD = dLo;

                double aHi = hi == a.A1 ? a.V1 : a.V0 + (hi - a.A0) * a.Slope;
                double bHi = hi == b1 ? b.V1 : b.V0 + (hi - b0) * b.Slope;
                double dHi = aHi - bHi;
                if (dHi > maxD) maxD = dHi;
            }

            if (a.A1 <= b1)
                i++;
            else
                j++;
        }

        return maxD;
    }

    /// <summary>
    /// Exact continuous O(N*M) piecewise-linear horizontal contact solver:
    /// Returns the smallest ΔX &gt;= 0 such that <paramref name="rightPolys"/> translated by (ΔX, <paramref name="rightOffsetY"/>)
    /// is interior-disjoint from <paramref name="leftPolys"/> at (0, 0).
    /// </summary>
    private static double ComputeMinHorizontalContactMm(
        IReadOnlyList<List<PointMm>> leftPolys,
        IReadOnlyList<List<PointMm>> rightPolys,
        double rightOffsetY)
    {
        double maxDx = 0.0;
        const double eps = 1e-7;

        for (int li = 0; li < leftPolys.Count; li++)
        {
            var polyA = leftPolys[li];
            int nA = polyA.Count;
            if (nA < 3) continue;

            for (int i = 0; i < nA; i++)
            {
                var a0 = polyA[i];
                var a1 = polyA[(i + 1) % nA];
                double ayMin = Math.Min(a0.Y, a1.Y);
                double ayMax = Math.Max(a0.Y, a1.Y);
                if (ayMax - ayMin <= eps)
                    continue;
                double aDy = a1.Y - a0.Y;

                for (int ri = 0; ri < rightPolys.Count; ri++)
                {
                    var polyB = rightPolys[ri];
                    int nB = polyB.Count;
                    if (nB < 3) continue;

                    for (int j = 0; j < nB; j++)
                    {
                        var b0 = polyB[j];
                        var b1 = polyB[(j + 1) % nB];
                        double by0 = b0.Y + rightOffsetY;
                        double by1 = b1.Y + rightOffsetY;
                        double byMin = Math.Min(by0, by1);
                        double byMax = Math.Max(by0, by1);
                        if (byMax - byMin <= eps)
                            continue;

                        double yLo = Math.Max(ayMin, byMin);
                        double yHi = Math.Min(ayMax, byMax);
                        if (yHi - yLo <= eps)
                            continue;

                        double bDy = by1 - by0;
                        double axLo = a0.X + (yLo - a0.Y) / aDy * (a1.X - a0.X);
                        double bxLo = b0.X + (yLo - by0) / bDy * (b1.X - b0.X);
                        double dxLo = axLo - bxLo;
                        if (dxLo > maxDx) maxDx = dxLo;

                        double axHi = a0.X + (yHi - a0.Y) / aDy * (a1.X - a0.X);
                        double bxHi = b0.X + (yHi - by0) / bDy * (b1.X - b0.X);
                        double dxHi = axHi - bxHi;
                        if (dxHi > maxDx) maxDx = dxHi;
                    }
                }
            }
        }

        return maxDx;
    }

    /// <summary>
    /// Exact continuous O(N*M) piecewise-linear vertical contact solver:
    /// Returns the smallest ΔY &gt;= 0 such that <paramref name="topPolys"/> translated by (<paramref name="topOffsetX"/>, ΔY)
    /// is interior-disjoint from <paramref name="bottomPolys"/> at (0, 0).
    /// </summary>
    private static double ComputeMinVerticalContactMm(
        IReadOnlyList<List<PointMm>> bottomPolys,
        IReadOnlyList<List<PointMm>> topPolys,
        double topOffsetX)
    {
        double maxDy = 0.0;
        const double eps = 1e-7;

        for (int bi = 0; bi < bottomPolys.Count; bi++)
        {
            var polyA = bottomPolys[bi];
            int nA = polyA.Count;
            if (nA < 3) continue;

            for (int i = 0; i < nA; i++)
            {
                var a0 = polyA[i];
                var a1 = polyA[(i + 1) % nA];
                double axMin = Math.Min(a0.X, a1.X);
                double axMax = Math.Max(a0.X, a1.X);
                if (axMax - axMin <= eps)
                    continue;
                double aDx = a1.X - a0.X;

                for (int ti = 0; ti < topPolys.Count; ti++)
                {
                    var polyB = topPolys[ti];
                    int nB = polyB.Count;
                    if (nB < 3) continue;

                    for (int j = 0; j < nB; j++)
                    {
                        var b0 = polyB[j];
                        var b1 = polyB[(j + 1) % nB];
                        double bx0 = b0.X + topOffsetX;
                        double bx1 = b1.X + topOffsetX;
                        double bxMin = Math.Min(bx0, bx1);
                        double bxMax = Math.Max(bx0, bx1);
                        if (bxMax - bxMin <= eps)
                            continue;

                        double xLo = Math.Max(axMin, bxMin);
                        double xHi = Math.Min(axMax, bxMax);
                        if (xHi - xLo <= eps)
                            continue;

                        double bDx = bx1 - bx0;
                        double ayLo = a0.Y + (xLo - a0.X) / aDx * (a1.Y - a0.Y);
                        double byLo = b0.Y + (xLo - bx0) / bDx * (b1.Y - b0.Y);
                        double dyLo = ayLo - byLo;
                        if (dyLo > maxDy) maxDy = dyLo;

                        double ayHi = a0.Y + (xHi - a0.X) / aDx * (a1.Y - a0.Y);
                        double byHi = b0.Y + (xHi - bx0) / bDx * (b1.Y - b0.Y);
                        double dyHi = ayHi - byHi;
                        if (dyHi > maxDy) maxDy = dyHi;
                    }
                }
            }
        }

        return maxDy;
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
        int workerCount,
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
                singleList, singleCache, printW, printH, offsetX, offsetY, markZones, gridCellMm, padCells, spacing, maxItems: sheetCap, workerCount, cancellationToken);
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
                        minStarts, cancellationToken, out var bestVar, out int bestGx, out int bestGy, variantParallelism: workerCount))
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
                    if (TryFindBestBitboardSlot(probeBoard, gridW, gridH, variants, printW, printH, gridCellMm, markZones, leftFirst: false, null, cancellationToken, out _, out _, out _, variantParallelism: workerCount))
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
        out int bestGy,
        int variantParallelism = 1)
    {
        bestVariant = variants[0];
        bestGx = 0;
        bestGy = 0;
        double bestScore = double.MaxValue;
        bool found = false;
        bool isLargeGrid = (long)gridW * gridH > 200_000;

        (bool Found, double Score, int Gx, int Gy) ScanVariant(int vi, long[]? sharedBestBits)
        {
            var v = variants[vi];
            if (v.BitMaskRows == null || v.BoxWidthMm > printW + 1e-6 || v.BoxHeightMm > printH + 1e-6)
                return (false, double.MaxValue, 0, 0);

            int startCursor = minStartByVariant != null ? minStartByVariant[vi] : 0;
            if (startCursor == int.MaxValue)
                return (false, double.MaxValue, 0, 0);

            int maxGx = Math.Min(gridW, (int)Math.Floor((printW - v.BoxWidthMm) / gridCellMm));
            int maxGy = Math.Min(gridH, (int)Math.Floor((printH - v.BoxHeightMm) / gridCellMm));
            if (maxGx < 0 || maxGy < 0)
            {
                if (minStartByVariant != null) minStartByVariant[vi] = int.MaxValue;
                return (false, double.MaxValue, 0, 0);
            }

            int baseStep = Math.Max(1, Math.Min(3, Math.Min(v.MaskGridW, v.MaskGridH) / 14));
            int step = isLargeGrid ? Math.Max(2, baseStep) : baseStep;

            bool localFound = false;
            double localScore = double.MaxValue;
            int localGx = 0;
            int localGy = 0;
            bool hasMarks = markZones.Count > 0;
            int pX0 = v.ProbeX0, pY0 = v.ProbeY0;
            bool hasProbes = pY0 >= 0;

            if (!leftFirst)
            {
                bool foundForVariant = false;
                bool stoppedEarlyByScore = false;
                int scannedUpTo = startCursor;

                for (int gy = startCursor; gy <= maxGy; gy += step)
                {
                    if ((gy & 31) == 0)
                        cancellationToken.ThrowIfCancellationRequested();

                    double cutoff = sharedBestBits != null
                        ? BitConverter.Int64BitsToDouble(Volatile.Read(ref sharedBestBits[0]))
                        : bestScore;
                    double minTopY = Math.Max(0, gy - (step - 1)) * gridCellMm + v.BoxHeightMm;
                    if (minTopY > cutoff + 1e-9)
                    {
                        stoppedEarlyByScore = true;
                        break;
                    }

                    scannedUpTo = gy;
                    ulong[]? probeRow0 = hasProbes ? board[gy + pY0] : null;
                    double gyMm = gy * gridCellMm;
                    bool rowMayHitMark = hasMarks && AnyMarkOverlapsY(v, gyMm, markZones);

                    for (int gx = 0; gx <= maxGx; gx += step)
                    {
                        if (probeRow0 != null)
                        {
                            int bx0 = gx + pX0;
                            int w0 = bx0 >> 6;
                            ulong word = probeRow0[w0];
                            if (word == ulong.MaxValue)
                            {
                                int nextGx = ((w0 + 1) << 6) - pX0;
                                if (nextGx > gx + step)
                                    gx += ((nextGx - gx - 1) / step) * step;
                                continue;
                            }
                            if ((word & (1UL << (bx0 & 63))) != 0)
                                continue;
                        }

                        if (!CollidesBitMaskFast(board, v, gx, gy) &&
                            (!rowMayHitMark || !AnyMarkOverlapsX(v, gx * gridCellMm, markZones) || !OverlapsMarkZones(v, gx * gridCellMm, gyMm, markZones)))
                        {
                            int rx = gx, ry = gy;
                            while (ry > 0 &&
                                   !CollidesBitMaskFast(board, v, rx, ry - 1) &&
                                   (!hasMarks || !OverlapsMarkZones(v, rx * gridCellMm, (ry - 1) * gridCellMm, markZones)))
                                ry--;
                            while (rx > 0 &&
                                   !CollidesBitMaskFast(board, v, rx - 1, ry) &&
                                   (!hasMarks || !OverlapsMarkZones(v, (rx - 1) * gridCellMm, ry * gridCellMm, markZones)))
                                rx--;

                            localScore = ry * gridCellMm + v.BoxHeightMm + rx * gridCellMm * 0.001;
                            localGx = rx;
                            localGy = ry;
                            localFound = true;
                            if (sharedBestBits != null)
                                UpdateMinScore(ref sharedBestBits[0], localScore);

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

                    double cutoff = sharedBestBits != null
                        ? BitConverter.Int64BitsToDouble(Volatile.Read(ref sharedBestBits[0]))
                        : bestScore;
                    double minRightX = Math.Max(0, gx - (step - 1)) * gridCellMm + v.BoxWidthMm;
                    if (minRightX > cutoff + 1e-9)
                    {
                        stoppedEarlyByScore = true;
                        break;
                    }

                    scannedUpTo = gx;
                    double gxMm = gx * gridCellMm;
                    bool colMayHitMark = hasMarks && AnyMarkOverlapsX(v, gxMm, markZones);

                    for (int gy = 0; gy <= maxGy; gy += step)
                    {
                        if (hasProbes)
                        {
                            int bx0 = gx + pX0;
                            if ((board[gy + pY0][bx0 >> 6] & (1UL << (bx0 & 63))) != 0)
                                continue;
                        }

                        if (!CollidesBitMaskFast(board, v, gx, gy) &&
                            (!colMayHitMark || !AnyMarkOverlapsY(v, gy * gridCellMm, markZones) || !OverlapsMarkZones(v, gxMm, gy * gridCellMm, markZones)))
                        {
                            int rx = gx, ry = gy;
                            while (rx > 0 &&
                                   !CollidesBitMaskFast(board, v, rx - 1, ry) &&
                                   (!hasMarks || !OverlapsMarkZones(v, (rx - 1) * gridCellMm, ry * gridCellMm, markZones)))
                                rx--;
                            while (ry > 0 &&
                                   !CollidesBitMaskFast(board, v, rx, ry - 1) &&
                                   (!hasMarks || !OverlapsMarkZones(v, rx * gridCellMm, (ry - 1) * gridCellMm, markZones)))
                                ry--;

                            localScore = rx * gridCellMm + v.BoxWidthMm + ry * gridCellMm * 0.001;
                            localGx = rx;
                            localGy = ry;
                            localFound = true;
                            if (sharedBestBits != null)
                                UpdateMinScore(ref sharedBestBits[0], localScore);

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

            return (localFound, localScore, localGx, localGy);
        }

        if (variantParallelism > 1 && variants.Count > 1)
        {
            var sharedBestBits = new[] { BitConverter.DoubleToInt64Bits(double.MaxValue) };
            var results = new (bool Found, double Score, int Gx, int Gy)[variants.Count];
            var pOpts = ComputeConcurrencyPolicy.CreateParallelOptions(Math.Min(variantParallelism, variants.Count), cancellationToken);
            Parallel.For(0, variants.Count, pOpts, vi => results[vi] = ScanVariant(vi, sharedBestBits));

            for (int vi = 0; vi < variants.Count; vi++)
            {
                var r = results[vi];
                if (r.Found && r.Score < bestScore)
                {
                    bestScore = r.Score;
                    bestVariant = variants[vi];
                    bestGx = r.Gx;
                    bestGy = r.Gy;
                    found = true;
                }
            }
            return found;
        }

        for (int vi = 0; vi < variants.Count; vi++)
        {
            var r = ScanVariant(vi, sharedBestBits: null);
            if (r.Found && r.Score < bestScore)
            {
                bestScore = r.Score;
                bestVariant = variants[vi];
                bestGx = r.Gx;
                bestGy = r.Gy;
                found = true;
            }
        }

        return found;
    }

    private static void UpdateMinScore(ref long targetBits, double candidate)
    {
        while (true)
        {
            long currentBits = Volatile.Read(ref targetBits);
            double current = BitConverter.Int64BitsToDouble(currentBits);
            if (candidate >= current)
                return;

            long nextBits = BitConverter.DoubleToInt64Bits(candidate);
            if (Interlocked.CompareExchange(ref targetBits, nextBits, currentBits) == currentBits)
                return;
        }
    }

    private static bool CollidesBitMaskFast(ulong[][] board, PreparedDesignVariant v, int gx, int gy)
    {
        if (v.ProbeY0 >= 0)
        {
            int bx0 = gx + v.ProbeX0;
            if ((board[gy + v.ProbeY0][bx0 >> 6] & (1UL << (bx0 & 63))) != 0)
                return true;
            int bx1 = gx + v.ProbeX1;
            if ((board[gy + v.ProbeY1][bx1 >> 6] & (1UL << (bx1 & 63))) != 0)
                return true;
            int bx2 = gx + v.ProbeX2;
            if ((board[gy + v.ProbeY2][bx2 >> 6] & (1UL << (bx2 & 63))) != 0)
                return true;
        }

        var order = v.MaskRowCheckOrder;
        var maskRows = v.BitMaskRows!;
        if (order == null)
            return CollidesBitMask(board, maskRows, gx, gy);

        int wordShift = gx >> 6;
        int bitShift = gx & 63;

        if (bitShift == 0)
        {
            for (int ri = 0; ri < order.Length; ri++)
            {
                var (my, fw, lw) = order[ri];
                ulong[] bRow = board[gy + my];
                ulong[] mRow = maskRows[my];
                for (int w = fw; w <= lw; w++)
                {
                    if ((bRow[wordShift + w] & mRow[w]) != 0)
                        return true;
                }
            }
        }
        else
        {
            int invShift = 64 - bitShift;
            for (int ri = 0; ri < order.Length; ri++)
            {
                var (my, fw, lw) = order[ri];
                ulong[] bRow = board[gy + my];
                ulong[] mRow = maskRows[my];
                for (int w = fw; w <= lw; w++)
                {
                    ulong bits = mRow[w];
                    if (bits == 0)
                        continue;

                    int tw = wordShift + w;
                    if ((bRow[tw] & (bits << bitShift)) != 0)
                        return true;

                    ulong carry = bits >> invShift;
                    if (carry != 0 && tw + 1 < bRow.Length && (bRow[tw + 1] & carry) != 0)
                        return true;
                }
            }
        }

        return false;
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
        int padCells,
        bool enableSpeedOptimization = true)
    {
        var result = new List<PreparedDesignVariant>(rotations.Length);
        var sourcePaths = design.CutContoursMm.Count > 0
            ? design.CutContoursMm
            : AutoContourEngine.CreateFallbackRectangle(design.WidthMm, design.HeightMm, design.ContourOffsetMm, design.Name);

        foreach (double deg in rotations)
            result.Add(BuildSingleVariant(design, sourcePaths, deg, mode, spacingMm, gridCellMm, padCells, enableSpeedOptimization));

        return result;
    }

    private static PreparedDesignVariant BuildSingleVariant(
        StickerDesign design,
        IReadOnlyList<CutPolyline> sourcePaths,
        double deg,
        NestingMode mode,
        double spacingMm,
        double gridCellMm,
        int padCells,
        bool enableSpeedOptimization = true)
    {
        var (rotArtW, rotArtH) = NestedPlacement.GetRotatedBoxSize(design.WidthMm, design.HeightMm, deg);
        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;

        var rotatedPolys = new List<List<PointMm>>(sourcePaths.Count);
        foreach (var poly in sourcePaths)
        {
            if (poly.Points.Count == 0)
                continue;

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

        if (minX > maxX || minY > maxY)
        {
            minX = 0; minY = 0;
            maxX = rotArtW; maxY = rotArtH;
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

        List<List<PointMm>> exactSpacingPolys;
        List<List<PointMm>> spacingPolys;
        if (mode == NestingMode.TrueShapeSaving)
        {
            int sourceVerts = normPolys.Sum(p => p.Count);
            bool isBasicPrimitive = (design.ShapeMode != ContourShapeMode.AutoDetect ? design.ShapeMode : design.DetectedShape) != ContourShapeMode.Freeform;
            bool useFreeformProxy = enableSpeedOptimization && !isBasicPrimitive && sourceVerts >= ProxyVertexThreshold;

            // Strip collinear / 4-micron micro-jitter only on dense Freeform contours; keep basic primitives 100% exact
            var exactSource = useFreeformProxy
                ? normPolys.Select(r => SimplifyClosedPolygonMm(r, ExactCleanEpsilonMm, minVertices: 8)).ToList()
                : normPolys;

            exactSpacingPolys = BuildOuterSpacingPolygonsMm(exactSource, spacingMm * 0.5, arcToleranceMm: 0.0015);

            int exactVerts = exactSpacingPolys.Sum(p => p.Count);
            if (useFreeformProxy)
            {
                var proxy = BuildConservativeProxySpacingPolygonsMm(
                    exactSource, boxW, boxH, spacingMm * 0.5, applyMorphologicalClosing: true);
                int proxyVerts = proxy.Sum(p => p.Count);
                spacingPolys = proxyVerts > 0 && proxyVerts < exactVerts ? proxy : exactSpacingPolys;
            }
            else
            {
                spacingPolys = exactSpacingPolys;
            }
        }
        else
        {
            exactSpacingPolys = normPolys;
            spacingPolys = normPolys;
        }

        var markReservePolys = BuildMarkReservePolygonsMm(normPolys, -minX, -minY, rotArtW, rotArtH, MarkBleedReserveMm);
        var normIndex = BuildIndexedPolyRings(normPolys);
        bool hasOpaqueSrcMask = design.OpaquePixelMask is { Length: > 0 } &&
                                design.OpaquePixelMaskWidth > 0 &&
                                design.OpaquePixelMaskHeight > 0;
        var (rmMask, rmW, rmH, rmMinCx, rmMaxCx, rmMinCy, rmMaxCy) = hasOpaqueSrcMask
            ? BuildMarkReserveOpaqueMask(design, deg, minX, minY, rotArtW, rotArtH, markReservePolys)
            : (null, 0, 0, 0, -1, 0, -1);
        var markReserveIndex = hasOpaqueSrcMask ? null : BuildIndexedPolyRings(markReservePolys);

        var spacingEnv = BuildPolygonContactEnvelopes(spacingPolys);
        var exactSpacingEnv = ReferenceEquals(spacingPolys, exactSpacingPolys)
            ? spacingEnv
            : BuildPolygonContactEnvelopes(exactSpacingPolys);
        double spacingAreaSum = 0;
        for (int i = 0; i < spacingPolys.Count; i++)
            spacingAreaSum += Math.Abs(PolygonAreaMm2(spacingPolys[i]));
        spacingAreaSum = Math.Max(areaSum, spacingAreaSum);

        var variant = new PreparedDesignVariant
        {
            Design = design,
            RotationDegrees = deg,
            BoxMinX = minX,
            BoxMinY = minY,
            BoxWidthMm = boxW,
            BoxHeightMm = boxH,
            RotArtWidthMm = rotArtW,
            RotArtHeightMm = rotArtH,
            PolygonAreaMm2 = areaSum,
            SpacingPolygonAreaMm2 = spacingAreaSum,
            NormalizedPolygonsMm = normPolys,
            SpacingPolygonsMm = spacingPolys,
            ExactSpacingPolygonsMm = exactSpacingPolys,
            MarkReservePolygonsMm = markReservePolys,
            NormPolyIndex = normIndex,
            MarkReservePolyIndex = markReserveIndex,
            MarkReserveOpaqueMask = rmMask,
            MarkReserveMaskW = rmW,
            MarkReserveMaskH = rmH,
            MarkReserveMinCx = rmMinCx,
            MarkReserveMaxCx = rmMaxCx,
            MarkReserveMinCy = rmMinCy,
            MarkReserveMaxCy = rmMaxCy,
            SpacingEnvelopes = spacingEnv,
            ExactSpacingEnvelopes = exactSpacingEnv
        };

        if (mode == NestingMode.TrueShapeSaving)
            RasterizeVariantBitMask(variant, gridCellMm, padCells);

        return variant;
    }

    private static (byte[]? Mask, int W, int H, int MinCx, int MaxCx, int MinCy, int MaxCy) BuildMarkReserveOpaqueMask(
        StickerDesign design,
        double deg,
        double minX,
        double minY,
        double rotArtW,
        double rotArtH,
        List<List<PointMm>> markReservePolys)
    {
        var srcMask = design.OpaquePixelMask;
        int srcW = design.OpaquePixelMaskWidth;
        int srcH = design.OpaquePixelMaskHeight;
        if (srcMask == null || srcW <= 0 || srcH <= 0 || srcMask.Length < srcW * srcH)
            return (null, 0, 0, 0, -1, 0, -1);

        int normDeg = NormalizeDegrees(deg);
        int rotMaskW = normDeg is 90 or 270 ? srcH : srcW;
        int rotMaskH = normDeg is 90 or 270 ? srcW : srcH;
        double stepX = Math.Clamp(rotArtW / Math.Max(1, rotMaskW), 0.15, 0.5);
        double stepY = Math.Clamp(rotArtH / Math.Max(1, rotMaskH), 0.15, 0.5);

        int rmW = Math.Clamp((int)Math.Ceiling(rotArtW / stepX), 1, 512);
        int rmH = Math.Clamp((int)Math.Ceiling(rotArtH / stepY), 1, 512);
        double cellW = rotArtW / rmW;
        double cellH = rotArtH / rmH;
        double artW = Math.Max(0.1, design.WidthMm);
        double artH = Math.Max(0.1, design.HeightMm);

        var rmMask = new byte[rmW * rmH];
        int minCx = rmW, maxCx = -1, minCy = rmH, maxCy = -1;
        var intersections = new List<double>(32);

        for (int cy = 0; cy < rmH; cy++)
        {
            double ry = (cy + 0.5) * cellH;
            double polyY = ry - minY;
            intersections.Clear();

            for (int pi = 0; pi < markReservePolys.Count; pi++)
            {
                var poly = markReservePolys[pi];
                int n = poly.Count;
                for (int i = 0; i < n; i++)
                {
                    var a = poly[i];
                    var b = poly[(i + 1) % n];
                    if ((a.Y <= polyY && b.Y > polyY) || (b.Y <= polyY && a.Y > polyY))
                        intersections.Add(a.X + (polyY - a.Y) / (b.Y - a.Y) * (b.X - a.X));
                }
            }

            if (intersections.Count < 2)
                continue;

            intersections.Sort();
            int rowOff = cy * rmW;
            for (int k = 0; k + 1 < intersections.Count; k += 2)
            {
                double xLo = intersections[k];
                double xHi = intersections[k + 1];
                int cx0 = Math.Clamp((int)Math.Ceiling((xLo + minX) / cellW - 0.5), 0, rmW - 1);
                int cx1 = Math.Clamp((int)Math.Floor((xHi + minX) / cellW - 0.5), -1, rmW - 1);

                for (int cx = cx0; cx <= cx1; cx++)
                {
                    double rx = (cx + 0.5) * cellW;
                    double polyX = rx - minX;
                    if (polyX < xLo || polyX >= xHi)
                        continue;

                    double localX, localY;
                    switch (normDeg)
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

                    int ix = Math.Clamp((int)(localX / artW * srcW), 0, srcW - 1);
                    int iy = Math.Clamp((int)((1.0 - localY / artH) * srcH), 0, srcH - 1);
                    if (srcMask[iy * srcW + ix] != 0)
                    {
                        rmMask[rowOff + cx] = 1;
                        if (cx < minCx) minCx = cx;
                        if (cx > maxCx) maxCx = cx;
                        if (cy < minCy) minCy = cy;
                        if (cy > maxCy) maxCy = cy;
                    }
                }
            }
        }

        return (rmMask, rmW, rmH, minCx, maxCx, minCy, maxCy);
    }

    private static void RasterizeVariantBitMask(PreparedDesignVariant variant, double cellMm, int padCells)
    {
        var inflatedPolys = variant.SpacingPolygonsMm;

        int gw = Math.Max(1, (int)Math.Ceiling(variant.BoxWidthMm / cellMm) + 2 * padCells);
        int gh = Math.Max(1, (int)Math.Ceiling(variant.BoxHeightMm / cellMm) + 2 * padCells);
        int words = (gw + 63) / 64;

        var rows = new ulong[gh][];
        for (int y = 0; y < gh; y++)
            rows[y] = new ulong[words];

        // 1. Interior scanline fill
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

        // 2. Conservative boundary Y-band rasterization (eliminates sub-cell diagonal lens leaks between sampleY lines!)
        foreach (var poly in inflatedPolys)
        {
            int n = poly.Count;
            for (int i = 0; i < n; i++)
            {
                double ux0 = poly[i].X / cellMm + padCells;
                double uy0 = poly[i].Y / cellMm + padCells;
                double ux1 = poly[(i + 1) % n].X / cellMm + padCells;
                double uy1 = poly[(i + 1) % n].Y / cellMm + padCells;

                int gyMin = Math.Clamp((int)Math.Floor(Math.Min(uy0, uy1)), 0, gh - 1);
                int gyMax = Math.Clamp((int)Math.Floor(Math.Max(uy0, uy1)), 0, gh - 1);
                double dy = uy1 - uy0;

                for (int gy = gyMin; gy <= gyMax; gy++)
                {
                    double xA, xB;
                    if (Math.Abs(dy) <= 1e-9)
                    {
                        xA = Math.Min(ux0, ux1);
                        xB = Math.Max(ux0, ux1);
                    }
                    else
                    {
                        double t0 = Math.Clamp((gy - uy0) / dy, 0.0, 1.0);
                        double t1 = Math.Clamp((gy + 1.0 - uy0) / dy, 0.0, 1.0);
                        double sx0 = ux0 + t0 * (ux1 - ux0);
                        double sx1 = ux0 + t1 * (ux1 - ux0);
                        xA = Math.Min(sx0, sx1);
                        xB = Math.Max(sx0, sx1);
                    }

                    int gx0 = Math.Clamp((int)Math.Floor(xA), 0, gw - 1);
                    int gx1 = Math.Clamp((int)Math.Floor(xB), gx0, gw - 1);
                    for (int gx = gx0; gx <= gx1; gx++)
                    {
                        rows[gy][gx >> 6] |= 1UL << (gx & 63);
                    }
                }
            }
        }

        variant.MaskGridW = gw;
        variant.MaskGridH = gh;
        variant.BitMaskRows = rows;

        int popCount = 0;
        var activeRows = new List<(int My, int FirstWord, int LastWord)>(gh);
        for (int my = 0; my < gh; my++)
        {
            ulong[] r = rows[my];
            int fw = -1, lw = -1;
            for (int w = 0; w < words; w++)
            {
                if (r[w] != 0)
                {
                    if (fw < 0) fw = w;
                    lw = w;
                    popCount += BitOperations.PopCount(r[w]);
                }
            }
            if (fw >= 0)
                activeRows.Add((my, fw, lw));
        }

        variant.MaskPopCount = popCount;
        if (activeRows.Count > 0)
        {
            int centerRow = gh / 2;
            activeRows.Sort((a, b) => Math.Abs(a.My - centerRow).CompareTo(Math.Abs(b.My - centerRow)));
            variant.MaskRowCheckOrder = activeRows.ToArray();

            static (int Px, int Py) PickRowMidBit(ulong[][] maskRows, int my, int words, bool upperHalfBit)
            {
                ulong[] r = maskRows[my];
                int setBits = 0;
                for (int w = 0; w < words; w++)
                    setBits += BitOperations.PopCount(r[w]);
                int target = upperHalfBit ? (setBits * 2) / 3 : Math.Max(0, setBits / 3);
                for (int w = 0; w < words; w++)
                {
                    ulong val = r[w];
                    int pc = BitOperations.PopCount(val);
                    if (target < pc)
                    {
                        while (target > 0)
                        {
                            val &= val - 1;
                            target--;
                        }
                        return ((w << 6) + BitOperations.TrailingZeroCount(val), my);
                    }
                    target -= pc;
                }
                return (0, my);
            }

            // Note: activeRows is sorted center-out: [0] is center, mid/end reach 1/4 & 3/4 interior
            int r0 = activeRows[0].My;
            int r1 = activeRows[Math.Min(activeRows.Count - 1, Math.Max(0, activeRows.Count / 2))].My;
            int r2 = activeRows[Math.Min(activeRows.Count - 1, Math.Max(0, (activeRows.Count * 2) / 3))].My;
            var (px0, py0) = PickRowMidBit(rows, r0, words, upperHalfBit: false);
            var (px1, py1) = PickRowMidBit(rows, r1, words, upperHalfBit: false);
            var (px2, py2) = PickRowMidBit(rows, r2, words, upperHalfBit: true);
            variant.ProbeX0 = px0; variant.ProbeY0 = py0;
            variant.ProbeX1 = px1; variant.ProbeY1 = py1;
            variant.ProbeX2 = px2; variant.ProbeY2 = py2;
        }
    }

    /// <summary>
    /// Extracts clean CCW outer silhouette polygons and inflates them by <paramref name="deltaMm"/> (= SpacingMm * 0.5).
    /// </summary>
    private static List<List<PointMm>> BuildOuterSpacingPolygonsMm(
        List<List<PointMm>> polys,
        double deltaMm,
        double arcToleranceMm = 0.0015)
    {
        var outerOnly = ExtractPositiveOuterPathsHighPrec(polys);
        if (outerOnly.Count == 0)
            return polys;

        Paths64 finalPaths;
        if (deltaMm > 1e-4)
        {
            var offsetter = new ClipperOffset
            {
                ArcTolerance = Math.Max(0.001, arcToleranceMm) * HighPrecScale,
                MiterLimit = 2.5
            };
            offsetter.AddPaths(outerOnly, JoinType.Round, EndType.Polygon);
            finalPaths = new Paths64();
            offsetter.Execute(deltaMm * HighPrecScale, finalPaths);
        }
        else
        {
            finalPaths = outerOnly;
        }

        var res = new List<List<PointMm>>(finalPaths.Count);
        foreach (var p64 in finalPaths)
        {
            if (p64.Count >= 3 && Clipper.Area(p64) > 0)
                res.Add(p64.Select(p => new PointMm(p.X / HighPrecScale, p.Y / HighPrecScale)).ToList());
        }

        return res.Count > 0 ? res : polys;
    }

    private static Paths64 ExtractPositiveOuterPathsHighPrec(List<List<PointMm>> polys)
    {
        var subject = new Paths64();
        foreach (var poly in polys)
        {
            if (poly.Count < 3) continue;
            var p64 = new Path64(poly.Count);
            foreach (var pt in poly)
                p64.Add(new Point64((long)Math.Round(pt.X * HighPrecScale), (long)Math.Round(pt.Y * HighPrecScale)));

            if (Clipper.Area(p64) < 0)
                p64.Reverse();
            subject.Add(p64);
        }

        if (subject.Count == 0)
            return subject;

        var unioned = Clipper.Union(subject, FillRule.Positive);
        var outerOnly = new Paths64();
        foreach (var u in unioned)
        {
            if (u.Count >= 3 && Clipper.Area(u) > 0)
                outerOnly.Add(u);
        }
        return outerOnly.Count > 0 ? outerOnly : subject;
    }

    /// <summary>
    /// Builds a conservative outer proxy polygon for fast high-vertex nesting:
    /// 1) Adaptive morphological closing (+R then -R, unioned with original outer) seals tiny dead crevices and micro-serrations.
    /// 2) Closed-ring Douglas-Peucker simplifies vertices at <see cref="ProxySimplifyEpsilonMm"/> tolerance.
    /// 3) Outward inflation by (deltaMm + ProxySimplifyEpsilonMm) guarantees P_exact ⊆ P_proxy (zero blade overlap even at Spacing = 0).
    /// </summary>
    private static List<List<PointMm>> BuildConservativeProxySpacingPolygonsMm(
        List<List<PointMm>> normPolys,
        double boxW,
        double boxH,
        double deltaMm,
        bool applyMorphologicalClosing = true)
    {
        var outerOnly = ExtractPositiveOuterPathsHighPrec(normPolys);
        if (outerOnly.Count == 0)
            return normPolys;

        var closedOuter = outerOnly;
        if (applyMorphologicalClosing)
        {
            double closeR = Math.Clamp(Math.Min(boxW, boxH) * 0.015, 0.25, 0.8);
            var expandOffset = new ClipperOffset
            {
                ArcTolerance = 0.03 * HighPrecScale,
                MiterLimit = 2.5
            };
            expandOffset.AddPaths(outerOnly, JoinType.Round, EndType.Polygon);
            var expanded = new Paths64();
            expandOffset.Execute(closeR * HighPrecScale, expanded);

            if (expanded.Count > 0)
            {
                var deflateOffset = new ClipperOffset
                {
                    ArcTolerance = 0.03 * HighPrecScale,
                    MiterLimit = 2.5
                };
                deflateOffset.AddPaths(expanded, JoinType.Round, EndType.Polygon);
                var deflated = new Paths64();
                deflateOffset.Execute(-closeR * HighPrecScale, deflated);

                if (deflated.Count > 0)
                {
                    var combined = new Paths64(deflated.Count + outerOnly.Count);
                    combined.AddRange(deflated);
                    combined.AddRange(outerOnly);
                    var unioned = Clipper.Union(combined, FillRule.NonZero);
                    var cleanClosed = new Paths64();
                    foreach (var u in unioned)
                    {
                        if (u.Count >= 3 && Clipper.Area(u) > 0)
                            cleanClosed.Add(u);
                    }
                    if (cleanClosed.Count > 0)
                        closedOuter = cleanClosed;
                }
            }
        }

        var simplifiedPaths = new Paths64(closedOuter.Count);
        foreach (var ring64 in closedOuter)
        {
            var ringMm = ring64.Select(p => new PointMm(p.X / HighPrecScale, p.Y / HighPrecScale)).ToList();
            var simpMm = SimplifyClosedPolygonMm(ringMm, ProxySimplifyEpsilonMm, minVertices: 8);
            var p64 = new Path64(simpMm.Count);
            foreach (var pt in simpMm)
                p64.Add(new Point64((long)Math.Round(pt.X * HighPrecScale), (long)Math.Round(pt.Y * HighPrecScale)));
            if (Clipper.Area(p64) < 0)
                p64.Reverse();
            if (p64.Count >= 3)
                simplifiedPaths.Add(p64);
        }

        if (simplifiedPaths.Count == 0)
            simplifiedPaths = closedOuter;

        var padOffset = new ClipperOffset
        {
            ArcTolerance = 0.03 * HighPrecScale,
            MiterLimit = 2.5
        };
        padOffset.AddPaths(simplifiedPaths, JoinType.Round, EndType.Polygon);
        var padded = new Paths64();
        padOffset.Execute((deltaMm + ProxySimplifyEpsilonMm) * HighPrecScale, padded);

        var res = new List<List<PointMm>>(padded.Count);
        foreach (var p64 in padded)
        {
            if (p64.Count >= 3 && Clipper.Area(p64) > 0)
                res.Add(p64.Select(p => new PointMm(p.X / HighPrecScale, p.Y / HighPrecScale)).ToList());
        }

        return res;
    }

    private static List<PointMm> SimplifyClosedPolygonMm(List<PointMm> ring, double epsilonMm, int minVertices)
    {
        int n = ring.Count;
        if (n <= minVertices || epsilonMm <= 1e-6)
            return ring;

        int splitIdx = 1;
        double maxDistSq = -1.0;
        var p0 = ring[0];
        for (int i = 1; i < n; i++)
        {
            double dx = ring[i].X - p0.X;
            double dy = ring[i].Y - p0.Y;
            double dSq = dx * dx + dy * dy;
            if (dSq > maxDistSq)
            {
                maxDistSq = dSq;
                splitIdx = i;
            }
        }

        var chain1 = new List<PointMm>(splitIdx + 1);
        for (int i = 0; i <= splitIdx; i++)
            chain1.Add(ring[i]);

        var chain2 = new List<PointMm>(n - splitIdx + 1);
        for (int i = splitIdx; i < n; i++)
            chain2.Add(ring[i]);
        chain2.Add(ring[0]);

        double epsSq = epsilonMm * epsilonMm;
        var simp1 = SimplifyOpenChainDouglasPeucker(chain1, epsSq);
        var simp2 = SimplifyOpenChainDouglasPeucker(chain2, epsSq);

        var merged = new List<PointMm>(simp1.Count + simp2.Count);
        for (int i = 0; i < simp1.Count - 1; i++)
            merged.Add(simp1[i]);
        for (int i = 0; i < simp2.Count - 1; i++)
            merged.Add(simp2[i]);

        return merged.Count >= Math.Min(minVertices, n) ? merged : ring;
    }

    private static List<PointMm> SimplifyOpenChainDouglasPeucker(List<PointMm> pts, double epsSq)
    {
        int n = pts.Count;
        if (n <= 2)
            return pts;

        var keep = new bool[n];
        keep[0] = true;
        keep[n - 1] = true;

        var stack = new Stack<(int Start, int End)>();
        stack.Push((0, n - 1));

        while (stack.Count > 0)
        {
            var (start, end) = stack.Pop();
            if (end - start <= 1)
                continue;

            var a = pts[start];
            var b = pts[end];
            double maxD2 = -1.0;
            int maxIdx = -1;

            for (int i = start + 1; i < end; i++)
            {
                double d2 = PointToSegmentDistanceSquared(pts[i].X, pts[i].Y, a.X, a.Y, b.X, b.Y);
                if (d2 > maxD2)
                {
                    maxD2 = d2;
                    maxIdx = i;
                }
            }

            if (maxIdx > start && maxD2 > epsSq)
            {
                keep[maxIdx] = true;
                stack.Push((start, maxIdx));
                stack.Push((maxIdx, end));
            }
        }

        var result = new List<PointMm>(n / 2 + 2);
        for (int i = 0; i < n; i++)
        {
            if (keep[i])
                result.Add(pts[i]);
        }
        return result;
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
        if (maxDim <= 520) return 0.25;
        if (maxDim <= 950) return 0.5;
        return 1.0;
    }

    // ==================== NON-BLOCKING NEIGHBOR CUT-CONTOUR INTRUSION DETECTOR ====================

    private static (bool HasIntrusion, double MaxIntrusionMm, double RecommendedSpacingMm, string? WarningMessage)
        DetectNeighborCutContourIntrusion(
            IReadOnlyList<NestedSheet> sheets,
            IReadOnlyDictionary<Guid, StickerDesign> designLookup,
            double spacingMm)
    {
        if (sheets.Count == 0)
            return (false, 0.0, 0.0, null);

        // Fast early exit: check if ANY design even has rendered opaque pixels outside its own cut contour!
        const double intrusionTolMm = 0.18;
        bool anyDesignHasOuterOpaqueArea = false;
        bool anyOpaqueBackdropDesign = false;

        foreach (var d in designLookup.Values)
        {
            if (!d.HasAlphaTransparency)
            {
                anyDesignHasOuterOpaqueArea = true;
                anyOpaqueBackdropDesign = true;
                continue;
            }

            if (d.ContourOffsetMm < -0.08 ||
                (d.ShapeMode != ContourShapeMode.AutoDetect && d.ShapeMode != ContourShapeMode.Freeform))
            {
                anyDesignHasOuterOpaqueArea = true;
                continue;
            }

            var (cMinX, cMinY, cMaxX, cMaxY) = d.GetCutContourBoundsMm();
            if (cMinX > 0.25 || cMinY > 0.25 || d.WidthMm - cMaxX > 0.25 || d.HeightMm - cMaxY > 0.25)
            {
                if (DesignHasOpaquePixelsOutsideContour(d, intrusionTolMm))
                    anyDesignHasOuterOpaqueArea = true;
            }
        }

        if (!anyDesignHasOuterOpaqueArea)
            return (false, 0.0, 0.0, null);

        double maxIntrusionMm = 0.0;
        bool causedByOpaqueBackdrop = false;
        var sheet = sheets[0];
        int n = sheet.Placements.Count;
        if (n < 2)
            return (false, 0.0, 0.0, null);

        var cutBounds = new RectMm[n];
        var artBounds = new RectMm[n];
        var outerPolys = new List<PointMm>?[n];

        for (int i = 0; i < n; i++)
        {
            var pl = sheet.Placements[i];
            var (c0x, c0y, c1x, c1y) = pl.GetCutBoundsMm();
            cutBounds[i] = new RectMm(c0x, c0y, Math.Max(0.1, c1x - c0x), Math.Max(0.1, c1y - c0y));
            var (rw, rh) = NestedPlacement.GetRotatedBoxSize(pl.ArtworkWidthMm, pl.ArtworkHeightMm, pl.RotationDegrees);
            artBounds[i] = new RectMm(pl.ArtworkXMm, pl.ArtworkYMm, rw, rh);

            List<PointMm>? bestOuter = null;
            double bestArea = 0;
            foreach (var cp in pl.CutPathsMm)
            {
                if (cp.Points.Count < 3) continue;
                double area = Math.Abs(PolygonAreaMm2(cp.Points));
                if (area > bestArea)
                {
                    bestArea = area;
                    bestOuter = cp.Points;
                }
            }
            outerPolys[i] = bestOuter;
        }

        int pairChecks = 0;
        const int maxPairChecks = 320;

        for (int bIdx = 0; bIdx < n && pairChecks < maxPairChecks; bIdx++)
        {
            var plB = sheet.Placements[bIdx];
            if (!designLookup.TryGetValue(plB.DesignId, out var designB))
                continue;

            var artB = artBounds[bIdx];
            var polyB = outerPolys[bIdx];

            for (int aIdx = 0; aIdx < n && pairChecks < maxPairChecks; aIdx++)
            {
                if (aIdx == bIdx)
                    continue;

                var cutA = cutBounds[aIdx];
                // Intersect B's full rotated artwork box with A's cut-contour box (inset by tolerance)
                double ox0 = Math.Max(artB.X, cutA.X + intrusionTolMm);
                double oy0 = Math.Max(artB.Y, cutA.Y + intrusionTolMm);
                double ox1 = Math.Min(artB.X + artB.W, cutA.X + cutA.W - intrusionTolMm);
                double oy1 = Math.Min(artB.Y + artB.H, cutA.Y + cutA.H - intrusionTolMm);
                if (ox1 <= ox0 || oy1 <= oy0)
                    continue;

                var polyA = outerPolys[aIdx];
                if (polyA == null)
                    continue;

                pairChecks++;
                double step = Math.Clamp(Math.Min(ox1 - ox0, oy1 - oy0) / 8.0, 0.35, 1.0);

                for (double sy = oy0 + step * 0.5; sy < oy1; sy += step)
                {
                    for (double sx = ox0 + step * 0.5; sx < ox1; sx += step)
                    {
                        if (!IsRenderedPixelOpaqueInPlacement(plB, designB, artB, sx, sy))
                            continue;

                        if (polyB != null && PointInPolygon(sx, sy, polyB, 0.0, 0.0))
                            continue;

                        if (!PointInPolygon(sx, sy, polyA, 0.0, 0.0))
                            continue;

                        double distToEdgeA = MinDistanceToPolygonEdges(sx, sy, polyA);
                        if (distToEdgeA > intrusionTolMm && distToEdgeA > maxIntrusionMm)
                        {
                            maxIntrusionMm = distToEdgeA;
                            if (!designB.HasAlphaTransparency && designB.ContourOffsetMm >= -0.08)
                                causedByOpaqueBackdrop = true;
                        }
                    }
                }
            }
        }

        if (maxIntrusionMm <= intrusionTolMm)
            return (false, 0.0, 0.0, null);

        double roundedIntrusion = Math.Round(maxIntrusionMm, 1);
        double recommended = Math.Round(spacingMm + maxIntrusionMm + 0.1, 1);

        string warning = causedByOpaqueBackdrop && anyOpaqueBackdropDesign
            ? $"⚠ Lưu ý: Phần nền ảnh đục (JPG / nền không trong suốt) ngoài đường bế đang đè sâu ~{roundedIntrusion:0.0} mm vào trong đường bế tem kế bên. Hãy quan sát trên màn hình: nếu nền đồng màu không che chi tiết thì vẫn in bình thường; nếu bị đè mất hình, nên dùng file PNG tách nền trong suốt hoặc tăng Khoảng cách đường bế ≥ {recommended:0.0} mm."
            : $"⚠ Lưu ý: Phần hình tràn ngoài đường bế đang lấn khỏi vùng rác ~{roundedIntrusion:0.0} mm vào trong đường bế tem kế bên. Nếu viền tem là nền màu đồng nhất thì vẫn in bình thường; nếu sợ lẹm chi tiết sang mặt tem cạnh bên, nên đặt Khoảng cách đường bế ≥ {recommended:0.0} mm.";

        return (true, roundedIntrusion, recommended, warning);
    }

    private static bool PointInAnyPolygon(double x, double y, List<List<PointMm>> polygons, double offsetX, double offsetY)
    {
        for (int i = 0; i < polygons.Count; i++)
        {
            if (PointInPolygon(x, y, polygons[i], offsetX, offsetY))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Computes (CutContour expanded by +reserveMm) intersected with the sticker's rotated artwork rectangle,
    /// in the same normalized coordinate space as PreparedDesignVariant.NormalizedPolygonsMm.
    /// </summary>
    private static List<List<PointMm>> BuildMarkReservePolygonsMm(
        List<List<PointMm>> normPolys,
        double artMinX,
        double artMinY,
        double rotArtW,
        double rotArtH,
        double reserveMm)
    {
        if (normPolys.Count == 0 || rotArtW <= 0.05 || rotArtH <= 0.05)
            return normPolys;

        var subj = new Paths64(normPolys.Count);
        foreach (var poly in normPolys)
        {
            if (poly.Count < 3) continue;
            var p64 = new Path64(poly.Count);
            foreach (var pt in poly)
                p64.Add(new Point64((long)Math.Round(pt.X * ClipperScale), (long)Math.Round(pt.Y * ClipperScale)));
            subj.Add(p64);
        }

        if (subj.Count == 0)
            return normPolys;

        var offsetter = new ClipperOffset
        {
            ArcTolerance = 0.03 * ClipperScale,
            MiterLimit = 2.0
        };
        offsetter.AddPaths(Clipper.Union(subj, FillRule.NonZero), JoinType.Round, EndType.Polygon);
        var expanded = new Paths64();
        offsetter.Execute(reserveMm * ClipperScale, expanded);

        var artRect = new Paths64 { MakeRectPath64(artMinX, artMinY, artMinX + rotArtW, artMinY + rotArtH) };
        var clipped = Clipper.Intersect(expanded, artRect, FillRule.NonZero);
        if (clipped.Count == 0)
            return normPolys;

        return Paths64ToPointMmLists(clipped);
    }

    /// <summary>
    /// Unified Clipper2 Artwork Clipping post-pass across all nested sheets (Single Source of Truth for Canvas, PDF/X-4 &amp; PDF/X-1a):
    /// 1) Crops artwork overflow beyond physical paper edge inset 3.0 mm (non-bleed printer margin).
    /// 2) Crops outer artwork entering registration mark ink keep-out zones (protecting optical mark sensor while preserving >= 0.5 mm cut bleed).
    /// 3) When autoClipNeighborIntrusion is enabled, partitions overlapping neighbor artwork 50/50 along the exact
    ///    midline / Voronoi bisector (Linear Half-Plane Tier 1 + Multi-Shell Clipper2 Tier 2 for interlocking concave shapes)
    ///    with 0.02 mm micro-trapping on the underneath placement to eliminate white anti-aliasing hairline seams.
    /// </summary>
    private readonly record struct NeighborClipCacheKey(
        Guid DesignI,
        int RotDegI,
        Guid DesignJ,
        int RotDegJ,
        long Dx100,
        long Dy100,
        bool IsUnderneath,
        bool NeighborHasAlpha);

    private readonly record struct CachedNeighborClipOp(bool IsHalfPlane, Paths64? LocalMask);

    private static (int ClippedPageEdgeCount, int ClippedMarkZoneCount, int ClippedNeighborCount, string? Notice) ApplyUnifiedArtworkClipping(
        List<NestedSheet> sheets,
        Dictionary<Guid, StickerDesign> designLookup,
        List<MarkKeepOutShape> markKeepOutShapesInPrintCoords,
        double printToCutOffsetX,
        double printToCutOffsetY,
        double spacingMm,
        bool autoClipNeighborIntrusion,
        bool enableSpeedOptimization = true,
        int workerCount = 1,
        CancellationToken cancellationToken = default)
    {
        int totalPageClipped = 0;
        int totalMarkClipped = 0;
        int totalNeighborClipped = 0;

        Dictionary<Guid, bool>? designMayHaveOuterInk = null;
        ConcurrentDictionary<NeighborClipCacheKey, CachedNeighborClipOp>? pairCache = null;
        if (enableSpeedOptimization && autoClipNeighborIntrusion)
        {
            designMayHaveOuterInk = new Dictionary<Guid, bool>(designLookup.Count);
            foreach (var kvp in designLookup)
                designMayHaveOuterInk[kvp.Key] = DesignMayHaveOuterInkOutsideCutContour(kvp.Value);

            pairCache = new ConcurrentDictionary<NeighborClipCacheKey, CachedNeighborClipOp>();
        }

        int maxPlacements = sheets.Count > 0 ? sheets.Max(s => s.Placements.Count) : 0;
        bool parallelizeAcrossSheets = workerCount > 1 && sheets.Count >= 2 &&
                                       (sheets.Count >= workerCount || maxPlacements < workerCount * 2);

        if (parallelizeAcrossSheets)
        {
            var sheetStats = new (int PageClipped, int MarkClipped, int NeighborClipped)[sheets.Count];
            var pOpts = ComputeConcurrencyPolicy.CreateParallelOptions(workerCount, cancellationToken);
            Parallel.For(0, sheets.Count, pOpts, s =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                sheetStats[s] = ApplyUnifiedArtworkClippingForSheet(
                    sheets[s],
                    designLookup,
                    markKeepOutShapesInPrintCoords,
                    printToCutOffsetX,
                    printToCutOffsetY,
                    autoClipNeighborIntrusion,
                    enableSpeedOptimization,
                    designMayHaveOuterInk,
                    pairCache,
                    innerWorkerCount: 1,
                    cancellationToken);
            });

            for (int s = 0; s < sheetStats.Length; s++)
            {
                totalPageClipped += sheetStats[s].PageClipped;
                totalMarkClipped += sheetStats[s].MarkClipped;
                totalNeighborClipped += sheetStats[s].NeighborClipped;
            }
        }
        else
        {
            foreach (var sheet in sheets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var stats = ApplyUnifiedArtworkClippingForSheet(
                    sheet,
                    designLookup,
                    markKeepOutShapesInPrintCoords,
                    printToCutOffsetX,
                    printToCutOffsetY,
                    autoClipNeighborIntrusion,
                    enableSpeedOptimization,
                    designMayHaveOuterInk,
                    pairCache,
                    innerWorkerCount: workerCount,
                    cancellationToken);
                totalPageClipped += stats.PageClipped;
                totalMarkClipped += stats.MarkClipped;
                totalNeighborClipped += stats.NeighborClipped;
            }
        }

        if (totalPageClipped == 0 && totalMarkClipped == 0 && totalNeighborClipped == 0)
            return (0, 0, 0, null);

        var reasons = new List<string>(3);
        if (totalNeighborClipped > 0)
        {
            double halfBleed = Math.Round(Math.Max(0.0, spacingMm * 0.5), 2);
            reasons.Add($"cắt giáp mí chính giữa 50/50 cho {totalNeighborClipped} tem (mỗi bên giữ ~{halfBleed:0.##} mm tràn lề)");
        }
        if (totalMarkClipped > 0)
            reasons.Add($"cắt phần lấn vùng cấm bon ({totalMarkClipped} tem, chừa ≥ 0.5 mm quanh đường bế)");
        if (totalPageClipped > 0)
            reasons.Add($"cắt phần tràn mép giấy 3 mm ({totalPageClipped} tem)");

        string tightGapNote = totalNeighborClipped > 0 && spacingMm < 0.4
            ? " Lưu ý: khoảng cách đường bế < 0.4 mm (tràn lề tại cạnh tiếp xúc < 0.2 mm); nếu 2 tem khác màu nên tăng khoảng cách ≥ 1.0 mm để tránh lẹm màu khi dao lệch."
            : string.Empty;

        string notice = $"ℹ App đã tự động {string.Join("; ", reasons)}. Vui lòng kiểm tra lại nội dung in trên khung xem trước.{tightGapNote}";
        return (totalPageClipped, totalMarkClipped, totalNeighborClipped, notice);
    }

    private static (int PageClipped, int MarkClipped, int NeighborClipped) ApplyUnifiedArtworkClippingForSheet(
        NestedSheet sheet,
        Dictionary<Guid, StickerDesign> designLookup,
        List<MarkKeepOutShape> markKeepOutShapesInPrintCoords,
        double printToCutOffsetX,
        double printToCutOffsetY,
        bool autoClipNeighborIntrusion,
        bool enableSpeedOptimization,
        Dictionary<Guid, bool>? designMayHaveOuterInk,
        ConcurrentDictionary<NeighborClipCacheKey, CachedNeighborClipOp>? pairCache,
        int innerWorkerCount,
        CancellationToken cancellationToken)
    {
        const double areaChangeEpsMm2 = 0.05;
        const double areaScale2 = ClipperScale * ClipperScale;

        int n = sheet.Placements.Count;
        if (n == 0)
            return (0, 0, 0);

        var paper = sheet.Paper;
        double pageInset = Math.Min(PageEdgeClipInsetMm, Math.Min(paper.WidthMm, paper.HeightMm) * 0.25);
        double pageMinX = pageInset - paper.MarginLeftMm;
        double pageMaxX = paper.WidthMm - pageInset - paper.MarginLeftMm;
        double pageMinY = pageInset - paper.MarginBottomMm;
        double pageMaxY = paper.HeightMm - pageInset - paper.MarginBottomMm;
        if (pageMaxX <= pageMinX + 0.5 || pageMaxY <= pageMinY + 0.5)
            return (0, 0, 0);

        var pageSafeRect = MakeRectPath64(pageMinX, pageMinY, pageMaxX, pageMaxY);
        double sheetDiagMm = Math.Max(100.0, Math.Sqrt(paper.WidthMm * paper.WidthMm + paper.HeightMm * paper.HeightMm) * 2.0);

        // Build registration mark ink keep-out polygons in Cut-Area mm coordinates
        var markCutAreaPolys = new Paths64();
        var markCutAreaBounds = new List<RectMm>(markKeepOutShapesInPrintCoords.Count);
        foreach (var mz in markKeepOutShapesInPrintCoords)
        {
            if (mz.IsCircle)
            {
                double cx = mz.CenterX + printToCutOffsetX;
                double cy = mz.CenterY + printToCutOffsetY;
                markCutAreaPolys.Add(MakeCirclePath64(cx, cy, mz.Radius, segments: 48));
                markCutAreaBounds.Add(new RectMm(cx - mz.Radius, cy - mz.Radius, mz.Radius * 2.0, mz.Radius * 2.0));
            }
            else
            {
                var a1 = new RectMm(mz.Arm1.X + printToCutOffsetX, mz.Arm1.Y + printToCutOffsetY, mz.Arm1.W, mz.Arm1.H);
                var a2 = new RectMm(mz.Arm2.X + printToCutOffsetX, mz.Arm2.Y + printToCutOffsetY, mz.Arm2.W, mz.Arm2.H);
                if (a1.W > 0.05 && a1.H > 0.05) markCutAreaPolys.Add(MakeRectPath64(a1.X, a1.Y, a1.X + a1.W, a1.Y + a1.H));
                if (a2.W > 0.05 && a2.H > 0.05) markCutAreaPolys.Add(MakeRectPath64(a2.X, a2.Y, a2.X + a2.W, a2.Y + a2.H));
                double bx0 = Math.Min(a1.X, a2.X);
                double by0 = Math.Min(a1.Y, a2.Y);
                double bx1 = Math.Max(a1.X + a1.W, a2.X + a2.W);
                double by1 = Math.Max(a1.Y + a1.H, a2.Y + a2.H);
                markCutAreaBounds.Add(new RectMm(bx0, by0, bx1 - bx0, by1 - by0));
            }
        }
        if (markCutAreaPolys.Count > 1)
            markCutAreaPolys = Clipper.Union(markCutAreaPolys, FillRule.NonZero);

        // Deduplicate expensive Clipper.Union & polygon simplification across identical (DesignId, RotationDegrees) placements
        var templateMap = new Dictionary<(Guid DesignId, int RotDeg), (
            double BaseArtX,
            double BaseArtY,
            long BaseTx,
            long BaseTy,
            int CutPathCount,
            double ArtW,
            double ArtH,
            PointMm FirstLocalPt,
            Paths64 CutPoly,
            List<List<PointMm>> CutPointLists,
            Paths64 VoronoiCutPoly,
            List<List<PointMm>> VoronoiCutPointLists)>();

        void BuildPathsFromPlacement(
            NestedPlacement pl,
            Paths64 artRect,
            out Paths64 cutPoly,
            out List<List<PointMm>> cutPts,
            out Paths64 vorPoly,
            out List<List<PointMm>> vorPts)
        {
            var cPaths = new Paths64();
            foreach (var cp in pl.CutPathsMm)
            {
                if (cp.Points.Count < 3) continue;
                var p64 = new Path64(cp.Points.Count);
                foreach (var pt in cp.Points)
                    p64.Add(new Point64((long)Math.Round(pt.X * ClipperScale), (long)Math.Round(pt.Y * ClipperScale)));
                cPaths.Add(p64);
            }
            cutPoly = cPaths.Count > 0 ? Clipper.Union(cPaths, FillRule.NonZero) : artRect;
            cutPts = Paths64ToPointMmLists(cutPoly);

            if (enableSpeedOptimization && cutPts.Sum(p => p.Count) >= ProxyVertexThreshold)
            {
                var simpLists = new List<List<PointMm>>(cutPts.Count);
                var simpPaths = new Paths64(cutPts.Count);
                foreach (var ring in cutPts)
                {
                    var simp = SimplifyClosedPolygonMm(ring, epsilonMm: 0.04, minVertices: 8);
                    simpLists.Add(simp);
                    var p64 = new Path64(simp.Count);
                    foreach (var pt in simp)
                        p64.Add(new Point64((long)Math.Round(pt.X * ClipperScale), (long)Math.Round(pt.Y * ClipperScale)));
                    if (p64.Count >= 3)
                        simpPaths.Add(p64);
                }

                if (simpPaths.Count > 0 && simpLists.Sum(p => p.Count) < cutPts.Sum(p => p.Count))
                {
                    vorPoly = simpPaths;
                    vorPts = simpLists;
                }
                else
                {
                    vorPoly = cutPoly;
                    vorPts = cutPts;
                }
            }
            else
            {
                vorPoly = cutPoly;
                vorPts = cutPts;
            }
        }

        if (n >= 2)
        {
            for (int i = 0; i < n; i++)
            {
                var pl = sheet.Placements[i];
                var tplKey = (pl.DesignId, NormalizeDegrees(pl.RotationDegrees));
                if (templateMap.ContainsKey(tplKey))
                    continue;

                var (rw, rh) = NestedPlacement.GetRotatedBoxSize(pl.ArtworkWidthMm, pl.ArtworkHeightMm, pl.RotationDegrees);
                var rect = new Paths64 { MakeRectPath64(pl.ArtworkXMm, pl.ArtworkYMm, pl.ArtworkXMm + rw, pl.ArtworkYMm + rh) };
                BuildPathsFromPlacement(pl, rect, out var cp, out var cpts, out var vp, out var vpts);
                PointMm firstLocal = pl.CutPathsMm.Count > 0 && pl.CutPathsMm[0].Points.Count > 0
                    ? new PointMm(pl.CutPathsMm[0].Points[0].X - pl.ArtworkXMm, pl.CutPathsMm[0].Points[0].Y - pl.ArtworkYMm)
                    : default;
                templateMap[tplKey] = (
                    pl.ArtworkXMm,
                    pl.ArtworkYMm,
                    (long)Math.Round(pl.ArtworkXMm * ClipperScale),
                    (long)Math.Round(pl.ArtworkYMm * ClipperScale),
                    pl.CutPathsMm.Count,
                    pl.ArtworkWidthMm,
                    pl.ArtworkHeightMm,
                    firstLocal,
                    cp,
                    cpts,
                    vp,
                    vpts);
            }
        }

        // Precompute rotated artwork bounds, cut bounds, cut polygons, and simplified point lists
        var artBoxes = new RectMm[n];
        var artRectPaths = new Paths64[n];
        var cutBoxes = new RectMm[n];
        var cutPolys = new Paths64[n];
        var cutPointLists = new List<List<PointMm>>[n];
        var voronoiCutPolys = new Paths64[n];
        var voronoiCutPointLists = new List<List<PointMm>>[n];
        var hasAlphaFlags = new bool[n];

        void PrecomputePlacement(int i)
        {
            var pl = sheet.Placements[i];
            var (rw, rh) = NestedPlacement.GetRotatedBoxSize(pl.ArtworkWidthMm, pl.ArtworkHeightMm, pl.RotationDegrees);
            artBoxes[i] = new RectMm(pl.ArtworkXMm, pl.ArtworkYMm, rw, rh);
            artRectPaths[i] = new Paths64 { MakeRectPath64(pl.ArtworkXMm, pl.ArtworkYMm, pl.ArtworkXMm + rw, pl.ArtworkYMm + rh) };

            var (c0x, c0y, c1x, c1y) = pl.GetCutBoundsMm();
            cutBoxes[i] = new RectMm(c0x, c0y, Math.Max(0.1, c1x - c0x), Math.Max(0.1, c1y - c0y));

            var tplKey = (pl.DesignId, NormalizeDegrees(pl.RotationDegrees));
            bool matchedTpl = false;
            if (templateMap.TryGetValue(tplKey, out var tpl) &&
                pl.CutPathsMm.Count == tpl.CutPathCount &&
                Math.Abs(pl.ArtworkWidthMm - tpl.ArtW) < 1e-6 &&
                Math.Abs(pl.ArtworkHeightMm - tpl.ArtH) < 1e-6)
            {
                if (pl.CutPathsMm.Count == 0 ||
                    (pl.CutPathsMm[0].Points.Count > 0 &&
                     Math.Abs((pl.CutPathsMm[0].Points[0].X - pl.ArtworkXMm) - tpl.FirstLocalPt.X) < 0.01 &&
                     Math.Abs((pl.CutPathsMm[0].Points[0].Y - pl.ArtworkYMm) - tpl.FirstLocalPt.Y) < 0.01))
                {
                    long tx = (long)Math.Round(pl.ArtworkXMm * ClipperScale) - tpl.BaseTx;
                    long ty = (long)Math.Round(pl.ArtworkYMm * ClipperScale) - tpl.BaseTy;
                    double dx = pl.ArtworkXMm - tpl.BaseArtX;
                    double dy = pl.ArtworkYMm - tpl.BaseArtY;

                    cutPolys[i] = tx == 0 && ty == 0 ? tpl.CutPoly : TranslatePaths64(tpl.CutPoly, tx, ty);
                    cutPointLists[i] = Math.Abs(dx) < 1e-9 && Math.Abs(dy) < 1e-9 ? tpl.CutPointLists : TranslatePointMmLists(tpl.CutPointLists, dx, dy);
                    if (ReferenceEquals(tpl.VoronoiCutPoly, tpl.CutPoly))
                    {
                        voronoiCutPolys[i] = cutPolys[i];
                        voronoiCutPointLists[i] = cutPointLists[i];
                    }
                    else
                    {
                        voronoiCutPolys[i] = tx == 0 && ty == 0 ? tpl.VoronoiCutPoly : TranslatePaths64(tpl.VoronoiCutPoly, tx, ty);
                        voronoiCutPointLists[i] = Math.Abs(dx) < 1e-9 && Math.Abs(dy) < 1e-9 ? tpl.VoronoiCutPointLists : TranslatePointMmLists(tpl.VoronoiCutPointLists, dx, dy);
                    }
                    matchedTpl = true;
                }
            }

            if (!matchedTpl)
            {
                BuildPathsFromPlacement(pl, artRectPaths[i], out cutPolys[i], out cutPointLists[i], out voronoiCutPolys[i], out voronoiCutPointLists[i]);
            }

            hasAlphaFlags[i] = designLookup.TryGetValue(pl.DesignId, out var dInfo) && dInfo.HasAlphaTransparency;
        }

        if (innerWorkerCount > 1 && n >= 4)
        {
            var pOpts = ComputeConcurrencyPolicy.CreateParallelOptions(innerWorkerCount, cancellationToken);
            Parallel.For(0, n, pOpts, i =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                PrecomputePlacement(i);
            });
        }
        else
        {
            for (int i = 0; i < n; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                PrecomputePlacement(i);
            }
        }

        // Precompute all unique NeighborClipCacheKey entries ONCE in parallel before ProcessPlacement (kills thundering herd!)
        var interiorClipCache = enableSpeedOptimization && autoClipNeighborIntrusion && pairCache != null && n >= 2
            ? new ConcurrentDictionary<string, (List<List<PointMm>>? LocalClipPaths, bool ClippedNeighbor)>()
            : null;
        string?[]? placementInteriorSig = null;

        if (enableSpeedOptimization && autoClipNeighborIntrusion && pairCache != null && n >= 2)
        {
            var seenMissing = new HashSet<NeighborClipCacheKey>();
            var missingOps = new List<(NeighborClipCacheKey Key, int I, int J, bool IsUnderneath)>();
            var overlappingPairs = new List<(NeighborClipCacheKey Key, int J)>[n];

            for (int i = 0; i < n; i++)
            {
                var pl = sheet.Placements[i];
                designLookup.TryGetValue(pl.DesignId, out var d);
                if (d != null && designMayHaveOuterInk != null &&
                    designMayHaveOuterInk.TryGetValue(d.Id, out bool hasOuterInk) && !hasOuterInk)
                    continue;

                var ab = artBoxes[i];
                int rotDegI = NormalizeDegrees(pl.RotationDegrees);
                var list = new List<(NeighborClipCacheKey Key, int J)>(8);

                for (int j = 0; j < n; j++)
                {
                    if (j == i) continue;
                    if (!RectsIntersect(ab, artBoxes[j]) && !RectsIntersect(ab, cutBoxes[j]))
                        continue;

                    bool isUnderneath = i < j;
                    var plJ = sheet.Placements[j];
                    var key = new NeighborClipCacheKey(
                        pl.DesignId,
                        rotDegI,
                        plJ.DesignId,
                        NormalizeDegrees(plJ.RotationDegrees),
                        (long)Math.Round((artBoxes[j].X - ab.X) * 100.0),
                        (long)Math.Round((artBoxes[j].Y - ab.Y) * 100.0),
                        isUnderneath,
                        hasAlphaFlags[j]);
                    list.Add((key, j));

                    if (!pairCache.ContainsKey(key) && seenMissing.Add(key))
                        missingOps.Add((key, i, j, isUnderneath));
                }

                overlappingPairs[i] = list;
            }

            if (missingOps.Count > 0)
            {
                void BuildOp(int idx)
                {
                    var item = missingOps[idx];
                    int ii = item.I;
                    int jj = item.J;
                    double trap = item.IsUnderneath ? NeighborMicroTrapMm : 0.0;
                    pairCache[item.Key] = ComputeLocalNeighborClipOp(
                        artBoxes[ii], artBoxes[jj], cutBoxes[ii], cutBoxes[jj],
                        voronoiCutPolys[ii], voronoiCutPolys[jj],
                        cutPolys[ii], cutPolys[jj],
                        voronoiCutPointLists[ii], voronoiCutPointLists[jj],
                        trap, hasAlphaFlags[jj], sheetDiagMm, useFastShells: true);
                }

                if (innerWorkerCount > 1 && missingOps.Count >= 2)
                {
                    var pOpts = ComputeConcurrencyPolicy.CreateParallelOptions(innerWorkerCount, cancellationToken);
                    Parallel.For(0, missingOps.Count, pOpts, idx =>
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        BuildOp(idx);
                    });
                }
                else
                {
                    for (int idx = 0; idx < missingOps.Count; idx++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        BuildOp(idx);
                    }
                }
            }

            // Build deduplicated interior neighborhood clip signatures for identical interior placements
            placementInteriorSig = new string?[n];
            var interiorBuildTasks = new List<(string SigKey, RectMm ArtBoxI, List<NeighborClipCacheKey> ActiveOps)>();
            var seenInteriorSigs = new HashSet<string>();

            for (int i = 0; i < n; i++)
            {
                var pairs = overlappingPairs[i];
                if (pairs == null || pairs.Count == 0)
                    continue;

                var pl = sheet.Placements[i];
                designLookup.TryGetValue(pl.DesignId, out var d);
                bool needsInkCheck = d != null && d.HasAlphaTransparency &&
                                     d.OpaquePixelMask is { Length: > 0 } &&
                                     d.OpaquePixelMaskWidth > 0 && d.OpaquePixelMaskHeight > 0;
                if (needsInkCheck)
                    continue;

                var ab = artBoxes[i];
                if (ab.X < pageMinX - 0.01 || ab.X + ab.W > pageMaxX + 0.01 ||
                    ab.Y < pageMinY - 0.01 || ab.Y + ab.H > pageMaxY + 0.01)
                    continue;

                bool hitsAnyMarkBox = false;
                for (int m = 0; m < markCutAreaBounds.Count; m++)
                {
                    if (RectsIntersect(ab, markCutAreaBounds[m]))
                    {
                        hitsAnyMarkBox = true;
                        break;
                    }
                }
                if (hitsAnyMarkBox)
                    continue;

                var activeKeys = new List<NeighborClipCacheKey>(pairs.Count);
                for (int pi = 0; pi < pairs.Count; pi++)
                {
                    var k = pairs[pi].Key;
                    if (pairCache.TryGetValue(k, out var op) && op.LocalMask is { Count: > 0 })
                        activeKeys.Add(k);
                }
                if (activeKeys.Count == 0)
                    continue;

                activeKeys.Sort((a, b) =>
                {
                    int cmp = a.DesignJ.CompareTo(b.DesignJ);
                    if (cmp != 0) return cmp;
                    cmp = a.RotDegJ.CompareTo(b.RotDegJ);
                    if (cmp != 0) return cmp;
                    cmp = a.Dx100.CompareTo(b.Dx100);
                    if (cmp != 0) return cmp;
                    cmp = a.Dy100.CompareTo(b.Dy100);
                    if (cmp != 0) return cmp;
                    cmp = a.IsUnderneath.CompareTo(b.IsUnderneath);
                    if (cmp != 0) return cmp;
                    return a.NeighborHasAlpha.CompareTo(b.NeighborHasAlpha);
                });

                var sb = new System.Text.StringBuilder(160);
                sb.Append(pl.DesignId.ToString("N")).Append(':').Append(NormalizeDegrees(pl.RotationDegrees))
                  .Append(':').Append(Math.Round(ab.W, 2)).Append('x').Append(Math.Round(ab.H, 2));
                for (int ak = 0; ak < activeKeys.Count; ak++)
                {
                    var k = activeKeys[ak];
                    sb.Append('|').Append(k.DesignJ.ToString("N")).Append(',').Append(k.RotDegJ)
                      .Append(',').Append(k.Dx100).Append(',').Append(k.Dy100)
                      .Append(',').Append(k.IsUnderneath ? '1' : '0').Append(',').Append(k.NeighborHasAlpha ? '1' : '0');
                }
                string sigKey = sb.ToString();
                placementInteriorSig[i] = sigKey;

                if (seenInteriorSigs.Add(sigKey))
                    interiorBuildTasks.Add((sigKey, ab, activeKeys));
            }

            if (interiorBuildTasks.Count > 0 && interiorClipCache != null)
            {
                void BuildInterior(int idx)
                {
                    var task = interiorBuildTasks[idx];
                    var localRectPath = MakeRectPath64(0.0, 0.0, task.ArtBoxI.W, task.ArtBoxI.H);
                    var localBase = new Paths64 { localRectPath };
                    var working = localBase;
                    Paths64? batchedVoronoi = null;

                    for (int ak = 0; ak < task.ActiveOps.Count; ak++)
                    {
                        var op = pairCache[task.ActiveOps[ak]];
                        if (op.LocalMask is not { Count: > 0 } mask)
                            continue;
                        if (op.IsHalfPlane)
                        {
                            working = Clipper.Intersect(working, mask, FillRule.NonZero);
                        }
                        else
                        {
                            batchedVoronoi ??= new Paths64(mask.Count * 4);
                            batchedVoronoi.AddRange(mask);
                        }
                    }

                    if (batchedVoronoi is { Count: > 0 } && working.Count > 0)
                        working = Clipper.Difference(working, batchedVoronoi, FillRule.NonZero);

                    working = Clipper.Intersect(working, localBase, FillRule.NonZero);
                    double beforeArea = Math.Abs(Clipper.Area(localBase)) / areaScale2;
                    double afterArea = Math.Abs(Clipper.Area(working)) / areaScale2;
                    if (beforeArea - afterArea > areaChangeEpsMm2 && working.Count > 0)
                    {
                        interiorClipCache[task.SigKey] = (Paths64ToPointMmLists(working), true);
                    }
                    else
                    {
                        interiorClipCache[task.SigKey] = (null, false);
                    }
                }

                if (innerWorkerCount > 1 && interiorBuildTasks.Count >= 2)
                {
                    var pOpts = ComputeConcurrencyPolicy.CreateParallelOptions(innerWorkerCount, cancellationToken);
                    Parallel.For(0, interiorBuildTasks.Count, pOpts, idx =>
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        BuildInterior(idx);
                    });
                }
                else
                {
                    for (int idx = 0; idx < interiorBuildTasks.Count; idx++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        BuildInterior(idx);
                    }
                }
            }
        }

        var pageFlags = new bool[n];
        var markFlags = new bool[n];
        var neighborFlags = new bool[n];

        void ProcessPlacement(int i)
        {
            var pl = sheet.Placements[i];
            pl.ArtworkClipPathsMm = null;
            designLookup.TryGetValue(pl.DesignId, out var design);

            if (placementInteriorSig?[i] is string interiorSig &&
                interiorClipCache != null &&
                interiorClipCache.TryGetValue(interiorSig, out var cachedInterior))
            {
                if (cachedInterior.LocalClipPaths is { Count: > 0 })
                    pl.ArtworkClipPathsMm = TranslatePointMmLists(cachedInterior.LocalClipPaths, artBoxes[i].X, artBoxes[i].Y);
                pageFlags[i] = false;
                markFlags[i] = false;
                neighborFlags[i] = cachedInterior.ClippedNeighbor;
                return;
            }

            bool needsInkCheck = design != null && design.HasAlphaTransparency &&
                                 design.OpaquePixelMask is { Length: > 0 } &&
                                 design.OpaquePixelMaskWidth > 0 && design.OpaquePixelMaskHeight > 0;

            var ab = artBoxes[i];
            Paths64 current = artRectPaths[i];
            bool anyClipped = false;
            bool clippedPage = false;
            bool clippedMark = false;
            bool clippedNeighbor = false;

            // 1. Crop overflow outside physical paper edge inset 3.0 mm
            if (ab.X < pageMinX - 0.01 || ab.X + ab.W > pageMaxX + 0.01 ||
                ab.Y < pageMinY - 0.01 || ab.Y + ab.H > pageMaxY + 0.01)
            {
                double beforeArea = Math.Abs(Clipper.Area(current)) / areaScale2;
                var afterPage = Clipper.Intersect(current, new Paths64 { pageSafeRect }, FillRule.NonZero);
                double afterArea = Math.Abs(Clipper.Area(afterPage)) / areaScale2;
                if (beforeArea - afterArea > areaChangeEpsMm2)
                {
                    if (!needsInkCheck || RemovedRegionHasVisibleInk(pl, design, ab, Clipper.Difference(current, afterPage, FillRule.NonZero)))
                        clippedPage = true;
                    current = afterPage;
                    anyClipped = true;
                }
            }

            // 2. Crop outer artwork entering registration mark ink keep-out zones
            if (markCutAreaPolys.Count > 0 && current.Count > 0)
            {
                bool hitsAnyMarkBox = false;
                for (int m = 0; m < markCutAreaBounds.Count; m++)
                {
                    if (RectsIntersect(ab, markCutAreaBounds[m]))
                    {
                        hitsAnyMarkBox = true;
                        break;
                    }
                }

                if (hitsAnyMarkBox)
                {
                    double beforeArea = Math.Abs(Clipper.Area(current)) / areaScale2;
                    var afterMark = Clipper.Difference(current, markCutAreaPolys, FillRule.NonZero);
                    double afterArea = Math.Abs(Clipper.Area(afterMark)) / areaScale2;
                    if (beforeArea - afterArea > areaChangeEpsMm2)
                    {
                        if (!needsInkCheck || RemovedRegionHasVisibleInk(pl, design, ab, Clipper.Difference(current, afterMark, FillRule.NonZero)))
                            clippedMark = true;
                        current = afterMark;
                        anyClipped = true;
                    }
                }
            }

            // 3. 50/50 Midline / Voronoi Bleed Partition between overlapping neighbors (+ 0.02 mm micro-trapping on underneath layer)
            bool allowNeighborClipForI = !enableSpeedOptimization ||
                                         design == null ||
                                         designMayHaveOuterInk == null ||
                                         !designMayHaveOuterInk.TryGetValue(design.Id, out bool hasOuterInk) ||
                                         hasOuterInk;

            if (autoClipNeighborIntrusion && allowNeighborClipForI && n >= 2 && current.Count > 0)
            {
                Paths64 working = current;
                bool touchedAnyNeighbor = false;
                Paths64? batchedVoronoiSubtract = null;

                long originTx = (long)Math.Round(ab.X * ClipperScale);
                long originTy = (long)Math.Round(ab.Y * ClipperScale);
                int rotDegI = NormalizeDegrees(pl.RotationDegrees);

                for (int j = 0; j < n; j++)
                {
                    if (j == i || working.Count == 0)
                        continue;
                    if (!RectsIntersect(ab, artBoxes[j]) && !RectsIntersect(ab, cutBoxes[j]))
                        continue;

                    // Placement i drawn BEFORE j (i < j) sits underneath -> extend +0.02 mm across midline
                    // so j drawn on top covers the micro-trap cleanly and kills anti-aliasing white hairline seams.
                    bool isUnderneath = i < j;
                    double baseTrap = isUnderneath ? NeighborMicroTrapMm : 0.0;

                    if (enableSpeedOptimization && pairCache != null)
                    {
                        var plJ = sheet.Placements[j];
                        var key = new NeighborClipCacheKey(
                            pl.DesignId,
                            rotDegI,
                            plJ.DesignId,
                            NormalizeDegrees(plJ.RotationDegrees),
                            (long)Math.Round((artBoxes[j].X - ab.X) * 100.0),
                            (long)Math.Round((artBoxes[j].Y - ab.Y) * 100.0),
                            isUnderneath,
                            hasAlphaFlags[j]);

                        var op = pairCache.GetOrAdd(key, _ => ComputeLocalNeighborClipOp(
                            ab,
                            artBoxes[j],
                            cutBoxes[i],
                            cutBoxes[j],
                            voronoiCutPolys[i],
                            voronoiCutPolys[j],
                            cutPolys[i],
                            cutPolys[j],
                            voronoiCutPointLists[i],
                            voronoiCutPointLists[j],
                            baseTrap,
                            neighborHasAlpha: hasAlphaFlags[j],
                            sheetDiagMm));

                        if (op.LocalMask is { Count: > 0 })
                        {
                            var translated = TranslatePaths64(op.LocalMask, originTx, originTy);
                            if (op.IsHalfPlane)
                            {
                                working = Clipper.Intersect(working, translated, FillRule.NonZero);
                            }
                            else
                            {
                                batchedVoronoiSubtract ??= new Paths64(translated.Count * 4);
                                batchedVoronoiSubtract.AddRange(translated);
                            }
                            touchedAnyNeighbor = true;
                        }
                        continue;
                    }

                    Paths64? partitioned = TryClipByAxisOrVoronoiHalfPlane(
                        working,
                        cutBoxes[i],
                        cutBoxes[j],
                        cutPointLists[i],
                        cutPointLists[j],
                        baseTrap,
                        neighborHasAlpha: hasAlphaFlags[j],
                        sheetDiagMm);

                    if (partitioned == null)
                    {
                        // Tier 2 fallback for deeply interlocking concave shapes (L-shape / dumbbell):
                        // Multi-Shell Clipper2 Voronoi expansion from both cut contours simultaneously
                        partitioned = ClipByMultiShellVoronoi(
                            working,
                            cutPolys[i],
                            cutPolys[j],
                            artRectPaths[j],
                            cutPointLists[i],
                            cutPointLists[j],
                            baseTrap,
                            neighborHasAlpha: hasAlphaFlags[j]);
                    }

                    if (partitioned != null)
                    {
                        working = partitioned;
                        touchedAnyNeighbor = true;
                    }
                }

                if (batchedVoronoiSubtract is { Count: > 0 } && working.Count > 0)
                    working = Clipper.Difference(working, batchedVoronoiSubtract, FillRule.NonZero);

                if (touchedAnyNeighbor)
                {
                    // Re-enforce priority invariants: 3 mm paper edge, mark ink keep-out, and original artwork bounds
                    working = Clipper.Intersect(working, current, FillRule.NonZero);
                    double beforeArea = Math.Abs(Clipper.Area(current)) / areaScale2;
                    double afterArea = Math.Abs(Clipper.Area(working)) / areaScale2;
                    if (beforeArea - afterArea > areaChangeEpsMm2)
                    {
                        if (!needsInkCheck || RemovedRegionHasVisibleInk(pl, design, ab, Clipper.Difference(current, working, FillRule.NonZero)))
                            clippedNeighbor = true;
                        current = working;
                        anyClipped = true;
                    }
                }
            }

            if (anyClipped && current.Count > 0)
            {
                pl.ArtworkClipPathsMm = Paths64ToPointMmLists(current);
            }

            pageFlags[i] = clippedPage;
            markFlags[i] = clippedMark;
            neighborFlags[i] = clippedNeighbor;
        }

        if (innerWorkerCount > 1 && n >= 2)
        {
            var pOpts = ComputeConcurrencyPolicy.CreateParallelOptions(innerWorkerCount, cancellationToken);
            Parallel.For(0, n, pOpts, i =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                ProcessPlacement(i);
            });
        }
        else
        {
            for (int i = 0; i < n; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ProcessPlacement(i);
            }
        }

        int pageClipped = 0, markClipped = 0, neighborClipped = 0;
        for (int i = 0; i < n; i++)
        {
            if (pageFlags[i]) pageClipped++;
            if (markFlags[i]) markClipped++;
            if (neighborFlags[i]) neighborClipped++;
        }
        return (pageClipped, markClipped, neighborClipped);
    }

    /// <summary>
    /// Tier 1 (O(1) axis-aligned &amp; general linear Voronoi half-plane separator):
    /// Splits overlapping artwork cleanly 50/50 along the exact perpendicular bisector between two cut contours.
    /// Returns null when the two cut contours are deeply concave/interlocking and cannot be separated by a single straight line.
    /// </summary>
    private static bool DesignMayHaveOuterInkOutsideCutContour(StickerDesign d)
    {
        if (!d.HasAlphaTransparency)
            return true;

        if (d.OpaquePixelMask == null || d.OpaquePixelMaskWidth <= 0 || d.OpaquePixelMaskHeight <= 0)
            return true;

        if (d.ContourOffsetMm < -0.05 ||
            (d.ShapeMode != ContourShapeMode.AutoDetect && d.ShapeMode != ContourShapeMode.Freeform))
            return true;

        return DesignHasOpaquePixelsOutsideContour(d, tolMm: 0.12);
    }

    private static int NormalizeDegrees(double deg) => (((int)Math.Round(deg)) % 360 + 360) % 360;

    private static Paths64 TranslatePaths64(Paths64 source, long dx, long dy)
    {
        var result = new Paths64(source.Count);
        foreach (var path in source)
        {
            var shifted = new Path64(path.Count);
            foreach (var pt in path)
                shifted.Add(new Point64(pt.X + dx, pt.Y + dy));
            result.Add(shifted);
        }
        return result;
    }

    private static List<List<PointMm>> TranslatePointMmLists(List<List<PointMm>> polys, double dx, double dy)
    {
        var result = new List<List<PointMm>>(polys.Count);
        foreach (var poly in polys)
        {
            var shifted = new List<PointMm>(poly.Count);
            foreach (var pt in poly)
                shifted.Add(new PointMm(pt.X + dx, pt.Y + dy));
            result.Add(shifted);
        }
        return result;
    }

    private static CachedNeighborClipOp ComputeLocalNeighborClipOp(
        RectMm artBoxI,
        RectMm artBoxJ,
        RectMm cutBoxI,
        RectMm cutBoxJ,
        Paths64 cutPolyI,
        Paths64 cutPolyJ,
        Paths64 exactCutPolyI,
        Paths64 exactCutPolyJ,
        List<List<PointMm>> cutPtsI,
        List<List<PointMm>> cutPtsJ,
        double baseTrapMm,
        bool neighborHasAlpha,
        double sheetDiagMm,
        bool useFastShells = false)
    {
        double ox = artBoxI.X;
        double oy = artBoxI.Y;
        long negTx = -(long)Math.Round(ox * ClipperScale);
        long negTy = -(long)Math.Round(oy * ClipperScale);

        var localCutBoxI = new RectMm(cutBoxI.X - ox, cutBoxI.Y - oy, cutBoxI.W, cutBoxI.H);
        var localCutBoxJ = new RectMm(cutBoxJ.X - ox, cutBoxJ.Y - oy, cutBoxJ.W, cutBoxJ.H);
        var localPtsI = TranslatePointMmLists(cutPtsI, -ox, -oy);
        var localPtsJ = TranslatePointMmLists(cutPtsJ, -ox, -oy);

        var halfPlaneMask = TryBuildAxisOrVoronoiHalfPlaneMask(
            localCutBoxI,
            localCutBoxJ,
            localPtsI,
            localPtsJ,
            baseTrapMm,
            neighborHasAlpha,
            Math.Max(sheetDiagMm, 2000.0));

        if (halfPlaneMask != null)
            return new CachedNeighborClipOp(IsHalfPlane: true, LocalMask: halfPlaneMask);

        var localArtI = new Paths64 { MakeRectPath64(0.0, 0.0, artBoxI.W, artBoxI.H) };
        var localArtJ = new Paths64 { MakeRectPath64(artBoxJ.X - ox, artBoxJ.Y - oy, artBoxJ.X - ox + artBoxJ.W, artBoxJ.Y - oy + artBoxJ.H) };
        var localCutPolyI = TranslatePaths64(cutPolyI, negTx, negTy);
        var localCutPolyJ = TranslatePaths64(cutPolyJ, negTx, negTy);

        var ownedJ = ComputeMultiShellVoronoiOwnedJMask(
            localArtI,
            localCutPolyI,
            localCutPolyJ,
            localArtJ,
            localPtsI,
            localPtsJ,
            baseTrapMm,
            neighborHasAlpha,
            useFastShells);

        if (ownedJ is { Count: > 0 })
        {
            // Pre-crop & protect exact own cut contour ONCE in cache so per-placement clip is a single batched Difference!
            var localExI = ReferenceEquals(exactCutPolyI, cutPolyI) ? localCutPolyI : TranslatePaths64(exactCutPolyI, negTx, negTy);
            var localExJ = ReferenceEquals(exactCutPolyJ, cutPolyJ) ? localCutPolyJ : TranslatePaths64(exactCutPolyJ, negTx, negTy);
            var localOwnSafe = RectsIntersect(localCutBoxI, localCutBoxJ)
                ? Clipper.Difference(localExI, localExJ, FillRule.NonZero)
                : localExI;
            ownedJ = Clipper.Intersect(ownedJ, localArtI, FillRule.NonZero);
            if (localOwnSafe.Count > 0 && ownedJ.Count > 0)
                ownedJ = Clipper.Difference(ownedJ, localOwnSafe, FillRule.NonZero);
        }

        return new CachedNeighborClipOp(IsHalfPlane: false, LocalMask: ownedJ is { Count: > 0 } ? ownedJ : null);
    }

    private static Paths64? TryClipByAxisOrVoronoiHalfPlane(
        Paths64 current,
        RectMm cutBoxI,
        RectMm cutBoxJ,
        List<List<PointMm>> cutPtsI,
        List<List<PointMm>> cutPtsJ,
        double baseTrapMm,
        bool neighborHasAlpha,
        double halfPlaneExtentMm)
    {
        var mask = TryBuildAxisOrVoronoiHalfPlaneMask(
            cutBoxI, cutBoxJ, cutPtsI, cutPtsJ, baseTrapMm, neighborHasAlpha, halfPlaneExtentMm);
        return mask == null ? null : Clipper.Intersect(current, mask, FillRule.NonZero);
    }

    private static Paths64? TryBuildAxisOrVoronoiHalfPlaneMask(
        RectMm cutBoxI,
        RectMm cutBoxJ,
        List<List<PointMm>> cutPtsI,
        List<List<PointMm>> cutPtsJ,
        double baseTrapMm,
        bool neighborHasAlpha,
        double halfPlaneExtentMm)
    {
        const double sepTol = 0.05;
        double iMinX = cutBoxI.X, iMaxX = cutBoxI.X + cutBoxI.W;
        double iMinY = cutBoxI.Y, iMaxY = cutBoxI.Y + cutBoxI.H;
        double jMinX = cutBoxJ.X, jMaxX = cutBoxJ.X + cutBoxJ.W;
        double jMinY = cutBoxJ.Y, jMaxY = cutBoxJ.Y + cutBoxJ.H;

        double overlapX = Math.Min(iMaxX, jMaxX) - Math.Max(iMinX, jMinX);
        double overlapY = Math.Min(iMaxY, jMaxY) - Math.Max(iMinY, jMinY);

        // Tier 1A: Exact horizontal or vertical midline when cut boxes are axis-separated and overlap along the perpendicular axis
        if (overlapY > sepTol && (iMaxX <= jMinX + sepTol || jMaxX <= iMinX + sepTol))
        {
            bool iIsLeft = (iMinX + iMaxX) <= (jMinX + jMaxX);
            double gap = iIsLeft ? Math.Max(0.0, jMinX - iMaxX) : Math.Max(0.0, iMinX - jMaxX);
            double effTrap = neighborHasAlpha ? Math.Min(baseTrapMm, gap * 0.5) : baseTrapMm;
            double xMid = iIsLeft ? (iMaxX + jMinX) * 0.5 : (jMaxX + iMinX) * 0.5;
            double limitX = iIsLeft ? xMid + effTrap : xMid - effTrap;

            var keepRect = iIsLeft
                ? MakeRectPath64(limitX - halfPlaneExtentMm, -halfPlaneExtentMm, limitX, halfPlaneExtentMm)
                : MakeRectPath64(limitX, -halfPlaneExtentMm, limitX + halfPlaneExtentMm, halfPlaneExtentMm);
            return new Paths64 { keepRect };
        }

        if (overlapX > sepTol && (iMaxY <= jMinY + sepTol || jMaxY <= iMinY + sepTol))
        {
            bool iIsBelow = (iMinY + iMaxY) <= (jMinY + jMaxY);
            double gap = iIsBelow ? Math.Max(0.0, jMinY - iMaxY) : Math.Max(0.0, iMinY - jMaxY);
            double effTrap = neighborHasAlpha ? Math.Min(baseTrapMm, gap * 0.5) : baseTrapMm;
            double yMid = iIsBelow ? (iMaxY + jMinY) * 0.5 : (jMaxY + iMinY) * 0.5;
            double limitY = iIsBelow ? yMid + effTrap : yMid - effTrap;

            var keepRect = iIsBelow
                ? MakeRectPath64(-halfPlaneExtentMm, limitY - halfPlaneExtentMm, halfPlaneExtentMm, limitY)
                : MakeRectPath64(-halfPlaneExtentMm, limitY, halfPlaneExtentMm, limitY + halfPlaneExtentMm);
            return new Paths64 { keepRect };
        }

        // Tier 1B: General diagonal / honeycomb linear Voronoi half-plane from exact closest pair (pI, pJ)
        var (pI, pJ, dist) = FindClosestPointsBetweenPolygons(cutPtsI, cutPtsJ);
        double nx, ny;
        if (dist > 1e-4)
        {
            nx = (pJ.X - pI.X) / dist;
            ny = (pJ.Y - pI.Y) / dist;
        }
        else
        {
            double cxI = (iMinX + iMaxX) * 0.5, cyI = (iMinY + iMaxY) * 0.5;
            double cxJ = (jMinX + jMaxX) * 0.5, cyJ = (jMinY + jMaxY) * 0.5;
            double dx = cxJ - cxI, dy = cyJ - cyI;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1e-4)
                return null;
            nx = dx / len;
            ny = dy / len;
        }

        double mx = (pI.X + pJ.X) * 0.5;
        double my = (pI.Y + pJ.Y) * 0.5;

        // Verify the straight perpendicular bisector cleanly separates cutPtsI and cutPtsJ without encroaching into either
        const double planeTol = 0.025;
        foreach (var poly in cutPtsI)
        {
            foreach (var pt in poly)
            {
                if ((pt.X - mx) * nx + (pt.Y - my) * ny > planeTol)
                    return null; // Concave / interlocking -> delegate to Tier 2 Multi-Shell Voronoi
            }
        }
        foreach (var poly in cutPtsJ)
        {
            foreach (var pt in poly)
            {
                if ((pt.X - mx) * nx + (pt.Y - my) * ny < -planeTol)
                    return null;
            }
        }

        double effDiagTrap = neighborHasAlpha ? Math.Min(baseTrapMm, dist * 0.5) : baseTrapMm;
        double sx = mx + nx * effDiagTrap;
        double sy = my + ny * effDiagTrap;
        var halfPlane = MakeHalfPlanePath64(sx, sy, nx, ny, halfPlaneExtentMm);
        return new Paths64 { halfPlane };
    }

    /// <summary>
    /// Tier 2 fallback for deeply interlocking concave shapes (L-shapes, dumbbells, freeform cutouts):
    /// Expands both cut contours simultaneously in equal distance shells inside the disputed overlap region
    /// so the shared bleed seam tracks the exact curved medial axis between both contours.
    /// </summary>
    private static Paths64 ClipByMultiShellVoronoi(
        Paths64 current,
        Paths64 cutPolyI,
        Paths64 cutPolyJ,
        Paths64 artRectJ,
        List<List<PointMm>> cutPtsI,
        List<List<PointMm>> cutPtsJ,
        double baseTrapMm,
        bool neighborHasAlpha)
    {
        var ownedJ = ComputeMultiShellVoronoiOwnedJMask(
            current, cutPolyI, cutPolyJ, artRectJ, cutPtsI, cutPtsJ, baseTrapMm, neighborHasAlpha);
        if (ownedJ == null)
            return current;

        // Remove region claimed by neighbor J, while never encroaching inside I's own cut contour
        var trimmed = Clipper.Difference(current, ownedJ, FillRule.NonZero);
        var ownSafe = Clipper.Difference(cutPolyI, cutPolyJ, FillRule.NonZero);
        var merged = ownSafe.Count > 0
            ? Clipper.Union(trimmed, ownSafe, FillRule.NonZero)
            : trimmed;
        return Clipper.Intersect(merged, current, FillRule.NonZero);
    }

    private static Paths64? ComputeMultiShellVoronoiOwnedJMask(
        Paths64 regionI,
        Paths64 cutPolyI,
        Paths64 cutPolyJ,
        Paths64 artRectJ,
        List<List<PointMm>> cutPtsI,
        List<List<PointMm>> cutPtsJ,
        double baseTrapMm,
        bool neighborHasAlpha,
        bool useFastShells = false)
    {
        var disputed = Clipper.Intersect(regionI, artRectJ, FillRule.NonZero);
        if (disputed.Count == 0)
            return null;

        var (_, _, minDist) = FindClosestPointsBetweenPolygons(cutPtsI, cutPtsJ);
        double effTrap = neighborHasAlpha ? Math.Min(baseTrapMm, minDist * 0.5) : baseTrapMm;

        var dBounds = Clipper.GetBounds(disputed);
        double bw = (dBounds.right - dBounds.left) / ClipperScale;
        double bh = (dBounds.bottom - dBounds.top) / ClipperScale;
        double maxRadius = Math.Clamp(Math.Sqrt(bw * bw + bh * bh) * 0.65, 0.5, 25.0);
        double startR = Math.Max(0.0, minDist * 0.5);
        double step = useFastShells
            ? Math.Clamp((maxRadius - startR) / 6.0, 0.3, 1.5)
            : Math.Clamp((maxRadius - startR) / 8.0, 0.25, 1.2);

        Paths64 ownedI = Clipper.Difference(cutPolyI, cutPolyJ, FillRule.NonZero);
        Paths64 ownedJ = Clipper.Difference(cutPolyJ, cutPolyI, FillRule.NonZero);

        for (double r = startR + step * 0.5; r <= maxRadius + step; r += step)
        {
            Paths64 expI = InflatePaths64Mm(cutPolyI, r + effTrap);
            Paths64 expJ = InflatePaths64Mm(cutPolyJ, r);
            if (useFastShells)
            {
                expI = Clipper.Intersect(expI, disputed, FillRule.NonZero);
                expJ = Clipper.Intersect(expJ, disputed, FillRule.NonZero);
            }

            Paths64 claimI = Clipper.Difference(expI, Clipper.Union(ownedJ, expJ, FillRule.NonZero), FillRule.NonZero);
            Paths64 claimJ = Clipper.Difference(expJ, Clipper.Union(ownedI, expI, FillRule.NonZero), FillRule.NonZero);

            if (claimI.Count > 0)
                ownedI = Clipper.Union(ownedI, claimI, FillRule.NonZero);
            if (claimJ.Count > 0)
                ownedJ = Clipper.Union(ownedJ, claimJ, FillRule.NonZero);

            var remaining = Clipper.Difference(disputed, Clipper.Union(ownedI, ownedJ, FillRule.NonZero), FillRule.NonZero);
            if (remaining.Count == 0 || Math.Abs(Clipper.Area(remaining)) / (ClipperScale * ClipperScale) < 0.05)
                break;
        }

        return ownedJ;
    }

    private static Paths64 InflatePaths64Mm(Paths64 source, double deltaMm)
    {
        if (deltaMm <= 1e-4)
            return source;
        var offsetter = new ClipperOffset
        {
            ArcTolerance = 0.03 * ClipperScale,
            MiterLimit = 2.0
        };
        offsetter.AddPaths(source, JoinType.Round, EndType.Polygon);
        var res = new Paths64();
        offsetter.Execute(deltaMm * ClipperScale, res);
        return res;
    }

    /// <summary>
    /// Builds a huge CCW polygon covering the half-plane (p - origin) · normal &lt;= 0.
    /// </summary>
    private static Path64 MakeHalfPlanePath64(double ox, double oy, double nx, double ny, double extent)
    {
        // Tangent vector perpendicular to outward normal (nx, ny)
        double tx = -ny;
        double ty = nx;

        double p0x = ox - tx * extent;
        double p0y = oy - ty * extent;
        double p1x = ox + tx * extent;
        double p1y = oy + ty * extent;
        double p2x = p1x - nx * extent;
        double p2y = p1y - ny * extent;
        double p3x = p0x - nx * extent;
        double p3y = p0y - ny * extent;

        return new Path64(4)
        {
            new Point64((long)Math.Round(p0x * ClipperScale), (long)Math.Round(p0y * ClipperScale)),
            new Point64((long)Math.Round(p1x * ClipperScale), (long)Math.Round(p1y * ClipperScale)),
            new Point64((long)Math.Round(p2x * ClipperScale), (long)Math.Round(p2y * ClipperScale)),
            new Point64((long)Math.Round(p3x * ClipperScale), (long)Math.Round(p3y * ClipperScale))
        };
    }

    private static (PointMm BestA, PointMm BestB, double Distance) FindClosestPointsBetweenPolygons(
        List<List<PointMm>> polysA,
        List<List<PointMm>> polysB)
    {
        double bestDistSq = double.MaxValue;
        PointMm bestA = default;
        PointMm bestB = default;

        static (double MinX, double MaxX, double MinY, double MaxY) GetRingBounds(List<PointMm> ring)
        {
            double x0 = double.MaxValue, x1 = double.MinValue, y0 = double.MaxValue, y1 = double.MinValue;
            for (int i = 0; i < ring.Count; i++)
            {
                var p = ring[i];
                if (p.X < x0) x0 = p.X;
                if (p.X > x1) x1 = p.X;
                if (p.Y < y0) y0 = p.Y;
                if (p.Y > y1) y1 = p.Y;
            }
            return (x0, x1, y0, y1);
        }

        static double PointToBoxDistSq(double px, double py, double x0, double x1, double y0, double y1)
        {
            double dx = px < x0 ? x0 - px : (px > x1 ? px - x1 : 0.0);
            double dy = py < y0 ? y0 - py : (py > y1 ? py - y1 : 0.0);
            return dx * dx + dy * dy;
        }

        foreach (var pa in polysA)
        {
            int na = pa.Count;
            if (na < 2) continue;
            var aBox = GetRingBounds(pa);

            foreach (var pb in polysB)
            {
                int nb = pb.Count;
                if (nb < 2) continue;
                var bBox = GetRingBounds(pb);

                if (bestDistSq < double.MaxValue)
                {
                    double bxGap = bBox.MinX > aBox.MaxX ? bBox.MinX - aBox.MaxX : (aBox.MinX > bBox.MaxX ? aBox.MinX - bBox.MaxX : 0.0);
                    double byGap = bBox.MinY > aBox.MaxY ? bBox.MinY - aBox.MaxY : (aBox.MinY > bBox.MaxY ? aBox.MinY - bBox.MaxY : 0.0);
                    if (bxGap * bxGap + byGap * byGap >= bestDistSq)
                        continue;
                }

                // Vertex-to-edge distance both ways equals exact polygon-to-polygon minimum distance
                for (int ia = 0; ia < na; ia++)
                {
                    var va = pa[ia];
                    if (PointToBoxDistSq(va.X, va.Y, bBox.MinX, bBox.MaxX, bBox.MinY, bBox.MaxY) >= bestDistSq)
                        continue;

                    for (int ib = 0; ib < nb; ib++)
                    {
                        var b0 = pb[ib];
                        var b1 = pb[(ib + 1) % nb];
                        double ex0 = b0.X < b1.X ? b0.X : b1.X;
                        double ex1 = b0.X > b1.X ? b0.X : b1.X;
                        double ey0 = b0.Y < b1.Y ? b0.Y : b1.Y;
                        double ey1 = b0.Y > b1.Y ? b0.Y : b1.Y;
                        if (PointToBoxDistSq(va.X, va.Y, ex0, ex1, ey0, ey1) >= bestDistSq)
                            continue;

                        var proj = ProjectPointOntoSegment(va, b0, b1);
                        double dx = va.X - proj.X;
                        double dy = va.Y - proj.Y;
                        double dSq = dx * dx + dy * dy;
                        if (dSq < bestDistSq)
                        {
                            bestDistSq = dSq;
                            bestA = va;
                            bestB = proj;
                        }
                    }
                }

                for (int ib = 0; ib < nb; ib++)
                {
                    var vb = pb[ib];
                    if (PointToBoxDistSq(vb.X, vb.Y, aBox.MinX, aBox.MaxX, aBox.MinY, aBox.MaxY) >= bestDistSq)
                        continue;

                    for (int ia = 0; ia < na; ia++)
                    {
                        var a0 = pa[ia];
                        var a1 = pa[(ia + 1) % na];
                        double ex0 = a0.X < a1.X ? a0.X : a1.X;
                        double ex1 = a0.X > a1.X ? a0.X : a1.X;
                        double ey0 = a0.Y < a1.Y ? a0.Y : a1.Y;
                        double ey1 = a0.Y > a1.Y ? a0.Y : a1.Y;
                        if (PointToBoxDistSq(vb.X, vb.Y, ex0, ex1, ey0, ey1) >= bestDistSq)
                            continue;

                        var proj = ProjectPointOntoSegment(vb, a0, a1);
                        double dx = proj.X - vb.X;
                        double dy = proj.Y - vb.Y;
                        double dSq = dx * dx + dy * dy;
                        if (dSq < bestDistSq)
                        {
                            bestDistSq = dSq;
                            bestA = proj;
                            bestB = vb;
                        }
                    }
                }
            }
        }

        return (bestA, bestB, bestDistSq < double.MaxValue ? Math.Sqrt(bestDistSq) : 0.0);
    }

    private static PointMm ProjectPointOntoSegment(PointMm p, PointMm a, PointMm b)
    {
        double abx = b.X - a.X;
        double aby = b.Y - a.Y;
        double lenSq = abx * abx + aby * aby;
        if (lenSq <= 1e-12)
            return a;
        double t = Math.Clamp(((p.X - a.X) * abx + (p.Y - a.Y) * aby) / lenSq, 0.0, 1.0);
        return new PointMm(a.X + t * abx, a.Y + t * aby);
    }

    private static bool RemovedRegionHasVisibleInk(
        NestedPlacement pl,
        StickerDesign? design,
        RectMm artBox,
        Paths64 removedRegion)
    {
        if (removedRegion.Count == 0)
            return false;

        // Opaque images (JPG/BMP) and pure vector PDFs without pixel masks always count as visible artwork
        if (design == null || !design.HasAlphaTransparency ||
            design.OpaquePixelMask == null || design.OpaquePixelMaskWidth <= 0 || design.OpaquePixelMaskHeight <= 0)
            return true;

        var removedPolys = Paths64ToPointMmLists(removedRegion);
        if (removedPolys.Count == 0)
            return false;

        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;
        foreach (var poly in removedPolys)
        {
            foreach (var pt in poly)
            {
                if (pt.X < minX) minX = pt.X;
                if (pt.X > maxX) maxX = pt.X;
                if (pt.Y < minY) minY = pt.Y;
                if (pt.Y > maxY) maxY = pt.Y;
            }
        }
        if (maxX <= minX || maxY <= minY)
            return false;

        double stepX = Math.Clamp((maxX - minX) / 10.0, 0.2, 1.0);
        double stepY = Math.Clamp((maxY - minY) / 10.0, 0.2, 1.0);
        for (double y = minY + stepY * 0.5; y < maxY; y += stepY)
        {
            for (double x = minX + stepX * 0.5; x < maxX; x += stepX)
            {
                if (!PointInAnyPolygon(x, y, removedPolys, 0.0, 0.0))
                    continue;
                if (IsRenderedPixelOpaqueInPlacement(pl, design, artBox, x, y))
                    return true;
            }
        }
        return false;
    }

    private static Path64 MakeRectPath64(double x0, double y0, double x1, double y1) => new(4)
    {
        new Point64((long)Math.Round(x0 * ClipperScale), (long)Math.Round(y0 * ClipperScale)),
        new Point64((long)Math.Round(x1 * ClipperScale), (long)Math.Round(y0 * ClipperScale)),
        new Point64((long)Math.Round(x1 * ClipperScale), (long)Math.Round(y1 * ClipperScale)),
        new Point64((long)Math.Round(x0 * ClipperScale), (long)Math.Round(y1 * ClipperScale))
    };

    private static Path64 MakeCirclePath64(double cx, double cy, double radius, int segments)
    {
        var path = new Path64(segments);
        double step = 2.0 * Math.PI / segments;
        for (int i = 0; i < segments; i++)
        {
            double a = i * step;
            path.Add(new Point64(
                (long)Math.Round((cx + Math.Cos(a) * radius) * ClipperScale),
                (long)Math.Round((cy + Math.Sin(a) * radius) * ClipperScale)));
        }
        return path;
    }

    private static List<List<PointMm>> Paths64ToPointMmLists(Paths64 paths)
    {
        var result = new List<List<PointMm>>(paths.Count);
        foreach (var path in paths)
        {
            if (path.Count < 3) continue;
            var pts = new List<PointMm>(path.Count);
            foreach (var p64 in path)
                pts.Add(new PointMm(p64.X / ClipperScale, p64.Y / ClipperScale));
            result.Add(pts);
        }
        return result;
    }

    private static bool DesignHasOpaquePixelsOutsideContour(StickerDesign d, double tolMm)
    {
        var mask = d.OpaquePixelMask;
        int mw = d.OpaquePixelMaskWidth;
        int mh = d.OpaquePixelMaskHeight;
        if (mask == null || mw <= 0 || mh <= 0 || mask.Length < mw * mh || d.CutContoursMm.Count == 0)
            return false;

        List<PointMm>? outer = null;
        double bestArea = 0;
        foreach (var cp in d.CutContoursMm)
        {
            if (cp.Points.Count < 3) continue;
            double a = Math.Abs(PolygonAreaMm2(cp.Points));
            if (a > bestArea) { bestArea = a; outer = cp.Points; }
        }
        if (outer == null)
            return false;

        int strideY = Math.Max(1, mh / 40);
        int strideX = Math.Max(1, mw / 40);
        for (int iy = 0; iy < mh; iy += strideY)
        {
            double localY = (1.0 - (iy + 0.5) / mh) * d.HeightMm;
            for (int ix = 0; ix < mw; ix += strideX)
            {
                if (mask[iy * mw + ix] == 0)
                    continue;
                double localX = ((ix + 0.5) / mw) * d.WidthMm;
                if (!PointInPolygon(localX, localY, outer, 0.0, 0.0) &&
                    MinDistanceToPolygonEdges(localX, localY, outer) > tolMm)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsRenderedPixelOpaqueInPlacement(
        NestedPlacement pl,
        StickerDesign design,
        RectMm artBox,
        double sx,
        double sy)
    {
        if (sx < artBox.X || sx >= artBox.X + artBox.W || sy < artBox.Y || sy >= artBox.Y + artBox.H)
            return false;

        // Opaque rectangular image (JPG / BMP / opaque-backdrop PDF): every pixel in [0..W]x[0..H] renders opaque!
        if (!design.HasAlphaTransparency)
            return true;

        var mask = design.OpaquePixelMask;
        int maskW = design.OpaquePixelMaskWidth;
        int maskH = design.OpaquePixelMaskHeight;
        if (mask == null || maskW <= 0 || maskH <= 0 || mask.Length < maskW * maskH)
            return false;

        double artW = Math.Max(0.1, design.WidthMm);
        double artH = Math.Max(0.1, design.HeightMm);
        double rx = sx - artBox.X;
        double ry = sy - artBox.Y;
        int deg = (((int)Math.Round(pl.RotationDegrees)) % 360 + 360) % 360;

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
            return false;

        int ix = Math.Clamp((int)(localX / artW * maskW), 0, maskW - 1);
        int iy = Math.Clamp((int)((1.0 - localY / artH) * maskH), 0, maskH - 1);
        return mask[iy * maskW + ix] != 0;
    }

    private static double MinDistanceToPolygonEdges(double px, double py, List<PointMm> poly)
    {
        double minDistSq = double.MaxValue;
        int n = poly.Count;
        for (int i = 0; i < n; i++)
        {
            var a = poly[i];
            var b = poly[(i + 1) % n];
            double dSq = PointToSegmentDistanceSquared(px, py, a.X, a.Y, b.X, b.Y);
            if (dSq < minDistSq) minDistSq = dSq;
        }
        return Math.Sqrt(minDistSq);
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
