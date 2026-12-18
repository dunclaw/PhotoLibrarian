// Copyright (c) Duncan Lawler. All Rights Reserved.
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using PhotoLibrarian.Controls;
using PhotoLibrarian.Core.Models;
using PhotoLibrarian.Core.Services;
using PhotoLibrarian.ViewModels;
using PhotoLibrarian.Views;
using System.Collections.ObjectModel;
using System.Text.Json;
using Windows.Graphics;
using Windows.System;

namespace PhotoLibrarian.AccessibilityTests;

/// <summary>Isolated UI-thread tests: synthetic entries, no library, files, or thumbnail loading.</summary>
public partial class App : Application
{
    private Window _window = null!;
    private readonly List<string> _passed = [];
    private VirtualizingPhotoGrid _grid = null!;
    private readonly ObservableCollection<PhotoGroup> _groups = [];

    public App()
    {
        UnhandledException += (_, args) =>
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "accessibility-results.json"),
                JsonSerializer.Serialize(new { passed = _passed, failure = args.Exception.ToString() }));
        InitializeComponent();
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        if (Environment.GetCommandLineArgs().Contains("--motion-photo"))
        {
            await RunMotionPhotoSuiteAsync();
            return;
        }
        string? failure = null;
        try
        {
            if (Environment.GetCommandLineArgs().Contains("--localization"))
            {
                bool preview = Environment.GetCommandLineArgs().Contains("--preview");
                await RunLocalizationTestsAsync(preview);
                if (!preview) await FinishAsync(null);
                return;
            }
            if (Environment.GetCommandLineArgs().Contains("--people-selection"))
            {
                _window = new Window { Title = "People selection regression", Content = new Grid() };
                _window.AppWindow.Resize(new SizeInt32(920, 700));
                _window.Activate();
                await RunPeopleSelectionTestsAsync();
                await FinishAsync(null);
                return;
            }
            if (Environment.GetCommandLineArgs().Contains("--feedback"))
            {
                await RunFeedbackServiceTestsAsync();
                await FinishAsync(null);
                return;
            }
            if (Environment.GetCommandLineArgs().Contains("--dialogs"))
            {
                await RunDialogServiceTestsAsync();
                await FinishAsync(null);
                return;
            }
            if (Environment.GetCommandLineArgs().Contains("--map-geotag"))
            {
                if (await RunMapGeotagDialogTestsAsync()) await FinishAsync(null);
                return;
            }
            if (Environment.GetCommandLineArgs().Contains("--recovery"))
            {
                if (Environment.GetCommandLineArgs().Contains("--preview"))
                {
                    var recovery = new RecoveryWindow();
                    _window = recovery;
                    recovery.Activate();
                    var candidate = new FileEditRecoveryCandidate(
                        @"C:\Example\EditHistory\session\transaction", @"C:\Example\Photos\photo.cr3",
                        new FileEditRecoveryInspection(FileEditRecoveryStatus.Ready));
                    await recovery.ResolveAsync(@"C:\Example\EditHistory", [candidate]);
                    recovery.CloseAfterRecovery();
                    Exit();
                    return;
                }
                _window = new Window { Title = "Recovery test host", Content = new Grid() };
                _window.Activate();
                await RecoveryUiTests.RunAsync(_passed);
                await FinishAsync(null);
                return;
            }
            if (Environment.GetCommandLineArgs().Contains("--editor-clipping"))
            {
                await RunEditorClippingTestsAsync();
                if (Environment.GetCommandLineArgs().Contains("--preview")) return;
                await FinishAsync(null);
                return;
            }
            if (Environment.GetCommandLineArgs().Contains("--editor-comparison"))
            {
                await RunEditorComparisonTestsAsync();
                if (Environment.GetCommandLineArgs().Contains("--preview")) return;
                await FinishAsync(null);
                return;
            }
            if (Environment.GetCommandLineArgs().Contains("--comparison"))
            {
                await RunComparisonTestsAsync();
                if (Environment.GetCommandLineArgs().Contains("--preview")) return;
                await FinishAsync(null);
                return;
            }
            if (Environment.GetCommandLineArgs().Contains("--edit-history"))
            {
                await RunEditHistoryTestsAsync();
                if (Environment.GetCommandLineArgs().Contains("--preview")) return;
                await FinishAsync(null);
                return;
            }
            if (Environment.GetCommandLineArgs().Contains("--photo-fuse"))
            {
                var fuseLayout = new Grid();
                _window = new Window { Title = "Photo Fuse synthetic UI regression", Content = fuseLayout };
                _window.AppWindow.Resize(new SizeInt32(1200, 900));
                _window.Activate();
                await Task.Delay(300);
                await PhotoFuseUiTests.RunAsync(fuseLayout, _passed,
                    Environment.GetCommandLineArgs().Contains("--preview"));
                await FinishAsync(null);
                return;
            }
            if (Environment.GetCommandLineArgs().Contains("--slideshow"))
            {
                await RunSlideshowTestsAsync();
                return;
            }
            if (Environment.GetCommandLineArgs().Contains("--retouch"))
            {
                _window = await RetouchEditorFixture.OpenAsync(this);
                return;
            }
            if (Environment.GetCommandLineArgs().Contains("--edit-presets"))
            {
                await RunEditPresetsTestsAsync();
                return;
            }
            if (Environment.GetCommandLineArgs().Contains("--viewer-focus"))
            {
                await RunViewerFocusTestsAsync();
            }
            else if (Environment.GetCommandLineArgs().Contains("--video-soundtrack"))
            {
                await RunVideoSoundtrackTestsAsync(Environment.GetCommandLineArgs().Contains("--preview"));
                if (Environment.GetCommandLineArgs().Contains("--preview")) return;
            }
            else if (Environment.GetCommandLineArgs().Contains("--video-saturation"))
            {
                bool preview = Environment.GetCommandLineArgs().Contains("--preview");
                await RunVideoColorTestsAsync(preview);
                if (preview) return;
            }
            else if (Environment.GetCommandLineArgs().Contains("--video-context-menu"))
            {
                await RunVideoContextMenuTestsAsync();
            }
            else if (Environment.GetCommandLineArgs().Contains("--viewer-context-menu"))
            {
                await RunViewerContextMenuTestsAsync();
            }
            else
            {
                _grid = new VirtualizingPhotoGrid { ItemSize = 120 };
                var group = new PhotoGroup { Header = "Synthetic photos" };
                for (int i = 0; i < 10_000; i++)
                    group.Items.Add(new ImageThumbnailViewModel(new ImageEntry
                    {
                        Id = i + 1,
                        FileName = $"Photo-{i:D5}.jpg",
                        FilePath = $@"C:\SyntheticPhotos\Photo-{i:D5}.jpg"
                    }) { IsLoading = false });
                _groups.Add(group);
                _grid.SetGroups(_groups);
                var layout = new Grid();
                layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                layout.RowDefinitions.Add(new RowDefinition());
                layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var before = new Button { Content = "Before grid" };
                var after = new Button { Content = "After grid" };
                layout.Children.Add(before);
                layout.Children.Add(_grid);
                layout.Children.Add(after);
                Grid.SetRow(_grid, 1);
                Grid.SetRow(after, 2);
                _window = new Window { Title = "Photo grid accessibility regression", Content = layout };
                _window.AppWindow.Resize(new SizeInt32(920, 700));
                _window.Activate();
                await Task.Delay(500);
                if (Environment.GetCommandLineArgs().Contains("--preview")) return;
                await RunTestsAsync(group, before, after);
                await RunPeopleSelectionTestsAsync();
                await RunViewerCommandTestsAsync();
                if (Environment.GetCommandLineArgs().Contains("--viewer-preview"))
                {
                    var preview = (Grid)_window.Content;
                    var themeToggle = new Button
                    {
                        Content = "Switch preview theme",
                        HorizontalAlignment = HorizontalAlignment.Left,
                        VerticalAlignment = VerticalAlignment.Bottom,
                        Margin = new Thickness(12)
                    };
                    AutomationProperties.SetAutomationId(themeToggle, "TestPreviewTheme");
                    themeToggle.Click += (_, _) =>
                        preview.RequestedTheme = preview.RequestedTheme == ElementTheme.Dark
                            ? ElementTheme.Light : ElementTheme.Dark;
                    Grid.SetRow(themeToggle, 1);
                    preview.Children.Add(themeToggle);
                    return;
                }
            }
        }
        catch (Exception exception)
        {
            failure = exception.ToString();
        }
        await FinishAsync(failure);
    }

    private async Task FinishAsync(string? failure)
    {
        var result = new { passed = _passed, failure };
        await File.WriteAllTextAsync(Path.Combine(AppContext.BaseDirectory, "accessibility-results.json"),
            JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
        _window?.Close();
        Exit();
    }

    private async Task RunTestsAsync(PhotoGroup group, Button before, Button after)
    {
        var root = FrameworkElementAutomationPeer.CreatePeerForElement(_grid);
        Check(root.GetAutomationControlType() == AutomationControlType.List, "Grid has list semantics");
        Check(root.GetAutomationId() == "PhotoGrid" && root.GetName() == "Photos", "Localized grid name and stable ID");
        Check(!string.IsNullOrWhiteSpace(root.GetHelpText()), "Keyboard help is exposed");
        var children = root.GetChildren();
        Check(children.Count is > 0 and < 150, "10,000 photos expose fewer than 150 realized peers");
        Check(children.Select(peer => peer.GetName()).SequenceEqual(
            children.Select(peer => peer.GetName()).Order()), "Peers follow visual photo order");
        Check(children.All(peer => peer.GetAutomationControlType() == AutomationControlType.ListItem &&
            peer.GetChildren().Count == 0), "No pooled image/loading/label descendants leak into UIA");
        var first = children[0];
        var second = children[1];
        var firstSelection = (ISelectionItemProvider)first.GetPattern(PatternInterface.SelectionItem);
        var secondSelection = (ISelectionItemProvider)second.GetPattern(PatternInterface.SelectionItem);
        var selection = (ISelectionProvider)root.GetPattern(PatternInterface.Selection);
        firstSelection.Select();
        secondSelection.AddToSelection();
        Check(selection.CanSelectMultiple && !selection.IsSelectionRequired &&
            selection.GetSelection().Length == 2, "Selection and additive UIA selection match grid");
        firstSelection.RemoveFromSelection();
        Check(!firstSelection.IsSelected && secondSelection.IsSelected &&
            _grid.SelectedItems.Count == 1, "UIA removal preserves other selections");
        ImageThumbnailViewModel? opened = null;
        _grid.ItemDoubleClicked += (_, item) => opened = item;
        ((IInvokeProvider)first.GetPattern(PatternInterface.Invoke)).Invoke();
        Check(ReferenceEquals(opened, group.Items[0]) && firstSelection.IsSelected, "Invoke opens the identified photo");

        before.Focus(FocusState.Keyboard);
        await PressAsync(VirtualKey.Tab);
        Check(first.HasKeyboardFocus(), "Tab enters grid at logical photo");
        await PressAsync(VirtualKey.Control, VirtualKey.Right);
        Check(second.HasKeyboardFocus() && firstSelection.IsSelected && !secondSelection.IsSelected,
            "Ctrl+Right moves focus independently of selection");
        await PressAsync(VirtualKey.Control, VirtualKey.Space);
        Check(firstSelection.IsSelected && secondSelection.IsSelected, "Ctrl+Space toggles focused photo");
        await PressAsync(VirtualKey.Shift, VirtualKey.Right);
        Check(_grid.SelectedItems.Count == 2 && _grid.SelectedItems.Contains(group.Items[2]),
            "Shift+Right extends range from anchor");
        ContextMenuRequestedEventArgs? context = null;
        _grid.ContextMenuRequested += (_, value) => context = value;
        await PressAsync(VirtualKey.Shift, VirtualKey.F10);
        Check(ReferenceEquals(context?.PrimaryItem, group.Items[2]), "Shift+F10 requests focused photo actions");
        await PressAsync(VirtualKey.Application);
        Check(ReferenceEquals(context?.PrimaryItem, group.Items[2]), "Menu key requests photo actions");
        await PressAsync(VirtualKey.Tab);
        Check(ReferenceEquals(FocusManager.GetFocusedElement(_grid.XamlRoot), after),
            "Tab leaves grid without traversing pooled visuals");
        _grid.Focus(FocusState.Keyboard);
        await PressAsync(VirtualKey.End);
        await Task.Delay(200);
        Check(_grid.PrimaryItem == group.Items[^1], "End reaches last photo across virtualized rows");
        Check(root.GetChildren().Count < 150 && first.GetName() == "Photo-00000.jpg" && first.IsOffscreen(),
            "Recycling stays bounded and old peer never adopts recycled label");
        Check(first.GetBoundingRectangle().IsEmpty || first.GetBoundingRectangle().Height <= 0,
            "Unrealized photo has no visible bounds");
        Check(selection.GetSelection().Length == 1, "Selection remains available at end of library");
        ((IScrollItemProvider)first.GetPattern(PatternInterface.ScrollItem)).ScrollIntoView();
        await Task.Delay(200);
        Check(!first.IsOffscreen(), "ScrollItem realizes original photo without changing its identity");
        first.SetFocus();
        await PressAsync(VirtualKey.Control, VirtualKey.A);
        Check(_grid.SelectedItems.Count == 10_000 && selection.GetSelection().Length == 10_000 &&
            root.GetChildren().Count < 150, "Select all does not realize the library");
        await PressAsync(VirtualKey.Escape);
        Check(selection.GetSelection().Length == 0 && first.HasKeyboardFocus(),
            "Escape clears selection without losing logical focus");
        _grid.IsEnabled = false;
        bool disabledRejected = false;
        try { firstSelection.Select(); }
        catch (ElementNotEnabledException) { disabledRejected = true; }
        Check(disabledRejected, "Disabled grid rejects UIA actions");
        _grid.IsEnabled = true;
        group.Items.RemoveAt(0);
        bool staleRejected = false;
        try { first.GetName(); }
        catch (ElementNotAvailableException) { staleRejected = true; }
        Check(staleRejected && root.GetChildren()[0].GetName() == "Photo-00001.jpg",
            "Data mutation invalidates old peers and refreshes current labels");
        var oldPeer = root.GetChildren()[0];
        group.Items = [new ImageThumbnailViewModel(new ImageEntry
        {
            Id = 20_001, FileName = "Replacement.jpg", FilePath = @"C:\SyntheticPhotos\Replacement.jpg"
        }) { IsLoading = false }];
        bool replacementRejected = false;
        try { oldPeer.GetName(); }
        catch (ElementNotAvailableException) { replacementRejected = true; }
        Check(replacementRejected && root.GetChildren()[0].GetName() == "Replacement.jpg",
            "Replacing a group's item collection invalidates prior identities");
        var next = new ImageThumbnailViewModel(new ImageEntry
        {
            Id = 20_002, FileName = "Next-group.jpg", FilePath = @"C:\SyntheticPhotos\Next-group.jpg"
        }) { IsLoading = false };
        _groups.Add(new PhotoGroup { Header = "Next group", Items = [next] });
        await PressAsync(VirtualKey.Home);
        await PressAsync(VirtualKey.Right);
        Check(ReferenceEquals(_grid.PrimaryItem, next) &&
            root.GetChildren().Select(peer => peer.GetName()).SequenceEqual(["Replacement.jpg", "Next-group.jpg"]),
            "Keyboard navigation and peer order cross group headers correctly");
        _groups.Clear();
        Check(root.GetChildren().Count == 0 && selection.GetSelection().Length == 0,
            "Empty results expose no stale photos or selection");
        _grid.ItemsSource = new[] { "Flat item" };
        Check(root.GetPattern(PatternInterface.Selection) is null && root.GetAutomationId() != "PhotoGrid",
            "Flat-template surfaces do not inherit grouped-photo patterns or IDs");
    }

    private void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException(name);
        _passed.Add(name);
    }

    private async Task RunVideoSoundtrackTestsAsync(bool preview)
    {
        var ribbon = new TopRibbon();
        var layout = new Grid { Style = (Style)Resources["TestSurfaceStyle"] };
        ribbon.VerticalAlignment = VerticalAlignment.Top;
        layout.Children.Add(ribbon);
        if (preview)
            layout.RequestedTheme = Environment.GetCommandLineArgs().Contains("--dark") ? ElementTheme.Dark : ElementTheme.Light;
        _window = new Window { Title = "Video audio toolbar test", Content = layout };
        int width = preview && Environment.GetCommandLineArgs().Contains("--compact") ? 950 : 1400;
        _window.AppWindow.Resize(new SizeInt32(width, 360));
        ribbon.SetPhotoContext(hasPhoto: true, editorActive: false);
        ribbon.SetVideoMode(true);
        var videoInfo = new VideoTrimInfo(TimeSpan.FromSeconds(2), FramesPerSecond: 24, HasAudio: true);
        _window.Activate();
        await Task.Delay(150);
        var toolbar = (CommandBar)FindControl(ribbon, "VideoEditToolbar");
        var audioFlyout = (Flyout)FlyoutBase.GetAttachedFlyout(toolbar);
        if (preview)
        {
            ribbon.SetVideoTrimInfo(videoInfo);
            if (Environment.GetCommandLineArgs().Contains("--music"))
                ribbon.SetVideoSoundtrackPath(@"C:\SyntheticPhotos\track.wav");
            audioFlyout.ShowAt(toolbar);
            return;
        }

        var music = (AppBarButton)FindVideoCommand("VideoEditSoundtrack");
        var remove = (AppBarToggleButton)FindVideoCommand("VideoEditRemoveAudio");
        var export = (AppBarButton)FindVideoCommand("VideoEditExport");
        var audio = (AppBarButton)FindVideoCommand("VideoEditAudio");
        var audioControls = ((StackPanel)audioFlyout.Content).Children.OfType<Control>()
            .ToDictionary(control => AutomationProperties.GetAutomationId(control));
        var volumeSlider = (Slider)audioControls["VideoEditVolumeSlider"];
        var keepOriginal = (CheckBox)audioControls["VideoEditKeepOriginalAudio"];
        var balance = (Slider)audioControls["VideoEditOriginalAudioBalance"];
        var wind = (CheckBox)audioControls["VideoEditReduceWindNoise"];
        var speech = (CheckBox)audioControls["VideoEditEnhanceSpeech"];
        var menu = (MenuFlyout)music.Flyout;
        var choose = (MenuFlyoutItem)menu.Items[0];
        var clear = (MenuFlyoutItem)menu.Items[1];
        int pickerRequests = 0;
        int changes = 0;
        ribbon.VideoSoundtrackPickerClicked += (_, _) => pickerRequests++;
        ribbon.VideoEditOptionsChanged += (_, _) => changes++;

        Check(music.IsEnabled && !clear.IsEnabled && !ribbon.HasVideoEditChanges,
            "Music selection is optional and available in the video ribbon");
        Check(AutomationProperties.GetName(music) == "Add music" &&
            choose.Text == "Choose audio file\u2026" && clear.Text == "Clear music",
            "Music commands have localized, accessible labels");

        menu.ShowAt(music);
        await Task.Delay(100);
        var choosePeer = FrameworkElementAutomationPeer.CreatePeerForElement(choose);
        ((IInvokeProvider)choosePeer.GetPattern(PatternInterface.Invoke)).Invoke();
        await Task.Delay(100);
        Check(pickerRequests == 1 && changes == 0, "Opening the picker does not change the edit");

        foreach (bool removeAudio in new[] { false, true })
        {
            remove.IsChecked = removeAudio;
            ribbon.SetVideoSoundtrackPath(@"C:\SyntheticPhotos\track.wav");
            Check(ribbon.TryGetVideoEditOptions(out var selected) && selected.SoundtrackPath is not null &&
                ribbon.HasVideoEditChanges && clear.IsEnabled && !remove.IsEnabled &&
                AutomationProperties.GetName(music) == "Music: track.wav", "Selected music replaces the source audio mode");
            ribbon.SetVideoEditState(false, preparing: false, hasPreview: true, progress: 100, status: "");
            menu.ShowAt(music);
            await Task.Delay(100);
            int beforeClear = changes;
            var clearPeer = FrameworkElementAutomationPeer.CreatePeerForElement(clear);
            ((IInvokeProvider)clearPeer.GetPattern(PatternInterface.Invoke)).Invoke();
            await Task.Delay(100);
            Check(ribbon.TryGetVideoEditOptions(out var cleared) && cleared.SoundtrackPath is null && !export.IsEnabled &&
                cleared.RemoveAudio == removeAudio && remove.IsEnabled && !clear.IsEnabled &&
                ribbon.HasVideoEditChanges == removeAudio && changes == beforeClear + 1,
                "Clearing music restores the prior audio mode and invalidates the prepared preview");
        }

        remove.IsChecked = false;
        ribbon.SetVideoTrimInfo(videoInfo with { HasAudio = false });
        Check(!audio.IsEnabled && !wind.IsEnabled && !speech.IsEnabled && !ribbon.HasVideoEditChanges,
            "Audio options are unavailable for a video without audio");
        ribbon.SetVideoTrimInfo(videoInfo);
        Check(audio.IsEnabled && wind.IsEnabled && speech.IsEnabled && !ribbon.HasVideoEditChanges &&
            ribbon.TryGetVideoEditOptions(out var initial) && initial.AudioVolumePercent == 100 &&
            !initial.ReduceWindNoise && !initial.EnhanceSpeech, "Source audio enables neutral-by-default audio options");

        toolbar.IsOpen = true;
        await Task.Delay(100);
        var audioPeer = FrameworkElementAutomationPeer.CreatePeerForElement(audio);
        Check(audioPeer.GetName() == "Audio" && audioPeer.GetPattern(PatternInterface.Invoke) is IInvokeProvider,
            "The overflow offers a localized Audio command with Invoke");
        ((IInvokeProvider)audioPeer.GetPattern(PatternInterface.Invoke)).Invoke();
        await Task.Delay(100);
        Check(ribbon.IsVideoAudioFlyoutOpen && !toolbar.IsOpen,
            "Invoking Audio replaces the overflow with the unobstructed audio flyout");
        var sliderPeer = FrameworkElementAutomationPeer.CreatePeerForElement(volumeSlider);
        var range = (IRangeValueProvider)sliderPeer.GetPattern(PatternInterface.RangeValue);
        Check(sliderPeer.GetName() == "Export volume (percent)" &&
            sliderPeer.GetAutomationId() == "VideoEditVolumeSlider" &&
            range.Minimum == 0 && range.Maximum == 100 && !range.IsReadOnly,
            "The volume slider exposes a named, attenuation-only UI Automation range");
        ribbon.SetVideoEditState(false, preparing: false, hasPreview: true, progress: 100, status: "");
        int beforeVolume = changes;
        range.SetValue(40);
        await Task.Delay(100);
        Check(ribbon.TryGetVideoEditOptions(out var quieter) && quieter.AudioVolumePercent == 40 &&
            ribbon.HasVideoEditChanges && !export.IsEnabled && changes == beforeVolume + 1 &&
            volumeSlider.Header is string header && header.Contains("40", StringComparison.Ordinal),
            "Changing volume updates the displayed level and immediately invalidates the prepared export");
        var windPeer = FrameworkElementAutomationPeer.CreatePeerForElement(wind);
        var speechPeer = FrameworkElementAutomationPeer.CreatePeerForElement(speech);
        var toggleWind = (IToggleProvider)windPeer.GetPattern(PatternInterface.Toggle);
        var toggleSpeech = (IToggleProvider)speechPeer.GetPattern(PatternInterface.Toggle);
        Check(windPeer.GetName() == "Reduce wind noise" && speechPeer.GetName() == "Enhance speech" &&
            toggleWind.ToggleState == ToggleState.Off && toggleSpeech.ToggleState == ToggleState.Off &&
            ToolTipService.GetToolTip(wind) is string { Length: > 0 } &&
            ToolTipService.GetToolTip(speech) is string { Length: > 0 },
            "Cleanup controls expose localized names, contextual help, and unchecked toggle states");
        ribbon.SetVideoEditState(false, preparing: false, hasPreview: true, progress: 100, status: "");
        int beforeCleanup = changes;
        toggleWind.Toggle();
        await Task.Delay(100);
        Check(ribbon.TryGetVideoEditOptions(out var windOnly) && windOnly.ReduceWindNoise && !windOnly.EnhanceSpeech &&
            !export.IsEnabled && changes == beforeCleanup + 1, "Wind cleanup independently invalidates the preview");
        toggleSpeech.Toggle();
        toggleWind.Toggle();
        await Task.Delay(100);
        Check(ribbon.TryGetVideoEditOptions(out var speechOnly) && !speechOnly.ReduceWindNoise && speechOnly.EnhanceSpeech,
            "Speech cleanup can remain on by itself");
        toggleWind.Toggle();
        await Task.Delay(100);
        ribbon.SetVideoEditState(true, preparing: true, hasPreview: false, progress: 0, status: "");
        Check(wind.IsEnabled && speech.IsEnabled, "Cleanup can be changed while an obsolete preview is preparing");
        ribbon.SetVideoEditState(true, preparing: false, hasPreview: true, progress: 0, status: "");
        Check(!wind.IsEnabled && !speech.IsEnabled && !ribbon.IsVideoAudioFlyoutOpen,
            "Export locks and dismisses audio controls");
        ribbon.SetVideoEditState(false, preparing: false, hasPreview: false, progress: 0, status: "");
        toolbar.IsOpen = false;

        remove.IsChecked = true;
        Check(!audio.IsEnabled && !wind.IsEnabled && !speech.IsEnabled &&
            ribbon.TryGetVideoEditOptions(out var removed) && removed.RemoveAudio && removed.AudioVolumePercent == 100 &&
            !removed.ReduceWindNoise && !removed.EnhanceSpeech,
            "Removing audio never sends the pending volume or cleanup settings to the encoder");
        ribbon.SetVideoSoundtrackPath(@"C:\SyntheticPhotos\track.wav");
        Check(audio.IsEnabled && !wind.IsEnabled && !speech.IsEnabled &&
            ribbon.TryGetVideoEditOptions(out var musicVolume) && musicVolume.RemoveAudio &&
            musicVolume.SoundtrackPath is not null && musicVolume.AudioVolumePercent == 40 &&
            musicVolume.OriginalAudioMixPercent is null && !musicVolume.ReduceWindNoise && !musicVolume.EnhanceSpeech &&
            keepOriginal.IsEnabled && keepOriginal.Visibility == Visibility.Visible && balance.Visibility == Visibility.Collapsed,
            "Selected music uses the stored volume and offers opt-in mixing without applying source cleanup");
        audioFlyout.ShowAt(toolbar);
        await Task.Delay(100);
        ribbon.SetVideoEditState(false, preparing: false, hasPreview: true, progress: 100, status: "");
        var keepPeer = FrameworkElementAutomationPeer.CreatePeerForElement(keepOriginal);
        Check(keepPeer.GetName() == "Keep original audio", "Mixing has a localized, accessible label");
        ((IToggleProvider)keepPeer.GetPattern(PatternInterface.Toggle)).Toggle();
        await Task.Delay(100);
        Check(!export.IsEnabled && wind.IsEnabled && speech.IsEnabled &&
            ribbon.TryGetVideoEditOptions(out var mixed) && mixed.OriginalAudioMixPercent == 50 &&
            mixed.AudioVolumePercent == 40 && mixed.ReduceWindNoise && mixed.EnhanceSpeech,
            "Opting in invalidates the preview and mixes the original with its pending cleanup at 50 percent");
        var balancePeer = FrameworkElementAutomationPeer.CreatePeerForElement(balance);
        var balanceRange = (IRangeValueProvider)balancePeer.GetPattern(PatternInterface.RangeValue);
        Check(balancePeer.GetName() == "Original audio balance (percent)" &&
            balanceRange.Minimum == 0 && balanceRange.Maximum == 100 && !balanceRange.IsReadOnly,
            "Mix balance exposes a localized, adjustable UI Automation range");
        balanceRange.SetValue(0);
        await Task.Delay(100);
        Check(!wind.IsEnabled && !speech.IsEnabled &&
            ribbon.TryGetVideoEditOptions(out var allMusic) && allMusic.OriginalAudioMixPercent == 0 &&
            !allMusic.ReduceWindNoise && !allMusic.EnhanceSpeech, "Cleanup is unavailable when the original is inaudible");
        ribbon.SetVideoSoundtrackPath(null);
        Check(!audio.IsEnabled && keepOriginal.IsChecked == false && balance.Value == 50,
            "Clearing music restores the previous removal setting and resets the mix");
        remove.IsChecked = false;
        Check(audio.IsEnabled && wind.IsEnabled && speech.IsEnabled && ribbon.TryGetVideoEditOptions(out var restored) &&
            restored.AudioVolumePercent == 40 && restored.ReduceWindNoise && restored.EnhanceSpeech,
            "Restoring source audio restores the pending volume and cleanup choices");
        ribbon.SetVideoTrimInfo(videoInfo with { HasAudio = false });
        Check(!audio.IsEnabled && !ribbon.HasVideoEditChanges && ribbon.TryGetVideoEditOptions(out var silent) &&
            silent.AudioVolumePercent == 100 && !silent.ReduceWindNoise && !silent.EnhanceSpeech,
            "Stored audio settings do not count as an edit when no track will be exported");
        ribbon.SetVideoSoundtrackPath(@"C:\SyntheticPhotos\track.wav");
        Check(audio.IsEnabled && keepOriginal.Visibility == Visibility.Collapsed &&
            ribbon.TryGetVideoEditOptions(out var silentWithMusic) && silentWithMusic.OriginalAudioMixPercent is null,
            "A source with no audio only offers replacement");
        ribbon.EnterVideoEditMode();
        Check(volumeSlider.Value == 100 && wind.IsChecked == false && speech.IsChecked == false &&
            !ribbon.HasVideoEditChanges, "Reset clears volume and both cleanup choices");

        Control FindVideoCommand(string id) => toolbar.PrimaryCommands.OfType<Control>()
            .Concat(toolbar.SecondaryCommands.OfType<Control>())
            .Single(control => AutomationProperties.GetAutomationId(control) == id);
    }

    private async Task RunVideoColorTestsAsync(bool preview)
    {
        var ribbon = new TopRibbon { VerticalAlignment = VerticalAlignment.Top };
        var layout = new Grid { Style = (Style)Resources["TestSurfaceStyle"] };
        layout.RequestedTheme = Environment.GetCommandLineArgs().Contains("--dark") ? ElementTheme.Dark : ElementTheme.Light;
        layout.Children.Add(ribbon);
        _window = new Window { Title = "Video color toolbar test", Content = layout };
        int width = Environment.GetCommandLineArgs().Contains("--compact") ? 950 : 1400;
        _window.AppWindow.Resize(new SizeInt32(width, 360));
        ribbon.SetPhotoContext(hasPhoto: true, editorActive: false);
        ribbon.SetVideoMode(true);
        _window.Activate();
        await Task.Delay(150);

        var toolbar = (CommandBar)FindControl(ribbon, "VideoEditToolbar");
        var color = toolbar.SecondaryCommands.OfType<AppBarButton>()
            .Single(button => AutomationProperties.GetAutomationId(button) == "VideoEditColor");
        var export = toolbar.PrimaryCommands.OfType<AppBarButton>()
            .Single(button => AutomationProperties.GetAutomationId(button) == "VideoEditExport");
        var flyout = (Flyout)FlyoutBase.GetAttachedFlyout(color);
        var controls = (StackPanel)flyout.Content;
        var slider = controls.Children.OfType<Slider>().Single();
        var sepia = controls.Children.OfType<ToggleSwitch>().Single();
        int changes = 0;
        ribbon.VideoEditOptionsChanged += (_, _) => changes++;

        Check(ribbon.TryGetVideoEditOptions(out var initial) && initial.SaturationPercent == 100 && !initial.Sepia &&
            !ribbon.HasVideoEditChanges, "Saturation and Sepia start neutral and do not create an edit");
        toolbar.IsOpen = true;
        await Task.Delay(100);
        var buttonPeer = FrameworkElementAutomationPeer.CreatePeerForElement(color);
        Check(buttonPeer.GetName() == "Color" && buttonPeer.GetPattern(PatternInterface.Invoke) is IInvokeProvider,
            "The video overflow exposes a named Color command with Invoke");
        ((IInvokeProvider)buttonPeer.GetPattern(PatternInterface.Invoke)).Invoke();
        await Task.Delay(100);
        Check(ribbon.IsVideoOptionsFlyoutOpen && !toolbar.IsOpen && changes == 0,
            "Opening Color dismisses the overflow without changing the edit");

        var sliderPeer = FrameworkElementAutomationPeer.CreatePeerForElement(slider);
        var range = (IRangeValueProvider)sliderPeer.GetPattern(PatternInterface.RangeValue);
        Check(sliderPeer.GetName() == "Video saturation (percent)" &&
            sliderPeer.GetAutomationId() == "VideoEditSaturationSlider" &&
            range.Minimum == 0 && range.Maximum == 150 && range.Value == 100 && !range.IsReadOnly,
            "Saturation exposes a named UI Automation percentage range");
        var sepiaPeer = FrameworkElementAutomationPeer.CreatePeerForElement(sepia);
        var toggle = (IToggleProvider)sepiaPeer.GetPattern(PatternInterface.Toggle);
        Check(sepiaPeer.GetName() == "Sepia" && sepiaPeer.GetAutomationId() == "VideoEditSepia" &&
            toggle.ToggleState == ToggleState.Off, "Sepia exposes a named, initially off UI Automation toggle");
        ribbon.SetVideoEditState(false, preparing: false, hasPreview: true, progress: 100, status: "");
        toggle.Toggle();
        Check(ribbon.TryGetVideoEditOptions(out var warm) && warm.Sepia && warm.SaturationPercent == 100 &&
            ribbon.HasVideoEditChanges && !export.IsEnabled && changes == 1,
            "Turning on Sepia invalidates the prepared export and leaves saturation unchanged");
        if (preview) return;

        toggle.Toggle();
        Check(ribbon.TryGetVideoEditOptions(out var restored) && !restored.Sepia &&
            !ribbon.HasVideoEditChanges && changes == 2, "Turning Sepia off restores neutral color without a reset");
        range.SetValue(0);
        Check(ribbon.TryGetVideoEditOptions(out var mono) && mono.SaturationPercent == 0 &&
            ribbon.HasVideoEditChanges && !export.IsEnabled && changes == 3,
            "Setting monochrome immediately invalidates the prepared export");

        ribbon.SetVideoEditState(true, preparing: true, hasPreview: false, progress: 0, status: "");
        Check(color.IsEnabled && slider.IsEnabled && sepia.IsEnabled,
            "Color adjustments can supersede an obsolete preview in progress");
        range.SetValue(150);
        toggle.Toggle();
        Check(ribbon.TryGetVideoEditOptions(out var boosted) && boosted.SaturationPercent == 150 &&
            boosted.Sepia && changes == 5, "Saturation and Sepia compose in the edit options");
        ribbon.SetVideoEditState(true, preparing: false, hasPreview: true, progress: 0, status: "");
        Check(!color.IsEnabled && !slider.IsEnabled && !sepia.IsEnabled && !ribbon.IsVideoOptionsFlyoutOpen,
            "Export locks and dismisses color controls");
        ribbon.ExitVideoEditMode();
        Check(ribbon.TryGetVideoEditOptions(out var reset) && reset.SaturationPercent == 100 && !reset.Sepia &&
            toggle.ToggleState == ToggleState.Off && changes == 5 && !ribbon.HasVideoEditChanges,
            "Reset restores neutral saturation and turns off Sepia");
    }

    private async Task RunViewerCommandTestsAsync()
    {
        var ribbon = new TopRibbon();
        ribbon.SetPhotoContext(hasPhoto: true, editorActive: false);
        var viewer = new ImageViewerOverlay();
        var layout = new Grid { Style = (Style)Resources["TestSurfaceStyle"] };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition());
        layout.Children.Add(ribbon);
        layout.Children.Add(viewer);
        ((TextBlock)viewer.FindName("TitleText")).Text = "Synthetic preview";
        ((TextBlock)viewer.FindName("IndexText")).Text = "No library loaded";
        Grid.SetRow(viewer, 1);
        _window.Content = layout;
        await Task.Delay(200);
        var viewerPeer = FrameworkElementAutomationPeer.CreatePeerForElement(viewer);
        Check(viewerPeer.GetName() == "Full photo viewer" && !string.IsNullOrWhiteSpace(viewerPeer.GetHelpText()),
            "Viewer focus stop has a name and keyboard help");

        foreach (var id in new[] { "ViewerZoomOut", "ViewerZoomFit", "ViewerZoomIn",
            "ViewerActualSize", "ViewerClose", "ViewerPrevious", "ViewerNext" })
        {
            var control = FindControl(viewer, id);
            var peer = FrameworkElementAutomationPeer.CreatePeerForElement(control);
            Check(peer.GetAutomationControlType() == AutomationControlType.Button &&
                !string.IsNullOrWhiteSpace(peer.GetName()) &&
                peer.GetPattern(PatternInterface.Invoke) is IInvokeProvider,
                $"{id} exposes named Button/Invoke semantics");
        }
        var information = FrameworkElementAutomationPeer.CreatePeerForElement(
            FindControl(viewer, "ViewerInformationPane"));
        Check(!string.IsNullOrWhiteSpace(information.GetName()) &&
            information.GetPattern(PatternInterface.Toggle) is IToggleProvider,
            "Viewer information pane exposes named Toggle semantics");
        var calls = new List<string>();
        ribbon.MakeCopyClicked += (_, _) => calls.Add("RibbonMakeCopy");
        ribbon.CropClicked += (_, _) => calls.Add("RibbonCrop");
        ribbon.StraightenClicked += (_, _) => calls.Add("RibbonStraighten");
        ribbon.AdjustClicked += (_, _) => calls.Add("RibbonAdjust");
        ribbon.RetouchClicked += (_, _) => calls.Add("RibbonRetouch");
        ribbon.RedEyeClicked += (_, _) => calls.Add("RibbonRedEye");
        ribbon.SlideshowClicked += (_, _) => calls.Add("RibbonSlideshow");
        ribbon.ApplyCropClicked += (_, _) => calls.Add("RibbonCropApply");
        ribbon.CancelCropClicked += (_, _) => calls.Add("RibbonCropCancel");
        ribbon.ApplyStraightenClicked += (_, _) => calls.Add("RibbonStraightenApply");
        ribbon.CancelStraightenClicked += (_, _) => calls.Add("RibbonStraightenCancel");
        foreach (var id in new[] { "RibbonMakeCopy", "RibbonCrop", "RibbonStraighten",
            "RibbonAdjust", "RibbonRetouch", "RibbonRedEye", "RibbonSlideshow" })
        {
            await VerifyCommandAsync(ribbon, id, calls);
        }

        viewer.Focus(FocusState.Keyboard);
        foreach (var id in new[] { "RibbonSlideshow", "RibbonRedEye", "RibbonRetouch", "RibbonAdjust",
            "RibbonStraighten", "RibbonCrop", "RibbonMakeCopy" })
        {
            MoveFocus(FocusNavigationDirection.Previous);
            Check(FocusedId() == id, $"Shift+Tab from viewer reaches {id}");
        }
        foreach (var id in new[] { "RibbonCrop", "RibbonStraighten", "RibbonAdjust",
            "RibbonRetouch", "RibbonRedEye", "RibbonSlideshow", "ViewerPhotoSurface" })
        {
            MoveFocus(FocusNavigationDirection.Next);
            Check(FocusedId() == id, $"Tab from ribbon reaches {id}");
        }
        MoveFocus(FocusNavigationDirection.Next);
        Check(FocusedId() == "ViewerZoomOut", "Tab from viewer reaches first zoom control");
        foreach (var id in new[] { "ViewerZoomFit", "ViewerZoomIn", "ViewerInformationPane",
            "ViewerClose", "ViewerPrevious", "ViewerNext" })
        {
            MoveFocus(FocusNavigationDirection.Next);
            Check(FocusedId() == id, $"Tab reaches {id} and skips unavailable controls");
        }
        FindControl(ribbon, "RibbonCrop").Focus(FocusState.Keyboard);
        ribbon.EnterCropMode();
        Check(FocusedId() == "RibbonCropAspect", "Entering crop transfers focus to proportion selector");
        var aspectPeer = FrameworkElementAutomationPeer.CreatePeerForElement(
            FindControl(ribbon, "RibbonCropAspect"));
        Check(aspectPeer.GetName() == "Crop proportion" &&
            aspectPeer.GetPattern(PatternInterface.ExpandCollapse) is IExpandCollapseProvider,
            "Crop proportion exposes standard ComboBox expansion");
        MoveFocus(FocusNavigationDirection.Next);
        Check(FocusedId() == "RibbonCropApply", "Tab reaches apply crop");
        await VerifyCommandAsync(ribbon, "RibbonCropApply", calls);
        MoveFocus(FocusNavigationDirection.Next);
        Check(FocusedId() == "RibbonCropCancel", "Tab reaches cancel crop");
        await VerifyCommandAsync(ribbon, "RibbonCropCancel", calls);
        ribbon.ExitCropMode();
        Check(FocusedId() == "RibbonCrop", "Leaving crop restores its ribbon command focus");
        FindControl(ribbon, "RibbonStraighten").Focus(FocusState.Keyboard);
        ribbon.EnterStraightenMode();
        Check(FocusedId() == "RibbonStraightenApply", "Entering straighten transfers focus to apply");
        await VerifyCommandAsync(ribbon, "RibbonStraightenApply", calls);
        MoveFocus(FocusNavigationDirection.Next);
        Check(FocusedId() == "RibbonStraightenCancel", "Tab reaches cancel straighten");
        await VerifyCommandAsync(ribbon, "RibbonStraightenCancel", calls);
        ribbon.ExitStraightenMode();
        Check(FocusedId() == "RibbonStraighten", "Leaving straighten restores its command focus");
        viewer.Focus(FocusState.Keyboard);
        ribbon.EnterCropMode();
        Check(ReferenceEquals(FocusManager.GetFocusedElement(layout.XamlRoot), viewer),
            "Ribbon mode changes do not steal focus from the image viewport");
        ribbon.ExitCropMode();

        foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
        {
            layout.RequestedTheme = theme;
            await Task.Delay(100);
            var zoom = FindControl(viewer, "ViewerZoomOut");
            zoom.Focus(FocusState.Keyboard);
            Check(zoom.ActualTheme == theme && FocusedId() == "ViewerZoomOut",
                $"{theme} viewer retains theme-aware, focusable controls");
        }
    }

    private void MoveFocus(FocusNavigationDirection direction)
    {
        if (!FocusManager.TryMoveFocus(direction, new FindNextElementOptions { SearchRoot = _window.Content }))
            throw new InvalidOperationException($"WinUI could not move focus {direction}.");
    }

    private async Task VerifyCommandAsync(DependencyObject root, string id, List<string> calls)
    {
        var control = FindControl(root, id);
        var peer = FrameworkElementAutomationPeer.CreatePeerForElement(control);
        Check(!string.IsNullOrWhiteSpace(peer.GetName()) &&
            peer.GetPattern(PatternInterface.Invoke) is IInvokeProvider,
            $"{id} exposes a named Invoke command");
        control.Focus(FocusState.Keyboard);
        ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
        await Task.Delay(50);
        Check(calls.LastOrDefault() == id, $"{id} invokes its production command event");
    }

    private string? FocusedId() =>
        FocusManager.GetFocusedElement(_window.Content.XamlRoot) is DependencyObject focused
            ? AutomationProperties.GetAutomationId(focused) : null;

    private static Control FindControl(DependencyObject root, string id) =>
        FindElement(root, id) ?? throw new InvalidOperationException($"Control {id} not found.");

    private static Control? FindElement(DependencyObject root, string id)
    {
        if (root is Control control && AutomationProperties.GetAutomationId(control) == id)
            return control;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var found = FindElement(VisualTreeHelper.GetChild(root, i), id);
            if (found is not null) return found;
        }
        return null;
    }

    private async Task PressAsync(params VirtualKey[] keys)
    {
        if (keys[^1] == VirtualKey.Tab)
        {
            if (!FocusManager.TryMoveFocus(FocusNavigationDirection.Next,
                new FindNextElementOptions { SearchRoot = _window.Content }))
                throw new InvalidOperationException("WinUI could not move tab focus.");
        }
        else
        {
            var mods = VirtualizingPhotoGrid.ModifierState.None;
            if (keys.Contains(VirtualKey.Control)) mods |= VirtualizingPhotoGrid.ModifierState.Ctrl;
            if (keys.Contains(VirtualKey.Shift)) mods |= VirtualizingPhotoGrid.ModifierState.Shift;
            if (!_grid.HandlePhotoKey(keys[^1], mods))
                throw new InvalidOperationException($"Grid did not handle {keys[^1]}.");
        }
        await Task.Delay(100);
    }
}
