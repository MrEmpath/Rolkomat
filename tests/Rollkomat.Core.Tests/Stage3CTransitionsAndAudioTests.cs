using System.Text.Json;
using NUnit.Framework;
using Rollkomat.Core.Configuration;
using Rollkomat.Core.Domain.Assembly;
using Rollkomat.Core.Domain.Editor;
using Rollkomat.Core.Editor;
using Rollkomat.Core.Editor.Engine;
using Rollkomat.Core.Validation;
using SkiaSharp;

namespace Rollkomat.Core.Tests;

[TestFixture]
public sealed class Stage3CTransitionsAndAudioTests
{
    private static readonly SKSamplingOptions NearestSampling = new(SKFilterMode.Nearest, SKMipmapMode.None);

    [Test]
    public void TransitionResolver_AbuttingCut_CentersWindowOnBeatAndPrefersIncomingTransition()
    {
        EditorClip a = CreateVideoClip("a", start: 0.0, dur: 4.0, sourceIn: 0.0, sourceOut: 4.0, sourceTotal: 10.0) with
        {
            TransitionOut = new EditorClipTransition(EditorTransitionKind.FadeToBlack, 0.8)
        };
        EditorClip b = CreateVideoClip("b", start: 4.0, dur: 4.0, sourceIn: 2.0, sourceOut: 6.0, sourceTotal: 10.0) with
        {
            TransitionIn = new EditorClipTransition(EditorTransitionKind.SlideLeft, 0.4)
        };

        IReadOnlyList<ResolvedPairTransition> pairs = EditorTransitionResolver.ResolvePairTransitionsOnTrack([a, b]);
        Assert.That(pairs, Has.Count.EqualTo(1));
        Assert.That(pairs[0].Kind, Is.EqualTo(EditorTransitionKind.SlideLeft));
        Assert.That(pairs[0].IsPhysicalOverlap, Is.False);
        Assert.That(pairs[0].WindowStartSeconds, Is.EqualTo(3.8).Within(0.001));
        Assert.That(pairs[0].WindowEndSeconds, Is.EqualTo(4.2).Within(0.001));

        ResolvedTrackRenderStep? midpoint = EditorTransitionResolver.ResolveTrackRenderStepAtTime([a, b], 4.0);
        Assert.That(midpoint, Is.Not.Null);
        Assert.That(midpoint!.IsPairTransition, Is.True);
        Assert.That(midpoint.TransitionKind, Is.EqualTo(EditorTransitionKind.SlideLeft));
        Assert.That(midpoint.TransitionProgress, Is.EqualTo(0.5).Within(0.001));
    }

    [Test]
    public void TransitionResolver_AbuttingCut_FallsBackToOutgoingTransitionWhenIncomingIsNone()
    {
        EditorClip a = CreateVideoClip("a", start: 0.0, dur: 4.0) with
        {
            TransitionOut = new EditorClipTransition(EditorTransitionKind.FadeToWhite, 0.6)
        };
        EditorClip b = CreateVideoClip("b", start: 4.0, dur: 4.0);

        IReadOnlyList<ResolvedPairTransition> pairs = EditorTransitionResolver.ResolvePairTransitionsOnTrack([a, b]);
        Assert.That(pairs, Has.Count.EqualTo(1));
        Assert.That(pairs[0].Kind, Is.EqualTo(EditorTransitionKind.FadeToWhite));
        Assert.That(pairs[0].WindowStartSeconds, Is.EqualTo(3.7).Within(0.001));
        Assert.That(pairs[0].WindowEndSeconds, Is.EqualTo(4.3).Within(0.001));
    }

    [Test]
    public void TransitionResolver_ConsecutiveShortCuts_NeverOverlapTransitionWindows()
    {
        EditorClip a = CreateVideoClip("a", start: 0.0, dur: 2.0);
        EditorClip b = CreateVideoClip("b", start: 2.0, dur: 0.3) with
        {
            TransitionIn = new EditorClipTransition(EditorTransitionKind.Crossfade, 0.8)
        };
        EditorClip c = CreateVideoClip("c", start: 2.3, dur: 2.0) with
        {
            TransitionIn = new EditorClipTransition(EditorTransitionKind.WipeRight, 0.8)
        };

        IReadOnlyList<ResolvedPairTransition> pairs = EditorTransitionResolver.ResolvePairTransitionsOnTrack([a, b, c]);
        Assert.That(pairs, Has.Count.EqualTo(2));
        Assert.That(pairs[0].WindowEndSeconds, Is.LessThanOrEqualTo(pairs[1].WindowStartSeconds + 0.0001));
        Assert.That(pairs[0].DurationSeconds, Is.EqualTo(0.3).Within(0.001));
        Assert.That(pairs[1].DurationSeconds, Is.EqualTo(0.3).Within(0.001));
    }

    [Test]
    public void TransitionResolver_PhysicalOverlap_DefaultsToCrossfadeAndRespectsExplicitKind()
    {
        EditorClip a = CreateVideoClip("a", start: 0.0, dur: 4.0);
        EditorClip bAuto = CreateVideoClip("b", start: 3.5, dur: 4.0);

        IReadOnlyList<ResolvedPairTransition> autoPairs = EditorTransitionResolver.ResolvePairTransitionsOnTrack([a, bAuto]);
        Assert.That(autoPairs, Has.Count.EqualTo(1));
        Assert.That(autoPairs[0].IsPhysicalOverlap, Is.True);
        Assert.That(autoPairs[0].Kind, Is.EqualTo(EditorTransitionKind.Crossfade));
        Assert.That(autoPairs[0].WindowStartSeconds, Is.EqualTo(3.5).Within(0.001));
        Assert.That(autoPairs[0].WindowEndSeconds, Is.EqualTo(4.0).Within(0.001));

        EditorClip bExplicit = bAuto with { TransitionIn = new EditorClipTransition(EditorTransitionKind.ZoomIn, 0.2) };
        IReadOnlyList<ResolvedPairTransition> explicitPairs = EditorTransitionResolver.ResolvePairTransitionsOnTrack([a, bExplicit]);
        Assert.That(explicitPairs[0].Kind, Is.EqualTo(EditorTransitionKind.ZoomIn));
        Assert.That(explicitPairs[0].DurationSeconds, Is.EqualTo(0.5).Within(0.001));
    }

    [Test]
    public void TransitionResolver_StandaloneAndTextEdges_ClampCleanlyInsideClip()
    {
        EditorClip text = new(
            Id: "txt-1",
            TrackId: "track-t1",
            DisplayName: "Title",
            Kind: EditorClipKind.Text,
            SourceFilePath: null,
            TimelineStartSeconds: 5.0,
            DurationSeconds: 1.0,
            SourceInSeconds: 0.0,
            SourceOutSeconds: 1.0,
            SourceTotalDurationSeconds: 1.0,
            TextOverlay: new EditorTextOverlay(Text: "Hello"),
            TransitionIn: new EditorClipTransition(EditorTransitionKind.SlideUp, 0.8),
            TransitionOut: new EditorClipTransition(EditorTransitionKind.Crossfade, 0.8));

        // In+Out = 1.6s on a 1.0s clip -> clamped to 0.5s each.
        ResolvedTrackRenderStep? inMid = EditorTransitionResolver.ResolveTrackRenderStepAtTime([text], 5.25);
        ResolvedTrackRenderStep? outMid = EditorTransitionResolver.ResolveTrackRenderStepAtTime([text], 5.75);

        Assert.That(inMid, Is.Not.Null);
        Assert.That(inMid!.IsPairTransition, Is.False);
        Assert.That(inMid.IsStandaloneOutgoing, Is.False);
        Assert.That(inMid.TransitionKind, Is.EqualTo(EditorTransitionKind.SlideUp));
        Assert.That(inMid.TransitionProgress, Is.EqualTo(0.5).Within(0.01));

        Assert.That(outMid, Is.Not.Null);
        Assert.That(outMid!.IsStandaloneOutgoing, Is.True);
        Assert.That(outMid.TransitionKind, Is.EqualTo(EditorTransitionKind.Crossfade));
        Assert.That(outMid.TransitionProgress, Is.EqualTo(0.5).Within(0.01));
    }

    [Test]
    public void ClipHandleMapping_UsesRealHandleWhenPresentAndEdgeClampsWhenExhausted()
    {
        EditorClip withHandles = CreateVideoClip("h", start: 4.0, dur: 2.0, sourceIn: 2.0, sourceOut: 4.0, sourceTotal: 8.0);
        Assert.That(withHandles.MapTimelineToSourceSecondsWithHandles(3.7), Is.EqualTo(1.7).Within(0.001));
        Assert.That(withHandles.MapTimelineToSourceSecondsWithHandles(6.3), Is.EqualTo(4.3).Within(0.001));

        EditorClip noHandles = CreateVideoClip("nh", start: 4.0, dur: 2.0, sourceIn: 0.0, sourceOut: 2.0, sourceTotal: 2.0);
        Assert.That(noHandles.MapTimelineToSourceSecondsWithHandles(3.5), Is.EqualTo(0.0).Within(0.001));
        Assert.That(noHandles.MapTimelineToSourceSecondsWithHandles(6.5), Is.EqualTo(2.0).Within(0.001));
    }

    [Test]
    public void SkiaTransitionComposite_AllElevenKinds_RenderExpectedPixelsWithoutAlphaDip()
    {
        const int w = 64;
        const int h = 64;
        using SKImage redOut = CreateSolidImage(w, h, new SKColor(240, 20, 20, 255));
        using SKImage blueIn = CreateSolidImage(w, h, new SKColor(20, 40, 240, 255));

        foreach (EditorTransitionKind kind in Enum.GetValues<EditorTransitionKind>())
        {
            if (kind == EditorTransitionKind.None)
            {
                continue;
            }

            using SKBitmap midBitmap = RenderTransitionToBitmap(w, h, redOut, blueIn, kind, 0.5, isTextTrack: false, background: SKColors.Lime);
            SKColor center = midBitmap.GetPixel(w / 2, h / 2);

            switch (kind)
            {
                case EditorTransitionKind.Crossfade:
                    // Premul Src+Plus blend over lime background must keep 100% opaque blend (zero lime bleed!).
                    Assert.That(center.Alpha, Is.EqualTo(255), "Crossfade midpoint must stay opaque");
                    Assert.That(center.Green, Is.LessThan(60), "Crossfade must not dip alpha and reveal lower track");
                    Assert.That(center.Red, Is.InRange(110, 150));
                    Assert.That(center.Blue, Is.InRange(110, 150));
                    break;

                case EditorTransitionKind.FadeToBlack:
                    Assert.That(center.Red, Is.LessThan(5));
                    Assert.That(center.Green, Is.LessThan(5));
                    Assert.That(center.Blue, Is.LessThan(5));
                    break;

                case EditorTransitionKind.FadeToWhite:
                    Assert.That(center.Red, Is.GreaterThan(250));
                    Assert.That(center.Green, Is.GreaterThan(250));
                    Assert.That(center.Blue, Is.GreaterThan(250));
                    break;

                case EditorTransitionKind.SlideLeft:
                    Assert.That(midBitmap.GetPixel(8, h / 2).Red, Is.GreaterThan(200));
                    Assert.That(midBitmap.GetPixel(w - 8, h / 2).Blue, Is.GreaterThan(200));
                    break;

                case EditorTransitionKind.SlideRight:
                    Assert.That(midBitmap.GetPixel(8, h / 2).Blue, Is.GreaterThan(200));
                    Assert.That(midBitmap.GetPixel(w - 8, h / 2).Red, Is.GreaterThan(200));
                    break;

                case EditorTransitionKind.SlideUp:
                    Assert.That(midBitmap.GetPixel(w / 2, 8).Red, Is.GreaterThan(200));
                    Assert.That(midBitmap.GetPixel(w / 2, h - 8).Blue, Is.GreaterThan(200));
                    break;

                case EditorTransitionKind.SlideDown:
                    Assert.That(midBitmap.GetPixel(w / 2, 8).Blue, Is.GreaterThan(200));
                    Assert.That(midBitmap.GetPixel(w / 2, h - 8).Red, Is.GreaterThan(200));
                    break;

                case EditorTransitionKind.WipeLeft:
                    Assert.That(midBitmap.GetPixel(8, h / 2).Red, Is.GreaterThan(200));
                    Assert.That(midBitmap.GetPixel(w - 8, h / 2).Blue, Is.GreaterThan(200));
                    break;

                case EditorTransitionKind.WipeRight:
                    Assert.That(midBitmap.GetPixel(8, h / 2).Blue, Is.GreaterThan(200));
                    Assert.That(midBitmap.GetPixel(w - 8, h / 2).Red, Is.GreaterThan(200));
                    break;

                case EditorTransitionKind.ZoomIn:
                case EditorTransitionKind.ZoomOut:
                    Assert.That(center.Red, Is.GreaterThan(80));
                    Assert.That(center.Blue, Is.GreaterThan(80));
                    break;
            }
        }
    }

    [Test]
    public void SkiaTransitionComposite_TextFadeToBlack_PreservesUnderlyingVideoPixels()
    {
        const int w = 64;
        const int h = 64;

        // Text layer with white pill only in center, transparent border around it.
        var info = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
        using SKSurface txtSurf = SKSurface.Create(info)!;
        txtSurf.Canvas.Clear(SKColors.Transparent);
        using (var p = new SKPaint { Color = SKColors.White })
        {
            txtSurf.Canvas.DrawRect(new SKRect(20, 20, 44, 44), p);
        }

        using SKImage textSnapshot = txtSurf.Snapshot();
        using SKBitmap composed = RenderTransitionToBitmap(
            w, h,
            outgoing: null,
            incoming: textSnapshot,
            EditorTransitionKind.FadeToBlack,
            progress: 0.5,
            isTextTrack: true,
            background: new SKColor(0, 200, 0, 255));

        // Background corner outside text box MUST stay pure green (never blacked out by Text FadeToBlack!).
        SKColor corner = composed.GetPixel(4, 4);
        Assert.That(corner.Green, Is.EqualTo(200));
        Assert.That(corner.Red, Is.EqualTo(0));
    }

    [Test]
    public void AudioEnvelopeCalculator_CurvesAndEqualPowerAutoCrossfade_PreserveConstantPower()
    {
        Assert.That(EditorAudioEnvelopeCalculator.EvaluateFadeMultiplier(0.5, EditorFadeCurve.Linear, isFadeOut: false), Is.EqualTo(0.5).Within(1e-6));
        Assert.That(EditorAudioEnvelopeCalculator.EvaluateFadeMultiplier(0.5, EditorFadeCurve.SmoothSCurve, isFadeOut: false), Is.EqualTo(0.5).Within(1e-6));

        double eqIn = EditorAudioEnvelopeCalculator.EvaluateFadeMultiplier(0.5, EditorFadeCurve.EqualPower, isFadeOut: false);
        double eqOut = EditorAudioEnvelopeCalculator.EvaluateFadeMultiplier(0.5, EditorFadeCurve.EqualPower, isFadeOut: true);
        Assert.That((eqIn * eqIn) + (eqOut * eqOut), Is.EqualTo(1.0).Within(1e-6));

        EditorClip a = CreateAudioClip("a1", start: 0.0, dur: 4.0, sourceIn: 0.0, sourceOut: 4.0, sourceTotal: 10.0);
        EditorClip b = CreateAudioClip("a2", start: 3.0, dur: 4.0, sourceIn: 0.0, sourceOut: 4.0, sourceTotal: 10.0);

        ResolvedAudioClipEnvelope envA = EditorAudioEnvelopeCalculator.ResolveClipEnvelope(a, [a, b]);
        ResolvedAudioClipEnvelope envB = EditorAudioEnvelopeCalculator.ResolveClipEnvelope(b, [a, b]);

        Assert.That(envA.HasAutoCrossfadeOut, Is.True);
        Assert.That(envA.EffectiveFadeOutSeconds, Is.EqualTo(1.0).Within(0.001));
        Assert.That(envA.FadeOutCurve, Is.EqualTo(EditorFadeCurve.EqualPower));

        Assert.That(envB.HasAutoCrossfadeIn, Is.True);
        Assert.That(envB.EffectiveFadeInSeconds, Is.EqualTo(1.0).Within(0.001));
        Assert.That(envB.FadeInCurve, Is.EqualTo(EditorFadeCurve.EqualPower));

        float gA = EditorAudioEnvelopeCalculator.EvaluateGainAtTime(a, envA, 3.5);
        float gB = EditorAudioEnvelopeCalculator.EvaluateGainAtTime(b, envB, 3.5);
        Assert.That((gA * gA) + (gB * gB), Is.EqualTo(1.0).Within(1e-4));

        // Verify per-sample mixing ramps cleanly from 0 -> 1 on FadeIn.
        EditorClip fadeClip = a with { FadeInSeconds = 1.0, FadeCurve = EditorFadeCurve.Linear };
        ResolvedAudioClipEnvelope fadeEnv = EditorAudioEnvelopeCalculator.ResolveClipEnvelope(fadeClip, [fadeClip]);
        var src = new float[200 * 2];
        Array.Fill(src, 1.0f);
        var dst = new float[200 * 2];
        EditorTimelineAudioMixer.MixEnvelopedStereo(src, 200, dst, 0, 200, fadeClip, fadeEnv, 0.0, sampleRate: 1000, transportRate: 1.0);
        Assert.That(dst[0], Is.LessThan(0.01f));
        Assert.That(dst[199 * 2], Is.EqualTo(0.199f).Within(0.01f));
    }

    [TestCase(0.25)]
    [TestCase(0.5)]
    [TestCase(1.0)]
    [TestCase(1.5)]
    [TestCase(2.0)]
    [TestCase(4.0)]
    public void StereoWsolaTimeStretcher_PreservesSinePitchAndStereoBalanceAcrossAllTempos(double tempo)
    {
        const int sampleRate = 48000;
        const double targetHz = 440.0;
        const double durationSeconds = 1.5;
        int sourceFrames = (int)(sampleRate * durationSeconds);

        var input = new float[sourceFrames * 2];
        for (int f = 0; f < sourceFrames; f++)
        {
            float sample = MathF.Sin((float)(2.0 * Math.PI * targetHz * f / sampleRate));
            input[f * 2] = sample * 0.8f;       // Left channel
            input[(f * 2) + 1] = sample * 0.4f; // Right channel (exact 2:1 stereo ratio)
        }

        float[] stretched = StereoWsolaTimeStretcher.ProcessBatch(input, sampleRate, tempo);
        int outFrames = stretched.Length / 2;
        int expectedFrames = (int)Math.Round(sourceFrames / tempo);

        Assert.That(outFrames, Is.GreaterThan((int)(expectedFrames * 0.85)));
        Assert.That(outFrames, Is.LessThanOrEqualTo((int)(expectedFrames * 1.05)));

        // Verify zero NaN/Infinity and bounded amplitude.
        double leftSq = 0.0;
        double rightSq = 0.0;
        int startMeasure = Math.Min(outFrames / 5, 4800);
        int endMeasure = Math.Max(startMeasure + 1000, outFrames - Math.Min(outFrames / 5, 4800));
        endMeasure = Math.Min(endMeasure, outFrames - 1);

        int risingCrossings = 0;
        for (int f = startMeasure; f < endMeasure; f++)
        {
            float l = stretched[f * 2];
            float r = stretched[(f * 2) + 1];
            Assert.That(float.IsFinite(l) && float.IsFinite(r), Is.True);
            Assert.That(MathF.Abs(l), Is.LessThanOrEqualTo(1.25f));
            leftSq += l * l;
            rightSq += r * r;

            float prevL = stretched[(f - 1) * 2];
            if (prevL <= 0.0f && l > 0.0f)
            {
                risingCrossings++;
            }
        }

        double measuredSeconds = (endMeasure - startMeasure) / (double)sampleRate;
        double measuredHz = risingCrossings / measuredSeconds;

        // True pitch preservation: frequency must remain ~440 Hz regardless of 0.25x..4.0x tempo!
        Assert.That(measuredHz, Is.EqualTo(targetHz).Within(targetHz * 0.03),
            $"Tempo {tempo}x shifted pitch to {measuredHz:0.1} Hz instead of preserving {targetHz} Hz.");

        // Stereo balance (L:R RMS ratio ~= 2.0) must stay coherent.
        double rmsRatio = Math.Sqrt(leftSq / Math.Max(1e-9, rightSq));
        Assert.That(rmsRatio, Is.EqualTo(2.0).Within(0.08));
    }

    [Test]
    public void CommandEngine_BulkTransitionsAudioCrossfadeCornerDragAndUndo_WorkDeterministically()
    {
        var engine = new EditorTimelineCommandEngine();
        EditorClip v1 = CreateVideoClip("v1", start: 0.0, dur: 3.0) with { TransitionOut = new EditorClipTransition(EditorTransitionKind.FadeToBlack, 0.5) };
        EditorClip v2 = CreateVideoClip("v2", start: 3.0, dur: 3.0);
        EditorClip v3 = CreateVideoClip("v3", start: 6.0, dur: 3.0);
        engine.AddClip(v1);
        engine.AddClip(v2);
        engine.AddClip(v3);

        // 1. Apply Transition to All Cuts on Track (single Undo step).
        int undoBefore = engine.UndoCount;
        EditorCommandResult applyRes = engine.ApplyTransitionToTrackCuts("track-v1", EditorTransitionKind.SlideLeft, 0.45);
        Assert.That(applyRes.Succeeded, Is.True);
        Assert.That(engine.UndoCount, Is.EqualTo(undoBefore + 1));

        EditorClip v1After = engine.CurrentDocument.Clips.Single(c => c.Id == "v1");
        EditorClip v2After = engine.CurrentDocument.Clips.Single(c => c.Id == "v2");
        EditorClip v3After = engine.CurrentDocument.Clips.Single(c => c.Id == "v3");
        Assert.That(v1After.TransitionOut, Is.Null, "Conflicting outgoing transition must be cleared on interior cut");
        Assert.That(v2After.EffectiveTransitionIn.Kind, Is.EqualTo(EditorTransitionKind.SlideLeft));
        Assert.That(v3After.EffectiveTransitionIn.Kind, Is.EqualTo(EditorTransitionKind.SlideLeft));

        // Undo reverts all 3 clips in 1 step.
        Assert.That(engine.Undo().Succeeded, Is.True);
        Assert.That(engine.CurrentDocument.Clips.Single(c => c.Id == "v2").TransitionIn, Is.Null);

        // 2. Corner Fade Drag auto-promotes None -> Crossfade and clears at 0s in 1 Undo step.
        engine.BeginLiveClipEdit();
        Assert.That(engine.SetClipCornerFadeDuration("v2", isLeftEdge: true, requestedDurationSeconds: 0.35, livePreview: true).Succeeded, Is.True);
        Assert.That(engine.CurrentDocument.Clips.Single(c => c.Id == "v2").EffectiveTransitionIn.Kind, Is.EqualTo(EditorTransitionKind.Crossfade));
        Assert.That(engine.CommitLiveClipEdit().Succeeded, Is.True);

        Assert.That(engine.SetClipCornerFadeDuration("v2", isLeftEdge: true, requestedDurationSeconds: 0.0, livePreview: false).Succeeded, Is.True);
        Assert.That(engine.CurrentDocument.Clips.Single(c => c.Id == "v2").TransitionIn, Is.Null);

        // 3. Beat-preserving Handle Audio Crossfade preserves audio sync without shifting video.
        EditorClip a1 = CreateAudioClip("a1", start: 0.0, dur: 3.0, sourceIn: 1.0, sourceOut: 4.0, sourceTotal: 10.0);
        EditorClip a2 = CreateAudioClip("a2", start: 3.0, dur: 3.0, sourceIn: 2.0, sourceOut: 5.0, sourceTotal: 10.0);
        engine.AddClip(a1);
        engine.AddClip(a2);

        EditorCommandResult xfRes = engine.ApplyAudioCrossfadeOnTrack("track-a1", durationSeconds: 0.4);
        Assert.That(xfRes.Succeeded, Is.True);
        EditorClip a1Xf = engine.CurrentDocument.Clips.Single(c => c.Id == "a1");
        EditorClip a2Xf = engine.CurrentDocument.Clips.Single(c => c.Id == "a2");

        Assert.That(a1Xf.TimelineEndSeconds, Is.EqualTo(3.2).Within(0.001));
        Assert.That(a2Xf.TimelineStartSeconds, Is.EqualTo(2.8).Within(0.001));
        // Content sync invariant: at timeline t=3.0s, a2Xf must STILL map to exact SourceIn=2.0s!
        Assert.That(a2Xf.MapTimelineToSourceSeconds(3.0), Is.EqualTo(2.0).Within(0.001));

        // 4. Zero-handle audio crossfade falls back safely to micro-fades without invalid source bounds.
        EditorClip aNoHandle1 = CreateAudioClip("anh1", start: 10.0, dur: 2.0, sourceIn: 0.0, sourceOut: 2.0, sourceTotal: 2.0);
        EditorClip aNoHandle2 = CreateAudioClip("anh2", start: 12.0, dur: 2.0, sourceIn: 0.0, sourceOut: 2.0, sourceTotal: 2.0);
        engine.AddClip(aNoHandle1);
        engine.AddClip(aNoHandle2);

        EditorCommandResult microRes = engine.ApplyAudioCrossfadeOnTrack("track-a1", durationSeconds: 0.4, targetClipId: "anh1");
        Assert.That(microRes.Succeeded, Is.True);
        Assert.That(engine.CurrentDocument.Clips.Single(c => c.Id == "anh1").FadeOutSeconds, Is.GreaterThan(0.01));
        Assert.That(engine.CurrentDocument.Clips.Single(c => c.Id == "anh2").FadeInSeconds, Is.GreaterThan(0.01));
    }

    [Test]
    public void ProjectSerializationAndValidator_BackwardCompatibleV2AndRejectsInvalidFadeCurve()
    {
        EditorTimelineDocument starter = EditorTimelineDocument.CreateStarter("Stage3CTest");
        EditorClip clip = CreateAudioClip("aud-1", start: 0.0, dur: 5.0, sourceIn: 0.0, sourceOut: 5.0, sourceTotal: 10.0) with
        {
            FadeInSeconds = 0.5,
            FadeOutSeconds = 0.75,
            FadeCurve = EditorFadeCurve.EqualPower
        };
        EditorTimelineDocument doc = starter with { Clips = [clip] };

        var validator = new EditorTimelineValidator();
        Assert.That(validator.ValidateDocument(doc).IsValid, Is.True);

        string json = JsonSerializer.Serialize(doc);
        Assert.That(json, Does.Contain("\"fade_curve\""));

        // Strip "fade_curve" to simulate loading a legacy Stage 3A/3B .rkmproj v2.0 file.
        string legacyJson = json.Replace("\"fade_curve\":1,", string.Empty).Replace(",\"fade_curve\":1", string.Empty);
        EditorTimelineDocument? restoredLegacy = JsonSerializer.Deserialize<EditorTimelineDocument>(legacyJson);
        Assert.That(restoredLegacy, Is.Not.Null);
        Assert.That(restoredLegacy!.Clips[0].FadeCurve, Is.EqualTo(EditorFadeCurve.SmoothSCurve));
        Assert.That(validator.ValidateDocument(restoredLegacy).IsValid, Is.True);

        // Invalid enum value must be rejected defensively.
        EditorTimelineDocument invalidDoc = starter with
        {
            Clips = [clip with { FadeCurve = (EditorFadeCurve)999 }]
        };
        Assert.That(validator.ValidateDocument(invalidDoc).IsValid, Is.False);
    }

    [Test]
    public void StereoWsolaTimeStretcher_StreamingReadCursorTracksSourceTimeWithoutFalseSeekResets()
    {
        const int sampleRate = 48000;
        const double tempo = 1.5;
        var stretcher = new StereoWsolaTimeStretcher(sampleRate);
        stretcher.SetTempo(tempo);
        stretcher.Reset(sourceCursorSeconds: 2.0);

        var feed = new float[2048 * 2];
        for (int i = 0; i < 2048; i++)
        {
            float v = MathF.Sin((float)(2.0 * Math.PI * 330.0 * i / sampleRate));
            feed[i * 2] = v;
            feed[(i * 2) + 1] = v;
        }

        // Push 10 blocks (~0.42s of source) and read 20ms chunks (960 frames) repeatedly.
        var readBuf = new float[960 * 2];
        double expectedSource = 2.0;
        for (int block = 0; block < 8; block++)
        {
            while (stretcher.AvailableOutputFrames < 960)
            {
                stretcher.PushSourceFrames(feed, 2048);
            }

            int read = stretcher.ReadOutputFrames(readBuf, 960);
            Assert.That(read, Is.EqualTo(960));
            expectedSource += (960.0 / sampleRate) * tempo;
            Assert.That(stretcher.CurrentReadSourceSeconds, Is.EqualTo(expectedSource).Within(0.0001));
        }
    }

    [Test]
    public void CommandEngine_TrimShorterClampsAudioFadeDurationsSafely()
    {
        var engine = new EditorTimelineCommandEngine();
        EditorClip audio = CreateAudioClip("aud-trim", start: 0.0, dur: 6.0, sourceIn: 0.0, sourceOut: 6.0, sourceTotal: 10.0) with
        {
            FadeInSeconds = 2.5,
            FadeOutSeconds = 2.5
        };
        engine.AddClip(audio);

        EditorCommandResult trimRes = engine.TrimClipRight("aud-trim", requestedEndSeconds: 2.0, snapEnabled: false, snapThresholdSeconds: 0.1, playheadSeconds: 0.0, applyRipple: false);
        Assert.That(trimRes.Succeeded, Is.True);

        EditorClip trimmed = engine.CurrentDocument.Clips.Single(c => c.Id == "aud-trim");
        Assert.That(trimmed.DurationSeconds, Is.EqualTo(2.0).Within(0.001));
        Assert.That(trimmed.FadeInSeconds, Is.LessThanOrEqualTo(1.0 + 0.001));
        Assert.That(trimmed.FadeOutSeconds, Is.LessThanOrEqualTo(1.0 + 0.001));
    }

    private static EditorClip CreateVideoClip(
        string id,
        double start,
        double dur,
        double sourceIn = 0.0,
        double? sourceOut = null,
        double? sourceTotal = null) =>
        new(
            Id: id,
            TrackId: "track-v1",
            DisplayName: id,
            Kind: EditorClipKind.Video,
            SourceFilePath: @"C:\Media\clip.mp4",
            TimelineStartSeconds: start,
            DurationSeconds: dur,
            SourceInSeconds: sourceIn,
            SourceOutSeconds: sourceOut ?? (sourceIn + dur),
            SourceTotalDurationSeconds: sourceTotal ?? (sourceIn + dur + 2.0),
            HasAudioStream: true);

    private static EditorClip CreateAudioClip(
        string id,
        double start,
        double dur,
        double sourceIn,
        double sourceOut,
        double sourceTotal) =>
        new(
            Id: id,
            TrackId: "track-a1",
            DisplayName: id,
            Kind: EditorClipKind.Audio,
            SourceFilePath: @"C:\Media\track.mp3",
            TimelineStartSeconds: start,
            DurationSeconds: dur,
            SourceInSeconds: sourceIn,
            SourceOutSeconds: sourceOut,
            SourceTotalDurationSeconds: sourceTotal,
            HasAudioStream: true);

    private static SKImage CreateSolidImage(int w, int h, SKColor color)
    {
        var info = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
        using SKSurface surf = SKSurface.Create(info)!;
        surf.Canvas.Clear(color);
        return surf.Snapshot();
    }

    private static SKBitmap RenderTransitionToBitmap(
        int w,
        int h,
        SKImage? outgoing,
        SKImage? incoming,
        EditorTransitionKind kind,
        double progress,
        bool isTextTrack,
        SKColor background)
    {
        var info = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
        var bmp = new SKBitmap(info);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(background);
        SkiaTimelineFrameCompositor.RenderTransitionComposite(
            canvas,
            outgoing,
            incoming,
            w,
            h,
            kind,
            progress,
            isTextTrack,
            NearestSampling);
        canvas.Flush();
        return bmp;
    }
}
