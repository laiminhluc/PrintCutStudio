using PrintCutStudio.Core.Models;

namespace PrintCutStudio.Core.Services;

public sealed record PrimitiveFitResult(
    ContourShapeMode Shape,
    CutPolyline Contour,
    double MatchPercent,
    double DetectedCornerRadiusMm,
    string Label);

/// <summary>
/// Recognizes and normalizes 5 core geometric sticker shapes (Circle, Ellipse, Rectangle/Rounded-Rect/Capsule,
/// Triangle, Hexagon) from noisy raster/JPG-removed boundaries into compass-smooth minimal-node vector paths.
/// </summary>
public static class PrimitiveShapeFitter
{
    private const double Kappa = 0.552284749831;

    /// <summary>
    /// Computes a practical default corner radius (~6% of the shorter side, rounded UP to integer mm)
    /// when the operator enables manual 4-corner rounding on a rectangular/forced-rectangular contour.
    /// </summary>
    public static double ComputeRecommendedCornerRadiusMm(double widthMm, double heightMm)
    {
        double minSide = Math.Min(Math.Max(1.0, widthMm), Math.Max(1.0, heightMm));
        double maxSafe = Math.Max(1.0, Math.Floor(minSide * 0.45));
        return Math.Clamp(Math.Ceiling(minSide * 0.06), 1.0, maxSafe);
    }

    /// <summary>
    /// Attempts to fit a primitive shape according to <paramref name="requestedMode"/>.
    /// In <see cref="ContourShapeMode.AutoDetect"/>, applies strict geometric guards so freeform stickers
    /// with protruding ears/leaves/caps are never clipped. In manual modes, always produces the requested shape.
    /// </summary>
    public static PrimitiveFitResult? TryFit(
        IReadOnlyList<PointMm> boundaryMm,
        ContourShapeMode requestedMode,
        double offsetMm,
        double manualCornerRadiusMm,
        string contourName)
    {
        if (requestedMode == ContourShapeMode.Freeform || boundaryMm.Count < 3)
            return null;

        var sampled = ResampleClosedUniform(boundaryMm, 240);
        if (sampled.Count < 16)
            return null;

        double polyArea = Math.Abs(SignedArea(sampled));
        if (polyArea < 2.0)
            return null;

        if (requestedMode == ContourShapeMode.AutoDetect)
        {
            // Priority: Circle -> Rectangle/RoundedRect/Capsule -> Ellipse -> Triangle -> Hexagon
            if (TryFitCircle(sampled, polyArea, offsetMm, contourName, strict: true) is { } circle)
                return circle;

            double? autoOverrideR = manualCornerRadiusMm > 0.02 ? manualCornerRadiusMm : null;
            if (TryFitRectangle(sampled, polyArea, offsetMm, manualCornerRadiusMm: null, contourName, strict: true, overrideCornerRadiusMm: autoOverrideR) is { } rect)
                return rect;

            if (TryFitEllipse(sampled, polyArea, offsetMm, contourName, strict: true) is { } ellipse)
                return ellipse;

            if (TryFitConvexKgon(sampled, polyArea, k: 3, offsetMm, contourName, strict: true) is { } tri)
                return tri;

            if (TryFitConvexKgon(sampled, polyArea, k: 6, offsetMm, contourName, strict: true) is { } hex)
                return hex;

            return null;
        }

        // Manual override: always fit the user-requested shape
        return requestedMode switch
        {
            ContourShapeMode.Circle => TryFitCircle(sampled, polyArea, offsetMm, contourName, strict: false),
            ContourShapeMode.Ellipse => TryFitEllipse(sampled, polyArea, offsetMm, contourName, strict: false),
            ContourShapeMode.Rectangle => TryFitRectangle(boundaryMm, polyArea, offsetMm, Math.Max(0.0, manualCornerRadiusMm), contourName, strict: false),
            ContourShapeMode.Triangle => TryFitConvexKgon(sampled, polyArea, k: 3, offsetMm, contourName, strict: false),
            ContourShapeMode.Hexagon => TryFitConvexKgon(sampled, polyArea, k: 6, offsetMm, contourName, strict: false),
            _ => null
        };
    }

    // ==================== 1. CIRCLE (Trimmed IRLS Gauss-Newton Fit) ====================

    private static PrimitiveFitResult? TryFitCircle(
        List<PointMm> pts,
        double polyArea,
        double offsetMm,
        string contourName,
        bool strict)
    {
        int n = pts.Count;
        // Initial guess from centroid & mean radius
        double cx = 0, cy = 0;
        for (int i = 0; i < n; i++)
        {
            cx += pts[i].X;
            cy += pts[i].Y;
        }
        cx /= n;
        cy /= n;

        double r = 0;
        for (int i = 0; i < n; i++)
            r += double.Hypot(pts[i].X - cx, pts[i].Y - cy);
        r /= n;
        if (r < 0.5)
            return null;

        var weights = new double[n];
        Array.Fill(weights, 1.0);
        var residuals = new double[n];

        // 8 iterations of Trimmed IRLS Gauss-Newton (drops worst 12% JPG blur / 1-sided shadow points!)
        for (int iter = 0; iter < 8; iter++)
        {
            if (iter >= 2)
            {
                for (int i = 0; i < n; i++)
                    residuals[i] = Math.Abs(double.Hypot(pts[i].X - cx, pts[i].Y - cy) - r);

                var sorted = (double[])residuals.Clone();
                Array.Sort(sorted);
                double trimCutoff = sorted[(int)(n * 0.88)];
                double scale = Math.Max(trimCutoff, r * 0.004);

                for (int i = 0; i < n; i++)
                {
                    if (residuals[i] <= trimCutoff)
                        weights[i] = 1.0;
                    else
                    {
                        double ratio = scale / Math.Max(1e-9, residuals[i]);
                        weights[i] = Math.Max(0.01, ratio * ratio * 0.15);
                    }
                }
            }

            // Gauss-Newton step on f_i = hypot(x_i - cx, y_i - cy) - r
            // J = [-(x_i - cx)/d, -(y_i - cy)/d, -1]
            double a00 = 0, a01 = 0, a02 = 0, a11 = 0, a12 = 0, a22 = 0;
            double b0 = 0, b1 = 0, b2 = 0;

            for (int i = 0; i < n; i++)
            {
                double dx = pts[i].X - cx;
                double dy = pts[i].Y - cy;
                double d = double.Hypot(dx, dy);
                if (d < 1e-9) continue;

                double w = weights[i];
                double j0 = -dx / d;
                double j1 = -dy / d;
                double j2 = -1.0;
                double err = d - r;

                a00 += w * j0 * j0;
                a01 += w * j0 * j1;
                a02 += w * j0 * j2;
                a11 += w * j1 * j1;
                a12 += w * j1 * j2;
                a22 += w * j2 * j2;

                b0 -= w * j0 * err;
                b1 -= w * j1 * err;
                b2 -= w * j2 * err;
            }

            if (!Solve3x3(a00, a01, a02, a11, a12, a22, b0, b1, b2, out double dcx, out double dcy, out double dr))
                break;

            cx += dcx;
            cy += dcy;
            r = Math.Max(0.5, r + dr);

            if (Math.Abs(dcx) < 1e-5 && Math.Abs(dcy) < 1e-5 && Math.Abs(dr) < 1e-5)
                break;
        }

        // Evaluate strict quality on ALL boundary points (so protruding ears/caps are NEVER chopped off)
        double sumSq = 0;
        int inliers = 0;
        var normErr = new double[n];
        for (int i = 0; i < n; i++)
        {
            double e = Math.Abs(double.Hypot(pts[i].X - cx, pts[i].Y - cy) - r) / r;
            normErr[i] = e;
            sumSq += e * e;
            if (e <= 0.025)
                inliers++;
        }

        Array.Sort(normErr);
        double p98 = normErr[(int)(n * 0.98)];
        double maxDev = normErr[n - 1];
        double rms = Math.Sqrt(sumSq / n);
        double inlierFrac = (double)inliers / n;
        double areaRatio = polyArea / (Math.PI * r * r);
        double matchPct = Math.Clamp(100.0 * (1.0 - rms * 1.5), 0.0, 99.9);

        if (strict)
        {
            if (r < 1.5 || inlierFrac < 0.92 || p98 > 0.038 || maxDev > 0.06 || areaRatio < 0.94 || areaRatio > 1.06)
                return null;
        }

        double outR = Math.Max(0.5, r + offsetMm);
        var contour = BuildEllipseContour(cx, cy, outR, outR, 0.0, contourName);
        string label = strict
            ? $"Hình tròn · 4 node Bézier (khớp {matchPct:0.0}%)"
            : $"Hình tròn (ép khuôn) · 4 node Bézier";

        return new PrimitiveFitResult(ContourShapeMode.Circle, contour, matchPct, 0.0, label);
    }

    // ==================== 2. ELLIPSE (PCA + Trimmed Semi-Axis Fit) ====================

    private static PrimitiveFitResult? TryFitEllipse(
        List<PointMm> pts,
        double polyArea,
        double offsetMm,
        string contourName,
        bool strict)
    {
        int n = pts.Count;
        double cx = 0, cy = 0;
        for (int i = 0; i < n; i++)
        {
            cx += pts[i].X;
            cy += pts[i].Y;
        }
        cx /= n;
        cy /= n;

        double sxx = 0, sxy = 0, syy = 0;
        for (int i = 0; i < n; i++)
        {
            double dx = pts[i].X - cx;
            double dy = pts[i].Y - cy;
            sxx += dx * dx;
            sxy += dx * dy;
            syy += dy * dy;
        }

        double angle = 0.5 * Math.Atan2(2.0 * sxy, sxx - syy);
        // Snap near-cardinal orientations within 2 degrees
        angle = SnapAngleToRightAngles(angle, toleranceDeg: 2.0);

        double cos = Math.Cos(angle);
        double sin = Math.Sin(angle);

        double minU = double.MaxValue, maxU = double.MinValue;
        double minV = double.MaxValue, maxV = double.MinValue;
        var local = new (double U, double V)[n];

        for (int i = 0; i < n; i++)
        {
            double dx = pts[i].X - cx;
            double dy = pts[i].Y - cy;
            double u = dx * cos + dy * sin;
            double v = -dx * sin + dy * cos;
            local[i] = (u, v);
            if (u < minU) minU = u;
            if (u > maxU) maxU = u;
            if (v < minV) minV = v;
            if (v > maxV) maxV = v;
        }

        // Recenter to bounding box midpoint in principal frame
        double midU = 0.5 * (minU + maxU);
        double midV = 0.5 * (minV + maxV);
        cx += midU * cos - midV * sin;
        cy += midU * sin + midV * cos;

        double rx = Math.Max(0.5, 0.5 * (maxU - minU));
        double ry = Math.Max(0.5, 0.5 * (maxV - minV));

        for (int i = 0; i < n; i++)
            local[i] = (local[i].U - midU, local[i].V - midV);

        // Refine (u0, v0, rx, ry) via 8 iterations of Trimmed IRLS Gauss-Newton (immune to 1-sided JPG shadow, zero drift!)
        double u0 = 0.0, v0 = 0.0;
        var weights = new double[n];
        Array.Fill(weights, 1.0);
        var errs = new double[n];
        Span<double> j = stackalloc double[4];

        for (int iter = 0; iter < 8; iter++)
        {
            if (iter >= 2)
            {
                for (int i = 0; i < n; i++)
                    errs[i] = Math.Abs(ApproxEllipseSignedDist(local[i].U - u0, local[i].V - v0, rx, ry));

                var sorted = (double[])errs.Clone();
                Array.Sort(sorted);
                double cut = sorted[(int)(n * 0.88)];
                double scale = Math.Max(cut, Math.Min(rx, ry) * 0.004);

                for (int i = 0; i < n; i++)
                {
                    if (errs[i] <= cut)
                        weights[i] = 1.0;
                    else
                    {
                        double ratio = scale / Math.Max(1e-9, errs[i]);
                        weights[i] = Math.Max(0.01, ratio * ratio * 0.15);
                    }
                }
            }

            // Gauss-Newton on f_i = hypot((u-u0)/rx, (v-v0)/ry) - 1
            var a = new double[4, 4];
            var b = new double[4];

            for (int i = 0; i < n; i++)
            {
                double au = (local[i].U - u0) / rx;
                double bv = (local[i].V - v0) / ry;
                double q = double.Hypot(au, bv);
                if (q < 1e-9) continue;

                double w = weights[i];
                double err = q - 1.0;
                j[0] = -au / (q * rx);
                j[1] = -bv / (q * ry);
                j[2] = -(au * au) / (q * rx);
                j[3] = -(bv * bv) / (q * ry);

                for (int r = 0; r < 4; r++)
                {
                    b[r] -= w * j[r] * err;
                    for (int c = 0; c < 4; c++)
                        a[r, c] += w * j[r] * j[c];
                }
            }

            if (!SolveLinearSystem(a, b, 4, out var delta))
                break;

            u0 += Math.Clamp(delta[0], -rx * 0.25, rx * 0.25);
            v0 += Math.Clamp(delta[1], -ry * 0.25, ry * 0.25);
            rx = Math.Max(0.5, rx + Math.Clamp(delta[2], -rx * 0.25, rx * 0.25));
            ry = Math.Max(0.5, ry + Math.Clamp(delta[3], -ry * 0.25, ry * 0.25));

            if (Math.Abs(delta[0]) < 1e-5 && Math.Abs(delta[1]) < 1e-5 &&
                Math.Abs(delta[2]) < 1e-5 && Math.Abs(delta[3]) < 1e-5)
                break;
        }

        cx += u0 * cos - v0 * sin;
        cy += u0 * sin + v0 * cos;
        for (int i = 0; i < n; i++)
            local[i] = (local[i].U - u0, local[i].V - v0);

        double rMin = Math.Min(rx, ry);
        double rMax = Math.Max(rx, ry);
        double sumSq = 0;
        int inliers = 0;
        var normErr = new double[n];

        for (int i = 0; i < n; i++)
        {
            double e = Math.Abs(ApproxEllipseSignedDist(local[i].U, local[i].V, rx, ry)) / Math.Max(0.5, rMin);
            normErr[i] = e;
            sumSq += e * e;
            if (e <= 0.025)
                inliers++;
        }

        Array.Sort(normErr);
        double p98 = normErr[(int)(n * 0.98)];
        double maxDev = normErr[n - 1];
        double rms = Math.Sqrt(sumSq / n);
        double inlierFrac = (double)inliers / n;
        double areaRatio = polyArea / (Math.PI * rx * ry);
        double matchPct = Math.Clamp(100.0 * (1.0 - rms * 1.5), 0.0, 99.9);

        if (strict)
        {
            // Circles should already have been handled; keep Ellipse for genuinely elliptical shapes
            if (rMin < 1.5 || rMin / rMax > 0.985 || inlierFrac < 0.93 || p98 > 0.035 || maxDev > 0.06 || areaRatio < 0.94 || areaRatio > 1.06)
                return null;
        }

        double outRx = Math.Max(0.5, rx + offsetMm);
        double outRy = Math.Max(0.5, ry + offsetMm);
        var contour = BuildEllipseContour(cx, cy, outRx, outRy, angle, contourName);
        string label = strict
            ? $"Hình elip · 4 node Bézier (khớp {matchPct:0.0}%)"
            : $"Hình elip (ép khuôn) · 4 node Bézier";

        return new PrimitiveFitResult(ContourShapeMode.Ellipse, contour, matchPct, 0.0, label);
    }

    private static double ApproxEllipseSignedDist(double u, double v, double rx, double ry)
    {
        double f = (u * u) / (rx * rx) + (v * v) / (ry * ry) - 1.0;
        double gx = 2.0 * u / (rx * rx);
        double gy = 2.0 * v / (ry * ry);
        double g = double.Hypot(gx, gy);
        return g > 1e-12 ? f / g : 0.0;
    }

    // ==================== 3. RECTANGLE / SQUARE / ROUNDED RECT / CAPSULE ====================

    private static PrimitiveFitResult? TryFitRectangle(
        IReadOnlyList<PointMm> pts,
        double polyArea,
        double offsetMm,
        double? manualCornerRadiusMm,
        string contourName,
        bool strict,
        double? overrideCornerRadiusMm = null)
    {
        if (pts.Count < 3)
            return null;

        // Manual / Forced Rectangle ("Cưỡng ép bế bo tròn"): always wrap an upright axis-aligned
        // bounding box [minX..maxX] x [minY..maxY] around the foreground silhouette after Alpha/background removal.
        if (!strict)
        {
            double minX = double.MaxValue, maxX = double.MinValue;
            double minY = double.MaxValue, maxY = double.MinValue;
            for (int i = 0; i < pts.Count; i++)
            {
                var p = pts[i];
                if (p.X < minX) minX = p.X;
                if (p.X > maxX) maxX = p.X;
                if (p.Y < minY) minY = p.Y;
                if (p.Y > maxY) maxY = p.Y;
            }

            double fw = maxX - minX;
            double fh = maxY - minY;
            if (fw < 1.0 || fh < 1.0)
                return null;

            double fcx = 0.5 * (minX + maxX);
            double fcy = 0.5 * (minY + maxY);
            double fOutW = Math.Max(1.0, fw + 2.0 * offsetMm);
            double fOutH = Math.Max(1.0, fh + 2.0 * offsetMm);
            double fMaxR = 0.5 * Math.Min(fOutW, fOutH);
            double reqR = manualCornerRadiusMm ?? 0.0;
            double fOutR = reqR <= 0.02 ? 0.0 : Math.Clamp(reqR, 0.0, fMaxR);

            var fContour = BuildRoundedRectContour(fcx, fcy, fOutW, fOutH, angleRad: 0.0, fOutR, fOutR, contourName);
            bool fIsSquare = Math.Abs(fOutW - fOutH) / Math.Max(fOutW, fOutH) <= 0.03;
            string fShapeName = fOutR > 0.05
                ? (fIsSquare ? $"Hình vuông bo góc (R{fOutR:0.#}mm)" : $"Hình chữ nhật bo góc (R{fOutR:0.#}mm)")
                : (fIsSquare ? "Hình vuông" : "Hình chữ nhật");
            string fLabel = $"{fShapeName} (ép khuôn) · {fContour.VectorNodeCount} node";
            return new PrimitiveFitResult(ContourShapeMode.Rectangle, fContour, 100.0, Math.Round(fOutR, 1), fLabel);
        }

        var hull = ComputeConvexHull(pts);
        if (hull.Count < 3)
            return null;

        // Find minimum-area bounding box over all hull edge orientations + axis-aligned 0°
        double bestArea = double.MaxValue;
        double bestAngle = 0.0;
        double bestMinU = 0, bestMaxU = 0, bestMinV = 0, bestMaxV = 0;

        void EvaluateAngle(double ang)
        {
            double c = Math.Cos(ang);
            double s = Math.Sin(ang);
            double mnU = double.MaxValue, mxU = double.MinValue;
            double mnV = double.MaxValue, mxV = double.MinValue;
            for (int i = 0; i < hull.Count; i++)
            {
                double u = hull[i].X * c + hull[i].Y * s;
                double v = -hull[i].X * s + hull[i].Y * c;
                if (u < mnU) mnU = u;
                if (u > mxU) mxU = u;
                if (v < mnV) mnV = v;
                if (v > mxV) mxV = v;
            }
            double area = (mxU - mnU) * (mxV - mnV);
            if (area < bestArea)
            {
                bestArea = area;
                bestAngle = ang;
                bestMinU = mnU;
                bestMaxU = mxU;
                bestMinV = mnV;
                bestMaxV = mxV;
            }
        }

        EvaluateAngle(0.0);
        for (int i = 0; i < hull.Count; i++)
        {
            var a = hull[i];
            var b = hull[(i + 1) % hull.Count];
            double dx = b.X - a.X;
            double dy = b.Y - a.Y;
            if (dx * dx + dy * dy < 1e-9) continue;
            EvaluateAngle(Math.Atan2(dy, dx));
        }

        // Snap near-upright rectangles within 2° (or up to 5° when a single corner blip skewed the hull box).
        double snapped = SnapAngleToRightAngles(bestAngle, toleranceDeg: 2.0);
        if (Math.Abs(snapped - bestAngle) <= 1e-9)
        {
            bestAngle = snapped;
        }
        else
        {
            double snapped5 = SnapAngleToRightAngles(bestAngle, toleranceDeg: 5.0);
            if (Math.Abs(snapped5 - bestAngle) > 1e-9 &&
                TrimmedBoxAreaAtAngle(pts, snapped5) <= 1.015 * TrimmedBoxAreaAtAngle(pts, bestAngle))
            {
                bestAngle = snapped5;
            }
        }

        double cos = Math.Cos(bestAngle);
        double sin = Math.Sin(bestAngle);
        bestMinU = double.MaxValue; bestMaxU = double.MinValue;
        bestMinV = double.MaxValue; bestMaxV = double.MinValue;
        for (int i = 0; i < pts.Count; i++)
        {
            double u = pts[i].X * cos + pts[i].Y * sin;
            double v = -pts[i].X * sin + pts[i].Y * cos;
            if (u < bestMinU) bestMinU = u;
            if (u > bestMaxU) bestMaxU = u;
            if (v < bestMinV) bestMinV = v;
            if (v > bestMaxV) bestMaxV = v;
        }

        double w = bestMaxU - bestMinU;
        double h = bestMaxV - bestMinV;
        if (w < 1.0 || h < 1.0)
            return null;

        double midU = 0.5 * (bestMinU + bestMaxU);
        double midV = 0.5 * (bestMinV + bestMaxV);
        double cx = midU * cos - midV * sin;
        double cy = midU * sin + midV * cos;

        double minSide = Math.Min(w, h);
        double maxSide = Math.Max(w, h);
        double halfW = 0.5 * w;
        double halfH = 0.5 * h;
        double maxCornerR = 0.5 * minSide;

        // Transform points to box-centered local coordinates
        int n = pts.Count;
        var local = new (double U, double V)[n];
        for (int i = 0; i < n; i++)
        {
            double dx = pts[i].X - cx;
            double dy = pts[i].Y - cy;
            local[i] = (dx * cos + dy * sin, -dx * sin + dy * cos);
        }

        if (strict && TryTrimSingleSideOutlierBlip(local, n, ref halfW, ref halfH, out double shiftU, out double shiftV))
        {
            double newW = 2.0 * halfW;
            double newH = 2.0 * halfH;
            double newMinSide = Math.Min(newW, newH);
            var (oldRx, oldRy) = FitRectCornerPair(local, w * 0.5, h * 0.5, polyArea);
            double oldRms = ComputeEllipticalRoundedRectRms(local, w * 0.5, h * 0.5, oldRx, oldRy);

            var shiftedLocal = new (double U, double V)[n];
            for (int i = 0; i < n; i++)
                shiftedLocal[i] = (local[i].U - shiftU, local[i].V - shiftV);

            var (trimRx, trimRy) = FitRectCornerPair(shiftedLocal, halfW, halfH, polyArea);
            double trimRms = ComputeEllipticalRoundedRectRms(shiftedLocal, halfW, halfH, trimRx, trimRy);
            if (trimRms < oldRms * 0.98)
            {
                w = newW;
                h = newH;
                minSide = newMinSide;
                maxSide = Math.Max(w, h);
                maxCornerR = 0.5 * minSide;
                cx += shiftU * cos - shiftV * sin;
                cy += shiftU * sin + shiftV * cos;
                local = shiftedLocal;
            }
            else
            {
                halfW = 0.5 * w;
                halfH = 0.5 * h;
            }
        }

        double chosenRx, chosenRy;
        if (manualCornerRadiusMm.HasValue)
        {
            chosenRx = chosenRy = Math.Clamp(manualCornerRadiusMm.Value, 0.0, maxCornerR);
        }
        else
        {
            (chosenRx, chosenRy) = FitRectCornerPair(local, halfW, halfH, polyArea);
        }

        // Evaluate exact (circular or elliptical) Rounded-Rectangle SDF error in BOTH physical mm and relative %
        double tolInlierMm = Math.Min(0.45, minSide * 0.012);
        double sumSqMm = 0;
        int inliers = 0;
        var errMm = new double[n];
        for (int i = 0; i < n; i++)
        {
            double dMm = Math.Abs(EllipticalRoundedRectSdf(local[i].U, local[i].V, halfW, halfH, chosenRx, chosenRy));
            errMm[i] = dMm;
            sumSqMm += dMm * dMm;
            if (dMm <= tolInlierMm)
                inliers++;
        }

        Array.Sort(errMm);
        double p98Mm = errMm[(int)(n * 0.98)];
        double maxDevMm = errMm[n - 1];
        double rmsMm = Math.Sqrt(sumSqMm / n);
        double inlierFrac = (double)inliers / n;
        double expectedArea = w * h - (4.0 - Math.PI) * chosenRx * chosenRy;
        double areaRatio = polyArea / Math.Max(1.0, expectedArea);
        double matchPct = Math.Clamp(100.0 * (1.0 - (rmsMm / minSide) * 2.5), 0.0, 99.9);

        if (strict)
        {
            // Never classify a pure ellipse as an elliptical-corner rectangle (both straight spans vanished!)
            bool noFlatH = (halfW - chosenRx) <= minSide * 0.04;
            bool noFlatV = (halfH - chosenRy) <= minSide * 0.04;
            if (noFlatH && noFlatV)
                return null;

            // Strict physical-mm + relative fidelity gates so deformed barrel/superellipse fits are NEVER accepted!
            double maxRmsAllowed = Math.Min(0.32, minSide * 0.008);
            double maxP98Allowed = Math.Min(0.60, minSide * 0.018);
            double maxDevAllowed = Math.Min(1.05, minSide * 0.028);

            if (inlierFrac < 0.95 || rmsMm > maxRmsAllowed || p98Mm > maxP98Allowed ||
                maxDevMm > maxDevAllowed || areaRatio < 0.965 || areaRatio > 1.035)
                return null;
        }

        double outW = Math.Max(1.0, w + 2.0 * offsetMm);
        double outH = Math.Max(1.0, h + 2.0 * offsetMm);
        double outRx, outRy;
        if (overrideCornerRadiusMm.HasValue && overrideCornerRadiusMm.Value > 0.02)
        {
            double maxOutR = 0.5 * Math.Min(outW, outH);
            outRx = outRy = Math.Clamp(overrideCornerRadiusMm.Value, 0.0, maxOutR);
            chosenRx = chosenRy = outRx;
        }
        else
        {
            outRx = chosenRx <= 0.02 ? 0.0 : Math.Clamp(chosenRx + offsetMm, 0.0, 0.5 * outW);
            outRy = chosenRy <= 0.02 ? 0.0 : Math.Clamp(chosenRy + offsetMm, 0.0, 0.5 * outH);
        }

        var contour = BuildRoundedRectContour(cx, cy, outW, outH, bestAngle, outRx, outRy, contourName);

        bool isSquare = Math.Abs(w - h) / maxSide <= 0.03;
        bool isEllipticalCorner = Math.Abs(chosenRx - chosenRy) > 0.4;
        bool isCapsule = !isEllipticalCorner && chosenRx >= maxCornerR * 0.94 && maxSide / minSide >= 1.12;
        bool isStretchedCapsule = isEllipticalCorner &&
                                  ((halfH - chosenRy <= minSide * 0.04 && halfW - chosenRx > minSide * 0.05) ||
                                   (halfW - chosenRx <= minSide * 0.04 && halfH - chosenRy > minSide * 0.05));

        string shapeName = isCapsule || isStretchedCapsule
            ? "Hình viên thuốc"
            : isEllipticalCorner
                ? $"Hình chữ nhật bo elip ({chosenRx:0.#}×{chosenRy:0.#}mm)"
                : chosenRx > 0.05
                    ? (isSquare ? $"Hình vuông bo góc (R{chosenRx:0.#}mm)" : $"Hình chữ nhật bo góc (R{chosenRx:0.#}mm)")
                    : (isSquare ? "Hình vuông" : "Hình chữ nhật");

        string label = strict
            ? $"{shapeName} · {contour.VectorNodeCount} node (khớp {matchPct:0.0}%)"
            : $"{shapeName} (ép khuôn) · {contour.VectorNodeCount} node";

        return new PrimitiveFitResult(ContourShapeMode.Rectangle, contour, matchPct, Math.Round(Math.Min(chosenRx, chosenRy), 1), label);
    }

    private static double RoundedRectSdf(double u, double v, double halfW, double halfH, double r)
    {
        double qx = Math.Abs(u) - (halfW - r);
        double qy = Math.Abs(v) - (halfH - r);
        double outDist = double.Hypot(Math.Max(qx, 0.0), Math.Max(qy, 0.0));
        double inDist = Math.Min(Math.Max(qx, qy), 0.0);
        return outDist + inDist - r;
    }

    /// <summary>
    /// Signed distance to a rounded rectangle with independent elliptical corner radii (<paramref name="rx"/>, <paramref name="ry"/>).
    /// Reduces to exact circular <see cref="RoundedRectSdf"/> when rx == ry, and handles stretched capsules (ry == halfH or rx == halfW).
    /// </summary>
    private static double EllipticalRoundedRectSdf(double u, double v, double halfW, double halfH, double rx, double ry)
    {
        if (Math.Abs(rx - ry) <= 1e-6)
            return RoundedRectSdf(u, v, halfW, halfH, rx);

        double ax = Math.Abs(u);
        double ay = Math.Abs(v);
        double sx = Math.Max(0.0, halfW - rx);
        double sy = Math.Max(0.0, halfH - ry);

        if (ax > sx && ay > sy && rx > 0.02 && ry > 0.02)
            return ApproxEllipseSignedDist(ax - sx, ay - sy, rx, ry);

        if (ax <= sx && ay <= sy)
            return Math.Max(ax - halfW, ay - halfH);

        if (ax <= sx)
            return ay - halfH;

        return ax - halfW;
    }

    private static double ComputeEllipticalRoundedRectRms(
        (double U, double V)[] local,
        double halfW,
        double halfH,
        double rx,
        double ry)
    {
        double s = 0;
        for (int i = 0; i < local.Length; i++)
        {
            double d = EllipticalRoundedRectSdf(local[i].U, local[i].V, halfW, halfH, rx, ry);
            s += d * d;
        }
        return Math.Sqrt(s / local.Length);
    }

    private static (double Rx, double Ry) FitEllipticalCornerRadii(
        (double U, double V)[] local,
        double halfW,
        double halfH,
        double missingArea,
        double isoSeed)
    {
        double minSide = 2.0 * Math.Min(halfW, halfH);
        double flatBand = Math.Max(0.25, minSide * 0.015);
        const double phi = 0.61803398875;

        double OptimizeRxForFixedRy(double ryFixed, double seedRx)
        {
            double lo = Math.Max(0.0, seedRx - halfW * 0.35);
            double hi = Math.Min(halfW, seedRx + halfW * 0.35);
            for (int iter = 0; iter < 16; iter++)
            {
                double x1 = hi - phi * (hi - lo);
                double x2 = lo + phi * (hi - lo);
                if (ComputeEllipticalRoundedRectRms(local, halfW, halfH, x1, ryFixed) <
                    ComputeEllipticalRoundedRectRms(local, halfW, halfH, x2, ryFixed))
                    hi = x2;
                else
                    lo = x1;
            }
            return 0.5 * (lo + hi);
        }

        double OptimizeRyForFixedRx(double rxFixed, double seedRy)
        {
            double lo = Math.Max(0.0, seedRy - halfH * 0.35);
            double hi = Math.Min(halfH, seedRy + halfH * 0.35);
            for (int iter = 0; iter < 16; iter++)
            {
                double y1 = hi - phi * (hi - lo);
                double y2 = lo + phi * (hi - lo);
                if (ComputeEllipticalRoundedRectRms(local, halfW, halfH, rxFixed, y1) <
                    ComputeEllipticalRoundedRectRms(local, halfW, halfH, rxFixed, y2))
                    hi = y2;
                else
                    lo = y1;
            }
            return 0.5 * (lo + hi);
        }

        // Estimate flat horizontal & vertical spans directly from points hugging the outer box edges
        double maxFlatU = 0.0;
        double maxFlatV = 0.0;
        for (int i = 0; i < local.Length; i++)
        {
            double au = Math.Abs(local[i].U);
            double av = Math.Abs(local[i].V);
            if (av >= halfH - flatBand && au > maxFlatU) maxFlatU = au;
            if (au >= halfW - flatBand && av > maxFlatV) maxFlatV = av;
        }

        double rxEdge = Math.Clamp(halfW - maxFlatU, 0.0, halfW);
        double ryEdge = Math.Clamp(halfH - maxFlatV, 0.0, halfH);

        // Exact closed-form area seeds for horizontal & vertical stretched capsules: Area = W*H - (4 - pi)*rx*ry
        double rxHorizCapsule = Math.Clamp(missingArea / ((4.0 - Math.PI) * Math.Max(0.5, halfH)), 0.0, halfW);
        double ryVertCapsule = Math.Clamp(missingArea / ((4.0 - Math.PI) * Math.Max(0.5, halfW)), 0.0, halfH);

        double bestRx = isoSeed, bestRy = isoSeed;
        double bestRms = ComputeEllipticalRoundedRectRms(local, halfW, halfH, bestRx, bestRy);

        void TryCandidate(double candRx, double candRy)
        {
            candRx = Math.Clamp(candRx, 0.0, halfW);
            candRy = Math.Clamp(candRy, 0.0, halfH);
            double rms = ComputeEllipticalRoundedRectRms(local, halfW, halfH, candRx, candRy);
            if (rms < bestRms)
            {
                bestRms = rms;
                bestRx = candRx;
                bestRy = candRy;
            }
        }

        TryCandidate(rxEdge, ryEdge);
        TryCandidate(OptimizeRxForFixedRy(halfH, rxHorizCapsule), halfH);
        TryCandidate(halfW, OptimizeRyForFixedRx(halfW, ryVertCapsule));

        // 3 alternating golden-section coordinate sweeps on rx and ry from best seed
        double curRx = bestRx, curRy = bestRy;
        for (int sweep = 0; sweep < 3; sweep++)
        {
            curRx = OptimizeRxForFixedRy(curRy, curRx);
            curRy = OptimizeRyForFixedRx(curRx, curRy);
        }
        TryCandidate(curRx, curRy);

        // If near-capsule, re-optimize the free axis at exact halfH / halfW so snapping never leaves a stale radius!
        if (halfH - bestRy < minSide * 0.03)
        {
            double optRx = OptimizeRxForFixedRy(halfH, bestRx);
            double snapRms = ComputeEllipticalRoundedRectRms(local, halfW, halfH, optRx, halfH);
            if (snapRms <= Math.Max(bestRms * 1.15, bestRms + 0.04))
            {
                bestRx = optRx;
                bestRy = halfH;
                bestRms = snapRms;
            }
        }
        if (halfW - bestRx < minSide * 0.03)
        {
            double optRy = OptimizeRyForFixedRx(halfW, bestRy);
            double snapRms = ComputeEllipticalRoundedRectRms(local, halfW, halfH, halfW, optRy);
            if (snapRms <= Math.Max(bestRms * 1.15, bestRms + 0.04))
            {
                bestRx = halfW;
                bestRy = optRy;
            }
        }

        if (bestRx < minSide * 0.02) bestRx = 0.0;
        if (bestRy < minSide * 0.02) bestRy = 0.0;

        return (bestRx, bestRy);
    }

    private static double RefineRoundedRectRadius(
        (double U, double V)[] local,
        double halfW,
        double halfH,
        double rInitial,
        double maxR)
    {
        double Score(double r)
        {
            double s = 0;
            for (int i = 0; i < local.Length; i++)
            {
                double d = RoundedRectSdf(local[i].U, local[i].V, halfW, halfH, r);
                s += d * d;
            }
            return s;
        }

        double bestR = rInitial;
        double bestScore = Score(rInitial);

        // Coarse check including 0 and capsule maxR
        double[] seeds = { 0.0, maxR, rInitial * 0.85, rInitial * 1.15 };
        foreach (double s in seeds)
        {
            double c = Math.Clamp(s, 0.0, maxR);
            double sc = Score(c);
            if (sc < bestScore)
            {
                bestScore = sc;
                bestR = c;
            }
        }

        // Golden-section refinement around bestR
        double lo = Math.Max(0.0, bestR - maxR * 0.15);
        double hi = Math.Min(maxR, bestR + maxR * 0.15);
        const double phi = 0.61803398875;
        for (int iter = 0; iter < 12; iter++)
        {
            double x1 = hi - phi * (hi - lo);
            double x2 = lo + phi * (hi - lo);
            if (Score(x1) < Score(x2))
                hi = x2;
            else
                lo = x1;
        }

        double refined = 0.5 * (lo + hi);
        return Score(refined) < bestScore ? refined : bestR;
    }

    private static (double Rx, double Ry) FitRectCornerPair(
        (double U, double V)[] local,
        double halfW,
        double halfH,
        double polyArea)
    {
        double w = 2.0 * halfW;
        double h = 2.0 * halfH;
        double minSide = Math.Min(w, h);
        double maxCornerR = 0.5 * minSide;
        double boxArea = w * h;
        double missingArea = Math.Max(0.0, boxArea - polyArea);
        if (polyArea / Math.Max(1.0, boxArea) >= 0.985)
            return (0.0, 0.0);

        double rEst = Math.Clamp(Math.Sqrt(missingArea / (4.0 - Math.PI)), 0.0, maxCornerR);
        double isoR = RefineRoundedRectRadius(local, halfW, halfH, rEst, maxCornerR);
        if (isoR < minSide * 0.025)
            isoR = 0.0;

        double chosenRx = isoR;
        double chosenRy = isoR;

        double isoRms = ComputeEllipticalRoundedRectRms(local, halfW, halfH, isoR, isoR);
        if (isoRms > Math.Min(0.22, minSide * 0.005))
        {
            var (fitRx, fitRy) = FitEllipticalCornerRadii(local, halfW, halfH, missingArea, isoR);
            double anisoRms = ComputeEllipticalRoundedRectRms(local, halfW, halfH, fitRx, fitRy);
            if (anisoRms < isoRms * 0.72)
            {
                chosenRx = fitRx;
                chosenRy = fitRy;
            }
        }

        double maxR = Math.Max(chosenRx, chosenRy);
        if (maxR > 0.05 && Math.Abs(chosenRx - chosenRy) <= Math.Max(0.4, maxR * 0.06))
        {
            double avgR = Math.Clamp(0.5 * (chosenRx + chosenRy), 0.0, maxCornerR);
            chosenRx = chosenRy = avgR;
        }

        return (chosenRx, chosenRy);
    }

    private static double TrimmedBoxAreaAtAngle(IReadOnlyList<PointMm> pts, double angleRad)
    {
        int n = pts.Count;
        var uVals = new double[n];
        var vVals = new double[n];
        double cos = Math.Cos(angleRad);
        double sin = Math.Sin(angleRad);
        for (int i = 0; i < n; i++)
        {
            uVals[i] = pts[i].X * cos + pts[i].Y * sin;
            vVals[i] = -pts[i].X * sin + pts[i].Y * cos;
        }
        Array.Sort(uVals);
        Array.Sort(vVals);
        int lo = Math.Clamp((int)(n * 0.03), 0, n - 1);
        int hi = Math.Clamp((int)(n * 0.97), lo, n - 1);
        return Math.Max(0.1, uVals[hi] - uVals[lo]) * Math.Max(0.1, vVals[hi] - vVals[lo]);
    }

    private static bool TryTrimSingleSideOutlierBlip(
        (double U, double V)[] local,
        int n,
        ref double halfW,
        ref double halfH,
        out double shiftU,
        out double shiftV)
    {
        shiftU = 0.0;
        shiftV = 0.0;
        if (n < 32)
            return false;

        var uVals = new double[n];
        var vVals = new double[n];
        for (int i = 0; i < n; i++)
        {
            uVals[i] = local[i].U;
            vVals[i] = local[i].V;
        }
        Array.Sort(uVals);
        Array.Sort(vVals);

        int maxBlipCount = Math.Max(1, (int)Math.Floor(n * 0.03) - 1);
        int idxLow = Math.Clamp((int)(n * 0.04), 1, n - 2);
        int idxHigh = Math.Clamp((int)(n * 0.96), 1, n - 2);

        double uMin = -halfW, uMax = halfW, vMin = -halfH, vMax = halfH;
        bool changed = false;

        double candUMin = uVals[idxLow];
        if (candUMin - uMin > 0.15)
        {
            int outside = 0;
            for (int i = 0; i < n && uVals[i] < candUMin - 0.05; i++) outside++;
            if (outside <= maxBlipCount) { uMin = candUMin; changed = true; }
        }

        double candUMax = uVals[idxHigh];
        if (uMax - candUMax > 0.15)
        {
            int outside = 0;
            for (int i = n - 1; i >= 0 && uVals[i] > candUMax + 0.05; i--) outside++;
            if (outside <= maxBlipCount) { uMax = candUMax; changed = true; }
        }

        double candVMin = vVals[idxLow];
        if (candVMin - vMin > 0.15)
        {
            int outside = 0;
            for (int i = 0; i < n && vVals[i] < candVMin - 0.05; i++) outside++;
            if (outside <= maxBlipCount) { vMin = candVMin; changed = true; }
        }

        double candVMax = vVals[idxHigh];
        if (vMax - candVMax > 0.15)
        {
            int outside = 0;
            for (int i = n - 1; i >= 0 && vVals[i] > candVMax + 0.05; i--) outside++;
            if (outside <= maxBlipCount) { vMax = candVMax; changed = true; }
        }

        if (!changed || uMax - uMin < 1.0 || vMax - vMin < 1.0)
            return false;

        shiftU = 0.5 * (uMin + uMax);
        shiftV = 0.5 * (vMin + vMax);
        halfW = 0.5 * (uMax - uMin);
        halfH = 0.5 * (vMax - vMin);
        return true;
    }

    // ==================== 4 & 5. TRIANGLE (3-GON) & HEXAGON (6-GON) ====================

    private static PrimitiveFitResult? TryFitConvexKgon(
        List<PointMm> pts,
        double polyArea,
        int k,
        double offsetMm,
        string contourName,
        bool strict)
    {
        var hull = ComputeConvexHull(pts);
        if (hull.Count < k)
            return null;

        var reduced = ReduceConvexPolygonToKVertices(hull, k);
        if (reduced.Count != k)
            return null;

        // Ensure CCW winding
        if (SignedArea(reduced) < 0)
            reduced.Reverse();

        double kgonArea = Math.Abs(SignedArea(reduced));
        if (kgonArea < 2.0)
            return null;

        if (strict && RefineKgonEdgesTrimmed(reduced, pts, Math.Sqrt(kgonArea)) is { } refinedKgon)
        {
            reduced = refinedKgon;
            kgonArea = Math.Abs(SignedArea(reduced));
        }

        // Edge sanity check (no degenerate tiny edges pretending to be extra sides)
        double minEdge = double.MaxValue, maxEdge = 0.0;
        for (int i = 0; i < k; i++)
        {
            double len = reduced[i].DistanceTo(reduced[(i + 1) % k]);
            if (len < minEdge) minEdge = len;
            if (len > maxEdge) maxEdge = len;
        }
        if (maxEdge < 1.0)
            return null;

        double minSideScale = Math.Sqrt(kgonArea);
        int n = pts.Count;
        double sumSq = 0;
        int inliers = 0;
        var normErr = new double[n];

        for (int i = 0; i < n; i++)
        {
            double d = DistancePointToClosedPolygon(pts[i], reduced) / minSideScale;
            normErr[i] = d;
            sumSq += d * d;
            if (d <= 0.022)
                inliers++;
        }

        Array.Sort(normErr);
        double p98 = normErr[(int)(n * 0.98)];
        double maxDev = normErr[n - 1];
        double rms = Math.Sqrt(sumSq / n);
        double inlierFrac = (double)inliers / n;
        double areaRatio = polyArea / kgonArea;
        double matchPct = Math.Clamp(100.0 * (1.0 - rms * 1.8), 0.0, 99.9);

        if (strict)
        {
            double minEdgeRatio = k == 6 ? 0.20 : 0.15;
            if (minEdge / maxEdge < minEdgeRatio)
                return null;

            if (inlierFrac < 0.94 || p98 > 0.030 || maxDev > 0.055 || areaRatio < 0.95 || areaRatio > 1.05)
                return null;
        }

        var finalVerts = Math.Abs(offsetMm) > 0.005
            ? OffsetConvexPolygonMiter(reduced, offsetMm)
            : reduced;

        var contour = BuildPolygonContour(finalVerts, contourName);
        var mode = k == 3 ? ContourShapeMode.Triangle : ContourShapeMode.Hexagon;
        string vnName = k == 3 ? "Hình tam giác" : "Hình lục giác";
        string label = strict
            ? $"{vnName} · {k} node (khớp {matchPct:0.0}%)"
            : $"{vnName} (ép khuôn) · {k} node";

        return new PrimitiveFitResult(mode, contour, matchPct, 0.0, label);
    }

    /// <summary>
    /// Reduces a CCW convex polygon to exactly <paramref name="k"/> vertices by iteratively flushing the
    /// least-area-impact edge outward (intersecting its adjacent edges), preserving sharp geometric corners
    /// even when JPG/PNG raster corners are slightly rounded.
    /// </summary>
    private static List<PointMm> ReduceConvexPolygonToKVertices(List<PointMm> hull, int k)
    {
        var poly = new List<PointMm>(hull);
        if (SignedArea(poly) < 0)
            poly.Reverse();

        while (poly.Count > k)
        {
            int m = poly.Count;
            int bestFlushIdx = -1;
            double bestFlushAddedArea = double.MaxValue;
            PointMm bestFlushPt = default;

            for (int i = 0; i < m; i++)
            {
                var pPrev = poly[(i - 1 + m) % m];
                var pA = poly[i];
                var pB = poly[(i + 1) % m];
                var pNext = poly[(i + 2) % m];

                if (TryIntersectLines(pPrev, pA, pNext, pB, out var inter, out double t1, out double t2))
                {
                    // Must extend FORWARD past pA (t1 >= 1) and FORWARD from pNext past pB (t2 >= 1)
                    if (t1 >= 0.999 && t2 >= 0.999 && t1 < 50.0 && t2 < 50.0)
                    {
                        double addedArea = 0.5 * Math.Abs(Cross(pB.X - pA.X, pB.Y - pA.Y, inter.X - pA.X, inter.Y - pA.Y));
                        if (addedArea < bestFlushAddedArea)
                        {
                            bestFlushAddedArea = addedArea;
                            bestFlushIdx = i;
                            bestFlushPt = inter;
                        }
                    }
                }
            }

            if (bestFlushIdx >= 0)
            {
                int nextIdx = (bestFlushIdx + 1) % m;
                if (nextIdx > bestFlushIdx)
                {
                    poly[bestFlushIdx] = bestFlushPt;
                    poly.RemoveAt(nextIdx);
                }
                else
                {
                    // Wrap-around: bestFlushIdx == m - 1, nextIdx == 0
                    poly[0] = bestFlushPt;
                    poly.RemoveAt(bestFlushIdx);
                }
            }
            else
            {
                // Fallback: drop vertex with smallest triangle area loss
                int bestDrop = 0;
                double minDropArea = double.MaxValue;
                for (int i = 0; i < m; i++)
                {
                    var prev = poly[(i - 1 + m) % m];
                    var cur = poly[i];
                    var next = poly[(i + 1) % m];
                    double a = 0.5 * Math.Abs(Cross(cur.X - prev.X, cur.Y - prev.Y, next.X - prev.X, next.Y - prev.Y));
                    if (a < minDropArea)
                    {
                        minDropArea = a;
                        bestDrop = i;
                    }
                }
                poly.RemoveAt(bestDrop);
            }
        }

        return poly;
    }

    private static List<PointMm>? RefineKgonEdgesTrimmed(
        List<PointMm> reduced,
        List<PointMm> pts,
        double minSideScale)
    {
        int k = reduced.Count;
        double bandTol = Math.Max(0.5, 0.04 * minSideScale);
        var edgeLines = new (PointMm A, PointMm B)[k];

        for (int e = 0; e < k; e++)
        {
            var a = reduced[e];
            var b = reduced[(e + 1) % k];
            double abx = b.X - a.X;
            double aby = b.Y - a.Y;
            double lenSq = abx * abx + aby * aby;
            double len = Math.Sqrt(lenSq);
            if (len < 1.0)
                return null;

            double nx = aby / len;
            double ny = -abx / len;

            var bandPts = new List<PointMm>(pts.Count / k + 4);
            for (int i = 0; i < pts.Count; i++)
            {
                var p = pts[i];
                double px = p.X - a.X;
                double py = p.Y - a.Y;
                double t = (px * abx + py * aby) / lenSq;
                if (t < 0.12 || t > 0.88)
                    continue;
                double d = Math.Abs(px * nx + py * ny);
                if (d <= bandTol)
                    bandPts.Add(p);
            }

            if (bandPts.Count < 4)
            {
                edgeLines[e] = (a, b);
                continue;
            }

            double mx = 0.0, my = 0.0;
            foreach (var bp in bandPts) { mx += bp.X; my += bp.Y; }
            mx /= bandPts.Count;
            my /= bandPts.Count;

            double sxx = 0.0, sxy = 0.0, syy = 0.0;
            foreach (var bp in bandPts)
            {
                double dx = bp.X - mx;
                double dy = bp.Y - my;
                sxx += dx * dx;
                sxy += dx * dy;
                syy += dy * dy;
            }

            double ang = 0.5 * Math.Atan2(2.0 * sxy, sxx - syy);
            double ux = Math.Cos(ang), uy = Math.Sin(ang);
            if (ux * abx + uy * aby < 0)
            {
                ux = -ux;
                uy = -uy;
            }

            edgeLines[e] = (new PointMm(mx, my), new PointMm(mx + ux * len, my + uy * len));
        }

        var refined = new List<PointMm>(k);
        for (int i = 0; i < k; i++)
        {
            var ePrev = edgeLines[(i - 1 + k) % k];
            var eCurr = edgeLines[i];
            if (!TryIntersectLines(ePrev.A, ePrev.B, eCurr.A, eCurr.B, out var inter, out _, out _))
                return null;
            refined.Add(inter);
        }

        if (SignedArea(refined) <= 2.0)
            return null;

        for (int i = 0; i < k; i++)
        {
            var p0 = refined[i];
            var p1 = refined[(i + 1) % k];
            var p2 = refined[(i + 2) % k];
            if (Cross(p1.X - p0.X, p1.Y - p0.Y, p2.X - p1.X, p2.Y - p1.Y) <= 0.0)
                return null;
        }

        double ComputeRms(IReadOnlyList<PointMm> poly)
        {
            double s = 0.0;
            for (int i = 0; i < pts.Count; i++)
            {
                double d = DistancePointToClosedPolygon(pts[i], poly);
                s += d * d;
            }
            return Math.Sqrt(s / pts.Count);
        }

        return ComputeRms(refined) < ComputeRms(reduced) ? refined : null;
    }

    private static List<PointMm> OffsetConvexPolygonMiter(List<PointMm> ccwVerts, double offsetMm)
    {
        int k = ccwVerts.Count;
        var shiftedEdges = new (PointMm A, PointMm B)[k];

        for (int i = 0; i < k; i++)
        {
            var a = ccwVerts[i];
            var b = ccwVerts[(i + 1) % k];
            double dx = b.X - a.X;
            double dy = b.Y - a.Y;
            double len = double.Hypot(dx, dy);
            if (len < 1e-9)
                return ccwVerts;

            // Outward normal for CCW polygon is (dy/len, -dx/len)
            double nx = dy / len;
            double ny = -dx / len;
            shiftedEdges[i] = (
                new PointMm(a.X + nx * offsetMm, a.Y + ny * offsetMm),
                new PointMm(b.X + nx * offsetMm, b.Y + ny * offsetMm));
        }

        var result = new List<PointMm>(k);
        for (int i = 0; i < k; i++)
        {
            var ePrev = shiftedEdges[(i - 1 + k) % k];
            var eCurr = shiftedEdges[i];
            if (TryIntersectLines(ePrev.A, ePrev.B, eCurr.A, eCurr.B, out var inter, out _, out _))
                result.Add(inter);
            else
                result.Add(eCurr.A);
        }

        // Guard against extreme negative offset inverting the polygon
        if (SignedArea(result) <= 0.5)
        {
            double cx = ccwVerts.Average(p => p.X);
            double cy = ccwVerts.Average(p => p.Y);
            return ccwVerts.Select(p => new PointMm(cx + (p.X - cx) * 0.2, cy + (p.Y - cy) * 0.2)).ToList();
        }

        return result;
    }

    // ==================== CONTOUR BUILDERS ====================

    private static CutPolyline BuildEllipseContour(
        double cx,
        double cy,
        double rx,
        double ry,
        double angleRad,
        string name)
    {
        double cos = Math.Cos(angleRad);
        double sin = Math.Sin(angleRad);

        PointMm Map(double u, double v) => new(cx + u * cos - v * sin, cy + u * sin + v * cos);

        double kx = rx * Kappa;
        double ky = ry * Kappa;

        var start = Map(rx, 0);
        var segments = new List<ContourSegment>(4)
        {
            ContourSegment.CubicTo(Map(rx, ky), Map(kx, ry), Map(0, ry)),
            ContourSegment.CubicTo(Map(-kx, ry), Map(-rx, ky), Map(-rx, 0)),
            ContourSegment.CubicTo(Map(-rx, -ky), Map(-kx, -ry), Map(0, -ry)),
            ContourSegment.CubicTo(Map(kx, -ry), Map(rx, -ky), start)
        };

        var flat = PotraceVectorizer.FlattenBezierLoopToPolyline(start, segments, flatnessMm: 0.015);
        return new CutPolyline
        {
            Name = name,
            LayerName = "CutContour",
            IsClosed = true,
            IsVisible = true,
            Points = flat,
            BezierStart = start,
            BezierSegments = segments
        };
    }

    private static CutPolyline BuildRoundedRectContour(
        double cx,
        double cy,
        double widthMm,
        double heightMm,
        double angleRad,
        double rxMm,
        double ryMm,
        string name)
    {
        double cos = Math.Cos(angleRad);
        double sin = Math.Sin(angleRad);
        double hw = 0.5 * widthMm;
        double hh = 0.5 * heightMm;
        double rx = Math.Clamp(rxMm, 0.0, hw);
        double ry = Math.Clamp(ryMm, 0.0, hh);

        PointMm Map(double u, double v) => new(cx + u * cos - v * sin, cy + u * sin + v * cos);

        if (rx <= 0.02 || ry <= 0.02)
        {
            var p0 = Map(-hw, -hh);
            var p1 = Map(hw, -hh);
            var p2 = Map(hw, hh);
            var p3 = Map(-hw, hh);
            return new CutPolyline
            {
                Name = name,
                LayerName = "CutContour",
                IsClosed = true,
                IsVisible = true,
                Points = new List<PointMm> { p0, p1, p2, p3 },
                BezierStart = p0,
                BezierSegments = new List<ContourSegment>
                {
                    ContourSegment.LineTo(p1),
                    ContourSegment.LineTo(p2),
                    ContourSegment.LineTo(p3),
                    ContourSegment.LineTo(p0)
                }
            };
        }

        double kx = rx * Kappa;
        double ky = ry * Kappa;
        var segs = new List<ContourSegment>(8);
        bool hasH = hw - rx > 0.02;
        bool hasV = hh - ry > 0.02;

        // Start at bottom-left after bottom-left corner
        var start = Map(-hw + rx, -hh);

        // Bottom edge
        if (hasH) segs.Add(ContourSegment.LineTo(Map(hw - rx, -hh)));
        // Bottom-right arc
        segs.Add(ContourSegment.CubicTo(Map(hw - rx + kx, -hh), Map(hw, -hh + ry - ky), Map(hw, -hh + ry)));
        // Right edge
        if (hasV) segs.Add(ContourSegment.LineTo(Map(hw, hh - ry)));
        // Top-right arc
        segs.Add(ContourSegment.CubicTo(Map(hw, hh - ry + ky), Map(hw - rx + kx, hh), Map(hw - rx, hh)));
        // Top edge
        if (hasH) segs.Add(ContourSegment.LineTo(Map(-hw + rx, hh)));
        // Top-left arc
        segs.Add(ContourSegment.CubicTo(Map(-hw + rx - kx, hh), Map(-hw, hh - ry + ky), Map(-hw, hh - ry)));
        // Left edge
        if (hasV) segs.Add(ContourSegment.LineTo(Map(-hw, -hh + ry)));
        // Bottom-left arc closing to start
        segs.Add(ContourSegment.CubicTo(Map(-hw, -hh + ry - ky), Map(-hw + rx - kx, -hh), start));

        var flat = PotraceVectorizer.FlattenBezierLoopToPolyline(start, segs, flatnessMm: 0.015);
        return new CutPolyline
        {
            Name = name,
            LayerName = "CutContour",
            IsClosed = true,
            IsVisible = true,
            Points = flat,
            BezierStart = start,
            BezierSegments = segs
        };
    }

    private static CutPolyline BuildPolygonContour(List<PointMm> verts, string name)
    {
        var start = verts[0];
        var segs = new List<ContourSegment>(verts.Count);
        for (int i = 1; i < verts.Count; i++)
            segs.Add(ContourSegment.LineTo(verts[i]));
        segs.Add(ContourSegment.LineTo(start));

        return new CutPolyline
        {
            Name = name,
            LayerName = "CutContour",
            IsClosed = true,
            IsVisible = true,
            Points = new List<PointMm>(verts),
            BezierStart = start,
            BezierSegments = segs
        };
    }

    // ==================== GEOMETRY UTILITIES ====================

    private static List<PointMm> ResampleClosedUniform(IReadOnlyList<PointMm> pts, int count)
    {
        int n = pts.Count;
        var cum = new double[n + 1];
        for (int i = 0; i < n; i++)
            cum[i + 1] = cum[i] + pts[i].DistanceTo(pts[(i + 1) % n]);

        double total = cum[n];
        if (total < 1e-6)
            return new List<PointMm>();

        var res = new List<PointMm>(count);
        int seg = 0;
        for (int k = 0; k < count; k++)
        {
            double target = total * k / count;
            while (seg + 1 < n && cum[seg + 1] < target)
                seg++;

            double segLen = cum[seg + 1] - cum[seg];
            double t = segLen > 1e-12 ? (target - cum[seg]) / segLen : 0.0;
            var a = pts[seg];
            var b = pts[(seg + 1) % n];
            res.Add(new PointMm(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t));
        }

        return res;
    }

    private static double SignedArea(IReadOnlyList<PointMm> pts)
    {
        double s = 0;
        int n = pts.Count;
        for (int i = 0; i < n; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % n];
            s += a.X * b.Y - b.X * a.Y;
        }
        return 0.5 * s;
    }

    private static List<PointMm> ComputeConvexHull(IReadOnlyList<PointMm> pts)
    {
        var sorted = pts.OrderBy(p => p.X).ThenBy(p => p.Y).ToList();
        var hull = new List<PointMm>(sorted.Count * 2);

        foreach (var p in sorted)
        {
            while (hull.Count >= 2 && Cross(hull[^1].X - hull[^2].X, hull[^1].Y - hull[^2].Y, p.X - hull[^2].X, p.Y - hull[^2].Y) <= 0)
                hull.RemoveAt(hull.Count - 1);
            hull.Add(p);
        }

        int lowerCount = hull.Count;
        for (int i = sorted.Count - 2; i >= 0; i--)
        {
            var p = sorted[i];
            while (hull.Count > lowerCount && Cross(hull[^1].X - hull[^2].X, hull[^1].Y - hull[^2].Y, p.X - hull[^2].X, p.Y - hull[^2].Y) <= 0)
                hull.RemoveAt(hull.Count - 1);
            hull.Add(p);
        }

        if (hull.Count > 1)
            hull.RemoveAt(hull.Count - 1);
        return hull;
    }

    private static double DistancePointToClosedPolygon(PointMm p, IReadOnlyList<PointMm> poly)
    {
        double bestSq = double.MaxValue;
        int n = poly.Count;
        for (int i = 0; i < n; i++)
        {
            var a = poly[i];
            var b = poly[(i + 1) % n];
            double abx = b.X - a.X;
            double aby = b.Y - a.Y;
            double lenSq = abx * abx + aby * aby;
            double t = lenSq > 1e-12 ? Math.Clamp(((p.X - a.X) * abx + (p.Y - a.Y) * aby) / lenSq, 0.0, 1.0) : 0.0;
            double dx = p.X - (a.X + t * abx);
            double dy = p.Y - (a.Y + t * aby);
            double dSq = dx * dx + dy * dy;
            if (dSq < bestSq) bestSq = dSq;
        }
        return Math.Sqrt(bestSq);
    }

    private static bool TryIntersectLines(
        PointMm a1, PointMm a2,
        PointMm b1, PointMm b2,
        out PointMm intersection,
        out double tA,
        out double tB)
    {
        double dax = a2.X - a1.X, day = a2.Y - a1.Y;
        double dbx = b2.X - b1.X, dby = b2.Y - b1.Y;
        double denom = Cross(dax, day, dbx, dby);
        if (Math.Abs(denom) < 1e-10)
        {
            intersection = default;
            tA = tB = 0;
            return false;
        }

        double rx = b1.X - a1.X;
        double ry = b1.Y - a1.Y;
        tA = Cross(rx, ry, dbx, dby) / denom;
        tB = Cross(rx, ry, dax, day) / denom;
        intersection = new PointMm(a1.X + tA * dax, a1.Y + tA * day);
        return true;
    }

    private static double SnapAngleToRightAngles(double angleRad, double toleranceDeg)
    {
        double tolRad = toleranceDeg * Math.PI / 180.0;
        double quarter = Math.PI * 0.5;
        double nearest = Math.Round(angleRad / quarter) * quarter;
        return Math.Abs(angleRad - nearest) <= tolRad ? nearest : angleRad;
    }

    private static double Cross(double ax, double ay, double bx, double by) => ax * by - ay * bx;

    private static bool SolveLinearSystem(double[,] a, double[] b, int dim, out double[] x)
    {
        x = new double[dim];
        var m = new double[dim, dim + 1];
        for (int r = 0; r < dim; r++)
        {
            for (int c = 0; c < dim; c++)
                m[r, c] = a[r, c];
            m[r, dim] = b[r];
        }

        for (int col = 0; col < dim; col++)
        {
            int pivot = col;
            double maxVal = Math.Abs(m[col, col]);
            for (int r = col + 1; r < dim; r++)
            {
                if (Math.Abs(m[r, col]) > maxVal)
                {
                    maxVal = Math.Abs(m[r, col]);
                    pivot = r;
                }
            }
            if (maxVal < 1e-12)
                return false;

            if (pivot != col)
            {
                for (int c = col; c <= dim; c++)
                    (m[col, c], m[pivot, c]) = (m[pivot, c], m[col, c]);
            }

            double inv = 1.0 / m[col, col];
            for (int c = col; c <= dim; c++)
                m[col, c] *= inv;

            for (int r = 0; r < dim; r++)
            {
                if (r == col) continue;
                double f = m[r, col];
                for (int c = col; c <= dim; c++)
                    m[r, c] -= f * m[col, c];
            }
        }

        for (int i = 0; i < dim; i++)
            x[i] = m[i, dim];
        return true;
    }

    private static bool Solve3x3(
        double a00, double a01, double a02,
        double a11, double a12, double a22,
        double b0, double b1, double b2,
        out double x0, out double x1, out double x2)
    {
        double[,] m =
        {
            { a00, a01, a02, b0 },
            { a01, a11, a12, b1 },
            { a02, a12, a22, b2 }
        };

        for (int col = 0; col < 3; col++)
        {
            int pivot = col;
            double maxVal = Math.Abs(m[col, col]);
            for (int r = col + 1; r < 3; r++)
            {
                if (Math.Abs(m[r, col]) > maxVal)
                {
                    maxVal = Math.Abs(m[r, col]);
                    pivot = r;
                }
            }
            if (maxVal < 1e-12)
            {
                x0 = x1 = x2 = 0;
                return false;
            }

            if (pivot != col)
            {
                for (int c = col; c < 4; c++)
                    (m[col, c], m[pivot, c]) = (m[pivot, c], m[col, c]);
            }

            double inv = 1.0 / m[col, col];
            for (int c = col; c < 4; c++)
                m[col, c] *= inv;

            for (int r = 0; r < 3; r++)
            {
                if (r == col) continue;
                double f = m[r, col];
                for (int c = col; c < 4; c++)
                    m[r, c] -= f * m[col, c];
            }
        }

        x0 = m[0, 3];
        x1 = m[1, 3];
        x2 = m[2, 3];
        return true;
    }
}
