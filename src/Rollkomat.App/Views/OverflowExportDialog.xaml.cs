using System.Windows;
using Rollkomat.App.Services;
using Rollkomat.App.Themes;

namespace Rollkomat.App.Views;

/// <summary>
/// 3-way confirmation dialog shown when exporting a timeline that still contains [Overflow] slots.
/// </summary>
public partial class OverflowExportDialog : Window
{
    public OverflowExportDialog(int overflowCount, int totalCount)
    {
        InitializeComponent();
        WindowChromeHelper.EnableDarkTitleBar(this);
        int normalCount = Math.Max(0, totalCount - overflowCount);
        SummaryTextBlock.Text =
            $"Your timeline currently contains {overflowCount} [Overflow] slot(s) out of {totalCount} total slot(s) ({normalCount} normal slot(s)).\n\n" +
            "How would you like to export this timeline for VEGAS Pro 19?";
    }

    public OverflowExportChoice UserChoice { get; private set; } = OverflowExportChoice.Cancel;

    private void OnExportAllClick(object sender, RoutedEventArgs e)
    {
        UserChoice = OverflowExportChoice.ExportAll;
        DialogResult = true;
    }

    private void OnSkipOverflowClick(object sender, RoutedEventArgs e)
    {
        UserChoice = OverflowExportChoice.SkipOverflow;
        DialogResult = true;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        UserChoice = OverflowExportChoice.Cancel;
        DialogResult = false;
    }
}
