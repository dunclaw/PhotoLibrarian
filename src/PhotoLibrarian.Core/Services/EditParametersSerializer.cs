// Copyright (c) Duncan Lawler. All Rights Reserved.
using XmpCore;
using PhotoLibrarian.Core.Models;
using System.Text.Json;

namespace PhotoLibrarian.Core.Services;

/// <summary>
/// Serializes/deserializes EditParameters to/from XMP metadata,
/// enabling portable, non-destructive edit storage inside images.
/// </summary>
public static class EditParametersSerializer
{
    private const string Ns = EditParameters.XmpNamespace;
    private const string Pre = EditParameters.XmpPrefix;
    private static readonly string[] EditProperties =
    [
        "Brightness", "Contrast", "Exposure", "RawExposureEv", "RawWhitePoint",
        "RawToneMapping", "RawDevelopment", "Highlights", "Shadows", "Saturation",
        "Temperature", "Tint", "Effect", "Clarity", "Sharpness", "NoiseReduction",
        "SharpeningMode", "UnsharpMaskAmount", "UnsharpMaskRadius", "UnsharpMaskThreshold",
        "BlackPoint", "WhitePoint", "Midtones", "RotationAngle",
        "CropLeft", "CropTop", "CropWidth", "CropHeight", "SpotRetouchV1",
        "ToneCurveVersion", "ToneCurvesV1", "ColorAdjustmentsVersion", "ColorAdjustmentsV1",
        "MonochromeMixVersion", "MonochromeMixV1", "DehazeV1", "TextureV1",
        "VignetteVersion", "VignetteV1"
    ];
    private static readonly HashSet<string> SupportedEditProperties =
        new(EditProperties, StringComparer.Ordinal);

    public static bool HasEditProperties(IXmpMeta xmp, bool includeRawParameters = true) =>
        EditProperties.Any(property =>
            (includeRawParameters ||
             property is not ("RawExposureEv" or "RawWhitePoint" or "RawToneMapping" or "RawDevelopment")) &&
            xmp.DoesPropertyExist(Ns, $"{Pre}:{property}")) ||
        EnumerateEditPropertyNames(xmp).Any(property => !SupportedEditProperties.Contains(property));

    public static void WriteToXmp(IXmpMeta xmp, EditParameters p)
    {
        ValidateSourceDetail(p.Dehaze, p.Texture);
        if (p.Vignette is null) throw new InvalidDataException("Vignette settings are missing.");
        p.Vignette.Validate();
        XmpMetaFactory.SchemaRegistry.RegisterNamespace(Ns, Pre);
        if (p.Dehaze == 0) DeleteProp(xmp, "DehazeV1");
        else SetDouble(xmp, "DehazeV1", p.Dehaze);
        if (p.Texture == 0) DeleteProp(xmp, "TextureV1");
        else SetDouble(xmp, "TextureV1", p.Texture);

        SetDouble(xmp, "Brightness", p.Brightness);
        SetDouble(xmp, "Contrast", p.Contrast);
        SetDouble(xmp, "Exposure", p.Exposure);
        SetDouble(xmp, "RawExposureEv", p.RawExposureEv);
        SetDouble(xmp, "RawWhitePoint", p.RawWhitePoint);
        xmp.SetProperty(Ns, $"{Pre}:RawToneMapping", RawToneMappingService.RecipeVersion);
        xmp.SetProperty(Ns, $"{Pre}:RawDevelopment", RawDevelopmentService.RecipeVersion);
        SetDouble(xmp, "Highlights", p.Highlights);
        SetDouble(xmp, "Shadows", p.Shadows);
        SetDouble(xmp, "Saturation", p.Saturation);
        SetDouble(xmp, "Temperature", p.Temperature);
        SetDouble(xmp, "Tint", p.Tint);
        xmp.SetProperty(Ns, $"{Pre}:Effect", p.Effect.ToString());
        SetDouble(xmp, "Clarity", p.Clarity);
        SetDouble(xmp, "Sharpness", p.Sharpness);
        SetDouble(xmp, "NoiseReduction", p.NoiseReduction);
        xmp.SetProperty(Ns, $"{Pre}:SharpeningMode", p.SharpeningMode.ToString());
        SetDouble(xmp, "UnsharpMaskAmount", p.UnsharpMaskAmount);
        SetDouble(xmp, "UnsharpMaskRadius", p.UnsharpMaskRadius);
        SetDouble(xmp, "UnsharpMaskThreshold", p.UnsharpMaskThreshold);
        SetDouble(xmp, "BlackPoint", p.BlackPoint);
        SetDouble(xmp, "WhitePoint", p.WhitePoint);
        SetDouble(xmp, "Midtones", p.Midtones);
        p.ToneCurves.Validate();
        if (p.ToneCurves.IsDefault)
        {
            DeleteProp(xmp, "ToneCurveVersion");
            DeleteProp(xmp, "ToneCurvesV1");
        }
        else
        {
            xmp.SetProperty(Ns, $"{Pre}:ToneCurveVersion", "1");
            xmp.SetProperty(Ns, $"{Pre}:ToneCurvesV1", JsonSerializer.Serialize(p.ToneCurves));
        }
        p.ColorAdjustments.Validate();
        if (p.ColorAdjustments.IsDefault)
        {
            DeleteProp(xmp, "ColorAdjustmentsVersion");
            DeleteProp(xmp, "ColorAdjustmentsV1");
        }
        else
        {
            xmp.SetProperty(Ns, $"{Pre}:ColorAdjustmentsVersion", "1");
            xmp.SetProperty(Ns, $"{Pre}:ColorAdjustmentsV1", JsonSerializer.Serialize(p.ColorAdjustments));
        }
        p.MonochromeMix.Validate();
        if (p.MonochromeMix.IsDefault)
        {
            DeleteProp(xmp, "MonochromeMixVersion");
            DeleteProp(xmp, "MonochromeMixV1");
        }
        else
        {
            xmp.SetProperty(Ns, $"{Pre}:MonochromeMixVersion", "1");
            xmp.SetProperty(Ns, $"{Pre}:MonochromeMixV1", JsonSerializer.Serialize(p.MonochromeMix));
        }
        if (p.Vignette.IsDefault)
        {
            DeleteProp(xmp, "VignetteVersion");
            DeleteProp(xmp, "VignetteV1");
        }
        else
        {
            xmp.SetProperty(Ns, $"{Pre}:VignetteVersion", "1");
            xmp.SetProperty(Ns, $"{Pre}:VignetteV1", JsonSerializer.Serialize(p.Vignette));
        }
        SetDouble(xmp, "RotationAngle", p.RotationAngle);
        SpotRetouchProcessor.Validate(p.RetouchStrokes);
        if (p.RetouchStrokes.Count == 0) DeleteProp(xmp, "SpotRetouchV1");
        else xmp.SetProperty(Ns, $"{Pre}:SpotRetouchV1", JsonSerializer.Serialize(p.RetouchStrokes));

        if (p.Crop is not null)
        {
            SetDouble(xmp, "CropLeft", p.Crop.Left);
            SetDouble(xmp, "CropTop", p.Crop.Top);
            SetDouble(xmp, "CropWidth", p.Crop.Width);
            SetDouble(xmp, "CropHeight", p.Crop.Height);
        }
        else
        {
            DeleteProp(xmp, "CropLeft");
            DeleteProp(xmp, "CropTop");
            DeleteProp(xmp, "CropWidth");
            DeleteProp(xmp, "CropHeight");
        }
    }

    /// <summary>
    /// Removes every PhotoLibrarian edit property from the XMP packet. Used once the parameters
    /// have been baked into the pixels, so re-opening the image doesn't apply them a second time.
    /// Properties owned by other applications are left untouched.
    /// </summary>
    public static void ClearFromXmp(IXmpMeta xmp, bool includeRawParameters = true)
    {
        foreach (var prop in EditProperties)
        {
            if (!includeRawParameters &&
                prop is ("RawExposureEv" or "RawWhitePoint" or "RawToneMapping" or "RawDevelopment"))
                continue;
            DeleteProp(xmp, prop);
        }
    }

    public static EditParameters ReadFromXmp(IXmpMeta xmp, bool rejectUnsupportedProperties = false)
    {
        if (rejectUnsupportedProperties)
        {
            var unsupportedProperty = EnumerateEditPropertyNames(xmp)
                .FirstOrDefault(property => !SupportedEditProperties.Contains(property));
            if (unsupportedProperty is not null)
                throw new NotSupportedException($"Unsupported photo edit recipe property: {unsupportedProperty}");
        }

        var p = new EditParameters
        {
            Brightness = GetDouble(xmp, "Brightness"),
            Contrast = GetDouble(xmp, "Contrast"),
            Exposure = GetDouble(xmp, "Exposure"),
            RawExposureEv = GetRawDouble(xmp, "RawExposureEv", 0),
            RawWhitePoint = GetRawDouble(xmp, "RawWhitePoint", 4.0),
            Highlights = GetDouble(xmp, "Highlights"),
            Shadows = GetDouble(xmp, "Shadows"),
            Dehaze = GetDouble(xmp, "DehazeV1"),
            Texture = GetDouble(xmp, "TextureV1"),
            Saturation = GetDouble(xmp, "Saturation"),
            Temperature = GetDouble(xmp, "Temperature"),
            Tint = GetDouble(xmp, "Tint"),
            Effect = GetEffect(xmp),
            Clarity = GetDouble(xmp, "Clarity"),
            Sharpness = GetDouble(xmp, "Sharpness"),
            NoiseReduction = GetDouble(xmp, "NoiseReduction"),
            SharpeningMode = GetSharpeningMode(xmp),
            UnsharpMaskAmount = GetDouble(xmp, "UnsharpMaskAmount"),
            UnsharpMaskRadius = GetDouble(xmp, "UnsharpMaskRadius", 1.0),
            UnsharpMaskThreshold = GetDouble(xmp, "UnsharpMaskThreshold", 0.02),
            BlackPoint = GetDouble(xmp, "BlackPoint"),
            WhitePoint = GetDouble(xmp, "WhitePoint", 1.0),
            Midtones = GetDouble(xmp, "Midtones", 0.5),
            ColorAdjustments = ReadColorAdjustments(xmp),
            MonochromeMix = ReadMonochromeMix(xmp),
            Vignette = ReadVignette(xmp),
            RotationAngle = GetDouble(xmp, "RotationAngle")
        };

        ValidateSourceDetail(p.Dehaze, p.Texture);
        var cropLeft = GetDoubleOrNull(xmp, "CropLeft");
        if (cropLeft.HasValue)
        {
            p.Crop = new CropRect
            {
                Left = cropLeft.Value,
                Top = GetDouble(xmp, "CropTop"),
                Width = GetDouble(xmp, "CropWidth", 1.0),
                Height = GetDouble(xmp, "CropHeight", 1.0)
            };
        }

        if (xmp.DoesPropertyExist(Ns, $"{Pre}:ToneCurveVersion") &&
            xmp.GetPropertyString(Ns, $"{Pre}:ToneCurveVersion") != "1")
            throw new NotSupportedException("The tone curve recipe uses an unsupported version.");
        if (xmp.DoesPropertyExist(Ns, $"{Pre}:ToneCurveVersion") &&
            !xmp.DoesPropertyExist(Ns, $"{Pre}:ToneCurvesV1"))
            throw new InvalidDataException("Tone curve recipe is missing.");
        if (xmp.DoesPropertyExist(Ns, $"{Pre}:ToneCurvesV1"))
        {
            var json = xmp.GetPropertyString(Ns, $"{Pre}:ToneCurvesV1");
            if (string.IsNullOrWhiteSpace(json))
                throw new InvalidDataException("Tone curve recipe is empty.");
            try
            {
                p.ToneCurves = JsonSerializer.Deserialize<ToneCurves>(json,
                    new JsonSerializerOptions { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow })
                    ?? throw new InvalidDataException("Tone curve recipe is null.");
            }
            catch (JsonException ex) { throw new InvalidDataException("Invalid tone curve recipe.", ex); }
            p.ToneCurves.Validate();
        }

        if (xmp.DoesPropertyExist(Ns, $"{Pre}:SpotRetouchV1"))
        {
            var json = xmp.GetPropertyString(Ns, $"{Pre}:SpotRetouchV1");
            if (string.IsNullOrWhiteSpace(json))
                throw new InvalidDataException("Retouch recipe is empty.");
            try
            {
                p.RetouchStrokes = JsonSerializer.Deserialize<List<RetouchStroke>>(json)
                    ?? throw new InvalidDataException("Retouch recipe is null.");
            }
            catch (JsonException ex) { throw new InvalidDataException("Invalid retouch recipe.", ex); }
            SpotRetouchProcessor.Validate(p.RetouchStrokes);
        }
        return p;
    }

    private static IEnumerable<string> EnumerateEditPropertyNames(IXmpMeta xmp)
    {
        foreach (var property in xmp.Properties)
        {
            if (!string.Equals(property.Namespace, Ns, StringComparison.Ordinal) ||
                string.IsNullOrEmpty(property.Path))
                continue;

            var path = property.Path;
            var prefixSeparator = path.IndexOf(':');
            if (prefixSeparator >= 0)
                path = path[(prefixSeparator + 1)..];
            var nestedPath = path.IndexOfAny(['/', '[']);
            if (nestedPath >= 0)
                path = path[..nestedPath];
            if (path.Length > 0)
                yield return path;
        }
    }

    private static ColorAdjustments ReadColorAdjustments(IXmpMeta xmp)
    {
        var hasVersion = xmp.DoesPropertyExist(Ns, $"{Pre}:ColorAdjustmentsVersion");
        var hasRecipe = xmp.DoesPropertyExist(Ns, $"{Pre}:ColorAdjustmentsV1");
        if (hasVersion && xmp.GetPropertyString(Ns, $"{Pre}:ColorAdjustmentsVersion") != "1")
            throw new NotSupportedException("The color adjustment recipe uses an unsupported version.");
        if (hasVersion != hasRecipe)
            throw new InvalidDataException("Color adjustment recipe version and data must be present together.");
        if (!hasRecipe) return new();

        var json = xmp.GetPropertyString(Ns, $"{Pre}:ColorAdjustmentsV1");
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidDataException("Color adjustment recipe is empty.");
        try
        {
            var adjustments = JsonSerializer.Deserialize<ColorAdjustments>(json,
                new JsonSerializerOptions
                {
                    UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
                }) ?? throw new InvalidDataException("Color adjustment recipe is null.");
            adjustments.Validate();
            return adjustments;
        }
        catch (JsonException ex) { throw new InvalidDataException("Invalid color adjustment recipe.", ex); }
    }

    private static MonochromeMix ReadMonochromeMix(IXmpMeta xmp)
    {
        var hasVersion = xmp.DoesPropertyExist(Ns, $"{Pre}:MonochromeMixVersion");
        var hasRecipe = xmp.DoesPropertyExist(Ns, $"{Pre}:MonochromeMixV1");
        if (hasVersion && xmp.GetPropertyString(Ns, $"{Pre}:MonochromeMixVersion") != "1")
            throw new NotSupportedException("The monochrome mix recipe uses an unsupported version.");
        if (hasVersion != hasRecipe)
            throw new InvalidDataException("Monochrome mix recipe version and data must be present together.");
        if (!hasRecipe) return new();

        var json = xmp.GetPropertyString(Ns, $"{Pre}:MonochromeMixV1");
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidDataException("Monochrome mix recipe is empty.");
        try
        {
            var mix = JsonSerializer.Deserialize<MonochromeMix>(json,
                new JsonSerializerOptions
                {
                    UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
                }) ?? throw new InvalidDataException("Monochrome mix recipe is null.");
            mix.Validate();
            return mix;
        }
        catch (JsonException ex) { throw new InvalidDataException("Invalid monochrome mix recipe.", ex); }
    }

    private static VignetteSettings ReadVignette(IXmpMeta xmp)
    {
        var hasVersion = xmp.DoesPropertyExist(Ns, $"{Pre}:VignetteVersion");
        var hasRecipe = xmp.DoesPropertyExist(Ns, $"{Pre}:VignetteV1");
        if (hasVersion && xmp.GetPropertyString(Ns, $"{Pre}:VignetteVersion") != "1")
            throw new NotSupportedException("The vignette recipe uses an unsupported version.");
        if (hasVersion != hasRecipe)
            throw new InvalidDataException("Vignette recipe version and data must be present together.");
        if (!hasRecipe) return new();

        try
        {
            var settings = JsonSerializer.Deserialize<VignetteSettings>(
                xmp.GetPropertyString(Ns, $"{Pre}:VignetteV1"),
                new JsonSerializerOptions
                {
                    UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
                }) ?? throw new InvalidDataException("Vignette recipe is null.");
            settings.Validate();
            return settings;
        }
        catch (JsonException ex) { throw new InvalidDataException("Invalid vignette recipe.", ex); }
    }

    private static PhotoEffect GetEffect(IXmpMeta xmp)
    {
        if (!xmp.DoesPropertyExist(Ns, $"{Pre}:Effect")) return PhotoEffect.None;
        var value = xmp.GetPropertyString(Ns, $"{Pre}:Effect");
        if (Enum.TryParse<PhotoEffect>(value, out var effect) && Enum.IsDefined(effect))
            return effect;
        throw new NotSupportedException($"Unsupported photo effect recipe: {value}");
    }

    private static double GetRawDouble(IXmpMeta xmp, string prop, double defaultValue) =>
        xmp.DoesPropertyExist(Ns, $"{Pre}:{prop}")
            ? xmp.GetPropertyDouble(Ns, $"{Pre}:{prop}")
            : defaultValue;

    private static void SetDouble(IXmpMeta xmp, string prop, double value)
    {
        xmp.SetPropertyDouble(Ns, $"{Pre}:{prop}", value);
    }

    internal static void ValidateSourceDetail(double dehaze, double texture)
    {
        if (!EditParameters.IsValidSourceDetailAmount(dehaze) || !EditParameters.IsValidSourceDetailAmount(texture))
            throw new InvalidDataException("Dehaze and Texture must be finite values between -1 and 1.");
    }

    private static double GetDouble(IXmpMeta xmp, string prop, double defaultValue = 0.0)
    {
        return xmp.DoesPropertyExist(Ns, $"{Pre}:{prop}")
            ? xmp.GetPropertyDouble(Ns, $"{Pre}:{prop}")
            : defaultValue;
    }

    private static double? GetDoubleOrNull(IXmpMeta xmp, string prop)
    {
        return xmp.DoesPropertyExist(Ns, $"{Pre}:{prop}")
            ? xmp.GetPropertyDouble(Ns, $"{Pre}:{prop}")
            : null;
    }

    private static SharpeningMode GetSharpeningMode(IXmpMeta xmp)
    {
        if (!xmp.DoesPropertyExist(Ns, $"{Pre}:SharpeningMode")) return SharpeningMode.Legacy;
        try
        {
            var value = xmp.GetPropertyString(Ns, $"{Pre}:SharpeningMode");
            return Enum.TryParse<SharpeningMode>(value, out var mode) && Enum.IsDefined(mode)
                ? mode
                : SharpeningMode.Legacy;
        }
        catch
        {
            return SharpeningMode.Legacy;
        }
    }

    private static void DeleteProp(IXmpMeta xmp, string prop)
    {
        try { xmp.DeleteProperty(Ns, $"{Pre}:{prop}"); }
        catch { /* Not found */ }
    }
}
