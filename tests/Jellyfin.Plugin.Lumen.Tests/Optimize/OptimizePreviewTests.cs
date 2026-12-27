using Jellyfin.Plugin.Lumen.Optimize;
using Jellyfin.Plugin.Lumen.Storage;
using Xunit;
using static Jellyfin.Plugin.Lumen.Tests.Optimize.OptimizeTestData;

namespace Jellyfin.Plugin.Lumen.Tests.Optimize;

public class OptimizePreviewTests
{
    private static readonly IReadOnlyList<StorageLibraryDto> Libraries =
    [
        new(Movies, "Movies", "movies", new StorageAggregator().Build(TestData.Now, 0).Totals),
        new(Shows, "Shows", "tvshows", new StorageAggregator().Build(TestData.Now, 0).Totals),
    ];

    [Fact]
    public void AddsUpCandidates_AndSaysWhyTheRestIsLeftAlone()
    {
        var files = new[]
        {
            File("Heat (1995)", 12 * Gb),
            File("Ronin (1998)", 8 * Gb),
            File("Dune (2021)", 60 * Gb, codec: "hevc", hdr: "Dolby Vision", bitDepth: 10),
            File("Arrival (2016)", 9 * Gb, codec: "hevc"),
            File("The Wire S01E01", 3 * Gb, library: Shows),
            File("Clip", 50_000_000, seconds: 30, library: Shows),
        };

        var preview = OptimizePreview.Build(files, Libraries, OptimizeSettings.Hevc, OptimizeSettings.Standard, TestData.Now);

        Assert.Equal(OptimizeSettings.Hevc, preview.Codec);
        Assert.Equal(TestData.Now, preview.ComputedAt);
        Assert.Equal((3, 23 * Gb), (preview.Candidates.Files, preview.Candidates.Size));
        Assert.InRange(preview.Candidates.EstimatedSize, 10 * Gb, 16 * Gb);
        Assert.Equal(
            [("Hdr", 1, 60 * Gb), ("TooSmall", 1, 50_000_000L), ("AlreadyEfficient", 1, 9 * Gb)],
            preview.Skipped.Select(s => (s.Reason, s.Files, s.Size)));
        Assert.Equal([("Movies", 2, 20 * Gb), ("Shows", 1, 3 * Gb)], preview.Libraries.Select(l => (l.Name, l.Candidates.Files, l.Candidates.Size)));
        Assert.Equal(preview.Candidates.EstimatedSize, preview.Libraries.Sum(l => l.Candidates.EstimatedSize));
    }

    [Fact]
    public void TheBiggestSavingsComeFirst_AndTheListStopsAt15()
    {
        var files = Enumerable.Range(1, 20).Select(i => File($"Film {i:00}", (3 + i) * Gb)).ToList();

        var biggest = OptimizePreview.Build(files, Libraries, OptimizeSettings.Hevc, OptimizeSettings.Standard, TestData.Now).Biggest;

        Assert.Equal(OptimizePreview.TopCount, biggest.Count);
        Assert.Equal("Film 20", biggest[0].Name);
        Assert.Equal(("H264", "h264", "1080p"), (biggest[0].Codec, biggest[0].CodecName, biggest[0].Resolution));
        Assert.True(biggest[0].EstimatedSize < biggest[0].Size);
        Assert.Equal(biggest.OrderByDescending(c => c.Size - c.EstimatedSize).Select(c => c.Name), biggest.Select(c => c.Name));
    }

    [Fact]
    public void ALibraryWithNothingToDo_IsLeftOut_AndAFileInTwoLibrariesCountsOnceInTheTotal()
    {
        var shared = File("Shared", 10 * Gb) with { LibraryIds = [Movies, Shows] };

        var preview = OptimizePreview.Build([shared, File("Arrival (2016)", codec: "hevc")], Libraries, OptimizeSettings.Hevc, OptimizeSettings.Standard, TestData.Now);

        Assert.Equal((1, 10 * Gb), (preview.Candidates.Files, preview.Candidates.Size));
        Assert.Equal(["Movies", "Shows"], preview.Libraries.Select(l => l.Name));

        var none = OptimizePreview.Build([File("Arrival (2016)", codec: "hevc")], Libraries, OptimizeSettings.Hevc, OptimizeSettings.Standard, TestData.Now);
        Assert.Empty(none.Libraries);
        Assert.Equal(0, none.Candidates.Files);
    }

    [Fact]
    public void WithLibrariesChosen_OnlyTheirFilesAreCounted_AndTheRestIsSaidToBeInAnotherLibrary()
    {
        var files = new[]
        {
            File("Heat (1995)", 12 * Gb),
            File("The Wire S01E01", 3 * Gb, library: Shows),
            File("Shared", 10 * Gb) with { LibraryIds = [Movies, Shows] },
            File("Arrival (2016)", 9 * Gb, codec: "hevc", library: Shows),
        };

        var preview = OptimizePreview.Build(files, Libraries, OptimizeSettings.Hevc, OptimizeSettings.Standard, TestData.Now, chosen: new HashSet<Guid> { Movies });

        // In either of its libraries is enough for the one in two.
        Assert.Equal((2, 22 * Gb), (preview.Candidates.Files, preview.Candidates.Size));
        Assert.Equal(["Heat (1995)", "Shared"], preview.Biggest.Select(b => b.Name).Order());
        var other = Assert.Single(preview.Skipped, s => s.Reason == "OtherLibrary");
        Assert.Equal((1, 3 * Gb), (other.Files, other.Size));

        // A file left alone anyway is counted by its own reason, not as one in another library.
        Assert.Equal(1, Assert.Single(preview.Skipped, s => s.Reason == "AlreadyEfficient").Files);

        // Each library still shows what it would save, chosen or not: that is what the choice is made by.
        Assert.Equal([("Movies", 2), ("Shows", 2)], preview.Libraries.Select(l => (l.Name, l.Candidates.Files)));
    }

    [Fact]
    public void WithNoLibraryChosen_ThePreviewIsOfEveryLibrary()
    {
        var files = new[] { File("Heat (1995)", 12 * Gb), File("The Wire S01E01", 3 * Gb, library: Shows) };

        var unset = OptimizePreview.Build(files, Libraries, OptimizeSettings.Hevc, OptimizeSettings.Standard, TestData.Now);
        var none = OptimizePreview.Build(files, Libraries, OptimizeSettings.Hevc, OptimizeSettings.Standard, TestData.Now, chosen: new HashSet<Guid>());

        Assert.Equal(2, unset.Candidates.Files);
        Assert.Equal(2, none.Candidates.Files);
        Assert.DoesNotContain(none.Skipped, s => s.Reason == "OtherLibrary");
    }

    [Fact]
    public void WhatLumenAlreadyDidWithAFile_ComesBeforeTheRules()
    {
        var tried = File("Tried", 10 * Gb);
        var fresh = File("Fresh", 10 * Gb);

        var preview = OptimizePreview.Build(
            [tried, fresh],
            Libraries,
            OptimizeSettings.Hevc,
            OptimizeSettings.Standard,
            TestData.Now,
            f => f == tried ? OptimizeSkip.TriedBefore : OptimizeSkip.None);

        Assert.Equal("Fresh", Assert.Single(preview.Biggest).Name);
        Assert.Equal(("TriedBefore", 1), (preview.Skipped.Single().Reason, preview.Skipped.Single().Files));
    }

    [Fact]
    public void ChoosingH264_NeverCountsAnHevcLibraryAsSavings()
    {
        var preview = OptimizePreview.Build([File(codec: "hevc"), File(codec: "h264")], Libraries, OptimizeSettings.H264, OptimizeSettings.Standard, TestData.Now);

        Assert.Equal(0, preview.Candidates.Files);
        Assert.Equal(2, preview.Skipped.Single(s => s.Reason == "AlreadyEfficient").Files);
    }
}
