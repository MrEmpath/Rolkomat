using System.Globalization;
using Rollkomat.Core.Domain.Assembly;
using Rollkomat.Core.Validation;

namespace Rollkomat.App.ViewModels;

/// <summary>
/// Observable row ViewModel representing one video clip or still image inside the Module 2 Workspace.
/// Video clips without a .rollkomat.json sidecar expose IsReady=false so the UI grays them out cleanly.
/// </summary>
public sealed class WorkspaceAssetItemViewModel : ObservableObject
{
    private LoadedWorkspaceAsset _loaded;
    private bool _isMustInclude;
    private string _stillDurationText;
    private bool _hasValidStillDuration = true;
    private StillImagePlacement _stillPlacement;

    public WorkspaceAssetItemViewModel(LoadedWorkspaceAsset loaded)
    {
        _loaded = loaded ?? throw new ArgumentNullException(nameof(loaded));
        _isMustInclude = loaded.Status == WorkspaceAssetStatus.Ready && loaded.Asset.IsMustInclude;
        _stillPlacement = loaded.Asset.StillPlacement;
        _stillDurationText = loaded.Asset.Kind == WorkspaceAssetKind.StillImage
            ? loaded.Asset.StillDurationSeconds.ToString("0.##", CultureInfo.InvariantCulture)
            : (loaded.Sidecar is not null
                ? loaded.Sidecar.TechnicalMetadata.DurationSeconds.ToString("0.##", CultureInfo.InvariantCulture)
                : "-");
    }

    public string FilePath => _loaded.Asset.FilePath;
    public string FileName => _loaded.DisplayName;
    public WorkspaceAssetKind Kind => _loaded.Asset.Kind;
    public string KindLabel => Kind == WorkspaceAssetKind.StillImage ? "Image" : "Video";
    public bool IsStillImage => Kind == WorkspaceAssetKind.StillImage;
    public bool IsVideo => Kind == WorkspaceAssetKind.Video;

    public WorkspaceAssetStatus Status => _loaded.Status;
    public bool IsReady => _loaded.Status == WorkspaceAssetStatus.Ready;
    public bool IsNotAnalyzed => _loaded.Status == WorkspaceAssetStatus.NotAnalyzed;
    public bool IsGrayedOut => !IsReady;

    public string StatusLabel => _loaded.Status switch
    {
        WorkspaceAssetStatus.Ready => "Ready",
        WorkspaceAssetStatus.NotAnalyzed => "Not analyzed",
        WorkspaceAssetStatus.InvalidSidecar => "Invalid sidecar",
        WorkspaceAssetStatus.MissingOnDisk => "Missing",
        _ => _loaded.Status.ToString()
    };

    public string SummaryPreview
    {
        get
        {
            if (_loaded.Status == WorkspaceAssetStatus.Ready)
            {
                if (_loaded.Asset.Kind == WorkspaceAssetKind.StillImage)
                {
                    return $"Still image ({StillPlacement}, {_loaded.Asset.StillDurationSeconds:0.##}s)";
                }

                if (_loaded.Sidecar is not null)
                {
                    string tags = _loaded.Sidecar.Tags.Count > 0
                        ? $" [{string.Join(", ", _loaded.Sidecar.Tags.Take(4))}]"
                        : string.Empty;
                    return $"{_loaded.Sidecar.TechnicalMetadata.DurationSeconds:0.##}s | {_loaded.Sidecar.ClipSummary}{tags}";
                }
            }

            return _loaded.StatusMessage;
        }
    }

    public bool IsMustInclude
    {
        get => _isMustInclude;
        set
        {
            bool effective = IsReady && value;
            if (SetProperty(ref _isMustInclude, effective))
            {
                _loaded = _loaded with { Asset = _loaded.Asset with { IsMustInclude = effective } };
            }
        }
    }

    public bool HasValidStillDuration => !IsStillImage || _hasValidStillDuration;

    public string StillDurationText
    {
        get => _stillDurationText;
        set
        {
            if (!IsStillImage)
            {
                return;
            }

            if (SetProperty(ref _stillDurationText, value))
            {
                string normalized = (value ?? string.Empty).Trim().Replace(',', '.');
                if (double.TryParse(normalized, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double parsed) &&
                    double.IsFinite(parsed) &&
                    parsed >= ReelProjectValidator.MinStillDurationSeconds &&
                    parsed <= ReelProjectValidator.MaxStillDurationSeconds)
                {
                    _hasValidStillDuration = true;
                    _loaded = _loaded with { Asset = _loaded.Asset with { StillDurationSeconds = Math.Round(parsed, 2) } };
                    OnPropertyChanged(nameof(HasValidStillDuration));
                    OnPropertyChanged(nameof(SummaryPreview));
                }
                else
                {
                    _hasValidStillDuration = false;
                    OnPropertyChanged(nameof(HasValidStillDuration));
                }
            }
        }
    }

    public StillImagePlacement StillPlacement
    {
        get => _stillPlacement;
        set
        {
            if (!IsStillImage)
            {
                return;
            }

            if (SetProperty(ref _stillPlacement, value))
            {
                _loaded = _loaded with { Asset = _loaded.Asset with { StillPlacement = value } };
                OnPropertyChanged(nameof(SummaryPreview));
            }
        }
    }

    public IReadOnlyList<StillImagePlacement> AvailablePlacements { get; } =
        Enum.GetValues<StillImagePlacement>();

    /// <summary>
    /// Refreshes this row in place after on-demand Module 1 analysis creates a sidecar file.
    /// </summary>
    public void RefreshFromLoaded(LoadedWorkspaceAsset updated)
    {
        ArgumentNullException.ThrowIfNull(updated);

        bool preservedMustInclude = updated.Status == WorkspaceAssetStatus.Ready && _isMustInclude;
        _loaded = updated with { Asset = updated.Asset with { IsMustInclude = preservedMustInclude } };
        _isMustInclude = preservedMustInclude;
        _stillDurationText = _loaded.Asset.Kind == WorkspaceAssetKind.StillImage
            ? _loaded.Asset.StillDurationSeconds.ToString("0.##", CultureInfo.InvariantCulture)
            : (_loaded.Sidecar is not null
                ? _loaded.Sidecar.TechnicalMetadata.DurationSeconds.ToString("0.##", CultureInfo.InvariantCulture)
                : "-");

        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(IsReady));
        OnPropertyChanged(nameof(IsNotAnalyzed));
        OnPropertyChanged(nameof(IsGrayedOut));
        OnPropertyChanged(nameof(StatusLabel));
        OnPropertyChanged(nameof(SummaryPreview));
        OnPropertyChanged(nameof(IsMustInclude));
        OnPropertyChanged(nameof(StillDurationText));
    }

    public WorkspaceAsset ToWorkspaceAsset() => _loaded.Asset;

    public LoadedWorkspaceAsset ToLoadedWorkspaceAsset() => _loaded;
}
