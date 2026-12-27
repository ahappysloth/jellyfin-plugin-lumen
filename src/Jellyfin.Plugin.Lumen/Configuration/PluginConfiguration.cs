using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using System.Xml.Serialization;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.Lumen.Configuration;

/// <summary>Where the home hero banner takes its items from.</summary>
public enum HeroSource
{
    RecentlyAdded,
    TopRatedUnplayed,
    Collection,
}

/// <summary>Lumen settings, persisted by Jellyfin as XML.</summary>
public class PluginConfiguration : BasePluginConfiguration
{
    public const int CurrentSchemaVersion = 2;

    /// <summary>The accent every release before 0.2.2 shipped as its default.</summary>
    public const string LegacyDefaultAccent = "#e12d39";

    /// <summary>The default accent: the red of the J's front ribbon.</summary>
    public const string DefaultAccent = "#e30b17";

    /// <summary>Gets or sets the stored schema version; 0 means "never migrated".</summary>
    public int SchemaVersion { get; set; }

    /// <summary>Gets or sets a counter bumped on every save; used as a cache key.</summary>
    public int ConfigVersion { get; set; }

    /// <summary>
    /// Gets or sets a counter that goes up when the settings are saved, reset or migrated, and not when Lumen writes
    /// values of its own (Web Push's keys). The admin page sends back the one it loaded, and its save is refused when
    /// the settings have changed since: a page left open can't put its old values over newer ones. Read settings
    /// always have one of 1 or more (see LumenConfigReader), so 0 is a save that didn't say.
    /// </summary>
    public int SettingsRevision { get; set; }

    public bool Enabled { get; set; } = true;

    public bool HomeTakeover { get; set; } = true;

    public bool DetailsTakeover { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether Lumen replaces the Movies and Shows library pages, Favorites, Search and the settings menu.</summary>
    public bool LibraryTakeover { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether Lumen restyles jellyfin-web's sign-in, settings and admin pages.</summary>
    public bool StyleStockPages { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether Lumen replaces jellyfin-web's video player controls.</summary>
    public bool StyleVideoPlayer { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether jellyfin-web's built files are served precompressed, those whose content hash
    /// checks out cached for a week (see Injection/WebStaticFiles). Independent of <see cref="Enabled"/>: it changes no page,
    /// only how fast Jellyfin's web client loads, for every app that loads it.
    /// </summary>
    public bool OptimizeWebClientFiles { get; set; } = true;

    public string AccentColor { get; set; } = DefaultAccent;

    /// <summary>
    /// Gets or sets a value indicating whether the web client, added to a phone's home screen, takes the server's name rather
    /// than "Lumen" (see Injection/AppIdentity). Off by default: a config saved before it existed reads as off.
    /// </summary>
    public bool AppNameFromServer { get; set; }

    /// <summary>
    /// Gets or sets the address phones reach the server at, for the QR code Lumen's Quick Connect sign-in screen shows
    /// (an http(s) URL, with the server's base path if it has one; empty or null: the address the signing-in device itself
    /// uses). For TVs that reach the server by a LAN address phones can't use, or aren't signed in at. Not a secret: it's
    /// put in every page, the sign-in page included (see Injection/HtmlInjector).
    /// </summary>
    public string? QuickConnectAddress { get; set; }

    public bool SeedTrackDefaults { get; set; }

    public string DefaultAudio { get; set; } = "eng";

    public string DefaultSubtitles { get; set; } = "off";

    public bool RememberAudio { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether the library optimizer may re-encode files. Off, nothing is re-encoded
    /// or replaced: its preview (what optimizing would save, read from Jellyfin's database) still works, and so do
    /// undoing or cleaning up after what it did while it was on.
    /// </summary>
    public bool OptimizeEnabled { get; set; }

    /// <summary>Gets or sets the codec video is optimized to: <c>hevc</c> or <c>h264</c>.</summary>
    public string OptimizeCodec { get; set; } = "hevc";

    /// <summary>Gets or sets how video is encoded: <c>auto</c>, <c>hardware</c> or <c>software</c>.</summary>
    public string OptimizeEncoder { get; set; } = "auto";

    /// <summary>Gets or sets how much of the picture is kept: <c>standard</c>, <c>higher</c> or <c>highest</c>, each
    /// with bigger files than the one before.</summary>
    public string OptimizeQuality { get; set; } = "standard";

    /// <summary>
    /// Gets or sets the least 1080p video must run at, in Mbps, for the optimizer to pick the file; 0 for no least.
    /// 720p and smaller go by half of it. A configuration saved before there was one gets the default.
    /// </summary>
    public int OptimizeHdMbps { get; set; } = 8;

    /// <summary>Gets or sets the same for 4K video.</summary>
    public int OptimizeUhdMbps { get; set; } = 16;

    /// <summary>
    /// Gets or sets how many days a replaced original is kept before it's deleted; 0 (the default) keeps it until an
    /// admin deletes it.
    /// </summary>
    public int OptimizeOriginalsDays { get; set; }

    /// <summary>
    /// Gets or sets where optimized files go: <c>library</c> (in the original's place, the original moved aside) or
    /// <c>folder</c> (under <see cref="OptimizeFolder"/>, the library left alone).
    /// </summary>
    public string OptimizeLocation { get; set; } = "library";

    /// <summary>Gets or sets the folder optimized files go in when <see cref="OptimizeLocation"/> is <c>folder</c>.</summary>
    public string? OptimizeFolder { get; set; }

    /// <summary>
    /// Gets or sets the libraries the optimizer may optimize files in, by id. None (the default) is none: a library
    /// is only ever worked in once an admin chose it, so one added later isn't taken up by itself.
    /// </summary>
    public List<string> OptimizeLibraries { get; set; } = [];

    public HeroSource HeroSource { get; set; } = HeroSource.RecentlyAdded;

    public Guid? HeroCollectionId { get; set; }

    public int HeroCount { get; set; } = 5;

    public int HeroIntervalSeconds { get; set; } = 8;

    public bool TrailerPreview { get; set; } = true;

    public int TrailerDelaySeconds { get; set; } = 4;

    /// <summary>
    /// Gets or sets a value indicating whether a hero slide whose trailer preview is playing stays up until the trailer ends,
    /// rather than moving on after <see cref="HeroIntervalSeconds"/> and cutting it off. Off by default: a config saved
    /// before it existed has no element for it and reads as off, so no migration is needed.
    /// </summary>
    public bool HeroWaitForTrailer { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether a title without a local trailer previews its trailer online instead
    /// ("Use online trailers"): from IMDb (Home/ImdbTrailers), else from YouTube (Home/YouTubeTrailers). The browser then
    /// loads the video from IMDb's or YouTube's servers, so it's the admin's choice. Off by default, and a config saved
    /// before it existed reads as off. Named for its first form, YouTube alone (0.5.1), and kept so: a server that had
    /// it on keeps online trailers on, IMDb's included, with no migration.
    /// </summary>
    public bool YouTubeTrailers { get; set; }

    [SuppressMessage("Usage", "CA2227:Collection properties should be read only", Justification = "XML serialization requires a setter.")]
    [SuppressMessage("Design", "CA1002:Do not expose generic lists", Justification = "XML serialization requires a concrete List.")]
    public List<SectionDefinition> Sections { get; set; } = [];

    /// <summary>Gets or sets a value indicating whether catalog browsing and requests via Seerr are on.</summary>
    public bool RequestsEnabled { get; set; }

    /// <summary>Gets or sets Seerr's base URL, e.g. <c>http://seerr:5055</c>.</summary>
    public string? SeerrUrl { get; set; }

    /// <summary>
    /// Gets or sets Seerr's admin API key. Persisted in the plugin's XML config, but never serialized to JSON: Jellyfin's
    /// own <c>GET /Plugins/{id}/Configuration</c> returns this object, and the key must not be readable through it.
    /// The admin page writes it through <see cref="SeerrApiKeyInput"/>; a save with an empty key keeps the stored one
    /// for the same Seerr address (see LumenConfigStore).
    /// </summary>
    [JsonIgnore]
    public string? SeerrApiKey { get; set; }

    /// <summary>
    /// Gets or sets the key in JSON, write-only: reading always gives null, writing sets <see cref="SeerrApiKey"/>. This
    /// is what the admin page's <c>SeerrApiKey</c> field binds to.
    /// </summary>
    [XmlIgnore]
    [JsonPropertyName("SeerrApiKey")]
    [SuppressMessage("Design", "CA1044:Properties should not be write only", Justification = "Reads as null on purpose.")]
    public string? SeerrApiKeyInput
    {
        get => null;
        set => SeerrApiKey = value;
    }

    /// <summary>Gets or sets the TMDB image cache cap, in megabytes.</summary>
    public int ImageCacheMb { get; set; } = 500;

    /// <summary>
    /// Gets or sets a value indicating whether a Seerr API key is stored. Only meaningful on a <see cref="WithoutSecrets"/>
    /// copy, where it replaces the key itself; never persisted, and ignored on save.
    /// </summary>
    [XmlIgnore]
    public bool SeerrApiKeySet { get; set; }

    /// <summary>
    /// Gets or sets the Trakt API key (an app's client id) for the Top 10 rows. A secret like <see cref="SeerrApiKey"/>:
    /// persisted in the XML config, never serialized to JSON. The admin page writes it through
    /// <see cref="TraktClientIdInput"/>; a save with an empty key keeps the stored one unless
    /// <see cref="ClearTraktClientId"/> is set (see LumenConfigStore).
    /// </summary>
    [JsonIgnore]
    public string? TraktClientId { get; set; }

    /// <summary>Gets or sets the Trakt key in JSON, write-only like <see cref="SeerrApiKeyInput"/>.</summary>
    [XmlIgnore]
    [JsonPropertyName("TraktClientId")]
    [SuppressMessage("Design", "CA1044:Properties should not be write only", Justification = "Reads as null on purpose.")]
    public string? TraktClientIdInput
    {
        get => null;
        set => TraktClientId = value;
    }

    /// <summary>
    /// Gets or sets a value indicating whether a Trakt key is stored. Only meaningful on a <see cref="WithoutSecrets"/>
    /// copy; never persisted, and ignored on save.
    /// </summary>
    [XmlIgnore]
    public bool TraktClientIdSet { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether a save removes the stored Trakt key (an empty key otherwise keeps it). Never
    /// persisted: the store acts on it and resets it.
    /// </summary>
    [XmlIgnore]
    public bool ClearTraktClientId { get; set; }

    /// <summary>
    /// Gets or sets Web Push's public key (base64url; see Push/VapidKeys): browsers subscribe to notifications with it.
    /// Lumen makes the pair itself, once (LumenConfigStore.GetPushSecrets), so neither half is ever read from or written
    /// to JSON: a save from the admin page, or through Jellyfin's own plugin-configuration endpoint, keeps the stored pair.
    /// </summary>
    [JsonIgnore]
    public string? VapidPublicKey { get; set; }

    /// <summary>
    /// Gets or sets Web Push's private key (base64url). A secret like <see cref="SeerrApiKey"/>: persisted in the XML
    /// config, never serialized to JSON, never sent to any client.
    /// </summary>
    [JsonIgnore]
    public string? VapidPrivateKey { get; set; }

    /// <summary>
    /// Gets or sets the secret Seerr's webhook sends so Lumen notifies at once (Api/PushController). Made with the key
    /// pair, never serialized to JSON; only the admin page's push status shows it.
    /// </summary>
    [JsonIgnore]
    public string? PushWebhookSecret { get; set; }

    /// <summary>
    /// A copy that is safe to send to the admin page: everything except the Seerr API key, the Trakt key and Web Push's
    /// keys.
    /// </summary>
    public PluginConfiguration WithoutSecrets()
    {
        var copy = (PluginConfiguration)MemberwiseClone();
        copy.VapidPublicKey = null;
        copy.VapidPrivateKey = null;
        copy.PushWebhookSecret = null;
        copy.SeerrApiKeySet = !string.IsNullOrEmpty(SeerrApiKey);
        copy.SeerrApiKey = null;
        copy.TraktClientIdSet = !string.IsNullOrEmpty(TraktClientId);
        copy.TraktClientId = null;
        copy.ClearTraktClientId = false;
        return copy;
    }
}
