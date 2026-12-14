using System.Text;
using System.Text.Json;
using Rollkomat.Core.Domain.Scanning;

namespace Rollkomat.Core.Scanning;

/// <summary>
/// Writes uniform sidecar JSON documents atomically beside source clips without ever touching source media.
/// </summary>
public sealed class SidecarJsonWriter
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true
    };

    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// Serializes <paramref name="document"/> to a temporary file and atomically replaces <paramref name="sidecarFilePath"/>.
    /// Ensures partial or corrupted sidecars are never left on disk if an I/O error occurs.
    /// </summary>
    public async Task WriteAtomicallyAsync(
        string sidecarFilePath,
        ClipSidecarDocument document,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(sidecarFilePath))
        {
            throw new ArgumentException("Sidecar file path cannot be empty.", nameof(sidecarFilePath));
        }

        ArgumentNullException.ThrowIfNull(document);

        string json = JsonSerializer.Serialize(document, SerializerOptions);
        string tempPath = $"{sidecarFilePath}.{Guid.NewGuid():N}.tmp";

        try
        {
            await File.WriteAllTextAsync(tempPath, json, Utf8NoBom, cancellationToken);
            File.Move(tempPath, sidecarFilePath, overwrite: true);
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
                    // Best-effort cleanup if the temporary file remains after failure.
                }
            }
        }
    }
}
