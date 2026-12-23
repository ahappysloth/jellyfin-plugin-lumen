using Jellyfin.Plugin.Lumen.Configuration;
using Jellyfin.Plugin.Lumen.Optimize;
using Xunit;

namespace Jellyfin.Plugin.Lumen.Tests.Optimize;

public class OptimizeSettingsTests
{
    [Fact]
    public void Defaults_AreOff_Hevc_Automatic_InTheLibrary_OriginalsKept()
    {
        var settings = OptimizeSettings.From(new PluginConfiguration());

        Assert.Equal(new OptimizeSettings(false, "hevc", "auto", 0, "library", null), settings);
    }

    [Fact]
    public void AStoredValueThatIsNoLongerAChoice_FallsBackToTheDefault()
    {
        var settings = OptimizeSettings.From(new PluginConfiguration
        {
            OptimizeCodec = "vp9",
            OptimizeEncoder = "magic",
            OptimizeLocation = "moon",
            OptimizeOriginalsDays = 9999,
            OptimizeFolder = "  ",
        });

        Assert.Equal(new OptimizeSettings(false, "hevc", "auto", OptimizeSettings.MaxOriginalsDays, "library", null), settings);
    }

    [Theory]
    [InlineData("/media/optimized", true)]
    [InlineData("  /media/optimized  ", true)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("optimized", false)]
    [InlineData("/media/../etc", false)]
    [InlineData("/", false)]
    public void TheFolder_MustBeAFullPathBelowARoot(string? folder, bool ok)
    {
        Assert.Equal(ok, OptimizeSettings.FolderProblem(folder) is null);
    }

    [Fact]
    public void TheValidator_ChecksEveryChoice_AndTheFolderOnlyWhenItIsUsed()
    {
        var validator = new ConfigValidator([]);
        static bool About(string e) => e.Contains("ptimiz", StringComparison.Ordinal) || e.Contains("encoding method", StringComparison.Ordinal) || e.Contains("originals", StringComparison.Ordinal);

        Assert.DoesNotContain(validator.Validate(new PluginConfiguration()), About);
        Assert.DoesNotContain(validator.Validate(new PluginConfiguration { OptimizeLocation = "library", OptimizeFolder = "nonsense" }), About);
        Assert.DoesNotContain(validator.Validate(new PluginConfiguration { OptimizeLocation = "folder", OptimizeFolder = "/media/optimized" }), About);

        Assert.Contains(validator.Validate(new PluginConfiguration { OptimizeCodec = "av1" }), e => e == "Optimize to HEVC or H.264.");
        Assert.Contains(validator.Validate(new PluginConfiguration { OptimizeEncoder = "gpu" }), e => e.Contains("encoding method", StringComparison.Ordinal));
        Assert.Contains(validator.Validate(new PluginConfiguration { OptimizeOriginalsDays = -1 }), e => e.Contains("Days to keep originals", StringComparison.Ordinal));
        Assert.Contains(validator.Validate(new PluginConfiguration { OptimizeLocation = "elsewhere" }), e => e.Contains("in the library or in another folder", StringComparison.Ordinal));
        Assert.Contains(validator.Validate(new PluginConfiguration { OptimizeLocation = "folder" }), e => e.StartsWith("Choose the folder", StringComparison.Ordinal));
    }
}
