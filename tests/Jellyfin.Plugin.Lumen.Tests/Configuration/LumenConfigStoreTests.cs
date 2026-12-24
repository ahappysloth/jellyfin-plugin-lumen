using Jellyfin.Plugin.Lumen.Configuration;
using Jellyfin.Plugin.Lumen.Home;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Lumen.Tests.Configuration;

public class LumenConfigStoreTests
{
    private readonly InMemoryPersistence _persistence = new();
    private readonly FakeLibraries _libraries = new();

    [Fact]
    public void Current_MigratesAndPersistsFreshConfigOnce()
    {
        var store = CreateStore();

        var first = store.Current;
        var second = store.Current;

        Assert.Equal(PluginConfiguration.CurrentSchemaVersion, first.SchemaVersion);
        Assert.NotEmpty(first.Sections);
        Assert.Equal(1, _persistence.SaveCount);
        Assert.Same(first, second);
    }

    [Fact]
    public void Save_RejectsInvalidConfig_WithoutPersisting()
    {
        var store = CreateStore();
        _ = store.Current;
        var invalid = new PluginConfiguration { AccentColor = "nope" };

        var result = store.Save(invalid);

        Assert.False(result.Success);
        Assert.NotEmpty(result.Errors);
        Assert.Equal(1, _persistence.SaveCount);
    }

    [Fact]
    public void Save_BumpsConfigVersion_AndStampsSchema()
    {
        var store = CreateStore();
        var before = store.Current.ConfigVersion;
        var incoming = new PluginConfiguration { SchemaVersion = 0, ConfigVersion = 999, AccentColor = "#112233" };

        var result = store.Save(incoming);

        Assert.True(result.Success);
        Assert.Equal(before + 1, _persistence.Stored.ConfigVersion);
        Assert.Equal(PluginConfiguration.CurrentSchemaVersion, _persistence.Stored.SchemaVersion);
        Assert.Equal("#112233", store.Current.AccentColor);
    }

    [Fact]
    public void Save_FromAPageThatMissedAChange_IsRefused_AndNothingIsWritten()
    {
        var store = CreateStore();
        var leftOpen = Page(store, "#445566");
        Assert.True(store.Save(Page(store, "#112233"), ifCurrent: true).Success);
        var saves = _persistence.SaveCount;

        var result = store.Save(leftOpen, ifCurrent: true);

        Assert.Equal((false, true), (result.Success, result.Stale));
        Assert.Equal([LumenConfigStore.StaleMessage], result.Errors);
        Assert.Equal(saves, _persistence.SaveCount);
        Assert.Equal("#112233", store.Current.AccentColor);
    }

    [Fact]
    public void Save_FromThePageThatLoadedTheSettingsAsTheyAre_GoesThrough_EachTimeItReloads()
    {
        var store = CreateStore();

        Assert.True(store.Save(Page(store, "#112233"), ifCurrent: true).Success);

        // The page reloads what it saved, and saves again.
        Assert.True(store.Save(Page(store, "#445566"), ifCurrent: true).Success);
        Assert.Equal("#445566", store.Current.AccentColor);
    }

    [Fact]
    public void Save_ThatDoesNotSayWhichSettingsItWasMadeFrom_IsRefused_EvenBeforeAnySaveHasBeenCounted()
    {
        // A page from before the count existed, still open after the update: stored settings that have never been
        // counted read as 1, never as the 0 a missing value is.
        _persistence.Save(new PluginConfiguration { SchemaVersion = PluginConfiguration.CurrentSchemaVersion });
        var store = CreateStore();
        var saves = _persistence.SaveCount;

        var result = store.Save(new PluginConfiguration { AccentColor = "#445566" }, ifCurrent: true);

        Assert.True(result.Stale);
        Assert.Equal([LumenConfigStore.UnstatedMessage], result.Errors);
        Assert.Equal(saves, _persistence.SaveCount);
        Assert.Equal(1, store.Current.SettingsRevision);
        Assert.True(store.Save(Page(store), ifCurrent: true).Success);
    }

    [Fact]
    public void Save_FromAPageThatLoadedBeforeAMigration_IsRefused()
    {
        // Settings on an old schema, counted once already; the page loaded them as they were stored.
        _persistence.Save(new PluginConfiguration { SchemaVersion = 0, SettingsRevision = 4 });
        var page = new PluginConfiguration { SettingsRevision = 4, AccentColor = "#445566" };
        var store = CreateStore();

        Assert.True(store.Save(page, ifCurrent: true).Stale);
        Assert.Equal(5, store.Current.SettingsRevision);
    }

    [Fact]
    public void Save_IsNotRefused_ForValuesLumenWroteItself()
    {
        // Web Push's keys are made the first time they're asked for, and replaced on request: neither is a change to
        // anything the page holds.
        var store = CreateStore();
        var page = Page(store);
        var loadedAt = store.Current.ConfigVersion;
        store.GetPushSecrets();
        var keys = store.ResetPushSecrets();
        Assert.NotEqual(loadedAt, store.Current.ConfigVersion);

        Assert.True(store.Save(page, ifCurrent: true).Success);
        Assert.Equal(keys, store.GetPushSecrets());
    }

    [Fact]
    public void Save_FromAPageOpenedBeforeAReset_IsRefused()
    {
        var store = CreateStore();
        Assert.True(store.Save(Page(store), ifCurrent: true).Success);
        var page = Page(store);
        store.ResetToDefaults();

        Assert.True(store.Save(page, ifCurrent: true).Stale);

        // And one opened after it isn't, however many resets there have been.
        store.ResetToDefaults();
        Assert.True(store.Save(Page(store), ifCurrent: true).Success);
    }

    [Fact]
    public void Save_ThatIsInvalid_LeavesThePageAbleToSaveOnceItIsPutRight()
    {
        var store = CreateStore();
        var page = Page(store, "nope");
        var refused = store.Save(page, ifCurrent: true);
        Assert.Equal((false, false), (refused.Success, refused.Stale));

        page.AccentColor = "#112233";

        Assert.True(store.Save(page, ifCurrent: true).Success);
    }

    [Fact]
    public void Save_ThroughJellyfinsOwnEndpoint_IsNeverRefusedAsOld_ButCountsAsAChange()
    {
        // A backup being restored is older than what's stored, by design.
        var store = CreateStore();
        var page = Page(store);
        var loadedAt = page.SettingsRevision;
        var backup = new PluginConfiguration { SettingsRevision = 999, AccentColor = "#445566" };

        Assert.True(store.Save(backup).Success);

        Assert.Equal("#445566", store.Current.AccentColor);
        Assert.Equal(loadedAt + 1, store.Current.SettingsRevision);
        Assert.True(store.Save(page, ifCurrent: true).Stale);
    }

    [Fact]
    public void ResetToDefaults_ReseedsSections_AndBumpsVersion()
    {
        var store = CreateStore();
        var before = store.Current.ConfigVersion;
        store.Save(new PluginConfiguration { Sections = [] });

        store.ResetToDefaults();

        Assert.NotEmpty(store.Current.Sections);
        Assert.Equal(before + 2, store.Current.ConfigVersion);
    }

    [Fact]
    public void Save_WithoutAKey_KeepsTheStoredSeerrKey()
    {
        var store = CreateStore();
        Assert.True(store.Save(new PluginConfiguration { SeerrUrl = "http://seerr:5055", SeerrApiKey = "stored" }).Success);

        var fromAdminPage = new PluginConfiguration { SeerrUrl = "http://seerr:5055/", SeerrApiKey = "stored" }.WithoutSecrets();
        fromAdminPage.AccentColor = "#123456";
        Assert.True(store.Save(fromAdminPage).Success);

        Assert.Equal("stored", _persistence.Stored.SeerrApiKey);
        Assert.Equal("#123456", _persistence.Stored.AccentColor);
    }

    [Fact]
    public void Save_WithoutAKey_ForANewSeerrAddress_DropsTheStoredKey()
    {
        var store = CreateStore();
        Assert.True(store.Save(new PluginConfiguration { SeerrUrl = "http://seerr:5055", SeerrApiKey = "stored" }).Success);

        // Requests off, so a missing key isn't a validation error; the old key must not follow the new address.
        Assert.True(store.Save(new PluginConfiguration { SeerrUrl = "http://other:5055" }).Success);

        Assert.Null(_persistence.Stored.SeerrApiKey);
    }

    [Fact]
    public void SeerrKey_IsWriteOnlyInJson_ButStillPersisted()
    {
        var config = new PluginConfiguration { SeerrApiKey = "stored" };

        var json = System.Text.Json.JsonSerializer.Serialize(config);
        Assert.DoesNotContain("stored", json, StringComparison.Ordinal);

        var posted = System.Text.Json.JsonSerializer.Deserialize<PluginConfiguration>("{\"SeerrApiKey\":\"typed\"}")!;
        Assert.Equal("typed", posted.SeerrApiKey);

        var xml = new System.Xml.Serialization.XmlSerializer(typeof(PluginConfiguration));
        using var writer = new StringWriter();
        xml.Serialize(writer, config);
        Assert.Contains("<SeerrApiKey>stored</SeerrApiKey>", writer.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Save_StoresTheOptimizersLibrariesOneWay_EachOnce_WithoutWhatIsNoId()
    {
        // The admin page shows a library on by the id as stored, so no way of writing one is stored but the page's.
        var store = CreateStore();
        var movies = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var shows = Guid.Parse("0a0a0a0a-2222-3333-4444-555555555555");

        Assert.True(store.Save(new PluginConfiguration { OptimizeLibraries = [$" {movies:D} ", movies.ToString("B").ToUpperInvariant(), "junk", string.Empty, shows.ToString("N")] }).Success);

        Assert.Equal([shows.ToString("N"), movies.ToString("N")], _persistence.Stored.OptimizeLibraries);
    }

    [Fact]
    public void Save_NormalizesTheQuickConnectAddress_AndStoresBlankAsNotSet()
    {
        var store = CreateStore();
        Assert.True(store.Save(new PluginConfiguration { QuickConnectAddress = "  https://jf.example.com  " }).Success);
        Assert.Equal("https://jf.example.com", _persistence.Stored.QuickConnectAddress);

        // Copied from the address bar: stored without jellyfin-web's /web/, which the QR code adds itself.
        Assert.True(store.Save(new PluginConfiguration { QuickConnectAddress = "https://jf.example.com/base/web/" }).Success);
        Assert.Equal("https://jf.example.com/base", _persistence.Stored.QuickConnectAddress);
        Assert.True(store.Save(new PluginConfiguration { QuickConnectAddress = "   " }).Success);
        Assert.Null(_persistence.Stored.QuickConnectAddress);
    }

    [Fact]
    public void Save_WithoutATraktKey_KeepsTheStoredOne_AndTheClearFlagRemovesIt()
    {
        var store = CreateStore();
        Assert.True(store.Save(new PluginConfiguration { TraktClientId = "  0123456789abcdef  " }).Success);
        Assert.Equal("0123456789abcdef", _persistence.Stored.TraktClientId);

        var fromAdminPage = _persistence.Stored.WithoutSecrets();
        Assert.True(fromAdminPage.TraktClientIdSet);
        Assert.Null(fromAdminPage.TraktClientId);
        Assert.True(store.Save(fromAdminPage).Success);
        Assert.Equal("0123456789abcdef", _persistence.Stored.TraktClientId);

        var clearing = _persistence.Stored.WithoutSecrets();
        clearing.ClearTraktClientId = true;
        Assert.True(store.Save(clearing).Success);
        Assert.Null(_persistence.Stored.TraktClientId);
        Assert.False(_persistence.Stored.ClearTraktClientId);
    }

    [Fact]
    public void Save_WithANewTraktKey_ReplacesTheStoredOne()
    {
        var store = CreateStore();
        Assert.True(store.Save(new PluginConfiguration { TraktClientId = "0123456789abcdef" }).Success);

        Assert.True(store.Save(new PluginConfiguration { TraktClientId = "fedcba9876543210" }).Success);

        Assert.Equal("fedcba9876543210", _persistence.Stored.TraktClientId);
    }

    [Fact]
    public void TraktKey_IsWriteOnlyInJson_ButStillPersisted()
    {
        var config = new PluginConfiguration { TraktClientId = "trakt-secret-key", SeerrApiKey = "seerr-secret-key" };

        // Jellyfin's own GET /Plugins/{id}/Configuration serializes the stored object itself; the admin page gets a copy.
        foreach (var sent in new[] { config, config.WithoutSecrets() })
        {
            var json = System.Text.Json.JsonSerializer.Serialize(sent);
            Assert.DoesNotContain("trakt-secret-key", json, StringComparison.Ordinal);
            Assert.DoesNotContain("seerr-secret-key", json, StringComparison.Ordinal);
        }

        Assert.Contains("\"TraktClientIdSet\":true", System.Text.Json.JsonSerializer.Serialize(config.WithoutSecrets()), StringComparison.Ordinal);
        Assert.Equal("trakt-secret-key", config.TraktClientId);

        var posted = System.Text.Json.JsonSerializer.Deserialize<PluginConfiguration>("{\"TraktClientId\":\"typed\",\"ClearTraktClientId\":true}")!;
        Assert.Equal("typed", posted.TraktClientId);
        Assert.True(posted.ClearTraktClientId);

        var xml = new System.Xml.Serialization.XmlSerializer(typeof(PluginConfiguration));
        using var writer = new StringWriter();
        xml.Serialize(writer, config);
        Assert.Contains("<TraktClientId>trakt-secret-key</TraktClientId>", writer.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("TraktClientIdSet", writer.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("ClearTraktClientId", writer.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void PushSecrets_AreMadeOnce_AndSaved()
    {
        var store = CreateStore();
        var before = store.Current.ConfigVersion;

        var first = store.GetPushSecrets();
        var second = store.GetPushSecrets();

        Assert.Equal(first, second);
        Assert.True(Jellyfin.Plugin.Lumen.Push.VapidKeys.IsValid(first.Keys.PublicKey, first.Keys.PrivateKey));
        Assert.True(first.WebhookSecret.Length >= 32);
        Assert.Equal(first.Keys.PrivateKey, _persistence.Stored.VapidPrivateKey);
        Assert.Equal(before + 1, store.Current.ConfigVersion);
        Assert.Equal(first, CreateStore().GetPushSecrets()); // and after a restart
    }

    [Fact]
    public void PushSecrets_SurviveSaves_AndAResetToDefaults()
    {
        var store = CreateStore();
        Assert.True(store.Save(new PluginConfiguration()).Success);
        var secrets = store.GetPushSecrets();

        // The admin page's copy never has them, and a script may post anything.
        Assert.True(store.Save(_persistence.Stored.WithoutSecrets()).Success);
        Assert.True(store.Save(new PluginConfiguration { VapidPublicKey = "x", VapidPrivateKey = "y", PushWebhookSecret = "z" }).Success);
        store.ResetToDefaults();

        Assert.Equal(secrets, store.GetPushSecrets());
    }

    [Fact]
    public void ResetPushSecrets_ReplacesThem()
    {
        var store = CreateStore();
        var before = store.GetPushSecrets();

        var after = store.ResetPushSecrets();

        Assert.NotEqual(before.Keys, after.Keys);
        Assert.NotEqual(before.WebhookSecret, after.WebhookSecret);
        Assert.Equal(after, store.GetPushSecrets());
    }

    [Fact]
    public void PushSecrets_MadeUnusableByHand_AreReplaced()
    {
        var store = CreateStore();
        store.GetPushSecrets();
        _persistence.Stored.VapidPublicKey = "not a key";

        var secrets = store.GetPushSecrets();

        Assert.True(Jellyfin.Plugin.Lumen.Push.VapidKeys.IsValid(secrets.Keys.PublicKey, secrets.Keys.PrivateKey));
    }

    [Fact]
    public void PushSecrets_AreNeverInJson_ButPersisted()
    {
        var store = CreateStore();
        var secrets = store.GetPushSecrets();
        var config = _persistence.Stored;

        // Jellyfin's own GET /Plugins/{id}/Configuration serializes the stored object itself; the admin page gets a copy.
        foreach (var sent in new[] { config, config.WithoutSecrets() })
        {
            var json = System.Text.Json.JsonSerializer.Serialize(sent);
            Assert.DoesNotContain(secrets.Keys.PrivateKey, json, StringComparison.Ordinal);
            Assert.DoesNotContain(secrets.Keys.PublicKey, json, StringComparison.Ordinal);
            Assert.DoesNotContain(secrets.WebhookSecret, json, StringComparison.Ordinal);
            Assert.DoesNotContain("Vapid", json, StringComparison.Ordinal);
        }

        Assert.Null(config.WithoutSecrets().VapidPrivateKey);
        Assert.DoesNotContain(secrets.Keys.PrivateKey, secrets.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secrets.WebhookSecret, secrets.ToString(), StringComparison.Ordinal);

        var posted = System.Text.Json.JsonSerializer.Deserialize<PluginConfiguration>("{\"VapidPrivateKey\":\"typed\",\"PushWebhookSecret\":\"typed\"}")!;
        Assert.Null(posted.VapidPrivateKey);
        Assert.Null(posted.PushWebhookSecret);

        var xml = new System.Xml.Serialization.XmlSerializer(typeof(PluginConfiguration));
        using var writer = new StringWriter();
        xml.Serialize(writer, config);
        Assert.Contains("<VapidPrivateKey>" + secrets.Keys.PrivateKey + "</VapidPrivateKey>", writer.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void WithoutSecrets_KeepsTheRevision_SoThePageCanSendItBack() =>
        Assert.Equal(7, new PluginConfiguration { SettingsRevision = 7 }.WithoutSecrets().SettingsRevision);

    /// <summary>What a page that loads the settings now sends back when it saves, with one setting changed.</summary>
    private static PluginConfiguration Page(LumenConfigStore store, string accent = "#112233") =>
        new() { SettingsRevision = store.Current.SettingsRevision, AccentColor = accent };

    private LumenConfigStore CreateStore() => new(
        new LumenConfigReader(_persistence, _libraries, NullLogger<LumenConfigReader>.Instance),
        new ConfigValidator(new[] { SectionTypes.ContinueWatching, SectionTypes.NextUp, SectionTypes.RecentlyAdded, SectionTypes.BecauseYouWatched, SectionTypes.NewForYou, SectionTypes.Genre }
            .Select(t => (IHomeSectionProvider)new FakeSectionProvider(
                t,
                new SectionParameter("libraryId", "Library", SectionParameterKind.Library),
                new SectionParameter("maxRows", "Rows", SectionParameterKind.Integer),
                new SectionParameter("days", "Days", SectionParameterKind.Integer),
                new SectionParameter("genreCount", "Genres", SectionParameterKind.Integer)))));

    private sealed class InMemoryPersistence : IPluginConfigPersistence
    {
        public PluginConfiguration Stored { get; private set; } = new();

        public int SaveCount { get; private set; }

        public PluginConfiguration Load() => Stored;

        public void Save(PluginConfiguration configuration)
        {
            Stored = configuration;
            SaveCount++;
        }
    }

    private sealed class FakeLibraries : ILibraryCatalog
    {
        public IReadOnlyList<LibraryInfo> GetLibraries() => [new(Guid.NewGuid(), "Movies", "movies")];
    }
}
