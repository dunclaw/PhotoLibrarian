// Copyright (c) Duncan Lawler. All Rights Reserved.
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using PhotoLibrarian.Core.Models;
using System.Numerics;
using Windows.Foundation;

namespace PhotoLibrarian.Services;

internal static class ImageEditRenderPass
{
    internal static void DrawRawPreview(CanvasDrawingSession session, CanvasBitmap sdrSource, Matrix3x2 transform,
        bool showShadows = false, bool showHighlights = false)
    {
        DrawDiagnostic(session, sdrSource, transform, showShadows, showHighlights);
    }

    internal static void Draw(
        CanvasDrawingSession session,
        CanvasBitmap source,
        EditParameters parameters,
        Vector2 sourceSize,
        Matrix3x2 transform,
        bool showShadows = false, bool showHighlights = false) =>
        Draw(session, source, parameters, sourceSize, transform, showShadows, showHighlights, sampleVignette: false);

    internal static void Draw(
        CanvasDrawingSession session,
        CanvasBitmap source,
        EditParameters parameters,
        Vector2 sourceSize,
        Matrix3x2 transform,
        bool showShadows, bool showHighlights, bool sampleVignette)
    {
        var effect = EditEffectGraph.Build(source, sourceSize, parameters);
        try
        {
            if (parameters.Vignette.Amount == 0)
            {
                DrawDiagnostic(session, effect, transform, showShadows, showHighlights);
                return;
            }

            var (offset, width, height) = EditEffectGraph.ComputeOutputExtent(
                sourceSize.X, sourceSize.Y, parameters.RotationAngle);
            var outputSize = new Vector2(width, height);
            // A shader graph can sample a fractional rotation differently from the normal draw,
            // changing coverage at transparent edges. Give the shader the actual drawn output pixels.
            var pixelAligned = parameters.RotationAngle % 90 == 0 &&
                offset.X == MathF.Truncate(offset.X) && offset.Y == MathF.Truncate(offset.Y);
            using var drawnFrame = pixelAligned ? null : DrawVignetteInput(source, effect, offset, width, height);
            using var alignedFrame = pixelAligned && offset != Vector2.Zero
                ? new Transform2DEffect { Source = effect, TransformMatrix = Matrix3x2.CreateTranslation(offset) }
                : null;
            var settings = new PostCropEffectSettings
            {
                VignetteAmount = parameters.Vignette.Amount,
                Feather = parameters.Vignette.Feather,
                Roundness = parameters.Vignette.Roundness,
                HighlightPriority = parameters.Vignette.HighlightPriority
            };
            var shaderInput = (ICanvasImage?)drawnFrame ?? alignedFrame ?? effect;
            // Direct2D reports scene positions in pixels at the target DPI. The output frame is at 96 DPI.
            var scenePixelToOutput = new Vector2(96f / session.Dpi);
            if (!PostCropEffect.TryCreate(shaderInput, outputSize, settings, outputSize,
                Vector2.Zero, scenePixelToOutput, out var finished, out var error))
                throw new InvalidDataException(error);
            using var lease = finished as IDisposable;
            // Cancel the caller's frame placement in its matrix, not with another effect that would resample alpha.
            var presentation = Matrix3x2.CreateTranslation(-offset) * transform;
            if (sampleVignette)
            {
                session.Transform = presentation;
                session.DrawImage(finished!, Vector2.Zero, new Rect(0, 0, width, height),
                    1, CanvasImageInterpolation.NearestNeighbor);
            }
            else
                DrawDiagnostic(session, finished!, presentation, showShadows, showHighlights);
        }
        finally
        {
            if (!ReferenceEquals(effect, source)) (effect as IDisposable)?.Dispose();
        }
    }

    private static CanvasRenderTarget DrawVignetteInput(
        CanvasBitmap source, ICanvasImage effect, Vector2 offset, uint width, uint height)
    {
        var target = new CanvasRenderTarget(source, width, height, 96);
        try
        {
            using var drawing = target.CreateDrawingSession();
            drawing.Clear(Microsoft.UI.Colors.Transparent);
            drawing.Transform = Matrix3x2.CreateTranslation(offset);
            drawing.DrawImage(effect);
            return target;
        }
        catch
        {
            target.Dispose();
            throw;
        }
    }

    private static void DrawDiagnostic(CanvasDrawingSession session, ICanvasImage image, Matrix3x2 transform,
        bool shadows, bool highlights)
    {
        var diagnostic = EditorClippingEffect.Create(image, shadows, highlights);
        try
        {
            session.Transform = transform;
            session.DrawImage(diagnostic);
        }
        finally
        {
            if (!ReferenceEquals(diagnostic, image)) (diagnostic as IDisposable)?.Dispose();
        }
    }
}
