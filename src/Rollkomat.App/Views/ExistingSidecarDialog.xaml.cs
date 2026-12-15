using System.Windows;
using Rollkomat.App.Services;
using Rollkomat.App.Themes;

namespace Rollkomat.App.Views;

/// <summary>
/// Modal confirmation dialog asking how to handle already-scanned clips before Module 1 starts.
/// </summary>
public partial class ExistingSidecarDialog : Window
{
    public ExistingSidecarDialog(int existingSidecarCount, int totalClipCount)
    {
        InitializeComponent();
        WindowChromeHelper.EnableDarkTitleBar(this);

        MessageText.Text =
            $"Found {existingSidecarCount} clip(s) that already have a '.rollkomat.json' sidecar description " +
            $"(out of {totalClipCount} total video clip(s) discovered).\n\n" +
            "How would you like to proceed? Original video files are never modified.";
    }

    public ExistingSidecarUserChoice UserChoice { get; private set; } = ExistingSidecarUserChoice.Cancel;

    private void OnSkipClicked(object sender, RoutedEventArgs e)
    {
        UserChoice = ExistingSidecarUserChoice.SkipExisting;
        DialogResult = true;
    }

    private void OnOverwriteClicked(object sender, RoutedEventArgs e)
    {
        UserChoice = ExistingSidecarUserChoice.OverwriteExisting;
        DialogResult = true;
    }

    private void OnCancelClicked(object sender, RoutedEventArgs e)
    {
        UserChoice = ExistingSidecarUserChoice.Cancel;
        DialogResult = false;
    }
}
