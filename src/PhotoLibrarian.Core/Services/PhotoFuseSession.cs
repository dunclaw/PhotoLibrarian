// Copyright (c) Duncan Lawler. All Rights Reserved.
using System.Runtime.InteropServices.WindowsRuntime;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using MetadataExtractor;
using MetadataExtractor.Formats.Xmp;
using Windows.Graphics.Imaging;
using XmpCore;
using XmpCore.Options;
using System.Globalization;
using System.Xml.Linq;
using Windows.Foundation;
using Windows.Storage.Streams;

namespace PhotoLibrarian.Core.Services;

/// <summary>Immutable review pixels and the accepted patch choices used for native-size export.</summary>
public sealed class PhotoFusePreview
{
    internal PhotoFuseSession Owner { get; }
    internal byte[] Pixels { get; }
    internal PhotoFuseRegion[] Regions { get; }
    internal string Provenance { get; }
    internal PhotoFuseReview? Review { get; }
    internal PhotoFusePreview(PhotoFuseSession owner, byte[] pixels, PhotoFuseRegion[] regions, string provenance,
        PhotoFuseReview? review) =>
        (Owner, Pixels, Regions, Provenance, Review) = (owner, pixels, regions, provenance, review);
    public byte[] CopyPixels() => (byte[])Pixels.Clone();
}

/// <summary>
/// Owns bounded oriented sRGB snapshots and read leases until the workspace closes. Source files and
/// existing sidecars cannot be changed or replaced while a preview is being reviewed.
/// </summary>
public sealed class PhotoFuseSession : IDisposable
{
    public sealed record Preparation(PhotoFuseSession? Session, string? Rejection);
    public sealed record Rendering(PhotoFusePreview? Preview, string? Rejection);
    public sealed record ExportResult(string? FilePath, string? Rejection);
    public sealed record AreaThumbnail(int Width, int Height, byte[] Original, byte[] Result);
    public sealed record AreaCandidate(AreaThumbnail? Thumbnail, string? Rejection);

    // Discovery snapshots do not own file leases. Choosing a donor still opens fresh
    // leases and checks source hashes, edit metadata and the full preview before acceptance.
    public sealed class SearchFrame
    {
        internal SearchFrame(byte[] pixels, string hash, uint sourceWidth, uint sourceHeight,
            int width, int height, PhotoFuseTransform? hint) =>
            (Pixels, Hash, SourceWidth, SourceHeight, Width, Height, Hint) =
            (pixels, hash, sourceWidth, sourceHeight, width, height, hint);

        internal byte[] Pixels { get; }
        public string Hash { get; }
        public int ByteCount => Pixels.Length;
        internal uint SourceWidth { get; }
        internal uint SourceHeight { get; }
        internal int Width { get; }
        internal int Height { get; }
        internal PhotoFuseTransform? Hint { get; }

        public SearchFrame WithSearchHint(SearchFrame basis, CancellationToken token) =>
            SourceWidth == basis.SourceWidth && SourceHeight == basis.SourceHeight
                ? new(Pixels, Hash, SourceWidth, SourceHeight, Width, Height,
                    PhotoFuseRegistration.FindSearchHint(Pixels, basis.Pixels, Width, Height, token))
                : this;
    }

    public const int MaximumDimension = 1600;
    // Frame count is determined by decoded memory, not the number of nearby photos searched.
    public const long MaximumFrameBytes = 192L * 1024 * 1024;
    internal const int MaximumLineageBytes = 4 * 1024 * 1024;
    internal const string ProvenanceNamespace = "https://photolibrarian.app/ns/photo-fuse/1.0/";
    private readonly List<FileStream> _leases = [];
    private readonly List<IRandomAccessStream> _previewStreams = [];
    private readonly List<string> _absentSidecars = [];
    private readonly List<byte[]> _frames = [];
    private readonly List<PhotoFuseTransform> _transforms = [];
    private readonly List<PhotoFuseTransform?> _searchHints = [];
    private readonly List<string> _sourcePaths = [];
    private readonly List<string> _names = [];
    private readonly List<string> _hashes = [];
    private bool _disposed;
    private readonly bool _subjectMode;
    public int Width { get; private set; }
    public int Height { get; private set; }
    private uint SourceWidth { get; set; }
    private uint SourceHeight { get; set; }
    public IReadOnlyList<string> SourceNames => _names.AsReadOnly();
    public IReadOnlyList<string> SourceHashes => _hashes.AsReadOnly();
    private string OutputExtension => Path.GetExtension(_names[0]);
    private RawDerivativeFormat OutputFormat => OutputExtension.Equals(".png", StringComparison.OrdinalIgnoreCase)
        ? RawDerivativeFormat.Png : RawDerivativeFormat.Jpeg;

    public (double X, double Y) DonorPointAt(int frame, double x, double y) =>
        _transforms[frame].SourceAt(x, y, Width, Height);

    private PhotoFuseSession(bool subjectMode) => _subjectMode = subjectMode;

    public static bool IsSupported(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png";

    public static Task<Preparation> TryPrepareAsync(IReadOnlyList<string> paths, CancellationToken token = default) =>
        PrepareCoreAsync(paths, false, token);

    public static Task<Preparation> TryPrepareFacesAsync(IReadOnlyList<string> paths, CancellationToken token = default) =>
        PrepareCoreAsync(paths, true, token);

    private static async Task<Preparation> PrepareCoreAsync(IReadOnlyList<string> paths, bool subjectMode,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var snapshot = paths.Select(Path.GetFullPath).ToArray();
        if (snapshot.Length < 1 ||
            snapshot.Distinct(StringComparer.OrdinalIgnoreCase).Count() != snapshot.Length)
            throw new ArgumentException("Choose distinct source photos.");
        var session = new PhotoFuseSession(subjectMode);
        try
        {
            foreach (var path in snapshot)
            {
                token.ThrowIfCancellationRequested();
                if (!IsSupported(path))
                    return session.Reject("Photo Fuse supports only opaque JPEG and 8-bit PNG stills.");
                var lease = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                session._leases.Add(lease);
                if (Path.GetExtension(path).Equals(".png", StringComparison.OrdinalIgnoreCase))
                {
                    if (IsAnimatedPng(lease)) return session.Reject("Animated PNG sources are not supported.");
                }
                else
                {
                    var signature = new byte[3];
                    lease.ReadExactly(signature);
                    lease.Position = 0;
                    if (!signature.AsSpan().SequenceEqual(new byte[] { 255, 216, 255 }))
                        throw new InvalidDataException("A selected JPEG has an invalid signature.");
                }
                foreach (var sidecar in new[] { Path.ChangeExtension(path, ".xmp"), path + ".xmp" })
                {
                    if (File.Exists(sidecar))
                    {
                        var sidecarLease = new FileStream(sidecar, FileMode.Open, FileAccess.Read, FileShare.Read);
                        session._leases.Add(sidecarLease);
                        if (sidecarLease.Length > 4 * 1024 * 1024)
                            throw new InvalidDataException("A source metadata sidecar is too large to inspect safely.");
                        if (CheckRecipe(XmpMetaFactory.Parse(sidecarLease)) is { } recipe)
                            return session.Reject(recipe);
                    }
                    else session._absentSidecars.Add(sidecar);
                }
                var metadata = ImageMetadataReader.ReadMetadata(path);
                foreach (var xmp in metadata.OfType<XmpDirectory>())
                {
                    if (xmp.HasError || xmp.XmpMeta is null)
                        throw new InvalidDataException("Source XMP could not be read. Resolve its metadata before fusing.");
                    if (CheckRecipe(xmp.XmpMeta) is { } recipe) return session.Reject(recipe);
                }
                // Decode with the same lease used for hashing; replacement races cannot change the image.
                session._hashes.Add(Convert.ToHexString(await SHA256.HashDataAsync(lease, token)));
                lease.Position = 0;
                var stream = lease.AsRandomAccessStream();
                session._previewStreams.Add(stream);
                var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(token);
                if (decoder.FrameCount != 1 || decoder.OrientedPixelWidth < 192 || decoder.OrientedPixelHeight < 192 ||
                    decoder.BitmapPixelFormat is not (BitmapPixelFormat.Bgra8 or BitmapPixelFormat.Rgba8 or
                        BitmapPixelFormat.Gray8))
                    return session.Reject("Use single-frame 8-bit stills at least 192 pixels wide and tall.");
                if (session.SourceWidth == 0)
                    (session.SourceWidth, session.SourceHeight) = (decoder.OrientedPixelWidth, decoder.OrientedPixelHeight);
                else if (session.SourceWidth != decoder.OrientedPixelWidth || session.SourceHeight != decoder.OrientedPixelHeight)
                    return session.Reject("All shots must have identical oriented source dimensions.");
                double scale = Math.Min(1, MaximumDimension / (double)Math.Max(
                    decoder.OrientedPixelWidth, decoder.OrientedPixelHeight));
                long frameBytes = checked((long)Math.Round(decoder.OrientedPixelWidth * scale) *
                    (long)Math.Round(decoder.OrientedPixelHeight * scale) * 4);
                if (frameBytes * (session._frames.Count + 1) > MaximumFrameBytes)
                    return session.Reject("The selected replacements exceed Photo Fuse's decoded-memory budget. " +
                        "Use fewer different donor photos; nearby-photo discovery itself has no photo-count limit.");
                var transform = new BitmapTransform
                {
                    ScaledWidth = Math.Max(1, (uint)Math.Round(decoder.PixelWidth * scale)),
                    ScaledHeight = Math.Max(1, (uint)Math.Round(decoder.PixelHeight * scale)),
                    InterpolationMode = BitmapInterpolationMode.Fant
                };
                var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                    transform, ExifOrientationMode.RespectExifOrientation,
                    ColorManagementMode.ColorManageToSRgb).AsTask(token);
                int width = (int)Math.Round(decoder.OrientedPixelWidth * scale);
                int height = (int)Math.Round(decoder.OrientedPixelHeight * scale);
                byte[] pixels = data.DetachPixelData();
                if (pixels.Length != checked(width * height * 4))
                    throw new InvalidDataException("The decoded orientation or dimensions are inconsistent.");
                for (int i = 3; i < pixels.Length; i += 4)
                    if (pixels[i] != 255)
                        return session.Reject("Transparent sources are not supported.");
                if (session._frames.Count == 0)
                    (session.Width, session.Height) = (width, height);
                else if (session.Width != width || session.Height != height)
                    return session.Reject("All shots must have identical oriented preview dimensions and aspect ratio.");
                PhotoFuseTransform registration = default;
                PhotoFuseTransform? searchHint = null;
                if (session._frames.Count != 0)
                {
                    if (subjectMode)
                    {
                        // Search-only hint: rendering requires a separately measured local transform.
                        searchHint = await Task.Run(() => PhotoFuseRegistration.FindSearchHint(
                            pixels, session._frames[0], width, height, token), token);
                        registration = searchHint ?? default;
                    }
                    else
                    {
                        var result = await Task.Run(
                            () => PhotoFuseRegistration.TryRegister(pixels, session._frames[0], width, height, token), token);
                        if (result.Transform is not { } accepted) return session.Reject(result.Reason!);
                        registration = accepted;
                    }
                }
                session._transforms.Add(registration);
                session._searchHints.Add(searchHint);
                session._frames.Add(pixels);
                session._sourcePaths.Add(path);
                session._names.Add(Path.GetFileName(path));
            }
            token.ThrowIfCancellationRequested();
            return new(session, null);
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    private Preparation Reject(string reason)
    {
        Dispose();
        return new(null, reason);
    }

    private static string? CheckRecipe(IXmpMeta xmp)
    {
        string xml = XmpMetaFactory.SerializeToString(xmp, new SerializeOptions { OmitPacketWrapper = true });
        var defaults = XmpMetaFactory.Create();
        EditParametersSerializer.WriteToXmp(defaults, new Models.EditParameters());
        var defaultValues = Properties(XmpMetaFactory.SerializeToString(defaults,
            new SerializeOptions { OmitPacketWrapper = true }), Models.EditParameters.XmpNamespace)
            .ToDictionary(property => property.Name, property => property.Value);
        foreach (var property in Properties(xml, Models.EditParameters.XmpNamespace))
        {
            if (!defaultValues.TryGetValue(property.Name, out var value) || !SameValue(value, property.Value))
                return "This photo has unapplied PhotoLibrarian adjustments. " +
                    "Apply them or make an adjusted copy before using Photo Fuse. The original has not been changed.";
        }
        // An Adobe namespace declaration, camera profile or processing history is not an edit.
        // JPEGs commonly carry these even when the user has never edited them.
        foreach (var property in Properties(xml, "http://ns.adobe.com/camera-raw-settings/1.0/"))
        {
            if (property.Name is "HasSettings" or "HasCrop" &&
                property.Value.Equals("True", StringComparison.OrdinalIgnoreCase))
                return "This photo's metadata marks Adobe adjustments as pending. " +
                    "Use a rendered JPEG/PNG copy with those pending settings cleared before fusing.";
        }
        return null;
    }

    private static IEnumerable<(string Name, string Value)> Properties(string xml, string ns)
    {
        var document = XDocument.Parse(xml.TrimStart('\uFEFF'));
        foreach (var element in document.Descendants())
        {
            if (element.Name.NamespaceName == ns)
                yield return (element.Name.LocalName, element.Value);
            foreach (var attribute in element.Attributes().Where(attribute =>
                !attribute.IsNamespaceDeclaration && attribute.Name.NamespaceName == ns))
                yield return (attribute.Name.LocalName, attribute.Value);
        }
    }

    private static bool SameValue(string left, string right) =>
        left == right || (double.TryParse(left, NumberStyles.Float, CultureInfo.InvariantCulture, out var a) &&
            double.TryParse(right, NumberStyles.Float, CultureInfo.InvariantCulture, out var b) &&
            double.IsFinite(a) && a == b);

    private static bool IsAnimatedPng(FileStream stream)
    {
        Span<byte> header = stackalloc byte[8];
        stream.ReadExactly(header);
        if (!header.SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
            throw new InvalidDataException("The selected PNG has an invalid signature.");
        while (stream.Position < stream.Length)
        {
            stream.ReadExactly(header);
            long length = BinaryPrimitives.ReadUInt32BigEndian(header) + 4L;
            if (length > stream.Length - stream.Position)
                throw new InvalidDataException("The selected PNG is truncated.");
            if (header[4..].SequenceEqual("acTL"u8))
                return true;
            // APNG's animation control chunk must precede the first image data.
            if (header[4..].SequenceEqual("IDAT"u8)) break;
            stream.Seek(length, SeekOrigin.Current);
        }
        stream.Position = 0;
        return false;
    }

    public Task<byte[]> GetAlignedFrameAsync(int index, CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (index < 0 || index >= _frames.Count) throw new ArgumentOutOfRangeException(nameof(index));
        if (index == 0)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult((byte[])_frames[0].Clone());
        }
        if (_subjectMode && index != 0)
            throw new InvalidOperationException("Search coordinate hints are not accepted donor image alignments.");
        return Task.Run(() => PhotoFuseComposer.AlignedPreview(_frames[index], _frames[0],
            _transforms[index], Width, Height, token), token);
    }

    public SearchFrame GetSearchFrame(int index)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return new(_frames[index], _hashes[index], SourceWidth, SourceHeight, Width, Height, _searchHints[index]);
    }

    public static AreaCandidate CheckArea(SearchFrame basis, SearchFrame donor, PhotoFuseArea area,
        IReadOnlyList<PhotoFuseFaceBounds> originalFaces, PhotoFuseFaceBounds[] donorFaces,
        CancellationToken token = default)
    {
        if (basis.SourceWidth != donor.SourceWidth || basis.SourceHeight != donor.SourceHeight)
            return new(null, "All shots must have identical oriented source dimensions.");
        var selection = new PhotoFusePatchSelection(1, area.Bounds, null, donorFaces);
        var check = PhotoFuseSubjectComposer.BuildPatch([basis.Pixels, donor.Pixels], basis.Width, basis.Height,
            selection, donor.Hint, originalFaces, token);
        return check.Patch is { } patch
            ? new(PhotoFuseSubjectComposer.CreateAreaThumbnail(basis.Pixels, donor.Pixels,
                basis.Width, basis.Height, selection.Target, patch, token), null)
            : new(null, check.Rejection);
    }

    public string? CheckRegions(IReadOnlyList<PhotoFuseRegion> regions, CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_subjectMode) return "Choose an independently aligned face replacement.";
        return PhotoFuseComposer.CheckRegions(_frames, _transforms, Width, Height, regions, token);
    }

    public Task<Rendering> TryPreviewAsync(IReadOnlyList<PhotoFuseRegion> regions,
        CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_subjectMode)
            return Task.FromResult(new Rendering(null, "Choose an independently aligned face replacement."));
        var snapshot = regions.ToArray();
        if (snapshot.Length == 0) throw new ArgumentException("Add at least one donor region before previewing.");
        return Task.Run(() =>
        {
            var result = PhotoFuseComposer.TryRender(_frames, _transforms, Width, Height, snapshot, token);
            return result.Pixels is { } pixels ? AcceptPreview(pixels, snapshot) : new Rendering(null, result.Rejection);
        }, token);
    }

    public Task<string?> CheckFaceAsync(PhotoFuseFaceSelection selection, CancellationToken token = default,
        IReadOnlyList<PhotoFuseFaceBounds>? originalFaces = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_subjectMode)
            return Task.FromResult<string?>("Open a face replacement workspace before checking independently aligned faces.");
        var faces = originalFaces?.ToArray() ?? [];
        PhotoFuseTransform? hint = selection.Frame >= 0 && selection.Frame < _searchHints.Count
            ? _searchHints[selection.Frame] : null;
        return Task.Run(() => PhotoFuseSubjectComposer.BuildPatch(_frames, Width, Height, selection, hint, faces, token).Rejection, token);
    }

    public Task<Rendering> TryPreviewFacesAsync(IReadOnlyList<PhotoFuseFaceSelection> selections,
        CancellationToken token = default, IReadOnlyList<PhotoFuseFaceBounds>? originalFaces = null) =>
        TryPreviewSelectionsAsync(selections, [], token, originalFaces);

    public Task<Rendering> TryPreviewSelectionsAsync(IReadOnlyList<PhotoFuseFaceSelection> faceSelections,
        IReadOnlyList<PhotoFuseAreaSelection> areaSelections, CancellationToken token = default,
        IReadOnlyList<PhotoFuseFaceBounds>? originalFaces = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_subjectMode)
            return Task.FromResult(new Rendering(null, "Open a locally aligned replacement workspace before previewing selections."));
        var snapshot = faceSelections.Select(face => (PhotoFusePatchSelection)face)
            .Concat(areaSelections.Select(AreaPatch)).ToArray();
        var faces = originalFaces?.ToArray() ?? [];
        if (snapshot.Length == 0) return Task.FromResult(new Rendering(null, "Choose at least one replacement."));
        return Task.Run(() =>
        {
            var result = PhotoFuseSubjectComposer.TryRenderSelections(_frames, Width, Height, snapshot, _searchHints, faces, token);
            return result.Pixels is { } pixels
                ? AcceptPreview(pixels, result.Regions, new(snapshot, faces, result.MatchFacialPixels!))
                : new Rendering(null, result.Rejection);
        }, token);
    }

    private static PhotoFusePatchSelection AreaPatch(PhotoFuseAreaSelection selection) =>
        new(selection.Frame, selection.Area.Bounds, null, selection.DonorFaces.ToArray());

    public async Task<ExportResult> ExportAsync(PhotoFusePreview preview, string folder, bool confirmed,
        CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!ReferenceEquals(preview.Owner, this) || !confirmed)
            throw new InvalidOperationException("Review and confirm this session's composite preview before saving.");
        if (!Path.IsPathFullyQualified(folder) || !System.IO.Directory.Exists(folder))
            throw new DirectoryNotFoundException("Choose an existing destination folder.");
        token.ThrowIfCancellationRequested();
        const string changedMetadata = "Source metadata changed during review. Close Photo Fuse and select the shots again.";
        if (_absentSidecars.Any(File.Exists)) return new(null, changedMetadata);
        var encoded = Path.Combine(folder, $".photolibrarian-fuse-{Guid.NewGuid():N}.tmp");
        var tagged = Path.Combine(folder, $".photolibrarian-fuse-{Guid.NewGuid():N}.tmp");
        bool encodedCreated = false, taggedCreated = false;
        try
        {
            string provenance = preview.Provenance;
            using (var file = new FileStream(encoded, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                encodedCreated = true;
                if (_subjectMode && (Width != SourceWidth || Height != SourceHeight))
                {
                    var rendered = await Task.Run(() => EncodeNativeAsync(preview, file, token), token);
                    if (rendered.Provenance is null) return new(null, rendered.Rejection);
                    provenance = rendered.Provenance;
                }
                else
                    await EncodeAsync(file, preview.Pixels, null, token);
            }
            await using (var input = File.OpenRead(encoded))
            await using (var output = new FileStream(tagged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                taggedCreated = true;
                await SdrDerivativeMetadata.TagAsync(input, output, OutputFormat,
                    provenance, token, allowExtendedXmp: true);
            }
            File.Delete(encoded);
            encodedCreated = false;
            // Existing files are still leased. A newly appearing edit sidecar invalidates review.
            if (_absentSidecars.Any(File.Exists)) return new(null, changedMetadata);
            for (int number = 1; number <= 10000; number++)
            {
                token.ThrowIfCancellationRequested();
                string suffix = number == 1 ? " - Fused" : $" - Fused ({number})";
                string stem = Path.GetFileNameWithoutExtension(_names[0]) + suffix;
                // Includes same-stem recipes, face fallback sidecars, and other image extensions.
                if (System.IO.Directory.EnumerateFileSystemEntries(folder, stem + ".*").Any()) continue;
                var destination = Path.Combine(folder, stem + OutputExtension);
                try
                {
                    File.Move(tagged, destination, overwrite: false);
                    taggedCreated = false;
                    return new(destination, null); // Cancellation after the commit is a successful save.
                }
                catch (IOException) when (File.Exists(destination) || System.IO.Directory.Exists(destination)) { }
            }
            throw new IOException("No unused output name could be reserved.");
        }
        finally
        {
            try { if (encodedCreated) File.Delete(encoded); }
            finally { if (taggedCreated) File.Delete(tagged); }
        }
    }

    private sealed record NativeEncoding(string? Provenance, string? Rejection);
    private sealed record NativeSource(SoftwareBitmap? Bitmap, string? Rejection);

    private async Task<NativeEncoding> EncodeNativeAsync(PhotoFusePreview preview, FileStream output, CancellationToken token)
    {
        var review = preview.Review ?? throw new InvalidOperationException("The selections were not reviewed.");
        var decoded = await DecodeNativeAsync(0, token);
        using var basis = decoded.Bitmap;
        if (basis is null) return new(null, decoded.Rejection);
        var regions = new PhotoFuseNativeComposer.NativeRegion[preview.Regions.Length];
        using (var basePixels = new BgraBitmapLock(basis, BitmapBufferAccessMode.ReadWrite))
        {
            if (!PhotoFuseNativeComposer.IsOpaque(basePixels, basis.PixelHeight, token))
                return new(null, "The original contains transparent pixels at full resolution.");
            var index = PhotoFuseNativeComposer.IndexMasks(preview.Regions, Width, Height, token);
            long remainingMaskCharacters = MaximumLineageBytes;
            var bySource = Enumerable.Range(0, regions.Length).GroupBy(i => preview.Regions[i].Frame);
            foreach (var group in bySource)
            {
                token.ThrowIfCancellationRequested();
                var replacement = await DecodeNativeAsync(group.Key, token);
                using var donor = replacement.Bitmap;
                if (donor is null) return new(null, replacement.Rejection);
                using var donorPixels = new BgraBitmapLock(donor, BitmapBufferAccessMode.Read);
                if (!PhotoFuseNativeComposer.IsOpaque(donorPixels, donor.PixelHeight, token))
                    return new(null, $"'{_names[group.Key]}' contains transparent pixels at full resolution.");
                foreach (int i in group)
                {
                    var applied = PhotoFuseNativeComposer.Apply(basePixels, donorPixels, basis.PixelWidth, basis.PixelHeight,
                        Width, Height, preview.Regions[i], review, i, index, remainingMaskCharacters, token);
                    if (applied.Region is not { } native) return new(null, $"'{_names[group.Key]}': {applied.Rejection}");
                    regions[i] = native;
                    remainingMaskCharacters -= native.Mask.Length;
                }
            }
        }
        string provenance = CreateXmp([], review, regions);
        if (Encoding.UTF8.GetByteCount(provenance) > MaximumLineageBytes)
            return new(null, "The full-resolution composite exceeds the portable metadata budget. Restore some replacements to their originals.");
        basis.DpiX = basis.DpiY = 96;
        await EncodeAsync(output, null, basis, token);
        return new(provenance, null);
    }

    private async Task<NativeSource> DecodeNativeAsync(int frame, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await using var file = File.OpenRead(_sourcePaths[frame]);
        if (Convert.ToHexString(await SHA256.HashDataAsync(file, token)) != _hashes[frame])
            return new(null, "A selected photo changed during review. Exit Photo Fuse and search again.");
        file.Position = 0;
        using var stream = file.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(stream);
        token.ThrowIfCancellationRequested();
        if (decoder.OrientedPixelWidth != SourceWidth || decoder.OrientedPixelHeight != SourceHeight)
            throw new InvalidDataException("A selected photo has different full-resolution dimensions.");
        var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            new BitmapTransform(), ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
        if (token.IsCancellationRequested || bitmap.PixelWidth != SourceWidth || bitmap.PixelHeight != SourceHeight)
        {
            bitmap.Dispose();
            token.ThrowIfCancellationRequested();
            throw new InvalidDataException("The full-resolution decoder returned inconsistent dimensions.");
        }
        return new(bitmap, null);
    }

    private async Task EncodeAsync(FileStream file, byte[]? pixels, SoftwareBitmap? bitmap, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var options = new BitmapPropertySet();
        if (OutputFormat == RawDerivativeFormat.Jpeg)
        {
            options["ImageQuality"] = new BitmapTypedValue(RawDerivativeExportService.JpegQuality / 100f, PropertyType.Single);
            options["JpegYCrCbSubsampling"] = new BitmapTypedValue((byte)3, PropertyType.UInt8);
        }
        using var stream = file.AsRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(
            OutputFormat == RawDerivativeFormat.Png ? BitmapEncoder.PngEncoderId : BitmapEncoder.JpegEncoderId,
            stream, options);
        if (bitmap is not null)
            encoder.SetSoftwareBitmap(bitmap);
        else
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)Width, (uint)Height, 96, 96, pixels);
        await encoder.FlushAsync();
        await file.FlushAsync(token);
        file.Flush(true);
    }

    internal Rendering AcceptPreview(byte[] pixels, PhotoFuseRegion[] regions, PhotoFuseReview? review = null)
    {
        string provenance = CreateXmp(regions, review);
        if (Encoding.UTF8.GetByteCount(provenance) > MaximumLineageBytes)
            return new(null, "The composite exceeds the portable metadata budget. Restore some replacements to their originals.");
        return new(new PhotoFusePreview(this, pixels, regions, provenance, review), null);
    }

    private string CreateXmp(IReadOnlyList<PhotoFuseRegion> regions, PhotoFuseReview? review,
        IReadOnlyList<PhotoFuseNativeComposer.NativeRegion>? nativeRegions = null)
    {
        var xmp = XmpMetaFactory.Create();
        XmpMetaFactory.SchemaRegistry.RegisterNamespace(ProvenanceNamespace, "plfuse");
        xmp.SetProperty(ProvenanceNamespace, "Version", nativeRegions is not null ? "3" : _subjectMode ? "2" : "1");
        xmp.SetProperty(ProvenanceNamespace, "State", review?.Selections.Any(selection => selection.IsArea) == true
            ? "Baked composite; manually selected independently aligned replacements"
            : _subjectMode ? "Baked composite; manually selected independently aligned faces"
                : "Baked composite; manually selected regions");
        xmp.SetProperty(ProvenanceNamespace, "TransformConvention", nativeRegions is null
            ? "Donor-to-base similarity around ((width-1)/2,(height-1)/2); X/Y pixels; Angle radians; Scale=1+ScaleDelta"
            : "Base-to-donor affine in oriented native pixel centers; sx=XX*x+XY*y+X; sy=YX*x+YY*y+Y");
        xmp.SetProperty(ProvenanceNamespace, "Sources", JsonSerializer.Serialize(
            nativeRegions is not null ? _names.Select((name, i) => (object)new { Name = name, Sha256 = _hashes[i] }) :
            _names.Select((name, i) => new { Name = name, Sha256 = _hashes[i],
                Transform = _subjectMode ? _searchHints[i] : _transforms[i],
                TransformPurpose = _subjectMode ? "Search coordinate hint only" : "Frame alignment" })));
        xmp.SetProperty(ProvenanceNamespace, "Regions", nativeRegions is not null ?
            JsonSerializer.Serialize(nativeRegions.Select((region, index) => new
            {
                region.Frame, region.Left, region.Top, region.Width, region.Height, region.Transform,
                Kind = review!.Selections[index].IsArea ? "Region" : "Face",
                MaskEncoding = "zlib/base64 alpha8 row-major", region.Mask
            })) : JsonSerializer.Serialize(regions.Select((region, index) => new
        {
            region.Frame, region.Left, region.Top, region.Width, region.Height,
            Transform = region.SubjectTransform,
            Kind = review is not null && !review.Selections[index].IsArea ? "Face" : "Region",
            MaskEncoding = region.CompressedMask is null ? "Rectangle" : "zlib/base64 alpha8 row-major",
            Mask = region.CompressedMask
        })));
        xmp.SetProperty(ProvenanceNamespace, "ColorPolicy", "Opaque 8-bit sRGB; source metadata and face identities not copied");
        xmp.SetPropertyInteger("http://ns.adobe.com/tiff/1.0/", "Orientation", 1);
        xmp.SetPropertyInteger("http://ns.adobe.com/tiff/1.0/", "ImageWidth", nativeRegions is not null ? checked((int)SourceWidth) : Width);
        xmp.SetPropertyInteger("http://ns.adobe.com/tiff/1.0/", "ImageLength", nativeRegions is not null ? checked((int)SourceHeight) : Height);
        xmp.SetPropertyInteger("http://ns.adobe.com/exif/1.0/", "ColorSpace", 1);
        return XmpMetaFactory.SerializeToString(xmp, new SerializeOptions { OmitPacketWrapper = true });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var stream in _previewStreams) stream.Dispose();
        _previewStreams.Clear();
        foreach (var lease in _leases) lease.Dispose();
        _leases.Clear();
        _frames.Clear();
        _transforms.Clear();
        _searchHints.Clear();
    }
}
