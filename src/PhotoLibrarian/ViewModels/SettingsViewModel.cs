// Copyright (c) Duncan Lawler. All Rights Reserved.

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Data.Sqlite;
using PhotoLibrarian.Core.Data;
using PhotoLibrarian.Core.Services;
using PhotoLibrarian.ML.Services;
using PhotoLibrarian.Services;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Runtime.InteropServices;

namespace PhotoLibrarian.ViewModels;

public partial class SettingsViewModel : ObservableObject
{
    private readonly CacheDatabase _db;
    private readonly AutoTaggingSettingsStore _autoTaggingSettingsStore;
    private readonly AutoTagModelManager _autoTagModelManager;
    private readonly AutoTagBenchmarkProcessor _benchmarkProcessor;
    private readonly LibraryIndexMaintenanceService _indexMaintenanceService;
    private readonly MapSettingsStore _mapSettingsStore;
    private MapProvider _mapProvider;
    private Dictionary<string, AutoTagQualityStatus> _qualityStatuses = [];
    private bool _isInitializing;
    private bool _stoppingIndexMaintenance;
    private bool _checkingIndexBackup;
    private CancellationTokenSource? _modelSetupCancellation;

    [ObservableProperty]
    public partial bool IsOpen { get; set; }

    [ObservableProperty]
    public partial int ThumbnailCacheSizeMB { get; set; }

    [ObservableProperty]
    public partial bool IsIndexMaintenanceRunning { get; set; }

    [ObservableProperty]
    internal partial bool IsIndexBackupActive { get; set; }

    internal bool CanStartIndexMaintenance =>
        !_stoppingIndexMaintenance && !IsIndexMaintenanceRunning && !IsIndexBackupActive &&
        !IsHierarchyTagCleanupRunning && !IsAutoTagCleanupRunning;

    [ObservableProperty]
    public partial bool IsHierarchyTagCleanupRunning { get; set; }

    [ObservableProperty]
    public partial string HierarchyTagCleanupStatus { get; set; } = "";

    [ObservableProperty]
    public partial double HierarchyTagCleanupProgress { get; set; }

    [ObservableProperty]
    public partial bool IsIndexMaintenanceProgressIndeterminate { get; set; }

    [ObservableProperty]
    public partial double IndexMaintenanceProgress { get; set; }

    [ObservableProperty]
    public partial string IndexMaintenanceStatus { get; set; } = "";

    [ObservableProperty]
    public partial string IndexMaintenanceDiagnostics { get; set; } = "";

    [ObservableProperty]
    public partial string CacheLocation { get; set; } = "";

    [ObservableProperty]
    public partial bool IsAutoTaggingEnabled { get; set; }

    [ObservableProperty]
    public partial string SelectedProfileId { get; set; } = "";

    [ObservableProperty]
    public partial int MaximumTags { get; set; }

    [ObservableProperty]
    public partial double ConfidencePercent { get; set; }

    [ObservableProperty]
    public partial double TinyClipOpenness { get; set; }

    [ObservableProperty]
    public partial string AutoTaggingStatus { get; set; } = "";

    private bool _announceAutoTaggingStatus = true;
    internal bool AnnounceAutoTaggingStatus => _announceAutoTaggingStatus;

    [ObservableProperty]
    public partial bool IsAutoTaggingRunning { get; set; }

    [ObservableProperty]
    public partial int AutoTaggingProcessed { get; set; }

    [ObservableProperty]
    public partial int AutoTaggingTotal { get; set; }

    [ObservableProperty]
    public partial string ModelPurpose { get; set; } = "";

    [ObservableProperty]
    public partial string ModelDownloadSize { get; set; } = "";

    [ObservableProperty]
    public partial string ModelDownloadStatus { get; set; } = "";

    [ObservableProperty]
    internal partial AutoTagDownloadState? ModelAssetsOnDisk { get; set; }

    [ObservableProperty]
    internal partial AutoTagAssetAvailability? VerifiedModelAssets { get; set; }

    [ObservableProperty]
    public partial string ModelDirectory { get; set; } = "";

    [ObservableProperty]
    public partial string QualityStatus { get; set; } = "";

    [ObservableProperty]
    public partial bool IsSelectedProfileApproved { get; set; }

    [ObservableProperty]
    public partial bool IsBenchmarkRunning { get; set; }

    [ObservableProperty]
    public partial bool IsModelImportRunning { get; set; }

    [ObservableProperty]
    public partial bool IsModelDownloadRunning { get; set; }

    [ObservableProperty]
    internal partial bool IsModelVerificationRunning { get; set; }

    internal bool IsModelSetupBusy => _modelSetupCancellation is not null;
    internal bool CanPrepareModel => !IsModelSetupBusy && !IsBenchmarkRunning && !IsAutoTaggingRunning;
    internal bool CanTrustSelectedProfile => CanPrepareModel &&
        SelectedProfile.CanBeApproved && !IsSelectedProfileApproved &&
        ModelAssetsOnDisk == AutoTagDownloadState.Downloaded &&
        VerifiedModelAssets is not AutoTagAssetAvailability.Invalid;
    internal bool CanEnableBackgroundTagging => CanPrepareModel &&
        SelectedProfile.CanBeApproved && IsSelectedProfileApproved &&
        ModelAssetsOnDisk == AutoTagDownloadState.Downloaded &&
        VerifiedModelAssets is null or AutoTagAssetAvailability.Ready;
    internal bool SupportsHostedModelDownload => SelectedProfile.ManifestUri is not null;
    internal bool SupportsLegacyModelDownload => !SupportsHostedModelDownload && !SelectedProfile.RequiresLocalImport;
    internal bool SupportsModelImport => SelectedProfile.RequiresLocalImport ||
        SelectedProfile.ManifestUri is not null;

    internal string ModelDownloadDisclosure => ResourceStrings.Format(
        "TagModelDownloadDisclosure", SelectedProfile.DisplayName, ModelDownloadSize, ModelDirectory);

    internal bool ShouldOfferHostedDownloadForSelection => SupportsHostedModelDownload &&
        VerifiedModelAssets != AutoTagAssetAvailability.Ready &&
        (ModelAssetsOnDisk != AutoTagDownloadState.Downloaded ||
            VerifiedModelAssets == AutoTagAssetAvailability.Invalid);

    [ObservableProperty]
    public partial double ModelDownloadProgress { get; set; }

    [ObservableProperty]
    public partial string ModelDownloadMessage { get; set; } = "";

    [ObservableProperty]
    public partial bool IsAutoTagCleanupRunning { get; set; }

    [ObservableProperty]
    public partial string ModelImportMessage { get; set; } = "";

    [ObservableProperty]
    public partial bool ModelImportHasError { get; set; }

    [ObservableProperty]
    public partial bool HasBenchmarkResults { get; set; }

    [ObservableProperty]
    public partial string BenchmarkFolder { get; set; } = "";

    [ObservableProperty]
    public partial string BenchmarkSummary { get; set; } =
        "Choose a sample folder to evaluate up to 50 images. Results are not saved to your library.";

    public IReadOnlyList<AutoTagModelDefinition> Profiles =>
        AutoTagModelCatalog.Profiles;

    public AutoTagModelDefinition SelectedProfile =>
        AutoTagModelCatalog.ForId(SelectedProfileId);

    public ObservableCollection<string> BenchmarkExamples { get; } = [];

    public MapProvider MapProvider
    {
        get => _mapProvider;
        private set => SetProperty(ref _mapProvider, value);
    }

    public void SetMapProvider(MapProvider provider)
    {
        if (provider == MapProvider)
            return;

        _mapSettingsStore.Save(provider);
        MapProvider = provider;
    }

    public event EventHandler<AutoTaggingSettingsChangedEventArgs>?
        AutoTaggingSettingsChanged;
    internal event Action? ModelAssetsPrepared;

    public SettingsViewModel(
        CacheDatabase db,
        AutoTaggingSettingsStore autoTaggingSettingsStore,
        AutoTagModelManager autoTagModelManager,
        AutoTagBenchmarkProcessor benchmarkProcessor,
        LibraryIndexMaintenanceService indexMaintenanceService)
        : this(db, autoTaggingSettingsStore, autoTagModelManager, benchmarkProcessor,
            indexMaintenanceService, new MapSettingsStore())
    {
    }

    internal SettingsViewModel(
        CacheDatabase db,
        AutoTaggingSettingsStore autoTaggingSettingsStore,
        AutoTagModelManager autoTagModelManager,
        AutoTagBenchmarkProcessor benchmarkProcessor,
        LibraryIndexMaintenanceService indexMaintenanceService,
        MapSettingsStore mapSettingsStore)
    {
        _db = db;
        _autoTaggingSettingsStore = autoTaggingSettingsStore;
        _autoTagModelManager = autoTagModelManager;
        _benchmarkProcessor = benchmarkProcessor;
        _indexMaintenanceService = indexMaintenanceService;
        _mapSettingsStore = mapSettingsStore;
        MapProvider = _mapSettingsStore.Load();

        _isInitializing = true;
        var settings = _autoTaggingSettingsStore.Load();
        _qualityStatuses =
            settings.ProfileQualityStatuses is null
                ? []
                : new Dictionary<string, AutoTagQualityStatus>(
                    settings.ProfileQualityStatuses,
                    StringComparer.Ordinal);
        IsAutoTaggingEnabled = settings.CanRun;
        SelectedProfileId = settings.ProfileId;
        MaximumTags = settings.MaximumTags;
        ConfidencePercent = settings.ConfidenceThreshold * 100;
        TinyClipOpenness =
            AutoTagModelCatalog.TinyClipConfidenceToOpenness(
                ConfidencePercent);
        ModelDirectory = _autoTagModelManager.ResolveRootDirectory(
            settings.ModelDirectory);
        AutoTaggingStatus = settings.CanRun
            ? ResourceStrings.Get("TagBackgroundWaiting")
            : ResourceStrings.Get("TagBackgroundOff");
        _isInitializing = false;
        RefreshSelectedProfileDetails();
        SetModelImportGuidance();
    }

    partial void OnTinyClipOpennessChanged(double value)
    {
        if (!_isInitializing &&
            SelectedProfile.Id == AutoTagModelCatalog.TinyClipProfileId)
        {
            ConfidencePercent =
                AutoTagModelCatalog.TinyClipOpennessToConfidence(value);
        }
    }

    public AutoTaggingSettings CurrentAutoTaggingSettings =>
        CreateSettings();

    [RelayCommand]
    private void Open()
    {
        IsOpen = true;
        LoadSettings();
        RefreshSelectedProfileDetails();
    }

    [RelayCommand]
    private void Close()
    {
        IsOpen = false;
    }

    private void LoadSettings()
    {
        try
        {
            var dbPath = GetDatabasePath();
            CacheLocation = dbPath;
            if (File.Exists(dbPath))
            {
                var info = new FileInfo(dbPath);
                ThumbnailCacheSizeMB =
                    (int)(info.Length / (1024 * 1024));
            }
        }
        catch
        {
        }
    }

    [RelayCommand]
    private Task CheckLibraryIndexAsync(CancellationToken cancellationToken) =>
        RunIndexScanAsync(check: true, cancellationToken);

    [RelayCommand]
    private Task RepairLibraryIndexAsync(CancellationToken cancellationToken) =>
        RunIndexScanAsync(check: false, cancellationToken);

    private async Task RunIndexScanAsync(bool check, CancellationToken cancellationToken)
    {
        if (!CanStartIndexMaintenance)
        {
            return;
        }

        IsIndexMaintenanceRunning = true;
        IsIndexMaintenanceProgressIndeterminate = true;
        IndexMaintenanceProgress = 0;
        IndexMaintenanceDiagnostics = "";
        IndexMaintenanceStatus =
            LibraryIndexMaintenanceStrings.Get(check ? "IndexCheckStarting" : "IndexMaintenanceStarting");
        try
        {
            var progress = new Progress<LibraryIndexMaintenanceProgress>(
                update =>
                {
                    if (check && cancellationToken.IsCancellationRequested)
                        return;

                    IsIndexMaintenanceProgressIndeterminate =
                        update.Stage is
                            LibraryIndexMaintenanceStage.ScanningFolders or
                            LibraryIndexMaintenanceStage.VerifyingMoves;
                    IndexMaintenanceProgress = update.Total > 0
                        ? 100d * update.Current / update.Total
                        : 0;
                    IndexMaintenanceStatus = check
                        ? LibraryIndexMaintenanceStrings.Format("IndexCheckScanning", update.Path)
                        : LibraryIndexMaintenanceStrings.Format(
                            "IndexMaintenanceProgress",
                            LibraryIndexMaintenanceStrings.GetStageName(
                                update.Stage),
                            update.Current,
                            update.Total,
                            update.Path);
                });
            if (check)
            {
                var checkResult = await Task.Run(
                    () => _indexMaintenanceService.CheckAsync(progress, cancellationToken));
                PresentIndexCheck(checkResult);
                return;
            }

            var result = await Task.Run(
                () => _indexMaintenanceService.ReconcileAsync(progress, cancellationToken));
            PresentIndexScanDiagnostics(result.Issues, check: false);

            var resultKey = result.Cancelled
                ? "IndexMaintenanceCancelled"
                : result.Succeeded
                    ? "IndexMaintenanceCompleted"
                    : "IndexMaintenanceCompletedWithIssues";
            IndexMaintenanceStatus =
                LibraryIndexMaintenanceStrings.Format(
                    resultKey,
                    result.UpdatedFiles,
                    result.RepairedMoves,
                    result.ConfirmedMissingFiles,
                    result.Issues.Count,
                    result.RemovedFiles);
        }
        catch (Exception exception)
        {
            PhotoLibrarian.Core.Diagnostics.DebugLog.WriteLine(
                $"Library index maintenance failed: {exception}");
            IndexMaintenanceStatus =
                LibraryIndexMaintenanceStrings.Format(
                    check ? "IndexCheckFailed" : "IndexMaintenanceFailed",
                    exception.Message);
        }
        finally
        {
            IsIndexMaintenanceRunning = false;
            IsIndexMaintenanceProgressIndeterminate = false;
            if (!check)
                LoadSettings();
        }
    }

    private void PresentIndexCheck(LibraryIndexCheckResult result)
    {
        PresentIndexScanDiagnostics(result.Issues, check: true);
        IndexMaintenanceStatus = LibraryIndexMaintenanceStrings.Format(
            result.Status switch
            {
                LibraryIndexCheckStatus.Completed => "IndexCheckCompleted",
                LibraryIndexCheckStatus.Incomplete => "IndexCheckIncomplete",
                LibraryIndexCheckStatus.NoWatchedFolders => "IndexCheckNoWatchedFolders",
                LibraryIndexCheckStatus.Cancelled => "IndexCheckCancelled",
                LibraryIndexCheckStatus.Busy => "IndexCheckBusy",
                _ => throw new ArgumentOutOfRangeException(nameof(result))
            },
            result.ConfirmedMissingFiles, result.UnindexedFiles, result.Issues.Count);
    }

    private void PresentIndexScanDiagnostics(
        IReadOnlyList<LibraryIndexMaintenanceIssue> issues, bool check)
    {
        var diagnostics = issues.Take(10).Select(issue => check
            ? LibraryIndexMaintenanceStrings.FormatCheckIssue(issue)
            : LibraryIndexMaintenanceStrings.FormatIssue(issue)).ToList();
        if (issues.Count > diagnostics.Count)
        {
            diagnostics.Add(LibraryIndexMaintenanceStrings.Format(
                "IndexMaintenanceAdditionalDiagnostics", issues.Count - diagnostics.Count));
        }
        IndexMaintenanceDiagnostics = string.Join(Environment.NewLine, diagnostics);
    }

    [RelayCommand]
    private Task SaveIndexBackupAsync(
        Func<Task<string?>> pickFolder,
        CancellationToken cancellationToken) =>
        RunIndexBackupOperationAsync(pickFolder, check: false, cancellationToken);

    [RelayCommand]
    private Task CheckIndexBackupAsync(
        Func<Task<string?>> pickFile,
        CancellationToken cancellationToken) =>
        RunIndexBackupOperationAsync(pickFile, check: true, cancellationToken);

    private async Task RunIndexBackupOperationAsync(
        Func<Task<string?>> pickPath,
        bool check,
        CancellationToken cancellationToken)
    {
        if (!CanStartIndexMaintenance)
            return;

        _checkingIndexBackup = check;
        IsIndexBackupActive = true;
        try
        {
            var path = await pickPath();
            if (cancellationToken.IsCancellationRequested)
            {
                IndexMaintenanceDiagnostics = "";
                if (check)
                    PresentIndexBackupCheck(new(CacheSnapshotCheckStatus.Cancelled));
                else
                    PresentIndexBackupResult(new(CacheSnapshotStatus.Cancelled));
                return;
            }
            if (path is null)
                return;

            IndexMaintenanceDiagnostics = "";
            IndexMaintenanceProgress = 0;
            IsIndexMaintenanceProgressIndeterminate = true;
            IndexMaintenanceStatus = LibraryIndexMaintenanceStrings.Get(
                check ? "IndexBackupCheckStarting" : "IndexBackupStarting");
            IsIndexMaintenanceRunning = true;

            if (check)
                PresentIndexBackupCheck(await Task.Run(() => CacheDatabaseSnapshot.Check(path, cancellationToken)));
            else
                PresentIndexBackupResult(await Task.Run(() => BackupToFolder(path, cancellationToken)));
        }
        catch (Exception exception) when (exception is COMException or IOException or UnauthorizedAccessException or
            InvalidOperationException or ArgumentException or NotSupportedException or SqliteException)
        {
            IndexMaintenanceDiagnostics = "";
            if (check)
                PresentIndexBackupCheck(new(CacheSnapshotCheckStatus.Failed, exception.Message));
            else
                PresentIndexBackupResult(new(CacheSnapshotStatus.Failed, Message: exception.Message));
        }
        finally
        {
            IsIndexMaintenanceProgressIndeterminate = false;
            IsIndexMaintenanceRunning = false;
            IsIndexBackupActive = false;
        }
    }

    private CacheSnapshotResult BackupToFolder(string folder, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return new(CacheSnapshotStatus.Cancelled);

        if (!Path.IsPathFullyQualified(folder) || Path.GetPathRoot(folder) is not { Length: 3 } root ||
            new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram))
        {
            return new(CacheSnapshotStatus.Failed,
                Message: LibraryIndexMaintenanceStrings.Get("IndexBackupLocalFolderRequired"));
        }

        var date = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var fileName = $"PhotoLibrarian-index-{date}-{Guid.NewGuid():N}.db";
        return CacheDatabaseSnapshot.Backup(_db, Path.Combine(folder, fileName), cancellationToken);
    }

    private void PresentIndexBackupResult(CacheSnapshotResult result)
    {
        IndexMaintenanceStatus = result.Status switch
        {
            CacheSnapshotStatus.Success =>
                LibraryIndexMaintenanceStrings.Format("IndexBackupSaved", result.CreatedPath),
            CacheSnapshotStatus.Cancelled =>
                LibraryIndexMaintenanceStrings.Get("IndexBackupCancelled"),
            CacheSnapshotStatus.DestinationExists =>
                LibraryIndexMaintenanceStrings.Get("IndexBackupDestinationExists"),
            _ => LibraryIndexMaintenanceStrings.Format("IndexBackupFailed", result.Message)
        };
        if (result.Status != CacheSnapshotStatus.Success && result.CreatedPath is { } path)
        {
            IndexMaintenanceDiagnostics = LibraryIndexMaintenanceStrings.Format("IndexBackupUnpublished", path);
        }
        if (result.Status != CacheSnapshotStatus.Success)
        {
            PhotoLibrarian.Core.Diagnostics.DebugLog.WriteLine(
                $"Index backup: {IndexMaintenanceStatus} {IndexMaintenanceDiagnostics}");
        }
    }

    private void PresentIndexBackupCheck(CacheSnapshotCheckResult result)
    {
        IndexMaintenanceStatus = result.Status switch
        {
            CacheSnapshotCheckStatus.Passed => LibraryIndexMaintenanceStrings.Get("IndexBackupCheckPassed"),
            CacheSnapshotCheckStatus.Cancelled => LibraryIndexMaintenanceStrings.Get("IndexBackupCheckCancelled"),
            CacheSnapshotCheckStatus.Unfinished => LibraryIndexMaintenanceStrings.Get("IndexBackupCheckUnfinished"),
            CacheSnapshotCheckStatus.LocalFileRequired => LibraryIndexMaintenanceStrings.Get("IndexBackupCheckLocalFile"),
            CacheSnapshotCheckStatus.NotStandalone => LibraryIndexMaintenanceStrings.Get("IndexBackupCheckNotStandalone"),
            CacheSnapshotCheckStatus.InvalidDatabase => LibraryIndexMaintenanceStrings.Get("IndexBackupCheckInvalidDatabase"),
            CacheSnapshotCheckStatus.UnrecognizedSchema => LibraryIndexMaintenanceStrings.Get("IndexBackupCheckUnrecognizedSchema"),
            _ => LibraryIndexMaintenanceStrings.Format("IndexBackupCheckFailed", result.Message)
        };
        if (result.Status is not (CacheSnapshotCheckStatus.Passed or CacheSnapshotCheckStatus.Cancelled))
            PhotoLibrarian.Core.Diagnostics.DebugLog.WriteLine($"Index backup check: {IndexMaintenanceStatus}");
    }

    internal Task StopIndexMaintenanceAsync()
    {
        _stoppingIndexMaintenance = true;
        CheckLibraryIndexCommand.Cancel();
        RepairLibraryIndexCommand.Cancel();
        SaveIndexBackupCommand.Cancel();
        CheckIndexBackupCommand.Cancel();
        return Task.WhenAll(
            CheckLibraryIndexCommand.ExecutionTask ?? Task.CompletedTask,
            RepairLibraryIndexCommand.ExecutionTask ?? Task.CompletedTask,
            SaveIndexBackupCommand.ExecutionTask ?? Task.CompletedTask,
            CheckIndexBackupCommand.ExecutionTask ?? Task.CompletedTask);
    }

    [RelayCommand]
    private void CancelIndexMaintenance()
    {
        if (IsIndexBackupActive)
        {
            if (_checkingIndexBackup)
                CheckIndexBackupCommand.Cancel();
            else
                SaveIndexBackupCommand.Cancel();
            if (IsIndexMaintenanceRunning)
                IndexMaintenanceStatus = LibraryIndexMaintenanceStrings.Get(
                    _checkingIndexBackup ? "IndexBackupCheckCancelling" : "IndexBackupCancelling");
            return;
        }
        if (CheckLibraryIndexCommand.IsRunning)
        {
            CheckLibraryIndexCommand.Cancel();
            IndexMaintenanceStatus = LibraryIndexMaintenanceStrings.Get("IndexCheckCancelling");
        }
        else
        {
            RepairLibraryIndexCommand.Cancel();
        }
    }

    public void SelectProfile(string profileId)
    {
        if (IsBenchmarkRunning ||
            IsModelSetupBusy ||
            profileId == SelectedProfileId ||
            !AutoTagModelCatalog.TryGet(profileId, out var definition))
        {
            return;
        }

        _isInitializing = true;
        SelectedProfileId = profileId;
        MaximumTags = definition.DefaultMaximumTags;
        ConfidencePercent =
            definition.DefaultConfidenceThreshold * 100;
        TinyClipOpenness =
            AutoTagModelCatalog.TinyClipConfidenceToOpenness(
                ConfidencePercent);
        IsAutoTaggingEnabled = false;
        AutoTaggingStatus = ResourceStrings.Get("TagBackgroundOff");
        HasBenchmarkResults = false;
        BenchmarkFolder = string.Empty;
        BenchmarkExamples.Clear();
        BenchmarkSummary =
            "Developer benchmark has not been run for this profile.";
        _isInitializing = false;
        RefreshSelectedProfileDetails();
        SetModelImportGuidance();
        SaveAutoTaggingSettings();
    }

    public void SetModelDirectory(string directory)
    {
        if (IsModelSetupBusy)
            return;

        try
        {
            var preparedDirectory =
                _autoTagModelManager.PrepareCustomDirectory(directory);
            _isInitializing = true;
            ModelDirectory = preparedDirectory;
            _isInitializing = false;
            SetModelImportGuidance();
            SaveAutoTaggingSettings();
            RefreshSelectedProfileDetails();
            ModelDownloadMessage = ResourceStrings.Get("TagModelDirectoryChanged");
        }
        catch (Exception exception)
            when (exception is IOException or UnauthorizedAccessException
                or ArgumentException or NotSupportedException)
        {
            ModelDownloadStatus =
                ResourceStrings.Format("TagModelDirectoryFailed", exception.Message);
        }
    }

    public void ResetModelDirectory()
    {
        if (IsModelSetupBusy)
            return;

        _isInitializing = true;
        ModelDirectory = _autoTagModelManager.DefaultDirectory;
        _isInitializing = false;
        SetModelImportGuidance();
        SaveAutoTaggingSettings();
        RefreshSelectedProfileDetails();
    }

    public async Task<bool> ImportSelectedModelAssetsAsync(
        string sourceDirectory,
        CancellationToken cancellationToken = default)
    {
        if (!CanPrepareModel || !SupportsModelImport)
        {
            return false;
        }

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _modelSetupCancellation = cancellation;
        IsModelImportRunning = true;
        ModelImportHasError = false;
        ModelDownloadMessage = ResourceStrings.Get("TagModelImporting");
        try
        {
            await _autoTagModelManager.ImportProfileAssetsAsync(
                SelectedProfileId,
                sourceDirectory,
                GetCustomModelDirectory(),
                cancellation.Token);
            RefreshSelectedProfileDetails();
            MarkModelReady("TagModelImported");
            return true;
        }
        catch (OperationCanceledException)
            when (cancellation.IsCancellationRequested)
        {
            ModelDownloadMessage = ResourceStrings.Get("TagModelImportCanceled");
            return false;
        }
        catch (Exception exception)
            when (exception is IOException or
                UnauthorizedAccessException or
                InvalidDataException or
                ArgumentException)
        {
            ModelImportHasError = true;
            ModelDownloadMessage = ResourceStrings.Format("TagModelImportFailed", exception.Message);
            return false;
        }
        finally
        {
            _modelSetupCancellation = null;
            IsModelImportRunning = false;
        }
    }

    internal Task<bool> GetLatestModelAsync() => DownloadSelectedModelAssetsAsync(SupportsHostedModelDownload);

    internal Task<bool> DownloadLegacyModelAssetsAsync() => DownloadSelectedModelAssetsAsync(SupportsLegacyModelDownload);

    private async Task<bool> DownloadSelectedModelAssetsAsync(bool supported)
    {
        if (!CanPrepareModel || !supported)
        {
            return false;
        }

        using var cancellation = new CancellationTokenSource();
        _modelSetupCancellation = cancellation;
        IsModelDownloadRunning = true;
        ModelImportHasError = false;
        ModelDownloadProgress = 0;
        ModelDownloadMessage = ResourceStrings.Format("TagModelPreparingDownload", SelectedProfile.DisplayName);

        var progress = new Progress<AutoTagModelDownloadProgress>(
            value =>
            {
                if (_modelSetupCancellation == cancellation && !cancellation.IsCancellationRequested)
                    UpdateModelDownloadProgress(value);
            });
        try
        {
            await _autoTagModelManager.DownloadProfileAssetsAsync(
                SelectedProfileId,
                GetCustomModelDirectory(),
                progress,
                cancellation.Token);
            ModelDownloadProgress = 100;
            RefreshSelectedProfileDetails();
            MarkModelReady("TagModelDownloaded");
            return true;
        }
        catch (OperationCanceledException)
            when (cancellation.IsCancellationRequested)
        {
            RefreshSelectedProfileDetails();
            ModelDownloadMessage = ResourceStrings.Get("TagModelDownloadCanceled");
            return false;
        }
        catch (OperationCanceledException)
        {
            RefreshSelectedProfileDetails();
            ModelImportHasError = true;
            ModelDownloadMessage = ResourceStrings.Get("TagModelDownloadTimeout");
            return false;
        }
        catch (Exception exception)
            when (exception is HttpRequestException or
                IOException or
                InvalidDataException or
                InvalidOperationException or
                UnauthorizedAccessException or
                ArgumentException)
        {
            RefreshSelectedProfileDetails();
            ModelImportHasError = true;
            ModelDownloadMessage = ResourceStrings.Format("TagModelDownloadFailed", exception.Message);
            return false;
        }
        finally
        {
            _modelSetupCancellation = null;
            IsModelDownloadRunning = false;
        }
    }

    internal async Task<bool> VerifySelectedModelAssetsAsync()
    {
        if (!CanPrepareModel)
            return false;

        using var cancellation = new CancellationTokenSource();
        _modelSetupCancellation = cancellation;
        IsModelVerificationRunning = true;
        ModelImportHasError = false;
        VerifiedModelAssets = null;
        ModelDownloadMessage = ResourceStrings.Get("TagModelVerifying");
        try
        {
            var availability = await _autoTagModelManager.VerifyProfileAssetsAsync(
                SelectedProfileId, GetCustomModelDirectory(), cancellation.Token);
            RefreshSelectedProfileDetails();
            if (availability == AutoTagAssetAvailability.Ready &&
                ModelAssetsOnDisk != AutoTagDownloadState.Downloaded)
                availability = AutoTagAssetAvailability.Missing;
            VerifiedModelAssets = availability;
            ModelDownloadMessage = DescribeModelAssets(availability);
            ModelImportHasError = availability != AutoTagAssetAvailability.Ready;
            if (!ModelImportHasError)
                ModelAssetsPrepared?.Invoke();
            return !ModelImportHasError;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            ModelDownloadMessage = ResourceStrings.Get("TagModelVerificationCanceled");
            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ModelImportHasError = true;
            ModelDownloadMessage = ResourceStrings.Format("TagModelVerificationFailed", exception.Message);
            return false;
        }
        finally
        {
            _modelSetupCancellation = null;
            IsModelVerificationRunning = false;
        }
    }

    internal void CancelModelSetup() => _modelSetupCancellation?.Cancel();

    internal void RefreshModelAssetsForSelectedReview(AutoTagAssetAvailability? availability = null)
    {
        RefreshSelectedProfileDetails();
        if (availability is { } unavailable)
        {
            VerifiedModelAssets = unavailable;
            ModelDownloadMessage = DescribeModelAssets(unavailable);
            ModelImportHasError = true;
        }
    }

    private void MarkModelReady(string messageKey)
    {
        VerifiedModelAssets = AutoTagAssetAvailability.Ready;
        ModelDownloadMessage = ResourceStrings.Get(messageKey);
        ModelAssetsPrepared?.Invoke();
    }

    internal static string DescribeModelAssets(AutoTagAssetAvailability availability) =>
        ResourceStrings.Get(availability switch
        {
            AutoTagAssetAvailability.Missing => "TagModelFilesMissing",
            AutoTagAssetAvailability.Invalid => "TagModelFilesInvalid",
            _ => "TagModelFilesVerified"
        });

    public async Task DeleteSelectedModelAssetsAsync()
    {
        try
        {
            await _autoTagModelManager.DeleteProfileAssetsAsync(
                SelectedProfileId,
                GetCustomModelDirectory());
            SetModelImportGuidance();
            RefreshSelectedProfileDetails();
        }
        catch (Exception exception)
            when (exception is IOException or UnauthorizedAccessException)
        {
            ModelDownloadStatus =
                $"Model files could not be deleted: {exception.Message}";
        }
    }

    public async Task DeleteAllModelAssetsAsync()
    {
        try
        {
            await _autoTagModelManager.DeleteAllProfileAssetsAsync(
                GetCustomModelDirectory());
            SetModelImportGuidance();
            RefreshSelectedProfileDetails();
        }
        catch (Exception exception)
            when (exception is IOException or UnauthorizedAccessException)
        {
            ModelDownloadStatus =
                $"Model files could not be deleted: {exception.Message}";
        }
    }

    public async Task RunBenchmarkAsync(
        string folderPath,
        CancellationToken cancellationToken = default)
    {
        if (IsBenchmarkRunning || IsModelSetupBusy)
        {
            return;
        }

        var definition = SelectedProfile;
        IsBenchmarkRunning = true;
        HasBenchmarkResults = false;
        BenchmarkFolder = folderPath;
        BenchmarkExamples.Clear();
        BenchmarkSummary = ResourceStrings.Get("TagModelBenchmarkLoading");
        try
        {
            var result = await _benchmarkProcessor.RunAsync(
                folderPath,
                CreateSettings() with { IsEnabled = false },
                50,
                cancellationToken);
            if (result.Assets != AutoTagAssetAvailability.Ready)
            {
                BenchmarkSummary = DescribeModelAssets(result.Assets);
                return;
            }
            foreach (var example in result.Examples)
            {
                var value = example.Error is not null
                    ? $"{example.FileName} — failed: {example.Error}"
                    : example.Predictions.Count == 0
                        ? $"{example.FileName} — no safe labels"
                        : $"{example.FileName} — {string.Join(
                            ", ",
                            example.Predictions.Select(prediction =>
                                definition.OutputKind == AutoTagOutputKind.BinaryTagMask
                                    ? $"{prediction.Tag} (detected)"
                                    : definition.UsesCalibratedThresholds
                                        ? $"{prediction.Tag} ({prediction.Confidence:F3} cosine similarity)"
                                        : $"{prediction.Tag} ({prediction.Confidence:P0})"))}";
                BenchmarkExamples.Add(value);
            }

            BenchmarkSummary =
                $"{result.Processed:N0} processed, {result.Failed:N0} failed in {result.Elapsed.TotalSeconds:N1} seconds. Review the examples before approving.";
            HasBenchmarkResults = result.Processed > 0;
            RefreshSelectedProfileDetails();
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            BenchmarkSummary = "Benchmark canceled.";
        }
        catch (Exception exception)
        {
            BenchmarkSummary = $"Benchmark failed: {exception.Message}";
        }
        finally
        {
            IsBenchmarkRunning = false;
        }
    }

    public async Task ApproveSelectedProfileAsync()
    {
        var definition =
            AutoTagModelCatalog.ForId(SelectedProfileId);
        if (!definition.CanBeApproved)
        {
            BenchmarkSummary =
                "This profile uses an unreviewed vocabulary and cannot be approved.";
            return;
        }

        if (CanTrustSelectedProfile &&
            (VerifiedModelAssets == AutoTagAssetAvailability.Ready || await VerifySelectedModelAssetsAsync()))
        {
            SetQualityStatus(AutoTagQualityStatus.Approved);
        }
    }

    public void RejectSelectedProfile()
    {
        SetQualityStatus(AutoTagQualityStatus.Rejected);
        AutoTaggingStatus =
            ResourceStrings.Get("TagBackgroundOff");
    }

    partial void OnIsAutoTaggingEnabledChanged(bool value)
    {
        if (_isInitializing)
        {
            return;
        }

        if (value && !CanEnableBackgroundTagging)
        {
            _isInitializing = true;
            IsAutoTaggingEnabled = false;
            _isInitializing = false;
            AutoTaggingStatus = ResourceStrings.Get("TagBackgroundNeedsTrust");
            return;
        }

        AutoTaggingStatus = ResourceStrings.Get(value ? "TagBackgroundWaiting" : "TagBackgroundOff");
        if (!SaveAutoTaggingSettings())
        {
            _isInitializing = true;
            IsAutoTaggingEnabled = !value;
            _isInitializing = false;
        }
    }

    partial void OnMaximumTagsChanged(int value)
    {
        if (!_isInitializing)
        {
            InvalidateBenchmarkAndApproval(
                "Tag-count behavior changed. Review and trust this profile again to enable automatic tagging.");
        }
    }

    partial void OnConfidencePercentChanged(double value)
    {
        if (!_isInitializing && !SelectedProfile.UsesFixedThresholds)
        {
            InvalidateBenchmarkAndApproval(
                "Suggestion behavior changed. Review and trust this profile again to enable automatic tagging.");
        }
    }

    partial void OnAutoTaggingStatusChanged(string value) => _announceAutoTaggingStatus = true;

    public void SetAutoTaggingProgress(
        string status,
        bool isRunning,
        int processed = 0,
        int total = 0,
        bool announceStatus = true)
    {
        AutoTaggingStatus = status;
        SetProperty(ref _announceAutoTaggingStatus, announceStatus, nameof(AnnounceAutoTaggingStatus));
        IsAutoTaggingRunning = isRunning;
        AutoTaggingProcessed = processed;
        AutoTaggingTotal = total;
    }

    private void SetQualityStatus(AutoTagQualityStatus status)
    {
        var definition =
            AutoTagModelCatalog.ForId(SelectedProfileId);
        var previousStatus = _qualityStatuses.GetValueOrDefault(definition.ApprovalKey);
        var wasEnabled = IsAutoTaggingEnabled;
        _qualityStatuses[definition.ApprovalKey] = status;
        _isInitializing = true;
        IsSelectedProfileApproved =
            status == AutoTagQualityStatus.Approved;
        if (!IsSelectedProfileApproved)
            IsAutoTaggingEnabled = false;
        _isInitializing = false;
        QualityStatus = FormatQualityStatus(status);
        if (!SaveAutoTaggingSettings())
        {
            _qualityStatuses[definition.ApprovalKey] = previousStatus;
            _isInitializing = true;
            IsAutoTaggingEnabled = wasEnabled;
            _isInitializing = false;
            RefreshSelectedProfileDetails();
        }
    }

    private void RefreshSelectedProfileDetails()
    {
        var definition =
            AutoTagModelCatalog.ForId(SelectedProfileId);
        ModelPurpose = definition.Purpose;
        ModelDownloadSize =
            FormatByteSize(definition.DownloadSizeBytes);
        var qualityStatus = _qualityStatuses.GetValueOrDefault(
            definition.ApprovalKey,
            AutoTagQualityStatus.Untested);
        QualityStatus = FormatQualityStatus(qualityStatus);
        IsSelectedProfileApproved =
            qualityStatus == AutoTagQualityStatus.Approved;
        try
        {
            var downloadStatus =
                _autoTagModelManager.GetDownloadStatus(
                    SelectedProfileId,
                    GetCustomModelDirectory());
            ModelAssetsOnDisk = downloadStatus.State;
            if (downloadStatus.State != AutoTagDownloadState.Downloaded &&
                VerifiedModelAssets == AutoTagAssetAvailability.Ready)
                VerifiedModelAssets = null;
            ModelDownloadStatus = ResourceStrings.Format(downloadStatus.State switch
            {
                AutoTagDownloadState.Downloaded => "TagModelFilesPresent",
                AutoTagDownloadState.PartiallyDownloaded => "TagModelFilesPartial",
                _ => "TagModelFilesAbsent"
            }, FormatByteSize(downloadStatus.BytesOnDisk));
        }
        catch (Exception exception)
            when (exception is IOException or UnauthorizedAccessException)
        {
            ModelAssetsOnDisk = null;
            ModelDownloadStatus =
                ResourceStrings.Format("TagModelStatusUnavailable", exception.Message);
        }
    }

    private void SetModelImportGuidance()
    {
        VerifiedModelAssets = null;
        ModelImportHasError = false;
        ModelDownloadMessage = string.Empty;
        ModelDownloadProgress = 0;
        var profile = SelectedProfile;
        ModelImportMessage = SupportsModelImport
            ? ResourceStrings.Format("TagModelImportGuidance", profile.ModelAsset.FileName, profile.LabelsAsset.FileName)
            : string.Empty;
    }

    private void UpdateModelDownloadProgress(
        AutoTagModelDownloadProgress progress)
    {
        if (progress.TotalBytes > 0)
        {
            ModelDownloadProgress = Math.Clamp(
                100d * progress.BytesDownloaded / progress.TotalBytes,
                0,
                100);
        }

        ModelDownloadMessage = ResourceStrings.Format("TagModelDownloading",
            progress.FileName, FormatByteSize(progress.BytesDownloaded), FormatByteSize(progress.TotalBytes));
    }

    private AutoTaggingSettings CreateSettings() => new(
        IsAutoTaggingEnabled,
        SelectedProfileId,
        MaximumTags,
        SelectedProfile.UsesFixedThresholds
            ? SelectedProfile.DefaultConfidenceThreshold
            : (float)(ConfidencePercent / 100),
        GetCustomModelDirectory(),
        new Dictionary<string, AutoTagQualityStatus>(
            _qualityStatuses,
            StringComparer.Ordinal));

    private void InvalidateBenchmarkAndApproval(string message)
    {
        var definition =
            AutoTagModelCatalog.ForId(SelectedProfileId);
        _qualityStatuses[definition.ApprovalKey] =
            AutoTagQualityStatus.Untested;
        _isInitializing = true;
        IsSelectedProfileApproved = false;
        IsAutoTaggingEnabled = false;
        _isInitializing = false;
        HasBenchmarkResults = false;
        BenchmarkExamples.Clear();
        BenchmarkSummary = message;
        QualityStatus = FormatQualityStatus(
            AutoTagQualityStatus.Untested);
        AutoTaggingStatus = ResourceStrings.Get("TagBackgroundOff");
        SaveAutoTaggingSettings();
    }

    private string? GetCustomModelDirectory() =>
        Path.GetFullPath(ModelDirectory)
            .Equals(
                Path.GetFullPath(_autoTagModelManager.DefaultDirectory),
                StringComparison.OrdinalIgnoreCase)
            ? null
            : ModelDirectory;

    private bool SaveAutoTaggingSettings()
    {
        if (_isInitializing)
        {
            return false;
        }

        var settings = CreateSettings();
        try
        {
            _autoTaggingSettingsStore.Save(settings);
        }
        catch (Exception exception)
            when (exception is IOException or UnauthorizedAccessException)
        {
            AutoTaggingStatus = ResourceStrings.Format("TagBackgroundSaveFailed", exception.Message);
            return false;
        }

        AutoTaggingSettingsChanged?.Invoke(
            this,
            new AutoTaggingSettingsChangedEventArgs(settings));
        return true;
    }

    private static string GetDatabasePath()
    {
        var appData = Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(
            appData,
            "PhotoLibrarian",
            "cache.db");
    }

    private static string FormatQualityStatus(
        AutoTagQualityStatus status) =>
        ResourceStrings.Get(status switch
        {
            AutoTagQualityStatus.Approved => "TagProfileTrusted",
            AutoTagQualityStatus.Rejected => "TagProfileRejected",
            _ => "TagProfileNotTrusted"
        });

    private static string FormatByteSize(long bytes) =>
        bytes >= 1024 * 1024
            ? $"{bytes / (1024d * 1024):N0} MB"
            : $"{bytes / 1024d:N0} KB";
}

public sealed record AutoTaggingSettingsChangedEventArgs(
    AutoTaggingSettings Settings);
