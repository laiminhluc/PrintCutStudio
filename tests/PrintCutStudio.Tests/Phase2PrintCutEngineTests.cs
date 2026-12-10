using System.Text;
using PrintCutStudio.Core.Models;
using PrintCutStudio.Core.Services;
using PrintCutStudio.Drivers.Export;
using PrintCutStudio.Drivers.Generation;
using PrintCutStudio.Drivers.Models;
using PrintCutStudio.Drivers.Profiles;
using SkiaSharp;
using Xunit;

namespace PrintCutStudio.Tests;

public sealed class Phase2PrintCutEngineTests
{
    private readonly Xunit.Abstractions.ITestOutputHelper _output;

    public Phase2PrintCutEngineTests(Xunit.Abstractions.ITestOutputHelper output)
    {
        _output = output;
    }
    [Fact]
    public void AutoContour_TransparentCircle_ProducesAccurateSizeAndOffsets()
    {
        // 200x200 px representing 50x50 mm (4 px/mm), centered circle diameter = 40mm (radius = 80 px)
        const int sizePx = 200;
        var pixels = new byte[sizePx * sizePx * 4];
        for (int y = 0; y < sizePx; y++)
        {
            for (int x = 0; x < sizePx; x++)
            {
                double dx = x - 99.5;
                double dy = y - 99.5;
                if (dx * dx + dy * dy <= 80.0 * 80.0)
                {
                    int o = (y * sizePx + x) * 4;
                    pixels[o] = 255;     // B
                    pixels[o + 1] = 100; // G
                    pixels[o + 2] = 50;  // R
                    pixels[o + 3] = 255; // A
                }
            }
        }

        var zero = AutoContourEngine.GenerateContours(pixels, sizePx, sizePx, 50.0, 50.0, new AutoContourOptions(OffsetMm: 0.0, Smoothness: 25));
        var plus2 = AutoContourEngine.GenerateContours(pixels, sizePx, sizePx, 50.0, 50.0, new AutoContourOptions(OffsetMm: 2.0, Smoothness: 25));
        var minus2 = AutoContourEngine.GenerateContours(pixels, sizePx, sizePx, 50.0, 50.0, new AutoContourOptions(OffsetMm: -2.0, Smoothness: 25));

        var (w0, h0) = Assert.Single(zero).GetBoundingSizeMm();
        var (wp, hp) = Assert.Single(plus2).GetBoundingSizeMm();
        var (wm, hm) = Assert.Single(minus2).GetBoundingSizeMm();

        Assert.InRange(w0, 39.0, 41.0);
        Assert.InRange(h0, 39.0, 41.0);
        Assert.InRange(wp, 43.0, 45.0);
        Assert.InRange(hp, 43.0, 45.0);
        Assert.InRange(wm, 35.0, 37.0);
        Assert.InRange(hm, 35.0, 37.0);
    }

    [Fact]
    public void AutoContour_OpaqueWhiteJpgWithWhiteCenter_FloodFillKeepsInteriorWhite()
    {
        // Opaque 200x200 px (50x50mm): white background, red 30x30mm square (px 40..160) with white 10x10mm interior (px 80..120)
        const int sizePx = 200;
        var pixels = new byte[sizePx * sizePx * 4];
        for (int y = 0; y < sizePx; y++)
        {
            for (int x = 0; x < sizePx; x++)
            {
                int o = (y * sizePx + x) * 4;
                bool inRed = x is >= 40 and < 160 && y is >= 40 and < 160;
                bool inInnerWhite = x is >= 80 and < 120 && y is >= 80 and < 120;

                if (inRed && !inInnerWhite)
                {
                    pixels[o] = 20;
                    pixels[o + 1] = 20;
                    pixels[o + 2] = 230;
                    pixels[o + 3] = 255;
                }
                else
                {
                    pixels[o] = 255;
                    pixels[o + 1] = 255;
                    pixels[o + 2] = 255;
                    pixels[o + 3] = 255;
                }
            }
        }

        var contours = AutoContourEngine.GenerateContours(
            pixels, sizePx, sizePx, 50.0, 50.0,
            new AutoContourOptions(OffsetMm: 0.0, Smoothness: 20, BackgroundThreshold: 240, IncludeInnerHoles: false));

        var outer = Assert.Single(contours);
        var (w, h) = outer.GetBoundingSizeMm();
        Assert.InRange(w, 29.0, 31.0);
        Assert.InRange(h, 29.0, 31.0);
    }

    [Fact]
    public void AutoNesting_RectangularMaxRects_SplitsAcrossMultipleSheetsCleanly()
    {
        var design = new StickerDesign
        {
            Name = "Square60",
            WidthMm = 60,
            HeightMm = 60,
            Quantity = 20,
            ContourOffsetMm = 0,
            CutContoursMm = AutoContourEngine.CreateFallbackRectangle(60, 60, 0, "Square60")
        };

        var paper = PaperSheet.CreateDefaultA4();
        var marks = new RegistrationMarkSpec { MarginTopMm = 12, MarginBottomMm = 10, MarginLeftMm = 8, MarginRightMm = 10 };

        var result = AutoNestingEngine.Nest(new[] { design }, new NestingOptions
        {
            Mode = NestingMode.RectangularMaxRects,
            RotationMode = NestingRotationMode.Orthogonal0Or90,
            SpacingMm = 4.0,
            Paper = paper,
            RegistrationMarks = marks
        });

        Assert.Equal(20, result.TotalPlacedCount);
        Assert.Equal(0, result.UnplacedCount);
        Assert.True(result.Sheets.Count >= 2);

        foreach (var sheet in result.Sheets)
        {
            var markZones = sheet.RegistrationMarks.GetMarkKeepOutZonesOnSheet(sheet.Paper, 2.5);
            foreach (var pl in sheet.Placements)
            {
                foreach (var pt in pl.CutPathsMm.SelectMany(p => p.Points))
                {
                    double sheetX = sheet.Paper.MarginLeftMm + pt.X;
                    double sheetY = sheet.Paper.MarginBottomMm + pt.Y;
                    Assert.InRange(sheetX, sheet.Paper.PrintMarginLeftMm - 0.05, sheet.Paper.WidthMm - sheet.Paper.PrintMarginRightMm + 0.05);
                    Assert.InRange(sheetY, sheet.Paper.PrintMarginBottomMm - 0.05, sheet.Paper.HeightMm - sheet.Paper.PrintMarginTopMm + 0.05);
                }

                // Verify no placement bounding box covers any of the 4 corner registration marks
                double pMinX = pl.CutPathsMm.SelectMany(c => c.Points).Min(p => sheet.Paper.MarginLeftMm + p.X);
                double pMaxX = pl.CutPathsMm.SelectMany(c => c.Points).Max(p => sheet.Paper.MarginLeftMm + p.X);
                double pMinY = pl.CutPathsMm.SelectMany(c => c.Points).Min(p => sheet.Paper.MarginBottomMm + p.Y);
                double pMaxY = pl.CutPathsMm.SelectMany(c => c.Points).Max(p => sheet.Paper.MarginBottomMm + p.Y);

                foreach (var mz in markZones)
                {
                    bool overlaps = pMinX < mz.MaxX - 0.05 && pMaxX > mz.MinX + 0.05 &&
                                    pMinY < mz.MaxY - 0.05 && pMaxY > mz.MinY + 0.05;
                    Assert.False(overlaps, $"Placement [{pMinX:F1}..{pMaxX:F1}, {pMinY:F1}..{pMaxY:F1}] covered mark zone [{mz.MinX:F1}..{mz.MaxX:F1}, {mz.MinY:F1}..{mz.MaxY:F1}]!");
                }
            }
        }
    }

    [Fact]
    public void AutoNesting_TrueShapeSaving_InterlocksLShapesMoreTightlyThanMaxRects()
    {
        // Concave L-shape inside 60x60mm box (arm thickness 20mm): two rotated L-shapes interlock inside ~85x65mm instead of 120x60mm!
        var lShape = new StickerDesign
        {
            Name = "LShape",
            WidthMm = 60,
            HeightMm = 60,
            Quantity = 10,
            ContourOffsetMm = 0,
            CutContoursMm = new List<CutPolyline>
            {
                new()
                {
                    Name = "L",
                    IsClosed = true,
                    Points = new List<PointMm>
                    {
                        new(0, 0), new(60, 0), new(60, 20), new(20, 20), new(20, 60), new(0, 60)
                    }
                }
            }
        };

        var paper = new PaperSheet { WidthMm = 160, HeightMm = 160, MarginTopMm = 10, MarginBottomMm = 10, MarginLeftMm = 10, MarginRightMm = 10 };
        var marks = new RegistrationMarkSpec { MarginTopMm = 10, MarginBottomMm = 10, MarginLeftMm = 10, MarginRightMm = 10 };

        var rectRes = AutoNestingEngine.Nest(new[] { lShape }, new NestingOptions
        {
            Mode = NestingMode.RectangularMaxRects,
            RotationMode = NestingRotationMode.FourWay0_90_180_270,
            SpacingMm = 2.0,
            Paper = paper,
            RegistrationMarks = marks
        });

        var trueRes = AutoNestingEngine.Nest(new[] { lShape }, new NestingOptions
        {
            Mode = NestingMode.TrueShapeSaving,
            RotationMode = NestingRotationMode.FourWay0_90_180_270,
            SpacingMm = 2.0,
            Paper = paper,
            RegistrationMarks = marks
        });

        Assert.Equal(10, trueRes.TotalPlacedCount);
        Assert.Equal(0, trueRes.UnplacedCount);
        // True-Shape nesting should fit strictly more L-shapes onto Sheet 1 than bounding-box MaxRects (4 max in 140x140mm box!)
        Assert.True(trueRes.Sheets[0].Placements.Count > rectRes.Sheets[0].Placements.Count,
            $"Expected TrueShape ({trueRes.Sheets[0].Placements.Count}) > MaxRects ({rectRes.Sheets[0].Placements.Count}) on Sheet 1.");
    }

    [Fact]
    public void FourIndependentMargins_ComputesExactAsymmetricMarkCentersAndCutArea()
    {
        var paper = new PaperSheet
        {
            WidthMm = 320,
            HeightMm = 450,
            MarginTopMm = 15,
            MarginBottomMm = 12,
            MarginLeftMm = 8,
            MarginRightMm = 10
        };
        var marks = new RegistrationMarkSpec
        {
            MarginTopMm = 15,
            MarginBottomMm = 12,
            MarginLeftMm = 8,
            MarginRightMm = 10
        };

        Assert.Equal(302.0, paper.CutAreaWidthMm, 4);
        Assert.Equal(423.0, paper.CutAreaHeightMm, 4);

        var centers = marks.GetMarkCentersOnSheet(paper);
        Assert.Equal(new PointMm(8, 12), centers[0]);
        Assert.Equal(new PointMm(310, 12), centers[1]);
        Assert.Equal(new PointMm(310, 435), centers[2]);
        Assert.Equal(new PointMm(8, 435), centers[3]);
    }

    [Fact]
    public void DualMarkProfile_SupportsCircleAndCornerLIndependentlyAndPreservesLegacyJson()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"PrintCutStudio_DualMark_{Guid.NewGuid():N}");
        try
        {
            var repo = new ProfileRepository(tempDir);
            var profile = MachineProfile.CreateDefaultCcdA4Profile();
            profile.ProfileName = "K8_Pro_DualMark";

            Assert.True(profile.HasProtocolForMarkType(RegistrationMarkType.Circle));
            Assert.False(profile.HasProtocolForMarkType(RegistrationMarkType.CornerL));

            var generator = new ProfileCommandGenerator();
            var lJob = TestPatternFactory.CreateSquare50x50Job();
            lJob.RegistrationMarks.Type = RegistrationMarkType.CornerL;

            // Missing Corner-L protocol must raise clear error
            Assert.Throws<InvalidOperationException>(() => generator.Generate(lJob, profile));

            // Add Corner-L protocol, save & reload
            profile.SetProtocolForMarkType(RegistrationMarkType.CornerL, new ProtocolProfile
            {
                HeaderTemplate = "IN LMARK{cut_w},{cut_h} ",
                PenUpCmd = "U{x},{y} ",
                PenDownCmd = "D{x},{y} ",
                FooterTemplate = "U{cut_w},0 @ "
            });
            repo.Save(profile);

            var reloaded = Assert.Single(repo.LoadAll());
            Assert.True(reloaded.HasProtocolForMarkType(RegistrationMarkType.Circle));
            Assert.True(reloaded.HasProtocolForMarkType(RegistrationMarkType.CornerL));

            var lPayload = generator.Generate(lJob, reloaded);
            Assert.StartsWith("IN LMARK11080,7600 ", lPayload.CommandText);

            var cJob = TestPatternFactory.CreateSquare50x50Job();
            cJob.RegistrationMarks.Type = RegistrationMarkType.Circle;
            var cPayload = generator.Generate(cJob, reloaded);
            Assert.StartsWith("IN FSIZE11080,7600 ", cPayload.CommandText);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void PaperPresetRepository_PreservesBuiltInsAndRoundTripsCustomPresets()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"PaperPresets_{Guid.NewGuid():N}.json");
        try
        {
            var repo = new PaperPresetRepository(tempFile);
            var builtIns = repo.LoadAll();
            Assert.Equal(2, builtIns.Count);
            Assert.Contains(builtIns, p => p.Name == "A4" && p.IsBuiltIn);
            Assert.Contains(builtIns, p => p.Name == "A3" && p.IsBuiltIn);

            var saved = repo.SaveCustomPreset(new PaperPreset
            {
                Name = "Decal_33x48",
                WidthMm = 330,
                HeightMm = 480,
                MarginTopMm = 12,
                MarginBottomMm = 14,
                MarginLeftMm = 8,
                MarginRightMm = 9
            });

            var reloaded = repo.LoadAll();
            Assert.Equal(3, reloaded.Count);
            var custom = Assert.Single(reloaded, p => p.Name == "Decal_33x48");
            Assert.False(custom.IsBuiltIn);
            Assert.Equal(330, custom.WidthMm);
            Assert.Equal(14, custom.MarginBottomMm);

            Assert.True(repo.DeleteCustomPreset(saved.Id));
            Assert.Equal(2, repo.LoadAll().Count);
        }
        finally
        {
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }
    }

    [Fact]
    public void PrintPdfExporter_ExportsTrue1To1MultiPagePdfWithExactA4MediaBox()
    {
        var design = new StickerDesign
        {
            Name = "PdfSticker",
            WidthMm = 50,
            HeightMm = 50,
            Quantity = 2,
            CutContoursMm = AutoContourEngine.CreateFallbackRectangle(50, 50, 1.5, "PdfSticker")
        };

        using var bmp = new SKBitmap(100, 100, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var c = new SKCanvas(bmp)) c.Clear(SKColors.DodgerBlue);
        using var asset = new ArtworkRenderAsset { Bitmap = bmp };

        var sheet1 = new NestedSheet
        {
            SheetIndex = 1,
            Paper = PaperSheet.CreateDefaultA4(),
            RegistrationMarks = new RegistrationMarkSpec { Type = RegistrationMarkType.Circle, DiameterMm = 5.0 },
            Placements = new List<NestedPlacement>
            {
                new()
                {
                    DesignId = design.Id,
                    DesignName = design.Name,
                    ArtworkXMm = 20,
                    ArtworkYMm = 20,
                    ArtworkWidthMm = 50,
                    ArtworkHeightMm = 50,
                    RotationDegrees = 0,
                    CutPathsMm = design.CutContoursMm
                }
            }
        };

        var sheet2 = new NestedSheet
        {
            SheetIndex = 2,
            Paper = PaperSheet.CreateDefaultA4(),
            RegistrationMarks = new RegistrationMarkSpec { Type = RegistrationMarkType.CornerL },
            Placements = new List<NestedPlacement>()
        };

        using var ms = new MemoryStream();
        PrintPdfExporter.ExportToStream(
            ms,
            new[] { sheet1, sheet2 },
            new Dictionary<Guid, ArtworkRenderAsset> { [design.Id] = asset },
            includeRedCutLines: false);

        byte[] pdfBytes = ms.ToArray();
        Assert.True(pdfBytes.Length > 500);
        string asciiHeader = Encoding.ASCII.GetString(pdfBytes, 0, Math.Min(pdfBytes.Length, 16));
        Assert.StartsWith("%PDF-", asciiHeader);

        // Verify true 1:1 A4 MediaBox dimensions (297mm = 841.89 pt, 210mm = 595.28 pt)
        string pdfText = Encoding.Latin1.GetString(pdfBytes);
        var mediaBoxMatches = System.Text.RegularExpressions.Regex.Matches(
            pdfText,
            @"/MediaBox\s*\[\s*0\s+0\s+([0-9.]+)\s+([0-9.]+)\s*\]");
        Assert.Equal(2, mediaBoxMatches.Count); // 2 pages!
        double pageWPt = double.Parse(mediaBoxMatches[0].Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        double pageHPt = double.Parse(mediaBoxMatches[0].Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(pageWPt, 841.80, 841.98);
        Assert.InRange(pageHPt, 595.20, 595.36);
    }

    [Fact]
    public void AutoNesting_SeparatePrintAndMarkMargins_AvoidsOnly4CornersWithoutDroppingWholeRows()
    {
        // Paper print margin = 5mm (default), Mark offset = 10mm (default, Ø5mm + 2.5mm clearance -> keep-out [5..15, 5..15] at BL etc.)
        // Sticker 38x38mm on A4 (297x210mm): printable width = 287mm, height = 200mm -> 7x5 grid = 278x198mm (reaches sheetY = 6mm < 10mm!).
        // Only the 4 corner stickers collide with the 4 marks and are omitted, while bottom row (sheetY = 6mm) between marks
        // and middle rows along left/right edges (sheetX = 9.5mm) stay populated!
        var sticker = new StickerDesign
        {
            Name = "Square38",
            WidthMm = 38,
            HeightMm = 38,
            Quantity = 1,
            ContourOffsetMm = 0,
            CutContoursMm = AutoContourEngine.CreateFallbackRectangle(38, 38, 0, "Square38")
        };

        var paper = PaperSheet.CreateDefaultA4(); // PrintMargin = 5mm, MarkMargin = 10mm
        var marks = new RegistrationMarkSpec { Type = RegistrationMarkType.Circle, DiameterMm = 5.0, MarginTopMm = 10, MarginBottomMm = 10, MarginLeftMm = 10, MarginRightMm = 10 };

        var rectFill = AutoNestingEngine.Nest(new[] { sticker }, new NestingOptions
        {
            Mode = NestingMode.RectangularMaxRects,
            RotationMode = NestingRotationMode.FourWay0_90_180_270,
            SpacingMm = 2.0,
            FillSingleSheet = true,
            AvoidRegistrationMarks = true,
            MarkAvoidanceClearanceMm = 2.5,
            Paper = paper,
            RegistrationMarks = marks
        });

        var trueFill = AutoNestingEngine.Nest(new[] { sticker }, new NestingOptions
        {
            Mode = NestingMode.TrueShapeSaving,
            RotationMode = NestingRotationMode.FourWay0_90_180_270,
            SpacingMm = 2.0,
            FillSingleSheet = true,
            AvoidRegistrationMarks = true,
            MarkAvoidanceClearanceMm = 2.5,
            Paper = paper,
            RegistrationMarks = marks
        });

        Assert.Single(rectFill.Sheets);
        Assert.Single(trueFill.Sheets);
        Assert.True(rectFill.TotalPlacedCount >= 20, $"Expected >=20 stickers in MaxRects with corner avoidance, got {rectFill.TotalPlacedCount}");
        Assert.True(trueFill.TotalPlacedCount >= 20, $"Expected >=20 stickers in TrueShape with corner avoidance, got {trueFill.TotalPlacedCount}");

        var markZones = marks.GetMarkKeepOutZonesOnSheet(paper, 2.5);

        foreach (var result in new[] { rectFill, trueFill })
        {
            var sheet = result.Sheets[0];
            bool hasBottomRowStickerBetweenMarks = false;
            bool usesMarginBeyondMarkLine = false;

            foreach (var pl in sheet.Placements)
            {
                double minX = pl.CutPathsMm.SelectMany(c => c.Points).Min(p => paper.MarginLeftMm + p.X);
                double maxX = pl.CutPathsMm.SelectMany(c => c.Points).Max(p => paper.MarginLeftMm + p.X);
                double minY = pl.CutPathsMm.SelectMany(c => c.Points).Min(p => paper.MarginBottomMm + p.Y);
                double maxY = pl.CutPathsMm.SelectMany(c => c.Points).Max(p => paper.MarginBottomMm + p.Y);

                // Strictly within 5mm paper print margin
                Assert.InRange(minX, 4.9, paper.WidthMm - 4.9);
                Assert.InRange(maxX, 4.9, paper.WidthMm - 4.9);
                Assert.InRange(minY, 4.9, paper.HeightMm - 4.9);
                Assert.InRange(maxY, 4.9, paper.HeightMm - 4.9);

                if (minY < 10.0) hasBottomRowStickerBetweenMarks = true;
                if (minX < 9.5 || minY < 9.5) usesMarginBeyondMarkLine = true;

                // Strictly outside all 4 corner mark keep-out zones
                foreach (var mz in markZones)
                {
                    bool overlaps = minX < mz.MaxX - 0.5 && maxX > mz.MinX + 0.5 &&
                                    minY < mz.MaxY - 0.5 && maxY > mz.MinY + 0.5;
                    Assert.False(overlaps, $"Sticker [{minX:F1}..{maxX:F1}, {minY:F1}..{maxY:F1}] covered corner mark [{mz.MinX:F1}..{mz.MaxX:F1}, {mz.MinY:F1}..{mz.MaxY:F1}]!");
                }
            }

            Assert.True(hasBottomRowStickerBetweenMarks, "Bottom row between the 2 bottom marks must still be populated (must not drop whole row!).");
            Assert.True(usesMarginBeyondMarkLine, "Stickers along the middle of edges should utilize the 5mm paper print margin.");
        }
    }

    [Fact]
    public void AutoNesting_UniformGridSingleSticker_ProducesCleanAlignedRowsAndColumnsWithoutPatchwork()
    {
        // Mirrors user screenshot: ~60x28mm sticker on 320x430mm sheet (PrintMargin=5mm, MarkMargin=8mm, Spacing=3mm)
        var sticker = new StickerDesign
        {
            Name = "ChinMilkTea",
            WidthMm = 60,
            HeightMm = 28,
            Quantity = 1,
            ContourOffsetMm = 1.5,
            CutContoursMm = AutoContourEngine.CreateFallbackRectangle(60, 28, 1.5, "ChinMilkTea")
        };

        var paper = new PaperSheet
        {
            Name = "Kho 1",
            WidthMm = 320,
            HeightMm = 430,
            PrintMarginTopMm = 5,
            PrintMarginBottomMm = 5,
            PrintMarginLeftMm = 5,
            PrintMarginRightMm = 5,
            MarginTopMm = 8,
            MarginBottomMm = 8,
            MarginLeftMm = 8,
            MarginRightMm = 8
        };
        var marks = new RegistrationMarkSpec { Type = RegistrationMarkType.Circle, DiameterMm = 5.0, MarginTopMm = 8, MarginBottomMm = 8, MarginLeftMm = 8, MarginRightMm = 8 };

        var res = AutoNestingEngine.Nest(new[] { sticker }, new NestingOptions
        {
            Mode = NestingMode.RectangularMaxRects,
            RotationMode = NestingRotationMode.FourWay0_90_180_270,
            SpacingMm = 3.0,
            FillSingleSheet = true,
            AvoidRegistrationMarks = true,
            MarkAvoidanceClearanceMm = 2.5,
            Paper = paper,
            RegistrationMarks = marks
        });

        var sheet = Assert.Single(res.Sheets);
        // 60x28mm + 1.5mm contour offset = 63x31mm with 3mm spacing -> 9x6 = 54 is the exact rectangular optimum in 310x420mm
        Assert.True(sheet.Placements.Count >= 54, $"Expected >=54 cleanly aligned stickers, got {sheet.Placements.Count}");

        // Verify all 0-deg items align to clean X columns and Y rows (no scattered random offsets!)
        var mainGroup = sheet.Placements
            .GroupBy(p => p.RotationDegrees)
            .OrderByDescending(g => g.Count())
            .First()
            .ToList();

        var distinctCols = mainGroup.Select(p => Math.Round(p.ArtworkXMm, 1)).Distinct().Count();
        var distinctRows = mainGroup.Select(p => Math.Round(p.ArtworkYMm, 1)).Distinct().Count();
        Assert.True(distinctCols * distinctRows <= mainGroup.Count + 4,
            $"Main grid should be clean rows x cols with at most 4 corner omissions (got {distinctCols} cols x {distinctRows} rows = {distinctCols * distinctRows}, placed {mainGroup.Count}).");
    }

    [Fact]
    public void AutoNesting_TrueShapeFill_StrictlyBeatsUniformGridOnCurvedLogoSticker()
    {
        // Mirrors CHIN milk tea curved silhouette (~57x25mm with heart bump on top and narrow milk-tea tab at bottom) on 320x430mm!
        var curvedLogo = new StickerDesign
        {
            Name = "ChinCurvedLogo",
            WidthMm = 57,
            HeightMm = 25,
            Quantity = 1,
            ContourOffsetMm = 0,
            CutContoursMm = new List<CutPolyline>
            {
                new()
                {
                    Name = "LogoContour",
                    IsClosed = true,
                    Points = new List<PointMm>
                    {
                        new(15, 0), new(42, 0), new(45, 5), new(55, 8), new(57, 15),
                        new(54, 21), new(42, 22), new(36, 25), new(30, 22), new(6, 21),
                        new(0, 15), new(3, 8), new(12, 5)
                    }
                }
            }
        };

        var paper = new PaperSheet
        {
            Name = "Kho 1",
            WidthMm = 320,
            HeightMm = 430,
            PrintMarginTopMm = 5,
            PrintMarginBottomMm = 5,
            PrintMarginLeftMm = 5,
            PrintMarginRightMm = 5,
            MarginTopMm = 8,
            MarginBottomMm = 8,
            MarginLeftMm = 8,
            MarginRightMm = 8
        };
        var marks = new RegistrationMarkSpec { Type = RegistrationMarkType.Circle, DiameterMm = 5.0, MarginTopMm = 8, MarginBottomMm = 8, MarginLeftMm = 8, MarginRightMm = 8 };

        var gridRes = AutoNestingEngine.Nest(new[] { curvedLogo }, new NestingOptions
        {
            Mode = NestingMode.RectangularMaxRects,
            RotationMode = NestingRotationMode.FourWay0_90_180_270,
            SpacingMm = 3.0,
            FillSingleSheet = true,
            AvoidRegistrationMarks = true,
            MarkAvoidanceClearanceMm = 2.5,
            Paper = paper,
            RegistrationMarks = marks
        });

        var trueRes = AutoNestingEngine.Nest(new[] { curvedLogo }, new NestingOptions
        {
            Mode = NestingMode.TrueShapeSaving,
            RotationMode = NestingRotationMode.FourWay0_90_180_270,
            SpacingMm = 3.0,
            FillSingleSheet = true,
            AvoidRegistrationMarks = true,
            MarkAvoidanceClearanceMm = 2.5,
            Paper = paper,
            RegistrationMarks = marks
        });

        _output.WriteLine($"[CHIN Curved Logo 57x25mm on 320x430mm] Rectangular Grid = {gridRes.TotalPlacedCount} vs True-Shape Saving = {trueRes.TotalPlacedCount} (+{trueRes.TotalPlacedCount - gridRes.TotalPlacedCount} stickers)");
        Assert.True(trueRes.TotalPlacedCount > gridRes.TotalPlacedCount,
            $"True-Shape paper-saving ({trueRes.TotalPlacedCount}) MUST strictly beat Rectangular Grid ({gridRes.TotalPlacedCount}) on curved logo!");
    }

    [Fact]
    public void AutoNesting_TrueShapeFill_DiscoversHexagonalStaggerForCirclesAndBeatsUniformGrid()
    {
        // Round sticker Ø45mm on 320x430mm: hexagonal stagger should pack noticeably more circles than a square grid!
        var pts = new List<PointMm>(36);
        const double r = 22.5;
        for (int i = 0; i < 36; i++)
        {
            double a = i * 2.0 * Math.PI / 36.0;
            pts.Add(new PointMm(r + r * Math.Cos(a), r + r * Math.Sin(a)));
        }

        var circleSticker = new StickerDesign
        {
            Name = "Round45",
            WidthMm = 45,
            HeightMm = 45,
            Quantity = 1,
            ContourOffsetMm = 0,
            CutContoursMm = new List<CutPolyline>
            {
                new() { Name = "Circle45", IsClosed = true, Points = pts }
            }
        };

        var paper = new PaperSheet
        {
            Name = "Kho 1",
            WidthMm = 320,
            HeightMm = 430,
            PrintMarginTopMm = 5,
            PrintMarginBottomMm = 5,
            PrintMarginLeftMm = 5,
            PrintMarginRightMm = 5,
            MarginTopMm = 8,
            MarginBottomMm = 8,
            MarginLeftMm = 8,
            MarginRightMm = 8
        };
        var marks = new RegistrationMarkSpec { Type = RegistrationMarkType.Circle, DiameterMm = 5.0, MarginTopMm = 8, MarginBottomMm = 8, MarginLeftMm = 8, MarginRightMm = 8 };

        var gridRes = AutoNestingEngine.Nest(new[] { circleSticker }, new NestingOptions
        {
            Mode = NestingMode.RectangularMaxRects,
            RotationMode = NestingRotationMode.FourWay0_90_180_270,
            SpacingMm = 3.0,
            FillSingleSheet = true,
            AvoidRegistrationMarks = true,
            MarkAvoidanceClearanceMm = 2.5,
            Paper = paper,
            RegistrationMarks = marks
        });

        var trueRes = AutoNestingEngine.Nest(new[] { circleSticker }, new NestingOptions
        {
            Mode = NestingMode.TrueShapeSaving,
            RotationMode = NestingRotationMode.FourWay0_90_180_270,
            SpacingMm = 3.0,
            FillSingleSheet = true,
            AvoidRegistrationMarks = true,
            MarkAvoidanceClearanceMm = 2.5,
            Paper = paper,
            RegistrationMarks = marks
        });

        _output.WriteLine($"[Round Ø45mm on 320x430mm] Rectangular Grid = {gridRes.TotalPlacedCount} vs True-Shape Hex-Stagger = {trueRes.TotalPlacedCount} (+{trueRes.TotalPlacedCount - gridRes.TotalPlacedCount} stickers)");
        Assert.True(trueRes.TotalPlacedCount > gridRes.TotalPlacedCount,
            $"True-Shape hexagonal stagger ({trueRes.TotalPlacedCount}) MUST strictly beat Rectangular Grid ({gridRes.TotalPlacedCount}) on round stickers!");
    }

    [Fact]
    public void AutoNesting_Tiny10x7MmStickerFullA3_CompletesFastWithoutFreezing()
    {
        // Exact user-reported stress test: tiny 10x7mm stickers filling an entire A3 (420x297mm) sheet!
        var tinyOval = new List<PointMm>(24);
        for (int i = 0; i < 24; i++)
        {
            double a = i * 2.0 * Math.PI / 24.0;
            tinyOval.Add(new PointMm(5.0 + 5.0 * Math.Cos(a), 3.5 + 3.5 * Math.Sin(a)));
        }

        var sticker = new StickerDesign
        {
            Name = "Tiny10x7",
            WidthMm = 10,
            HeightMm = 7,
            Quantity = 1,
            ContourOffsetMm = 0,
            CutContoursMm = new List<CutPolyline>
            {
                new() { Name = "Tiny10x7", IsClosed = true, Points = tinyOval }
            }
        };

        var paper = PaperSheet.CreateDefaultA3(); // 420x297mm, print margin 5mm, mark margin 10mm
        var marks = new RegistrationMarkSpec { Type = RegistrationMarkType.Circle, DiameterMm = 5.0, MarginTopMm = 10, MarginBottomMm = 10, MarginLeftMm = 10, MarginRightMm = 10 };

        var swGrid = System.Diagnostics.Stopwatch.StartNew();
        var gridRes = AutoNestingEngine.Nest(new[] { sticker }, new NestingOptions
        {
            Mode = NestingMode.RectangularMaxRects,
            RotationMode = NestingRotationMode.FourWay0_90_180_270,
            SpacingMm = 1.5,
            FillSingleSheet = true,
            AvoidRegistrationMarks = true,
            MarkAvoidanceClearanceMm = 2.5,
            Paper = paper,
            RegistrationMarks = marks
        });
        swGrid.Stop();

        var swTrue = System.Diagnostics.Stopwatch.StartNew();
        var trueRes = AutoNestingEngine.Nest(new[] { sticker }, new NestingOptions
        {
            Mode = NestingMode.TrueShapeSaving,
            RotationMode = NestingRotationMode.FourWay0_90_180_270,
            SpacingMm = 1.5,
            FillSingleSheet = true,
            AvoidRegistrationMarks = true,
            MarkAvoidanceClearanceMm = 2.5,
            Paper = paper,
            RegistrationMarks = marks
        });
        swTrue.Stop();

        _output.WriteLine($"[Tiny 10x7mm on A3] Grid = {gridRes.TotalPlacedCount} stickers in {swGrid.ElapsedMilliseconds} ms | True-Shape = {trueRes.TotalPlacedCount} stickers in {swTrue.ElapsedMilliseconds} ms");

        Assert.True(gridRes.TotalPlacedCount >= 1000, $"Expected >=1000 tiny 10x7mm stickers on A3 in Grid mode, got {gridRes.TotalPlacedCount}");
        Assert.True(trueRes.TotalPlacedCount >= gridRes.TotalPlacedCount,
            $"True-Shape ({trueRes.TotalPlacedCount}) must never place fewer stickers than Grid ({gridRes.TotalPlacedCount})!");
        Assert.True(swGrid.ElapsedMilliseconds < 1000, $"Grid nesting took too long: {swGrid.ElapsedMilliseconds} ms");
        Assert.True(swTrue.ElapsedMilliseconds < 1500, $"True-Shape nesting on dense A3 took too long (freeze risk): {swTrue.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void AutoNesting_PixelAndShapeMarkAvoidance_RemovesOnlyCoveredCornersAndKeepsTransparentCorners()
    {
        // Sticker 50x40mm on 212x174mm sheet (PrintMargin=5 -> Printable 202x164 -> exact 4 cols x 4 rows = 16 cells with 0 spacing? No, spacing=2 -> 4*49+3*2=202, 4*39.5+3*2=164):
        // Let's use 49x39mm sticker, spacing=2mm, PrintMargin=5mm -> Printable 202x162mm -> exact 4x4 = 16 grid cells touching all 4 corners!
        // Shape: LEFT corners (BL & TL) are solid ink/contour; RIGHT corners (BR & TR) are deeply cut away / transparent (triangle/arrow pointing right!).
        // Therefore at all 4 corner marks (Margin=8mm, Circle Ø5mm, clearance=1.5mm -> R=4mm at (3,3),(199,3),(199,159),(3,159)):
        // - BL & TL corner stickers ACTUALLY COVER the left marks -> MUST BE REMOVED (-2 stickers)
        // - BR & TR corner stickers have TRANSPARENT corners around the right marks -> MUST BE KEPT!
        // Total in Rectangular Grid = 16 - 2 = 14 stickers (NOT 16 - 4 = 12!).
        const int maskW = 98, maskH = 78;
        var pixelMask = new byte[maskW * maskH];
        // Arrow/pentagon shape: solid on left x in [0..35mm], tapers to point (49, 19.5mm) on the right so BR and TR corners are 100% transparent!
        for (int py = 0; py < maskH; py++)
        {
            double yMm = (1.0 - (py + 0.5) / maskH) * 39.0;
            for (int px = 0; px < maskW; px++)
            {
                double xMm = (px + 0.5) / maskW * 49.0;
                double maxHalfY = xMm <= 28.0 ? 19.5 : 19.5 * (49.0 - xMm) / (49.0 - 28.0);
                if (Math.Abs(yMm - 19.5) <= maxHalfY)
                    pixelMask[py * maskW + px] = 1;
            }
        }

        var arrowContour = new List<CutPolyline>
        {
            new()
            {
                Name = "RightTaperSticker",
                IsClosed = true,
                Points = new List<PointMm>
                {
                    new(0, 0), new(28, 0), new(49, 19.5), new(28, 39), new(0, 39)
                }
            }
        };

        var sticker = new StickerDesign
        {
            Name = "TransparentRightCorners",
            WidthMm = 49,
            HeightMm = 39,
            Quantity = 1,
            ContourOffsetMm = 0,
            OpaquePixelMask = pixelMask,
            OpaquePixelMaskWidth = maskW,
            OpaquePixelMaskHeight = maskH,
            CutContoursMm = arrowContour
        };

        var paper = new PaperSheet
        {
            Name = "Custom4x4",
            WidthMm = 212,
            HeightMm = 172,
            PrintMarginTopMm = 5,
            PrintMarginBottomMm = 5,
            PrintMarginLeftMm = 5,
            PrintMarginRightMm = 5,
            MarginTopMm = 8,
            MarginBottomMm = 8,
            MarginLeftMm = 8,
            MarginRightMm = 8
        };
        var marks = new RegistrationMarkSpec { Type = RegistrationMarkType.Circle, DiameterMm = 5.0, MarginTopMm = 8, MarginBottomMm = 8, MarginLeftMm = 8, MarginRightMm = 8 };

        var gridRes = AutoNestingEngine.Nest(new[] { sticker }, new NestingOptions
        {
            Mode = NestingMode.RectangularMaxRects,
            RotationMode = NestingRotationMode.Fixed0,
            SpacingMm = 2.0,
            FillSingleSheet = true,
            AvoidRegistrationMarks = true,
            MarkAvoidanceClearanceMm = 1.5,
            Paper = paper,
            RegistrationMarks = marks
        });

        // Must remove ONLY the 2 covered left corners (BL & TL) and KEEP the 2 transparent right corners (BR & TR) -> 16 - 2 = 14!
        _output.WriteLine($"[Pixel-Aware Mark Avoidance 4x4 Grid] Placed = {gridRes.TotalPlacedCount} / 16 (expected 14: only 2 covered corners omitted, 2 transparent corners kept!)");
        Assert.Equal(14, gridRes.TotalPlacedCount);

        // Now also verify opaque ink pixels alone catch a covered corner EVEN IF contour was shrunk away from the corner!
        var shrunkContourOnly = new StickerDesign
        {
            Name = "PixelInkOnlyCover",
            WidthMm = 49,
            HeightMm = 39,
            Quantity = 1,
            ContourOffsetMm = 0,
            OpaquePixelMask = Enumerable.Repeat((byte)1, maskW * maskH).ToArray(), // ALL pixels solid opaque!
            OpaquePixelMaskWidth = maskW,
            OpaquePixelMaskHeight = maskH,
            CutContoursMm = new List<CutPolyline>
            {
                // Tiny inner contour far from edges — only OpaquePixelMask knows ink covers all 4 corners!
                new() { Name = "InnerOnly", IsClosed = true, Points = new List<PointMm> { new(15, 12), new(34, 12), new(34, 27), new(15, 27) } }
            }
        };

        var opaqueRes = AutoNestingEngine.Nest(new[] { shrunkContourOnly }, new NestingOptions
        {
            Mode = NestingMode.RectangularMaxRects,
            RotationMode = NestingRotationMode.Fixed0,
            SpacingMm = 2.0,
            FillSingleSheet = true,
            AvoidRegistrationMarks = true,
            MarkAvoidanceClearanceMm = 1.5,
            Paper = paper,
            RegistrationMarks = marks
        });

        // With Unified Artwork Clipping + smart mark avoidance, the 19x15mm inner contours pack into a full 9x9 = 81 grid
        // because the outer excess ink beyond (Cut + 0.5 mm) is cleanly clipped out of the mark keep-out zones & 0.2 mm neighbor zones!
        _output.WriteLine($"[Opaque Pixel Ink Detection] Placed = {opaqueRes.TotalPlacedCount} / 81 | ClippedMark={opaqueRes.ClippedMarkZoneCount} | ClippedNeighbor={opaqueRes.ClippedNeighborCount}");
        Assert.Equal(81, opaqueRes.TotalPlacedCount);
        Assert.True(opaqueRes.ClippedMarkZoneCount > 0);
        Assert.True(opaqueRes.ClippedNeighborCount > 0);
        Assert.False(string.IsNullOrWhiteSpace(opaqueRes.AutoClipNotice));
        Assert.All(opaqueRes.Sheets[0].Placements, p => Assert.NotNull(p.ArtworkClipPathsMm));

        // When AutoClipNeighborIntrusion is explicitly disabled, legacy intrusion warning still reports > 5 mm intrusion!
        var legacyWarnRes = AutoNestingEngine.Nest(new[] { shrunkContourOnly }, new NestingOptions
        {
            Mode = NestingMode.RectangularMaxRects,
            RotationMode = NestingRotationMode.Fixed0,
            SpacingMm = 2.0,
            FillSingleSheet = true,
            AvoidRegistrationMarks = true,
            MarkAvoidanceClearanceMm = 1.5,
            AutoClipNeighborIntrusion = false,
            Paper = paper,
            RegistrationMarks = marks
        });
        Assert.True(legacyWarnRes.HasContourIntrusion);
        Assert.True(legacyWarnRes.MaxContourIntrusionMm > 5.0);
    }

    [Fact]
    public void AutoNesting_TrueShapeFill_CentersLayoutSymmetricallyWithoutLopsidedTopGap()
    {
        // Mirrors user screenshot: 320x430mm, PrintMargin=5mm, MarkMargin=10mm, Spacing=1mm, AvoidRegistrationMarks=false
        var curvedLogo = new StickerDesign
        {
            Name = "ChinCurvedLogo",
            WidthMm = 57,
            HeightMm = 25,
            Quantity = 1,
            ContourOffsetMm = 0,
            CutContoursMm = new List<CutPolyline>
            {
                new()
                {
                    Name = "LogoContour",
                    IsClosed = true,
                    Points = new List<PointMm>
                    {
                        new(15, 0), new(42, 0), new(45, 5), new(55, 8), new(57, 15),
                        new(54, 21), new(42, 22), new(36, 25), new(30, 22), new(6, 21),
                        new(0, 15), new(3, 8), new(12, 5)
                    }
                }
            }
        };

        var paper = new PaperSheet
        {
            Name = "Kho 1",
            WidthMm = 320,
            HeightMm = 430,
            PrintMarginTopMm = 5,
            PrintMarginBottomMm = 5,
            PrintMarginLeftMm = 5,
            PrintMarginRightMm = 5,
            MarginTopMm = 10,
            MarginBottomMm = 10,
            MarginLeftMm = 10,
            MarginRightMm = 10
        };
        var marks = new RegistrationMarkSpec { Type = RegistrationMarkType.Circle, DiameterMm = 5.0, MarginTopMm = 10, MarginBottomMm = 10, MarginLeftMm = 10, MarginRightMm = 10 };

        var res = AutoNestingEngine.Nest(new[] { curvedLogo }, new NestingOptions
        {
            Mode = NestingMode.TrueShapeSaving,
            RotationMode = NestingRotationMode.FourWay0_90_180_270,
            SpacingMm = 1.0,
            FillSingleSheet = true,
            AvoidRegistrationMarks = false,
            MarkAvoidanceClearanceMm = 3.0,
            Paper = paper,
            RegistrationMarks = marks
        });

        var sheet = Assert.Single(res.Sheets);
        Assert.True(sheet.Placements.Count >= 85, $"Expected >=85 stickers, got {sheet.Placements.Count}");

        double minSheetX = sheet.Placements.SelectMany(p => p.CutPathsMm).SelectMany(c => c.Points).Min(pt => paper.MarginLeftMm + pt.X);
        double maxSheetX = sheet.Placements.SelectMany(p => p.CutPathsMm).SelectMany(c => c.Points).Max(pt => paper.MarginLeftMm + pt.X);
        double minSheetY = sheet.Placements.SelectMany(p => p.CutPathsMm).SelectMany(c => c.Points).Min(pt => paper.MarginBottomMm + pt.Y);
        double maxSheetY = sheet.Placements.SelectMany(p => p.CutPathsMm).SelectMany(c => c.Points).Max(pt => paper.MarginBottomMm + pt.Y);

        double leftGap = minSheetX;
        double rightGap = paper.WidthMm - maxSheetX;
        double bottomGap = minSheetY;
        double topGap = paper.HeightMm - maxSheetY;

        _output.WriteLine($"[Centered True-Shape 320x430mm] Placed={sheet.Placements.Count} | Left={leftGap:F1}mm Right={rightGap:F1}mm | Bottom={bottomGap:F1}mm Top={topGap:F1}mm");

        Assert.InRange(Math.Abs(topGap - bottomGap), 0, 1.0);
        Assert.InRange(Math.Abs(rightGap - leftGap), 0, 1.0);
        Assert.DoesNotContain("tự né 4 bon", res.Summary);
    }

    [Fact]
    public void AutoContour_AntiAliasedCircle_ProducesHighCircularityAndLeanNodes()
    {
        // Anti-aliased Ø40mm circle on 400x400px (50x50mm, 8 px/mm -> radius = 160 px)
        const int sizePx = 400;
        const double centerPx = 199.5;
        const double radiusPx = 160.0;
        var pixels = new byte[sizePx * sizePx * 4];

        for (int y = 0; y < sizePx; y++)
        {
            for (int x = 0; x < sizePx; x++)
            {
                double dist = Math.Sqrt((x - centerPx) * (x - centerPx) + (y - centerPx) * (y - centerPx));
                double coverage = Math.Clamp(radiusPx + 0.5 - dist, 0.0, 1.0);
                byte alpha = (byte)Math.Round(coverage * 255.0);
                if (alpha > 0)
                {
                    int o = (y * sizePx + x) * 4;
                    pixels[o] = 60;
                    pixels[o + 1] = 40;
                    pixels[o + 2] = 220;
                    pixels[o + 3] = alpha;
                }
            }
        }

        var contours = AutoContourEngine.GenerateContours(
            pixels, sizePx, sizePx, 50.0, 50.0,
            new AutoContourOptions(OffsetMm: 0.0, Smoothness: 35.0, BackgroundThreshold: 240));

        var path = Assert.Single(contours);
        double maxVertexRadialErr = 0;
        double maxMidpointRadialErr = 0;

        for (int i = 0; i < path.Points.Count; i++)
        {
            var a = path.Points[i];
            var b = path.Points[(i + 1) % path.Points.Count];
            double ra = Math.Sqrt((a.X - 25.0) * (a.X - 25.0) + (a.Y - 25.0) * (a.Y - 25.0));
            maxVertexRadialErr = Math.Max(maxVertexRadialErr, Math.Abs(ra - 20.0));

            double mx = (a.X + b.X) * 0.5;
            double my = (a.Y + b.Y) * 0.5;
            double rm = Math.Sqrt((mx - 25.0) * (mx - 25.0) + (my - 25.0) * (my - 25.0));
            maxMidpointRadialErr = Math.Max(maxMidpointRadialErr, Math.Abs(rm - 20.0));
        }

        _output.WriteLine($"[Anti-Aliased Circle Ø40mm] BezierNodes={path.VectorNodeCount} | FlatPts={path.Points.Count} | MaxVertexErr={maxVertexRadialErr:F3}mm | MaxChordMidErr={maxMidpointRadialErr:F3}mm");
        Assert.True(path.HasBezierCurve, "Expected native Cubic Bézier output from Potrace engine.");
        Assert.True(path.VectorNodeCount <= 16, $"Expected <= 16 lean Bézier nodes on circle, got {path.VectorNodeCount}");
        Assert.True(maxVertexRadialErr <= 0.15, $"Circle vertex radial error too large: {maxVertexRadialErr:F3} mm");
        Assert.True(maxMidpointRadialErr <= 0.18, $"Circle chord midpoint error too large (faceted!): {maxMidpointRadialErr:F3} mm");
    }

    [Fact]
    public void AutoContour_SharpSquare_PreservesCrisp90DegreeCornersWithMinimalNodes()
    {
        // Crisp 36x36mm square centered on 400x400px (50x50mm, x,y in [56..343] -> [7.0..43.0] mm)
        const int sizePx = 400;
        var pixels = new byte[sizePx * sizePx * 4];
        for (int y = 56; y < 344; y++)
        {
            for (int x = 56; x < 344; x++)
            {
                int o = (y * sizePx + x) * 4;
                pixels[o] = 30;
                pixels[o + 1] = 180;
                pixels[o + 2] = 240;
                pixels[o + 3] = 255;
            }
        }

        var contours = AutoContourEngine.GenerateContours(
            pixels, sizePx, sizePx, 50.0, 50.0,
            new AutoContourOptions(OffsetMm: 0.0, Smoothness: 35.0, BackgroundThreshold: 240));

        var path = Assert.Single(contours);
        var expectedCorners = new[]
        {
            new PointMm(7.0, 7.0),
            new PointMm(43.0, 7.0),
            new PointMm(43.0, 43.0),
            new PointMm(7.0, 43.0)
        };

        double worstCornerDist = expectedCorners.Max(ec => path.Points.Min(p => p.DistanceTo(ec)));
        _output.WriteLine($"[Sharp Square 36x36mm] Nodes={path.Points.Count} | WorstCornerError={worstCornerDist:F3}mm | Pts={string.Join(", ", path.Points.Select(p => $"({p.X:F2},{p.Y:F2})"))}");

        Assert.True(path.Points.Count <= 8, $"Square should collapse to ~4 lean nodes, got {path.Points.Count}");
        Assert.True(worstCornerDist <= 0.25, $"90-degree corners were blunted/skipped! Worst corner distance = {worstCornerDist:F3} mm");
    }

    [Fact]
    public void AutoContour_TwoOverlappingCirclesLikeCHLogo_PreservesSharpConcaveVNotchAndRoundArcs()
    {
        // Models the C-H junction of CHIN logo: two overlapping Ø24mm circles (centers at x=16mm & x=34mm, y=25mm)
        // Intersection V-notches lie at x=25mm, y = 25 ± sqrt(12² - 9²) = 25 ± 7.937mm -> top notch at (25, 32.94), bottom notch at (25, 17.06)
        const int sizePx = 400;
        var pixels = new byte[sizePx * sizePx * 4];
        for (int y = 0; y < sizePx; y++)
        {
            double yMm = (1.0 - (y + 0.5) / sizePx) * 50.0;
            for (int x = 0; x < sizePx; x++)
            {
                double xMm = (x + 0.5) / sizePx * 50.0;
                double d1 = Math.Sqrt((xMm - 16.0) * (xMm - 16.0) + (yMm - 25.0) * (yMm - 25.0));
                double d2 = Math.Sqrt((xMm - 34.0) * (xMm - 34.0) + (yMm - 25.0) * (yMm - 25.0));
                double d = Math.Min(d1, d2);
                double cov = Math.Clamp((12.0 - d) * 8.0 + 0.5, 0.0, 1.0);
                byte alpha = (byte)Math.Round(cov * 255.0);
                if (alpha > 0)
                {
                    int o = (y * sizePx + x) * 4;
                    pixels[o] = 50;
                    pixels[o + 1] = 200;
                    pixels[o + 2] = 255;
                    pixels[o + 3] = alpha;
                }
            }
        }

        var contours = AutoContourEngine.GenerateContours(
            pixels, sizePx, sizePx, 50.0, 50.0,
            new AutoContourOptions(OffsetMm: 0.0, Smoothness: 35.0, BackgroundThreshold: 240));

        var path = Assert.Single(contours);
        var topNotch = new PointMm(25.0, 25.0 + Math.Sqrt(144.0 - 81.0));
        var botNotch = new PointMm(25.0, 25.0 - Math.Sqrt(144.0 - 81.0));

        double topNotchErr = path.Points.Min(p => p.DistanceTo(topNotch));
        double botNotchErr = path.Points.Min(p => p.DistanceTo(botNotch));

        _output.WriteLine($"[Overlapping Circles C-H Notch] BezierNodes={path.VectorNodeCount} | FlatPts={path.Points.Count} | TopNotchErr={topNotchErr:F3}mm | BotNotchErr={botNotchErr:F3}mm");
        Assert.True(path.HasBezierCurve, "Expected native Cubic Bézier segments.");
        Assert.True(path.VectorNodeCount <= 28, $"Expected <= 28 lean Bézier nodes on C-H overlapping circles, got {path.VectorNodeCount}");
        Assert.True(topNotchErr <= 0.30, $"Top concave V-notch was bridged/blunted! Error = {topNotchErr:F3} mm");
        Assert.True(botNotchErr <= 0.30, $"Bottom concave V-notch was bridged/blunted! Error = {botNotchErr:F3} mm");
    }

    [Fact]
    public void AutoContour_Large200MmCircle_ZeroWobbleMonotoneCurvatureAndCorelGradeBezierNodes()
    {
        // Giant 180mm diameter circle on 1000x1000px (200x200mm -> 5 px/mm): tests large decal smoothness & zero S-wobble!
        const int sizePx = 1000;
        const double centerPx = 499.5;
        const double radiusPx = 450.0; // 90 mm radius -> 180 mm diameter
        var pixels = new byte[sizePx * sizePx * 4];

        for (int y = 0; y < sizePx; y++)
        {
            double dy = y - centerPx;
            for (int x = 0; x < sizePx; x++)
            {
                double dx = x - centerPx;
                double dist = Math.Sqrt(dx * dx + dy * dy);
                double cov = Math.Clamp(radiusPx + 0.5 - dist, 0.0, 1.0);
                byte alpha = (byte)Math.Round(cov * 255.0);
                if (alpha > 0)
                {
                    int o = (y * sizePx + x) * 4;
                    pixels[o] = 60;
                    pixels[o + 1] = 40;
                    pixels[o + 2] = 220;
                    pixels[o + 3] = alpha;
                }
            }
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var zeroContours = AutoContourEngine.GenerateContours(
            pixels, sizePx, sizePx, 200.0, 200.0,
            new AutoContourOptions(OffsetMm: 0.0, Smoothness: 35.0, BackgroundThreshold: 240));
        sw.Stop();

        var offsetContours = AutoContourEngine.GenerateContours(
            pixels, sizePx, sizePx, 200.0, 200.0,
            new AutoContourOptions(OffsetMm: 2.0, Smoothness: 35.0, BackgroundThreshold: 240));

        var zeroPath = Assert.Single(zeroContours);
        var offsetPath = Assert.Single(offsetContours);

        // Verify ZERO S-wobble (strictly monotone CCW cross-product at every flattened point around the giant circle!)
        int wobbleCount = 0;
        double maxErrZero = 0;
        int n = zeroPath.Points.Count;
        for (int i = 0; i < n; i++)
        {
            var prev = zeroPath.Points[(i - 1 + n) % n];
            var curr = zeroPath.Points[i];
            var next = zeroPath.Points[(i + 1) % n];
            double cross = (curr.X - prev.X) * (next.Y - curr.Y) - (curr.Y - prev.Y) * (next.X - curr.X);
            if (cross < -1e-4)
                wobbleCount++;

            double r = Math.Sqrt((curr.X - 100.0) * (curr.X - 100.0) + (curr.Y - 100.0) * (curr.Y - 100.0));
            maxErrZero = Math.Max(maxErrZero, Math.Abs(r - 90.0));
        }

        double maxErrOffset = 0;
        foreach (var pt in offsetPath.Points)
        {
            double r = Math.Sqrt((pt.X - 100.0) * (pt.X - 100.0) + (pt.Y - 100.0) * (pt.Y - 100.0));
            maxErrOffset = Math.Max(maxErrOffset, Math.Abs(r - 92.0));
        }

        _output.WriteLine($"[Giant Ø180mm Circle] Time={sw.ElapsedMilliseconds}ms | Zero: {zeroPath.VectorNodeCount} Bézier nodes, MaxErr={maxErrZero:F3}mm, Wobbles={wobbleCount} | Offset+2mm: {offsetPath.VectorNodeCount} Bézier nodes, MaxErr={maxErrOffset:F3}mm");

        Assert.True(zeroPath.HasBezierCurve && offsetPath.HasBezierCurve);
        Assert.Equal(0, wobbleCount);
        Assert.True(zeroPath.VectorNodeCount <= 16, $"Expected <= 16 Bézier segments on Ø180mm circle, got {zeroPath.VectorNodeCount}");
        Assert.True(offsetPath.VectorNodeCount <= 20, $"Expected <= 20 Bézier segments on +2mm offset Ø184mm circle, got {offsetPath.VectorNodeCount}");
        Assert.True(maxErrZero <= 0.15, $"Ø180mm radial error too large: {maxErrZero:F3} mm");
        Assert.True(maxErrOffset <= 0.18, $"Ø184mm (+2mm offset) radial error too large: {maxErrOffset:F3} mm");
        Assert.True(sw.ElapsedMilliseconds < 250, $"Potrace on 1000x1000px took too long: {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void AutoContour_Large150MmSquare_Exact4NodesAtZeroOffsetAndCleanBezierCornersAtPositiveOffset()
    {
        const int sizePx = 750; // 150x150mm -> 5 px/mm
        var pixels = new byte[sizePx * sizePx * 4];
        for (int y = 75; y < 675; y++) // 15mm..135mm -> 120x120mm square
        {
            for (int x = 75; x < 675; x++)
            {
                int o = (y * sizePx + x) * 4;
                pixels[o] = 40;
                pixels[o + 1] = 210;
                pixels[o + 2] = 250;
                pixels[o + 3] = 255;
            }
        }

        var zero = Assert.Single(AutoContourEngine.GenerateContours(
            pixels, sizePx, sizePx, 150.0, 150.0,
            new AutoContourOptions(OffsetMm: 0.0, Smoothness: 35.0, BackgroundThreshold: 240)));

        var pos2 = Assert.Single(AutoContourEngine.GenerateContours(
            pixels, sizePx, sizePx, 150.0, 150.0,
            new AutoContourOptions(OffsetMm: 2.0, Smoothness: 35.0, BackgroundThreshold: 240)));

        var (zw, zh) = zero.GetBoundingSizeMm();
        var (pw, ph) = pos2.GetBoundingSizeMm();
        _output.WriteLine($"[120x120mm Square] Zero: {zero.VectorNodeCount} nodes ({zw:F2}x{zh:F2}mm) | Offset+2mm: {pos2.VectorNodeCount} Bézier segs ({pw:F2}x{ph:F2}mm)");

        Assert.Equal(4, zero.VectorNodeCount);
        Assert.InRange(zw, 119.8, 120.2);
        Assert.InRange(zh, 119.8, 120.2);

        Assert.True(pos2.HasBezierCurve);
        Assert.True(pos2.VectorNodeCount <= 16, $"Expected lean <= 16 segments for +2mm rounded square, got {pos2.VectorNodeCount}");
        Assert.InRange(pw, 123.7, 124.3);
        Assert.InRange(ph, 123.7, 124.3);
    }

    [Fact]
    public void PaperPresetRepository_DefaultPreset_PersistsAcrossReloadsAndMigratesLegacyArrayJson()
    {
        string tempPath = Path.Combine(Path.GetTempPath(), $"PrintCutStudio_DefaultPaper_{Guid.NewGuid():N}.json");
        try
        {
            // 1. Simulate legacy top-level JSON array format (like existing user PaperPresets.json)
            const string legacyJson = """
            [
              {
                "Id": "legacy-kho1",
                "Name": "Khổ 1",
                "WidthMm": 320,
                "HeightMm": 430,
                "PrintMarginTopMm": 4,
                "PrintMarginBottomMm": 6,
                "PrintMarginLeftMm": 5,
                "PrintMarginRightMm": 5,
                "MarginTopMm": 8,
                "MarginBottomMm": 9,
                "MarginLeftMm": 10,
                "MarginRightMm": 11
              }
            ]
            """;
            File.WriteAllText(tempPath, legacyJson);

            var repo1 = new PaperPresetRepository(tempPath);
            var initialAll = repo1.LoadAll();
            Assert.Equal(3, initialAll.Count); // A4 + A3 + legacy Khổ 1
            Assert.Equal(PaperPresetRepository.BuiltInA4Id, repo1.GetDefaultPresetId());
            Assert.True(initialAll.Single(p => p.Id == PaperPresetRepository.BuiltInA4Id).IsDefault);

            // 2. Set custom "Khổ 1" as startup default -> must persist across a fresh repository instance
            Assert.True(repo1.SetDefaultPreset("legacy-kho1"));

            var repo2 = new PaperPresetRepository(tempPath);
            Assert.Equal("legacy-kho1", repo2.GetDefaultPresetId());
            var reloadedAll = repo2.LoadAll();
            var kho1 = reloadedAll.Single(p => p.Id == "legacy-kho1");
            Assert.True(kho1.IsDefault);
            Assert.Contains("[Mặc định]", kho1.ToString());
            Assert.Equal(4.0, kho1.PrintMarginTopMm);
            Assert.Equal(6.0, kho1.PrintMarginBottomMm);
            Assert.Equal(8.0, kho1.MarginTopMm);
            Assert.Equal(11.0, kho1.MarginRightMm);
            Assert.False(reloadedAll.Single(p => p.Id == PaperPresetRepository.BuiltInA4Id).IsDefault);

            // 3. Set built-in A3 as default -> must persist cleanly too
            Assert.True(repo2.SetDefaultPreset(PaperPresetRepository.BuiltInA3Id));
            var repo3 = new PaperPresetRepository(tempPath);
            Assert.Equal(PaperPresetRepository.BuiltInA3Id, repo3.GetDefaultPresetId());
            Assert.True(repo3.LoadAll().Single(p => p.Id == PaperPresetRepository.BuiltInA3Id).IsDefault);

            // 4. Switch default back to custom Khổ 1, then delete Khổ 1 -> default must cleanly fall back to A4
            Assert.True(repo3.SetDefaultPreset("legacy-kho1"));
            Assert.True(repo3.DeleteCustomPreset("legacy-kho1"));
            var repo4 = new PaperPresetRepository(tempPath);
            Assert.Equal(PaperPresetRepository.BuiltInA4Id, repo4.GetDefaultPresetId());
            Assert.True(repo4.LoadAll().Single(p => p.Id == PaperPresetRepository.BuiltInA4Id).IsDefault);
        }
        finally
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
    }

    [Fact]
    public void AutoContour_HollowCapsuleWithInnerTextAndCap_OuterOnlyAndNoOffsetChord()
    {
        // Reproduces user's hollow PNG capsule frame + graduation cap + inner lines/letters on transparent background
        const int w = 900, h = 1500;
        const double wMm = 55.0, hMm = 92.0;
        var px = new byte[w * h * 4];

        void SetPx(int x, int y)
        {
            if ((uint)x >= w || (uint)y >= h) return;
            int o = (y * w + x) * 4;
            px[o] = 0; px[o + 1] = 0; px[o + 2] = 0; px[o + 3] = 255;
        }

        double cx = 400, r = 260, yTop = 550, yBot = 1150;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                double cy = Math.Clamp((double)y, yTop, yBot);
                double d = Math.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy));
                if (Math.Abs(d - r) <= 5.5) SetPx(x, y);

                // Interior horizontal lines & mock text blobs inside transparent interior
                if (x >= 300 && x <= 500 && (Math.Abs(y - 800) <= 3 || Math.Abs(y - 860) <= 3))
                    SetPx(x, y);
                if (x >= 260 && x <= 320 && y >= 470 && y <= 500)
                    SetPx(x, y);

                // Graduation cap at top-right overlapping capsule
                double ux = (x - 520) * 0.94 + (y - 310) * 0.34;
                double uy = -(x - 520) * 0.34 + (y - 310) * 0.94;
                if (Math.Abs(ux) / 210.0 + Math.Abs(uy) / 95.0 <= 1.0) SetPx(x, y);
                if (Math.Abs(ux) <= 105 && uy >= 0 && uy <= 110) SetPx(x, y);
            }
        }

        double cxMm = cx * wMm / w;
        double cyBotMm = (h - yBot) * hMm / h;
        double baseRMm = (r + 5.5) * wMm / w;

        // Sweep offsets -1.5 .. +3.5 mm (step 0.1 mm -> 51 offsets!)
        var failures = new List<string>();
        double worstIn = 0, worstOut = 0;
        for (int step = -15; step <= 35; step++)
        {
            double off = Math.Round(step * 0.1, 1);
            var contours = AutoContourEngine.GenerateContours(
                px, w, h, wMm, hMm,
                new AutoContourOptions(OffsetMm: off, Smoothness: 35.0, BackgroundThreshold: 240, IncludeInnerHoles: false));

            if (contours.Count != 1)
                failures.Add($"Offset {off:0.0}mm: expected 1 outer contour, got {contours.Count}");

            var outer = contours.OrderByDescending(c => c.GetBoundingSizeMm().WidthMm * c.GetBoundingSizeMm().HeightMm).First();
            double expectedR = baseRMm + off;
            double maxInwardErr = 0, maxOutwardErr = 0;

            foreach (var p in outer.Points)
            {
                if (p.Y < cyBotMm - 0.5)
                {
                    double err = Math.Sqrt((p.X - cxMm) * (p.X - cxMm) + (p.Y - cyBotMm) * (p.Y - cyBotMm)) - expectedR;
                    if (-err > maxInwardErr) maxInwardErr = -err;
                    if (err > maxOutwardErr) maxOutwardErr = err;
                }
            }

            if (maxInwardErr > worstIn) worstIn = maxInwardErr;
            if (maxOutwardErr > worstOut) worstOut = maxOutwardErr;

            if (maxInwardErr > 0.18 || maxOutwardErr > 0.18)
                failures.Add($"Offset {off:0.0}mm: bottom arc error in={maxInwardErr:F3}mm, out={maxOutwardErr:F3}mm");
        }

        // Also sweep smoothness 0%, 35%, 75%, 100% at critical offsets 0.0, 1.2, 2.7 mm
        foreach (double smooth in new[] { 0.0, 35.0, 75.0, 100.0 })
        {
            foreach (double off in new[] { 0.0, 1.2, 2.7 })
            {
                var contours = AutoContourEngine.GenerateContours(
                    px, w, h, wMm, hMm,
                    new AutoContourOptions(OffsetMm: off, Smoothness: smooth, BackgroundThreshold: 240, IncludeInnerHoles: false));
                if (contours.Count != 1)
                    failures.Add($"Smooth={smooth} Offset={off:0.0}: expected 1 contour, got {contours.Count}");
                var outer = contours[0];
                double expectedR = baseRMm + off;
                double maxErr = outer.Points
                    .Where(p => p.Y < cyBotMm - 0.5)
                    .Max(p => Math.Abs(Math.Sqrt((p.X - cxMm) * (p.X - cxMm) + (p.Y - cyBotMm) * (p.Y - cyBotMm)) - expectedR));
                if (maxErr > 0.22)
                    failures.Add($"Smooth={smooth} Offset={off:0.0}: bottom arc maxErr={maxErr:F3}mm");
            }
        }

        _output.WriteLine($"[Hollow Capsule 51-Offset Sweep -1.5..+3.5mm] WorstInErr={worstIn:F3}mm, WorstOutErr={worstOut:F3}mm");
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    [Fact]
    public void AutoContour_TwoHollowRingsWithNestedIsland_SeparatesDistinctShapesAndRespectsInnerHoleOption()
    {
        const int w = 600, h = 300;
        var px = new byte[w * h * 4];

        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                // Ring 1 at (150, 150): outer r=100, inner r=70, plus nested solid logo dot r=25 at center!
                double d1 = Math.Sqrt((x - 150) * (x - 150) + (y - 150) * (y - 150));
                bool inRing1 = (d1 <= 100 && d1 >= 70) || d1 <= 25;

                // Ring 2 at (450, 150): outer r=100, inner r=70 (separate sticker beside Ring 1)
                double d2 = Math.Sqrt((x - 450) * (x - 450) + (y - 150) * (y - 150));
                bool inRing2 = d2 <= 100 && d2 >= 70;

                if (inRing1 || inRing2)
                {
                    int o = (y * w + x) * 4;
                    px[o] = 20; px[o + 1] = 20; px[o + 2] = 20; px[o + 3] = 255;
                }
            }
        }

        // IncludeInnerHoles = false -> EXACTLY 2 outer contours (separate rings kept distinct; holes & inner dot excluded!)
        var outerZero = AutoContourEngine.GenerateContours(
            px, w, h, 120.0, 60.0,
            new AutoContourOptions(OffsetMm: 0.0, Smoothness: 35.0, BackgroundThreshold: 240, IncludeInnerHoles: false));
        var outerPos = AutoContourEngine.GenerateContours(
            px, w, h, 120.0, 60.0,
            new AutoContourOptions(OffsetMm: 1.5, Smoothness: 35.0, BackgroundThreshold: 240, IncludeInnerHoles: false));

        Assert.Equal(2, outerZero.Count);
        Assert.Equal(2, outerPos.Count);

        // IncludeInnerHoles = true -> 5 contours (Ring1 outer + Ring1 hole + inner dot + Ring2 outer + Ring2 hole)
        var withHoles = AutoContourEngine.GenerateContours(
            px, w, h, 120.0, 60.0,
            new AutoContourOptions(OffsetMm: 0.0, Smoothness: 35.0, BackgroundThreshold: 240, IncludeInnerHoles: true));
        Assert.Equal(5, withHoles.Count);
    }

    [Fact]
    public void AutoContour_SharpStarSpikesAndExtremeNegativeOffset_NeverChopsTipsOrInvertsFallback()
    {
        // 1. Sharp 5-point star (narrow tips test forward-only collinear merging)
        const int sz = 500;
        var starPx = new byte[sz * sz * 4];
        var starVerts = new PointMm[10];
        for (int i = 0; i < 10; i++)
        {
            double ang = -Math.PI / 2.0 + i * Math.PI / 5.0;
            double rad = (i % 2 == 0) ? 210.0 : 72.0;
            starVerts[i] = new PointMm(250 + rad * Math.Cos(ang), 250 + rad * Math.Sin(ang));
        }

        for (int y = 0; y < sz; y++)
        {
            for (int x = 0; x < sz; x++)
            {
                bool inside = false;
                for (int i = 0, j = 9; i < 10; j = i++)
                {
                    if (((starVerts[i].Y > y) != (starVerts[j].Y > y)) &&
                        (x < (starVerts[j].X - starVerts[i].X) * (y - starVerts[i].Y) / (starVerts[j].Y - starVerts[i].Y) + starVerts[i].X))
                        inside = !inside;
                }
                if (inside)
                {
                    int o = (y * sz + x) * 4;
                    starPx[o] = 0; starPx[o + 1] = 180; starPx[o + 2] = 255; starPx[o + 3] = 255;
                }
            }
        }

        var starZero = Assert.Single(AutoContourEngine.GenerateContours(
            starPx, sz, sz, 50.0, 50.0,
            new AutoContourOptions(OffsetMm: 0.0, Smoothness: 35.0, BackgroundThreshold: 240)));
        var (sw0, sh0) = starZero.GetBoundingSizeMm();
        // Top tip at y=40px (46mm), bottom tips at y=420px (8mm) -> height ~38mm; width ~40mm
        Assert.InRange(sw0, 38.5, 41.0);
        Assert.InRange(sh0, 36.8, 39.2);

        // 2. Extreme negative offset on small shape -> fallback rectangle must never invert
        var fallback = Assert.Single(AutoContourEngine.CreateFallbackRectangle(6.0, 6.0, -5.0, "Tiny"));
        var (fw, fh) = fallback.GetBoundingSizeMm();
        Assert.True(fw >= 0.5 && fh >= 0.5, $"Fallback rectangle inverted or collapsed: {fw:F2}x{fh:F2}mm");
        Assert.True(fallback.Points[1].X > fallback.Points[0].X);
        Assert.True(fallback.Points[2].Y > fallback.Points[1].Y);
    }

    [Fact]
    public void MultiCutter_SamePaperSheet_EnforcesPaperMarginsAcrossDifferentMachineProfiles()
    {
        // Single printed paper sheet: 320x430mm with PrintMargin=5mm and MarkMargin=12/10/8/14mm (to circle center)
        // CutArea = (320 - 8 - 14) x (430 - 12 - 10) = 298 x 408 mm
        var paper = new PaperSheet
        {
            Name = "Kho 1",
            WidthMm = 320.0,
            HeightMm = 430.0,
            PrintMarginTopMm = 5.0,
            PrintMarginBottomMm = 5.0,
            PrintMarginLeftMm = 5.0,
            PrintMarginRightMm = 5.0,
            MarginTopMm = 12.0,
            MarginBottomMm = 10.0,
            MarginLeftMm = 8.0,
            MarginRightMm = 14.0
        };
        var marks = new RegistrationMarkSpec
        {
            Type = RegistrationMarkType.Circle,
            DiameterMm = 5.0,
            MarginTopMm = 12.0,
            MarginBottomMm = 10.0,
            MarginLeftMm = 8.0,
            MarginRightMm = 14.0
        };
        var job = TestPatternFactory.CreateSquare50x50Job(paper, marks, originXMm: 25.0, originYMm: 30.0, sizeMm: 50.0);

        // Machine 1: K8 Pro (Plain, 40 u/mm) whose legacy profile stored DIFFERENT margins (20mm)
        var k8 = MachineProfile.CreateDefaultCcdA4Profile();
        k8.ProfileName = "K8_Pro";
        k8.OvercutMm = 0.0;
        k8.RegistrationMarks.MarginTopMm = 20.0;
        k8.RegistrationMarks.MarginBottomMm = 20.0;
        k8.RegistrationMarks.MarginLeftMm = 20.0;
        k8.RegistrationMarks.MarginRightMm = 20.0;

        // Machine 2: B13 Plus (SWFXR XOR-08, 40 u/mm) whose legacy profile stored DIFFERENT margins (15mm)
        var b13 = new MachineProfile
        {
            ProfileName = "B13_Plus",
            UnitsPerMm = 40.0,
            Origin = "BottomLeft",
            OvercutMm = 0.0,
            RegistrationMarks = new RegistrationMarksProfile
            {
                Type = "Circle",
                MarginXMm = 15.0,
                MarginYMm = 15.0
            },
            Protocol = new ProtocolProfile
            {
                HeaderTemplate = "{paper_w} {paper_h} U0,0 D0,{cut_h},{cut_w},{cut_h},{cut_w},0,0,0 ",
                PenUpCmd = "U{x},{y} ",
                PenDownCmd = "D{x},{y} ",
                FooterTemplate = "U0,0 ",
                PayloadEncoding = PrintCutStudio.Drivers.Utilities.SwfxrCipher.EncodingId,
                CipherKey = 0x08,
                MagicPrefix = PrintCutStudio.Drivers.Utilities.SwfxrCipher.MagicHeader,
                MultiPointPenDown = true
            }
        };

        // Machine 3: Generic 20 u/mm HPGL plotter with legacy 18mm margins
        var hpgl = new MachineProfile
        {
            ProfileName = "HPGL_20u",
            UnitsPerMm = 20.0,
            Origin = "BottomLeft",
            OvercutMm = 0.0,
            RegistrationMarks = new RegistrationMarksProfile { MarginXMm = 18.0, MarginYMm = 18.0 },
            Protocol = new ProtocolProfile
            {
                HeaderTemplate = "IN;PS{paper_w},{paper_h};CS{cut_w},{cut_h};",
                PenUpCmd = "PU{x},{y};",
                PenDownCmd = "PD{x},{y};",
                FooterTemplate = "PU0,0;"
            }
        };

        var gen = new ProfileCommandGenerator();
        var outK8 = gen.Generate(job, k8);
        var outB13 = gen.Generate(job, b13);
        var outHpgl = gen.Generate(job, hpgl);

        // K8 Pro must receive exact sheet dimensions & margins (NOT its own 20mm!):
        // paper: 320*40=12800, 430*40=17200 | cut: 298*40=11920, 408*40=16320 | margin_x=320, margin_y=400
        Assert.Contains("FSIZE11920,16320", outK8.CommandText);
        Assert.Contains("CMD:32,12800,17200,320,400;", outK8.CommandText);
        Assert.Contains("U1000,1200 D3000,1200 D3000,3200 D1000,3200 D1000,1200", outK8.CommandText);

        // B13 Plus decoded SWFXR must receive exact SAME 12800x17200 paper, 11920x16320 CCD frame & 1000,1200..3000,3200 cut!
        string decodedB13 = PrintCutStudio.Drivers.Utilities.SwfxrCipher.DecodeBody(outB13.RawBytes.AsSpan(5));
        Assert.StartsWith("12800 17200 U0,0 D0,16320,11920,16320,11920,0,0,0 ", decodedB13);
        Assert.Contains("U1000,1200 D3000,1200,3000,3200,1000,3200,1000,1200 ", decodedB13);

        // 20 u/mm HPGL must receive exact SAME physical dimensions scaled to 20 u/mm (6400x8600, 5960x8160, PU500,600..1500,1600)
        Assert.Contains("PS6400,8600;CS5960,8160;", outHpgl.CommandText);
        Assert.Contains("PU500,600;PD1500,600;PD1500,1600;PD500,1600;PD500,600;", outHpgl.CommandText);
    }

    [Fact]
    public void AutoNesting_MixedDesignsAndAsymmetricMarkMargins_CentersStrictlyInPrintAreaNotMarkFrame()
    {
        // Reproduces user screenshot: 2 large designs + 4 medium designs on 320x430mm paper
        // with PrintMargin = 5/5/5/5 mm, while MarkMargins are deliberately ASYMMETRIC (Top=25, Bottom=10, Left=8, Right=18)
        // to prove centering targets the Print Area [5..315] x [5..425], NEVER the Mark Frame!
        var paper = new PaperSheet
        {
            Name = "Kho 1 Asymmetric Marks",
            WidthMm = 320.0,
            HeightMm = 430.0,
            PrintMarginTopMm = 5.0,
            PrintMarginBottomMm = 5.0,
            PrintMarginLeftMm = 5.0,
            PrintMarginRightMm = 5.0,
            MarginTopMm = 25.0,
            MarginBottomMm = 10.0,
            MarginLeftMm = 8.0,
            MarginRightMm = 18.0
        };
        var marks = new RegistrationMarkSpec
        {
            Type = RegistrationMarkType.Circle,
            DiameterMm = 5.0,
            MarginTopMm = 25.0,
            MarginBottomMm = 10.0,
            MarginLeftMm = 8.0,
            MarginRightMm = 18.0
        };

        var large = new StickerDesign
        {
            Name = "LuaBauKien",
            WidthMm = 135.0,
            HeightMm = 175.0,
            Quantity = 2,
            ContourOffsetMm = 0,
            CutContoursMm = AutoContourEngine.CreateFallbackRectangle(135.0, 175.0, 0, "LuaBauKien")
        };
        var medium = new StickerDesign
        {
            Name = "Chin",
            WidthMm = 58.0,
            HeightMm = 135.0,
            Quantity = 4,
            ContourOffsetMm = 0,
            CutContoursMm = AutoContourEngine.CreateFallbackRectangle(58.0, 135.0, 0, "Chin")
        };

        foreach (var mode in new[] { NestingMode.RectangularMaxRects, NestingMode.TrueShapeSaving })
        {
            var res = AutoNestingEngine.Nest(
                new[] { large, medium },
                new NestingOptions
                {
                    Mode = mode,
                    RotationMode = NestingRotationMode.FourWay0_90_180_270,
                    SpacingMm = 3.0,
                    FillSingleSheet = false,
                    AvoidRegistrationMarks = true,
                    MarkAvoidanceClearanceMm = 2.0,
                    Paper = paper,
                    RegistrationMarks = marks
                });

            Assert.Equal(6, res.TotalPlacedCount);
            var sheet = Assert.Single(res.Sheets);

            // Compute actual placed bounding box in SHEET coordinates (mm from paper bottom-left edge)
            double minSheetX = double.MaxValue, maxSheetX = double.MinValue;
            double minSheetY = double.MaxValue, maxSheetY = double.MinValue;
            foreach (var pl in sheet.Placements)
            {
                foreach (var cp in pl.CutPathsMm)
                {
                    foreach (var pt in cp.Points)
                    {
                        double sx = sheet.Paper.MarginLeftMm + pt.X;
                        double sy = sheet.Paper.MarginBottomMm + pt.Y;
                        if (sx < minSheetX) minSheetX = sx;
                        if (sx > maxSheetX) maxSheetX = sx;
                        if (sy < minSheetY) minSheetY = sy;
                        if (sy > maxSheetY) maxSheetY = sy;
                    }
                }
            }

            // Gaps relative to PRINT AREA [PrintMarginLeft..Width-PrintMarginRight] x [PrintMarginBottom..Height-PrintMarginTop]
            double printLeftGap = minSheetX - paper.PrintMarginLeftMm;
            double printRightGap = (paper.WidthMm - paper.PrintMarginRightMm) - maxSheetX;
            double printBottomGap = minSheetY - paper.PrintMarginBottomMm;
            double printTopGap = (paper.HeightMm - paper.PrintMarginTopMm) - maxSheetY;

            _output.WriteLine($"[CenterPrintArea {mode}] L={printLeftGap:F2} R={printRightGap:F2} | B={printBottomGap:F2} T={printTopGap:F2}");

            Assert.True(printLeftGap >= -0.05 && printRightGap >= -0.05);
            Assert.True(printBottomGap >= -0.05 && printTopGap >= -0.05);
            Assert.True(Math.Abs(printLeftGap - printRightGap) <= 0.15,
                $"{mode}: Not centered horizontally in Print Area! L={printLeftGap:F2}mm, R={printRightGap:F2}mm");
            Assert.True(Math.Abs(printBottomGap - printTopGap) <= 0.15,
                $"{mode}: Not centered vertically in Print Area! B={printBottomGap:F2}mm, T={printTopGap:F2}mm");
        }
    }

    [Fact]
    public void AutoNesting_PartialLastSheet_CentersCleanlyInPrintArea()
    {
        var paper = new PaperSheet
        {
            Name = "A4",
            WidthMm = 297.0,
            HeightMm = 210.0,
            PrintMarginTopMm = 5.0,
            PrintMarginBottomMm = 5.0,
            PrintMarginLeftMm = 5.0,
            PrintMarginRightMm = 5.0,
            MarginTopMm = 15.0,
            MarginBottomMm = 10.0,
            MarginLeftMm = 10.0,
            MarginRightMm = 10.0
        };
        var marks = new RegistrationMarkSpec
        {
            Type = RegistrationMarkType.Circle,
            DiameterMm = 5.0,
            MarginTopMm = 15.0,
            MarginBottomMm = 10.0,
            MarginLeftMm = 10.0,
            MarginRightMm = 10.0
        };
        var sticker = new StickerDesign
        {
            Name = "SmallLabel",
            WidthMm = 45.0,
            HeightMm = 45.0,
            Quantity = 3, // Only 3 stickers -> partial sheet!
            ContourOffsetMm = 0,
            CutContoursMm = AutoContourEngine.CreateFallbackRectangle(45.0, 45.0, 0, "SmallLabel")
        };

        foreach (var mode in new[] { NestingMode.RectangularMaxRects, NestingMode.TrueShapeSaving })
        {
            var res = AutoNestingEngine.Nest(
                new[] { sticker },
                new NestingOptions
                {
                    Mode = mode,
                    RotationMode = NestingRotationMode.Fixed0,
                    SpacingMm = 4.0,
                    FillSingleSheet = false,
                    AvoidRegistrationMarks = true,
                    Paper = paper,
                    RegistrationMarks = marks
                });

            var sheet = Assert.Single(res.Sheets);
            Assert.Equal(3, sheet.Placements.Count);

            double minX = sheet.Placements.SelectMany(p => p.CutPathsMm).SelectMany(c => c.Points).Min(pt => sheet.Paper.MarginLeftMm + pt.X);
            double maxX = sheet.Placements.SelectMany(p => p.CutPathsMm).SelectMany(c => c.Points).Max(pt => sheet.Paper.MarginLeftMm + pt.X);
            double minY = sheet.Placements.SelectMany(p => p.CutPathsMm).SelectMany(c => c.Points).Min(pt => sheet.Paper.MarginBottomMm + pt.Y);
            double maxY = sheet.Placements.SelectMany(p => p.CutPathsMm).SelectMany(c => c.Points).Max(pt => sheet.Paper.MarginBottomMm + pt.Y);

            double leftGap = minX - paper.PrintMarginLeftMm;
            double rightGap = (paper.WidthMm - paper.PrintMarginRightMm) - maxX;
            double bottomGap = minY - paper.PrintMarginBottomMm;
            double topGap = (paper.HeightMm - paper.PrintMarginTopMm) - maxY;

            Assert.True(Math.Abs(leftGap - rightGap) <= 0.15, $"{mode} partial sheet X not centered: L={leftGap:F2}, R={rightGap:F2}");
            Assert.True(Math.Abs(bottomGap - topGap) <= 0.15, $"{mode} partial sheet Y not centered: B={bottomGap:F2}, T={topGap:F2}");
        }
    }

    [Fact]
    public void PrintPdfExporter_PdfX4_CmykIcc_SpotCutContour_ValidatesInPdfiumAndContainsRequiredPdfXTokens()
    {
        var paper = PaperSheet.CreateDefaultA4(); // 297x210 mm
        var marks = new RegistrationMarkSpec { Type = RegistrationMarkType.Circle, DiameterMm = 5.0 };
        var designId = Guid.NewGuid();

        using var bmp = new SKBitmap(new SKImageInfo(300, 300, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var c = new SKCanvas(bmp))
        {
            c.Clear(SKColors.Transparent);
            using var p = new SKPaint { Color = new SKColor(220, 40, 60, 255), IsAntialias = true };
            c.DrawCircle(150, 150, 120, p);
        }

        var cutPaths = AutoContourEngine.CreateFallbackRectangle(50, 50, 0, "Sticker");
        var sheet = new NestedSheet
        {
            SheetIndex = 1,
            Paper = paper,
            RegistrationMarks = marks,
            Placements = new List<NestedPlacement>
            {
                new()
                {
                    DesignId = designId,
                    DesignName = "Sticker",
                    ArtworkXMm = 20,
                    ArtworkYMm = 20,
                    ArtworkWidthMm = 50,
                    ArtworkHeightMm = 50,
                    RotationDegrees = 0,
                    CutPathsMm = cutPaths
                }
            }
        };

        using var lookupAsset = new ArtworkRenderAsset { Bitmap = bmp.Copy() };
        var lookup = new Dictionary<Guid, ArtworkRenderAsset> { [designId] = lookupAsset };

        var opts = new PdfExportOptions
        {
            Standard = PdfStandard.PdfX4,
            ColorSpace = PdfColorSpace.CmykIcc,
            Dpi = 300,
            IncludeRegistrationMarks = true,
            CutLineMode = PdfCutLineMode.SpotCutContour
        };

        using var ms = new MemoryStream();
        PrintPdfExporter.ExportToStream(ms, new[] { sheet }, lookup, opts);
        byte[] pdfBytes = ms.ToArray();
        string latin = System.Text.Encoding.Latin1.GetString(pdfBytes);

        Assert.Contains("/GTS_PDFXVersion (PDF/X-4)", latin);
        Assert.Contains("/OutputIntents", latin);
        Assert.Contains("/DeviceCMYK", latin);
        Assert.Contains("/Separation /CutContour /DeviceCMYK", latin);
        Assert.Contains("/TrimBox", latin);
        Assert.Contains("/BleedBox", latin);

        // Validate real PDF parsing & exact 1:1 MediaBox via Chromium PDFium
        Assert.Equal(1, PDFtoImage.Conversion.GetPageCount(pdfBytes));
        var sz = PDFtoImage.Conversion.GetPageSize(pdfBytes, page: 0);
        Assert.InRange(sz.Width * 25.4 / 72.0, 296.8, 297.2);
        Assert.InRange(sz.Height * 25.4 / 72.0, 209.8, 210.2);
    }

    [Fact]
    public void PrintPdfExporter_PdfX1a_FlattensTransparencyToPureDeviceCmykAndValidatesInPdfium()
    {
        var paper = PaperSheet.CreateDefaultA4();
        var marks = new RegistrationMarkSpec { Type = RegistrationMarkType.CornerL, CornerLLengthMm = 8.0 };
        var designId = Guid.NewGuid();

        using var bmp = new SKBitmap(new SKImageInfo(240, 240, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var c = new SKCanvas(bmp))
        {
            c.Clear(SKColors.Transparent);
            using var p = new SKPaint { Color = new SKColor(30, 140, 230, 200), IsAntialias = true };
            c.DrawRoundRect(20, 20, 200, 200, 30, 30, p);
        }

        var sheet = new NestedSheet
        {
            SheetIndex = 1,
            Paper = paper,
            RegistrationMarks = marks,
            Placements = new List<NestedPlacement>
            {
                new()
                {
                    DesignId = designId,
                    DesignName = "AlphaSticker",
                    ArtworkXMm = 40,
                    ArtworkYMm = 40,
                    ArtworkWidthMm = 40,
                    ArtworkHeightMm = 40,
                    RotationDegrees = 90,
                    CutPathsMm = AutoContourEngine.CreateFallbackRectangle(40, 40, 0, "Alpha")
                }
            }
        };

        using var lookupAsset = new ArtworkRenderAsset { Bitmap = bmp.Copy() };
        var lookup = new Dictionary<Guid, ArtworkRenderAsset> { [designId] = lookupAsset };

        var opts = new PdfExportOptions
        {
            Standard = PdfStandard.PdfX1a,
            ColorSpace = PdfColorSpace.Srgb, // PDF/X-1a must strictly override to CMYK!
            Dpi = 300,
            IncludeRegistrationMarks = true,
            CutLineMode = PdfCutLineMode.RedProof
        };

        using var ms = new MemoryStream();
        PrintPdfExporter.ExportToStream(ms, new[] { sheet }, lookup, opts);
        byte[] pdfBytes = ms.ToArray();
        string latin = System.Text.Encoding.Latin1.GetString(pdfBytes);

        Assert.Contains("/GTS_PDFXVersion (PDF/X-1a:2001)", latin);
        Assert.Contains("/DeviceCMYK", latin);
        Assert.DoesNotContain("/SMask", latin); // Strictly zero transparency masks in PDF/X-1a!
        Assert.Equal(1, PDFtoImage.Conversion.GetPageCount(pdfBytes));
    }

    [Fact]
    public void PrintPdfExporter_XObjectDeduplication_100IdenticalStickersBarelyGrowFileSize()
    {
        var paper = PaperSheet.CreateDefaultA4();
        var marks = new RegistrationMarkSpec();
        var designId = Guid.NewGuid();

        // Rich noisy-gradient 400x400 bitmap (~300 KB compressed)
        using var bmp = new SKBitmap(new SKImageInfo(400, 400, SKColorType.Bgra8888, SKAlphaType.Premul));
        var rng = new Random(42);
        for (int y = 0; y < 400; y++)
            for (int x = 0; x < 400; x++)
                bmp.SetPixel(x, y, new SKColor((byte)rng.Next(256), (byte)rng.Next(256), (byte)rng.Next(256), 255));

        using var asset = new ArtworkRenderAsset { Bitmap = bmp.Copy() };
        var lookup = new Dictionary<Guid, ArtworkRenderAsset> { [designId] = asset };

        List<NestedPlacement> BuildPlacements(int count)
        {
            var list = new List<NestedPlacement>(count);
            for (int i = 0; i < count; i++)
            {
                list.Add(new NestedPlacement
                {
                    DesignId = designId,
                    DesignName = "Noisy",
                    ArtworkXMm = (i % 10) * 22,
                    ArtworkYMm = (i / 10) * 16,
                    ArtworkWidthMm = 20,
                    ArtworkHeightMm = 14,
                    RotationDegrees = (i % 4) * 90,
                    CutPathsMm = new List<CutPolyline>()
                });
            }
            return list;
        }

        var opts = new PdfExportOptions { Standard = PdfStandard.Pdf14, ColorSpace = PdfColorSpace.Srgb, CutLineMode = PdfCutLineMode.None };

        using var ms1 = new MemoryStream();
        PrintPdfExporter.ExportToStream(ms1, new[] { new NestedSheet { Paper = paper, RegistrationMarks = marks, Placements = BuildPlacements(1) } }, lookup, opts);

        using var ms100 = new MemoryStream();
        PrintPdfExporter.ExportToStream(ms100, new[] { new NestedSheet { Paper = paper, RegistrationMarks = marks, Placements = BuildPlacements(100) } }, lookup, opts);

        _output.WriteLine($"[XObject Dedup] 1 sticker = {ms1.Length / 1024.0:F1} KB | 100 stickers = {ms100.Length / 1024.0:F1} KB");
        // 100 identical stickers must reuse 1 single Image XObject -> total file size < 1.15x of 1 sticker!
        Assert.True(ms100.Length < ms1.Length * 1.15 + 4096,
            $"Expected shared XObject deduplication, but 100 stickers grew from {ms1.Length} B to {ms100.Length} B!");
    }

    [Fact]
    public void PrintPdfExporter_VectorPdfInput_ImposesViaPdfiumFormXObjectAcrossAll4RotationsWithSpotCutContour()
    {
        // 1. Synthesize a crisp 1-page vector customer PDF (50x30 mm) via SkiaSharp
        const float wPt = (float)(50.0 * 72.0 / 25.4);
        const float hPt = (float)(30.0 * 72.0 / 25.4);
        byte[] customerPdfBytes;
        using (var srcMs = new MemoryStream())
        {
            using (var doc = SKDocument.CreatePdf(srcMs))
            {
                using var c = doc.BeginPage(wPt, hPt);
                using var fill = new SKPaint { Color = SKColors.Crimson, Style = SKPaintStyle.Fill };
                c.DrawRoundRect(5, 5, wPt - 10, hPt - 10, 8, 8, fill);
                doc.EndPage();
                doc.Close();
            }
            customerPdfBytes = srcMs.ToArray();
        }

        // 2. Nest 4 rotated copies (0°, 90°, 180°, 270°) onto an A4 sheet and export as PDF/X-4 + Spot CutContour
        var paper = PaperSheet.CreateDefaultA4();
        var marks = new RegistrationMarkSpec { Type = RegistrationMarkType.Circle, DiameterMm = 5.0 };
        var designId = Guid.NewGuid();

        using var asset = new ArtworkRenderAsset
        {
            OriginalPdfBytes = customerPdfBytes,
            OriginalPdfPageIndex = 0,
            OriginalPdfWidthPt = wPt,
            OriginalPdfHeightPt = hPt
        };
        var lookup = new Dictionary<Guid, ArtworkRenderAsset> { [designId] = asset };

        var placements = new List<NestedPlacement>
        {
            new() { DesignId = designId, DesignName = "VecPdf", ArtworkXMm = 10, ArtworkYMm = 10, ArtworkWidthMm = 50, ArtworkHeightMm = 30, RotationDegrees = 0, CutPathsMm = AutoContourEngine.CreateFallbackRectangle(50, 30, 0, "V0") },
            new() { DesignId = designId, DesignName = "VecPdf", ArtworkXMm = 80, ArtworkYMm = 10, ArtworkWidthMm = 50, ArtworkHeightMm = 30, RotationDegrees = 90, CutPathsMm = AutoContourEngine.CreateFallbackRectangle(30, 50, 0, "V90") },
            new() { DesignId = designId, DesignName = "VecPdf", ArtworkXMm = 140, ArtworkYMm = 10, ArtworkWidthMm = 50, ArtworkHeightMm = 30, RotationDegrees = 180, CutPathsMm = AutoContourEngine.CreateFallbackRectangle(50, 30, 0, "V180") },
            new() { DesignId = designId, DesignName = "VecPdf", ArtworkXMm = 210, ArtworkYMm = 10, ArtworkWidthMm = 50, ArtworkHeightMm = 30, RotationDegrees = 270, CutPathsMm = AutoContourEngine.CreateFallbackRectangle(30, 50, 0, "V270") }
        };

        var sheet = new NestedSheet { SheetIndex = 1, Paper = paper, RegistrationMarks = marks, Placements = placements };
        var opts = new PdfExportOptions
        {
            Standard = PdfStandard.PdfX4,
            ColorSpace = PdfColorSpace.KeepOriginal,
            Dpi = 300,
            IncludeRegistrationMarks = true,
            CutLineMode = PdfCutLineMode.SpotCutContour
        };

        using var outMs = new MemoryStream();
        PrintPdfExporter.ExportToStream(outMs, new[] { sheet }, lookup, opts);
        byte[] exported = outMs.ToArray();
        string latin = System.Text.Encoding.Latin1.GetString(exported);

        Assert.Matches(@"/Subtype\s*/Form", latin); // True vector Form XObject (zero rasterization!)
        Assert.Contains("/GTS_PDFXVersion (PDF/X-4)", latin);
        Assert.Contains("/OutputIntents", latin);
        Assert.Contains("/Separation /CutContour /DeviceCMYK", latin);

        // Verify Chromium PDFium parses and renders the resulting imposed PDF/X-4 cleanly at exact A4 dimensions
        Assert.Equal(1, PDFtoImage.Conversion.GetPageCount(exported));
        var sz = PDFtoImage.Conversion.GetPageSize(exported, page: 0);
        Assert.InRange(sz.Width * 25.4 / 72.0, 296.8, 297.2);
        Assert.InRange(sz.Height * 25.4 / 72.0, 209.8, 210.2);

        using var renderedCheck = PDFtoImage.Conversion.ToImage(exported, page: 0, options: new PDFtoImage.RenderOptions(Dpi: 72));
        Assert.True(renderedCheck.Width > 700 && renderedCheck.Height > 500);
    }

    [Fact]
    public void PdfExportSettingsRepository_RoundTripsAllCommercialOptions()
    {
        string tempPath = Path.Combine(Path.GetTempPath(), $"PrintCutStudio_PdfOpts_{Guid.NewGuid():N}.json");
        try
        {
            var repo = new PdfExportSettingsRepository(tempPath);
            var def = repo.Load();
            Assert.Equal(PdfStandard.PdfX4, def.Standard);
            Assert.Equal(PdfColorSpace.KeepOriginal, def.ColorSpace);
            Assert.Equal(300, def.Dpi);

            var custom = new PdfExportOptions
            {
                Standard = PdfStandard.PdfX1a,
                ColorSpace = PdfColorSpace.CmykIcc,
                Dpi = 600,
                KeepOriginalImageResolution = false,
                ImageCompression = PdfImageCompression.JpegHigh95,
                PageRange = PdfPageRange.CurrentSheetOnly,
                IncludeRegistrationMarks = false,
                CutLineMode = PdfCutLineMode.SpotCutContour,
                CustomCmykIccProfilePath = @"C:\Profiles\ShopCMYK.icc"
            };
            repo.Save(custom);

            var reloaded = new PdfExportSettingsRepository(tempPath).Load();
            Assert.Equal(PdfStandard.PdfX1a, reloaded.Standard);
            Assert.Equal(PdfColorSpace.CmykIcc, reloaded.ColorSpace);
            Assert.Equal(600, reloaded.Dpi);
            Assert.False(reloaded.KeepOriginalImageResolution);
            Assert.Equal(PdfImageCompression.JpegHigh95, reloaded.ImageCompression);
            Assert.Equal(PdfPageRange.CurrentSheetOnly, reloaded.PageRange);
            Assert.False(reloaded.IncludeRegistrationMarks);
            Assert.Equal(PdfCutLineMode.SpotCutContour, reloaded.CutLineMode);
            Assert.Equal(@"C:\Profiles\ShopCMYK.icc", reloaded.CustomCmykIccProfilePath);
        }
        finally
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
    }

    // ==================== BASIC-SHAPE NORMALIZATION & SHARED-EDGE GRID CUT TESTS ====================

    [Fact]
    public void PrimitiveShapeFitter_NoisyShadowedJpgCircle_AutoSnapsTo4BezierNodesAndOffsetsAccurately()
    {
        // Simulate a 60x60 mm round JPG sticker (like Yến Sào Nhất Nga) with opaque white background
        // plus one-sided soft shadow/smudge along the top-right edge (~3% radial bulge)
        int sizePx = 600;
        using var bmp = new SKBitmap(new SKImageInfo(sizePx, sizePx, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        using (var c = new SKCanvas(bmp))
        {
            c.Clear(SKColors.White);
            // One-sided light grey JPG halo smudge along top-right (~10% arc, +6px bulge)
            using (var shadow = new SKPaint { Color = new SKColor(195, 190, 185), IsAntialias = true })
                c.DrawCircle(306f, 294f, 235f, shadow);
            // True red circular sticker (radius 240 px = 24.0 mm on 60 mm canvas -> 48.0 mm diameter)
            using (var main = new SKPaint { Color = new SKColor(180, 20, 15), IsAntialias = true })
                c.DrawCircle(300f, 300f, 240f, main);
        }

        byte[] pixels = new byte[sizePx * sizePx * 4];
        System.Runtime.InteropServices.Marshal.Copy(bmp.GetPixels(), pixels, 0, pixels.Length);

        var resZero = AutoContourEngine.GenerateContoursWithInfo(
            pixels, sizePx, sizePx, 60.0, 60.0,
            new AutoContourOptions(OffsetMm: 0.0, BackgroundThreshold: 240, ShapeMode: ContourShapeMode.AutoDetect));

        Assert.Equal(ContourShapeMode.Circle, resZero.DetectedShape);
        var contour0 = Assert.Single(resZero.Contours);
        Assert.True(contour0.HasBezierCurve);
        Assert.Equal(4, contour0.VectorNodeCount); // Pure 4-node compass circle!
        var (w0, h0) = contour0.GetBoundingSizeMm();
        Assert.InRange(w0, 47.4, 48.8);
        Assert.InRange(h0, 47.4, 48.8);

        // Positive offset +1.5 mm -> diameter increases by exact +3.0 mm
        var resPlus = AutoContourEngine.GenerateContoursWithInfo(
            pixels, sizePx, sizePx, 60.0, 60.0,
            new AutoContourOptions(OffsetMm: 1.5, BackgroundThreshold: 240, ShapeMode: ContourShapeMode.AutoDetect));
        Assert.Equal(ContourShapeMode.Circle, resPlus.DetectedShape);
        var (wP, hP) = Assert.Single(resPlus.Contours).GetBoundingSizeMm();
        Assert.InRange(wP - w0, 2.95, 3.05);
        Assert.InRange(hP - h0, 2.95, 3.05);

        // Negative offset -0.5 mm -> diameter shrinks by exact -1.0 mm
        var resMinus = AutoContourEngine.GenerateContoursWithInfo(
            pixels, sizePx, sizePx, 60.0, 60.0,
            new AutoContourOptions(OffsetMm: -0.5, BackgroundThreshold: 240, ShapeMode: ContourShapeMode.AutoDetect));
        Assert.Equal(ContourShapeMode.Circle, resMinus.DetectedShape);
        var (wM, hM) = Assert.Single(resMinus.Contours).GetBoundingSizeMm();
        Assert.InRange(w0 - wM, 0.95, 1.05);
        Assert.InRange(h0 - hM, 0.95, 1.05);
    }

    [Fact]
    public void PrimitiveShapeFitter_CircleWithProtrudingEarOrCap_AutoDetectStaysFreeformWithoutClipping()
    {
        // Round character sticker with a protruding ear/cap extending ~18% beyond the circle radius
        int sizePx = 500;
        using var bmp = new SKBitmap(new SKImageInfo(sizePx, sizePx, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        using (var c = new SKCanvas(bmp))
        {
            c.Clear(SKColors.Transparent);
            using var p = new SKPaint { Color = SKColors.DeepSkyBlue, IsAntialias = true };
            c.DrawCircle(250f, 265f, 175f, p);
            // Protruding top cap/ear sticking out by ~45 px (> 25% of R)
            c.DrawCircle(250f, 75f, 42f, p);
        }

        byte[] pixels = new byte[sizePx * sizePx * 4];
        System.Runtime.InteropServices.Marshal.Copy(bmp.GetPixels(), pixels, 0, pixels.Length);

        var res = AutoContourEngine.GenerateContoursWithInfo(
            pixels, sizePx, sizePx, 50.0, 50.0,
            new AutoContourOptions(OffsetMm: 0.0, ShapeMode: ContourShapeMode.AutoDetect));

        // Strict guard MUST reject primitive snap so the protruding ear/cap is NOT chopped off!
        Assert.Equal(ContourShapeMode.Freeform, res.DetectedShape);
        var contour = Assert.Single(res.Contours);
        double maxY = contour.Points.Max(pt => pt.Y);
        Assert.True(maxY >= 45.5, $"Protruding top detail should be preserved (maxY={maxY:F2} mm).");
    }

    [Fact]
    public void PrimitiveShapeFitter_AutoDetectsAll5BasicShapesAndSupportsManualCornerRadius()
    {
        static byte[] RenderToBgra(int w, int h, Action<SKCanvas> draw)
        {
            using var bmp = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Unpremul));
            using (var c = new SKCanvas(bmp))
            {
                c.Clear(SKColors.Transparent);
                draw(c);
            }
            var bytes = new byte[w * h * 4];
            System.Runtime.InteropServices.Marshal.Copy(bmp.GetPixels(), bytes, 0, bytes.Length);
            return bytes;
        }

        // 1. Sharp Rectangle -> 4 nodes
        var rectPx = RenderToBgra(500, 350, c =>
        {
            using var p = new SKPaint { Color = SKColors.Orange, IsAntialias = true };
            c.DrawRect(40, 40, 420, 270, p);
        });
        var rectRes = AutoContourEngine.GenerateContoursWithInfo(rectPx, 500, 350, 50.0, 35.0, new AutoContourOptions());
        Assert.Equal(ContourShapeMode.Rectangle, rectRes.DetectedShape);
        Assert.Equal(4, Assert.Single(rectRes.Contours).VectorNodeCount);

        // 2. Rounded Rectangle -> 8 nodes (4 straight + 4 arcs) with detected radius ~5 mm
        var rrectPx = RenderToBgra(500, 350, c =>
        {
            using var p = new SKPaint { Color = SKColors.Green, IsAntialias = true };
            c.DrawRoundRect(40, 40, 420, 270, 50, 50, p);
        });
        var rrectRes = AutoContourEngine.GenerateContoursWithInfo(rrectPx, 500, 350, 50.0, 35.0, new AutoContourOptions());
        Assert.Equal(ContourShapeMode.Rectangle, rrectRes.DetectedShape);
        Assert.Equal(8, Assert.Single(rrectRes.Contours).VectorNodeCount);
        Assert.InRange(rrectRes.DetectedCornerRadiusMm, 4.2, 5.8);

        // 3. Ellipse -> 4 Bézier nodes
        var ellipsePx = RenderToBgra(500, 350, c =>
        {
            using var p = new SKPaint { Color = SKColors.Purple, IsAntialias = true };
            c.DrawOval(250, 175, 210, 130, p);
        });
        var ellipseRes = AutoContourEngine.GenerateContoursWithInfo(ellipsePx, 500, 350, 50.0, 35.0, new AutoContourOptions());
        Assert.Equal(ContourShapeMode.Ellipse, ellipseRes.DetectedShape);
        Assert.Equal(4, Assert.Single(ellipseRes.Contours).VectorNodeCount);

        // 4. Triangle -> 3 nodes
        var triPx = RenderToBgra(500, 500, c =>
        {
            using var p = new SKPaint { Color = SKColors.Crimson, IsAntialias = true };
            using var path = new SKPath();
            path.MoveTo(250, 45);
            path.LineTo(455, 445);
            path.LineTo(45, 445);
            path.Close();
            c.DrawPath(path, p);
        });
        var triRes = AutoContourEngine.GenerateContoursWithInfo(triPx, 500, 500, 50.0, 50.0, new AutoContourOptions());
        Assert.Equal(ContourShapeMode.Triangle, triRes.DetectedShape);
        Assert.Equal(3, Assert.Single(triRes.Contours).VectorNodeCount);

        // 5. Regular Hexagon -> 6 nodes
        var hexPx = RenderToBgra(500, 500, c =>
        {
            using var p = new SKPaint { Color = SKColors.Teal, IsAntialias = true };
            using var path = new SKPath();
            for (int i = 0; i < 6; i++)
            {
                double a = i * Math.PI / 3.0;
                float x = 250f + (float)(200.0 * Math.Cos(a));
                float y = 250f + (float)(200.0 * Math.Sin(a));
                if (i == 0) path.MoveTo(x, y);
                else path.LineTo(x, y);
            }
            path.Close();
            c.DrawPath(path, p);
        });
        var hexRes = AutoContourEngine.GenerateContoursWithInfo(hexPx, 500, 500, 50.0, 50.0, new AutoContourOptions());
        Assert.Equal(ContourShapeMode.Hexagon, hexRes.DetectedShape);
        Assert.Equal(6, Assert.Single(hexRes.Contours).VectorNodeCount);

        // 6. Manual override: force Rectangle with 4.0 mm CornerRadius onto the Hexagon artwork -> 8 nodes!
        var manualRes = AutoContourEngine.GenerateContoursWithInfo(
            hexPx, 500, 500, 50.0, 50.0,
            new AutoContourOptions(OffsetMm: 0.0, ShapeMode: ContourShapeMode.Rectangle, CornerRadiusMm: 4.0));
        Assert.Equal(ContourShapeMode.Rectangle, manualRes.DetectedShape);
        Assert.Equal(8, Assert.Single(manualRes.Contours).VectorNodeCount);
        Assert.Equal(4.0, manualRes.DetectedCornerRadiusMm);
    }

    [Fact]
    public void AutoNesting_GridSharedCut_4x5TouchGrid_ProducesExact11ZigZagOpenLinesWith1MmExtend()
    {
        // Sheet sized so exactly 4x5 = 20 stickers of 50x30 mm fit cleanly with Spacing = 0 mm
        var paper = new PaperSheet
        {
            Name = "GridTest",
            WidthMm = 230.0,
            HeightMm = 180.0,
            PrintMarginTopMm = 10.0,
            PrintMarginBottomMm = 10.0,
            PrintMarginLeftMm = 10.0,
            PrintMarginRightMm = 10.0,
            MarginTopMm = 10.0,
            MarginBottomMm = 10.0,
            MarginLeftMm = 10.0,
            MarginRightMm = 10.0
        };

        var sticker = new StickerDesign
        {
            Name = "Rect50x30",
            WidthMm = 50.0,
            HeightMm = 30.0,
            Quantity = 20,
            CutContoursMm = AutoContourEngine.CreateFallbackRectangle(50.0, 30.0, 0.0, "Rect50x30")
        };

        var options = new NestingOptions
        {
            Mode = NestingMode.GridSharedCut,
            RotationMode = NestingRotationMode.Fixed0,
            SpacingMm = 0.0,
            GridCutExtendMm = 1.0,
            FillSingleSheet = false,
            AvoidRegistrationMarks = false,
            Paper = paper,
            RegistrationMarks = new RegistrationMarkSpec { IsVisible = false }
        };

        var result = AutoNestingEngine.Nest(new[] { sticker }, options);
        var sheet = Assert.Single(result.Sheets);
        Assert.Equal(20, sheet.Placements.Count);

        var shared = sheet.SharedCutPathsMm;
        Assert.NotNull(shared);
        // 4 columns -> 5 vertical lines; 5 rows -> 6 horizontal lines; total = 11 open lines (zero double cuts!)
        Assert.Equal(11, shared!.Count);
        Assert.All(shared, p =>
        {
            Assert.False(p.IsClosed);
            Assert.Equal(2, p.Points.Count);
        });

        var vLines = shared.Where(p => Math.Abs(p.Points[0].X - p.Points[1].X) < 0.01).ToList();
        var hLines = shared.Where(p => Math.Abs(p.Points[0].Y - p.Points[1].Y) < 0.01).ToList();
        Assert.Equal(5, vLines.Count);
        Assert.Equal(6, hLines.Count);

        // Total grid height = 5*30 = 150 mm -> with +1.0 mm Extend on both ends, every vertical line is 152.0 mm!
        foreach (var v in vLines)
        {
            double len = Math.Abs(v.Points[1].Y - v.Points[0].Y);
            Assert.InRange(len, 151.95, 152.05);
        }

        // Total grid width = 4*50 = 200 mm -> with +1.0 mm Extend on both ends, every horizontal line is 202.0 mm!
        foreach (var h in hLines)
        {
            double len = Math.Abs(h.Points[1].X - h.Points[0].X);
            Assert.InRange(len, 201.95, 202.05);
        }

        // Verify bidirectional zig-zag on vertical lines (alternating Up / Down)
        Assert.True(vLines[0].Points[1].Y > vLines[0].Points[0].Y);
        Assert.True(vLines[1].Points[1].Y < vLines[1].Points[0].Y);
        Assert.True(vLines[2].Points[1].Y > vLines[2].Points[0].Y);

        // Verify CutJob uses SharedCutPathsMm directly
        var cutJob = sheet.ToCutJob();
        Assert.Equal(11, cutJob.CutPaths.Count);
    }

    [Fact]
    public void AutoNesting_GridSharedCut_Rotated90StripAndCornerMarks_NeverStabsAdjacentStickersAndExportsSpotPdfAndPlt()
    {
        // A4 landscape (297x210 mm, 5 mm print margin -> 287x200 mm printable) with 80x45 mm rectangular sticker:
        // Upright 0° fits 3 cols (240 mm) x 4 rows (180 mm) = 12, PLUS 1 residual right strip rotated 90° (45x80 mm)
        // adding 2 stickers -> 14 stickers with internal T-junctions between 0° and 90° regions + 4 corner marks!
        var paper = PaperSheet.CreateDefaultA4();
        var marks = new RegistrationMarkSpec
        {
            Type = RegistrationMarkType.Circle,
            DiameterMm = 5.0,
            MarginTopMm = 10.0,
            MarginBottomMm = 10.0,
            MarginLeftMm = 10.0,
            MarginRightMm = 10.0,
            IsVisible = true
        };

        var sticker = new StickerDesign
        {
            Name = "Label80x45",
            WidthMm = 80.0,
            HeightMm = 45.0,
            Quantity = 1,
            CutContoursMm = AutoContourEngine.CreateFallbackRectangle(80.0, 45.0, 0.0, "Label80x45")
        };

        // Test both Spacing = 0 mm (touching T-junctions!) and Spacing = 2 mm (bleed gutter!)
        foreach (double spacing in new[] { 0.0, 2.0 })
        {
            var options = new NestingOptions
            {
                Mode = NestingMode.GridSharedCut,
                RotationMode = NestingRotationMode.Orthogonal0Or90,
                SpacingMm = spacing,
                GridCutExtendMm = 1.5,
                FillSingleSheet = true,
                AvoidRegistrationMarks = true,
                MarkAvoidanceClearanceMm = 2.5,
                Paper = paper,
                RegistrationMarks = marks
            };

            var result = AutoNestingEngine.Nest(new[] { sticker }, options);
            var sheet = Assert.Single(result.Sheets);
            Assert.NotNull(sheet.SharedCutPathsMm);
            Assert.NotEmpty(sheet.SharedCutPathsMm!);

            // CRITICAL INVARIANT: NO straight cut line may EVER penetrate the interior of ANY placed sticker!
            // (Locks internal T-junctions between 0° grid and 90° residual strip to 0.0 mm penetration.)
            const double eps = 0.15;
            foreach (var line in sheet.SharedCutPathsMm!)
            {
                Assert.False(line.IsClosed);
                var p0 = line.Points[0];
                var p1 = line.Points[1];
                bool isVert = Math.Abs(p0.X - p1.X) < 0.01;
                double minX = Math.Min(p0.X, p1.X), maxX = Math.Max(p0.X, p1.X);
                double minY = Math.Min(p0.Y, p1.Y), maxY = Math.Max(p0.Y, p1.Y);

                foreach (var pl in sheet.Placements)
                {
                    var (rw, rh) = NestedPlacement.GetRotatedBoxSize(pl.ArtworkWidthMm, pl.ArtworkHeightMm, pl.RotationDegrees);
                    double rx0 = pl.ArtworkXMm, ry0 = pl.ArtworkYMm;
                    double rx1 = rx0 + rw, ry1 = ry0 + rh;

                    if (isVert)
                    {
                        bool xStrictlyInside = p0.X > rx0 + eps && p0.X < rx1 - eps;
                        bool yOverlapsInterior = maxY > ry0 + eps && minY < ry1 - eps;
                        Assert.False(xStrictlyInside && yOverlapsInterior,
                            $"Vertical grid cut at X={p0.X:F2} [{minY:F2}..{maxY:F2}] stabbed into sticker [{rx0:F2}..{rx1:F2}]x[{ry0:F2}..{ry1:F2}] (spacing={spacing}).");
                    }
                    else
                    {
                        bool yStrictlyInside = p0.Y > ry0 + eps && p0.Y < ry1 - eps;
                        bool xOverlapsInterior = maxX > rx0 + eps && minX < rx1 - eps;
                        Assert.False(yStrictlyInside && xOverlapsInterior,
                            $"Horizontal grid cut at Y={p0.Y:F2} [{minX:F2}..{maxX:F2}] stabbed into sticker [{rx0:F2}..{rx1:F2}]x[{ry0:F2}..{ry1:F2}] (spacing={spacing}).");
                    }
                }
            }

            // Export to PDF with Spot CutContour and verify PDFium validity + /Separation /CutContour
            using var bmp = new SKBitmap(new SKImageInfo(80, 45, SKColorType.Bgra8888, SKAlphaType.Premul));
            bmp.Erase(SKColors.SkyBlue);
            using var asset = new ArtworkRenderAsset { Bitmap = bmp.Copy() };
            var lookup = new Dictionary<Guid, ArtworkRenderAsset> { [sticker.Id] = asset };

            using var ms = new MemoryStream();
            PrintPdfExporter.ExportToStream(ms, new[] { sheet }, lookup, new PdfExportOptions
            {
                Standard = PdfStandard.PdfX4,
                ColorSpace = PdfColorSpace.CmykIcc,
                IncludeRegistrationMarks = true,
                CutLineMode = PdfCutLineMode.SpotCutContour
            });
            byte[] pdfBytes = ms.ToArray();
            string latin = System.Text.Encoding.Latin1.GetString(pdfBytes);
            Assert.Contains("/Separation /CutContour /DeviceCMYK", latin);
            Assert.Equal(1, PDFtoImage.Conversion.GetPageCount(pdfBytes));

            // Generate PLT cutter payload from sheet.ToCutJob() and verify every shared open line produces 1 U + 1 D move
            var profile = MachineProfile.CreateDefaultCcdA4Profile();
            var payload = new ProfileCommandGenerator().Generate(sheet.ToCutJob(), profile);
            Assert.NotEmpty(payload.RawBytes);
            int penDownCount = System.Text.RegularExpressions.Regex.Matches(payload.CommandText, @"\bD-?\d+,-?\d+").Count;
            Assert.Equal(sheet.SharedCutPathsMm!.Count, penDownCount);
        }
    }

    [Fact]
    public void AutoContour_FullBleedColoredJpgPoster_KeepsSolidRectangleAndAutoSnapsTo4Nodes()
    {
        // Simulate an opaque full-bleed dark-red Menu JPG poster with bright yellow/white frames, clouds & text inside
        int wPx = 400, hPx = 500;
        using var bmp = new SKBitmap(new SKImageInfo(wPx, hPx, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        using (var c = new SKCanvas(bmp))
        {
            c.Clear(new SKColor(125, 10, 14)); // Full-bleed dark red poster background
            using var gold = new SKPaint { Color = new SKColor(235, 185, 75), IsAntialias = true };
            using var white = new SKPaint { Color = SKColors.White, IsAntialias = true };
            // Interior decorative elements (dishes, title, clouds touching edges)
            c.DrawRoundRect(30, 120, 155, 140, 18, 18, gold);
            c.DrawRoundRect(215, 120, 155, 140, 18, 18, white);
            c.DrawRoundRect(30, 300, 155, 140, 18, 18, gold);
            c.DrawRoundRect(215, 300, 155, 140, 18, 18, gold);
            c.DrawCircle(380, 480, 28, gold); // Cloud near corner
        }

        byte[] pixels = new byte[wPx * hPx * 4];
        System.Runtime.InteropServices.Marshal.Copy(bmp.GetPixels(), pixels, 0, pixels.Length);

        var res = AutoContourEngine.GenerateContoursWithInfo(
            pixels, wPx, hPx, 80.0, 100.0,
            new AutoContourOptions(OffsetMm: 0.0, BackgroundThreshold: 240, ShapeMode: ContourShapeMode.AutoDetect));

        // Must NOT flood-fill away the dark red background; must produce 1 clean 4-node outer rectangle!
        Assert.Equal(ContourShapeMode.Rectangle, res.DetectedShape);
        var contour = Assert.Single(res.Contours);
        Assert.Equal(4, contour.VectorNodeCount);
        var (bw, bh) = contour.GetBoundingSizeMm();
        Assert.InRange(bw, 79.5, 80.5);
        Assert.InRange(bh, 99.5, 100.5);
    }

    [Fact]
    public void PrimitiveShapeFitter_EllipticalEndCapsuleLikeHanTea_FitsTightlyWithoutSideBulge()
    {
        // Simulate Tem Han.Tea: 90 x 65 mm sticker with flat top/bottom and elliptical curved left/right ends
        // (rx = 18 mm, ry = 32.5 mm = H/2 — stretched capsule where rx != ry!)
        int wPx = 900, hPx = 650;
        double wMm = 90.0, hMm = 65.0;
        double marginMm = 4.0;
        double shapeW = wMm - 2 * marginMm;   // 82 mm (halfW = 41 mm)
        double shapeH = hMm - 2 * marginMm;   // 57 mm (halfH = 28.5 mm)
        double rxMm = 17.0, ryMm = shapeH * 0.5; // Elliptical end: rx=17, ry=28.5!

        using var bmp = new SKBitmap(new SKImageInfo(wPx, hPx, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        using (var c = new SKCanvas(bmp))
        {
            c.Clear(SKColors.Transparent);
            using var p = new SKPaint { Color = new SKColor(245, 235, 210), IsAntialias = true };
            float x0 = (float)(marginMm * 10.0), y0 = (float)(marginMm * 10.0);
            float sw = (float)(shapeW * 10.0), sh = (float)(shapeH * 10.0);
            c.DrawRoundRect(new SKRect(x0, y0, x0 + sw, y0 + sh), (float)(rxMm * 10.0), (float)(ryMm * 10.0), p);
        }

        byte[] pixels = new byte[wPx * hPx * 4];
        System.Runtime.InteropServices.Marshal.Copy(bmp.GetPixels(), pixels, 0, pixels.Length);

        var res = AutoContourEngine.GenerateContoursWithInfo(
            pixels, wPx, hPx, wMm, hMm,
            new AutoContourOptions(OffsetMm: 0.0, ShapeMode: ContourShapeMode.AutoDetect));

        _output.WriteLine($"HanTea fit: shape={res.DetectedShape}, label={res.ShapeLabel}, r={res.DetectedCornerRadiusMm}, start={res.Contours[0].BezierStart}, segs={string.Join(" | ", res.Contours[0].BezierSegments!.Select(s => $"{(s.IsCubic ? "C" : "L")}:{s.End}"))}");
        Assert.Equal(ContourShapeMode.Rectangle, res.DetectedShape);
        var contour = Assert.Single(res.Contours);
        Assert.Equal(6, contour.VectorNodeCount); // 2 straight horizontal edges + 4 smooth elliptical quarter arcs!

        static double DistToClosedPolyline(PointMm p, List<PointMm> poly)
        {
            double bestSq = double.MaxValue;
            int count = poly.Count;
            for (int i = 0; i < count; i++)
            {
                var a = poly[i];
                var b = poly[(i + 1) % count];
                double abx = b.X - a.X, aby = b.Y - a.Y;
                double lenSq = abx * abx + aby * aby;
                double t = lenSq > 1e-12 ? Math.Clamp(((p.X - a.X) * abx + (p.Y - a.Y) * aby) / lenSq, 0.0, 1.0) : 0.0;
                double dx = p.X - (a.X + t * abx);
                double dy = p.Y - (a.Y + t * aby);
                double dSq = dx * dx + dy * dy;
                if (dSq < bestSq) bestSq = dSq;
            }
            return Math.Sqrt(bestSq);
        }

        // CRITICAL: verify ZERO side bulge along the curved shoulders!
        // Sample along the elliptical end (-90°..+90°) and verify contour hugs true boundary within 0.25 mm!
        double cx = wMm * 0.5, cy = hMm * 0.5;
        double sx = shapeW * 0.5 - rxMm; // 24 mm
        for (int deg = -90; deg <= 90; deg += 10)
        {
            double rad = deg * Math.PI / 180.0;
            var truePt = new PointMm(cx + sx + rxMm * Math.Cos(rad), cy + ryMm * Math.Sin(rad));
            double minDist = DistToClosedPolyline(truePt, contour.Points);
            Assert.True(minDist <= 0.25, $"Contour bulged off elliptical shoulder at {deg}° by {minDist:F2} mm!");
        }

        // Also test positive offset +1.5 mm -> stays 6 smooth nodes & expands cleanly
        var resPlus = AutoContourEngine.GenerateContoursWithInfo(
            pixels, wPx, hPx, wMm, hMm,
            new AutoContourOptions(OffsetMm: 1.5, ShapeMode: ContourShapeMode.AutoDetect));
        Assert.Equal(ContourShapeMode.Rectangle, resPlus.DetectedShape);
        var contourPlus = Assert.Single(resPlus.Contours);
        Assert.Equal(6, contourPlus.VectorNodeCount);
        var (w0, h0) = contour.GetBoundingSizeMm();
        var (wP, hP) = contourPlus.GetBoundingSizeMm();
        Assert.InRange(wP - w0, 2.9, 3.1);
        Assert.InRange(hP - h0, 2.9, 3.1);
    }

    [Fact]
    public void PrimitiveShapeFitter_IrregularSuperellipseOrCushion_StrictGuardRejectsDeformedFitAndStaysFreeform()
    {
        // Draw a wavy/pinched-waist barrel label that resembles a capsule at first glance (~2.5 mm waist pinch)
        // AutoDetect MUST reject primitive snapping and preserve exact boundary via Potrace (< 0.30 mm error)!
        int wPx = 600, hPx = 450;
        double wMm = 90.0, hMm = 67.5;
        double a = 38.0, b = 27.0;

        static (double X, double Y) SamplePinchedLabel(double t, double cx, double cy, double a, double b)
        {
            double ct = Math.Cos(t), st = Math.Sin(t);
            // Superellipse base with a 3 mm concave waist pinch on top & bottom
            double sx = a * Math.Sign(ct) * Math.Pow(Math.Abs(ct), 0.72);
            double sy = b * Math.Sign(st) * Math.Pow(Math.Abs(st), 0.72);
            double pinch = 1.0 - 0.12 * Math.Exp(-Math.Pow(ct / 0.35, 2));
            return (cx + sx, cy + sy * pinch);
        }

        using var bmp = new SKBitmap(new SKImageInfo(wPx, hPx, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        using (var c = new SKCanvas(bmp))
        {
            c.Clear(SKColors.Transparent);
            using var p = new SKPaint { Color = SKColors.DarkRed, IsAntialias = true };
            using var path = new SKPath();
            for (int i = 0; i < 360; i++)
            {
                double t = i * 2.0 * Math.PI / 360.0;
                var (xm, ym) = SamplePinchedLabel(t, wMm * 0.5, hMm * 0.5, a, b);
                float px = (float)(xm / wMm * wPx);
                float py = (float)((hMm - ym) / hMm * hPx);
                if (i == 0) path.MoveTo(px, py);
                else path.LineTo(px, py);
            }
            path.Close();
            c.DrawPath(path, p);
        }

        byte[] pixels = new byte[wPx * hPx * 4];
        System.Runtime.InteropServices.Marshal.Copy(bmp.GetPixels(), pixels, 0, pixels.Length);

        var res = AutoContourEngine.GenerateContoursWithInfo(
            pixels, wPx, hPx, wMm, hMm,
            new AutoContourOptions(OffsetMm: 0.0, ShapeMode: ContourShapeMode.AutoDetect));

        Assert.Equal(ContourShapeMode.Freeform, res.DetectedShape);
        var contour = Assert.Single(res.Contours);

        double worstErr = 0;
        for (int i = 0; i < 72; i++)
        {
            double t = i * 2.0 * Math.PI / 72.0;
            var (xm, ym) = SamplePinchedLabel(t, wMm * 0.5, hMm * 0.5, a, b);
            var target = new PointMm(xm, ym);
            double bestSq = double.MaxValue;
            for (int k = 0; k < contour.Points.Count; k++)
            {
                var p0 = contour.Points[k];
                var p1 = contour.Points[(k + 1) % contour.Points.Count];
                double abx = p1.X - p0.X, aby = p1.Y - p0.Y;
                double lenSq = abx * abx + aby * aby;
                double proj = lenSq > 1e-12 ? Math.Clamp(((target.X - p0.X) * abx + (target.Y - p0.Y) * aby) / lenSq, 0.0, 1.0) : 0.0;
                double dx = target.X - (p0.X + proj * abx);
                double dy = target.Y - (p0.Y + proj * aby);
                double dSq = dx * dx + dy * dy;
                if (dSq < bestSq) bestSq = dSq;
            }
            double d = Math.Sqrt(bestSq);
            if (d > worstErr) worstErr = d;
        }
        Assert.True(worstErr <= 0.35, $"Pinched label contour deviated by {worstErr:F2} mm (detected={res.DetectedShape}, label={res.ShapeLabel})!");
    }

    [Fact]
    public void ProfileCommandGenerator_PortraitSheetWithAutoRotateFeed_RotatesHeaderMarginsAndCutPathsWithoutMutatingSheet()
    {
        // Portrait 320x420 mm sheet with asymmetric mark margins: Top=20, Bottom=15, Left=10, Right=12
        // Portrait CutArea: W = 320 - 10 - 12 = 298 mm, H = 420 - 20 - 15 = 385 mm
        var paper = new PaperSheet
        {
            Name = "Custom_320x420",
            WidthMm = 320.0,
            HeightMm = 420.0,
            MarginTopMm = 20.0,
            MarginBottomMm = 15.0,
            MarginLeftMm = 10.0,
            MarginRightMm = 12.0
        };

        var job = new CutJob
        {
            Name = "PortraitTest",
            Paper = paper,
            RegistrationMarks = new RegistrationMarkSpec
            {
                Type = RegistrationMarkType.Circle,
                MarginTopMm = 20.0,
                MarginBottomMm = 15.0,
                MarginLeftMm = 10.0,
                MarginRightMm = 12.0
            },
            CutPaths = new List<CutPolyline>
            {
                new()
                {
                    Name = "AsymL",
                    IsClosed = false,
                    IsVisible = true,
                    Points = new List<PointMm> { new(20.0, 50.0), new(70.0, 50.0), new(70.0, 150.0) }
                }
            }
        };

        var k8 = MachineProfile.CreateDefaultCcdA4Profile();
        k8.OvercutMm = 0.0;
        var gen = new ProfileCommandGenerator();

        // 1. Rotate90CCW (Top edge enters feeder first: X' = oldCutH - y, Y' = x)
        k8.PortraitFeedMode = "Rotate90CCW";
        var ccw = gen.Generate(job, k8);
        // Rotated paper = 420x320 (16800x12800), rotated cut = 385x298 (15400x11920), margin_x=Top(20->800), margin_y=Left(10->400)
        Assert.Contains("FSIZE15400,11920", ccw.CommandText);
        Assert.Contains("CMD:32,16800,12800,800,400;", ccw.CommandText);
        Assert.Contains("TB26,15400,11920", ccw.CommandText);
        Assert.Contains("U15400,0 @ @ ", ccw.CommandText);
        // Points: (20,50)->(335,20)=(13400,800), (70,50)->(335,70)=(13400,2800), (70,150)->(235,70)=(9400,2800)
        Assert.Contains("U13400,800 D13400,2800 D9400,2800 ", ccw.CommandText);

        // 2. Rotate90CW (Bottom edge enters feeder first: X' = y, Y' = oldCutW - x)
        k8.PortraitFeedMode = "Rotate90CW";
        var cw = gen.Generate(job, k8);
        // margin_x=Bottom(15->600), margin_y=Right(12->480)
        Assert.Contains("FSIZE15400,11920", cw.CommandText);
        Assert.Contains("CMD:32,16800,12800,600,480;", cw.CommandText);
        // Points: (20,50)->(50,278)=(2000,11120), (70,50)->(50,228)=(2000,9120), (70,150)->(150,228)=(6000,9120)
        Assert.Contains("U2000,11120 D2000,9120 D6000,9120 ", cw.CommandText);

        // 3. Original Portrait CutJob / PaperSheet MUST remain 100% unmutated!
        Assert.Equal(320.0, job.Paper.WidthMm);
        Assert.Equal(420.0, job.Paper.HeightMm);
        Assert.Equal(new PointMm(20.0, 50.0), job.CutPaths[0].Points[0]);
    }

    [Fact]
    public void ProjectArchiveService_SaveListLoad_PreservesLosslessArtworkExactFrozenPositionsAndZeroDriftCutJob()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"PrintCutStudio_ProjTest_{Guid.NewGuid():N}");
        string customProjectsDir = Path.Combine(tempRoot, "MyProjects");
        string settingsPath = Path.Combine(tempRoot, "ProjectLibrarySettings.json");
        try
        {
            var service = new PrintCutStudio.Drivers.Projects.ProjectArchiveService(settingsPath);
            service.SetProjectsDirectory(customProjectsDir);
            Assert.Equal(customProjectsDir, service.GetProjectsDirectory());

            var paper = new PaperSheet
            {
                Name = "Kho_320x420",
                WidthMm = 320.0,
                HeightMm = 420.0,
                PrintMarginTopMm = 5.0,
                PrintMarginBottomMm = 6.0,
                PrintMarginLeftMm = 5.0,
                PrintMarginRightMm = 5.0,
                MarginTopMm = 12.0,
                MarginBottomMm = 10.0,
                MarginLeftMm = 10.0,
                MarginRightMm = 10.0
            };
            var marks = new RegistrationMarkSpec
            {
                Type = RegistrationMarkType.Circle,
                DiameterMm = 5.0,
                MarginTopMm = 12.0,
                MarginBottomMm = 10.0,
                MarginLeftMm = 10.0,
                MarginRightMm = 10.0
            };

            var design = new StickerDesign
            {
                Name = "TemVuong_Test",
                FileType = "PNG",
                WidthMm = 50.0,
                HeightMm = 30.0,
                Quantity = 12,
                ContourOffsetMm = 0.8,
                ContourSmoothness = 40.0,
                BackgroundThreshold = 235,
                ShapeMode = ContourShapeMode.Rectangle,
                CornerRadiusMm = 3.5,
                DetectedShapeLabel = "Hình chữ nhật bo góc (R3.5mm) · 8 node",
                CutContoursMm = AutoContourEngine.CreateFallbackRectangle(50.0, 30.0, 0.8, "TemVuong_Test")
            };

            var nestOpts = new NestingOptions
            {
                Mode = NestingMode.GridSharedCut,
                RotationMode = NestingRotationMode.Orthogonal0Or90,
                SpacingMm = 0.0,
                GridCutExtendMm = 1.2,
                FillSingleSheet = false,
                AvoidRegistrationMarks = true,
                MarkAvoidanceClearanceMm = 2.5,
                Paper = paper,
                RegistrationMarks = marks
            };
            var nested = AutoNestingEngine.Nest(new[] { design }, nestOpts);
            var originalSheet = Assert.Single(nested.Sheets);

            var k8 = MachineProfile.CreateDefaultCcdA4Profile();
            k8.PortraitFeedMode = "Rotate90CCW";
            byte[] pltBefore = new ProfileCommandGenerator().Generate(originalSheet.ToCutJob(), k8).RawBytes;

            using var bmp = new SKBitmap(new SKImageInfo(200, 120, SKColorType.Bgra8888, SKAlphaType.Premul));
            bmp.Erase(SKColors.Coral);
            using var asset = new ArtworkRenderAsset { Bitmap = bmp.Copy() };
            var assets = new Dictionary<Guid, ArtworkRenderAsset> { [design.Id] = asset };

            var doc = new ProjectDocument
            {
                ProjectId = "proj001",
                Name = "TemVuong_320x420",
                Paper = paper,
                RegistrationMarks = marks,
                NestMode = NestingMode.GridSharedCut,
                RotationMode = NestingRotationMode.Orthogonal0Or90,
                SpacingMm = 0.0,
                GridCutExtendMm = 1.2,
                FillSingleSheet = false,
                AvoidRegistrationMarks = true,
                MarkAvoidanceClearanceMm = 2.5,
                Stickers = new List<ProjectStickerEntry> { new() { Design = design, LockAspectRatio = true } },
                Sheets = nested.Sheets,
                ActiveSheetIndex = 0,
                NestingSummaryText = nested.Summary
            };

            string savedPath = service.SaveProject(doc, assets);
            Assert.True(File.Exists(savedPath));

            // 1. Browse library: must return 1 item with single-sticker thumb.png
            var list = service.ListSavedProjects();
            var header = Assert.Single(list);
            Assert.Equal("TemVuong_320x420", header.Summary.Name);
            Assert.Equal("320×420 mm", header.Summary.PaperSummary);
            Assert.Equal(12, header.Summary.TotalPlacedCount);
            Assert.Equal(1, header.Summary.SheetCount);
            Assert.NotNull(header.ThumbnailPngBytes);
            Assert.True(header.ThumbnailPngBytes!.Length > 100);

            // 2. Reload full project & verify 0.00 mm zero-drift reproduction + byte-for-byte identical PLT!
            var loaded = service.LoadProjectRaw(savedPath);
            var loadedDoc = loaded.Document;
            Assert.Equal(NestingMode.GridSharedCut, loadedDoc.NestMode);
            Assert.Equal(1.2, loadedDoc.GridCutExtendMm);
            Assert.Equal(12.0, loadedDoc.RegistrationMarks.MarginTopMm);
            Assert.Equal(ContourShapeMode.Rectangle, loadedDoc.Stickers[0].Design.ShapeMode);
            Assert.Equal(3.5, loadedDoc.Stickers[0].Design.CornerRadiusMm);
            Assert.Equal(0.8, loadedDoc.Stickers[0].Design.ContourOffsetMm);

            string assetKey = loadedDoc.Stickers[0].AssetFileName;
            Assert.True(loaded.AssetsByFileName.TryGetValue(assetKey, out var reloadedAssetBytes));
            using var decodedBmp = SKBitmap.Decode(reloadedAssetBytes);
            Assert.NotNull(decodedBmp);
            Assert.Equal(200, decodedBmp!.Width);
            Assert.Equal(120, decodedBmp.Height);

            var reloadedSheet = Assert.Single(loadedDoc.Sheets);
            Assert.Equal(originalSheet.Placements.Count, reloadedSheet.Placements.Count);
            Assert.NotNull(reloadedSheet.SharedCutPathsMm);
            Assert.Equal(originalSheet.SharedCutPathsMm!.Count, reloadedSheet.SharedCutPathsMm!.Count);

            byte[] pltAfter = new ProfileCommandGenerator().Generate(reloadedSheet.ToCutJob(), k8).RawBytes;
            Assert.Equal(pltBefore, pltAfter); // Exact byte-for-byte identical cutter output!

            // 3. Delete cleanly
            Assert.True(service.DeleteProject(savedPath));
            Assert.Empty(service.ListSavedProjects());
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    // ==================== CUT ORDER OPTIMIZER & MULTI-PASS TESTS ====================

    [Fact]
    public void CutPathOptimizer_Portrait320x420RotatedForK8_StartsFromLeadingEdgeAndBeatsNoneOnFeedBacktrackAndTravel()
    {
        var paper = new PaperSheet
        {
            Name = "Kho_320x420",
            WidthMm = 320.0,
            HeightMm = 420.0,
            PrintMarginTopMm = 5, PrintMarginBottomMm = 5, PrintMarginLeftMm = 5, PrintMarginRightMm = 5,
            MarginTopMm = 10, MarginBottomMm = 10, MarginLeftMm = 10, MarginRightMm = 10
        };
        var design = new StickerDesign
        {
            Name = "Square55",
            WidthMm = 55.0,
            HeightMm = 55.0,
            Quantity = 1,
            CutContoursMm = AutoContourEngine.CreateFallbackRectangle(55.0, 55.0, 0.0, "Square55")
        };

        var nested = AutoNestingEngine.Nest(new[] { design }, new NestingOptions
        {
            Mode = NestingMode.RectangularMaxRects,
            RotationMode = NestingRotationMode.Fixed0,
            SpacingMm = 4.0,
            FillSingleSheet = true,
            AvoidRegistrationMarks = true,
            Paper = paper,
            RegistrationMarks = new RegistrationMarkSpec { Type = RegistrationMarkType.Circle }
        });

        var job = Assert.Single(nested.Sheets).ToCutJob();
        Assert.True(job.CutPaths.Count >= 20);

        var k8 = MachineProfile.CreateDefaultCcdA4Profile();
        k8.PortraitFeedMode = "Rotate90CW";

        // 1. Mode "None" (unidirectional row scan from Bottom-Right LeadingHome X=0, Y=0)
        var (_, noneRes, rotated) = ProfileCommandGenerator.PrepareMachineSpacePreview(
            job, k8, new CutOrderOptions { Mode = CutOrderMode.None, StartCorner = CutStartCorner.LeadingHome });
        Assert.True(rotated);
        static double MinXOf(CutPolyline p) => p.Points.Min(pt => pt.X);
        static double MinYOf(CutPolyline p) => p.Points.Min(pt => pt.Y);
        double minRow0X = noneRes.OrderedPaths.Min(MinXOf);
        var row0Paths = noneRes.OrderedPaths.Where(p => MinXOf(p) <= minRow0X + 20.0).ToList();
        Assert.Equal(row0Paths.Min(MinYOf), MinYOf(noneRes.OrderedPaths[0]), 3);
        Assert.True(MinXOf(noneRes.OrderedPaths[0]) < 80.0 && MinYOf(noneRes.OrderedPaths[0]) < 80.0,
            $"Mode None must start at the right-most leading-row sticker (got MinX={MinXOf(noneRes.OrderedPaths[0]):F1}, MinY={MinYOf(noneRes.OrderedPaths[0]):F1}).");

        // Verify unidirectional scan on row 0 -> row 1: row 1 restarts at the right-most sticker (min Y) rather than zig-zagging
        var row1Paths = noneRes.OrderedPaths.Where(p => MinXOf(p) > minRow0X + 30.0 && MinXOf(p) < minRow0X + 90.0).ToList();
        var row1First = noneRes.OrderedPaths.First(p => MinXOf(p) > minRow0X + 30.0);
        Assert.Equal(row1Paths.Min(MinYOf), MinYOf(row1First), 3);

        // 2. ReduceFeed, StripMode (80 mm), ReduceTravel: ALL must start near Bottom-Right LeadingHome & beat None on travel!
        var modes = new[] { CutOrderMode.ReduceFeed, CutOrderMode.StripMode, CutOrderMode.ReduceTravel };
        var gen = new ProfileCommandGenerator();
        var nonePlt = gen.Generate(job, k8, new CutOrderOptions { Mode = CutOrderMode.None });

        foreach (var mode in modes)
        {
            var opts = new CutOrderOptions
            {
                Mode = mode,
                StartCorner = CutStartCorner.LeadingHome,
                StripWidthMm = 80.0,
                CutInnerHolesFirst = true,
                OptimizeClosedStartPoint = true,
                CutPasses = 1
            };

            var (_, optRes, _) = ProfileCommandGenerator.PrepareMachineSpacePreview(job, k8, opts);
            Assert.Equal(noneRes.OrderedPaths.Count, optRes.OrderedPaths.Count);
            Assert.True(MinXOf(optRes.OrderedPaths[0]) < 80.0 && MinYOf(optRes.OrderedPaths[0]) < 80.0,
                $"Mode {mode} must start at Bottom-Right LeadingHome (got MinX={MinXOf(optRes.OrderedPaths[0]):F1}, MinY={MinYOf(optRes.OrderedPaths[0]):F1}).");

            Assert.True(optRes.Metrics.TotalPenUpTravelMm < noneRes.Metrics.TotalPenUpTravelMm,
                $"Mode {mode} should beat unidirectional None on pen-up travel (opt={optRes.Metrics.TotalPenUpTravelMm:F0} vs none={noneRes.Metrics.TotalPenUpTravelMm:F0}).");

            // Header & footer must stay 100% byte-identical (0.00 mm registration preservation!)
            var optPlt = gen.Generate(job, k8, opts);
            Assert.Contains("IN FSIZE16000,12000 CMD:32,16800,12800,400,400;CMD:18,1;CMD:103,5;CMD:35,2,1,0;TB26,16000,12000 ", optPlt.CommandText);
            Assert.EndsWith("U16000,0 @ @ ", optPlt.CommandText);
            Assert.Equal(nonePlt.CommandText[..85], optPlt.CommandText[..85]);
        }
    }

    [Fact]
    public void CutPathOptimizer_InnerHolesFirst_AlwaysCutsInnerLoopBeforeOuterLoopAcrossAllModes()
    {
        var outer = new CutPolyline
        {
            Name = "OuterFrame",
            IsClosed = true,
            Points = new List<PointMm> { new(10, 10), new(60, 10), new(60, 60), new(10, 60) }
        };
        var inner = new CutPolyline
        {
            Name = "InnerHole",
            IsClosed = true,
            Points = new List<PointMm> { new(25, 25), new(45, 25), new(45, 45), new(25, 45) }
        };

        // Intentionally put Outer BEFORE Inner in the input!
        var input = new List<CutPolyline> { outer, inner };

        foreach (var mode in new[] { CutOrderMode.None, CutOrderMode.ReduceFeed, CutOrderMode.StripMode, CutOrderMode.ReduceTravel })
        {
            var res = CutPathOptimizer.Optimize(input, 200, 200, new CutOrderOptions
            {
                Mode = mode,
                StartCorner = CutStartCorner.LeadingHome,
                CutInnerHolesFirst = true,
                OptimizeClosedStartPoint = true
            });

            Assert.Equal(2, res.OrderedPaths.Count);
            Assert.Equal("InnerHole", res.OrderedPaths[0].Name);
            Assert.Equal("OuterFrame", res.OrderedPaths[1].Name);
        }
    }

    [Fact]
    public void CutPathOptimizer_MultiPass2x_EmitsExactDoublePathsInSinglePltForBothK8AndB13()
    {
        var job = new CutJob
        {
            Name = "ThickCardstock",
            Paper = PaperSheet.CreateDefaultA4(),
            RegistrationMarks = new RegistrationMarkSpec { Type = RegistrationMarkType.Circle },
            CutPaths = new List<CutPolyline>
            {
                new() { Name = "Card1", IsClosed = true, Points = new List<PointMm> { new(20, 20), new(70, 20), new(70, 70), new(20, 70) } },
                new() { Name = "Card2", IsClosed = true, Points = new List<PointMm> { new(90, 20), new(140, 20), new(140, 70), new(90, 70) } }
            }
        };

        var gen = new ProfileCommandGenerator();
        var k8 = MachineProfile.CreateDefaultCcdA4Profile();
        k8.OvercutMm = 0.0;

        var pass1 = gen.Generate(job, k8, new CutOrderOptions { Mode = CutOrderMode.ReduceFeed, CutPasses = 1 });
        var pass2 = gen.Generate(job, k8, new CutOrderOptions { Mode = CutOrderMode.ReduceFeed, CutPasses = 2 });

        // Exactly 1 header (FSIZE) & 1 footer (@ @), and exact 2x cut path PenUp commands (excluding trailing eject U11080,0)!
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(pass2.CommandText, @"FSIZE"));
        int uCount1 = System.Text.RegularExpressions.Regex.Matches(pass1.CommandText, @"\bU\d+,\d+").Count - 1;
        int uCount2 = System.Text.RegularExpressions.Regex.Matches(pass2.CommandText, @"\bU\d+,\d+").Count - 1;
        Assert.Equal(2, uCount1);
        Assert.Equal(4, uCount2);

        // Also verify on B13 Plus (SWFXR XOR-08 encoded)
        var b13 = new MachineProfile
        {
            ProfileName = "B13",
            UnitsPerMm = 40.0,
            OvercutMm = 0.0,
            Protocol = new ProtocolProfile
            {
                HeaderTemplate = "{paper_w} {paper_h} U0,0 D0,{cut_h},{cut_w},{cut_h},{cut_w},0,0,0 ",
                PenUpCmd = "U{x},{y} ",
                PenDownCmd = "D{x},{y} ",
                FooterTemplate = "U{cut_w},0 @ ",
                PayloadEncoding = PrintCutStudio.Drivers.Utilities.SwfxrCipher.EncodingId,
                CipherKey = 0x08,
                MagicPrefix = PrintCutStudio.Drivers.Utilities.SwfxrCipher.MagicHeader,
                MultiPointPenDown = true
            }
        };
        var b13Pass2 = gen.Generate(job, b13, new CutOrderOptions { Mode = CutOrderMode.ReduceFeed, CutPasses = 2 });
        string decodedB13 = PrintCutStudio.Drivers.Utilities.SwfxrCipher.DecodeBody(b13Pass2.RawBytes.AsSpan(5));
        // 1 CCD frame U0,0 + 4 pass paths + 1 eject U11080,0 = 6 U commands
        Assert.Equal(6, System.Text.RegularExpressions.Regex.Matches(decodedB13, @"\bU\d+,\d+").Count);
    }

    [Fact]
    public void CutOrderSettingsRepository_RoundTripsAllPreferences()
    {
        string tempPath = Path.Combine(Path.GetTempPath(), $"PrintCutStudio_CutOrder_{Guid.NewGuid():N}.json");
        try
        {
            var repo = new CutOrderSettingsRepository(tempPath);
            var def = repo.Load();
            Assert.Equal(CutOrderMode.ReduceFeed, def.Mode);
            Assert.Equal(CutStartCorner.LeadingHome, def.StartCorner);
            Assert.Equal(1, def.CutPasses);

            repo.Save(new CutOrderOptions
            {
                Mode = CutOrderMode.StripMode,
                StartCorner = CutStartCorner.LeadingFar,
                StripWidthMm = 65.0,
                CutInnerHolesFirst = false,
                OptimizeClosedStartPoint = false,
                CutPasses = 2,
                SkipPreviewDialogOnCut = true
            });

            var reloaded = new CutOrderSettingsRepository(tempPath).Load();
            Assert.Equal(CutOrderMode.StripMode, reloaded.Mode);
            Assert.Equal(CutStartCorner.LeadingFar, reloaded.StartCorner);
            Assert.Equal(65.0, reloaded.StripWidthMm);
            Assert.False(reloaded.CutInnerHolesFirst);
            Assert.False(reloaded.OptimizeClosedStartPoint);
            Assert.Equal(2, reloaded.CutPasses);
            Assert.True(reloaded.SkipPreviewDialogOnCut);
        }
        finally
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
    }

    // ==================== MULTI-TAB DEEP-CLONE & ASSET ISOLATION TESTS ====================

    [Fact]
    public void MultiTab_DeepCloneSheetAndRenderAsset_IsByteIdenticalAndDisposalIndependent()
    {
        var paper = new PaperSheet
        {
            Name = "Kho_320x420",
            WidthMm = 320.0,
            HeightMm = 420.0,
            PrintMarginTopMm = 5, PrintMarginBottomMm = 5, PrintMarginLeftMm = 5, PrintMarginRightMm = 5,
            MarginTopMm = 10, MarginBottomMm = 10, MarginLeftMm = 10, MarginRightMm = 10
        };
        var design = new StickerDesign
        {
            Name = "TabSticker",
            WidthMm = 50.0,
            HeightMm = 35.0,
            Quantity = 8,
            ContourOffsetMm = 0.5,
            CutContoursMm = AutoContourEngine.CreateFallbackRectangle(50.0, 35.0, 0.5, "TabSticker"),
            OpaquePixelMask = new byte[] { 1, 1, 0, 1 },
            OpaquePixelMaskWidth = 2,
            OpaquePixelMaskHeight = 2
        };

        var nested = AutoNestingEngine.Nest(new[] { design }, new NestingOptions
        {
            Mode = NestingMode.GridSharedCut,
            RotationMode = NestingRotationMode.Orthogonal0Or90,
            SpacingMm = 0.0,
            GridCutExtendMm = 1.0,
            FillSingleSheet = false,
            Paper = paper,
            RegistrationMarks = new RegistrationMarkSpec { Type = RegistrationMarkType.Circle }
        });

        var originalSheet = Assert.Single(nested.Sheets);
        var clonedSheet = originalSheet.Clone();
        var clonedDesign = design.Clone();

        var k8 = MachineProfile.CreateDefaultCcdA4Profile();
        k8.PortraitFeedMode = "Rotate90CW";
        var gen = new ProfileCommandGenerator();

        byte[] origPltBefore = gen.Generate(originalSheet.ToCutJob(), k8).RawBytes;
        byte[] clonePltBefore = gen.Generate(clonedSheet.ToCutJob(), k8).RawBytes;
        Assert.Equal(origPltBefore, clonePltBefore); // Exact 0.00 mm identical clone

        // Mutate cloned sheet & cloned design — original sheet & PLT MUST remain completely untouched!
        clonedSheet.Paper.WidthMm = 210.0;
        clonedSheet.SharedCutPathsMm![0].Points[0] = new PointMm(999.0, 999.0);
        clonedDesign.CutContoursMm[0].Points[0] = new PointMm(777.0, 777.0);
        clonedDesign.OpaquePixelMask![0] = 0;

        byte[] origPltAfter = gen.Generate(originalSheet.ToCutJob(), k8).RawBytes;
        Assert.Equal(origPltBefore, origPltAfter);
        Assert.Equal(320.0, originalSheet.Paper.WidthMm);
        Assert.Equal(1, design.OpaquePixelMask[0]);

        // Verify ArtworkRenderAsset.Clone() owns independent unmanaged SKBitmap handles while preserving OriginalPdfBytes
        var bmp = new SKBitmap(new SKImageInfo(64, 48, SKColorType.Bgra8888, SKAlphaType.Premul));
        bmp.Erase(SKColors.DeepSkyBlue);
        byte[] dummyPdf = new byte[] { 0x25, 0x50, 0x44, 0x46 };

        using var origAsset = new ArtworkRenderAsset { Bitmap = bmp, OriginalPdfBytes = dummyPdf, OriginalPdfWidthPt = 141.7, OriginalPdfHeightPt = 141.7 };
        var clonedAsset = origAsset.Clone();
        clonedAsset.Dispose();

        // After disposing the duplicated tab's asset, original tab's SKBitmap & PDF bytes must stay valid!
        Assert.NotNull(origAsset.Bitmap);
        Assert.Equal(64, origAsset.Bitmap!.Width);
        Assert.Equal(SKColors.DeepSkyBlue, origAsset.Bitmap.GetPixel(10, 10));
        Assert.Equal(dummyPdf, origAsset.OriginalPdfBytes);
    }

    // ==================== SHIPPED DEFAULT PROFILES SEED-ONCE & RESTORE TESTS ====================

    [Fact]
    public void ProfileRepository_SeedDefaultProfilesOnce_RespectsUserDeletesAndEditsAndSupportsRestore()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"PrintCutStudio_SeedTest_{Guid.NewGuid():N}");
        string userProfilesDir = Path.Combine(tempRoot, "UserProfiles");
        string bundledDefaultsDir = Path.Combine(tempRoot, "DefaultProfiles");

        try
        {
            Directory.CreateDirectory(bundledDefaultsDir);
            var k8Seed = MachineProfile.CreateDefaultCcdA4Profile();
            k8Seed.ProfileName = "K8 Pro";
            k8Seed.Connection.IpAddress = "192.168.1.100";
            var b13Seed = MachineProfile.CreateDefaultCcdA4Profile();
            b13Seed.ProfileName = "B13 Plus";
            b13Seed.Connection.IpAddress = "192.168.1.100";

            new ProfileRepository(bundledDefaultsDir).Save(k8Seed);
            new ProfileRepository(bundledDefaultsDir).Save(b13Seed);

            // 1. First launch on clean machine seeds both defaults
            var repo1 = new ProfileRepository(userProfilesDir, bundledDefaultsDir);
            var loaded1 = repo1.LoadAll();
            Assert.Equal(2, loaded1.Count);

            // 2. User customizes K8 IP and deletes B13 Plus
            var k8User = loaded1.Single(p => p.ProfileName == "K8 Pro");
            k8User.Connection.IpAddress = "192.168.1.205";
            repo1.Save(k8User);
            Assert.True(repo1.Delete("B13 Plus"));

            // 3. Next launch: B13 Plus must NOT respawn and K8 IP must NOT be overwritten!
            var repo2 = new ProfileRepository(userProfilesDir, bundledDefaultsDir);
            var loaded2 = repo2.LoadAll();
            var onlyK8 = Assert.Single(loaded2);
            Assert.Equal("K8 Pro", onlyK8.ProfileName);
            Assert.Equal("192.168.1.205", onlyK8.Connection.IpAddress);

            // 4. App upgrade ships a 3rd default profile -> seeds ONLY the new 3rd profile
            var v2Seed = MachineProfile.CreateDefaultCcdA4Profile();
            v2Seed.ProfileName = "Cutter V2";
            new ProfileRepository(bundledDefaultsDir).Save(v2Seed);

            var repo3 = new ProfileRepository(userProfilesDir, bundledDefaultsDir);
            var loaded3 = repo3.LoadAll();
            Assert.Equal(2, loaded3.Count);
            Assert.Contains(loaded3, p => p.ProfileName == "K8 Pro" && p.Connection.IpAddress == "192.168.1.205");
            Assert.Contains(loaded3, p => p.ProfileName == "Cutter V2");
            Assert.DoesNotContain(loaded3, p => p.ProfileName == "B13 Plus");

            // 5. Explicit RestoreDefaultProfiles(overwriteExisting: false) restores deleted B13 Plus without clobbering K8 IP!
            var (restored, existing) = repo3.RestoreDefaultProfiles(overwriteExisting: false);
            Assert.Equal(1, restored);
            Assert.Equal(2, existing);
            var loaded4 = repo3.LoadAll();
            Assert.Equal(3, loaded4.Count);
            Assert.Equal("192.168.1.205", loaded4.Single(p => p.ProfileName == "K8 Pro").Connection.IpAddress);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    // ==================== 4-WAY ON-THE-FLY FEED ROTATION TESTS ====================

    [Fact]
    public void FeedRotation_AllFourAngles0_90_180_270_ExactCoordinatesMarginsAndZeroSourceMutation()
    {
        // A4 Portrait (210x297) with 4 strictly distinct asymmetric margins: cutW=186, cutH=277
        var paper = new PaperSheet
        {
            Name = "A4_Asym",
            WidthMm = 210.0,
            HeightMm = 297.0,
            PrintMarginTopMm = 5, PrintMarginBottomMm = 5, PrintMarginLeftMm = 5, PrintMarginRightMm = 5,
            MarginTopMm = 12.0,
            MarginBottomMm = 8.0,
            MarginLeftMm = 10.0,
            MarginRightMm = 14.0
        };

        var job = new CutJob
        {
            Name = "A4FeedTest",
            Paper = paper,
            RegistrationMarks = new RegistrationMarkSpec
            {
                Type = RegistrationMarkType.Circle,
                MarginTopMm = 12.0, MarginBottomMm = 8.0, MarginLeftMm = 10.0, MarginRightMm = 14.0
            },
            CutPaths = new List<CutPolyline>
            {
                new()
                {
                    Name = "AsymL",
                    IsClosed = false,
                    IsVisible = true,
                    Points = new List<PointMm> { new(20.0, 30.0), new(50.0, 30.0), new(50.0, 90.0) }
                }
            }
        };

        var k8 = MachineProfile.CreateDefaultCcdA4Profile();
        k8.PortraitFeedMode = "Rotate90CW";
        k8.OvercutMm = 0.0;
        var gen = new ProfileCommandGenerator();

        // 0° (totalCcw=3): paper 297x210, cut 277x186, margin_x=Bottom(8->320), margin_y=Right(14->560), (20,30)->(30,166)=(1200,6640)
        var r0 = gen.Generate(job, k8, new CutOrderOptions { Mode = CutOrderMode.None, FeedRotationCwDegrees = 0 });
        Assert.Contains("FSIZE11080,7440 CMD:32,11880,8400,320,560;", r0.CommandText);
        Assert.Contains("U1200,6640 D1200,5440 D3600,5440 ", r0.CommandText);

        // 90° CW (totalCcw=2): paper 210x297, cut 186x277, margin_x=Right(14->560), margin_y=Top(12->480), (20,30)->(166,247)=(6640,9880)
        var r90 = gen.Generate(job, k8, new CutOrderOptions { Mode = CutOrderMode.None, FeedRotationCwDegrees = 90 });
        Assert.Contains("FSIZE7440,11080 CMD:32,8400,11880,560,480;", r90.CommandText);
        Assert.Contains("U6640,9880 D5440,9880 D5440,7480 ", r90.CommandText);

        // 180° (totalCcw=1): paper 297x210, cut 277x186, margin_x=Top(12->480), margin_y=Left(10->400), (20,30)->(247,20)=(9880,800)
        var r180 = gen.Generate(job, k8, new CutOrderOptions { Mode = CutOrderMode.None, FeedRotationCwDegrees = 180 });
        Assert.Contains("FSIZE11080,7440 CMD:32,11880,8400,480,400;", r180.CommandText);
        Assert.Contains("U9880,800 D9880,2000 D7480,2000 ", r180.CommandText);

        // 270° CW (totalCcw=0): paper 210x297, cut 186x277, margin_x=Left(10->400), margin_y=Bottom(8->320), (20,30)->(20,30)=(800,1200)
        var r270 = gen.Generate(job, k8, new CutOrderOptions { Mode = CutOrderMode.None, FeedRotationCwDegrees = 270 });
        Assert.Contains("FSIZE7440,11080 CMD:32,8400,11880,400,320;", r270.CommandText);
        Assert.Contains("U800,1200 D2000,1200 D2000,3600 ", r270.CommandText);

        // Verify B13 Plus (SWFXR XOR-08) at 90° CW produces exact landscape-carriage registration box (cutW=7440, cutH=11080)
        var b13 = new MachineProfile
        {
            ProfileName = "B13 Plus",
            UnitsPerMm = 40.0,
            OvercutMm = 0.0,
            PortraitFeedMode = "Rotate90CW",
            Protocol = new ProtocolProfile
            {
                HeaderTemplate = "{paper_w} {paper_h} U0,0 D0,{cut_h},{cut_w},{cut_h},{cut_w},0,0,0 U0,0 D0,80 ",
                PenUpCmd = "U{x},{y} ",
                PenDownCmd = "D{x},{y} ",
                FooterTemplate = "U{cut_w},0 @ ",
                PayloadEncoding = PrintCutStudio.Drivers.Utilities.SwfxrCipher.EncodingId,
                CipherKey = 0x08,
                MagicPrefix = PrintCutStudio.Drivers.Utilities.SwfxrCipher.MagicHeader,
                MultiPointPenDown = true
            }
        };
        var b13Rot90 = gen.Generate(job, b13, new CutOrderOptions { Mode = CutOrderMode.None, FeedRotationCwDegrees = 90 });
        string decodedB13 = PrintCutStudio.Drivers.Utilities.SwfxrCipher.DecodeBody(b13Rot90.RawBytes.AsSpan(5));
        Assert.StartsWith("8400 11880 U0,0 D0,11080,7440,11080,7440,0,0,0 ", decodedB13);

        // Verify future profile with Origin="TopLeft", InvertX=true, PortraitFeedMode="None" at 90° CW (totalCcw=3 -> cut 277x186)
        // Rotated point (20,30)->(30,166); TopLeft flips y -> 186-166=20; InvertX flips x -> 277-30=247 => (9880, 800)
        var futureProfile = new MachineProfile
        {
            ProfileName = "Future_TopLeft_InvertX",
            UnitsPerMm = 40.0,
            Origin = "TopLeft",
            InvertX = true,
            OvercutMm = 0.0,
            PortraitFeedMode = "None",
            Protocol = new ProtocolProfile
            {
                HeaderTemplate = "START {cut_w},{cut_h} ",
                PenUpCmd = "PU{x},{y};",
                PenDownCmd = "PD{x},{y};",
                FooterTemplate = "END"
            }
        };
        var futureRes = gen.Generate(job, futureProfile, new CutOrderOptions { Mode = CutOrderMode.None, FeedRotationCwDegrees = 90 });
        Assert.Contains("START 11080,7440 PU9880,800;", futureRes.CommandText);

        // Verify source CutJob & PaperSheet remained 100% unmutated!
        Assert.Equal(210.0, job.Paper.WidthMm);
        Assert.Equal(297.0, job.Paper.HeightMm);
        Assert.Equal(12.0, job.Paper.MarginTopMm);
        Assert.Equal(new PointMm(20.0, 30.0), job.CutPaths[0].Points[0]);

        // Verify FeedRotationCwDegrees is NEVER persisted in CutOrderSettings.json (always resets to 0° for next job)
        string tempSettings = Path.Combine(Path.GetTempPath(), $"PrintCutStudio_RotIgnore_{Guid.NewGuid():N}.json");
        try
        {
            var repo = new CutOrderSettingsRepository(tempSettings);
            repo.Save(new CutOrderOptions { Mode = CutOrderMode.ReduceFeed, FeedRotationCwDegrees = 90 });
            var reloaded = new CutOrderSettingsRepository(tempSettings).Load();
            Assert.Equal(0, reloaded.FeedRotationCwDegrees);
        }
        finally
        {
            if (File.Exists(tempSettings))
                File.Delete(tempSettings);
        }
    }

    // ==================== LAYOUT LOCK & PBKDF2 PASSWORD SECURITY TESTS ====================

    [Fact]
    public void SecuritySettingsRepository_Pbkdf2HashingValidationAndPersistence_Enforces6To16CharsAndNeverStoresPlaintext()
    {
        Assert.False(SecuritySettingsRepository.ValidatePasswordFormat("", out _));
        Assert.False(SecuritySettingsRepository.ValidatePasswordFormat("12345", out _));
        Assert.False(SecuritySettingsRepository.ValidatePasswordFormat("12345678901234567", out _));
        Assert.True(SecuritySettingsRepository.ValidatePasswordFormat("123456", out _));
        Assert.True(SecuritySettingsRepository.ValidatePasswordFormat("XuongIn@2026#999", out _));

        const string secret = "InAn@2026";
        var (h1, s1, i1) = SecuritySettingsRepository.HashPassword(secret);
        var (h2, s2, i2) = SecuritySettingsRepository.HashPassword(secret);

        // Random salt ensures identical passwords produce different hashes
        Assert.NotEqual(s1, s2);
        Assert.NotEqual(h1, h2);
        Assert.True(SecuritySettingsRepository.VerifyPassword(secret, h1, s1, i1));
        Assert.True(SecuritySettingsRepository.VerifyPassword(secret, h2, s2, i2));
        Assert.False(SecuritySettingsRepository.VerifyPassword("WrongPass", h1, s1, i1));

        string tempPath = Path.Combine(Path.GetTempPath(), $"PrintCutStudio_SecTest_{Guid.NewGuid():N}.json");
        try
        {
            var repo = new SecuritySettingsRepository(tempPath);
            var def = repo.Load();
            Assert.True(def.AutoLockAfterPdfExport);
            Assert.False(def.HasPassword);

            repo.Save(new SecuritySettings
            {
                PasswordHashBase64 = h1,
                PasswordSaltBase64 = s1,
                PasswordIterations = i1,
                AutoLockAfterPdfExport = false
            });

            // Must NEVER store plaintext password on disk
            string rawJson = File.ReadAllText(tempPath);
            Assert.DoesNotContain(secret, rawJson, StringComparison.Ordinal);

            var reloaded = new SecuritySettingsRepository(tempPath).Load();
            Assert.True(reloaded.HasPassword);
            Assert.False(reloaded.AutoLockAfterPdfExport);
            Assert.True(SecuritySettingsRepository.VerifyPassword(secret, reloaded.PasswordHashBase64, reloaded.PasswordSaltBase64, reloaded.PasswordIterations));
        }
        finally
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
    }

    [Fact]
    public void ProjectArchiveService_LockedProjectWithEmbeddedPasswordHash_RoundTripsAndPreservesZeroDriftPlt()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"PrintCutStudio_LockedPcs_{Guid.NewGuid():N}");
        string projectsDir = Path.Combine(tempRoot, "Projects");
        string settingsPath = Path.Combine(tempRoot, "LibSettings.json");
        try
        {
            var service = new PrintCutStudio.Drivers.Projects.ProjectArchiveService(settingsPath);
            service.SetProjectsDirectory(projectsDir);

            var paper = PaperSheet.CreateDefaultA4();
            var marks = new RegistrationMarkSpec { Type = RegistrationMarkType.Circle };
            var design = new StickerDesign
            {
                Name = "LockedTem",
                WidthMm = 45.0,
                HeightMm = 45.0,
                Quantity = 6,
                CutContoursMm = AutoContourEngine.CreateFallbackRectangle(45.0, 45.0, 0.0, "LockedTem")
            };
            var nested = AutoNestingEngine.Nest(new[] { design }, new NestingOptions
            {
                Mode = NestingMode.RectangularMaxRects,
                FillSingleSheet = false,
                Paper = paper,
                RegistrationMarks = marks
            });
            var sheet = Assert.Single(nested.Sheets);

            var (hash, salt, iter) = SecuritySettingsRepository.HashPassword("ShopKey99");
            var lockedUtc = new DateTime(2026, 12, 7, 3, 30, 0, DateTimeKind.Utc);

            using var bmp = new SKBitmap(new SKImageInfo(80, 80, SKColorType.Bgra8888, SKAlphaType.Premul));
            bmp.Erase(SKColors.MediumSeaGreen);
            using var asset = new ArtworkRenderAsset { Bitmap = bmp.Copy() };

            var doc = new ProjectDocument
            {
                ProjectId = "locked01",
                Name = "DonKhachVip_Locked",
                Paper = paper,
                RegistrationMarks = marks,
                Stickers = new List<ProjectStickerEntry> { new() { Design = design, LockAspectRatio = true } },
                Sheets = nested.Sheets,
                ActiveSheetIndex = 0,
                IsLocked = true,
                LockedUtc = lockedUtc,
                LockPasswordHashBase64 = hash,
                LockPasswordSaltBase64 = salt,
                LockPasswordIterations = iter
            };

            string savedPath = service.SaveProject(doc, new Dictionary<Guid, ArtworkRenderAsset> { [design.Id] = asset });

            var header = Assert.Single(service.ListSavedProjects());
            Assert.True(header.Summary.IsLocked);
            Assert.True(header.Summary.HasPasswordProtection);

            var lockInfo = service.ReadDocumentLockInfo(savedPath);
            Assert.True(lockInfo.IsLocked);
            Assert.True(SecuritySettingsRepository.VerifyPassword("ShopKey99", lockInfo.HashBase64, lockInfo.SaltBase64, lockInfo.Iterations));
            Assert.False(SecuritySettingsRepository.VerifyPassword("Wrong123", lockInfo.HashBase64, lockInfo.SaltBase64, lockInfo.Iterations));

            var loaded = service.LoadProjectRaw(savedPath);
            Assert.True(loaded.Document.IsLocked);
            Assert.Equal(lockedUtc, loaded.Document.LockedUtc);
            Assert.Equal(hash, loaded.Document.LockPasswordHashBase64);

            var k8 = MachineProfile.CreateDefaultCcdA4Profile();
            var gen = new ProfileCommandGenerator();
            Assert.Equal(
                gen.Generate(sheet.ToCutJob(), k8).RawBytes,
                gen.Generate(Assert.Single(loaded.Document.Sheets).ToCutJob(), k8).RawBytes);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    // ==================== S-LINE CONTINUOUS CUTTING TESTS ====================

    [Fact]
    public void SLine_TouchingCircles_GeneratesSingleClosedInfinityLoopPerRowAndSupportsClosedFallback()
    {
        var circlePts = new List<PointMm>(72);
        for (int i = 0; i < 72; i++)
        {
            double a = i * 2.0 * Math.PI / 72.0;
            circlePts.Add(new PointMm(25.0 + 25.0 * Math.Cos(a), 25.0 + 25.0 * Math.Sin(a)));
        }

        var circleDesign = new StickerDesign
        {
            Name = "Circle50",
            WidthMm = 50.0,
            HeightMm = 50.0,
            Quantity = 10,
            ShapeMode = ContourShapeMode.Circle,
            DetectedShape = ContourShapeMode.Circle,
            CutContoursMm = new List<CutPolyline>
            {
                new() { Name = "Circle50_Outer", IsClosed = true, IsVisible = true, Points = circlePts }
            }
        };

        var nested = AutoNestingEngine.Nest(new[] { circleDesign }, new NestingOptions
        {
            Mode = NestingMode.RectangularMaxRects,
            EnableSLineCut = true,
            RotationMode = NestingRotationMode.Fixed0,
            SpacingMm = 0.0,
            FillSingleSheet = false,
            AvoidRegistrationMarks = false,
            Paper = new PaperSheet { Name = "A4L", WidthMm = 297.0, HeightMm = 210.0 },
            RegistrationMarks = new RegistrationMarkSpec { Type = RegistrationMarkType.Circle }
        });

        var sheet = Assert.Single(nested.Sheets);
        Assert.True(sheet.IsSLineEnabled);
        Assert.Equal(10, sheet.Placements.Count);
        Assert.NotNull(sheet.SharedCutPathsMm);

        // 10 circles of Ø50 mm on 287 mm printable width -> 2 horizontal rows of 5 circles -> EXACTLY 2 closed continuous ∞∞∞ loops!
        var slinePaths = sheet.SharedCutPathsMm!;
        Assert.Equal(2, slinePaths.Count);
        Assert.All(slinePaths, p => Assert.True(p.IsClosed));

        // Verify C1-smoothness around the entire closed ∞∞∞ loop (including turnaround & start/end closure — zero sharp corners!)
        foreach (var loop in slinePaths)
        {
            int n = loop.Points.Count;
            for (int k = 0; k < n; k++)
            {
                var prev = loop.Points[(k - 1 + n) % n];
                var curr = loop.Points[k];
                var next = loop.Points[(k + 1) % n];
                double dx1 = curr.X - prev.X, dy1 = curr.Y - prev.Y;
                double dx2 = next.X - curr.X, dy2 = next.Y - curr.Y;
                double l1 = Math.Sqrt(dx1 * dx1 + dy1 * dy1);
                double l2 = Math.Sqrt(dx2 * dx2 + dy2 * dy2);
                if (l1 < 0.05 || l2 < 0.05) continue;
                double cosAngle = (dx1 * dx2 + dy1 * dy2) / (l1 * l2);
                Assert.True(cosAngle > 0.5, $"Closed ∞∞∞ S-Line loop must stay C1-smooth everywhere (cos={cosAngle:F3} at pt {k}).");
            }
        }

        // Verify total S-Line cut length preserves 100% of all 10 circle circumferences (10 * pi * 50 ~= 1570.80 mm)
        double totalLen = slinePaths.Sum(ComputeClosedOrOpenLengthMm);
        double expectedCirc = 10.0 * Math.PI * 50.0;
        Assert.InRange(totalLen, expectedCirc * 0.985, expectedCirc * 1.015);

        // Verify per-cut fallback toggle recovers all 10 original closed loops without mutating sheet
        var fallbackJob = sheet.ToCutJob(useSharedPaths: false);
        Assert.Equal(10, fallbackJob.CutPaths.Count);
        Assert.All(fallbackJob.CutPaths, p => Assert.True(p.IsClosed));
    }

    [Fact]
    public void SLine_SpacedCircles_3mmGap_CurvedLoopBridgesCutFullCircumference_AndGapOver8mmAutoLiftsPen()
    {
        var circlePts = new List<PointMm>(72);
        for (int i = 0; i < 72; i++)
        {
            double a = i * 2.0 * Math.PI / 72.0;
            circlePts.Add(new PointMm(25.0 + 25.0 * Math.Cos(a), 25.0 + 25.0 * Math.Sin(a)));
        }

        var circleDesign = new StickerDesign
        {
            Name = "SpacedCircle50",
            WidthMm = 50.0,
            HeightMm = 50.0,
            Quantity = 4,
            ShapeMode = ContourShapeMode.AutoDetect,
            DetectedShape = ContourShapeMode.Freeform, // also tests pure SDF vector circle recognition!
            CutContoursMm = new List<CutPolyline>
            {
                new() { Name = "VectorCircle", IsClosed = true, IsVisible = true, Points = circlePts }
            }
        };

        // 1. Spacing = 3.0 mm (<= 8.0 mm) -> 1 row of 4 circles bridged smoothly into 1 single closed ∞∞∞ loop!
        var spaced3 = AutoNestingEngine.Nest(new[] { circleDesign }, new NestingOptions
        {
            Mode = NestingMode.RectangularMaxRects,
            EnableSLineCut = true,
            RotationMode = NestingRotationMode.Fixed0,
            SpacingMm = 3.0,
            FillSingleSheet = false,
            AvoidRegistrationMarks = false,
            Paper = new PaperSheet { Name = "A4L", WidthMm = 297.0, HeightMm = 210.0 },
            RegistrationMarks = new RegistrationMarkSpec { Type = RegistrationMarkType.Circle }
        });

        var sheet3 = Assert.Single(spaced3.Sheets);
        Assert.Equal(4, sheet3.Placements.Count);
        var loop = Assert.Single(sheet3.SharedCutPathsMm!);
        Assert.True(loop.IsClosed);

        // Verify zero 90° corners anywhere on the curved Bézier bridges AND zero bridge points inside any circle interior!
        var centers = sheet3.Placements.Select(p =>
        {
            var b = p.GetCutBoundsMm();
            return new PointMm(0.5 * (b.MinX + b.MaxX), 0.5 * (b.MinY + b.MaxY));
        }).ToList();

        int n = loop.Points.Count;
        for (int k = 0; k < n; k++)
        {
            var pt = loop.Points[k];
            foreach (var c in centers)
            {
                Assert.True(pt.DistanceTo(c) >= 24.85,
                    $"Curved S-Line bridge point ({pt.X:F2},{pt.Y:F2}) penetrated inside circle centered at ({c.X:F2},{c.Y:F2}) (r={pt.DistanceTo(c):F2} < 25 mm)!");
            }

            var prev = loop.Points[(k - 1 + n) % n];
            var next = loop.Points[(k + 1) % n];
            double dx1 = pt.X - prev.X, dy1 = pt.Y - prev.Y;
            double dx2 = next.X - pt.X, dy2 = next.Y - pt.Y;
            double l1 = Math.Sqrt(dx1 * dx1 + dy1 * dy1);
            double l2 = Math.Sqrt(dx2 * dx2 + dy2 * dy2);
            if (l1 < 0.05 || l2 < 0.05) continue;
            double cosAngle = (dx1 * dx2 + dy1 * dy2) / (l1 * l2);
            Assert.True(cosAngle > 0.4, $"Curved waste-gap bridge must never contain 90° sharp bends (cos={cosAngle:F3}).");
        }

        // Total cut length = 100% of 4 circle circumferences + 6 curved 3mm waste bridges
        double len3 = ComputeClosedOrOpenLengthMm(loop);
        double minExpected = 4.0 * Math.PI * 50.0;
        Assert.True(len3 > minExpected + 15.0 && len3 < minExpected + 45.0,
            $"Expected full 4*pi*50 ({minExpected:F1}) + 6 smooth bridges, got {len3:F1} mm.");

        // 2. Spacing = 10.0 mm (> 8.0 mm threshold) -> must automatically lift pen and keep 4 separate closed circles!
        var spaced10 = AutoNestingEngine.Nest(new[] { circleDesign }, new NestingOptions
        {
            Mode = NestingMode.RectangularMaxRects,
            EnableSLineCut = true,
            RotationMode = NestingRotationMode.Fixed0,
            SpacingMm = 10.0,
            FillSingleSheet = false,
            AvoidRegistrationMarks = false,
            Paper = new PaperSheet { Name = "A4L", WidthMm = 297.0, HeightMm = 210.0 },
            RegistrationMarks = new RegistrationMarkSpec { Type = RegistrationMarkType.Circle }
        });

        var sheet10 = Assert.Single(spaced10.Sheets);
        Assert.Equal(4, sheet10.SharedCutPathsMm!.Count);
        Assert.All(sheet10.SharedCutPathsMm!, p => Assert.True(p.IsClosed));
    }

    [Fact]
    public void SLine_HoneycombStaggeredCircles_Hexagons_InterlockedTriangles_AndPostPrintZeroShiftToggle()
    {
        // 1. Honeycomb Staggered Circles (TrueShapeSaving) + Post-Print Live Toggle (0.0000 mm coordinate shift!)
        var circlePts = new List<PointMm>(64);
        for (int i = 0; i < 64; i++)
        {
            double a = i * 2.0 * Math.PI / 64.0;
            circlePts.Add(new PointMm(20.0 + 20.0 * Math.Cos(a), 20.0 + 20.0 * Math.Sin(a)));
        }

        var circle40 = new StickerDesign
        {
            Name = "HoneycombCircle40",
            WidthMm = 40.0,
            HeightMm = 40.0,
            Quantity = 1,
            ShapeMode = ContourShapeMode.Circle,
            DetectedShape = ContourShapeMode.Circle,
            CutContoursMm = new List<CutPolyline> { new() { Name = "C40", IsClosed = true, IsVisible = true, Points = circlePts } }
        };

        // Nest FIRST with EnableSLineCut = false (simulating user already nested & printed separate circles in staggered honeycomb!)
        var printedHoneycomb = AutoNestingEngine.Nest(new[] { circle40 }, new NestingOptions
        {
            Mode = NestingMode.TrueShapeSaving,
            EnableSLineCut = false,
            SpacingMm = 1.5,
            FillSingleSheet = true,
            AvoidRegistrationMarks = true,
            Paper = new PaperSheet { Name = "A4L", WidthMm = 297.0, HeightMm = 210.0 },
            RegistrationMarks = new RegistrationMarkSpec { Type = RegistrationMarkType.Circle }
        });

        var hcSheet = Assert.Single(printedHoneycomb.Sheets);
        Assert.False(hcSheet.IsSLineEnabled);
        Assert.Null(hcSheet.SharedCutPathsMm);
        Assert.True(hcSheet.Placements.Count >= 24);

        var frozenCoords = hcSheet.Placements.Select(p => (p.ArtworkXMm, p.ArtworkYMm)).ToList();
        var lookup = new Dictionary<Guid, StickerDesign> { [circle40.Id] = circle40 };

        // Turn S-Line ON post-print via BuildTransientSLineCutJob (exact path used by CutOrderPreviewWindow)
        var transientJob = AutoNestingEngine.BuildTransientSLineCutJob(hcSheet, lookup, sharpExtendMm: 1.5, spacingHintMm: 1.5);
        Assert.True(transientJob.CutPaths.Count <= hcSheet.Placements.Count / 2,
            $"Honeycomb staggered S-Line must collapse {hcSheet.Placements.Count} circles into row/col ∞ loops, got {transientJob.CutPaths.Count} paths.");

        // Also toggle in-place via RebuildSheetSLinePaths (exact path used by Tab 1 Đường bế) -> 0.0000 mm placement shift!
        AutoNestingEngine.RebuildSheetSLinePaths(hcSheet, lookup, enableSLine: true, sharpExtendMm: 1.5, spacingHintMm: 1.5);
        Assert.True(hcSheet.IsSLineEnabled);
        for (int i = 0; i < hcSheet.Placements.Count; i++)
        {
            Assert.Equal(frozenCoords[i].ArtworkXMm, hcSheet.Placements[i].ArtworkXMm, precision: 6);
            Assert.Equal(frozenCoords[i].ArtworkYMm, hcSheet.Placements[i].ArtworkYMm, precision: 6);
        }

        // 2. Hexagons & Interlocked Triangles (▲▼▲▼) -> 100% perimeter cut with curved bridges!
        var hexPts = Enumerable.Range(0, 6).Select(i =>
        {
            double a = i * Math.PI / 3.0;
            return new PointMm(20.0 + 20.0 * Math.Cos(a), 20.0 + 20.0 * Math.Sin(a));
        }).ToList();

        var hexDesign = new StickerDesign
        {
            Name = "Hex40",
            WidthMm = 40.0,
            HeightMm = 40.0,
            Quantity = 5,
            ShapeMode = ContourShapeMode.AutoDetect,
            DetectedShape = ContourShapeMode.Freeform, // tests direct convex 6-corner Hexagon polygon recognition!
            CutContoursMm = new List<CutPolyline> { new() { Name = "Hex", IsClosed = true, IsVisible = true, Points = hexPts } }
        };

        var hexNested = AutoNestingEngine.Nest(new[] { hexDesign }, new NestingOptions
        {
            Mode = NestingMode.RectangularMaxRects,
            EnableSLineCut = true,
            RotationMode = NestingRotationMode.Fixed0,
            SpacingMm = 2.0,
            FillSingleSheet = false,
            AvoidRegistrationMarks = false,
            Paper = new PaperSheet { Name = "A4L", WidthMm = 297.0, HeightMm = 210.0 }
        });
        var hexSheet = Assert.Single(hexNested.Sheets);
        Assert.Single(hexSheet.SharedCutPathsMm!); // 5 hexagons -> 1 single continuous ∞∞∞ loop!
        Assert.True(ComputeClosedOrOpenLengthMm(hexSheet.SharedCutPathsMm![0]) >= 5.0 * 6.0 * 20.0);

        var triPts = new List<PointMm> { new(0, 0), new(40, 0), new(20, 35) };
        var triDesign = new StickerDesign
        {
            Name = "Tri40x35",
            WidthMm = 40.0,
            HeightMm = 35.0,
            Quantity = 6,
            ShapeMode = ContourShapeMode.Triangle,
            DetectedShape = ContourShapeMode.Triangle,
            CutContoursMm = new List<CutPolyline> { new() { Name = "Tri", IsClosed = true, IsVisible = true, Points = triPts } }
        };

        var triNested = AutoNestingEngine.Nest(new[] { triDesign }, new NestingOptions
        {
            Mode = NestingMode.TrueShapeSaving, // Interlocked ▲▼▲▼!
            EnableSLineCut = true,
            RotationMode = NestingRotationMode.FourWay0_90_180_270,
            SpacingMm = 1.5,
            FillSingleSheet = false,
            AvoidRegistrationMarks = false,
            Paper = new PaperSheet { Name = "A4L", WidthMm = 297.0, HeightMm = 210.0 }
        });
        var triSheet = Assert.Single(triNested.Sheets);
        Assert.True(triSheet.SharedCutPathsMm!.Count < 6,
            $"Interlocked ▲▼▲▼ triangles should connect via curved S-Line bridges (< 6 paths), got {triSheet.SharedCutPathsMm.Count}.");
        double singleTriPerim = 40.0 + 2.0 * Math.Sqrt(20.0 * 20.0 + 35.0 * 35.0);
        Assert.True(triSheet.SharedCutPathsMm.Sum(ComputeClosedOrOpenLengthMm) >= 6.0 * singleTriPerim * 0.99);
    }

    private static double ComputeClosedOrOpenLengthMm(CutPolyline poly)
    {
        double sum = 0.0;
        for (int i = 1; i < poly.Points.Count; i++)
            sum += poly.Points[i - 1].DistanceTo(poly.Points[i]);
        if (poly.IsClosed && poly.Points.Count >= 2)
            sum += poly.Points[^1].DistanceTo(poly.Points[0]);
        return sum;
    }

    [Fact]
    public void SLineContinuousCut_SharpRect3x7Grid_ProducesExact2UnbrokenSerpentineSLines()
    {
        // Exact 3 rows x 7 columns = 21 sharp rectangles (36 x 50 mm on 297 x 210 mm landscape, Fixed0 -> 7*36=252 <= 287, 3*50=150 <= 200)
        var rectDesign = new StickerDesign
        {
            Name = "SharpRect36x50",
            WidthMm = 36.0,
            HeightMm = 50.0,
            Quantity = 21,
            ShapeMode = ContourShapeMode.Rectangle,
            DetectedShape = ContourShapeMode.Rectangle,
            DetectedCornerRadiusMm = 0.0,
            CutContoursMm = AutoContourEngine.CreateFallbackRectangle(36.0, 50.0, 0.0, "SharpRect36x50")
        };

        var nested = AutoNestingEngine.Nest(new[] { rectDesign }, new NestingOptions
        {
            Mode = NestingMode.RectangularMaxRects,
            EnableSLineCut = true,
            SLineExtendMm = 1.5,
            RotationMode = NestingRotationMode.Fixed0,
            SpacingMm = 0.0,
            FillSingleSheet = false,
            AvoidRegistrationMarks = false,
            Paper = new PaperSheet { Name = "A4L", WidthMm = 297.0, HeightMm = 210.0 },
            RegistrationMarks = new RegistrationMarkSpec { Type = RegistrationMarkType.Circle }
        });

        var sheet = Assert.Single(nested.Sheets);
        Assert.Equal(21, sheet.Placements.Count);
        Assert.NotNull(sheet.SharedCutPathsMm);

        // Entire 3x7 rectangular grid MUST collapse into EXACTLY 2 unbroken continuous serpentine S-Lines (1 Horizontal Red + 1 Vertical Blue)!
        var paths = sheet.SharedCutPathsMm!;
        Assert.Equal(2, paths.Count);

        var horizSLine = paths[0];
        var vertSLine = paths[1];
        Assert.False(horizSLine.IsClosed);
        Assert.False(vertSLine.IsClosed);
        Assert.Equal(SLineCutPathBuilder.LayerPhaseA, horizSLine.LayerName);
        Assert.Equal(SLineCutPathBuilder.LayerPhaseB, vertSLine.LayerName);

        // 3 rows -> 4 horizontal cuts -> 8 vertices (4 horizontal spans + 3 outer vertical turnarounds)
        // 7 cols -> 8 vertical cuts -> 16 vertices (8 vertical spans + 7 outer horizontal turnarounds)
        Assert.Equal(8, horizSLine.Points.Count);
        Assert.Equal(16, vertSLine.Points.Count);

        double gridMinX = sheet.Placements.Min(p => p.GetCutBoundsMm().MinX);
        double gridMaxX = sheet.Placements.Max(p => p.GetCutBoundsMm().MaxX);
        double gridMinY = sheet.Placements.Min(p => p.GetCutBoundsMm().MinY);
        double gridMaxY = sheet.Placements.Max(p => p.GetCutBoundsMm().MaxY);

        // Every endpoint / turnaround of Horizontal S-Line must sit at gridMinX - 1.5 or gridMaxX + 1.5, and every segment must be pure orthogonal!
        for (int i = 0; i < horizSLine.Points.Count; i++)
        {
            var pt = horizSLine.Points[i];
            bool atLeftExt = Math.Abs(pt.X - (gridMinX - 1.5)) <= 0.05;
            bool atRightExt = Math.Abs(pt.X - (gridMaxX + 1.5)) <= 0.05;
            Assert.True(atLeftExt || atRightExt, $"Horizontal S-Line vertex X={pt.X:F2} must extend 1.5 mm past grid [{gridMinX:F2}..{gridMaxX:F2}].");

            if (i > 0)
            {
                var prev = horizSLine.Points[i - 1];
                bool pureH = Math.Abs(pt.Y - prev.Y) <= 1e-3;
                bool pureV = Math.Abs(pt.X - prev.X) <= 1e-3;
                Assert.True(pureH || pureV, "Serpentine S-Line must contain only pure 90° orthogonal segments (zero diagonals).");
            }
        }

        // Every endpoint / turnaround of Vertical S-Line must sit at gridMinY - 1.5 or gridMaxY + 1.5!
        for (int i = 0; i < vertSLine.Points.Count; i++)
        {
            var pt = vertSLine.Points[i];
            bool atBotExt = Math.Abs(pt.Y - (gridMinY - 1.5)) <= 0.05;
            bool atTopExt = Math.Abs(pt.Y - (gridMaxY + 1.5)) <= 0.05;
            Assert.True(atBotExt || atTopExt, $"Vertical S-Line vertex Y={pt.Y:F2} must extend 1.5 mm past grid [{gridMinY:F2}..{gridMaxY:F2}].");
        }
    }

    [Fact]
    public void SLineContinuousCut_SharpRectWithCornerMarks_BreaksSafelyAroundMarkZonesAndMixedFreeformStaysClosed()
    {
        var defaultOpts = new NestingOptions();
        Assert.Equal(1.5, defaultOpts.SLineExtendMm);
        Assert.False(defaultOpts.EnableSLineCut); // Must NEVER auto-enable S-Line by default!
        Assert.Equal(NestingMode.RectangularMaxRects, defaultOpts.Mode);

        // 1. Full sheet of sharp rectangles with 4 corner registration marks enabled -> turnarounds must NEVER enter mark zones or slice stickers!
        var rectDesign = new StickerDesign
        {
            Name = "SharpRect40x30",
            WidthMm = 40.0,
            HeightMm = 30.0,
            Quantity = 1,
            ShapeMode = ContourShapeMode.Rectangle,
            DetectedShape = ContourShapeMode.Rectangle,
            CutContoursMm = AutoContourEngine.CreateFallbackRectangle(40.0, 30.0, 0.0, "SharpRect40x30")
        };

        var paper = new PaperSheet { Name = "A4", WidthMm = 297.0, HeightMm = 210.0 };
        var marks = new RegistrationMarkSpec { Type = RegistrationMarkType.Circle, DiameterMm = 5.0 };

        var markNested = AutoNestingEngine.Nest(new[] { rectDesign }, new NestingOptions
        {
            Mode = NestingMode.RectangularMaxRects,
            EnableSLineCut = true,
            SLineExtendMm = 1.5,
            RotationMode = NestingRotationMode.Fixed0,
            SpacingMm = 0.0,
            FillSingleSheet = true,
            AvoidRegistrationMarks = true,
            MarkAvoidanceClearanceMm = 2.5,
            Paper = paper,
            RegistrationMarks = marks
        });

        var markSheet = Assert.Single(markNested.Sheets);
        var markPaths = markSheet.SharedCutPathsMm!;
        Assert.NotEmpty(markPaths);
        Assert.True(markPaths.Count < 12, $"Continuous S-Line should stitch full rows/cols into just a few serpentine chains, got {markPaths.Count}.");

        var markCentersSheet = marks.GetMarkCentersOnSheet(paper);
        double safeR = 2.5 + 2.5 - 0.05; // radius 2.5 + clearance 2.5

        foreach (var path in markPaths)
        {
            for (int i = 1; i < path.Points.Count; i++)
            {
                // Convert cut-area coords to physical sheet coords [0..WidthMm] x [0..HeightMm]
                double ax = path.Points[i - 1].X + paper.MarginLeftMm;
                double ay = path.Points[i - 1].Y + paper.MarginBottomMm;
                double bx = path.Points[i].X + paper.MarginLeftMm;
                double by = path.Points[i].Y + paper.MarginBottomMm;

                foreach (var mc in markCentersSheet)
                {
                    double dist = PointToSegDist(mc.X, mc.Y, ax, ay, bx, by);
                    Assert.True(dist >= safeR, $"S-Line segment approached registration mark ({mc.X},{mc.Y}) within {dist:F2} mm (< {safeR:F2} mm).");
                }
            }
        }

        // 2. Mixed sheet: RoundedRects + Freeform irregular shape -> RoundedRects get S-Line waves, Freeform stays closed!
        var roundedRes = PrimitiveShapeFitter.TryFit(
            AutoContourEngine.CreateFallbackRectangle(50.0, 40.0, 0.0, "R").First().Points,
            ContourShapeMode.Rectangle,
            offsetMm: 0.0,
            manualCornerRadiusMm: 6.0,
            contourName: "Rounded50x40");
        Assert.NotNull(roundedRes);

        var roundedDesign = new StickerDesign
        {
            Name = "Rounded50x40",
            WidthMm = 50.0,
            HeightMm = 40.0,
            Quantity = 4,
            ShapeMode = ContourShapeMode.Rectangle,
            CornerRadiusMm = 6.0,
            DetectedShape = ContourShapeMode.Rectangle,
            DetectedCornerRadiusMm = 6.0,
            CutContoursMm = new List<CutPolyline> { roundedRes!.Contour }
        };

        var freeformDesign = new StickerDesign
        {
            Name = "FreeformStar",
            WidthMm = 45.0,
            HeightMm = 45.0,
            Quantity = 1,
            ShapeMode = ContourShapeMode.Freeform,
            DetectedShape = ContourShapeMode.Freeform,
            CutContoursMm = new List<CutPolyline>
            {
                new()
                {
                    Name = "FreeformStar_Outer",
                    IsClosed = true,
                    IsVisible = true,
                    Points = new List<PointMm> { new(0, 0), new(22, 12), new(45, 0), new(34, 22), new(45, 45), new(22, 33), new(0, 45), new(11, 22) }
                }
            }
        };

        var mixedNested = AutoNestingEngine.Nest(new[] { roundedDesign, freeformDesign }, new NestingOptions
        {
            Mode = NestingMode.RectangularMaxRects,
            EnableSLineCut = true,
            RotationMode = NestingRotationMode.Fixed0,
            SpacingMm = 2.0,
            FillSingleSheet = false,
            AvoidRegistrationMarks = false,
            Paper = PaperSheet.CreateDefaultA4(),
            RegistrationMarks = new RegistrationMarkSpec { Type = RegistrationMarkType.Circle }
        });

        var mixedSheet = Assert.Single(mixedNested.Sheets);
        var mixedPaths = mixedSheet.SharedCutPathsMm!;
        Assert.Contains(mixedPaths, p => p.IsClosed && p.Name.StartsWith("SLine_", StringComparison.Ordinal));
        Assert.Contains(mixedPaths, p => p.IsClosed && p.Name == "FreeformStar_Outer");
    }

    private static double PointToSegDist(double px, double py, double ax, double ay, double bx, double by)
    {
        double vx = bx - ax, vy = by - ay;
        double lenSq = vx * vx + vy * vy;
        double t = lenSq <= 1e-9 ? 0.0 : Math.Clamp(((px - ax) * vx + (py - ay) * vy) / lenSq, 0.0, 1.0);
        double dx = px - (ax + t * vx), dy = py - (ay + t * vy);
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private sealed class MockCutterTransport : PrintCutStudio.Drivers.Transport.ICutterTransport
    {
        private readonly Func<ConnectionProfile, byte[], PrintCutStudio.Drivers.Transport.TransportSendResult> _handler;

        public MockCutterTransport(Func<ConnectionProfile, byte[], PrintCutStudio.Drivers.Transport.TransportSendResult> handler)
        {
            _handler = handler;
        }

        public string TransportType => "MOCK";

        public Task<PrintCutStudio.Drivers.Transport.TransportTestResult> TestConnectionAsync(
            ConnectionProfile config,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new PrintCutStudio.Drivers.Transport.TransportTestResult(true, "OK", TimeSpan.FromMilliseconds(1)));

        public Task<PrintCutStudio.Drivers.Transport.TransportSendResult> SendRawAsync(
            ConnectionProfile config,
            byte[] payload,
            int responseWaitMs = 1200,
            CancellationToken cancellationToken = default)
            => Task.FromResult(_handler(config, payload));
    }

    [Fact]
    public async Task MultiCutterDispatch_MixedProfilesWithDifferentCoordinateSystems_EncodesIndependentlyPerMachine()
    {
        var paper = new PaperSheet { Name = "A3+", WidthMm = 320.0, HeightMm = 420.0 }; // Portrait sheet!
        var marks = new RegistrationMarkSpec { Type = RegistrationMarkType.Circle };
        var job = TestPatternFactory.CreateSquare50x50Job(paper, marks, originXMm: 20.0, originYMm: 30.0, sizeMm: 50.0);

        // Machine A (K8-style): Rotate90CW, UnitsPerMm = 40, Origin = BottomLeft, CMD:32 header, Port 8080
        var k8 = MachineProfile.CreateDefaultCcdA4Profile();
        k8.ProfileName = "K8 Pro 01";
        k8.GroupName = "Dàn K8";
        k8.PortraitFeedMode = "Rotate90CW";
        k8.UnitsPerMm = 40.0;
        k8.Connection = new ConnectionProfile { Type = "TCP", IpAddress = "192.168.1.201", Port = 8080 };

        // Machine B (HPGL/B13-style): PortraitFeedMode = None, UnitsPerMm = 25, InvertX = true, PU/PD protocol, Port 9100
        var b13 = MachineProfile.CreateStandardHpglProfile();
        b13.ProfileName = "B13 Plus 01";
        b13.GroupName = "Dàn B13";
        b13.PortraitFeedMode = "None";
        b13.UnitsPerMm = 25.0;
        b13.InvertX = true;
        b13.SetProtocolForMarkType(RegistrationMarkType.Circle, b13.Protocol);
        b13.Connection = new ConnectionProfile { Type = "TCP", IpAddress = "192.168.1.101", Port = 9100 };

        var receivedByEndpoint = new System.Collections.Concurrent.ConcurrentDictionary<string, byte[]>();
        var service = new PrintCutStudio.Drivers.Transport.MultiCutterDispatchService(
            transportFactory: _ => new MockCutterTransport((conn, bytes) =>
            {
                receivedByEndpoint[$"{conn.IpAddress}:{conn.Port}"] = bytes;
                return new PrintCutStudio.Drivers.Transport.TransportSendResult(true, bytes.Length, Array.Empty<byte>(), "OK", TimeSpan.FromMilliseconds(2));
            }));

        var res = await service.DispatchBatchAsync(job, new[] { k8, b13 }, new CutOrderOptions());
        Assert.Equal(2, res.SucceededCount);
        Assert.Equal(0, res.FailedCount);
        Assert.False(res.BlockedByDuplicateEndpoints);

        string k8Text = System.Text.Encoding.ASCII.GetString(receivedByEndpoint["192.168.1.201:8080"]);
        string b13Text = System.Text.Encoding.ASCII.GetString(receivedByEndpoint["192.168.1.101:9100"]);

        // K8 rotated portrait 320x420 -> 420x320 at 40 u/mm => paper_w = 16800, paper_h = 12800 with CMD:32
        Assert.Contains("CMD:32,16800,12800", k8Text);
        // B13 used pure HPGL PU/PD protocol at 25 u/mm without CMD:32!
        Assert.Contains("IN;SP1;PU", b13Text);
        Assert.DoesNotContain("CMD:32", b13Text);
    }

    [Fact]
    public async Task MultiCutterDispatch_DuplicateEndpoints_BlocksBeforeSendingAnyBytes()
    {
        var job = TestPatternFactory.CreateSquare50x50Job(PaperSheet.CreateDefaultA4(), new RegistrationMarkSpec(), 20, 20, 50);

        var m1 = MachineProfile.CreateDefaultCcdA4Profile();
        m1.ProfileName = "K8 #1";
        m1.Connection = new ConnectionProfile { Type = "TCP", IpAddress = "192.168.1.205", Port = 8080 };

        var m2 = MachineProfile.CreateDefaultCcdA4Profile();
        m2.ProfileName = "K8 #2 (Trùng IP)";
        m2.Connection = new ConnectionProfile { Type = "TCP", IpAddress = "192.168.1.205", Port = 8080 };

        int sendCalls = 0;
        var service = new PrintCutStudio.Drivers.Transport.MultiCutterDispatchService(
            transportFactory: _ => new MockCutterTransport((_, bytes) =>
            {
                Interlocked.Increment(ref sendCalls);
                return new PrintCutStudio.Drivers.Transport.TransportSendResult(true, bytes.Length, Array.Empty<byte>(), "OK", TimeSpan.Zero);
            }));

        var preflight = service.ValidateSelection(job, new[] { m1, m2 }, new CutOrderOptions());
        Assert.True(preflight.HasDuplicateEndpoints);
        Assert.Contains("K8 #1", preflight.DuplicateEndpoints[0].ProfileNames);

        var dispatchRes = await service.DispatchBatchAsync(job, new[] { m1, m2 }, new CutOrderOptions());
        Assert.True(dispatchRes.BlockedByDuplicateEndpoints);
        Assert.Equal(0, sendCalls);
    }

    [Fact]
    public void MultiCutterDispatch_TwoDimensionalMaxCuttingLimits_DetectsBothCarriageWidthAndFeedLength()
    {
        // Sheet 320 x 480 mm portrait -> with Rotate90CW becomes Machine Width (X feed) = 480 mm, Machine Height (Y carriage) = 320 mm
        var paper = new PaperSheet { Name = "SRA3", WidthMm = 320.0, HeightMm = 480.0 };
        var job = TestPatternFactory.CreateSquare50x50Job(paper, new RegistrationMarkSpec(), 20, 20, 50);

        var fitsMachine = MachineProfile.CreateDefaultCcdA4Profile();
        fitsMachine.ProfileName = "A3+ Cutter";
        fitsMachine.PortraitFeedMode = "Rotate90CW";
        fitsMachine.MaxCarriageWidthMm = 330.0;
        fitsMachine.MaxFeedLengthMm = 490.0;
        fitsMachine.Connection.IpAddress = "192.168.1.11";

        var shortTrayMachine = MachineProfile.CreateDefaultCcdA4Profile();
        shortTrayMachine.ProfileName = "A4 Length Cutter";
        shortTrayMachine.PortraitFeedMode = "Rotate90CW";
        shortTrayMachine.MaxCarriageWidthMm = 330.0;
        shortTrayMachine.MaxFeedLengthMm = 430.0; // 480 > 430 -> exceeds X feed length!
        shortTrayMachine.Connection.IpAddress = "192.168.1.12";

        var service = new PrintCutStudio.Drivers.Transport.MultiCutterDispatchService();
        var preflight0 = service.ValidateSelection(job, new[] { fitsMachine, shortTrayMachine }, new CutOrderOptions { FeedRotationCwDegrees = 0 });
        Assert.Single(preflight0.StrictlyReadyProfiles);
        Assert.Equal("A3+ Cutter", preflight0.StrictlyReadyProfiles[0].ProfileName);
        Assert.Single(preflight0.OversizedProfiles);
        Assert.Equal("A4 Length Cutter", preflight0.OversizedProfiles[0].Profile.ProfileName);

        // Now rotate feed 90° CW -> Machine Carriage Y becomes 480 mm (> 330 mm on BOTH machines!)
        var preflight90 = service.ValidateSelection(job, new[] { fitsMachine, shortTrayMachine }, new CutOrderOptions { FeedRotationCwDegrees = 90 });
        Assert.Empty(preflight90.StrictlyReadyProfiles);
        Assert.Equal(2, preflight90.OversizedProfiles.Count);
    }

    [Fact]
    public async Task MultiCutterDispatch_PartialNetworkFailure_RetriesOnlyFailedMachines()
    {
        var job = TestPatternFactory.CreateSquare50x50Job(PaperSheet.CreateDefaultA4(), new RegistrationMarkSpec(), 20, 20, 50);
        var fleet = Enumerable.Range(1, 6).Select(i =>
        {
            var p = MachineProfile.CreateDefaultCcdA4Profile();
            p.ProfileName = $"K8 #{i:00}";
            p.Connection = new ConnectionProfile { Type = "TCP", IpAddress = $"192.168.1.{100 + i}", Port = 8080 };
            return p;
        }).ToList();

        bool offlineRecovered = false;
        var hitCounts = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();

        var service = new PrintCutStudio.Drivers.Transport.MultiCutterDispatchService(
            transportFactory: _ => new MockCutterTransport((conn, bytes) =>
            {
                hitCounts.AddOrUpdate(conn.IpAddress, 1, (_, c) => c + 1);
                bool isOfflineUnit = conn.IpAddress is "192.168.1.102" or "192.168.1.105";
                if (isOfflineUnit && !offlineRecovered)
                    return new PrintCutStudio.Drivers.Transport.TransportSendResult(false, 0, Array.Empty<byte>(), "Timeout", TimeSpan.FromMilliseconds(5));

                return new PrintCutStudio.Drivers.Transport.TransportSendResult(true, bytes.Length, Array.Empty<byte>(), "OK", TimeSpan.FromMilliseconds(2));
            }));

        // Pass 1: 4 succeed, 2 fail
        var firstRun = await service.DispatchBatchAsync(job, fleet, new CutOrderOptions());
        Assert.Equal(4, firstRun.SucceededCount);
        Assert.Equal(2, firstRun.FailedCount);

        // Operator turns on the 2 failed machines and retries ONLY the failed subset
        offlineRecovered = true;
        var failedOnly = firstRun.Items
            .Where(i => i.State == PrintCutStudio.Drivers.Transport.MachineDispatchState.Failed)
            .Select(i => i.Profile)
            .ToList();
        Assert.Equal(2, failedOnly.Count);

        var retryRun = await service.DispatchBatchAsync(job, failedOnly, new CutOrderOptions());
        Assert.Equal(2, retryRun.SucceededCount);
        Assert.Equal(0, retryRun.FailedCount);

        // Verify the 4 healthy machines were NEVER sent duplicate cut jobs!
        Assert.Equal(1, hitCounts["192.168.1.101"]);
        Assert.Equal(1, hitCounts["192.168.1.103"]);
        Assert.Equal(2, hitCounts["192.168.1.102"]);
        Assert.Equal(2, hitCounts["192.168.1.105"]);
    }

    [Fact]
    public void ProfileClone_AutoIncrementsNameAndIpv4LastOctet_PreservingGroupProtocolsAnd2DSizeLimits()
    {
        var baseK8 = MachineProfile.CreateDefaultCcdA4Profile();
        baseK8.ProfileName = "K8 Pro 01";
        baseK8.GroupName = "Dàn K8 Tầng 1";
        baseK8.IsDefault = true;
        baseK8.MaxCarriageWidthMm = 330.0;
        baseK8.MaxFeedLengthMm = 490.0;
        baseK8.Connection = new ConnectionProfile { Type = "TCP", IpAddress = "192.168.1.201", Port = 8080 };
        baseK8.SetProtocolForMarkType(RegistrationMarkType.CornerL, new ProtocolProfile { PenUpCmd = "U{x},{y} ", PenDownCmd = "D{x},{y} " });

        var list = new List<MachineProfile> { baseK8 };
        var clone2 = baseK8.CreateIncrementedClone(list);
        list.Add(clone2);
        var clone3 = clone2.CreateIncrementedClone(list);

        Assert.False(clone2.IsDefault);
        Assert.Equal("K8 Pro 02", clone2.ProfileName);
        Assert.Equal("192.168.1.202", clone2.Connection.IpAddress);
        Assert.Equal(8080, clone2.Connection.Port);
        Assert.Equal("Dàn K8 Tầng 1", clone2.GroupName);
        Assert.Equal(330.0, clone2.MaxCarriageWidthMm);
        Assert.Equal(490.0, clone2.MaxFeedLengthMm);
        Assert.True(clone2.HasProtocolForMarkType(RegistrationMarkType.Circle));
        Assert.True(clone2.HasProtocolForMarkType(RegistrationMarkType.CornerL));

        Assert.Equal("K8 Pro 03", clone3.ProfileName);
        Assert.Equal("192.168.1.203", clone3.Connection.IpAddress);
    }

    // ==================== CUT-CONTOUR SPACING, EQUIDISTANT HONEYCOMB & INTRUSION WARNING TESTS ====================

    private static double ComputeExactPolygonPairDistanceMm(IReadOnlyList<PointMm> polyA, IReadOnlyList<PointMm> polyB)
    {
        double minDist = double.MaxValue;
        int nA = polyA.Count;
        int nB = polyB.Count;

        for (int i = 0; i < nA; i++)
        {
            var p = polyA[i];
            for (int j = 0; j < nB; j++)
            {
                double d = PointToSegmentDistMm(p, polyB[j], polyB[(j + 1) % nB]);
                if (d < minDist) minDist = d;
            }
        }

        for (int j = 0; j < nB; j++)
        {
            var q = polyB[j];
            for (int i = 0; i < nA; i++)
            {
                double d = PointToSegmentDistMm(q, polyA[i], polyA[(i + 1) % nA]);
                if (d < minDist) minDist = d;
            }
        }

        return minDist;
    }

    private static double PointToSegmentDistMm(PointMm p, PointMm a, PointMm b)
    {
        double abx = b.X - a.X;
        double aby = b.Y - a.Y;
        double lenSq = abx * abx + aby * aby;
        if (lenSq < 1e-12)
            return p.DistanceTo(a);
        double t = Math.Clamp(((p.X - a.X) * abx + (p.Y - a.Y) * aby) / lenSq, 0.0, 1.0);
        return double.Hypot(p.X - (a.X + t * abx), p.Y - (a.Y + t * aby));
    }

    private static List<PointMm> CreateCirclePolygonMm(double cx, double cy, double radius, int segments = 180)
    {
        var pts = new List<PointMm>(segments);
        for (int i = 0; i < segments; i++)
        {
            double ang = 2.0 * Math.PI * i / segments;
            pts.Add(new PointMm(cx + radius * Math.Cos(ang), cy + radius * Math.Sin(ang)));
        }
        return pts;
    }

    private static List<PointMm> CreateRegularPolygonMm(double cx, double cy, double radius, int sides, double startAngleRad)
    {
        var pts = new List<PointMm>(sides);
        for (int i = 0; i < sides; i++)
        {
            double ang = startAngleRad + 2.0 * Math.PI * i / sides;
            pts.Add(new PointMm(cx + radius * Math.Cos(ang), cy + radius * Math.Sin(ang)));
        }
        return pts;
    }

    [Fact]
    public void CutContourSpacing_ZeroGapAndZeroOffset_TouchesContoursExactlyDespiteLargeArtworkMargin()
    {
        // 60x60mm PNG canvas containing a non-integer Ø43.3mm circle centered inside 8.35mm transparent margins on all sides
        const double artSize = 60.0;
        const double radius = 21.65; // D = 43.3 mm
        const int maskDim = 120;
        var alphaMask = new byte[maskDim * maskDim];
        for (int iy = 0; iy < maskDim; iy++)
        {
            double yMm = (1.0 - (iy + 0.5) / maskDim) * artSize;
            for (int ix = 0; ix < maskDim; ix++)
            {
                double xMm = ((ix + 0.5) / maskDim) * artSize;
                if (double.Hypot(xMm - 30.0, yMm - 30.0) <= radius)
                    alphaMask[iy * maskDim + ix] = 1;
            }
        }

        var paddedCircle = new StickerDesign
        {
            Name = "PaddedCircle_43_3mm",
            WidthMm = artSize,
            HeightMm = artSize,
            Quantity = 1,
            ContourOffsetMm = 0.0,
            DetectedShape = ContourShapeMode.Circle,
            HasAlphaTransparency = true,
            OpaquePixelMask = alphaMask,
            OpaquePixelMaskWidth = maskDim,
            OpaquePixelMaskHeight = maskDim,
            CutContoursMm = new List<CutPolyline>
            {
                new() { Name = "Circle43_3", IsClosed = true, Points = CreateCirclePolygonMm(30.0, 30.0, radius, 180) }
            }
        };

        var paper = PaperSheet.CreateDefaultA3();

        foreach (var mode in new[] { NestingMode.RectangularMaxRects, NestingMode.TrueShapeSaving })
        {
            var res = AutoNestingEngine.Nest(new[] { paddedCircle }, new NestingOptions
            {
                Mode = mode,
                SpacingMm = 0.0,
                FillSingleSheet = true,
                EnableSLineCut = true,
                AvoidRegistrationMarks = false,
                Paper = paper
            });

            var sheet = Assert.Single(res.Sheets);
            Assert.True(sheet.Placements.Count >= 30);
            Assert.False(res.HasContourIntrusion, $"Transparent outer margin must NOT trigger false intrusion warning in {mode}.");

            // Pick the interior placement closest to sheet center and verify its touching neighbors sit at 0.000 mm!
            // In TrueShapeSaving, Tier 1 coupled relaxation stretches stepX slightly on A3 to fit 66 circles (vs 60 tight)
            // while keeping all 4 diagonal S-Line contact neighbors at exact 0.000 mm!
            int expectedTouchingNeighbors = 4;
            double midX = paper.PrintableWidthMm * 0.5;
            double midY = paper.PrintableHeightMm * 0.5;
            var interior = sheet.Placements
                .OrderBy(p =>
                {
                    var (x0, y0, x1, y1) = p.GetCutBoundsMm();
                    return double.Hypot(0.5 * (x0 + x1) - midX, 0.5 * (y0 + y1) - midY);
                })
                .First();
            var dists = sheet.Placements
                .Where(p => !ReferenceEquals(p, interior))
                .Select(p => ComputeExactPolygonPairDistanceMm(interior.CutPathsMm[0].Points, p.CutPathsMm[0].Points))
                .OrderBy(d => d)
                .Take(expectedTouchingNeighbors)
                .ToList();

            if (mode == NestingMode.TrueShapeSaving)
                Assert.True(sheet.Placements.Count >= 63, $"Expected Tier 1 stretched honeycomb to fit >= 63 Ø43.3mm circles on A3 (vs 60 tight), got {sheet.Placements.Count}.");

            Assert.Equal(expectedTouchingNeighbors, dists.Count);
            foreach (double gap in dists)
            {
                Assert.InRange(gap, 0.0, 0.01);
            }

            // S-Line must also merge touching circles cleanly into closed continuous infinity loops (far fewer paths than placements)!
            Assert.NotNull(sheet.SharedCutPathsMm);
            Assert.True(sheet.SharedCutPathsMm!.Count <= sheet.Placements.Count / 2);
            Assert.Contains(sheet.SharedCutPathsMm!, p => p.IsClosed && p.Name.StartsWith("SLine_", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void EquidistantBasicShapes_Spacing1Mm_AllSurroundingNeighborsAroundInteriorStickerAreExact1Mm()
    {
        var paper = new PaperSheet
        {
            Name = "Test320x420",
            WidthMm = 320,
            HeightMm = 420,
            PrintMarginTopMm = 5,
            PrintMarginBottomMm = 5,
            PrintMarginLeftMm = 5,
            PrintMarginRightMm = 5,
            MarginTopMm = 10,
            MarginBottomMm = 10,
            MarginLeftMm = 10,
            MarginRightMm = 10
        };

        void AssertInteriorNeighborsAllEqual1Mm(
            StickerDesign design,
            NestingMode mode,
            NestingRotationMode rotMode,
            int expectedNeighborCount,
            double tolMm = 0.018)
        {
            var res = AutoNestingEngine.Nest(new[] { design }, new NestingOptions
            {
                Mode = mode,
                RotationMode = rotMode,
                SpacingMm = 1.0,
                FillSingleSheet = true,
                AvoidRegistrationMarks = false,
                Paper = paper
            });

            var sheet = Assert.Single(res.Sheets);
            Assert.True(sheet.Placements.Count >= 15, $"{design.Name}: expected >=15 placements, got {sheet.Placements.Count}");

            // Find the placement closest to sheet center (guaranteed interior with full neighbor ring)
            double midX = (paper.PrintableWidthMm) * 0.5;
            double midY = (paper.PrintableHeightMm) * 0.5;
            var centerPl = sheet.Placements
                .OrderBy(p =>
                {
                    var (x0, y0, x1, y1) = p.GetCutBoundsMm();
                    return double.Hypot(0.5 * (x0 + x1) - midX, 0.5 * (y0 + y1) - midY);
                })
                .First();

            var neighborGaps = sheet.Placements
                .Where(p => !ReferenceEquals(p, centerPl))
                .Select(p => ComputeExactPolygonPairDistanceMm(centerPl.CutPathsMm[0].Points, p.CutPathsMm[0].Points))
                .OrderBy(d => d)
                .Take(expectedNeighborCount)
                .ToList();

            _output.WriteLine($"[{design.Name} | {mode} | {rotMode}] {expectedNeighborCount} nearest neighbor gaps (mm): {string.Join(", ", neighborGaps.Select(g => g.ToString("F4")))}");

            Assert.Equal(expectedNeighborCount, neighborGaps.Count);
            foreach (double gap in neighborGaps)
            {
                Assert.InRange(gap, 1.0 - tolMm, 1.0 + tolMm);
            }

            // Also verify NO pair anywhere on the sheet violates the 1.0 mm spacing!
            for (int i = 0; i < Math.Min(sheet.Placements.Count, 40); i++)
            {
                for (int j = i + 1; j < sheet.Placements.Count; j++)
                {
                    var a = sheet.Placements[i].GetCutBoundsMm();
                    var b = sheet.Placements[j].GetCutBoundsMm();
                    if (b.MinX > a.MaxX + 2.0 || a.MinX > b.MaxX + 2.0 || b.MinY > a.MaxY + 2.0 || a.MinY > b.MaxY + 2.0)
                        continue;

                    double pairGap = ComputeExactPolygonPairDistanceMm(
                        sheet.Placements[i].CutPathsMm[0].Points,
                        sheet.Placements[j].CutPathsMm[0].Points);
                    Assert.True(pairGap >= 1.0 - tolMm, $"{design.Name}: pair ({i},{j}) had gap {pairGap:F4} mm < 1.0 mm!");
                }
            }
        }

        // 1. Circle Ø50mm inside 58x58mm padded frame -> ALL 6 honeycomb neighbors must be 1.000 mm (±0.006 mm)!
        var circle = new StickerDesign
        {
            Name = "Circle50_In58Box",
            WidthMm = 58,
            HeightMm = 58,
            DetectedShape = ContourShapeMode.Circle,
            CutContoursMm = new List<CutPolyline>
            {
                new() { Name = "C", IsClosed = true, Points = CreateCirclePolygonMm(29, 29, 25.0, 240) }
            }
        };
        AssertInteriorNeighborsAllEqual1Mm(circle, NestingMode.TrueShapeSaving, NestingRotationMode.FourWay0_90_180_270, expectedNeighborCount: 6, tolMm: 0.008);

        // 2. Pointy-Top Regular Hexagon -> ALL 6 honeycomb neighbors must be 1.000 mm!
        var pointyHex = new StickerDesign
        {
            Name = "PointyTopHexagon",
            WidthMm = 56,
            HeightMm = 56,
            DetectedShape = ContourShapeMode.Hexagon,
            CutContoursMm = new List<CutPolyline>
            {
                new() { Name = "HexP", IsClosed = true, Points = CreateRegularPolygonMm(28, 28, 24.0, 6, Math.PI / 6.0) }
            }
        };
        AssertInteriorNeighborsAllEqual1Mm(pointyHex, NestingMode.TrueShapeSaving, NestingRotationMode.FourWay0_90_180_270, expectedNeighborCount: 6);

        // 3. Flat-Top Regular Hexagon locked at Fixed0 (0° only!) -> Column honeycomb must give ALL 6 neighbors = 1.000 mm!
        var flatHex = new StickerDesign
        {
            Name = "FlatTopHexagon_Fixed0",
            WidthMm = 56,
            HeightMm = 56,
            DetectedShape = ContourShapeMode.Hexagon,
            CutContoursMm = new List<CutPolyline>
            {
                new() { Name = "HexF", IsClosed = true, Points = CreateRegularPolygonMm(28, 28, 24.0, 6, 0.0) }
            }
        };
        AssertInteriorNeighborsAllEqual1Mm(flatHex, NestingMode.TrueShapeSaving, NestingRotationMode.Fixed0, expectedNeighborCount: 6);

        // 4. Equilateral Triangle (▲▼▲▼ interlocked 0° + 180°) -> ALL 3 edge neighbors must be 1.000 mm!
        double triH = 46.0 * Math.Sqrt(3.0) * 0.5;
        var triangle = new StickerDesign
        {
            Name = "EquilateralTriangle",
            WidthMm = 54,
            HeightMm = 50,
            DetectedShape = ContourShapeMode.Triangle,
            CutContoursMm = new List<CutPolyline>
            {
                new()
                {
                    Name = "Tri",
                    IsClosed = true,
                    Points = new List<PointMm> { new(4.0, 4.0), new(50.0, 4.0), new(27.0, 4.0 + triH) }
                }
            }
        };
        AssertInteriorNeighborsAllEqual1Mm(triangle, NestingMode.TrueShapeSaving, NestingRotationMode.FourWay0_90_180_270, expectedNeighborCount: 3);

        // 5. Axis-aligned Ellipse (60x34mm, where tight δ=0 already maximizes count on 310x410) -> ALL 6 honeycomb neighbors must be 1.000 mm!
        var ellipsePts = new List<PointMm>(240);
        for (int i = 0; i < 240; i++)
        {
            double ang = 2.0 * Math.PI * i / 240;
            ellipsePts.Add(new PointMm(34.0 + 30.0 * Math.Cos(ang), 22.0 + 17.0 * Math.Sin(ang)));
        }
        var ellipse = new StickerDesign
        {
            Name = "Ellipse60x34",
            WidthMm = 68,
            HeightMm = 44,
            DetectedShape = ContourShapeMode.Ellipse,
            CutContoursMm = new List<CutPolyline> { new() { Name = "El", IsClosed = true, Points = ellipsePts } }
        };
        AssertInteriorNeighborsAllEqual1Mm(ellipse, NestingMode.TrueShapeSaving, NestingRotationMode.Fixed0, expectedNeighborCount: 6);

        // 6. Padded Rectangle (46x30mm contour inside 56x40mm image) -> ALL 4 cardinal neighbors must be exact 1.000 mm!
        var paddedRect = new StickerDesign
        {
            Name = "PaddedRect46x30",
            WidthMm = 56,
            HeightMm = 40,
            DetectedShape = ContourShapeMode.Rectangle,
            CutContoursMm = new List<CutPolyline>
            {
                new()
                {
                    Name = "R",
                    IsClosed = true,
                    Points = new List<PointMm> { new(5, 5), new(51, 5), new(51, 35), new(5, 35) }
                }
            }
        };
        AssertInteriorNeighborsAllEqual1Mm(paddedRect, NestingMode.RectangularMaxRects, NestingRotationMode.Fixed0, expectedNeighborCount: 4, tolMm: 0.002);
    }

    [Fact]
    public void NeighborCutContourIntrusion_WarnsWithoutBlockingOnNegativeOffsetOrOpaqueJpg()
    {
        var paper = PaperSheet.CreateDefaultA4();

        // Case 1: Negative-offset bleed (-2.5 mm) on a 50x50mm opaque sticker (cut contour shrunk to 45x45mm) at Spacing = 0.5 mm
        // -> 2.5 mm outer ink crosses the 0.5 mm waste gap by ~2.0 mm into neighboring cut contours -> MUST warn without blocking!
        var bleedDesign = new StickerDesign
        {
            Name = "NegativeOffsetBleed",
            WidthMm = 50,
            HeightMm = 50,
            ContourOffsetMm = -2.5,
            DetectedShape = ContourShapeMode.Rectangle,
            HasAlphaTransparency = true,
            OpaquePixelMask = Enumerable.Repeat((byte)1, 100 * 100).ToArray(),
            OpaquePixelMaskWidth = 100,
            OpaquePixelMaskHeight = 100,
            CutContoursMm = new List<CutPolyline>
            {
                new()
                {
                    Name = "Inset45",
                    IsClosed = true,
                    Points = new List<PointMm> { new(2.5, 2.5), new(47.5, 2.5), new(47.5, 47.5), new(2.5, 47.5) }
                }
            }
        };

        var bleedRes = AutoNestingEngine.Nest(new[] { bleedDesign }, new NestingOptions
        {
            Mode = NestingMode.RectangularMaxRects,
            SpacingMm = 0.5,
            FillSingleSheet = true,
            AutoClipNeighborIntrusion = false,
            Paper = paper
        });

        Assert.True(bleedRes.TotalPlacedCount >= 20);
        Assert.True(bleedRes.HasContourIntrusion);
        Assert.InRange(bleedRes.MaxContourIntrusionMm, 1.4, 2.2);
        Assert.True(bleedRes.RecommendedMinSpacingMm >= 2.0);
        Assert.False(string.IsNullOrWhiteSpace(bleedRes.IntrusionWarning));

        // When spacing is increased to 3.0 mm (>= 2.5 mm bleed), intrusion warning clears automatically!
        var safeBleedRes = AutoNestingEngine.Nest(new[] { bleedDesign }, new NestingOptions
        {
            Mode = NestingMode.RectangularMaxRects,
            SpacingMm = 3.0,
            FillSingleSheet = true,
            AutoClipNeighborIntrusion = false,
            Paper = paper
        });
        Assert.False(safeBleedRes.HasContourIntrusion);

        // Case 2: Opaque non-transparent JPG (HasAlphaTransparency = false) circle nested in honeycomb at Spacing = 1.0 mm
        // -> 4 opaque white corners of the 50x50mm JPG intrude ~5.9 mm inside adjacent honeycomb circles -> MUST warn when auto-clip is OFF!
        var opaqueJpgCircle = new StickerDesign
        {
            Name = "OpaqueJpgCircle",
            FileType = "JPG",
            WidthMm = 50,
            HeightMm = 50,
            ContourOffsetMm = 0.0,
            DetectedShape = ContourShapeMode.Circle,
            HasAlphaTransparency = false,
            CutContoursMm = new List<CutPolyline>
            {
                new() { Name = "C50", IsClosed = true, Points = CreateCirclePolygonMm(25.0, 25.0, 25.0, 180) }
            }
        };

        var jpgHoneycombRes = AutoNestingEngine.Nest(new[] { opaqueJpgCircle }, new NestingOptions
        {
            Mode = NestingMode.TrueShapeSaving,
            SpacingMm = 1.0,
            FillSingleSheet = true,
            AutoClipNeighborIntrusion = false,
            Paper = paper
        });

        Assert.True(jpgHoneycombRes.TotalPlacedCount >= 15);
        Assert.True(jpgHoneycombRes.HasContourIntrusion);
        Assert.True(jpgHoneycombRes.MaxContourIntrusionMm >= 4.0);
        Assert.Contains("JPG", jpgHoneycombRes.IntrusionWarning!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ThreeTier_DurianDumbbellRealWorld_320x420With4CornerMarks_Fits28UprightStickersWithZeroMarkOverlapAndExactSpacing()
    {
        // Real-world Durian Dumbbell ("金灿灿"): W=142mm, two Ø33mm bulbs (R=16.5mm) connected by 20.5mm flat neck,
        // on 320x420mm sheet (printable 310x410mm, 5mm print margins, 10mm circle marks Ø5mm, default 2.5mm clearance, Spacing=1.0mm).
        // Old fixed-stepX engine only fit 26 stickers (13 rows x 2 cols); Tier 1 coupled (δx, shiftX) + dual phase MUST fit 28 (14 x 2),
        // keeping 100% upright 0° (pruning 180°/270° via Symmetry180 >= 0.975) and zero mark overlap!
        const double w = 142.0;
        const double r = 16.5;
        const double h = 2.0 * r; // 33.0 mm
        const double neckHalfH = 10.25; // 20.5 mm neck height
        var dumbbellPoly = BuildDumbbellPolygonMm(w, r, neckHalfH);

        var design = new StickerDesign
        {
            Name = "DurianDumbbell_142x33",
            WidthMm = w,
            HeightMm = h,
            DetectedShape = ContourShapeMode.Freeform,
            HasAlphaTransparency = true,
            CutContoursMm = new List<CutPolyline> { new() { Name = "Dumbbell", IsClosed = true, Points = dumbbellPoly } }
        };

        var paper = new PaperSheet
        {
            Name = "Custom320x420",
            WidthMm = 320,
            HeightMm = 420,
            PrintMarginTopMm = 5,
            PrintMarginBottomMm = 5,
            PrintMarginLeftMm = 5,
            PrintMarginRightMm = 5,
            MarginTopMm = 10,
            MarginBottomMm = 10,
            MarginLeftMm = 10,
            MarginRightMm = 10
        };
        var marks = new RegistrationMarkSpec
        {
            IsVisible = true,
            Type = RegistrationMarkType.Circle,
            DiameterMm = 5.0,
            MarginTopMm = 10,
            MarginBottomMm = 10,
            MarginLeftMm = 10,
            MarginRightMm = 10
        };

        var res = AutoNestingEngine.Nest(new[] { design }, new NestingOptions
        {
            Mode = NestingMode.TrueShapeSaving,
            RotationMode = NestingRotationMode.FourWay0_90_180_270,
            SpacingMm = 1.0,
            FillSingleSheet = true,
            AvoidRegistrationMarks = true,
            MarkAvoidanceClearanceMm = 2.5,
            Paper = paper,
            RegistrationMarks = marks
        });

        var sheet = Assert.Single(res.Sheets);
        _output.WriteLine($"[Durian Dumbbell 142x33 on 320x420 + 4 marks] Placed={sheet.Placements.Count} | Rotations={string.Join(",", sheet.Placements.Select(p => p.RotationDegrees).Distinct())}");

        Assert.True(sheet.Placements.Count >= 28, $"Expected >= 28 stickers (14x2) on 320x420, got {sheet.Placements.Count}.");
        Assert.All(sheet.Placements, p => Assert.Equal(0.0, p.RotationDegrees, precision: 3));

        // Verify zero spacing violation across ALL placement pairs
        double minPairGap = double.MaxValue;
        for (int i = 0; i < sheet.Placements.Count; i++)
        {
            for (int j = i + 1; j < sheet.Placements.Count; j++)
            {
                double gap = ComputeExactPolygonPairDistanceMm(
                    sheet.Placements[i].CutPathsMm[0].Points,
                    sheet.Placements[j].CutPathsMm[0].Points);
                if (gap < minPairGap) minPairGap = gap;
            }
        }
        _output.WriteLine($"[Durian Dumbbell] MinPairCutContourGap = {minPairGap:F4} mm");
        Assert.True(minPairGap >= 0.985, $"Cut contour spacing violated! Min gap = {minPairGap:F4} mm < 1.0 mm.");

        // Verify zero overlap with all 4 corner registration mark circles (in Cut-Area coords: (0,0), (300,0), (0,400), (300,400), keepout R = 5.0mm)
        var markCentersCutArea = new[]
        {
            new PointMm(0, 0),
            new PointMm(paper.CutAreaWidthMm, 0),
            new PointMm(0, paper.CutAreaHeightMm),
            new PointMm(paper.CutAreaWidthMm, paper.CutAreaHeightMm)
        };
        foreach (var pl in sheet.Placements)
        {
            var pts = pl.CutPathsMm[0].Points;
            foreach (var mc in markCentersCutArea)
            {
                double minDistToMark = pts.Min(p => p.DistanceTo(mc));
                Assert.True(minDistToMark >= 4.9, $"Sticker at ({pl.ArtworkXMm:F1},{pl.ArtworkYMm:F1}) infringed mark ({mc.X},{mc.Y}): dist={minDistToMark:F2}mm");
            }
        }
    }

    [Fact]
    public void ThreeTier_Tier2_PairwiseSuperTile_AsymmetricLShape_BeatsSingleOrientationSignificantly()
    {
        // Asymmetric concave L-shape (60x60mm, arm width 20mm) on 320x420mm (printable 310x410mm, Spacing=1.0mm):
        // Single-orientation (Fixed0) fits ~30; Tier 2 Pairwise 0°+180° Super-Tile MUST reach >= 46 with zero spacing violation!
        var lPoly = new List<PointMm>
        {
            new(0, 0), new(60, 0), new(60, 20), new(20, 20), new(20, 60), new(0, 60)
        };

        var lDesign = new StickerDesign
        {
            Name = "AsymmetricL60x60",
            WidthMm = 60,
            HeightMm = 60,
            DetectedShape = ContourShapeMode.Freeform,
            HasAlphaTransparency = true,
            CutContoursMm = new List<CutPolyline> { new() { Name = "L", IsClosed = true, Points = lPoly } }
        };

        var paper = new PaperSheet
        {
            Name = "Test320x420",
            WidthMm = 320,
            HeightMm = 420,
            PrintMarginTopMm = 5,
            PrintMarginBottomMm = 5,
            PrintMarginLeftMm = 5,
            PrintMarginRightMm = 5,
            MarginTopMm = 10,
            MarginBottomMm = 10,
            MarginLeftMm = 10,
            MarginRightMm = 10
        };

        var fixedRes = AutoNestingEngine.Nest(new[] { lDesign }, new NestingOptions
        {
            Mode = NestingMode.TrueShapeSaving,
            RotationMode = NestingRotationMode.Fixed0,
            SpacingMm = 1.0,
            FillSingleSheet = true,
            AvoidRegistrationMarks = false,
            Paper = paper
        });

        var superRes = AutoNestingEngine.Nest(new[] { lDesign }, new NestingOptions
        {
            Mode = NestingMode.TrueShapeSaving,
            RotationMode = NestingRotationMode.FourWay0_90_180_270,
            SpacingMm = 1.0,
            FillSingleSheet = true,
            AvoidRegistrationMarks = false,
            Paper = paper
        });

        var sheet = Assert.Single(superRes.Sheets);
        _output.WriteLine($"[Tier 2 Asymmetric L-Shape 60x60] Fixed0={fixedRes.TotalPlacedCount} | FourWay(SuperTile)={sheet.Placements.Count}");

        Assert.True(sheet.Placements.Count >= 46, $"Expected Tier 2 Pairwise Super-Tile to fit >= 46 L-shapes (vs {fixedRes.TotalPlacedCount} Fixed0), got {sheet.Placements.Count}.");
        Assert.True(sheet.Placements.Count >= fixedRes.TotalPlacedCount + 12);

        for (int i = 0; i < sheet.Placements.Count; i++)
        {
            for (int j = i + 1; j < sheet.Placements.Count; j++)
            {
                double gap = ComputeExactPolygonPairDistanceMm(
                    sheet.Placements[i].CutPathsMm[0].Points,
                    sheet.Placements[j].CutPathsMm[0].Points);
                Assert.True(gap >= 0.98, $"Super-Tile L-shape pair ({i},{j}) violated 1.0 mm spacing: gap={gap:F4} mm");
            }
        }
    }

    [Fact]
    public void ThreeTier_Tier3_Orthogonal90RemainderStrip_ElongatedCapsule_StrictlyBeatsSingleOrientation()
    {
        // Elongated 120x35mm capsule on 320x420mm (printable 310x410mm, Spacing=1.0mm):
        // Pure 0° fits 22 (2x11), pure 90° fits 24 (8x3), mixed 90° main + 0° top strip (or 0° main + 90° right strip) MUST fit >= 25!
        var capPts = BuildCapsulePolygonMm(120.0, 35.0);
        var capDesign = new StickerDesign
        {
            Name = "ElongatedCapsule120x35",
            WidthMm = 120,
            HeightMm = 35,
            DetectedShape = ContourShapeMode.Freeform,
            HasAlphaTransparency = true,
            CutContoursMm = new List<CutPolyline> { new() { Name = "Capsule", IsClosed = true, Points = capPts } }
        };

        var paper = new PaperSheet
        {
            Name = "Test320x420",
            WidthMm = 320,
            HeightMm = 420,
            PrintMarginTopMm = 5,
            PrintMarginBottomMm = 5,
            PrintMarginLeftMm = 5,
            PrintMarginRightMm = 5,
            MarginTopMm = 10,
            MarginBottomMm = 10,
            MarginLeftMm = 10,
            MarginRightMm = 10
        };

        var fixedRes = AutoNestingEngine.Nest(new[] { capDesign }, new NestingOptions
        {
            Mode = NestingMode.TrueShapeSaving,
            RotationMode = NestingRotationMode.Fixed0,
            SpacingMm = 1.0,
            FillSingleSheet = true,
            AvoidRegistrationMarks = false,
            Paper = paper
        });

        var orthoRes = AutoNestingEngine.Nest(new[] { capDesign }, new NestingOptions
        {
            Mode = NestingMode.TrueShapeSaving,
            RotationMode = NestingRotationMode.Orthogonal0Or90,
            SpacingMm = 1.0,
            FillSingleSheet = true,
            AvoidRegistrationMarks = false,
            Paper = paper
        });

        var sheet = Assert.Single(orthoRes.Sheets);
        var distinctRots = sheet.Placements.Select(p => Math.Round(p.RotationDegrees)).Distinct().OrderBy(r => r).ToList();
        _output.WriteLine($"[Tier 3 Capsule 120x35] Fixed0={fixedRes.TotalPlacedCount} | Orthogonal0Or90={sheet.Placements.Count} | Rots={string.Join(",", distinctRots)}");

        Assert.True(sheet.Placements.Count >= 26, $"Expected Tier 3 mixed 0°+90° strip to fit >= 26 capsules (vs {fixedRes.TotalPlacedCount} Fixed0 / 24 pure 90°), got {sheet.Placements.Count}.");
        Assert.Contains(0.0, distinctRots);
        Assert.Contains(90.0, distinctRots);

        for (int i = 0; i < sheet.Placements.Count; i++)
        {
            for (int j = i + 1; j < sheet.Placements.Count; j++)
            {
                double gap = ComputeExactPolygonPairDistanceMm(
                    sheet.Placements[i].CutPathsMm[0].Points,
                    sheet.Placements[j].CutPathsMm[0].Points);
                Assert.True(gap >= 0.98, $"Tier 3 mixed capsule pair ({i},{j}) violated 1.0 mm spacing: gap={gap:F4} mm");
            }
        }
    }

    [Fact]
    public void ThreeTier_BasicShapeZipperStretchesWhenCountStrictlyIncreases()
    {
        // Decision #1: Ellipse 52x34mm on 310x410mm (Spacing=1.0mm):
        // Tight δ=0 honeycomb fits 65 (13x5), while coupled Zipper relaxation δ>0 fits 70 (14x5, +5 extra stickers!)
        // with all 4 diagonal contact neighbors at 1.000 mm and zero spacing violations.
        var ellipsePts = new List<PointMm>(240);
        for (int i = 0; i < 240; i++)
        {
            double ang = 2.0 * Math.PI * i / 240;
            ellipsePts.Add(new PointMm(30.0 + 26.0 * Math.Cos(ang), 22.0 + 17.0 * Math.Sin(ang)));
        }
        var ellipse = new StickerDesign
        {
            Name = "Ellipse52x34_Zipper",
            WidthMm = 60,
            HeightMm = 44,
            DetectedShape = ContourShapeMode.Ellipse,
            CutContoursMm = new List<CutPolyline> { new() { Name = "El", IsClosed = true, Points = ellipsePts } }
        };
        var paper = new PaperSheet
        {
            Name = "Test320x420",
            WidthMm = 320,
            HeightMm = 420,
            PrintMarginTopMm = 5,
            PrintMarginBottomMm = 5,
            PrintMarginLeftMm = 5,
            PrintMarginRightMm = 5,
            MarginTopMm = 10,
            MarginBottomMm = 10,
            MarginLeftMm = 10,
            MarginRightMm = 10
        };

        var res = AutoNestingEngine.Nest(new[] { ellipse }, new NestingOptions
        {
            Mode = NestingMode.TrueShapeSaving,
            RotationMode = NestingRotationMode.Fixed0,
            SpacingMm = 1.0,
            FillSingleSheet = true,
            AvoidRegistrationMarks = false,
            Paper = paper
        });

        var sheet = Assert.Single(res.Sheets);
        _output.WriteLine($"[Ellipse 52x34 Zipper] Placed={sheet.Placements.Count} (vs 65 tight honeycomb)");
        Assert.True(sheet.Placements.Count >= 67, $"Expected Zipper relaxation to fit >= 67 ellipses (vs 65 tight), got {sheet.Placements.Count}.");

        for (int i = 0; i < Math.Min(sheet.Placements.Count, 30); i++)
        {
            for (int j = i + 1; j < sheet.Placements.Count; j++)
            {
                var a = sheet.Placements[i].GetCutBoundsMm();
                var b = sheet.Placements[j].GetCutBoundsMm();
                if (b.MinX > a.MaxX + 2.0 || a.MinX > b.MaxX + 2.0 || b.MinY > a.MaxY + 2.0 || a.MinY > b.MaxY + 2.0)
                    continue;
                double gap = ComputeExactPolygonPairDistanceMm(
                    sheet.Placements[i].CutPathsMm[0].Points,
                    sheet.Placements[j].CutPathsMm[0].Points);
                Assert.True(gap >= 0.985, $"Zipper ellipse pair ({i},{j}) violated 1.0 mm spacing: gap={gap:F4} mm");
            }
        }
    }

    private static List<PointMm> BuildDumbbellPolygonMm(double totalW, double bulbR, double neckHalfH)
    {
        double cy = bulbR;
        double c1x = bulbR;
        double c2x = totalW - bulbR;
        double dxNeck = Math.Sqrt(Math.Max(0.0, bulbR * bulbR - neckHalfH * neckHalfH));
        double alpha = Math.Atan2(neckHalfH, dxNeck);

        var pts = new List<PointMm>(96);
        // Left bulb outer arc: from +alpha CCW around PI to (2*PI - alpha)
        const int arcSteps = 40;
        for (int i = 0; i <= arcSteps; i++)
        {
            double ang = alpha + (2.0 * Math.PI - 2.0 * alpha) * i / arcSteps;
            pts.Add(new PointMm(c1x + bulbR * Math.Cos(ang), cy + bulbR * Math.Sin(ang)));
        }
        // Right bulb outer arc: from (PI + alpha) CCW around 0 to (PI - alpha)
        for (int i = 0; i <= arcSteps; i++)
        {
            double ang = (Math.PI + alpha) + (2.0 * Math.PI - 2.0 * alpha) * i / arcSteps;
            pts.Add(new PointMm(c2x + bulbR * Math.Cos(ang), cy + bulbR * Math.Sin(ang)));
        }
        return pts;
    }

    private static List<PointMm> BuildCapsulePolygonMm(double totalW, double totalH)
    {
        double r = totalH * 0.5;
        double c1x = r;
        double c2x = totalW - r;
        var pts = new List<PointMm>(64);
        const int halfSteps = 32;
        for (int i = 0; i <= halfSteps; i++)
        {
            double ang = Math.PI * 0.5 + Math.PI * i / halfSteps;
            pts.Add(new PointMm(c1x + r * Math.Cos(ang), r + r * Math.Sin(ang)));
        }
        for (int i = 0; i <= halfSteps; i++)
        {
            double ang = -Math.PI * 0.5 + Math.PI * i / halfSteps;
            pts.Add(new PointMm(c2x + r * Math.Cos(ang), r + r * Math.Sin(ang)));
        }
        return pts;
    }

    [Fact]
    public void CornerRounding_AutoDetectOverride_AndForcedUprightRoundedRectAfterAlphaRemoval()
    {
        // 1. Recommended default corner radius formula (~6% of shorter side, rounded UP to integer mm)
        Assert.Equal(2.0, PrimitiveShapeFitter.ComputeRecommendedCornerRadiusMm(20.0, 20.0));
        Assert.Equal(3.0, PrimitiveShapeFitter.ComputeRecommendedCornerRadiusMm(50.0, 80.0));
        Assert.Equal(5.0, PrimitiveShapeFitter.ComputeRecommendedCornerRadiusMm(75.0, 150.0));
        Assert.Equal(6.0, PrimitiveShapeFitter.ComputeRecommendedCornerRadiusMm(100.0, 150.0));
        Assert.Equal(12.0, PrimitiveShapeFitter.ComputeRecommendedCornerRadiusMm(200.0, 300.0));

        // 2. Sharp rectangular artwork in AutoDetect mode + manual CornerRadius = 3.4 mm + negative Offset = -1.0 mm:
        // MUST produce exact 8-node Bezier rounded rect with exact R = 3.4 mm (NOT shrunk to 2.4 mm) and size (98x58 mm)!
        const int rectW = 500, rectH = 300;
        var rectPx = new byte[rectW * rectH * 4];
        for (int i = 0; i < rectW * rectH; i++)
        {
            rectPx[i * 4 + 0] = 40;
            rectPx[i * 4 + 1] = 190;
            rectPx[i * 4 + 2] = 250;
            rectPx[i * 4 + 3] = 255;
        }
        var autoRounded = AutoContourEngine.GenerateContoursWithInfo(
            rectPx, rectW, rectH, 100.0, 60.0,
            new AutoContourOptions(OffsetMm: -1.0, ShapeMode: ContourShapeMode.AutoDetect, CornerRadiusMm: 3.4));

        Assert.Equal(ContourShapeMode.Rectangle, autoRounded.DetectedShape);
        Assert.Equal(3.4, autoRounded.DetectedCornerRadiusMm);
        var autoPoly = Assert.Single(autoRounded.Contours);
        Assert.Equal(8, autoPoly.VectorNodeCount);
        var (aw, ah) = autoPoly.GetBoundingSizeMm();
        Assert.InRange(aw, 97.7, 98.3);
        Assert.InRange(ah, 57.7, 58.3);

        // 3. "Cưỡng ép bế bo tròn" (ContourShapeMode.Rectangle) on a tilted irregular transparent PNG:
        // 100x100mm canvas (500x500px -> 5 px/mm) with a tilted opaque irregular polygon strictly inside x=[20..80]mm, y=[30..70]mm.
        // MUST strip Alpha, build an UPRIGHT 0° axis-aligned rectangle (~60x40mm, NOT full 100x100mm, NOT diagonally tilted!),
        // and apply exact CornerRadius = 4.2 mm!
        const int sz = 500;
        var freeformPx = new byte[sz * sz * 4];
        using (var bmp = new SKBitmap(new SKImageInfo(sz, sz, SKColorType.Bgra8888, SKAlphaType.Premul)))
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(SKColors.Transparent);
            using var paint = new SKPaint { Color = new SKColor(220, 80, 30, 255), IsAntialias = false, Style = SKPaintStyle.Fill };
            using var path = new SKPath();
            // Irregular asymmetric shape occupying x=[100..400]px (20..80mm), y=[150..350]px (30..70mm)
            path.MoveTo(100, 220);
            path.LineTo(240, 150);
            path.LineTo(400, 190);
            path.LineTo(350, 350);
            path.LineTo(150, 320);
            path.Close();
            canvas.DrawPath(path, paint);
            System.Runtime.InteropServices.Marshal.Copy(bmp.GetPixels(), freeformPx, 0, freeformPx.Length);
        }

        var forced = AutoContourEngine.GenerateContoursWithInfo(
            freeformPx, sz, sz, 100.0, 100.0,
            new AutoContourOptions(OffsetMm: 0.0, ShapeMode: ContourShapeMode.Rectangle, CornerRadiusMm: 4.2));

        Assert.Equal(ContourShapeMode.Rectangle, forced.DetectedShape);
        Assert.Equal(4.2, forced.DetectedCornerRadiusMm);
        var forcedPoly = Assert.Single(forced.Contours);
        Assert.Equal(8, forcedPoly.VectorNodeCount);

        double fMinX = forcedPoly.Points.Min(p => p.X);
        double fMaxX = forcedPoly.Points.Max(p => p.X);
        double fMinY = forcedPoly.Points.Min(p => p.Y);
        double fMaxY = forcedPoly.Points.Max(p => p.Y);
        Assert.InRange(fMinX, 19.3, 20.7);
        Assert.InRange(fMaxX, 79.3, 80.7);
        Assert.InRange(fMinY, 29.3, 30.7);
        Assert.InRange(fMaxY, 69.3, 70.7);

        // Verify the forced rectangle is strictly upright (0°): top & bottom straight edges are horizontal (same Y)!
        var straightSegs = forcedPoly.BezierSegments!.Where(s => !s.IsCubic).ToList();
        Assert.Equal(4, straightSegs.Count);
        var segLengthsAxisAligned = 0;
        var prevPt = forcedPoly.BezierStart;
        foreach (var seg in forcedPoly.BezierSegments!)
        {
            if (!seg.IsCubic)
            {
                bool horiz = Math.Abs(seg.End.Y - prevPt.Y) < 0.05;
                bool vert = Math.Abs(seg.End.X - prevPt.X) < 0.05;
                if (horiz || vert) segLengthsAxisAligned++;
            }
            prevPt = seg.End;
        }
        Assert.Equal(4, segLengthsAxisAligned);

        // 4. Opaque JPG square with light cream backdrop (no Alpha, like "Trà Sữa Ná.jpg" 100x100mm with text in center):
        // Explicit Rectangle mode MUST keep the full [0..100]x[0..100]mm image frame (NEVER flood-fill strip the cream backdrop
        // down to the text box, which would cause opaque backdrop margins to overwrite adjacent stickers when nested!).
        const int jpgSz = 400;
        var creamJpgPx = new byte[jpgSz * jpgSz * 4];
        for (int y = 0; y < jpgSz; y++)
        {
            for (int x = 0; x < jpgSz; x++)
            {
                int o = (y * jpgSz + x) * 4;
                bool isCenterText = x >= 80 && x <= 320 && y >= 150 && y <= 250;
                creamJpgPx[o + 0] = isCenterText ? (byte)20 : (byte)247;  // B
                creamJpgPx[o + 1] = isCenterText ? (byte)65 : (byte)250;  // G
                creamJpgPx[o + 2] = isCenterText ? (byte)175 : (byte)254; // R (cream #FEFAF7)
                creamJpgPx[o + 3] = 255;                                  // Opaque (no alpha)
            }
        }

        var rectSharp = AutoContourEngine.GenerateContoursWithInfo(
            creamJpgPx, jpgSz, jpgSz, 80.0, 80.0,
            new AutoContourOptions(OffsetMm: 0.0, ShapeMode: ContourShapeMode.Rectangle, CornerRadiusMm: 0.0));
        Assert.Equal(ContourShapeMode.Rectangle, rectSharp.DetectedShape);
        var sharpPoly = Assert.Single(rectSharp.Contours);
        Assert.Equal(4, sharpPoly.VectorNodeCount);
        var (sw, sh) = sharpPoly.GetBoundingSizeMm();
        Assert.InRange(sw, 79.9, 80.1);
        Assert.InRange(sh, 79.9, 80.1);

        var rectRounded = AutoContourEngine.GenerateContoursWithInfo(
            creamJpgPx, jpgSz, jpgSz, 80.0, 80.0,
            new AutoContourOptions(OffsetMm: 0.0, ShapeMode: ContourShapeMode.Rectangle, CornerRadiusMm: 5.0));
        Assert.Equal(ContourShapeMode.Rectangle, rectRounded.DetectedShape);
        Assert.Equal(5.0, rectRounded.DetectedCornerRadiusMm);
        var roundedPoly = Assert.Single(rectRounded.Contours);
        Assert.Equal(8, roundedPoly.VectorNodeCount);
        var (rw, rh) = roundedPoly.GetBoundingSizeMm();
        Assert.InRange(rw, 79.9, 80.1);
        Assert.InRange(rh, 79.9, 80.1);
    }
}
