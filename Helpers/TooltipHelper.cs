using System;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace AgyCliDashboard.Helpers;

/// <summary>
/// Zentraler ToolTip- & Hover-Manager für das AGY CLI Dashboard.
/// Löst zwei fundamentale WinUI 3 UX-Probleme:
/// 1. Harte 5-Sekunden-OS-Grenze: Ersetzt ToolTips an informationsdichten Badges durch persistente
///    Hover-Flyouts (TransientWithDismissOnPointerMoveAway), die beliebig lange geöffnet bleiben.
/// 2. Timer-Flackern: Mutiert existierende ToolTips in-place, sodass periodische Hintergrund-Updates
///    (Health-Watchdogs, Quota-Poller) ein geöffnetes Hover-Fenster niemals vorzeitig schließen oder zerstören.
/// </summary>
public static class TooltipHelper
{
    private sealed class HoverFlyoutState
    {
        public FrameworkElement Target { get; }
        public Flyout Flyout { get; }
        public TextBlock TextBlock { get; }
        public DispatcherTimer DebounceTimer { get; }
        public string CurrentText { get; set; } = string.Empty;

        public HoverFlyoutState(FrameworkElement target, Flyout flyout, TextBlock textBlock, DispatcherTimer debounceTimer)
        {
            Target = target;
            Flyout = flyout;
            TextBlock = textBlock;
            DebounceTimer = debounceTimer;
        }
    }

    private static readonly ConditionalWeakTable<FrameworkElement, HoverFlyoutState> _hoverFlyouts = new();
    private static readonly ConditionalWeakTable<FrameworkElement, ToolTip> _elementTooltips = new();

    /// <summary>
    /// Rüstet ein FrameworkElement mit einem stabilen, persistenten Hover-Flyout aus (ohne 5-Sekunden-Timeout).
    /// </summary>
    public static void EnableHoverFlyout(
        FrameworkElement element,
        FlyoutPlacementMode placement = FlyoutPlacementMode.BottomEdgeAlignedLeft,
        int maxWidth = 540,
        int debounceMs = 180)
    {
        if (element == null) return;
        if (_hoverFlyouts.TryGetValue(element, out _)) return;

        // Standard-ToolTip entfernen, um doppelte Overlays zu verhindern
        ToolTipService.SetToolTip(element, null);

        var textBlock = new TextBlock
        {
            FontSize = 12,
            FontFamily = new FontFamily("Consolas, Cascadia Code, Segoe UI Variable, Segoe UI"),
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = false,
            LineHeight = 18
        };

        if (Application.Current.Resources.TryGetValue("AgyTextPrimary", out var fg) && fg is Brush fgBrush)
        {
            textBlock.Foreground = fgBrush;
        }

        var presenterStyle = new Style(typeof(FlyoutPresenter));
        if (Application.Current.Resources.TryGetValue("AgyCardBg", out var bg) && bg is Brush bgBrush)
        {
            presenterStyle.Setters.Add(new Setter(Control.BackgroundProperty, bgBrush));
        }
        else
        {
            presenterStyle.Setters.Add(new Setter(Control.BackgroundProperty, new SolidColorBrush(Windows.UI.Color.FromArgb(255, 31, 33, 37))));
        }

        if (Application.Current.Resources.TryGetValue("AgyBorderDefault", out var border) && border is Brush borderBrush)
        {
            presenterStyle.Setters.Add(new Setter(Control.BorderBrushProperty, borderBrush));
        }
        else
        {
            presenterStyle.Setters.Add(new Setter(Control.BorderBrushProperty, new SolidColorBrush(Windows.UI.Color.FromArgb(255, 42, 45, 51))));
        }

        presenterStyle.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
        presenterStyle.Setters.Add(new Setter(Control.CornerRadiusProperty, new CornerRadius(8)));
        presenterStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(14, 11, 14, 11)));
        presenterStyle.Setters.Add(new Setter(FrameworkElement.MaxWidthProperty, (double)maxWidth));
        presenterStyle.Setters.Add(new Setter(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled));
        presenterStyle.Setters.Add(new Setter(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto));

        var flyout = new Flyout
        {
            Content = textBlock,
            FlyoutPresenterStyle = presenterStyle,
            Placement = placement,
            ShouldConstrainToRootBounds = false
        };

        var timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(debounceMs)
        };

        var state = new HoverFlyoutState(element, flyout, textBlock, timer);
        _hoverFlyouts.Add(element, state);

        timer.Tick += (s, e) =>
        {
            timer.Stop();
            if (string.IsNullOrWhiteSpace(state.CurrentText)) return;

            try
            {
                var options = new FlyoutShowOptions
                {
                    Placement = placement,
                    ShowMode = FlyoutShowMode.TransientWithDismissOnPointerMoveAway
                };
                flyout.ShowAt(element, options);
            }
            catch { }
        };

        element.PointerEntered += (s, e) =>
        {
            if (string.IsNullOrWhiteSpace(state.CurrentText)) return;
            timer.Stop();
            timer.Start();
        };

        element.PointerExited += (s, e) =>
        {
            timer.Stop();
        };
    }

    /// <summary>
    /// Schließt das Hover-Flyout sofort programmatisch (z. B. bei Mausklick oder Tab-Wechsel).
    /// </summary>
    public static void HideHoverFlyout(FrameworkElement? element)
    {
        if (element == null) return;
        if (_hoverFlyouts.TryGetValue(element, out var state))
        {
            state.DebounceTimer.Stop();
            state.Flyout.Hide();
        }
    }

    /// <summary>
    /// Setzt oder aktualisiert den Tooltip-Text sicher:
    /// 1. Bei registrierten Hover-Flyouts: In-Place Aktualisierung des Textes ohne 5s-Timeout und ohne Schließen.
    /// 2. Bei Standard-Controls: In-Place Mutation des existierenden ToolTip.Content (verhindert WinUI 3 Zerstörung).
    /// 3. Ignoriert redundante identische Updates (Zero-Jitter).
    /// </summary>
    public static void SetToolTip(FrameworkElement? element, string? text)
    {
        if (element == null) return;

        // 1. Hover-Flyout registriert?
        if (_hoverFlyouts.TryGetValue(element, out var flyoutState))
        {
            string cleanText = text ?? string.Empty;
            if (string.Equals(flyoutState.CurrentText, cleanText, StringComparison.Ordinal))
            {
                return;
            }
            flyoutState.CurrentText = cleanText;
            flyoutState.TextBlock.Text = cleanText;
            return;
        }

        // 2. Standard ToolTip In-Place Guard
        if (string.IsNullOrWhiteSpace(text))
        {
            ToolTipService.SetToolTip(element, null);
            _elementTooltips.Remove(element);
            return;
        }

        if (_elementTooltips.TryGetValue(element, out var existingTt))
        {
            if (existingTt.Content is string cur && string.Equals(cur, text, StringComparison.Ordinal))
            {
                return; // Keine Änderung -> nichts tun!
            }
            existingTt.Content = text; // In-Place Mutation
            return;
        }

        var attached = ToolTipService.GetToolTip(element);
        if (attached is ToolTip attTt)
        {
            _elementTooltips.AddOrUpdate(element, attTt);
            if (attTt.Content is string c && string.Equals(c, text, StringComparison.Ordinal))
            {
                return;
            }
            attTt.Content = text;
            return;
        }

        var newTt = new ToolTip { Content = text };
        _elementTooltips.AddOrUpdate(element, newTt);
        ToolTipService.SetToolTip(element, newTt);
    }
}
