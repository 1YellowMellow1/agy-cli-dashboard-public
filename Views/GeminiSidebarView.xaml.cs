using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;

namespace AgyCliDashboard.Views;

public sealed partial class GeminiSidebarView : UserControl, IDisposable
{
    public event EventHandler? InjectProjectRequested;
    public event EventHandler? InjectFileRequested;
    public event EventHandler? InjectGitDiffRequested;
    public event EventHandler? ExpandSplitRequested;

    private readonly SemaphoreSlim _initLock = new(1, 1);
    private bool _isInitialized = false;
    private volatile bool _isDisposed = false;
    private DispatcherTimer? _statusBadgeTimer;
    private const string GeminiDefaultUrl = "https://gemini.google.com/app?hl=de";

    public bool IsInitialized => _isInitialized;

    public GeminiSidebarView()
    {
        InitializeComponent();
    }

    public void SetProjectBadge(string projectName)
    {
        if (TxtProjectBadge != null)
        {
            TxtProjectBadge.Text = string.IsNullOrWhiteSpace(projectName) ? "Global" : projectName;
        }
    }

    public void ShowStatusMessage(string message, int durationMs = 2500)
    {
        if (BdrStatusBadge == null || TxtStatusBadge == null) return;
        TxtStatusBadge.Text = message;
        BdrStatusBadge.Visibility = Visibility.Visible;

        _statusBadgeTimer?.Stop();
        _statusBadgeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(durationMs) };
        _statusBadgeTimer.Tick += (s, e) =>
        {
            _statusBadgeTimer?.Stop();
            BdrStatusBadge.Visibility = Visibility.Collapsed;
        };
        _statusBadgeTimer.Start();
    }

    public async Task<bool> EnsureInitializedAsync()
    {
        if (_isDisposed) return false;
        await _initLock.WaitAsync();
        try
        {
            if (_isDisposed) return false;
            if (_isInitialized) return true;

            PnlPlaceholder.Visibility = Visibility.Visible;
            ProgressBarLoading.Visibility = Visibility.Visible;
            if (RingLoading != null) RingLoading.IsActive = true;

            // 1. Geteiltes CoreWebView2Environment aus CoBrowserView abrufen
            var sharedEnv = await CoBrowserView.GetOrCreateSharedEnvironmentAsync();
            if (sharedEnv == null)
            {
                TxtLoadingStatus.Text = "Fehler beim Initialisieren der Browser-Engine.";
                return false;
            }

            // 2. Anbindung an WebView2-Steuerelement
            await GeminiBrowser.EnsureCoreWebView2Async(sharedEnv);
            if (GeminiBrowser?.CoreWebView2 == null)
            {
                TxtLoadingStatus.Text = "CoreWebView2 konnte nicht geladen werden.";
                return false;
            }

            // 3. Einstellungen für reibungslose Web-Nutzung konfigurieren
            GeminiBrowser.CoreWebView2.Settings.IsStatusBarEnabled = false;
            GeminiBrowser.CoreWebView2.Settings.AreDevToolsEnabled = true;
            GeminiBrowser.CoreWebView2.Settings.IsBuiltInErrorPageEnabled = true;

            // 4. Ereignisse verdrahten
            GeminiBrowser.CoreWebView2.NavigationStarting += CoreWebView2_NavigationStarting;
            GeminiBrowser.CoreWebView2.NavigationCompleted += CoreWebView2_NavigationCompleted;

            // 5. Standard-URL ansteuern
            GeminiBrowser.CoreWebView2.Navigate(GeminiDefaultUrl);

            _isInitialized = true;
            return true;
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[GeminiSidebarView] Init Exception: {ex.Message}");
            if (TxtLoadingStatus != null)
            {
                TxtLoadingStatus.Text = $"Fehler: {ex.Message}";
            }
            return false;
        }
        finally
        {
            _initLock.Release();
        }
    }

    private void CoreWebView2_NavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        ProgressBarLoading.Visibility = Visibility.Visible;
    }

    private void CoreWebView2_NavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        ProgressBarLoading.Visibility = Visibility.Collapsed;
        PnlPlaceholder.Visibility = Visibility.Collapsed;
        if (RingLoading != null) RingLoading.IsActive = false;
    }

    /// <summary>
    /// Injiziert vorbereiteten Prompt-Text direkt in das Gemini-Chat-Eingabefeld und kopiert ihn sicherheitshalber in die Zwischenablage.
    /// </summary>
    public async Task<bool> InjectPromptTextAsync(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return false;

        // 1. Text immer in die Windows-Zwischenablage legen
        try
        {
            var dp = new DataPackage();
            dp.SetText(content);
            Clipboard.SetContent(dp);
        }
        catch (Exception exClip)
        {
            TelemetryLogger.Log($"[GeminiSidebarView] Clipboard error: {exClip.Message}");
        }

        // 2. Wenn Browser noch nicht bereit ist, mindestens Clipboard-Meldung anzeigen
        if (!_isInitialized || GeminiBrowser?.CoreWebView2 == null)
        {
            ShowStatusMessage("📋 In Zwischenablage kopiert");
            return false;
        }

        // 3. DOM-Injektion in das Gemini-Eingabefeld ausführen
        try
        {
            string jsonText = JsonSerializer.Serialize(content);
            string script = $@"
                (function() {{
                    try {{
                        const text = {jsonText};
                        let target = document.querySelector('rich-textarea [contenteditable=""true""]') ||
                                     document.querySelector('div.ql-editor[contenteditable=""true""]') ||
                                     document.querySelector('[contenteditable=""true""]') ||
                                     document.querySelector('textarea');
                        if (target) {{
                            target.focus();
                            if (target.tagName && target.tagName.toLowerCase() === 'textarea') {{
                                target.value = text;
                            }} else {{
                                target.innerText = text;
                            }}
                            target.dispatchEvent(new Event('input', {{ bubbles: true }}));
                            target.dispatchEvent(new Event('change', {{ bubbles: true }}));
                            return 'ok';
                        }}
                        return 'not_found';
                    }} catch(e) {{
                        return 'err:' + e.message;
                    }}
                }})();
            ";

            string result = await GeminiBrowser.CoreWebView2.ExecuteScriptAsync(script);
            if (result != null && result.Contains("ok", StringComparison.OrdinalIgnoreCase))
            {
                ShowStatusMessage("✓ In Gemini eingefügt");
                return true;
            }
            else
            {
                ShowStatusMessage("📋 In Zwischenablage (Strg+V)");
                return true;
            }
        }
        catch (Exception exScript)
        {
            TelemetryLogger.Log($"[GeminiSidebarView] ExecuteScriptAsync error: {exScript.Message}");
            ShowStatusMessage("📋 In Zwischenablage (Strg+V)");
            return true;
        }
    }

    /// <summary>
    /// Extrahiert die letzte generierte Antwort aus dem Gemini-Chat.
    /// </summary>
    public async Task<string?> ExtractLastResponseAsync()
    {
        if (!_isInitialized || GeminiBrowser?.CoreWebView2 == null) return null;

        try
        {
            string script = @"
                (function() {
                    try {
                        let elements = document.querySelectorAll('message-content, .model-response-text, .response-content, .markdown');
                        if (elements && elements.length > 0) {
                            return elements[elements.length - 1].innerText;
                        }
                        return '';
                    } catch(e) {
                        return '';
                    }
                })();
            ";

            string jsonResult = await GeminiBrowser.CoreWebView2.ExecuteScriptAsync(script);
            if (!string.IsNullOrWhiteSpace(jsonResult) && jsonResult != "\"\"" && jsonResult != "null")
            {
                return JsonSerializer.Deserialize<string>(jsonResult);
            }
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[GeminiSidebarView] ExtractLastResponse error: {ex.Message}");
        }
        return null;
    }

    private void BtnExpandSplit_Click(object sender, RoutedEventArgs e)
    {
        ExpandSplitRequested?.Invoke(this, EventArgs.Empty);
    }

    private void BtnReloadGemini_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            GeminiBrowser?.CoreWebView2?.Reload();
        }
        catch { }
    }

    private void BtnHomeGemini_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            GeminiBrowser?.CoreWebView2?.Navigate(GeminiDefaultUrl);
        }
        catch { }
    }

    private void BtnInjectProject_Click(object sender, RoutedEventArgs e)
    {
        InjectProjectRequested?.Invoke(this, EventArgs.Empty);
    }

    private void BtnInjectFile_Click(object sender, RoutedEventArgs e)
    {
        InjectFileRequested?.Invoke(this, EventArgs.Empty);
    }

    private void BtnInjectGitDiff_Click(object sender, RoutedEventArgs e)
    {
        InjectGitDiffRequested?.Invoke(this, EventArgs.Empty);
    }

    private async void BtnCopyResponse_Click(object sender, RoutedEventArgs e)
    {
        string? responseText = await ExtractLastResponseAsync();
        if (!string.IsNullOrWhiteSpace(responseText))
        {
            var dp = new DataPackage();
            dp.SetText(responseText);
            Clipboard.SetContent(dp);
            ShowStatusMessage("✓ Antwort kopiert");
        }
        else
        {
            ShowStatusMessage("Keine Antwort gefunden");
        }
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        _statusBadgeTimer?.Stop();

        try
        {
            if (GeminiBrowser?.CoreWebView2 != null)
            {
                GeminiBrowser.CoreWebView2.NavigationStarting -= CoreWebView2_NavigationStarting;
                GeminiBrowser.CoreWebView2.NavigationCompleted -= CoreWebView2_NavigationCompleted;
            }
        }
        catch { }

        _initLock.Dispose();
    }
}
