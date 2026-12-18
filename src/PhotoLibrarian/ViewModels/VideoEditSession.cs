// Copyright (c) Duncan Lawler. All Rights Reserved.

namespace PhotoLibrarian.ViewModels;

/// <summary>One source video, including changes that have not produced a playable preview yet.</summary>
internal sealed class VideoEditSession(
    string sourcePath,
    Func<bool, Task<PendingEditDecision>> confirm,
    Func<Task> discard,
    Func<Task<bool>> export)
{
    internal string SourcePath { get; } = sourcePath;
    internal int Revision { get; private set; }
    internal bool HasChanges { get; private set; }
    internal bool HasPreview { get; private set; }
    internal bool IsResolving { get; private set; }
    internal bool IsExporting { get; private set; }
    internal string? PublishedPath { get; private set; }

    internal int ChangeOptions(bool hasChanges)
    {
        HasChanges = hasChanges;
        HasPreview = false;
        return ++Revision;
    }

    internal bool AcceptPreview(int revision)
    {
        if (revision != Revision || !HasChanges) return false;
        HasPreview = true;
        return true;
    }

    internal void MarkPublished(string path)
    {
        PublishedPath = path;
        HasChanges = false;
        HasPreview = false;
    }

    /// <returns>Whether the caller should continue the original close or navigation.</returns>
    internal async Task<bool> TryLeaveAsync(bool closingApp = false)
    {
        if (IsResolving || IsExporting) return false;
        IsResolving = true;
        try
        {
            int revision = Revision;
            bool canExport = HasPreview;
            var decision = HasChanges ? await confirm(canExport) : PendingEditDecision.Discard;
            if (revision != Revision) return false;

            if (decision == PendingEditDecision.Discard)
            {
                await discard();
                return true;
            }

            // Export opens the copy itself. Never replay the old viewer navigation on that copy.
            if (decision == PendingEditDecision.Save && canExport)
            {
                bool exported = await ExportAsync();
                return exported && closingApp;
            }
            return false;
        }
        finally { IsResolving = false; }
    }

    internal Task<bool> TryExportAsync() =>
        IsResolving ? Task.FromResult(false) : ExportAsync();

    private async Task<bool> ExportAsync()
    {
        if (!HasPreview || IsExporting) return false;
        IsExporting = true;
        try { return await export(); }
        finally { IsExporting = false; }
    }
}
