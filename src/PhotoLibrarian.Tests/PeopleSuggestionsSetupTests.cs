// Copyright (c) Duncan Lawler. All Rights Reserved.
using PhotoLibrarian.ML.Services;
using PhotoLibrarian.ViewModels;
using System.Net;
using System.Security.Cryptography;
using Xunit;

namespace PhotoLibrarian.Tests;

public sealed class PeopleSuggestionsSetupTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("people-setup-").FullName;
    private static readonly byte[] Detector = [1, 2, 3];
    private static readonly byte[] Matcher = [4, 5, 6];
    private static readonly FaceModelDefinition[] Catalog =
        [CreateModel("detector.onnx", Detector), CreateModel("matcher.onnx", Matcher)];
    private string SettingsPath => Path.Combine(_root, "people.json");
    private string ModelsPath => Path.Combine(_root, "models");

    [Fact]
    public async Task CheckAndCancelNeverEnableScanningAndRetryDownloadsOnlyWhatIsMissing()
    {
        var token = TestContext.Current.CancellationToken;
        var secondRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pause = true;
        using var handler = new FakeDownloadHost(async (uri, cancellation) =>
        {
            if (uri == Catalog[0].DownloadUri)
                return Ok(Detector);
            if (pause)
            {
                secondRequested.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellation);
            }
            return Ok(Matcher);
        });
        using var http = new HttpClient(handler);
        var local = new LocalFaceModelProvider(ModelsPath, Catalog);
        var provider = new FaceModelProvider(local, http);
        var setup = new PeopleSuggestionsViewModel(provider, SettingsPath);
        var scanChanges = 0;
        setup.ScanPreferenceChanged += () => scanChanges++;

        await setup.CheckModelsAsync();
        Assert.Equal(PeopleModelState.Missing, setup.ModelState);
        Assert.False(setup.CanScan);
        Assert.Empty(handler.Requests);
        Assert.False(File.Exists(SettingsPath));

        var downloading = setup.DownloadAsync(setup.MissingModels);
        Assert.Same(secondRequested.Task, await Task.WhenAny(secondRequested.Task, downloading).WaitAsync(token));
        setup.CancelTransfer();
        await downloading;
        Assert.Equal(PeopleModelState.Canceled, setup.ModelState);
        Assert.Equal(Catalog[1], Assert.Single(setup.MissingModels));
        Assert.Equal(Catalog.Select(model => model.DownloadUri), handler.Requests);
        Assert.DoesNotContain(Directory.EnumerateFiles(ModelsPath), file => file.EndsWith(".download"));
        Assert.False(setup.CanScan);

        pause = false;
        await setup.DownloadAsync(setup.MissingModels);
        Assert.Equal([Catalog[0].DownloadUri, Catalog[1].DownloadUri, Catalog[1].DownloadUri], handler.Requests);
        Assert.True(await local.AreModelsReadyAsync(token));
        Assert.Equal(PeopleModelState.Ready, setup.ModelState);
        Assert.Equal(0, scanChanges);
        Assert.False(setup.CanScan);

        setup.SetEnabled(true);
        Assert.True(new PeopleSuggestionsViewModel(provider, SettingsPath).CanScan);
        setup.SetEnabled(false);
        var reopened = new PeopleSuggestionsViewModel(provider, SettingsPath);
        await reopened.CheckModelsAsync();
        Assert.Equal(PeopleModelState.Ready, reopened.ModelState);
        Assert.False(reopened.CanScan);
        Assert.Equal(2, scanChanges);

        File.WriteAllText(SettingsPath, "corrupt");
        Assert.False(new PeopleSuggestionsViewModel(provider, SettingsPath).CanScan);
    }

    [Fact]
    public async Task OfflineAndBadChecksumAreDistinctAndVerifiedLocalImportNeedsNoNetwork()
    {
        var token = TestContext.Current.CancellationToken;
        var online = false;
        using var handler = new FakeDownloadHost((_, _) => online
            ? Task.FromResult(Ok([0]))
            : Task.FromException<HttpResponseMessage>(new HttpRequestException("Offline")));
        using var http = new HttpClient(handler);
        var local = new LocalFaceModelProvider(ModelsPath, Catalog);
        var setup = new PeopleSuggestionsViewModel(new FaceModelProvider(local, http), SettingsPath);
        Directory.CreateDirectory(ModelsPath);
        File.WriteAllBytes(Path.Combine(ModelsPath, Catalog[0].FileName), Detector);
        await setup.CheckModelsAsync();
        await setup.DownloadAsync(setup.MissingModels);
        Assert.Equal(PeopleModelState.CannotConnect, setup.ModelState);

        online = true;
        await setup.DownloadAsync(setup.MissingModels);
        Assert.Equal(PeopleModelState.InvalidDownload, setup.ModelState);
        Assert.Equal(Catalog[1], Assert.Single(setup.MissingModels));
        Assert.False(File.Exists(Path.Combine(ModelsPath, Catalog[1].FileName)));

        var importDirectory = Directory.CreateDirectory(Path.Combine(_root, "offline")).FullName;
        File.WriteAllBytes(Path.Combine(importDirectory, Catalog[1].FileName), Matcher);
        await setup.ImportAsync(importDirectory);
        Assert.True(await local.AreModelsReadyAsync(token));
        Assert.False(setup.CanScan);
        setup.SetEnabled(true);
        File.Delete(Path.Combine(ModelsPath, Catalog[1].FileName));
        await setup.CheckModelsAsync();
        Assert.False(setup.CanScan);

        await setup.ImportAsync(importDirectory);
        Assert.Equal(PeopleScanState.ModelsUnavailable, setup.ScanState);
        Assert.False(setup.CanScan);
        setup.RetryScan();
        Assert.True(setup.CanScan);
        Assert.Equal([Catalog[1].DownloadUri, Catalog[1].DownloadUri], handler.Requests);
    }

    private static HttpResponseMessage Ok(byte[] bytes) =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

    private static FaceModelDefinition CreateModel(string fileName, byte[] bytes) =>
        new(fileName, new Uri($"https://models.test/{fileName}"), Convert.ToHexString(SHA256.HashData(bytes)))
        { SizeBytes = bytes.Length };

    private sealed class FakeDownloadHost(
        Func<Uri, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        internal List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = Assert.IsType<Uri>(request.RequestUri);
            Requests.Add(uri);
            return send(uri, cancellationToken);
        }
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
