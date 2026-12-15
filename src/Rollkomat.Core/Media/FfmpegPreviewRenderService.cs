using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Rollkomat.Core.Domain.Assembly;
using Rollkomat.Core.Validation;

namespace Rollkomat.Core.Media;

/// <summary>
/// Read-only FFmpeg preview renderer that assembles lightweight 540p temporary .mp4 previews
/// under %TEMP%\Rollkomat\preview-&lt;guid&gt; using per-slot normalized segments + concat demuxer.
/// Rendering per slot guarantees clean cancellation, accurate progress reporting, and zero path-escaping issues
/// with spaces or Polish diacritics in original Windows filenames.
/// </summary>
public sealed class FfmpegPreviewRenderService : IPreviewRenderService
{
    private static readonly TimeSpan PerStepTimeout = TimeSpan.FromSeconds(90);
    private readonly string _ffmpegPath;
    private readonly ReelProjectValidator _validator;

    public FfmpegPreviewRenderService(string ffmpegPath = "ffmpeg", ReelProjectValidator? validator = null)
    {
        _ffmpegPath = string.IsNullOrWhiteSpace(ffmpegPath) ? "ffmpeg" : ffmpegPath.Trim();
        _validator = validator ?? new ReelProjectValidator();
    }

    /// <inheritdoc />
    public async Task<PreviewRenderResult> RenderPreviewAsync(
        PreviewRenderRequest request,
        IProgress<ReelOperationProgress>? progress,
        CancellationToken cancellationToken)
    {
        // Validate syntax, ranges, enums, and path safety first; per-slot disk existence is checked inside the loop
        // so missing/corrupted files throw PreviewSlotRenderException with exact file diagnostics.
        ValidationResult validation = _validator.ValidatePreviewRequest(request, requireExistingPaths: false);
        if (!validation.IsValid)
        {
            throw new ArgumentException(string.Join(" ", validation.Errors), nameof(request));
        }

        string tempDir = Path.Combine(Path.GetTempPath(), "Rollkomat", $"preview-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            (int width, int height) = ReelFormatCatalog.GetPreviewDimensions(request.Orientation);
            double requestedFps = ReelFormatCatalog.ToFramesPerSecond(request.FrameRate);
            // Cap preview frame rate at 30 fps for snappy local rendering while preserving smooth playback.
            string previewFpsExpr = requestedFps > 30.5 ? "30" : ReelFormatCatalog.ToFfmpegRateString(request.FrameRate);

            string baseVideoFilter = BuildVideoFilter(width, height, request.ScalingMode, previewFpsExpr);
            var segmentFileNames = new List<string>(request.TimelineSlots.Count);
            double totalDuration = 0.0;

            for (int i = 0; i < request.TimelineSlots.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                TimelineSlot slot = request.TimelineSlots[i];
                double slotDuration = Math.Max(0.1, slot.DurationSeconds);
                totalDuration += slotDuration;

                string segmentName = $"seg_{i + 1:D4}.mp4";
                string segmentPath = Path.Combine(tempDir, segmentName);

                double pct = Math.Round(((double)i / (request.TimelineSlots.Count + 1)) * 100.0, 1);
                progress?.Report(new ReelOperationProgress(
                    pct,
                    $"Rendering preview slot {i + 1}/{request.TimelineSlots.Count}: {slot.AssetDisplayName} ({slotDuration:0.##}s)..."));

                if (!File.Exists(slot.AssetFilePath))
                {
                    throw new PreviewSlotRenderException(
                        slot.SlotIndex,
                        slot.AssetDisplayName,
                        slot.AssetFilePath,
                        slot.IsLocked,
                        "Source file does not exist on disk.");
                }

                try
                {
                    await RenderSlotSegmentAsync(
                        slot,
                        slotDuration,
                        baseVideoFilter,
                        muteOriginalClipAudio: request.MuteOriginalClipAudio,
                        segmentPath,
                        cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (PreviewSlotRenderException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    throw new PreviewSlotRenderException(
                        slot.SlotIndex,
                        slot.AssetDisplayName,
                        slot.AssetFilePath,
                        slot.IsLocked,
                        ex.Message,
                        ex);
                }

                segmentFileNames.Add(segmentName);
            }

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new ReelOperationProgress(92.0, "Muxing preview timeline and audio track..."));

            string concatListPath = Path.Combine(tempDir, "concat_list.txt");
            var concatBuilder = new StringBuilder();
            foreach (string segName in segmentFileNames)
            {
                // Local relative ASCII filenames eliminate any special-character escaping bugs in FFmpeg concat.
                concatBuilder.Append("file '").Append(segName).AppendLine("'");
            }

            await File.WriteAllTextAsync(concatListPath, concatBuilder.ToString(), new UTF8Encoding(false), cancellationToken);

            string outputPreviewPath = Path.Combine(tempDir, "preview.mp4");
            bool hasMusicTrack = !string.IsNullOrWhiteSpace(request.AudioTrackPath) && File.Exists(request.AudioTrackPath);

            await MuxPreviewAsync(
                concatListPath,
                outputPreviewPath,
                totalDuration,
                request.MuteOriginalClipAudio,
                hasMusicTrack ? request.AudioTrackPath : null,
                request.AudioStartOffsetSeconds,
                cancellationToken);

            // Clean up intermediate segment files now that preview.mp4 is finalized.
            CleanupIntermediateFiles(tempDir, outputPreviewPath);

            progress?.Report(new ReelOperationProgress(100.0, $"Preview ready ({totalDuration:0.##}s)."));
            return new PreviewRenderResult(outputPreviewPath, tempDir, Math.Round(totalDuration, 3));
        }
        catch (Exception)
        {
            SafeDeleteDirectory(tempDir);
            throw;
        }
    }

    internal static string BuildVideoFilter(int width, int height, FrameScalingMode scalingMode, string fpsExpr)
    {
        return scalingMode == FrameScalingMode.FitLetterbox
            ? $"scale={width}:{height}:force_original_aspect_ratio=decrease,pad={width}:{height}:(ow-iw)/2:(oh-ih)/2:black,setsar=1,fps={fpsExpr},format=yuv420p"
            : $"scale={width}:{height}:force_original_aspect_ratio=increase,crop={width}:{height},setsar=1,fps={fpsExpr},format=yuv420p";
    }

    private async Task RenderSlotSegmentAsync(
        TimelineSlot slot,
        double slotDuration,
        string baseVideoFilter,
        bool muteOriginalClipAudio,
        string outputSegmentPath,
        CancellationToken cancellationToken)
    {
        string durationText = slotDuration.ToString("0.###", CultureInfo.InvariantCulture);

        if (slot.AssetKind == WorkspaceAssetKind.StillImage)
        {
            var args = new List<string>
            {
                "-nostdin",
                "-hide_banner",
                "-loglevel", "error",
                "-loop", "1",
                "-i", slot.AssetFilePath
            };

            if (!muteOriginalClipAudio)
            {
                // Add silent stereo audio stream so concat matches video segments carrying original audio.
                args.AddRange(["-f", "lavfi", "-t", durationText, "-i", "anullsrc=channel_layout=stereo:sample_rate=44100"]);
            }

            args.AddRange([
                "-t", durationText,
                "-vf", baseVideoFilter,
                "-c:v", "libx264",
                "-preset", "ultrafast",
                "-crf", "28",
                "-pix_fmt", "yuv420p"
            ]);

            if (muteOriginalClipAudio)
            {
                args.Add("-an");
            }
            else
            {
                args.AddRange(["-map", "0:v:0", "-map", "1:a:0", "-c:a", "aac", "-b:a", "128k", "-ar", "44100", "-ac", "2", "-shortest"]);
            }

            args.AddRange(["-y", outputSegmentPath]);

            await RunFfmpegCheckedAsync(args, $"still image slot #{slot.SlotIndex}", cancellationToken);
            return;
        }

        // Source video clip (strictly read-only).
        double safeIn = double.IsFinite(slot.SourceInSeconds) && slot.SourceInSeconds > 0.0 ? slot.SourceInSeconds : 0.0;
        string startText = safeIn.ToString("0.###", CultureInfo.InvariantCulture);

        // When a short clip was intentionally placed in a longer slot, clone-pad the last frame so
        // preview timing and music alignment never drift behind TimelineSlots.
        double sourceSpan = Math.Max(0.1, slot.SourceOutSeconds - safeIn);
        string videoFilter = slotDuration > sourceSpan + 0.1
            ? $"{baseVideoFilter},tpad=stop_mode=clone:stop_duration={(slotDuration - sourceSpan + 0.25).ToString("0.###", CultureInfo.InvariantCulture)}"
            : baseVideoFilter;

        if (muteOriginalClipAudio)
        {
            string[] args =
            [
                "-nostdin",
                "-hide_banner",
                "-loglevel", "error",
                "-ss", startText,
                "-i", slot.AssetFilePath,
                "-t", durationText,
                "-vf", videoFilter,
                "-c:v", "libx264",
                "-preset", "ultrafast",
                "-crf", "28",
                "-pix_fmt", "yuv420p",
                "-an",
                "-y",
                outputSegmentPath
            ];

            await RunFfmpegCheckedAsync(args, $"video slot #{slot.SlotIndex}", cancellationToken);
        }
        else
        {
            // Require 0:a:0 explicitly (without '?') so video clips with no audio stream fail deterministically
            // and fall into the uniform anullsrc stereo fallback, keeping concat stream layouts identical.
            string[] withAudioArgs =
            [
                "-nostdin",
                "-hide_banner",
                "-loglevel", "error",
                "-ss", startText,
                "-i", slot.AssetFilePath,
                "-t", durationText,
                "-map", "0:v:0",
                "-map", "0:a:0",
                "-vf", videoFilter,
                "-af", "apad",
                "-c:v", "libx264",
                "-preset", "ultrafast",
                "-crf", "28",
                "-pix_fmt", "yuv420p",
                "-c:a", "aac",
                "-b:a", "128k",
                "-ar", "44100",
                "-ac", "2",
                "-y",
                outputSegmentPath
            ];

            (int exitCode, string stderr) = await RunFfmpegAsync(withAudioArgs, cancellationToken);
            if (exitCode != 0 || !File.Exists(outputSegmentPath))
            {
                string[] silentFallbackArgs =
                [
                    "-nostdin",
                    "-hide_banner",
                    "-loglevel", "error",
                    "-ss", startText,
                    "-i", slot.AssetFilePath,
                    "-f", "lavfi",
                    "-t", durationText,
                    "-i", "anullsrc=channel_layout=stereo:sample_rate=44100",
                    "-t", durationText,
                    "-map", "0:v:0",
                    "-map", "1:a:0",
                    "-vf", videoFilter,
                    "-c:v", "libx264",
                    "-preset", "ultrafast",
                    "-crf", "28",
                    "-pix_fmt", "yuv420p",
                    "-c:a", "aac",
                    "-b:a", "128k",
                    "-ar", "44100",
                    "-ac", "2",
                    "-y",
                    outputSegmentPath
                ];

                await RunFfmpegCheckedAsync(silentFallbackArgs, $"video slot #{slot.SlotIndex} ({Truncate(stderr, 120)})", cancellationToken);
            }
        }
    }

    private async Task MuxPreviewAsync(
        string concatListPath,
        string outputPreviewPath,
        double totalDuration,
        bool muteOriginalClipAudio,
        string? audioTrackPath,
        double audioStartOffsetSeconds,
        CancellationToken cancellationToken)
    {
        string durationText = totalDuration.ToString("0.###", CultureInfo.InvariantCulture);

        if (string.IsNullOrWhiteSpace(audioTrackPath))
        {
            string[] args =
            [
                "-nostdin",
                "-hide_banner",
                "-loglevel", "error",
                "-f", "concat",
                "-safe", "0",
                "-i", concatListPath,
                "-c", "copy",
                "-movflags", "+faststart",
                "-y",
                outputPreviewPath
            ];

            await RunFfmpegCheckedAsync(args, "final preview mux", cancellationToken);
            return;
        }

        double safeOffset = double.IsFinite(audioStartOffsetSeconds) && audioStartOffsetSeconds > 0.0
            ? audioStartOffsetSeconds
            : 0.0;
        string audioOffsetText = safeOffset.ToString("0.###", CultureInfo.InvariantCulture);

        if (muteOriginalClipAudio)
        {
            // Standard mode: video segments have no audio (-an), and the .mp3 soundtrack plays cleanly on top.
            // Omit -shortest so if the reel is slightly longer than the .mp3, trailing video still renders.
            string[] args =
            [
                "-nostdin",
                "-hide_banner",
                "-loglevel", "error",
                "-f", "concat",
                "-safe", "0",
                "-i", concatListPath,
                "-ss", audioOffsetText,
                "-i", audioTrackPath,
                "-t", durationText,
                "-map", "0:v:0",
                "-map", "1:a:0",
                "-c:v", "copy",
                "-c:a", "aac",
                "-b:a", "128k",
                "-movflags", "+faststart",
                "-y",
                outputPreviewPath
            ];

            await RunFfmpegCheckedAsync(args, "final preview audio mux", cancellationToken);
        }
        else
        {
            // Unmuted preview mode: blend preserved clip audio with the .mp3 soundtrack.
            string[] args =
            [
                "-nostdin",
                "-hide_banner",
                "-loglevel", "error",
                "-f", "concat",
                "-safe", "0",
                "-i", concatListPath,
                "-ss", audioOffsetText,
                "-i", audioTrackPath,
                "-t", durationText,
                "-filter_complex", "[0:a:0][1:a:0]amix=inputs=2:duration=first:dropout_transition=0[aout]",
                "-map", "0:v:0",
                "-map", "[aout]",
                "-c:v", "copy",
                "-c:a", "aac",
                "-b:a", "160k",
                "-movflags", "+faststart",
                "-y",
                outputPreviewPath
            ];

            (int exitCode, _) = await RunFfmpegAsync(args, cancellationToken);
            if (exitCode != 0 || !File.Exists(outputPreviewPath))
            {
                string[] fallbackArgs =
                [
                    "-nostdin",
                    "-hide_banner",
                    "-loglevel", "error",
                    "-f", "concat",
                    "-safe", "0",
                    "-i", concatListPath,
                    "-ss", audioOffsetText,
                    "-i", audioTrackPath,
                    "-t", durationText,
                    "-map", "0:v:0",
                    "-map", "1:a:0",
                    "-c:v", "copy",
                    "-c:a", "aac",
                    "-b:a", "128k",
                    "-movflags", "+faststart",
                    "-y",
                    outputPreviewPath
                ];

                await RunFfmpegCheckedAsync(fallbackArgs, "final preview music fallback mux", cancellationToken);
            }
        }
    }

    private async Task RunFfmpegCheckedAsync(
        IReadOnlyList<string> arguments,
        string stepDescription,
        CancellationToken cancellationToken)
    {
        (int exitCode, string stderr) = await RunFfmpegAsync(arguments, cancellationToken);
        if (exitCode != 0)
        {
            throw new InvalidOperationException(
                $"FFmpeg failed during {stepDescription} (exit code {exitCode}): {Truncate(stderr, 280)}");
        }
    }

    private async Task<(int ExitCode, string Stderr)> RunFfmpegAsync(
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = _ffmpegPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (string arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = startInfo };

        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException($"Failed to start FFmpeg executable '{_ffmpegPath}'.");
            }
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException(
                $"Could not execute '{_ffmpegPath}'. Verify FFmpeg is installed and available on PATH.",
                ex);
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linkedCts.CancelAfter(PerStepTimeout);

        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(linkedCts.Token);
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(linkedCts.Token);

        try
        {
            await process.WaitForExitAsync(linkedCts.Token);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception)
            {
                // Ignore concurrent exit.
            }

            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            throw new TimeoutException($"FFmpeg preview step timed out after {PerStepTimeout.TotalSeconds:0} seconds.");
        }

        _ = await stdoutTask;
        string stderr = await stderrTask;
        return (process.ExitCode, stderr);
    }

    private static void CleanupIntermediateFiles(string tempDir, string keepPreviewPath)
    {
        try
        {
            foreach (string file in Directory.EnumerateFiles(tempDir))
            {
                if (!string.Equals(file, keepPreviewPath, StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        File.Delete(file);
                    }
                    catch (IOException)
                    {
                        // Best-effort cleanup.
                    }
                }
            }
        }
        catch (Exception)
        {
            // Ignore transient temp enumeration issues.
        }
    }

    /// <summary>
    /// Best-effort cleanup helper strictly scoped to subdirectories under %TEMP%\Rollkomat\.
    /// Never deletes paths outside Rollkomat's dedicated temp folder. Returns true if deleted or already gone.
    /// </summary>
    public static bool SafeDeleteDirectory(string? tempDir)
    {
        if (string.IsNullOrWhiteSpace(tempDir))
        {
            return true;
        }

        try
        {
            string allowedRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "Rollkomat"))
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string fullTarget = Path.GetFullPath(tempDir);

            // Hard safety guard: never recursively delete any directory outside %TEMP%\Rollkomat\.
            if (!fullTarget.StartsWith(allowedRoot, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!Directory.Exists(fullTarget))
            {
                return true;
            }

            Directory.Delete(fullTarget, recursive: true);
            return true;
        }
        catch (Exception)
        {
            // Transient file handle lock (for example WPF MediaElement); caller may retry later.
            return false;
        }
    }

    private static string Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "No diagnostic output.";
        }

        string clean = value.Trim();
        return clean.Length <= maxLength ? clean : clean[..maxLength] + "...";
    }
}
