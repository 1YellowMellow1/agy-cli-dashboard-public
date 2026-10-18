using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Windows.ApplicationModel.DataTransfer;
using AgyCliDashboard.Helpers;

namespace AgyCliDashboard.Views;

public sealed partial class PromptsSidebarView : UserControl
{
    public event EventHandler<string>? PromptSelectedForInput;
    public event EventHandler<UserPromptItem>? PromptOpenInEditorRequested;
    public event EventHandler? RefreshRequested;
    public event EventHandler? AddCustomPromptRequested;
    public event EventHandler? SavePromptRequested;
    public event EventHandler? CancelPromptRequested;

    public ObservableCollection<UserPromptItem> DisplayedPrompts { get; } = new();
    private readonly List<UserPromptItem> _allPrompts = new();

    private int _templatesCount = 0;
    private string _currentProjectBadge = "Projekt";

    public StackPanel CustomPromptCardsPanel => PnlCustomPromptCardsList;
    public StackPanel RareAuditCardsPanel => PnlRareAuditCardsList;
    public StackPanel CustomCardsHost => PnlCustomPromptCardsList;
    public StackPanel AuditCardsHost => PnlRareAuditCardsList;
    public bool IsTemplatesMode => PnlTemplatesView?.Visibility == Visibility.Visible;
    public bool IsFormOpen => PnlTemplatesFormView?.Visibility == Visibility.Visible;

    public TextBox PromptNameInput => TxtCustomPromptName;
    public TextBox PromptContentInput => TxtCustomPromptInput;
    public StackPanel ColorPalettePanel => PnlColorPalette;
    public TextBlock FormTitleText => TxtFormTitle;

    public PromptsSidebarView()
    {
        this.InitializeComponent();
        SwitchToHistoryMode();
    }

    public void SwitchToTemplatesMode()
    {
        if (PnlTemplatesView == null || PnlHistoryView == null) return;
        PnlTemplatesView.Visibility = Visibility.Visible;
        PnlHistoryView.Visibility = Visibility.Collapsed;

        if (BtnSegmentTemplates != null)
        {
            BtnSegmentTemplates.Background = (Brush)Application.Current.Resources["AgyCardBg"];
            BtnSegmentTemplates.BorderBrush = (Brush)Application.Current.Resources["AgyBorderDefault"];
            BtnSegmentTemplates.BorderThickness = new Thickness(1);
        }
        if (TxtSegmentTemplatesLabel != null)
        {
            TxtSegmentTemplatesLabel.Foreground = (Brush)Application.Current.Resources["AgyTextPrimary"];
            TxtSegmentTemplatesLabel.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        }

        if (BtnSegmentHistory != null)
        {
            BtnSegmentHistory.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            BtnSegmentHistory.BorderThickness = new Thickness(0);
        }
        if (TxtSegmentHistoryLabel != null)
        {
            TxtSegmentHistoryLabel.Foreground = (Brush)Application.Current.Resources["AgyTextMuted"];
            TxtSegmentHistoryLabel.FontWeight = Microsoft.UI.Text.FontWeights.Normal;
        }

        if (TxtPromptsHeader != null)
        {
            TxtPromptsHeader.Text = Helpers.Loc.Tr("Sidebars.Prompts.Header", "PROMPT-VORLAGEN");
        }
        UpdateHeaderAndEmptyState();
    }

    public void SwitchToHistoryMode()
    {
        if (PnlTemplatesView == null || PnlHistoryView == null) return;
        HideFormView();
        PnlTemplatesView.Visibility = Visibility.Collapsed;
        PnlHistoryView.Visibility = Visibility.Visible;

        if (BtnSegmentHistory != null)
        {
            BtnSegmentHistory.Background = (Brush)Application.Current.Resources["AgyCardBg"];
            BtnSegmentHistory.BorderBrush = (Brush)Application.Current.Resources["AgyBorderDefault"];
            BtnSegmentHistory.BorderThickness = new Thickness(1);
        }
        if (TxtSegmentHistoryLabel != null)
        {
            TxtSegmentHistoryLabel.Foreground = (Brush)Application.Current.Resources["AgyTextPrimary"];
            TxtSegmentHistoryLabel.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        }

        if (BtnSegmentTemplates != null)
        {
            BtnSegmentTemplates.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            BtnSegmentTemplates.BorderThickness = new Thickness(0);
        }
        if (TxtSegmentTemplatesLabel != null)
        {
            TxtSegmentTemplatesLabel.Foreground = (Brush)Application.Current.Resources["AgyTextMuted"];
            TxtSegmentTemplatesLabel.FontWeight = Microsoft.UI.Text.FontWeights.Normal;
        }

        if (TxtPromptsHeader != null)
        {
            TxtPromptsHeader.Text = Helpers.Loc.Tr("Sidebars.Prompts.HistoryHeader", "CHAT-PROMPTS");
        }
        UpdateHeaderAndEmptyState();
        ScrollToBottom();
    }

    public void ShowFormView(bool isNew, string name, string prompt, string colorHex)
    {
        if (PnlTemplatesView == null || PnlTemplatesListView == null || PnlTemplatesFormView == null) return;
        SwitchToTemplatesMode();
        PnlTemplatesListView.Visibility = Visibility.Collapsed;
        PnlTemplatesFormView.Visibility = Visibility.Visible;

        if (TxtFormTitle != null)
        {
            TxtFormTitle.Text = isNew ? "NEUER PROMPT" : "PROMPT BEARBEITEN";
        }
        if (TxtCustomPromptName != null)
        {
            TxtCustomPromptName.Text = name ?? string.Empty;
            TxtCustomPromptName.Focus(FocusState.Programmatic);
            TxtCustomPromptName.SelectAll();
        }
        if (TxtCustomPromptInput != null)
        {
            TxtCustomPromptInput.Text = prompt ?? string.Empty;
        }
    }

    public void HideFormView()
    {
        if (PnlTemplatesFormView != null) PnlTemplatesFormView.Visibility = Visibility.Collapsed;
        if (PnlTemplatesListView != null) PnlTemplatesListView.Visibility = Visibility.Visible;
    }

    public void SetTemplatesCount(int count)
    {
        _templatesCount = count;
        if (IsTemplatesMode)
        {
            UpdateHeaderAndEmptyState();
        }
    }

    public void SetProjectBadge(string projectName)
    {
        _currentProjectBadge = string.IsNullOrWhiteSpace(projectName) ? "Projekt" : projectName;
        if (TxtProjectBadge != null)
        {
            TxtProjectBadge.Text = _currentProjectBadge;
        }
    }

    public void SetPrompts(string chatTitle, IEnumerable<UserPromptItem> prompts)
    {
        string title = string.IsNullOrWhiteSpace(chatTitle) ? "Aktiver Chat" : chatTitle;
        if (TxtChatTitle != null && TxtChatTitle.Text != title)
        {
            TxtChatTitle.Text = title;
        }

        var incomingList = prompts as IList<UserPromptItem> ?? prompts.ToList();

        // 1. Identitätsprüfung: Haben sich die Prompts überhaupt geändert?
        if (_allPrompts.Count == incomingList.Count)
        {
            bool isIdentical = true;
            for (int i = 0; i < _allPrompts.Count; i++)
            {
                if (_allPrompts[i].Index != incomingList[i].Index ||
                    _allPrompts[i].CleanText != incomingList[i].CleanText)
                {
                    isIdentical = false;
                    break;
                }

                if (_allPrompts[i].AssistantSummary != incomingList[i].AssistantSummary)
                {
                    _allPrompts[i].AssistantSummary = incomingList[i].AssistantSummary;
                }
            }

            if (isIdentical)
            {
                return;
            }
        }

        // 2. Append-Only Prüfung: Wurden lediglich am Ende neue Prompts hinzugefügt?
        if (incomingList.Count > _allPrompts.Count && _allPrompts.Count > 0)
        {
            bool isAppendOnly = true;
            for (int i = 0; i < _allPrompts.Count; i++)
            {
                if (_allPrompts[i].Index != incomingList[i].Index ||
                    _allPrompts[i].CleanText != incomingList[i].CleanText)
                {
                    isAppendOnly = false;
                    break;
                }

                if (_allPrompts[i].AssistantSummary != incomingList[i].AssistantSummary)
                {
                    _allPrompts[i].AssistantSummary = incomingList[i].AssistantSummary;
                }
            }

            if (isAppendOnly)
            {
                string query = TxtSearch?.Text?.Trim() ?? string.Empty;
                for (int i = _allPrompts.Count; i < incomingList.Count; i++)
                {
                    var item = incomingList[i];
                    _allPrompts.Add(item);
                    if (MatchesFilter(item, query))
                    {
                        DisplayedPrompts.Add(item);
                    }
                }
                UpdateHeaderAndEmptyState();
                return;
            }
        }

        // 3. Vollständige Neubelegung
        _allPrompts.Clear();
        _allPrompts.AddRange(incomingList);
        ApplyFilter();
        ScrollToBottom();
    }

    private void TxtSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        ApplyFilter();
    }

    private static bool MatchesFilter(UserPromptItem item, string query)
    {
        if (string.IsNullOrEmpty(query)) return true;
        return (item.CleanText?.Contains(query, StringComparison.OrdinalIgnoreCase) == true) ||
               (item.DisplayIndex?.Contains(query, StringComparison.OrdinalIgnoreCase) == true) ||
               (!string.IsNullOrEmpty(item.AssistantSummary) && item.AssistantSummary.Contains(query, StringComparison.OrdinalIgnoreCase));
    }

    private void UpdateHeaderAndEmptyState()
    {
        if (IsTemplatesMode)
        {
            if (TxtPromptCount != null)
            {
                TxtPromptCount.Text = $"{_templatesCount} Vorlage{(_templatesCount == 1 ? "" : "n")}";
            }
            return;
        }

        if (TxtPromptCount != null)
        {
            TxtPromptCount.Text = $"{_allPrompts.Count} Prompt{(_allPrompts.Count == 1 ? "" : "s")}";
        }
        if (TxtSegmentHistoryLabel != null)
        {
            TxtSegmentHistoryLabel.Text = _allPrompts.Count > 0 ? $"Verlauf ({_allPrompts.Count})" : "Chat-Verlauf";
        }
        if (PnlEmptyState != null)
        {
            PnlEmptyState.Visibility = DisplayedPrompts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        if (ListPrompts != null)
        {
            ListPrompts.Visibility = DisplayedPrompts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void ApplyFilter()
    {
        string query = TxtSearch?.Text?.Trim() ?? string.Empty;
        DisplayedPrompts.Clear();

        var filtered = string.IsNullOrEmpty(query)
            ? _allPrompts
            : _allPrompts.Where(p => MatchesFilter(p, query));

        foreach (var p in filtered)
        {
            DisplayedPrompts.Add(p);
        }

        UpdateHeaderAndEmptyState();
    }

    private void BtnSegmentTemplates_Click(object sender, RoutedEventArgs e)
    {
        SwitchToTemplatesMode();
    }

    private void BtnSegmentHistory_Click(object sender, RoutedEventArgs e)
    {
        SwitchToHistoryMode();
    }

    private void BtnAddCustomPrompt_Click(object sender, RoutedEventArgs e)
    {
        AddCustomPromptRequested?.Invoke(this, EventArgs.Empty);
    }

    private void BtnBackToTemplatesList_Click(object sender, RoutedEventArgs e)
    {
        CancelPromptRequested?.Invoke(this, EventArgs.Empty);
    }

    private void BtnCancelPromptForm_Click(object sender, RoutedEventArgs e)
    {
        CancelPromptRequested?.Invoke(this, EventArgs.Empty);
    }

    private void BtnSavePromptForm_Click(object sender, RoutedEventArgs e)
    {
        SavePromptRequested?.Invoke(this, EventArgs.Empty);
    }

    private void TxtCustomPromptInput_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            var ctrlState = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control);
            if (ctrlState.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
            {
                e.Handled = true;
                SavePromptRequested?.Invoke(this, EventArgs.Empty);
            }
        }
        else if (e.Key == Windows.System.VirtualKey.Escape)
        {
            e.Handled = true;
            CancelPromptRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    private void BtnRefresh_Click(object sender, RoutedEventArgs e)
    {
        RefreshRequested?.Invoke(this, EventArgs.Empty);
    }

    private void BtnLoadPrompt_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is UserPromptItem item)
        {
            PromptSelectedForInput?.Invoke(this, item.CleanText);
        }
    }

    private void BtnCopyPrompt_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is UserPromptItem item)
        {
            try
            {
                var dp = new DataPackage();
                dp.SetText(item.CleanText);
                Clipboard.SetContent(dp);
                ToolTipService.SetToolTip(btn, "Kopiert!");
                var resetTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                EventHandler<object> tickHandler = null!;
                tickHandler = (s, ev) =>
                {
                    resetTimer.Stop();
                    resetTimer.Tick -= tickHandler;
                    try { ToolTipService.SetToolTip(btn, "Prompt in Zwischenablage kopieren"); } catch { }
                };
                resetTimer.Tick += tickHandler;
                resetTimer.Start();
            }
            catch { }
        }
    }

    private void BtnCopySummary_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is UserPromptItem item && !string.IsNullOrWhiteSpace(item.AssistantSummary))
        {
            try
            {
                var dp = new DataPackage();
                dp.SetText(item.AssistantSummary);
                Clipboard.SetContent(dp);
                ToolTipService.SetToolTip(btn, "Fazit kopiert!");
                var resetTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                EventHandler<object> tickHandler = null!;
                tickHandler = (s, ev) =>
                {
                    resetTimer.Stop();
                    resetTimer.Tick -= tickHandler;
                    try { ToolTipService.SetToolTip(btn, "Fazit in Zwischenablage kopieren"); } catch { }
                };
                resetTimer.Tick += tickHandler;
                resetTimer.Start();
            }
            catch { }
        }
    }

    private void BtnOpenEditor_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is UserPromptItem item)
        {
            PromptOpenInEditorRequested?.Invoke(this, item);
        }
    }

    private void PromptCard_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (e.OriginalSource is DependencyObject dep)
        {
            var parentBtn = FindParent<Button>(dep);
            if (parentBtn != null) return;
        }

        if (sender is FrameworkElement fe && fe.DataContext is UserPromptItem item)
        {
            PromptSelectedForInput?.Invoke(this, item.CleanText);
        }
    }

    private static T? FindParent<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current != null)
        {
            if (current is T match) return match;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    public void ScrollToBottom()
    {
        if (DispatcherQueue != null && !DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(PerformScrollToBottom);
        }
        else
        {
            PerformScrollToBottom();
        }
    }

    private void PerformScrollToBottom()
    {
        try
        {
            if (this.Visibility != Visibility.Visible || DisplayedPrompts.Count == 0 || ListPrompts == null) return;
            var lastItem = DisplayedPrompts[^1];
            ListPrompts.ScrollIntoView(lastItem);

            var sv = FindScrollViewer(ListPrompts);
            if (sv != null && sv.ScrollableHeight > 0)
            {
                sv.ChangeView(null, sv.ScrollableHeight, null, disableAnimation: true);
            }
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[PromptsSidebarView PerformScrollToBottom Error] {ex.Message}");
        }
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject? parent)
    {
        if (parent == null) return null;
        if (parent is ScrollViewer sv) return sv;
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            var result = FindScrollViewer(child);
            if (result != null) return result;
        }
        return null;
    }

    public void ApplyLocalization()
    {
        if (TxtPromptsHeader != null)
        {
            TxtPromptsHeader.Text = IsTemplatesMode
                ? Helpers.Loc.Tr("Sidebars.Prompts.Header", "PROMPT-VORLAGEN")
                : Helpers.Loc.Tr("Sidebars.Prompts.HistoryHeader", "CHAT-PROMPTS");
        }
        if (BtnRefreshPrompts != null)
        {
            ToolTipService.SetToolTip(BtnRefreshPrompts, Helpers.Loc.Tr("Sidebars.Prompts.RefreshTooltip", "Ansicht neu laden"));
        }
        if (TxtSearch != null)
        {
            TxtSearch.PlaceholderText = Helpers.Loc.Tr("Sidebars.Prompts.SearchPlaceholder", "Prompts durchsuchen...");
        }
    }
}
