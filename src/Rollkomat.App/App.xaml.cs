using System.IO;
using System.Text.Json;
using System.Windows;
using Rollkomat.App.ViewModels;
using Rollkomat.App.Views;
using Rollkomat.Core.Configuration;
using Rollkomat.Core.Validation;

namespace Rollkomat.App;

/// <summary>
/// Application entry point. Loads local configuration and wires the starter MVVM shell.
/// </summary>
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        AppSettings settings = LoadSettings();
        var validator = new ProjectInputValidator();
        var viewModel = new MainWindowViewModel(settings, validator);

        var mainWindow = new MainWindow
        {
            DataContext = viewModel
        };

        MainWindow = mainWindow;
        mainWindow.Show();
    }

    private static AppSettings LoadSettings()
    {
        string configPath = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
        if (!File.Exists(configPath))
        {
            return new AppSettings();
        }

        try
        {
            string json = File.ReadAllText(configPath);
            return JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
        }
        catch (Exception)
        {
            // Fall back safely to defaults when local config JSON is malformed.
            return new AppSettings();
        }
    }
}
