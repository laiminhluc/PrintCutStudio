using System.Windows;
using System.Windows.Threading;
using PrintCutStudio.App.ViewModels;
using PrintCutStudio.Core.Models;
using SkiaSharp;
using SkiaSharp.Views.Desktop;

namespace PrintCutStudio.App.Views;

public partial class CutOrderPreviewWindow : Window
{
    private readonly CutOrderPreviewViewModel _vm;
    private readonly DispatcherTimer _playbackTimer;

    public CutOrderPreviewWindow(CutOrderPreviewViewModel viewModel)
    {
        InitializeComponent();
        _vm = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        DataContext = _vm;

        _playbackTimer = new DispatcherTimer();
        _playbackTimer.Tick += (_, _) => _vm.AdvanceSimulationTick();

        _vm.SimulationRenderRequested += (_, _) => PreviewCanvas.InvalidateVisual();
        _vm.PlaybackStateChanged += (_, _) => SyncPlaybackTimer();
        Closed += (_, _) => _playbackTimer.Stop();
    }

    private void SyncPlaybackTimer()
    {
        if (!_vm.IsPlaying)
        {
            _playbackTimer.Stop();
            return;
        }

        // Adaptive interval so 10-path jobs feel clear and 500-path jobs still animate smoothly
        double baseMs = _vm.TotalSteps > 120 ? 60.0 : (_vm.TotalSteps > 40 ? 150.0 : 320.0);
        double intervalMs = Math.Clamp(baseMs / Math.Max(0.25, _vm.SelectedSpeedMultiplier), 16.0, 900.0);
        _playbackTimer.Interval = TimeSpan.FromMilliseconds(intervalMs);
        if (!_playbackTimer.IsEnabled)
            _playbackTimer.Start();
    }

    private void OnAcceptCutClick(object sender, RoutedEventArgs e)
    {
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

    private void OnPaintPreviewSurface(object? sender, SKPaintSurfaceEventArgs e)
    {
        var canvas = e.Surface.Canvas;
        int w = e.Info.Width;
        int h = e.Info.Height;
        canvas.Clear(new SKColor(0x18, 0x1D, 0x26));

        var displayPaper = _vm.DisplayPaper;
        if (displayPaper.WidthMm <= 1 || displayPaper.HeightMm <= 1 || w < 20 || h < 20)
            return;

        float pad = 30f;
        float scale = (float)Math.Min((w - pad * 2) / displayPaper.WidthMm, (h - pad * 2) / displayPaper.HeightMm);
        float sheetPxW = (float)(displayPaper.WidthMm * scale);
        float sheetPxH = (float)(displayPaper.HeightMm * scale);
        float originX = (w - sheetPxW) * 0.5f;
        float originY = (h + sheetPxH) * 0.5f; // Y-up bottom-left of upright display paper

        float ToX(double sheetXMm) => originX + (float)(sheetXMm * scale);
        float ToY(double sheetYMm) => originY - (float)(sheetYMm * scale);

        double mLeft = displayPaper.MarginLeftMm;
        double mBottom = displayPaper.MarginBottomMm;
        double cutW = displayPaper.CutAreaWidthMm;
        double cutH = displayPaper.CutAreaHeightMm;

        // Exact inverse of ProfileCommandGenerator.NormalizeJobForFeedAxis so the preview stands UPRIGHT
        // matching the Main Canvas & physical sheet in the operator's hands while reflecting 1:1 machine order!
        PointMm MachineCutToDisplayCut(PointMm mPt)
        {
            if (_vm.RotatedCcw)
                return new PointMm(mPt.Y, cutH - mPt.X);
            if (_vm.RotatedCw)
                return new PointMm(cutW - mPt.Y, mPt.X);
            return mPt;
        }

        // 1. White upright sheet & border
        var sheetRect = new SKRect(originX, originY - sheetPxH, originX + sheetPxW, originY);
        using (var bg = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Fill })
            canvas.DrawRect(sheetRect, bg);
        using (var border = new SKPaint { Color = new SKColor(0x47, 0x55, 0x69), Style = SKPaintStyle.Stroke, StrokeWidth = 1.5f })
            canvas.DrawRect(sheetRect, border);

        // 2. Cut area dashed frame + 4 black registration marks
        var cutRect = new SKRect(ToX(mLeft), ToY(mBottom + cutH), ToX(mLeft + cutW), ToY(mBottom));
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
            canvas.DrawCircle(ToX(mLeft), ToY(mBottom), mr, markPaint);
            canvas.DrawCircle(ToX(mLeft + cutW), ToY(mBottom), mr, markPaint);
            canvas.DrawCircle(ToX(mLeft + cutW), ToY(mBottom + cutH), mr, markPaint);
            canvas.DrawCircle(ToX(mLeft), ToY(mBottom + cutH), mr, markPaint);
        }

        // 3. Optional Strip Mode band dividers (horizontal on upright rotated sheet, vertical when unrotated)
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
            double feedSpan = _vm.MachinePaper.CutAreaWidthMm;
            for (double sx = _vm.StripWidthMm; sx < feedSpan - 0.5; sx += _vm.StripWidthMm)
            {
                double mx = forwardX ? sx : (feedSpan - sx);
                var pA = MachineCutToDisplayCut(new PointMm(mx, 0));
                var pB = MachineCutToDisplayCut(new PointMm(mx, _vm.MachinePaper.CutAreaHeightMm));
                canvas.DrawLine(ToX(mLeft + pA.X), ToY(mBottom + pA.Y), ToX(mLeft + pB.X), ToY(mBottom + pB.Y), stripPaint);
            }
        }

        // 4. Draw Cut Paths (upcoming vs completed) + dashed amber Pen-Up travel lines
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
            var d0 = MachineCutToDisplayCut(poly.Points[0]);
            sk.MoveTo(ToX(mLeft + d0.X), ToY(mBottom + d0.Y));
            for (int k = 1; k < poly.Points.Count; k++)
            {
                var dk = MachineCutToDisplayCut(poly.Points[k]);
                sk.LineTo(ToX(mLeft + dk.X), ToY(mBottom + dk.Y));
            }
            if (poly.IsClosed)
                sk.Close();
            canvas.DrawPath(sk, paint);
        }

        // Upcoming paths first (underneath)
        for (int i = currentStep; i < paths.Count; i++)
            DrawPolyline(paths[i], upcomingPaint);

        // Pen-Up travel jumps & completed paths up to currentStep
        var penDisplay = MachineCutToDisplayCut(result.StartPointMm);
        bool drawNumbers = paths.Count <= 90;

        for (int i = 0; i < currentStep; i++)
        {
            var poly = paths[i];
            if (poly.Points.Count < 2) continue;
            var entryDisplay = MachineCutToDisplayCut(poly.Points[0]);

            canvas.DrawLine(
                ToX(mLeft + penDisplay.X), ToY(mBottom + penDisplay.Y),
                ToX(mLeft + entryDisplay.X), ToY(mBottom + entryDisplay.Y),
                travelPaint);

            bool isLatest = i == currentStep - 1;
            DrawPolyline(poly, isLatest ? activePaint : donePaint);

            if (drawNumbers)
                canvas.DrawText($"{i + 1}", ToX(mLeft + entryDisplay.X) + 3f, ToY(mBottom + entryDisplay.Y) - 3f, badgeText);

            penDisplay = poly.IsClosed ? entryDisplay : MachineCutToDisplayCut(poly.Points[^1]);
        }

        // 5. Start-corner marker (green dot) & live blade head position (orange dot)
        var startDisplay = MachineCutToDisplayCut(result.StartPointMm);
        using (var homePaint = new SKPaint { Color = new SKColor(0x16, 0xA3, 0x4A), Style = SKPaintStyle.Fill, IsAntialias = true })
            canvas.DrawCircle(ToX(mLeft + startDisplay.X), ToY(mBottom + startDisplay.Y), 5.5f, homePaint);

        if (currentStep > 0)
        {
            using var bladePaint = new SKPaint { Color = new SKColor(0xEA, 0x58, 0x0C), Style = SKPaintStyle.Fill, IsAntialias = true };
            using var bladeRing = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Stroke, StrokeWidth = 2f, IsAntialias = true };
            float bx = ToX(mLeft + penDisplay.X);
            float by = ToY(mBottom + penDisplay.Y);
            canvas.DrawCircle(bx, by, 6f, bladePaint);
            canvas.DrawCircle(bx, by, 6f, bladeRing);
        }

        // 6. Clear Leading-edge / Trailing-edge guide labels matching upright paper orientation
        using var edgeLabel = new SKPaint
        {
            Color = new SKColor(0xCB, 0xD5, 0xE1),
            TextSize = 11f,
            IsAntialias = true,
            Typeface = SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Bold)
        };
        if (_vm.RotatedCcw)
        {
            string topLbl = "▲ ĐẦU TỜ VÀO MÁY TRƯỚC (X=0)";
            string botLbl = $"Cuối tờ ({displayPaper.WidthMm:0.#}×{displayPaper.HeightMm:0.#} mm)";
            canvas.DrawText(topLbl, originX + (sheetPxW - edgeLabel.MeasureText(topLbl)) * 0.5f, originY - sheetPxH - 8f, edgeLabel);
            canvas.DrawText(botLbl, originX + (sheetPxW - edgeLabel.MeasureText(botLbl)) * 0.5f, originY + 16f, edgeLabel);
        }
        else if (_vm.RotatedCw)
        {
            string topLbl = $"Cuối tờ ({displayPaper.WidthMm:0.#}×{displayPaper.HeightMm:0.#} mm)";
            string botLbl = "▼ ĐẦU TỜ VÀO MÁY TRƯỚC (X=0) · Góc vào: Dưới-Phải";
            canvas.DrawText(topLbl, originX + (sheetPxW - edgeLabel.MeasureText(topLbl)) * 0.5f, originY - sheetPxH - 8f, edgeLabel);
            canvas.DrawText(botLbl, originX + (sheetPxW - edgeLabel.MeasureText(botLbl)) * 0.5f, originY + 16f, edgeLabel);
        }
        else
        {
            canvas.DrawText("Đầu tờ (X=0)", originX, originY + 16f, edgeLabel);
            string endLbl = $"Cuối tờ ({displayPaper.WidthMm:0.#} mm)";
            canvas.DrawText(endLbl, originX + sheetPxW - edgeLabel.MeasureText(endLbl), originY + 16f, edgeLabel);
        }
    }
}
