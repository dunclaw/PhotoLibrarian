// Copyright (c) Duncan Lawler. All Rights Reserved.

using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PhotoLibrarian.Core.Models;
using PhotoLibrarian.Core.Services;
using PhotoLibrarian.Services;
using PhotoLibrarian.ViewModels;
using PhotoLibrarian.Views;

namespace PhotoLibrarian.AccessibilityTests;

public partial class App
{
    // This suite inspects real WinUI controls without activating a window or using a library.
    private async Task RunVideoContextMenuTestsAsync()
    {
        var ribbon = new TopRibbon();
        var overlay = new ImageViewerOverlay();
        var grid = new ImageGridView
        {
            VideoContextCommands = (_, viewer) => ribbon.GetVideoContextCommands(viewer),
            InvokeVideoContextCommandAsync = (_, _, _) => throw new InvalidOperationException("Unexpected menu click.")
        };
        var clip = Item("clip.mp4", MediaType.Video);
        var other = Item("other.MP4", MediaType.Video);
        var photo = Item("photo.jpg", MediaType.Image);
        var target = overlay.CreateContextMenuTarget(clip.Entry)!;
        var gridItems = Menu(false, clip);
        var gridEdits = ((MenuFlyoutSubItem)gridItems["GridEditVideo"]).Items.ToDictionary(AutomationProperties.GetAutomationId);
        Check(gridItems.ContainsKey("GridViewFile") && gridItems.ContainsKey("GridCopyFullPath") &&
            gridEdits.ContainsKey("GridVideoRotateRight") && gridEdits.ContainsKey("GridVideoTrim") &&
            gridEdits.ContainsKey("GridVideoStabilize") && !gridEdits.ContainsKey("GridVideoExport"),
            "A single grid clip offers viewing, editing and file actions");
        var rotate = ribbon.GetVideoContextCommands(false).Single(item => item.Id == "VideoRotateRight");

        ribbon.SetPhotoContext(true, false);
        ribbon.SetVideoMode(true);
        ribbon.SetVideoTrimInfo(new VideoTrimInfo(TimeSpan.FromSeconds(2), 24, HasAudio: false));
        var viewerItems = Menu(true, clip);
        var edits = ((MenuFlyoutSubItem)viewerItems["ViewerEditVideo"]).Items.ToDictionary(AutomationProperties.GetAutomationId);
        Check(viewerItems.ContainsKey("ViewerRename") && viewerItems.ContainsKey("ViewerDelete") &&
            !viewerItems.ContainsKey("ViewerViewFile") && edits.ContainsKey("ViewerVideoTrim") &&
            edits.ContainsKey("ViewerVideoStabilize") && edits.ContainsKey("ViewerVideoRotateRight") &&
            !edits.ContainsKey("ViewerVideoRemoveAudio") && !edits.ContainsKey("ViewerVideoAudio") &&
            !edits.ContainsKey("ViewerVideoExport") && !edits.ContainsKey("ViewerVideoReset"),
            "The viewer omits unavailable audio, export and reset commands");
        Check(edits.Values.All(item => item is MenuFlyoutItem { IsEnabled: true } menuItem &&
            !string.IsNullOrWhiteSpace(menuItem.Text) && AutomationProperties.GetName(item) == menuItem.Text),
            "Video menu commands have localized text and matching accessible names");

        int changes = 0, exports = 0;
        ribbon.VideoEditOptionsChanged += (_, _) => changes++;
        ribbon.VideoEditExportClicked += (_, _) => exports++;
        var viewer = new ImageViewerViewModel();
        viewer.OpenImage(clip.Entry, [clip.Entry, other.Entry]);
        var loading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = MainWindow.WaitForVideoMenuAsync(loading.Task, viewer, ribbon);
        await viewer.NextImageCommand.ExecuteAsync(null);
        await viewer.PreviousImageCommand.ExecuteAsync(null);
        loading.SetResult();
        Check(!await pending && target.IsCurrent(viewer.CurrentEntry),
            "Leaving and returning to the same video while the toolbar loads supersedes the command");
        Check(await MainWindow.WaitForVideoMenuAsync(Task.CompletedTask, viewer, ribbon),
            "A fresh command survives the flyout focus handoff");
        var yielding = MainWindow.WaitForVideoMenuAsync(Task.CompletedTask, viewer, ribbon);
        Check(rotate.TryExecute(target, clip.Entry, ribbon.GetVideoContextCommands(true)) &&
            ribbon.TryGetVideoEditOptions(out var options) && options.ClockwiseQuarterTurns == 1 && changes == 1,
            "A grid rotation changes the viewer's video preview options exactly once");
        Check(!await yielding, "Changing toolbar options while the menu yields supersedes its command");
        overlay.SetVideoEditingMode(true);
        ribbon.SetVideoEditState(false, false, true, 100, "");
        var editing = Menu(true, clip);
        Check(!editing.ContainsKey("ViewerDelete") && !editing.ContainsKey("ViewerRename") &&
            editing.ContainsKey("ViewerEditVideo") && editing.ContainsKey("ViewerCopy"),
            "A pending preview protects its source without hiding edit and copy commands");
        var export = ribbon.GetVideoContextCommands(true).Single(item => item.Id == "VideoExport");
        Check(export.TryExecute(target, clip.Entry, ribbon.GetVideoContextCommands(true)) && exports == 1,
            "Export copy invokes the prepared-preview export event");
        var trim = ribbon.GetVideoContextCommands(true).Single(item => item.Id == "VideoTrim");
        Check(trim.TryExecute(target, clip.Entry, ribbon.GetVideoContextCommands(true)) &&
            ribbon.TryGetVideoEditOptions(out options) && options.TrimEnd == TimeSpan.FromSeconds(2) &&
            options.ClockwiseQuarterTurns == 1 && changes == 2 &&
            !export.TryExecute(target, clip.Entry, ribbon.GetVideoContextCommands(true)) && exports == 1 &&
            !trim.TryExecute(target, clip.Entry, ribbon.GetVideoContextCommands(true)),
            "Trim composes with rotation and invalidates stale toggle and export actions");
        ribbon.SetVideoTrimInfo(new VideoTrimInfo(TimeSpan.FromSeconds(2), 24, HasAudio: true));
        var changed = ((MenuFlyoutSubItem)Menu(true, clip)["ViewerEditVideo"]).Items.ToDictionary(AutomationProperties.GetAutomationId);
        Check(changed["ViewerVideoTrim"] is ToggleMenuFlyoutItem { IsChecked: true } &&
            changed.ContainsKey("ViewerVideoAudio") && changed.ContainsKey("ViewerVideoRemoveAudio") &&
            changed.ContainsKey("ViewerVideoReset"), "Reopening reflects the active edits and audio track");
        ribbon.SetVideoEditState(true, false, true, 0, "");
        var exporting = Menu(true, clip);
        Check(!exporting.ContainsKey("ViewerEditVideo") && !exporting.ContainsKey("ViewerRename") &&
            !exporting.ContainsKey("ViewerDelete") && exporting.ContainsKey("ViewerProperties"),
            "Export protects its source without leaving an empty edit submenu");
        overlay.SetVideoEditingMode(false);
        ribbon.EnterVideoEditMode();
        var reset = Menu(true, clip);
        Check(reset.ContainsKey("ViewerRename") && reset.ContainsKey("ViewerDelete"),
            "Leaving video editing restores file commands");

        foreach (var items in new[] { Menu(false, clip, other), Menu(false, photo, clip), Menu(false, clip, photo) })
        {
            Check(!items.ContainsKey("GridEditVideo") && !items.ContainsKey("GridViewFile") &&
                !items.ContainsKey("GridProperties") && !items.ContainsKey("GridCopyFullPath") &&
                items.ContainsKey("GridFlag") && items.ContainsKey("GridRename") && items.ContainsKey("GridDelete"),
                "Multi-selection keeps shared actions and omits single-file tools");
        }
        var photos = Menu(false, photo, Item("another.jpg", MediaType.Image));
        Check(photos.ContainsKey("GridAutoAdjust") && photos.ContainsKey("GridSelectedPhotoFuse") &&
            photos.ContainsKey("GridRotateRight") && !photos.ContainsKey("GridEditVideo"),
            "All-photo selections retain their editing workflows");

        Dictionary<string, MenuFlyoutItemBase> Menu(bool viewer, params ImageThumbnailViewModel[] items)
        {
            var menu = new MenuFlyout();
            grid.PopulatePhotoContextMenu(menu, items[0], [.. items], viewer ? target : null);
            var commands = menu.Items.Where(item => item is not MenuFlyoutSeparator)
                .ToDictionary(AutomationProperties.GetAutomationId);
            if (items.Any(item => item.IsVideo))
            {
                string prefix = viewer ? "Viewer" : "Grid";
                Check(commands.Values.All(item => item.IsEnabled) && commands.Keys.All(id =>
                    id.StartsWith(prefix, StringComparison.Ordinal) && id[prefix.Length..] is
                        "ViewFile" or "EditVideo" or "OpenDefault" or "OpenWith" or "OpenLocation" or
                        "Flag" or "Copy" or "CopyFullPath" or "Delete" or "Rename" or "Properties"),
                    "Video selections have no disabled or photo-only actions");
                Check(menu.Items[0] is not MenuFlyoutSeparator && menu.Items[^1] is not MenuFlyoutSeparator &&
                    !menu.Items.Zip(menu.Items.Skip(1)).Any(pair =>
                        pair.First is MenuFlyoutSeparator && pair.Second is MenuFlyoutSeparator),
                    "No empty video menu groups");
            }
            return commands;
        }

        static ImageThumbnailViewModel Item(string name, MediaType type) =>
            new(new ImageEntry { FileName = name, FilePath = Path.Combine(@"C:\SyntheticMenu", name), MediaType = type },
                captureRecipeStamp: false);
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte key, byte scan, uint flags, nuint extraInfo);

    private async Task RunViewerContextMenuTestsAsync()
    {
        // No production App or library is initialized. Exercise the real viewer's unavailable
        // state to verify native input and focus routing without touching any photo files.
        var viewer = new ImageViewerOverlay();
        _window = new Window { Title = "Viewer context menu regression", Content = viewer };
        _window.Activate();
        await Task.Delay(500);
        var menu = (MenuFlyout)viewer.ContextFlyout;
        var openCount = 0;
        var isOpen = false;
        menu.Opening += (_, _) => { openCount++; isOpen = true; };
        menu.Closed += (_, _) => isOpen = false;

        Check(viewer.Focus(FocusState.Keyboard), "Viewer accepts keyboard focus");
        await PressViewerKeysAsync(0x10, 0x79); // Shift+F10
        Check(isOpen && openCount == 1, "Shift+F10 opens the existing viewer context flyout");
        Check(menu.Items.Count == 1 && menu.Items[0] is MenuFlyoutItem { IsEnabled: false },
            "Empty viewer exposes no actionable file commands");
        await PressViewerKeysAsync(0x1B); // Escape
        Check(!isOpen && viewer.HasFocusWithin(), "Escape dismisses menu and returns focus to viewer");

        await PressViewerKeysAsync(0x5D); // Menu key
        Check(isOpen && openCount == 2, "Menu key opens the same viewer context flyout");
        await PressViewerKeysAsync(0x1B);

        await RunViewerUiCommandAsync("click", "ViewerPhotoSurface", "--right");
        await Task.Delay(200);
        Check(isOpen && openCount == 3, "Right mouse click opens the same viewer context flyout");
        await RunViewerUiCommandAsync("screenshot", "--output",
            Path.Combine(AppContext.BaseDirectory, "viewer-context-menu.png"));
        await PressViewerKeysAsync(0x1B);
        Check(!isOpen && viewer.HasFocusWithin(), "Mouse-opened menu dismisses without losing viewer focus");
    }

    private async Task PressViewerKeysAsync(params byte[] keys)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(_window);
        if (GetForegroundWindow() != hwnd)
            throw new InvalidOperationException("Test window is not foreground; refusing to send keyboard input.");
        foreach (var key in keys) keybd_event(key, 0, 0, 0);
        for (int i = keys.Length - 1; i >= 0; i--) keybd_event(keys[i], 0, 2, 0);
        await Task.Delay(200);
    }

    private static async Task RunViewerUiCommandAsync(params string[] arguments)
    {
        var start = new ProcessStartInfo("winapp")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        start.ArgumentList.Add("ui");
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.ArgumentList.Add("--app");
        start.ArgumentList.Add(Environment.ProcessId.ToString());
        using var process = Process.Start(start) ??
            throw new InvalidOperationException("Could not start winapp UI command.");
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"winapp UI command failed: {await output}\n{await errors}");
    }
}
