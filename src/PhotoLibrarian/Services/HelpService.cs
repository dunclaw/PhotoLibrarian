// Copyright (c) Duncan Lawler. All Rights Reserved.

using System.Runtime.InteropServices;
using Windows.System;

namespace PhotoLibrarian.Services;

internal enum HelpTopic
{
    Home,
    AddFolder,
    Import,
    Find,
    Organize,
    People,
    Tags,
    Recognition,
    Edit,
    Export,
    Share,
    Print,
    Recovery,
    IndexBackup
}

internal static class HelpService
{
    private static readonly Uri HelpRoot = new("https://white-river-0e3c4521e.4.azurestaticapps.net/help/");

    internal static HelpTopic Resolve(OverlaySurface surface, HelpTopic? focusedTopic, bool firstUse) =>
        surface switch
        {
            OverlaySurface.PeopleReview => HelpTopic.People,
            OverlaySurface.Editor => HelpTopic.Edit,
            OverlaySurface.Settings or OverlaySurface.Viewer => focusedTopic ?? HelpTopic.Home,
            OverlaySurface.Library => focusedTopic ?? (firstUse ? HelpTopic.AddFolder : HelpTopic.Find),
            _ => HelpTopic.Home
        };

    // Only fixed public routes belong here. Never construct links from control text or library data.
    internal static Uri GetUri(HelpTopic topic) => new(HelpRoot, topic switch
    {
        HelpTopic.AddFolder => "add-or-import.html#add-folder",
        HelpTopic.Import => "add-or-import.html#import-camera-card",
        HelpTopic.Find => "find-and-organize.html#search",
        HelpTopic.Organize => "find-and-organize.html#organize",
        HelpTopic.People => "people-and-tags.html#people",
        HelpTopic.Tags => "people-and-tags.html#suggested-tags",
        HelpTopic.Recognition => "people-and-tags.html#offline-setup",
        HelpTopic.Edit => "edit-photos.html#what-edits-save",
        HelpTopic.Export => "export-share-print.html#export",
        HelpTopic.Share => "export-share-print.html#share",
        HelpTopic.Print => "export-share-print.html#print",
        HelpTopic.Recovery => "move-back-up-recover.html#recover-missing-files",
        HelpTopic.IndexBackup => "move-back-up-recover.html#index-backup",
        _ => "index.html"
    });

    internal static async Task<bool> OpenOnlineAsync(HelpTopic topic)
    {
        try
        {
            return await Launcher.LaunchUriAsync(GetUri(topic));
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or COMException)
        {
            Diagnostics.DebugLog.WriteLine($"[HELP] Could not open the browser: {ex.Message}");
            return false;
        }
    }
}
