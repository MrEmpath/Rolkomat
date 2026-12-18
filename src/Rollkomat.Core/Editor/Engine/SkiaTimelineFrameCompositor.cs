using Rollkomat.Core.Configuration;
using Rollkomat.Core.Domain;
using Rollkomat.Core.Domain.Assembly;
using Rollkomat.Core.Domain.Editor;
using SkiaSharp;

namespace Rollkomat.Core.Editor.Engine;

/// <summary>
/// Pure <c>Rollkomat.Core</c> multi-layer frame compositor powered by <c>SkiaSharp</c> (zero WPF dependencies).
/// Composites all visible Video/Still layers (<c>V1..Vn</c>) and Text/Title overlays (<c>T1..Tn</c>)
/// using VEGAS Pro Z-Order (top track covers lower track; all <c>T*</c> above <c>V*</c>),
/// live 4x5 color matrices, 2D transforms, PNG alpha, and proportional caption outlining.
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

        IReadOnlyList<EditorClip> visualLayers = EditorTimelineCommandEngine.GetVisibleVisualClipsAtTime(document, timelineSeconds);
        IReadOnlyList<EditorClip> textLayers = EditorTimelineCommandEngine.GetVisibleTextClipsAtTime(document, timelineSeconds);

        using SKSurface surface = SKSurface.Create(imageInfo)
            ?? throw new InvalidOperationException("Failed to allocate SkiaSharp offscreen surface.");

        SKCanvas canvas = surface.Canvas;
        canvas.Clear(SKColors.Black);

        var sampling = highQualityScale
            ? new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear)
            : new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None);

        // Paint visual clips bottom-to-top (highest OrderIndex first; top track V1 painted last so it covers V2).
        foreach (EditorClip clip in visualLayers)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(clip.SourceFilePath) || !File.Exists(clip.SourceFilePath))
            {
                offlineClipName ??= clip.DisplayName;
                continue;
            }

            if (clip.Kind == EditorClipKind.StillImage)
            {
                SKBitmap? still = decoderPool.GetStillImageBitmap(clip.SourceFilePath);
                if (still is not null)
                {
                    using SKImage img = SKImage.FromBitmap(still);
                    DrawVisualLayer(canvas, img, canvasW, canvasH, document.ScalingMode, clip.EffectiveAdjustments, 0, sampling);
                    if (activeDecoder == "Idle")
                    {
                        activeDecoder = "Still";
                    }
                }
            }
            else if (clip.Kind == EditorClipKind.Video)
            {
                double sourceTs = clip.MapTimelineToSourceSeconds(timelineSeconds);
                int decodeMaxWidth = Math.Max(canvasW, canvasH);
                BgraVideoFrame? frame = decoderPool.GetVideoFrame(
                    clip.SourceFilePath,
                    sourceTs,
                    decodeMaxWidth,
                    projectFps,
                    highQualityScale,
                    out int displayRotation,
                    cancellationToken);

                if (frame is not null)
                {
                    activeDecoder = frame.DecoderLabel;
                    usedProxy |= frame.IsProxy;

                    using SKImage? img = CreateSkImageFromBgra(frame);
                    if (img is not null)
                    {
                        DrawVisualLayer(canvas, img, canvasW, canvasH, document.ScalingMode, clip.EffectiveAdjustments, displayRotation, sampling);
                    }
                }
            }
        }

        // Paint all Text/Title tracks above every video track (T2 painted before T1 so T1 covers T2).
        foreach (EditorClip textClip in textLayers)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            DrawTextOverlay(canvas, textClip.EffectiveTextOverlay, canvasW, canvasH);
        }

        byte[] outputPixels = new byte[imageInfo.BytesSize];
        unsafe
        {
            fixed (byte* dstPtr = outputPixels)
            {
                surface.ReadPixels(imageInfo, (IntPtr)dstPtr, imageInfo.RowBytes, 0, 0);
            }
        }

        bool hasVisibleContent = visualLayers.Count > 0 || textLayers.Count > 0;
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
