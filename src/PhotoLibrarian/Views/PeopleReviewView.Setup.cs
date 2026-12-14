// Copyright (c) Duncan Lawler. All Rights Reserved.
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PhotoLibrarian.ML.Services;
using PhotoLibrarian.Services;
using PhotoLibrarian.ViewModels;
using System.ComponentModel;

namespace PhotoLibrarian.Views;

public sealed partial class PeopleReviewView
{
    private bool _peopleSetupDialogOpen;

    private void OnPeopleSetupChanged(object? sender, PropertyChangedEventArgs e) => RefreshPeopleSetup();

    private void RefreshPeopleSetup()
    {
        if (PeopleSuggestionsNotice is null)
            return;

        var setup = App.ViewModel.PeopleSuggestions;
        ReviewEmptyState.Visibility =
            setup is { IsEnabled: true, ModelState: PeopleModelState.Ready, ScanState: PeopleScanState.Complete }
            && ViewModel.Groups.Count == 0 && !ViewModel.IsBusy
                ? Visibility.Visible : Visibility.Collapsed;
        if (!ViewModel.IsOpen || !IsReviewMode || setup is null)
        {
            FeedbackService.Instance.Dismiss(PeopleSuggestionsNotice);
            return;
        }

        var action = GetPeopleSetupAction(setup);
        var messageKey = setup.ModelState switch
        {
            PeopleModelState.Ready when !setup.IsEnabled => "PeopleModelsReady",
            PeopleModelState.Ready => $"PeopleScan{setup.ScanState}",
            PeopleModelState.Unchecked or PeopleModelState.Checking => "PeopleModelsChecking",
            _ => $"PeopleModels{setup.ModelState}"
        };
        var message = setup.ModelState switch
        {
            PeopleModelState.Downloading or PeopleModelState.Importing =>
                ResourceStrings.Format(messageKey, setup.VerifiedThisRun),
            PeopleModelState.InvalidImport => ResourceStrings.Format(
                messageKey, string.Join(", ", FaceModelCatalog.All.Select(model => model.FileName))),
            _ => ResourceStrings.Get(messageKey)
        };
        var severity = setup.PreferenceError || setup.ModelState is
            PeopleModelState.CannotConnect or PeopleModelState.DownloadFailed or PeopleModelState.InvalidDownload
            or PeopleModelState.InvalidImport or PeopleModelState.FileError ||
            setup.ScanState == PeopleScanState.Failed
                ? FeedbackSeverity.Warning : FeedbackSeverity.Informational;
        FeedbackService.Instance.Show(PeopleSuggestionsNotice, severity,
            setup.PreferenceError ? ResourceStrings.Format("PeoplePreferenceError", message) : message);
        PeopleModelProgress.IsActive = setup.IsTransferring;
        PeopleModelProgress.Visibility = setup.IsTransferring ? Visibility.Visible : Visibility.Collapsed;
        PeopleSuggestionsAction.Visibility = action is null ? Visibility.Collapsed : Visibility.Visible;
        if (action is not null)
            PeopleSuggestionsAction.Content = ResourceStrings.Get(action);
        PeopleModelImport.Visibility = action is "PeopleDownloadModels" or "PeopleRetryDownload" or "PeopleCheckModels"
            ? Visibility.Visible : Visibility.Collapsed;
        PeopleSuggestionsOff.Content = ResourceStrings.Get("PeopleTurnOffSuggestions");
        PeopleSuggestionsOff.Visibility = setup.IsEnabled && action != "PeopleTurnOffSuggestions"
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string? GetPeopleSetupAction(PeopleSuggestionsViewModel setup) => setup.ModelState switch
    {
        PeopleModelState.Unchecked or PeopleModelState.Checking => null,
        PeopleModelState.Ready when !setup.IsEnabled => "PeopleTurnOnSuggestions",
        PeopleModelState.Ready when setup.ScanState == PeopleScanState.ModelsUnavailable => "PeopleResumeScan",
        PeopleModelState.Ready when setup.ScanState == PeopleScanState.Failed => "PeopleRetryScan",
        PeopleModelState.Ready => "PeopleTurnOffSuggestions",
        PeopleModelState.Downloading or PeopleModelState.Importing => "PeopleCancelSetup",
        PeopleModelState.FileError => "PeopleCheckModels",
        PeopleModelState.Missing or PeopleModelState.InvalidImport => "PeopleDownloadModels",
        _ => "PeopleRetryDownload"
    };

    private async void OnPeopleSuggestionsAction(object sender, RoutedEventArgs e)
    {
        if (App.ViewModel.PeopleSuggestions is not { } setup)
            return;

        if (setup.IsTransferring)
        {
            setup.CancelTransfer();
            return;
        }

        if (_peopleSetupDialogOpen)
            return;

        switch (GetPeopleSetupAction(setup))
        {
            case "PeopleTurnOnSuggestions":
                setup.SetEnabled(true);
                break;
            case "PeopleTurnOffSuggestions":
                setup.SetEnabled(false);
                break;
            case "PeopleResumeScan":
            case "PeopleRetryScan":
                setup.RetryScan();
                break;
            case "PeopleCheckModels":
                await setup.CheckModelsAsync();
                break;
            case "PeopleDownloadModels":
            case "PeopleRetryDownload":
                await ConfirmPeopleDownloadAsync(setup);
                break;
        }
    }

    private async Task ConfirmPeopleDownloadAsync(PeopleSuggestionsViewModel setup)
    {
        _peopleSetupDialogOpen = true;
        try
        {
            var approved = setup.MissingModels;
            if (!ViewModel.IsOpen || approved.Count == 0)
                return;

            var sizeMb = approved.Sum(model => model.SizeBytes) / 1_000_000d;
            var choice = await DialogService.Instance.ConfirmAsync(
                PeopleSuggestionsAction, ResourceStrings.Get("PeopleDownloadTitle"),
                new TextBlock
                {
                    Text = ResourceStrings.Format("PeopleDownloadConsent", sizeMb),
                    TextWrapping = TextWrapping.Wrap
                },
                ResourceStrings.Get("PeopleDownloadButton"), ResourceStrings.Get("PeopleNotNow"),
                ContentDialogButton.Close);
            if (choice == ContentDialogResult.Primary && ViewModel.IsOpen)
                await setup.DownloadAsync(approved);
        }
        catch (Exception exception)
        {
            await ShowErrorAsync(ResourceStrings.Get("PeopleSetupError"), exception);
        }
        finally
        {
            _peopleSetupDialogOpen = false;
        }
    }

    private async void OnPeopleModelImport(object sender, RoutedEventArgs e)
    {
        if (_peopleSetupDialogOpen || App.ViewModel.PeopleSuggestions is not { } setup)
            return;

        _peopleSetupDialogOpen = true;
        try
        {
            var folder = await App.FolderPickerService.PickFolderAsync();
            if (folder is not null && ViewModel.IsOpen)
                await setup.ImportAsync(folder.Path);
        }
        catch (Exception exception)
        {
            await ShowErrorAsync(ResourceStrings.Get("PeopleSetupError"), exception);
        }
        finally
        {
            _peopleSetupDialogOpen = false;
        }
    }

    private void OnPeopleSuggestionsOff(object sender, RoutedEventArgs e) =>
        App.ViewModel.PeopleSuggestions?.SetEnabled(false);
}
