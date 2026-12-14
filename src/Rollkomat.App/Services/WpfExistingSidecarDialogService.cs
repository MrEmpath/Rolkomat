using System.Windows;
using Rollkomat.App.Views;

namespace Rollkomat.App.Services;

/// <summary>
/// WPF modal implementation of <see cref="IExistingSidecarDialogService"/>.
/// </summary>
public sealed class WpfExistingSidecarDialogService : IExistingSidecarDialogService
{
    public ExistingSidecarUserChoice PromptUser(int existingSidecarCount, int totalClipCount)
    {
        var dialog = new ExistingSidecarDialog(existingSidecarCount, totalClipCount);
        if (Application.Current?.MainWindow is { IsVisible: true } owner)
        {
            dialog.Owner = owner;
        }

        bool? result = dialog.ShowDialog();
        return result == true ? dialog.UserChoice : ExistingSidecarUserChoice.Cancel;
    }
}
