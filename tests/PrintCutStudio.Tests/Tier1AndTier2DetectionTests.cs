using System.Text;
using PrintCutStudio.Core.Services;
using PrintCutStudio.Drivers.Generation;
using PrintCutStudio.Drivers.Models;
using PrintCutStudio.Drivers.Profiles;
using PrintCutStudio.Drivers.Utilities;
using Xunit;

namespace PrintCutStudio.Tests;

public sealed class Tier1AndTier2DetectionTests
{
    [Fact]
    public void Tier1_AutoXorScanner_CracksUnknownXorKeyWithMagicPrefixAndRoundTrips()
    {
        const string plain =
            "IN FSIZE11080,7600 CMD:32,11880,8400,400,400;TB26,11080,7600 " +
            "U2000,2000 D4000,2000 D4000,4000 D2000,4000 D2000,2000 D2016,2000 U11080,0 @ @ ";

        var synthProtocol = new ProtocolProfile
        {
            PayloadEncoding = GenericByteCipher.XorEncoding,
            CipherKey = 0x15
        };

        byte[] wire = Encoding.ASCII.GetBytes("OEMX")
            .Concat(GenericByteCipher.Encode(plain, synthProtocol))
            .ToArray();

        var result = PltProfileAnalyzer.AnalyzeBytes(wire, "Unknown_OEM_XOR15");
        var p = result.SuggestedProfile;

        Assert.Equal(GenericByteCipher.XorEncoding, p.Protocol.PayloadEncoding);
        Assert.Equal(0x15, p.Protocol.CipherKey);
        Assert.Equal("OEMX", p.Protocol.MagicPrefix);
        Assert.Equal(40.0, p.UnitsPerMm, 4);
        Assert.Equal(DetectionConfidence.High, result.Confidence);

        // Verify ProfileCommandGenerator re-encodes back into exact OEMX + XOR 0x15 wire bytes!
        var generated = new ProfileCommandGenerator().Generate(TestPatternFactory.CreateSquare50x50Job(), p);
        Assert.Equal(wire, generated.RawBytes);
    }

    [Fact]
    public void Tier1_AutoShiftScanner_CracksUnknownShiftKeyAndRoundTrips()
    {
        const string plain = "IN;SP1;PU2000,2000;PD4000,2000;PD4000,4000;PD2000,4000;PD2000,2000;PU0,0;SP0;";
        var synthProtocol = new ProtocolProfile
        {
            PayloadEncoding = GenericByteCipher.ShiftEncoding,
            CipherKey = 5
        };

        byte[] wire = GenericByteCipher.Encode(plain, synthProtocol);
        var result = PltProfileAnalyzer.AnalyzeBytes(wire, "Shift5_Plotter");
        var p = result.SuggestedProfile;

        Assert.Equal(GenericByteCipher.ShiftEncoding, p.Protocol.PayloadEncoding);
        Assert.Equal(5, p.Protocol.CipherKey);
        Assert.Equal("PU{x},{y};", p.Protocol.PenUpCmd);
        Assert.Equal("PD{x},{y};", p.Protocol.PenDownCmd);
        // Header had no paper size metadata -> recommends Tier 2 calibration
        Assert.Equal(DetectionConfidence.Medium, result.Confidence);
        Assert.True(result.SuggestTwoFileCalibration);

        // Re-encode with the discovered SHIFT +5 profile
        p.OvercutMm = 0;
        var generated = new ProfileCommandGenerator().Generate(TestPatternFactory.CreateSquare50x50Job(), p);
        Assert.Equal(wire, generated.RawBytes);
    }

    [Fact]
    public void Tier1_GCodeCutter_DetectsMmScaleAndHighConfidence()
    {
        const string gcode = "G21\r\nG90\r\nG0 X10 Y10\r\nG1 X60 Y10\r\nG1 X60 Y60\r\nG1 X10 Y60\r\nG1 X10 Y10\r\nM2\r\n";
        var result = PltProfileAnalyzer.AnalyzeBytes(Encoding.ASCII.GetBytes(gcode), "Laser_GCode");

        Assert.Equal("G-Code (G0/G1)", result.DetectedProtocolFamily);
        Assert.Equal(1.0, result.SuggestedProfile.UnitsPerMm, 4);
        Assert.Equal(DetectionConfidence.High, result.Confidence);
        Assert.False(result.SuggestTwoFileCalibration);
    }

    [Fact]
    public void Tier1_UnrecognizedBinary_ThrowsUnrecognizedPltExceptionToTriggerTier2()
    {
        byte[] garbage = Enumerable.Range(0, 128).Select(i => (byte)((i * 37 + 11) & 0xFF)).ToArray();
        Assert.Throws<UnrecognizedPltException>(() => PltProfileAnalyzer.AnalyzeBytes(garbage, "Unknown_Binary"));
    }

    [Fact]
    public void Tier2_TwoFileCalibrator_CalibratesExact101Point6UnitsPerMmFromTwoSquares()
    {
        // Unfamiliar 1016 DPI plotter (101.6 units/mm) with no paper size metadata in header:
        // 50mm = 5080 units, 100mm = 10160 units
        const string sq50 = "IN;VS20;SP1;PU1016,1016;PD6096,1016;PD6096,6096;PD1016,6096;PD1016,1016;PU0,0;SP0;";
        const string sq100 = "IN;VS20;SP1;PU1016,1016;PD11176,1016;PD11176,11176;PD1016,11176;PD1016,1016;PU0,0;SP0;";

        var result = TwoFilePltCalibrator.CalibrateBytes(
            Encoding.ASCII.GetBytes(sq50),
            Encoding.ASCII.GetBytes(sq100),
            "Graphtec_1016DPI");

        Assert.Equal(DetectionConfidence.High, result.Confidence);
        Assert.False(result.SuggestTwoFileCalibration);
        Assert.Equal(101.6, result.SuggestedProfile.UnitsPerMm, 3);
        Assert.Equal("IN;VS20;SP1;", result.SuggestedProfile.Protocol.HeaderTemplate);
        Assert.Equal("PU0,0;SP0;", result.SuggestedProfile.Protocol.FooterTemplate);
    }

    [Fact]
    public void Tier2_TwoFileCalibrator_CracksUnknownXorAndCalibrates20UnitsPerMm()
    {
        // Unknown cutter: XOR 0x2A + 20 units/mm (50mm = 1000 u, 100mm = 2000 u)
        const string plain50 = "START;U200,200 D1200,200 D1200,1200 D200,1200 D200,200 END;";
        const string plain100 = "START;U200,200 D2200,200 D2200,2200 D200,2200 D200,200 END;";

        var proto = new ProtocolProfile { PayloadEncoding = GenericByteCipher.XorEncoding, CipherKey = 0x2A };
        byte[] f50 = GenericByteCipher.Encode(plain50, proto);
        byte[] f100 = GenericByteCipher.Encode(plain100, proto);

        var result = TwoFilePltCalibrator.CalibrateBytes(f50, f100, "Mystery_XOR2A_20u");
        var p = result.SuggestedProfile;

        Assert.Equal(DetectionConfidence.High, result.Confidence);
        Assert.Equal(GenericByteCipher.XorEncoding, p.Protocol.PayloadEncoding);
        Assert.Equal(0x2A, p.Protocol.CipherKey);
        Assert.Equal(20.0, p.UnitsPerMm, 3);
        Assert.Equal("START;", p.Protocol.HeaderTemplate);
        Assert.Equal("END;", p.Protocol.FooterTemplate);
    }

    [Fact]
    public void Tier2_TwoFileCalibrator_RejectsMismatchedRatioFiles()
    {
        // Both files are 50x50mm (ratio 1.0x instead of 2.0x)
        const string sq50 = "IN;SP1;PU2000,2000;PD4000,2000;PD4000,4000;PD2000,4000;PD2000,2000;PU0,0;SP0;";
        byte[] b = Encoding.ASCII.GetBytes(sq50);

        Assert.Throws<InvalidOperationException>(() => TwoFilePltCalibrator.CalibrateBytes(b, b, "Wrong_Pair"));
    }
}
