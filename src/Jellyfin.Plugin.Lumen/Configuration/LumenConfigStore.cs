using System.Buffers.Text;
using System.Security.Cryptography;
using Jellyfin.Plugin.Lumen.Optimize;
using Jellyfin.Plugin.Lumen.Push;

namespace Jellyfin.Plugin.Lumen.Configuration;

/// <summary>
/// Default <see cref="ILumenConfigStore"/>: migrates on read (via <see cref="LumenConfigReader"/>), validates on save,
/// bumps ConfigVersion. Every save goes through here, including Jellyfin's own plugin-configuration endpoint (see
/// <see cref="LumenPlugin.UpdateConfiguration"/>).
/// </summary>
public sealed class LumenConfigStore : ILumenConfigStore
{
    /// <summary>What a save from a page that doesn't say which settings it was made from is answered with.</summary>
    public const string UnstatedMessage = "This page is from before Lumen was updated. Reload it to see the settings as they are, then make your change again.";

    /// <summary>What a save from a page that has missed a change is answered with.</summary>
    public const string StaleMessage = "Lumen's settings were changed somewhere else after this page loaded (another tab, or another admin). Reload the page to see them, then make your change again.";

    /// <summary>One write at a time: a save that started before Web Push's keys were made must not write over them.</summary>
    private readonly Lock _writes = new();
    private readonly LumenConfigReader _reader;
    private readonly ConfigValidator _validator;

    public LumenConfigStore(LumenConfigReader reader, ConfigValidator validator)
    {
        _reader = reader;
        _validator = validator;
    }

    public PluginConfiguration Current => _reader.Current;

    public ConfigSaveResult Save(PluginConfiguration configuration, bool ifCurrent = false)
    {
        lock (_writes)
        {
            return SaveLocked(configuration, ifCurrent);
        }
    }

    public void ResetToDefaults()
    {
        lock (_writes)
        {
            var fresh = new PluginConfiguration();
            ConfigMigrator.Migrate(fresh, _reader.GetLibraries());

            // Settings go back to their defaults; the browsers that subscribed to notifications keep working.
            var stored = Current;
            KeepPushSecrets(fresh, stored);

            // A reset is a change like any other: the count goes on, so a page from before it can't save over it.
            fresh.SettingsRevision = stored.SettingsRevision + 1;
            _reader.Write(fresh);
        }
    }

    public PushSecrets GetPushSecrets()
    {
        lock (_writes)
        {
            var config = Current;
            return VapidKeys.IsValid(config.VapidPublicKey, config.VapidPrivateKey) && !string.IsNullOrEmpty(config.PushWebhookSecret)
                ? new PushSecrets(new VapidKeys(config.VapidPublicKey!, config.VapidPrivateKey!), config.PushWebhookSecret)
                : WritePushSecrets(config);
        }
    }

    public PushSecrets ResetPushSecrets()
    {
        lock (_writes)
        {
            return WritePushSecrets(Current);
        }
    }

    private static void KeepPushSecrets(PluginConfiguration configuration, PluginConfiguration stored)
    {
        configuration.VapidPublicKey = stored.VapidPublicKey;
        configuration.VapidPrivateKey = stored.VapidPrivateKey;
        configuration.PushWebhookSecret = stored.PushWebhookSecret;
    }

    private PushSecrets WritePushSecrets(PluginConfiguration config)
    {
        var secrets = new PushSecrets(VapidKeys.Generate(), Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(24)));
        config.VapidPublicKey = secrets.Keys.PublicKey;
        config.VapidPrivateKey = secrets.Keys.PrivateKey;
        config.PushWebhookSecret = secrets.WebhookSecret;
        _reader.Write(config);
        return secrets;
    }

    private ConfigSaveResult SaveLocked(PluginConfiguration configuration, bool ifCurrent)
    {
        // Checked under the lock every write takes, so of two pages saving at once from the same settings, one wins
        // and the other is told.
        var stored = Current;
        if (ifCurrent && configuration.SettingsRevision != stored.SettingsRevision)
        {
            return new ConfigSaveResult(false, [configuration.SettingsRevision == 0 ? UnstatedMessage : StaleMessage], true);
        }

        // The admin page never sees the Seerr key, so an empty key on save means "keep the stored one", but only for
        // the same Seerr: a new address needs its key typed again, so the stored key is never sent somewhere new.
        if (string.IsNullOrEmpty(configuration.SeerrApiKey)
            && ConfigValidator.SameSeerr(configuration.SeerrUrl, stored.SeerrUrl))
        {
            configuration.SeerrApiKey = stored.SeerrApiKey;
        }

        // The Trakt key works the same way, except that it isn't tied to an address, so the admin page clears it with an
        // explicit flag rather than by sending an empty key.
        configuration.TraktClientId = configuration.ClearTraktClientId
            ? null
            : string.IsNullOrWhiteSpace(configuration.TraktClientId) ? stored.TraktClientId : configuration.TraktClientId.Trim();
        configuration.ClearTraktClientId = false;
        configuration.QuickConnectAddress = ConfigValidator.NormalizeQuickConnectAddress(configuration.QuickConnectAddress);

        // Stored the one way the admin page reads them, so a library the optimizer works in is always one whose switch
        // shows on.
        configuration.OptimizeLibraries = OptimizeSettings.StoredLibraries(configuration.OptimizeLibraries);

        // Web Push's keys are Lumen's own to make: whatever a save carries, the stored ones stay.
        KeepPushSecrets(configuration, stored);

        var errors = _validator.Validate(configuration);
        if (errors.Count > 0)
        {
            return new ConfigSaveResult(false, errors);
        }

        configuration.SettingsRevision = stored.SettingsRevision + 1;
        _reader.Write(configuration);
        return new ConfigSaveResult(true, []);
    }
}
