// Copyright (c) Duncan Lawler. All Rights Reserved.

using PhotoLibrarian.Core.Models;

namespace PhotoLibrarian.Services;

internal sealed record VideoContextCommand(string Id, string Text, Action Execute, bool? IsChecked = null)
{
    // Opening the viewer can load track information or invalidate the original selection.
    // Only invoke a command still offered by the live toolbar, in the same toggle state.
    internal bool TryExecute(PhotoContextMenuTarget target, ImageEntry? current,
        IEnumerable<VideoContextCommand> available)
    {
        if (current?.MediaType != MediaType.Video || !target.IsCurrent(current)) return false;
        var command = available.FirstOrDefault(item => item.Id == Id && item.IsChecked == IsChecked);
        if (command is null) return false;
        command.Execute();
        return true;
    }
}
