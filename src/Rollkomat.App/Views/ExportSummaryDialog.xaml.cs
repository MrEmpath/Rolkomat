using System.Diagnostics;
using System.IO;
using System.Windows;
using Rollkomat.App.Themes;
using Rollkomat.Core.Domain;
using Rollkomat.Core.Domain.Export;

namespace Rollkomat.App.Views;

/// <summary>
/// Post-export summary report displaying the generated VEGAS Pro 19 manifest path,
/// track/event statistics, format advisories, and a safe Open Export Folder action.
/// </summary>
public partial class ExportSummaryDialog : Window
{
    private readonly string _outputFilePath;

    public ExportSummaryDialog(TimelineExportResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        InitializeComponent();
        WindowChromeHelper.EnableDarkTitleBar(this);

        _outputFilePath = result.OutputFilePath;
        SummaryMessageText.Text = result.SummaryMessage;
        OutputPathBox.Text = result.OutputFilePath;
        StatsText.Text =
            $"Format: {ExportFormatCatalog.GetDisplayName(result.Format)}  |  " +
            $"V1 Slots: {result.ExportedSlotCount}  |  A1 Clip Audio: {result.ExportedClipAudioCount}  |  " +
            $"A2 Music: {(result.IncludedMusicTrack ? "Yes" : "No")}  |  Duration: {result.TotalDurationSeconds:0.##}s";

        WarningsListBox.ItemsSource = result.Warnings.Count > 0
            ? result.Warnings
            : ["No warnings reported."];
    }

    private void OnOpenFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            string? directory = Path.GetDirectoryName(_outputFilePath);
            if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory))
            {
                // Pass directory via ArgumentList (no raw shell string interpolation) so spaces and Polish diacritics work reliably.
                var startInfo = new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    UseShellExecute = false
                };
                startInfo.ArgumentList.Add(directory);
                using Process? process = Process.Start(startInfo);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not open export folder: {ex.Message}", "Open Folder Error", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
