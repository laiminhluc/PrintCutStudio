using PrintCutStudio.Core.Models;
using PrintCutStudio.Core.Services;
using PrintCutStudio.Drivers.Models;
using PrintCutStudio.Drivers.Profiles;
using PrintCutStudio.Drivers.Utilities;
using Xunit;

namespace PrintCutStudio.Tests;

public sealed class OvercutAndProfileRepositoryTests
{
    [Fact]
    public void OvercutProcessor_ClosedSquare_ExtendsAlongFirstEdgeByExactMm()
    {
        var square = new CutPolyline
        {
            IsClosed = true,
            Points = new List<PointMm>
            {
                new(50, 50),
                new(100, 50),
                new(100, 100),
                new(50, 100)
            }
        };

        var expanded = OvercutProcessor.ApplyOvercut(square, 0.4);

        Assert.Equal(6, expanded.Count);
        Assert.Equal(new PointMm(50, 50), expanded[4]);
        Assert.Equal(50.4, expanded[5].X, 5);
        Assert.Equal(50.0, expanded[5].Y, 5);
    }

    [Fact]
    public void OvercutProcessor_OpenPath_DoesNotCloseOrOvercut()
    {
        var line = new CutPolyline
        {
            IsClosed = false,
            Points = new List<PointMm> { new(0, 0), new(20, 0) }
        };

        var expanded = OvercutProcessor.ApplyOvercut(line, 1.0);

        Assert.Equal(2, expanded.Count);
        Assert.Equal(new PointMm(20, 0), expanded[1]);
    }

    [Fact]
    public void OvercutProcessor_ShortFirstEdge_ContinuesAcrossNextSegment()
    {
        var tiny = new CutPolyline
        {
            IsClosed = true,
            Points = new List<PointMm>
            {
                new(0, 0),
                new(0.2, 0),
                new(0.2, 10),
                new(0, 10)
            }
        };

        var expanded = OvercutProcessor.ApplyOvercut(tiny, 0.5);

        Assert.Equal(new PointMm(0.2, 0), expanded[^2]);
        Assert.Equal(0.2, expanded[^1].X, 5);
        Assert.Equal(0.3, expanded[^1].Y, 5);
    }

    [Fact]
    public void ProfileRepository_StartsEmptyAndRoundTripsJsonWithIpAddress()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"PrintCutStudio_Test_{Guid.NewGuid():N}");
        try
        {
            var repo = new ProfileRepository(tempDir);
            var initial = repo.LoadAll();

            // Must start empty with no hardcoded pre-seeded profiles
            Assert.Empty(initial);

            var custom = MachineProfile.CreateDefaultCcdA4Profile();
            custom.ProfileName = "Vulcan_SC350_Xuong1";
            custom.UnitsPerMm = 101.6;
            custom.OvercutMm = 0.6;
            custom.Protocol.PrefixHex = "1B 2E";
            custom.Connection.Type = "TCP";
            custom.Connection.IpAddress = "192.168.10.55";
            custom.Connection.Port = 9101;
            repo.Save(custom);

            var reloaded = repo.LoadAll();
            var match = Assert.Single(reloaded, p => p.ProfileName == "Vulcan_SC350_Xuong1");
            Assert.Equal(101.6, match.UnitsPerMm, 4);
            Assert.Equal(0.6, match.OvercutMm, 4);
            Assert.Equal("1B 2E", match.Protocol.PrefixHex);
            Assert.Equal("192.168.10.55", match.Connection.IpAddress);
            Assert.Equal(9101, match.Connection.Port);

            Assert.True(repo.Delete("Vulcan_SC350_Xuong1"));
            Assert.Empty(repo.LoadAll());
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ProfileRepository_DefaultProfile_PersistsSingleDefaultAcrossReloadRenameAndDelete()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"PrintCutStudio_DefaultProfile_{Guid.NewGuid():N}");
        try
        {
            var repo = new ProfileRepository(tempDir);

            var b13 = MachineProfile.CreateDefaultCcdA4Profile();
            b13.ProfileName = "B13 Plus";
            repo.Save(b13);

            var k8 = MachineProfile.CreateDefaultCcdA4Profile();
            k8.ProfileName = "K8 Pro";
            repo.Save(k8);

            // Initially no profile is marked default
            Assert.Null(repo.GetDefaultProfileName());

            // Mark K8 Pro as default -> persists across fresh repository instance
            Assert.True(repo.SetDefaultProfile("K8 Pro"));
            var repo2 = new ProfileRepository(tempDir);
            Assert.Equal("K8 Pro", repo2.GetDefaultProfileName());

            var all = repo2.LoadAll();
            var k8Loaded = Assert.Single(all, p => p.ProfileName == "K8 Pro");
            var b13Loaded = Assert.Single(all, p => p.ProfileName == "B13 Plus");
            Assert.True(k8Loaded.IsDefault);
            Assert.False(b13Loaded.IsDefault);
            Assert.Equal("★ K8 Pro [Mặc định]", k8Loaded.DisplayNameWithDefault);
            Assert.Equal("★ K8 Pro", k8Loaded.ToolbarDisplayName);
            Assert.Equal("B13 Plus", b13Loaded.DisplayNameWithDefault);

            // Switching default to B13 Plus clears IsDefault from K8 Pro (only 1 default at a time)
            Assert.True(repo2.SetDefaultProfile("B13 Plus"));
            var afterSwitch = new ProfileRepository(tempDir).LoadAll();
            Assert.Equal(1, afterSwitch.Count(p => p.IsDefault));
            Assert.Equal("B13 Plus", new ProfileRepository(tempDir).GetDefaultProfileName());

            // Deleting default profile returns null cleanly so startup falls back to remaining profile
            Assert.True(repo2.Delete("B13 Plus"));
            Assert.Null(new ProfileRepository(tempDir).GetDefaultProfileName());
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void HexFormatter_ParsesHexAndFormatsSafeAscii()
    {
        byte[] parsed = HexFormatter.ParseHexString("1B 40 0x0D, 0A");
        Assert.Equal(new byte[] { 0x1B, 0x40, 0x0D, 0x0A }, parsed);

        string safe = HexFormatter.ToSafeAsciiText(new byte[] { (byte)'O', (byte)'K', 0x0D, 0x0A, 0x06 });
        Assert.Equal("OK<CR><LF><0x06>", safe);
    }
}
