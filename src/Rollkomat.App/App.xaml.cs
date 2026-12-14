using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using Rollkomat.App.Security;
using Rollkomat.App.Services;
using Rollkomat.App.ViewModels;
using Rollkomat.App.Views;
using Rollkomat.Core.Ai;
using Rollkomat.Core.Configuration;
using Rollkomat.Core.Media;
using Rollkomat.Core.Scanning;
using Rollkomat.Core.Validation;

namespace Rollkomat.App;

/// <summary>
/// Application entry point. Loads local configuration, initializes local services, and wires the WPF shell.
/// </summary>
public partial class App : Application
{
    private HttpClient? _httpClient;
    private MainWindowViewModel? _mainViewModel;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        AppSettings settings = LoadSettings();

        // Local Vision-LLM inference on consumer GPUs can take 30-180 seconds per frame;
        // use a generous HTTP timeout while allowing immediate user cancellation via CancellationToken.
        _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromMinutes(5)
        };

        var tokenProtector = new WindowsDpapiTokenProtector();
        var aiSettingsStore = new LocalAiSettingsStore(tokenProtector);
        var aiSettingsValidator = new LocalAiSettingsValidator();
        var projectValidator = new ProjectInputValidator();
        var scanValidator = new VideoScanValidator();
        var discoveryService = new VideoFileDiscoveryService();
        var mediaService = new FfmpegVideoMediaService(settings.FfmpegPath, settings.FfprobePath);
        var aiClient = new OpenAiCompatibleLocalAiClient(_httpClient);
        var sidecarWriter = new SidecarJsonWriter();
        var scannerOrchestrator = new VideoScannerOrchestrator(
            scanValidator,
            aiSettingsValidator,
            mediaService,
            aiClient,
            sidecarWriter);
        var existingSidecarDialog = new WpfExistingSidecarDialogService();

        _mainViewModel = new MainWindowViewModel(
            settings,
            aiSettingsStore,
            aiSettingsValidator,
            projectValidator,
            scanValidator,
            discoveryService,
            aiClient,
            scannerOrchestrator,
            existingSidecarDialog);

        var mainWindow = new MainWindow(_mainViewModel);
        MainWindow = mainWindow;
        mainWindow.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _mainViewModel?.Dispose();
        _httpClient?.Dispose();
        base.OnExit(e);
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
