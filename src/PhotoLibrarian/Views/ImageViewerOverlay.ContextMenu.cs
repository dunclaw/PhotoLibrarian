// Copyright (c) Duncan Lawler. All Rights Reserved.

using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using PhotoLibrarian.Core.Models;
using PhotoLibrarian.Services;

namespace PhotoLibrarian.Views;

public sealed partial class ImageViewerOverlay
{
    private bool _isPhotoContextMenuOpen;
    internal bool IsPhotoContextMenuOpen => _isPhotoContextMenuOpen;

    public event Action<MenuFlyout, PhotoContextMenuTarget>? PhotoContextMenuOpening;

    internal PhotoContextMenuTarget? CreateContextMenuTarget(ImageEntry? entry) =>
        PhotoContextMenuTarget.Create(entry,
            IsPhotoFusing || IsCropping || IsStraightening || IsRedEyeRemoving || IsManualFaceTagging ||
            App.ViewModel?.ImageEditor.IsOpen == true,
            () => _isVideoEditing);

    private void OnPhotoContextMenuOpening(object sender, object e)
    {
        StopFocusGuard();
        _isPhotoContextMenuOpen = true;
        PhotoContextMenu.Items.Clear();
        var target = CreateContextMenuTarget(ViewModel?.CurrentEntry);
        if (target is not null)
            PhotoContextMenuOpening?.Invoke(PhotoContextMenu, target);

        if (PhotoContextMenu.Items.Count == 0)
        {
            var unavailable = new MenuFlyoutItem
            {
                Text = PhotoContextMenuStrings.Get("PhotoContextUnavailable"),
                IsEnabled = false
            };
            AutomationProperties.SetAutomationId(unavailable, "ViewerNoFileActions");
            PhotoContextMenu.Items.Add(unavailable);
        }
    }

    private void OnPhotoContextMenuClosed(object sender, object e) =>
        _isPhotoContextMenuOpen = false;
}
