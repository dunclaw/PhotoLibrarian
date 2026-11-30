// Copyright (c) Duncan Lawler. All Rights Reserved.
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using PhotoLibrarian.Views;
using PhotoLibrarian.Core.Models;
using PhotoLibrarian.ViewModels;
using Windows.Graphics.Imaging;

namespace PhotoLibrarian.AccessibilityTests;

/// <summary>Exercises the real viewer workspace with synthetic faces and regions; no live library or models.</summary>
internal static class PhotoFuseUiTests
{
    internal static async Task RunAsync(Grid root, List<string> passed, bool previewOnly)
    {
        root.RequestedTheme = Environment.GetCommandLineArgs().Contains("--dark") ? ElementTheme.Dark : ElementTheme.Light;
        // Root-only theme overrides need an opaque backing independent of the Window's system theme.
        root.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(
            root.RequestedTheme == ElementTheme.Dark ? Microsoft.UI.Colors.Black : Microsoft.UI.Colors.White);
        string folder = Path.Combine(Path.GetTempPath(), $"PhotoLibrarian-FuseUi-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            string[] paths = ["base.png", "donor.png", "decoy.png", "incompatible.png"];
            for (int frame = 0; frame < paths.Length; frame++)
            {
                paths[frame] = Path.Combine(folder, paths[frame]);
                await WriteFixtureAsync(paths[frame], frame);
            }
            var photos = paths.Select((path, i) => new ImageEntry
            {
                Id = i + 1, FilePath = path, FileName = Path.GetFileName(path),
                FileSize = new FileInfo(path).Length, DateModified = File.GetLastWriteTimeUtc(path)
            }).ToArray();
            var faces = photos.ToDictionary(photo => photo.Id, photo => new List<FaceRegion>
            {
                new() { Id = photo.Id, ImageId = photo.Id, X = 80.0 / 384, Y = 80.0 / 384,
                    Width = 24.0 / 384, Height = 24.0 / 384 }
            });
            var nearby = new List<ImageEntry> { photos[1] };
            bool pauseSearch = false;
            using var workspace = new PhotoFuseViewModel(
                async (_, token) =>
                {
                    if (pauseSearch) await Task.Delay(Timeout.Infinite, token);
                    return nearby.ToList();
                },
                (photo, _) => Task.FromResult<IReadOnlyList<FaceRegion>>(faces[photo.Id]),
                photo => Task.FromResult(faces[photo.Id]));
            var viewer = new ImageViewerOverlay();
            var ribbon = new TopRibbon();
            ribbon.SetPhotoContext(hasPhoto: true, editorActive: false);
            var layout = new Grid();
            layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(64) });
            layout.RowDefinitions.Add(new RowDefinition());
            layout.Children.Add(ribbon);
            Grid.SetRow(viewer, 1);
            layout.Children.Add(viewer);
            root.Children.Add(layout);
            viewer.SetPhotoFuseWorkspace(workspace);
            ribbon.SetHistoryAvailability(true, true);
            ribbon.SetPhotoFuseMode(true);
            await workspace.StartAsync(photos[0]);
            await Task.Delay(150);
            if (previewOnly)
            {
                var exited = new TaskCompletionSource();
                ribbon.PhotoFuseClicked += async (_, _) =>
                {
                    await workspace.FinishAsync();
                    if (!workspace.IsActive) exited.TrySetResult();
                };
                viewer.PhotoFuseDiscardRequested += async (_, _) => { await workspace.DiscardAsync(); exited.TrySetResult(); };
                await exited.Task;
                return;
            }
            try
            {
                Check(workspace.IsActive && !workspace.IsBusy && !workspace.HasChanges,
                    "Single-photo entry discovers a nearby donor without preselection", passed);
                var overlay = (Canvas)viewer.FindName("FuseFaceOverlay");
                var viewerLocation = viewer.TransformToVisual(root).TransformPoint(new Windows.Foundation.Point());
                Check(viewer.ActualHeight > 0 && viewerLocation.Y + viewer.ActualHeight <= root.ActualHeight + 1 &&
                    overlay.ActualWidth > 0 && overlay.ActualHeight > 0,
                    $"The image fits in the visible viewer ({viewerLocation.Y:F0}+{viewer.ActualHeight:F0}/{root.ActualHeight:F0})", passed);
                Check(overlay.Children.Count == 1, "Detected face is highlighted in the full viewer", passed);
                Check(((Button)viewer.FindName("NextButton")).Visibility == Visibility.Collapsed,
                    "Navigation does not discard active Fuse changes", passed);
                Check(!((Button)ribbon.FindName("CropButton")).IsEnabled &&
                    !((Button)ribbon.FindName("EffectsButton")).IsEnabled &&
                    !((Button)ribbon.FindName("RetouchButton")).IsEnabled &&
                    !((Button)ribbon.FindName("UndoButton")).IsEnabled &&
                    !((Button)ribbon.FindName("RedoButton")).IsEnabled &&
                    !((SplitButton)ribbon.FindName("SlideshowButton")).IsEnabled &&
                    ((Button)ribbon.FindName("PhotoFuseButton")).IsEnabled,
                    "Top ribbon keeps Fuse exit available and excludes conflicting edits", passed);
                ribbon.SetHistoryAvailability(false, true);
                Check(!((Button)ribbon.FindName("RedoButton")).IsEnabled,
                    "History availability refresh cannot enable editing during Fuse", passed);
                Check(!((Button)viewer.FindName("MotionPhotoButton")).IsEnabled,
                    "Motion playback cannot hide the Fuse still preview", passed);
                Invoke((Button)overlay.Children[0]);
                await Task.Delay(150);
                var options = FindInFlyout<ListView>(root, "FuseReplacements");
                Check(options?.Items.Count == 1, "Face click opens a nearby replacement thumbnail flyout", passed);
                options!.SelectedIndex = 0;
                await WaitAsync(() => !workspace.IsBusy && workspace.HasChanges);
                Check(workspace.HasChanges && workspace.DisplayPixels is not null,
                    "Face selection updates the full-view composite", passed);
                await workspace.SelectAsync(workspace.Faces[0], null);
                Check(!workspace.HasChanges, "Original face can be restored", passed);

                nearby.AddRange([photos[2], photos[3]]);
                var selectRegion = (Button)viewer.FindName("FuseRegionButton");
                var selectionBox = (Microsoft.UI.Xaml.Shapes.Rectangle)viewer.FindName("ManualFaceRectangle");
                Invoke(selectRegion);
                await WaitAsync(() => selectionBox.Visibility == Visibility.Visible);
                viewer.HandleViewerKey(Windows.System.VirtualKey.Escape);
                Check(selectionBox.Visibility == Visibility.Collapsed && !workspace.HasChanges &&
                    !Directory.GetFiles(folder, "*Fused*").Any(), "Escape cancels the draft without saving", passed);
                pauseSearch = true;
                Invoke(selectRegion);
                await WaitAsync(() => selectionBox.Visibility == Visibility.Visible);
                Invoke(selectRegion);
                await WaitAsync(() => workspace.IsBusy);
                viewer.HandleViewerKey(Windows.System.VirtualKey.Escape);
                await WaitAsync(() => !workspace.IsBusy);
                Check(workspace.IsActive && !workspace.HasChanges && !Directory.GetFiles(folder, "*Fused*").Any(),
                    "Escape cancels a region search without exiting or publishing", passed);
                pauseSearch = false;

                async Task ChooseCleanShotAsync()
                {
                    Invoke(selectRegion);
                    await WaitAsync(() => selectionBox.Visibility == Visibility.Visible);
                    Invoke(selectRegion);
                    await WaitAsync(() => FindInFlyout<ListView>(root, "FuseRegionDonors") is not null);
                    var donors = FindInFlyout<ListView>(root, "FuseRegionDonors")!;
                    Check(donors.Items.OfType<FuseAreaDonorItem>().Select(donor => donor.FileName)
                        .SequenceEqual(new[] { "donor.png", "decoy.png" }),
                        "Region picker only offers locally aligned, seam-checked shots", passed);
                    var comparison = ((FuseAreaDonorItem)donors.Items[0]).Donor.Thumbnail;
                    int midpoint = (comparison.Height / 2 * comparison.Width + comparison.Width / 2) * 4;
                    Check(comparison.Original[midpoint] - comparison.Result[midpoint] > 45,
                        "The donor comparison shows the fix before the user chooses the shot", passed);
                    donors.SelectedIndex = 0;
                    await WaitAsync(() => workspace.SelectedAreas.Count == 1 && !workspace.IsBusy);
                }

                var initial = workspace.DisplayPixels!;
                int center = (workspace.Height / 2 * workspace.Width + workspace.Width / 2) * 4;
                await ChooseCleanShotAsync();
                Check(initial[center] - workspace.DisplayPixels![center] > 45,
                    "Choosing the clean shot fixes the generated non-face defect in the viewer", passed);
                Invoke(overlay.Children.OfType<Button>().Single(button => AutomationProperties.GetAutomationId(button) == "FuseRegion_1"));
                await WaitAsync(() => FindInFlyout<Button>(root, "FuseRegionOriginal") is not null);
                Invoke(FindInFlyout<Button>(root, "FuseRegionOriginal")!);
                await WaitAsync(() => !workspace.HasChanges && !workspace.IsBusy);
                Check(workspace.DisplayPixels!.AsSpan().SequenceEqual(initial) && !Directory.GetFiles(folder, "*Fused*").Any(),
                    "Original clears just the region without writing a copy", passed);
                await ChooseCleanShotAsync();
                await workspace.SelectAsync(workspace.Faces[0], workspace.GetReplacements(workspace.Faces[0])[0]);
                Check(workspace.SelectedAreas.Count == 1 && workspace.DisplayPixels![center] < initial[center] - 45,
                    "The manual region and a face replacement can be reviewed together", passed);
                var firstSave = workspace.FinishAsync();
                var action = (Button)viewer.FindName("FuseDiscardButton");
                Check(workspace.IsSaving && (string)action.Content == "Cancel save",
                    "Native save exposes a contextual Cancel save command", passed);
                Invoke(action);
                Check(await firstSave is null && workspace.IsActive && workspace.HasChanges &&
                    (string)action.Content == "Discard and exit" && !Directory.GetFiles(folder, "*Fused*").Any(),
                    "Cancel preserves the accepted choices without publishing a copy", passed);
                string? saved = await workspace.FinishAsync();
                Check(saved is not null && File.Exists(saved) && !workspace.IsActive,
                    "Retry saves a new copy and ends Fuse mode", passed);
                await using (var file = File.OpenRead(saved!))
                using (var stream = file.AsRandomAccessStream())
                {
                    var decoder = await BitmapDecoder.CreateAsync(stream);
                    Check(decoder.OrientedPixelWidth == SourceSize && decoder.OrientedPixelHeight == SourceSize,
                        "The viewer saves at the original dimensions", passed);
                }
                ribbon.SetPhotoFuseMode(false);
                viewer.SetPhotoFuseWorkspace(null);
                Check(((Button)ribbon.FindName("EffectsButton")).IsEnabled &&
                    ((Button)ribbon.FindName("RetouchButton")).IsEnabled &&
                    !((Button)ribbon.FindName("UndoButton")).IsEnabled &&
                    ((Button)ribbon.FindName("RedoButton")).IsEnabled &&
                    ((SplitButton)ribbon.FindName("SlideshowButton")).IsEnabled &&
                    ((Button)viewer.FindName("MotionPhotoButton")).IsEnabled,
                    "Exit restores newer viewer commands and current history availability", passed);
            }
            finally { viewer.SetPhotoFuseWorkspace(null); root.Children.Remove(layout); }
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private static T? FindInFlyout<T>(Grid root, string id) where T : FrameworkElement =>
        Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot)
            .Select(popup => FindElement<T>(popup.Child, id)).FirstOrDefault(element => element is not null);

    private static T? FindElement<T>(DependencyObject? parent, string id) where T : FrameworkElement
    {
        if (parent is null) return null;
        if (parent is T element && AutomationProperties.GetAutomationId(element) == id)
            return element;
        int count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var found = FindElement<T>(Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(parent, i), id);
            if (found is not null) return found;
        }
        return null;
    }

    private static void Invoke(Button button) =>
        ((IInvokeProvider)FrameworkElementAutomationPeer.CreatePeerForElement(button)
            .GetPattern(PatternInterface.Invoke)).Invoke();

    private static async Task WaitAsync(Func<bool> ready)
    {
        for (int attempt = 0; attempt < 100; attempt++)
        {
            if (ready()) return;
            await Task.Delay(50);
        }
        throw new TimeoutException("The Photo Fuse viewer did not reach its expected state.");
    }

    private static void Check(bool condition, string message, List<string> passed)
    {
        if (!condition) throw new InvalidOperationException(message);
        passed.Add(message);
    }

    private const int SourceSize = 1920;

    private static async Task WriteFixtureAsync(string path, int frame)
    {
        var pixels = new byte[SourceSize * SourceSize * 4];
        for (int y = 0; y < SourceSize; y++)
        for (int x = 0; x < SourceSize; x++)
        {
            double px = x * 384.0 / SourceSize, py = y * 384.0 / SourceSize;
            double value = 125 + 28 * Math.Sin(px * 0.18 + Math.Sin(py * 0.044) * 4) +
                24 * Math.Cos(py * 0.23 + Math.Cos(px * 0.021) * 3) + 10 * Math.Sin(px * py * 0.003);
            int index = (y * SourceSize + x) * 4;
            bool patch = frame == 1 && px is >= 90 and < 96 && py is >= 90 and < 94;
            patch |= (frame == 0 || frame == 2) && px is >= 187 and < 197 && py is >= 187 and < 197;
            if (frame == 3) value = 226;
            pixels[index] = (byte)(value + (patch ? 55 : -12));
            pixels[index + 1] = (byte)(value + (patch ? -35 : 8));
            pixels[index + 2] = (byte)(value + (patch ? 40 : 16));
            pixels[index + 3] = 255;
        }
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite);
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, file.AsRandomAccessStream());
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, SourceSize, SourceSize, 96, 96, pixels);
        await encoder.FlushAsync();
    }
}
