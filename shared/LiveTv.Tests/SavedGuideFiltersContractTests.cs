using Moonfin.LiveTv;
using Xunit;
#if MOONFIN_EMBY_TESTS
using SettingsReadError = MediaBrowser.Common.Extensions.ServiceUnavailableException;
using Emby.Plugins.Moonfin.Models;
using Emby.Plugins.Moonfin.Services;
namespace Emby.Plugins.Moonfin.Tests;
#else
using SettingsReadError = Moonfin.Server.Services.UnreadableSettingsException;
using Moonfin.Server.Models;
using Moonfin.Server.Services;
namespace Moonfin.Server.Tests;
#endif

// One contract, compiled against Jellyfin and Emby's independent settings services.
public sealed class SavedGuideFiltersContractTests : IDisposable
{
    private readonly string _path = Directory.CreateTempSubdirectory("guide-pins-").FullName;
    private readonly MoonfinSettingsService _service;
    private readonly Guid _user = Guid.NewGuid();
    public SavedGuideFiltersContractTests()
    {
#if MOONFIN_EMBY_TESTS
        _service = new MoonfinSettingsService(AdminDefaultsMergeTests.NoOpLogger.Create(), _path);
#else
        _service = new MoonfinSettingsService(new NoOpLogger<MoonfinSettingsService>(), _path);
#endif
    }
    public void Dispose() => Directory.Delete(_path, true);
    private Task<MoonfinUserSettings?> Read() => _service.GetUserSettingsAsync(_user);
    private Task<List<string>?> Edit(string profile, string action, string? pin = null, params string[] filters) =>
        _service.SaveProfileAsync(_user, profile, new MoonfinSettingsProfile(), notifySettingsChanged: false,
            savedFilterChange: new LiveTvSavedFilterChange { Action = action, Filter = pin,
                Filters = action == "initializeIfAbsent" ? new List<string>(filters) : null });
    private static PluginConfiguration Defaults(params string[] pins) => new() {
        DefaultUserSettings = new MoonfinSettingsProfile { LiveTvSavedFilters = new List<string>(pins) } };

    private static LiveTvSavedFilterChange Change(string action, string pin) => new() { Action = action, Filter = pin };
    private List<string>? Pins(MoonfinUserSettings user, PluginConfiguration config) =>
        _service.ResolveProfile(user, "tv", config).LiveTvSavedFilters;

    [Theory]
    [InlineData("edit")]
    [InlineData("apply")]
    [InlineData("copy")]
    public async Task PinOnlySavesPreserveHiddenItemsAndTheirBaseline(string operation)
    {
        const string global = "{\"a\":\"1\",\"b\":\"1\"}";
        const string device = "{\"a\":\"1\"}";
        var settings = new MoonfinUserSettings
        {
            SchemaVersion = 2,
            Global = new MoonfinSettingsProfile { HiddenContinueWatchingItems = global },
            Tv = new MoonfinSettingsProfile { HiddenContinueWatchingItems = device },
            HiddenContentBaselines = new() { ["tv"] = new HiddenContentBaseline { ContinueWatching = global } },
        };
        File.WriteAllText(Path.Combine(_path, _user + ".json"), System.Text.Json.JsonSerializer.Serialize(settings));

        await (operation switch
        {
            "apply" => _service.SaveProfileAsync(_user, "global", new MoonfinSettingsProfile { LiveTvSavedFilters = ["group:News"] },
                notifySettingsChanged: false, mergeAdminGuidePins: true),
            "copy" => _service.SaveProfileAsync(_user, "global", new MoonfinSettingsProfile { LiveTvSavedFilters = ["group:News"] },
                notifySettingsChanged: false, guidePinSource: new MoonfinUserSettings { Global = new MoonfinSettingsProfile { LiveTvSavedFilters = ["group:News"] } }),
            _ => Edit("tv", "add", "group:News"),
        });

        var afterPinOnly = (await Read())!;
        Assert.Equal(global, afterPinOnly.Global!.HiddenContinueWatchingItems);
        Assert.Equal(device, afterPinOnly.Tv!.HiddenContinueWatchingItems);
        Assert.Equal(global, afterPinOnly.HiddenContentBaselines!["tv"].ContinueWatching);

        await _service.SaveProfileAsync(_user, "tv", new MoonfinSettingsProfile { ClockBehavior = "always" },
            notifySettingsChanged: false, savedFilterChange: Change("add", "group:Sports"));
        var afterCombined = (await Read())!;
        Assert.Equal(device, afterCombined.Global!.HiddenContinueWatchingItems);
        Assert.Null(afterCombined.Tv!.HiddenContinueWatchingItems);
        Assert.Equal("always", afterCombined.Tv.ClockBehavior);
    }

    [Fact]
    public void AdminGuidePinsRejectInvalidXmlWithoutChangingValidUnicodeKeys()
    {
        var invalid = "group:News" + (char)0x0B;
        Assert.Throws<ArgumentException>(() => GuidePinRules.ValidateAdminPins([invalid], null));
        Assert.Throws<ArgumentException>(() => GuidePinRules.ValidateAdminPins([], null, [], [invalid], []));
        var valid = "group:Café " + char.ConvertFromUtf32(0x1F680);
        var config = Defaults(valid);
        GuidePinRules.ValidateAdminPins(config.DefaultUserSettings!.LiveTvSavedFilters, null);
        Assert.Equal([valid], config.DefaultUserSettings.LiveTvSavedFilters);
    }

    [Theory]
    [InlineData("category:")]
    [InlineData("genre:News")]
    public void AdminGuidePinsRejectNewMalformedKeysButAllowRetainedLegacyKeys(string invalid)
    {
        var previous = new List<string> { "category:news", invalid };
        Assert.Throws<ArgumentException>(() => GuidePinRules.ValidateAdminPins(previous, ["category:news"]));
        GuidePinRules.ValidateAdminPins(previous, previous);
        GuidePinRules.ValidateAdminPins(["category:news"], previous);
    }

    [Fact]
    public void AdminConfigurationXmlPreservesAbsentEmptyAndPopulatedPinLists()
    {
        var serializer = new System.Xml.Serialization.XmlSerializer(typeof(PluginConfiguration));
        foreach (var pins in new List<string>?[] { null, [], ["group:Café"] })
        {
            var config = new PluginConfiguration { DefaultUserSettings = new MoonfinSettingsProfile
                { ClockBehavior = "always", LiveTvSavedFilters = pins } };
            using var xml = new StringWriter();
            serializer.Serialize(xml, config);
            Assert.DoesNotContain("LiveTvSavedFiltersXml", xml.ToString());
            using var input = new StringReader(xml.ToString());
            var restored = Assert.IsType<PluginConfiguration>(serializer.Deserialize(input));
            Assert.Equal(pins, restored.DefaultUserSettings!.LiveTvSavedFilters);
            var defaults = MoonfinSettingsService.AdminDefaultsFor("tv", restored)!;
            Assert.Equal(pins, defaults.LiveTvSavedFilters);
            var resolved = _service.ResolveProfile(new MoonfinUserSettings(), "tv", restored);
            Assert.Equal(pins, resolved.LiveTvSavedFilters);
            Assert.DoesNotContain("LiveTvSavedFiltersXml", System.Text.Json.JsonSerializer.Serialize(defaults));
        }

        using var legacy = new StringReader("""
            <PluginConfiguration><DefaultUserSettings><LiveTvSavedFilters>
            <string>group:Legacy</string></LiveTvSavedFilters></DefaultUserSettings></PluginConfiguration>
            """);
        var restoredLegacy = Assert.IsType<PluginConfiguration>(serializer.Deserialize(legacy));
        Assert.Equal(["group:Legacy"], restoredLegacy.DefaultUserSettings!.LiveTvSavedFilters);
    }

    [Fact]
    public void SharedPinCapacityLeavesRoomToInitializeAnEmptyGuide()
    {
        var boundary = Enumerable.Range(0, GuidePinRules.MaxStoredKeys).Select(i => $"group:{i}").ToList();
        var oversized = new List<string>(boundary) { "group:Overflow" };
        Assert.Throws<ArgumentException>(() => GuidePinRules.ValidateAdminPins(oversized, null));
        GuidePinRules.ValidateAdminPins(oversized, oversized);
        var legacy = new List<string>(oversized) { "group:Another" };
        GuidePinRules.ValidateAdminPins(oversized, legacy);
        Assert.Throws<ArgumentException>(() => GuidePinRules.ValidateAdminPins(legacy, oversized));
        Assert.Throws<ArgumentException>(() => GuidePinRules.ValidateAdminPins([.. boundary, "group:New"], legacy));
        GuidePinRules.ValidateAdminPins(boundary, oversized);
        Assert.Throws<ArgumentException>(() => GuidePinRules.ValidateAdminPins(oversized, boundary));
        var initialized = GuidePinRules.Apply("initializeIfAbsent", null, [], boundary, null, null);
        Assert.Empty(initialized!.Value.Personal);
        Assert.Equal(boundary, initialized.Value.Exclusions);
        var initializedFromLegacyDefaults = GuidePinRules.Apply("initializeIfAbsent", null, [], oversized, null, null);
        Assert.Empty(initializedFromLegacyDefaults!.Value.Personal);
        Assert.Equal(oversized, initializedFromLegacyDefaults.Value.Exclusions);
        Assert.Throws<GuidePinLimitException>(() => GuidePinRules.Apply("add", "group:New", null, oversized,
            initializedFromLegacyDefaults.Value.Personal, initializedFromLegacyDefaults.Value.Exclusions));

        var imported = GuidePinRules.Apply("initializeIfAbsent", null, ["group:Personal", "group:Other"], boundary, null, null);
        Assert.Equal(["group:Personal", "group:Other"], imported!.Value.Personal);
        Assert.Equal(boundary, imported.Value.Exclusions);
        var reduced = GuidePinRules.Apply("remove", "group:Other", null, boundary, imported.Value.Personal, imported.Value.Exclusions);
        Assert.Equal(["group:Personal"], reduced!.Value.Personal);
        Assert.Throws<GuidePinLimitException>(() => GuidePinRules.Apply("add", "group:New", null, boundary, reduced.Value.Personal, reduced.Value.Exclusions));
    }

    [Fact]
    public void ObsoleteExclusionsMakeRoomForCurrentGuideEdits()
    {
        var oldDefaults = Enumerable.Range(0, GuidePinRules.MaxStoredKeys).Select(i => $"group:Old{i}").ToList();
        var initialized = GuidePinRules.Apply("initializeIfAbsent", null, [], oldDefaults, null, null)!.Value;
        var current = new List<string> { "group:New" };
        var hidden = GuidePinRules.Apply("remove", "group:New", null, current, initialized.Personal, initialized.Exclusions)!.Value;
        var added = GuidePinRules.Apply("add", "group:Personal", null, current, hidden.Personal, hidden.Exclusions)!.Value;

        Assert.Equal(oldDefaults.Skip(2).Append("group:New"), added.Exclusions);
        Assert.Equal(["group:Personal"], GuidePinRules.EffectivePins(current, added.Exclusions, added.Personal));
    }

    [Fact]
    public async Task PinSaveReturnsCommittedPinsWhenTheFileCannotBeReadAfterWriting()
    {
#if MOONFIN_EMBY_TESTS
        var service = _service;
#else
        var provider = RecordingHostProxy.Create<IServiceProvider>((_, _) => null);
        var service = new MoonfinSettingsService(new NoOpLogger<MoonfinSettingsService>(), _path, provider);
#endif
        FileStream? lockedFile = null;
        // Native preference sync runs after the file has been committed, before the save returns.
        service.BeforeNativeSyncWaitForTesting = id =>
            lockedFile = File.Open(Path.Combine(_path, id + ".json"), FileMode.Open, FileAccess.Read, FileShare.None);
        try
        {
            var pins = await service.SaveProfileAsync(_user, "tv", new() { HideWatchedInRecentRows = true },
                savedFilterChange: Change("add", "group:Sports"));
            Assert.NotNull(lockedFile);
            await Assert.ThrowsAsync<SettingsReadError>(() => service.GetResolvedProfileAsync(_user, "global", throwIfUnreadable: true));
            Assert.Equal(["group:Sports"], pins);
        }
        finally
        {
            lockedFile?.Dispose();
        }
        Assert.Equal(["group:Sports"], (await Read())!.Global!.LiveTvSavedFilters);
    }

    [Theory]
    [InlineData("primary locked")]
    [InlineData("backup locked")]
    [InlineData("both corrupt")]
    public async Task FailedSettingsReadsPreserveBothCopiesAndCanBeRetried(string failure)
    {
        Assert.Null(await _service.GetResolvedProfileAsync(_user, "tv"));
        Assert.Null(await _service.GetProfileForPullAsync(_user, "tv", includeLiveTvSavedFilters: true));
        await Edit("tv", "add", "group:Sports");
        var primary = Path.Combine(_path, _user + ".json");
        var backup = AtomicFile.BackupPath(primary);
        var good = File.ReadAllText(primary);
        if (failure == "backup locked") File.Move(primary, backup);
        if (failure == "both corrupt") {
            File.WriteAllText(primary, "{primary");
            File.WriteAllText(backup, "{backup");
        }
        using (failure == "both corrupt" ? null : File.Open(failure == "backup locked" ? backup : primary, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) {
            Assert.Null(await _service.GetResolvedProfileAsync(_user, "tv"));
            Assert.Null(await _service.GetProfileForPullAsync(_user, "tv", includeLiveTvSavedFilters: false));
            var error = await Assert.ThrowsAsync<SettingsReadError>(() =>
                _service.GetProfileForPullAsync(_user, "tv", includeLiveTvSavedFilters: true));
            await Assert.ThrowsAsync<SettingsReadError>(() =>
                _service.GetResolvedProfileAsync(_user, "global", throwIfUnreadable: true));
            Assert.DoesNotContain(primary, error.Message);
            await Assert.ThrowsAsync<SettingsReadError>(() => Edit("tv", "add", "group:News"));
            await Assert.ThrowsAsync<SettingsReadError>(() => _service.SaveUserSettingsAsync(_user, new()));
            await Assert.ThrowsAsync<SettingsReadError>(() => _service.DeleteProfileAsync(_user, "tv"));
        }
        if (failure == "both corrupt") {
            Assert.Equal("{primary", File.ReadAllText(primary));
            Assert.Equal("{backup", File.ReadAllText(backup));
            File.WriteAllText(primary, good);
        }
        await Edit("tv", "add", "group:News");
        Assert.Equal(["group:Sports", "group:News"], (await Read())!.Global!.LiveTvSavedFilters);
    }

    [Fact]
    public void PinValidationRejectsMalformedImportsAndIgnoresOversizedStoredPins()
    {
        Assert.False(Change("remove", "group:").IsValid());
        Assert.False(new LiveTvSavedFilterChange { Action = "initializeIfAbsent",
            Filters = Enumerable.Repeat("group:News", 1001).ToList() }.IsValid());
        var atLimit = "group:" + new string('x', 1018);
        var tooLong = atLimit + "x";
        Assert.False(Change("add", tooLong).IsValid());
        Assert.False(Change("remove", tooLong).IsValid());
        Assert.False(new LiveTvSavedFilterChange { Action = "initializeIfAbsent", Filters = [tooLong] }.IsValid());
        var saved = new MoonfinUserSettings { Global = new MoonfinSettingsProfile { LiveTvSavedFilters = [tooLong] } };
        Assert.Equal([atLimit], Pins(saved, Defaults(atLimit, tooLong)));
    }

    [Fact]
    public void StoredInvalidGuidePinsDoNotUseEditCapacity()
    {
        var legacy = Enumerable.Range(0, GuidePinRules.MaxStoredKeys).Select(i => $"invalid:{i}").ToList();
        legacy.AddRange(["group:News", "group:News"]);
        var updated = GuidePinRules.Apply("add", "group:Sports", null, null, legacy, ["invalid"]);
        Assert.Equal(["group:News", "group:Sports"], updated!.Value.Personal);
        Assert.Empty(updated.Value.Exclusions);
    }

    [Fact]
    public async Task PinLimitCountsPersonalPinsAndExclusionsAndRejectsTheWholeSave()
    {
        var pins = Enumerable.Range(0, 1000).Select(i => $"group:{i}").ToArray();
        await Edit("tv", "initializeIfAbsent", null, pins);
        await Assert.ThrowsAsync<GuidePinLimitException>(() => _service.SaveProfileAsync(_user, "mobile",
            new MoonfinSettingsProfile { LiveTvCategoryDisplay = "groups" }, savedFilterChange:
            Change("add", "group:extra")));
        var stored = (await Read())!;
        Assert.Null(stored.Mobile?.LiveTvCategoryDisplay);
        Assert.Equal(pins, stored.Global!.LiveTvSavedFilters);
        var exclude = Change("remove", "group:managed");
        Assert.Throws<GuidePinLimitException>(() => MoonfinSettingsService.ApplySavedFilterChange(stored, exclude, ["group:managed"]));
        Assert.Empty(stored.LiveTvSavedFilterExclusions!);
        await Edit("tv", "remove", pins[0]);
        await Edit("tv", "add", "group:extra");
        Assert.Equal(1000, (await Read())!.Global!.LiveTvSavedFilters!.Count);
    }

    [Fact]
    public async Task PinAwarePullDistinguishesUnsetFromClearedAfterAnAccountReset()
    {
        var viewer = new MoonfinUserSettings();
        foreach (var config in new[] { new PluginConfiguration(), Defaults() }) {
            var expected = config.DefaultUserSettings?.LiveTvSavedFilters;
            Assert.Equal(expected, MoonfinSettingsService.AdminDefaultsFor("tv", config)?.LiveTvSavedFilters);
            Assert.Equal(expected, Pins(viewer, config));
        }
        viewer.Global = new() { LiveTvSavedFilters = [] };
        Assert.Empty(Pins(viewer, new PluginConfiguration())!);
        await Edit("tv", "add", "group:Sports");
        Task<MoonfinSettingsProfile?> Pull(bool pins) => _service.GetProfileForPullAsync(_user, "tv", pins);
        Assert.Equal(["group:Sports"], (await Pull(true))!.LiveTvSavedFilters);
        await _service.DeleteUserSettingsAsync(_user);
        Assert.Null(await Pull(true));
        await _service.SaveProfileAsync(_user, "global", new() { LiveTvCategoryDisplay = "groups" });
        var fresh = await Pull(true);
        Assert.Equal("groups", fresh!.LiveTvCategoryDisplay);
        Assert.Empty(fresh.LiveTvSavedFilters!);
        Assert.Null((await Pull(false))!.LiveTvSavedFilters);
        Assert.Null((await Read())!.Global!.LiveTvSavedFilters);
    }

    [Fact]
    public async Task AdminDefaultsAndStaleDeviceSavesRespectPersonalPinEdits()
    {
        const string local = "group:US | SPORTS, Canada";
        var config = Defaults("group:Sports", "group:News");
        config.DefaultDeviceSettings = new() { Tv = new() { LiveTvSavedFilters = ["group:TV"], LiveTvCategoryDisplay = "programmes" } };
        config.DefaultUserSettings!.LiveTvCategoryDisplay = "groups";
        var imported = new MoonfinUserSettings();
        MoonfinSettingsService.ApplySavedFilterChange(imported, new() { Action = "initializeIfAbsent", Filters = [local] }, ["group:Sports"]);
        File.WriteAllText(Path.Combine(_path, _user + ".json"), System.Text.Json.JsonSerializer.Serialize(imported));
        await Edit("mobile", "add", "group:Kids");
        await _service.SaveProfileAsync(_user, "mobile", new() { LiveTvSavedFilters = [] });
        await _service.SaveUserSettingsAsync(_user, new() {
            Global = new() { LiveTvSavedFilters = [] }, LiveTvSavedFilterExclusions = ["group:Kids"] }, mergeMode: "replace");
        var stored = (await Read())!;
        Assert.Equal([local, "group:Kids"], stored.Global!.LiveTvSavedFilters);
        Assert.Equal(["group:Sports"], stored.LiveTvSavedFilterExclusions);
        await Edit("mobile", "remove", "group:Kids");
        await Edit("tv", "initializeIfAbsent", null, "group:Ignored");
        stored = (await Read())!;
        Assert.Equal([local], stored.Global!.LiveTvSavedFilters);
        Assert.Equal("programmes", _service.ResolveProfile(stored, "tv", config).LiveTvCategoryDisplay);
        Assert.Equal("groups", _service.ResolveProfile(stored, "mobile", config).LiveTvCategoryDisplay);
        var later = Defaults("group:Kids", local);
        Assert.Equal(["group:Kids", local], Pins(stored, later));
        var managedPins = later.DefaultUserSettings!.LiveTvSavedFilters;
        Assert.Equal(["group:Kids"], MoonfinSettingsService.ApplySavedFilterChange(stored, Change("remove", local), managedPins));
        Assert.Equal(["group:Kids"], MoonfinSettingsService.ApplySavedFilterChange(stored,
            new() { Action = "initializeIfAbsent", Filters = ["group:Ignored"] }, managedPins));
        Assert.Equal(["group:Kids"], Pins(stored, later));
        async Task Check(params string[] pins) => Assert.Equal(pins, Pins((await Read())!, config));
        await Check("group:News", local);
        await _service.MergeDefaultsAsync(config, ["tv"], ["liveTvSavedFilters"], [_user]);
        await Check("group:News", local);
        await _service.MergeDefaultsAsync(config, ["global"], ["liveTvSavedFilters"], [_user]);
        await Check("group:Sports", "group:News", local);
        await _service.ResetUsersToDefaultsAsync(config, ["global"], [_user], deleteOrphans: false);
        Assert.Empty((await Read())!.Global!.LiveTvSavedFilters!);
        await Check("group:Sports", "group:News");
    }

    [Fact]
    public async Task MergingOnlyManagedPinsDoesNotSyncUnrelatedWatchedPreferences()
    {
#if MOONFIN_EMBY_TESTS
        var service = _service;
#else
        var provider = RecordingHostProxy.Create<IServiceProvider>((_, _) => null);
        var service = new MoonfinSettingsService(new NoOpLogger<MoonfinSettingsService>(), _path, provider);
#endif
        var profiles = new MoonfinUserSettings
        {
            Global = new() { HideWatchedInRecentRows = false, LiveTvSavedFilters = [] },
            Desktop = new() { HideWatchedInRecentRows = false },
            Tv = new() { HideWatchedInRecentRows = true },
            LiveTvSavedFilterExclusions = ["group:Sports"],
        };
        File.WriteAllText(Path.Combine(_path, _user + ".json"), System.Text.Json.JsonSerializer.Serialize(profiles));
        var calls = 0;
        service.BeforeNativeSyncWaitForTesting = _ => calls++;
        var config = Defaults("group:Sports");

        Assert.Equal(1, await service.MergeDefaultsAsync(config, ["global"], ["liveTvSavedFilters"], [_user]));
        Assert.Equal(0, calls);
        Assert.Equal(["group:Sports"], Pins((await Read())!, config));

        config.DefaultUserSettings!.HideWatchedInRecentRows = true;
        Assert.Equal(1, await service.MergeDefaultsAsync(config, ["global"], ["hideWatchedInRecentRows"], [_user]));
        Assert.True(calls > 0);
    }

    [Fact]
    public async Task PinOperationsOnlySyncNativeHideWatchedWhenAlsoSavingOrdinarySettings()
    {
#if MOONFIN_EMBY_TESTS
        var service = _service;
#else
        var provider = RecordingHostProxy.Create<IServiceProvider>((_, _) => null);
        var service = new MoonfinSettingsService(new NoOpLogger<MoonfinSettingsService>(), _path, provider);
#endif
        var source = Guid.NewGuid();
        await service.SaveProfileAsync(_user, "tv", new() { HideWatchedInRecentRows = true });
        await service.SaveProfileAsync(_user, "global", new() { HideWatchedInRecentRows = false });
        await service.SaveProfileAsync(source, "global", new() { HideWatchedInRecentRows = true },
            savedFilterChange: Change("add", "group:News"));
        var calls = 0;
        service.BeforeNativeSyncWaitForTesting = _ => calls++;

        Assert.Equal(1, await service.CopySettingsAsync(source, [_user], ["global"], ["liveTvSavedFilters"], replace: false));
        Assert.Equal(0, calls);
        Assert.Equal(["group:News"], (await Read())!.Global!.LiveTvSavedFilters);

        await service.SaveProfileAsync(_user, "tv", new() { LiveTvCategoryDisplay = "groups" },
            savedFilterChange: Change("add", "group:Sports"));
        Assert.True(calls > 0);
        calls = 0;

        Assert.Equal(1, await service.CopySettingsAsync(source, [_user], ["global"],
            ["liveTvSavedFilters", "hideWatchedInRecentRows"], replace: false));
        Assert.True(calls > 0);
    }

    [Fact]
    public async Task ReplacingGlobalSettingsWithoutPinsPreventsReimport()
    {
        const string pin = "group:Sports";
        var source = Guid.NewGuid();
        Assert.Null(await _service.SaveProfileAsync(source, "global", new() { ClockBehavior = "never" }));
        Assert.Equal([pin], await Edit("tv", "initializeIfAbsent", null, pin));
        Assert.Equal([pin], (await Read())!.Global!.LiveTvSavedFilters);

        Assert.Equal(1, await _service.CopySettingsAsync(source, [_user], ["global"], keys: null, replace: true));
        Assert.Empty((await Read())!.Global!.LiveTvSavedFilters!);
        Assert.Empty((await Edit("tv", "initializeIfAbsent", null, pin))!);
        Assert.Empty((await Read())!.Global!.LiveTvSavedFilters!);

        await Edit("tv", "add", pin);
        Assert.Equal([pin], (await Read())!.Global!.LiveTvSavedFilters);
    }

    [Fact]
    public async Task AGlobalPinEditDoesNotCreateOtherwiseAbsentDeviceProfiles()
    {
        await Edit("tv", "add", "group:News");
        var stored = (await Read())!;
        Assert.Null(stored.Tv);
        Assert.Equal(["group:News"], stored.Global!.LiveTvSavedFilters);

        await _service.SaveProfileAsync(_user, "tv", new() { ClockBehavior = "never" },
            savedFilterChange: Change("add", "group:Sports"));
        stored = (await Read())!;
        Assert.Equal("never", stored.Tv!.ClockBehavior);
        Assert.Equal(["group:News", "group:Sports"], stored.Global!.LiveTvSavedFilters);
    }

    [Fact]
    public async Task AdminCopyAndProfileDeletionPreserveSavedPins()
    {
        var to = Guid.NewGuid();
        await Edit("tv", "add", "group:News");
        await _service.SaveProfileAsync(to, "tv", new() { ClockBehavior = "never" }, savedFilterChange: Change("add", "group:Old"));

        Assert.Equal(1, await _service.CopySettingsAsync(_user, [to], ["global"], ["liveTvSavedFilters"], replace: false));
        Assert.Equal("never", (await _service.GetUserSettingsAsync(to))!.Tv!.ClockBehavior);

        await _service.DeleteProfileAsync(to, "tv");
        var settings = (await _service.GetUserSettingsAsync(to))!;
        Assert.Null(settings.Tv);
        Assert.Equal(["group:News"], settings.Global!.LiveTvSavedFilters);
    }

#if !MOONFIN_EMBY_TESTS
    [Fact]
    public async Task AGuidePinEditDoesNotPropagateAnExistingMobileHomeRow()
    {
        MoonfinHomeSectionConfig Row(string label) => new()
        {
            Kind = "pluginDynamic", PluginSource = "custom", PluginSection = "my-row", PluginDisplayText = label,
        };
        var settings = new MoonfinUserSettings
        {
            Global = new() { HomeSections = [Row("Global label")] },
            Mobile = new() { HomeSections = [Row("Mobile label")] },
        };
        File.WriteAllText(Path.Combine(_path, _user + ".json"), System.Text.Json.JsonSerializer.Serialize(settings));

        await Edit("mobile", "add", "group:Sports");
        var stored = (await Read())!;
        Assert.Equal("Global label", Assert.Single(stored.Global!.HomeSections!).PluginDisplayText);
        Assert.Equal("Mobile label", Assert.Single(stored.Mobile!.HomeSections!).PluginDisplayText);

        await _service.SaveProfileAsync(_user, "mobile", new() { HomeSections = [Row("New label")] },
            savedFilterChange: Change("add", "group:News"));
        Assert.Equal("New label", Assert.Single((await Read())!.Global!.HomeSections!).PluginDisplayText);
    }
#endif
}
