using System.Globalization;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Rollkomat.Core.Domain.Assembly;
using Rollkomat.Core.Validation;

namespace Rollkomat.App.ViewModels;

/// <summary>
/// Observable row ViewModel representing one video clip or still image inside the Module 2 Workspace.
/// Video clips without a .rollkomat.json sidecar expose IsReady=false so the UI grays them out cleanly.
/// </summary>
public sealed class WorkspaceAssetItemViewModel : ObservableObject
{
    private const int StillThumbnailDecodeWidthPixels = 272;

    private LoadedWorkspaceAsset _loaded;
    private bool _isMustInclude;
    private string _stillDurationText;
    private bool _hasValidStillDuration = true;
    private StillImagePlacement _stillPlacement;

    private ImageSource? _thumbnail25;
    private ImageSource? _thumbnail50;
    private ImageSource? _thumbnail75;
    private ImageSource? _stillThumbnail;
    private bool _isLoadingThumbnails;
    private bool _isThumbnailUnavailable;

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

    public double? KnownDurationSeconds => _loaded.Sidecar?.TechnicalMetadata.DurationSeconds;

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

    public ImageSource? Thumbnail25
    {
        get => _thumbnail25;
        private set
        {
            if (SetProperty(ref _thumbnail25, value))
            {
                OnPropertyChanged(nameof(HasVideoThumbnails));
                OnPropertyChanged(nameof(ShowThumbnailPlaceholder));
            }
        }
    }

    public ImageSource? Thumbnail50
    {
        get => _thumbnail50;
        private set => SetProperty(ref _thumbnail50, value);
    }

    public ImageSource? Thumbnail75
    {
        get => _thumbnail75;
        private set => SetProperty(ref _thumbnail75, value);
    }

    public ImageSource? StillThumbnail
    {
        get => _stillThumbnail;
        private set
        {
            if (SetProperty(ref _stillThumbnail, value))
            {
                OnPropertyChanged(nameof(HasStillThumbnail));
                OnPropertyChanged(nameof(ShowThumbnailPlaceholder));
            }
        }
    }

    public bool IsLoadingThumbnails
    {
        get => _isLoadingThumbnails;
        private set
        {
            if (SetProperty(ref _isLoadingThumbnails, value))
            {
                OnPropertyChanged(nameof(ShowThumbnailPlaceholder));
                OnPropertyChanged(nameof(ThumbnailPlaceholderText));
            }
        }
    }

    public bool IsThumbnailUnavailable
    {
        get => _isThumbnailUnavailable;
        private set
        {
            if (SetProperty(ref _isThumbnailUnavailable, value))
            {
                OnPropertyChanged(nameof(ShowThumbnailPlaceholder));
                OnPropertyChanged(nameof(ThumbnailPlaceholderText));
            }
        }
    }

    public bool HasVideoThumbnails => IsVideo && _thumbnail25 is not null;

    public bool HasStillThumbnail => IsStillImage && _stillThumbnail is not null;

    public bool ShowThumbnailPlaceholder => !HasVideoThumbnails && !HasStillThumbnail;

    public string ThumbnailPlaceholderText
    {
        get
        {
            if (Status == WorkspaceAssetStatus.MissingOnDisk)
            {
                return "File missing on disk";
            }

            if (IsLoadingThumbnails)
            {
                return "Generating thumbnails...";
            }

            if (IsThumbnailUnavailable)
            {
                return "Thumbnails unavailable";
            }

            return "Queued for thumbnails...";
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
    /// Marks whether background thumbnail extraction is currently running for this row.
    /// </summary>
    public void SetThumbnailLoading(bool isLoading)
    {
        IsLoadingThumbnails = isLoading;
        if (isLoading)
        {
            IsThumbnailUnavailable = false;
        }
    }

    /// <summary>
    /// Applies decoded 25%, 50%, and 75% video thumbnails and optionally fills in probed duration for unanalyzed clips.
    /// </summary>
    public void ApplyVideoThumbnails(
        ImageSource? thumb25,
        ImageSource? thumb50,
        ImageSource? thumb75,
        double? probedDurationSeconds)
    {
        IsLoadingThumbnails = false;
        IsThumbnailUnavailable = thumb25 is null;
        Thumbnail25 = thumb25;
        Thumbnail50 = thumb50;
        Thumbnail75 = thumb75;

        if (IsVideo &&
            string.Equals(_stillDurationText, "-", StringComparison.Ordinal) &&
            probedDurationSeconds is > 0.0 &&
            double.IsFinite(probedDurationSeconds.Value))
        {
            _stillDurationText = probedDurationSeconds.Value.ToString("0.##", CultureInfo.InvariantCulture);
            OnPropertyChanged(nameof(StillDurationText));
        }
    }

    /// <summary>
    /// Applies a decoded thumbnail for a still image workspace asset.
    /// </summary>
    public void ApplyStillThumbnail(ImageSource? stillThumbnail)
    {
        IsLoadingThumbnails = false;
        IsThumbnailUnavailable = stillThumbnail is null;
        StillThumbnail = stillThumbnail;
    }

    /// <summary>
    /// Marks thumbnail generation as unavailable (missing/corrupted media or missing FFmpeg).
    /// </summary>
    public void MarkThumbnailUnavailable()
    {
        IsLoadingThumbnails = false;
        IsThumbnailUnavailable = true;
    }

    /// <summary>
    /// Decodes raw JPEG bytes into a frozen, cross-thread-safe WPF <see cref="BitmapImage"/>
    /// without retaining any file handle.
    /// </summary>
    public static BitmapImage? DecodeFrozenBitmapFromBytes(byte[]? imageBytes)
    {
        if (imageBytes is null || imageBytes.Length == 0)
        {
            return null;
        }

        try
        {
            using var stream = new MemoryStream(imageBytes, writable: false);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Reads a still image strictly read-only into a frozen, downscaled <see cref="BitmapImage"/>
    /// so the source file on disk is never locked.
    /// </summary>
    public static BitmapImage? LoadFrozenStillImage(string filePath, int? decodePixelWidth = StillThumbnailDecodeWidthPixels)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return null;
        }

        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            if (decodePixelWidth is > 0)
            {
                bitmap.DecodePixelWidth = decodePixelWidth.Value;
            }

            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception)
        {
            return null;
        }
    }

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
                : _stillDurationText);

        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(IsReady));
        OnPropertyChanged(nameof(IsNotAnalyzed));
        OnPropertyChanged(nameof(IsGrayedOut));
        OnPropertyChanged(nameof(StatusLabel));
        OnPropertyChanged(nameof(SummaryPreview));
        OnPropertyChanged(nameof(IsMustInclude));
        OnPropertyChanged(nameof(StillDurationText));
        OnPropertyChanged(nameof(ThumbnailPlaceholderText));
    }

    public WorkspaceAsset ToWorkspaceAsset() => _loaded.Asset;

    public LoadedWorkspaceAsset ToLoadedWorkspaceAsset() => _loaded;
}
