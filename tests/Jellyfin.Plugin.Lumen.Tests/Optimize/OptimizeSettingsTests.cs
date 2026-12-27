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
            OptimizeQuality = "perfect",
            OptimizeOriginalsDays = 9999,
            OptimizeFolder = "  ",
        });

        Assert.Equal(new OptimizeSettings(false, "hevc", "auto", OptimizeSettings.MaxOriginalsDays, "library", null), settings);
    }

    [Fact]
    public void AStoredPlaceThatIsNoLongerAChoice_IsNotTakenForTheLibrary()
    {
        // The default replaces the files in the library, which is not what was asked for.
        Assert.Equal("moon", OptimizeSettings.From(new PluginConfiguration { OptimizeLocation = "moon" }).Location);
        Assert.Equal("library", OptimizeSettings.From(new PluginConfiguration { OptimizeLocation = null! }).Location);
        Assert.Equal("library", OptimizeSettings.From(new PluginConfiguration()).Location);
    }

    [Fact]
    public void APlaceThatIsNoChoice_HasNoPlan()
    {
        using var library = new TempLibrary();
        var film = library.Film();

        Assert.NotNull(OptimizePaths.Plan(film, [library.Root], library.InFolder, "job1"));
        Assert.Null(OptimizePaths.Plan(film, [library.Root], library.InFolder with { Location = "moon" }, "job1"));
    }

    [Fact]
    public void TheLibraries_AreKeptAsOneString_TheSameForTheSameLibraries_HoweverTheyWereWritten()
    {
        var movies = Guid.Parse("7e64e319-657a-4c56-b9a1-1f2a3b4c5d6e");
        var shows = Guid.Parse("0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d");

        var one = OptimizeSettings.From(new PluginConfiguration { OptimizeLibraries = [movies.ToString("N"), shows.ToString("D")] });
        var other = OptimizeSettings.From(new PluginConfiguration { OptimizeLibraries = [$" {shows.ToString("N").ToUpperInvariant()} ", movies.ToString("D"), movies.ToString("N"), "nonsense", string.Empty, Guid.Empty.ToString()] });

        // Equal as settings: a run that compares the saved settings with its own isn't ended by a list written another way.
        Assert.Equal(one, other);
        Assert.Equal($"{shows:N},{movies:N}", one.Libraries);
        Assert.True(one.LibraryIds().SetEquals([movies, shows]));
        Assert.NotEqual(one, OptimizeSettings.From(new PluginConfiguration { OptimizeLibraries = [movies.ToString("N")] }));
        Assert.Empty(OptimizeSettings.From(new PluginConfiguration()).LibraryIds());
    }

    [Fact]
    public void TheValidator_WontTurnTheOptimizerOn_WithNoLibraryToWorkIn()
    {
        var validator = new ConfigValidator([]);
        var library = Guid.NewGuid().ToString("N");

        Assert.Contains(OptimizeSettings.NoLibraries, validator.Validate(new PluginConfiguration { OptimizeEnabled = true }));
        Assert.Contains(OptimizeSettings.NoLibraries, validator.Validate(new PluginConfiguration { OptimizeEnabled = true, OptimizeLibraries = ["not an id"] }));
        Assert.DoesNotContain(OptimizeSettings.NoLibraries, validator.Validate(new PluginConfiguration { OptimizeEnabled = true, OptimizeLibraries = [library] }));

        // Off, the choice can be saved empty, or made first and the switch thrown after.
        Assert.DoesNotContain(OptimizeSettings.NoLibraries, validator.Validate(new PluginConfiguration()));
        Assert.DoesNotContain(OptimizeSettings.NoLibraries, validator.Validate(new PluginConfiguration { OptimizeLibraries = [library] }));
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
        Assert.Contains(validator.Validate(new PluginConfiguration { OptimizeQuality = "perfect" }), e => e == "The quality must be Standard, Higher or Highest.");
        Assert.Contains(validator.Validate(new PluginConfiguration { OptimizeOriginalsDays = -1 }), e => e.Contains("Days to keep originals", StringComparison.Ordinal));
        Assert.Contains(validator.Validate(new PluginConfiguration { OptimizeLocation = "elsewhere" }), e => e.Contains("in the library or in another folder", StringComparison.Ordinal));
        Assert.Contains(validator.Validate(new PluginConfiguration { OptimizeLocation = "folder" }), e => e.StartsWith("Choose the folder", StringComparison.Ordinal));
    }
}
