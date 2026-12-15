using System.IO;
using System.Text;

namespace Rollkomat.App.Services;

/// <summary>
/// Supported display languages for the offline Rollkomat User Guide.
/// </summary>
public enum UserGuideLanguage
{
    Polish = 0,
    English = 1
}

/// <summary>
/// Result of loading a local Markdown user guide file.
/// </summary>
public sealed record UserGuideLoadResult(
    bool Success,
    string MarkdownContent,
    string? ResolvedFilePath,
    string? ErrorMessage);

/// <summary>
/// Defensively resolves and loads the allow-listed bilingual Markdown user guides
/// from the application's local <c>docs</c> directory (100% offline, read-only).
/// </summary>
public static class UserGuideDocumentLoader
{
    private const long MaxGuideFileBytes = 2 * 1024 * 1024;
    private const int MaxParentProbeDepth = 5;

    /// <summary>
    /// Loads the requested language guide asynchronously without blocking the UI thread.
    /// </summary>
    public static async Task<UserGuideLoadResult> LoadAsync(
        UserGuideLanguage language,
        CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(language))
        {
            return new UserGuideLoadResult(false, string.Empty, null, "Unsupported user guide language.");
        }

        string fileName = language switch
        {
            UserGuideLanguage.Polish => "USER_GUIDE_PL.md",
            UserGuideLanguage.English => "USER_GUIDE_EN.md",
            _ => throw new ArgumentOutOfRangeException(nameof(language), language, "Unsupported user guide language.")
        };

        string? resolvedPath = ResolveGuidePath(fileName);
        if (resolvedPath is null)
        {
            return new UserGuideLoadResult(
                false,
                string.Empty,
                null,
                $"Could not locate 'docs/{fileName}' next to the application executable.");
        }

        try
        {
            var fileInfo = new FileInfo(resolvedPath);
            if (!fileInfo.Exists)
            {
                return new UserGuideLoadResult(false, string.Empty, resolvedPath, $"Guide file not found: {resolvedPath}");
            }

            if (fileInfo.Length > MaxGuideFileBytes)
            {
                return new UserGuideLoadResult(
                    false,
                    string.Empty,
                    resolvedPath,
                    $"Guide file exceeds the maximum allowed size ({MaxGuideFileBytes / (1024 * 1024)} MB).");
            }

            string content = await File.ReadAllTextAsync(resolvedPath, Encoding.UTF8, cancellationToken);
            if (string.IsNullOrWhiteSpace(content))
            {
                return new UserGuideLoadResult(false, string.Empty, resolvedPath, $"Guide file is empty: {fileName}");
            }

            return new UserGuideLoadResult(true, content, resolvedPath, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new UserGuideLoadResult(false, string.Empty, resolvedPath, $"Failed to read guide file: {ex.Message}");
        }
    }

    private static string? ResolveGuidePath(string allowListedFileName)
    {
        // Primary location: copied next to Rollkomat.App.exe via CopyToOutputDirectory.
        string baseDir = AppContext.BaseDirectory;
        string primaryCandidate = Path.GetFullPath(Path.Combine(baseDir, "docs", allowListedFileName));
        if (File.Exists(primaryCandidate))
        {
            return primaryCandidate;
        }

        // Secondary dev fallback: walk upward to the repository root's docs/ folder.
        DirectoryInfo? cursor = new DirectoryInfo(baseDir);
        for (int depth = 0; depth < MaxParentProbeDepth && cursor is not null; depth++)
        {
            string candidate = Path.GetFullPath(Path.Combine(cursor.FullName, "docs", allowListedFileName));
            if (File.Exists(candidate))
            {
                return candidate;
            }

            cursor = cursor.Parent;
        }

        return null;
    }
}
