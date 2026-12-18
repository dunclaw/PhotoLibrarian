// Copyright (c) Duncan Lawler. All Rights Reserved.

using System.Xml.Linq;
using Windows.System;
using Xunit;

namespace PhotoLibrarian.Tests;

public sealed class KeyboardShortcutTests
{
    [Theory]
    [InlineData(VirtualKey.Number6, "Red")]
    [InlineData(VirtualKey.Number7, "Yellow")]
    [InlineData(VirtualKey.Number8, "Green")]
    [InlineData(VirtualKey.Number9, "Blue")]
    [InlineData(VirtualKey.NumberPad6, "Red")]
    [InlineData(VirtualKey.NumberPad9, "Blue")]
    public void ColorShortcutsDoNotConsumeModifiedKeys(VirtualKey key, string expected)
    {
        Assert.True(MainWindow.TryGetColorLabelShortcut(key, VirtualKeyModifiers.None, out var label));
        Assert.Equal(expected, label);
        Assert.False(MainWindow.TryGetColorLabelShortcut(key, VirtualKeyModifiers.Control, out _));
        Assert.False(MainWindow.TryGetColorLabelShortcut(key, VirtualKeyModifiers.Shift, out _));
    }

    [Theory]
    [InlineData(VirtualKey.Number0, VirtualKeyModifiers.None, 0)]
    [InlineData(VirtualKey.Number1, VirtualKeyModifiers.None, 1)]
    [InlineData(VirtualKey.Number2, VirtualKeyModifiers.None, 2)]
    [InlineData(VirtualKey.Number3, VirtualKeyModifiers.None, 3)]
    [InlineData(VirtualKey.Number4, VirtualKeyModifiers.None, 4)]
    [InlineData(VirtualKey.Number5, VirtualKeyModifiers.None, 5)]
    [InlineData(VirtualKey.NumberPad0, VirtualKeyModifiers.None, 0)]
    [InlineData(VirtualKey.NumberPad5, VirtualKeyModifiers.None, 5)]
    [InlineData(VirtualKey.Number1, VirtualKeyModifiers.Control, 1)]
    [InlineData(VirtualKey.Number5, VirtualKeyModifiers.Control, 5)]
    public void RatingShortcuts_MapDigitsToExactRatings(
        VirtualKey key,
        VirtualKeyModifiers modifiers,
        int expectedRating)
    {
        Assert.True(MainWindow.TryGetRatingShortcut(key, modifiers, out var rating));
        Assert.Equal(expectedRating, rating);
    }

    [Theory]
    [InlineData(VirtualKey.Number0, VirtualKeyModifiers.Control)]
    [InlineData(VirtualKey.Number1, VirtualKeyModifiers.Shift)]
    [InlineData(VirtualKey.Number1, VirtualKeyModifiers.Menu)]
    [InlineData(VirtualKey.Number1, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift)]
    [InlineData(VirtualKey.A, VirtualKeyModifiers.None)]
    public void RatingShortcuts_RejectZoomAndModifiedInputKeys(
        VirtualKey key,
        VirtualKeyModifiers modifiers)
    {
        Assert.False(MainWindow.TryGetRatingShortcut(key, modifiers, out _));
    }

    [Theory]
    [InlineData(VirtualKey.Z, true)]
    [InlineData(VirtualKey.Y, false)]
    public void EditorHistoryShortcuts_MapOnlyWhenNotTyping(VirtualKey key, bool expectedUndo)
    {
        Assert.True(MainWindow.TryGetEditorHistoryShortcut(
            key, VirtualKeyModifiers.Control, isInputFocused: false, out var isUndo));
        Assert.Equal(expectedUndo, isUndo);

        Assert.False(MainWindow.TryGetEditorHistoryShortcut(
            key, VirtualKeyModifiers.Control, isInputFocused: true, out _));
        Assert.False(MainWindow.TryGetEditorHistoryShortcut(
            key, VirtualKeyModifiers.None, isInputFocused: false, out _));
    }

    [Fact]
    public void ShiftControlZRedoesButTextAndAltCombinationsRemainNative()
    {
        var modifiers = VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift;
        Assert.True(MainWindow.TryGetEditorHistoryShortcut(VirtualKey.Z, modifiers, false, out var undo));
        Assert.False(undo);
        Assert.False(MainWindow.TryGetEditorHistoryShortcut(VirtualKey.Z, modifiers, true, out _));
        Assert.False(MainWindow.TryGetEditorHistoryShortcut(VirtualKey.Z,
            VirtualKeyModifiers.Control | VirtualKeyModifiers.Menu, false, out _));
    }

    [Fact]
    public void HelpHasAnUnmodifiedShortcutWithoutReplacingSlideshowOrPrint()
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var assets = Path.Combine(AppContext.BaseDirectory, "TestAssets");
        var window = XDocument.Load(Path.Combine(assets, "MainWindow.xaml"));
        var import = XDocument.Load(Path.Combine(assets, "PhotoImportDialog.xaml"));
        foreach (var surface in new[] { window, import })
        {
            var help = Assert.Single(surface.Descendants(), element =>
                element.Name.LocalName == "KeyboardAccelerator" && (string?)element.Attribute("Key") == "F1");
            Assert.Null(help.Attribute("Modifiers"));
            Assert.Equal(surface == window ? "OnHelpInvoked" : "OnImportHelpInvoked", (string?)help.Attribute("Invoked"));
            Assert.Contains(surface.Descendants(), element =>
                element.Name.LocalName == "Button" &&
                (string?)element.Attribute("AutomationProperties.AcceleratorKey") == "F1" &&
                element.Attribute(x + "Uid") is not null);
        }

        var accelerators = window.Descendants().Where(element => element.Name.LocalName == "KeyboardAccelerator");
        Assert.Single(accelerators, element =>
            (string?)element.Attribute("Key") == "F11" &&
            (string?)element.Attribute("Invoked") == "OnSlideshowInvoked");
        Assert.Single(accelerators, element =>
            (string?)element.Attribute("Key") == "P" &&
            (string?)element.Attribute("Modifiers") == "Control" &&
            (string?)element.Attribute("Invoked") == "OnPrintPhotosInvoked");
        Assert.DoesNotContain(accelerators, element =>
            (string?)element.Attribute("Key") is "Delete" or "F2" or "R" or "L" or "T");
    }

    [Fact]
    public void GridPrintButtonAndShortcutUseTheSameGuardAndSelectionRoute()
    {
        var assets = Path.Combine(AppContext.BaseDirectory, "TestAssets");
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var grid = XDocument.Load(Path.Combine(assets, "ImageGridView.xaml"));
        var print = Assert.Single(grid.Descendants(), element => (string?)element.Attribute("Click") == "OnPrintClick");
        Assert.Equal("GridPrintButton", (string?)print.Attribute("AutomationProperties.AutomationId"));
        Assert.Equal("GridPrintButton", (string?)print.Attribute(x + "Uid"));
        var resources = XDocument.Load(Path.Combine(assets, "Resources.resw"));
        Assert.Contains(resources.Root!.Elements("data"), element =>
            (string?)element.Attribute("name") ==
                "GridPrintButton.[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name" &&
            !string.IsNullOrWhiteSpace(element.Element("value")?.Value));

        var gridSource = File.ReadAllText(Path.Combine(assets, "ImageGridView.xaml.cs"));
        Assert.Contains("PrintRequested?.Invoke(sender, e)", gridSource);
        var window = XDocument.Load(Path.Combine(assets, "MainWindow.xaml"));
        Assert.Contains(window.Descendants(), element =>
            (string?)element.Attribute(x + "Name") == "ImageGridPanel" &&
            (string?)element.Attribute("PrintRequested") == "OnPrintPhotosClicked");

        var source = File.ReadAllText(Path.Combine(assets, "MainWindow.xaml.cs"));
        var click = source[source.IndexOf("private async void OnPrintPhotosClicked", StringComparison.Ordinal)..
            source.IndexOf("private async void OnPrintPhotosInvoked", StringComparison.Ordinal)];
        var shortcut = source[source.IndexOf("private async void OnPrintPhotosInvoked", StringComparison.Ordinal)..
            source.IndexOf("private bool CanPrintPhotos", StringComparison.Ordinal)];
        foreach (var handler in new[] { click, shortcut })
        {
            Assert.Contains("CanPrintPhotos()", handler);
            Assert.Contains("await PrintSelectedPhotosAsync()", handler);
        }

        var selection = source[source.IndexOf("private IReadOnlyList<Core.Models.ImageEntry> GetPhotosForPrinting", StringComparison.Ordinal)..
            source.IndexOf("private async Task ShowPrintErrorAsync", StringComparison.Ordinal)];
        Assert.Matches(@"(?s)grid\.SelectedImages\.Count > 0.*ImageViewer\.CurrentEntry.*grid\.SelectedImage is.*OrderSelection\(\s*grid\.DisplayedEntries", selection);
    }

    [Fact]
    public void PreviewRouterGuardsInputAndModalContextsBeforePhotoActions()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "TestAssets", "MainWindow.xaml.cs");
        var source = File.ReadAllText(path);
        var routerStart = source.IndexOf(
            "private async Task<bool> HandlePhotoLibraryShortcutAsync",
            StringComparison.Ordinal);
        var routerEnd = source.IndexOf(
            "private bool CanRunPhotoLibraryShortcut",
            routerStart,
            StringComparison.Ordinal);

        Assert.True(routerStart >= 0);
        Assert.True(routerEnd > routerStart);
        var router = source[routerStart..routerEnd];
        Assert.Contains("IsInputOrDialogFocused(focused)", router);
        Assert.Contains("CanRunPhotoLibraryShortcut()", router);
        Assert.Contains("SetRatingFromShortcutAsync(rating)", router);
        var fileActions = router[router.IndexOf("VirtualKey.F2", StringComparison.Ordinal)..];
        Assert.Contains("VirtualKey.Delete", fileActions);
        foreach (string action in new[] { "RenameSelectedAsync()", "DeleteSelectedAsync()" })
        {
            var beforeAction = fileActions[..fileActions.IndexOf(action, StringComparison.Ordinal)];
            Assert.Matches(@"(?s)e\.Handled = true;.*if \(VideoEdit is .*ReportStatusOutcome\(.*return true;", beforeAction);
        }
    }
}
