using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using PrintCutStudio.Core.Models;
using PrintCutStudio.Core.Services;
using PrintCutStudio.Drivers.Export;
using PrintCutStudio.Drivers.Projects;
using SkiaSharp;
using Xunit;

namespace PrintCutStudio.Tests;

/// <summary>
/// Comprehensive verification suite for PDF Vector, Hybrid (Vector + Embedded Bitmap),
/// Mixed Sheets (PDF + PNG + JPG), .pcs multi-page PDF SHA-256 deduplication & 240px thumbnails,
/// native Spot CutContour extraction + print-layer stripping, vector ClipArtworkToCutBounds,
/// and VectorPdfImpositionException guardrails.
/// </summary>
public sealed class PdfVectorAndHybridTests
{
    private const double PtPerMm = 72.0 / 25.4;

    [Fact]
    public void PureVectorPdf_ExportPdfX4_PreservesFormXObject_PdfX1aFlattensCmyk_AndPcsRoundtrips()
    {
        byte[] sourcePdf = CreatePureVectorPdfBytes(50.0, 40.0, SKColors.RoyalBlue, SKColors.Gold);
        using SKBitmap previewBmp = PDFtoImage.Conversion.ToImage(
            sourcePdf,
            page: 0,
            options: new PDFtoImage.RenderOptions(Dpi: 200, BackgroundColor: SKColors.Transparent));

        var design = CreateDesignWithRectContour("VectorLogo", "PDF", 50.0, 40.0);
        using var asset = new ArtworkRenderAsset
        {
            Bitmap = previewBmp.Copy(),
            OriginalPdfBytes = sourcePdf,
            OriginalPdfPageIndex = 0,
            OriginalPdfWidthPt = 50.0 * PtPerMm,
            OriginalPdfHeightPt = 40.0 * PtPerMm
        };

        var sheet = BuildSinglePlacementSheet(design, placementXMm: 20.0, placementYMm: 20.0, rotationDeg: 0.0);
        var lookup = new Dictionary<Guid, ArtworkRenderAsset> { [design.Id] = asset };

        // 1. Export PDF/X-4 -> keeps native vector Form XObject + OutputIntent
        using var x4Ms = new MemoryStream();
        PrintPdfExporter.ExportToStream(x4Ms, new[] { sheet }, lookup, new PdfExportOptions
        {
            Standard = PdfStandard.PdfX4,
            ColorSpace = PdfColorSpace.CmykIcc,
            CutLineMode = PdfCutLineMode.RedProof,
            IncludeRegistrationMarks = true
        });
        byte[] x4Bytes = x4Ms.ToArray();
        string x4Ascii = Encoding.Latin1.GetString(x4Bytes);

        Assert.Equal(1, PDFtoImage.Conversion.GetPageCount(x4Bytes));
        Assert.Matches(@"/Subtype\s*/Form\b", x4Ascii);
        Assert.Contains("/OutputIntents", x4Ascii, StringComparison.Ordinal);
        Assert.Contains("/GTS_PDFX", x4Ascii, StringComparison.Ordinal);

        // Verify center of sticker renders blue/gold (not blank white) at exact 1:1 mm position
        using var x4Rendered = PDFtoImage.Conversion.ToImage(x4Bytes, page: 0, options: new PDFtoImage.RenderOptions(Dpi: 150));
        SKColor centerPx = SampleMm(x4Rendered, sheet.Paper, sheet.Paper.MarginLeftMm + 45.0, sheet.Paper.MarginBottomMm + 40.0);
        Assert.True(centerPx.Red < 245 || centerPx.Green < 245 || centerPx.Blue < 245,
            $"Expected visible vector artwork at sticker center, got {centerPx}");

        // 2. Export PDF/X-1a -> flattens to opaque DeviceCMYK with zero SMask transparency
        using var x1aMs = new MemoryStream();
        PrintPdfExporter.ExportToStream(x1aMs, new[] { sheet }, lookup, new PdfExportOptions
        {
            Standard = PdfStandard.PdfX1a,
            ColorSpace = PdfColorSpace.CmykIcc,
            Dpi = 150,
            CutLineMode = PdfCutLineMode.None,
            IncludeRegistrationMarks = true
        });
        byte[] x1aBytes = x1aMs.ToArray();
        string x1aAscii = Encoding.Latin1.GetString(x1aBytes);

        Assert.Equal(1, PDFtoImage.Conversion.GetPageCount(x1aBytes));
        Assert.Contains("/DeviceCMYK", x1aAscii, StringComparison.Ordinal);
        Assert.Contains("/OutputIntents", x1aAscii, StringComparison.Ordinal);
        Assert.DoesNotContain("/SMask", x1aAscii, StringComparison.Ordinal);

        // 3. Save & Reload .pcs -> original PDF bytes roundtrip losslessly
        string tempDir = Path.Combine(Path.GetTempPath(), "pcs_vec_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var archiveSvc = new ProjectArchiveService(Path.Combine(tempDir, "settings.json"));
            string pcsPath = Path.Combine(tempDir, "vector_job.pcs");
            var doc = new ProjectDocument
            {
                Name = "VectorJob",
                Paper = sheet.Paper.Clone(),
                RegistrationMarks = sheet.RegistrationMarks.Clone(),
                Stickers = new List<ProjectStickerEntry>
                {
                    new() { Design = design.Clone(), AssetFileName = "placeholder.pdf", PdfPageIndex = 0 }
                },
                Sheets = new List<NestedSheet> { sheet.Clone() }
            };

            archiveSvc.SaveProject(doc, lookup, pcsPath);
            var loaded = archiveSvc.LoadProjectRaw(pcsPath);
            string savedAssetKey = loaded.Document.Stickers[0].AssetFileName;
            Assert.True(loaded.AssetsByFileName.TryGetValue(savedAssetKey, out byte[]? roundtrippedPdf));
            Assert.Equal(sourcePdf, roundtrippedPdf);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void HybridPdf_VectorPlusEmbeddedImage_PreservesBothAcrossAllFourRotations()
    {
        byte[] hybridPdf = CreateHybridVectorAndImagePdfBytes(50.0, 30.0);
        using SKBitmap previewBmp = PDFtoImage.Conversion.ToImage(
            hybridPdf,
            page: 0,
            options: new PDFtoImage.RenderOptions(Dpi: 200, BackgroundColor: SKColors.Transparent));

        var design = CreateDesignWithRectContour("HybridSticker", "PDF", 50.0, 30.0);
        using var asset = new ArtworkRenderAsset
        {
            Bitmap = previewBmp.Copy(),
            OriginalPdfBytes = hybridPdf,
            OriginalPdfPageIndex = 0,
            OriginalPdfWidthPt = 50.0 * PtPerMm,
            OriginalPdfHeightPt = 30.0 * PtPerMm
        };

        var paper = MakePaper("A4", 210, 297, 5);
        var sheet = new NestedSheet
        {
            SheetIndex = 1,
            Paper = paper,
            RegistrationMarks = new RegistrationMarkSpec { IsVisible = false },
            Placements = new List<NestedPlacement>
            {
                CreatePlacement(design, 15, 20, 0),
                CreatePlacement(design, 85, 20, 90),
                CreatePlacement(design, 15, 90, 180),
                CreatePlacement(design, 85, 90, 270)
            }
        };

        var lookup = new Dictionary<Guid, ArtworkRenderAsset> { [design.Id] = asset };

        using var outMs = new MemoryStream();
        PrintPdfExporter.ExportToStream(outMs, new[] { sheet }, lookup, new PdfExportOptions
        {
            Standard = PdfStandard.PdfX4,
            ColorSpace = PdfColorSpace.KeepOriginal,
            CutLineMode = PdfCutLineMode.None,
            IncludeRegistrationMarks = false
        });
        byte[] pdfBytes = outMs.ToArray();
        string pdfAscii = Encoding.Latin1.GetString(pdfBytes);

        Assert.Equal(1, PDFtoImage.Conversion.GetPageCount(pdfBytes));
        Assert.Matches(@"/Subtype\s*/Form\b", pdfAscii);

        using var rendered = PDFtoImage.Conversion.ToImage(pdfBytes, page: 0, options: new PDFtoImage.RenderOptions(Dpi: 150));

        // Check every single rotated placement renders both its embedded raster half (crimson) and vector half (emerald)
        foreach (var pl in sheet.Placements)
        {
            var (rw, rh) = NestedPlacement.GetRotatedBoxSize(pl.ArtworkWidthMm, pl.ArtworkHeightMm, pl.RotationDegrees);
            double cx = paper.MarginLeftMm + pl.ArtworkXMm + rw * 0.5;
            double cy = paper.MarginBottomMm + pl.ArtworkYMm + rh * 0.5;

            // Sample grid across the placement bounding box to verify BOTH crimson raster pixels and green vector pixels survived
            bool foundCrimson = false;
            bool foundGreen = false;
            for (double dx = -rw * 0.35; dx <= rw * 0.35; dx += rw * 0.175)
            {
                for (double dy = -rh * 0.35; dy <= rh * 0.35; dy += rh * 0.175)
                {
                    SKColor px = SampleMm(rendered, paper, cx + dx, cy + dy);
                    if (px.Red > 170 && px.Green < 90 && px.Blue < 90) foundCrimson = true;
                    if (px.Green > 130 && px.Red < 90 && px.Blue < 110) foundGreen = true;
                }
            }

            Assert.True(foundCrimson, $"Missing embedded raster image pixels at rotation {pl.RotationDegrees}°");
            Assert.True(foundGreen, $"Missing vector overlay pixels at rotation {pl.RotationDegrees}°");
        }
    }

    [Fact]
    public void MixedSheet_PdfPlusPngPlusJpg_AndMultiPagePdfDeduplicatesInPcsWith240pxThumbnail()
    {
        // 1. Multi-page PDF (3 pages, distinct fill per page)
        byte[] multiPagePdf = CreateMultiPageVectorPdfBytes(40.0, 30.0, new[] { SKColors.DarkBlue, SKColors.DarkGreen, SKColors.DarkOrange });

        var pdfDesigns = new List<StickerDesign>();
        var assets = new Dictionary<Guid, ArtworkRenderAsset>();
        try
        {
            for (int p = 0; p < 3; p++)
            {
                using var bmp = PDFtoImage.Conversion.ToImage(multiPagePdf, page: p, options: new PDFtoImage.RenderOptions(Dpi: 250));
                var d = CreateDesignWithRectContour($"MultiPdf_P{p + 1}", "PDF", 40.0, 30.0);
                pdfDesigns.Add(d);
                assets[d.Id] = new ArtworkRenderAsset
                {
                    Bitmap = bmp.Copy(),
                    OriginalPdfBytes = multiPagePdf,
                    OriginalPdfPageIndex = p,
                    OriginalPdfWidthPt = 40.0 * PtPerMm,
                    OriginalPdfHeightPt = 30.0 * PtPerMm
                };
            }

            // 2. Transparent PNG sticker (400x400 px so thumbnail scaling hits exactly 240px)
            var pngBmp = CreateSolidStickerBitmap(400, 300, SKColors.Purple, transparentBorder: true);
            var pngDesign = CreateDesignWithRectContour("StickerPng", "PNG", 40.0, 30.0);
            assets[pngDesign.Id] = new ArtworkRenderAsset { Bitmap = pngBmp };

            // 3. JPEG sticker with raw JPEG bytes passthrough
            var jpgBmp = CreateSolidStickerBitmap(320, 240, SKColors.Crimson, transparentBorder: false);
            byte[] rawJpeg;
            using (var img = SKImage.FromBitmap(jpgBmp))
            using (var data = img.Encode(SKEncodedImageFormat.Jpeg, 92))
                rawJpeg = data.ToArray();
            var jpgDesign = CreateDesignWithRectContour("StickerJpg", "JPG", 40.0, 30.0);
            assets[jpgDesign.Id] = new ArtworkRenderAsset
            {
                Bitmap = jpgBmp,
                OriginalJpegBytes = rawJpeg,
                OriginalJpegIsCmyk = false
            };

            var paper = MakePaper("A4", 210, 297, 5);
            var sheet = new NestedSheet
            {
                SheetIndex = 1,
                Paper = paper,
                RegistrationMarks = new RegistrationMarkSpec { IsVisible = true },
                Placements = new List<NestedPlacement>
                {
                    CreatePlacement(pdfDesigns[0], 15, 20, 0),
                    CreatePlacement(pdfDesigns[1], 65, 20, 0),
                    CreatePlacement(pdfDesigns[2], 115, 20, 0),
                    CreatePlacement(pngDesign, 15, 70, 0),
                    CreatePlacement(jpgDesign, 65, 70, 0)
                }
            };

            // Export mixed PDF/X-4 sheet
            using var exportMs = new MemoryStream();
            PrintPdfExporter.ExportToStream(exportMs, new[] { sheet }, assets, new PdfExportOptions
            {
                Standard = PdfStandard.PdfX4,
                ColorSpace = PdfColorSpace.CmykIcc,
                CutLineMode = PdfCutLineMode.None,
                IncludeRegistrationMarks = true
            });
            byte[] mixedPdfBytes = exportMs.ToArray();
            Assert.Equal(1, PDFtoImage.Conversion.GetPageCount(mixedPdfBytes));
            Assert.Matches(@"/Subtype\s*/Form\b", Encoding.Latin1.GetString(mixedPdfBytes));

            // Verify all 5 mixed stickers rendered visibly at their exact coordinates
            using var rendered = PDFtoImage.Conversion.ToImage(mixedPdfBytes, page: 0, options: new PDFtoImage.RenderOptions(Dpi: 150));
            foreach (var pl in sheet.Placements)
            {
                SKColor c = SampleMm(rendered, paper, paper.MarginLeftMm + pl.ArtworkXMm + 20.0, paper.MarginBottomMm + pl.ArtworkYMm + 15.0);
                Assert.True(c.Red < 240 || c.Green < 240 || c.Blue < 240,
                    $"Expected visible mixed sticker '{pl.DesignName}' at center, got {c}");
            }

            // Save .pcs archive and verify SHA-256 deduplication of 3-page PDF + 240px thumbnail
            string tempDir = Path.Combine(Path.GetTempPath(), "pcs_mixed_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                var archiveSvc = new ProjectArchiveService(Path.Combine(tempDir, "settings.json"));
                string pcsPath = Path.Combine(tempDir, "mixed_job.pcs");
                var doc = new ProjectDocument
                {
                    Name = "MixedJob",
                    Paper = paper.Clone(),
                    RegistrationMarks = sheet.RegistrationMarks.Clone(),
                    Stickers = new List<ProjectStickerEntry>
                    {
                        new() { Design = pdfDesigns[0].Clone(), AssetFileName = "p1.pdf", PdfPageIndex = 0 },
                        new() { Design = pdfDesigns[1].Clone(), AssetFileName = "p2.pdf", PdfPageIndex = 1 },
                        new() { Design = pdfDesigns[2].Clone(), AssetFileName = "p3.pdf", PdfPageIndex = 2 },
                        new() { Design = pngDesign.Clone(), AssetFileName = "png.png", PdfPageIndex = 0 },
                        new() { Design = jpgDesign.Clone(), AssetFileName = "jpg.jpg", PdfPageIndex = 0 }
                    },
                    Sheets = new List<NestedSheet> { sheet.Clone() }
                };

                archiveSvc.SaveProject(doc, assets, pcsPath);

                using (var zip = ZipFile.OpenRead(pcsPath))
                {
                    var pdfEntries = zip.Entries
                        .Where(e => e.FullName.StartsWith("assets/", StringComparison.OrdinalIgnoreCase) &&
                                    e.FullName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    Assert.Single(pdfEntries);
                    Assert.StartsWith("assets/pdf_", pdfEntries[0].FullName, StringComparison.OrdinalIgnoreCase);

                    var thumbEntry = zip.GetEntry("thumb.png");
                    Assert.NotNull(thumbEntry);
                    using var ts = thumbEntry!.Open();
                    using var thumbBmp = SKBitmap.Decode(ts);
                    Assert.NotNull(thumbBmp);
                    Assert.Equal(240, Math.Max(thumbBmp!.Width, thumbBmp.Height));
                }

                var loaded = archiveSvc.LoadProjectRaw(pcsPath);
                Assert.Equal(5, loaded.Document.Stickers.Count);
                Assert.Equal(loaded.Document.Stickers[0].AssetFileName, loaded.Document.Stickers[1].AssetFileName);
                Assert.Equal(loaded.Document.Stickers[0].AssetFileName, loaded.Document.Stickers[2].AssetFileName);
                Assert.Equal(0, loaded.Document.Stickers[0].PdfPageIndex);
                Assert.Equal(1, loaded.Document.Stickers[1].PdfPageIndex);
                Assert.Equal(2, loaded.Document.Stickers[2].PdfPageIndex);
            }
            finally
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
        }
        finally
        {
            foreach (var a in assets.Values)
                a.Dispose();
        }
    }

    [Fact]
    public void SpotCutContourPdf_ExtractsExactNativeBezier_StripsPrintInk_AndSupportsOffset()
    {
        // Build a synthetic CorelDRAW/Illustrator-style 60x40mm PDF with:
        // - Blue filled artwork box at [10..50] x [8..32] mm
        // - Bright magenta Spot /CutContour closed path (3 straight edges + 1 Cubic Bézier arch) at [5..55] x [5..35] mm
        const double pageW = 60.0;
        const double pageH = 40.0;
        byte[] spotPdf = CreateSyntheticSpotCutContourPdfBytes(pageW, pageH, "CutContour");

        var res = PdfSpotCutContourExtractor.ExtractAndStripSpotCutContours(spotPdf, 0, pageW, pageH);

        Assert.Equal("CutContour", res.DetectedSpotName);
        Assert.Single(res.ExtractedContoursMm);
        Assert.NotNull(res.CleanPrintPdfBytes);

        var contour = res.ExtractedContoursMm[0];
        Assert.True(contour.HasBezierCurve);
        Assert.True(contour.IsClosed);
        Assert.Contains(contour.BezierSegments!, s => s.IsCubic);

        double minX = contour.Points.Min(p => p.X);
        double maxX = contour.Points.Max(p => p.X);
        double minY = contour.Points.Min(p => p.Y);
        double maxY = contour.Points.Max(p => p.Y);

        Assert.InRange(minX, 4.95, 5.05);
        Assert.InRange(maxX, 54.95, 55.05);
        Assert.InRange(minY, 4.95, 5.05);
        Assert.InRange(maxY, 34.80, 35.20);

        // Verify original PDF renders visible magenta ink along the bottom Spot CutContour edge (y = 5mm, x = 30mm),
        // while CleanPrintPdfBytes has ZERO magenta ink there and STILL keeps the blue print artwork at center (30mm, 20mm)!
        var pagePaper = MakePaper("Sticker", pageW, pageH, 0);
        using var origRender = PDFtoImage.Conversion.ToImage(spotPdf, page: 0, options: new PDFtoImage.RenderOptions(Dpi: 200));
        using var cleanRender = PDFtoImage.Conversion.ToImage(res.CleanPrintPdfBytes!, page: 0, options: new PDFtoImage.RenderOptions(Dpi: 200));

        bool origHasMagentaOnCutLine = HasMagentaNearMm(origRender, pagePaper, 30.0, 5.0, radiusPx: 4);
        bool cleanHasMagentaOnCutLine = HasMagentaNearMm(cleanRender, pagePaper, 30.0, 5.0, radiusPx: 4);
        SKColor cleanCenterPx = SampleMm(cleanRender, pagePaper, 30.0, 20.0);

        Assert.True(origHasMagentaOnCutLine, "Original Spot PDF should show magenta CutContour stroke before stripping.");
        Assert.False(cleanHasMagentaOnCutLine, "CleanPrintPdfBytes must strip Spot CutContour stroke so it never prints.");
        Assert.True(cleanCenterPx.Blue > 150 && cleanCenterPx.Red < 80,
            $"Blue artwork in CleanPrintPdfBytes must remain intact, got {cleanCenterPx}");

        // Verify OffsetContoursMm (+2.0 mm expands width & height by +4.0 mm)
        var expanded = AutoContourEngine.OffsetContoursMm(res.ExtractedContoursMm, offsetMm: 2.0, smoothness: 35.0);
        Assert.Single(expanded);
        var (expW, expH) = expanded[0].GetBoundingSizeMm();
        Assert.InRange(expW, (maxX - minX) + 3.85, (maxX - minX) + 4.15);
        Assert.InRange(expH, (maxY - minY) + 3.85, (maxY - minY) + 4.15);

        // Verify non-Spot PDF returns empty result cleanly
        byte[] plainPdf = CreatePureVectorPdfBytes(50.0, 40.0, SKColors.Teal, SKColors.White);
        var plainRes = PdfSpotCutContourExtractor.ExtractAndStripSpotCutContours(plainPdf, 0, 50.0, 40.0);
        Assert.Empty(plainRes.ExtractedContoursMm);
        Assert.Null(plainRes.CleanPrintPdfBytes);
    }

    [Fact]
    public void SpotCutContourPdf_RoundtripsPrintCutStudioOwnExportedSpotPdf()
    {
        var design = CreateDesignWithRectContour("OwnSpot", "PNG", 45.0, 35.0);
        using var bmp = CreateSolidStickerBitmap(240, 180, SKColors.SeaGreen, transparentBorder: false);
        using var asset = new ArtworkRenderAsset { Bitmap = bmp };

        var sheet = BuildSinglePlacementSheet(design, placementXMm: 20.0, placementYMm: 25.0, rotationDeg: 0.0);
        using var ms = new MemoryStream();
        PrintPdfExporter.ExportToStream(ms, new[] { sheet }, new Dictionary<Guid, ArtworkRenderAsset> { [design.Id] = asset }, new PdfExportOptions
        {
            Standard = PdfStandard.PdfX4,
            ColorSpace = PdfColorSpace.CmykIcc,
            CutLineMode = PdfCutLineMode.SpotCutContour,
            IncludeRegistrationMarks = false
        });

        byte[] exportedSpotPdf = ms.ToArray();
        var extracted = PdfSpotCutContourExtractor.ExtractAndStripSpotCutContours(
            exportedSpotPdf, 0, sheet.Paper.WidthMm, sheet.Paper.HeightMm);

        Assert.Equal("CutContour", extracted.DetectedSpotName);
        Assert.Single(extracted.ExtractedContoursMm);
        Assert.NotNull(extracted.CleanPrintPdfBytes);

        var (w, h) = extracted.ExtractedContoursMm[0].GetBoundingSizeMm();
        Assert.InRange(w, 44.8, 45.2);
        Assert.InRange(h, 34.8, 35.2);
    }

    [Fact]
    public void CorruptPdf_ThrowsVectorPdfImpositionException_UnlessFallbackExplicitlyAllowed()
    {
        var design = CreateDesignWithRectContour("CorruptPdf", "PDF", 40.0, 30.0);
        using var fallbackBmp = CreateSolidStickerBitmap(240, 180, SKColors.ForestGreen, transparentBorder: false);
        using var asset = new ArtworkRenderAsset
        {
            Bitmap = fallbackBmp,
            OriginalPdfBytes = Encoding.ASCII.GetBytes("%PDF-1.7\nCORRUPTED_BINARY_GARBAGE_NO_XREF"),
            OriginalPdfPageIndex = 0,
            OriginalPdfWidthPt = 40.0 * PtPerMm,
            OriginalPdfHeightPt = 30.0 * PtPerMm
        };

        var sheet = BuildSinglePlacementSheet(design, placementXMm: 20.0, placementYMm: 20.0, rotationDeg: 0.0);
        var lookup = new Dictionary<Guid, ArtworkRenderAsset> { [design.Id] = asset };

        // Default (AllowRasterFallbackOnVectorError == false) MUST throw instead of silently rasterizing!
        using (var failMs = new MemoryStream())
        {
            Assert.Throws<VectorPdfImpositionException>(() =>
                PrintPdfExporter.ExportToStream(failMs, new[] { sheet }, lookup, new PdfExportOptions
                {
                    Standard = PdfStandard.PdfX4,
                    ColorSpace = PdfColorSpace.CmykIcc,
                    AllowRasterFallbackOnVectorError = false
                }));
        }

        // Explicit opt-in (AllowRasterFallbackOnVectorError == true) succeeds cleanly via raster fallback
        using var okMs = new MemoryStream();
        PrintPdfExporter.ExportToStream(okMs, new[] { sheet }, lookup, new PdfExportOptions
        {
            Standard = PdfStandard.PdfX4,
            ColorSpace = PdfColorSpace.Srgb,
            Dpi = 150,
            AllowRasterFallbackOnVectorError = true
        });
        byte[] okBytes = okMs.ToArray();
        Assert.Equal(1, PDFtoImage.Conversion.GetPageCount(okBytes));

        using var rendered = PDFtoImage.Conversion.ToImage(okBytes, page: 0, options: new PDFtoImage.RenderOptions(Dpi: 150));
        SKColor center = SampleMm(rendered, sheet.Paper, sheet.Paper.MarginLeftMm + 40.0, sheet.Paper.MarginBottomMm + 35.0);
        Assert.True(center.Green > 100 && center.Red < 80, $"Expected green raster fallback pixels, got {center}");
    }

    [Fact]
    public void ClipArtworkToCutBounds_ClipsNativeVectorPdfCleanlyOutsideCutBounds()
    {
        // Full-bleed red vector PDF (60x40 mm), but cut contour only covers the inner [15..45] x [10..30] mm
        byte[] redPdf = CreatePureVectorPdfBytes(60.0, 40.0, SKColors.Red, SKColors.Red);
        using var previewBmp = PDFtoImage.Conversion.ToImage(redPdf, page: 0, options: new PDFtoImage.RenderOptions(Dpi: 150));

        var innerContour = CreateRectPolyline("InnerCut", 15.0, 10.0, 45.0, 30.0);
        var design = new StickerDesign
        {
            Name = "ClippedPdf",
            FileType = "PDF",
            WidthMm = 60.0,
            HeightMm = 40.0,
            CutContoursMm = new List<CutPolyline> { innerContour }
        };
        using var asset = new ArtworkRenderAsset
        {
            Bitmap = previewBmp.Copy(),
            OriginalPdfBytes = redPdf,
            OriginalPdfPageIndex = 0,
            OriginalPdfWidthPt = 60.0 * PtPerMm,
            OriginalPdfHeightPt = 40.0 * PtPerMm
        };

        var sheet = BuildSinglePlacementSheet(design, placementXMm: 20.0, placementYMm: 20.0, rotationDeg: 0.0);
        sheet.ClipArtworkToCutBounds = true;

        using var ms = new MemoryStream();
        PrintPdfExporter.ExportToStream(ms, new[] { sheet }, new Dictionary<Guid, ArtworkRenderAsset> { [design.Id] = asset }, new PdfExportOptions
        {
            Standard = PdfStandard.PdfX4,
            ColorSpace = PdfColorSpace.KeepOriginal,
            CutLineMode = PdfCutLineMode.None,
            IncludeRegistrationMarks = false
        });
        byte[] outPdf = ms.ToArray();
        Assert.Matches(@"/Subtype\s*/Form\b", Encoding.Latin1.GetString(outPdf));

        using var rendered = PDFtoImage.Conversion.ToImage(outPdf, page: 0, options: new PDFtoImage.RenderOptions(Dpi: 150));

        // Center of sticker (local 30, 20) MUST remain red
        SKColor inside = SampleMm(rendered, sheet.Paper, sheet.Paper.MarginLeftMm + 20.0 + 30.0, sheet.Paper.MarginBottomMm + 20.0 + 20.0);
        Assert.True(inside.Red > 180 && inside.Green < 70, $"Expected red inside cut clip, got {inside}");

        // Corner margin (local 5, 5 -> outside [15..45]x[10..30]) MUST be clipped to white!
        SKColor outside = SampleMm(rendered, sheet.Paper, sheet.Paper.MarginLeftMm + 20.0 + 5.0, sheet.Paper.MarginBottomMm + 20.0 + 5.0);
        Assert.True(outside.Red > 245 && outside.Green > 245 && outside.Blue > 245,
            $"Expected clipped white outside cut bounds on native PDF, got {outside}");
    }

    [Theory]
    [InlineData("CutContour", true)]
    [InlineData("CutContour_Kiss", true)]
    [InlineData("DieCut", true)]
    [InlineData("Thru-cut", true)]
    [InlineData("KissCut", true)]
    [InlineData("PerfCutContour", true)]
    [InlineData("CutLine", true)]
    [InlineData("CutPath", true)]
    [InlineData("PANTONE 485 C", false)]
    [InlineData("WhiteInk", false)]
    [InlineData("SpotVarnish", false)]
    [InlineData("LogoRed", false)]
    public void IsSpotCutContourName_MatchesIndustryAliasesOnly(string spotName, bool expected)
    {
        Assert.Equal(expected, PdfSpotCutContourExtractor.IsSpotCutContourName(spotName));
    }

    // ==================== TEST DATA BUILDERS ====================

    private static byte[] CreatePureVectorPdfBytes(double widthMm, double heightMm, SKColor fillColor, SKColor badgeColor)
    {
        using var ms = new MemoryStream();
        using (var doc = SKDocument.CreatePdf(ms))
        {
            float wPt = (float)(widthMm * PtPerMm);
            float hPt = (float)(heightMm * PtPerMm);
            using var canvas = doc.BeginPage(wPt, hPt);
            using var bgPaint = new SKPaint { Color = fillColor, Style = SKPaintStyle.Fill, IsAntialias = true };
            using var badgePaint = new SKPaint { Color = badgeColor, Style = SKPaintStyle.Fill, IsAntialias = true };
            canvas.DrawRect(0, 0, wPt, hPt, bgPaint);
            canvas.DrawCircle(wPt * 0.5f, hPt * 0.5f, Math.Min(wPt, hPt) * 0.25f, badgePaint);
            doc.EndPage();
            doc.Close();
        }
        return ms.ToArray();
    }

    private static byte[] CreateMultiPageVectorPdfBytes(double widthMm, double heightMm, IReadOnlyList<SKColor> pageColors)
    {
        using var ms = new MemoryStream();
        using (var doc = SKDocument.CreatePdf(ms))
        {
            float wPt = (float)(widthMm * PtPerMm);
            float hPt = (float)(heightMm * PtPerMm);
            foreach (var color in pageColors)
            {
                using var canvas = doc.BeginPage(wPt, hPt);
                using var paint = new SKPaint { Color = color, Style = SKPaintStyle.Fill };
                canvas.DrawRect(0, 0, wPt, hPt, paint);
                doc.EndPage();
            }
            doc.Close();
        }
        return ms.ToArray();
    }

    private static byte[] CreateHybridVectorAndImagePdfBytes(double widthMm, double heightMm)
    {
        using var rasterHalf = CreateSolidStickerBitmap(120, 120, SKColors.Crimson, transparentBorder: false);
        using var ms = new MemoryStream();
        using (var doc = SKDocument.CreatePdf(ms))
        {
            float wPt = (float)(widthMm * PtPerMm);
            float hPt = (float)(heightMm * PtPerMm);
            using var canvas = doc.BeginPage(wPt, hPt);

            // Left half: embedded bitmap image (Crimson)
            canvas.DrawBitmap(rasterHalf, new SKRect(0, 0, wPt * 0.5f, hPt));

            // Right half: pure vector rectangle (Emerald Green)
            using var vecPaint = new SKPaint { Color = new SKColor(0, 185, 60), Style = SKPaintStyle.Fill };
            canvas.DrawRect(wPt * 0.5f, 0, wPt * 0.5f, hPt, vecPaint);

            doc.EndPage();
            doc.Close();
        }
        return ms.ToArray();
    }

    private static byte[] CreateSyntheticSpotCutContourPdfBytes(double widthMm, double heightMm, string spotName)
    {
        string F(double v) => v.ToString("0.####", CultureInfo.InvariantCulture);
        double wPt = widthMm * PtPerMm;
        double hPt = heightMm * PtPerMm;

        // Blue artwork box [10..50] x [8..32] mm
        double ax = 10.0 * PtPerMm, ay = 8.0 * PtPerMm, aw = 40.0 * PtPerMm, ah = 24.0 * PtPerMm;

        // Spot CutContour path: [5..55] x [5..35] mm with top edge as a gentle Cubic Bézier curve
        double x0 = 5.0 * PtPerMm, x1 = 55.0 * PtPerMm;
        double y0 = 5.0 * PtPerMm, y1 = 35.0 * PtPerMm;

        string content =
            "q\n" +
            "0 0.35 0.9 rg\n" +
            $"{F(ax)} {F(ay)} {F(aw)} {F(ah)} re f\n" +
            "Q\n" +
            "q\n" +
            "1 0 0 1 0 0 cm\n" +
            "/CSCut CS 1 SCN 1.5 w\n" +
            $"{F(x0)} {F(y0)} m\n" +
            $"{F(x1)} {F(y0)} l\n" +
            $"{F(x1)} {F(y1)} l\n" +
            $"{F((x0 + x1) * 0.66)} {F(y1)} {F((x0 + x1) * 0.33)} {F(y1)} {F(x0)} {F(y1)} c\n" +
            "h S\n" +
            "Q\n";
        byte[] contentBytes = Encoding.ASCII.GetBytes(content);

        var objs = new List<byte[]>
        {
            Encoding.ASCII.GetBytes("<< /Type /Catalog /Pages 2 0 R >>"),
            Encoding.ASCII.GetBytes("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            Encoding.ASCII.GetBytes(
                $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {F(wPt)} {F(hPt)}] " +
                "/Resources << /ColorSpace << /CSCut 4 0 R >> >> /Contents 5 0 R >>"),
            Encoding.ASCII.GetBytes(
                $"[/Separation /{spotName} /DeviceCMYK << /FunctionType 2 /Domain [0 1] /C0 [0 0 0 0] /C1 [0 1 0 0] /N 1 >>]"),
            Encoding.ASCII.GetBytes($"<< /Length {contentBytes.Length} >>\nstream\n{content}\nendstream")
        };

        using var ms = new MemoryStream();
        void Write(string s)
        {
            byte[] b = Encoding.ASCII.GetBytes(s);
            ms.Write(b, 0, b.Length);
        }

        Write("%PDF-1.4\n");
        var offsets = new List<long> { 0 };
        for (int i = 0; i < objs.Count; i++)
        {
            offsets.Add(ms.Position);
            Write($"{i + 1} 0 obj\n");
            ms.Write(objs[i], 0, objs[i].Length);
            Write("\nendobj\n");
        }

        long xrefPos = ms.Position;
        Write($"xref\n0 {objs.Count + 1}\n");
        Write("0000000000 65535 f \n");
        for (int i = 1; i <= objs.Count; i++)
            Write($"{offsets[i]:D10} 00000 n \n");

        Write($"trailer\n<< /Size {objs.Count + 1} /Root 1 0 R >>\nstartxref\n{xrefPos}\n%%EOF\n");
        return ms.ToArray();
    }

    private static SKBitmap CreateSolidStickerBitmap(int w, int h, SKColor color, bool transparentBorder)
    {
        var bmp = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(transparentBorder ? SKColors.Transparent : color);
        using var paint = new SKPaint { Color = color, Style = SKPaintStyle.Fill };
        int pad = transparentBorder ? Math.Min(w, h) / 10 : 0;
        canvas.DrawRect(pad, pad, w - 2 * pad, h - 2 * pad, paint);
        return bmp;
    }

    private static StickerDesign CreateDesignWithRectContour(string name, string fileType, double wMm, double hMm) => new()
    {
        Name = name,
        FileType = fileType,
        WidthMm = wMm,
        HeightMm = hMm,
        Quantity = 1,
        CutContoursMm = new List<CutPolyline> { CreateRectPolyline($"{name}_1", 0, 0, wMm, hMm) }
    };

    private static PaperSheet MakePaper(string name, double widthMm, double heightMm, double marginMm) => new()
    {
        Name = name,
        WidthMm = widthMm,
        HeightMm = heightMm,
        PrintMarginLeftMm = marginMm,
        PrintMarginRightMm = marginMm,
        PrintMarginTopMm = marginMm,
        PrintMarginBottomMm = marginMm,
        MarginLeftMm = marginMm,
        MarginRightMm = marginMm,
        MarginTopMm = marginMm,
        MarginBottomMm = marginMm
    };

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

    private static NestedSheet BuildSinglePlacementSheet(StickerDesign design, double placementXMm, double placementYMm, double rotationDeg)
    {
        var paper = MakePaper("A4", 210, 297, 5);
        return new NestedSheet
        {
            SheetIndex = 1,
            Paper = paper,
            RegistrationMarks = new RegistrationMarkSpec { IsVisible = true },
            Placements = new List<NestedPlacement> { CreatePlacement(design, placementXMm, placementYMm, rotationDeg) }
        };
    }

    private static NestedPlacement CreatePlacement(StickerDesign design, double xMm, double yMm, double rotDeg)
    {
        var pl = new NestedPlacement
        {
            DesignId = design.Id,
            DesignName = design.Name,
            ArtworkXMm = xMm,
            ArtworkYMm = yMm,
            ArtworkWidthMm = design.WidthMm,
            ArtworkHeightMm = design.HeightMm,
            RotationDegrees = rotDeg,
            CutPathsMm = design.CutContoursMm.Select(c =>
            {
                var transformedPts = c.Points.Select(p => NestedPlacement.TransformLocalToCutArea(
                    p, design.WidthMm, design.HeightMm, rotDeg, xMm, yMm)).ToList();
                return new CutPolyline
                {
                    Name = c.Name,
                    LayerName = c.LayerName,
                    IsClosed = c.IsClosed,
                    IsVisible = c.IsVisible,
                    Points = transformedPts
                };
            }).ToList()
        };
        return pl;
    }

    private static SKColor SampleMm(SKBitmap rendered, PaperSheet paper, double sheetXMm, double sheetYMm)
    {
        int px = Math.Clamp((int)Math.Round(sheetXMm / paper.WidthMm * rendered.Width), 0, rendered.Width - 1);
        int py = Math.Clamp((int)Math.Round((1.0 - sheetYMm / paper.HeightMm) * rendered.Height), 0, rendered.Height - 1);
        return rendered.GetPixel(px, py);
    }

    private static bool HasMagentaNearMm(SKBitmap rendered, PaperSheet paper, double sheetXMm, double sheetYMm, int radiusPx)
    {
        int cx = Math.Clamp((int)Math.Round(sheetXMm / paper.WidthMm * rendered.Width), 0, rendered.Width - 1);
        int cy = Math.Clamp((int)Math.Round((1.0 - sheetYMm / paper.HeightMm) * rendered.Height), 0, rendered.Height - 1);
        for (int dy = -radiusPx; dy <= radiusPx; dy++)
        {
            int y = cy + dy;
            if (y < 0 || y >= rendered.Height) continue;
            for (int dx = -radiusPx; dx <= radiusPx; dx++)
            {
                int x = cx + dx;
                if (x < 0 || x >= rendered.Width) continue;
                SKColor c = rendered.GetPixel(x, y);
                if (c.Red > 160 && c.Green < 110 && c.Blue > 70)
                    return true;
            }
        }
        return false;
    }
}
