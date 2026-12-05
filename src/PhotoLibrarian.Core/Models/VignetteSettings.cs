// Copyright (c) Duncan Lawler. All Rights Reserved.
using System.Text.Json.Serialization;

namespace PhotoLibrarian.Core.Models;

public sealed record VignetteSettings
{
    public double Amount { get; init; }
    public double Feather { get; init; } = 0.5;
    public double Roundness { get; init; }
    public double HighlightPriority { get; init; } = 0.5;

    [JsonIgnore]
    public bool IsDefault => this == Default;

    private static readonly VignetteSettings Default = new();

    public void Validate()
    {
        if (!double.IsFinite(Amount) || Amount is < -1 or > 1 ||
            !IsUnit(Feather) || !IsUnit(Roundness) || !IsUnit(HighlightPriority))
            throw new InvalidDataException("Vignette amount must be in [-1, 1], and its other values must be in [0, 1].");
    }

    private static bool IsUnit(double value) => double.IsFinite(value) && value is >= 0 and <= 1;
}
