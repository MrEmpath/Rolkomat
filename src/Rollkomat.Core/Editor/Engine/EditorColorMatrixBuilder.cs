using Rollkomat.Core.Domain.Editor;

namespace Rollkomat.Core.Editor.Engine;

/// <summary>
/// Pure mathematical builder converting <see cref="EditorClipAdjustments"/> into a SkiaSharp 4x5 RGBA color matrix
/// (normalized 0..1 translation column) for live SIMD color grading and opacity compositing.
/// </summary>
public static class EditorColorMatrixBuilder
{
    private const float LumR = 0.2126f;
    private const float LumG = 0.7152f;
    private const float LumB = 0.0722f;

    /// <summary>
    /// Returns true when all color-grading and opacity fields are at their neutral identity values.
    /// </summary>
    public static bool IsIdentity(EditorClipAdjustments? adjustments)
    {
        if (adjustments is null)
        {
            return true;
        }

        return Math.Abs(adjustments.Brightness) < 0.0005 &&
               Math.Abs(adjustments.Contrast - 1.0) < 0.0005 &&
               Math.Abs(adjustments.Saturation - 1.0) < 0.0005 &&
               Math.Abs(adjustments.Exposure) < 0.0005 &&
               Math.Abs(adjustments.Temperature) < 0.0005 &&
               Math.Abs(adjustments.Tint) < 0.0005 &&
               Math.Abs(adjustments.Opacity - 1.0) < 0.0005;
    }

    /// <summary>
    /// Composes Exposure -&gt; Saturation -&gt; Temperature/Tint -&gt; Contrast -&gt; Brightness -&gt; Opacity
    /// into a single 20-element row-major SkiaSharp color matrix.
    /// </summary>
    public static float[] BuildColorMatrix(EditorClipAdjustments? adjustments)
    {
        EditorClipAdjustments adj = adjustments ?? EditorClipAdjustments.Neutral;

        float brightness = ClampFinite(adj.Brightness, -1.0f, 1.0f, 0.0f);
        float contrast = ClampFinite(adj.Contrast, 0.0f, 3.0f, 1.0f);
        float saturation = ClampFinite(adj.Saturation, 0.0f, 3.0f, 1.0f);
        float exposure = ClampFinite(adj.Exposure, -2.0f, 2.0f, 0.0f);
        float temperature = ClampFinite(adj.Temperature, -1.0f, 1.0f, 0.0f);
        float tint = ClampFinite(adj.Tint, -1.0f, 1.0f, 0.0f);
        float opacity = ClampFinite(adj.Opacity, 0.0f, 1.0f, 1.0f);

        // 1. Exposure gain: 2^EV
        float expGain = MathF.Pow(2.0f, exposure);
        float[] current =
        [
            expGain, 0f, 0f, 0f, 0f,
            0f, expGain, 0f, 0f, 0f,
            0f, 0f, expGain, 0f, 0f,
            0f, 0f, 0f, 1f, 0f
        ];

        // 2. Rec.709 luminance-preserving saturation
        if (MathF.Abs(saturation - 1.0f) >= 0.0005f)
        {
            float inv = 1.0f - saturation;
            float r = inv * LumR;
            float g = inv * LumG;
            float b = inv * LumB;
            float[] satMat =
            [
                r + saturation, g, b, 0f, 0f,
                r, g + saturation, b, 0f, 0f,
                r, g, b + saturation, 0f, 0f,
                0f, 0f, 0f, 1f, 0f
            ];
            current = Multiply(satMat, current);
        }

        // 3. White-balance Temperature (warm R+/B- vs cool R-/B+) and Tint (green/magenta G shift)
        if (MathF.Abs(temperature) >= 0.0005f || MathF.Abs(tint) >= 0.0005f)
        {
            float rScale = Math.Clamp(1.0f + (temperature * 0.22f) + (tint * 0.06f), 0.35f, 1.85f);
            float gScale = Math.Clamp(1.0f - (tint * 0.20f), 0.35f, 1.85f);
            float bScale = Math.Clamp(1.0f - (temperature * 0.22f) + (tint * 0.06f), 0.35f, 1.85f);
            float[] wbMat =
            [
                rScale, 0f, 0f, 0f, 0f,
                0f, gScale, 0f, 0f, 0f,
                0f, 0f, bScale, 0f, 0f,
                0f, 0f, 0f, 1f, 0f
            ];
            current = Multiply(wbMat, current);
        }

        // 4. Contrast around 0.5 midpoint + Brightness offset + Alpha opacity scale
        float contrastOffset = 0.5f * (1.0f - contrast);
        float totalOffset = contrastOffset + brightness;
        float[] finalPass =
        [
            contrast, 0f, 0f, 0f, totalOffset,
            0f, contrast, 0f, 0f, totalOffset,
            0f, 0f, contrast, 0f, totalOffset,
            0f, 0f, 0f, opacity, 0f
        ];

        return Multiply(finalPass, current);
    }

    /// <summary>
    /// Multiplies two 4x5 RGBA color matrices (<paramref name="outer"/> applied after <paramref name="inner"/>).
    /// </summary>
    public static float[] Multiply(float[] outer, float[] inner)
    {
        var result = new float[20];
        for (int row = 0; row < 4; row++)
        {
            int r = row * 5;
            for (int col = 0; col < 4; col++)
            {
                result[r + col] =
                    (outer[r + 0] * inner[0 + col]) +
                    (outer[r + 1] * inner[5 + col]) +
                    (outer[r + 2] * inner[10 + col]) +
                    (outer[r + 3] * inner[15 + col]);
            }

            result[r + 4] =
                (outer[r + 0] * inner[4]) +
                (outer[r + 1] * inner[9]) +
                (outer[r + 2] * inner[14]) +
                (outer[r + 3] * inner[19]) +
                outer[r + 4];
        }

        return result;
    }

    private static float ClampFinite(double value, float min, float max, float fallback)
    {
        if (!double.IsFinite(value))
        {
            return fallback;
        }

        return Math.Clamp((float)value, min, max);
    }
}
