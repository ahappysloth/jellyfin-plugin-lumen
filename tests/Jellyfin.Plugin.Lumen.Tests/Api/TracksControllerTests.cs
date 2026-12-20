using System.Reflection;
using System.Security.Claims;
using Jellyfin.Data.Events.Users;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Lumen.Api;
using Jellyfin.Plugin.Lumen.Configuration;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using Xunit;

namespace Jellyfin.Plugin.Lumen.Tests.Api;

public sealed class TracksControllerTests
{
    private readonly IUserManager _users = Substitute.For<IUserManager>();
    private readonly ILumenConfigReader _config = Substitute.For<ILumenConfigReader>();
    private readonly ILocalizationManager _languages = Substitute.For<ILocalizationManager>();
    private readonly PluginConfiguration _settings = new() { ConfigVersion = 3 };
    private readonly UserConfiguration _current = new() { SubtitleMode = SubtitlePlaybackMode.Smart, EnableNextEpisodeAutoPlay = false };
    private readonly Jellyfin.Database.Implementations.Entities.User _user = TestData.User();
    private readonly TracksController _controller;
    private readonly TrackDefaults _tracks;

    public TracksControllerTests()
    {
        _languages.GetCultures().Returns([new CultureDto("en", "English", "en", ["eng"]), new CultureDto("es", "Spanish", "es", ["spa"])]);
        _config.Current.Returns(_settings);
        _users.GetUsers().Returns([_user]);
        _user.EnableUserPreferenceAccess = true;
        _users.GetUserById(_user.Id).Returns(_user);
        _users.GetUserDto(_user).Returns(new UserDto { Configuration = _current });
        _tracks = new TrackDefaults(_users, _config);
        var identity = new ClaimsIdentity([new Claim(ClaimsPrincipalExtensions.UserIdClaim, _user.Id.ToString())]);
        _controller = new TracksController(_users, _languages, _config, _tracks)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) } },
        };
    }

    [Fact]
    public async Task SeedingIsOptInAndKeepsUnrelatedSettings()
    {
        var created = new UserCreatedEventArgs(_user);
        await _tracks.OnEvent(created);
        await _users.DidNotReceiveWithAnyArgs().UpdateConfigurationAsync(default, default!);
        _settings.SeedTrackDefaults = true;
        await _tracks.OnEvent(created);
        await _users.Received(1).UpdateConfigurationAsync(_user.Id, _current);
        Assert.Equal(new TrackChoices("eng", "off", true), _controller.Get().Value);
        Assert.False(_current.PlayDefaultAudioTrack);
        Assert.Equal(SubtitlePlaybackMode.None, _current.SubtitleMode);
        Assert.False(_current.RememberSubtitleSelections);
        Assert.False(_current.EnableNextEpisodeAutoPlay);
    }

    [Fact]
    public async Task IndependentChangesLeaveUnselectedAdvancedSettingsAlone()
    {
        Assert.Null(_controller.Get().Value!.Subtitles);
        Assert.IsType<NoContentResult>(await _controller.Save(new TrackChoices("spa", null, false)));
        Assert.Equal(SubtitlePlaybackMode.Smart, _current.SubtitleMode);
        Assert.True(_current.RememberSubtitleSelections);
        Assert.IsType<NoContentResult>(await _controller.Save(new TrackChoices(null, "eng", null)));
        Assert.Equal(SubtitlePlaybackMode.Always, _current.SubtitleMode);
        Assert.Equal(new TrackChoices("spa", "eng", false), _controller.Get().Value);
        Assert.IsType<NoContentResult>(await _controller.Save(new TrackChoices("default", "default", null)));
        Assert.True(_current.PlayDefaultAudioTrack);
        Assert.Equal(SubtitlePlaybackMode.Default, _current.SubtitleMode);
        Assert.Null(_current.SubtitleLanguagePreference);
    }

    [Fact]
    public async Task RejectsUnknownLanguagesAndMissingOrRestrictedAccounts()
    {
        Assert.NotNull(typeof(TracksController).GetCustomAttribute<AuthorizeAttribute>());
        Assert.IsType<BadRequestResult>(await _controller.Save(new TrackChoices("off", "eng", null)));
        Assert.IsType<BadRequestResult>(await _controller.Save(new TrackChoices("eng", "xyz", null)));
        _user.EnableUserPreferenceAccess = false;
        Assert.IsType<ForbidResult>(await _controller.Save(new TrackChoices("eng", "off", null)));
        _controller.HttpContext.User = new ClaimsPrincipal();
        Assert.IsType<UnauthorizedResult>(_controller.Get().Result);
        Assert.IsType<UnauthorizedResult>(await _controller.Save(new TrackChoices("eng", "off", null)));
        await _users.DidNotReceiveWithAnyArgs().UpdateConfigurationAsync(default, default!);
    }

    [Fact]
    public async Task BulkApplyNeedsAdminAndTheExactSavedTemplate()
    {
        Assert.Equal(Policies.RequiresElevation, typeof(TracksController).GetMethod(nameof(TracksController.Apply))!.GetCustomAttribute<AuthorizeAttribute>()!.Policy);
        Assert.IsType<ConflictResult>((await _controller.Apply(3, default)).Result);
        _settings.SeedTrackDefaults = true;
        _settings.DefaultAudio = "spa";
        Assert.IsType<ConflictResult>((await _controller.Apply(2, default)).Result);
        await _users.DidNotReceiveWithAnyArgs().UpdateConfigurationAsync(default, default!);
        Assert.Equal(1, (await _controller.Apply(3, default)).Value!.Updated);
        Assert.Equal("spa", _current.AudioLanguagePreference);
        _settings.DefaultAudio = "bad";
        Assert.Contains(new ConfigValidator([], _languages).Validate(_settings), e => e.Contains("audio", StringComparison.Ordinal));
    }
}
