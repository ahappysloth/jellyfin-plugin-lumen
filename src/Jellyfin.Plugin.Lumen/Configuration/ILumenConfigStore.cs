namespace Jellyfin.Plugin.Lumen.Configuration;

/// <summary>
/// Reads the (migrated) configuration. Services that only read it depend on this rather than
/// <see cref="ILumenConfigStore"/>, which also needs the section providers to validate saves; that keeps providers that
/// read the configuration (through the Seerr user map) out of a dependency cycle.
/// </summary>
public interface ILumenConfigReader
{
    PluginConfiguration Current { get; }
}

/// <summary>Reads (migrated) configuration and saves validated configuration.</summary>
public interface ILumenConfigStore : ILumenConfigReader
{
    /// <summary>Validates and saves a configuration.</summary>
    /// <param name="configuration">What to save.</param>
    /// <param name="ifCurrent">
    /// Whether to refuse a configuration that wasn't made from the settings as they are now: one whose
    /// <see cref="PluginConfiguration.SettingsRevision"/> isn't the stored one. The admin page saves this way; a
    /// backup being restored through Jellyfin's own endpoint doesn't.
    /// </param>
    ConfigSaveResult Save(PluginConfiguration configuration, bool ifCurrent = false);

    void ResetToDefaults();

    /// <summary>
    /// Web Push's key pair and the webhook secret, made and saved the first time they're asked for. Never changed by
    /// <see cref="Save"/> or <see cref="ResetToDefaults"/>: every browser's subscription is tied to the public key.
    /// </summary>
    PushSecrets GetPushSecrets();

    /// <summary>
    /// Replaces Web Push's key pair and the webhook secret. Every subscription made with the old public key stops
    /// working, so the caller drops them all.
    /// </summary>
    PushSecrets ResetPushSecrets();
}

/// <summary>Raw load/save of the plugin's XML configuration.</summary>
public interface IPluginConfigPersistence
{
    PluginConfiguration Load();

    void Save(PluginConfiguration configuration);
}

/// <summary>Lists the server's libraries for default-section seeding.</summary>
public interface ILibraryCatalog
{
    IReadOnlyList<LibraryInfo> GetLibraries();
}

/// <summary>Result of a configuration save.</summary>
/// <param name="Success">Whether it was saved.</param>
/// <param name="Errors">Why not, in the admin page's words.</param>
/// <param name="Stale">Whether it was refused for being made from settings that have changed since.</param>
public sealed record ConfigSaveResult(bool Success, IReadOnlyList<string> Errors, bool Stale = false);

/// <summary>What Web Push needs that no client may read: see <see cref="ILumenConfigStore.GetPushSecrets"/>.</summary>
public sealed record PushSecrets(Jellyfin.Plugin.Lumen.Push.VapidKeys Keys, string WebhookSecret)
{
    /// <summary>Never prints the secret (the keys redact their own private half).</summary>
    public override string ToString() => "PushSecrets { Keys = " + Keys + ", WebhookSecret = *** }";
}
