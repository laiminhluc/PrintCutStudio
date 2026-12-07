using System.Windows;
using System.Windows.Threading;
using PrintCutStudio.App.ViewModels;
using PrintCutStudio.Core.Models;
using PrintCutStudio.Drivers.Export;
using SkiaSharp;
using SkiaSharp.Views.Desktop;

namespace PrintCutStudio.App.Views;

public partial class CutOrderPreviewWindow : Window
{
    private readonly CutOrderPreviewViewModel _vm;
    private readonly DispatcherTimer _playbackTimer;
    private SKBitmap? _printedSheetSnapshot;

    public CutOrderPreviewWindow(CutOrderPreviewViewModel viewModel)
    {
        InitializeComponent();
        _vm = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        DataContext = _vm;

        _printedSheetSnapshot = BuildPrintedSheetSnapshot(_vm.SourcePaper, _vm.SourceMarks, _vm.SourceSheet, _vm.ArtworkAssets);

        _playbackTimer = new DispatcherTimer();
        _playbackTimer.Tick += (_, _) => _vm.AdvanceSimulationTick();

        _vm.SimulationRenderRequested += (_, _) =>
        {
            PreviewCanvas.InvalidateVisual();
            PlacementGuideCanvas.InvalidateVisual();
        };
        _vm.PlaybackStateChanged += (_, _) => SyncPlaybackTimer();
        Closed += (_, _) =>
        {
            _playbackTimer.Stop();
            _printedSheetSnapshot?.Dispose();
            _printedSheetSnapshot = null;
        };
    }

    private static SKBitmap? BuildPrintedSheetSnapshot(
        PaperSheet paper,
        RegistrationMarkSpec marks,
        NestedSheet? sourceSheet,
        IReadOnlyDictionary<Guid, ArtworkRenderAsset>? artworkAssets)
    {
        if (paper.WidthMm <= 1 || paper.HeightMm <= 1)
            return null;

        // High-detail snapshot (~90% original fidelity: 2200px max edge, full-res bitmap/vector artwork, bicubic filter)
        // Disposed immediately when the preview dialog closes so zero RAM is retained.
        const float maxEdgePx = 2200f;
        float pxPerMm = (float)(maxEdgePx / Math.Max(paper.WidthMm, paper.HeightMm));
        int bmpW = Math.Max(32, (int)Math.Round(paper.WidthMm * pxPerMm));
        int bmpH = Math.Max(32, (int)Math.Round(paper.HeightMm * pxPerMm));

        var bitmap = new SKBitmap(bmpW, bmpH, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.White);

        // 1. Render actual arranged sticker artwork 1:1 from Main Canvas placements at high quality (zero mutation of Main Canvas!)
        if (sourceSheet != null && artworkAssets != null && sourceSheet.Placements.Count > 0)
        {
            using var hqPaint = new SKPaint
            {
                IsAntialias = true,
                FilterQuality = SKFilterQuality.High
            };

            foreach (var placement in sourceSheet.Placements)
            {
                if (!artworkAssets.TryGetValue(placement.DesignId, out var asset))
                    continue;

                PrintPdfExporter.DrawPlacementArtwork(
                    canvas,
                    paper,
                    placement,
                    asset,
                    pxPerMm,
                    originScreenX: 0f,
                    originScreenY: bmpH,
                    highQuality: true,
                    reusablePaint: hqPaint);
            }
        }

        // 2. Render exact 4 black registration marks (Circle Ø5mm or Corner-L brackets)
        if (marks.IsVisible)
        {
            PrintPdfExporter.DrawRegistrationMarks(
                canvas,
                paper,
                marks,
                pxPerMm,
                originScreenX: 0f,
                originScreenY: bmpH);
        }

        // 3. Subtle sheet border
        using var border = new SKPaint
        {
            Color = new SKColor(0x64, 0x74, 0x8B),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 2f
        };
        canvas.DrawRect(new SKRect(1, 1, bmpW - 1, bmpH - 1), border);

        return bitmap;
    }

    private void SyncPlaybackTimer()
    {
        if (!_vm.IsPlaying)
        {
            _playbackTimer.Stop();
            return;
        }

        double baseMs = _vm.TotalSteps > 120 ? 60.0 : (_vm.TotalSteps > 40 ? 150.0 : 320.0);
        double intervalMs = Math.Clamp(baseMs / Math.Max(0.25, _vm.SelectedSpeedMultiplier), 16.0, 900.0);
        _playbackTimer.Interval = TimeSpan.FromMilliseconds(intervalMs);
        if (!_playbackTimer.IsEnabled)
            _playbackTimer.Start();
    }

    private void OnAcceptCutClick(object sender, RoutedEventArgs e)
    {
        // Safety guard: warn + confirm when carriage width exceeds machine MaxCarriageWidthMm, while still allowing intentional override
        if (_vm.IsExceedingCarriageWidth)
        {
            var confirm = MessageBox.Show(
                $"{_vm.CarriageWidthWarningText}\n\nBạn có chắc chắn vẫn muốn gửi lệnh cắt này xuống máy '{_vm.ProfileName}' không?",
                "Cảnh báo vượt khổ thanh dao máy cắt",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (confirm != MessageBoxResult.Yes)
                return;
        }

        _playbackTimer.Stop();
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        _playbackTimer.Stop();
        DialogResult = false;
        Close();
    }

    /// <summary>
    /// Left Pane: Clean Cut-Order Simulation always oriented in Physical Feed View
    /// (Bottom edge = Leading edge entering cutter X=0, Bottom-Right = Home / Mark #1 (0,0)).
    /// </summary>
    private void OnPaintPreviewSurface(object? sender, SKPaintSurfaceEventArgs e)
    {
        var canvas = e.Surface.Canvas;
        int w = e.Info.Width;
        int h = e.Info.Height;
        canvas.Clear(new SKColor(0x18, 0x1D, 0x26));

        var mPaper = _vm.MachinePaper;
        if (mPaper.WidthMm <= 1 || mPaper.HeightMm <= 1 || w < 20 || h < 20)
            return;

        // Physical Feed View dimensions: Horizontal = carriage Y (mPaper.HeightMm), Vertical = feed X (mPaper.WidthMm)
        double dispW = mPaper.HeightMm;
        double dispH = mPaper.WidthMm;
        double dispMLeft = mPaper.MarginTopMm;
        double dispMBottom = mPaper.MarginLeftMm;
        double dispCutW = mPaper.CutAreaHeightMm;
        double dispCutH = mPaper.CutAreaWidthMm;

        float pad = 32f;
        float scale = (float)Math.Min((w - pad * 2) / dispW, (h - pad * 2) / dispH);
        float sheetPxW = (float)(dispW * scale);
        float sheetPxH = (float)(dispH * scale);
        float originX = (w - sheetPxW) * 0.5f;
        float originY = (h + sheetPxH) * 0.5f; // Y-up bottom-left of Physical Feed View

        float ToX(double sheetXMm) => originX + (float)(sheetXMm * scale);
        float ToY(double sheetYMm) => originY - (float)(sheetYMm * scale);

        PointMm MachineCutToFeedDisplay(PointMm mPt)
            => new(dispCutW - mPt.Y, mPt.X);

        // 1. White sheet & border
        var sheetRect = new SKRect(originX, originY - sheetPxH, originX + sheetPxW, originY);
        using (var bg = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Fill })
            canvas.DrawRect(sheetRect, bg);
        using (var border = new SKPaint { Color = new SKColor(0x47, 0x55, 0x69), Style = SKPaintStyle.Stroke, StrokeWidth = 1.5f })
            canvas.DrawRect(sheetRect, border);

        // 2. Cut area dashed frame + 4 black registration marks
        var cutRect = new SKRect(ToX(dispMLeft), ToY(dispMBottom + dispCutH), ToX(dispMLeft + dispCutW), ToY(dispMBottom));
        using (var cutBorder = new SKPaint
        {
            Color = new SKColor(0x3B, 0x82, 0xF6, 0x70),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1f,
            PathEffect = SKPathEffect.CreateDash(new[] { 5f, 4f }, 0)
        })
        {
            canvas.DrawRect(cutRect, cutBorder);
        }

        using (var markPaint = new SKPaint { Color = SKColors.Black, Style = SKPaintStyle.Fill, IsAntialias = true })
        {
            float mr = Math.Max(2.8f, 2.5f * scale);
            canvas.DrawCircle(ToX(dispMLeft), ToY(dispMBottom), mr, markPaint);
            canvas.DrawCircle(ToX(dispMLeft + dispCutW), ToY(dispMBottom), mr, markPaint);
            canvas.DrawCircle(ToX(dispMLeft + dispCutW), ToY(dispMBottom + dispCutH), mr, markPaint);
            canvas.DrawCircle(ToX(dispMLeft), ToY(dispMBottom + dispCutH), mr, markPaint);
        }

        // 3. Optional Strip Mode horizontal band dividers (stepping up from leading edge X=0)
        if (_vm.SelectedMode == CutOrderMode.StripMode && _vm.StripWidthMm >= 20.0)
        {
            using var stripPaint = new SKPaint
            {
                Color = new SKColor(0x0E, 0xA5, 0xE9, 0x66),
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 1.2f,
                PathEffect = SKPathEffect.CreateDash(new[] { 6f, 4f }, 0)
            };
            bool forwardX = _vm.SelectedStartCorner is CutStartCorner.LeadingHome or CutStartCorner.LeadingFar;
            double feedSpan = mPaper.CutAreaWidthMm;
            for (double sx = _vm.StripWidthMm; sx < feedSpan - 0.5; sx += _vm.StripWidthMm)
            {
                double mx = forwardX ? sx : (feedSpan - sx);
                var pA = MachineCutToFeedDisplay(new PointMm(mx, 0));
                var pB = MachineCutToFeedDisplay(new PointMm(mx, mPaper.CutAreaHeightMm));
                canvas.DrawLine(ToX(dispMLeft + pA.X), ToY(dispMBottom + pA.Y), ToX(dispMLeft + pB.X), ToY(dispMBottom + pB.Y), stripPaint);
            }
        }

        // 4. Cut Paths (upcoming vs completed) + dashed amber Pen-Up travel lines
        var result = _vm.OptimizationResult;
        var paths = result.OrderedPaths;
        int currentStep = Math.Clamp(_vm.CurrentStep, 0, paths.Count);

        using var upcomingPaint = new SKPaint
        {
            Color = new SKColor(0xE5, 0x25, 0x2A, 0x55),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1.2f,
            IsAntialias = true
        };
        using var donePaint = new SKPaint
        {
            Color = new SKColor(0x1D, 0x4E, 0xD8),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 2.0f,
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round,
            IsAntialias = true
        };
        using var activePaint = new SKPaint
        {
            Color = new SKColor(0x06, 0xB6, 0xD4),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 2.8f,
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round,
            IsAntialias = true
        };
        using var travelPaint = new SKPaint
        {
            Color = new SKColor(0xF5, 0x9E, 0x0B, 0xB0),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1.2f,
            PathEffect = SKPathEffect.CreateDash(new[] { 4f, 3f }, 0),
            IsAntialias = true
        };
        using var badgeText = new SKPaint
        {
            Color = new SKColor(0x0F, 0x17, 0x2A),
            TextSize = 10.5f,
            IsAntialias = true,
            Typeface = SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Bold)
        };

        void DrawPolyline(CutPolyline poly, SKPaint paint)
        {
            if (poly.Points.Count < 2) return;
            using var sk = new SKPath();
            var d0 = MachineCutToFeedDisplay(poly.Points[0]);
            sk.MoveTo(ToX(dispMLeft + d0.X), ToY(dispMBottom + d0.Y));
            for (int k = 1; k < poly.Points.Count; k++)
            {
                var dk = MachineCutToFeedDisplay(poly.Points[k]);
                sk.LineTo(ToX(dispMLeft + dk.X), ToY(dispMBottom + dk.Y));
            }
            if (poly.IsClosed)
                sk.Close();
            canvas.DrawPath(sk, paint);
        }

        for (int i = currentStep; i < paths.Count; i++)
            DrawPolyline(paths[i], upcomingPaint);

        var penDisplay = MachineCutToFeedDisplay(result.StartPointMm);
        bool drawNumbers = paths.Count <= 90;

        for (int i = 0; i < currentStep; i++)
        {
            var poly = paths[i];
            if (poly.Points.Count < 2) continue;
            var entryDisplay = MachineCutToFeedDisplay(poly.Points[0]);

            canvas.DrawLine(
                ToX(dispMLeft + penDisplay.X), ToY(dispMBottom + penDisplay.Y),
                ToX(dispMLeft + entryDisplay.X), ToY(dispMBottom + entryDisplay.Y),
                travelPaint);

            bool isLatest = i == currentStep - 1;
            DrawPolyline(poly, isLatest ? activePaint : donePaint);

            if (drawNumbers)
                canvas.DrawText($"{i + 1}", ToX(dispMLeft + entryDisplay.X) + 3f, ToY(dispMBottom + entryDisplay.Y) - 3f, badgeText);

            penDisplay = poly.IsClosed ? entryDisplay : MachineCutToFeedDisplay(poly.Points[^1]);
        }

        // 5. Start-corner marker (green dot) & live blade head position (orange dot)
        var startDisplay = MachineCutToFeedDisplay(result.StartPointMm);
        using (var homePaint = new SKPaint { Color = new SKColor(0x16, 0xA3, 0x4A), Style = SKPaintStyle.Fill, IsAntialias = true })
            canvas.DrawCircle(ToX(dispMLeft + startDisplay.X), ToY(dispMBottom + startDisplay.Y), 5.5f, homePaint);

        if (currentStep > 0)
        {
            using var bladePaint = new SKPaint { Color = new SKColor(0xEA, 0x58, 0x0C), Style = SKPaintStyle.Fill, IsAntialias = true };
            using var bladeRing = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Stroke, StrokeWidth = 2f, IsAntialias = true };
            float bx = ToX(dispMLeft + penDisplay.X);
            float by = ToY(dispMBottom + penDisplay.Y);
            canvas.DrawCircle(bx, by, 6f, bladePaint);
            canvas.DrawCircle(bx, by, 6f, bladeRing);
        }

        // 6. Top / Bottom Physical Feed Guide Labels
        using var edgeLabel = new SKPaint
        {
            Color = new SKColor(0xCB, 0xD5, 0xE1),
            TextSize = 11f,
            IsAntialias = true,
            Typeface = SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Bold)
        };
        string topLbl = $"Cuối tờ ({dispW:0.#}×{dispH:0.#} mm)";
        string botLbl = "▼ ĐẦU TỜ VÀO MÁY TRƯỚC (X=0) · Góc vào: Dưới-Phải";
        canvas.DrawText(topLbl, originX + (sheetPxW - edgeLabel.MeasureText(topLbl)) * 0.5f, originY - sheetPxH - 9f, edgeLabel);
        canvas.DrawText(botLbl, originX + (sheetPxW - edgeLabel.MeasureText(botLbl)) * 0.5f, originY + 17f, edgeLabel);
    }

    /// <summary>
    /// Right Pane: Live Printed-Sheet Placement Guide showing the REAL sticker artwork snapshot from the Canvas
    /// rotated to match the selected feed orientation + bold downward arrows showing exact loading into the cutter!
    /// </summary>
    private void OnPaintPlacementGuideSurface(object? sender, SKPaintSurfaceEventArgs e)
    {
        var canvas = e.Surface.Canvas;
        int w = e.Info.Width;
        int h = e.Info.Height;
        canvas.Clear(new SKColor(0x14, 0x18, 0x21));

        var snap = _printedSheetSnapshot;
        if (snap == null || w < 30 || h < 40)
            return;

        int cwDeg = _vm.VisualSheetCwDegrees;
        bool swapped = cwDeg is 90 or 270;
        float rotatedW = swapped ? snap.Height : snap.Width;
        float rotatedH = swapped ? snap.Width : snap.Height;

        float topPad = 24f;
        float sidePad = 20f;
        float bottomGuideBand = 58f; // dedicated space for bold green downward feed arrows & label

        float availW = Math.Max(20f, w - sidePad * 2f);
        float availH = Math.Max(20f, h - topPad - bottomGuideBand);
        float scale = Math.Min(availW / rotatedW, availH / rotatedH);

        float drawW = rotatedW * scale;
        float drawH = rotatedH * scale;
        float cx = w * 0.5f;
        float cy = topPad + availH * 0.5f;
        float sheetLeft = cx - drawW * 0.5f;
        float sheetTop = cy - drawH * 0.5f;
        float sheetRight = sheetLeft + drawW;
        float sheetBottom = sheetTop + drawH;

        // 1. Subtle drop shadow + rotated actual printed sheet artwork snapshot
        using (var shadow = new SKPaint { Color = new SKColor(0, 0, 0, 110), Style = SKPaintStyle.Fill })
            canvas.DrawRect(new SKRect(sheetLeft + 3f, sheetTop + 4f, sheetRight + 3f, sheetBottom + 4f), shadow);

        canvas.Save();
        canvas.Translate(cx, cy);
        canvas.RotateDegrees(cwDeg);
        float srcDrawW = snap.Width * scale;
        float srcDrawH = snap.Height * scale;
        using (var imgPaint = new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.High })
        {
            canvas.DrawBitmap(snap, new SKRect(-srcDrawW * 0.5f, -srcDrawH * 0.5f, srcDrawW * 0.5f, srcDrawH * 0.5f), imgPaint);
        }
        canvas.Restore();

        // 2. Highlight leading edge (bottom) in bright green & Home corner (Bottom-Right)
        var accentColor = _vm.IsExceedingCarriageWidth
            ? new SKColor(0xEF, 0x44, 0x44)
            : new SKColor(0x22, 0xC5, 0x5E);

        using (var leadLine = new SKPaint { Color = accentColor, Style = SKPaintStyle.Stroke, StrokeWidth = 3f, IsAntialias = true })
            canvas.DrawLine(sheetLeft, sheetBottom, sheetRight, sheetBottom, leadLine);

        using (var homeDot = new SKPaint { Color = new SKColor(0x16, 0xA3, 0x4A), Style = SKPaintStyle.Fill, IsAntialias = true })
        using (var homeRing = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Stroke, StrokeWidth = 1.8f, IsAntialias = true })
        {
            canvas.DrawCircle(sheetRight - 6f, sheetBottom - 6f, 5.5f, homeDot);
            canvas.DrawCircle(sheetRight - 6f, sheetBottom - 6f, 5.5f, homeRing);
        }

        // 3. Top caption ("KHAY GIẤY PHÍA TRÊN")
        using var mutedLbl = new SKPaint
        {
            Color = new SKColor(0x94, 0xA3, 0xB8),
            TextSize = 10.5f,
            IsAntialias = true,
            Typeface = SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Bold)
        };
        string topCaption = "KHAY GIẤY PHÍA TRÊN (MẶT IN NGỬA LÊN)";
        canvas.DrawText(topCaption, cx - mutedLbl.MeasureText(topCaption) * 0.5f, topPad - 8f, mutedLbl);

        // 4. Three bold downward feed arrows pointing into the cutter slot
        float arrowTop = sheetBottom + 6f;
        float arrowBot = Math.Min(h - 22f, sheetBottom + 27f);
        if (arrowBot > arrowTop + 6f)
        {
            using var arrowPaint = new SKPaint
            {
                Color = accentColor,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 2.6f,
                StrokeCap = SKStrokeCap.Round,
                StrokeJoin = SKStrokeJoin.Round,
                IsAntialias = true
            };

            float span = Math.Max(40f, drawW * 0.56f);
            float[] xs = { cx - span * 0.5f, cx, cx + span * 0.5f };
            foreach (float ax in xs)
            {
                canvas.DrawLine(ax, arrowTop, ax, arrowBot, arrowPaint);
                canvas.DrawLine(ax - 5.5f, arrowBot - 6f, ax, arrowBot, arrowPaint);
                canvas.DrawLine(ax + 5.5f, arrowBot - 6f, ax, arrowBot, arrowPaint);
            }
        }

        using var feedLbl = new SKPaint
        {
            Color = accentColor,
            TextSize = 11f,
            IsAntialias = true,
            Typeface = SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Bold)
        };
        string botCaption = "▼ ĐƯA MÉP NÀY VÀO MÁY TRƯỚC (Home: Dưới-Phải)";
        canvas.DrawText(botCaption, cx - feedLbl.MeasureText(botCaption) * 0.5f, h - 7f, feedLbl);
    }
}
