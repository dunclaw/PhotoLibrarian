// Copyright (c) Duncan Lawler. All Rights Reserved.
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using PhotoLibrarian.Core.Models;
using PhotoLibrarian.Views;
using System.Security.Cryptography;
using System.Text.Json;
using Windows.Graphics;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI.ViewManagement;

namespace PhotoLibrarian.AccessibilityTests;

public partial class App
{
    private async Task RunSlideshowTestsAsync()
    {
        string? failure = null;
        var landscapePath = Path.Combine(AppContext.BaseDirectory, "slideshow-synthetic-landscape.png");
        var portraitPath = Path.Combine(AppContext.BaseDirectory, "slideshow-synthetic-portrait.png");
        var squarePath = Path.Combine(AppContext.BaseDirectory, "slideshow-synthetic-square.png");
        try
        {
            await CreateTestPhotoAsync(landscapePath, 960, 640);
            await CreateTestPhotoAsync(portraitPath, 640, 960);
            await CreateTestPhotoAsync(squarePath, 640, 640);
            var before = SHA256.HashData(await File.ReadAllBytesAsync(landscapePath));
            var photos = new[] { TestPhoto(landscapePath), TestPhoto(portraitPath), TestPhoto(squarePath) };
            var sequence = new SlideshowSequence(photos, []);
            var slideshow = new SlideshowWindow(sequence, 60);
            _window = slideshow;
            slideshow.Activate();
            var vm = slideshow.ViewModel;
            await WaitForPhotoAsync(slideshow);
            var root = (FrameworkElement)slideshow.Content;
            var picker = (ComboBox)root.FindName("ThemePicker");
            var viewport = (Grid)root.FindName("PhotoViewport");
            var layer = (Grid)root.FindName("CurrentPhotoLayer");
            var image = (Image)root.FindName("CurrentPhotoImage");
            var oldImage = (Image)root.FindName("PreviousPhotoImage");
            var scale = (ScaleTransform)root.FindName("CurrentPhotoScale");
            var toolbar = (Grid)root.FindName("SlideshowToolbar");
            Check(picker.ActualWidth >= 168 && picker.Items.Count == 6 &&
                AutomationProperties.GetAutomationId(picker) == "SlideshowTheme" &&
                ((ComboBoxItem)picker.SelectedItem).Tag.ToString() == "Contemporary",
                "Visible slideshow selector exposes all six themes and the current selection");
            Check(toolbar.ActualHeight <= 48 && string.IsNullOrEmpty(picker.Header as string) &&
                viewport.ActualHeight >= root.ActualHeight - 48,
                $"Controls occupy a single compact row of at most 48 DIPs (toolbar={toolbar.ActualHeight}, viewport={viewport.ActualHeight}, root={root.ActualHeight})");
            CheckCenteredPhoto(viewport, layer, image);
            var initialFrame = await ReadRenderedPixelsAsync(viewport);
            await Task.Delay(900);
            var contemporaryFrame = await ReadRenderedPixelsAsync(viewport);
            if (new UISettings().AnimationsEnabled)
            {
                Check(!initialFrame.SequenceEqual(contemporaryFrame) && scale.ScaleX > 1 &&
                    scale.ScaleX <= 1.04, "Contemporary visibly zooms gently during its dwell");
            }
            CheckCenteredPhoto(viewport, layer, image);
            await CaptureSlideshowAsync(root, "slideshow-contemporary.png");

            vm.IsPaused = true;
            await vm.NextCommand.ExecuteAsync(null);
            await WaitForPhotoAsync(slideshow);
            CheckCenteredPhoto(viewport, layer, image);
            Check(sequence.Index == 1 && vm.IsPaused && vm.IntervalSeconds == 60 &&
                oldImage.Source is null, "Portrait navigation preserves pause/timing and releases the outgoing image");

            foreach (var theme in Enum.GetValues<SlideshowTheme>())
            {
                picker.SelectedItem = picker.Items.OfType<ComboBoxItem>().Single(
                    item => item.Tag.ToString() == theme.ToString());
                await WaitForPhotoAsync(slideshow);
                Check(vm.Theme == theme && sequence.Index == 1 && vm.IsPaused &&
                    vm.IntervalSeconds == 60 && image.Source == vm.CurrentImage,
                    $"Live {theme} selection reloads the same photo without changing playback state");
            }

            await vm.ChangeThemeAsync(SlideshowTheme.Contemporary);
            await WaitForPhotoAsync(slideshow);
            await vm.PreviousCommand.ExecuteAsync(null);
            await WaitForPhotoAsync(slideshow);
            CheckCenteredPhoto(viewport, layer, image);
            Check(scale.ScaleX == 1 && scale.ScaleY == 1,
                "Returning to Contemporary restores the centered neutral pose");

            vm.IntervalSeconds = 1;
            vm.IsPaused = false;
            var advanceDeadline = DateTime.UtcNow.AddSeconds(10);
            while (sequence.Index == 0)
            {
                if (DateTime.UtcNow >= advanceDeadline)
                    throw new TimeoutException("Automatic advancement did not select the next photo.");
                await Task.Delay(20);
            }
            vm.IsPaused = true;
            await WaitForPhotoAsync(slideshow);
            CheckCenteredPhoto(viewport, layer, image);
            Check(sequence.Index == 1 && oldImage.Source is null,
                "Automatic Contemporary transition leaves the next photo centered and releases the previous frame");
            await vm.PreviousCommand.ExecuteAsync(null);
            await WaitForPhotoAsync(slideshow);

            if (new UISettings().AnimationsEnabled)
            {
                await vm.ChangeThemeAsync(SlideshowTheme.PanAndZoom);
                await WaitForPhotoAsync(slideshow);
                vm.IntervalSeconds = 5;
                vm.IsPaused = false;
                await Task.Delay(500);
                Check(scale.ScaleX >= 1.08 && scale.ScaleX <= 1.22 &&
                    layer.RenderTransformOrigin == new Windows.Foundation.Point(0.5, 0.5),
                    "Pan and Zoom runs around the viewport center without changing layout Offset");
                vm.IsPaused = true;
                await Task.Delay(100);
                var pausedFrame = await ReadRenderedPixelsAsync(viewport);
                await Task.Delay(300);
                var heldFrame = await ReadRenderedPixelsAsync(viewport);
                Check(pausedFrame.SequenceEqual(heldFrame),
                    "Pause freezes motion instead of resetting the photo position");
                vm.IsPaused = false;
                await Task.Delay(300);
                var resumedFrame = await ReadRenderedPixelsAsync(viewport);
                Check(!heldFrame.SequenceEqual(resumedFrame),
                    "Resume continues motion from the paused frame");
                vm.IsPaused = true;

                var translation = (TranslateTransform)root.FindName("CurrentPhotoTranslation");
                var motionSamples = new List<(double Zoom, double X, double Y, double NormalizedX, double NormalizedY)>();
                vm.IntervalSeconds = 60;
                for (var shot = 0; shot < 4; shot++)
                {
                    await vm.NextCommand.ExecuteAsync(null);
                    await WaitForPhotoAsync(slideshow);
                    var startScale = scale.ScaleX;
                    var startX = translation.X;
                    var startY = translation.Y;
                    vm.IsPaused = false;
                    await Task.Delay(500);
                    vm.IsPaused = true;
                    await Task.Delay(100);
                    var deltaX = translation.X - startX;
                    var deltaY = translation.Y - startY;
                    motionSamples.Add((scale.ScaleX - startScale, deltaX, deltaY,
                        deltaX / image.ActualWidth, deltaY / image.ActualHeight));
                    Check(scale.ScaleX >= 1.08 && scale.ScaleX <= 1.22 &&
                        Math.Abs(translation.X) <= image.ActualWidth * 0.04 &&
                        Math.Abs(translation.Y) <= image.ActualHeight * 0.04,
                        $"Pan and Zoom shot {shot + 1} stays inside its scaled photo margin");
                }
                Check(motionSamples.Any(sample => sample.Zoom > 0.0001) &&
                    motionSamples.Any(sample => sample.Zoom < -0.0001),
                    "Four successive Pan and Zoom photos include both zoom-in and zoom-out motion");
                Check(motionSamples.Any(sample => sample.X > 0.1) &&
                    motionSamples.Any(sample => sample.X < -0.1) &&
                    motionSamples.Any(sample => sample.Y > 0.1) &&
                    motionSamples.Any(sample => sample.Y < -0.1),
                    "Four successive Pan and Zoom photos pan in both horizontal and vertical directions");
                Check(motionSamples.Any(sample => Math.Abs(sample.NormalizedX) > Math.Abs(sample.NormalizedY)) &&
                    motionSamples.Any(sample => Math.Abs(sample.NormalizedY) > Math.Abs(sample.NormalizedX)),
                    "Pan and Zoom alternates horizontal-led and vertical-led shots");
            }
            else
            {
                Check(scale.ScaleX == 1, "Reduced-motion setting leaves the photo stationary");
            }

            await vm.ChangeThemeAsync(SlideshowTheme.PanAndZoom);
            await WaitForPhotoAsync(slideshow);
            vm.IntervalSeconds = 1;
            vm.IsPaused = false;
            var automaticPhotos = 0;
            vm.PropertyChanged += CountAutomaticPhoto;
            try
            {
                var deadline = DateTime.UtcNow.AddSeconds(15);
                while (automaticPhotos < 6)
                {
                    if (DateTime.UtcNow >= deadline)
                        throw new TimeoutException($"Pan and Zoom completed only {automaticPhotos} transitions.");
                    await Task.Delay(50);
                }
            }
            finally
            {
                vm.PropertyChanged -= CountAutomaticPhoto;
            }
            vm.IsPaused = true;
            await WaitForPhotoAsync(slideshow);
            Check(image.Source == vm.CurrentImage && oldImage.Source is null,
                "Pan and Zoom survives six automatic transitions after full motion completion");

            vm.IntervalSeconds = 5;
            vm.IsPaused = false;
            automaticPhotos = 0;
            vm.PropertyChanged += CountAutomaticPhoto;
            try
            {
                var deadline = DateTime.UtcNow.AddSeconds(25);
                while (automaticPhotos < 3)
                {
                    if (DateTime.UtcNow >= deadline)
                        throw new TimeoutException($"Five-second Pan and Zoom completed only {automaticPhotos} transitions.");
                    await Task.Delay(50);
                }
            }
            finally
            {
                vm.PropertyChanged -= CountAutomaticPhoto;
            }
            vm.IsPaused = true;
            await WaitForPhotoAsync(slideshow);
            Check(image.Source == vm.CurrentImage && oldImage.Source is null,
                "Pan and Zoom survives three full five-second automatic transitions");

            void CountAutomaticPhoto(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
            {
                if (args.PropertyName == nameof(vm.CurrentImage)) automaticPhotos++;
            }

            vm.IsPaused = false;
            var superseded = vm.ChangeThemeAsync(SlideshowTheme.Sepia);
            var latest = vm.ChangeThemeAsync(SlideshowTheme.Fade);
            await Task.WhenAll(superseded, latest);
            await WaitForPhotoAsync(slideshow);
            Check(vm.Theme == SlideshowTheme.Fade && !vm.IsLoading && image.Source == vm.CurrentImage,
                "Rapid theme changes during playback publish only the latest render");
            vm.IsPaused = true;
            await CheckSlideshowShuffleAsync(slideshow, sequence, photos);
            var after = SHA256.HashData(await File.ReadAllBytesAsync(landscapePath));
            Check(before.SequenceEqual(after),
                "Rendering and theme changes leave source bytes unchanged");
            var pending = vm.LoadAsync();
            slideshow.Close();
            await pending;
            Check(vm.CurrentImage is null && image.Source is null && oldImage.Source is null &&
                !vm.IsLoading, "Close cancels pending loads and releases both photo layers");
            _window = null!;
        }
        catch (Exception exception)
        {
            failure = exception.ToString();
        }
        finally
        {
            _window?.Close();
            File.Delete(landscapePath);
            File.Delete(portraitPath);
            File.Delete(squarePath);
            await File.WriteAllTextAsync(Path.Combine(AppContext.BaseDirectory, "slideshow-results.json"),
                JsonSerializer.Serialize(new { passed = _passed, failure },
                    new JsonSerializerOptions { WriteIndented = true }));
            Exit();
        }
    }

    private async Task CheckSlideshowShuffleAsync(
        SlideshowWindow slideshow, SlideshowSequence sequence, ImageEntry[] gridOrder)
    {
        var root = (FrameworkElement)slideshow.Content;
        var vm = slideshow.ViewModel;
        if (sequence.Index == 0) await vm.NextCommand.ExecuteAsync(null);
        else if (sequence.Index == 2) await vm.PreviousCommand.ExecuteAsync(null);
        await WaitForPhotoAsync(slideshow);
        var current = vm.CurrentImage;

        var next = FindControl(root, "SlideshowNext");
        var shuffle = (ToggleButton)FindControl(root, "SlideshowShuffle");
        var toolbar = (StackPanel)next.Parent;
        var peer = FrameworkElementAutomationPeer.CreatePeerForElement(shuffle);
        var toggle = (IToggleProvider)peer.GetPattern(PatternInterface.Toggle);
        Check(shuffle.IsEnabled && toggle.ToggleState == ToggleState.Off &&
            !string.IsNullOrWhiteSpace(peer.GetName()) && ToolTipService.GetToolTip(shuffle) is string,
            "Shuffle starts unchecked and exposes a localized name, tooltip, and toggle state");
        Check(toolbar.Children.IndexOf(shuffle) == toolbar.Children.IndexOf(next) + 1 &&
            shuffle.ActualWidth is >= 32 and <= 40,
            "Shuffle is a compact control immediately after Next in the same toolbar row");

        next.Focus(FocusState.Keyboard);
        await PressViewerKeysAsync((byte)VirtualKey.Tab);
        Check(FocusedId() == "SlideshowShuffle", "Tab from Next reaches Shuffle");
        await CaptureSlideshowAsync(root, "slideshow-shuffle-off.png");
        await PressViewerKeysAsync((byte)VirtualKey.Space);
        Check(toggle.ToggleState == ToggleState.On && vm.IsShuffled && vm.IsPaused &&
            ReferenceEquals(sequence.Current, gridOrder[1]) && ReferenceEquals(vm.CurrentImage, current) &&
            vm.PhotoLabel == $"{gridOrder[1].FileName} (1 / 3)",
            "Space checks Shuffle without reloading the current photo or changing pause");
        await CaptureSlideshowAsync(root, "slideshow-shuffle-on.png");

        await PressViewerKeysAsync((byte)VirtualKey.Right);
        await WaitForPhotoAsync(slideshow);
        var shuffledNext = sequence.Current;
        Check(sequence.Index == 1 && shuffledNext != gridOrder[1],
            "Right advances in shuffled order while paused");
        await PressViewerKeysAsync((byte)VirtualKey.Left);
        await WaitForPhotoAsync(slideshow);
        Check(sequence.Index == 0 && ReferenceEquals(sequence.Current, gridOrder[1]),
            "Left returns to the previous shuffled photo");

        vm.IntervalSeconds = 1;
        await Task.Delay(TimeSpan.FromSeconds(1.2));
        Check(sequence.Index == 0, "Shuffle leaves automatic advance paused");
        vm.IsPaused = false;
        await UntilAsync(() => sequence.Index != 0);
        vm.IsPaused = true;
        await WaitForPhotoAsync(slideshow);
        current = vm.CurrentImage;
        Check(sequence.Index == 1 && ReferenceEquals(sequence.Current, shuffledNext),
            "Autoplay uses the same shuffled order as keyboard navigation");

        await PressViewerKeysAsync((byte)VirtualKey.Enter);
        var gridIndex = Array.IndexOf(gridOrder, shuffledNext);
        Check(toggle.ToggleState == ToggleState.Off && !vm.IsShuffled &&
            sequence.Index == gridIndex && ReferenceEquals(vm.CurrentImage, current),
            "Enter turns Shuffle off and restores the current photo's grid position without reloading");
        await PressViewerKeysAsync((byte)VirtualKey.Right);
        await WaitForPhotoAsync(slideshow);
        Check(ReferenceEquals(sequence.Current, gridOrder[(gridIndex + 1) % gridOrder.Length]),
            "Right continues from the current photo in restored grid order");

        var scale = root.XamlRoot.RasterizationScale;
        root.RequestedTheme = ElementTheme.Light;
        slideshow.AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
        slideshow.AppWindow.Resize(new SizeInt32((int)(760 * scale), (int)(520 * scale)));
        await UntilAsync(() => root.ActualWidth <= 760 && root.ActualTheme == ElementTheme.Light);
        vm.ToggleShuffleCommand.Execute(null);
        var exit = FindControl(root, "SlideshowExit");
        var exitRight = exit.TransformToVisual(root)
            .TransformPoint(new Windows.Foundation.Point(exit.ActualWidth, 0)).X;
        Check(toggle.ToggleState == ToggleState.On && exitRight <= root.ActualWidth,
            "Checked Shuffle and the complete toolbar fit in a narrower Light theme window");
        await CaptureSlideshowAsync(root, "slideshow-shuffle-light.png");
    }

    private static ImageEntry TestPhoto(string path) =>
        new() { FilePath = path, FileName = Path.GetFileName(path), MediaType = MediaType.Image };

    private void CheckCenteredPhoto(Grid viewport, Grid layer, Image image)
    {
        var transform = image.TransformToVisual(viewport);
        var origin = transform.TransformPoint(new Windows.Foundation.Point());
        var opposite = transform.TransformPoint(
            new Windows.Foundation.Point(image.ActualWidth, image.ActualHeight));
        var centerX = (origin.X + opposite.X) / 2;
        var centerY = (origin.Y + opposite.Y) / 2;
        Check(Math.Abs(centerX - viewport.ActualWidth / 2) < 1 &&
            Math.Abs(centerY - viewport.ActualHeight / 2) < 1 &&
            layer.RenderTransformOrigin == new Windows.Foundation.Point(0.5, 0.5),
            "Rendered photo is centered in the viewport without a Composition layout override");
    }

    private static async Task WaitForPhotoAsync(SlideshowWindow window)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (window.ViewModel.IsLoading || window.ViewModel.CurrentImage is null)
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException($"Slideshow did not render: {window.ViewModel.Status}");
            await Task.Delay(50);
        }
        await Task.Delay(500);
    }

    private static async Task CreateTestPhotoAsync(string path, uint width, uint height)
    {
        var pixels = new byte[width * height * 4];
        for (uint y = 0; y < height; y++)
        {
            for (uint x = 0; x < width; x++)
            {
                var index = (y * width + x) * 4;
                var center = Math.Abs((int)x - (int)width / 2) < 4 ||
                    Math.Abs((int)y - (int)height / 2) < 4;
                pixels[index] = center ? (byte)255 : (byte)96;
                pixels[index + 1] = center ? (byte)255 : (byte)(x < width / 2 ? 160 : 80);
                pixels[index + 2] = center ? (byte)255 : (byte)(y < height / 2 ? 48 : 176);
                pixels[index + 3] = 255;
            }
        }
        using var stream = File.Create(path).AsRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            width, height, 96, 96, pixels);
        await encoder.FlushAsync();
    }

    private static async Task CaptureSlideshowAsync(FrameworkElement root, string name)
    {
        var capture = new RenderTargetBitmap();
        await capture.RenderAsync(root);
        var pixels = await capture.GetPixelsAsync();
        using var stream = File.Create(Path.Combine(AppContext.BaseDirectory, name)).AsRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        using var reader = DataReader.FromBuffer(pixels);
        var bytes = new byte[pixels.Length];
        reader.ReadBytes(bytes);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            (uint)capture.PixelWidth, (uint)capture.PixelHeight, 96, 96, bytes);
        await encoder.FlushAsync();
    }

    private static async Task<byte[]> ReadRenderedPixelsAsync(FrameworkElement root)
    {
        var capture = new RenderTargetBitmap();
        await capture.RenderAsync(root);
        var pixels = await capture.GetPixelsAsync();
        using var reader = DataReader.FromBuffer(pixels);
        var bytes = new byte[pixels.Length];
        reader.ReadBytes(bytes);
        return bytes;
    }
}
