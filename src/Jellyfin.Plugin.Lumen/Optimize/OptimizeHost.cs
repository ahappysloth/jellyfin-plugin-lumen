using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.Lumen.Optimize;

/// <summary>What the optimizer needs to know of, and tell, the Jellyfin it runs in.</summary>
public interface IOptimizeHost
{
    /// <summary>Gets Jellyfin's own FFmpeg; null when it has none.</summary>
    string? FfmpegPath { get; }

    /// <summary>Gets Jellyfin's own ffprobe; null when it has none.</summary>
    string? FfprobePath { get; }

    /// <summary>Gets Jellyfin's hardware acceleration setting, by name; null when it's off.</summary>
    string? HardwareAcceleration { get; }

    /// <summary>Gets Jellyfin's VA-API device, if one is set.</summary>
    string? VaapiDevice { get; }

    /// <summary>Gets Jellyfin's limit on encoding threads; 0 leaves it to FFmpeg.</summary>
    int Threads { get; }

    /// <summary>Whether Jellyfin's FFmpeg has an encoder.</summary>
    bool HasEncoder(string name);

    /// <summary>Every library's folders.</summary>
    IReadOnlyList<string> LibraryFolders();

    /// <summary>The folders of the libraries with these ids, as Jellyfin has them now.</summary>
    IReadOnlyList<string> LibraryFolders(IReadOnlySet<Guid> libraries);

    /// <summary>Where a title's file is; null when Jellyfin has no such title, or it has no file.</summary>
    string? PathOf(Guid itemId);

    /// <summary>How big Jellyfin has a file on record, a title's other versions and parts included; null when it has no
    /// such file, or no size for it.</summary>
    long? SizeOf(string path);

    /// <summary>Whether anyone is watching or listening to something right now.</summary>
    bool AnyonePlaying();

    /// <summary>Tells Jellyfin a file in a library was changed, so it reads it again.</summary>
    void FileChanged(string path);
}

/// <summary>The Jellyfin the plugin is loaded in.</summary>
public sealed class JellyfinOptimizeHost : IOptimizeHost
{
    private readonly IMediaEncoder _encoder;
    private readonly IServerConfigurationManager _configuration;
    private readonly ILibraryManager _libraries;
    private readonly ISessionManager _sessions;
    private readonly ILibraryMonitor _monitor;

    public JellyfinOptimizeHost(
        IMediaEncoder encoder,
        IServerConfigurationManager configuration,
        ILibraryManager libraries,
        ISessionManager sessions,
        ILibraryMonitor monitor)
    {
        _encoder = encoder;
        _configuration = configuration;
        _libraries = libraries;
        _sessions = sessions;
        _monitor = monitor;
    }

    public string? FfmpegPath => string.IsNullOrWhiteSpace(_encoder.EncoderPath) ? null : _encoder.EncoderPath;

    public string? FfprobePath => string.IsNullOrWhiteSpace(_encoder.ProbePath) ? null : _encoder.ProbePath;

    public string? HardwareAcceleration =>
        _configuration.GetEncodingOptions().HardwareAccelerationType is var type and not HardwareAccelerationType.none ? type.ToString() : null;

    public string? VaapiDevice => _configuration.GetEncodingOptions().VaapiDevice;

    // Jellyfin's "auto" and "max" both mean no limit of Lumen's own.
    public int Threads => Math.Max(0, _configuration.GetEncodingOptions().EncodingThreadCount);

    public bool HasEncoder(string name) => _encoder.SupportsEncoder(name);

    public IReadOnlyList<string> LibraryFolders() =>
        _libraries.GetVirtualFolders().SelectMany(f => f.Locations ?? []).Where(l => !string.IsNullOrWhiteSpace(l)).ToList();

    public IReadOnlyList<string> LibraryFolders(IReadOnlySet<Guid> libraries) =>
        _libraries.GetVirtualFolders()
            .Where(f => Guid.TryParse(f.ItemId, out var id) && libraries.Contains(id))
            .SelectMany(f => f.Locations ?? [])
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .ToList();

    public string? PathOf(Guid itemId) => _libraries.GetItemById(itemId)?.Path;

    public long? SizeOf(string path) => _libraries.FindByPath(path, isFolder: false)?.Size;

    public bool AnyonePlaying() => _sessions.Sessions.Any(s => s.NowPlayingItem is not null);

    public void FileChanged(string path) => _monitor.ReportFileSystemChanged(path);
}
