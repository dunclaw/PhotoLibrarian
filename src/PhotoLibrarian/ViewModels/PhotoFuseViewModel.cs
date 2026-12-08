// Copyright (c) Duncan Lawler. All Rights Reserved.
using CommunityToolkit.Mvvm.ComponentModel;
using PhotoLibrarian.Core.Models;
using PhotoLibrarian.Core.Services;
using System.Collections.ObjectModel;
using PhotoLibrarian.ML.Services;
using PhotoLibrarian.Services;

namespace PhotoLibrarian.ViewModels;

public sealed record PhotoFuseReplacement(ImageEntry Image, FaceRegion Face, string Hash);
public sealed record PhotoFuseAreaDonor(ImageEntry Image, string Hash, IReadOnlyList<PhotoFuseFaceBounds> Faces,
    PhotoFuseSession.AreaThumbnail Thumbnail)
{
    public string FileName => Image.FileName;
}

public sealed class PhotoFuseSelection
{
    internal ImageEntry Basis { get; }
    internal IReadOnlyList<ImageEntry> Donors { get; }

    public PhotoFuseSelection(ImageEntry basis, IReadOnlyList<ImageEntry> selected)
    {
        Basis = Snapshot(basis);
        Donors = selected.Where(image => !StringComparer.OrdinalIgnoreCase.Equals(image.FilePath, Basis.FilePath))
            .DistinctBy(image => image.FilePath, StringComparer.OrdinalIgnoreCase).Select(Snapshot).ToArray();
    }

    public (ImageEntry? Entry, string? Rejection) ResolveViewerBasis(IReadOnlyList<ImageEntry> viewerImages)
    {
        var entry = viewerImages.FirstOrDefault(image =>
            StringComparer.OrdinalIgnoreCase.Equals(image.FilePath, Basis.FilePath));
        if (entry is not { MediaType: MediaType.Image })
            return (null, PhotoFuseStrings.Format("FuseSelectedBaseNotVisible", Basis.FileName));
        return PhotoFuseViewModel.GetSelectedSourceRejection(Basis) is { } rejection
            ? (null, rejection)
            : (entry, null);
    }

    // Library entries can be updated in place (for example during a rename).
    private static ImageEntry Snapshot(ImageEntry image) => new()
    {
        Id = image.Id,
        FilePath = image.FilePath,
        FileName = image.FileName,
        MediaType = image.MediaType,
        FileSize = image.FileSize,
        DateModified = image.DateModified,
        SourceIdentity = image.SourceIdentity,
        FaceScanVersion = image.FaceScanVersion
    };
}

/// <summary>
/// A viewer workspace. Discovery reuses bounded, read-only burst snapshots. Accepted sources
/// are reopened and checked against discovery hashes before rendering with fresh read leases.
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
    private IReadOnlyList<ImageEntry>? _selectedDonors;
    private string? _baseHash;
    private Task _operation = Task.CompletedTask;
    private byte[]? _basePixels;
    private PhotoFuseSession.SearchFrame? _searchBasis;
    private SourceStamp _basisStamp;
    private readonly Dictionary<string, CachedFrame> _searchFrames = new(StringComparer.OrdinalIgnoreCase);
    private long _searchFrameBytes;

    private readonly record struct FileStamp(long Length, DateTime WriteTime)
    {
        internal static FileStamp Capture(string path)
        {
            var file = new FileInfo(path);
            return file.Exists ? new(file.Length, file.LastWriteTimeUtc) : new(-1, default);
        }
    }

    private readonly record struct SourceStamp(FileStamp Photo, FileStamp Sidecar, FileStamp ExtendedSidecar)
    {
        internal static SourceStamp Capture(string path) =>
            new(FileStamp.Capture(path), FileStamp.Capture(Path.ChangeExtension(path, ".xmp")), FileStamp.Capture(path + ".xmp"));
    }

    private sealed record CachedFrame(SourceStamp Stamp, PhotoFuseSession.SearchFrame Frame);
    private sealed record AreaCheck(PhotoFuseAreaDonor? Donor, string? Rejection);
    public ObservableCollection<FaceRegion> Faces { get; } = [];
    public byte[]? DisplayPixels { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }
    public bool HasChanges => _selected.Count != 0 || _selectedAreas.Count != 0;
    public bool UsesSelectedShots => _selectedDonors is not null;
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

    public Task StartAsync(ImageEntry basis) => StartCoreAsync(basis, null);

    public Task StartAsync(PhotoFuseSelection selection) => StartCoreAsync(selection.Basis, selection.Donors);

    private Task StartCoreAsync(ImageEntry basis, IReadOnlyList<ImageEntry>? selectedDonors)
    {
        if (IsActive) throw new InvalidOperationException("Photo Fuse is already active.");
        _basis = basis;
        _selectedDonors = selectedDonors;
        _cancellation = new CancellationTokenSource();
        IsActive = true;
        return _operation = DiscoverAsync(_cancellation.Token);
    }

    private async Task<IReadOnlyList<ImageEntry>> GetCandidatesAsync(ImageEntry basis, CancellationToken token) =>
        _selectedDonors ?? await _nearby(basis, token);

    internal static string? GetSelectedSourceRejection(ImageEntry image)
    {
        if (image.MediaType != MediaType.Image || !PhotoFuseSession.IsSupported(image.FilePath))
            return PhotoFuseStrings.Format("FuseSelectedUnsupported", image.FileName);
        var stamp = FileStamp.Capture(image.FilePath);
        if (stamp.Length < 0)
            return PhotoFuseStrings.Format("FuseSelectedMissing", image.FileName);
        if (stamp.Length != image.FileSize || stamp.WriteTime != image.DateModified.ToUniversalTime())
            return PhotoFuseStrings.Format("FuseSelectedChanged", image.FileName);
        return null;
    }

    private string SearchProgress(int processed, int total) =>
        PhotoFuseStrings.Format(UsesSelectedShots ? "FuseSelectedSearching" : "FuseSearching", processed, total);

    private async Task DiscoverAsync(CancellationToken token)
    {
        IsBusy = true;
        _replacements.Clear();
        try
        {
            Status = PhotoFuseStrings.Get("FuseFindingFaces");
            var basis = _basis ?? throw new InvalidOperationException("Open a photo first.");
            if (UsesSelectedShots && GetSelectedSourceRejection(basis) is { } invalidBasis)
            {
                Status = invalidBasis;
                return;
            }
            if (_selectedDonors is { Count: 0 })
            {
                Status = PhotoFuseStrings.Get("FuseSelectedEmpty");
                return;
            }
            // Validate the base before scanning; no writes to invalid/pending-edit sources.
            var basisStamp = SourceStamp.Capture(basis.FilePath);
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
                _searchBasis = initial.GetSearchFrame(0);
                _basisStamp = basisStamp;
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
            var photos = await GetCandidatesAsync(basis, token);
            int processed = 0, matched = 0, rejected = 0;
            string? lastRejection = null;
            foreach (var image in photos)
            {
                token.ThrowIfCancellationRequested();
                Status = SearchProgress(++processed, photos.Count);
                if (UsesSelectedShots && GetSelectedSourceRejection(image) is { } invalidImage)
                {
                    rejected++;
                    lastRejection = invalidImage;
                    continue;
                }
                if (!UsesSelectedShots && !PhotoFuseSession.IsSupported(image.FilePath)) { rejected++; continue; }
                try
                {
                    IReadOnlyList<FaceRegion> donorFaces;
                    try { donorFaces = await _scan(image, token); }
                    catch (FaceModelsUnavailableException ex)
                    {
                        scanWarning ??= ex.Message;
                        donorFaces = await _faces(image);
                    }
                    var stamp = SourceStamp.Capture(image.FilePath);
                    var preparation = await PhotoFuseSession.TryPrepareFacesAsync([basis.FilePath, image.FilePath], token);
                    if (preparation.Session is not { } pair)
                    {
                        rejected++;
                        if (UsesSelectedShots) lastRejection = $"{image.FileName}: {preparation.Rejection}";
                        Core.Diagnostics.DebugLog.WriteLine($"Photo Fuse skipped {image.FileName}: {preparation.Rejection}");
                        continue;
                    }
                    using var pairLease = pair;
                    if (pair.SourceHashes[0] != _baseHash)
                        throw new IOException("The original photo changed during discovery.");
                    RememberSearchFrame(image.FilePath, stamp, pair.GetSearchFrame(1));
                    bool hasMatch = false;
                    string? faceRejection = null;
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
                                faceRejection = rejection;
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
                        string reason = (UsesSelectedShots ? faceRejection : null) ??
                            PhotoFuseStrings.Get(UsesSelectedShots ? "FuseSelectedNoOptions" : "FuseNoOptions");
                        lastRejection = $"{image.FileName}: {reason}";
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
            var photos = await GetCandidatesAsync(basis, token);
            var source = _searchBasis!;
            var basisStamp = SourceStamp.Capture(basis.FilePath);
            if (basisStamp != _basisStamp)
            {
                var preparation = await PhotoFuseSession.TryPrepareFacesAsync([basis.FilePath], token);
                if (preparation.Session is not { } reopened)
                {
                    Status = PhotoFuseStrings.Format("FusePreparingFailed", preparation.Rejection);
                    return [];
                }
                using (reopened)
                {
                    if (reopened.SourceHashes[0] != _baseHash)
                    {
                        Status = PhotoFuseStrings.Get("FuseRegionBaseChanged");
                        return [];
                    }
                    source = _searchBasis = reopened.GetSearchFrame(0);
                    _basisStamp = basisStamp;
                }
            }

            var results = new AreaCheck[photos.Count];
            int processed = 0;
            // Give local fitting more workers than the decoder, which can allocate at source size.
            using var decoders = new SemaphoreSlim(4);
            var work = new ParallelOptions
            {
                CancellationToken = token,
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 12),
                TaskScheduler = TaskScheduler.Default
            };
            int reported = 0;
            IProgress<int> progress = new Progress<int>(count =>
            {
                if (IsBusy && !token.IsCancellationRequested && count > reported)
                {
                    Status = SearchProgress(count, photos.Count);
                    reported = count;
                }
            });
            await Parallel.ForAsync(0, photos.Count, work, async (i, ct) =>
            {
                results[i] = await CheckAreaDonorAsync(photos[i], source, area, protectedFaces, decoders, ct);
                progress.Report(Interlocked.Increment(ref processed));
            });
            token.ThrowIfCancellationRequested();
            reported = photos.Count;
            if (SourceStamp.Capture(basis.FilePath) != basisStamp)
            {
                Status = PhotoFuseStrings.Get("FuseRegionBaseChanged");
                return [];
            }
            var donors = results.Select(result => result.Donor).OfType<PhotoFuseAreaDonor>().ToArray();
            string? lastRejection = results.LastOrDefault(result => result.Rejection is not null)?.Rejection;
            Status = PhotoFuseStrings.Format("FuseRegionSearchComplete", donors.Length, photos.Count - donors.Length);
            if ((UsesSelectedShots || donors.Length == 0) && lastRejection is not null)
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

    private async Task<AreaCheck> CheckAreaDonorAsync(ImageEntry image, PhotoFuseSession.SearchFrame basis,
        PhotoFuseArea area, PhotoFuseFaceBounds[] protectedFaces, SemaphoreSlim decoders, CancellationToken token)
    {
        try
        {
            if (UsesSelectedShots && GetSelectedSourceRejection(image) is { } invalidImage)
                return new(null, invalidImage);
            string path = image.FilePath;
            var stamp = SourceStamp.Capture(path);
            PhotoFuseSession.SearchFrame? frame = null;
            lock (_searchFrames)
            {
                if (_searchFrames.TryGetValue(path, out var cached) && cached.Stamp == stamp)
                    frame = cached.Frame;
            }
            if (frame is null)
            {
                await decoders.WaitAsync(token);
                try
                {
                    var preparation = await PhotoFuseSession.TryPrepareFacesAsync([path], token);
                    if (preparation.Session is not { } single) return Reject(preparation.Rejection);
                    using (single) frame = single.GetSearchFrame(0);
                }
                finally { decoders.Release(); }
                frame = frame.WithSearchHint(basis, token);
                RememberSearchFrame(path, stamp, frame);
            }
            var faces = (await _faces(image)).Where(PhotoFuseFaceMatcher.IsValid)
                .Select(PhotoFuseFaceBounds.From).ToArray();
            token.ThrowIfCancellationRequested();
            var candidate = PhotoFuseSession.CheckArea(basis, frame, area, protectedFaces, faces, token);
            if (SourceStamp.Capture(path) != stamp) return Reject(PhotoFuseStrings.Get("FuseRegionDonorChanged"));
            return candidate.Thumbnail is { } preview
                ? new(new(image, frame.Hash, Array.AsReadOnly(faces), preview), null)
                : Reject(candidate.Rejection);

            AreaCheck Reject(string? reason) => new(null, UsesSelectedShots ? $"{image.FileName}: {reason}" : reason);
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or ArgumentException or
            MetadataExtractor.ImageProcessingException or XmpCore.XmpException or
            System.Runtime.InteropServices.COMException)
        {
            Core.Diagnostics.DebugLog.WriteLine($"Photo Fuse rejected {image.FileName}: {ex}");
            return new(null, $"{image.FileName}: {ex.Message}");
        }
    }

    private void RememberSearchFrame(string path, SourceStamp stamp, PhotoFuseSession.SearchFrame frame)
    {
        if (SourceStamp.Capture(path) != stamp) return;
        lock (_searchFrames)
        {
            if (_searchFrames.Remove(path, out var old)) _searchFrameBytes -= old.Frame.ByteCount;
            if (_searchFrameBytes + frame.ByteCount > PhotoFuseSession.MaximumFrameBytes * 2 / 3) return;
            _searchFrames.Add(path, new(stamp, frame));
            _searchFrameBytes += frame.ByteCount;
        }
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
        if (donor is not null && _selectedDonors is { } selected &&
            !selected.Any(image => StringComparer.OrdinalIgnoreCase.Equals(image.FilePath, donor.Image.FilePath)))
        {
            Status = PhotoFuseStrings.Get("FuseSelectedDonorNotInSelection");
            return Task.CompletedTask;
        }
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
        _searchBasis = null;
        lock (_searchFrames)
        {
            _searchFrames.Clear();
            _searchFrameBytes = 0;
        }
        _baseHash = null;
        _basis = null;
        _selectedDonors = null;
        IsActive = false;
    }
}
