// Copyright (c) Duncan Lawler. All Rights Reserved.

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using PhotoLibrarian.Core.Models;
using PhotoLibrarian.ML.Services;
using PhotoLibrarian.Services;
using PhotoLibrarian.ViewModels;

namespace PhotoLibrarian.Views;

public sealed partial class MetadataPanel
{
    private long[]? _tagSetupSelection;
    private int _announcedSetupProgress = -1;

    private async void OnSuggestTagsClick(object sender, RoutedEventArgs e)
    {
        var images = GetSelectedTagPhotos();
        if (images.Length == 0)
            return;

        var settings = App.ViewModel.Settings;
        var policy = settings.CurrentAutoTaggingSettings;
        settings.RefreshModelAssetsForSelectedReview();
        if (policy.IsProfileApproved && policy.CanTryOnSelection &&
            settings.ModelAssetsOnDisk == AutoTagDownloadState.Downloaded &&
            settings.VerifiedModelAssets != AutoTagAssetAvailability.Invalid &&
            !settings.IsModelSetupBusy)
        {
            await StartTagReviewAsync(images, policy, isTrial: false);
        }
        else
        {
            ShowTagSetup(images);
        }
    }

    private ImageEntry[] GetSelectedTagPhotos()
    {
        var grid = App.ViewModel.ImageGrid;
        return grid.SelectedImages.Count > 0
            ? grid.SelectedImages
                .Where(image => image.Entry.MediaType == MediaType.Image)
                .Select(image => image.Entry)
                .ToArray()
            : grid.SelectedImage is { Entry.MediaType: MediaType.Image } selected
                ? [selected.Entry]
                : [];
    }

    private bool TagSetupSelectionIsCurrent() => _tagSetupSelection is not null &&
        _tagSetupSelection.SequenceEqual(GetSelectedTagPhotos().Select(image => image.Id).Order());

    private void ShowTagSetup(ImageEntry[] images)
    {
        _tagSetupSelection = images.Select(image => image.Id).Order().ToArray();
        UpdateTagSetupDisplay();
        FocusTagSetupAction();
    }

    private void FocusTagSetupAction()
    {
        if (!TryTagsButton.Focus(FocusState.Programmatic) &&
            !VerifyTagFilesButton.Focus(FocusState.Programmatic) &&
            !DownloadTagFilesButton.Focus(FocusState.Programmatic) &&
            !ImportTagFilesButton.Focus(FocusState.Programmatic) &&
            !CancelTagSetupButton.Focus(FocusState.Programmatic))
            TagManuallyButton.Focus(FocusState.Programmatic);
    }

    private void CloseTagSetup()
    {
        _tagSetupSelection = null;
        _announcedSetupProgress = -1;
        SuggestTagsSetup.Visibility = Visibility.Collapsed;
        SuggestTagsSetupStatus.Text = "";
    }

    private void OnTagSetupPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_tagSetupSelection is not null &&
            e.PropertyName is nameof(SettingsViewModel.ModelDownloadMessage) or
                nameof(SettingsViewModel.VerifiedModelAssets) or nameof(SettingsViewModel.ModelAssetsOnDisk) or
                nameof(SettingsViewModel.IsModelDownloadRunning) or nameof(SettingsViewModel.IsModelImportRunning) or
                nameof(SettingsViewModel.IsModelVerificationRunning) or nameof(SettingsViewModel.IsAutoTaggingRunning) or
                nameof(SettingsViewModel.IsBenchmarkRunning) or nameof(SettingsViewModel.ModelDirectory) or
                nameof(SettingsViewModel.SelectedProfileId) or nameof(SettingsViewModel.IsSelectedProfileApproved))
            DispatcherQueue.TryEnqueue(UpdateTagSetupDisplay);
    }

    private void UpdateTagSetupDisplay()
    {
        if (!TagSetupSelectionIsCurrent())
            return;

        var settings = App.ViewModel.Settings;
        var policy = settings.CurrentAutoTaggingSettings;
        var supported = policy.CanTryOnSelection;
        var ready = settings.VerifiedModelAssets == AutoTagAssetAvailability.Ready;
        var canPrepare = supported && settings.CanPrepareModel;
        var busy = supported && settings.IsModelSetupBusy;
        var canVerify = settings.ModelAssetsOnDisk == AutoTagDownloadState.Downloaded;
        var canDownload = supported && settings.SupportsModelDownload && !ready;
        var canImport = supported && settings.SupportsModelImport && !ready;

        SuggestTagsSetup.Visibility = Visibility.Visible;
        SuggestTagsSetupText.Text = !supported
            ? ResourceStrings.Get("TagModelProfileUnavailable")
            : ResourceStrings.Format("TagModelSetupIntro", settings.SelectedProfile.DisplayName);
        if (canDownload)
            SuggestTagsSetupText.Text += "\n\n" + settings.ModelDownloadDisclosure;
        else if (canImport)
            SuggestTagsSetupText.Text += "\n\n" + settings.ModelImportMessage;

        VerifyTagFilesButton.Visibility = canPrepare && canVerify && !ready
            ? Visibility.Visible : Visibility.Collapsed;
        DownloadTagFilesButton.Visibility = canPrepare && canDownload
            ? Visibility.Visible : Visibility.Collapsed;
        DownloadTagFilesButton.Content = settings.ModelDownloadActionText;
        ImportTagFilesButton.Visibility = canPrepare && canImport
            ? Visibility.Visible : Visibility.Collapsed;
        TryTagsButton.Visibility = supported && ready && !busy
            ? Visibility.Visible : Visibility.Collapsed;
        CancelTagSetupButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        DismissTagSetupButton.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        SuggestTagsSetupProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        SuggestTagsSetupProgress.Value = settings.IsModelDownloadRunning ? settings.ModelDownloadProgress : 0;
        SuggestTagsSetupProgress.IsIndeterminate = SuggestTagsSetupProgress.Value == 0;

        var message = supported ? settings.ModelDownloadMessage : "";
        if (supported && string.IsNullOrEmpty(message))
            message = canPrepare ? settings.ModelDownloadStatus : ResourceStrings.Get("TagModelSetupBusy");
        if (SuggestTagsSetupStatus.Text == message)
            return;

        SuggestTagsSetupStatus.Text = message;
        var progressStep = settings.IsModelDownloadRunning ? (int)settings.ModelDownloadProgress / 10 : -1;
        if (progressStep < 0 || _announcedSetupProgress != progressStep || settings.ModelImportHasError)
        {
            _announcedSetupProgress = progressStep;
            var peer = FrameworkElementAutomationPeer.FromElement(SuggestTagsSetupStatus) ??
                FrameworkElementAutomationPeer.CreatePeerForElement(SuggestTagsSetupStatus);
            peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }
    }

    private async void OnVerifyTagFiles(object sender, RoutedEventArgs e)
    {
        if (TagSetupSelectionIsCurrent())
            await RunTagSetupOperationAsync(App.ViewModel.Settings.VerifySelectedModelAssetsAsync());
    }

    private async void OnDownloadTagFiles(object sender, RoutedEventArgs e)
    {
        if (TagSetupSelectionIsCurrent())
            await RunTagSetupOperationAsync(App.ViewModel.Settings.DownloadSelectedModelAssetsAsync());
    }

    private async void OnImportTagFiles(object sender, RoutedEventArgs e)
    {
        if (!TagSetupSelectionIsCurrent())
            return;

        var selection = _tagSetupSelection;
        var settings = App.ViewModel.Settings;
        var profileId = settings.SelectedProfileId;
        var directory = settings.ModelDirectory;
        var folder = await App.FolderPickerService.PickFolderAsync(
            Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary);
        if (folder is not null && _tagSetupSelection == selection && TagSetupSelectionIsCurrent() &&
            settings.SelectedProfileId == profileId && settings.ModelDirectory == directory)
            await RunTagSetupOperationAsync(settings.ImportSelectedModelAssetsAsync(folder.Path));
    }

    private async Task RunTagSetupOperationAsync(Task operation)
    {
        var selection = _tagSetupSelection;
        UpdateTagSetupDisplay();
        var focusedCancel = CancelTagSetupButton.Focus(FocusState.Programmatic);
        await operation;
        if (_tagSetupSelection == selection && TagSetupSelectionIsCurrent())
        {
            var restoreFocus = focusedCancel && CancelTagSetupButton.FocusState != FocusState.Unfocused;
            UpdateTagSetupDisplay();
            if (restoreFocus)
                FocusTagSetupAction();
        }
    }

    private async void OnTryTags(object sender, RoutedEventArgs e)
    {
        if (!TagSetupSelectionIsCurrent())
            return;

        var settings = App.ViewModel.Settings;
        var policy = settings.CurrentAutoTaggingSettings;
        if (settings.VerifiedModelAssets != AutoTagAssetAvailability.Ready ||
            settings.IsModelSetupBusy || !policy.CanTryOnSelection)
            return;

        var images = GetSelectedTagPhotos();
        CloseTagSetup();
        await StartTagReviewAsync(images, policy, isTrial: !policy.IsProfileApproved);
    }

    private async Task StartTagReviewAsync(ImageEntry[] images, AutoTaggingSettings policy, bool isTrial)
    {
        var review = App.ViewModel.AutoTagReview;
        var generation = review.OpenForImagesAsync(images, policy, isTrial);
        if (review.IsOpen && !generation.IsCompleted)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (IsLoaded && review.IsOpen)
                    SelectedTagReview.FocusInitialAction();
            });
        }
        var unavailable = await generation;
        var settings = App.ViewModel.Settings;
        var current = settings.CurrentAutoTaggingSettings;
        if (unavailable is not null && IsLoaded &&
            policy.ProfileId == current.ProfileId && policy.ModelDirectory == current.ModelDirectory &&
            images.Select(image => image.Id).Order().SequenceEqual(
                GetSelectedTagPhotos().Select(image => image.Id).Order()))
        {
            settings.RefreshModelAssetsForSelectedReview(unavailable);
            ShowTagSetup(images);
        }
    }

    private void OnCancelTagSetup(object sender, RoutedEventArgs e) =>
        App.ViewModel.Settings.CancelModelSetup();

    private void OnTagManually(object sender, RoutedEventArgs e)
    {
        CloseTagSetup();
        FocusNewTagInput();
    }

    private void OnDismissTagSetup(object sender, RoutedEventArgs e)
    {
        CloseTagSetup();
        SuggestTagsButton.Focus(FocusState.Programmatic);
    }
}
