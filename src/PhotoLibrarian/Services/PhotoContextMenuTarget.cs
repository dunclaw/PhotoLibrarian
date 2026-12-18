// Copyright (c) Duncan Lawler. All Rights Reserved.

using PhotoLibrarian.Core.Models;
using PhotoLibrarian.ViewModels;

namespace PhotoLibrarian.Services;

/// <summary>A single displayed file, captured before a context menu opens.</summary>
public sealed class PhotoContextMenuTarget
{
    private readonly string _filePath;
    private readonly MediaType _mediaType;

    public ImageEntry Entry { get; }
    public bool CanRotate => SupportsRotation(Entry);

    private PhotoContextMenuTarget(ImageEntry entry)
    {
        Entry = entry;
        _filePath = entry.FilePath;
        _mediaType = entry.MediaType;
    }

    public static PhotoContextMenuTarget? Create(ImageEntry? entry, bool isEditing) =>
        isEditing || entry is null || string.IsNullOrWhiteSpace(entry.FilePath)
            ? null
            : new PhotoContextMenuTarget(entry);

    public bool IsCurrent(ImageEntry? current) =>
        current is not null && current.MediaType == _mediaType && Entry.MediaType == _mediaType &&
        string.Equals(_filePath, current.FilePath, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(_filePath, Entry.FilePath, StringComparison.OrdinalIgnoreCase);

    public static bool SupportsRotation(ImageEntry entry) =>
        entry.MediaType == MediaType.Image && ImageEditRenderer.IsSupported(entry.FilePath);

    public static bool SupportsWallpaper(ImageEntry entry) =>
        entry.MediaType == MediaType.Image &&
        Path.GetExtension(entry.FilePath).ToLowerInvariant() is ".bmp" or ".jpg" or ".jpeg" or ".png";

    public async Task<ConfirmedPhotoActionResult> ExecuteConfirmedAsync(
        Func<ImageEntry?> getCurrent,
        Func<Task<bool>> confirm,
        Func<Task> execute)
    {
        if (!IsCurrent(getCurrent())) return ConfirmedPhotoActionResult.Stale;
        if (!await confirm()) return ConfirmedPhotoActionResult.Cancelled;
        if (!IsCurrent(getCurrent())) return ConfirmedPhotoActionResult.Stale;
        await execute();
        return ConfirmedPhotoActionResult.Completed;
    }
}

public enum ConfirmedPhotoActionResult { Completed, Cancelled, Stale }

/// <summary>The grid can keep a multi-selection when a different member is right-clicked.</summary>
internal sealed class MediaMenuSelection
{
    private readonly PhotoContextMenuTarget?[] _targets;

    internal bool PhotosOnly { get; }
    internal PhotoContextMenuTarget? SingleVideo { get; }
    internal bool HasCommonExtension { get; }

    internal MediaMenuSelection(IReadOnlyList<ImageEntry> entries)
    {
        _targets = entries.Select(entry => PhotoContextMenuTarget.Create(entry, false)).ToArray();
        PhotosOnly = entries.Count > 0 && entries.All(entry => entry.MediaType == MediaType.Image);
        if (entries.Count == 1 && entries[0].MediaType == MediaType.Video)
            SingleVideo = _targets[0];
        var extension = Path.GetExtension(entries.FirstOrDefault()?.FilePath);
        HasCommonExtension = entries.All(entry =>
            string.Equals(Path.GetExtension(entry.FilePath), extension, StringComparison.OrdinalIgnoreCase));
    }

    internal bool IsCurrent(IReadOnlyList<ImageThumbnailViewModel> selection)
    {
        if (selection.Count != _targets.Length) return false;
        for (int i = 0; i < selection.Count; i++)
        {
            if (_targets[i]?.IsCurrent(selection[i].Entry) != true) return false;
        }
        return true;
    }
}
