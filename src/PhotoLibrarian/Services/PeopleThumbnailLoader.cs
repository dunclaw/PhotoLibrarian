// Copyright (c) Duncan Lawler. All Rights Reserved.
using PhotoLibrarian.ViewModels;

namespace PhotoLibrarian.Services;

internal static class PeopleThumbnailLoader
{
    internal static async Task LoadAsync(
        IReadOnlyList<FaceSuggestionItemViewModel> items,
        Func<FaceSuggestionItemViewModel, CancellationToken, Task> load,
        CancellationToken cancellationToken)
    {
        var nextIndex = 0;
        var workers = new List<Task>();
        for (var index = 0; index < Math.Min(4, items.Count); index++)
        {
            workers.Add(LoadNextAsync());
        }
        await Task.WhenAll(workers);

        async Task LoadNextAsync()
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var index = Interlocked.Increment(ref nextIndex) - 1;
                if (index >= items.Count) return;
                var item = items[index];
                // Stay on the caller's UI context for image binding updates, but
                // don't hold up other workers when one source photo is slow.
                await load(item, cancellationToken);
            }
        }
    }
}
