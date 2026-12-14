// Copyright (c) Duncan Lawler. All Rights Reserved.

using PhotoLibrarian.Core.Data;
using PhotoLibrarian.Core.Services;
using PhotoLibrarian.ML.Services;
using PhotoLibrarian.Services;
using PhotoLibrarian.ViewModels;
using System.Net;
using Xunit;

namespace PhotoLibrarian.Tests;

public sealed class AutoTaggingSettingsStoreTests
{
    [Fact]
    public async Task ReadyAndTrustedStayOffUntilExplicitlyEnabledAndOptOutSurvivesRestart()
    {
        var root = Path.Combine(Path.GetTempPath(), $"tag-preferences-{Guid.NewGuid():N}");
        try
        {
            using var db = new CacheDatabase(Path.Combine(root, "cache.db"));
            using var sessions = new OnnxSessionManager(Path.Combine(root, "models"));
            var host = new UnavailableModelHost();
            using var client = new HttpClient(host);
            var models = new AutoTagModelManager(sessions, httpClient: client);
            var store = new AutoTaggingSettingsStore(Path.Combine(root, "tagging.json"));
            var mapStore = new MapSettingsStore(Path.Combine(root, "map.json"));
            var benchmark = new AutoTagBenchmarkProcessor(models, new AutoTaggingService(sessions, models));
            using var scanner = new FolderScannerService();
            var images = new ImageRepository(db);
            var indexer = new LibraryIndexingService(db, images, new TagRepository(db), new FaceRepository(db),
                scanner, new MetadataReaderService(), new FaceMetadataStore());
            var maintenance = new LibraryIndexMaintenanceService(db, images, indexer);
            SettingsViewModel OpenSettings() => new(db, store, models, benchmark, maintenance, mapStore);

            var settings = OpenSettings();
            var profile = settings.SelectedProfile;
            var modelPath = models.GetAssetPath(profile.Id, profile.ModelAsset, null);
            var labelsPath = models.GetAssetPath(profile.Id, profile.LabelsAsset, null);
            Assert.False(await settings.VerifySelectedModelAssetsAsync());
            Assert.Equal(AutoTagAssetAvailability.Missing, settings.VerifiedModelAssets);
            Assert.False(settings.CanEnableBackgroundTagging);
            Assert.Empty(host.Requests);
            Assert.True(settings.ShouldOfferHostedDownloadForSelection);
            Assert.Contains(models.DefaultDirectory, settings.ModelDownloadDisclosure, StringComparison.Ordinal);
            Assert.False(await settings.GetLatestModelAsync());
            Assert.Equal(profile.ManifestUri, Assert.Single(host.Requests));
            Assert.False(store.Load().IsEnabled);
            Assert.False(store.Load().IsProfileApproved);

            Directory.CreateDirectory(Path.GetDirectoryName(modelPath)!);
            File.WriteAllText(modelPath, "stub model");
            File.WriteAllText(labelsPath, "stub labels");
            settings.RefreshModelAssetsForSelectedReview();
            Assert.False(settings.ShouldOfferHostedDownloadForSelection);
            Assert.False(await settings.VerifySelectedModelAssetsAsync());
            Assert.True(settings.ShouldOfferHostedDownloadForSelection);
            settings.VerifiedModelAssets = AutoTagAssetAvailability.Ready; // Stand in for a verified pinned bundle.
            Assert.False(settings.ShouldOfferHostedDownloadForSelection);
            Assert.False(settings.CurrentAutoTaggingSettings.IsEnabled);

            var published = new List<bool>();
            settings.AutoTaggingSettingsChanged += (_, args) => published.Add(args.Settings.CanRun);
            await settings.ApproveSelectedProfileAsync();
            Assert.True(store.Load().IsProfileApproved);
            Assert.False(store.Load().IsEnabled);
            Assert.True(settings.CanEnableBackgroundTagging);
            Assert.Equal([false], published);

            settings.IsAutoTaggingEnabled = true;
            File.Delete(modelPath);
            var restarted = OpenSettings();
            Assert.True(restarted.IsAutoTaggingEnabled);
            var overrideFolder = Path.Combine(root, "model-override");
            restarted.SetModelDirectory(overrideFolder);
            Assert.Contains(overrideFolder, restarted.ModelDownloadDisclosure, StringComparison.Ordinal);
            Assert.False(await restarted.GetLatestModelAsync());
            Assert.Equal([profile.ManifestUri, profile.ManifestUri], host.Requests);
            Assert.Equal(overrideFolder, store.Load().ModelDirectory);
            Assert.True(store.Load().CanRun);
            restarted.IsAutoTaggingEnabled = false;
            var disabled = OpenSettings();
            Assert.False(disabled.IsAutoTaggingEnabled);
            Assert.True(disabled.CurrentAutoTaggingSettings.IsProfileApproved);
            Assert.Equal([false, true], published);

            disabled.SelectProfile(AutoTagModelCatalog.MobileNetV2ProfileId);
            Assert.True(disabled.SupportsLegacyModelDownload);
            Assert.False(disabled.ShouldOfferHostedDownloadForSelection);
            Assert.False(await disabled.GetLatestModelAsync());
            Assert.Equal(2, host.Requests.Count);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void SaveAndLoad_RoundTripsProfileSettings()
    {
        var settingsPath = CreateSettingsPath();
        try
        {
            var store = new AutoTaggingSettingsStore(settingsPath);
            store.Save(new AutoTaggingSettings(
                true,
                AutoTagModelCatalog.EfficientNetLite4ProfileId,
                2,
                0.42f,
                @"C:\Models",
                new Dictionary<string, AutoTagQualityStatus>
                {
                    [AutoTagModelCatalog.EfficientNetLite4.ApprovalKey] =
                        AutoTagQualityStatus.Approved
                }));

            var loaded = store.Load();

            Assert.True(loaded.IsEnabled);
            Assert.True(loaded.CanRun);
            Assert.Equal(
                AutoTagModelCatalog.EfficientNetLite4ProfileId,
                loaded.ProfileId);
            Assert.Equal(2, loaded.MaximumTags);
            Assert.Equal(0.42f, loaded.ConfidenceThreshold);
            Assert.Equal(
                AutoTagQualityStatus.Approved,
                loaded.GetQualityStatus(loaded.ProfileId));
        }
        finally
        {
            DeleteSettingsFiles(settingsPath);
        }
    }

    [Fact]
    public void TinyClipCutoffIsBoundedToTheLabeledSliderRange()
    {
        var settingsPath = CreateSettingsPath();
        try
        {
            var store = new AutoTaggingSettingsStore(settingsPath);
            store.Save(new AutoTaggingSettings(
                false, AutoTagModelCatalog.TinyClipProfileId,
                ConfidenceThreshold: 0.01f));
            Assert.Equal(AutoTagModelCatalog.TinyClipOpenThreshold,
                store.Load().ConfidenceThreshold);
            store.Save(new AutoTaggingSettings(
                false, AutoTagModelCatalog.TinyClipProfileId,
                ConfidenceThreshold: 0.99f));
            Assert.Equal(AutoTagModelCatalog.TinyClipConservativeThreshold,
                store.Load().ConfidenceThreshold);
        }
        finally
        {
            DeleteSettingsFiles(settingsPath);
        }
    }

    [Theory]
    [InlineData(0, 34)]
    [InlineData(100, 27)]
    public void TinyClipOpennessMapsToLabeledConfidenceBounds(
        double openness,
        double expectedConfidence)
    {
        Assert.Equal(
            expectedConfidence,
            AutoTagModelCatalog.TinyClipOpennessToConfidence(openness),
            precision: 5);
    }

    [Fact]
    public void TinyClipDefaultConfidenceRoundTripsThroughOpenness()
    {
        var confidence =
            AutoTagModelCatalog.TinyClip.DefaultConfidenceThreshold * 100;

        var openness =
            AutoTagModelCatalog.TinyClipConfidenceToOpenness(confidence);
        var roundTripped =
            AutoTagModelCatalog.TinyClipOpennessToConfidence(openness);

        Assert.Equal(confidence, roundTripped, precision: 5);
    }

    [Fact]
    public async Task Load_ApprovalForOldPipelineVersionIsIgnored()
    {
        var settingsPath = CreateSettingsPath();
        try
        {
            var oldSettings = new AutoTaggingSettings(
                true,
                AutoTagModelCatalog.MobileNetV2ProfileId,
                ProfileQualityStatuses:
                    new Dictionary<string, AutoTagQualityStatus>
                    {
                        [$"{AutoTagModelCatalog.MobileNetV2ProfileId}|old-version"] =
                            AutoTagQualityStatus.Approved
                    });
            await File.WriteAllTextAsync(
                settingsPath,
                System.Text.Json.JsonSerializer.Serialize(oldSettings),
                TestContext.Current.CancellationToken);

            var loaded =
                new AutoTaggingSettingsStore(settingsPath).Load();

            Assert.False(loaded.CanRun);
            Assert.Equal(
                AutoTagQualityStatus.Untested,
                loaded.GetQualityStatus(loaded.ProfileId));
        }
        finally
        {
            DeleteSettingsFiles(settingsPath);
        }
    }

    [Fact]
    public void Load_MissingFileDefaultsToDisabledAndUntested()
    {
        var settingsPath = CreateSettingsPath();
        var settings =
            new AutoTaggingSettingsStore(settingsPath).Load();

        Assert.False(settings.IsEnabled);
        Assert.False(settings.CanRun);
        Assert.Equal(
            AutoTagModelCatalog.RamPlusProfileId,
            settings.ProfileId);
        Assert.Equal(8, settings.MaximumTags);
        Assert.Equal(0.40f, settings.ConfidenceThreshold);
        Assert.Equal(
            AutoTagQualityStatus.Untested,
            settings.GetQualityStatus(settings.ProfileId));
    }

    [Theory]
    [InlineData(0, AutoTagModelCatalog.MobileNetV2ProfileId)]
    [InlineData(1, AutoTagModelCatalog.EfficientNetLite4ProfileId)]
    public async Task Load_LegacySettingsMigratesButRequiresApproval(
        int mode,
        string expectedProfileId)
    {
        var settingsPath = CreateSettingsPath();
        try
        {
            await File.WriteAllTextAsync(
                settingsPath,
                $$"""{"IsEnabled":true,"Mode":{{mode}}}""",
                TestContext.Current.CancellationToken);

            var settings =
                new AutoTaggingSettingsStore(settingsPath).Load();

            Assert.True(settings.IsEnabled);
            Assert.Equal(expectedProfileId, settings.ProfileId);
            Assert.False(settings.CanRun);
            Assert.Equal(
                AutoTagQualityStatus.Untested,
                settings.GetQualityStatus(expectedProfileId));
        }
        finally
        {
            DeleteSettingsFiles(settingsPath);
        }
    }

    [Fact]
    public async Task Load_InvalidJsonFallsBackToSafeDefaults()
    {
        var settingsPath = CreateSettingsPath();
        try
        {
            await File.WriteAllTextAsync(
                settingsPath,
                "not json",
                TestContext.Current.CancellationToken);

            var settings =
                new AutoTaggingSettingsStore(settingsPath).Load();

            Assert.False(settings.IsEnabled);
            Assert.False(settings.CanRun);
        }
        finally
        {
            DeleteSettingsFiles(settingsPath);
        }
    }

    [Fact]
    public async Task Load_UnknownProfileFallsBackToSafeDefaults()
    {
        var settingsPath = CreateSettingsPath();
        try
        {
            await File.WriteAllTextAsync(
                settingsPath,
                """{"IsEnabled":true,"ProfileId":"unknown"}""",
                TestContext.Current.CancellationToken);

            var settings =
                new AutoTaggingSettingsStore(settingsPath).Load();

            Assert.False(settings.IsEnabled);
            Assert.False(settings.CanRun);
            Assert.Equal(
                AutoTagModelCatalog.RamPlusProfileId,
                settings.ProfileId);
        }
        finally
        {
            DeleteSettingsFiles(settingsPath);
        }
    }

    private static string CreateSettingsPath() => Path.Combine(
        Path.GetTempPath(),
        $"PhotoLibrarian-{Guid.NewGuid():N}.json");

    private static void DeleteSettingsFiles(string settingsPath)
    {
        File.Delete(settingsPath);
        File.Delete(settingsPath + ".bak");
        File.Delete(settingsPath + ".tmp");
    }

    private sealed class UnavailableModelHost : HttpMessageHandler
    {
        internal List<Uri?> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        }
    }
}
