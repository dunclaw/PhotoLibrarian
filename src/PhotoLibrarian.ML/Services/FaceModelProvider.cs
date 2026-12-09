// Copyright (c) Duncan Lawler. All Rights Reserved.
namespace PhotoLibrarian.ML.Services;

public interface IFaceModelProvider
{
    Task EnsureModelsAsync(CancellationToken cancellationToken = default);
    Task<bool> AreModelsReadyAsync(CancellationToken cancellationToken = default);
}

public sealed class FaceModelProvider
{
    private static readonly HttpClient SharedClient = new();
    private readonly LocalFaceModelProvider _local;
    private readonly HttpClient _client;

    public FaceModelProvider(LocalFaceModelProvider local)
        : this(local, SharedClient)
    {
    }

    internal FaceModelProvider(LocalFaceModelProvider local, HttpClient client)
    {
        _local = local;
        _client = client;
    }

    public Task<IReadOnlyList<FaceModelDefinition>> GetMissingModelsAsync(CancellationToken token = default) =>
        _local.GetMissingModelsAsync(token);

    // Only the models included in the consent prompt may be downloaded. If another
    // model goes missing in the meantime, the caller must get fresh consent.
    public async Task<bool> DownloadAsync(
        IReadOnlyList<FaceModelDefinition> approvedModels,
        IProgress<int>? progress,
        CancellationToken token)
    {
        var completed = 0;
        foreach (var model in approvedModels)
        {
            token.ThrowIfCancellationRequested();
            if (!await _local.IsVerifiedAsync(model, token))
            {
                using var response = await _client.GetAsync(
                    model.DownloadUri, HttpCompletionOption.ResponseHeadersRead, token);
                response.EnsureSuccessStatusCode();
                await using var source = await response.Content.ReadAsStreamAsync(token);
                if (!await InstallAsync(model, source, token))
                    return false;
            }

            progress?.Report(++completed);
        }

        return true;
    }

    public async Task<bool> ImportAsync(
        string sourceDirectory, IProgress<int>? progress, CancellationToken token)
    {
        var missing = await _local.GetMissingModelsAsync(token);
        foreach (var model in missing)
        {
            if (!await LocalFaceModelProvider.HasExpectedHashAsync(
                Path.Combine(sourceDirectory, model.FileName), model, token))
                return false;
        }

        var completed = 0;
        foreach (var model in missing)
        {
            token.ThrowIfCancellationRequested();
            await using var source = File.OpenRead(Path.Combine(sourceDirectory, model.FileName));
            if (!await InstallAsync(model, source, token))
                return false;
            progress?.Report(++completed);
        }

        return true;
    }

    private async Task<bool> InstallAsync(
        FaceModelDefinition model,
        Stream source,
        CancellationToken token)
    {
        var destinationPath = Path.Combine(_local.ModelDirectory, model.FileName);
        Directory.CreateDirectory(_local.ModelDirectory);
        var temporaryPath = $"{destinationPath}.{Guid.NewGuid():N}.download";
        try
        {
            await using (var destination = new FileStream(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await source.CopyToAsync(destination, token);
            }

            if (!await LocalFaceModelProvider.HasExpectedHashAsync(temporaryPath, model, token))
                return false;

            if (!await _local.IsVerifiedAsync(model, token))
            {
                token.ThrowIfCancellationRequested();
                File.Move(temporaryPath, destinationPath, true);
            }
            return true;
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }
}
