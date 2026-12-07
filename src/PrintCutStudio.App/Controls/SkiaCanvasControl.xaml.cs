using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PrintCutStudio.Core.Models;
using PrintCutStudio.Core.Services;
using PrintCutStudio.Drivers.Export;
using SkiaSharp;
using SkiaSharp.Views.Desktop;

namespace PrintCutStudio.App.Controls;

public partial class SkiaCanvasControl : UserControl
{
    private const float RulerThickness = 28f;
    private const double BasePixelsPerMmAt100Percent = 96.0 / 25.4;

    private double _pixelsPerMm = 3.0;
    private float _originScreenX = 80f;
    private float _originScreenY = 520f;
    private bool _hasInitialFit;

    private bool _isPanning;
    private Point _lastMouseDip;
    private Point? _hoverMouseDip;

    // Offscreen scene cache: prevents re-rendering 1,500+ stickers on every mouse-move (ruler crosshair update)
    private SKBitmap? _cachedSceneBitmap;
    private bool _sceneDirty = true;
    private int _cachedPixelW;
    private int _cachedPixelH;

    public static readonly DependencyProperty CutJobProperty =
        DependencyProperty.Register(nameof(CutJob), typeof(CutJob), typeof(SkiaCanvasControl),
            new PropertyMetadata(null, OnRenderPropertyChanged));

    public static readonly DependencyProperty ActiveSheetProperty =
        DependencyProperty.Register(nameof(ActiveSheet), typeof(NestedSheet), typeof(SkiaCanvasControl),
            new PropertyMetadata(null, OnRenderPropertyChanged));

    public static readonly DependencyProperty ArtworkAssetsProperty =
        DependencyProperty.Register(nameof(ArtworkAssets), typeof(IReadOnlyDictionary<Guid, ArtworkRenderAsset>), typeof(SkiaCanvasControl),
            new PropertyMetadata(null, OnRenderPropertyChanged));

    public static readonly DependencyProperty ShowArtworkProperty =
        DependencyProperty.Register(nameof(ShowArtwork), typeof(bool), typeof(SkiaCanvasControl),
            new PropertyMetadata(true, OnRenderPropertyChanged));

    public static readonly DependencyProperty ShowCutPathsProperty =
        DependencyProperty.Register(nameof(ShowCutPaths), typeof(bool), typeof(SkiaCanvasControl),
            new PropertyMetadata(true, OnRenderPropertyChanged));

    public static readonly DependencyProperty ShowRegistrationMarksProperty =
        DependencyProperty.Register(nameof(ShowRegistrationMarks), typeof(bool), typeof(SkiaCanvasControl),
            new PropertyMetadata(true, OnRenderPropertyChanged));

    public static readonly DependencyProperty ShowOvercutHighlightProperty =
        DependencyProperty.Register(nameof(ShowOvercutHighlight), typeof(bool), typeof(SkiaCanvasControl),
            new PropertyMetadata(true, OnRenderPropertyChanged));

    public static readonly DependencyProperty OvercutMmProperty =
        DependencyProperty.Register(nameof(OvercutMm), typeof(double), typeof(SkiaCanvasControl),
            new PropertyMetadata(0.4, OnRenderPropertyChanged));

    public static readonly DependencyProperty CutPathColorHexProperty =
        DependencyProperty.Register(nameof(CutPathColorHex), typeof(string), typeof(SkiaCanvasControl),
            new PropertyMetadata("#E5252A", OnRenderPropertyChanged));

    public static readonly DependencyProperty IsDarkThemeProperty =
        DependencyProperty.Register(nameof(IsDarkTheme), typeof(bool), typeof(SkiaCanvasControl),
            new PropertyMetadata(true, OnRenderPropertyChanged));

    public static readonly DependencyProperty MouseSheetXMmProperty =
        DependencyProperty.Register(nameof(MouseSheetXMm), typeof(double), typeof(SkiaCanvasControl),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public static readonly DependencyProperty MouseSheetYMmProperty =
        DependencyProperty.Register(nameof(MouseSheetYMm), typeof(double), typeof(SkiaCanvasControl),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public static readonly DependencyProperty MouseCutXMmProperty =
        DependencyProperty.Register(nameof(MouseCutXMm), typeof(double), typeof(SkiaCanvasControl),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public static readonly DependencyProperty MouseCutYMmProperty =
        DependencyProperty.Register(nameof(MouseCutYMm), typeof(double), typeof(SkiaCanvasControl),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public static readonly DependencyProperty ZoomPercentProperty =
        DependencyProperty.Register(nameof(ZoomPercent), typeof(double), typeof(SkiaCanvasControl),
            new FrameworkPropertyMetadata(100.0, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public CutJob? CutJob
    {
        get => (CutJob?)GetValue(CutJobProperty);
        set => SetValue(CutJobProperty, value);
    }

    public NestedSheet? ActiveSheet
    {
        get => (NestedSheet?)GetValue(ActiveSheetProperty);
        set => SetValue(ActiveSheetProperty, value);
    }

    public IReadOnlyDictionary<Guid, ArtworkRenderAsset>? ArtworkAssets
    {
        get => (IReadOnlyDictionary<Guid, ArtworkRenderAsset>?)GetValue(ArtworkAssetsProperty);
        set => SetValue(ArtworkAssetsProperty, value);
    }

    public bool ShowArtwork
    {
        get => (bool)GetValue(ShowArtworkProperty);
        set => SetValue(ShowArtworkProperty, value);
    }

    public bool ShowCutPaths
    {
        get => (bool)GetValue(ShowCutPathsProperty);
        set => SetValue(ShowCutPathsProperty, value);
    }

    public bool ShowRegistrationMarks
    {
        get => (bool)GetValue(ShowRegistrationMarksProperty);
        set => SetValue(ShowRegistrationMarksProperty, value);
    }

    public bool ShowOvercutHighlight
    {
        get => (bool)GetValue(ShowOvercutHighlightProperty);
        set => SetValue(ShowOvercutHighlightProperty, value);
    }

    public double OvercutMm
    {
        get => (double)GetValue(OvercutMmProperty);
        set => SetValue(OvercutMmProperty, value);
    }

    public string CutPathColorHex
    {
        get => (string)GetValue(CutPathColorHexProperty);
        set => SetValue(CutPathColorHexProperty, value);
    }

    private SKColor ResolveCutPathColor()
        => !string.IsNullOrWhiteSpace(CutPathColorHex) && SKColor.TryParse(CutPathColorHex, out var parsed)
            ? parsed
            : new SKColor(0xE5, 0x25, 0x2A);

    public bool IsDarkTheme
    {
        get => (bool)GetValue(IsDarkThemeProperty);
        set => SetValue(IsDarkThemeProperty, value);
    }

    public double MouseSheetXMm
    {
        get => (double)GetValue(MouseSheetXMmProperty);
        set => SetValue(MouseSheetXMmProperty, value);
    }

    public double MouseSheetYMm
    {
        get => (double)GetValue(MouseSheetYMmProperty);
        set => SetValue(MouseSheetYMmProperty, value);
    }

    public double MouseCutXMm
    {
        get => (double)GetValue(MouseCutXMmProperty);
        set => SetValue(MouseCutXMmProperty, value);
    }

    public double MouseCutYMm
    {
        get => (double)GetValue(MouseCutYMmProperty);
        set => SetValue(MouseCutYMmProperty, value);
    }

    public double ZoomPercent
    {
        get => (double)GetValue(ZoomPercentProperty);
        set => SetValue(ZoomPercentProperty, value);
    }

    public SkiaCanvasControl()
    {
        InitializeComponent();
        Unloaded += (_, _) =>
        {
            _cachedSceneBitmap?.Dispose();
            _cachedSceneBitmap = null;
        };
    }

    private static void OnRenderPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SkiaCanvasControl control)
            control.InvalidateCanvas();
    }

    public void InvalidateCanvas()
    {
        _sceneDirty = true;
        SkElement.InvalidateVisual();
    }

    private void InvalidateRulersOnly()
    {
        SkElement.InvalidateVisual();
    }

    private PaperSheet GetEffectivePaper()
        => ActiveSheet?.Paper ?? CutJob?.Paper ?? PaperSheet.CreateDefaultA4();

    public void FitToPage()
    {
        double viewW = ActualWidth - RulerThickness;
        double viewH = ActualHeight - RulerThickness;
        if (viewW <= 20 || viewH <= 20)
            return;

        var paper = GetEffectivePaper();
        double padding = 44.0;
        double scaleX = (viewW - padding * 2) / Math.Max(1.0, paper.WidthMm);
        double scaleY = (viewH - padding * 2) / Math.Max(1.0, paper.HeightMm);

        _pixelsPerMm = Math.Clamp(Math.Min(scaleX, scaleY), 0.35, 40.0);

        double sheetPixelW = paper.WidthMm * _pixelsPerMm;
        double sheetPixelH = paper.HeightMm * _pixelsPerMm;

        _originScreenX = (float)(RulerThickness + (viewW - sheetPixelW) / 2.0);
        _originScreenY = (float)(RulerThickness + (viewH + sheetPixelH) / 2.0);
        ZoomPercent = Math.Round(_pixelsPerMm / BasePixelsPerMmAt100Percent * 100.0, 1);

        _hasInitialFit = true;
        InvalidateCanvas();
    }

    public void ZoomBy(double factor)
    {
        var center = new Point(
            RulerThickness + (ActualWidth - RulerThickness) / 2.0,
            RulerThickness + (ActualHeight - RulerThickness) / 2.0);
        ApplyZoomAt(center, factor);
    }

    private void OnCanvasSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_hasInitialFit && ActualWidth > 80 && ActualHeight > 80)
            FitToPage();
        else
            InvalidateCanvas();
    }

    private void OnCanvasMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var pos = e.GetPosition(SkElement);
        double factor = e.Delta > 0 ? 1.15 : 1.0 / 1.15;
        ApplyZoomAt(pos, factor);
        e.Handled = true;
    }

    private void ApplyZoomAt(Point pivotDip, double factor)
    {
        double mmX = (pivotDip.X - _originScreenX) / _pixelsPerMm;
        double mmY = (_originScreenY - pivotDip.Y) / _pixelsPerMm;

        _pixelsPerMm = Math.Clamp(_pixelsPerMm * factor, 0.25, 90.0);
        _originScreenX = (float)(pivotDip.X - mmX * _pixelsPerMm);
        _originScreenY = (float)(pivotDip.Y + mmY * _pixelsPerMm);

        ZoomPercent = Math.Round(_pixelsPerMm / BasePixelsPerMmAt100Percent * 100.0, 1);
        InvalidateCanvas();
    }

    private void OnCanvasMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 && e.ChangedButton == MouseButton.Left)
        {
            FitToPage();
            e.Handled = true;
            return;
        }

        if (e.ChangedButton is MouseButton.Middle or MouseButton.Right or MouseButton.Left)
        {
            _isPanning = true;
            _lastMouseDip = e.GetPosition(SkElement);
            SkElement.CaptureMouse();
            Cursor = Cursors.Hand;
            e.Handled = true;
        }
    }

    private void OnCanvasMouseMove(object sender, MouseEventArgs e)
    {
        var pos = e.GetPosition(SkElement);
        _hoverMouseDip = pos;

        if (_isPanning)
        {
            double dx = pos.X - _lastMouseDip.X;
            double dy = pos.Y - _lastMouseDip.Y;
            _originScreenX += (float)dx;
            _originScreenY += (float)dy;
            _lastMouseDip = pos;
            UpdateMouseMmReadout(pos);
            InvalidateCanvas();
            return;
        }

        UpdateMouseMmReadout(pos);
        // Hover only updates ruler crosshair -> blit cached sheet bitmap without redrawing 1,000+ stickers!
        InvalidateRulersOnly();
    }

    private void OnCanvasMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_isPanning)
        {
            _isPanning = false;
            SkElement.ReleaseMouseCapture();
            Cursor = Cursors.Arrow;
            e.Handled = true;
        }
    }

    private void OnCanvasMouseLeave(object sender, MouseEventArgs e)
    {
        _hoverMouseDip = null;
        InvalidateRulersOnly();
    }

    private void UpdateMouseMmReadout(Point posDip)
    {
        var paper = GetEffectivePaper();
        double sheetX = (posDip.X - _originScreenX) / _pixelsPerMm;
        double sheetY = (_originScreenY - posDip.Y) / _pixelsPerMm;

        MouseSheetXMm = Math.Round(sheetX, 2);
        MouseSheetYMm = Math.Round(sheetY, 2);
        MouseCutXMm = Math.Round(sheetX - paper.MarginLeftMm, 2);
        MouseCutYMm = Math.Round(sheetY - paper.MarginBottomMm, 2);
    }

    private float SheetXToScreen(double xMm) => _originScreenX + (float)(xMm * _pixelsPerMm);
    private float SheetYToScreen(double yMm) => _originScreenY - (float)(yMm * _pixelsPerMm);

    private void OnPaintSurface(object? sender, SKPaintSurfaceEventArgs e)
    {
        var canvas = e.Surface.Canvas;
        float dipWidth = (float)Math.Max(1.0, ActualWidth);
        float dipHeight = (float)Math.Max(1.0, ActualHeight);
        int pixelW = Math.Max(1, e.Info.Width);
        int pixelH = Math.Max(1, e.Info.Height);
        float dpiScaleX = pixelW / dipWidth;
        float dpiScaleY = pixelH / dipHeight;

        // Rebuild offscreen scene bitmap ONLY when content/zoom/pan/size/theme changes (NOT on mouse hover!)
        if (_sceneDirty || _cachedSceneBitmap == null || _cachedPixelW != pixelW || _cachedPixelH != pixelH)
        {
            if (_cachedSceneBitmap == null || _cachedPixelW != pixelW || _cachedPixelH != pixelH)
            {
                _cachedSceneBitmap?.Dispose();
                _cachedSceneBitmap = new SKBitmap(pixelW, pixelH, SKColorType.Bgra8888, SKAlphaType.Premul);
                _cachedPixelW = pixelW;
                _cachedPixelH = pixelH;
            }

            using var sceneCanvas = new SKCanvas(_cachedSceneBitmap);
            RenderScene(sceneCanvas, dipWidth, dipHeight, dpiScaleX, dpiScaleY);
            _sceneDirty = false;
        }

        // Fast blit of cached sheet scene + lightweight ruler overlay with live hover crosshair
        canvas.DrawBitmap(_cachedSceneBitmap, 0f, 0f);

        canvas.Save();
        canvas.Scale(dpiScaleX, dpiScaleY);
        DrawRulers(canvas, dipWidth, dipHeight);
        canvas.Restore();
    }

    private void RenderScene(SKCanvas canvas, float dipWidth, float dipHeight, float dpiScaleX, float dpiScaleY)
    {
        canvas.Save();
        canvas.Scale(dpiScaleX, dpiScaleY);

        var workspaceBg = IsDarkTheme ? new SKColor(0x14, 0x17, 0x1D) : new SKColor(0xE2, 0xE8, 0xF0);
        canvas.Clear(workspaceBg);

        var sheet = ActiveSheet;
        var fallbackJob = CutJob ?? new CutJob();
        var paper = sheet?.Paper ?? fallbackJob.Paper;
        var marks = sheet?.RegistrationMarks ?? fallbackJob.RegistrationMarks;

        canvas.Save();
        canvas.ClipRect(new SKRect(RulerThickness, RulerThickness, dipWidth, dipHeight));

        DrawWorkspaceGrid(canvas, dipWidth, dipHeight);
        DrawPaperAndCutArea(canvas, paper);

        // 1. Draw nested artwork (PNG / JPG / SVG / PDF) with frustum culling & cached preview sprites
        if (ShowArtwork && sheet != null && ArtworkAssets != null && sheet.Placements.Count > 0)
        {
            float pxPerMm = (float)_pixelsPerMm;
            using var fastPaint = new SKPaint
            {
                IsAntialias = sheet.Placements.Count <= 200,
                FilterQuality = SKFilterQuality.Low
            };

            foreach (var placement in sheet.Placements)
            {
                if (!ArtworkAssets.TryGetValue(placement.DesignId, out var asset))
                    continue;

                // Viewport frustum culling: skip offscreen placements cleanly
                var (rotW, rotH) = NestedPlacement.GetRotatedBoxSize(placement.ArtworkWidthMm, placement.ArtworkHeightMm, placement.RotationDegrees);
                double sheetX0 = paper.MarginLeftMm + placement.ArtworkXMm;
                double sheetY0 = paper.MarginBottomMm + placement.ArtworkYMm;
                float screenLeft = SheetXToScreen(sheetX0);
                float screenRight = SheetXToScreen(sheetX0 + rotW);
                float screenBottom = SheetYToScreen(sheetY0);
                float screenTop = SheetYToScreen(sheetY0 + rotH);

                if (screenRight < RulerThickness || screenLeft > dipWidth || screenBottom < RulerThickness || screenTop > dipHeight)
                    continue;

                PrintPdfExporter.DrawPlacementArtwork(
                    canvas, paper, placement, asset,
                    pxPerMm, _originScreenX, _originScreenY,
                    highQuality: false,
                    reusablePaint: fastPaint,
                    clipToCutBounds: sheet.ClipArtworkToCutBounds);
            }
        }

        // 2. Draw 4 black registration marks (exact shared renderer with 1:1 PDF exporter)
        if (ShowRegistrationMarks && marks.IsVisible)
        {
            PrintPdfExporter.DrawRegistrationMarks(
                canvas, paper, marks,
                (float)_pixelsPerMm, _originScreenX, _originScreenY);
        }

        // 3. Draw red cut contours on top (batched SKPath for instant 60 FPS even with 2,000+ stickers)
        if (ShowCutPaths)
        {
            if (sheet != null)
            {
                if (sheet.SharedCutPathsMm is { Count: > 0 })
                    DrawCutPaths(canvas, paper, sheet.SharedCutPathsMm, drawIndividualLabels: false);
                else
                    DrawNestedCutPathsFast(canvas, paper, sheet.Placements, dipWidth, dipHeight);
            }
            else
            {
                DrawCutPaths(canvas, paper, fallbackJob.CutPaths, drawIndividualLabels: true);
            }
        }

        DrawOriginAxes(canvas, paper);
        DrawOverlayHint(canvas, dipWidth, dipHeight);

        canvas.Restore();
        canvas.Restore();
    }

    private void DrawNestedCutPathsFast(
        SKCanvas canvas,
        PaperSheet paper,
        IReadOnlyList<NestedPlacement> placements,
        float dipWidth,
        float dipHeight)
    {
        if (placements.Count == 0)
            return;

        bool denseSheet = placements.Count > 150;
        bool drawOvercutDetails = ShowOvercutHighlight && !denseSheet;

        using var cutPaint = new SKPaint
        {
            Color = ResolveCutPathColor(),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = denseSheet ? 1.1f : 1.7f,
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round,
            IsAntialias = !denseSheet
        };

        using var batchPath = new SKPath();
        using var overcutPath = drawOvercutDetails ? new SKPath() : null;
        using var startDotPaint = drawOvercutDetails
            ? new SKPaint { Color = new SKColor(0x16, 0xA3, 0x4A), Style = SKPaintStyle.Fill, IsAntialias = true }
            : null;

        double mLeft = paper.MarginLeftMm;
        double mBottom = paper.MarginBottomMm;

        foreach (var pl in placements)
        {
            // Frustum cull per placement
            var (rotW, rotH) = NestedPlacement.GetRotatedBoxSize(pl.ArtworkWidthMm, pl.ArtworkHeightMm, pl.RotationDegrees);
            float sLeft = SheetXToScreen(mLeft + pl.ArtworkXMm - 10);
            float sRight = SheetXToScreen(mLeft + pl.ArtworkXMm + rotW + 10);
            float sBottom = SheetYToScreen(mBottom + pl.ArtworkYMm - 10);
            float sTop = SheetYToScreen(mBottom + pl.ArtworkYMm + rotH + 10);
            if (sRight < RulerThickness || sLeft > dipWidth || sBottom < RulerThickness || sTop > dipHeight)
                continue;

            foreach (var polyline in pl.CutPathsMm)
            {
                if (!polyline.IsVisible || polyline.Points.Count < 2)
                    continue;

                if (polyline.HasBezierCurve)
                {
                    AppendBezierToPath(batchPath, polyline, mLeft, mBottom);
                }
                else
                {
                    var pts = polyline.Points;
                    batchPath.MoveTo(SheetXToScreen(mLeft + pts[0].X), SheetYToScreen(mBottom + pts[0].Y));
                    for (int i = 1; i < pts.Count; i++)
                        batchPath.LineTo(SheetXToScreen(mLeft + pts[i].X), SheetYToScreen(mBottom + pts[i].Y));
                    if (polyline.IsClosed)
                        batchPath.Close();
                }

                if (drawOvercutDetails && overcutPath != null)
                {
                    var expanded = OvercutProcessor.ApplyOvercut(polyline, OvercutMm);
                    int mainCount = Math.Min(polyline.IsClosed ? polyline.Points.Count + 1 : polyline.Points.Count, expanded.Count);
                    if (expanded.Count > mainCount && mainCount >= 1)
                    {
                        var prev = expanded[mainCount - 1];
                        overcutPath.MoveTo(SheetXToScreen(mLeft + prev.X), SheetYToScreen(mBottom + prev.Y));
                        for (int i = mainCount; i < expanded.Count; i++)
                            overcutPath.LineTo(SheetXToScreen(mLeft + expanded[i].X), SheetYToScreen(mBottom + expanded[i].Y));
                    }
                }
            }
        }

        canvas.DrawPath(batchPath, cutPaint);

        if (drawOvercutDetails && overcutPath != null && !overcutPath.IsEmpty)
        {
            using var overcutPaint = new SKPaint
            {
                Color = new SKColor(0xF5, 0x9E, 0x0B),
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 2.8f,
                StrokeCap = SKStrokeCap.Round,
                IsAntialias = true
            };
            canvas.DrawPath(overcutPath, overcutPaint);
        }

        if (drawOvercutDetails && startDotPaint != null)
        {
            foreach (var pl in placements)
            {
                foreach (var polyline in pl.CutPathsMm)
                {
                    if (!polyline.IsVisible || polyline.Points.Count < 2)
                        continue;
                    var start = polyline.Points[0];
                    canvas.DrawCircle(
                        SheetXToScreen(mLeft + start.X),
                        SheetYToScreen(mBottom + start.Y),
                        2.8f,
                        startDotPaint);
                }
            }
        }
    }

    private void DrawWorkspaceGrid(SKCanvas canvas, float dipWidth, float dipHeight)
    {
        double gridStepMm = ChooseGridStepMm(_pixelsPerMm);
        var gridColor = IsDarkTheme ? new SKColor(0x23, 0x28, 0x33) : new SKColor(0xCB, 0xD5, 0xE1);

        using var gridPaint = new SKPaint
        {
            Color = gridColor,
            StrokeWidth = 1f,
            IsAntialias = false
        };

        double minXMm = Math.Floor((RulerThickness - _originScreenX) / _pixelsPerMm / gridStepMm) * gridStepMm;
        double maxXMm = Math.Ceiling((dipWidth - _originScreenX) / _pixelsPerMm / gridStepMm) * gridStepMm;
        double minYMm = Math.Floor((_originScreenY - dipHeight) / _pixelsPerMm / gridStepMm) * gridStepMm;
        double maxYMm = Math.Ceiling((_originScreenY - RulerThickness) / _pixelsPerMm / gridStepMm) * gridStepMm;

        for (double x = minXMm; x <= maxXMm; x += gridStepMm)
        {
            float sx = SheetXToScreen(x);
            canvas.DrawLine(sx, RulerThickness, sx, dipHeight, gridPaint);
        }

        for (double y = minYMm; y <= maxYMm; y += gridStepMm)
        {
            float sy = SheetYToScreen(y);
            canvas.DrawLine(RulerThickness, sy, dipWidth, sy, gridPaint);
        }
    }

    private void DrawPaperAndCutArea(SKCanvas canvas, PaperSheet paper)
    {
        float left = SheetXToScreen(0);
        float right = SheetXToScreen(paper.WidthMm);
        float bottom = SheetYToScreen(0);
        float top = SheetYToScreen(paper.HeightMm);

        var paperRect = new SKRect(left, top, right, bottom);

        using (var shadowPaint = new SKPaint
        {
            Color = new SKColor(0, 0, 0, IsDarkTheme ? (byte)115 : (byte)45),
            MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 6f)
        })
        {
            var shadowRect = paperRect;
            shadowRect.Offset(4f, 4f);
            canvas.DrawRect(shadowRect, shadowPaint);
        }

        using (var fillPaint = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Fill })
            canvas.DrawRect(paperRect, fillPaint);

        if (_pixelsPerMm >= 1.5)
        {
            using var sheetGridPaint = new SKPaint { Color = new SKColor(0xE2, 0xE8, 0xF0), StrokeWidth = 0.75f };
            double step = _pixelsPerMm >= 5.0 ? 5.0 : 10.0;
            for (double x = step; x < paper.WidthMm; x += step)
                canvas.DrawLine(SheetXToScreen(x), top, SheetXToScreen(x), bottom, sheetGridPaint);
            for (double y = step; y < paper.HeightMm; y += step)
                canvas.DrawLine(left, SheetYToScreen(y), right, SheetYToScreen(y), sheetGridPaint);
        }

        using (var borderPaint = new SKPaint
        {
            Color = new SKColor(0x33, 0x41, 0x55),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1.4f,
            IsAntialias = true
        })
        {
            canvas.DrawRect(paperRect, borderPaint);
        }

        // 1. Paper Print Margin dashed box (Green — where stickers are allowed, default 5mm)
        float printLeft = SheetXToScreen(paper.PrintMarginLeftMm);
        float printRight = SheetXToScreen(paper.WidthMm - paper.PrintMarginRightMm);
        float printBottom = SheetYToScreen(paper.PrintMarginBottomMm);
        float printTop = SheetYToScreen(paper.HeightMm - paper.PrintMarginTopMm);
        var printRect = new SKRect(printLeft, printTop, printRight, printBottom);

        using (var printAreaPaint = new SKPaint
        {
            Color = new SKColor(0x16, 0xA3, 0x4A, 0x99),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1.0f,
            PathEffect = SKPathEffect.CreateDash(new[] { 4f, 3f }, 0),
            IsAntialias = true
        })
        {
            canvas.DrawRect(printRect, printAreaPaint);
        }

        // 2. Registration Mark frame dashed box (Blue — connects the 4 corner marks, default 10mm)
        float cutLeft = SheetXToScreen(paper.MarginLeftMm);
        float cutRight = SheetXToScreen(paper.WidthMm - paper.MarginRightMm);
        float cutBottom = SheetYToScreen(paper.MarginBottomMm);
        float cutTop = SheetYToScreen(paper.HeightMm - paper.MarginTopMm);
        var cutRect = new SKRect(cutLeft, cutTop, cutRight, cutBottom);

        using (var cutAreaPaint = new SKPaint
        {
            Color = new SKColor(0x3B, 0x82, 0xF6, 0x88),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1.0f,
            PathEffect = SKPathEffect.CreateDash(new[] { 7f, 5f }, 0),
            IsAntialias = true
        })
        {
            canvas.DrawRect(cutRect, cutAreaPaint);
        }

        using var labelPaint = new SKPaint
        {
            Color = IsDarkTheme ? new SKColor(0xCB, 0xD5, 0xE1) : new SKColor(0x33, 0x41, 0x55),
            TextSize = 11.5f,
            IsAntialias = true,
            Typeface = SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Bold)
        };
        string header = $"{paper.Name} ({paper.WidthMm:0.#}×{paper.HeightMm:0.#} mm)  |  " +
                        $"Vùng in: {paper.PrintableWidthMm:0.#}×{paper.PrintableHeightMm:0.#} mm (Lề {paper.PrintMarginTopMm:0.#}/{paper.PrintMarginBottomMm:0.#}/{paper.PrintMarginLeftMm:0.#}/{paper.PrintMarginRightMm:0.#})  |  " +
                        $"Bon: {paper.MarginTopMm:0.#}/{paper.MarginBottomMm:0.#}/{paper.MarginLeftMm:0.#}/{paper.MarginRightMm:0.#} mm";
        canvas.DrawText(header, left, top - 8f, labelPaint);
    }

    private void DrawCutPaths(SKCanvas canvas, PaperSheet paper, IReadOnlyList<CutPolyline> paths, bool drawIndividualLabels)
    {
        using var cutPaint = new SKPaint
        {
            Color = ResolveCutPathColor(),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1.8f,
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round,
            IsAntialias = true
        };

        using var overcutPaint = new SKPaint
        {
            Color = new SKColor(0xF5, 0x9E, 0x0B),
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 3.0f,
            StrokeCap = SKStrokeCap.Round,
            IsAntialias = true
        };

        using var startDotPaint = new SKPaint
        {
            Color = new SKColor(0x16, 0xA3, 0x4A),
            Style = SKPaintStyle.Fill,
            IsAntialias = true
        };

        using var dimPaint = new SKPaint
        {
            Color = new SKColor(0xB9, 0x1C, 0x1C),
            TextSize = 11f,
            IsAntialias = true,
            Typeface = SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Bold)
        };

        foreach (var polyline in paths)
        {
            if (!polyline.IsVisible || polyline.Points.Count < 2)
                continue;

            var expanded = OvercutProcessor.ApplyOvercut(polyline, OvercutMm);
            if (expanded.Count < 2)
                continue;

            int mainPointCount = polyline.IsClosed ? polyline.Points.Count + 1 : polyline.Points.Count;
            mainPointCount = Math.Min(mainPointCount, expanded.Count);

            using (var skPath = new SKPath())
            {
                if (polyline.HasBezierCurve)
                {
                    AppendBezierToPath(skPath, polyline, paper.MarginLeftMm, paper.MarginBottomMm);
                }
                else
                {
                    var p0 = expanded[0];
                    skPath.MoveTo(
                        SheetXToScreen(paper.MarginLeftMm + p0.X),
                        SheetYToScreen(paper.MarginBottomMm + p0.Y));

                    for (int i = 1; i < mainPointCount; i++)
                    {
                        var pt = expanded[i];
                        skPath.LineTo(
                            SheetXToScreen(paper.MarginLeftMm + pt.X),
                            SheetYToScreen(paper.MarginBottomMm + pt.Y));
                    }
                }

                canvas.DrawPath(skPath, cutPaint);
            }

            if (ShowOvercutHighlight && expanded.Count > mainPointCount)
            {
                using var ocPath = new SKPath();
                var prev = expanded[mainPointCount - 1];
                ocPath.MoveTo(
                    SheetXToScreen(paper.MarginLeftMm + prev.X),
                    SheetYToScreen(paper.MarginBottomMm + prev.Y));

                for (int i = mainPointCount; i < expanded.Count; i++)
                {
                    var pt = expanded[i];
                    ocPath.LineTo(
                        SheetXToScreen(paper.MarginLeftMm + pt.X),
                        SheetYToScreen(paper.MarginBottomMm + pt.Y));
                }

                canvas.DrawPath(ocPath, overcutPaint);
            }

            if (ShowOvercutHighlight)
            {
                var start = expanded[0];
                canvas.DrawCircle(
                    SheetXToScreen(paper.MarginLeftMm + start.X),
                    SheetYToScreen(paper.MarginBottomMm + start.Y),
                    3.2f,
                    startDotPaint);
            }

            if (drawIndividualLabels)
            {
                var (bw, bh) = polyline.GetBoundingSizeMm();
                double minX = polyline.Points.Min(p => p.X);
                double maxY = polyline.Points.Max(p => p.Y);
                float labelX = SheetXToScreen(paper.MarginLeftMm + minX);
                float labelY = SheetYToScreen(paper.MarginBottomMm + maxY) - 6f;
                canvas.DrawText($"{polyline.Name} ({bw:0.#}×{bh:0.#} mm)", labelX, labelY, dimPaint);
            }
        }
    }

    private void AppendBezierToPath(SKPath path, CutPolyline poly, double mLeft, double mBottom)
    {
        var segs = poly.BezierSegments;
        if (segs == null || segs.Count == 0)
            return;

        path.MoveTo(
            SheetXToScreen(mLeft + poly.BezierStart.X),
            SheetYToScreen(mBottom + poly.BezierStart.Y));

        foreach (var seg in segs)
        {
            if (seg.IsCubic)
            {
                path.CubicTo(
                    SheetXToScreen(mLeft + seg.Control1.X),
                    SheetYToScreen(mBottom + seg.Control1.Y),
                    SheetXToScreen(mLeft + seg.Control2.X),
                    SheetYToScreen(mBottom + seg.Control2.Y),
                    SheetXToScreen(mLeft + seg.End.X),
                    SheetYToScreen(mBottom + seg.End.Y));
            }
            else
            {
                path.LineTo(
                    SheetXToScreen(mLeft + seg.End.X),
                    SheetYToScreen(mBottom + seg.End.Y));
            }
        }

        if (poly.IsClosed)
            path.Close();
    }

    private void DrawOriginAxes(SKCanvas canvas, PaperSheet paper)
    {
        float ox = SheetXToScreen(paper.MarginLeftMm);
        float oy = SheetYToScreen(paper.MarginBottomMm);

        using var axisX = new SKPaint { Color = new SKColor(0xEF, 0x44, 0x44), StrokeWidth = 1.6f, IsAntialias = true };
        using var axisY = new SKPaint { Color = new SKColor(0x22, 0xC5, 0x5E), StrokeWidth = 1.6f, IsAntialias = true };
        using var textPaint = new SKPaint
        {
            Color = new SKColor(0x47, 0x55, 0x69),
            TextSize = 10f,
            IsAntialias = true,
            Typeface = SKTypeface.FromFamilyName("Consolas")
        };

        canvas.DrawLine(ox, oy, ox + 18f, oy, axisX);
        canvas.DrawLine(ox, oy, ox, oy - 18f, axisY);
        canvas.DrawText("Cut(0,0)", ox + 4f, oy + 12f, textPaint);
    }

    private void DrawOverlayHint(SKCanvas canvas, float dipWidth, float dipHeight)
    {
        using var bgPaint = new SKPaint
        {
            Color = IsDarkTheme ? new SKColor(0x10, 0x13, 0x18, 0xCC) : new SKColor(0xFF, 0xFF, 0xFF, 0xD8),
            Style = SKPaintStyle.Fill
        };
        using var txtPaint = new SKPaint
        {
            Color = IsDarkTheme ? new SKColor(0x94, 0xA3, 0xB8) : new SKColor(0x47, 0x55, 0x69),
            TextSize = 10.5f,
            IsAntialias = true,
            Typeface = SKTypeface.FromFamilyName("Segoe UI")
        };

        string hint = "Cuộn: Zoom  |  Kéo chuột: Pan  |  Double-click: Vừa khung  |  Đỏ: Đường bế  |  Đen: Bon cắt";
        float tw = txtPaint.MeasureText(hint);
        var rect = new SKRect(dipWidth - tw - 22f, dipHeight - 28f, dipWidth - 8f, dipHeight - 8f);
        canvas.DrawRoundRect(rect, 4f, 4f, bgPaint);
        canvas.DrawText(hint, rect.Left + 7f, rect.Bottom - 6f, txtPaint);
    }

    private void DrawRulers(SKCanvas canvas, float dipWidth, float dipHeight)
    {
        var rulerBg = IsDarkTheme ? new SKColor(0x1E, 0x22, 0x2A) : new SKColor(0xF1, 0xF5, 0xF9);
        var borderColor = IsDarkTheme ? new SKColor(0x34, 0x3B, 0x48) : new SKColor(0xCB, 0xD5, 0xE1);
        var tickColor = IsDarkTheme ? new SKColor(0x94, 0xA3, 0xB8) : new SKColor(0x47, 0x55, 0x69);

        using var bgPaint = new SKPaint { Color = rulerBg, Style = SKPaintStyle.Fill };
        using var borderPaint = new SKPaint { Color = borderColor, StrokeWidth = 1f };
        using var tickPaint = new SKPaint { Color = tickColor, StrokeWidth = 1f, IsAntialias = false };
        using var textPaint = new SKPaint
        {
            Color = tickColor,
            TextSize = 9.5f,
            IsAntialias = true,
            Typeface = SKTypeface.FromFamilyName("Consolas")
        };
        using var cursorPaint = new SKPaint { Color = new SKColor(0xEF, 0x44, 0x44), StrokeWidth = 1.4f };

        canvas.DrawRect(new SKRect(RulerThickness, 0, dipWidth, RulerThickness), bgPaint);
        canvas.DrawRect(new SKRect(0, RulerThickness, RulerThickness, dipHeight), bgPaint);

        double majorStep = ChooseRulerMajorStepMm(_pixelsPerMm);
        double minorStep = majorStep / 5.0;

        canvas.Save();
        canvas.ClipRect(new SKRect(RulerThickness, 0, dipWidth, RulerThickness));
        double minX = Math.Floor((RulerThickness - _originScreenX) / _pixelsPerMm / minorStep) * minorStep;
        double maxX = Math.Ceiling((dipWidth - _originScreenX) / _pixelsPerMm / minorStep) * minorStep;

        for (double mm = minX; mm <= maxX; mm += minorStep)
        {
            float sx = SheetXToScreen(mm);
            bool isMajor = Math.Abs(mm / majorStep - Math.Round(mm / majorStep)) < 1e-4;
            float tickH = isMajor ? 11f : 5f;
            canvas.DrawLine(sx, RulerThickness - tickH, sx, RulerThickness, tickPaint);
            if (isMajor)
                canvas.DrawText(Math.Round(mm).ToString(CultureInfo.InvariantCulture), sx + 3f, 11f, textPaint);
        }

        if (_hoverMouseDip.HasValue && _hoverMouseDip.Value.X >= RulerThickness)
            canvas.DrawLine((float)_hoverMouseDip.Value.X, 0, (float)_hoverMouseDip.Value.X, RulerThickness, cursorPaint);
        canvas.Restore();

        canvas.Save();
        canvas.ClipRect(new SKRect(0, RulerThickness, RulerThickness, dipHeight));
        double minY = Math.Floor((_originScreenY - dipHeight) / _pixelsPerMm / minorStep) * minorStep;
        double maxY = Math.Ceiling((_originScreenY - RulerThickness) / _pixelsPerMm / minorStep) * minorStep;

        for (double mm = minY; mm <= maxY; mm += minorStep)
        {
            float sy = SheetYToScreen(mm);
            bool isMajor = Math.Abs(mm / majorStep - Math.Round(mm / majorStep)) < 1e-4;
            float tickW = isMajor ? 11f : 5f;
            canvas.DrawLine(RulerThickness - tickW, sy, RulerThickness, sy, tickPaint);
            if (isMajor)
            {
                string label = Math.Round(mm).ToString(CultureInfo.InvariantCulture);
                canvas.Save();
                canvas.RotateDegrees(-90, 10f, sy - 2f);
                canvas.DrawText(label, 10f, sy - 2f, textPaint);
                canvas.Restore();
            }
        }

        if (_hoverMouseDip.HasValue && _hoverMouseDip.Value.Y >= RulerThickness)
            canvas.DrawLine(0, (float)_hoverMouseDip.Value.Y, RulerThickness, (float)_hoverMouseDip.Value.Y, cursorPaint);
        canvas.Restore();

        canvas.DrawRect(new SKRect(0, 0, RulerThickness, RulerThickness), bgPaint);
        canvas.DrawText("mm", 5f, 17f, textPaint);

        canvas.DrawLine(0, RulerThickness, dipWidth, RulerThickness, borderPaint);
        canvas.DrawLine(RulerThickness, 0, RulerThickness, dipHeight, borderPaint);
    }

    private static double ChooseRulerMajorStepMm(double pxPerMm)
    {
        double[] candidates = { 1, 2, 5, 10, 20, 25, 50, 100, 200, 500 };
        foreach (double step in candidates)
            if (step * pxPerMm >= 52.0) return step;
        return 500.0;
    }

    private static double ChooseGridStepMm(double pxPerMm)
    {
        if (pxPerMm >= 8.0) return 5.0;
        if (pxPerMm >= 3.0) return 10.0;
        if (pxPerMm >= 1.2) return 25.0;
        return 50.0;
    }
}
