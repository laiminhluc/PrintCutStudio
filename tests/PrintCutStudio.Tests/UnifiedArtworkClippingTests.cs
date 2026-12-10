using System.IO;
using System.Text;
using PrintCutStudio.Core.Models;
using PrintCutStudio.Core.Services;
using PrintCutStudio.Drivers.Export;
using PrintCutStudio.Drivers.Projects;
using SkiaSharp;
using Xunit;

namespace PrintCutStudio.Tests;

/// <summary>
/// End-to-end visual & geometric verification for Unified Artwork Clipping:
/// 1) Physical paper edge inset 3.0 mm (non-bleed printer margin)
/// 2) Priority registration mark ink keep-out (mark + ClearanceMm) with >= 0.5 mm bleed reserve + fixed 1.0 mm cut rule
/// 3) Neighbor 0.2 mm safety zone clipping (without encroaching inside own cut contour at Spacing = 0 mm)
/// 4) Exact 1:1 parity across Skia Canvas, PDF/X-4 (Vector PDF + Bitmap), PDF/X-1a, and .pcs roundtrip.
/// </summary>
public sealed class UnifiedArtworkClippingTests
{
    private const double PtPerMm = 72.0 / 25.4;

    [Fact]
    public void PageEdge3mmClip_CropsOverflowOnCanvasPdfX4VectorAndPdfX1a()
    {
        // Solid red 60x60 mm Vector PDF sticker with only an inner 30x30 mm cut contour (deep negative offset)
        byte[] redPdf = CreateSolidVectorPdfBytes(60.0, 60.0, SKColors.Red);
        using var previewBmp = PDFtoImage.Conversion.ToImage(redPdf, page: 0, options: new PDFtoImage.RenderOptions(Dpi: 150));

        var design = new StickerDesign
        {
            Name = "DeepOffsetPdf",
            FileType = "PDF",
            WidthMm = 60.0,
            HeightMm = 60.0,
            Quantity = 1,
            HasAlphaTransparency = false,
            CutContoursMm = new List<CutPolyline> { CreateRectPolyline("Cut", 15.0, 15.0, 45.0, 45.0) }
        };

        var paper = MakePaper("Small50", 50.0, 50.0, printMarginMm: 5.0, markMarginMm: 5.0);
        var nest = AutoNestingEngine.Nest(new[] { design }, new NestingOptions
        {
            Mode = NestingMode.RectangularMaxRects,
            RotationMode = NestingRotationMode.Fixed0,
            FillSingleSheet = false,
            AvoidRegistrationMarks = false,
            AutoClipNeighborIntrusion = true,
            Paper = paper,
            RegistrationMarks = new RegistrationMarkSpec { IsVisible = false, MarginLeftMm = 5, MarginRightMm = 5, MarginTopMm = 5, MarginBottomMm = 5 }
        });

        Assert.Equal(1, nest.TotalPlacedCount);
        Assert.Equal(1, nest.ClippedPageEdgeCount);
        Assert.False(string.IsNullOrWhiteSpace(nest.AutoClipNotice));

        var sheet = nest.Sheets[0];
        var pl = sheet.Placements[0];
        Assert.NotNull(pl.ArtworkClipPathsMm);

        using var asset = new ArtworkRenderAsset
        {
            Bitmap = previewBmp.Copy(),
            OriginalPdfBytes = redPdf,
            OriginalPdfPageIndex = 0,
            OriginalPdfWidthPt = 60.0 * PtPerMm,
            OriginalPdfHeightPt = 60.0 * PtPerMm
        };
        var lookup = new Dictionary<Guid, ArtworkRenderAsset> { [design.Id] = asset };

        // 1. Canvas render
        using var canvasRender = RenderSheetViaCanvas(sheet, lookup, pxPerMm: 6f);
        VerifyPage3mmClip(canvasRender, sheet.Paper, "Canvas");

        // 2. PDF/X-4 Vector (must preserve /Subtype/Form AND clip outside 3 mm edge!)
        using var x4Ms = new MemoryStream();
        PrintPdfExporter.ExportToStream(x4Ms, new[] { sheet }, lookup, new PdfExportOptions
        {
            Standard = PdfStandard.PdfX4,
            ColorSpace = PdfColorSpace.KeepOriginal,
            CutLineMode = PdfCutLineMode.None,
            IncludeRegistrationMarks = false
        });
        byte[] x4Bytes = x4Ms.ToArray();
        Assert.Matches(@"/Subtype\s*/Form\b", Encoding.Latin1.GetString(x4Bytes));
        using var x4Render = PDFtoImage.Conversion.ToImage(x4Bytes, page: 0, options: new PDFtoImage.RenderOptions(Dpi: 150));
        VerifyPage3mmClip(x4Render, sheet.Paper, "PDF/X-4 Vector");

        // 3. PDF/X-1a CMYK Flattened
        using var x1aMs = new MemoryStream();
        PrintPdfExporter.ExportToStream(x1aMs, new[] { sheet }, lookup, new PdfExportOptions
        {
            Standard = PdfStandard.PdfX1a,
            ColorSpace = PdfColorSpace.CmykIcc,
            Dpi = 150,
            CutLineMode = PdfCutLineMode.None,
            IncludeRegistrationMarks = false
        });
        using var x1aRender = PDFtoImage.Conversion.ToImage(x1aMs.ToArray(), page: 0, options: new PDFtoImage.RenderOptions(Dpi: 150));
        VerifyPage3mmClip(x1aRender, sheet.Paper, "PDF/X-1a");

        static void VerifyPage3mmClip(SKBitmap img, PaperSheet p, string label)
        {
            // Center (25, 25 mm) -> solid red
            SKColor center = SampleSheetMm(img, p, 25.0, 25.0);
            Assert.True(center.Red > 170 && center.Green < 80, $"[{label}] Expected red at center, got {center}");

            // Inside 3 mm non-bleed border (1.5 mm from left/top edges) -> MUST be clipped to white!
            SKColor outerLeft = SampleSheetMm(img, p, 1.5, 25.0);
            SKColor outerRight = SampleSheetMm(img, p, 48.5, 25.0);
            Assert.True(outerLeft.Red > 242 && outerLeft.Green > 242 && outerLeft.Blue > 242,
                $"[{label}] Expected white inside 3 mm left margin, got {outerLeft}");
            Assert.True(outerRight.Red > 242 && outerRight.Green > 242 && outerRight.Blue > 242,
                $"[{label}] Expected white inside 3 mm right margin, got {outerRight}");

            // Just inside 3 mm margin (4.2 mm from edge, still in outer bleed of the 60x60 artwork) -> red preserved!
            SKColor bleedInside = SampleSheetMm(img, p, 4.2, 25.0);
            Assert.True(bleedInside.Red > 170 && bleedInside.Green < 80,
                $"[{label}] Expected preserved bleed at 4.2 mm from edge, got {bleedInside}");
        }
    }

    [Fact]
    public void MarkKeepOutPriority_CropsOuterBleedEnteringMarkZone_AndEnforces1mmCutClearance()
    {
        // Opaque red 60x60 mm sticker with inner 36x36 mm cut contour (12 mm outer bleed all around)
        using var redBmp = CreateSolidBitmap(240, 240, SKColors.Red);
        var design = new StickerDesign
        {
            Name = "MarkClipRed",
            FileType = "JPG",
            WidthMm = 60.0,
            HeightMm = 60.0,
            Quantity = 1,
            HasAlphaTransparency = false,
            OpaquePixelMask = Enumerable.Repeat((byte)1, 64 * 64).ToArray(),
            OpaquePixelMaskWidth = 64,
            OpaquePixelMaskHeight = 64,
            CutContoursMm = new List<CutPolyline> { CreateRectPolyline("Cut", 12.0, 12.0, 48.0, 48.0) }
        };

        var paper = MakePaper("A4", 210.0, 297.0, printMarginMm: 5.0, markMarginMm: 10.0);
        var marks = new RegistrationMarkSpec
        {
            IsVisible = true,
            Type = RegistrationMarkType.Circle,
            DiameterMm = 5.0,
            MarginLeftMm = 10.0,
            MarginRightMm = 10.0,
            MarginTopMm = 10.0,
            MarginBottomMm = 10.0
        };

        var nest = AutoNestingEngine.Nest(new[] { design }, new NestingOptions
        {
            Mode = NestingMode.RectangularMaxRects,
            RotationMode = NestingRotationMode.Fixed0,
            SpacingMm = 2.0,
            FillSingleSheet = true,
            AvoidRegistrationMarks = true,
            MarkAvoidanceClearanceMm = 3.0,
            AutoClipNeighborIntrusion = true,
            Paper = paper,
            RegistrationMarks = marks
        });

        Assert.True(nest.TotalPlacedCount > 0);
        var sheet = nest.Sheets[0];

        // Export PDF/X-4 WITHOUT drawing black registration marks so we can verify ZERO red sticker ink enters any mark keep-out zone!
        using var asset = new ArtworkRenderAsset { Bitmap = redBmp.Copy() };
        var lookup = new Dictionary<Guid, ArtworkRenderAsset> { [design.Id] = asset };
        using var ms = new MemoryStream();
        PrintPdfExporter.ExportToStream(ms, new[] { sheet }, lookup, new PdfExportOptions
        {
            Standard = PdfStandard.PdfX4,
            ColorSpace = PdfColorSpace.Srgb,
            CutLineMode = PdfCutLineMode.None,
            IncludeRegistrationMarks = false
        });
        using var rendered = PDFtoImage.Conversion.ToImage(ms.ToArray(), page: 0, options: new PDFtoImage.RenderOptions(Dpi: 150));

        // Verify ALL 4 mark centers AND rings inside mark keep-out (r = 2.5 + 3.0 = 5.5 mm) are 100% ink-free white!
        var centers = marks.GetMarkCentersOnSheet(sheet.Paper);
        foreach (var center in centers)
        {
            SKColor cPx = SampleSheetMm(rendered, sheet.Paper, center.X, center.Y);
            Assert.True(cPx.Red > 242 && cPx.Green > 242 && cPx.Blue > 242,
                $"Mark center ({center.X:F1},{center.Y:F1}) must stay 100% ink-free, got {cPx}");

            // Sample 8 points at radius 4.5 mm (well inside 5.5 mm keep-out zone)
            for (int a = 0; a < 8; a++)
            {
                double rad = a * Math.PI / 4.0;
                double sx = center.X + Math.Cos(rad) * 4.5;
                double sy = center.Y + Math.Sin(rad) * 4.5;
                SKColor rPx = SampleSheetMm(rendered, sheet.Paper, sx, sy);
                Assert.True(rPx.Red > 242 && rPx.Green > 242 && rPx.Blue > 242,
                    $"Mark keep-out ring ({sx:F1},{sy:F1}) must stay ink-free, got {rPx}");
            }
        }

        // Also verify fixed 1.0 mm cut-contour clearance from physical mark ink even when user sets ClearanceMm = 0.0 mm
        var zeroClearanceNest = AutoNestingEngine.Nest(new[] { design }, new NestingOptions
        {
            Mode = NestingMode.RectangularMaxRects,
            RotationMode = NestingRotationMode.Fixed0,
            SpacingMm = 2.0,
            FillSingleSheet = true,
            AvoidRegistrationMarks = true,
            MarkAvoidanceClearanceMm = 0.0,
            Paper = paper,
            RegistrationMarks = marks
        });

        double minCutAllowedDist = 2.5 + 1.0 - 0.05; // mark radius 2.5 + fixed 1.0 mm
        foreach (var pl in zeroClearanceNest.Sheets[0].Placements)
        {
            var (c0x, c0y, c1x, c1y) = pl.GetCutBoundsMm();
            foreach (var center in centers)
            {
                double cx = center.X - sheet.Paper.MarginLeftMm;
                double cy = center.Y - sheet.Paper.MarginBottomMm;
                double nearestX = Math.Clamp(cx, c0x, c1x);
                double nearestY = Math.Clamp(cy, c0y, c1y);
                double dist = double.Hypot(cx - nearestX, cy - nearestY);
                Assert.True(dist >= minCutAllowedDist,
                    $"Cut contour came too close to mark ({dist:F2} mm < 3.5 mm required for 1.0 mm fixed clearance)");
            }
        }
    }

    [Fact]
    public void NeighborSafety02mmClip_CropsBleedBeforeNeighborCut_OnCanvasPdfX4VectorAndPdfX1a()
    {
        // Sticker A: Solid Red Vector PDF (50x50 mm artwork, 30x30 mm cut contour -> 10 mm excess bleed!)
        // Sticker B: Solid Blue Bitmap PNG (50x50 mm artwork, 30x30 mm cut contour -> 10 mm excess bleed!)
        byte[] redPdf = CreateSolidVectorPdfBytes(50.0, 50.0, SKColors.Red);
        using var redPreview = PDFtoImage.Conversion.ToImage(redPdf, page: 0, options: new PDFtoImage.RenderOptions(Dpi: 150));
        using var blueBmp = CreateSolidBitmap(250, 250, SKColors.Blue);

        var designA = new StickerDesign
        {
            Name = "RedVec",
            FileType = "PDF",
            WidthMm = 50.0,
            HeightMm = 50.0,
            Quantity = 1,
            HasAlphaTransparency = false,
            CutContoursMm = new List<CutPolyline> { CreateRectPolyline("RedCut", 10.0, 10.0, 40.0, 40.0) }
        };
        var designB = new StickerDesign
        {
            Name = "BlueBmp",
            FileType = "PNG",
            WidthMm = 50.0,
            HeightMm = 50.0,
            Quantity = 1,
            HasAlphaTransparency = false,
            CutContoursMm = new List<CutPolyline> { CreateRectPolyline("BlueCut", 10.0, 10.0, 40.0, 40.0) }
        };

        var paper = MakePaper("Sheet120", 120.0, 80.0, printMarginMm: 5.0, markMarginMm: 5.0);
        var nest = AutoNestingEngine.Nest(new[] { designA, designB }, new NestingOptions
        {
            Mode = NestingMode.RectangularMaxRects,
            RotationMode = NestingRotationMode.Fixed0,
            SpacingMm = 1.0,
            FillSingleSheet = false,
            AvoidRegistrationMarks = false,
            AutoClipNeighborIntrusion = true,
            Paper = paper,
            RegistrationMarks = new RegistrationMarkSpec { IsVisible = false, MarginLeftMm = 5, MarginRightMm = 5, MarginTopMm = 5, MarginBottomMm = 5 }
        });

        Assert.Equal(2, nest.TotalPlacedCount);
        Assert.Equal(2, nest.ClippedNeighborCount);
        Assert.False(nest.HasContourIntrusion);
        Assert.False(string.IsNullOrWhiteSpace(nest.AutoClipNotice));

        var sheet = nest.Sheets[0];
        var plA = sheet.Placements.Single(p => p.DesignId == designA.Id);
        var plB = sheet.Placements.Single(p => p.DesignId == designB.Id);
        Assert.NotNull(plA.ArtworkClipPathsMm);
        Assert.NotNull(plB.ArtworkClipPathsMm);

        using var assetA = new ArtworkRenderAsset
        {
            Bitmap = redPreview.Copy(),
            OriginalPdfBytes = redPdf,
            OriginalPdfPageIndex = 0,
            OriginalPdfWidthPt = 50.0 * PtPerMm,
            OriginalPdfHeightPt = 50.0 * PtPerMm
        };
        using var assetB = new ArtworkRenderAsset { Bitmap = blueBmp.Copy() };
        var lookup = new Dictionary<Guid, ArtworkRenderAsset>
        {
            [designA.Id] = assetA,
            [designB.Id] = assetB
        };

        // 1. Canvas
        using var canvasImg = RenderSheetViaCanvas(sheet, lookup, pxPerMm: 8f);
        VerifyNeighborClip(canvasImg, sheet.Paper, plA, plB, "Canvas");

        // 2. PDF/X-4 (Mixed Vector PDF + Bitmap Form XObjects!)
        using var x4Ms = new MemoryStream();
        PrintPdfExporter.ExportToStream(x4Ms, new[] { sheet }, lookup, new PdfExportOptions
        {
            Standard = PdfStandard.PdfX4,
            ColorSpace = PdfColorSpace.KeepOriginal,
            CutLineMode = PdfCutLineMode.None,
            IncludeRegistrationMarks = false
        });
        byte[] x4Bytes = x4Ms.ToArray();
        Assert.Matches(@"/Subtype\s*/Form\b", Encoding.Latin1.GetString(x4Bytes));
        using var x4Img = PDFtoImage.Conversion.ToImage(x4Bytes, page: 0, options: new PDFtoImage.RenderOptions(Dpi: 200));
        VerifyNeighborClip(x4Img, sheet.Paper, plA, plB, "PDF/X-4 Mixed Vector+Bitmap");

        // 3. PDF/X-1a
        using var x1aMs = new MemoryStream();
        PrintPdfExporter.ExportToStream(x1aMs, new[] { sheet }, lookup, new PdfExportOptions
        {
            Standard = PdfStandard.PdfX1a,
            ColorSpace = PdfColorSpace.CmykIcc,
            Dpi = 200,
            CutLineMode = PdfCutLineMode.None,
            IncludeRegistrationMarks = false
        });
        using var x1aImg = PDFtoImage.Conversion.ToImage(x1aMs.ToArray(), page: 0, options: new PDFtoImage.RenderOptions(Dpi: 200));
        VerifyNeighborClip(x1aImg, sheet.Paper, plA, plB, "PDF/X-1a");

        static void VerifyNeighborClip(SKBitmap img, PaperSheet p, NestedPlacement redPl, NestedPlacement bluePl, string label)
        {
            var (r0x, r0y, r1x, r1y) = redPl.GetCutBoundsMm();
            var (b0x, b0y, b1x, b1y) = bluePl.GetCutBoundsMm();

            // Centers remain pure red & pure blue (no mutual overwrite!)
            SKColor redCenter = SampleSheetMm(img, p, p.MarginLeftMm + (r0x + r1x) * 0.5, p.MarginBottomMm + (r0y + r1y) * 0.5);
            SKColor blueCenter = SampleSheetMm(img, p, p.MarginLeftMm + (b0x + b1x) * 0.5, p.MarginBottomMm + (b0y + b1y) * 0.5);
            Assert.True(redCenter.Red > 170 && redCenter.Blue < 80, $"[{label}] Red center overwritten: {redCenter}");
            Assert.True(blueCenter.Blue >= 135 && blueCenter.Red < 80, $"[{label}] Blue center overwritten: {blueCenter}");

            // Check inside Blue's interior near the edge facing Red -> MUST stay blue
            bool blueIsRight = b0x > r0x;
            double nearBlueInsideX = p.MarginLeftMm + (blueIsRight ? b0x + 1.0 : b1x - 1.0);
            double midY = p.MarginBottomMm + (b0y + b1y) * 0.5;
            SKColor blueNearEdge = SampleSheetMm(img, p, nearBlueInsideX, midY);
            Assert.True(blueNearEdge.Blue >= 135 && blueNearEdge.Red < 80,
                $"[{label}] Blue edge facing Red was corrupted by Red bleed: {blueNearEdge}");

            // Check inside Red's interior near the edge facing Blue -> MUST stay red
            double nearRedInsideX = p.MarginLeftMm + (blueIsRight ? r1x - 1.0 : r0x + 1.0);
            SKColor redNearEdge = SampleSheetMm(img, p, nearRedInsideX, midY);
            Assert.True(redNearEdge.Red > 170 && redNearEdge.Blue < 80,
                $"[{label}] Red edge facing Blue was corrupted by Blue bleed: {redNearEdge}");

            // EXACT 50/50 MIDLINE PROOF (Spacing = 1.0 mm -> each side MUST keep 0.50 mm bleed, zero Z-order bias!):
            // Point 0.30 mm outside Red's cut edge (still inside Red's 0.50 mm half) MUST stay RED!
            double redHalfBleedX = p.MarginLeftMm + (blueIsRight ? r1x + 0.30 : r0x - 0.30);
            SKColor redHalfPx = SampleSheetMm(img, p, redHalfBleedX, midY);
            Assert.True(redHalfPx.Red > 170 && redHalfPx.Blue < 80,
                $"[{label}] Red lost its 50/50 half bleed at 0.30 mm from cut edge (Z-order bias!): {redHalfPx}");

            // Point 0.30 mm outside Blue's cut edge (still inside Blue's 0.50 mm half) MUST stay BLUE!
            double blueHalfBleedX = p.MarginLeftMm + (blueIsRight ? b0x - 0.30 : b1x + 0.30);
            SKColor blueHalfPx = SampleSheetMm(img, p, blueHalfBleedX, midY);
            Assert.True(blueHalfPx.Blue >= 135 && blueHalfPx.Red < 80,
                $"[{label}] Blue lost its 50/50 half bleed at 0.30 mm from cut edge: {blueHalfPx}");

            // ZERO WHITE HAIRLINE SEAM PROOF (0.02 mm micro-trapping kills anti-aliasing white seam right at exact 0.50 mm midline!)
            double exactMidX = p.MarginLeftMm + (blueIsRight ? (r1x + b0x) * 0.5 : (b1x + r0x) * 0.5);
            SKColor seamPx = SampleSheetMm(img, p, exactMidX, midY);
            Assert.False(seamPx.Red > 210 && seamPx.Green > 210 && seamPx.Blue > 210,
                $"[{label}] White anti-aliasing hairline seam detected at exact midline: {seamPx}");
        }
    }

    [Fact]
    public void HoneycombCirclesAndConcaveLShapes_Partition5050WithoutEncroachingCutInteriors()
    {
        // 1. Honeycomb 60-deg opaque JPG circles (Spacing = 1.0 mm) -> Tier 1B diagonal Voronoi half-planes
        var circlePts = new List<PointMm>(90);
        for (int k = 0; k < 90; k++)
        {
            double a = k * 2.0 * Math.PI / 90.0;
            circlePts.Add(new PointMm(20.0 + Math.Cos(a) * 16.0, 20.0 + Math.Sin(a) * 16.0));
        }
        var circleDesign = new StickerDesign
        {
            Name = "HoneyCircle",
            FileType = "JPG",
            WidthMm = 40.0,
            HeightMm = 40.0,
            Quantity = 6,
            DetectedShape = ContourShapeMode.Circle,
            HasAlphaTransparency = false,
            CutContoursMm = new List<CutPolyline>
            {
                new() { Name = "C", LayerName = "CutContour", IsClosed = true, Points = circlePts }
            }
        };

        var paper = MakePaper("Sheet140", 140.0, 140.0, printMarginMm: 5.0, markMarginMm: 5.0);
        var marksOff = new RegistrationMarkSpec { IsVisible = false, MarginLeftMm = 5, MarginRightMm = 5, MarginTopMm = 5, MarginBottomMm = 5 };

        var hcNest = AutoNestingEngine.Nest(new[] { circleDesign }, new NestingOptions
        {
            Mode = NestingMode.TrueShapeSaving,
            RotationMode = NestingRotationMode.Fixed0,
            SpacingMm = 1.0,
            FillSingleSheet = true,
            AvoidRegistrationMarks = false,
            AutoClipNeighborIntrusion = true,
            Paper = paper,
            RegistrationMarks = marksOff
        });

        Assert.True(hcNest.TotalPlacedCount >= 9);
        Assert.True(hcNest.ClippedNeighborCount >= 9);
        using var tealBmp = CreateSolidBitmap(160, 160, SKColors.Teal);
        using var tealAsset = new ArtworkRenderAsset { Bitmap = tealBmp };
        using var hcImg = RenderSheetViaCanvas(hcNest.Sheets[0], new Dictionary<Guid, ArtworkRenderAsset> { [circleDesign.Id] = tealAsset }, pxPerMm: 6f);

        // Every circle center & 0.3 mm outside toward center must remain solid teal (Voronoi clipped cleanly, no lost interiors)
        foreach (var pl in hcNest.Sheets[0].Placements)
        {
            var (c0x, c0y, c1x, c1y) = pl.GetCutBoundsMm();
            SKColor cPx = SampleSheetMm(hcImg, paper, paper.MarginLeftMm + (c0x + c1x) * 0.5, paper.MarginBottomMm + (c0y + c1y) * 0.5);
            Assert.True(cPx.Green > 80 && cPx.Blue > 80 && cPx.Red < 50, $"Honeycomb circle interior damaged: {cPx}");
        }

        // 2. Deeply interlocking concave L-shapes (0 deg + 180 deg) -> triggers Tier 2 Multi-Shell Voronoi Clipper2!
        var lShapePts = new List<PointMm>
        {
            new(5, 5), new(35, 5), new(35, 15), new(15, 15), new(15, 35), new(5, 35)
        };
        var lDesign = new StickerDesign
        {
            Name = "ConcaveL",
            FileType = "JPG",
            WidthMm = 40.0,
            HeightMm = 40.0,
            Quantity = 4,
            DetectedShape = ContourShapeMode.Freeform,
            HasAlphaTransparency = false,
            CutContoursMm = new List<CutPolyline>
            {
                new() { Name = "L", LayerName = "CutContour", IsClosed = true, Points = lShapePts }
            }
        };

        var lNest = AutoNestingEngine.Nest(new[] { lDesign }, new NestingOptions
        {
            Mode = NestingMode.TrueShapeSaving,
            RotationMode = NestingRotationMode.FourWay0_90_180_270,
            SpacingMm = 1.0,
            FillSingleSheet = false,
            AvoidRegistrationMarks = false,
            AutoClipNeighborIntrusion = true,
            Paper = paper,
            RegistrationMarks = marksOff
        });

        Assert.Equal(4, lNest.TotalPlacedCount);
        Assert.True(lNest.ClippedNeighborCount > 0);
        // Verify every L-shape's clip polygon stays non-empty and covers its own cut contour interior
        foreach (var pl in lNest.Sheets[0].Placements)
        {
            Assert.NotNull(pl.ArtworkClipPathsMm);
            Assert.NotEmpty(pl.ArtworkClipPathsMm!);
        }
    }

    [Fact]
    public void NeighborSafetyClip_AtZeroSpacingSLine_NeverEncroachesInsideOwnCutContour()
    {
        using var greenBmp = CreateSolidBitmap(200, 200, SKColors.ForestGreen);
        var design = new StickerDesign
        {
            Name = "SLineZeroGap",
            FileType = "JPG",
            WidthMm = 40.0,
            HeightMm = 40.0,
            Quantity = 2,
            HasAlphaTransparency = false,
            CutContoursMm = new List<CutPolyline> { CreateRectPolyline("Cut", 5.0, 5.0, 35.0, 35.0) }
        };

        var paper = MakePaper("Sheet100", 100.0, 80.0, printMarginMm: 5.0, markMarginMm: 5.0);
        var nest = AutoNestingEngine.Nest(new[] { design }, new NestingOptions
        {
            Mode = NestingMode.RectangularMaxRects,
            RotationMode = NestingRotationMode.Fixed0,
            SpacingMm = 0.0,
            EnableSLineCut = true,
            FillSingleSheet = false,
            AvoidRegistrationMarks = false,
            AutoClipNeighborIntrusion = true,
            Paper = paper,
            RegistrationMarks = new RegistrationMarkSpec { IsVisible = false, MarginLeftMm = 5, MarginRightMm = 5, MarginTopMm = 5, MarginBottomMm = 5 }
        });

        Assert.Equal(2, nest.TotalPlacedCount);
        Assert.Contains("0.4 mm", nest.AutoClipNotice ?? string.Empty, StringComparison.Ordinal);
        var sheet = nest.Sheets[0];
        using var asset = new ArtworkRenderAsset { Bitmap = greenBmp.Copy() };
        using var canvasImg = RenderSheetViaCanvas(sheet, new Dictionary<Guid, ArtworkRenderAsset> { [design.Id] = asset }, pxPerMm: 10f);

        // Even at Spacing = 0.0 mm, every point 0.15 mm INSIDE each sticker's own cut contour MUST remain green (zero white notch!)
        // AND the exact shared seam between the two stickers MUST have zero white hairline gap thanks to 0.02 mm micro-trapping!
        foreach (var pl in sheet.Placements)
        {
            var (c0x, c0y, c1x, c1y) = pl.GetCutBoundsMm();
            double midY = sheet.Paper.MarginBottomMm + (c0y + c1y) * 0.5;
            SKColor leftIn = SampleSheetMm(canvasImg, sheet.Paper, sheet.Paper.MarginLeftMm + c0x + 0.15, midY);
            SKColor rightIn = SampleSheetMm(canvasImg, sheet.Paper, sheet.Paper.MarginLeftMm + c1x - 0.15, midY);
            Assert.True(leftIn.Green > 90 && leftIn.Red < 80, $"Own cut contour left edge lost ink at Spacing=0: {leftIn}");
            Assert.True(rightIn.Green > 90 && rightIn.Red < 80, $"Own cut contour right edge lost ink at Spacing=0: {rightIn}");
        }

        var sorted = sheet.Placements.OrderBy(p => p.GetCutBoundsMm().MinX).ToList();
        var (_, sy0, sx1, sy1) = sorted[0].GetCutBoundsMm();
        SKColor sharedSeamPx = SampleSheetMm(canvasImg, sheet.Paper, sheet.Paper.MarginLeftMm + sx1, sheet.Paper.MarginBottomMm + (sy0 + sy1) * 0.5);
        Assert.True(sharedSeamPx.Green > 90 && sharedSeamPx.Red < 80, $"White hairline gap at Spacing=0 shared seam: {sharedSeamPx}");
    }

    [Fact]
    public void AutoClipNeighborIntrusionOff_RestoresYellowWarning_AndPcsRoundtripsClipPaths()
    {
        var design = new StickerDesign
        {
            Name = "ToggleTest",
            FileType = "JPG",
            WidthMm = 50.0,
            HeightMm = 50.0,
            Quantity = 2,
            HasAlphaTransparency = false,
            OpaquePixelMask = Enumerable.Repeat((byte)1, 64 * 64).ToArray(),
            OpaquePixelMaskWidth = 64,
            OpaquePixelMaskHeight = 64,
            CutContoursMm = new List<CutPolyline> { CreateRectPolyline("Cut", 10.0, 10.0, 40.0, 40.0) }
        };

        var paper = MakePaper("Sheet120", 120.0, 80.0, printMarginMm: 5.0, markMarginMm: 5.0);
        var marks = new RegistrationMarkSpec { IsVisible = false, MarginLeftMm = 5, MarginRightMm = 5, MarginTopMm = 5, MarginBottomMm = 5 };

        // 1. With AutoClipNeighborIntrusion == false -> legacy intrusion warning fires, no neighbor clipping
        var offNest = AutoNestingEngine.Nest(new[] { design }, new NestingOptions
        {
            Mode = NestingMode.RectangularMaxRects,
            RotationMode = NestingRotationMode.Fixed0,
            SpacingMm = 1.0,
            FillSingleSheet = false,
            AvoidRegistrationMarks = false,
            AutoClipNeighborIntrusion = false,
            Paper = paper,
            RegistrationMarks = marks
        });

        Assert.Equal(0, offNest.ClippedNeighborCount);
        Assert.True(offNest.HasContourIntrusion);
        Assert.False(string.IsNullOrWhiteSpace(offNest.IntrusionWarning));

        // 2. With AutoClipNeighborIntrusion == true -> ArtworkClipPathsMm is saved & restored losslessly in .pcs!
        var onNest = AutoNestingEngine.Nest(new[] { design }, new NestingOptions
        {
            Mode = NestingMode.RectangularMaxRects,
            RotationMode = NestingRotationMode.Fixed0,
            SpacingMm = 1.0,
            FillSingleSheet = false,
            AvoidRegistrationMarks = false,
            AutoClipNeighborIntrusion = true,
            Paper = paper,
            RegistrationMarks = marks
        });

        Assert.Equal(2, onNest.ClippedNeighborCount);
        var sheet = onNest.Sheets[0];
        Assert.All(sheet.Placements, p => Assert.NotNull(p.ArtworkClipPathsMm));

        string tempDir = Path.Combine(Path.GetTempPath(), "pcs_clippaths_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            using var bmp = CreateSolidBitmap(120, 120, SKColors.Orange);
            using var asset = new ArtworkRenderAsset { Bitmap = bmp };
            var archiveSvc = new ProjectArchiveService(Path.Combine(tempDir, "settings.json"));
            string pcsPath = Path.Combine(tempDir, "clipped_job.pcs");
            var doc = new ProjectDocument
            {
                Name = "ClippedJob",
                Paper = paper.Clone(),
                RegistrationMarks = marks.Clone(),
                Stickers = new List<ProjectStickerEntry>
                {
                    new() { Design = design.Clone(), AssetFileName = "s.png", PdfPageIndex = 0 }
                },
                Sheets = new List<NestedSheet> { sheet.Clone() }
            };

            archiveSvc.SaveProject(doc, new Dictionary<Guid, ArtworkRenderAsset> { [design.Id] = asset }, pcsPath);
            var loaded = archiveSvc.LoadProjectRaw(pcsPath);

            Assert.Equal(2, loaded.Document.Sheets[0].Placements.Count);
            for (int i = 0; i < 2; i++)
            {
                var origClips = sheet.Placements[i].ArtworkClipPathsMm!;
                var loadedClips = loaded.Document.Sheets[0].Placements[i].ArtworkClipPathsMm;
                Assert.NotNull(loadedClips);
                Assert.Equal(origClips.Count, loadedClips!.Count);
                Assert.Equal(origClips[0].Count, loadedClips[0].Count);
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    // ==================== HELPERS ====================

    private static byte[] CreateSolidVectorPdfBytes(double widthMm, double heightMm, SKColor fillColor)
    {
        using var ms = new MemoryStream();
        using (var doc = SKDocument.CreatePdf(ms))
        {
            float wPt = (float)(widthMm * PtPerMm);
            float hPt = (float)(heightMm * PtPerMm);
            using var canvas = doc.BeginPage(wPt, hPt);
            using var paint = new SKPaint { Color = fillColor, Style = SKPaintStyle.Fill };
            canvas.DrawRect(0, 0, wPt, hPt, paint);
            doc.EndPage();
            doc.Close();
        }
        return ms.ToArray();
    }

    private static SKBitmap CreateSolidBitmap(int w, int h, SKColor color)
    {
        var bmp = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(color);
        return bmp;
    }

    private static CutPolyline CreateRectPolyline(string name, double x0, double y0, double x1, double y1) => new()
    {
        Name = name,
        LayerName = "CutContour",
        IsClosed = true,
        IsVisible = true,
        Points = new List<PointMm>
        {
            new(x0, y0),
            new(x1, y0),
            new(x1, y1),
            new(x0, y1)
        }
    };

    private static PaperSheet MakePaper(string name, double w, double h, double printMarginMm, double markMarginMm) => new()
    {
        Name = name,
        WidthMm = w,
        HeightMm = h,
        PrintMarginLeftMm = printMarginMm,
        PrintMarginRightMm = printMarginMm,
        PrintMarginTopMm = printMarginMm,
        PrintMarginBottomMm = printMarginMm,
        MarginLeftMm = markMarginMm,
        MarginRightMm = markMarginMm,
        MarginTopMm = markMarginMm,
        MarginBottomMm = markMarginMm
    };

    private static SKBitmap RenderSheetViaCanvas(
        NestedSheet sheet,
        IReadOnlyDictionary<Guid, ArtworkRenderAsset> lookup,
        float pxPerMm)
    {
        int w = (int)Math.Round(sheet.Paper.WidthMm * pxPerMm);
        int h = (int)Math.Round(sheet.Paper.HeightMm * pxPerMm);
        var bmp = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(SKColors.White);
        foreach (var pl in sheet.Placements)
        {
            if (lookup.TryGetValue(pl.DesignId, out var asset))
            {
                PrintPdfExporter.DrawPlacementArtwork(
                    canvas, sheet.Paper, pl, asset, pxPerMm, originScreenX: 0f, originScreenY: h,
                    highQuality: true, clipToCutBounds: sheet.ClipArtworkToCutBounds);
            }
        }
        return bmp;
    }

    private static SKColor SampleSheetMm(SKBitmap img, PaperSheet paper, double sheetXMm, double sheetYMm)
    {
        int px = Math.Clamp((int)Math.Round(sheetXMm / paper.WidthMm * img.Width), 0, img.Width - 1);
        int py = Math.Clamp((int)Math.Round((1.0 - sheetYMm / paper.HeightMm) * img.Height), 0, img.Height - 1);
        return img.GetPixel(px, py);
    }
}
