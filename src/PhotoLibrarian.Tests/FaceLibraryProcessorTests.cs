// Copyright (c) Duncan Lawler. All Rights Reserved.
using PhotoLibrarian.Core.Data;
using PhotoLibrarian.Core.Models;
using PhotoLibrarian.ML.Services;
using Xunit;

namespace PhotoLibrarian.Tests;

public sealed class FaceLibraryProcessorTests
{
    [Fact]
    public async Task ScanPhotoAsyncReusesCompletedScanAndRejectsChangedSources()
    {
        string path = Path.Combine(Path.GetTempPath(), $"PhotoLibrarian-FuseScan-{Guid.NewGuid():N}.png");
        try
        {
            await File.WriteAllBytesAsync(path, [1, 2, 3], TestContext.Current.CancellationToken);
            var image = CreateImage(1);
            image.FilePath = path;
            image.FileSize = new FileInfo(path).Length;
            image.DateModified = File.GetLastWriteTimeUtc(path);
            image.FaceScanVersion = FaceModelCatalog.PipelineVersion;
            var store = new FakeStore([image]);
            store.ExistingFaces[1] = [new FaceRegion { Id = 5, ImageId = 1, X = 0.2, Y = 0.2, Width = 0.1, Height = 0.1 }];
            var models = new FakeModelProvider();
            var detector = new FakeDetector([]);
            var processor = new FaceLibraryProcessor(store, models, detector, new FakeEmbedder([]));
            var result = await processor.ScanPhotoAsync(image, TestContext.Current.CancellationToken);
            Assert.Equal(5, Assert.Single(result).Id);
            Assert.False(models.WasCalled);
            Assert.False(detector.WasLoaded);
            Assert.Empty(store.Saved);
            await File.WriteAllBytesAsync(path, [1, 2, 3, 4], TestContext.Current.CancellationToken);
            await Assert.ThrowsAsync<IOException>(() => processor.ScanPhotoAsync(image, TestContext.Current.CancellationToken));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task ScanPhotoAsyncScansOnlyRequestedPhotoAndLocalProviderNeverDownloads()
    {
        string folder = Path.Combine(Path.GetTempPath(), $"PhotoLibrarian-FuseModels-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, "synthetic.png");
        try
        {
            await File.WriteAllBytesAsync(path, [1, 2, 3], TestContext.Current.CancellationToken);
            var image = CreateImage(1);
            image.FilePath = path;
            image.FileSize = new FileInfo(path).Length;
            image.DateModified = File.GetLastWriteTimeUtc(path);
            var store = new FakeStore([image, CreateImage(2)]);
            var processor = new FaceLibraryProcessor(store, new FakeModelProvider(),
                new FakeDetector([CreateFace()]), new FakeEmbedder([[0.6f, 0.8f]]));
            await processor.ScanPhotoAsync(image, TestContext.Current.CancellationToken);
            Assert.Equal(1, Assert.Single(store.Saved).ImageId);
            Assert.Equal(FaceModelCatalog.PipelineVersion, image.FaceScanVersion);
            using var sessions = new OnnxSessionManager(folder);
            await Assert.ThrowsAsync<FaceModelsUnavailableException>(() =>
                new LocalFaceModelProvider(sessions).EnsureModelsAsync(TestContext.Current.CancellationToken));
            Assert.Equal([path], Directory.GetFiles(folder));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public async Task ProcessLibraryAsync_StoresDetectedFacesAndReportsCompletion()
    {
        var store = new FakeStore([CreateImage(1)]);
        var modelProvider = new FakeModelProvider();
        var detector = new FakeDetector([CreateFace()]);
        var embedder = new FakeEmbedder([[0.6f, 0.8f]]);
        var processor = new FaceLibraryProcessor(store, modelProvider, detector, embedder);
        FaceProcessingProgressEventArgs? completion = null;
        processor.Progress += (_, progress) =>
        {
            if (progress.IsComplete)
            {
                completion = progress;
            }
        };

        var result = await processor.ProcessLibraryAsync(TestContext.Current.CancellationToken);

        Assert.Equal(new FaceProcessingResult(1, 0, 1), result);
        Assert.True(modelProvider.WasCalled);
        Assert.True(detector.WasLoaded);
        Assert.True(embedder.WasLoaded);
        var saved = Assert.Single(store.Saved);
        Assert.Equal(FaceModelCatalog.PipelineVersion, saved.ScanVersion);
        var storedEmbedding = Assert.Single(saved.Faces).Embedding;
        Assert.NotNull(storedEmbedding);
        Assert.Equal([0.6f, 0.8f], storedEmbedding);
        Assert.NotNull(completion);
        Assert.Equal(1, completion.FacesFound);
    }

    [Fact]
    public async Task ProcessLibraryAsync_CancellationLeavesCurrentImagePending()
    {
        using var cancellation = new CancellationTokenSource();
        var store = new FakeStore([CreateImage(1), CreateImage(2)]);
        var processor = new FaceLibraryProcessor(
            store,
            new FakeModelProvider(),
            new CancelingDetector(cancellation),
            new FakeEmbedder([]));
        FaceProcessingProgressEventArgs? canceled = null;
        processor.Progress += (_, progress) =>
        {
            if (progress.IsCanceled)
            {
                canceled = progress;
            }
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => processor.ProcessLibraryAsync(cancellation.Token));

        Assert.Empty(store.Saved);
        Assert.NotNull(canceled);
        Assert.Equal(0, canceled.Processed);
    }

    [Fact]
    public async Task ProcessLibraryAsync_RejectedSaveIsReportedAsFailure()
    {
        var store = new FakeStore([CreateImage(1)]) { AcceptSave = false };
        var processor = new FaceLibraryProcessor(
            store,
            new FakeModelProvider(),
            new FakeDetector([CreateFace()]),
            new FakeEmbedder([[0.6f, 0.8f]]));
        FaceProcessingProgressEventArgs? progress = null;
        processor.Progress += (_, update) =>
        {
            if (update.Error is not null)
            {
                progress = update;
            }
        };

        var result = await processor.ProcessLibraryAsync(TestContext.Current.CancellationToken);

        Assert.Equal(new FaceProcessingResult(1, 1, 0), result);
        Assert.NotNull(progress);
        Assert.Equal(1, progress.Failed);
        Assert.Contains("will be retried", progress.Error);
    }

    [Fact]
    public async Task ProcessLibraryAsync_EmbedsMetadataManagedFaceWhenDetectorMissesIt()
    {
        var image = CreateImage(1);
        var importedFace = new FaceRegion
        {
            Id = 10,
            ImageId = image.Id,
            X = 0.2,
            Y = 0.3,
            Width = 0.25,
            Height = 0.35,
            PersonId = 7,
            PersonName = "Alex",
            IsMetadataManaged = true
        };
        var store = new FakeStore([image]);
        store.ExistingFaces[image.Id] = [importedFace];
        var processor = new FaceLibraryProcessor(
            store,
            new FakeModelProvider(),
            new FakeDetector([]),
            new FakeEmbedder([[0.6f, 0.8f]]));

        var result = await processor.ProcessLibraryAsync(
            TestContext.Current.CancellationToken);

        Assert.Equal(new FaceProcessingResult(1, 0, 1), result);
        var saved = Assert.Single(Assert.Single(store.Saved).Faces);
        Assert.Equal("Alex", saved.PersonName);
        Assert.Equal(7, saved.PersonId);
        Assert.True(saved.IsMetadataManaged);
        Assert.Equal(importedFace.X, saved.X);
        Assert.NotNull(saved.Embedding);
        Assert.Equal([0.6f, 0.8f], saved.Embedding);
    }

    private static ImageEntry CreateImage(long id) => new()
    {
        Id = id,
        FilePath = $@"C:\Photos\portrait-{id}.jpg",
        FileName = $"portrait-{id}.jpg",
        DateModified = DateTime.UtcNow,
        DateIndexed = DateTime.UtcNow
    };

    private static DetectedFace CreateFace() => new()
    {
        X = 0.1f,
        Y = 0.2f,
        Width = 0.3f,
        Height = 0.4f,
        Confidence = 0.9f,
        Landmarks =
        [
            new(0.2f, 0.3f),
            new(0.3f, 0.3f),
            new(0.25f, 0.4f),
            new(0.21f, 0.5f),
            new(0.29f, 0.5f)
        ]
    };

    private sealed class FakeStore(List<ImageEntry> pending) : IFaceScanStore
    {
        public List<(long ImageId, IReadOnlyCollection<FaceRegion> Faces, string ScanVersion)> Saved { get; } = [];
        public Dictionary<long, List<FaceRegion>> ExistingFaces { get; } = [];
        public bool AcceptSave { get; init; } = true;

        public Task<List<ImageEntry>> GetImagesNeedingFaceScanAsync(
            string scanVersion,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(pending);

        public Task<List<FaceRegion>> GetFacesForImageAsync(long imageId) =>
            Task.FromResult(
                ExistingFaces.GetValueOrDefault(imageId) ?? []);

        public Task<bool> TryReplaceFaceRegionsAsync(
            long imageId,
            long expectedFileSize,
            DateTime expectedDateModified,
            IReadOnlyCollection<FaceRegion> faces,
            string scanVersion,
            CancellationToken cancellationToken = default,
            string? expectedSourceIdentity = null)
        {
            Saved.Add((imageId, faces, scanVersion));
            return Task.FromResult(AcceptSave);
        }
    }

    private sealed class FakeModelProvider : IFaceModelProvider
    {
        public Task<bool> AreModelsReadyAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public bool WasCalled { get; private set; }

        public Task EnsureModelsAsync(CancellationToken cancellationToken = default)
        {
            WasCalled = true;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeDetector(IReadOnlyList<DetectedFace> faces) : IFaceDetector
    {
        public bool WasLoaded { get; private set; }

        public void LoadModel() => WasLoaded = true;

        public Task<IReadOnlyList<DetectedFace>> DetectFacesAsync(
            string imagePath,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(faces);
    }

    private sealed class CancelingDetector(CancellationTokenSource cancellation) : IFaceDetector
    {
        public void LoadModel()
        {
        }

        public Task<IReadOnlyList<DetectedFace>> DetectFacesAsync(
            string imagePath,
            CancellationToken cancellationToken = default)
        {
            cancellation.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlyList<DetectedFace>>([]);
        }
    }

    private sealed class FakeEmbedder(IReadOnlyList<float[]> embeddings) : IFaceEmbedder
    {
        public bool WasLoaded { get; private set; }

        public void LoadModel() => WasLoaded = true;

        public Task<IReadOnlyList<float[]>> GenerateEmbeddingsAsync(
            string imagePath,
            IReadOnlyList<DetectedFace> faces,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(embeddings);
    }
}
