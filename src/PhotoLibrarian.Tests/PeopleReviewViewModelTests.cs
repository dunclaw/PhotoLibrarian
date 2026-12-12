// Copyright (c) Duncan Lawler. All Rights Reserved.

using System.Reflection;
using PhotoLibrarian.ML.Services;
using PhotoLibrarian.Services;
using PhotoLibrarian.ViewModels;
using Xunit;

namespace PhotoLibrarian.Tests;

public sealed class PeopleReviewViewModelTests
{
    [Fact]
    public async Task SlowFaceDoesNotHoldUpTheRemainingVisibleThumbnails()
    {
        var token = TestContext.Current.CancellationToken;
        var slowFace = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var remainingFaces = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var items = Enumerable.Range(1, 12).Select(CreateFaceItem).ToList();
        var completed = 0;
        var active = 0;
        var peak = 0;
        var peakGate = new object();

        async Task LoadAsync(FaceSuggestionItemViewModel item, CancellationToken cancellationToken)
        {
            var count = Interlocked.Increment(ref active);
            lock (peakGate) peak = Math.Max(peak, count);
            try
            {
                if (item.FaceRegionId == 1)
                    await slowFace.Task.WaitAsync(cancellationToken);
                else
                {
                    await Task.Yield();
                    if (Interlocked.Increment(ref completed) == items.Count - 1)
                        remainingFaces.SetResult();
                }
            }
            finally
            {
                Interlocked.Decrement(ref active);
            }
        }

        var loading = PeopleThumbnailLoader.LoadAsync(items, LoadAsync, token);
        try
        {
            await remainingFaces.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.False(loading.IsCompleted);
            Assert.InRange(peak, 2, 4);
        }
        finally
        {
            slowFace.TrySetResult();
            await loading;
        }
    }

    [Fact]
    public async Task SupersededViewportCancelsActiveLoadsAndDoesNotStartMoreFaces()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        var started = 0;
        var items = Enumerable.Range(1, 12).Select(CreateFaceItem).ToList();
        var active = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task LoadAsync(FaceSuggestionItemViewModel item, CancellationToken token)
        {
            if (Interlocked.Increment(ref started) == 4) active.SetResult();
            await pending.Task.WaitAsync(token);
        }

        var loading = PeopleThumbnailLoader.LoadAsync(items, LoadAsync, cancellation.Token);
        await active.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loading);
        Assert.Equal(4, started);
    }

    private static FaceSuggestionItemViewModel CreateFaceItem(int id) =>
        new(new FaceSuggestion(id, id, $@"C:\Photos\face-{id}.jpg", .1, .1, .2, .2, .9f, []));

    [Fact]
    public async Task CanceledFaceRequestDoesNotStartReadingThePhoto()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var item = CreateFaceItem(1);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => item.LoadThumbnailAsync(cancellation.Token));
        Assert.Null(item.Thumbnail);
    }

    [Fact]
    public void ButtonsAndKeyboardActionsRestoreTheNextReviewSelection()
    {
        var source = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory, "TestAssets", "PeopleReviewView.xaml.cs"));
        var start = source.IndexOf("private async Task RunGridActionAsync(", StringComparison.Ordinal);
        var end = source.IndexOf("private async Task ShowErrorAsync(", start, StringComparison.Ordinal);
        var handler = source[start..end];
        Assert.Contains("grid.SelectFlatItemAt(restoreIndex);", handler);
        Assert.True(handler.IndexOf("await action();", StringComparison.Ordinal) <
                    handler.IndexOf("grid.SelectFlatItemAt(restoreIndex);", StringComparison.Ordinal));
        var xaml = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory, "TestAssets", "PeopleReviewView.xaml"));
        Assert.Contains("Click=\"OnConfirmClick\"", xaml);
        Assert.Contains("Click=\"OnRejectClick\"", xaml);
        Assert.Contains("<KeyboardAccelerator Key=\"C\" />", xaml);
        Assert.Contains("<KeyboardAccelerator Key=\"R\" />", xaml);
    }

    [Fact]
    public void PeopleReviewOpenFailureClosesReviewAndUsesSharedErrorDialog()
    {
        var source = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory, "TestAssets", "MainWindow.xaml.cs"));
        var start = source.IndexOf("private async void OnPeopleReviewClick(", StringComparison.Ordinal);
        var end = source.IndexOf("private async void OnDuplicateReviewClick(", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var handler = source[start..end];
        var close = handler.IndexOf("ViewModel.PeopleReview.Close();", StringComparison.Ordinal);
        var error = handler.IndexOf("DialogService.Instance.ErrorAsync(", StringComparison.Ordinal);
        Assert.True(close >= 0 && error > close);
        Assert.Contains("MainLayout, \"People review couldn't be opened\", ex, \"Close\"", handler);
        Assert.DoesNotContain("new ContentDialog", handler);
    }

    [Theory]
    [InlineData("OnHidePersonClick", "OnRenamePersonClick", "Hide suggestions", "HideCurrentPersonAsync")]
    [InlineData("OnDeletePersonClick", "OnRestoreFacesClick", "Delete person", "DeletePersonAsync")]
    public void PeopleConfirmationsUseSharedDestructiveDialogAndOnlyPrimaryProceeds(
        string method, string nextMethod, string actionLabel, string action)
    {
        var source = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory, "TestAssets", "PeopleReviewView.xaml.cs"));
        var start = source.IndexOf($"void {method}(", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var end = source.IndexOf($"void {nextMethod}(", start, StringComparison.Ordinal);
        Assert.True(end > start);
        var confirmation = source[start..end];
        Assert.Contains("DialogService.Instance.ConfirmDestructiveAsync(", confirmation);
        Assert.Contains($"\"{actionLabel}\"", confirmation);
        Assert.Contains("\"Cancel\"", confirmation);
        Assert.Contains("if (result != ContentDialogResult.Primary) return;", confirmation);
        Assert.Contains(action, confirmation);
        Assert.DoesNotContain("new ContentDialog", confirmation);
    }

    [Fact]
    public void ResolveGroupAfterRefresh_PrefersTheGroupWithTheCurrentFaceSelection()
    {
        var viewModel = new PeopleReviewViewModel(null!);

        var aliceFace = new FaceSuggestion(
            101,
            1,
            @"C:\Photos\alice.jpg",
            0.1,
            0.1,
            0.2,
            0.2,
            0.90f,
            []);
        var bobFace = new FaceSuggestion(
            202,
            2,
            @"C:\Photos\bob.jpg",
            0.2,
            0.2,
            0.2,
            0.2,
            0.95f,
            []);
        var aliceGroup = new FaceSuggestionGroup(
            "person:1",
            1,
            "Alice",
            0,
            [aliceFace]);
        var bobGroup = new FaceSuggestionGroup(
            "person:2",
            2,
            "Bob",
            0,
            [bobFace]);
        var aliceView = new FaceSuggestionGroupViewModel(aliceGroup);
        var bobView = new FaceSuggestionGroupViewModel(bobGroup);
        viewModel.Groups.Add(aliceView);
        viewModel.Groups.Add(bobView);

        var method = typeof(PeopleReviewViewModel)
            .GetMethod("ResolveGroupAfterRefresh", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);

        var result = (FaceSuggestionGroupViewModel?)method.Invoke(
            viewModel,
            [
                null,
                0,
                new HashSet<long> { bobFace.FaceRegionId }
            ]);

        Assert.Same(bobView, result);
    }
}
