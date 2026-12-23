using Jellyfin.Plugin.Lumen.Storage;

namespace Jellyfin.Plugin.Lumen.Optimize;

/// <summary>Adds the rules' decisions up into an <see cref="OptimizePreviewDto"/>. Pure.</summary>
public static class OptimizePreview
{
    /// <summary>How many candidates the biggest-savings list keeps.</summary>
    public const int TopCount = 15;

    /// <summary>The preview for a target codec.</summary>
    /// <param name="files">The storage scan's files.</param>
    /// <param name="libraries">The libraries, in the server's order.</param>
    /// <param name="codec">The target codec.</param>
    /// <param name="computedAt">When the scan finished.</param>
    /// <param name="history">What Lumen already did with a file, if anything: a skip that comes before the rules'.</param>
    public static OptimizePreviewDto Build(
        IReadOnlyList<StorageFile> files,
        IReadOnlyList<StorageLibraryDto> libraries,
        string codec,
        DateTimeOffset computedAt,
        Func<StorageFile, OptimizeSkip>? history = null)
    {
        var all = new Total();
        var byLibrary = libraries.ToDictionary(l => l.Id, _ => new Total());
        var skipped = new SortedDictionary<OptimizeSkip, (int Files, long Size)>();
        var candidates = new List<(StorageFile File, long Estimated)>();

        foreach (var (file, decision) in Candidates(files, codec, history, includeSkipped: true))
        {
            if (!decision.Eligible)
            {
                var (count, bytes) = skipped.GetValueOrDefault(decision.Skip);
                skipped[decision.Skip] = (count + 1, bytes + (file.Size ?? 0));
                continue;
            }

            all.Add(file.Size!.Value, decision.EstimatedSize);
            foreach (var id in file.LibraryIds)
            {
                byLibrary.GetValueOrDefault(id)?.Add(file.Size.Value, decision.EstimatedSize);
            }

            candidates.Add((file, decision.EstimatedSize));
        }

        return new OptimizePreviewDto(
            codec,
            computedAt,
            all.ToDto(),
            skipped.Select(s => new OptimizeSkipDto(s.Key.ToString(), s.Value.Files, s.Value.Size)).ToList(),
            libraries
                .Where(l => byLibrary[l.Id].Files > 0)
                .Select(l => new OptimizeLibraryDto(l.Id, l.Name, byLibrary[l.Id].ToDto()))
                .ToList(),
            candidates
                .OrderByDescending(c => c.File.Size!.Value - c.Estimated)
                .ThenBy(c => c.File.Name, StringComparer.OrdinalIgnoreCase)
                .Take(TopCount)
                .Select(c => new OptimizeCandidateDto(
                    c.File.ItemId,
                    c.File.Name,
                    c.File.Size!.Value,
                    c.Estimated,
                    StorageClassifier.Codec(c.File.VideoCodec),
                    c.File.VideoCodec,
                    StorageClassifier.Resolution(c.File.Width, c.File.Height),
                    c.File.Bitrate))
                .ToList());
    }

    /// <summary>Each file with what the rules (and Lumen's own history with it) decide; candidates only unless
    /// <paramref name="includeSkipped"/>.</summary>
    public static IEnumerable<(StorageFile File, OptimizeDecision Decision)> Candidates(
        IEnumerable<StorageFile> files,
        string codec,
        Func<StorageFile, OptimizeSkip>? history = null,
        bool includeSkipped = false,
        long minSize = OptimizeRules.MinSize)
    {
        foreach (var file in files)
        {
            var decision = OptimizeRules.Decide(file, codec, minSize);
            if (decision.Eligible && history?.Invoke(file) is { } known and not OptimizeSkip.None)
            {
                decision = new OptimizeDecision(known, 0);
            }

            if (decision.Eligible || includeSkipped)
            {
                yield return (file, decision);
            }
        }
    }

    private sealed class Total
    {
        public int Files { get; private set; }

        public long Size { get; private set; }

        public long Estimated { get; private set; }

        public void Add(long size, long estimated)
        {
            Files++;
            Size += size;
            Estimated += estimated;
        }

        public OptimizeTotalDto ToDto() => new(Files, Size, Estimated);
    }
}
