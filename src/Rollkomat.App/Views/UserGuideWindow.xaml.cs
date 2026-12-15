using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Rollkomat.App.Services;
using Rollkomat.App.Themes;
using Rollkomat.Core.Configuration;

namespace Rollkomat.App.Views;

/// <summary>
/// Non-modal, 100% offline User Guide reader rendering Rollkomat's bilingual Markdown manuals
/// (<c>docs/USER_GUIDE_PL.md</c> and <c>docs/USER_GUIDE_EN.md</c>) with Table of Contents navigation
/// and highlighted in-document text search.
/// </summary>
public partial class UserGuideWindow : Window
{
    private const int MaxSearchQueryLength = 120;

    private static readonly Brush MatchHighlightBrush = FreezeBrush("#4D3B14");
    private static readonly Brush ActiveMatchHighlightBrush = FreezeBrush("#8A6216");

    private sealed record SearchMatch(TextRange Range, object? OriginalBackground);

    private readonly List<SearchMatch> _searchMatches = [];
    private CancellationTokenSource? _loadCts;
    private UserGuideLanguage _currentLanguage = UserGuideLanguage.Polish;
    private string _cachedMarkdown = string.Empty;
    private int _currentMatchIndex = -1;
    private bool _isLoading;

    public UserGuideWindow(UserGuideLanguage initialLanguage = UserGuideLanguage.Polish)
    {
        InitializeComponent();
        WindowChromeHelper.EnableDarkTitleBar(this);
        _currentLanguage = Enum.IsDefined(initialLanguage) ? initialLanguage : UserGuideLanguage.Polish;
        ThemeManager.ThemeChanged += OnThemeChanged;
        Loaded += OnWindowLoaded;
        Closed += OnWindowClosed;
    }

    private async void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        await LoadLanguageAsync(_currentLanguage);
    }

    private async void OnPolishClick(object sender, RoutedEventArgs e)
    {
        if (_currentLanguage == UserGuideLanguage.Polish && DocumentViewer.Document is not null)
        {
            return;
        }

        await LoadLanguageAsync(UserGuideLanguage.Polish);
    }

    private async void OnEnglishClick(object sender, RoutedEventArgs e)
    {
        if (_currentLanguage == UserGuideLanguage.English && DocumentViewer.Document is not null)
        {
            return;
        }

        await LoadLanguageAsync(UserGuideLanguage.English);
    }

    private async Task LoadLanguageAsync(UserGuideLanguage language)
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = new CancellationTokenSource();
        CancellationToken cancellationToken = _loadCts.Token;

        _currentLanguage = language;
        UpdateLanguageChrome(language);
        ClearSearchHighlights();
        _isLoading = true;

        try
        {
            UserGuideLoadResult result = await UserGuideDocumentLoader.LoadAsync(language, cancellationToken);
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (!result.Success)
            {
                ShowError(result.ErrorMessage ?? "Failed to load user guide.");
                DocumentViewer.Document = new FlowDocument();
                TocListBox.ItemsSource = null;
                return;
            }

            HideError();
            _cachedMarkdown = result.MarkdownContent;
            RenderCachedMarkdown();
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer language toggle or window close.
        }
        catch (Exception ex)
        {
            ShowError($"Unexpected error while rendering user guide: {ex.Message}");
        }
        finally
        {
            _isLoading = false;
        }
    }

    private void RenderCachedMarkdown()
    {
        RenderedMarkdownDocument rendered = MarkdownFlowDocumentRenderer.Render(_cachedMarkdown);
        DocumentViewer.Document = rendered.Document;
        TocListBox.ItemsSource = rendered.TableOfContents;

        // Re-apply active search query when switching languages or themes so the user keeps search context.
        if (!string.IsNullOrWhiteSpace(SearchTextBox.Text))
        {
            ExecuteSearch(SearchTextBox.Text);
        }
    }

    private void OnThemeChanged(object? sender, AppTheme theme)
    {
        UpdateLanguageChrome(_currentLanguage);
        if (!string.IsNullOrEmpty(_cachedMarkdown))
        {
            ClearSearchHighlights();
            RenderCachedMarkdown();
        }
    }

    private void UpdateLanguageChrome(UserGuideLanguage language)
    {
        bool isPolish = language == UserGuideLanguage.Polish;

        Brush activeBg = ThemeManager.GetBrush("AccentBrush", Brushes.SteelBlue);
        Brush activeFg = ThemeManager.GetBrush("TextOnAccentBrush", Brushes.White);
        Brush inactiveBg = ThemeManager.GetBrush("SurfaceAltBrush", Brushes.DimGray);
        Brush inactiveFg = ThemeManager.GetBrush("TextPrimaryBrush", Brushes.White);

        PolishButton.Background = isPolish ? activeBg : inactiveBg;
        PolishButton.Foreground = isPolish ? activeFg : inactiveFg;
        PolishButton.FontWeight = isPolish ? FontWeights.SemiBold : FontWeights.Normal;

        EnglishButton.Background = !isPolish ? activeBg : inactiveBg;
        EnglishButton.Foreground = !isPolish ? activeFg : inactiveFg;
        EnglishButton.FontWeight = !isPolish ? FontWeights.SemiBold : FontWeights.Normal;

        TocHeaderLabel.Text = isPolish ? "Spis treści" : "Table of Contents";
        SearchLabel.Text = isPolish ? "Szukaj:" : "Search:";
        Title = isPolish
            ? "Rollkomat — Instrukcja Użytkowania (PL)"
            : "Rollkomat — User Guide (EN)";
    }

    private void OnTocSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TocListBox.SelectedItem is UserGuideTocItem item)
        {
            item.TargetBlock.BringIntoView();
        }
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isLoading)
        {
            return;
        }

        string query = SearchTextBox.Text ?? string.Empty;
        if (query.Length > MaxSearchQueryLength)
        {
            query = query[..MaxSearchQueryLength];
            SearchTextBox.Text = query;
            SearchTextBox.CaretIndex = query.Length;
        }

        ExecuteSearch(query);
    }

    private void OnSearchTextBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
            {
                MoveToMatch(-1);
            }
            else
            {
                MoveToMatch(1);
            }

            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            SearchTextBox.Clear();
            e.Handled = true;
        }
    }

    private void OnSearchPrevClick(object sender, RoutedEventArgs e) => MoveToMatch(-1);

    private void OnSearchNextClick(object sender, RoutedEventArgs e) => MoveToMatch(1);

    private void OnSearchClearClick(object sender, RoutedEventArgs e)
    {
        SearchTextBox.Clear();
        SearchTextBox.Focus();
    }

    private void ExecuteSearch(string rawQuery)
    {
        ClearSearchHighlights();

        string sanitized = SanitizeSearchQuery(rawQuery);
        SearchClearButton.IsEnabled = rawQuery.Length > 0;

        if (sanitized.Length == 0 || DocumentViewer.Document is null)
        {
            UpdateSearchControls();
            return;
        }

        string query = sanitized;

        // Scan each Run independently so highlights never cross block/table-cell boundaries.
        TextPointer? pointer = DocumentViewer.Document.ContentStart;
        while (pointer is not null && pointer.CompareTo(DocumentViewer.Document.ContentEnd) < 0)
        {
            if (pointer.GetPointerContext(LogicalDirection.Forward) == TextPointerContext.Text)
            {
                string runText = pointer.GetTextInRun(LogicalDirection.Forward);
                int searchOffset = 0;

                while (searchOffset < runText.Length)
                {
                    int foundIndex = runText.IndexOf(query, searchOffset, StringComparison.OrdinalIgnoreCase);
                    if (foundIndex < 0)
                    {
                        break;
                    }

                    TextPointer? start = pointer.GetPositionAtOffset(foundIndex);
                    TextPointer? end = pointer.GetPositionAtOffset(foundIndex + query.Length);
                    if (start is not null && end is not null)
                    {
                        var range = new TextRange(start, end);
                        object? originalBackground = range.GetPropertyValue(TextElement.BackgroundProperty);
                        if (originalBackground == DependencyProperty.UnsetValue)
                        {
                            originalBackground = null;
                        }

                        _searchMatches.Add(new SearchMatch(range, originalBackground));
                    }

                    searchOffset = foundIndex + query.Length;
                }
            }

            pointer = pointer.GetNextContextPosition(LogicalDirection.Forward);
        }

        foreach (SearchMatch match in _searchMatches)
        {
            match.Range.ApplyPropertyValue(TextElement.BackgroundProperty, MatchHighlightBrush);
        }

        if (_searchMatches.Count > 0)
        {
            _currentMatchIndex = 0;
            FocusActiveMatch();
        }

        UpdateSearchControls();
    }

    private void MoveToMatch(int delta)
    {
        if (_searchMatches.Count == 0)
        {
            return;
        }

        if (_currentMatchIndex >= 0 && _currentMatchIndex < _searchMatches.Count)
        {
            _searchMatches[_currentMatchIndex].Range.ApplyPropertyValue(TextElement.BackgroundProperty, MatchHighlightBrush);
        }

        _currentMatchIndex = (_currentMatchIndex + delta + _searchMatches.Count) % _searchMatches.Count;
        FocusActiveMatch();
        UpdateSearchControls();
    }

    private void FocusActiveMatch()
    {
        if (_currentMatchIndex < 0 || _currentMatchIndex >= _searchMatches.Count)
        {
            return;
        }

        SearchMatch active = _searchMatches[_currentMatchIndex];
        active.Range.ApplyPropertyValue(TextElement.BackgroundProperty, ActiveMatchHighlightBrush);

        if (active.Range.Start.Parent is FrameworkContentElement element)
        {
            element.BringIntoView();
        }
    }

    private void ClearSearchHighlights()
    {
        for (int i = _searchMatches.Count - 1; i >= 0; i--)
        {
            SearchMatch match = _searchMatches[i];
            match.Range.ApplyPropertyValue(
                TextElement.BackgroundProperty,
                match.OriginalBackground ?? DependencyProperty.UnsetValue);
        }

        _searchMatches.Clear();
        _currentMatchIndex = -1;
    }

    private void UpdateSearchControls()
    {
        bool hasQuery = !string.IsNullOrWhiteSpace(SearchTextBox.Text);
        bool hasMatches = _searchMatches.Count > 0;

        SearchPrevButton.IsEnabled = hasMatches;
        SearchNextButton.IsEnabled = hasMatches;
        SearchClearButton.IsEnabled = (SearchTextBox.Text?.Length ?? 0) > 0;

        if (!hasQuery)
        {
            SearchStatusLabel.Text = string.Empty;
        }
        else if (!hasMatches)
        {
            SearchStatusLabel.Text = "0 / 0";
        }
        else
        {
            SearchStatusLabel.Text = $"{_currentMatchIndex + 1} / {_searchMatches.Count}";
        }
    }

    private void ShowError(string message)
    {
        ErrorMessageText.Text = message;
        ErrorBanner.Visibility = Visibility.Visible;
    }

    private void HideError()
    {
        ErrorMessageText.Text = string.Empty;
        ErrorBanner.Visibility = Visibility.Collapsed;
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        ThemeManager.ThemeChanged -= OnThemeChanged;
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;
        ClearSearchHighlights();
    }

    private static string SanitizeSearchQuery(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        // Strip control characters (e.g., pasted newlines/tabs) and enforce length cap.
        string cleaned = new string(raw.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return cleaned.Length > MaxSearchQueryLength ? cleaned[..MaxSearchQueryLength] : cleaned;
    }

    private static SolidColorBrush FreezeBrush(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }
}
