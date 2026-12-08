// Copyright (c) Duncan Lawler. All Rights Reserved.

using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.Windows.Storage.Pickers;
using PhotoLibrarian.ML.Services;
using PhotoLibrarian.Services;
using PhotoLibrarian.ViewModels;

namespace PhotoLibrarian.Views;

public sealed partial class SettingsPanel : UserControl
{
    private SettingsViewModel? ViewModel =>
        App.ViewModel?.Settings;
    private bool _isUpdatingDisplay;
    private bool _focusInitialControlOnLoad;
    private bool _focusIndexMaintenanceOnLoad;

    public event EventHandler? ManageFoldersRequested;

    public SettingsPanel()
    {
        InitializeComponent();
        AppVersionText.Text = ResourceStrings.Format("SettingsAppVersion", GetAppVersion());
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null)
        {
            return;
        }

        ModelProfileCombo.ItemsSource = ViewModel.Profiles;
        BenchmarkResultsList.ItemsSource =
            ViewModel.BenchmarkExamples;
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        UpdateDisplay();
        if (_focusInitialControlOnLoad)
        {
            _focusInitialControlOnLoad = false;
            FocusInitialControlIfOpen();
        }
        if (_focusIndexMaintenanceOnLoad)
        {
            _focusIndexMaintenanceOnLoad = false;
            FocusIndexMaintenance();
        }
    }

    internal void FocusIndexMaintenance()
    {
        if (!IsLoaded)
        {
            _focusIndexMaintenanceOnLoad = true;
            return;
        }

        if (ViewModel?.IsOpen != true) return;

        IndexMaintenanceSection.IsExpanded = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (ViewModel?.IsOpen != true) return;
            if (!CheckLibraryIndexButton.IsEnabled)
            {
                IndexMaintenanceSection.StartBringIntoView();
                if (!CancelIndexMaintenanceButton.Focus(FocusState.Keyboard))
                    CloseSettingsButton.Focus(FocusState.Keyboard);
                return;
            }
            CheckLibraryIndexButton.StartBringIntoView();
            if (!CheckLibraryIndexButton.Focus(FocusState.Keyboard))
                CloseSettingsButton.Focus(FocusState.Keyboard);
        });
    }

    internal void FocusInitialControl()
    {
        if (!IsLoaded)
        {
            _focusInitialControlOnLoad = true;
            return;
        }

        FocusInitialControlIfOpen();
    }

    private void FocusInitialControlIfOpen()
    {
        if (ViewModel?.IsOpen != true) return;
        SettingsScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
        CloseSettingsButton.Focus(FocusState.Keyboard);
    }

    private static string GetAppVersion()
    {
        const int errorInsufficientBuffer = 122;
        const int appModelErrorNoPackage = 15700;
        uint length = 0;
        var result = GetCurrentPackageFullName(ref length, IntPtr.Zero);
        if (result == errorInsufficientBuffer)
        {
            var version = Windows.ApplicationModel.Package.Current.Id.Version;
            return $"{version.Major}.{version.Minor}.{version.Build}.{version.Revision}";
        }

        if (result != appModelErrorNoPackage)
            PhotoLibrarian.Diagnostics.DebugLog.WriteLine($"[SETTINGS] Package identity lookup returned {result}.");

        return typeof(App).Assembly.GetName().Version?.ToString() ??
            ResourceStrings.Get("SettingsVersionUnavailable");
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern int GetCurrentPackageFullName(ref uint packageFullNameLength, IntPtr packageFullName);

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not null)
        {
            ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }
    }

    private void OnViewModelPropertyChanged(
        object? sender,
        System.ComponentModel.PropertyChangedEventArgs e) =>
        DispatcherQueue.TryEnqueue(UpdateDisplay);

    private void OnMapProviderChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingDisplay || ViewModel is null || MapProviderCombo.SelectedIndex is < 0 or > 1)
            return;

        try
        {
            ViewModel.SetMapProvider((MapProvider)MapProviderCombo.SelectedIndex);
            FeedbackService.Instance.Dismiss(MapProviderError);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            PhotoLibrarian.Diagnostics.DebugLog.WriteLine($"[MAP] Could not save preferences: {ex.Message}");
            var message = MapStrings.Format("MapProviderSaveFailed", ex.Message);
            FeedbackService.Instance.Show(MapProviderError, FeedbackSeverity.Error, message);
            App.ViewModel.StatusText = message;
            UpdateDisplay();
        }
    }

    private void OnManageFolders(object sender, RoutedEventArgs e) =>
        ManageFoldersRequested?.Invoke(this, EventArgs.Empty);

    private void SetLiveStatus(TextBlock target, string status)
    {
        if (target.Text == status) return;

        target.Text = status;
        target.Visibility = status.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (status.Length == 0 || ViewModel?.IsOpen != true ||
            !AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            return;

        var peer = FrameworkElementAutomationPeer.FromElement(target) ??
            FrameworkElementAutomationPeer.CreatePeerForElement(target);
        peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void OnModelSetupToggled(Expander sender, object args) =>
        UpdateModelImportFeedback();

    private void UpdateModelImportFeedback()
    {
        if (ViewModel is not { } viewModel || ModelImportInfoBar is null)
            return;

        var show = ImportModelAssetsButton.Visibility == Visibility.Visible &&
            (ModelSetupSection.IsExpanded || viewModel.IsModelImportRunning || viewModel.ModelImportHasError);
        ModelImportInfoBar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        ModelImportInfoBar.IsOpen = show;
    }

    private void UpdateDisplay()
    {
        if (ViewModel is null)
        {
            return;
        }

        _isUpdatingDisplay = true;
        try
        {
            var profile = ViewModel.SelectedProfile;
            MapProviderCombo.SelectedIndex = (int)ViewModel.MapProvider;
            var isProfileEditable =
                !ViewModel.IsBenchmarkRunning &&
                !ViewModel.IsModelImportRunning &&
                !ViewModel.IsModelDownloadRunning;
            var calibratedThresholdsVisibility =
                profile.UsesCalibratedThresholds
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            var binaryTagMaskVisibility =
                profile.OutputKind == AutoTagOutputKind.BinaryTagMask
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            var isTinyClip =
                profile.Id == AutoTagModelCatalog.TinyClipProfileId;
            CacheSizeText.Text =
                LibraryIndexMaintenanceStrings.Format(
                    "IndexMaintenanceDatabaseSize",
                    ViewModel.ThumbnailCacheSizeMB);
            CachePathText.Text = ViewModel.CacheLocation;
            CheckLibraryIndexButton.IsEnabled = ViewModel.CanStartIndexMaintenance;
            RepairLibraryIndexButton.IsEnabled = ViewModel.CanStartIndexMaintenance;
            SaveIndexBackupButton.IsEnabled = ViewModel.CanStartIndexMaintenance;
            CheckIndexBackupButton.IsEnabled = ViewModel.CanStartIndexMaintenance;
            CancelIndexMaintenanceButton.Visibility =
                ViewModel.IsIndexMaintenanceRunning
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            IndexMaintenanceProgressBar.Visibility =
                ViewModel.IsIndexMaintenanceRunning
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            IndexMaintenanceProgressBar.IsIndeterminate =
                ViewModel.IsIndexMaintenanceProgressIndeterminate;
            IndexMaintenanceProgressBar.Value =
                ViewModel.IndexMaintenanceProgress;
            IndexMaintenanceDiagnosticsText.Text =
                ViewModel.IndexMaintenanceDiagnostics;
            IndexMaintenanceDiagnosticsText.Visibility = ViewModel.IndexMaintenanceDiagnostics.Length == 0
                ? Visibility.Collapsed : Visibility.Visible;
            SetLiveStatus(IndexMaintenanceStatusText, ViewModel.IndexMaintenanceStatus);
            AutoTaggingToggle.IsOn =
                ViewModel.IsAutoTaggingEnabled;
            AutoTaggingToggle.IsEnabled =
                ViewModel.IsSelectedProfileApproved;
            ModelProfileCombo.SelectedItem =
                ViewModel.Profiles.First(candidate =>
                    candidate.Id == ViewModel.SelectedProfileId);
            ModelProfileCombo.IsEnabled = isProfileEditable;
            ModelPurposeText.Text = ViewModel.ModelPurpose;
            ModelSizeText.Text = ResourceStrings.Format("SettingsModelSize", ViewModel.ModelDownloadSize);
            ModelDownloadStatusText.Text =
                ViewModel.ModelDownloadStatus;
            SetLiveStatus(ModelDownloadMessageText, ViewModel.ModelDownloadMessage);
            ModelDownloadProgressBar.Value =
                ViewModel.ModelDownloadProgress;
            ModelDownloadProgressBar.Visibility =
                ViewModel.IsModelDownloadRunning
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            ModelDownloadProgressBar.IsIndeterminate =
                ViewModel.IsModelDownloadRunning &&
                ViewModel.ModelDownloadProgress == 0;
            QualityStatusText.Text = ViewModel.QualityStatus;
            MaximumTagsNumberBox.Maximum =
                profile.MaximumSupportedTags;
            MaximumTagsNumberBox.Value =
                ViewModel.MaximumTags;
            MaximumTagsNumberBox.IsEnabled = isProfileEditable;
            ConfidenceNumberBox.Value =
                ViewModel.ConfidencePercent;
            ConfidenceNumberBox.IsEnabled =
                isProfileEditable && !profile.UsesFixedThresholds;
            ConfidenceNumberBox.Visibility =
                profile.UsesFixedThresholds || isTinyClip
                    ? Visibility.Collapsed
                    : Visibility.Visible;
            TinyClipOpennessPanel.Visibility =
                isTinyClip ? Visibility.Visible : Visibility.Collapsed;
            TinyClipOpennessSlider.Value = ViewModel.TinyClipOpenness;
            TinyClipOpennessSlider.IsEnabled = isProfileEditable;
            ConfidenceNumberBox.Header = ResourceStrings.Get(
                isTinyClip ? "SettingsMinSimilarity" : "SettingsMinConfidence");
            AutomationProperties.SetName(
                ConfidenceNumberBox,
                ResourceStrings.Get(isTinyClip ? "SettingsMinSimilarityName" : "SettingsMinConfidenceName"));
            TinyClipLimitationsText.Visibility =
                isTinyClip
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            TaggingBehaviorHelpText.Text = ResourceStrings.Get(
                profile.UsesFixedThresholds ? "SettingsFixedTaggingHelp" : "SettingsTaggingHelp");
            CalibratedThresholdsText.Visibility =
                calibratedThresholdsVisibility;
            BenchmarkScoreHelpText.Visibility = calibratedThresholdsVisibility;
            BinaryDetectionThresholdsText.Visibility =
                binaryTagMaskVisibility;
            BinaryDetectionScoreHelpText.Visibility =
                binaryTagMaskVisibility;
            ModelDirectoryText.Text = ViewModel.ModelDirectory;
            ChooseModelDirectoryButton.IsEnabled =
                !ViewModel.IsModelDownloadRunning &&
                !ViewModel.IsModelImportRunning;
            ResetModelDirectoryButton.IsEnabled =
                !ViewModel.IsModelDownloadRunning &&
                !ViewModel.IsModelImportRunning;
            SetLiveStatus(AutoTaggingStatusText, ViewModel.AutoTaggingStatus);
            AutoTaggingProgress.Visibility =
                ViewModel.IsAutoTaggingRunning
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            AutoTaggingProgress.IsIndeterminate =
                ViewModel.IsAutoTaggingRunning &&
                ViewModel.AutoTaggingTotal == 0;
            if (ViewModel.AutoTaggingTotal > 0)
            {
                AutoTaggingProgress.Value =
                    100d * ViewModel.AutoTaggingProcessed /
                    ViewModel.AutoTaggingTotal;
            }

            RunBenchmarkButton.IsEnabled =
                !ViewModel.IsBenchmarkRunning &&
                !ViewModel.IsModelImportRunning &&
                !ViewModel.IsModelDownloadRunning;
            BenchmarkProgressRing.IsActive =
                ViewModel.IsBenchmarkRunning;
            BenchmarkProgressRing.Visibility =
                ViewModel.IsBenchmarkRunning
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            BenchmarkFolderText.Text =
                ViewModel.BenchmarkFolder;
            SetLiveStatus(BenchmarkSummaryText, ViewModel.BenchmarkSummary);
            ApproveProfileButton.IsEnabled =
                !ViewModel.IsBenchmarkRunning &&
                !ViewModel.IsModelImportRunning &&
                !ViewModel.IsModelDownloadRunning &&
                (ViewModel.ModelDownloadStatus.StartsWith(
                     "Imported", StringComparison.Ordinal) ||
                 ViewModel.ModelDownloadStatus.StartsWith(
                     "Downloaded", StringComparison.Ordinal));
            var requiresImport = profile.RequiresLocalImport;
            var supportsLocalImport = requiresImport ||
                profile.ManifestUri is not null;
            var supportsDownload = profile.ManifestUri is not null ||
                profile.ModelAsset.DownloadUri is not null &&
                profile.LabelsAsset.DownloadUri is not null;
            DownloadModelAssetsButton.Visibility = supportsDownload
                ? Visibility.Visible
                : Visibility.Collapsed;
            DownloadModelAssetsButton.IsEnabled =
                supportsDownload &&
                !ViewModel.IsModelDownloadRunning &&
                !ViewModel.IsModelImportRunning &&
                !ViewModel.IsBenchmarkRunning &&
                !ViewModel.IsAutoTaggingRunning;
            CancelModelDownloadButton.Visibility =
                ViewModel.IsModelDownloadRunning
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            ImportModelAssetsButton.Visibility =
                supportsLocalImport
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            ImportModelAssetsButton.Content = ResourceStrings.Format("SettingsImportModelFiles", profile.DisplayName);
            ImportModelAssetsButton.IsEnabled =
                supportsLocalImport &&
                !ViewModel.IsModelImportRunning &&
                !ViewModel.IsBenchmarkRunning &&
                !ViewModel.IsModelDownloadRunning &&
                !ViewModel.IsAutoTaggingRunning;
            ModelImportProgressRing.IsActive =
                ViewModel.IsModelImportRunning;
            ModelImportProgressRing.Visibility =
                ViewModel.IsModelImportRunning
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            ModelImportInfoBar.Title = ResourceStrings.Format(
                supportsDownload ? "SettingsDownloadOrImportTitle" : "SettingsLocalModelFilesTitle",
                profile.DisplayName);
            ModelImportInfoBar.Message =
                ViewModel.ModelImportMessage;
            ModelImportInfoBar.Severity =
                ViewModel.ModelImportHasError
                    ? InfoBarSeverity.Error
                    : InfoBarSeverity.Informational;
            UpdateModelImportFeedback();
            ModelSetupLink.NavigateUri =
                AutoTagModelCatalog.ModelSetupInstructionsUri;
            ModelSourceLink.NavigateUri =
                AutoTagModelCatalog.SourceUriFor(profile.Id);
            DeleteSelectedModelButton.IsEnabled =
                !ViewModel.IsAutoTaggingRunning &&
                !ViewModel.IsBenchmarkRunning &&
                !ViewModel.IsModelImportRunning &&
                !ViewModel.IsModelDownloadRunning;
            DeleteAllModelsButton.IsEnabled =
                !ViewModel.IsAutoTaggingRunning &&
                !ViewModel.IsBenchmarkRunning &&
                !ViewModel.IsModelImportRunning &&
                !ViewModel.IsModelDownloadRunning;
            RemoveAutoTagsButton.IsEnabled =
                ViewModel.CanStartIndexMaintenance &&
                !ViewModel.IsBenchmarkRunning &&
                !ViewModel.IsModelImportRunning &&
                !ViewModel.IsModelDownloadRunning;
            HierarchyCleanupButton.IsEnabled = ViewModel.CanStartIndexMaintenance;
            SetLiveStatus(HierarchyCleanupStatusText, ViewModel.HierarchyTagCleanupStatus);
            var hierarchyCleanupVisibility = ViewModel.IsHierarchyTagCleanupRunning
                ? Visibility.Visible
                : Visibility.Collapsed;
            CancelHierarchyCleanupButton.Visibility = hierarchyCleanupVisibility;
            HierarchyCleanupProgressBar.Visibility = hierarchyCleanupVisibility;
            HierarchyCleanupProgressBar.Value = ViewModel.HierarchyTagCleanupProgress;
        }
        finally
        {
            _isUpdatingDisplay = false;
        }
    }

    private async void OnCheckLibraryIndex(object sender, RoutedEventArgs e)
    {
        if (ViewModel is { CanStartIndexMaintenance: true } viewModel)
            await viewModel.CheckLibraryIndexCommand.ExecuteAsync(null);
    }

    private async void OnRepairLibraryIndex(
        object sender,
        RoutedEventArgs e)
    {
        if (ViewModel is not { CanStartIndexMaintenance: true } viewModel ||
            !await ConfirmAsync(
                LibraryIndexMaintenanceStrings.Get(
                    "IndexMaintenanceConfirmTitle"),
                LibraryIndexMaintenanceStrings.Get(
                    "IndexMaintenanceConfirmMessage"),
                LibraryIndexMaintenanceStrings.Get(
                    "IndexMaintenanceConfirmPrimary")) ||
            !viewModel.CanStartIndexMaintenance)
        {
            return;
        }

        await viewModel.RepairLibraryIndexCommand.ExecuteAsync(null);
        if (App.ViewModel is not null)
        {
            await App.ViewModel.RefreshAfterIndexAsync();
        }
    }

    private async void OnSaveIndexBackup(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not { CanStartIndexMaintenance: true } viewModel)
            return;

        await viewModel.SaveIndexBackupCommand.ExecuteAsync(PickIndexBackupFolderAsync);
    }

    private static async Task<string?> PickIndexBackupFolderAsync()
    {
        var folder = await App.FolderPickerService.PickFolderAsync(
            Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary);
        if (folder is null)
            return null;

        await App.LibraryInitialization;
        return folder.Path;
    }

    private async void OnCheckIndexBackup(object sender, RoutedEventArgs e)
    {
        if (ViewModel is { CanStartIndexMaintenance: true } viewModel)
            await viewModel.CheckIndexBackupCommand.ExecuteAsync(PickIndexBackupFileAsync);
    }

    private async Task<string?> PickIndexBackupFileAsync()
    {
        var picker = new FileOpenPicker(XamlRoot.ContentIslandEnvironment.AppWindowId)
        {
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary
        };
        picker.FileTypeFilter.Add(".db");
        picker.FileTypeFilter.Add(".partial");
        return (await picker.PickSingleFileAsync())?.Path;
    }

    private void OnCancelIndexMaintenance(
        object sender,
        RoutedEventArgs e)
    {
        ViewModel?.CancelIndexMaintenanceCommand.Execute(null);
    }

    private async void OnClose(object sender, RoutedEventArgs e)
    {
        await App.ViewModel.RefreshTagsTreeAsync();
        ViewModel?.CloseCommand.Execute(null);
    }

    private void OnAutoTaggingToggled(
        object sender,
        RoutedEventArgs e)
    {
        if (!_isUpdatingDisplay && ViewModel is not null)
        {
            ViewModel.IsAutoTaggingEnabled =
                AutoTaggingToggle.IsOn;
        }
    }

    private void OnModelProfileChanged(
        object sender,
        SelectionChangedEventArgs e)
    {
        if (!_isUpdatingDisplay &&
            ViewModel is not null &&
            ModelProfileCombo.SelectedItem is
                AutoTagModelDefinition profile)
        {
            ViewModel.SelectProfile(profile.Id);
        }
    }

    private void OnMaximumTagsChanged(
        NumberBox sender,
        NumberBoxValueChangedEventArgs args)
    {
        if (!_isUpdatingDisplay &&
            ViewModel is not null &&
            !ViewModel.IsBenchmarkRunning &&
            !ViewModel.IsModelImportRunning &&
            !double.IsNaN(args.NewValue))
        {
            ViewModel.MaximumTags = (int)args.NewValue;
        }
    }

    private void OnConfidenceChanged(
        NumberBox sender,
        NumberBoxValueChangedEventArgs args)
    {
        if (!_isUpdatingDisplay &&
            ViewModel is not null &&
            !ViewModel.IsBenchmarkRunning &&
            !ViewModel.IsModelImportRunning &&
            !ViewModel.SelectedProfile.UsesFixedThresholds &&
            !double.IsNaN(args.NewValue))
        {
            ViewModel.ConfidencePercent = args.NewValue;
        }
    }

    private void OnTinyClipOpennessChanged(
        object sender,
        RangeBaseValueChangedEventArgs args)
    {
        if (!_isUpdatingDisplay &&
            ViewModel is not null &&
            !ViewModel.IsBenchmarkRunning &&
            !ViewModel.IsModelImportRunning)
        {
            ViewModel.TinyClipOpenness = args.NewValue;
        }
    }

    private void OnToggleBenchmark(
        KeyboardAccelerator sender,
        KeyboardAcceleratorInvokedEventArgs args)
    {
        if (ViewModel?.IsOpen != true) return;

        BenchmarkSection.IsExpanded = !BenchmarkSection.IsExpanded;
        BenchmarkSection.StartBringIntoView();
        if (BenchmarkSection.IsExpanded)
            RunBenchmarkButton.Focus(FocusState.Keyboard);
        args.Handled = true;
    }

    private async void OnChooseModelDirectory(
        object sender,
        RoutedEventArgs e)
    {
        var folder = await App.FolderPickerService.PickFolderAsync();
        if (folder is not null)
        {
            ViewModel?.SetModelDirectory(folder.Path);
        }
    }

    private void OnResetModelDirectory(
        object sender,
        RoutedEventArgs e)
    {
        ViewModel?.ResetModelDirectory();
    }

    private async void OnImportModelAssets(
        object sender,
        RoutedEventArgs e)
    {
        var folder = await App.FolderPickerService.PickFolderAsync(
            Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary);
        if (folder is not null && ViewModel is not null)
        {
            await ViewModel.ImportSelectedModelAssetsAsync(folder.Path);
        }
    }

    private async void OnDownloadModelAssets(
        object sender,
        RoutedEventArgs e)
    {
        if (ViewModel is not null)
        {
            await ViewModel.DownloadSelectedModelAssetsAsync();
        }
    }

    private void OnCancelModelDownload(
        object sender,
        RoutedEventArgs e)
    {
        ViewModel?.CancelModelDownload();
    }

    private async void OnDeleteSelectedModel(
        object sender,
        RoutedEventArgs e)
    {
        if (ViewModel is null ||
            !await ConfirmAsync(
                ResourceStrings.Get("SettingsDeleteModelTitle"),
                ResourceStrings.Get("SettingsDeleteModelMessage"),
                ResourceStrings.Get("SettingsDeleteModelPrimary")))
        {
            return;
        }

        await ViewModel.DeleteSelectedModelAssetsAsync();
    }

    private async void OnCleanupHierarchicalTags(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null ||
            !await ConfirmAsync(
                LibraryIndexMaintenanceStrings.Get("HierarchyCleanupConfirmTitle"),
                LibraryIndexMaintenanceStrings.Get("HierarchyCleanupConfirmMessage"),
                LibraryIndexMaintenanceStrings.Get("HierarchyCleanupConfirmPrimary")))
            return;
        await App.ViewModel.CleanupHierarchicalTagsAsync();
    }

    private void OnCancelHierarchicalTagCleanup(object sender, RoutedEventArgs e) =>
        App.ViewModel.CancelHierarchicalTagCleanup();

    private async void OnRemoveAutoTags(
        object sender,
        RoutedEventArgs e)
    {
        if (ViewModel is null ||
            !await ConfirmAsync(
                ResourceStrings.Get("SettingsRemoveAutoTagsTitle"),
                ResourceStrings.Get("SettingsRemoveAutoTagsMessage"),
                ResourceStrings.Get("SettingsRemoveAutoTagsPrimary")))
        {
            return;
        }

        await App.ViewModel.RemoveAllAutomaticTagsAsync();
    }

    private async void OnDeleteAllModels(
        object sender,
        RoutedEventArgs e)
    {
        if (ViewModel is null ||
            !await ConfirmAsync(
                ResourceStrings.Get("SettingsDeleteAllModelsTitle"),
                ResourceStrings.Get("SettingsDeleteAllModelsMessage"),
                ResourceStrings.Get("SettingsDeleteAllModelsPrimary")))
        {
            return;
        }

        await ViewModel.DeleteAllModelAssetsAsync();
    }

    private async void OnRunBenchmark(
        object sender,
        RoutedEventArgs e)
    {
        var folder = await App.FolderPickerService.PickFolderAsync();
        if (folder is not null && ViewModel is not null)
        {
            await ViewModel.RunBenchmarkAsync(folder.Path);
        }
    }

    private async void OnRunImageBenchmark(
        object sender,
        RoutedEventArgs e)
    {
        if (App.ViewModel is not null)
        {
            await App.ViewModel.RunBenchmarkCommand.ExecuteAsync(null);
        }
    }

    private void OnApproveProfile(
        object sender,
        RoutedEventArgs e)
    {
        ViewModel?.ApproveSelectedProfile();
    }

    private async Task<bool> ConfirmAsync(
        string title,
        string message,
        string primaryButtonText)
    {
        var result = await DialogService.Instance.ConfirmDestructiveAsync(
            this, title, message, primaryButtonText, ResourceStrings.Get("SettingsCancelConfirmation"));
        return result == ContentDialogResult.Primary;
    }
}
