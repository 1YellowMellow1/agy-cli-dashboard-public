using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using System;

namespace AgyCliDashboard.Views;

public sealed partial class HeaderView : UserControl
{
    public event RoutedEventHandler? ToggleSidebarClick;
    public event RoutedEventHandler? ToggleCoBrowserClick;
    public event EventHandler? ToggleCoBrowserLongPressed;
    public event RoutedEventHandler? CheckUpdateClick;
    public event RightTappedEventHandler? CheckUpdateRightTapped;
    public event RoutedEventHandler? CloseHeaderNoticeClick;
    public event RoutedEventHandler? GeminiModelStatusClick;
    public event RightTappedEventHandler? GeminiModelStatusRightTapped;
    public event RoutedEventHandler? QuotaStatusClick;
    public event RightTappedEventHandler? QuotaStatusRightTapped;

    private DispatcherTimer? _coBrowserLongPressTimer;
    private bool _isCoBrowserLongPressHandled = false;

    public HeaderView()
    {
        InitializeComponent();
        Loaded += HeaderView_Loaded;

        BtnCoBrowserToggle.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(BtnCoBrowserToggle_PointerPressed), true);
        BtnCoBrowserToggle.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(BtnCoBrowserToggle_PointerReleased), true);
        BtnCoBrowserToggle.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(BtnCoBrowserToggle_PointerReleased), true);
    }

    private void HeaderView_Loaded(object sender, RoutedEventArgs e)
    {
        // Hover-Flyouts ohne 5-Sekunden-Timeout fuer alle Diagnose- und Status-Badges aktivieren
        Helpers.TooltipHelper.EnableHoverFlyout(BtnQuotaStatus, Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight, maxWidth: 540);
        Helpers.TooltipHelper.EnableHoverFlyout(BdrApiLoadStatus, Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight, maxWidth: 540);
        Helpers.TooltipHelper.EnableHoverFlyout(BtnGeminiModelStatus, Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedLeft, maxWidth: 500);
        Helpers.TooltipHelper.EnableHoverFlyout(BtnCheckUpdate, Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedLeft, maxWidth: 480);

        if (FindName("BtnChatTickets") is FrameworkElement btnChat)
        {
            Helpers.TooltipHelper.EnableHoverFlyout(btnChat, Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedLeft, maxWidth: 480);
        }
    }

    private void BtnToggleSidebar_Click(object sender, RoutedEventArgs e)
    {
        ToggleSidebarClick?.Invoke(sender, e);
    }

    private void BtnCoBrowserToggle_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var props = e.GetCurrentPoint(BtnCoBrowserToggle).Properties;
        if (!props.IsLeftButtonPressed) return;

        _isCoBrowserLongPressHandled = false;
        if (_coBrowserLongPressTimer == null)
        {
            _coBrowserLongPressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _coBrowserLongPressTimer.Tick += (s, ev) =>
            {
                _coBrowserLongPressTimer?.Stop();
                _isCoBrowserLongPressHandled = true;
                ToggleCoBrowserLongPressed?.Invoke(this, EventArgs.Empty);
            };
        }
        _coBrowserLongPressTimer.Stop();
        _coBrowserLongPressTimer.Start();
    }

    private void BtnCoBrowserToggle_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        _coBrowserLongPressTimer?.Stop();
    }

    private void BtnCoBrowserToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_isCoBrowserLongPressHandled)
        {
            _isCoBrowserLongPressHandled = false;
            return;
        }
        ToggleCoBrowserClick?.Invoke(sender, e);
    }

    private void BtnCheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        CheckUpdateClick?.Invoke(sender, e);
    }

    private void BtnCheckUpdate_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        CheckUpdateRightTapped?.Invoke(sender, e);
    }

    private void BtnCloseHeaderNotice_Click(object sender, RoutedEventArgs e)
    {
        CloseHeaderNoticeClick?.Invoke(sender, e);
    }

    private void BtnGeminiModelStatus_Click(object sender, RoutedEventArgs e)
    {
        GeminiModelStatusClick?.Invoke(sender, e);
    }

    private void BtnGeminiModelStatus_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        GeminiModelStatusRightTapped?.Invoke(sender, e);
    }

    private void BtnQuotaStatus_Click(object sender, RoutedEventArgs e)
    {
        QuotaStatusClick?.Invoke(sender, e);
    }

    private void BtnQuotaStatus_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        e.Handled = true;
        QuotaStatusRightTapped?.Invoke(sender, e);
    }

    public void UpdateQuotaStatus(string text, Microsoft.UI.Xaml.Media.Brush statusBrush, bool isSpinning = false, string? tooltip = null, Microsoft.UI.Xaml.Media.Brush? borderBrush = null, Thickness? borderThickness = null, Microsoft.UI.Xaml.Media.Brush? backgroundBrush = null)
    {
        if (TxtQuotaStatus != null) TxtQuotaStatus.Text = text;
        if (DotQuotaStatus != null)
        {
            DotQuotaStatus.Fill = statusBrush;
            DotQuotaStatus.Visibility = isSpinning ? Visibility.Collapsed : Visibility.Visible;
        }
        if (SpinnerQuotaStatus != null)
        {
            SpinnerQuotaStatus.IsActive = isSpinning;
            SpinnerQuotaStatus.Visibility = isSpinning ? Visibility.Visible : Visibility.Collapsed;
        }
        if (borderBrush != null && BtnQuotaStatus != null)
        {
            BtnQuotaStatus.BorderBrush = borderBrush;
        }
        if (borderThickness.HasValue && BtnQuotaStatus != null)
        {
            BtnQuotaStatus.BorderThickness = borderThickness.Value;
        }
        if (backgroundBrush != null && BtnQuotaStatus != null)
        {
            BtnQuotaStatus.Background = backgroundBrush;
        }
        if (tooltip != null && BtnQuotaStatus != null)
        {
            Helpers.TooltipHelper.SetToolTip(BtnQuotaStatus, tooltip);
        }
    }

    public void SetQuotaTurboState(bool isTurbo, string glyph = "⚡")
    {
        if (TxtQuotaTurboBadge != null)
        {
            TxtQuotaTurboBadge.Visibility = isTurbo ? Visibility.Visible : Visibility.Collapsed;
            TxtQuotaTurboBadge.Text = glyph;
        }
        if (QuotaTurboGlowBorder != null)
        {
            QuotaTurboGlowBorder.Visibility = isTurbo ? Visibility.Visible : Visibility.Collapsed;
        }
        try
        {
            if (isTurbo) QuotaTurboGlowStoryboard?.Begin();
            else QuotaTurboGlowStoryboard?.Stop();
        }
        catch { }
    }

    public void UpdateApiLoadStatus(string text, Microsoft.UI.Xaml.Media.Brush statusBrush, bool isSpinning = false, string? tooltip = null)
    {
        if (TxtApiLoadStatus != null) TxtApiLoadStatus.Text = text;
        if (DotApiLoadStatus != null)
        {
            DotApiLoadStatus.Fill = statusBrush;
            DotApiLoadStatus.Visibility = isSpinning ? Visibility.Collapsed : Visibility.Visible;
        }
        if (SpinnerApiLoadStatus != null)
        {
            SpinnerApiLoadStatus.IsActive = isSpinning;
            SpinnerApiLoadStatus.Visibility = isSpinning ? Visibility.Visible : Visibility.Collapsed;
        }
        if (tooltip != null && BdrApiLoadStatus != null)
        {
            Helpers.TooltipHelper.SetToolTip(BdrApiLoadStatus, tooltip);
        }
    }

    public void ShowNotification(string title, string message, Microsoft.UI.Xaml.Media.Brush indicatorBrush)
    {
        if (TxtHeaderNoticeTitle != null) TxtHeaderNoticeTitle.Text = title;
        if (TxtHeaderNoticeMessage != null) TxtHeaderNoticeMessage.Text = message;
        if (DotHeaderNotice != null) DotHeaderNotice.Fill = indicatorBrush;

        string fullTooltip = string.IsNullOrEmpty(title) ? message : $"{title}:\n{message}";
        if (PnlHeaderNotification != null) Helpers.TooltipHelper.SetToolTip(PnlHeaderNotification, fullTooltip);
        if (TxtHeaderNoticeMessage != null) Helpers.TooltipHelper.SetToolTip(TxtHeaderNoticeMessage, fullTooltip);

        if (PnlHeaderNotification != null) PnlHeaderNotification.Visibility = Visibility.Visible;
        if (TitleBarDragArea != null) TitleBarDragArea.Visibility = Visibility.Collapsed;
    }

    public void HideNotification()
    {
        if (PnlHeaderNotification != null) PnlHeaderNotification.Visibility = Visibility.Collapsed;
        if (TitleBarDragArea != null) TitleBarDragArea.Visibility = Visibility.Visible;
    }
}


