// Copyright (c) Duncan Lawler. All Rights Reserved.

using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using PhotoLibrarian.Services;
using PhotoLibrarian.Views;
using Windows.Foundation;
using Windows.Graphics;

namespace PhotoLibrarian.AccessibilityTests;

public partial class App
{
    private async Task RunLocalizationTestsAsync(bool preview)
    {
        var viewport = new Grid
        {
            FlowDirection = FlowDirection.LeftToRight,
            Style = (Style)Resources["TestSurfaceStyle"]
        };
        var host = new Grid();
        viewport.Children.Add(host);

        // Only mount these controls, never the production app, shell or view model.
        var settings = new SettingsPanel();
        var library = new ImageGridView();
        host.Children.Add(settings);
        host.Children.Add(library);
        ShowLocalizationSurface(settings, library, showSettings: true);
        var copyElements = DeclaredElements(settings).Concat(DeclaredElements(library)).ToArray();
        foreach (var element in copyElements)
        {
            if (element is ButtonBase or ComboBox or ToggleSwitch or NumberBox or Slider)
                ((Control)element).IsEnabled = false;
        }

        var mapProvider = FindFixturePart<ComboBox>(settings, "MapProviderCombo");
        var cacheSize = FindFixturePart<TextBlock>(settings, "CacheSizeText");
        var close = FindFixturePart<ButtonBase>(settings, "CloseSettingsButton");
        var modelLinks = new[]
        {
            FindFixturePart<HyperlinkButton>(settings, "ModelSetupLink"),
            FindFixturePart<HyperlinkButton>(settings, "ModelSourceLink")
        };
        var emptyState = FindFixturePart<Panel>(library, "EmptyState");
        var emptyCopy = emptyState.Children.OfType<TextBlock>().ToArray();

        string mapHeader = ResourceStrings.Get("MapProviderCombo/Header");
        string databaseSize = ResourceStrings.Get("IndexMaintenanceDatabaseSize");
        cacheSize.Text = FormatDatabaseSize(databaseSize);

        if (preview)
        {
            ExpandFixture();
            AddLocalizationPreviewControls(viewport, host, settings, library);
        }

        _window = new Window { Title = "Synthetic localization fixture", Content = viewport };
        var loaded = new TaskCompletionSource();
        viewport.Loaded += (_, _) => loaded.TrySetResult();
        _window.Activate();
        await loaded.Task.WaitAsync(TimeSpan.FromSeconds(10));

        if (preview)
        {
            await ResizeLocalizationViewportAsync(viewport, 1000);
            return;
        }

        Check(emptyCopy.Length >= 2 && emptyCopy.All(label => !string.IsNullOrWhiteSpace(label.Text)),
            "Empty library has visible-copy samples to exercise");
        Check(!string.IsNullOrWhiteSpace(mapHeader) && Equals(mapProvider.Header, mapHeader),
            "Settings x:Uid header matches the resource loaded from the production PRI");

        var failures = new List<string>();
        foreach (var (name, flow, pseudo) in new[]
        {
            ("English LTR", FlowDirection.LeftToRight, false),
            ("Expanded LTR", FlowDirection.LeftToRight, true),
            ("Expanded RTL", FlowDirection.RightToLeft, true)
        })
        {
            if (pseudo && flow == FlowDirection.LeftToRight)
            {
                ExpandFixture();
                Check(Equals(mapProvider.Header, PseudoLocalization.Expand(mapHeader)),
                    "Settings header uses expanded copy from the existing resource");
            }

            host.FlowDirection = flow;
            foreach (int width in new[] { 640, 1000 })
            {
                await ResizeLocalizationViewportAsync(viewport, width);
                ShowLocalizationSurface(settings, library, showSettings: true);
                viewport.UpdateLayout();
                var closeBounds = LayoutBounds(close, viewport);
                bool closeAtEnd = flow == FlowDirection.RightToLeft
                    ? closeBounds.Right <= width / 2.0
                    : closeBounds.Left >= width / 2.0;
                Record(FitsHorizontally(closeBounds, width) && closeAtEnd &&
                    closeBounds.Top >= 0 && closeBounds.Bottom <= viewport.ActualHeight + 1,
                    $"{name}, {width} DIPs: Settings Close fits on the trailing side");
                Record(modelLinks.All(link => FitsHorizontally(LayoutBounds(link, viewport), width)),
                    $"{name}, {width} DIPs: model setup links stay within the Settings width");

                ShowLocalizationSurface(settings, library, showSettings: false);
                viewport.UpdateLayout();
                Record(emptyCopy.All(label => FitsHorizontally(LayoutBounds(label, viewport), width) &&
                    !label.IsTextTrimmed && (!pseudo || label.Text.StartsWith('['))),
                    $"{name}, {width} DIPs: empty-library prompt fits without ellipsis");
            }
        }

        if (failures.Count > 0)
            throw new InvalidOperationException(string.Join(Environment.NewLine, failures));

        void ExpandFixture()
        {
            foreach (var element in copyElements)
                ExpandLocalCopy(element);
            cacheSize.Text = FormatDatabaseSize(PseudoLocalization.Expand(databaseSize));
        }

        void Record(bool condition, string description)
        {
            if (condition) _passed.Add(description);
            else failures.Add(description);
        }
    }

    private async Task ResizeLocalizationViewportAsync(Grid viewport, int width)
    {
        double scale = viewport.XamlRoot.RasterizationScale;
        _window.AppWindow.ResizeClient(new SizeInt32(
            (int)Math.Round(width * scale), (int)Math.Round(740 * scale)));
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (Math.Abs(viewport.ActualWidth - width) > 1)
        {
            if (DateTime.UtcNow >= deadline)
                throw new InvalidOperationException(
                    $"Localization fixture needs a {width}-DIP client width; got {viewport.ActualWidth:F1} DIPs.");
            await Task.Delay(25);
        }
    }

    private static void AddLocalizationPreviewControls(
        Grid viewport, Grid host, SettingsPanel settings, ImageGridView library)
    {
        viewport.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        viewport.RowDefinitions.Add(new RowDefinition());
        Grid.SetRow(host, 1);

        var surface = new ComboBox
        {
            ItemsSource = new[] { "Settings and model setup", "Empty library" },
            SelectedIndex = 0
        };
        AutomationProperties.SetName(surface, "Preview surface");
        var rtl = new ToggleSwitch { Header = "Right-to-left", IsOn = true };
        var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Padding = new Thickness(8) };
        controls.Children.Add(surface);
        controls.Children.Add(rtl);
        viewport.Children.Add(controls);
        host.FlowDirection = FlowDirection.RightToLeft;
        surface.SelectionChanged += (_, _) => ShowLocalizationSurface(settings, library, surface.SelectedIndex == 0);
        rtl.Toggled += (_, _) => host.FlowDirection =
            rtl.IsOn ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
    }

    private static string FormatDatabaseSize(string template) =>
        string.Format(CultureInfo.CurrentCulture, template, 1234);

    private static void ShowLocalizationSurface(FrameworkElement settings, FrameworkElement library, bool showSettings)
    {
        settings.Visibility = showSettings ? Visibility.Visible : Visibility.Collapsed;
        library.Visibility = showSettings ? Visibility.Collapsed : Visibility.Visible;
    }

    private static T FindFixturePart<T>(FrameworkElement surface, string name) where T : FrameworkElement =>
        surface.FindName(name) as T ??
        throw new InvalidOperationException($"Localization fixture could not find {surface.GetType().Name}.{name}.");

    private static Rect LayoutBounds(FrameworkElement element, FrameworkElement viewport) =>
        element.TransformToVisual(viewport).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));

    private static bool FitsHorizontally(Rect bounds, int width) =>
        bounds.Width > 0 && bounds.Height > 0 && bounds.Left >= -1 && bounds.Right <= width + 1;

    // Walk the declared content, not generated control templates or popup visuals.
    private static IEnumerable<FrameworkElement> DeclaredElements(FrameworkElement element)
    {
        yield return element;
        IEnumerable<FrameworkElement> children = element switch
        {
            Panel panel => panel.Children.OfType<FrameworkElement>(),
            Border { Child: FrameworkElement child } => [child],
            ContentControl { Content: FrameworkElement child } => [child],
            ItemsControl items => items.Items.OfType<FrameworkElement>(),
            _ => []
        };
        foreach (var child in children)
        {
            foreach (var descendant in DeclaredElements(child))
                yield return descendant;
        }
    }

    private static void ExpandLocalCopy(FrameworkElement element)
    {
        ExpandLocal(AutomationProperties.NameProperty);
        ExpandLocal(ToolTipService.ToolTipProperty);

        switch (element)
        {
            case TextBlock:
                ExpandLocal(TextBlock.TextProperty);
                break;
            case ContentControl:
                ExpandLocal(ContentControl.ContentProperty);
                break;
            case ComboBox:
                ExpandLocal(ComboBox.HeaderProperty);
                break;
            case ToggleSwitch:
                ExpandLocal(ToggleSwitch.HeaderProperty);
                break;
            case NumberBox:
                ExpandLocal(NumberBox.HeaderProperty);
                break;
        }

        void ExpandLocal(DependencyProperty property)
        {
            if (element.ReadLocalValue(property) is string value)
                element.SetValue(property, PseudoLocalization.Expand(value));
        }
    }
}
