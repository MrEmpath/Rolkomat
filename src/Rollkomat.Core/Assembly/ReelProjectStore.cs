using System.Text;
using System.Text.Json;
using Rollkomat.Core.Configuration;
using Rollkomat.Core.Domain.Assembly;
using Rollkomat.Core.Validation;

namespace Rollkomat.Core.Assembly;

/// <summary>
/// Persists and loads standalone Module 2 reel projects (.rkmproj JSON) atomically outside source media
/// and Module 1 .rollkomat.json sidecar files.
/// </summary>
public sealed class ReelProjectStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private readonly ReelProjectValidator _validator;

    public ReelProjectStore(ReelProjectValidator validator)
    {
        _validator = validator ?? throw new ArgumentNullException(nameof(validator));
    }

    /// <summary>
    /// Resolves the default separate directory for storing .rkmproj files outside video folders.
    /// </summary>
    public static string GetDefaultProjectsDirectory(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (!string.IsNullOrWhiteSpace(settings.ProjectDataDirectory) &&
            ReelProjectValidator.IsSafeAbsolutePath(settings.ProjectDataDirectory, out _))
        {
            return settings.ProjectDataDirectory.Trim();
        }

        string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(appData, "Rollkomat", "Projects");
    }

    /// <summary>
    /// Validates and atomically writes <paramref name="document"/> to a .rkmproj file.
    /// </summary>
    public async Task SaveAsync(
        string filePath,
        ReelProjectDocument document,
        CancellationToken cancellationToken)
    {
        ValidationResult pathResult = _validator.ValidateProjectFilePath(filePath);
        if (!pathResult.IsValid)
        {
            throw new ArgumentException(string.Join(" ", pathResult.Errors), nameof(filePath));
        }

        ValidationResult docResult = _validator.ValidateProjectDocument(document);
        if (!docResult.IsValid)
        {
            throw new ArgumentException(string.Join(" ", docResult.Errors), nameof(document));
        }

        string normalizedPath = Path.GetFullPath(filePath.Trim());
        string? directory = Path.GetDirectoryName(normalizedPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        ReelProjectDocument stamped = document with
        {
            SchemaVersion = ReelProjectDocument.CurrentSchemaVersion,
            SavedAtUtc = DateTimeOffset.UtcNow
        };

        string json = JsonSerializer.Serialize(stamped, JsonOptions);
        string tempPath = $"{normalizedPath}.{Guid.NewGuid():N}.tmp";

        try
        {
            await File.WriteAllTextAsync(tempPath, json, Utf8NoBom, cancellationToken);
            File.Move(tempPath, normalizedPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch (IOException)
                {
                    // Best-effort cleanup of temp file.
                }
            }
        }
    }

    /// <summary>
    /// Reads and validates a standalone .rkmproj project file from disk.
    /// </summary>
    public async Task<ReelProjectDocument> LoadAsync(string filePath, CancellationToken cancellationToken)
    {
        ValidationResult pathResult = _validator.ValidateProjectFilePath(filePath);
        if (!pathResult.IsValid)
        {
            throw new ArgumentException(string.Join(" ", pathResult.Errors), nameof(filePath));
        }

        string normalizedPath = Path.GetFullPath(filePath.Trim());
        if (!File.Exists(normalizedPath))
        {
            throw new FileNotFoundException("Reel project file was not found.", normalizedPath);
        }

        string json = await File.ReadAllTextAsync(normalizedPath, cancellationToken);
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new InvalidOperationException("Reel project file is empty.");
        }

        ReelProjectDocument? document = JsonSerializer.Deserialize<ReelProjectDocument>(json, JsonOptions);
        if (document is null)
        {
            throw new InvalidOperationException("Could not parse .rkmproj project JSON.");
        }

        ValidationResult docResult = _validator.ValidateProjectDocument(document);
        if (!docResult.IsValid)
        {
            throw new InvalidOperationException(
                "Project file failed validation: " + string.Join(" ", docResult.Errors));
        }

        return document;
    }
}
