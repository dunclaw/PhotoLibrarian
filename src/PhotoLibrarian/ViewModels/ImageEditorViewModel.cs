// Copyright (c) Duncan Lawler. All Rights Reserved.
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PhotoLibrarian.Core.Models;
using PhotoLibrarian.Core.Services;
using PhotoLibrarian.Services;

namespace PhotoLibrarian.ViewModels;

public enum PendingEditDecision { Cancel, Save, Discard }
internal enum EditorSaveOutcome { None, RewritePixels, KeepRecipe, ClearRecipe, KeepRawRecipe }

/// <summary>
/// ViewModel for the image editor with real-time adjustment sliders.
/// </summary>
public partial class ImageEditorViewModel : ObservableObject
{
    private readonly OriginalBackupService _backupService;
    private readonly ImageEditService _editService;
    private ImageEntry? _currentEntry;
    private string? _backupHash;
    private readonly List<HistoryEntry> _undoHistory = [];
    private readonly List<HistoryEntry> _redoHistory = [];
    private EditParameters _lastParameters = new();
    private EditParameters _baseline = new();
    private EditParameters? _editStart;
    private string _editLabel = "";
    private bool _restoring;
    private CropRect? _crop;
    private List<RetouchStroke> _retouchStrokes = [];
    private ToneCurves _toneCurves = new();
    private ColorAdjustments _colorAdjustments = new();
    private MonochromeMix _monochromeMix = new();
    internal VignetteSettings Vignette { get; private set; } = new();
    private CancellationTokenSource? _rawExport;
    private List<ImageEntry> _images = [];
    private int _openVersion;
    internal Func<string, string, string?, Func<string, Task>, Task<bool>>? PersistEditAsync { get; set; }
    private string? _openedIdentity;
    private EditorComparisonMode _comparisonMode;
    public EditorComparisonMode ComparisonMode
    {
        get => _comparisonMode;
        private set => SetProperty(ref _comparisonMode, value);
    }
    internal int SourceVersion { get; private set; }

    public void ToggleComparison(EditorComparisonMode mode)
    {
        if (!IsOpen || IsBusy || IsRawPreview || !Enum.IsDefined(mode)) return;
        ComparisonMode = ComparisonMode == mode ? EditorComparisonMode.After : mode;
    }

    public ImageEntry? CurrentEntry => _currentEntry;
    public event Action<ImageEntry?>? CurrentEntryChanged;
    public bool IsBusy => IsSaving || IsTransitioning || IsRetouching;
    public bool CanNavigate => IsOpen && !IsBusy && FindNavigationTarget(1) is not null;

    [ObservableProperty]
    public partial bool IsTransitioning { get; set; }

    partial void OnIsTransitioningChanged(bool value) => NotifyHistoryChanged();

    [ObservableProperty]
    public partial bool IsRetouching { get; set; }

    partial void OnIsRetouchingChanged(bool value) => NotifyHistoryChanged();

    public void UpdateLibraryImages(IEnumerable<ImageEntry> images)
    {
        _images = images.Where(entry => entry.MediaType == MediaType.Image &&
            (ImageEditRenderer.IsSupported(entry.FilePath) || RawToneMappingService.IsRaw(entry.FilePath))).ToList();
        OnPropertyChanged(nameof(CanNavigate));
    }

    private ImageEntry? FindNavigationTarget(int direction)
    {
        if (_currentEntry is null || _images.Count == 0) return null;
        var index = _images.FindIndex(entry =>
            string.Equals(entry.FilePath, _currentEntry.FilePath, StringComparison.OrdinalIgnoreCase));
        if (index < 0) return direction > 0 ? _images[0] : _images[^1];
        if (_images.Count < 2) return null;
        return _images[(index + direction + _images.Count) % _images.Count];
    }

    public async Task<bool> NavigateAsync(int direction, Func<Task<PendingEditDecision>> confirm,
        ImageEditService.PixelRenderer renderer)
    {
        if (direction is not (1 or -1)) throw new ArgumentOutOfRangeException(nameof(direction));
        if (!CanNavigate) return false;
        IsTransitioning = true;
        try
        {
            EndEdit();
            var decision = HasChanges ? await confirm() : PendingEditDecision.Discard;
            if (decision == PendingEditDecision.Cancel) return false;
            // Resolve against the latest filtered order, not the order when the prompt opened.
            var target = FindNavigationTarget(direction);
            if (target is null) return false;
            Task<bool> SaveBeforeMovingAsync() => decision == PendingEditDecision.Save
                ? SavePendingEditsAsync(renderer) : Task.FromResult(true);
            bool IsTargetCurrent() => string.Equals(FindNavigationTarget(direction)?.FilePath,
                target.FilePath, StringComparison.OrdinalIgnoreCase);
            return await OpenEntryAsync(target, SaveBeforeMovingAsync, IsTargetCurrent);
        }
        finally { IsTransitioning = false; }
    }

    public async Task<bool> TryCloseAsync(Func<Task<PendingEditDecision>> confirm,
        ImageEditService.PixelRenderer renderer)
    {
        if (!IsOpen || IsBusy) return false;
        IsTransitioning = true;
        try
        {
            EndEdit();
            if (HasChanges)
            {
                var decision = await confirm();
                if (decision == PendingEditDecision.Cancel) return false;
                if (decision == PendingEditDecision.Save && !await SavePendingEditsAsync(renderer))
                    return false;
            }
            CloseCore();
            return true;
        }
        finally { IsTransitioning = false; }
    }

    private Task<bool> SavePendingEditsAsync(ImageEditService.PixelRenderer renderer) =>
        IsRawPreview ? KeepRawPreviewRecipeAsync() : SaveAsync(renderer);

    private sealed record HistoryEntry(string Label, EditParameters Before, EditParameters After);

    public IReadOnlyList<string> UndoHistory => _undoHistory.AsEnumerable().Reverse().Select(x => x.Label).ToArray();
    public IReadOnlyList<string> RedoHistory => _redoHistory.AsEnumerable().Reverse().Select(x => x.Label).ToArray();
    internal bool HasPreviewHistory => IsOpen && (_undoHistory.Count > 0 || _redoHistory.Count > 0);
    public bool CanUndo => IsOpen && !IsBusy && _undoHistory.Count > 0;
    public bool CanRedo => IsOpen && !IsBusy && _redoHistory.Count > 0;
    public bool CanEditMonochromeMix =>
        IsOpen && !IsBusy && !IsRawPreview && Effect == PhotoEffect.BlackAndWhite;
    internal bool CanEditVignette => IsOpen && !IsBusy && ImagePath is { } path &&
        ImageEditService.SupportsVignetteRecipe(path);

    partial void OnIsSavingChanged(bool value) => NotifyHistoryChanged();
    partial void OnIsOpenChanged(bool value) => NotifyHistoryChanged();

    [ObservableProperty]
    public partial bool IsOpen { get; set; }

    [ObservableProperty]
    public partial string Title { get; set; }

    [ObservableProperty]
    public partial string? ImagePath { get; set; }

    public bool IsRawPreview => ImagePath is not null && RawToneMappingService.IsRaw(ImagePath);
    public bool CanSavePixels => IsOpen && !IsBusy && !IsRawPreview;
    public bool CanExportRawDerivative => IsOpen && !IsBusy && IsRawPreview;
    public string SaveDisabledReason => IsRawPreview
        ? ResourceStrings.Get("EditorRawOverwriteUnavailable")
        : "";

    partial void OnImagePathChanged(string? value)
    {
        _rawExport?.Cancel();
        OnPropertyChanged(nameof(IsRawPreview));
        OnPropertyChanged(nameof(CanSavePixels));
        OnPropertyChanged(nameof(CanExportRawDerivative));
        OnPropertyChanged(nameof(SaveDisabledReason));
        OnPropertyChanged(nameof(CanEditMonochromeMix));
    }

    [ObservableProperty]
    public partial double RawExposureEv { get; set; }

    [ObservableProperty]
    public partial double RawWhitePoint { get; set; }

    // Tone
    [ObservableProperty]
    public partial double Brightness { get; set; }

    [ObservableProperty]
    public partial double Contrast { get; set; }

    [ObservableProperty]
    public partial double Exposure { get; set; }

    [ObservableProperty]
    public partial double Highlights { get; set; }

    [ObservableProperty]
    public partial double Shadows { get; set; }

    // Color
    [ObservableProperty]
    public partial double Saturation { get; set; }

    [ObservableProperty]
    public partial double Temperature { get; set; }

    [ObservableProperty]
    public partial double Tint { get; set; }

    [ObservableProperty]
    public partial PhotoEffect Effect { get; set; }

    public void SelectEffect(PhotoEffect effect, string label)
    {
        if (!Enum.IsDefined(effect)) throw new ArgumentOutOfRangeException(nameof(effect));
        if (!IsOpen || IsBusy || IsRawPreview) return;
        BeginEdit(label);
        Effect = effect;
        EndEdit();
    }

    public void SetMonochromeEnabled(bool enabled)
    {
        if (!enabled && Effect != PhotoEffect.BlackAndWhite) return;
        SelectEffect(enabled ? PhotoEffect.BlackAndWhite : PhotoEffect.None, "Black and white");
    }

    public void ResetMonochromeMix()
    {
        if (!CanEditMonochromeMix) return;
        BeginEdit("Reset black and white mix");
        SetMonochromeMix(new MonochromeMix());
        EndEdit();
    }

    // Detail
    [ObservableProperty]
    public partial double Clarity { get; set; }

    [ObservableProperty]
    public partial double Dehaze { get; set; }

    [ObservableProperty]
    public partial double Texture { get; set; }

    [ObservableProperty]
    public partial double Sharpness { get; set; }

    [ObservableProperty]
    public partial double NoiseReduction { get; set; }

    [ObservableProperty]
    public partial SharpeningMode SharpeningMode { get; set; }

    [ObservableProperty]
    public partial double UnsharpMaskAmount { get; set; }

    [ObservableProperty]
    public partial double UnsharpMaskRadius { get; set; }

    [ObservableProperty]
    public partial double UnsharpMaskThreshold { get; set; }

    // Levels
    [ObservableProperty]
    public partial double BlackPoint { get; set; }

    [ObservableProperty]
    public partial double WhitePoint { get; set; }

    [ObservableProperty]
    public partial double Midtones { get; set; }

    [ObservableProperty]
    public partial double RotationAngle { get; set; }

    [ObservableProperty]
    public partial bool HasBackup { get; set; }

    [ObservableProperty]
    public partial bool HasChanges { get; set; }

    [ObservableProperty]
    public partial bool IsSaving { get; set; }

    /// <summary>
    /// Raised when any parameter changes so the Win2D canvas can re-render.
    /// </summary>
    public event EventHandler? ParametersChanged;

    /// <summary>
    /// Raised after adjustments have been baked into the file on disk, so the rest of the app
    /// (grid thumbnail, viewer, database dimensions) can refresh.
    /// </summary>
    public event EventHandler<EditsAppliedEventArgs>? EditsApplied;

    /// <summary>Raised after the file has been restored from its backup.</summary>
    public event EventHandler<string>? Reverted;
    public event EventHandler<string>? OperationFailed;

    public ImageEditorViewModel(OriginalBackupService backupService)
    {
        _backupService = backupService;
        _editService = new ImageEditService(backupService);
        Title = "";
        WhitePoint = 1.0;
        RawWhitePoint = RawToneMappingService.DefaultWhitePoint;
        Midtones = 0.5;
        UnsharpMaskRadius = 1.0;
        UnsharpMaskThreshold = 0.02;
        ClearHistory();
    }

    public async Task OpenForEditAsync(ImageEntry entry)
    {
        if (IsTransitioning || IsRetouching || (IsSaving && _rawExport is null))
            throw new InvalidOperationException("An editor operation is already in progress.");
        // A programmatic replacement must still cancel a non-cooperative RAW export.
        _rawExport?.Cancel();
        IsTransitioning = true;
        try { await OpenEntryAsync(entry); }
        finally { IsTransitioning = false; }
    }

    private async Task<bool> OpenEntryAsync(ImageEntry entry, Func<Task<bool>>? beforeCommit = null,
        Func<bool>? stillCurrent = null)
    {
        var version = ++_openVersion;
        var identity = await FileEditTransaction.ReadIdentityAsync(entry.FilePath);
        var parameters = ImageEditService.ReadEditParameters(entry.FilePath);
        var isRaw = RawToneMappingService.IsRaw(entry.FilePath);
        if (isRaw) File.GetAttributes(entry.FilePath);
        // Complete fallible I/O before replacing the current photo or its unsaved history.
        var backupHash = isRaw ? null : await OriginalBackupService.ComputeFileHashAsync(entry.FilePath);
        var hasBackup = !isRaw && await _backupService.HasBackupAsync(entry.FilePath);
        if (version != _openVersion || stillCurrent?.Invoke() == false) return false;
        if (identity != await FileEditTransaction.ReadIdentityAsync(entry.FilePath)) return false;
        if (beforeCommit is not null && !await beforeCommit()) return false;
        if (version != _openVersion || stillCurrent?.Invoke() == false) return false;
        if (identity != await FileEditTransaction.ReadIdentityAsync(entry.FilePath)) return false;

        _currentEntry = entry;
        SourceVersion++;
        ComparisonMode = EditorComparisonMode.After;
        _openedIdentity = identity;
        _backupHash = backupHash;
        HasBackup = hasBackup;
        Title = entry.FileName;
        ImagePath = entry.FilePath;
        IsOpen = true;

        RestoreParameters(parameters);
        ClearHistory();

        OnPropertyChanged(nameof(CurrentEntry));
        CurrentEntryChanged?.Invoke(entry);
        return true;
    }

    internal EditorSaveOutcome SaveOutcome
    {
        get
        {
            if (!IsOpen) return EditorSaveOutcome.None;
            if (IsRawPreview) return EditorSaveOutcome.KeepRawRecipe;

            var hasAdjustments = _lastParameters.HasAdjustments;
            if (GetRasterRecipeHistoryLabel(_lastParameters) is not null)
                return hasAdjustments ? EditorSaveOutcome.KeepRecipe : EditorSaveOutcome.ClearRecipe;
            return hasAdjustments ? EditorSaveOutcome.RewritePixels : EditorSaveOutcome.None;
        }
    }

    private string? GetRasterRecipeHistoryLabel(EditParameters parameters)
    {
        if (parameters.Dehaze != 0 || parameters.Texture != 0 ||
            _baseline.Dehaze != 0 || _baseline.Texture != 0 ||
            !parameters.Vignette.IsDefault || !_baseline.Vignette.IsDefault)
            return "adjustment recipe";

        if (!parameters.ToneCurves.IsDefault || !_baseline.ToneCurves.IsDefault ||
            !parameters.ColorAdjustments.IsDefault || !_baseline.ColorAdjustments.IsDefault ||
            !parameters.MonochromeMix.IsDefault || !_baseline.MonochromeMix.IsDefault ||
            parameters.Effect == PhotoEffect.BlackAndWhite || _baseline.Effect == PhotoEffect.BlackAndWhite)
            return "color recipe";

        return null;
    }

    /// <summary>
    /// Saves the current adjustments as a portable recipe or bakes them into the image.
    /// The original is backed up before either write. Returns true when an edit was saved.
    /// </summary>
    public async Task<bool> SaveAsync(ImageEditService.PixelRenderer renderer)
    {
        if (IsRawPreview) throw new NotSupportedException(SaveDisabledReason);
        if (_currentEntry is null || IsSaving || IsRetouching) return false;

        EndEdit();
        var parameters = GetCurrentParameters();
        var recipeLabel = GetRasterRecipeHistoryLabel(parameters);
        if (!parameters.HasAdjustments && recipeLabel is null) return false;

        IsSaving = true;
        try
        {
            if (recipeLabel is not null)
            {
                if (PersistEditAsync is not null)
                {
                    var kept = await PersistEditAsync(recipeLabel,
                        _currentEntry.FilePath, _openedIdentity,
                        copy => ImageEditService.WritePendingRecipeAsync(copy, parameters));
                    if (!kept) return false;
                }
                else
                {
                    await _editService.SaveEditParametersAsync(_currentEntry.FilePath, parameters);
                }
                _openedIdentity = await FileEditTransaction.ReadIdentityAsync(_currentEntry.FilePath);
                ClearHistory();
                return true;
            }
            uint width = 0, height = 0;
            if (PersistEditAsync is not null)
            {
                var applied = await PersistEditAsync("adjustments", _currentEntry.FilePath, _openedIdentity, async copy =>
                {
                    (width, height) = await renderer(copy, parameters);
                    await ImageEditService.ClearPendingEditParametersAsync(copy);
                });
                if (!applied) return false;
            }
            else
                (width, height) = await _editService.ApplyEditsAsync(
                    _currentEntry.FilePath, parameters, renderer);

            RestoreParameters(new EditParameters());
            ClearHistory();
            HasBackup = true;
            _openedIdentity = await FileEditTransaction.ReadIdentityAsync(_currentEntry.FilePath);
            if (PersistEditAsync is null)
                EditsApplied?.Invoke(this, new EditsAppliedEventArgs(_currentEntry.FilePath, width, height));
            return true;
        }
        finally
        {
            IsSaving = false;
        }
    }

    public EditParameters GetCurrentParameters() => new()
    {
        Brightness = Brightness,
        Contrast = Contrast,
        Exposure = Exposure,
        RawExposureEv = RawExposureEv,
        RawWhitePoint = RawWhitePoint,
        Highlights = Highlights,
        Shadows = Shadows,
        Saturation = Saturation,
        Temperature = Temperature,
        Tint = Tint,
        Effect = Effect,
        Clarity = Clarity,
        Dehaze = Dehaze,
        Texture = Texture,
        Sharpness = Sharpness,
        NoiseReduction = NoiseReduction,
        SharpeningMode = SharpeningMode,
        UnsharpMaskAmount = UnsharpMaskAmount,
        UnsharpMaskRadius = UnsharpMaskRadius,
        UnsharpMaskThreshold = UnsharpMaskThreshold,
        BlackPoint = BlackPoint,
        WhitePoint = WhitePoint,
        Midtones = Midtones,
        ToneCurves = _toneCurves.Clone(),
        ColorAdjustments = _colorAdjustments.Clone(),
        MonochromeMix = _monochromeMix.Clone(),
        Vignette = Vignette,
        RotationAngle = RotationAngle,
        Crop = _crop?.Clone(),
        RetouchStrokes = _retouchStrokes.Select(stroke => stroke.Copy()).ToList()
    };

    public void AddRetouchStroke(RetouchStroke stroke)
    {
        if (!IsOpen || IsBusy || IsRawPreview || ImagePath is null || !ImageEditRenderer.IsSupported(ImagePath))
            throw new InvalidOperationException("Retouch requires an idle raster editor.");
        var strokes = _retouchStrokes.Append(stroke.Copy()).ToList();
        SpotRetouchProcessor.Validate(strokes);
        BeginEdit("Spot retouch");
        _retouchStrokes = strokes;
        OnParameterChanged("Spot retouch");
        EndEdit();
    }

    public void SetToneCurves(ToneCurves curves)
    {
        if (!IsOpen || IsBusy || IsRawPreview) return;
        curves.Validate();
        if (_toneCurves.ContentEquals(curves)) return;
        _toneCurves = curves.Clone();
        OnParameterChanged("Tone curve");
    }

    public void SetColorAdjustments(ColorAdjustments adjustments, string label = "Color adjustments")
    {
        ArgumentNullException.ThrowIfNull(adjustments);
        if (!IsOpen || IsBusy || IsRawPreview) return;
        adjustments.Validate();
        if (_colorAdjustments.ContentEquals(adjustments)) return;
        _colorAdjustments = adjustments.Clone();
        OnParameterChanged(label);
    }

    public void SetMonochromeMix(MonochromeMix mix, string label = "Black and white mix")
    {
        ArgumentNullException.ThrowIfNull(mix);
        if (!CanEditMonochromeMix) return;
        mix.Validate();
        if (_monochromeMix.ContentEquals(mix)) return;
        _monochromeMix = mix.Clone();
        OnParameterChanged(label);
    }

    internal void SetVignette(VignetteSettings settings)
    {
        if (!CanEditVignette || settings == Vignette) return;
        settings.Validate();
        Vignette = settings;
        OnParameterChanged(EditorEffectStrings.Get("EditGroupVignette"));
    }

    public async Task<bool> KeepRawPreviewRecipeAsync()
    {
        if (!IsRawPreview || _currentEntry is null)
            throw new InvalidOperationException("No RAW preview is open.");
        if (IsSaving) throw new InvalidOperationException("An editor operation is already in progress.");
        EndEdit();
        var parameters = GetCurrentParameters();
        IsSaving = true;
        try
        {
            if (PersistEditAsync is not null)
            {
                var applied = await PersistEditAsync("RAW preview recipe", _currentEntry.FilePath, _openedIdentity,
                    copy => ImageEditService.SaveRawPreviewRecipeAsync(copy, parameters));
                if (!applied) return false;
                ClearHistory();
            }
            else
                await ImageEditService.SaveRawPreviewRecipeAsync(_currentEntry.FilePath, parameters);
            _baseline = parameters.Clone();
            _openedIdentity = await FileEditTransaction.ReadIdentityAsync(_currentEntry.FilePath);
            HasChanges = false;
            return true;
        }
        finally { IsSaving = false; }
    }

    public async Task<RawDerivativeResult> ExportRawDerivativeAsync(string folder, RawDerivativeFormat format,
        Func<string, EditParameters, CancellationToken, Task<RawSdrImage>> render,
        CancellationToken cancellationToken = default)
    {
        if (!CanExportRawDerivative || _currentEntry is null)
            throw new InvalidOperationException("Open a RAW photo and finish the current operation before exporting.");
        EndEdit();
        var entry = _currentEntry;
        var snapshot = GetCurrentParameters();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _rawExport = request;
        IsSaving = true;
        try
        {
            var result = await RawDerivativeExportService.ExportAsync(
                entry.FilePath, folder, format, snapshot, render, request.Token);
            if (ReferenceEquals(entry, _currentEntry))
            {
                _baseline = snapshot.Clone();
                HasChanges = !ParametersEqual(GetCurrentParameters(), _baseline);
            }
            return result;
        }
        finally
        {
            if (_rawExport == request) _rawExport = null;
            IsSaving = false;
        }
    }

    public void CancelRawExport() => _rawExport?.Cancel();

    [RelayCommand]
    private void ResetAll()
    {
        if (IsBusy) return;
        BeginEdit("Reset adjustments");
        var parameters = IsRawPreview ? GetCurrentParameters() : new EditParameters();
        parameters.RawExposureEv = 0;
        parameters.RawWhitePoint = RawToneMappingService.DefaultWhitePoint;
        ApplyParametersToSliders(parameters);
        EndEdit();
    }

    [RelayCommand]
    private async Task RevertToOriginalAsync()
    {
        if (IsRawPreview)
            throw new NotSupportedException("RAW originals are immutable in the preview workflow. Reset the preview recipe instead.");
        if (_currentEntry is null || IsBusy) return;
        EndEdit();
        IsSaving = true;
        try
        {
            var hash = _backupHash ?? await OriginalBackupService.ComputeFileHashAsync(_currentEntry.FilePath);
            var missingBackup = false;
            var restored = PersistEditAsync is not null
                ? await PersistEditAsync("restore original", _currentEntry.FilePath, _openedIdentity, async copy =>
                {
                    missingBackup = !await _backupService.RestoreOriginalAsync(copy, hash);
                    if (!missingBackup)
                        await ImageEditService.ClearPendingEditParametersAsync(copy);
                })
                : await _backupService.RestoreOriginalAsync(_currentEntry.FilePath, hash);
            if (missingBackup)
            {
                HasBackup = false;
                OperationFailed?.Invoke(this, "The original backup is no longer available. Pending edits were kept.");
                return;
            }
            if (restored)
            {
                RestoreParameters(new EditParameters());
                ClearHistory();
                _openedIdentity = await FileEditTransaction.ReadIdentityAsync(_currentEntry.FilePath);
                if (PersistEditAsync is null) Reverted?.Invoke(this, _currentEntry.FilePath);
            }
        }
        finally
        {
            IsSaving = false;
        }
    }

    [RelayCommand]
    private void Close()
    {
        if (IsBusy) return;
        CloseCore();
    }

    private void CloseCore()
    {
        _openVersion++;
        IsOpen = false;
        ImagePath = null;
        _currentEntry = null;
        ClearHistory();
        OnPropertyChanged(nameof(CurrentEntry));
        CurrentEntryChanged?.Invoke(null);
    }

    public void ApplyAutoEnhance(EditParameters adjustments)
    {
        ArgumentNullException.ThrowIfNull(adjustments);
        if (IsBusy) return;
        BeginEdit("Auto enhance");
        Exposure = adjustments.Exposure;
        Contrast = adjustments.Contrast;
        Highlights = adjustments.Highlights;
        Shadows = adjustments.Shadows;
        Saturation = adjustments.Saturation;
        Clarity = adjustments.Clarity;
        EndEdit();
    }

    private void ApplyParametersToSliders(EditParameters p)
    {
        var cropChanged = !CropEqual(_crop, p.Crop);
        var retouchChanged = !RetouchStroke.SequenceEqual(_retouchStrokes, p.RetouchStrokes);
        var curvesChanged = !_toneCurves.ContentEquals(p.ToneCurves);
        var colorAdjustmentsChanged = !_colorAdjustments.ContentEquals(p.ColorAdjustments);
        var monochromeMixChanged = !_monochromeMix.ContentEquals(p.MonochromeMix);
        _retouchStrokes = p.RetouchStrokes.Select(stroke => stroke.Copy()).ToList();
        _toneCurves = p.ToneCurves.Clone();
        _colorAdjustments = p.ColorAdjustments.Clone();
        _monochromeMix = p.MonochromeMix.Clone();
        Vignette = p.Vignette;
        _crop = p.Crop?.Clone();
        Brightness = p.Brightness;
        Contrast = p.Contrast;
        Exposure = p.Exposure;
        RawExposureEv = p.RawExposureEv;
        RawWhitePoint = p.RawWhitePoint;
        Highlights = p.Highlights;
        Shadows = p.Shadows;
        Saturation = p.Saturation;
        Temperature = p.Temperature;
        Tint = p.Tint;
        Effect = p.Effect;
        Clarity = p.Clarity;
        Dehaze = p.Dehaze;
        Texture = p.Texture;
        Sharpness = p.Sharpness;
        NoiseReduction = p.NoiseReduction;
        SharpeningMode = p.SharpeningMode;
        UnsharpMaskAmount = p.UnsharpMaskAmount;
        UnsharpMaskRadius = p.UnsharpMaskRadius;
        UnsharpMaskThreshold = p.UnsharpMaskThreshold;
        BlackPoint = p.BlackPoint;
        WhitePoint = p.WhitePoint;
        Midtones = p.Midtones;
        RotationAngle = p.RotationAngle;
        if (cropChanged) OnParameterChanged("Crop");
        if (retouchChanged) OnParameterChanged("Spot retouch");
        if (curvesChanged) OnParameterChanged("Tone curve");
        if (colorAdjustmentsChanged) OnParameterChanged("Color adjustments");
        if (monochromeMixChanged) OnParameterChanged("Black and white mix");
    }

    // Called when any slider value changes to trigger re-render
    partial void OnBrightnessChanged(double value) => OnParameterChanged("Brightness");
    partial void OnContrastChanged(double value) => OnParameterChanged("Contrast");
    partial void OnExposureChanged(double value) => OnParameterChanged("Exposure");
    partial void OnRawExposureEvChanged(double value) => OnParameterChanged("RAW exposure");
    partial void OnRawWhitePointChanged(double value) => OnParameterChanged("RAW white point");
    partial void OnHighlightsChanged(double value) => OnParameterChanged("Highlights");
    partial void OnShadowsChanged(double value) => OnParameterChanged("Shadows");
    partial void OnSaturationChanged(double value) => OnParameterChanged("Saturation");
    partial void OnTemperatureChanged(double value) => OnParameterChanged("Temperature");
    partial void OnTintChanged(double value) => OnParameterChanged("Tint");
    partial void OnEffectChanged(PhotoEffect value)
    {
        OnPropertyChanged(nameof(CanEditMonochromeMix));
        OnParameterChanged("Effect");
    }
    partial void OnClarityChanged(double value) => OnParameterChanged("Clarity");
    partial void OnDehazeChanged(double value) => OnParameterChanged("Dehaze");
    partial void OnTextureChanged(double value) => OnParameterChanged("Texture");
    partial void OnSharpnessChanged(double value) => OnParameterChanged("Sharpness");
    partial void OnNoiseReductionChanged(double value) => OnParameterChanged("Noise reduction");
    partial void OnSharpeningModeChanged(SharpeningMode value) => OnParameterChanged("Sharpening mode");
    partial void OnUnsharpMaskAmountChanged(double value) => OnParameterChanged("Unsharp-mask amount");
    partial void OnUnsharpMaskRadiusChanged(double value) => OnParameterChanged("Unsharp-mask radius");
    partial void OnUnsharpMaskThresholdChanged(double value) => OnParameterChanged("Unsharp-mask threshold");
    partial void OnBlackPointChanged(double value) => OnParameterChanged("Black point");
    partial void OnWhitePointChanged(double value) => OnParameterChanged("White point");
    partial void OnMidtonesChanged(double value) => OnParameterChanged("Midtones");
    partial void OnRotationAngleChanged(double value) => OnParameterChanged("Rotation");

    private void OnParameterChanged(string label)
    {
        if (_restoring) return;
        var current = GetCurrentParameters();
        if (IsOpen && _editStart is null)
            RecordEdit(label, _lastParameters, current);
        _lastParameters = current;
        HasChanges = !ParametersEqual(current, _baseline);
        ParametersChanged?.Invoke(this, EventArgs.Empty);
    }

    public void BeginEdit(string label)
    {
        EndEdit();
        _editStart = GetCurrentParameters();
        _editLabel = label;
    }

    public void EndEdit()
    {
        if (_editStart is not { } before) return;
        _editStart = null;
        if (IsOpen) RecordEdit(_editLabel, before, GetCurrentParameters());
    }

    [RelayCommand(CanExecute = nameof(CanUndo))]
    private void Undo() => UndoSteps(1);

    [RelayCommand(CanExecute = nameof(CanRedo))]
    private void Redo() => RedoSteps(1);

    public void UndoSteps(int count) => MoveHistory(_undoHistory, _redoHistory, count, undo: true);
    public void RedoSteps(int count) => MoveHistory(_redoHistory, _undoHistory, count, undo: false);

    private void MoveHistory(List<HistoryEntry> source, List<HistoryEntry> target, int count, bool undo)
    {
        if (!IsOpen || IsBusy) return;
        EndEdit();
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, source.Count);
        var parameters = undo ? source[^count].Before : source[^count].After;
        for (var i = 0; i < count; i++)
        {
            var entry = source[^1];
            source.RemoveAt(source.Count - 1);
            target.Add(entry);
        }
        RestoreParameters(parameters);
        NotifyHistoryChanged();
    }

    private void RecordEdit(string label, EditParameters before, EditParameters after)
    {
        if (ParametersEqual(before, after)) return;
        _undoHistory.Add(new HistoryEntry(label, before.Clone(), after.Clone()));
        _redoHistory.Clear();
        NotifyHistoryChanged();
    }

    private void RestoreParameters(EditParameters parameters)
    {
        _restoring = true;
        try { ApplyParametersToSliders(parameters); }
        finally { _restoring = false; }
        _lastParameters = GetCurrentParameters();
        HasChanges = !ParametersEqual(_lastParameters, _baseline);
        ParametersChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ClearHistory()
    {
        _editStart = null;
        _undoHistory.Clear();
        _redoHistory.Clear();
        _baseline = _lastParameters = GetCurrentParameters();
        HasChanges = false;
        NotifyHistoryChanged();
    }

    private void NotifyHistoryChanged()
    {
        OnPropertyChanged(nameof(UndoHistory));
        OnPropertyChanged(nameof(RedoHistory));
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
        OnPropertyChanged(nameof(CanSavePixels));
        OnPropertyChanged(nameof(CanExportRawDerivative));
        OnPropertyChanged(nameof(CanEditMonochromeMix));
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(CanNavigate));
        UndoCommand.NotifyCanExecuteChanged();
        RedoCommand.NotifyCanExecuteChanged();
    }

    private static bool ParametersEqual(EditParameters a, EditParameters b) =>
        a.Brightness == b.Brightness && a.Contrast == b.Contrast && a.Exposure == b.Exposure &&
        a.RawExposureEv == b.RawExposureEv && a.RawWhitePoint == b.RawWhitePoint &&
        a.Highlights == b.Highlights && a.Shadows == b.Shadows && a.Saturation == b.Saturation &&
        a.Effect == b.Effect && a.Temperature == b.Temperature && a.Tint == b.Tint && a.Clarity == b.Clarity &&
        a.Sharpness == b.Sharpness && a.NoiseReduction == b.NoiseReduction &&
        a.Dehaze == b.Dehaze && a.Texture == b.Texture &&
        a.SharpeningMode == b.SharpeningMode && a.UnsharpMaskAmount == b.UnsharpMaskAmount &&
        a.UnsharpMaskRadius == b.UnsharpMaskRadius &&
        a.UnsharpMaskThreshold == b.UnsharpMaskThreshold &&
        a.BlackPoint == b.BlackPoint && a.WhitePoint == b.WhitePoint &&
        a.Midtones == b.Midtones && a.RotationAngle == b.RotationAngle &&
        CropEqual(a.Crop, b.Crop) && a.ToneCurves.ContentEquals(b.ToneCurves) &&
        a.ColorAdjustments.ContentEquals(b.ColorAdjustments) &&
        a.MonochromeMix.ContentEquals(b.MonochromeMix) &&
        a.Vignette == b.Vignette &&
        RetouchStroke.SequenceEqual(a.RetouchStrokes, b.RetouchStrokes);

    private static bool CropEqual(CropRect? a, CropRect? b) =>
        a is null || b is null ? a is null && b is null :
        a.Left == b.Left && a.Top == b.Top && a.Width == b.Width && a.Height == b.Height;
}

/// <summary>
/// Describes an image whose adjustments have just been baked into the file on disk.
/// </summary>
public sealed class EditsAppliedEventArgs : EventArgs
{
    public EditsAppliedEventArgs(string filePath, uint pixelWidth, uint pixelHeight)
    {
        FilePath = filePath;
        PixelWidth = pixelWidth;
        PixelHeight = pixelHeight;
    }

    public string FilePath { get; }
    public uint PixelWidth { get; }
    public uint PixelHeight { get; }
}
