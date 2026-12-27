using Jellyfin.Plugin.Lumen.Optimize;
using Xunit;

namespace Jellyfin.Plugin.Lumen.Tests.Optimize;

public sealed class OptimizeJournalTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "lumen-journal-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _path;

    public OptimizeJournalTests()
    {
        _path = Path.Combine(_folder, "lumen", "optimize.json");

        // Jellyfin's data folder is there before Lumen writes anything into it.
        Directory.CreateDirectory(_folder);
    }

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, true);
        }
    }

    [Fact]
    public void AJournalWrittenBeforeOriginalsCouldBeHeld_ReadsWithNothingHeld()
    {
        var kept = Record("a", OptimizeState.Done) with { Original = "/media/.lumen/originals/a.mkv" };
        Journal().Save(kept);
        var text = File.ReadAllText(_path);
        var older = System.Text.RegularExpressions.Regex.Replace(text, "\\s*\"(OriginalDueAt|ReplacedSeen)\"\\s*:\\s*null\\s*,?", string.Empty);
        older = System.Text.RegularExpressions.Regex.Replace(older, ",(\\s*})", "$1");
        Assert.NotEqual(text, older);
        Assert.DoesNotContain("OriginalDueAt", older, StringComparison.Ordinal);
        File.WriteAllText(_path, older);

        var read = Journal();

        Assert.True(read.Usable);
        Assert.Equal(kept, read.Find("a"));
        Assert.Equal((true, false), (read.Find("a")!.OriginalKept, read.Find("a")!.Held));
    }

    [Fact]
    public void Records_SurviveARestart_AndASaveReplacesByItsId()
    {
        var journal = Journal();
        journal.Save(Record("a", OptimizeState.Swapping));
        journal.Save(Record("b", OptimizeState.Failed));
        journal.Save(Record("a", OptimizeState.Done) with { OriginalDeletedAt = TestData.Now });

        var reopened = Journal();

        Assert.True(reopened.Usable);
        Assert.Equal(["a", "b"], reopened.All().Select(r => r.Id));
        Assert.Equal(Record("a", OptimizeState.Done) with { OriginalDeletedAt = TestData.Now }, reopened.Find("a"));
        Assert.Null(reopened.Find("c"));
        Assert.False(File.Exists(_path + ".tmp"));
    }

    [Fact]
    public void WithoutAFile_TheJournalIsEmptyAndUsable()
    {
        var journal = Journal();

        Assert.True(journal.Usable);
        Assert.Empty(journal.All());
    }

    [Fact]
    public void AJournalThatOnlyLookedMissingAtFirst_IsNeverOverwritten_AndTheOptimizerStops()
    {
        var journal = Journal();
        Assert.True(journal.Usable);
        Journal().Save(Record("kept", OptimizeState.Done) with { Original = "/media/.lumen/originals/a.mkv" });
        var before = File.ReadAllText(_path);

        Assert.Throws<IOException>(() => journal.Save(Record("a", OptimizeState.Swapping)));

        Assert.Equal(before, File.ReadAllText(_path));
        Assert.False(journal.Usable);
        Assert.Throws<IOException>(() => journal.Save(Record("a", OptimizeState.Swapping)));
        Assert.Null(journal.Find("a"));
        Assert.False(File.Exists(_path + ".tmp"));
        Assert.NotNull(Journal().Find("kept"));
    }

    [Fact]
    public void AJournalBegunFromNothing_KeepsSavingOverItsOwnFile()
    {
        var journal = Journal();
        journal.Save(Record("a", OptimizeState.Swapping));
        journal.Save(Record("a", OptimizeState.Done));
        journal.Save(Record("b", OptimizeState.Failed));

        Assert.True(journal.Usable);
        Assert.Equal([OptimizeState.Done, OptimizeState.Failed], Journal().All().Select(r => r.State));
    }

    [Fact]
    public void WithItsDataFolderOutOfReach_TheJournalIsNotTakenForEmpty()
    {
        Directory.Delete(_folder, true);
        var journal = Journal();

        Assert.False(journal.Usable);
        Assert.Throws<IOException>(() => journal.Save(Record("a", OptimizeState.Done)));
        Assert.False(Directory.Exists(_folder));
    }

    [Fact]
    public void AnUnreadableJournal_IsNeverOverwritten()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        File.WriteAllText(_path, "{ not the journal");
        var journal = Journal();

        Assert.False(journal.Usable);
        Assert.Empty(journal.All());
        Assert.Throws<IOException>(() => journal.Save(Record("a", OptimizeState.Done)));
        Assert.Equal("{ not the journal", File.ReadAllText(_path));
    }

    [Fact]
    public void History_KeepsAFileFromBeingTriedTwice_ForTheSameCodec()
    {
        var journal = Journal();
        var file = OptimizeTestData.File(path: "/m/Heat.mkv", size: 1000);
        journal.Save(Record("a", OptimizeState.NoSaving));

        Assert.Equal(OptimizeSkip.TriedBefore, journal.History("hevc", OptimizeSettings.Standard)(file));
        Assert.Equal(OptimizeSkip.None, journal.History("h264", OptimizeSettings.Standard)(file));

        // The same path at another size is another file.
        Assert.Equal(OptimizeSkip.None, journal.History("hevc", OptimizeSettings.Standard)(file with { Size = 2000 }));
        Assert.Equal(OptimizeSkip.None, journal.History("hevc", OptimizeSettings.Standard)(file with { Path = "/m/Ronin.mkv" }));
        Assert.Equal(OptimizeSkip.None, journal.History("hevc", OptimizeSettings.Standard)(file with { Path = null }));
    }

    [Theory]
    [InlineData(OptimizeSettings.Highest, OptimizeSettings.Highest, OptimizeSkip.TriedBefore)]
    [InlineData(OptimizeSettings.Highest, OptimizeSettings.Higher, OptimizeSkip.None)]
    [InlineData(OptimizeSettings.Higher, OptimizeSettings.Standard, OptimizeSkip.None)]
    [InlineData(OptimizeSettings.Standard, OptimizeSettings.Highest, OptimizeSkip.TriedBefore)]

    // From a history written before there was a choice: it was Standard.
    [InlineData(null, OptimizeSettings.Standard, OptimizeSkip.TriedBefore)]
    [InlineData(null, OptimizeSettings.Highest, OptimizeSkip.TriedBefore)]
    public void History_TriesAFileThatSavedNothingAgain_OnlyForSmallerFiles(string? tried, string now, OptimizeSkip expected)
    {
        var journal = Journal();
        journal.Save(Record("a", OptimizeState.NoSaving) with { Quality = tried });

        Assert.Equal(expected, journal.History("hevc", now)(OptimizeTestData.File(path: "/m/Heat.mkv", size: 1000)));
    }

    [Theory]
    [InlineData(OptimizeSettings.Standard)]
    [InlineData(OptimizeSettings.Highest)]
    public void History_TakesUpAFileInLineForAnotherTry_WhateverAnEarlierTryCameTo(string now)
    {
        var journal = Journal();
        journal.Save(Record("a", OptimizeState.NoSaving) with { Quality = OptimizeSettings.Highest });
        journal.Save(Record("b", OptimizeState.Failed) with { Quality = OptimizeSettings.Standard, Retry = true });

        // The page says "Will be tried again" of it, so it has to be.
        Assert.Equal(OptimizeSkip.None, journal.History("hevc", now)(OptimizeTestData.File(path: "/m/Heat.mkv", size: 1000)));
    }

    [Fact]
    public void History_LeavesAFailedOrOptimizedFileAlone_WhateverTheQuality()
    {
        var journal = Journal();
        var file = OptimizeTestData.File(path: "/m/Heat.mkv", size: 1000);

        journal.Save(Record("a", OptimizeState.Failed) with { Quality = OptimizeSettings.Highest });
        Assert.Equal(OptimizeSkip.TriedBefore, journal.History("hevc", OptimizeSettings.Standard)(file));

        journal.Save(Record("b", OptimizeState.Done));
        Assert.Equal(OptimizeSkip.AlreadyOptimized, journal.History("hevc", OptimizeSettings.Highest)(file));
    }

    [Theory]
    [InlineData(OptimizeState.Failed, OptimizeSkip.TriedBefore)]
    [InlineData(OptimizeState.Done, OptimizeSkip.AlreadyOptimized)]
    [InlineData(OptimizeState.Swapping, OptimizeSkip.AlreadyOptimized)]
    [InlineData(OptimizeState.Undone, OptimizeSkip.Undone)]
    public void History_SaysWhatBecameOfTheFile(OptimizeState state, OptimizeSkip expected)
    {
        var journal = Journal();
        journal.Save(Record("a", state));

        Assert.Equal(expected, journal.History("hevc", OptimizeSettings.Standard)(OptimizeTestData.File(path: "/m/Heat.mkv", size: 1000)));
    }

    [Fact]
    public void History_KnowsTheOptimizedFileItself_AndTheLatestRecordWins()
    {
        var journal = Journal();
        journal.Save(Record("a", OptimizeState.Failed));
        journal.Save(Record("b", OptimizeState.Done));

        var history = journal.History("hevc", OptimizeSettings.Standard);

        Assert.Equal(OptimizeSkip.AlreadyOptimized, history(OptimizeTestData.File(path: "/m/Heat.mkv", size: 1000)));
        Assert.Equal(OptimizeSkip.AlreadyOptimized, history(OptimizeTestData.File(path: "/m/Heat.mkv", size: 400)));
    }

    private static OptimizeRecord Record(string id, OptimizeState state) => new(
        id,
        Guid.Parse("11111111-1111-1111-1111-111111111111"),
        "Heat (1995)",
        "/m/Heat.mkv",
        "/m/Heat.mkv",
        "/m/.lumen/originals/Heat.mkv",
        "/m/.lumen/work/" + id + ".mkv",
        1000,
        400,
        "h264",
        "hevc",
        "libx265",
        state,
        null,
        TestData.Now);

    private OptimizeJournal Journal() => new(_path, new ListLogger<OptimizeJournal>());
}
