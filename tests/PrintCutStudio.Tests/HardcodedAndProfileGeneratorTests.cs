using System.Text;
using PrintCutStudio.Core.Services;
using PrintCutStudio.Drivers.Generation;
using PrintCutStudio.Drivers.Models;
using Xunit;

namespace PrintCutStudio.Tests;

public sealed class HardcodedAndProfileGeneratorTests
{
    private const string ExpectedSquare50x50Command =
        "IN FSIZE11080,7600 CMD:32,11880,8400,400,400;CMD:18,1;CMD:103,5;CMD:35,2,1,0;TB26,11080,7600 " +
        "U2000,2000 D4000,2000 D4000,4000 D2000,4000 D2000,2000 D2016,2000 " +
        "U11080,0 @ @ ";

    [Fact]
    public void HardcodedSquare50x50_ProducesExactExpectedCommand()
    {
        var payload = HardcodedPltGenerator.GenerateSquare50x50WithOvercut();

        Assert.Equal(ExpectedSquare50x50Command, payload.CommandText);
        Assert.Equal(Encoding.ASCII.GetBytes(ExpectedSquare50x50Command), payload.RawBytes);
    }

    [Fact]
    public void DynamicProfileGenerator_DefaultCcdProfile_MatchesHardcodedByteForByte()
    {
        var job = TestPatternFactory.CreateSquare50x50Job();
        var profile = MachineProfile.CreateDefaultCcdA4Profile();
        var generator = new ProfileCommandGenerator();

        var dynamicPayload = generator.Generate(job, profile);
        var hardcodedPayload = HardcodedPltGenerator.GenerateSquare50x50WithOvercut();

        Assert.Equal(hardcodedPayload.CommandText, dynamicPayload.CommandText);
        Assert.Equal(hardcodedPayload.RawBytes, dynamicPayload.RawBytes);
    }

    [Fact]
    public void DynamicProfileGenerator_TopLeftOriginAndInvertX_TransformsCoordinatesAccurately()
    {
        var job = TestPatternFactory.CreateSquare50x50Job(originXMm: 50, originYMm: 50, sizeMm: 50);
        var profile = MachineProfile.CreateDefaultCcdA4Profile();
        profile.Origin = "TopLeft";
        profile.InvertX = true;
        profile.OvercutMm = 0;

        // Cut area is 277 x 190 mm.
        // Point (50, 50) -> TopLeft Y = 190 - 50 = 140mm (5600 u), InvertX = 277 - 50 = 227mm (9080 u)
        var (ux, uy) = ProfileCommandGenerator.TransformToMachineUnits(
            new Core.Models.PointMm(50, 50),
            job.Paper.CutAreaWidthMm,
            job.Paper.CutAreaHeightMm,
            profile);

        Assert.Equal(9080, ux);
        Assert.Equal(5600, uy);
    }

    [Fact]
    public void DynamicProfileGenerator_PrefixAndSuffixHex_WrapsPayloadInBinaryFrame()
    {
        var job = TestPatternFactory.CreateSquare50x50Job();
        var profile = MachineProfile.CreateStandardHpglProfile();
        profile.Protocol.PrefixHex = "1B 40";
        profile.Protocol.SuffixHex = "0D 0A";

        var generator = new ProfileCommandGenerator();
        var payload = generator.Generate(job, profile);

        Assert.Equal(0x1B, payload.RawBytes[0]);
        Assert.Equal(0x40, payload.RawBytes[1]);
        Assert.Equal(0x0D, payload.RawBytes[^2]);
        Assert.Equal(0x0A, payload.RawBytes[^1]);
        Assert.StartsWith("IN;SP1;PU2000,2000;", payload.CommandText);
        Assert.EndsWith("PU0,0;SP0;", payload.CommandText);
    }
}
