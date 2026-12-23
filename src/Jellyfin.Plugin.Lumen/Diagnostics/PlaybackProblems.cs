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
    bool? Claimed);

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
    IReadOnlyList<PlaybackFailure> Failures);

/// <summary>What a report may say, and how it reads in Jellyfin's log.</summary>
public static partial class PlaybackProblems
{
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
        ["notRetried"] = "no further stream was tried",
        ["gaveUp"] = "playback ended",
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
            facts.Length == 0 ? string.Empty : $". {facts}",
            failure.Sent is null ? string.Empty : $". Server sent {failure.Sent}",
            $". Result: {Outcomes[problem.Outcome]}",
            problem.Now is null ? "." : $" ({problem.Now}).");
    }

    private static string OneLine(string value) => string.Concat(value.Select(c => char.IsControl(c) || c is '\u2028' or '\u2029' ? ' ' : c));

    [GeneratedRegex(@"\A([A-Z][A-Z_]{2,59}|MediaError [0-9])\z")]
    private static partial Regex ErrorCode();

    [GeneratedRegex(@"\A(?!.*[A-Za-z0-9_-]{25})[A-Za-z0-9 ,.+()_-]{1,80}\z")]
    private static partial Regex SafeText();

    [GeneratedRegex(@"(?<![\w.-])(H\.26[0-9]|(avc[13]|hvc1|hev1|dvh1|dvhe|av01|vp09|mp4a)(\.[0-9A-FHLM]{1,8}){1,6})(?![\w.-])")]
    private static partial Regex DottedCodec();

    [GeneratedRegex(@"(?<= on Android )[0-9]{1,2}(\.[0-9]{1,2}){0,2}\z")]
    private static partial Regex AndroidVersion();

    [GeneratedRegex(@"\A(OMX|c2)(?!.*[A-Za-z0-9_-]{25})(\.[A-Za-z0-9_-]+){1,6}\z")]
    private static partial Regex DecoderName();
}
