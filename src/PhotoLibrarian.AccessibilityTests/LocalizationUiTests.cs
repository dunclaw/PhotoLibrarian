// Copyright (c) Duncan Lawler. All Rights Reserved.

using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using PhotoLibrarian.Services;
using PhotoLibrarian.Views;
using Windows.Foundation;
using Windows.Graphics;
using LibraryTarget = PhotoLibrarian.AccessibilityTests.LocalizationTargets.Library;
using SettingsTarget = PhotoLibrarian.AccessibilityTests.LocalizationTargets.Settings;

namespace PhotoLibrarian.AccessibilityTests;

public partial class App
{
    private async Task RunLocalizationTestsAsync(bool preview)
    {
        Check(PhotoLibrarian.App.ViewModel is null && PhotoLibrarian.App.MainWindow is null,
            "Localization uses no production shell or view model");
        var viewport = new Grid
        {
            FlowDirection = FlowDirection.LeftToRight,
            Style = (Style)Resources["TestSurfaceStyle"]
        };
        var host = new Grid();
        viewport.Children.Add(host);
        _window = new Window { Title = "Synthetic localization fixture", Content = viewport };
        var failures = new List<string>();

        foreach (bool pseudo in preview ? new[] { true } : new[] { false, true })
        {
            var settings = new SettingsPanel();
            var library = new ImageGridView();
            var firstUse = FindFixturePart<Panel>(library, LibraryTarget.FirstUseActions);
            var empty = FindFixturePart<ScrollViewer>(library, LibraryTarget.EmptyState);
            var firstUseStatus = FindFixturePart<TextBlock>(library, LibraryTarget.EmptyStateStatus);
            var add = FindFixturePart<Button>(library, LibraryTarget.AddExistingFolderButton);
            var import = FindFixturePart<Button>(library, LibraryTarget.FirstUseImportButton);
            var close = FindFixturePart<Button>(settings, SettingsTarget.CloseSettingsButton);
            var settingsScroll = FindFixturePart<ScrollViewer>(settings, SettingsTarget.SettingsScrollViewer);
            var recognition = FindFixturePart<Panel>(settings, SettingsTarget.RecognitionSection);
            var getLatest = FindFixturePart<Button>(settings, SettingsTarget.DownloadModelAssetsButton);
            var disclosure = FindFixturePart<TextBlock>(settings, SettingsTarget.TagDownloadDisclosureText);
            var cancel = FindFixturePart<Button>(settings, SettingsTarget.CancelModelDownloadButton);
            var progress = FindFixturePart<ProgressBar>(settings, SettingsTarget.ModelDownloadProgressBar);
            var message = FindFixturePart<TextBlock>(settings, SettingsTarget.ModelDownloadMessageText);
            var advanced = FindFixturePart<Expander>(settings, SettingsTarget.AdvancedModelSettings);
            var chooseFolder = FindFixturePart<Button>(settings, SettingsTarget.ChooseModelDirectoryButton);
            var resetFolder = FindFixturePart<Button>(settings, SettingsTarget.ResetModelDirectoryButton);
            var importGuidance = FindFixturePart<TextBlock>(settings, SettingsTarget.ModelImportGuidanceText);
            var importModel = FindFixturePart<Button>(settings, SettingsTarget.ImportModelAssetsButton);

            // Set pseudo text before Loading so production one-time x:Bind names read the expanded labels.
            foreach (var element in DeclaredElements(settings).Concat(DeclaredElements(library)))
            {
                if (pseudo)
                    ExpandLocalCopy(element);
                if (element is ButtonBase or ComboBox or ToggleSwitch or NumberBox or Slider)
                    ((Control)element).IsEnabled = !preview && (element == add || element == import || element == getLatest);
            }
            Check(!chooseFolder.IsEnabled && !resetFolder.IsEnabled && !importModel.IsEnabled &&
                (!preview || (!add.IsEnabled && !import.IsEnabled && !getLatest.IsEnabled)),
                "Model storage actions and preview commands are disabled before showing the fixture");

            ShowCopy(firstUseStatus, FixtureCopy("LibraryGridFirstUse", pseudo));
            empty.Visibility = firstUse.Visibility = Visibility.Visible;
            getLatest.Visibility = importModel.Visibility = Visibility.Visible;
            ShowCopy(disclosure, FixtureCopy("TagModelDownloadDisclosure", pseudo,
                "Fixture model", "32 MB", @"C:\Fixture\Recognition\Models"));
            ShowCopy(importGuidance, FixtureCopy("TagModelImportGuidance", pseudo,
                "fixture.onnx", "fixture-labels.txt"));

            host.Children.Clear();
            host.Children.Add(settings);
            host.Children.Add(library);
            ShowLocalizationSurface(settings, library, showSettings: preview);
            if (!viewport.IsLoaded)
            {
                var loaded = new TaskCompletionSource();
                viewport.Loaded += (_, _) => loaded.TrySetResult();
                _window.Activate();
                await loaded.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }

            if (preview)
            {
                AddLocalizationPreviewControls(viewport, host, settings, library);
                await ResizeLocalizationViewportAsync(viewport, 1000);
                return;
            }

            foreach (var flow in pseudo
                ? new[] { FlowDirection.LeftToRight, FlowDirection.RightToLeft }
                : new[] { FlowDirection.LeftToRight })
            {
                host.FlowDirection = flow;
                string mode = $"{(pseudo ? "Expanded" : "English")} {(flow == FlowDirection.RightToLeft ? "RTL" : "LTR")}";
                foreach (int width in new[] { 640, 1000 })
                {
                    await ResizeLocalizationViewportAsync(viewport, width);
                    string at = $"{mode}, {width} DIPs";
                    ShowLocalizationSurface(settings, library, showSettings: false);
                    viewport.UpdateLayout();
                    Record(Fits(firstUseStatus, empty) && !firstUseStatus.IsTextTrimmed &&
                        FitsFirstUseAction(add, empty, FixtureCopy("LibraryGridAddFolder/Text", pseudo)) &&
                        FitsFirstUseAction(import, empty, FixtureCopy("LibraryGridImport/Text", pseudo)) &&
                        LayoutBounds(add, empty).Bottom <= LayoutBounds(import, empty).Top + 1,
                        $"{at}: first-use status, Add and Import fit in order with matching accessible labels");
                    if (width == 640)
                        await VerifyFirstUseActionsAsync(library, add, import);

                    ShowLocalizationSurface(settings, library, showSettings: true);
                    advanced.IsExpanded = false;
                    viewport.UpdateLayout();
                    var closeBounds = LayoutBounds(close, viewport);
                    bool closeAtEnd = flow == FlowDirection.RightToLeft
                        ? closeBounds.Right <= width / 2.0
                        : closeBounds.Left >= width / 2.0;
                    Record(Fits(close, viewport) && closeAtEnd,
                        $"{at}: Settings Close fits on the trailing side");

                    await BringIntoViewAsync(getLatest, settingsScroll);
                    Record(recognition.Children.Contains(getLatest) && Fits(getLatest, settingsScroll) &&
                        FitsHorizontally(disclosure, settingsScroll) && !disclosure.IsTextTrimmed &&
                        Equals(getLatest.Content, FixtureCopy("GetLatestTagModelButton/Content", pseudo)),
                        $"{at}: Recognition download and disclosure fit with Advanced closed");
                    if (width == 640)
                    {
                        await InvokeFixtureButtonAsync(getLatest);
                        _passed.Add($"{at}: Get latest Model accepts Invoke without a model service");
                    }

                    cancel.Visibility = progress.Visibility = Visibility.Visible;
                    progress.Value = 37.5;
                    ShowCopy(message, FixtureCopy("TagModelDownloading", pseudo, "Fixture model", "12 MB", "32 MB"));
                    await BringIntoViewAsync(message, settingsScroll);
                    Record(FitsHorizontally(cancel, settingsScroll) && FitsHorizontally(progress, settingsScroll) &&
                        Fits(message, settingsScroll) && !message.IsTextTrimmed,
                        $"{at}: setup progress, its message and Cancel fit");

                    cancel.Visibility = progress.Visibility = Visibility.Collapsed;
                    ShowCopy(message, FixtureCopy("TagModelDownloadFailed", pseudo, "Fixture error"));
                    await BringIntoViewAsync(message, settingsScroll);
                    Record(Fits(message, settingsScroll) && !message.IsTextTrimmed,
                        $"{at}: setup error fits without ellipsis");
                    ShowCopy(message, "");

                    advanced.IsExpanded = true;
                    await BringIntoViewAsync(importModel, settingsScroll);
                    Record(FitsHorizontally(chooseFolder, settingsScroll) && FitsHorizontally(resetFolder, settingsScroll) &&
                        Fits(importModel, settingsScroll) && FitsHorizontally(importGuidance, settingsScroll) &&
                        !importGuidance.IsTextTrimmed,
                        $"{at}: Advanced model folder, reset and offline import fit");
                }
            }
        }

        if (failures.Count > 0)
            throw new InvalidOperationException(string.Join(Environment.NewLine, failures));

        void Record(bool condition, string description)
        {
            if (condition) _passed.Add(description);
            else failures.Add(description);
        }
    }

    private async Task VerifyFirstUseActionsAsync(ImageGridView library, Button add, Button import)
    {
        var importRequested = new TaskCompletionSource<object?>();
        RoutedEventHandler onImport = (sender, _) => importRequested.TrySetResult(sender);
        library.ImportRequested += onImport;
        try
        {
            await InvokeFixtureButtonAsync(add);
            await InvokeFixtureButtonAsync(import);
            Check(ReferenceEquals(await importRequested.Task.WaitAsync(TimeSpan.FromSeconds(5)), import),
                "First-use Add and Import accept Invoke; Import reaches the production event with no shell attached");
        }
        finally
        {
            library.ImportRequested -= onImport;
        }
    }

    private static async Task InvokeFixtureButtonAsync(Button button)
    {
        var peer = FrameworkElementAutomationPeer.FromElement(button) ??
            FrameworkElementAutomationPeer.CreatePeerForElement(button);
        if (peer?.GetPattern(PatternInterface.Invoke) is not IInvokeProvider invoke)
            throw new InvalidOperationException($"Localization fixture action {button.Name} has no Invoke pattern.");

        var clicked = new TaskCompletionSource();
        RoutedEventHandler onClick = (_, _) => clicked.TrySetResult();
        button.Click += onClick;
        try
        {
            invoke.Invoke();
            await clicked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            button.Click -= onClick;
        }
    }

    private static async Task BringIntoViewAsync(FrameworkElement target, ScrollViewer viewport)
    {
        viewport.UpdateLayout();
        var previous = LayoutBounds(target, viewport);
        var deadline = DateTime.UtcNow.AddSeconds(2);
        do
        {
            // Expanding a section can invalidate a scroll request made during its first layout.
            if (!FitsVertically(previous, viewport))
                target.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = 0.5 });
            await Task.Delay(25);
            viewport.UpdateLayout();
            var bounds = LayoutBounds(target, viewport);
            if (FitsVertically(bounds, viewport) && bounds == previous) return;
            previous = bounds;
        } while (DateTime.UtcNow < deadline);
        throw new TimeoutException($"Localization fixture could not bring {target.Name} into view: {previous}.");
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

    private static string FixtureCopy(string key, bool pseudo, params object[] values)
    {
        string template = ResourceStrings.Get(key);
        if (pseudo)
            template = PseudoLocalization.Expand(template);
        return values.Length == 0 ? template : string.Format(CultureInfo.CurrentCulture, template, values);
    }

    private static void ShowCopy(TextBlock text, string copy)
    {
        text.Text = copy;
        text.Visibility = copy.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static void ShowLocalizationSurface(FrameworkElement settings, FrameworkElement library, bool showSettings)
    {
        settings.Visibility = showSettings ? Visibility.Visible : Visibility.Collapsed;
        library.Visibility = showSettings ? Visibility.Collapsed : Visibility.Visible;
    }

    private static T FindFixturePart<T>(FrameworkElement surface, Enum target) where T : FrameworkElement =>
        surface.FindName(target.ToString()) as T ??
        throw new InvalidOperationException(
            $"Localization fixture expected {surface.GetType().Name}.{target} to be {typeof(T).Name}.");

    private static Rect LayoutBounds(FrameworkElement element, FrameworkElement viewport) =>
        element.TransformToVisual(viewport).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));

    private static bool FitsFirstUseAction(Button button, FrameworkElement viewport, string expectedLabel) =>
        Fits(button, viewport) && button.Content is TextBlock label &&
        Fits(label, viewport) && !label.IsTextTrimmed &&
        label.Text == expectedLabel && AutomationProperties.GetName(button) == expectedLabel;

    private static bool Fits(FrameworkElement element, FrameworkElement viewport)
    {
        var bounds = LayoutBounds(element, viewport);
        return FitsHorizontally(bounds, viewport) && FitsVertically(bounds, viewport);
    }

    private static bool FitsHorizontally(FrameworkElement element, FrameworkElement viewport) =>
        FitsHorizontally(LayoutBounds(element, viewport), viewport);

    private static bool FitsHorizontally(Rect bounds, FrameworkElement viewport) =>
        bounds.Width > 0 && bounds.Height > 0 && bounds.Left >= -1 && bounds.Right <= viewport.ActualWidth + 1;

    private static bool FitsVertically(Rect bounds, FrameworkElement viewport) =>
        bounds.Height > 0 && bounds.Top >= -1 && bounds.Bottom <= viewport.ActualHeight + 1;

    // Walk the declared content, not generated control templates or popup visuals.
    private static IEnumerable<FrameworkElement> DeclaredElements(FrameworkElement element)
    {
        yield return element;
        IEnumerable<FrameworkElement> children = element switch
        {
            UserControl { Content: FrameworkElement child } => [child],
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
            case Expander:
                ExpandLocal(Expander.HeaderProperty);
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
