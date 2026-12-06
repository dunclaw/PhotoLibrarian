// Copyright (c) Duncan Lawler. All Rights Reserved.

using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PhotoLibrarian.Core.Services;
using PhotoLibrarian.Services;

namespace PhotoLibrarian.Views;

public sealed partial class MetadataPanel
{
    private bool _isGeotagDialogOpen;
    private long _geotagMenuSelectionRevision = -1;

    private void OnGeotagMenuOpening(object? sender, object args)
    {
        _geotagMenuSelectionRevision = _displayedGeotagSelectionRevision;
        var viewModel = ViewModel;
        var selectionReady = viewModel is { HasImage: true, CanEditGeotag: true } &&
            viewModel.GeotagSelectionRevision == _geotagMenuSelectionRevision &&
            !_isSavingGeotag && !_isGeotagDialogOpen;
        GeotagCopyLocation.IsEnabled = selectionReady &&
            viewModel?.CanCopyGeotag(_geotagMenuSelectionRevision) == true;
        GeotagApplyCopiedLocation.IsEnabled = selectionReady && viewModel?.CopiedGeotag is not null;
    }

    private void OnGeotagCopyLocationClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } viewModel)
            return;

        if (_geotagMenuSelectionRevision != viewModel.GeotagSelectionRevision)
            App.ViewModel.StatusText = ResourceStrings.Get("GeotagSelectionChanged");
        else if (_isSavingGeotag)
            App.ViewModel.StatusText = ResourceStrings.Get("GeotagBusy");
        else
            App.ViewModel.StatusText = ResourceStrings.Get(viewModel.TryCopyGeotag(_geotagMenuSelectionRevision)
                ? "GeotagLocationCopied" : "GeotagNoLocationToCopy");
    }

    private async void OnGeotagApplyCopiedLocationClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel?.CopiedGeotag is { } point)
            await ShowGeotagConfirmationAsync(target => new MapGeotagDialog(target, point));
    }

    private async void OnGeotagPasteMapLinkClick(object sender, RoutedEventArgs e) =>
        await ShowGeotagConfirmationAsync(target => new MapGeotagDialog(
            target, MapLinkService.GetBrowseUri(App.ViewModel.Settings.MapProvider), LaunchMapInBrowserAsync));

    private async Task ShowGeotagConfirmationAsync(Func<string, MapGeotagDialog> createDialog)
    {
        if (ViewModel is not { HasImage: true, CanEditGeotag: true } viewModel ||
            XamlRoot is not { } root || _isGeotagDialogOpen)
            return;

        var selectionRevision = _geotagMenuSelectionRevision;
        if (selectionRevision != viewModel.GeotagSelectionRevision)
        {
            App.ViewModel.StatusText = ResourceStrings.Get("GeotagSelectionChanged");
            return;
        }

        if (_isSavingGeotag)
        {
            App.ViewModel.StatusText = ResourceStrings.Get("GeotagBusy");
            return;
        }

        var target = viewModel.IsMultiSelect
            ? ResourceStrings.Format("GeotagPasteMapTargetMultiple", viewModel.SelectionCount)
            : ResourceStrings.Format("GeotagPasteMapTargetSingle", viewModel.FileName);

        _isGeotagDialogOpen = true;
        try
        {
            var dialog = createDialog(target);
            dialog.XamlRoot = root;
            dialog.RequestedTheme = ActualTheme;
            GeoCoordinate? approvedPoint = await dialog.ShowAsync() == ContentDialogResult.Primary
                ? dialog.Point : null;

            if (_isSavingGeotag)
            {
                if (approvedPoint.HasValue)
                    App.ViewModel.StatusText = ResourceStrings.Get("GeotagBusy");
                return;
            }

            await ApplyGeotagAsync(viewModel, approvedPoint, selectionRevision, fromPreview: true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or COMException)
        {
            App.ViewModel.StatusText = ResourceStrings.Format("GeotagDialogError", exception.Message);
        }
        finally
        {
            _isGeotagDialogOpen = false;
        }
    }

    private static async Task<string?> LaunchMapInBrowserAsync(Uri uri)
    {
        try
        {
            return await Windows.System.Launcher.LaunchUriAsync(uri)
                ? null
                : MapStrings.Get("MapLaunchFailed");
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or COMException)
        {
            PhotoLibrarian.Diagnostics.DebugLog.WriteLine($"[MAP] Could not open map: {ex.Message}");
            return MapStrings.Format("MapLaunchError", ex.Message);
        }
    }
}
