// Copyright (c) Duncan Lawler. All Rights Reserved.
using CommunityToolkit.Mvvm.ComponentModel;
using PhotoLibrarian.Core.Models;
using PhotoLibrarian.Core.Services;
using System.Collections.ObjectModel;
using PhotoLibrarian.ML.Services;
using PhotoLibrarian.Services;

namespace PhotoLibrarian.ViewModels;

public sealed record PhotoFuseReplacement(ImageEntry Image, FaceRegion Face, string Hash);
public sealed record PhotoFuseAreaDonor(ImageEntry Image, string Hash, IReadOnlyList<PhotoFuseFaceBounds> Faces)
{
    public string FileName => Image.FileName;
}

/// <summary>
/// A viewer workspace. Discovery leases/decodes one pair at a time; only selected donor pixels
/// are retained for review. All final sources are re-registered and checked against discovery hashes.
/// </summary>
public partial class PhotoFuseViewModel : ObservableObject, IDisposable
{
    private readonly Func<ImageEntry, CancellationToken, Task<List<ImageEntry>>> _nearby;
    private readonly Func<ImageEntry, CancellationToken, Task<IReadOnlyList<FaceRegion>>> _scan;
    private readonly Func<ImageEntry, Task<List<FaceRegion>>> _faces;
    private readonly Dictionary<long, List<PhotoFuseReplacement>> _replacements = [];
    private readonly Dictionary<long, PhotoFuseReplacement> _selected = [];
    private readonly Dictionary<PhotoFuseArea, PhotoFuseAreaDonor> _selectedAreas = [];
    private CancellationTokenSource? _cancellation;
    private CancellationTokenSource? _areaSearchCancellation;
    private CancellationTokenSource? _saveCancellation;
    private PhotoFuseSession? _session;
    private PhotoFusePreview? _preview;
    private ImageEntry? _basis;
    private string? _baseHash;
    private Task _operation = Task.CompletedTask;
    private byte[]? _basePixels;
    public ObservableCollection<FaceRegion> Faces { get; } = [];
    public byte[]? DisplayPixels { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }
    public bool HasChanges => _selected.Count != 0 || _selectedAreas.Count != 0;
    public IReadOnlyCollection<PhotoFuseArea> SelectedAreas => _selectedAreas.Keys;
    public event EventHandler? DisplayChanged;

    [ObservableProperty]
    public partial bool IsActive { get; set; }
    [ObservableProperty]
    public partial bool IsBusy { get; set; }
    [ObservableProperty]
    public partial bool IsSaving { get; set; }
    [ObservableProperty]
    public partial string Status { get; set; } = "";

    public PhotoFuseViewModel(
        Func<ImageEntry, CancellationToken, Task<List<ImageEntry>>> nearby,
        Func<ImageEntry, CancellationToken, Task<IReadOnlyList<FaceRegion>>> scan,
        Func<ImageEntry, Task<List<FaceRegion>>> faces) =>
        (_nearby, _scan, _faces) = (nearby, scan, faces);

    public Task StartAsync(ImageEntry basis)
    {
        if (IsActive) throw new InvalidOperationException("Photo Fuse is already active.");
        _basis = basis;
        _cancellation = new CancellationTokenSource();
        IsActive = true;
        return _operation = DiscoverAsync(_cancellation.Token);
    }

    private async Task DiscoverAsync(CancellationToken token)
    {
        IsBusy = true;
        _replacements.Clear();
        try
        {
            Status = PhotoFuseStrings.Get("FuseFindingFaces");
            var basis = _basis ?? throw new InvalidOperationException("Open a photo first.");
            // Validate the base before scanning; no writes to invalid/pending-edit sources.
            var prepared = await PhotoFuseSession.TryPrepareFacesAsync([basis.FilePath], token);
            if (prepared.Session is not { } initial)
            {
                Status = PhotoFuseStrings.Format("FusePreparingFailed", prepared.Rejection);
                return;
            }
            using (initial)
            {
                if (_baseHash is not null && initial.SourceHashes[0] != _baseHash)
                    throw new IOException("The original photo changed. Exit Photo Fuse and refresh the library.");
                _baseHash = initial.SourceHashes[0];
                Width = initial.Width;
                Height = initial.Height;
                _basePixels = await initial.GetAlignedFrameAsync(0, token);
            }
            IReadOnlyList<FaceRegion> faces;
            string? scanWarning = null;
            try { faces = await _scan(basis, token); }
            catch (FaceModelsUnavailableException ex)
            {
                // Missing local models still allow explicit manual boxes / already stored faces.
                scanWarning = ex.Message;
                faces = await _faces(basis);
            }
            token.ThrowIfCancellationRequested();
            Faces.Clear();
            foreach (var face in faces.Where(PhotoFuseFaceMatcher.IsValid)) Faces.Add(face);
            DisplayPixels = HasChanges ? DisplayPixels : _basePixels;
            DisplayChanged?.Invoke(this, EventArgs.Empty);
            if (Faces.Count == 0)
            {
                Status = PhotoFuseStrings.Get("FuseNoFaces");
                if (scanWarning is not null) Status += " " + scanWarning;
                return;
            }
            var photos = await _nearby(basis, token);
            int processed = 0, matched = 0, rejected = 0;
            string? lastRejection = null;
            foreach (var image in photos)
            {
                token.ThrowIfCancellationRequested();
                Status = PhotoFuseStrings.Format("FuseSearching", ++processed, photos.Count);
                if (!PhotoFuseSession.IsSupported(image.FilePath)) { rejected++; continue; }
                try
                {
                    IReadOnlyList<FaceRegion> donorFaces;
                    try { donorFaces = await _scan(image, token); }
                    catch (FaceModelsUnavailableException ex)
                    {
                        scanWarning ??= ex.Message;
                        donorFaces = await _faces(image);
                    }
                    var preparation = await PhotoFuseSession.TryPrepareFacesAsync([basis.FilePath, image.FilePath], token);
                    if (preparation.Session is not { } pair)
                    {
                        rejected++;
                        Core.Diagnostics.DebugLog.WriteLine($"Photo Fuse skipped {image.FileName}: {preparation.Rejection}");
                        continue;
                    }
                    using var pairLease = pair;
                    if (pair.SourceHashes[0] != _baseHash)
                        throw new IOException("The original photo changed during discovery.");
                    bool hasMatch = false;
                    foreach (var face in Faces)
                    {
                        var candidates = PhotoFuseFaceMatcher.Nearby(face, donorFaces, pair);
                        if (candidates.Count == 0) continue;
                        if (!_replacements.TryGetValue(face.Id, out var list))
                            _replacements[face.Id] = list = [];
                        foreach (var candidate in candidates)
                        {
                            var selection = new PhotoFuseFaceSelection(1, PhotoFuseFaceBounds.From(face),
                                PhotoFuseFaceBounds.From(candidate));
                            string? rejection = await pair.CheckFaceAsync(selection, token,
                                Faces.Select(PhotoFuseFaceBounds.From).ToArray());
                            if (rejection is not null)
                            {
                                Core.Diagnostics.DebugLog.WriteLine($"Photo Fuse skipped face {face.Id} in {image.FileName}: {rejection}");
                                continue;
                            }
                            list.Add(new PhotoFuseReplacement(image, candidate, pair.SourceHashes[1]));
                            hasMatch = true;
                        }
                    }
                    if (hasMatch) matched++;
                    else
                    {
                        rejected++;
                        lastRejection = $"{image.FileName}: {PhotoFuseStrings.Get("FuseNoOptions")}";
                    }
                }
                catch (Exception ex) when (ex is IOException or NotSupportedException or ArgumentException)
                {
                    rejected++;
                    lastRejection = $"{image.FileName}: {ex.Message}";
                    Core.Diagnostics.DebugLog.WriteLine($"Photo Fuse rejected {lastRejection}");
                }
            }
            Status = PhotoFuseStrings.Format("FuseDiscoveryComplete", matched, rejected);
            if (lastRejection is not null) Status += " " + PhotoFuseStrings.Format("FuseLastSkip", lastRejection);
            if (scanWarning is not null) Status += $" {scanWarning}";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Status = PhotoFuseStrings.Format("FusePreparingFailed", ex.Message);
            Core.Diagnostics.DebugLog.WriteLine($"Photo Fuse: {ex}");
        }
        finally { IsBusy = false; }
    }

    public IReadOnlyList<PhotoFuseReplacement> GetReplacements(FaceRegion face) =>
        _replacements.TryGetValue(face.Id, out var list) ? list : [];

    public async Task<IReadOnlyList<PhotoFuseAreaDonor>> FindAreaDonorsAsync(PhotoFuseArea area)
    {
        if (!IsActive || IsBusy || _basePixels is null || _basis is not { } basis) return [];
        using var search = CancellationTokenSource.CreateLinkedTokenSource(_cancellation!.Token);
        _areaSearchCancellation = search;
        var task = FindAreaDonorsCoreAsync(basis, area, search.Token);
        _operation = task;
        try { return await task; }
        finally { _areaSearchCancellation = null; }
    }

    public bool CancelAreaSearch()
    {
        if (_areaSearchCancellation is not { } search) return false;
        search.Cancel();
        return true;
    }

    private async Task<IReadOnlyList<PhotoFuseAreaDonor>> FindAreaDonorsCoreAsync(
        ImageEntry basis, PhotoFuseArea area, CancellationToken token)
    {
        IsBusy = true;
        try
        {
            Status = PhotoFuseStrings.Get("FuseRegionFinding");
            var protectedFaces = Faces.Select(PhotoFuseFaceBounds.From).ToArray();
            if (area.GetRejection(Width, Height, protectedFaces) is { } invalid)
            {
                Status = PhotoFuseStrings.Format("FuseReplacementFailed", invalid);
                return [];
            }
            var photos = await _nearby(basis, token);
            var donors = new List<PhotoFuseAreaDonor>();
            string? lastRejection = null;
            int processed = 0;
            foreach (var image in photos)
            {
                token.ThrowIfCancellationRequested();
                Status = PhotoFuseStrings.Format("FuseSearching", ++processed, photos.Count);
                try
                {
                    var preparation = await PhotoFuseSession.TryPrepareFacesAsync([basis.FilePath, image.FilePath], token);
                    if (preparation.Session is not { } pair)
                    {
                        lastRejection = preparation.Rejection;
                        continue;
                    }
                    using (pair)
                    {
                        if (pair.SourceHashes[0] != _baseHash)
                        {
                            Status = PhotoFuseStrings.Get("FuseRegionBaseChanged");
                            return [];
                        }
                        var faces = (await _faces(image)).Where(PhotoFuseFaceMatcher.IsValid)
                            .Select(PhotoFuseFaceBounds.From).ToArray();
                        var rejection = await pair.CheckAreaAsync(new(1, area, faces), token, protectedFaces);
                        if (rejection is null) donors.Add(new(image, pair.SourceHashes[1], Array.AsReadOnly(faces)));
                        else lastRejection = rejection;
                    }
                }
                catch (Exception ex) when (ex is IOException or NotSupportedException or ArgumentException or
                    MetadataExtractor.ImageProcessingException or XmpCore.XmpException or
                    System.Runtime.InteropServices.COMException)
                {
                    lastRejection = $"{image.FileName}: {ex.Message}";
                    Core.Diagnostics.DebugLog.WriteLine($"Photo Fuse rejected {lastRejection}");
                }
            }
            token.ThrowIfCancellationRequested();
            Status = PhotoFuseStrings.Format("FuseRegionSearchComplete", donors.Count, photos.Count - donors.Count);
            if (donors.Count == 0 && lastRejection is not null)
                Status += " " + PhotoFuseStrings.Format("FuseLastSkip", lastRejection);
            return donors;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Status = PhotoFuseStrings.Get("FuseRegionSearchCanceled");
            return [];
        }
        catch (Exception ex)
        {
            Status = PhotoFuseStrings.Format("FusePreparingFailed", ex.Message);
            Core.Diagnostics.DebugLog.WriteLine($"Photo Fuse region discovery: {ex}");
            return [];
        }
        finally { IsBusy = false; }
    }

    public Task SelectAsync(FaceRegion face, PhotoFuseReplacement? replacement)
    {
        if (!IsActive || IsBusy) throw new InvalidOperationException("Wait for Photo Fuse to finish preparing.");
        if (!Faces.Contains(face) || (replacement is not null && !GetReplacements(face).Contains(replacement)))
            throw new ArgumentException("Choose a replacement offered for this face.");
        var choices = new Dictionary<long, PhotoFuseReplacement>(_selected);
        if (replacement is null) choices.Remove(face.Id);
        else choices[face.Id] = replacement;
        return _operation = ReviewAsync(choices, new(_selectedAreas), _cancellation!.Token);
    }

    public Task SelectAreaAsync(PhotoFuseArea area, PhotoFuseAreaDonor? donor)
    {
        if (!IsActive || IsBusy) return Task.CompletedTask;
        var areas = new Dictionary<PhotoFuseArea, PhotoFuseAreaDonor>(_selectedAreas);
        if (donor is null) areas.Remove(area);
        else areas[area] = donor;
        return _operation = ReviewAsync(new(_selected), areas, _cancellation!.Token);
    }

    private async Task ReviewAsync(Dictionary<long, PhotoFuseReplacement> choices,
        Dictionary<PhotoFuseArea, PhotoFuseAreaDonor> areas, CancellationToken token)
    {
        IsBusy = true;
        PhotoFuseSession? next = null;
        try
        {
            if (choices.Count == 0 && areas.Count == 0)
            {
                _session?.Dispose();
                _session = null;
                _preview = null;
                _selected.Clear();
                _selectedAreas.Clear();
                DisplayPixels = _basePixels;
                Status = PhotoFuseStrings.Get("FuseOriginalRestored");
                DisplayChanged?.Invoke(this, EventArgs.Empty);
                return;
            }

            var paths = choices.Values.Select(choice => choice.Image.FilePath)
                .Concat(areas.Values.Select(choice => choice.Image.FilePath)).Prepend(_basis!.FilePath)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            // Read leases can coexist. Keep the last accepted preview saveable if the new choice fails.
            var preparation = await PhotoFuseSession.TryPrepareFacesAsync(paths, token);
            next = preparation.Session;
            if (next is null)
            {
                Status = PhotoFuseStrings.Format("FuseReplacementFailed", preparation.Rejection);
                return;
            }
            if (next.SourceHashes[0] != _baseHash)
                throw new IOException("The original photo changed. Exit Photo Fuse and refresh the library.");
            var selections = new List<PhotoFuseFaceSelection>();
            foreach (var target in Faces.Where(target => choices.ContainsKey(target.Id)))
            {
                var choice = choices[target.Id];
                int frame = paths.FindIndex(path => string.Equals(path, choice.Image.FilePath,
                    StringComparison.OrdinalIgnoreCase));
                if (next.SourceHashes[frame] != choice.Hash)
                    throw new IOException("A replacement photo changed. Exit Photo Fuse and search again.");
                // Revalidate spatial mapping, not just source identity, before applying a face.
                if (!PhotoFuseFaceMatcher.Nearby(target, [choice.Face], next, frame).Contains(choice.Face))
                    throw new IOException("The replacement no longer aligns with this face.");
                selections.Add(new(frame, PhotoFuseFaceBounds.From(target), PhotoFuseFaceBounds.From(choice.Face)));
            }
            if (selections.Count != choices.Count)
                throw new IOException("A selected face changed during rescanning. Discard replacements and start again.");
            var areaSelections = new List<PhotoFuseAreaSelection>();
            foreach (var (area, donor) in areas)
            {
                int frame = paths.FindIndex(path => string.Equals(path, donor.Image.FilePath, StringComparison.OrdinalIgnoreCase));
                if (next.SourceHashes[frame] != donor.Hash)
                {
                    Status = PhotoFuseStrings.Get("FuseRegionDonorChanged");
                    return;
                }
                var donorFaces = (await _faces(donor.Image)).Where(PhotoFuseFaceMatcher.IsValid)
                    .Select(PhotoFuseFaceBounds.From).Concat(donor.Faces).Distinct().ToArray();
                areaSelections.Add(new(frame, area, donorFaces));
            }
            var rendering = await next.TryPreviewSelectionsAsync(selections, areaSelections, token,
                Faces.Select(PhotoFuseFaceBounds.From).ToArray());
            if (rendering.Preview is not { } preview)
            {
                Status = PhotoFuseStrings.Format("FuseReplacementFailed", rendering.Rejection);
                return;
            }
            DisplayPixels = preview.CopyPixels();
            _selected.Clear();
            foreach (var choice in choices) _selected.Add(choice.Key, choice.Value);
            _selectedAreas.Clear();
            foreach (var choice in areas) _selectedAreas.Add(choice.Key, choice.Value);
            _session?.Dispose();
            _session = next;
            _preview = preview;
            next = null;
            Status = PhotoFuseStrings.Get("FuseReplacementPreviewed");
            DisplayChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Status = PhotoFuseStrings.Format("FuseReplacementFailed", ex.Message);
            Core.Diagnostics.DebugLog.WriteLine($"Photo Fuse replacement: {ex}");
        }
        finally { next?.Dispose(); IsBusy = false; }
    }

    public void ReleaseForManualFace()
    {
        if (IsBusy) throw new InvalidOperationException("Wait for the nearby-photo search to finish before adding a face.");
        _session?.Dispose();
        _session = null;
        _preview = null;
    }

    public Task RefreshFacesAsync()
    {
        if (!IsActive || IsBusy) return Task.CompletedTask;
        return _operation = DiscoverAsync(_cancellation!.Token);
    }

    public async Task<string?> FinishAsync()
    {
        if (IsSaving) return null;
        if (IsBusy)
        {
            _cancellation?.Cancel();
            await _operation;
            _cancellation?.Dispose();
            _cancellation = new CancellationTokenSource();
        }
        // Failed replacements / manual tagging may have released leases. Rebuild accepted choices
        // so save can never silently discard changes or publish a stale preview.
        if (HasChanges && _preview is null)
        {
            _cancellation?.Dispose();
            _cancellation = new CancellationTokenSource();
            await ReviewAsync(new(_selected), new(_selectedAreas), _cancellation.Token);
            if (_preview is null) throw new IOException(Status);
        }
        if (_preview is null) { Dispose(); return null; }
        using var saving = new CancellationTokenSource();
        _saveCancellation = saving;
        IsBusy = true;
        IsSaving = true;
        Status = PhotoFuseStrings.Get("FuseSaving");
        try
        {
            var result = await _session!.ExportAsync(_preview, Path.GetDirectoryName(_basis!.FilePath)!,
                confirmed: true, saving.Token);
            if (result.FilePath is not { } saved)
            {
                Status = PhotoFuseStrings.Format("FuseSaveRejected", result.Rejection);
                return null;
            }
            Dispose();
            return saved;
        }
        catch (OperationCanceledException) when (saving.IsCancellationRequested)
        {
            Status = PhotoFuseStrings.Get("FuseSaveCanceled");
            return null;
        }
        finally
        {
            _saveCancellation = null;
            IsSaving = false;
            IsBusy = false;
        }
    }

    public void CancelSave() => _saveCancellation?.Cancel();

    public async Task DiscardAsync()
    {
        if (IsSaving) { CancelSave(); return; }
        _cancellation?.Cancel();
        await _operation;
        Dispose();
    }

    public void Dispose()
    {
        _cancellation?.Cancel();
        _cancellation?.Dispose();
        _cancellation = null;
        _session?.Dispose();
        _session = null;
        _preview = null;
        _selected.Clear();
        _selectedAreas.Clear();
        _replacements.Clear();
        Faces.Clear();
        DisplayPixels = null;
        _basePixels = null;
        _baseHash = null;
        _basis = null;
        IsActive = false;
    }
}
