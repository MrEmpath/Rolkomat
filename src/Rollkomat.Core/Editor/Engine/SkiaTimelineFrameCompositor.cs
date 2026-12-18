using Rollkomat.Core.Configuration;
using Rollkomat.Core.Domain;
using Rollkomat.Core.Domain.Assembly;
using Rollkomat.Core.Domain.Editor;
using SkiaSharp;

namespace Rollkomat.Core.Editor.Engine;

/// <summary>
/// Pure <c>Rollkomat.Core</c> multi-layer frame compositor powered by <c>SkiaSharp</c> (zero WPF dependencies).
/// Composites all visible Video/Still tracks (<c>V1..Vn</c>) and Text/Title tracks (<c>T1..Tn</c>)
/// using VEGAS Pro Z-Order (top track covers lower track; all <c>T*</c> above <c>V*</c>),
/// live 4x5 color matrices, 2D transforms, PNG alpha, proportional caption outlining,
/// and all 11 Stage 3C live transition types (beat-preserving cuts, physical overlaps, and standalone edges).
/// </summary>
public sealed class SkiaTimelineFrameCompositor
{
    /// <summary>
    /// Computes even preview canvas dimensions preserving project orientation (9:16 portrait vs. 16:9 landscape)
    /// scaled to <see cref="EditorPreviewQuality"/>.
    /// </summary>
    public static (int Width, int Height) ComputePreviewCanvasSize(
        ReelOrientation orientation,
        EditorPreviewQuality previewQuality)
    {
        int shortEdge = previewQuality switch
        {
            EditorPreviewQuality.Draft360p => 360,
            EditorPreviewQuality.Half540p => 540,
            EditorPreviewQuality.Hd720p => 720,
            EditorPreviewQuality.Full1080p => 1080,
            _ => 540
        };

        int longEdge = (int)Math.Round(shortEdge * (16.0 / 9.0));
        longEdge = Math.Max(2, longEdge & ~1);
        shortEdge = Math.Max(2, shortEdge & ~1);

        return orientation == ReelOrientation.Landscape16x9
            ? (longEdge, shortEdge)
            : (shortEdge, longEdge);
    }

    /// <summary>
    /// Composites a complete BGRA8888 preview frame at <paramref name="timelineSeconds"/>.
    /// </summary>
    public ComposedPreviewFrame CompositeFrame(
        EditorTimelineDocument document,
        VideoEditorSettings settings,
        VideoDecoderPool decoderPool,
        double timelineSeconds,
        bool highQualityScale,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(decoderPool);

        (int canvasW, int canvasH) = ComputePreviewCanvasSize(document.Orientation, settings.PreviewQuality);
        var imageInfo = new SKImageInfo(canvasW, canvasH, SKColorType.Bgra8888, SKAlphaType.Premul);
        double projectFps = ReelFormatCatalog.ToFramesPerSecond(document.FrameRate);

        string activeDecoder = "Idle";
        string skiaLabel = settings.SkiaBackendMode == EditorSkiaBackendMode.GpuHardware
            ? "Skia SIMD (Auto-Safe)"
            : "Skia CPU Raster";
        bool usedProxy = false;
        string? offlineClipName = null;
        bool hasVisibleContent = false;

        using SKSurface surface = SKSurface.Create(imageInfo)
            ?? throw new InvalidOperationException("Failed to allocate SkiaSharp offscreen surface.");

        SKCanvas canvas = surface.Canvas;
        canvas.Clear(SKColors.Black);

        var sampling = highQualityScale
            ? new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear)
            : new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None);

        // 1. Paint visible Video/Still tracks bottom-to-top (highest OrderIndex first; top track V1 painted last on top).
        List<EditorTrack> activeVideoTracks = GetVisibleTracksBottomToTop(document, EditorTrackKind.Video);
        foreach (EditorTrack track in activeVideoTracks)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            List<EditorClip> trackClips = document.Clips
                .Where(c => c.Kind is EditorClipKind.Video or EditorClipKind.StillImage &&
                            string.Equals(c.TrackId, track.Id, StringComparison.OrdinalIgnoreCase))
                .ToList();

            ResolvedTrackRenderStep? step = EditorTransitionResolver.ResolveTrackRenderStepAtTime(trackClips, timelineSeconds);
            if (step is null)
            {
                continue;
            }

            hasVisibleContent = true;
            RenderTrackStep(
                canvas,
                imageInfo,
                step,
                document.ScalingMode,
                projectFps,
                decoderPool,
                timelineSeconds,
                highQualityScale,
                sampling,
                isTextTrack: false,
                ref activeDecoder,
                ref usedProxy,
                ref offlineClipName,
                cancellationToken);
        }

        // 2. Paint visible Text/Title tracks above every video track (T2 painted before T1 so T1 covers T2).
        List<EditorTrack> activeTextTracks = GetVisibleTracksBottomToTop(document, EditorTrackKind.Text);
        foreach (EditorTrack track in activeTextTracks)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            List<EditorClip> trackClips = document.Clips
                .Where(c => c.Kind == EditorClipKind.Text &&
                            string.Equals(c.TrackId, track.Id, StringComparison.OrdinalIgnoreCase))
                .ToList();

            ResolvedTrackRenderStep? step = EditorTransitionResolver.ResolveTrackRenderStepAtTime(trackClips, timelineSeconds);
            if (step is null)
            {
                continue;
            }

            hasVisibleContent = true;
            RenderTrackStep(
                canvas,
                imageInfo,
                step,
                document.ScalingMode,
                projectFps,
                decoderPool,
                timelineSeconds,
                highQualityScale,
                sampling,
                isTextTrack: true,
                ref activeDecoder,
                ref usedProxy,
                ref offlineClipName,
                cancellationToken);
        }

        byte[] outputPixels = new byte[imageInfo.BytesSize];
        unsafe
        {
            fixed (byte* dstPtr = outputPixels)
            {
                surface.ReadPixels(imageInfo, (IntPtr)dstPtr, imageInfo.RowBytes, 0, 0);
            }
        }

        return new ComposedPreviewFrame(
            Width: canvasW,
            Height: canvasH,
            Stride: imageInfo.RowBytes,
            Pixels: outputPixels,
            ActiveDecoderLabel: activeDecoder,
            ActiveSkiaBackendLabel: skiaLabel,
            IsProxyUsed: usedProxy,
            HasVisibleContent: hasVisibleContent,
            OfflineClipName: offlineClipName);
    }

    /// <summary>
    /// Composites an outgoing and/or incoming rendered layer onto <paramref name="canvas"/>
    /// using the specified <see cref="EditorTransitionKind"/> and normalized <paramref name="progress"/> (<c>0..1</c>).
    /// Exposed as a pure static helper for deterministic verification across all 11 transition kinds.
    /// </summary>
    public static void RenderTransitionComposite(
        SKCanvas canvas,
        SKImage? outgoingImage,
        SKImage? incomingImage,
        int canvasW,
        int canvasH,
        EditorTransitionKind kind,
        double progress,
        bool isTextTrack,
        SKSamplingOptions sampling)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        float p = Math.Clamp((float)progress, 0.0f, 1.0f);
        float ease = p * p * (3.0f - (2.0f * p));
        var fullRect = new SKRect(0, 0, canvasW, canvasH);

        if (kind == EditorTransitionKind.None)
        {
            SKImage? direct = incomingImage ?? outgoingImage;
            if (direct is not null)
            {
                canvas.DrawImage(direct, fullRect, sampling);
            }

            return;
        }

        switch (kind)
        {
            case EditorTransitionKind.Crossfade:
                RenderCrossfade(canvas, outgoingImage, incomingImage, fullRect, p, sampling);
                break;

            case EditorTransitionKind.FadeToBlack:
                RenderDipToColor(canvas, outgoingImage, incomingImage, fullRect, p, SKColors.Black, isTextTrack, sampling);
                break;

            case EditorTransitionKind.FadeToWhite:
                RenderDipToColor(canvas, outgoingImage, incomingImage, fullRect, p, SKColors.White, isTextTrack, sampling);
                break;

            case EditorTransitionKind.SlideLeft:
                RenderSlide(canvas, outgoingImage, incomingImage, fullRect, ease, -canvasW, 0f, sampling);
                break;

            case EditorTransitionKind.SlideRight:
                RenderSlide(canvas, outgoingImage, incomingImage, fullRect, ease, canvasW, 0f, sampling);
                break;

            case EditorTransitionKind.SlideUp:
                RenderSlide(canvas, outgoingImage, incomingImage, fullRect, ease, 0f, -canvasH, sampling);
                break;

            case EditorTransitionKind.SlideDown:
                RenderSlide(canvas, outgoingImage, incomingImage, fullRect, ease, 0f, canvasH, sampling);
                break;

            case EditorTransitionKind.WipeLeft:
                RenderWipe(canvas, outgoingImage, incomingImage, fullRect, ease, rightToLeft: true, sampling);
                break;

            case EditorTransitionKind.WipeRight:
                RenderWipe(canvas, outgoingImage, incomingImage, fullRect, ease, rightToLeft: false, sampling);
                break;

            case EditorTransitionKind.ZoomIn:
                RenderZoom(canvas, outgoingImage, incomingImage, fullRect, p, ease, zoomIn: true, sampling);
                break;

            case EditorTransitionKind.ZoomOut:
                RenderZoom(canvas, outgoingImage, incomingImage, fullRect, p, ease, zoomIn: false, sampling);
                break;

            default:
                RenderCrossfade(canvas, outgoingImage, incomingImage, fullRect, p, sampling);
                break;
        }
    }

    private void RenderTrackStep(
        SKCanvas canvas,
        SKImageInfo canvasInfo,
        ResolvedTrackRenderStep step,
        FrameScalingMode scalingMode,
        double projectFps,
        VideoDecoderPool decoderPool,
        double timelineSeconds,
        bool highQualityScale,
        SKSamplingOptions sampling,
        bool isTextTrack,
        ref string activeDecoder,
        ref bool usedProxy,
        ref string? offlineClipName,
        CancellationToken cancellationToken)
    {
        // Fast path: regular non-transition clip renders directly onto the main canvas with zero offscreen copy.
        if (step.TransitionKind == EditorTransitionKind.None && !step.IsPairTransition)
        {
            EditorClip? single = step.IncomingClip ?? step.OutgoingClip;
            if (single is not null)
            {
                DrawClipDirect(
                    canvas,
                    canvasInfo.Width,
                    canvasInfo.Height,
                    single,
                    scalingMode,
                    projectFps,
                    decoderPool,
                    timelineSeconds,
                    useHandles: false,
                    highQualityScale,
                    sampling,
                    ref activeDecoder,
                    ref usedProxy,
                    ref offlineClipName,
                    cancellationToken);
            }

            return;
        }

        // Transition path: bake each participating clip (with its own adjustments, rotation, scaling, or text styling)
        // into an alpha-preserving offscreen snapshot, then composite cleanly through RenderTransitionComposite.
        using SKImage? outgoingImg = step.OutgoingClip is not null
            ? RenderClipToOffscreenSnapshot(
                canvasInfo,
                step.OutgoingClip,
                scalingMode,
                projectFps,
                decoderPool,
                timelineSeconds,
                useHandles: step.IsPairTransition && !step.IsPhysicalOverlap,
                highQualityScale,
                sampling,
                ref activeDecoder,
                ref usedProxy,
                ref offlineClipName,
                cancellationToken)
            : null;

        using SKImage? incomingImg = step.IncomingClip is not null
            ? RenderClipToOffscreenSnapshot(
                canvasInfo,
                step.IncomingClip,
                scalingMode,
                projectFps,
                decoderPool,
                timelineSeconds,
                useHandles: step.IsPairTransition && !step.IsPhysicalOverlap,
                highQualityScale,
                sampling,
                ref activeDecoder,
                ref usedProxy,
                ref offlineClipName,
                cancellationToken)
            : null;

        RenderTransitionComposite(
            canvas,
            outgoingImg,
            incomingImg,
            canvasInfo.Width,
            canvasInfo.Height,
            step.TransitionKind,
            step.TransitionProgress,
            isTextTrack,
            sampling);
    }

    private SKImage? RenderClipToOffscreenSnapshot(
        SKImageInfo canvasInfo,
        EditorClip clip,
        FrameScalingMode scalingMode,
        double projectFps,
        VideoDecoderPool decoderPool,
        double timelineSeconds,
        bool useHandles,
        bool highQualityScale,
        SKSamplingOptions sampling,
        ref string activeDecoder,
        ref bool usedProxy,
        ref string? offlineClipName,
        CancellationToken cancellationToken)
    {
        using SKSurface offscreen = SKSurface.Create(canvasInfo);
        if (offscreen is null)
        {
            return null;
        }

        SKCanvas subCanvas = offscreen.Canvas;
        subCanvas.Clear(SKColors.Transparent);

        bool painted = DrawClipDirect(
            subCanvas,
            canvasInfo.Width,
            canvasInfo.Height,
            clip,
            scalingMode,
            projectFps,
            decoderPool,
            timelineSeconds,
            useHandles,
            highQualityScale,
            sampling,
            ref activeDecoder,
            ref usedProxy,
            ref offlineClipName,
            cancellationToken);

        return painted ? offscreen.Snapshot() : null;
    }

    private static bool DrawClipDirect(
        SKCanvas canvas,
        int canvasW,
        int canvasH,
        EditorClip clip,
        FrameScalingMode scalingMode,
        double projectFps,
        VideoDecoderPool decoderPool,
        double timelineSeconds,
        bool useHandles,
        bool highQualityScale,
        SKSamplingOptions sampling,
        ref string activeDecoder,
        ref bool usedProxy,
        ref string? offlineClipName,
        CancellationToken cancellationToken)
    {
        if (clip.Kind == EditorClipKind.Text)
        {
            DrawTextOverlay(canvas, clip.EffectiveTextOverlay, canvasW, canvasH);
            return !string.IsNullOrWhiteSpace(clip.EffectiveTextOverlay.Text);
        }

        if (string.IsNullOrWhiteSpace(clip.SourceFilePath) || !File.Exists(clip.SourceFilePath))
        {
            offlineClipName ??= clip.DisplayName;
            return false;
        }

        if (clip.Kind == EditorClipKind.StillImage)
        {
            SKBitmap? still = decoderPool.GetStillImageBitmap(clip.SourceFilePath);
            if (still is null)
            {
                return false;
            }

            using SKImage img = SKImage.FromBitmap(still);
            DrawVisualLayer(canvas, img, canvasW, canvasH, scalingMode, clip.EffectiveAdjustments, 0, sampling);
            if (activeDecoder == "Idle")
            {
                activeDecoder = "Still";
            }

            return true;
        }

        if (clip.Kind == EditorClipKind.Video)
        {
            double sourceTs = useHandles
                ? clip.MapTimelineToSourceSecondsWithHandles(timelineSeconds)
                : clip.MapTimelineToSourceSeconds(timelineSeconds);
            int decodeMaxWidth = Math.Max(canvasW, canvasH);

            BgraVideoFrame? frame = decoderPool.GetVideoFrame(
                clip.SourceFilePath,
                sourceTs,
                decodeMaxWidth,
                projectFps,
                highQualityScale,
                out int displayRotation,
                cancellationToken);

            if (frame is null)
            {
                return false;
            }

            activeDecoder = frame.DecoderLabel;
            usedProxy |= frame.IsProxy;

            using SKImage? img = CreateSkImageFromBgra(frame);
            if (img is null)
            {
                return false;
            }

            DrawVisualLayer(canvas, img, canvasW, canvasH, scalingMode, clip.EffectiveAdjustments, displayRotation, sampling);
            return true;
        }

        return false;
    }

    private static void RenderCrossfade(
        SKCanvas canvas,
        SKImage? outgoingImage,
        SKImage? incomingImage,
        SKRect fullRect,
        float p,
        SKSamplingOptions sampling)
    {
        if (outgoingImage is not null && incomingImage is not null)
        {
            // Premultiplied linear interpolation ((1-p)*A + p*B) inside an isolated layer prevents
            // the 25% dark mid-point alpha dip that naive SrcOver stacking causes over lower tracks.
            canvas.SaveLayer(fullRect, null);
            try
            {
                byte alphaOut = ToAlphaByte(1.0f - p);
                if (alphaOut > 0)
                {
                    using var paintOut = new SKPaint
                    {
                        Color = SKColors.White.WithAlpha(alphaOut),
                        BlendMode = SKBlendMode.Src,
                        IsAntialias = true
                    };
                    canvas.DrawImage(outgoingImage, fullRect, sampling, paintOut);
                }

                byte alphaIn = ToAlphaByte(p);
                if (alphaIn > 0)
                {
                    using var paintIn = new SKPaint
                    {
                        Color = SKColors.White.WithAlpha(alphaIn),
                        BlendMode = alphaOut > 0 ? SKBlendMode.Plus : SKBlendMode.Src,
                        IsAntialias = true
                    };
                    canvas.DrawImage(incomingImage, fullRect, sampling, paintIn);
                }
            }
            finally
            {
                canvas.Restore();
            }

            return;
        }

        if (incomingImage is not null)
        {
            DrawImageWithAlpha(canvas, incomingImage, fullRect, p, sampling);
        }
        else if (outgoingImage is not null)
        {
            DrawImageWithAlpha(canvas, outgoingImage, fullRect, 1.0f - p, sampling);
        }
    }

    private static void RenderDipToColor(
        SKCanvas canvas,
        SKImage? outgoingImage,
        SKImage? incomingImage,
        SKRect fullRect,
        float p,
        SKColor dipColor,
        bool isTextTrack,
        SKSamplingOptions sampling)
    {
        if (isTextTrack)
        {
            // On Text tracks, tint & fade the caption layer itself without blanking the underlying video.
            SKImage? active = (outgoingImage is not null && incomingImage is not null)
                ? (p < 0.5f ? outgoingImage : incomingImage)
                : (incomingImage ?? outgoingImage);
            if (active is null)
            {
                return;
            }

            float dipAmount;
            float layerAlpha;
            if (outgoingImage is not null && incomingImage is not null)
            {
                dipAmount = p < 0.5f ? p * 2.0f : (1.0f - p) * 2.0f;
                layerAlpha = 1.0f - dipAmount;
            }
            else if (incomingImage is not null)
            {
                dipAmount = 1.0f - p;
                layerAlpha = p;
            }
            else
            {
                dipAmount = p;
                layerAlpha = 1.0f - p;
            }

            using var layerPaint = new SKPaint { Color = SKColors.White.WithAlpha(ToAlphaByte(layerAlpha)) };
            canvas.SaveLayer(fullRect, layerPaint);
            try
            {
                canvas.DrawImage(active, fullRect, sampling);
                byte tintAlpha = ToAlphaByte(dipAmount * 0.85f);
                if (tintAlpha > 0)
                {
                    using var tintPaint = new SKPaint
                    {
                        Color = dipColor.WithAlpha(tintAlpha),
                        BlendMode = SKBlendMode.SrcATop
                    };
                    canvas.DrawRect(fullRect, tintPaint);
                }
            }
            finally
            {
                canvas.Restore();
            }

            return;
        }

        // Video/Still track Dip-to-Black / Dip-to-White.
        if (outgoingImage is not null && incomingImage is not null)
        {
            if (p < 0.5f)
            {
                float dipAlpha = p * 2.0f;
                canvas.DrawImage(outgoingImage, fullRect, sampling);
                FillColorOverlay(canvas, fullRect, dipColor, dipAlpha);
            }
            else
            {
                float dipAlpha = (1.0f - p) * 2.0f;
                canvas.DrawImage(incomingImage, fullRect, sampling);
                FillColorOverlay(canvas, fullRect, dipColor, dipAlpha);
            }
        }
        else if (incomingImage is not null)
        {
            canvas.DrawImage(incomingImage, fullRect, sampling);
            FillColorOverlay(canvas, fullRect, dipColor, 1.0f - p);
        }
        else if (outgoingImage is not null)
        {
            canvas.DrawImage(outgoingImage, fullRect, sampling);
            FillColorOverlay(canvas, fullRect, dipColor, p);
        }
    }

    private static void RenderSlide(
        SKCanvas canvas,
        SKImage? outgoingImage,
        SKImage? incomingImage,
        SKRect fullRect,
        float ease,
        float deltaX,
        float deltaY,
        SKSamplingOptions sampling)
    {
        canvas.Save();
        canvas.ClipRect(fullRect);
        try
        {
            if (outgoingImage is not null)
            {
                float outX = deltaX * ease;
                float outY = deltaY * ease;
                var outRect = new SKRect(fullRect.Left + outX, fullRect.Top + outY, fullRect.Right + outX, fullRect.Bottom + outY);
                canvas.DrawImage(outgoingImage, outRect, sampling);
            }

            if (incomingImage is not null)
            {
                float inX = -deltaX * (1.0f - ease);
                float inY = -deltaY * (1.0f - ease);
                var inRect = new SKRect(fullRect.Left + inX, fullRect.Top + inY, fullRect.Right + inX, fullRect.Bottom + inY);
                canvas.DrawImage(incomingImage, inRect, sampling);
            }
        }
        finally
        {
            canvas.Restore();
        }
    }

    private static void RenderWipe(
        SKCanvas canvas,
        SKImage? outgoingImage,
        SKImage? incomingImage,
        SKRect fullRect,
        float ease,
        bool rightToLeft,
        SKSamplingOptions sampling)
    {
        float splitX = rightToLeft
            ? fullRect.Width * (1.0f - ease)
            : fullRect.Width * ease;

        SKRect incomingRegion = rightToLeft
            ? new SKRect(splitX, 0, fullRect.Width, fullRect.Height)
            : new SKRect(0, 0, splitX, fullRect.Height);

        SKRect outgoingRegion = rightToLeft
            ? new SKRect(0, 0, splitX, fullRect.Height)
            : new SKRect(splitX, 0, fullRect.Width, fullRect.Height);

        if (outgoingImage is not null && outgoingRegion.Width > 0.25f)
        {
            canvas.Save();
            canvas.ClipRect(outgoingRegion);
            canvas.DrawImage(outgoingImage, fullRect, sampling);
            canvas.Restore();
        }

        if (incomingImage is not null && incomingRegion.Width > 0.25f)
        {
            canvas.Save();
            canvas.ClipRect(incomingRegion);
            canvas.DrawImage(incomingImage, fullRect, sampling);
            canvas.Restore();
        }
    }

    private static void RenderZoom(
        SKCanvas canvas,
        SKImage? outgoingImage,
        SKImage? incomingImage,
        SKRect fullRect,
        float p,
        float ease,
        bool zoomIn,
        SKSamplingOptions sampling)
    {
        float cx = fullRect.MidX;
        float cy = fullRect.MidY;

        if (outgoingImage is not null && incomingImage is not null)
        {
            float scaleOut = zoomIn ? 1.0f + (0.35f * ease) : 1.0f - (0.28f * ease);
            float scaleIn = zoomIn ? 0.72f + (0.28f * ease) : 1.35f - (0.35f * ease);

            canvas.SaveLayer(fullRect, null);
            try
            {
                canvas.ClipRect(fullRect);

                byte alphaOut = ToAlphaByte(1.0f - p);
                if (alphaOut > 0)
                {
                    canvas.Save();
                    canvas.Translate(cx, cy);
                    canvas.Scale(scaleOut, scaleOut);
                    canvas.Translate(-cx, -cy);
                    using var paintOut = new SKPaint
                    {
                        Color = SKColors.White.WithAlpha(alphaOut),
                        BlendMode = SKBlendMode.Src,
                        IsAntialias = true
                    };
                    canvas.DrawImage(outgoingImage, fullRect, sampling, paintOut);
                    canvas.Restore();
                }

                byte alphaIn = ToAlphaByte(p);
                if (alphaIn > 0)
                {
                    canvas.Save();
                    canvas.Translate(cx, cy);
                    canvas.Scale(scaleIn, scaleIn);
                    canvas.Translate(-cx, -cy);
                    using var paintIn = new SKPaint
                    {
                        Color = SKColors.White.WithAlpha(alphaIn),
                        BlendMode = alphaOut > 0 ? SKBlendMode.Plus : SKBlendMode.Src,
                        IsAntialias = true
                    };
                    canvas.DrawImage(incomingImage, fullRect, sampling, paintIn);
                    canvas.Restore();
                }
            }
            finally
            {
                canvas.Restore();
            }

            return;
        }

        if (incomingImage is not null)
        {
            float scaleIn = zoomIn ? 0.65f + (0.35f * ease) : 1.35f - (0.35f * ease);
            canvas.Save();
            canvas.ClipRect(fullRect);
            canvas.Translate(cx, cy);
            canvas.Scale(scaleIn, scaleIn);
            canvas.Translate(-cx, -cy);
            DrawImageWithAlpha(canvas, incomingImage, fullRect, p, sampling);
            canvas.Restore();
        }
        else if (outgoingImage is not null)
        {
            float scaleOut = zoomIn ? 1.0f + (0.35f * ease) : 1.0f - (0.35f * ease);
            canvas.Save();
            canvas.ClipRect(fullRect);
            canvas.Translate(cx, cy);
            canvas.Scale(scaleOut, scaleOut);
            canvas.Translate(-cx, -cy);
            DrawImageWithAlpha(canvas, outgoingImage, fullRect, 1.0f - p, sampling);
            canvas.Restore();
        }
    }

    private static void DrawImageWithAlpha(
        SKCanvas canvas,
        SKImage image,
        SKRect rect,
        float alpha,
        SKSamplingOptions sampling)
    {
        byte alphaByte = ToAlphaByte(alpha);
        if (alphaByte == 0)
        {
            return;
        }

        using var paint = new SKPaint
        {
            Color = SKColors.White.WithAlpha(alphaByte),
            IsAntialias = true
        };
        canvas.DrawImage(image, rect, sampling, paint);
    }

    private static void FillColorOverlay(SKCanvas canvas, SKRect rect, SKColor color, float alpha)
    {
        byte alphaByte = ToAlphaByte(alpha);
        if (alphaByte == 0)
        {
            return;
        }

        using var paint = new SKPaint
        {
            Color = color.WithAlpha(alphaByte),
            Style = SKPaintStyle.Fill
        };
        canvas.DrawRect(rect, paint);
    }

    private static byte ToAlphaByte(float normalized) =>
        (byte)Math.Clamp((int)Math.Round(normalized * 255.0f), 0, 255);

    private static List<EditorTrack> GetVisibleTracksBottomToTop(EditorTimelineDocument document, EditorTrackKind kind)
    {
        var tracks = document.Tracks
            .Where(t => t.Kind == kind)
            .OrderByDescending(t => t.OrderIndex)
            .ToList();

        bool anySolo = tracks.Any(t => t.IsSolo);
        return tracks
            .Where(t => !t.IsMuted && (!anySolo || t.IsSolo))
            .ToList();
    }

    private static SKImage? CreateSkImageFromBgra(BgraVideoFrame frame)
    {
        var info = new SKImageInfo(frame.Width, frame.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using SKData data = SKData.CreateCopy(frame.Pixels);
        return SKImage.FromPixels(info, data, frame.Stride);
    }

    private static void DrawVisualLayer(
        SKCanvas canvas,
        SKImage image,
        int canvasW,
        int canvasH,
        FrameScalingMode scalingMode,
        EditorClipAdjustments adj,
        int sourceDisplayRotationDegrees,
        SKSamplingOptions sampling)
    {
        float opacity = Math.Clamp((float)adj.Opacity, 0.0f, 1.0f);
        if (opacity <= 0.001f)
        {
            return;
        }

        bool swappedAxes = sourceDisplayRotationDegrees is 90 or 270;
        float effectiveImgW = swappedAxes ? image.Height : image.Width;
        float effectiveImgH = swappedAxes ? image.Width : image.Height;
        if (effectiveImgW <= 0f || effectiveImgH <= 0f)
        {
            return;
        }

        float scaleX = canvasW / effectiveImgW;
        float scaleY = canvasH / effectiveImgH;
        float baseScale = scalingMode == FrameScalingMode.FitLetterbox
            ? MathF.Min(scaleX, scaleY)
            : MathF.Max(scaleX, scaleY);

        float drawW = image.Width * baseScale;
        float drawH = image.Height * baseScale;

        float offsetX = (float)Math.Clamp(adj.PositionX, -2.0, 2.0) * canvasW;
        float offsetY = (float)Math.Clamp(adj.PositionY, -2.0, 2.0) * canvasH;
        float userScale = (float)Math.Clamp(adj.Scale, 0.1, 5.0);
        float totalRotation = (float)(Math.Clamp(adj.RotationDegrees, -360.0, 360.0) + sourceDisplayRotationDegrees);

        using var paint = new SKPaint
        {
            IsAntialias = true
        };

        if (!EditorColorMatrixBuilder.IsIdentity(adj))
        {
            float[] matrix = EditorColorMatrixBuilder.BuildColorMatrix(adj);
            paint.ColorFilter = SKColorFilter.CreateColorMatrix(matrix);
        }

        canvas.Save();
        try
        {
            canvas.Translate((canvasW * 0.5f) + offsetX, (canvasH * 0.5f) + offsetY);
            if (MathF.Abs(totalRotation) > 0.01f)
            {
                canvas.RotateDegrees(totalRotation);
            }

            if (MathF.Abs(userScale - 1.0f) > 0.001f)
            {
                canvas.Scale(userScale, userScale);
            }

            var destRect = new SKRect(-drawW * 0.5f, -drawH * 0.5f, drawW * 0.5f, drawH * 0.5f);
            canvas.DrawImage(image, destRect, sampling, paint);
        }
        finally
        {
            paint.ColorFilter?.Dispose();
            canvas.Restore();
        }
    }

    private static void DrawTextOverlay(SKCanvas canvas, EditorTextOverlay overlay, int canvasW, int canvasH)
    {
        if (string.IsNullOrWhiteSpace(overlay.Text))
        {
            return;
        }

        // Scale typography consistently relative to a 1080px short edge (identical appearance across 360p..1080p previews).
        float shortEdge = MathF.Min(canvasW, canvasH);
        float scaleFactor = shortEdge / 1080.0f;
        float fontSize = Math.Clamp((float)overlay.FontSize * scaleFactor, 9.0f, shortEdge * 0.45f);
        float outlineThickness = Math.Clamp((float)overlay.OutlineThickness * scaleFactor, 0.0f, 32.0f);

        SKFontStyle fontStyle = overlay.IsBold ? SKFontStyle.Bold : SKFontStyle.Normal;
        using SKTypeface typeface = SKTypeface.FromFamilyName(
            string.IsNullOrWhiteSpace(overlay.FontFamily) ? "Segoe UI" : overlay.FontFamily.Trim(),
            fontStyle) ?? SKTypeface.Default;

        using var font = new SKFont(typeface, fontSize)
        {
            Subpixel = true,
            Edging = SKFontEdging.Antialias
        };

        float maxTextWidth = canvasW * 0.88f;
        List<string> lines = WrapTextLines(overlay.Text, font, maxTextWidth);
        if (lines.Count == 0)
        {
            return;
        }

        font.GetFontMetrics(out SKFontMetrics metrics);
        float lineHeight = MathF.Max(fontSize * 1.18f, (metrics.Descent - metrics.Ascent) + metrics.Leading);
        float maxLineWidth = 0f;
        foreach (string line in lines)
        {
            float w = font.MeasureText(line);
            if (w > maxLineWidth)
            {
                maxLineWidth = w;
            }
        }

        float totalTextHeight = lineHeight * lines.Count;
        float padX = MathF.Max(8f, fontSize * 0.42f);
        float padY = MathF.Max(5f, fontSize * 0.25f);
        float boxW = maxLineWidth + (padX * 2f);
        float boxH = totalTextHeight + (padY * 2f);

        float centerX = Math.Clamp((float)overlay.PositionX, 0.0f, 1.0f) * canvasW;
        float centerY = Math.Clamp((float)overlay.PositionY, 0.0f, 1.0f) * canvasH;

        var bgRect = new SKRect(
            centerX - (boxW * 0.5f),
            centerY - (boxH * 0.5f),
            centerX + (boxW * 0.5f),
            centerY + (boxH * 0.5f));

        // 1. Rounded pill background (when non-transparent).
        SKColor bgColor = ParseSkColor(overlay.BackgroundColorHex, new SKColor(0, 0, 0, 0x99));
        if (bgColor.Alpha > 0)
        {
            using var bgPaint = new SKPaint
            {
                Color = bgColor,
                Style = SKPaintStyle.Fill,
                IsAntialias = true
            };
            float radius = MathF.Max(4f, fontSize * 0.22f);
            canvas.DrawRoundRect(bgRect, radius, radius, bgPaint);
        }

        SKColor textColor = ParseSkColor(overlay.TextColorHex, SKColors.White);
        SKColor outlineColor = ParseSkColor(overlay.OutlineColorHex, SKColors.Black);

        float firstBaselineY = (centerY - (totalTextHeight * 0.5f)) - metrics.Ascent;

        // 2. Stroke outline behind text fill (proportional to 1080p reference).
        if (outlineThickness > 0.15f && outlineColor.Alpha > 0)
        {
            using var strokePaint = new SKPaint
            {
                Color = outlineColor,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = outlineThickness * 2.0f,
                StrokeJoin = SKStrokeJoin.Round,
                IsAntialias = true
            };

            for (int i = 0; i < lines.Count; i++)
            {
                float y = firstBaselineY + (i * lineHeight);
                canvas.DrawText(lines[i], centerX, y, SKTextAlign.Center, font, strokePaint);
            }
        }

        // 3. Foreground text fill.
        using var fillPaint = new SKPaint
        {
            Color = textColor,
            Style = SKPaintStyle.Fill,
            IsAntialias = true
        };

        for (int i = 0; i < lines.Count; i++)
        {
            float y = firstBaselineY + (i * lineHeight);
            canvas.DrawText(lines[i], centerX, y, SKTextAlign.Center, font, fillPaint);
        }
    }

    private static List<string> WrapTextLines(string text, SKFont font, float maxWidth)
    {
        var result = new List<string>();
        string normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        string[] paragraphs = normalized.Split('\n');

        foreach (string paragraph in paragraphs)
        {
            if (string.IsNullOrEmpty(paragraph))
            {
                result.Add(string.Empty);
                continue;
            }

            string[] words = paragraph.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0)
            {
                result.Add(string.Empty);
                continue;
            }

            string current = words[0];
            for (int i = 1; i < words.Length; i++)
            {
                string candidate = $"{current} {words[i]}";
                if (font.MeasureText(candidate) <= maxWidth)
                {
                    current = candidate;
                }
                else
                {
                    result.Add(current);
                    current = words[i];
                }
            }

            result.Add(current);
        }

        return result;
    }

    /// <summary>
    /// Parses <c>#RRGGBB</c> or <c>#AARRGGBB</c> hex strings safely into <see cref="SKColor"/>.
    /// </summary>
    public static SKColor ParseSkColor(string? hex, SKColor fallback)
    {
        if (string.IsNullOrWhiteSpace(hex))
        {
            return fallback;
        }

        string trimmed = hex.Trim();
        if (!trimmed.StartsWith('#'))
        {
            trimmed = "#" + trimmed;
        }

        return SKColor.TryParse(trimmed, out SKColor parsed) ? parsed : fallback;
    }
}
