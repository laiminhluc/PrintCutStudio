using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using PrintCutStudio.Core.Models;
using SkiaSharp;

namespace PrintCutStudio.Drivers.Export;

/// <summary>
/// Pure-C# ISO 32000-1 PDF composer producing true 1:1 commercial print PDFs:
/// - Standards: PDF 1.4, PDF/X-4 (with MediaBox/TrimBox/BleedBox/OutputIntents), PDF/X-1a:2001 (flattened pure DeviceCMYK)
/// - Color spaces: KeepOriginal (incl. CMYK JPEG passthrough), real ICC-profiled DeviceCMYK, or sRGB
/// - Shared Image XObject deduplication (1 stored image per design even if repeated 500x)
/// - Native vector registration marks (pure 100% K-only CMYK) and native Cubic Bézier CutContours (RedProof or Spot Color /CutContour)
/// </summary>
internal static class NativePdfWriter
{
    public const double PointsPerMm = 72.0 / 25.4;

    private sealed class PdfObjectBuilder
    {
        private readonly List<(int ObjNum, byte[] Body)> _objects = new();
        private int _nextObjNum = 1;

        public int ReserveId() => _nextObjNum++;

        public int AddObject(string body) => AddObject(Encoding.ASCII.GetBytes(body));

        public int AddObject(byte[] body)
        {
            int id = _nextObjNum++;
            _objects.Add((id, body));
            return id;
        }

        public void SetObject(int id, string body) => _objects.Add((id, Encoding.ASCII.GetBytes(body)));
        public void SetObject(int id, byte[] body) => _objects.Add((id, body));

        public int AddStreamObject(string dictEntriesWithoutLength, byte[] rawStreamBytes, bool compressFlate = true)
        {
            byte[] payload = compressFlate ? CompressZlib(rawStreamBytes) : rawStreamBytes;
            string filter = compressFlate ? "/Filter /FlateDecode " : string.Empty;
            string header = $"<< {dictEntriesWithoutLength} {filter}/Length {payload.Length} >>\nstream\n";
            byte[] headerBytes = Encoding.ASCII.GetBytes(header);
            byte[] footerBytes = Encoding.ASCII.GetBytes("\nendstream");

            var combined = new byte[headerBytes.Length + payload.Length + footerBytes.Length];
            Buffer.BlockCopy(headerBytes, 0, combined, 0, headerBytes.Length);
            Buffer.BlockCopy(payload, 0, combined, headerBytes.Length, payload.Length);
            Buffer.BlockCopy(footerBytes, 0, combined, headerBytes.Length + payload.Length, footerBytes.Length);
            return AddObject(combined);
        }

        public void WriteTo(Stream output, int catalogObjId, int infoObjId, string pdfVersion = "1.4")
        {
            var sorted = _objects.OrderBy(o => o.ObjNum).ToList();
            int maxId = sorted.Count > 0 ? sorted[^1].ObjNum : 0;
            var offsets = new long[maxId + 1];

            using var ms = new MemoryStream();
            void WriteAscii(string s)
            {
                byte[] b = Encoding.ASCII.GetBytes(s);
                ms.Write(b, 0, b.Length);
            }

            // Header + binary comment (required by PDF/X & binary PDF spec)
            WriteAscii($"%PDF-{pdfVersion}\n");
            ms.Write(new byte[] { (byte)'%', 0xE2, 0xE3, 0xCF, 0xD3, (byte)'\n' }, 0, 6);

            foreach (var (id, body) in sorted)
            {
                offsets[id] = ms.Position;
                WriteAscii($"{id} 0 obj\n");
                ms.Write(body, 0, body.Length);
                WriteAscii("\nendobj\n");
            }

            long xrefPos = ms.Position;
            WriteAscii($"xref\n0 {maxId + 1}\n");
            WriteAscii("0000000000 65535 f \n");
            for (int i = 1; i <= maxId; i++)
            {
                WriteAscii($"{offsets[i]:D10} 00000 n \n");
            }

            string docIdHex = Guid.NewGuid().ToString("N").ToUpperInvariant();
            WriteAscii($"trailer\n<< /Size {maxId + 1} /Root {catalogObjId} 0 R /Info {infoObjId} 0 R /ID [<{docIdHex}><{docIdHex}>] >>\n");
            WriteAscii($"startxref\n{xrefPos}\n%%EOF\n");

            ms.Position = 0;
            ms.CopyTo(output);
        }
    }

    public static void WriteRasterDocument(
        Stream output,
        IReadOnlyList<NestedSheet> sheets,
        IReadOnlyDictionary<Guid, ArtworkRenderAsset> artworkLookup,
        PdfExportOptions options)
    {
        if (options.Standard == PdfStandard.PdfX1a)
        {
            WriteFlattenedPdfX1aDocument(output, sheets, artworkLookup, options);
            return;
        }

        var builder = new PdfObjectBuilder();
        int catalogId = builder.ReserveId();
        int pagesId = builder.ReserveId();

        bool useCmykOutputIntent = options.Standard == PdfStandard.PdfX4 || options.EffectiveColorSpace == PdfColorSpace.CmykIcc;
        int? outputIntentId = useCmykOutputIntent ? AddCmykOutputIntent(builder, options) : null;
        int? spotCutColorSpaceId = options.CutLineMode == PdfCutLineMode.SpotCutContour ? AddSpotCutContourColorSpace(builder) : null;

        // Deduplicate every unique sticker design into a single shared Image XObject
        var designMaxPlacedSizeMm = ComputeMaxPlacedSizeByDesign(sheets);
        var imageXObjIds = new Dictionary<Guid, int>();

        foreach (var (designId, maxSizeMm) in designMaxPlacedSizeMm)
        {
            if (!artworkLookup.TryGetValue(designId, out var asset))
                continue;

            int? imgObjId = EncodeArtworkAsImageXObject(builder, asset, maxSizeMm.W, maxSizeMm.H, options);
            if (imgObjId.HasValue)
                imageXObjIds[designId] = imgObjId.Value;
        }

        var pageIds = new List<int>(sheets.Count);
        bool cmykMarks = options.EffectiveColorSpace != PdfColorSpace.Srgb;

        foreach (var sheet in sheets)
        {
            var paper = sheet.Paper;
            double pageW = paper.WidthMm * PointsPerMm;
            double pageH = paper.HeightMm * PointsPerMm;

            var content = new StringBuilder(4096);
            var usedXObjs = new Dictionary<string, int>();
            var designToResName = new Dictionary<Guid, string>();
            int imCounter = 1;

            // 1. Place all stickers via shared Image XObjects
            foreach (var pl in sheet.Placements)
            {
                if (!imageXObjIds.TryGetValue(pl.DesignId, out int imgId))
                    continue;

                if (!designToResName.TryGetValue(pl.DesignId, out string? resName))
                {
                    resName = $"Im{imCounter++}";
                    designToResName[pl.DesignId] = resName;
                    usedXObjs[resName] = imgId;
                }

                var (a, b, c, d, e, f) = ComputeUnitPlacementMatrixPt(paper, pl);
                content.Append("q ");
                if (pl.ArtworkClipPathsMm is { Count: > 0 })
                {
                    AppendPolygonClipPath(content, paper, pl.ArtworkClipPathsMm);
                }
                if (sheet.ClipArtworkToCutBounds)
                {
                    var (cMinX, cMinY, cMaxX, cMaxY) = pl.GetCutBoundsMm();
                    if (cMaxX > cMinX && cMaxY > cMinY)
                    {
                        double cx = (paper.MarginLeftMm + cMinX) * PointsPerMm;
                        double cy = (paper.MarginBottomMm + cMinY) * PointsPerMm;
                        double cw = (cMaxX - cMinX) * PointsPerMm;
                        double ch = (cMaxY - cMinY) * PointsPerMm;
                        content.Append(Fmt(cx)).Append(' ').Append(Fmt(cy)).Append(' ')
                               .Append(Fmt(cw)).Append(' ').Append(Fmt(ch)).Append(" re W n ");
                    }
                }
                content.Append(Fmt(a)).Append(' ').Append(Fmt(b)).Append(' ')
                       .Append(Fmt(c)).Append(' ').Append(Fmt(d)).Append(' ')
                       .Append(Fmt(e)).Append(' ').Append(Fmt(f)).Append(" cm /")
                       .Append(resName).Append(" Do Q\n");
            }

            // 2. Vector registration marks (K=100% CMYK or RGB black)
            if (options.IncludeRegistrationMarks && sheet.RegistrationMarks.IsVisible)
            {
                AppendVectorRegistrationMarks(content, paper, sheet.RegistrationMarks, cmykMarks);
            }

            // 3. Optional native Cubic Bézier vector cut contours (RedProof or Spot CutContour)
            if (options.CutLineMode != PdfCutLineMode.None)
            {
                AppendVectorCutContours(content, paper, sheet, options.CutLineMode, cmykMarks);
            }

            int contentId = builder.AddStreamObject(string.Empty, Encoding.ASCII.GetBytes(content.ToString()), compressFlate: true);

            // Page Resources
            var resSb = new StringBuilder("<< /ProcSet [/PDF /ImageB /ImageC /ImageI]");
            if (usedXObjs.Count > 0)
            {
                resSb.Append(" /XObject << ");
                foreach (var kv in usedXObjs)
                    resSb.Append('/').Append(kv.Key).Append(' ').Append(kv.Value).Append(" 0 R ");
                resSb.Append(">>");
            }
            if (spotCutColorSpaceId.HasValue)
            {
                resSb.Append($" /ColorSpace << /CS_CutContour {spotCutColorSpaceId.Value} 0 R >>");
            }
            resSb.Append(" >>");

            string box = $"[0 0 {Fmt(pageW)} {Fmt(pageH)}]";
            string pageDict =
                $"<< /Type /Page /Parent {pagesId} 0 R /MediaBox {box} /CropBox {box} /TrimBox {box} /BleedBox {box} " +
                $"/Resources {resSb} /Contents {contentId} 0 R >>";
            pageIds.Add(builder.AddObject(pageDict));
        }

        string kidsStr = string.Join(" ", pageIds.Select(id => $"{id} 0 R"));
        builder.SetObject(pagesId, $"<< /Type /Pages /Kids [{kidsStr}] /Count {pageIds.Count} >>");

        var catalogSb = new StringBuilder($"<< /Type /Catalog /Pages {pagesId} 0 R");
        if (outputIntentId.HasValue)
            catalogSb.Append($" /OutputIntents [{outputIntentId.Value} 0 R]");
        catalogSb.Append(" >>");
        builder.SetObject(catalogId, catalogSb.ToString());

        int infoId = AddDocumentInfo(builder, options);
        string pdfVersion = options.Standard == PdfStandard.PdfX4 ? "1.6" : "1.4";
        builder.WriteTo(output, catalogId, infoId, pdfVersion);
    }

    /// <summary>
    /// Builds a clean single-page PDF containing ONLY a single raster artwork at [0..wPt] x [0..hPt]
    /// (preserving CMYK ICC, JPEG passthrough, or Lossless Flate + SMask), so PdfiumImpositionComposer
    /// can import it as a shared Form XObject alongside native vector PDF/SVG designs.
    /// </summary>
    public static byte[] BuildSingleArtworkMiniPdf(
        ArtworkRenderAsset asset,
        double targetWidthMm,
        double targetHeightMm,
        PdfExportOptions options,
        (double U0, double V0, double U1, double V1)? normalizedClip = null)
    {
        var builder = new PdfObjectBuilder();
        int catalogId = builder.ReserveId();
        int pagesId = builder.ReserveId();

        int? imgId = EncodeArtworkAsImageXObject(builder, asset, targetWidthMm, targetHeightMm, options);
        double wPt = Math.Max(1.0, targetWidthMm * PointsPerMm);
        double hPt = Math.Max(1.0, targetHeightMm * PointsPerMm);

        string clipOp = string.Empty;
        if (normalizedClip is { } nc && nc.U1 > nc.U0 && nc.V1 > nc.V0)
        {
            double cx = nc.U0 * wPt;
            double cy = nc.V0 * hPt;
            double cw = (nc.U1 - nc.U0) * wPt;
            double ch = (nc.V1 - nc.V0) * hPt;
            clipOp = $"{Fmt(cx)} {Fmt(cy)} {Fmt(cw)} {Fmt(ch)} re W n ";
        }

        string streamText = imgId.HasValue
            ? $"q {clipOp}{Fmt(wPt)} 0 0 {Fmt(hPt)} 0 0 cm /Im1 Do Q\n"
            : string.Empty;
        int contentId = builder.AddStreamObject(string.Empty, Encoding.ASCII.GetBytes(streamText), compressFlate: true);

        string resStr = imgId.HasValue
            ? $"<< /ProcSet [/PDF /ImageB /ImageC /ImageI] /XObject << /Im1 {imgId.Value} 0 R >> >>"
            : "<< /ProcSet [/PDF] >>";
        string box = $"[0 0 {Fmt(wPt)} {Fmt(hPt)}]";
        int pageId = builder.AddObject(
            $"<< /Type /Page /Parent {pagesId} 0 R /MediaBox {box} /Resources {resStr} /Contents {contentId} 0 R >>");

        builder.SetObject(pagesId, $"<< /Type /Pages /Kids [{pageId} 0 R] /Count 1 >>");
        builder.SetObject(catalogId, $"<< /Type /Catalog /Pages {pagesId} 0 R >>");
        int infoId = builder.AddObject("<< /Producer (PrintCutStudio) >>");

        using var ms = new MemoryStream();
        builder.WriteTo(ms, catalogId, infoId, "1.4");
        return ms.ToArray();
    }

    /// <summary>
    /// Strict PDF/X-1a:2001 mode: flattens all artwork &amp; transparency onto white at the chosen DPI (300/600),
    /// converts the page raster to true ICC DeviceCMYK (zero /SMask!), and overlays crisp vector K=100% marks &amp; cut contours.
    /// </summary>
    private static void WriteFlattenedPdfX1aDocument(
        Stream output,
        IReadOnlyList<NestedSheet> sheets,
        IReadOnlyDictionary<Guid, ArtworkRenderAsset> artworkLookup,
        PdfExportOptions options)
    {
        var builder = new PdfObjectBuilder();
        int catalogId = builder.ReserveId();
        int pagesId = builder.ReserveId();
        int? outputIntentId = AddCmykOutputIntent(builder, options);
        int? spotCutColorSpaceId = options.CutLineMode == PdfCutLineMode.SpotCutContour ? AddSpotCutContourColorSpace(builder) : null;

        int dpi = options.Dpi >= 600 ? 600 : 300;
        float pxPerMm = dpi / 25.4f;
        var pageIds = new List<int>(sheets.Count);

        foreach (var sheet in sheets)
        {
            var paper = sheet.Paper;
            double pageW = paper.WidthMm * PointsPerMm;
            double pageH = paper.HeightMm * PointsPerMm;

            // Clamp extreme huge banners cleanly to avoid OOM while honoring 300/600 DPI on standard A4/A3/SRA3 sheets
            int bmpW = Math.Clamp((int)Math.Round(paper.WidthMm * pxPerMm), 64, 14000);
            int bmpH = Math.Clamp((int)Math.Round(paper.HeightMm * pxPerMm), 64, 14000);
            float actualScale = (float)(bmpW / Math.Max(1.0, paper.WidthMm));

            using var flatBmp = new SKBitmap(new SKImageInfo(bmpW, bmpH, SKColorType.Bgra8888, SKAlphaType.Premul));
            using (var canvas = new SKCanvas(flatBmp))
            {
                canvas.Clear(SKColors.White);
                foreach (var pl in sheet.Placements)
                {
                    if (!artworkLookup.TryGetValue(pl.DesignId, out var asset))
                        continue;

                    // If source is original PDF, render directly via PDFium at exact target DPI for razor-sharp PDF/X-1a!
                    if (asset.EffectivePrintPdfBytes is { Length: > 0 })
                    {
                        using var pdfPageBmp = RenderPdfPageAtTargetSize(asset, pl.ArtworkWidthMm, pl.ArtworkHeightMm, dpi);
                        if (pdfPageBmp != null)
                        {
                            using var tempAsset = new ArtworkRenderAsset { Bitmap = pdfPageBmp };
                            PrintPdfExporter.DrawPlacementArtwork(canvas, paper, pl, tempAsset, actualScale, originScreenY: bmpH, highQuality: true, clipToCutBounds: sheet.ClipArtworkToCutBounds);
                            continue;
                        }
                    }

                    PrintPdfExporter.DrawPlacementArtwork(canvas, paper, pl, asset, actualScale, originScreenY: bmpH, highQuality: true, clipToCutBounds: sheet.ClipArtworkToCutBounds);
                }
            }

            // Convert flattened opaque page to true ICC DeviceCMYK (no SMask -> 100% PDF/X-1a compliant!)
            var (cmykBytes, _) = IccColorConverter.ConvertBitmapToCmykAndAlpha(flatBmp, options.CustomCmykIccProfilePath);
            int pageImgId = builder.AddStreamObject(
                $"/Type /XObject /Subtype /Image /Width {bmpW} /Height {bmpH} /ColorSpace /DeviceCMYK /BitsPerComponent 8",
                cmykBytes,
                compressFlate: true);

            var content = new StringBuilder(2048);
            content.Append($"q {Fmt(pageW)} 0 0 {Fmt(pageH)} 0 0 cm /ImPage Do Q\n");

            if (options.IncludeRegistrationMarks && sheet.RegistrationMarks.IsVisible)
            {
                AppendVectorRegistrationMarks(content, paper, sheet.RegistrationMarks, useCmyk: true);
            }

            if (options.CutLineMode != PdfCutLineMode.None)
            {
                AppendVectorCutContours(content, paper, sheet, options.CutLineMode, useCmyk: true);
            }

            int contentId = builder.AddStreamObject(string.Empty, Encoding.ASCII.GetBytes(content.ToString()), compressFlate: true);

            var resSb = new StringBuilder($"<< /ProcSet [/PDF /ImageC] /XObject << /ImPage {pageImgId} 0 R >>");
            if (spotCutColorSpaceId.HasValue)
                resSb.Append($" /ColorSpace << /CS_CutContour {spotCutColorSpaceId.Value} 0 R >>");
            resSb.Append(" >>");

            string box = $"[0 0 {Fmt(pageW)} {Fmt(pageH)}]";
            pageIds.Add(builder.AddObject(
                $"<< /Type /Page /Parent {pagesId} 0 R /MediaBox {box} /CropBox {box} /TrimBox {box} /BleedBox {box} " +
                $"/Resources {resSb} /Contents {contentId} 0 R >>"));
        }

        string kidsStr = string.Join(" ", pageIds.Select(id => $"{id} 0 R"));
        builder.SetObject(pagesId, $"<< /Type /Pages /Kids [{kidsStr}] /Count {pageIds.Count} >>");

        var catalogSb = new StringBuilder($"<< /Type /Catalog /Pages {pagesId} 0 R");
        if (outputIntentId.HasValue)
            catalogSb.Append($" /OutputIntents [{outputIntentId.Value} 0 R]");
        catalogSb.Append(" >>");
        builder.SetObject(catalogId, catalogSb.ToString());

        int infoId = AddDocumentInfo(builder, options);
        builder.WriteTo(output, catalogId, infoId, "1.3");
    }

    private static SKBitmap? RenderPdfPageAtTargetSize(ArtworkRenderAsset asset, double widthMm, double heightMm, int dpi)
    {
        byte[]? pdfBytes = asset.EffectivePrintPdfBytes;
        if (pdfBytes == null || pdfBytes.Length == 0)
            return null;

        try
        {
            double origWMm = Math.Max(1.0, asset.OriginalPdfWidthPt * 25.4 / 72.0);
            double origHMm = Math.Max(1.0, asset.OriginalPdfHeightPt * 25.4 / 72.0);
            double scaleFactor = Math.Max(widthMm / origWMm, heightMm / origHMm);
            int effectiveDpi = Math.Clamp((int)Math.Ceiling(dpi * Math.Max(1.0, scaleFactor)), dpi, 1200);
            return PDFtoImage.Conversion.ToImage(
                pdfBytes,
                page: asset.OriginalPdfPageIndex,
                options: new PDFtoImage.RenderOptions(Dpi: effectiveDpi, BackgroundColor: SKColors.Transparent));
        }
        catch
        {
            return null;
        }
    }

    private static int? EncodeArtworkAsImageXObject(
        PdfObjectBuilder builder,
        ArtworkRenderAsset asset,
        double targetWidthMm,
        double targetHeightMm,
        PdfExportOptions options)
    {
        var colorSpace = options.EffectiveColorSpace;

        // 1. Zero-loss JPEG passthrough (preserves original CMYK JPEG or RGB JPEG with 0% recompression!)
        if (asset.OriginalJpegBytes != null && asset.OriginalJpegBytes.Length > 0 && options.KeepOriginalImageResolution)
        {
            bool colorMatches =
                colorSpace == PdfColorSpace.KeepOriginal ||
                (colorSpace == PdfColorSpace.CmykIcc && asset.OriginalJpegIsCmyk) ||
                (colorSpace == PdfColorSpace.Srgb && !asset.OriginalJpegIsCmyk);

            if (colorMatches)
            {
                var info = IccColorConverter.InspectJpegHeader(asset.OriginalJpegBytes);
                if (info.IsValidJpeg)
                {
                    string cs = info.IsCmyk ? "/DeviceCMYK" : "/DeviceRGB";
                    string decode = info.AdobeInvertedCmyk ? " /Decode [1 0 1 0 1 0 1 0]" : string.Empty;
                    return builder.AddStreamObject(
                        $"/Type /XObject /Subtype /Image /Width {info.Width} /Height {info.Height} /ColorSpace {cs}{decode} /BitsPerComponent 8 /Filter /DCTDecode",
                        asset.OriginalJpegBytes,
                        compressFlate: false);
                }
            }
        }

        if (asset.Bitmap == null || asset.Bitmap.Width <= 0 || asset.Bitmap.Height <= 0)
            return null;

        // 2. Optional downscale ONLY when user unchecked KeepOriginalImageResolution AND source exceeds target DPI by > 15%
        SKBitmap workingBmp = asset.Bitmap;
        bool disposeWorking = false;

        if (!options.KeepOriginalImageResolution && targetWidthMm > 0.5 && targetHeightMm > 0.5)
        {
            int targetPxW = Math.Max(8, (int)Math.Round(targetWidthMm / 25.4 * options.Dpi));
            int targetPxH = Math.Max(8, (int)Math.Round(targetHeightMm / 25.4 * options.Dpi));
            if (asset.Bitmap.Width > targetPxW * 1.15 || asset.Bitmap.Height > targetPxH * 1.15)
            {
                double scale = Math.Min((double)targetPxW / asset.Bitmap.Width, (double)targetPxH / asset.Bitmap.Height);
                int nw = Math.Max(8, (int)Math.Round(asset.Bitmap.Width * scale));
                int nh = Math.Max(8, (int)Math.Round(asset.Bitmap.Height * scale));
                var resized = asset.Bitmap.Resize(new SKImageInfo(nw, nh, SKColorType.Bgra8888, SKAlphaType.Premul), SKFilterQuality.High);
                if (resized != null)
                {
                    workingBmp = resized;
                    disposeWorking = true;
                }
            }
        }

        try
        {
            int w = workingBmp.Width;
            int h = workingBmp.Height;

            if (colorSpace == PdfColorSpace.CmykIcc)
            {
                var (cmykBytes, alphaBytes) = IccColorConverter.ConvertBitmapToCmykAndAlpha(workingBmp, options.CustomCmykIccProfilePath);
                string smaskEntry = string.Empty;
                if (alphaBytes != null)
                {
                    int smaskId = builder.AddStreamObject(
                        $"/Type /XObject /Subtype /Image /Width {w} /Height {h} /ColorSpace /DeviceGray /BitsPerComponent 8",
                        alphaBytes,
                        compressFlate: true);
                    smaskEntry = $" /SMask {smaskId} 0 R";
                }

                return builder.AddStreamObject(
                    $"/Type /XObject /Subtype /Image /Width {w} /Height {h} /ColorSpace /DeviceCMYK /BitsPerComponent 8{smaskEntry}",
                    cmykBytes,
                    compressFlate: true);
            }
            else
            {
                var (rgbBytes, alphaBytes) = IccColorConverter.ExtractRgbAndAlpha(workingBmp);
                string smaskEntry = string.Empty;
                if (alphaBytes != null)
                {
                    int smaskId = builder.AddStreamObject(
                        $"/Type /XObject /Subtype /Image /Width {w} /Height {h} /ColorSpace /DeviceGray /BitsPerComponent 8",
                        alphaBytes,
                        compressFlate: true);
                    smaskEntry = $" /SMask {smaskId} 0 R";
                }

                // Opaque RGB + JPEG 95% option -> compact high-quality DCTDecode
                if (alphaBytes == null && options.ImageCompression == PdfImageCompression.JpegHigh95)
                {
                    using var skImg = SKImage.FromBitmap(workingBmp);
                    using var jpegData = skImg.Encode(SKEncodedImageFormat.Jpeg, 95);
                    if (jpegData != null)
                    {
                        return builder.AddStreamObject(
                            $"/Type /XObject /Subtype /Image /Width {w} /Height {h} /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode",
                            jpegData.ToArray(),
                            compressFlate: false);
                    }
                }

                return builder.AddStreamObject(
                    $"/Type /XObject /Subtype /Image /Width {w} /Height {h} /ColorSpace /DeviceRGB /BitsPerComponent 8{smaskEntry}",
                    rgbBytes,
                    compressFlate: true);
            }
        }
        finally
        {
            if (disposeWorking)
                workingBmp.Dispose();
        }
    }

    public static (double A, double B, double C, double D, double E, double F) ComputeUnitPlacementMatrixPt(
        PaperSheet paper,
        NestedPlacement pl)
    {
        double sx = (paper.MarginLeftMm + pl.ArtworkXMm) * PointsPerMm;
        double sy = (paper.MarginBottomMm + pl.ArtworkYMm) * PointsPerMm;
        double w = pl.ArtworkWidthMm * PointsPerMm;
        double h = pl.ArtworkHeightMm * PointsPerMm;

        int deg = (((int)Math.Round(pl.RotationDegrees)) % 360 + 360) % 360;
        return deg switch
        {
            90 => (0.0, w, -h, 0.0, sx + h, sy),
            180 => (-w, 0.0, 0.0, -h, sx + w, sy + h),
            270 => (0.0, -w, h, 0.0, sx, sy + w),
            _ => (w, 0.0, 0.0, h, sx, sy)
        };
    }

    /// <summary>
    /// Appends crisp 100% vector registration marks to a PDF content stream (Y-up points).
    /// Uses pure 100% K-only CMYK (0 0 0 1 k) when useCmyk=true so laser/digital presses print razor-sharp black marks.
    /// </summary>
    internal static void AppendPolygonClipPath(
        StringBuilder sb,
        PaperSheet paper,
        IReadOnlyList<List<PointMm>> polygons)
    {
        bool any = false;
        foreach (var poly in polygons)
        {
            if (poly.Count < 3)
                continue;

            double x0 = (paper.MarginLeftMm + poly[0].X) * PointsPerMm;
            double y0 = (paper.MarginBottomMm + poly[0].Y) * PointsPerMm;
            sb.Append(Fmt(x0)).Append(' ').Append(Fmt(y0)).Append(" m ");
            for (int k = 1; k < poly.Count; k++)
            {
                double x = (paper.MarginLeftMm + poly[k].X) * PointsPerMm;
                double y = (paper.MarginBottomMm + poly[k].Y) * PointsPerMm;
                sb.Append(Fmt(x)).Append(' ').Append(Fmt(y)).Append(" l ");
            }
            sb.Append("h ");
            any = true;
        }

        if (any)
            sb.Append("W n ");
    }

    public static void AppendVectorRegistrationMarks(
        StringBuilder sb,
        PaperSheet paper,
        RegistrationMarkSpec spec,
        bool useCmyk)
    {
        var centers = spec.GetMarkCentersOnSheet(paper);
        double r = Math.Max(0.5, spec.DiameterMm * 0.5) * PointsPerMm;
        double armLen = Math.Max(2.0, spec.CornerLLengthMm) * PointsPerMm;
        double strokeW = Math.Max(0.4, spec.CornerLThicknessMm) * PointsPerMm;
        const double kappa = 0.552284749831;

        sb.Append("q\n");
        if (useCmyk)
            sb.Append("0 0 0 1 k 0 0 0 1 K\n");
        else
            sb.Append("0 0 0 rg 0 0 0 RG\n");

        for (int i = 0; i < centers.Count; i++)
        {
            double cx = centers[i].X * PointsPerMm;
            double cy = centers[i].Y * PointsPerMm;

            switch (spec.Type)
            {
                case RegistrationMarkType.Cross:
                    sb.Append($"{Fmt(strokeW)} w 0 J ")
                      .Append($"{Fmt(cx - r)} {Fmt(cy)} m {Fmt(cx + r)} {Fmt(cy)} l ")
                      .Append($"{Fmt(cx)} {Fmt(cy - r)} m {Fmt(cx)} {Fmt(cy + r)} l S\n");
                    break;

                case RegistrationMarkType.CornerL:
                    double dx = (i == 0 || i == 3) ? armLen : -armLen;
                    double dy = (i == 0 || i == 1) ? armLen : -armLen;
                    sb.Append($"{Fmt(strokeW)} w 2 J ")
                      .Append($"{Fmt(cx + dx)} {Fmt(cy)} m {Fmt(cx)} {Fmt(cy)} l {Fmt(cx)} {Fmt(cy + dy)} l S\n");
                    break;

                case RegistrationMarkType.Circle:
                default:
                    double k = r * kappa;
                    sb.Append($"{Fmt(cx + r)} {Fmt(cy)} m ")
                      .Append($"{Fmt(cx + r)} {Fmt(cy + k)} {Fmt(cx + k)} {Fmt(cy + r)} {Fmt(cx)} {Fmt(cy + r)} c ")
                      .Append($"{Fmt(cx - k)} {Fmt(cy + r)} {Fmt(cx - r)} {Fmt(cy + k)} {Fmt(cx - r)} {Fmt(cy)} c ")
                      .Append($"{Fmt(cx - r)} {Fmt(cy - k)} {Fmt(cx - k)} {Fmt(cy - r)} {Fmt(cx)} {Fmt(cy - r)} c ")
                      .Append($"{Fmt(cx + k)} {Fmt(cy - r)} {Fmt(cx + r)} {Fmt(cy - k)} {Fmt(cx + r)} {Fmt(cy)} c f\n");
                    break;
            }
        }

        sb.Append("Q\n");
    }

    /// <summary>
    /// Appends native vector Cubic Bézier cut contours to a PDF content stream (RedProof or Spot Color /CutContour).
    /// </summary>
    public static void AppendVectorCutContours(
        StringBuilder sb,
        PaperSheet paper,
        NestedSheet sheet,
        PdfCutLineMode mode,
        bool useCmyk)
    {
        if (mode == PdfCutLineMode.None)
            return;

        sb.Append("q\n");
        if (mode == PdfCutLineMode.SpotCutContour)
        {
            sb.Append("0.25 w 1 J 1 j /CS_CutContour CS 1 SCN\n");
        }
        else
        {
            sb.Append(useCmyk ? "0.5 w 1 J 1 j 0 1 1 0 K\n" : "0.5 w 1 J 1 j 0.9 0.145 0.165 RG\n");
        }

        double mLeft = paper.MarginLeftMm;
        double mBottom = paper.MarginBottomMm;

        IEnumerable<CutPolyline> pathsToDraw = sheet.SharedCutPathsMm is { Count: > 0 }
            ? sheet.SharedCutPathsMm
            : sheet.Placements.SelectMany(pl => pl.CutPathsMm);

        foreach (var poly in pathsToDraw)
        {
            if (!poly.IsVisible || poly.Points.Count < 2)
                continue;

            if (poly.HasBezierCurve && poly.BezierSegments != null)
            {
                sb.Append($"{Fmt((mLeft + poly.BezierStart.X) * PointsPerMm)} {Fmt((mBottom + poly.BezierStart.Y) * PointsPerMm)} m\n");
                foreach (var seg in poly.BezierSegments)
                {
                    if (seg.IsCubic)
                    {
                        sb.Append($"{Fmt((mLeft + seg.Control1.X) * PointsPerMm)} {Fmt((mBottom + seg.Control1.Y) * PointsPerMm)} ")
                          .Append($"{Fmt((mLeft + seg.Control2.X) * PointsPerMm)} {Fmt((mBottom + seg.Control2.Y) * PointsPerMm)} ")
                          .Append($"{Fmt((mLeft + seg.End.X) * PointsPerMm)} {Fmt((mBottom + seg.End.Y) * PointsPerMm)} c\n");
                    }
                    else
                    {
                        sb.Append($"{Fmt((mLeft + seg.End.X) * PointsPerMm)} {Fmt((mBottom + seg.End.Y) * PointsPerMm)} l\n");
                    }
                }
            }
            else
            {
                var p0 = poly.Points[0];
                sb.Append($"{Fmt((mLeft + p0.X) * PointsPerMm)} {Fmt((mBottom + p0.Y) * PointsPerMm)} m\n");
                for (int i = 1; i < poly.Points.Count; i++)
                {
                    var p = poly.Points[i];
                    sb.Append($"{Fmt((mLeft + p.X) * PointsPerMm)} {Fmt((mBottom + p.Y) * PointsPerMm)} l\n");
                }
            }

            sb.Append(poly.IsClosed ? "h S\n" : "S\n");
        }

        sb.Append("Q\n");
    }

    public static string BuildSpotCutContourColorSpacePdfDef()
        => "[/Separation /CutContour /DeviceCMYK << /FunctionType 2 /Domain [0 1] /C0 [0 0 0 0] /C1 [0 1 0 0] /N 1 >>]";

    public static string BuildPdfInfoDictEntries(PdfExportOptions options)
    {
        string now = DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var sb = new StringBuilder();
        sb.Append($"/Title (PrintCutStudio 1:1 Print Job) /Creator (PrintCutStudio) /Producer (PrintCutStudio Commercial PDF Engine) ");
        sb.Append($"/CreationDate (D:{now}Z) /ModDate (D:{now}Z) /Trapped /False ");

        if (options.Standard == PdfStandard.PdfX4)
            sb.Append("/GTS_PDFXVersion (PDF/X-4) ");
        else if (options.Standard == PdfStandard.PdfX1a)
            sb.Append("/GTS_PDFXVersion (PDF/X-1a:2001) /GTS_PDFXConformance (PDF/X-1a:2001) ");

        return sb.ToString();
    }

    private static int AddDocumentInfo(PdfObjectBuilder builder, PdfExportOptions options)
        => builder.AddObject($"<< {BuildPdfInfoDictEntries(options)}>>");

    private static int AddSpotCutContourColorSpace(PdfObjectBuilder builder)
        => builder.AddObject(BuildSpotCutContourColorSpacePdfDef());

    private static int? AddCmykOutputIntent(PdfObjectBuilder builder, PdfExportOptions options)
    {
        byte[]? iccBytes = IccColorConverter.TryLoadCmykIccBytes(options.CustomCmykIccProfilePath, out string conditionId);
        string safeCond = EscapePdfString(conditionId);
        string safeInfo = EscapePdfString(IccColorConverter.GetDisplayProfileName(options.CustomCmykIccProfilePath));

        string destProfileRef = string.Empty;
        if (iccBytes != null && iccBytes.Length > 0)
        {
            int iccObjId = builder.AddStreamObject("/N 4 /Alternate /DeviceCMYK", iccBytes, compressFlate: true);
            destProfileRef = $" /DestOutputProfile {iccObjId} 0 R";
        }

        return builder.AddObject(
            $"<< /Type /OutputIntent /S /GTS_PDFX /OutputConditionIdentifier ({safeCond}) " +
            $"/OutputCondition ({safeInfo}) /RegistryName (http://www.color.org) /Info ({safeInfo}){destProfileRef} >>");
    }

    private static Dictionary<Guid, (double W, double H)> ComputeMaxPlacedSizeByDesign(IReadOnlyList<NestedSheet> sheets)
    {
        var map = new Dictionary<Guid, (double W, double H)>();
        foreach (var sheet in sheets)
        {
            foreach (var pl in sheet.Placements)
            {
                if (!map.TryGetValue(pl.DesignId, out var cur) ||
                    pl.ArtworkWidthMm > cur.W || pl.ArtworkHeightMm > cur.H)
                {
                    map[pl.DesignId] = (Math.Max(cur.W, pl.ArtworkWidthMm), Math.Max(cur.H, pl.ArtworkHeightMm));
                }
            }
        }
        return map;
    }

    public static byte[] CompressZlib(byte[] input)
    {
        using var ms = new MemoryStream();
        using (var zlib = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(input, 0, input.Length);
        }
        return ms.ToArray();
    }

    public static string EscapePdfString(string value)
        => value.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)");

    public static string Fmt(double value)
        => value.ToString("0.####", CultureInfo.InvariantCulture);
}
