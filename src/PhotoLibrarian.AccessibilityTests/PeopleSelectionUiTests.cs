// Copyright (c) Duncan Lawler. All Rights Reserved.
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using PhotoLibrarian.Controls;
using System.Collections.ObjectModel;

namespace PhotoLibrarian.AccessibilityTests;

public partial class App
{
    private async Task RunPeopleSelectionTestsAsync()
    {
        var faces = new ObservableCollection<string>(
            Enumerable.Range(1, 60).Select(index => $"Face {index}"));
        var grid = new VirtualizingPhotoGrid
        {
            ItemSize = 144,
            ItemHeight = 184,
            ItemsSource = faces
        };
        var layout = (Grid)_window.Content;
        var originalChildren = layout.Children.ToList();
        var originalTheme = layout.RequestedTheme;
        var originalBackground = layout.Background;
        var originalSize = _window.AppWindow.Size;
        layout.Children.Clear();
        layout.Children.Add(grid);
        Grid.SetRowSpan(grid, Math.Max(1, layout.RowDefinitions.Count));
        try
        {
            await Task.Delay(100);
            var selectionEvents = 0;
            grid.FlatSelectionChanged += (_, _) => selectionEvents++;
            grid.SelectFlatItemAt(1);
            Check(grid.FlatSelectedItems.SequenceEqual(new object[] { faces[1] }),
                "People grid selects a single face at the requested position");
            Check(ReferenceEquals(FocusManager.GetFocusedElement(layout.XamlRoot), grid),
                "People grid restores keyboard focus for the next action");

            var nextFace = faces[2];
            faces.RemoveAt(1);
            grid.SelectFlatItemAt(1);
            Check(grid.FlatSelectedItems.SequenceEqual(new object[] { nextFace }),
                "Removing a face selects its next neighbor, not the removed face");
            layout.RequestedTheme = ElementTheme.Light;
            await Task.Delay(100);
            await RunViewerUiCommandAsync("screenshot", "--output",
                Path.Combine(AppContext.BaseDirectory, "people-selection-light.png"));

            grid.SelectFlatItemAt(faces.Count - 1);
            faces.RemoveAt(faces.Count - 1);
            grid.SelectFlatItemAt(faces.Count);
            Check(grid.FlatSelectedItems.SequenceEqual(new object[] { faces[^1] }),
                "Removing the last face selects the previous remaining face");
            await Task.Delay(100);
            var scroll = (ScrollViewer)grid.FindName("ScrollContainer");
            Check(scroll.VerticalOffset > 0,
                "The next selected face is scrolled into view");
            layout.RequestedTheme = ElementTheme.Dark;
            layout.Background = new SolidColorBrush(Microsoft.UI.Colors.Black);
            _window.AppWindow.Resize(new Windows.Graphics.SizeInt32(640, 480));
            await Task.Delay(100);
            grid.SelectFlatItemAt(faces.Count - 1);
            await Task.Delay(100);
            await RunViewerUiCommandAsync("screenshot", "--output",
                Path.Combine(AppContext.BaseDirectory, "people-selection-dark.png"));

            grid.ItemsSource = new ObservableCollection<string> { "Next group face" };
            grid.SelectFlatItemAt(50);
            Check(grid.FlatSelectedItems.SequenceEqual(new object[] { "Next group face" }),
                "Selection clamps to the next group's available faces");
            grid.ItemsSource = new ObservableCollection<string>();
            grid.SelectFlatItemAt(0);
            Check(grid.FlatSelectedItems.Count == 0 && selectionEvents == 7,
                "Finishing review clears selection and notifies action state");
        }
        finally
        {
            layout.Children.Clear();
            foreach (var child in originalChildren) layout.Children.Add(child);
            layout.RequestedTheme = originalTheme;
            layout.Background = originalBackground;
            _window.AppWindow.Resize(originalSize);
        }
    }
}
