using System.Text.Json;
using Jellyfin.Plugin.Lumen.Push;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Lumen.Diagnostics;

/// <summary>
/// The newest playback problems devices reported, for the settings page's Playback tab, in a small JSON file in
/// Jellyfin's data folder so they outlast restarts. Each also goes in Jellyfin's log.
/// </summary>
public sealed class PlaybackProblemStore
{
    public const int Capacity = 200;

    private readonly Lock _lock = new();
    private readonly string _path;
    private readonly ILogger<PlaybackProblemStore> _logger;

    /// <summary>Newest first.</summary>
    private List<PlaybackProblem>? _problems;

    public PlaybackProblemStore(IApplicationPaths paths, ILogger<PlaybackProblemStore> logger)
        : this(Path.Combine(paths.DataPath, "lumen", "playback-problems.json"), logger)
    {
    }

    internal PlaybackProblemStore(string path, ILogger<PlaybackProblemStore> logger)
    {
        _path = path;
        _logger = logger;
    }

    /// <summary>
    /// Stores a report, in place of the same user's earlier one with its id (a device reports when playback fails, and
    /// again as it learns how it ended). Logged when it's new, and once more when its end or its error window is known.
    /// </summary>
    public void Save(PlaybackProblem problem)
    {
        bool log;
        lock (_lock)
        {
            var all = All();
            var index = all.FindIndex(p => p.Id == problem.Id && p.UserId == problem.UserId);
            if (index >= 0)
            {
                var earlier = all[index];
                log = (PlaybackProblems.IsFinal(problem.Outcome) && problem.Outcome != earlier.Outcome) || problem.Shown != earlier.Shown;
                all[index] = problem with { At = earlier.At };
            }
            else
            {
                log = true;
                all.Insert(0, problem);
                if (all.Count > Capacity)
                {
                    all.RemoveRange(Capacity, all.Count - Capacity);
                }
            }

            Write();
        }

        if (log)
        {
            _logger.LogWarning("Playback problem: {Problem}", PlaybackProblems.Describe(problem));
        }
    }

    public IReadOnlyList<PlaybackProblem> GetAll()
    {
        lock (_lock)
        {
            return All().ToList();
        }
    }

    /// <summary>Empties the list. False, with the list as it was, when the file couldn't be written: it would be back after a restart.</summary>
    public bool Clear()
    {
        lock (_lock)
        {
            var before = All();
            _problems = [];
            if (Write())
            {
                return true;
            }

            _problems = before;
            return false;
        }
    }

    private List<PlaybackProblem> All() => _problems ??= Load();

    private List<PlaybackProblem> Load()
    {
        try
        {
            if (File.Exists(_path) && JsonSerializer.Deserialize<List<PlaybackProblem>>(File.ReadAllText(_path)) is { } stored)
            {
                // Without the entries a hand edit, or another version of Lumen, left with something missing.
                return stored
                    .Where(p => p is { User: not null, Title: not null, Device: not null, Outcome: not null, Failures.Count: > 0 }
                        && PlaybackProblems.Outcomes.ContainsKey(p.Outcome)
                        && p.Failures.All(f => f?.Kind is not null && PlaybackProblems.Kinds.ContainsKey(f.Kind))
                        && (p.Timeline is null || p.Timeline.All(m => m?.What is not null)))
                    .Take(Capacity)
                    .ToList();
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            // Its type only: the message names the folder.
            _logger.LogWarning("Lumen couldn't read its list of playback problems ({Error}) and starts a new one.", e.GetType().Name);
        }

        return [];
    }

    private bool Write()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_problems));
            File.Move(temp, _path, true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Kept in memory until Jellyfin restarts, and in its log.
            _logger.LogWarning("Lumen couldn't save its list of playback problems ({Error}).", e.GetType().Name);
            return false;
        }
    }
}

/// <summary>
/// Limits playback reports per user: each is a line in the log and a file written to the disk, which a script holding
/// a user's token shouldn't be able to flood. A playback that fails sends about five at most.
/// </summary>
public sealed class PlaybackProblemLimiter : PushRateLimiter
{
    public const int MaxPerWindow = 60;

    public static readonly TimeSpan Window = TimeSpan.FromMinutes(10);

    public PlaybackProblemLimiter(TimeProvider time)
        : base(time, TimeSpan.Zero, MaxPerWindow, Window)
    {
    }
}
