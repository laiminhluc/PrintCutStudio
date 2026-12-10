using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using PrintCutStudio.Core.Models;

namespace PrintCutStudio.Drivers.Export;

/// <summary>
/// Commercial vector-preserving PDF imposition composer powered by the bundled Chromium PDFium library:
/// - Imports customer PDF pages via FPDF_NewXObjectFromPage (0% rasterization: keeps 100% original vectors, fonts, CMYK &amp; Spot colors!)
/// - Imports mixed PNG/JPG/BMP/WEBP designs via NativePdfWriter mini-PDF -> shared Form XObject (ICC CMYK / JPEG passthrough / Lossless Flate)
/// - Appends an ISO 32000-1 incremental update with pure CMYK K=100% vector marks, native Cubic Bézier CutContours (Red or Spot /CutContour),
///   TrimBox/BleedBox, and PDF/X-4 OutputIntents.
/// </summary>
internal static class PdfiumImpositionComposer
{
    private const double PointsPerMm = 72.0 / 25.4;
    private const int FpdfNoIncremental = 2;

    private static readonly object InitLock = new();
    private static bool _libraryInitialized;
    private static bool _resolverRegistered;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int WriteBlockDelegate(IntPtr pThis, IntPtr pData, uint size);

    [StructLayout(LayoutKind.Sequential)]
    private struct FpdfFileWrite
    {
        public int Version;
        public IntPtr WriteBlock;
    }

    [DllImport("pdfium", CallingConvention = CallingConvention.Cdecl)]
    private static extern void FPDF_InitLibrary();

    [DllImport("pdfium", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FPDF_CreateNewDocument();

    [DllImport("pdfium", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FPDF_LoadMemDocument(IntPtr dataBuf, int size, [MarshalAs(UnmanagedType.LPStr)] string? password);

    [DllImport("pdfium", CallingConvention = CallingConvention.Cdecl)]
    private static extern void FPDF_CloseDocument(IntPtr document);

    [DllImport("pdfium", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FPDFPage_New(IntPtr document, int pageIndex, double width, double height);

    [DllImport("pdfium", CallingConvention = CallingConvention.Cdecl)]
    private static extern void FPDF_ClosePage(IntPtr page);

    [DllImport("pdfium", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FPDF_NewXObjectFromPage(IntPtr destDoc, IntPtr srcDoc, int srcPageIndex);

    [DllImport("pdfium", CallingConvention = CallingConvention.Cdecl)]
    private static extern void FPDF_CloseXObject(IntPtr xobject);

    [DllImport("pdfium", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FPDF_NewFormObjectFromXObject(IntPtr xobject);

    [DllImport("pdfium", CallingConvention = CallingConvention.Cdecl)]
    private static extern void FPDFPageObj_Transform(IntPtr pageObject, double a, double b, double c, double d, double e, double f);

    [DllImport("pdfium", CallingConvention = CallingConvention.Cdecl)]
    private static extern void FPDFPage_InsertObject(IntPtr page, IntPtr pageObject);

    [DllImport("pdfium", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FPDFPage_GenerateContent(IntPtr page);

    [DllImport("pdfium", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FPDF_SaveAsCopy(IntPtr document, ref FpdfFileWrite fileWrite, int flags);

    [DllImport("pdfium", CallingConvention = CallingConvention.Cdecl)]
    private static extern void FPDFPage_SetMediaBox(IntPtr page, float left, float bottom, float right, float top);

    [DllImport("pdfium", CallingConvention = CallingConvention.Cdecl)]
    private static extern void FPDFPage_SetTrimBox(IntPtr page, float left, float bottom, float right, float top);

    [DllImport("pdfium", CallingConvention = CallingConvention.Cdecl)]
    private static extern void FPDFPage_SetBleedBox(IntPtr page, float left, float bottom, float right, float top);

    private static void EnsureInitialized()
    {
        lock (InitLock)
        {
            if (!_resolverRegistered)
            {
                NativeLibrary.SetDllImportResolver(typeof(PdfiumImpositionComposer).Assembly, ResolvePdfiumDll);
                _resolverRegistered = true;
            }
            if (!_libraryInitialized)
            {
                FPDF_InitLibrary();
                _libraryInitialized = true;
            }
        }
    }

    private static IntPtr ResolvePdfiumDll(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, "pdfium", StringComparison.OrdinalIgnoreCase))
            return IntPtr.Zero;

        string rid = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.Arm64 => "win-arm64",
            Architecture.X86 => "win-x86",
            _ => "win-x64"
        };

        string baseDir = AppContext.BaseDirectory;
        string[] candidates =
        {
            Path.Combine(baseDir, "pdfium.dll"),
            Path.Combine(baseDir, "runtimes", rid, "native", "pdfium.dll"),
            Path.Combine(baseDir, rid, "pdfium.dll")
        };

        foreach (var path in candidates)
        {
            if (File.Exists(path) && NativeLibrary.TryLoad(path, out IntPtr handle))
                return handle;
        }

        return NativeLibrary.TryLoad(libraryName, assembly, searchPath, out IntPtr fallback) ? fallback : IntPtr.Zero;
    }

    /// <summary>
    /// Normalizes any modern PDF (including PDF 1.5–2.0 compressed Object Streams /ObjStm and Cross-Reference Streams)
    /// into a classic uncompressed-xref `N 0 obj` structure using PDFium's serializer.
    /// </summary>
    internal static byte[]? TryNormalizePdfBytes(byte[] pdfBytes)
    {
        if (pdfBytes == null || pdfBytes.Length < 16)
            return null;

        try
        {
            EnsureInitialized();
        }
        catch
        {
            return null;
        }

        var pinned = GCHandle.Alloc(pdfBytes, GCHandleType.Pinned);
        IntPtr doc = IntPtr.Zero;
        try
        {
            doc = FPDF_LoadMemDocument(pinned.AddrOfPinnedObject(), pdfBytes.Length, null);
            if (doc == IntPtr.Zero)
                return null;

            using var outStream = new MemoryStream(pdfBytes.Length + 4096);
            WriteBlockDelegate writerCb = (_, dataPtr, size) =>
            {
                if (size == 0) return 1;
                var buf = new byte[size];
                Marshal.Copy(dataPtr, buf, 0, (int)size);
                outStream.Write(buf, 0, (int)size);
                return 1;
            };

            var fileWrite = new FpdfFileWrite
            {
                Version = 1,
                WriteBlock = Marshal.GetFunctionPointerForDelegate(writerCb)
            };

            bool ok = FPDF_SaveAsCopy(doc, ref fileWrite, FpdfNoIncremental);
            GC.KeepAlive(writerCb);
            return ok && outStream.Length > 0 ? outStream.ToArray() : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (doc != IntPtr.Zero)
                FPDF_CloseDocument(doc);
            if (pinned.IsAllocated)
                pinned.Free();
        }
    }

    public static bool TryWriteVectorImposedPdf(
        Stream output,
        IReadOnlyList<NestedSheet> sheets,
        IReadOnlyDictionary<Guid, ArtworkRenderAsset> artworkLookup,
        PdfExportOptions options,
        out string? failureReason)
    {
        failureReason = null;
        try
        {
            EnsureInitialized();
        }
        catch (Exception ex)
        {
            failureReason = $"Không thể khởi tạo thư viện PDFium: {ex.Message}";
            return false;
        }

        // Compute max placed size per design (for raster mini-PDF synthesis) and optional normalized [0..1] cut-bounds clip
        var maxPlacedMm = new Dictionary<Guid, (double W, double H)>();
        var designNormClip = new Dictionary<Guid, (double U0, double V0, double U1, double V1)>();
        foreach (var sheet in sheets)
        {
            foreach (var pl in sheet.Placements)
            {
                if (!maxPlacedMm.TryGetValue(pl.DesignId, out var cur) || pl.ArtworkWidthMm > cur.W || pl.ArtworkHeightMm > cur.H)
                    maxPlacedMm[pl.DesignId] = (Math.Max(cur.W, pl.ArtworkWidthMm), Math.Max(cur.H, pl.ArtworkHeightMm));

                if (sheet.ClipArtworkToCutBounds && !designNormClip.ContainsKey(pl.DesignId))
                {
                    var norm = ComputeNormalizedLocalCutClip(pl);
                    if (norm.HasValue)
                        designNormClip[pl.DesignId] = norm.Value;
                }
            }
        }

        IntPtr destDoc = FPDF_CreateNewDocument();
        if (destDoc == IntPtr.Zero)
        {
            failureReason = "PDFium không thể khởi tạo tài liệu PDF đích.";
            return false;
        }

        var openSourceDocs = new List<(IntPtr Doc, GCHandle PinnedBytes)>();
        var xObjects = new Dictionary<Guid, (IntPtr XObj, double SrcWPt, double SrcHPt)>();

        try
        {
            // 1. Create ONE shared Form XObject per unique sticker design
            foreach (var (designId, maxSize) in maxPlacedMm)
            {
                if (!artworkLookup.TryGetValue(designId, out var asset))
                    continue;

                byte[]? srcPdfBytes;
                int srcPageIdx = 0;
                double srcWPt, srcHPt;
                byte[]? effectivePdf = asset.EffectivePrintPdfBytes;
                bool isNativePdf = effectivePdf is { Length: > 0 };

                if (isNativePdf)
                {
                    // Native customer PDF (CleanPrintPdfBytes if Spot CutContour was stripped, else OriginalPdfBytes):
                    // keeps 100% original vectors, fonts & CMYK intact (CMYK OutputIntent applied at doc level).
                    srcPdfBytes = effectivePdf!;
                    srcPageIdx = asset.OriginalPdfPageIndex;
                    srcWPt = Math.Max(1.0, asset.OriginalPdfWidthPt);
                    srcHPt = Math.Max(1.0, asset.OriginalPdfHeightPt);

                    if (designNormClip.TryGetValue(designId, out var pdfClip))
                    {
                        byte[]? clippedPdf = PdfSpotCutContourExtractor.TryApplyNormalizedClipRectToPdfPage(
                            srcPdfBytes, srcPageIdx, pdfClip.U0, pdfClip.V0, pdfClip.U1, pdfClip.V1);
                        if (clippedPdf is { Length: > 0 })
                            srcPdfBytes = clippedPdf;
                    }
                }
                else
                {
                    // PNG / JPG / BMP / WEBP mixed on same sheet -> lossless/CMYK/DCT-passthrough mini-PDF -> shared Form XObject
                    srcWPt = Math.Max(1.0, maxSize.W * PointsPerMm);
                    srcHPt = Math.Max(1.0, maxSize.H * PointsPerMm);
                    bool hasClip = designNormClip.TryGetValue(designId, out var imgClip);
                    srcPdfBytes = NativePdfWriter.BuildSingleArtworkMiniPdf(asset, maxSize.W, maxSize.H, options, hasClip ? imgClip : null);
                }

                if (srcPdfBytes == null || srcPdfBytes.Length == 0)
                {
                    if (isNativePdf)
                    {
                        failureReason = "Dữ liệu PDF gốc của một tem bị rỗng hoặc không hợp lệ.";
                        return false;
                    }
                    continue;
                }

                var pinned = GCHandle.Alloc(srcPdfBytes, GCHandleType.Pinned);
                IntPtr srcDoc = FPDF_LoadMemDocument(pinned.AddrOfPinnedObject(), srcPdfBytes.Length, null);
                if (srcDoc == IntPtr.Zero)
                {
                    pinned.Free();
                    failureReason = isNativePdf
                        ? "PDFium không thể mở file PDF gốc (file có thể bị lỗi cấu trúc hoặc được đặt mật khẩu)."
                        : "PDFium không thể đọc mini-PDF trung gian cho tem ảnh.";
                    return false;
                }
                openSourceDocs.Add((srcDoc, pinned));

                IntPtr xobj = FPDF_NewXObjectFromPage(destDoc, srcDoc, srcPageIdx);
                if (xobj == IntPtr.Zero)
                {
                    failureReason = isNativePdf
                        ? $"Không thể trích Form XObject vector từ trang {srcPageIdx + 1} của file PDF gốc."
                        : "Không thể tạo Form XObject cho tem ảnh trên tờ in.";
                    return false;
                }
                xObjects[designId] = (xobj, srcWPt, srcHPt);
            }

            // 2. Compose all sheets with exact 1:1 mm affine transforms
            var insertedPerPage = new List<List<NestedPlacement>>(sheets.Count);
            for (int pageIdx = 0; pageIdx < sheets.Count; pageIdx++)
            {
                var sheet = sheets[pageIdx];
                var paper = sheet.Paper;
                double pageW = paper.WidthMm * PointsPerMm;
                double pageH = paper.HeightMm * PointsPerMm;

                IntPtr page = FPDFPage_New(destDoc, pageIdx, pageW, pageH);
                if (page == IntPtr.Zero)
                {
                    failureReason = $"PDFium không thể tạo trang in số {pageIdx + 1}.";
                    return false;
                }

                var insertedPlacements = new List<NestedPlacement>(sheet.Placements.Count);
                try
                {
                    FPDFPage_SetMediaBox(page, 0, 0, (float)pageW, (float)pageH);
                    FPDFPage_SetTrimBox(page, 0, 0, (float)pageW, (float)pageH);
                    FPDFPage_SetBleedBox(page, 0, 0, (float)pageW, (float)pageH);

                    foreach (var pl in sheet.Placements)
                    {
                        if (!xObjects.TryGetValue(pl.DesignId, out var xinfo))
                            continue;

                        IntPtr formObj = FPDF_NewFormObjectFromXObject(xinfo.XObj);
                        if (formObj == IntPtr.Zero)
                            continue;

                        var (ua, ub, uc, ud, ue, uf) = NativePdfWriter.ComputeUnitPlacementMatrixPt(paper, pl);
                        // Scale unit [0..1] matrix to Form XObject's [0..SrcWPt] x [0..SrcHPt] domain
                        double a = ua / xinfo.SrcWPt;
                        double b = ub / xinfo.SrcWPt;
                        double c = uc / xinfo.SrcHPt;
                        double d = ud / xinfo.SrcHPt;

                        FPDFPageObj_Transform(formObj, a, b, c, d, ue, uf);
                        FPDFPage_InsertObject(page, formObj);
                        insertedPlacements.Add(pl);
                    }

                    if (!FPDFPage_GenerateContent(page))
                    {
                        failureReason = $"PDFium không thể sinh nội dung trang in số {pageIdx + 1}.";
                        return false;
                    }
                }
                finally
                {
                    FPDF_ClosePage(page);
                }
                insertedPerPage.Add(insertedPlacements);
            }

            // 3. Serialize PDFium base document into memory
            using var baseStream = new MemoryStream();
            WriteBlockDelegate writerCb = (_, dataPtr, size) =>
            {
                if (size == 0) return 1;
                var buf = new byte[size];
                Marshal.Copy(dataPtr, buf, 0, (int)size);
                baseStream.Write(buf, 0, (int)size);
                return 1;
            };

            var fileWrite = new FpdfFileWrite
            {
                Version = 1,
                WriteBlock = Marshal.GetFunctionPointerForDelegate(writerCb)
            };

            bool saved = FPDF_SaveAsCopy(destDoc, ref fileWrite, FpdfNoIncremental);
            GC.KeepAlive(writerCb);
            if (!saved || baseStream.Length == 0)
            {
                failureReason = "PDFium không thể ghi tệp PDF sau khi bình trang vector.";
                return false;
            }

            byte[] basePdfBytes = baseStream.ToArray();

            // 4. Append ISO 32000-1 incremental overlay for per-placement vector clip paths, K=100% vector marks, Spot CutContour & PDF/X-4 OutputIntents
            byte[] finalBytes = AppendIncrementalOverlayAndPdfX(basePdfBytes, sheets, insertedPerPage, options);
            output.Write(finalBytes, 0, finalBytes.Length);
            return true;
        }
        finally
        {
            foreach (var entry in xObjects.Values)
            {
                if (entry.XObj != IntPtr.Zero)
                    FPDF_CloseXObject(entry.XObj);
            }
            foreach (var (srcDoc, pinned) in openSourceDocs)
            {
                if (srcDoc != IntPtr.Zero)
                    FPDF_CloseDocument(srcDoc);
                if (pinned.IsAllocated)
                    pinned.Free();
            }
            FPDF_CloseDocument(destDoc);
        }
    }

    private static (double U0, double V0, double U1, double V1)? ComputeNormalizedLocalCutClip(NestedPlacement pl)
    {
        if (pl.ArtworkWidthMm <= 0.1 || pl.ArtworkHeightMm <= 0.1)
            return null;

        var (cMinX, cMinY, cMaxX, cMaxY) = pl.GetCutBoundsMm();
        if (cMaxX <= cMinX || cMaxY <= cMinY)
            return null;

        double dx0 = cMinX - pl.ArtworkXMm;
        double dx1 = cMaxX - pl.ArtworkXMm;
        double dy0 = cMinY - pl.ArtworkYMm;
        double dy1 = cMaxY - pl.ArtworkYMm;
        double w = pl.ArtworkWidthMm;
        double h = pl.ArtworkHeightMm;
        int deg = (((int)Math.Round(pl.RotationDegrees)) % 360 + 360) % 360;

        double lx0, lx1, ly0, ly1;
        switch (deg)
        {
            case 90:
                lx0 = dy0; lx1 = dy1;
                ly0 = h - dx1; ly1 = h - dx0;
                break;
            case 180:
                lx0 = w - dx1; lx1 = w - dx0;
                ly0 = h - dy1; ly1 = h - dy0;
                break;
            case 270:
                lx0 = w - dy1; lx1 = w - dy0;
                ly0 = dx0; ly1 = dx1;
                break;
            default:
                lx0 = dx0; lx1 = dx1;
                ly0 = dy0; ly1 = dy1;
                break;
        }

        double u0 = Math.Clamp(lx0 / w, 0.0, 1.0);
        double u1 = Math.Clamp(lx1 / w, 0.0, 1.0);
        double v0 = Math.Clamp(ly0 / h, 0.0, 1.0);
        double v1 = Math.Clamp(ly1 / h, 0.0, 1.0);
        if (u1 <= u0 || v1 <= v0)
            return null;

        return (u0, v0, u1, v1);
    }

    /// <summary>
    /// Appends a clean ISO 32000-1 incremental update to PDFium's base PDF to add:
    /// - Pure CMYK 100% K vector registration marks
    /// - Native Cubic Bézier cut contours (RedProof or Spot Color /CutContour)
    /// - PDF/X-4 OutputIntents (embedded ICC CMYK profile) and Info dictionary (GTS_PDFXVersion, Trapped)
    /// </summary>
    private static byte[] AppendIncrementalOverlayAndPdfX(
        byte[] basePdfBytes,
        IReadOnlyList<NestedSheet> sheets,
        IReadOnlyList<List<NestedPlacement>> insertedPerPage,
        PdfExportOptions options)
    {
        string latin = Encoding.Latin1.GetString(basePdfBytes);

        var startXrefMatches = Regex.Matches(latin, @"startxref\s+(\d+)");
        if (startXrefMatches.Count == 0)
            return basePdfBytes;
        long prevXrefOffset = long.Parse(startXrefMatches[^1].Groups[1].Value, CultureInfo.InvariantCulture);

        var trailerMatches = Regex.Matches(latin, @"trailer\s*<<(.*?)>>", RegexOptions.Singleline);
        if (trailerMatches.Count == 0)
            return basePdfBytes;
        string trailerBody = trailerMatches[^1].Groups[1].Value;

        var sizeMatch = Regex.Match(trailerBody, @"/Size\s+(\d+)");
        var rootMatch = Regex.Match(trailerBody, @"/Root\s+(\d+)\s+0\s+R");
        if (!sizeMatch.Success || !rootMatch.Success)
            return basePdfBytes;

        int nextObjId = int.Parse(sizeMatch.Groups[1].Value, CultureInfo.InvariantCulture);
        int rootObjId = int.Parse(rootMatch.Groups[1].Value, CultureInfo.InvariantCulture);

        // Extract Catalog & Pages Kids list
        string? catalogDict = ExtractObjectDict(latin, rootObjId);
        if (catalogDict == null)
            return basePdfBytes;

        var pagesRefMatch = Regex.Match(catalogDict, @"/Pages\s+(\d+)\s+0\s+R");
        if (!pagesRefMatch.Success)
            return basePdfBytes;

        int pagesObjId = int.Parse(pagesRefMatch.Groups[1].Value, CultureInfo.InvariantCulture);
        string? pagesDict = ExtractObjectDict(latin, pagesObjId);
        if (pagesDict == null)
            return basePdfBytes;

        var kidsMatch = Regex.Match(pagesDict, @"/Kids\s*\[(.*?)\]", RegexOptions.Singleline);
        if (!kidsMatch.Success)
            return basePdfBytes;

        var pageObjIds = Regex.Matches(kidsMatch.Groups[1].Value, @"(\d+)\s+0\s+R")
            .Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture))
            .ToList();

        if (pageObjIds.Count != sheets.Count)
            return basePdfBytes;

        // Collect all updated & new objects for the incremental update
        var updatedObjs = new SortedDictionary<int, byte[]>();

        int AllocNew(byte[] body)
        {
            int id = nextObjId++;
            updatedObjs[id] = body;
            return id;
        }

        int AllocNewAscii(string body) => AllocNew(Encoding.ASCII.GetBytes(body));

        int AllocNewStream(string dictEntries, byte[] rawBytes, bool compress = true)
        {
            byte[] payload = compress ? NativePdfWriter.CompressZlib(rawBytes) : rawBytes;
            string filter = compress ? "/Filter /FlateDecode " : string.Empty;
            byte[] hdr = Encoding.ASCII.GetBytes($"<< {dictEntries} {filter}/Length {payload.Length} >>\nstream\n");
            byte[] ftr = Encoding.ASCII.GetBytes("\nendstream");
            var buf = new byte[hdr.Length + payload.Length + ftr.Length];
            Buffer.BlockCopy(hdr, 0, buf, 0, hdr.Length);
            Buffer.BlockCopy(payload, 0, buf, hdr.Length, payload.Length);
            Buffer.BlockCopy(ftr, 0, buf, hdr.Length + payload.Length, ftr.Length);
            return AllocNew(buf);
        }

        // Optional Spot ColorSpace /CutContour
        int? spotCsId = options.CutLineMode == PdfCutLineMode.SpotCutContour
            ? AllocNewAscii(NativePdfWriter.BuildSpotCutContourColorSpacePdfDef())
            : null;

        // Optional OutputIntent (PDF/X-4 or CMYK)
        bool addOutputIntent = options.Standard == PdfStandard.PdfX4 || options.EffectiveColorSpace == PdfColorSpace.CmykIcc;
        if (addOutputIntent)
        {
            byte[]? iccBytes = IccColorConverter.TryLoadCmykIccBytes(options.CustomCmykIccProfilePath, out string condId);
            string safeCond = NativePdfWriter.EscapePdfString(condId);
            string safeInfo = NativePdfWriter.EscapePdfString(IccColorConverter.GetDisplayProfileName(options.CustomCmykIccProfilePath));
            string destRef = iccBytes != null && iccBytes.Length > 0
                ? $" /DestOutputProfile {AllocNewStream("/N 4 /Alternate /DeviceCMYK", iccBytes, compress: true)} 0 R"
                : string.Empty;

            int intentId = AllocNewAscii(
                $"<< /Type /OutputIntent /S /GTS_PDFX /OutputConditionIdentifier ({safeCond}) " +
                $"/OutputCondition ({safeInfo}) /RegistryName (http://www.color.org) /Info ({safeInfo}){destRef} >>");

            string cleanCatalog = Regex.Replace(catalogDict, @"/OutputIntents\s*\[.*?\]", string.Empty, RegexOptions.Singleline).Trim();
            updatedObjs[rootObjId] = Encoding.ASCII.GetBytes($"<< {cleanCatalog} /OutputIntents [{intentId} 0 R] >>");
        }

        bool useCmykMarks = options.EffectiveColorSpace != PdfColorSpace.Srgb;

        // Patch each page with per-placement vector clip paths + vector registration marks + optional cut contours
        for (int i = 0; i < sheets.Count; i++)
        {
            var sheet = sheets[i];
            int pageId = pageObjIds[i];
            string? pageDict = ExtractObjectDict(latin, pageId);
            if (pageDict == null)
                continue;

            // Apply per-placement vector polygon clipping (Unified Artwork Clipping) directly around each Form XObject Do call
            if (i < insertedPerPage.Count && insertedPerPage[i].Any(pl => pl.ArtworkClipPathsMm is { Count: > 0 }))
            {
                var origContentMatch = Regex.Match(pageDict, @"/Contents\s+(\d+)\s+0\s+R");
                if (origContentMatch.Success)
                {
                    int origStreamId = int.Parse(origContentMatch.Groups[1].Value, CultureInfo.InvariantCulture);
                    byte[]? origPlain = ExtractDecompressedStreamBytes(basePdfBytes, latin, origStreamId);
                    if (origPlain is { Length: > 0 })
                    {
                        string patchedContent = WrapFormXObjectCallsWithPolygonClips(
                            Encoding.Latin1.GetString(origPlain),
                            sheet.Paper,
                            insertedPerPage[i]);
                        byte[] payload = NativePdfWriter.CompressZlib(Encoding.ASCII.GetBytes(patchedContent));
                        byte[] hdr = Encoding.ASCII.GetBytes($"<< /Filter /FlateDecode /Length {payload.Length} >>\nstream\n");
                        byte[] ftr = Encoding.ASCII.GetBytes("\nendstream");
                        var buf = new byte[hdr.Length + payload.Length + ftr.Length];
                        Buffer.BlockCopy(hdr, 0, buf, 0, hdr.Length);
                        Buffer.BlockCopy(payload, 0, buf, hdr.Length, payload.Length);
                        Buffer.BlockCopy(ftr, 0, buf, hdr.Length + payload.Length, ftr.Length);
                        updatedObjs[origStreamId] = buf;
                    }
                }
            }

            var overlaySb = new StringBuilder(1024);

            if (options.IncludeRegistrationMarks && sheet.RegistrationMarks.IsVisible)
                NativePdfWriter.AppendVectorRegistrationMarks(overlaySb, sheet.Paper, sheet.RegistrationMarks, useCmykMarks);

            if (options.CutLineMode != PdfCutLineMode.None)
                NativePdfWriter.AppendVectorCutContours(overlaySb, sheet.Paper, sheet, options.CutLineMode, useCmykMarks);

            if (overlaySb.Length == 0)
                continue;

            int overlayStreamId = AllocNewStream(string.Empty, Encoding.ASCII.GetBytes(overlaySb.ToString()), compress: true);

            // Append overlayStreamId to /Contents (supports both single ref "N 0 R" and array "[...]")
            string patchedPage = pageDict;
            var contentsArrayMatch = Regex.Match(patchedPage, @"/Contents\s*\[(.*?)\]", RegexOptions.Singleline);
            var contentsRefMatch = Regex.Match(patchedPage, @"/Contents\s+(\d+)\s+0\s+R");
            if (contentsArrayMatch.Success)
            {
                string existing = contentsArrayMatch.Groups[1].Value.Trim();
                patchedPage = patchedPage[..contentsArrayMatch.Index] +
                              $"/Contents [{existing} {overlayStreamId} 0 R]" +
                              patchedPage[(contentsArrayMatch.Index + contentsArrayMatch.Length)..];
            }
            else if (contentsRefMatch.Success)
            {
                string origRef = contentsRefMatch.Groups[1].Value;
                patchedPage = patchedPage[..contentsRefMatch.Index] +
                              $"/Contents [{origRef} 0 R {overlayStreamId} 0 R]" +
                              patchedPage[(contentsRefMatch.Index + contentsRefMatch.Length)..];
            }
            else
            {
                patchedPage += $" /Contents {overlayStreamId} 0 R";
            }

            // Inject /ColorSpace << /CS_CutContour ... >> into page /Resources when Spot CutContour is requested
            if (spotCsId.HasValue)
            {
                patchedPage = InjectSpotColorSpaceIntoPageDict(latin, patchedPage, spotCsId.Value, updatedObjs);
            }

            updatedObjs[pageId] = Encoding.ASCII.GetBytes($"<< {patchedPage.Trim()} >>");
        }

        int infoObjId = AllocNewAscii($"<< {NativePdfWriter.BuildPdfInfoDictEntries(options)}>>");

        // Write incremental update section
        using var ms = new MemoryStream(basePdfBytes.Length + 8192);
        ms.Write(basePdfBytes, 0, basePdfBytes.Length);
        if (basePdfBytes.Length > 0 && basePdfBytes[^1] != (byte)'\n')
            ms.WriteByte((byte)'\n');

        void WriteAscii(string s)
        {
            byte[] b = Encoding.ASCII.GetBytes(s);
            ms.Write(b, 0, b.Length);
        }

        var offsets = new Dictionary<int, long>(updatedObjs.Count);
        foreach (var (id, body) in updatedObjs)
        {
            offsets[id] = ms.Position;
            WriteAscii($"{id} 0 obj\n");
            ms.Write(body, 0, body.Length);
            WriteAscii("\nendobj\n");
        }

        long newXrefPos = ms.Position;
        WriteAscii("xref\n");

        // Group contiguous object IDs into valid xref subsections
        var sortedIds = updatedObjs.Keys.ToList();
        int idx = 0;
        while (idx < sortedIds.Count)
        {
            int startId = sortedIds[idx];
            int count = 1;
            while (idx + count < sortedIds.Count && sortedIds[idx + count] == startId + count)
                count++;

            WriteAscii($"{startId} {count}\n");
            for (int k = 0; k < count; k++)
            {
                long off = offsets[startId + k];
                WriteAscii($"{off:D10} 00000 n \n");
            }
            idx += count;
        }

        string docIdHex = Guid.NewGuid().ToString("N").ToUpperInvariant();
        WriteAscii($"trailer\n<< /Size {nextObjId} /Root {rootObjId} 0 R /Info {infoObjId} 0 R /Prev {prevXrefOffset} /ID [<{docIdHex}><{docIdHex}>] >>\n");
        WriteAscii($"startxref\n{newXrefPos}\n%%EOF\n");

        return ms.ToArray();
    }

    private static string InjectSpotColorSpaceIntoPageDict(
        string fullPdfLatin,
        string pageDict,
        int spotCsId,
        SortedDictionary<int, byte[]> updatedObjs)
    {
        // Case 1: /Resources is an indirect reference "N 0 R"
        var resRefMatch = Regex.Match(pageDict, @"/Resources\s+(\d+)\s+0\s+R");
        if (resRefMatch.Success)
        {
            int resObjId = int.Parse(resRefMatch.Groups[1].Value, CultureInfo.InvariantCulture);
            string? resDict = updatedObjs.TryGetValue(resObjId, out var existingBytes)
                ? StripOuterDict(Encoding.ASCII.GetString(existingBytes))
                : ExtractObjectDict(fullPdfLatin, resObjId);
            if (resDict != null)
            {
                string patchedRes = InjectColorSpaceEntry(resDict, spotCsId);
                updatedObjs[resObjId] = Encoding.ASCII.GetBytes($"<< {patchedRes.Trim()} >>");
                return pageDict;
            }
        }

        // Case 2: /Resources is an inline dictionary "<< ... >>"
        int resKeyIdx = pageDict.IndexOf("/Resources", StringComparison.Ordinal);
        if (resKeyIdx >= 0)
        {
            int openIdx = pageDict.IndexOf("<<", resKeyIdx, StringComparison.Ordinal);
            if (openIdx >= 0)
            {
                int closeIdx = FindMatchingDictEnd(pageDict, openIdx);
                if (closeIdx > openIdx)
                {
                    string inner = pageDict[(openIdx + 2)..closeIdx];
                    string patchedInner = InjectColorSpaceEntry(inner, spotCsId);
                    return pageDict[..openIdx] + $"<< {patchedInner.Trim()} >>" + pageDict[(closeIdx + 2)..];
                }
            }
        }

        return pageDict + $" /Resources << /ColorSpace << /CS_CutContour {spotCsId} 0 R >> >>";
    }

    private static string InjectColorSpaceEntry(string resourcesInner, int spotCsId)
    {
        int csIdx = resourcesInner.IndexOf("/ColorSpace", StringComparison.Ordinal);
        if (csIdx >= 0)
        {
            int openIdx = resourcesInner.IndexOf("<<", csIdx, StringComparison.Ordinal);
            if (openIdx >= 0)
            {
                int closeIdx = FindMatchingDictEnd(resourcesInner, openIdx);
                if (closeIdx > openIdx)
                {
                    string existingCs = resourcesInner[(openIdx + 2)..closeIdx];
                    if (existingCs.Contains("/CS_CutContour", StringComparison.Ordinal))
                        return resourcesInner;
                    return resourcesInner[..openIdx] +
                           $"<< {existingCs.Trim()} /CS_CutContour {spotCsId} 0 R >>" +
                           resourcesInner[(closeIdx + 2)..];
                }
            }
        }

        return resourcesInner + $" /ColorSpace << /CS_CutContour {spotCsId} 0 R >>";
    }

    private static byte[]? ExtractDecompressedStreamBytes(byte[] pdfBytes, string pdfLatin, int objId)
    {
        var hdrMatch = Regex.Match(pdfLatin, $@"(?:^|\r|\n){objId}\s+0\s+obj\s*<<", RegexOptions.Singleline);
        if (!hdrMatch.Success)
            return null;

        int dictOpen = hdrMatch.Index + hdrMatch.Length - 2;
        int dictClose = FindMatchingDictEnd(pdfLatin, dictOpen);
        if (dictClose <= dictOpen)
            return null;

        string dict = pdfLatin[(dictOpen + 2)..dictClose];
        int streamIdx = pdfLatin.IndexOf("stream", dictClose + 2, StringComparison.Ordinal);
        if (streamIdx < 0)
            return null;

        int dataStart = streamIdx + 6;
        if (dataStart < pdfBytes.Length && pdfBytes[dataStart] == (byte)'\r') dataStart++;
        if (dataStart < pdfBytes.Length && pdfBytes[dataStart] == (byte)'\n') dataStart++;

        int endStreamIdx = pdfLatin.IndexOf("endstream", dataStart, StringComparison.Ordinal);
        if (endStreamIdx < dataStart)
            return null;

        int dataEnd = endStreamIdx;
        if (dataEnd > dataStart && pdfBytes[dataEnd - 1] == (byte)'\n') dataEnd--;
        if (dataEnd > dataStart && pdfBytes[dataEnd - 1] == (byte)'\r') dataEnd--;

        int len = dataEnd - dataStart;
        var raw = new byte[len];
        Buffer.BlockCopy(pdfBytes, dataStart, raw, 0, len);

        if (!Regex.IsMatch(dict, @"/Filter\s*(?:\[\s*)?/FlateDecode\b"))
            return raw;

        try
        {
            using var input = new MemoryStream(raw);
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            zlib.CopyTo(output);
            return output.ToArray();
        }
        catch
        {
            return null;
        }
    }

    private static string WrapFormXObjectCallsWithPolygonClips(
        string content,
        PaperSheet paper,
        IReadOnlyList<NestedPlacement> insertedPlacements)
    {
        // Locate every innermost `q ... Do ... Q` block emitted by PDFium for each inserted Form XObject
        var spans = new List<(int Start, int End)>(insertedPlacements.Count);
        var qStack = new Stack<(int Start, bool HasDo)>();

        int i = 0;
        int n = content.Length;
        while (i < n)
        {
            char ch = content[i];
            if (char.IsWhiteSpace(ch)) { i++; continue; }
            if (ch == '%')
            {
                while (i < n && content[i] != '\n' && content[i] != '\r') i++;
                continue;
            }
            if (ch is '/' or '[' or ']' or '<' or '>' or '(' or ')')
            {
                i++;
                while (i < n && !char.IsWhiteSpace(content[i]) && content[i] is not ('/' or '[' or ']' or '<' or '>' or '(' or ')' or '%'))
                    i++;
                continue;
            }

            int tokStart = i;
            while (i < n && !char.IsWhiteSpace(content[i]) && content[i] is not ('/' or '[' or ']' or '<' or '>' or '(' or ')' or '%'))
                i++;

            string tok = content[tokStart..i];
            if (tok == "q")
            {
                qStack.Push((tokStart, false));
            }
            else if (tok == "Do")
            {
                if (qStack.Count > 0)
                {
                    var top = qStack.Pop();
                    qStack.Push((top.Start, true));
                }
            }
            else if (tok == "Q")
            {
                if (qStack.Count > 0)
                {
                    var top = qStack.Pop();
                    if (top.HasDo)
                        spans.Add((top.Start, i));
                }
            }
        }

        if (spans.Count != insertedPlacements.Count)
            return content;

        var sb = new StringBuilder(content.Length + 1024);
        int cursor = 0;
        for (int idx = 0; idx < spans.Count; idx++)
        {
            var (start, end) = spans[idx];
            if (start > cursor)
                sb.Append(content, cursor, start - cursor);

            var clips = insertedPlacements[idx].ArtworkClipPathsMm;
            if (clips is { Count: > 0 })
            {
                sb.Append("q ");
                NativePdfWriter.AppendPolygonClipPath(sb, paper, clips);
                sb.Append(content, start, end - start);
                sb.Append(" Q");
            }
            else
            {
                sb.Append(content, start, end - start);
            }

            cursor = end;
        }

        if (cursor < content.Length)
            sb.Append(content, cursor, content.Length - cursor);

        return sb.ToString();
    }

    private static string? ExtractObjectDict(string pdfLatin, int objId)
    {
        var match = Regex.Match(pdfLatin, $@"(?:^|\r|\n){objId}\s+0\s+obj\s*<<", RegexOptions.Singleline);
        if (!match.Success)
            return null;

        int openIdx = match.Index + match.Length - 2;
        int closeIdx = FindMatchingDictEnd(pdfLatin, openIdx);
        if (closeIdx <= openIdx)
            return null;

        return pdfLatin[(openIdx + 2)..closeIdx];
    }

    private static string StripOuterDict(string text)
    {
        string trimmed = text.Trim();
        if (trimmed.StartsWith("<<", StringComparison.Ordinal) && trimmed.EndsWith(">>", StringComparison.Ordinal))
            return trimmed[2..^2];
        return trimmed;
    }

    private static int FindMatchingDictEnd(string text, int openDictIdx)
    {
        int depth = 0;
        for (int i = openDictIdx; i < text.Length - 1; i++)
        {
            if (text[i] == '<' && text[i + 1] == '<')
            {
                depth++;
                i++;
            }
            else if (text[i] == '>' && text[i + 1] == '>')
            {
                depth--;
                if (depth == 0)
                    return i;
                i++;
            }
        }
        return -1;
    }
}
