using System.Collections.ObjectModel;
using System.Windows.Input;
using Rollkomat.Core.Ai;
using Rollkomat.Core.Configuration;

namespace Rollkomat.App.ViewModels;

/// <summary>
/// Editable UI row representing a single manually added remote/network OpenAI-compatible AI model profile
/// (for example, an OpenRouter model) with its own Base URL, DPAPI-protected token, Model ID,
/// and filterable remote catalog picker.
/// </summary>
public sealed class NetworkModelItemViewModel : ObservableObject
{
    private const int MaxDisplayedCatalogItemsWhenUnfiltered = 250;

    private readonly Action _onProfileChanged;
    private readonly Func<NetworkModelItemViewModel, Task> _fetchCatalogAsync;
    private readonly Action<NetworkModelItemViewModel> _removeRow;
    private readonly Func<bool> _canMutate;

    private readonly AsyncRelayCommand _fetchModelsCommand;
    private readonly RelayCommand _removeCommand;

    private readonly List<RemoteCatalogModelInfo> _allCatalogModels = [];

    private string _displayName;
    private string _baseUrl;
    private string _apiBearerToken;
    private string _modelId;
    private string _modelFilterText = string.Empty;
    private RemoteCatalogModelInfo? _selectedCatalogModel;
    private string _statusText = "Not checked yet (click Fetch or Refresh Models).";
    private bool _isFetching;
    private bool _isSyncingSelection;

    public NetworkModelItemViewModel(
        NetworkModelProfile profile,
        Action onProfileChanged,
        Func<NetworkModelItemViewModel, Task> fetchCatalogAsync,
        Action<NetworkModelItemViewModel> removeRow,
        Func<bool> canMutate)
    {
        ArgumentNullException.ThrowIfNull(profile);
        _onProfileChanged = onProfileChanged ?? throw new ArgumentNullException(nameof(onProfileChanged));
        _fetchCatalogAsync = fetchCatalogAsync ?? throw new ArgumentNullException(nameof(fetchCatalogAsync));
        _removeRow = removeRow ?? throw new ArgumentNullException(nameof(removeRow));
        _canMutate = canMutate ?? throw new ArgumentNullException(nameof(canMutate));

        Id = string.IsNullOrWhiteSpace(profile.Id) ? Guid.NewGuid().ToString("N") : profile.Id.Trim();
        _displayName = profile.DisplayName ?? string.Empty;
        _baseUrl = string.IsNullOrWhiteSpace(profile.BaseUrl)
            ? NetworkModelProfile.DefaultOpenRouterBaseUrl
            : profile.BaseUrl.Trim();
        _apiBearerToken = profile.ApiBearerToken ?? string.Empty;
        _modelId = profile.ModelId ?? string.Empty;

        _fetchModelsCommand = new AsyncRelayCommand(
            () => _fetchCatalogAsync(this),
            canExecute: () => !IsFetching && _canMutate(),
            onException: ex => StatusText = $"Fetch failed: {ex.Message}");

        _removeCommand = new RelayCommand(
            () => _removeRow(this),
            canExecute: () => !IsFetching && _canMutate());
    }

    public string Id { get; }

    public ObservableCollection<RemoteCatalogModelInfo> FilteredCatalogModels { get; } = [];

    public string DisplayName
    {
        get => _displayName;
        set
        {
            if (SetProperty(ref _displayName, value ?? string.Empty))
            {
                _onProfileChanged();
            }
        }
    }

    public string BaseUrl
    {
        get => _baseUrl;
        set
        {
            if (SetProperty(ref _baseUrl, value ?? string.Empty))
            {
                _onProfileChanged();
            }
        }
    }

    public string ApiBearerToken => _apiBearerToken;

    public bool HasBearerToken => !string.IsNullOrWhiteSpace(_apiBearerToken);

    public string ModelId
    {
        get => _modelId;
        set
        {
            if (SetProperty(ref _modelId, value ?? string.Empty))
            {
                SyncSelectedCatalogItemFromModelId();
                _onProfileChanged();
            }
        }
    }

    public string ModelFilterText
    {
        get => _modelFilterText;
        set
        {
            if (SetProperty(ref _modelFilterText, value ?? string.Empty))
            {
                RebuildFilteredCatalog();
            }
        }
    }

    public RemoteCatalogModelInfo? SelectedCatalogModel
    {
        get => _selectedCatalogModel;
        set
        {
            if (SetProperty(ref _selectedCatalogModel, value) && !_isSyncingSelection && value is not null)
            {
                ModelId = value.Id;
            }
        }
    }

    public string StatusText
    {
        get => _statusText;
        set => SetProperty(ref _statusText, value);
    }

    public bool IsFetching
    {
        get => _isFetching;
        set
        {
            if (SetProperty(ref _isFetching, value))
            {
                RaiseCommandStates();
            }
        }
    }

    public ICommand FetchModelsCommand => _fetchModelsCommand;
    public ICommand RemoveCommand => _removeCommand;

    public void SetApiBearerToken(string token)
    {
        string normalized = token ?? string.Empty;
        if (!string.Equals(_apiBearerToken, normalized, StringComparison.Ordinal))
        {
            _apiBearerToken = normalized;
            OnPropertyChanged(nameof(HasBearerToken));
        }
    }

    public NetworkModelProfile ToProfile() =>
        new(
            Id: Id,
            DisplayName: DisplayName?.Trim() ?? string.Empty,
            BaseUrl: BaseUrl?.Trim() ?? string.Empty,
            ApiBearerToken: _apiBearerToken?.Trim() ?? string.Empty,
            ModelId: ModelId?.Trim() ?? string.Empty);

    public void ApplyCatalogResult(RemoteEndpointCheckResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        _allCatalogModels.Clear();
        if (result.IsSuccess && result.CatalogModels.Count > 0)
        {
            _allCatalogModels.AddRange(result.CatalogModels);
        }

        RebuildFilteredCatalog();

        if (!result.IsSuccess)
        {
            StatusText = result.Message;
            return;
        }

        string trimmedModelId = ModelId?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmedModelId))
        {
            StatusText = _allCatalogModels.Count > 0
                ? $"Fetched {_allCatalogModels.Count} models — filter & pick or type Model ID."
                : "Connected (0 models reported) — type Model ID manually.";
            return;
        }

        if (_allCatalogModels.Count > 0)
        {
            bool found = _allCatalogModels.Any(
                m => string.Equals(m.Id, trimmedModelId, StringComparison.OrdinalIgnoreCase));
            StatusText = found
                ? $"Ready ({_allCatalogModels.Count} models fetched)."
                : $"Warning: '{trimmedModelId}' not found in /models ({_allCatalogModels.Count} available).";
        }
        else
        {
            StatusText = result.Message;
        }
    }

    public void RaiseCommandStates()
    {
        _fetchModelsCommand.RaiseCanExecuteChanged();
        _removeCommand.RaiseCanExecuteChanged();
    }

    private void RebuildFilteredCatalog()
    {
        string filter = ModelFilterText?.Trim() ?? string.Empty;
        FilteredCatalogModels.Clear();

        IEnumerable<RemoteCatalogModelInfo> matches = string.IsNullOrWhiteSpace(filter)
            ? _allCatalogModels.Take(MaxDisplayedCatalogItemsWhenUnfiltered)
            : _allCatalogModels.Where(m =>
                m.Id.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                m.DisplayName.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                (m.SupportsVision && "vision".Contains(filter, StringComparison.OrdinalIgnoreCase)));

        foreach (RemoteCatalogModelInfo item in matches)
        {
            FilteredCatalogModels.Add(item);
        }

        SyncSelectedCatalogItemFromModelId();
    }

    private void SyncSelectedCatalogItemFromModelId()
    {
        string trimmed = ModelId?.Trim() ?? string.Empty;
        _isSyncingSelection = true;
        try
        {
            SelectedCatalogModel = string.IsNullOrWhiteSpace(trimmed)
                ? null
                : FilteredCatalogModels.FirstOrDefault(
                    m => string.Equals(m.Id, trimmed, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            _isSyncingSelection = false;
        }
    }
}
