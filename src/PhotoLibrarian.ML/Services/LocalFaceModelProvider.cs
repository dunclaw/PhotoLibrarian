// Copyright (c) Duncan Lawler. All Rights Reserved.
namespace PhotoLibrarian.ML.Services;

/// <summary>Scanning, including Photo Fuse, can only use verified local assets.</summary>
public sealed class LocalFaceModelProvider : IFaceModelProvider
{
    private readonly IReadOnlyList<FaceModelDefinition> _models;
    internal string ModelDirectory { get; }

    public LocalFaceModelProvider(OnnxSessionManager sessions)
        : this(sessions.ModelDirectory, FaceModelCatalog.All)
    {
    }

    internal LocalFaceModelProvider(string modelDirectory, IReadOnlyList<FaceModelDefinition> models)
    {
        ModelDirectory = modelDirectory;
        _models = models;
    }

    public async Task EnsureModelsAsync(CancellationToken cancellationToken = default)
    {
        if (!await AreModelsReadyAsync(cancellationToken))
        {
            throw new FaceModelsUnavailableException("Local face scanning is not available yet. " +
                "Set up automatic suggestions in People, or add missed faces with Add people tags. " +
                "Photo Fuse does not download models.");
        }
    }

    public async Task<bool> AreModelsReadyAsync(CancellationToken cancellationToken = default) =>
        (await GetMissingModelsAsync(cancellationToken)).Count == 0;

    internal async Task<IReadOnlyList<FaceModelDefinition>> GetMissingModelsAsync(CancellationToken token)
    {
        var missing = new List<FaceModelDefinition>();
        foreach (var model in _models)
        {
            if (!await IsVerifiedAsync(model, token))
                missing.Add(model);
        }
        return missing;
    }

    internal Task<bool> IsVerifiedAsync(FaceModelDefinition model, CancellationToken token) =>
        HasExpectedHashAsync(Path.Combine(ModelDirectory, model.FileName), model, token);

    internal static async Task<bool> HasExpectedHashAsync(
        string path, FaceModelDefinition model, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!File.Exists(path))
            return false;

        await using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await System.Security.Cryptography.SHA256.HashDataAsync(stream, token);
        return Convert.ToHexString(hash).Equals(model.Sha256, StringComparison.OrdinalIgnoreCase);
    }
}

public sealed class FaceModelsUnavailableException(string message) : InvalidOperationException(message);
