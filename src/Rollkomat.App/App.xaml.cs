using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using Rollkomat.App.Security;
using Rollkomat.App.Services;
using Rollkomat.App.ViewModels;
using Rollkomat.App.Views;
using Rollkomat.Core.Ai;
using Rollkomat.Core.Assembly;
using Rollkomat.Core.Configuration;
using Rollkomat.Core.Editor;
using Rollkomat.Core.Export;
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

        // Local Vision/Text LLM inference and model loading on consumer GPUs (for example, RTX 3060 12 GB)
        // can take 30-180 seconds; use a generous timeout while honoring immediate CancellationToken cancellation.
        _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromMinutes(5)
        };

        var tokenProtector = new WindowsDpapiTokenProtector();
        var aiSettingsStore = new LocalAiSettingsStore(tokenProtector);
        LocalAiUserSettings initialUserSettings = aiSettingsStore.Load(settings);
        PortableToolResolution portableTools = PortableToolPathResolver.Resolve(
            settings,
            initialUserSettings.EffectiveVideoEditorSettings);

        string activeFfmpeg = portableTools.FfmpegExecutablePath;
        string activeFfprobe = portableTools.FfprobeExecutablePath;

        var aiSettingsValidator = new LocalAiSettingsValidator();
        var scanValidator = new VideoScanValidator();
        var discoveryService = new VideoFileDiscoveryService();
        var mediaService = new FfmpegVideoMediaService(activeFfmpeg, activeFfprobe);
        var aiClient = new OpenAiCompatibleLocalAiClient(_httpClient);
        var sidecarWriter = new SidecarJsonWriter();
        var sidecarReader = new SidecarJsonReader();
        var scannerOrchestrator = new VideoScannerOrchestrator(
            scanValidator,
            aiSettingsValidator,
            mediaService,
            aiClient,
            sidecarWriter);
        var existingSidecarDialog = new WpfExistingSidecarDialogService();

        var reelProjectValidator = new ReelProjectValidator();
        var workspaceAssetLoader = new WorkspaceAssetLoader(sidecarReader);
        var audioBpmService = new FfmpegAudioBpmService(activeFfmpeg, activeFfprobe);
        var reelAssemblyOrchestrator = new ReelAssemblyOrchestrator(
            reelProjectValidator,
            aiSettingsValidator,
            aiClient);
        var previewRenderService = new FfmpegPreviewRenderService(activeFfmpeg);
        var reelProjectStore = new ReelProjectStore(reelProjectValidator);
        var exportMediaProbeService = new FfmpegExportMediaProbeService(activeFfprobe);
        var timelineExportValidator = new TimelineExportValidator();
        var xmlExporter = new Fcp7XmlTimelineExporter();
        var vegasTextEdlExporter = new VegasTextEdlTimelineExporter();
        var cmxEdlExporter = new Cmx3600EdlTimelineExporter();
        var aafTimelineExporter = new AafTimelineExporter(settings);
        var timelineExportOrchestrator = new TimelineExportOrchestrator(
            timelineExportValidator,
            exportMediaProbeService,
            xmlExporter,
            vegasTextEdlExporter,
            cmxEdlExporter,
            aafTimelineExporter);
        var workspaceThumbnailService = new FfmpegWorkspaceThumbnailService(activeFfmpeg, activeFfprobe);
        var clipPreviewTranscodeService = new FfmpegClipPreviewTranscodeService(activeFfmpeg, activeFfprobe);
        var module2DialogService = new WpfModule2DialogService();
        var videoEditorSettingsValidator = new VideoEditorSettingsValidator();
        var videoEngineDiagnosticsService = new VideoEngineDiagnosticsService();
        Func<VideoEditorSettings> getCurrentEditorSettings =
            () => _mainViewModel?.VideoEditorSettings.BuildSettingsOrDefault() ?? initialUserSettings.EffectiveVideoEditorSettings;
        var editorFramePreviewService = new FfmpegEditorFramePreviewService(settings, getCurrentEditorSettings);
        var editorProxyService = new EditorProxyService(settings, getCurrentEditorSettings);
        var ffmpegSharedDownloaderService = new FfmpegSharedDownloaderService(_httpClient);

        _mainViewModel = new MainWindowViewModel(
            settings,
            aiSettingsStore,
            aiSettingsValidator,
            scanValidator,
            discoveryService,
            aiClient,
            scannerOrchestrator,
            existingSidecarDialog,
            reelProjectValidator,
            workspaceAssetLoader,
            audioBpmService,
            reelAssemblyOrchestrator,
            previewRenderService,
            reelProjectStore,
            timelineExportValidator,
            timelineExportOrchestrator,
            aafTimelineExporter,
            workspaceThumbnailService,
            clipPreviewTranscodeService,
            module2DialogService,
            videoEditorSettingsValidator,
            videoEngineDiagnosticsService,
            editorFramePreviewService,
            editorProxyService,
            ffmpegSharedDownloaderService);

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
