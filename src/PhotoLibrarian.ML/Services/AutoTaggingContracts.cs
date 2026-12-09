// Copyright (c) Duncan Lawler. All Rights Reserved.
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace PhotoLibrarian.ML.Services;

public enum AutoTagQualityStatus
{
    Untested,
    Approved,
    Rejected
}

public enum AutoTagAssetAvailability
{
    Ready,
    Missing,
    Invalid
}

public sealed record AutoTaggingSettings(
    bool IsEnabled = false,
    string ProfileId = AutoTagModelCatalog.RamPlusProfileId,
    int MaximumTags = 8,
    float ConfidenceThreshold = 0.40f,
    string? ModelDirectory = null,
    Dictionary<string, AutoTagQualityStatus>? ProfileQualityStatuses = null)
{
    public string GetScanVersion()
    {
        var definition = AutoTagModelCatalog.ForId(ProfileId);
        if (MaximumTags == definition.DefaultMaximumTags &&
            ConfidenceThreshold == definition.DefaultConfidenceThreshold &&
            string.IsNullOrWhiteSpace(ModelDirectory))
            return definition.PipelineVersion;

        var directory = string.IsNullOrWhiteSpace(ModelDirectory)
            ? ""
            : Path.GetFullPath(ModelDirectory).ToUpperInvariant();
        var input = string.Create(CultureInfo.InvariantCulture,
            $"{MaximumTags}|{ConfidenceThreshold:R}|{directory}");
        return definition.PipelineVersion + "|settings:" +
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
    }

    public AutoTagQualityStatus GetQualityStatus(string profileId)
    {
        if (!AutoTagModelCatalog.TryGet(profileId, out var definition))
        {
            return AutoTagQualityStatus.Untested;
        }

        return ProfileQualityStatuses?.GetValueOrDefault(
            definition.ApprovalKey) ?? AutoTagQualityStatus.Untested;
    }

    public bool IsProfileApproved =>
        GetQualityStatus(ProfileId) == AutoTagQualityStatus.Approved;

    [JsonIgnore]
    public bool CanTryOnSelection =>
        GetQualityStatus(ProfileId) != AutoTagQualityStatus.Rejected &&
        AutoTagModelCatalog.TryGet(ProfileId, out var definition) &&
        definition.CanBeApproved;

    public bool CanRun =>
        IsEnabled &&
        IsProfileApproved &&
        AutoTagModelCatalog.TryGet(ProfileId, out var definition) &&
        definition.CanBeApproved;
}

public interface IAutoTagger
{
    void LoadModel(string profileId, string? modelDirectory);

    Task<IReadOnlyList<TagPrediction>> PredictTagsAsync(
        string imagePath,
        string profileId,
        string? modelDirectory,
        int maximumTags,
        float confidenceThreshold,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Predicts tags from an already-decoded source image so a photo that also
    /// needs face work is not decoded a second time.
    /// </summary>
    Task<IReadOnlyList<TagPrediction>> PredictTagsAsync(
        DecodedImage image,
        string profileId,
        string? modelDirectory,
        int maximumTags,
        float confidenceThreshold,
        CancellationToken cancellationToken = default) =>
        PredictTagsAsync(
            image.FilePath,
            profileId,
            modelDirectory,
            maximumTags,
            confidenceThreshold,
            cancellationToken);
}

public interface IAutoTagModelProvider
{
    Task<AutoTagAssetAvailability> VerifyProfileAssetsAsync(
        string profileId,
        string? modelDirectory,
        CancellationToken cancellationToken = default);

    string GetAssetPath(
        string profileId,
        AutoTagAssetDefinition asset,
        string? modelDirectory);
}

public interface IBackgroundActivityGate
{
    Task WaitForIdleAsync(CancellationToken cancellationToken = default);
}
