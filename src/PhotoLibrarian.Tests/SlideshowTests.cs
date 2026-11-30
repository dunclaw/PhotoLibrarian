// Copyright (c) Duncan Lawler. All Rights Reserved.
using PhotoLibrarian.Core.Models;
using PhotoLibrarian.ViewModels;
using Xunit;

namespace PhotoLibrarian.Tests;

public sealed class SlideshowTests
{
    private static ImageEntry Photo(string path, MediaType type = MediaType.Image) =>
        new() { FilePath = path, FileName = path, MediaType = type };

    [Fact]
    public void NoSelectionUsesFilteredPhotosInGridOrder()
    {
        var first = Photo("first.jpg");
        var last = Photo("last.jpg");
        var sequence = new SlideshowSequence([first, Photo("video.mp4", MediaType.Video), last], []);

        Assert.Equal(2, sequence.Count);
        Assert.Same(first, sequence.Current);
        sequence.Next();
        Assert.Same(last, sequence.Current);
        sequence.Next();
        Assert.Same(first, sequence.Current);
        sequence.Previous();
        Assert.Same(last, sequence.Current);
    }

    [Fact]
    public void SelectionUsesVisiblePhotosInGridOrderNotSelectionOrder()
    {
        var first = Photo("first.jpg");
        var second = Photo("second.jpg");
        var third = Photo("third.jpg");
        var sequence = new SlideshowSequence(
            [first, second, third],
            [Photo("THIRD.JPG"), Photo("FIRST.JPG"), Photo("not-visible.jpg")]);

        Assert.Equal(2, sequence.Count);
        Assert.Same(first, sequence.Current);
        sequence.Next();
        Assert.Same(third, sequence.Current);
    }

    [Fact]
    public void SingleSelectionPlaysWholeFilteredSetStartingAtSelectedPhoto()
    {
        var photos = new[] { Photo("first.jpg"), Photo("second.jpg"), Photo("third.jpg") };
        var sequence = new SlideshowSequence(photos, [Photo("SECOND.JPG")]);

        Assert.Equal(3, sequence.Count);
        Assert.Same(photos[1], sequence.Current);
        sequence.Next();
        Assert.Same(photos[2], sequence.Current);
        sequence.Next();
        Assert.Same(photos[0], sequence.Current);
    }

    [Fact]
    public void MultiSelectionStartsAtFirstSelectedPhotoInGridOrder()
    {
        var photos = Enumerable.Range(1, 20).Select(i => Photo($"photo{i:00}.jpg")).ToArray();
        // Selection order (e.g. shift-click from the end) must not choose the start photo.
        var selected = photos.Skip(4).Reverse().ToArray();
        var sequence = new SlideshowSequence(photos, selected);

        Assert.Equal(16, sequence.Count);
        Assert.Same(photos[4], sequence.Current);
    }

    [Fact]
    public void ViewerStartsAtCurrentPhotoWhenItBelongsToWorkingSet()
    {
        var photos = new[] { Photo("first.jpg"), Photo("second.jpg"), Photo("third.jpg") };
        var sequence = new SlideshowSequence(photos, [], "SECOND.JPG");
        Assert.Same(photos[1], sequence.Current);
        Assert.Equal(1, sequence.Index);

        var selected = new SlideshowSequence(photos, [photos[0], photos[2]], "second.jpg");
        Assert.Same(photos[0], selected.Current);
    }

    [Fact]
    public void GroupedGridOrderAppliesToSelectionAndViewerStart()
    {
        var first = new ImageThumbnailViewModel(Photo("first.jpg"));
        var second = new ImageThumbnailViewModel(Photo("second.jpg"));
        var third = new ImageThumbnailViewModel(Photo("third.jpg"));
        var fourth = new ImageThumbnailViewModel(Photo("fourth.jpg"));
        var grid = new ImageGridViewModel(null!, null!, null!, null!, null!, null!, null!);
        foreach (var item in new[] { first, second, third, fourth })
            grid.Images.Add(item);
        grid.GroupedImages.Add(new PhotoGroup { Header = "A", Items = [third, first] });
        grid.GroupedImages.Add(new PhotoGroup { Header = "B", Items = [fourth, second] });

        var selection = new SlideshowSequence(grid.DisplayedEntries, [second.Entry, fourth.Entry, third.Entry]);
        Assert.Same(third.Entry, selection.Current);
        selection.Next();
        Assert.Same(fourth.Entry, selection.Current);
        selection.Next();
        Assert.Same(second.Entry, selection.Current);

        var viewer = new SlideshowSequence(grid.DisplayedEntries, [], first.Entry.FilePath);
        Assert.Same(first.Entry, viewer.Current);
        viewer.Next();
        Assert.Same(fourth.Entry, viewer.Current);
        viewer.Previous();
        viewer.Previous();
        Assert.Same(third.Entry, viewer.Current);
    }

    [Fact]
    public void ShuffleKeepsTheWorkingSetAndUsesOneOrderInBothDirectionsAndAcrossWrap()
    {
        var photos = Enumerable.Range(1, 5).Select(i => Photo($"photo{i}.jpg")).ToArray();
        var video = Photo("video.mp4", MediaType.Video);
        ImageEntry[] selectedInGridOrder = [photos[0], photos[1], photos[3], photos[4]];
        var sequence = new SlideshowSequence(
            [.. photos, video], [.. Enumerable.Reverse(selectedInGridOrder), video], photos[3].FilePath);

        sequence.ToggleShuffle();

        Assert.True(sequence.IsShuffled);
        Assert.Same(photos[3], sequence.Current);
        var shuffled = new List<ImageEntry?>();
        for (var i = 0; i < sequence.Count; i++)
        {
            shuffled.Add(sequence.Current);
            sequence.Next();
        }
        Assert.Equal(selectedInGridOrder.Length, shuffled.Count);
        Assert.All(selectedInGridOrder, photo => Assert.Contains(photo, shuffled));
        Assert.Same(shuffled[0], sequence.Current);
        for (var i = shuffled.Count - 1; i >= 0; i--)
        {
            sequence.Previous();
            Assert.Same(shuffled[i], sequence.Current);
        }

        sequence.Next();
        var current = sequence.Current;
        var gridIndex = Array.IndexOf(selectedInGridOrder, current);
        sequence.ToggleShuffle();

        Assert.False(sequence.IsShuffled);
        Assert.Same(current, sequence.Current);
        Assert.Equal(gridIndex, sequence.Index);
        sequence.Next();
        Assert.Same(selectedInGridOrder[(gridIndex + 1) % selectedInGridOrder.Length], sequence.Current);
    }

    [Fact]
    public void SelectedVideosDoNotFallBackToUnselectedPhotos()
    {
        var video = Photo("video.mp4", MediaType.Video);
        var clip = Photo("clip.mp4", MediaType.Video);
        var sequence = new SlideshowSequence([Photo("photo.jpg"), video, clip], [video, clip]);
        Assert.Equal(0, sequence.Count);
        Assert.Null(sequence.Current);
        sequence.Next();
        sequence.Previous();
        Assert.Equal(0, sequence.Index);
    }

    [Fact]
    public void SequenceIsSnapshotAndSinglePhotoWraps()
    {
        var photos = new List<ImageEntry> { Photo("photo.jpg") };
        var sequence = new SlideshowSequence(photos, []);
        photos.Clear();
        sequence.Next();
        sequence.Previous();
        Assert.Equal(1, sequence.Count);
        Assert.Equal("photo.jpg", sequence.Current?.FileName);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void ShuffleIsUnavailableWithoutMultiplePhotos(int photoCount)
    {
        var sequence = new SlideshowSequence(Enumerable.Repeat(Photo("photo.jpg"), photoCount), []);
        var current = sequence.Current;
        var vm = new SlideshowViewModel(sequence, 5);

        Assert.False(vm.ToggleShuffleCommand.CanExecute(null));
        vm.ToggleShuffleCommand.Execute(null);
        sequence.ToggleShuffle();
        sequence.Next();
        sequence.Previous();

        Assert.False(vm.IsShuffled);
        Assert.Same(current, sequence.Current);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(-10, 1)]
    [InlineData(61, 60)]
    [InlineData(3.5, 3.5)]
    [InlineData(double.NaN, 5)]
    [InlineData(double.PositiveInfinity, 5)]
    public void IntervalIsAlwaysFiniteAndWithinBounds(double input, double expected)
    {
        var vm = new SlideshowViewModel(new SlideshowSequence([], []), input);
        Assert.Equal(expected, vm.IntervalSeconds);
        vm.IntervalSeconds = input;
        Assert.Equal(expected, vm.IntervalSeconds);
    }

    [Fact]
    public void SlideshowThemeDefaultsToContemporaryAndCanBeSelected()
    {
        var sequence = new SlideshowSequence([], []);
        var defaultViewModel = new SlideshowViewModel(sequence, 5);
        Assert.Equal(SlideshowTheme.Contemporary, defaultViewModel.Theme);

        foreach (var theme in Enum.GetValues<SlideshowTheme>())
        {
            var viewModel = new SlideshowViewModel(sequence, 5, theme);
            Assert.Equal(theme, viewModel.Theme);
        }
    }

    [Fact]
    public async Task PauseAndCloseDoNotChangeTheWorkingSet()
    {
        var sequence = new SlideshowSequence([Photo("first.jpg"), Photo("second.jpg")], []);
        var vm = new SlideshowViewModel(sequence, 5);
        Assert.Equal("Pause", vm.PauseLabel);
        vm.TogglePauseCommand.Execute(null);
        Assert.True(vm.IsPaused);
        Assert.Equal("Resume", vm.PauseLabel);
        vm.TogglePauseCommand.Execute(null);
        Assert.False(vm.IsPaused);

        vm.Close();
        await vm.NextCommand.ExecuteAsync(null);
        await vm.PreviousCommand.ExecuteAsync(null);
        await vm.LoadAsync();
        Assert.Equal(0, sequence.Index);
        Assert.Null(vm.CurrentImage);
        Assert.False(vm.IsLoading);
    }

    [Fact]
    public async Task ChangingThemeNotifiesBindingsAndPreservesPauseAndTiming()
    {
        var vm = new SlideshowViewModel(new SlideshowSequence([], []), 7.5);
        vm.TogglePauseCommand.Execute(null);
        var changed = new List<string?>();
        vm.PropertyChanged += (_, args) => changed.Add(args.PropertyName);

        await vm.ChangeThemeAsync(SlideshowTheme.Sepia);
        Assert.Equal(SlideshowTheme.Sepia, vm.Theme);
        Assert.Equal("Sepia", vm.ThemeName);
        Assert.Contains(nameof(vm.Theme), changed);
        Assert.Contains(nameof(vm.ThemeName), changed);
        Assert.True(vm.IsPaused);
        Assert.Equal(7.5, vm.IntervalSeconds);

        changed.Clear();
        await vm.ChangeThemeAsync(SlideshowTheme.Sepia);
        Assert.Empty(changed);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => vm.ChangeThemeAsync((SlideshowTheme)999));
        vm.Close();
        await vm.ChangeThemeAsync(SlideshowTheme.Fade);
        Assert.Equal(SlideshowTheme.Sepia, vm.Theme);
    }
}
