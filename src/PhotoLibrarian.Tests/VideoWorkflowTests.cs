// Copyright (c) Duncan Lawler. All Rights Reserved.
using System.Reflection;
using System.Xml.Linq;
using PhotoLibrarian.Core.Models;
using PhotoLibrarian.Core.Services;
using PhotoLibrarian.Services;
using PhotoLibrarian.ViewModels;
using Xunit;

namespace PhotoLibrarian.Tests;

public sealed class VideoWorkflowTests
{
    [Fact]
    public void VideoToolbarRuntimeLabelsResolveFromCompiledResources()
    {
        var strings = typeof(MainViewModel).Assembly.GetType("PhotoLibrarian.Services.VideoEditStrings")!;
        var get = strings.GetMethod("Get", BindingFlags.Static | BindingFlags.NonPublic)!;
        Assert.Equal("Reset edits", (string)get.Invoke(null, ["VideoEditReset"])!);
        string rotation = (string)get.Invoke(null, ["VideoEditRotationStatus"])!;
        Assert.Equal("Reset rotation; currently 90 degrees", string.Format(rotation, 90));
        foreach (var key in new[] { "VideoEditPendingTitle", "VideoEditPendingReady", "VideoEditPendingNotReady",
            "VideoEditExport/Label", "EditorDiscardChanges", "VideoEditKeepEditing",
            "VideoEditFinishBeforeFileAction", "VideoEditWaitBeforeFileAction" })
            Assert.False(string.IsNullOrWhiteSpace(VideoEditStrings.Get(key)), key);
    }

    [Fact]
    public async Task PendingEditsSurviveRefreshObsoletePreviewsAndCompetingExitRequests()
    {
        var source = new ImageEntry { FilePath = @"D:\source.mp4", FileName = "source.mp4", MediaType = MediaType.Video };
        var next = new ImageEntry { FilePath = @"D:\next.mp4", FileName = "next.mp4", MediaType = MediaType.Video };
        var viewer = new ImageViewerViewModel();
        viewer.OpenImage(source, [source, next]);
        var prompt = new TaskCompletionSource<PendingEditDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        var offeredExport = new List<bool>();
        var edit = viewer.VideoEdit = new VideoEditSession(source.FilePath, canExport =>
        {
            offeredExport.Add(canExport);
            return prompt.Task;
        }, () =>
        {
            viewer.VideoEdit = null;
            return Task.CompletedTask;
        }, () => throw new InvalidOperationException("Only the latest reviewed preview can be exported."));
        int previous = edit.ChangeOptions(hasChanges: true);
        Assert.True(edit.AcceptPreview(previous));
        int latest = edit.ChangeOptions(hasChanges: true);
        Assert.False(edit.AcceptPreview(previous));
        viewer.UpdateLibraryImages([]);
        await viewer.NextImageCommand.ExecuteAsync(null);
        viewer.UpdateLibraryImages([next]);
        viewer.OpenImage(source, [source]);
        Assert.Empty(offeredExport);
        Assert.Same(source, viewer.CurrentEntry);

        Task<bool> closing = viewer.TryCloseAsync();
        await viewer.PreviousImageCommand.ExecuteAsync(null);
        viewer.OpenImage(next, [next]);
        Assert.False(await edit.TryLeaveAsync(closingApp: true));
        Assert.False(await edit.TryExportAsync());
        Assert.Equal([false], offeredExport);
        Assert.True(edit.AcceptPreview(latest));
        Assert.False(await edit.TryExportAsync());
        prompt.SetResult(PendingEditDecision.Cancel);
        Assert.False(await closing);
        Assert.Same(source, viewer.CurrentEntry);
        Assert.True(edit.HasPreview);

        prompt = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task moving = viewer.NextImageCommand.ExecuteAsync(null);
        edit.ChangeOptions(hasChanges: true);
        prompt.SetResult(PendingEditDecision.Save);
        await moving;
        Assert.Equal([false, true], offeredExport);
        Assert.Same(source, viewer.CurrentEntry);

        edit.ChangeOptions(hasChanges: false);
        await viewer.NextImageCommand.ExecuteAsync(null);
        Assert.Same(next, viewer.CurrentEntry);
        Assert.Equal(2, offeredExport.Count);
    }

    [Fact]
    public async Task AppCloseRequiresSuccessfulExportOrExplicitDiscard()
    {
        var exporting = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;
        var edit = new VideoEditSession(@"D:\source.mp4",
            ready => Task.FromResult(ready ? PendingEditDecision.Save : PendingEditDecision.Cancel),
            () => throw new InvalidOperationException("Export must not discard edits."),
            () =>
            {
                attempts++;
                return exporting.Task;
            });
        int revision = edit.ChangeOptions(hasChanges: true);
        Assert.False(await edit.TryLeaveAsync(closingApp: true));
        Assert.True(edit.AcceptPreview(revision));
        var closing = edit.TryLeaveAsync(closingApp: true);
        Assert.False(await edit.TryLeaveAsync(closingApp: true));
        Assert.False(await edit.TryExportAsync());
        Assert.Equal(1, attempts);
        exporting.SetResult(false);
        Assert.False(await closing);
        Assert.True(edit.HasChanges);
        Assert.True(edit.HasPreview);
        exporting = new();
        exporting.SetResult(true);
        Assert.True(await edit.TryLeaveAsync(closingApp: true));
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task ExportedVideoOpensImmediatelyAndRemainsNavigableWithoutIndexing()
    {
        var original = new ImageEntry { FilePath = @"D:\original.mp4", FileName = "original.mp4", MediaType = MediaType.Video };
        var next = new ImageEntry { FilePath = @"D:\next.mp4", FileName = "next.mp4", MediaType = MediaType.Video };
        var viewer = new ImageViewerViewModel();
        viewer.OpenImage(original, [original, next]);

        var copy = new ImageEntry
        {
            Id = 3, FilePath = @"D:\elsewhere\result.mp4", FileName = "result.mp4", MediaType = MediaType.Video
        };
        var edit = viewer.VideoEdit = new VideoEditSession(original.FilePath,
            _ => Task.FromResult(PendingEditDecision.Save),
            () => throw new InvalidOperationException("Export must not discard edits."),
            () =>
            {
                viewer.OpenExportedVideo(next);
                Assert.Same(original, viewer.CurrentEntry);
                viewer.VideoEdit!.MarkPublished(copy.FilePath);
                viewer.OpenExportedVideo(copy);
                viewer.VideoEdit = null;
                return Task.FromResult(true);
            });
        Assert.True(edit.AcceptPreview(edit.ChangeOptions(hasChanges: true)));
        await viewer.NextImageCommand.ExecuteAsync(null);

        Assert.True(viewer.IsOpen);
        Assert.True(viewer.IsVideo);
        Assert.Equal(@"D:\elsewhere\result.mp4", viewer.VideoPath);
        Assert.Equal("result.mp4", viewer.Title);
        Assert.Equal(viewer.CurrentEntry, viewer.Images[1]);
        Assert.Equal(original, viewer.Images[0]);
        Assert.Equal(next, viewer.Images[2]);
        Assert.Same(copy, viewer.CurrentEntry);
        Assert.Equal(3, viewer.CurrentEntry!.Id);

        // A watcher refresh must not jump playback back to the original while indexing catches up.
        viewer.UpdateLibraryImages([original, next]);
        Assert.Equal(@"D:\elsewhere\result.mp4", viewer.CurrentEntry!.FilePath);
        Assert.Equal(@"D:\elsewhere\result.mp4", viewer.VideoPath);
        viewer.OpenExportedVideo(copy);
        Assert.Equal(3, viewer.Images.Count);
        var refreshed = new ImageEntry
        {
            Id = 3, FilePath = copy.FilePath, FileName = copy.FileName, MediaType = MediaType.Video,
            Caption = "Indexed caption"
        };
        viewer.OpenExportedVideo(refreshed);
        Assert.Same(refreshed, viewer.CurrentEntry);
        Assert.Equal(3, viewer.Images.Count);
    }

    [Theory]
    [InlineData(0, 0, true)]
    [InlineData(1, 0, false)]
    [InlineData(0, 1, false)]
    public void RefreshOnlyReusesUnchangedThumbnailContent(int sizeChange, int timeChange, bool expected)
    {
        var previous = new ImageEntry { FilePath = @"D:\clip.mp4", FileName = "clip.mp4", MediaType = MediaType.Video, FileSize = 100,
            DateModified = new DateTime(2025, 4, 1) };
        var current = new ImageEntry { FilePath = @"d:\CLIP.mp4", FileName = "CLIP.mp4", MediaType = MediaType.Video, FileSize = 100 + sizeChange,
            DateModified = previous.DateModified.AddSeconds(timeChange) };
        var method = typeof(ImageThumbnailViewModel).GetMethod("CanReuseThumbnail", BindingFlags.NonPublic | BindingFlags.Static)!;
        Assert.Equal(expected, method.Invoke(null, [previous, current]));
        current.FilePath = @"D:\another.mp4";
        Assert.Equal(false, method.Invoke(null, [previous, current]));
    }

    [Fact]
    public void VideoEditingHasItsOwnRibbonAndIsNotAmongZoomControls()
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var ribbon = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "TestAssets", "TopRibbon.xaml"));
        var videoTools = ribbon.Descendants().Single(element => (string?)element.Attribute(x + "Name") == "VideoEditTools");
        Assert.Equal(presentation + "CommandBar", videoTools.Name);
        Assert.Equal("{StaticResource ToolbarCommandBarStyle}", (string?)videoTools.Attribute("Style"));
        Assert.Null(videoTools.Attribute("Grid.Row"));
        Assert.Equal("3", (string?)videoTools.Attribute("Grid.ColumnSpan"));
        Assert.Equal("Left", (string?)videoTools.Attribute("HorizontalAlignment"));
        Assert.Empty(videoTools.Parent!.Elements(presentation + "Grid.RowDefinitions"));
        Assert.Equal("64", (string?)videoTools.Parent.Attribute("MinHeight"));
        var buttons = videoTools.Descendants().Where(element => element.Name.LocalName == "AppBarButton").ToList();
        Assert.DoesNotContain(ribbon.Descendants(), element =>
            (string?)element.Attribute("AutomationProperties.AutomationId") == "RibbonEditVideo");
        Assert.Contains(videoTools.Descendants(presentation + "AppBarToggleButton"), button =>
            (string?)button.Attribute("AutomationProperties.AutomationId") == "RibbonStabilizeVideo");
        Assert.Contains(videoTools.Descendants(presentation + "AppBarToggleButton"), button =>
            (string?)button.Attribute("AutomationProperties.AutomationId") == "RibbonTrimVideo");

        var editTools = ribbon.Descendants().Single(element => (string?)element.Attribute(x + "Name") == "VideoEditTools");
        var editControls = editTools.Descendants()
            .Where(element => element.Name.LocalName is "AppBarButton" or "AppBarToggleButton" or "Slider" or "ComboBox").ToList();
        var resources = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "TestAssets", "Resources.resw"))
            .Descendants("data").Select(element => (string)element.Attribute("name")!).ToHashSet();
        foreach (var control in editControls)
        {
            Assert.False(string.IsNullOrWhiteSpace((string?)control.Attribute("AutomationProperties.AutomationId")));
            string uid = (string)control.Attribute(x + "Uid")!;
            Assert.Contains(resources, key => key.StartsWith(uid + ".", StringComparison.Ordinal));
            if (control.Name.LocalName is "AppBarButton" or "AppBarToggleButton")
            {
                Assert.Contains(uid + ".Label", resources);
                Assert.DoesNotContain(uid + ".Content", resources);
            }
        }
        Assert.Contains(editTools.Descendants(), element =>
            (string?)element.Attribute("Click") == "OnVideoRotateLeftClick");
        Assert.Contains(editTools.Descendants(), element =>
            (string?)element.Attribute("Click") == "OnVideoRotateRightClick");
        Assert.Contains(editTools.Descendants(), element =>
            (string?)element.Attribute("Click") == "OnVideoResetRotationClick");
        var content = videoTools.Element(presentation + "CommandBar.Content")!;
        Assert.DoesNotContain(content.Descendants(), element =>
            (string?)element.Attribute(x + "Name") == "CancelVideoEditButton");
        Assert.Equal(2, content.Descendants(presentation + "Slider").Count());
        Assert.Single(editTools.Descendants(presentation + "ProgressRing"));
        Assert.DoesNotContain(editTools.Descendants(), element =>
            element.Name.LocalName is "InfoBar" or "Grid.RowDefinitions");

        var viewer = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "TestAssets", "ImageViewerOverlay.xaml"));
        Assert.DoesNotContain(viewer.Descendants(), element => (string?)element.Attribute("Click") == "OnStabilizeVideo");
        var overlayCode = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestAssets", "ImageViewerOverlay.xaml.cs"));
        Assert.Contains("ShowVideoEditPreviewAsync", overlayCode);
        Assert.Contains("expectedSourcePath", overlayCode);
        var editWorkflow = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestAssets", "MainWindow.VideoEditing.cs"));
        Assert.Contains("VideoEditingService.CreateAsync", editWorkflow);
        Assert.Contains("editing.ExportAsync(destinationPath, token)", editWorkflow);
        Assert.Contains("VideoEditPreviewOpenFailed", editWorkflow);

        var checkBoxes = videoTools.Descendants(presentation + "CheckBox")
            .ToDictionary(element => (string?)element.Attribute("AutomationProperties.AutomationId") ?? "");
        Assert.Equal("True", (string?)checkBoxes["StabilizationAutoCrop"].Attribute("IsChecked"));
        Assert.Equal("True", (string?)checkBoxes["StabilizationRotation"].Attribute("IsChecked"));
        Assert.Null(checkBoxes["StabilizationLockFrame"].Attribute("IsChecked"));
        var smoothness = Assert.Single(videoTools.Descendants(presentation + "ComboBox").Where(element =>
            (string?)element.Attribute("AutomationProperties.AutomationId") == "StabilizationSmoothness"));
        Assert.Equal("StabilizationSmoothness", (string?)smoothness.Attribute("AutomationProperties.AutomationId"));
        Assert.Equal("1", (string?)smoothness.Attribute("SelectedIndex"));

        var speed = Assert.Single(content.Descendants(presentation + "ComboBox").Where(element =>
            (string?)element.Attribute("AutomationProperties.AutomationId") == "VideoEditSpeed"));
        Assert.Equal("2", (string?)speed.Attribute("SelectedIndex"));
        var speeds = speed.Elements(presentation + "ComboBoxItem").ToArray();
        Assert.Equal(["50", "75", "100", "150", "200"], speeds
            .Select(element => (string?)element.Attribute("Tag")).ToArray());
        Assert.All(speeds, item => Assert.Contains($"{(string?)item.Attribute(x + "Uid")}.Content", resources));
        Assert.Contains(resources, key => key == "VideoEditSpeedLabel.Text");

        var trimRange = Assert.Single(content.Descendants().Where(element =>
            element.Name.LocalName == "RangeSelector"));
        Assert.Equal("VideoTrimRange", (string?)trimRange.Attribute("AutomationProperties.AutomationId"));
        Assert.Equal("1", (string?)trimRange.Attribute("StepFrequency"));
        Assert.Equal("OnVideoTrimRangeChanged", (string?)trimRange.Attribute("ValueChanged"));
        Assert.DoesNotContain(content.Descendants(), element => element.Name.LocalName == "NumberBox");
    }

    [Fact]
    public void VideoTooltipsDescribeEachControlInsteadOfSharingPreviewStatus()
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var ribbon = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "TestAssets", "TopRibbon.xaml"));
        var tools = ribbon.Descendants().Single(element => (string?)element.Attribute(x + "Name") == "VideoEditTools");
        Assert.Null(tools.Attribute("ToolTipService.ToolTip"));
        var resources = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "TestAssets", "Resources.resw"))
            .Descendants("data").ToDictionary(element => (string)element.Attribute("name")!,
                element => element.Element("value")!.Value);
        var descriptions = new HashSet<string>();
        foreach (var control in tools.Descendants().Where(element =>
            element.Name.LocalName is "AppBarButton" or "AppBarToggleButton" or "Slider" or
                "RangeSelector" or "CheckBox" or "ComboBox"))
        {
            string uid = (string)control.Attribute(x + "Uid")!;
            string description = resources[uid + ".[using:Microsoft.UI.Xaml.Controls]ToolTipService.ToolTip"];
            Assert.False(string.IsNullOrWhiteSpace(description));
            Assert.DoesNotContain("Preview ready", description, StringComparison.OrdinalIgnoreCase);
            Assert.True(descriptions.Add(description), $"The tooltip for {uid} should describe that control.");
        }
        var code = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestAssets", "TopRibbon.xaml.cs"));
        Assert.DoesNotContain("SetToolTip(VideoEditTools", code);
        Assert.Contains("VideoTrimRange.RangeStart / info.FramesPerSecond", code);
        Assert.Contains("VideoTrimRange.RangeEnd / info.FramesPerSecond", code);
        Assert.Contains("VideoEditCancelHelp", code);
        Assert.Contains("VideoEditResetHelp", code);
    }

    [Fact]
    public void VideoEditingUsesInlineToolbarAndHasNoEditDialog()
    {
        var ribbon = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "TestAssets", "TopRibbon.xaml"));
        Assert.Contains(ribbon.Descendants(), element =>
            (string?)element.Attribute("{http://schemas.microsoft.com/winfx/2006/xaml}Name") == "VideoEditTools");

        var windowCode = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestAssets", "MainWindow.xaml.cs"));
        Assert.Contains("TopRibbon.VideoEditOptionsChanged += OnVideoEditOptionsChanged", windowCode);
        Assert.Contains("TopRibbon.VideoEditPrepareClicked += OnVideoEditPrepareClicked", windowCode);
        Assert.Contains("TopRibbon.VideoEditExportClicked += OnVideoEditExportClicked", windowCode);
        Assert.Contains("TopRibbon.VideoEditCancelClicked += OnVideoEditCancelClicked", windowCode);
        Assert.Contains("TopRibbon.VideoEditStatusChanged +=", windowCode);
        var workflow = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestAssets", "MainWindow.VideoEditing.cs"));
        Assert.DoesNotContain("VideoEditDialog", workflow);
        Assert.DoesNotContain("VideoTrimDialog", File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "TestAssets", "ImageViewerOverlay.xaml.cs")));
        Assert.DoesNotContain("VideoStabilizationDialog", File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "TestAssets", "ImageViewerOverlay.xaml.cs")));
        Assert.Contains("await Task.Delay(350, token)", workflow);
        Assert.Contains("_videoEditCancellation?.Cancel()", workflow);
        Assert.Contains("await previous", workflow);
        Assert.Contains("UpdateVideoToolbarAsync", windowCode);
        var ribbonCode = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestAssets", "TopRibbon.xaml.cs"));
        Assert.Contains("if (isVideo && _hasPhoto && !_editorActive && !_videoEditActive)", ribbonCode);
        Assert.DoesNotContain("EditVideoClicked", ribbonCode);
        Assert.DoesNotContain("VideoEditExit.Content", ribbonCode);
        Assert.DoesNotContain("VideoEditResetRotation.[using:", ribbonCode);
    }

    [Fact]
    public void MetadataPanelDeclaresOptionalVideoDetailRowsAndKeepsPhotoDetails()
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var panel = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "TestAssets", "MetadataPanel.xaml"));
        var rows = panel.Descendants()
            .Select(element => (string?)element.Attribute(x + "Name"))
            .Where(name => name is not null)
            .ToHashSet();

        Assert.Contains("InfoDimensionsRow", rows);
        Assert.Contains("InfoCameraRow", rows);
        Assert.Contains("InfoVideoTitleRow", rows);
        Assert.Contains("InfoVideoDurationRow", rows);
        Assert.Contains("InfoVideoBitrateRow", rows);
        Assert.Contains("InfoVideoFrameRateRow", rows);
        Assert.Contains("InfoVideoCodecRow", rows);
        Assert.Contains("InfoVideoAlbumRow", rows);
        Assert.Contains("InfoVideoYearRow", rows);
        Assert.Contains("InfoVideoDateEncodedRow", rows);
        Assert.Contains("VideoMetadataErrorBar", rows);
    }

    [Fact]
    public void PhotoMetadataPanelValuesRemainIndependentOfVideoDetails()
    {
        var panel = new MetadataPanelViewModel();
        var photo = new ImageEntry
        {
            FilePath = @"C:\Photos\photo.jpg",
            FileName = "photo.jpg",
            Width = 1920,
            Height = 1080,
            MediaType = MediaType.Image
        };

        panel.ShowMetadata(photo);

        Assert.Equal("1920 x 1080", panel.Dimensions);
        Assert.Equal("", panel.VideoDuration);
        Assert.Equal("", panel.VideoBitrate);
        Assert.Equal("", panel.VideoTitle);
        Assert.Equal("", panel.VideoAlbum);
        Assert.Equal("", panel.VideoYear);
        Assert.Equal("", panel.VideoMetadataError);
    }

    [Fact]
    public async Task ThumbnailRequestsHonorPreCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            WindowsThumbnailService.GetThumbnailStreamAsync(@"D:\clip.mp4", 180, cancellation.Token));
    }
}
