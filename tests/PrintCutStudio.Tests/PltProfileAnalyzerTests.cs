using System.Text;
using PrintCutStudio.Core.Services;
using PrintCutStudio.Drivers.Generation;
using PrintCutStudio.Drivers.Profiles;
using Xunit;

namespace PrintCutStudio.Tests;

public sealed class PltProfileAnalyzerTests
{
    [Fact]
    public void AnalyzeBytes_RealCcdA4PltWithBladeSwivel_ExtractsExactReusableProfile()
    {
        // Mirrors exact structure of customer file "Thiep Tot Nghiep 2.plt"
        const string samplePlt =
            "IN FSIZE11080,7600 CMD:32,11880,8400,400,400;CMD:18,1;CMD:103,5;CMD:35,2,1,0;TB26,11080,7600 " +
            "U-19,20 D-24,39 " +
            "U7278,1506 D7260,1580 D8500,6500 D10500,1500 D7278,1506 D7275,1521 " +
            "U11080,0 @ @ ";

        var result = PltProfileAnalyzer.AnalyzeBytes(Encoding.ASCII.GetBytes(samplePlt), "Thiep Tot Nghiep 2");
        var p = result.SuggestedProfile;

        Assert.Equal("CCD-PLT (U/D)", result.DetectedProtocolFamily);
        Assert.Equal(40.0, p.UnitsPerMm, 4);
        Assert.Equal(10.0, p.RegistrationMarks.MarginXMm, 2);
        Assert.Equal(10.0, p.RegistrationMarks.MarginYMm, 2);
        Assert.Equal(5.0, p.RegistrationMarks.DiameterMm, 2);
        Assert.Equal(0.4, p.OvercutMm, 2);
        Assert.Equal(
            "IN FSIZE{cut_w},{cut_h} CMD:32,{paper_w},{paper_h},{margin_x},{margin_y};CMD:18,1;CMD:103,5;CMD:35,2,1,0;TB26,{cut_w},{cut_h} ",
            p.Protocol.HeaderTemplate);
        Assert.Equal("U{x},{y} ", p.Protocol.PenUpCmd);
        Assert.Equal("D{x},{y} ", p.Protocol.PenDownCmd);
        Assert.Equal("U{cut_w},0 @ @ ", p.Protocol.FooterTemplate);
        Assert.Equal(string.Empty, p.Protocol.PrefixHex);
        Assert.Equal(string.Empty, p.Protocol.SuffixHex);

        // Preview CutJob should skip the tiny negative blade swivel and contain the 1 real cut path
        Assert.NotNull(result.PreviewCutJob);
        Assert.Single(result.PreviewCutJob!.CutPaths);

        // Feeding the auto-extracted profile back into ProfileCommandGenerator must match HardcodedPltGenerator 1:1!
        var generator = new ProfileCommandGenerator();
        var generated = generator.Generate(TestPatternFactory.CreateSquare50x50Job(), p);
        var expected = HardcodedPltGenerator.GenerateSquare50x50WithOvercut();
        Assert.Equal(expected.CommandText, generated.CommandText);
        Assert.Equal(expected.RawBytes, generated.RawBytes);
    }

    [Fact]
    public void AnalyzeBytes_HpglWithBinaryPrefixAndSuffix_ExtractsHexFramingAndPuPd()
    {
        byte[] prefix = { 0x1B, 0x40 };
        byte[] body = Encoding.ASCII.GetBytes("IN;SP1;PU2000,2000;PD4000,2000;PD4000,4000;PD2000,4000;PD2000,2000;PD2012,2000;PU0,0;SP0;");
        byte[] suffix = { 0x03 };
        byte[] combined = prefix.Concat(body).Concat(suffix).ToArray();

        var result = PltProfileAnalyzer.AnalyzeBytes(combined, "Mimaki_Plotter");
        var p = result.SuggestedProfile;

        Assert.Equal("HPGL (PU/PD)", result.DetectedProtocolFamily);
        Assert.Equal("1B 40", p.Protocol.PrefixHex);
        Assert.Equal("03", p.Protocol.SuffixHex);
        Assert.Equal("IN;SP1;", p.Protocol.HeaderTemplate);
        Assert.Equal("PU{x},{y};", p.Protocol.PenUpCmd);
        Assert.Equal("PD{x},{y};", p.Protocol.PenDownCmd);
        Assert.Equal("PU0,0;SP0;", p.Protocol.FooterTemplate);
        Assert.Equal(0.3, p.OvercutMm, 2);
    }

    [Fact]
    public void AnalyzeBytes_A3CutterPlt_DetectsA3PaperAnd40UnitsPerMm()
    {
        // A3 = 420 x 297 mm -> 16800 x 11880 units, margin 10mm (400 u) -> cut 400 x 277 mm (16000 x 11080 u)
        const string a3Plt =
            "IN FSIZE16000,11080 CMD:32,16800,11880,400,400;TB26,16000,11080 " +
            "U1000,1000 D3000,1000 D3000,3000 D1000,3000 D1000,1000 U16000,0 @ @ ";

        var result = PltProfileAnalyzer.AnalyzeBytes(Encoding.ASCII.GetBytes(a3Plt), "May_A3");

        Assert.Equal(40.0, result.SuggestedProfile.UnitsPerMm, 4);
        Assert.Contains("A3", result.DetectedPaperLabel);
        Assert.Equal("U{cut_w},0 @ @ ", result.SuggestedProfile.Protocol.FooterTemplate);
    }

    [Fact]
    public void AnalyzeBytes_B13PlusSwfxrEncryptedPlt_DecodesExtractsAndReencodesAccurately()
    {
        // Exact wire content from real customer file "B13 Plus.plt" (+ trailing 0x0D)
        const string b13Raw =
            "SWFXR99008(0<88(]8$8(L8$??>8$99#<8$??>8$99#<8$8$8$8(]8$8(L8$08(]<;8#$#9#=(L<;8#$<9;;$<#1=$<9;9$<#18$<9#>$<#00$<991$<#00$<991$#;?=$<991$#;??$<99#$#;0#$<98?$#;01$<98=$#;01$<98=$#;01$#81?$#;1>$#811$#<89$#98<$#<8;$#999$#<8;$#999$<;9>$#999$<;9>$#999$<;9<$#990$<;81$#9#;$<;8#$#9#=$<;8#$#9#=$<;8#$##8=$<;8#$##98(]99#<8$8(H(\r";

        byte[] rawBytes = Encoding.ASCII.GetBytes(b13Raw);
        var result = PltProfileAnalyzer.AnalyzeBytes(rawBytes, "B13 Plus");
        var p = result.SuggestedProfile;

        Assert.Equal("SWFXR (B13 Plus XOR-08)", result.DetectedProtocolFamily);
        Assert.Equal("SWFXR_XOR08", p.Protocol.PayloadEncoding);
        Assert.Equal("SWFXR", p.Protocol.MagicPrefix);
        Assert.Equal("0D", p.Protocol.SuffixHex);
        Assert.True(p.Protocol.MultiPointPenDown);
        Assert.Equal(40.0, p.UnitsPerMm, 4);
        Assert.Equal(8.0, p.RegistrationMarks.MarginXMm, 2);
        Assert.Equal(8.0, p.RegistrationMarks.MarginYMm, 2);
        Assert.Equal("{paper_w} {paper_h} U0,0 D0,{cut_h},{cut_w},{cut_h},{cut_w},0,0,0 U0,0 D0,80 ", p.Protocol.HeaderTemplate);
        Assert.Equal("U{cut_w},0 @ ", p.Protocol.FooterTemplate);
        Assert.NotNull(result.PreviewCutJob);
        Assert.Single(result.PreviewCutJob!.CutPaths);

        // Verify ProfileCommandGenerator produces valid SWFXR-encoded wire bytes for a 50x50mm test square
        var paper = result.PreviewCutJob.Paper;
        var squareJob = TestPatternFactory.CreateSquare50x50Job(paper, p.ToRegistrationMarkSpec());
        p.OvercutMm = 0.4;
        var payload = new ProfileCommandGenerator().Generate(squareJob, p);

        Assert.True(Drivers.Utilities.SwfxrCipher.HasSwfxrMagic(payload.RawBytes));
        Assert.Equal(0x0D, payload.RawBytes[^1]);

        string decodedWire = Drivers.Utilities.SwfxrCipher.DecodeBody(payload.RawBytes.AsSpan(5, payload.RawBytes.Length - 6));
        Assert.Equal(
            "11880 8400 U0,0 D0,7760,11240,7760,11240,0,0,0 U0,0 D0,80 U2000,2000 D4000,2000,4000,4000,2000,4000,2000,2000,2016,2000 U11240,0 @ ",
            decodedWire);
    }
}
