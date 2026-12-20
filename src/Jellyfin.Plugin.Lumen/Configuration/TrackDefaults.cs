using Jellyfin.Data.Events.Users;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Events;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Globalization;

namespace Jellyfin.Plugin.Lumen.Configuration;

/// <summary>Null leaves a setting alone, including advanced Jellyfin modes this picker doesn't express.</summary>
public sealed record TrackChoices(string? Audio, string? Subtitles, bool? RememberAudio);

/// <summary>Seed Jellyfin's own account settings once. No write on login or playback.</summary>
public sealed class TrackDefaults(IUserManager users, ILumenConfigReader config) : IEventConsumer<UserCreatedEventArgs>
{
    public static bool Valid(TrackChoices choices, ILocalizationManager languages)
    {
        bool Known(string value) => languages.GetCultures().Any(c => c.ThreeLetterISOLanguageName == value);
        return (choices.Audio is null or "default" || Known(choices.Audio))
            && (choices.Subtitles is null or "off" or "default" || Known(choices.Subtitles));
    }

    public static TrackChoices Read(UserConfiguration current)
    {
        var subtitles = current.SubtitleMode switch
        {
            SubtitlePlaybackMode.None => "off",
            SubtitlePlaybackMode.Always => current.SubtitleLanguagePreference,
            SubtitlePlaybackMode.Default => "default",
            _ => null,
        };
        return new TrackChoices(current.PlayDefaultAudioTrack ? "default" : current.AudioLanguagePreference, subtitles, current.RememberAudioSelections);
    }

    public static TrackChoices Template(PluginConfiguration settings) =>
        new(settings.DefaultAudio, settings.DefaultSubtitles, settings.RememberAudio);

    public async Task OnEvent(UserCreatedEventArgs eventArgs)
    {
        var settings = config.Current;
        if (settings.Enabled && settings.SeedTrackDefaults)
        {
            var user = eventArgs.Argument;
            await ApplyAsync(user, Template(settings)).ConfigureAwait(false);
        }
    }

    public async Task ApplyAsync(User user, TrackChoices choices)
    {
        // Get the complete current configuration. Jellyfin replaces the whole object, including unrelated preferences.
        var current = users.GetUserDto(user).Configuration ?? throw new InvalidOperationException("Missing user configuration.");
        if (choices.Audio is { } audio)
        {
            current.PlayDefaultAudioTrack = audio == "default";
            current.AudioLanguagePreference = current.PlayDefaultAudioTrack ? null : audio;
        }

        if (choices.RememberAudio is { } remember)
        {
            current.RememberAudioSelections = remember;
        }

        if (choices.Subtitles is { } subtitles)
        {
            // A stale track from a previous play must not override a new subtitle default.
            current.RememberSubtitleSelections = false;
            current.SubtitleMode = subtitles switch
            {
                "off" => SubtitlePlaybackMode.None,
                "default" => SubtitlePlaybackMode.Default,
                _ => SubtitlePlaybackMode.Always,
            };
            current.SubtitleLanguagePreference = current.SubtitleMode == SubtitlePlaybackMode.Always ? subtitles : null;
        }

        await users.UpdateConfigurationAsync(user.Id, current).ConfigureAwait(false);
    }
}
