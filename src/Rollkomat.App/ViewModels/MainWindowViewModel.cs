using System.Globalization;
using System.Windows.Input;
using Microsoft.Win32;
using Rollkomat.Core.Configuration;
using Rollkomat.Core.Domain;
using Rollkomat.Core.Validation;

namespace Rollkomat.App.ViewModels;

/// <summary>
/// Starter ViewModel demonstrating MVVM binding and defensive input validation
/// before video scanning (Module 1) or reel assembly (Module 2) is invoked.
/// </summary>
public sealed class MainWindowViewModel : ObservableObject
{
    private readonly ProjectInputValidator _validator;

    private string _projectName = "SampleReel";
    private string _sourceFolderPath = string.Empty;
    private VideoResolutionPreset _selectedResolution = VideoResolutionPreset.FullHd1080p;
    private ExportFormat _selectedExportFormat = ExportFormat.Xml;
    private string _targetBpmText = string.Empty;
    private string _audioTrackPath = string.Empty;
    private string _editorPrompt = "Find sharp, dynamic shots and match pacing to the music.";
    private string _validationSummary = "Fill in project inputs and click 'Validate Project Input' to run defensive checks.";
    private bool _isLastValidationValid;

    public MainWindowViewModel(AppSettings settings, ProjectInputValidator validator)
    {
        Settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _validator = validator ?? throw new ArgumentNullException(nameof(validator));

        BrowseFolderCommand = new RelayCommand(BrowseSourceFolder);
        BrowseAudioCommand = new RelayCommand(BrowseAudioTrack);
        ValidateCommand = new RelayCommand(ValidateInputs);
    }

    public AppSettings Settings { get; }

    public IReadOnlyList<VideoResolutionPreset> AvailableResolutions { get; } =
        Enum.GetValues<VideoResolutionPreset>();

    public IReadOnlyList<ExportFormat> AvailableExportFormats { get; } =
        Enum.GetValues<ExportFormat>();

    public string ProjectName
    {
        get => _projectName;
        set => SetProperty(ref _projectName, value);
    }

    public string SourceFolderPath
    {
        get => _sourceFolderPath;
        set => SetProperty(ref _sourceFolderPath, value);
    }

    public VideoResolutionPreset SelectedResolution
    {
        get => _selectedResolution;
        set => SetProperty(ref _selectedResolution, value);
    }

    public ExportFormat SelectedExportFormat
    {
        get => _selectedExportFormat;
        set => SetProperty(ref _selectedExportFormat, value);
    }

    public string TargetBpmText
    {
        get => _targetBpmText;
        set => SetProperty(ref _targetBpmText, value);
    }

    public string AudioTrackPath
    {
        get => _audioTrackPath;
        set => SetProperty(ref _audioTrackPath, value);
    }

    public string EditorPrompt
    {
        get => _editorPrompt;
        set => SetProperty(ref _editorPrompt, value);
    }

    public string ValidationSummary
    {
        get => _validationSummary;
        private set => SetProperty(ref _validationSummary, value);
    }

    public bool IsLastValidationValid
    {
        get => _isLastValidationValid;
        private set => SetProperty(ref _isLastValidationValid, value);
    }

    public ICommand BrowseFolderCommand { get; }
    public ICommand BrowseAudioCommand { get; }
    public ICommand ValidateCommand { get; }

    private void BrowseSourceFolder()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Select folder containing source video clips (read-only)"
        };

        if (dialog.ShowDialog() == true)
        {
            SourceFolderPath = dialog.FolderName;
        }
    }

    private void BrowseAudioTrack()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Select MP3 audio track",
            Filter = "MP3 Audio (*.mp3)|*.mp3"
        };

        if (dialog.ShowDialog() == true)
        {
            AudioTrackPath = dialog.FileName;
        }
    }

    private void ValidateInputs()
    {
        double? parsedBpm = null;
        if (!string.IsNullOrWhiteSpace(TargetBpmText))
        {
            if (!double.TryParse(
                    TargetBpmText.Trim(),
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out double bpmValue))
            {
                IsLastValidationValid = false;
                ValidationSummary = "Validation failed:\n- Target BPM must be a valid number (for example, 120 or 128.5).";
                return;
            }

            parsedBpm = bpmValue;
        }

        var request = new ProjectInputRequest(
            ProjectName: ProjectName,
            SourceFolderPath: SourceFolderPath,
            ResolutionPreset: SelectedResolution,
            ExportFormat: SelectedExportFormat,
            EditorPrompt: EditorPrompt,
            TargetBpm: parsedBpm,
            AudioTrackPath: string.IsNullOrWhiteSpace(AudioTrackPath) ? null : AudioTrackPath);

        ValidationResult result = _validator.Validate(request, requireExistingPaths: true);
        IsLastValidationValid = result.IsValid;

        if (result.IsValid)
        {
            ValidationSummary =
                $"Validation passed. Ready for future Module 1 / Module 2 execution ({SelectedResolution}, {SelectedExportFormat}). Source video files remain strictly read-only.";
        }
        else
        {
            string formattedErrors = string.Join(Environment.NewLine, result.Errors.Select(error => $"- {error}"));
            ValidationSummary = $"Validation failed:{Environment.NewLine}{formattedErrors}";
        }
    }
}
