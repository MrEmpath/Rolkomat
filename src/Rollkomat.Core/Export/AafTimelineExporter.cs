using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Rollkomat.Core.Configuration;
using Rollkomat.Core.Domain;
using Rollkomat.Core.Domain.Assembly;
using Rollkomat.Core.Domain.Export;
using Rollkomat.Core.Media;

namespace Rollkomat.Core.Export;

/// <summary>
/// Local companion bridge client invoking tools/aaf_bridge.py inside the configured Python/.venv runtime
/// using ProcessStartInfo.ArgumentList to generate external-link VEGAS Pro 19-compatible .aaf timelines.
/// </summary>
public sealed class AafTimelineExporter
{
    private static readonly TimeSpan BridgeTimeout = TimeSpan.FromSeconds(60);
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private readonly string _configuredPythonPath;
    private readonly string _configuredBridgeScriptPath;

    public AafTimelineExporter(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _configuredPythonPath = string.IsNullOrWhiteSpace(settings.PythonExecutablePath)
            ? ".venv\\Scripts\\python.exe"
            : settings.PythonExecutablePath.Trim();
        _configuredBridgeScriptPath = string.IsNullOrWhiteSpace(settings.AafBridgeScriptPath)
            ? "tools\\aaf_bridge.py"
            : settings.AafBridgeScriptPath.Trim();
    }

    public AafTimelineExporter(string pythonExecutablePath, string bridgeScriptPath)
    {
        _configuredPythonPath = string.IsNullOrWhiteSpace(pythonExecutablePath)
            ? ".venv\\Scripts\\python.exe"
            : pythonExecutablePath.Trim();
        _configuredBridgeScriptPath = string.IsNullOrWhiteSpace(bridgeScriptPath)
            ? "tools\\aaf_bridge.py"
            : bridgeScriptPath.Trim();
    }

    /// <summary>
    /// Verifies Python and pyaaf2 availability by calling tools/aaf_bridge.py --check via ArgumentList.
    /// </summary>
    public async Task<AafEnvironmentCheckResult> CheckEnvironmentAsync(CancellationToken cancellationToken)
    {
        string resolvedScript = ResolveCompanionPath(_configuredBridgeScriptPath);
        if (!File.Exists(resolvedScript))
        {
            return new AafEnvironmentCheckResult(
                IsAvailable: false,
                PythonExecutablePath: ResolveCompanionPath(_configuredPythonPath),
                BridgeScriptPath: resolvedScript,
                Pyaaf2Version: null,
                Message: $"AAF bridge script was not found at '{resolvedScript}'. Verify 'AafBridgeScriptPath' in appsettings.json.");
        }

        string resolvedPython = ResolveCompanionPath(_configuredPythonPath);
        if (Path.IsPathFullyQualified(resolvedPython) && !File.Exists(resolvedPython))
        {
            return new AafEnvironmentCheckResult(
                IsAvailable: false,
                PythonExecutablePath: resolvedPython,
                BridgeScriptPath: resolvedScript,
                Pyaaf2Version: null,
                Message: $"Python runtime not found at '{resolvedPython}'. Run 'powershell -ExecutionPolicy Bypass -File .\\scripts\\setup-tools.ps1' to create .venv with pyaaf2, or use FCP7 XML (.xml) / VEGAS Text EDL (.txt).");
        }

        try
        {
            (int exitCode, string stdout, string stderr) = await RunPythonBridgeAsync(
                resolvedPython,
                [resolvedScript, "--check"],
                cancellationToken);

            if (exitCode == 0)
            {
                string? version = TryReadJsonString(stdout, "version");
                return new AafEnvironmentCheckResult(
                    IsAvailable: true,
                    PythonExecutablePath: resolvedPython,
                    BridgeScriptPath: resolvedScript,
                    Pyaaf2Version: version ?? "installed",
                    Message: $"AAF export ready: pyaaf2 {version ?? "(unknown version)"} detected via '{resolvedPython}'.");
            }

            string detail = TryReadJsonString(stderr, "message") ?? Truncate(stderr, 200);
            return new AafEnvironmentCheckResult(
                IsAvailable: false,
                PythonExecutablePath: resolvedPython,
                BridgeScriptPath: resolvedScript,
                Pyaaf2Version: null,
                Message: $"pyaaf2 check failed: {detail}. Run 'powershell -ExecutionPolicy Bypass -File .\\scripts\\setup-tools.ps1' to install pyaaf2.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new AafEnvironmentCheckResult(
                IsAvailable: false,
                PythonExecutablePath: resolvedPython,
                BridgeScriptPath: resolvedScript,
                Pyaaf2Version: null,
                Message: $"Could not run Python AAF check: {ex.Message} Run '.\\scripts\\setup-tools.ps1' or export as XML / VEGAS Text EDL.");
        }
    }

    /// <summary>
    /// Serializes <paramref name="prepared"/> to a temporary manifest under %TEMP%\Rollkomat\ and invokes
    /// tools/aaf_bridge.py --export via ArgumentList to build an external-link .aaf file.
    /// </summary>
    public async Task<TimelineExportResult> ExportAsync(
        PreparedTimelineExport prepared,
        string outputFilePath,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(prepared);

        AafEnvironmentCheckResult envCheck = await CheckEnvironmentAsync(cancellationToken);
        if (!envCheck.IsAvailable)
        {
            throw new InvalidOperationException(envCheck.Message);
        }

        string tempDir = Path.Combine(Path.GetTempPath(), "Rollkomat", $"aaf-export-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            (_, _, int fpsNum, int fpsDen) = ExportTimecodeHelper.GetRateDescriptor(prepared.FrameRate);

            var manifestPayload = new
            {
                project_name = prepared.ProjectName,
                width = prepared.TargetWidth,
                height = prepared.TargetHeight,
                fps_num = fpsNum,
                fps_den = fpsDen,
                mute_original_clip_audio = prepared.MuteOriginalClipAudio,
                slots = prepared.Slots.Select(s => new
                {
                    export_index = s.ExportIndex,
                    file_path = Path.GetFullPath(s.OriginalSlot.AssetFilePath.Trim()),
                    display_name = s.OriginalSlot.AssetDisplayName,
                    is_still_image = s.OriginalSlot.AssetKind == WorkspaceAssetKind.StillImage,
                    has_audio_stream = s.HasAudioStream,
                    timeline_start_seconds = s.TimelineStartSeconds,
                    timeline_end_seconds = s.TimelineEndSeconds,
                    source_in_seconds = s.SourceInSeconds,
                    source_out_seconds = s.SourceOutSeconds,
                    source_total_duration_seconds = s.SourceTotalDurationSeconds
                }).ToArray(),
                audio_track = !string.IsNullOrWhiteSpace(prepared.AudioTrackPath) && prepared.AudioPlayDurationSeconds > 0.05
                    ? new
                    {
                        file_path = Path.GetFullPath(prepared.AudioTrackPath.Trim()),
                        start_offset_seconds = prepared.AudioStartOffsetSeconds,
                        play_duration_seconds = prepared.AudioPlayDurationSeconds,
                        total_duration_seconds = prepared.AudioTotalDurationSeconds
                    }
                    : null
            };

            string manifestPath = Path.Combine(tempDir, "manifest.json");
            string json = JsonSerializer.Serialize(manifestPayload, new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(manifestPath, json, Utf8NoBom, cancellationToken);

            string normalizedOutput = Path.GetFullPath(outputFilePath.Trim());
            string[] args =
            [
                envCheck.BridgeScriptPath,
                "--export",
                "--manifest", manifestPath,
                "--output", normalizedOutput
            ];

            (int exitCode, string stdout, string stderr) = await RunPythonBridgeAsync(
                envCheck.PythonExecutablePath,
                args,
                cancellationToken);

            if (exitCode != 0)
            {
                string errDetail = TryReadJsonString(stderr, "message") ?? Truncate(stderr, 300);
                throw new InvalidOperationException($"Python AAF bridge failed (exit code {exitCode}): {errDetail}");
            }

            if (!File.Exists(normalizedOutput))
            {
                throw new InvalidOperationException("Python AAF bridge exited cleanly but did not create the output .aaf file.");
            }

            int exportedVideo = TryReadJsonInt(stdout, "video_events") ?? prepared.Slots.Count;
            int exportedClipAudio = TryReadJsonInt(stdout, "clip_audio_events") ?? 0;
            bool includedMusic = TryReadJsonBool(stdout, "included_music") ?? false;

            var warnings = new List<string>(prepared.PreExportWarnings);
            foreach (string bridgeWarn in TryReadJsonStringArray(stdout, "warnings"))
            {
                warnings.Add(bridgeWarn);
            }

            if (includedMusic)
            {
                warnings.Add(
                    "VEGAS Pro 19 AAF note: Some VEGAS Pro 19 builds handle compressed .mp3 audio links less reliably in AAF than in FCP7 XML (.xml) or VEGAS Text EDL (.txt). If the music track does not auto-link on AAF import, relink the .mp3 in VEGAS or export to XML/VEGAS Text EDL.");
            }

            warnings.Add(
                "VEGAS Pro 19 tip: Import via File -> Import -> AAF (*.aaf). External media links are used so original 4K/HD footage is never duplicated or modified.");

            string summary =
                $"Exported external-link AAF (.aaf via pyaaf2 {envCheck.Pyaaf2Version}): {exportedVideo} video/still event(s), " +
                $"{exportedClipAudio} clip audio event(s) ({(prepared.MuteOriginalClipAudio ? "muted" : "active")}), " +
                $"{(includedMusic ? "1 .mp3 music track" : "no music track")}.";

            return new TimelineExportResult(
                OutputFilePath: normalizedOutput,
                Format: ExportFormat.Aaf,
                ExportedSlotCount: exportedVideo,
                ExportedClipAudioCount: exportedClipAudio,
                IncludedMusicTrack: includedMusic,
                TotalDurationSeconds: prepared.TotalTimelineDurationSeconds,
                Warnings: warnings,
                SummaryMessage: summary);
        }
        finally
        {
            FfmpegPreviewRenderService.SafeDeleteDirectory(tempDir);
        }
    }

    /// <summary>
    /// Resolves a configured relative companion tool path (e.g. .venv\Scripts\python.exe or tools\aaf_bridge.py)
    /// across the current directory, AppContext.BaseDirectory, and ancestor repository folders (such as when
    /// running from bin\Debug\net10.0-windows inside Visual Studio 2026).
    /// </summary>
    internal static string ResolveCompanionPath(string configuredPath)
    {
        string trimmed = configuredPath?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmed) || trimmed.Any(char.IsControl))
        {
            throw new ArgumentException("Configured companion tool path is empty or contains invalid control characters.", nameof(configuredPath));
        }

        string[] segments = trimmed.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(seg => seg == ".."))
        {
            throw new ArgumentException("Configured companion tool path must not contain parent directory traversal ('..').", nameof(configuredPath));
        }

        if (Path.IsPathFullyQualified(trimmed))
        {
            return Path.GetFullPath(trimmed);
        }

        // Bare command name (such as "python") without directory separators should resolve via PATH.
        if (!trimmed.Contains('\\') && !trimmed.Contains('/'))
        {
            return trimmed;
        }

        string[] probeRoots = [Environment.CurrentDirectory, AppContext.BaseDirectory];
        foreach (string root in probeRoots)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            var dir = new DirectoryInfo(Path.GetFullPath(root));
            for (int depth = 0; depth < 7 && dir is not null; depth++)
            {
                string candidate = Path.GetFullPath(Path.Combine(dir.FullName, trimmed));
                if (File.Exists(candidate))
                {
                    return candidate;
                }

                dir = dir.Parent;
            }
        }

        return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, trimmed));
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunPythonBridgeAsync(
        string pythonExecutable,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = pythonExecutable,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        // Ensure Python writes UTF-8 JSON regardless of Windows console codepage.
        startInfo.Environment["PYTHONIOENCODING"] = "utf-8";

        foreach (string arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = startInfo };

        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException($"Failed to launch Python executable '{pythonExecutable}'.");
            }
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException(
                $"Could not execute Python runtime '{pythonExecutable}'. Run '.\\scripts\\setup-tools.ps1' to set up .venv with pyaaf2.",
                ex);
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linkedCts.CancelAfter(BridgeTimeout);

        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(linkedCts.Token);
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(linkedCts.Token);

        try
        {
            await process.WaitForExitAsync(linkedCts.Token);
            string stdout = await stdoutTask;
            string stderr = await stderrTask;
            return (process.ExitCode, stdout, stderr);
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

            // Observe cancelled pipe tasks so they never raise UnobservedTaskException.
            _ = stdoutTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            _ = stderrTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);

            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            throw new TimeoutException($"Python AAF bridge timed out after {BridgeTimeout.TotalSeconds:0} seconds.");
        }
    }

    private static string? TryReadJsonString(string json, string propertyName)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty(propertyName, out JsonElement prop) &&
                prop.ValueKind == JsonValueKind.String)
            {
                return prop.GetString()?.Trim();
            }
        }
        catch (JsonException) { }
        return null;
    }

    private static int? TryReadJsonInt(string json, string propertyName)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty(propertyName, out JsonElement prop) &&
                prop.ValueKind == JsonValueKind.Number &&
                prop.TryGetInt32(out int val))
            {
                return val;
            }
        }
        catch (JsonException) { }
        return null;
    }

    private static bool? TryReadJsonBool(string json, string propertyName)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty(propertyName, out JsonElement prop) &&
                (prop.ValueKind == JsonValueKind.True || prop.ValueKind == JsonValueKind.False))
            {
                return prop.GetBoolean();
            }
        }
        catch (JsonException) { }
        return null;
    }

    private static IReadOnlyList<string> TryReadJsonStringArray(string json, string propertyName)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(json)) return result;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty(propertyName, out JsonElement prop) &&
                prop.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in prop.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                    {
                        result.Add(item.GetString()!.Trim());
                    }
                }
            }
        }
        catch (JsonException) { }
        return result;
    }

    private static string Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return "No diagnostic output.";
        string clean = value.Trim();
        return clean.Length <= maxLength ? clean : clean[..maxLength] + "...";
    }
}
