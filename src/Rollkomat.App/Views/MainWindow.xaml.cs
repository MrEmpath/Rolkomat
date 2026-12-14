using System.Windows;
using Rollkomat.App.ViewModels;

namespace Rollkomat.App.Views;

/// <summary>
/// Main application window for Rollkomat. Bridges WPF PasswordBox input securely to MainWindowViewModel.
/// </summary>
public partial class MainWindow : Window
{
    private readonly MainWindowViewModel _viewModel;
    private bool _isSynchronizingPasswordBox;

    public MainWindow(MainWindowViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();
        DataContext = _viewModel;

        // Populate masked dots if a DPAPI-protected Bearer token was already stored locally.
        string initialToken = _viewModel.GetInitialBearerToken();
        if (!string.IsNullOrEmpty(initialToken))
        {
            _isSynchronizingPasswordBox = true;
            try
            {
                BearerTokenBox.Password = initialToken;
            }
            finally
            {
                _isSynchronizingPasswordBox = false;
            }
        }

        _viewModel.BearerTokenCleared += OnBearerTokenCleared;
        Closed += OnWindowClosed;
    }

    private void OnBearerTokenPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_isSynchronizingPasswordBox)
        {
            return;
        }

        _viewModel.SetBearerTokenInput(BearerTokenBox.Password);
    }

    private void OnBearerTokenCleared(object? sender, EventArgs e)
    {
        _isSynchronizingPasswordBox = true;
        try
        {
            BearerTokenBox.Clear();
        }
        finally
        {
            _isSynchronizingPasswordBox = false;
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _viewModel.BearerTokenCleared -= OnBearerTokenCleared;
        _viewModel.Dispose();
    }
}
