using Rollkomat.Core.Domain.Assembly;
using Rollkomat.Core.Domain.Scanning;
using Rollkomat.Core.Scanning;
using Rollkomat.Core.Validation;

namespace Rollkomat.Core.Assembly;

/// <summary>
/// Summary of importing files or folders into the Module 2 workspace (via dialogs or Windows Drag &amp; Drop).
/// </summary>
public sealed record WorkspaceImportResult(
    IReadOnlyList<LoadedWorkspaceAsset> AddedAssets,
    int DuplicateCount,
    int UnsupportedOrSkippedCount,
    int UnanalyzedVideoCount);

/// <summary>
/// Discovers, validates, deduplicates, and hydrates workspace video clips and still images strictly read-only.
/// Video clips without a Module 1 &lt;clip&gt;.rollkomat.json sidecar are returned with status
/// <see cref="WorkspaceAssetStatus.NotAnalyzed"/> so the UI can show them grayed-out and offer on-demand scanning.
/// </summary>
public sealed class WorkspaceAssetLoader
{
    private readonly SidecarJsonReader _sidecarReader;

    public WorkspaceAssetLoader(SidecarJsonReader sidecarReader)
    {
        _sidecarReader = sidecarReader ?? throw new ArgumentNullException(nameof(sidecarReader));
    }

    /// <summary>
    /// Expands an arbitrary mix of file and folder paths (for example from Drag &amp; Drop or file/folder pickers),
    /// skips duplicates already present in <paramref name="existingFilePaths"/>, and hydrates read-only metadata.
    /// </summary>
    public WorkspaceImportResult ImportPaths(
        IEnumerable<string> candidatePaths,
        IEnumerable<string> existingFilePaths,
        bool includeSubfolders = true,
        double defaultStillDurationSeconds = 3.0)
    {
        ArgumentNullException.ThrowIfNull(candidatePaths);
        ArgumentNullException.ThrowIfNull(existingFilePaths);

        var knownPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string existing in existingFilePaths)
        {
            if (TryNormalizeSafePath(existing, out string normalizedExisting))
            {
                knownPaths.Add(normalizedExisting);
            }
        }

        double safeStillDuration = double.IsFinite(defaultStillDurationSeconds)
            ? Math.Clamp(
                defaultStillDurationSeconds,
                ReelProjectValidator.MinStillDurationSeconds,
                ReelProjectValidator.MaxStillDurationSeconds)
            : 3.0;

        var discoveredFiles = new List<string>();
        int unsupportedCount = 0;

        foreach (string rawPath in candidatePaths)
        {
            if (!TryNormalizeSafePath(rawPath, out string normalized))
            {
                unsupportedCount++;
                continue;
            }

            if (Directory.Exists(normalized))
            {
                var options = new EnumerationOptions
                {
                    RecurseSubdirectories = includeSubfolders,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.Hidden | FileAttributes.System
                };

                foreach (string file in Directory.EnumerateFiles(normalized, "*", options))
                {
                    if (TryClassifyExtension(file, out _))
                    {
                        discoveredFiles.Add(file);
                    }
                }
            }
            else if (File.Exists(normalized))
            {
                if (TryClassifyExtension(normalized, out _))
                {
                    discoveredFiles.Add(normalized);
                }
                else
                {
                    unsupportedCount++;
                }
            }
            else
            {
                unsupportedCount++;
            }
        }

        discoveredFiles.Sort(StringComparer.OrdinalIgnoreCase);

        var added = new List<LoadedWorkspaceAsset>();
        int duplicateCount = 0;
        int unanalyzedCount = 0;

        foreach (string filePath in discoveredFiles)
        {
            if (!TryNormalizeSafePath(filePath, out string normalized))
            {
                unsupportedCount++;
                continue;
            }

            if (!knownPaths.Add(normalized))
            {
                duplicateCount++;
                continue;
            }

            if (!TryClassifyExtension(normalized, out WorkspaceAssetKind kind))
            {
                unsupportedCount++;
                continue;
            }

            var asset = new WorkspaceAsset(
                FilePath: normalized,
                Kind: kind,
                IsMustInclude: false,
                StillDurationSeconds: safeStillDuration,
                StillPlacement: StillImagePlacement.AutoByPrompt);

            LoadedWorkspaceAsset hydrated = HydrateAsset(asset, catalogId: string.Empty);
            if (hydrated.Status == WorkspaceAssetStatus.NotAnalyzed)
            {
                unanalyzedCount++;
            }

            added.Add(hydrated);
        }

        return new WorkspaceImportResult(added, duplicateCount, unsupportedCount, unanalyzedCount);
    }

    /// <summary>
    /// Hydrates a single <see cref="WorkspaceAsset"/> from disk and its paired Module 1 sidecar (if video).
    /// </summary>
    public LoadedWorkspaceAsset HydrateAsset(WorkspaceAsset asset, string catalogId = "")
    {
        ArgumentNullException.ThrowIfNull(asset);

        string path = asset.FilePath?.Trim() ?? string.Empty;
        if (!ReelProjectValidator.IsSafeAbsolutePath(path, out string pathReason))
        {
            return new LoadedWorkspaceAsset(
                catalogId,
                asset,
                WorkspaceAssetStatus.MissingOnDisk,
                Sidecar: null,
                StatusMessage: $"Invalid path: {pathReason}");
        }

        if (!File.Exists(path))
        {
            return new LoadedWorkspaceAsset(
                catalogId,
                asset,
                WorkspaceAssetStatus.MissingOnDisk,
                Sidecar: null,
                StatusMessage: "Missing on disk");
        }

        if (asset.Kind == WorkspaceAssetKind.StillImage)
        {
            return new LoadedWorkspaceAsset(
                catalogId,
                asset,
                WorkspaceAssetStatus.Ready,
                Sidecar: null,
                StatusMessage: "Ready (Still Image)");
        }

        string sidecarPath = VideoFileDiscoveryService.GetSidecarPath(path);
        if (!File.Exists(sidecarPath))
        {
            return new LoadedWorkspaceAsset(
                catalogId,
                asset with { IsMustInclude = false },
                WorkspaceAssetStatus.NotAnalyzed,
                Sidecar: null,
                StatusMessage: "Not analyzed (missing .rollkomat.json)");
        }

        if (!_sidecarReader.TryRead(sidecarPath, out ClipSidecarDocument? sidecar, out string error) || sidecar is null)
        {
            return new LoadedWorkspaceAsset(
                catalogId,
                asset with { IsMustInclude = false },
                WorkspaceAssetStatus.InvalidSidecar,
                Sidecar: null,
                StatusMessage: $"Invalid sidecar: {error}");
        }

        return new LoadedWorkspaceAsset(
            catalogId,
            asset,
            WorkspaceAssetStatus.Ready,
            Sidecar: sidecar,
            StatusMessage: $"Ready ({sidecar.TechnicalMetadata.DurationSeconds:0.##}s, {sidecar.TechnicalMetadata.Width}x{sidecar.TechnicalMetadata.Height}, {sidecar.Frames.Count} frames)");
    }

    /// <summary>
    /// Assigns deterministic short catalog IDs (C01..CN for videos, IMG01..IMGN for images)
    /// to eliminate Windows path hallucinations in local LLM prompts.
    /// </summary>
    public static IReadOnlyList<LoadedWorkspaceAsset> AssignCatalogIds(IReadOnlyList<LoadedWorkspaceAsset> readyAssets)
    {
        var numbered = new List<LoadedWorkspaceAsset>(readyAssets.Count);
        int clipCounter = 0;
        int imageCounter = 0;

        foreach (LoadedWorkspaceAsset item in readyAssets)
        {
            string id = item.Asset.Kind == WorkspaceAssetKind.StillImage
                ? $"IMG{++imageCounter:D2}"
                : $"C{++clipCounter:D2}";
            numbered.Add(item with { CatalogId = id });
        }

        return numbered;
    }

    private static bool TryClassifyExtension(string filePath, out WorkspaceAssetKind kind)
    {
        string ext = Path.GetExtension(filePath);
        if (VideoFileDiscoveryService.SupportedVideoExtensions.Contains(ext))
        {
            kind = WorkspaceAssetKind.Video;
            return true;
        }

        if (ReelProjectValidator.SupportedImageExtensions.Contains(ext))
        {
            kind = WorkspaceAssetKind.StillImage;
            return true;
        }

        kind = WorkspaceAssetKind.Video;
        return false;
    }

    private static bool TryNormalizeSafePath(string? rawPath, out string normalizedPath)
    {
        normalizedPath = string.Empty;
        if (!ReelProjectValidator.IsSafeAbsolutePath(rawPath, out _))
        {
            return false;
        }

        normalizedPath = Path.GetFullPath(rawPath!.Trim());
        return true;
    }
}
