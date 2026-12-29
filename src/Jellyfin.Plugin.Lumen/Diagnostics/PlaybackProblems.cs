using System.Globalization;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Lumen.Diagnostics;

/// <summary>
/// One failure on a device, as it reported it. The texts are codec, method and error names only: anything that could
/// hold an address, a path or a line break is left out (<see cref="PlaybackProblems.CleanFact"/>).
/// </summary>
public sealed record PlaybackFailure(
    string Kind,
    string? Code,
    int Position,
    bool AtStart,
    int Count,
    string? Method,
    string? Container,
    string? Video,
    string? Audio,
    string? Subtitles,
    string? Sent,
    string? Decoder,
    bool? CanConvert,
    bool? Claimed,
    string? Session = null);

/// <summary>
/// Something that happened around a problem: a step on the device (<see cref="PlaybackProblems.Steps"/>) or a stream the
/// server was told had started or stopped. All at the server's time.
/// </summary>
public sealed record PlaybackMoment(DateTimeOffset At, string What, string? Session = null, string? Method = null, bool OtherTitle = false);

/// <summary>A playback that ran into trouble: whose, of what, on which device, what failed and how it ended.</summary>
public sealed record PlaybackProblem(
    Guid Id,
    Guid UserId,
    string User,
    Guid ItemId,
    string Title,
    string Device,
    DateTimeOffset At,
    string Outcome,
    string? Now,
    IReadOnlyList<PlaybackFailure> Failures,
    string? Shown = null,
    IReadOnlyList<PlaybackMoment>? Timeline = null);

/// <summary>What a report may say, and how it reads in Jellyfin's log.</summary>
public static partial class PlaybackProblems
{
    internal const string UnknownWindow = "unknown";

    internal const int SessionLength = 8;

    /// <summary>How many steps before a failure its log line names.</summary>
    internal const int LoggedSteps = 4;

    /// <summary>The kinds of failure a device names (client/src/playback/diagnostics/report.ts, PlaybackDiagnostics.kt), in words.</summary>
    internal static readonly IReadOnlyDictionary<string, string> Kinds = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["decoder"] = "The device's decoder failed",
        ["unsupported"] = "The device couldn't open the stream",
        ["network"] = "The stream stopped downloading",
        ["stall"] = "Playback stopped moving, with no error reported",
        ["player"] = "The player reported an error",
        ["track"] = "The device has no decoder for a track",
        ["format"] = "The file couldn't be read",
        ["server"] = "Jellyfin couldn't prepare a stream",
    };

    /// <summary>How it ended, in words. The first two aren't the end: playback may have been closed before there was one.</summary>
    internal static readonly IReadOnlyDictionary<string, string> Outcomes = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["checking"] = "not known yet",
        ["retrying"] = "another stream was requested",
        ["recovered"] = "another stream played",
        ["resumed"] = "the same stream played on",
        ["notRetried"] = "no further stream started",
        ["gaveUp"] = "playback ended",
    };

    /// <summary>What a device says it did around the failure (client/src/playback/diagnostics/trail.ts), in words.</summary>
    internal static readonly IReadOnlyDictionary<string, string> Steps = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["play"] = "Play pressed",
        ["nextCard"] = "Play now pressed on the next-episode card",
        ["nextAuto"] = "next episode started by its countdown",
        ["next"] = "Next pressed",
        ["prompt"] = "asked whether they're still watching",
        ["asked"] = "stream requested",
        ["retried"] = "converted stream requested",
        ["started"] = "player started",
        ["opened"] = "player page opened",
        ["back"] = "Back pressed",
        ["left"] = "player page left",
        ["moved"] = "went to another page",
        ["stopped"] = "player stopped",
        ["canceled"] = "start canceled",
        ["problem"] = "playback failed",
        ["error"] = "error window shown",
    };

    /// <summary>
    /// The keys of the texts jellyfin-web shows under "Playback Error" (playbackmanager.js), and
    /// <see cref="UnknownWindow"/> for one Lumen doesn't know. The text itself is never sent.
    /// </summary>
    internal static readonly IReadOnlySet<string> ErrorWindows = new HashSet<string>(StringComparer.Ordinal)
    {
        "ErrorDefault",
        "ErrorPlayerNotFound",
        "PlaybackErrorNoCompatibleStream",
        "PlaybackErrorPlaceHolder",
        "PlaybackError.ASS_RENDER_ERROR",
        "PlaybackError.FATAL_HLS_ERROR",
        "PlaybackError.MEDIA_DECODE_ERROR",
        "PlaybackError.MEDIA_NOT_SUPPORTED",
        "PlaybackError.NETWORK_ERROR",
        "PlaybackError.NO_MEDIA_ERROR",
        "PlaybackError.NotAllowed",
        "PlaybackError.PLAYER_ERROR",
        "PlaybackError.RateLimitExceeded",
        "PlaybackError.SERVER_ERROR",
        UnknownWindow,
    };

    internal static bool IsFinal(string outcome) => outcome is not ("checking" or "retrying");

    /// <summary>
    /// A codec, container or stream description: short, made of the characters such names have, with no run as long as a
    /// token (hyphens count: an id may have them). No dots, which file and host names have, except in codec names.
    /// </summary>
    internal static string? CleanFact(string? value) =>
        value is not null && SafeText().IsMatch(value) && !DottedCodec().Replace(value, string.Empty).Contains('.', StringComparison.Ordinal) ? value : null;

    /// <summary>A device's name: as <see cref="CleanFact"/>, but the Android version at its end may have dots.</summary>
    internal static string? CleanDevice(string? value) =>
        value is not null && CleanFact(AndroidVersion().Replace(value, string.Empty)) is not null ? value : null;

    /// <summary>A decoder's name. Android's start with "OMX." or "c2."; the browsers don't name theirs.</summary>
    internal static string? CleanDecoder(string? value) => value is { Length: <= 80 } && DecoderName().IsMatch(value) ? value : null;

    /// <summary>An error's name: Media3's and the browsers' are capitals and underscores, or it's a MediaError's number.</summary>
    internal static string? CleanCode(string? value) => value is not null && ErrorCode().IsMatch(value) ? value : null;

    /// <summary>
    /// The start of a play session's id: enough to find a stream by, and not the id itself, which the server takes in
    /// requests. Null for anything that isn't one.
    /// </summary>
    internal static string? ShortSession(string? value) =>
        value is not null && SessionId().IsMatch(value) ? value[..SessionLength].ToLowerInvariant() : null;

    /// <summary>One line for the log. A title or name comes from metadata, so its line breaks and the like are dropped.</summary>
    internal static string Describe(PlaybackProblem problem)
    {
        var failure = problem.Failures[^1];
        var time = TimeSpan.FromSeconds(failure.Position);
        var position = time.TotalHours >= 1 ? string.Create(CultureInfo.InvariantCulture, $"{(int)time.TotalHours}:{time:mm\\:ss}") : time.ToString(@"m\:ss", CultureInfo.InvariantCulture);
        string?[] stream = [failure.Method, failure.Container, failure.Video, failure.Audio, failure.Decoder];
        var facts = string.Join(" / ", stream.Where(s => !string.IsNullOrEmpty(s)));
        return string.Concat(
            $"{OneLine(problem.Title)}, {OneLine(problem.User)}, {problem.Device}. ",
            Kinds[failure.Kind],
            failure.Code is null ? string.Empty : $" ({failure.Code})",
            $" at {position}",
            failure.AtStart ? " before the first frame" : string.Empty,
            problem.Shown is null ? string.Empty : problem.Shown == UnknownWindow ? ". Jellyfin showed an error Lumen doesn't know" : $". Jellyfin showed {problem.Shown}",
            facts.Length == 0 ? string.Empty : $". {facts}",
            failure.Session is null ? string.Empty : $". Session {failure.Session}",
            failure.Sent is null ? string.Empty : $". Server sent {failure.Sent}",
            Before(problem),
            $". Result: {Outcomes[problem.Outcome]}",
            problem.Now is null ? "." : $" ({problem.Now}).");
    }

    /// <summary>The device's last steps before the failure (the last one, as the rest of the line), each with how long before it.</summary>
    private static string Before(PlaybackProblem problem)
    {
        var device = (problem.Timeline ?? []).Where(m => Steps.ContainsKey(m.What)).ToList();
        var failed = device.FindLastIndex(m => m.What == "problem");
        return failed < 1
            ? string.Empty
            : ". Before it: " + string.Join(", ", device.Take(failed).TakeLast(LoggedSteps).Select(m => string.Create(CultureInfo.InvariantCulture, $"{Steps[m.What]} ({(device[failed].At - m.At).TotalSeconds:0.0} s)")));
    }

    private static string OneLine(string value) => string.Concat(value.Select(c => char.IsControl(c) || c is '\u2028' or '\u2029' ? ' ' : c));

    [GeneratedRegex(@"\A([A-Z][A-Z_]{2,59}|MediaError [0-9])\z")]
    private static partial Regex ErrorCode();

    [GeneratedRegex(@"\A[0-9A-Fa-f]{8}([0-9A-Fa-f]{24})?\z")]
    private static partial Regex SessionId();

    [GeneratedRegex(@"\A(?!.*[A-Za-z0-9_-]{25})[A-Za-z0-9 ,.+()_-]{1,80}\z")]
    private static partial Regex SafeText();

    [GeneratedRegex(@"(?<![\w.-])(H\.26[0-9]|(avc[13]|hvc1|hev1|dvh1|dvhe|av01|vp09|mp4a)(\.[0-9A-FHLM]{1,8}){1,6})(?![\w.-])")]
    private static partial Regex DottedCodec();

    [GeneratedRegex(@"(?<= on Android )[0-9]{1,2}(\.[0-9]{1,2}){0,2}\z")]
    private static partial Regex AndroidVersion();

    [GeneratedRegex(@"\A(OMX|c2)(?!.*[A-Za-z0-9_-]{25})(\.[A-Za-z0-9_-]+){1,6}\z")]
    private static partial Regex DecoderName();
}
