// Copyright (c) Duncan Lawler. All Rights Reserved.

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
    private bool _isBenchmarkVisible;
    private bool _focusInitialControlOnLoad;
    private bool _focusIndexMaintenanceOnLoad;

    public SettingsPanel()
    {
        InitializeComponent();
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

        DispatcherQueue.TryEnqueue(() =>
        {
            if (ViewModel?.IsOpen != true) return;
            CheckLibraryIndexButton.StartBringIntoView();
            CheckLibraryIndexButton.Focus(FocusState.Programmatic);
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
        if (!MapProviderCombo.Focus(FocusState.Programmatic))
            CloseSettingsButton.Focus(FocusState.Programmatic);
    }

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
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            PhotoLibrarian.Diagnostics.DebugLog.WriteLine($"[MAP] Could not save preferences: {ex.Message}");
            App.ViewModel.StatusText = MapStrings.Format("MapProviderSaveFailed", ex.Message);
            UpdateDisplay();
        }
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
            if (IndexMaintenanceStatusText.Text != ViewModel.IndexMaintenanceStatus)
            {
                IndexMaintenanceStatusText.Text = ViewModel.IndexMaintenanceStatus;
                var peer = FrameworkElementAutomationPeer.FromElement(IndexMaintenanceStatusText) ??
                    FrameworkElementAutomationPeer.CreatePeerForElement(IndexMaintenanceStatusText);
                peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
            }
            AutoTaggingToggle.IsOn =
                ViewModel.IsAutoTaggingEnabled;
            AutoTaggingToggle.IsEnabled =
                ViewModel.IsSelectedProfileApproved;
            ModelProfileCombo.SelectedItem =
                ViewModel.Profiles.First(candidate =>
                    candidate.Id == ViewModel.SelectedProfileId);
            ModelProfileCombo.IsEnabled = isProfileEditable;
            ModelPurposeText.Text = ViewModel.ModelPurpose;
            ModelSizeText.Text =
                ResourceStrings.Format("ModelDownloadSize", ViewModel.ModelDownloadSize);
            ModelDownloadStatusText.Text =
                ViewModel.ModelDownloadStatus;
            if (string.IsNullOrEmpty(ViewModel.ModelDownloadMessage))
            {
                FeedbackService.Instance.Dismiss(ModelDownloadInfoBar);
            }
            else
            {
                FeedbackService.Instance.Show(
                    ModelDownloadInfoBar,
                    ViewModel.ModelDownloadHasError ? FeedbackSeverity.Error : FeedbackSeverity.Informational,
                    ViewModel.ModelDownloadMessage);
            }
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
            ConfidenceNumberBox.Header = isTinyClip
                ? "Minimum cosine similarity (%)"
                : "Minimum confidence (%)";
            AutomationProperties.SetName(
                ConfidenceNumberBox,
                isTinyClip
                    ? "Minimum TinyCLIP cosine similarity percentage"
                    : "Minimum confidence percentage");
            TinyClipLimitationsText.Visibility =
                isTinyClip
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            TaggingBehaviorHelpText.Text =
                profile.UsesFixedThresholds
                    ? "Changing the maximum tag count clears trust. Review and trust the profile again to enable automatic tagging."
                    : "Changing either value clears trust. Review and trust the profile again to enable automatic tagging.";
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
            AutoTaggingStatusText.Text =
                ViewModel.AutoTaggingStatus;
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
            BenchmarkSummaryText.Text =
                ViewModel.BenchmarkSummary;
            ApproveProfileButton.IsEnabled =
                !ViewModel.IsBenchmarkRunning &&
                !ViewModel.IsModelImportRunning &&
                !ViewModel.IsModelDownloadRunning &&
                (ViewModel.ModelDownloadStatus.StartsWith(
                     "Imported", StringComparison.Ordinal) ||
                 ViewModel.ModelDownloadStatus.StartsWith(
                     "Downloaded", StringComparison.Ordinal));
            var hasHostedDownload = profile.ManifestUri is not null;
            var supportsLocalImport = hasHostedDownload || profile.RequiresLocalImport;
            var supportsDownload = hasHostedDownload ||
                profile.ModelAsset.DownloadUri is not null &&
                profile.LabelsAsset.DownloadUri is not null;
            DownloadModelAssetsButton.Content = ResourceStrings.Get(
                hasHostedDownload ? "GetLatestModel" : "DownloadLegacyModel");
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
            if (supportsLocalImport)
            {
                FeedbackService.Instance.Show(
                    ModelImportInfoBar,
                    ViewModel.ModelImportHasError ? FeedbackSeverity.Error : FeedbackSeverity.Informational,
                    ViewModel.ModelImportMessage);
            }
            else
            {
                FeedbackService.Instance.Dismiss(ModelImportInfoBar);
            }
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
            HierarchyCleanupStatusText.Text = ViewModel.HierarchyTagCleanupStatus;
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
        _isBenchmarkVisible = !_isBenchmarkVisible;
        BenchmarkSection.Visibility = _isBenchmarkVisible
            ? Visibility.Visible
            : Visibility.Collapsed;
        BenchmarkDivider.Visibility = BenchmarkSection.Visibility;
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
                "Delete selected model?",
                "The selected profile's managed model and vocabulary files will be deleted. Imported source files are not changed.",
                "Delete"))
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
                "Remove all automatic tags?",
                "Automatic tagging will be turned off and every generated Auto tag will be removed from the library. Manual, imported, and metadata tags will not be changed.",
                "Remove automatic tags"))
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
                "Delete all model downloads?",
                "All automatic-tagging model assets in the current model location will be deleted. Imported source files, other files, and previous model locations are not changed.",
                "Delete all"))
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
            this, title, message, primaryButtonText, "Cancel");
        return result == ContentDialogResult.Primary;
    }
}
