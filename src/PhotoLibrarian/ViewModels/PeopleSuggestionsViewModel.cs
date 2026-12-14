// Copyright (c) Duncan Lawler. All Rights Reserved.
using CommunityToolkit.Mvvm.ComponentModel;
using PhotoLibrarian.Core.Services;
using PhotoLibrarian.Diagnostics;
using PhotoLibrarian.ML.Services;

namespace PhotoLibrarian.ViewModels;

internal enum PeopleModelState
{
    Unchecked,
    Checking,
    Missing,
    Ready,
    Downloading,
    Importing,
    Canceled,
    CannotConnect,
    DownloadFailed,
    InvalidDownload,
    InvalidImport,
    FileError
}

internal enum PeopleScanState { Waiting, Scanning, Complete, ModelsUnavailable, Failed }

internal sealed partial class PeopleSuggestionsViewModel : ObservableObject
{
    private sealed record Preference(bool? Enabled);
    private readonly string _settingsPath;
    private readonly FaceModelProvider _models;
    private CancellationTokenSource? _transfer;

    internal PeopleSuggestionsViewModel(FaceModelProvider models, string settingsPath)
    {
        _models = models;
        _settingsPath = settingsPath;
        try
        {
            var read = AppSettingsFile.ReadJson<Preference>(settingsPath, IsValidPreference);
            // A backup could predate a later opt-out. Never enable scans from a recovered copy.
            IsEnabled = read.Status == AppSettingsReadStatus.Success && read.Value?.Enabled == true;
            PreferenceError = read.Status is AppSettingsReadStatus.Corrupt or AppSettingsReadStatus.RecoveredFromBackup;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            DebugLog.WriteLine($"People suggestion preference could not be read: {exception}");
            PreferenceError = true;
        }
    }

    [ObservableProperty]
    public partial bool IsEnabled { get; private set; }

    [ObservableProperty]
    public partial bool PreferenceError { get; private set; }

    [ObservableProperty]
    public partial PeopleModelState ModelState { get; private set; }

    [ObservableProperty]
    public partial PeopleScanState ScanState { get; private set; }

    [ObservableProperty]
    public partial int VerifiedThisRun { get; private set; }

    internal bool CanScan => IsEnabled && ScanState != PeopleScanState.ModelsUnavailable;
    internal bool IsTransferring => ModelState is PeopleModelState.Downloading or PeopleModelState.Importing;
    internal IReadOnlyList<FaceModelDefinition> MissingModels { get; private set; } = [];
    internal event Action? ScanPreferenceChanged;

    private static bool IsValidPreference(Preference preference) => preference.Enabled.HasValue;

    internal void SetEnabled(bool enabled)
    {
        if (enabled == IsEnabled || (enabled && ModelState != PeopleModelState.Ready))
            return;

        try
        {
            AppSettingsFile.WriteJson(_settingsPath, new Preference(enabled), isValid: IsValidPreference);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            DebugLog.WriteLine($"People suggestion preference could not be saved: {exception}");
            PreferenceError = true;
            return;
        }

        ScanState = PeopleScanState.Waiting;
        IsEnabled = enabled;
        PreferenceError = false;
        ScanPreferenceChanged?.Invoke();
    }

    internal void RetryScan()
    {
        if (!IsEnabled || ModelState != PeopleModelState.Ready)
            return;

        ScanState = PeopleScanState.Waiting;
        ScanPreferenceChanged?.Invoke();
    }

    internal void SetScanState(PeopleScanState state)
    {
        if (IsEnabled)
            ScanState = state;
    }

    internal async Task CheckModelsAsync()
    {
        if (IsTransferring || ModelState == PeopleModelState.Checking)
            return;

        var previous = ModelState;
        ModelState = PeopleModelState.Checking;
        try
        {
            MissingModels = await _models.GetMissingModelsAsync();
            ModelState = MissingModels.Count == 0 ? PeopleModelState.Ready : previous switch
            {
                PeopleModelState.Canceled or PeopleModelState.CannotConnect or PeopleModelState.DownloadFailed
                    or PeopleModelState.InvalidDownload or PeopleModelState.InvalidImport => previous,
                _ => PeopleModelState.Missing
            };
            if (MissingModels.Count > 0 && IsEnabled)
                ScanState = PeopleScanState.ModelsUnavailable;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            DebugLog.WriteLine($"People models could not be checked: {exception}");
            ModelState = PeopleModelState.FileError;
        }
    }

    internal Task DownloadAsync(IReadOnlyList<FaceModelDefinition> approved) =>
        TransferAsync(PeopleModelState.Downloading, PeopleModelState.InvalidDownload,
            (progress, token) => _models.DownloadAsync(approved, progress, token));

    internal Task ImportAsync(string folder) =>
        TransferAsync(PeopleModelState.Importing, PeopleModelState.InvalidImport,
            (progress, token) => _models.ImportAsync(folder, progress, token));

    internal void CancelTransfer() => _transfer?.Cancel();

    private async Task TransferAsync(
        PeopleModelState active, PeopleModelState invalid,
        Func<IProgress<int>, CancellationToken, Task<bool>> transfer)
    {
        if (IsTransferring || ModelState == PeopleModelState.Checking)
            return;

        using var cancellation = new CancellationTokenSource();
        _transfer = cancellation;
        VerifiedThisRun = 0;
        ModelState = active;
        var progress = new Progress<int>(count =>
        {
            if (_transfer == cancellation)
                VerifiedThisRun = count;
        });
        try
        {
            ModelState = await transfer(progress, cancellation.Token) ? PeopleModelState.Unchecked : invalid;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            ModelState = PeopleModelState.Canceled;
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException)
        {
            DebugLog.WriteLine($"People model download failed: {exception}");
            ModelState = exception is HttpRequestException { StatusCode: not null }
                ? PeopleModelState.DownloadFailed
                : PeopleModelState.CannotConnect;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            DebugLog.WriteLine($"People model setup failed: {exception}");
            ModelState = PeopleModelState.FileError;
        }
        finally
        {
            _transfer = null;
        }

        if (ModelState != PeopleModelState.FileError)
            await CheckModelsAsync();
    }
}
