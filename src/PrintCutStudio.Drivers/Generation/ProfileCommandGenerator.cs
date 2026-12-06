using System.Globalization;
using System.Text;
using PrintCutStudio.Core.Models;
using PrintCutStudio.Core.Services;
using PrintCutStudio.Drivers.Models;
using PrintCutStudio.Drivers.Utilities;

namespace PrintCutStudio.Drivers.Generation;

public interface ICommandGenerator
{
    GeneratedCutPayload Generate(CutJob job, MachineProfile profile);
}

/// <summary>
/// Step 3 Dynamic Profile Command Generator.
/// Translates a machine-agnostic CutJob (mm) into raw cutter bytes using a JSON MachineProfile.
/// </summary>
public sealed class ProfileCommandGenerator : ICommandGenerator
{
    public GeneratedCutPayload Generate(CutJob job, MachineProfile profile)
        => Generate(job, profile, cutOrderOptions: null);

    public GeneratedCutPayload Generate(CutJob job, MachineProfile profile, CutOrderOptions? cutOrderOptions)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(profile);

        // Select protocol matching the job's registration mark type (Circle vs CornerL)
        var protocol = profile.GetProtocolForMarkType(job.RegistrationMarks.Type);

        double unitsPerMm = profile.UnitsPerMm > 0 ? profile.UnitsPerMm : 40.0;
        var (paper, cutPaths) = NormalizeJobForFeedAxis(job.Paper, job.CutPaths, profile.PortraitFeedMode);

        if (cutOrderOptions != null)
        {
            var optimized = CutPathOptimizer.Optimize(cutPaths, paper.CutAreaWidthMm, paper.CutAreaHeightMm, cutOrderOptions);
            cutPaths = optimized.OrderedPaths;
        }

        long paperW = ToUnits(paper.WidthMm, unitsPerMm);
        long paperH = ToUnits(paper.HeightMm, unitsPerMm);
        long marginLeft = ToUnits(paper.MarginLeftMm, unitsPerMm);
        long marginRight = ToUnits(paper.MarginRightMm, unitsPerMm);
        long marginTop = ToUnits(paper.MarginTopMm, unitsPerMm);
        long marginBottom = ToUnits(paper.MarginBottomMm, unitsPerMm);
        long cutW = ToUnits(paper.CutAreaWidthMm, unitsPerMm);
        long cutH = ToUnits(paper.CutAreaHeightMm, unitsPerMm);

        var sb = new StringBuilder();

        // 1. Header
        string header = FormatDocumentTemplate(
            protocol.HeaderTemplate ?? string.Empty,
            cutW, cutH, paperW, paperH, marginLeft, marginRight, marginTop, marginBottom, paper);
        sb.Append(header);

        // 2. Cut polylines
        string penUpTemplate = protocol.PenUpCmd ?? "U{x},{y} ";
        string penDownTemplate = protocol.PenDownCmd ?? "D{x},{y} ";
        bool multiPointPenDown = protocol.MultiPointPenDown;

        var (downVerb, downSep, downSuffix) = ParseMoveTemplateParts(penDownTemplate);

        foreach (var path in cutPaths)
        {
            if (!path.IsVisible || path.Points.Count < 2)
                continue;

            var expandedPoints = OvercutProcessor.ApplyOvercut(path, profile.OvercutMm);
            if (expandedPoints.Count < 2)
                continue;

            // First point -> PenUp
            var (ux0, uy0) = TransformToMachineUnits(
                expandedPoints[0],
                paper.CutAreaWidthMm,
                paper.CutAreaHeightMm,
                profile);

            sb.Append(penUpTemplate
                .Replace("{x}", ux0.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
                .Replace("{y}", uy0.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase));

            if (multiPointPenDown)
            {
                // Compact polyline syntax: D{x1},{y1},{x2},{y2},...{suffix}
                sb.Append(downVerb);
                for (int i = 1; i < expandedPoints.Count; i++)
                {
                    var (ux, uy) = TransformToMachineUnits(
                        expandedPoints[i],
                        paper.CutAreaWidthMm,
                        paper.CutAreaHeightMm,
                        profile);

                    if (i > 1) sb.Append(downSep);
                    sb.Append(ux.ToString(CultureInfo.InvariantCulture));
                    sb.Append(downSep);
                    sb.Append(uy.ToString(CultureInfo.InvariantCulture));
                }
                sb.Append(downSuffix);
            }
            else
            {
                for (int i = 1; i < expandedPoints.Count; i++)
                {
                    var (ux, uy) = TransformToMachineUnits(
                        expandedPoints[i],
                        paper.CutAreaWidthMm,
                        paper.CutAreaHeightMm,
                        profile);

                    string cmd = penDownTemplate
                        .Replace("{x}", ux.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
                        .Replace("{y}", uy.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase);
                    sb.Append(cmd);
                }
            }
        }

        // 3. Footer
        string footer = FormatDocumentTemplate(
            protocol.FooterTemplate ?? string.Empty,
            cutW, cutH, paperW, paperH, marginLeft, marginRight, marginTop, marginBottom, paper);
        sb.Append(footer);

        string commandText = sb.ToString();
        byte[] magicBytes = string.IsNullOrEmpty(protocol.MagicPrefix)
            ? Array.Empty<byte>()
            : Encoding.ASCII.GetBytes(protocol.MagicPrefix);

        string encodingMode = protocol.PayloadEncoding?.Trim() ?? GenericByteCipher.PlainEncoding;
        bool isEncoded = !string.IsNullOrEmpty(encodingMode) &&
                         !encodingMode.Equals(GenericByteCipher.PlainEncoding, StringComparison.OrdinalIgnoreCase);

        byte[] encodedBody = GenericByteCipher.Encode(commandText, protocol);

        byte[] prefixBytes = HexFormatter.ParseHexString(protocol.PrefixHex);
        byte[] suffixBytes = HexFormatter.ParseHexString(protocol.SuffixHex);

        int totalLen = prefixBytes.Length + magicBytes.Length + encodedBody.Length + suffixBytes.Length;
        var finalBytes = new byte[totalLen];
        int offset = 0;
        if (prefixBytes.Length > 0)
        {
            Buffer.BlockCopy(prefixBytes, 0, finalBytes, offset, prefixBytes.Length);
            offset += prefixBytes.Length;
        }
        if (magicBytes.Length > 0)
        {
            Buffer.BlockCopy(magicBytes, 0, finalBytes, offset, magicBytes.Length);
            offset += magicBytes.Length;
        }
        Buffer.BlockCopy(encodedBody, 0, finalBytes, offset, encodedBody.Length);
        offset += encodedBody.Length;
        if (suffixBytes.Length > 0)
        {
            Buffer.BlockCopy(suffixBytes, 0, finalBytes, offset, suffixBytes.Length);
        }

        string displayText = isEncoded
            ? $"[{encodingMode} (key=0x{protocol.CipherKey:X2}) | {finalBytes.Length} bytes]\n{commandText}"
            : commandText;

        return new GeneratedCutPayload(displayText, finalBytes);
    }

    private static (string Verb, string Sep, string Suffix) ParseMoveTemplateParts(string template)
    {
        int xIdx = template.IndexOf("{x}", StringComparison.OrdinalIgnoreCase);
        int yIdx = template.IndexOf("{y}", StringComparison.OrdinalIgnoreCase);
        if (xIdx < 0 || yIdx < 0 || yIdx <= xIdx)
            return ("D", ",", " ");

        string verb = template[..xIdx];
        string sep = template[(xIdx + 3)..yIdx];
        string suffix = template[(yIdx + 3)..];
        return (verb, string.IsNullOrEmpty(sep) ? "," : sep, suffix);
    }

    public static (long X, long Y) TransformToMachineUnits(
        PointMm cutAreaPointMm,
        double cutAreaWidthMm,
        double cutAreaHeightMm,
        MachineProfile profile)
    {
        double x = cutAreaPointMm.X;
        double y = cutAreaPointMm.Y;

        switch (profile.Origin?.Trim().ToLowerInvariant())
        {
            case "topleft":
                y = cutAreaHeightMm - y;
                break;
            case "bottomright":
                x = cutAreaWidthMm - x;
                break;
            case "topright":
                x = cutAreaWidthMm - x;
                y = cutAreaHeightMm - y;
                break;
            case "bottomleft":
            default:
                break;
        }

        if (profile.InvertX)
            x = cutAreaWidthMm - x;

        if (profile.InvertY)
            y = cutAreaHeightMm - y;

        double unitsPerMm = profile.UnitsPerMm > 0 ? profile.UnitsPerMm : 40.0;
        return (ToUnits(x, unitsPerMm), ToUnits(y, unitsPerMm));
    }

    private static string FormatDocumentTemplate(
        string template,
        long cutW,
        long cutH,
        long paperW,
        long paperH,
        long marginLeft,
        long marginRight,
        long marginTop,
        long marginBottom,
        PaperSheet paper)
    {
        return template
            .Replace("{cut_w}", cutW.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{cut_h}", cutH.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{paper_w}", paperW.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{paper_h}", paperH.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{margin_x}", marginLeft.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{margin_y}", marginBottom.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{margin_left}", marginLeft.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{margin_right}", marginRight.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{margin_top}", marginTop.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{margin_bottom}", marginBottom.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{cut_w_mm}", paper.CutAreaWidthMm.ToString("0.##", CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{cut_h_mm}", paper.CutAreaHeightMm.ToString("0.##", CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{paper_w_mm}", paper.WidthMm.ToString("0.##", CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{paper_h_mm}", paper.HeightMm.ToString("0.##", CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Shared canonical machine-space preparation used by both <see cref="Generate(CutJob, MachineProfile, CutOrderOptions?)"/>
    /// and the Cut Order Preview simulator so the preview animation matches physical cutter motion 1:1.
    /// </summary>
    public static (PaperSheet MachinePaper, CutOrderOptimizationResult Optimized, bool WasAutoRotated) PrepareMachineSpacePreview(
        CutJob job,
        MachineProfile profile,
        CutOrderOptions options)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(options);

        var (machinePaper, machinePaths) = NormalizeJobForFeedAxis(job.Paper, job.CutPaths, profile.PortraitFeedMode);
        bool rotated = !ReferenceEquals(machinePaper, job.Paper);
        var optimized = CutPathOptimizer.Optimize(machinePaths, machinePaper.CutAreaWidthMm, machinePaper.CutAreaHeightMm, options);
        return (machinePaper, optimized, rotated);
    }

    private static (PaperSheet Paper, IReadOnlyList<CutPolyline> CutPaths) NormalizeJobForFeedAxis(
        PaperSheet sourcePaper,
        IReadOnlyList<CutPolyline> sourcePaths,
        string? portraitFeedMode)
    {
        if (sourcePaper.HeightMm <= sourcePaper.WidthMm + 0.01 || string.IsNullOrWhiteSpace(portraitFeedMode))
            return (sourcePaper, sourcePaths);

        bool rotateCcw = portraitFeedMode.Equals("Rotate90CCW", StringComparison.OrdinalIgnoreCase);
        bool rotateCw = !rotateCcw && portraitFeedMode.Equals("Rotate90CW", StringComparison.OrdinalIgnoreCase);
        if (!rotateCcw && !rotateCw)
            return (sourcePaper, sourcePaths);

        double oldCutW = sourcePaper.CutAreaWidthMm;
        double oldCutH = sourcePaper.CutAreaHeightMm;

        // Rigid +90° (CCW: Top edge becomes Left/Leading X=0) or -90° (CW: Bottom edge becomes Left/Leading X=0)
        // Jacobian det = +1 -> strictly non-mirrored physical rotation matching how the printed sheet enters the feeder!
        var rotatedPaper = new PaperSheet
        {
            Name = sourcePaper.Name,
            WidthMm = sourcePaper.HeightMm,
            HeightMm = sourcePaper.WidthMm,
            PrintMarginLeftMm = rotateCcw ? sourcePaper.PrintMarginTopMm : sourcePaper.PrintMarginBottomMm,
            PrintMarginRightMm = rotateCcw ? sourcePaper.PrintMarginBottomMm : sourcePaper.PrintMarginTopMm,
            PrintMarginBottomMm = rotateCcw ? sourcePaper.PrintMarginLeftMm : sourcePaper.PrintMarginRightMm,
            PrintMarginTopMm = rotateCcw ? sourcePaper.PrintMarginRightMm : sourcePaper.PrintMarginLeftMm,
            MarginLeftMm = rotateCcw ? sourcePaper.MarginTopMm : sourcePaper.MarginBottomMm,
            MarginRightMm = rotateCcw ? sourcePaper.MarginBottomMm : sourcePaper.MarginTopMm,
            MarginBottomMm = rotateCcw ? sourcePaper.MarginLeftMm : sourcePaper.MarginRightMm,
            MarginTopMm = rotateCcw ? sourcePaper.MarginRightMm : sourcePaper.MarginLeftMm
        };

        PointMm RotatePt(PointMm p) => rotateCcw
            ? new PointMm(oldCutH - p.Y, p.X)
            : new PointMm(p.Y, oldCutW - p.X);

        var rotatedPaths = new List<CutPolyline>(sourcePaths.Count);
        foreach (var path in sourcePaths)
        {
            var pts = new List<PointMm>(path.Points.Count);
            foreach (var pt in path.Points)
                pts.Add(RotatePt(pt));

            rotatedPaths.Add(new CutPolyline
            {
                Name = path.Name,
                LayerName = path.LayerName,
                IsClosed = path.IsClosed,
                IsVisible = path.IsVisible,
                Points = pts
            });
        }

        return (rotatedPaper, rotatedPaths);
    }

    private static long ToUnits(double mm, double unitsPerMm)
        => (long)Math.Round(mm * unitsPerMm, MidpointRounding.AwayFromZero);
}
