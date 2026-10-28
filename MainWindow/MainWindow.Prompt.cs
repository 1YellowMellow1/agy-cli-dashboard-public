using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace AgyCliDashboard;

/// <summary>
/// Partial class MainWindow: Chat-Prompt-Eingabe, Tastatur-Interaktion & Schnellaktions-Buttons.
/// Verwaltet die zentrale Texteingabe, Dateianhänge, Schnellschaltflächen (DeepThink, Reflexion, Tests etc.) und das Dispatching an ConPTY.
/// Für Transkript-Prompt-Historie siehe MainWindow.Prompts.cs.
/// Für benutzerdefinierte Vorlagen siehe MainWindow.CustomPrompts.cs.
/// </summary>
public sealed partial class MainWindow : Window
{
    public TextBox TxtChatInput => UcPromptEditor.TxtChatInput;

    public TextBlock TxtModelName => UcPromptEditor.TxtModelName;
    public Button BtnDeepThink => UcPromptEditor.BtnDeepThink;
    public Microsoft.UI.Xaml.Shapes.Path IconDeepThink => UcPromptEditor.IconDeepThink;
    public Button BtnProjectDocs => UcPromptEditor.BtnProjectDocs;
    public Microsoft.UI.Xaml.Shapes.Path IconProjectDocs => UcPromptEditor.IconProjectDocs;
    public Button BtnGlobalErrorCheck => UcPromptEditor.BtnGlobalErrorCheck;
    public Microsoft.UI.Xaml.Shapes.Path IconGlobalErrorCheck => UcPromptEditor.IconGlobalErrorCheck;
    public Button BtnSubagent => UcPromptEditor.BtnSubagent;
    public Microsoft.UI.Xaml.Shapes.Path IconSubagent => UcPromptEditor.IconSubagent;
    public Button BtnWebResearch => UcPromptEditor.BtnWebResearch;
    public Microsoft.UI.Xaml.Shapes.Path IconWebResearch => UcPromptEditor.IconWebResearch;
    public Button BtnReflection => UcPromptEditor.BtnReflection;
    public Microsoft.UI.Xaml.Shapes.Path IconReflection => UcPromptEditor.IconReflection;
    public Button BtnE2ETest => UcPromptEditor.BtnE2ETest;
    public Microsoft.UI.Xaml.Shapes.Path IconE2ETest => UcPromptEditor.IconE2ETest;
    public Button BtnDeadCodeCheck => UcPromptEditor.BtnDeadCodeCheck;
    public Microsoft.UI.Xaml.Shapes.Path IconDeadCodeCheck => UcPromptEditor.IconDeadCodeCheck;
    public Button BtnIrrwegCleanup => UcPromptEditor.BtnIrrwegCleanup;
    public Microsoft.UI.Xaml.Shapes.Path IconIrrwegCleanup => UcPromptEditor.IconIrrwegCleanup;
    public Button BtnSimplify => UcPromptEditor.BtnSimplify;
    public Microsoft.UI.Xaml.Shapes.Path IconSimplify => UcPromptEditor.IconSimplify;
    public Button BtnZeroBug => UcPromptEditor.BtnZeroBug;
    public Microsoft.UI.Xaml.Shapes.Path IconZeroBug => UcPromptEditor.IconZeroBug;
    public Button BtnDauTest => UcPromptEditor.BtnDauTest;
    public Microsoft.UI.Xaml.Shapes.Path IconDauTest => UcPromptEditor.IconDauTest;
    public Button BtnCustomPrompt => UcPromptEditor.BtnCustomPrompt;
    public Microsoft.UI.Xaml.Shapes.Path IconCustomPrompt => UcPromptEditor.IconCustomPrompt;
    public Button BtnProjectCleanup => BtnProjectCleanupSidebar;
    public Button BtnGitStatusBadge => UcPromptEditor.BtnGitStatusBadge;
    public Button BtnProtocolBadge => UcPromptEditor.BtnProtocolBadge;
    public Button BtnKnowledgeBadge => UcPromptEditor.BtnKnowledgeBadge;
    public Border ActionBarProgressBar => UcPromptEditor.ActionBarProgressBar;
    public ItemsControl AttachmentStagingControl => UcPromptEditor.AttachmentStagingControl;
    public Border ChatInputPulseBorder => UcPromptEditor.ChatInputPulseBorder;
    public Button BtnSendMessage => UcPromptEditor.BtnSendMessage;
    public Button BtnVoice => UcPromptEditor.BtnVoice;
    public ImageIcon IconVoice => UcPromptEditor.IconVoice;
    private bool _isVoiceRecordingActive = false;
    private bool _isVoicePendingInTerminal = false;
    private int _isVoiceSubmitting = 0;
    private DateTime _voiceStartTime = DateTime.MinValue;
    private DateTime _voiceStopTime = DateTime.MinValue;
    private int _lastVoiceCalculatedWaitMs = 0;
    private double _peakHoldHeight = 0;
    private DispatcherTimer? _peakDecayTimer;
    private static readonly SolidColorBrush TokenGreenBadgeBgBrush = new(Windows.UI.Color.FromArgb(30, 16, 185, 129));
    private static readonly SolidColorBrush TokenAmberBadgeBgBrush = new(Windows.UI.Color.FromArgb(30, 245, 158, 11));
    private static readonly SolidColorBrush TokenRedBadgeBgBrush = new(Windows.UI.Color.FromArgb(30, 239, 68, 68));
    private readonly ConcurrentDictionary<string, (long Length, DateTime LastWriteUtc, long DbLength, DateTime DbLastWriteUtc, int Tokens, bool IsExactServerUsage, int UserTokens, int AgentTokens, int ToolTokens, Services.DatabaseService.NativeContextBreakdown? NativeBreakdown)> _transcriptTokensCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _transcriptRefreshGates = new(StringComparer.OrdinalIgnoreCase);
    private int _cachedStagedAttachmentTokens = 0;

    private ObservableCollection<StagedAttachment> _stagedAttachments = new();

    private bool _isDeepThinkEnabled = false;
    private bool _isDeepThinkSticky = false;
    private bool _isSubagentModeEnabled = false;
    private bool _isReflectionModeEnabled = false;
    private bool _isProjectDocsEnabled = false;
    private bool _isGlobalErrorCheckEnabled = false;
    private bool _isWebResearchEnabled = false;
    private bool _isE2ETestModeEnabled = false;
    private bool _isDeadCodeCheckModeEnabled = false;
    private bool _isIrrwegCleanupModeEnabled = false;
    private bool _isSimplifyModeEnabled = false;
    private bool _isZeroBugModeEnabled = false;
    private bool _isDauTestModeEnabled = false;
    private bool _isCustomPromptModeEnabled = false;
    private bool _isProjectCleanupModeEnabled = false;
    private bool _isPromptDispatching = false;
    private string? _pendingAuditOneShotSlug = null;
    private string _lastDispatchedPromptDraft = string.Empty;
    private readonly List<string> _dispatchedPromptHistory = new();
    private int _promptHistoryCursor = -1;
    private string _promptHistoryLiveStash = string.Empty;
    private bool _isRecallingPromptHistory = false;

    private string _longPressTarget = "deep-think";
    private DateTime _sendBtnPointerDownTime = DateTime.MinValue;
    private DateTime _lastPromptSendTime = DateTime.MinValue;
    private static long _lastSideQuestionCompletedTicks = 0;
    internal static DateTime LastSideQuestionCompletedUtc
    {
        get => new DateTime(Interlocked.Read(ref _lastSideQuestionCompletedTicks), DateTimeKind.Utc);
        set => Interlocked.Exchange(ref _lastSideQuestionCompletedTicks, value.Ticks);
    }
    private DispatcherTimer? _deepThinkBtnLongPressTimer;
    private bool _isDeepThinkBtnLongPressHandled = false;
    /// <summary>
    /// Bereitet Text für die sichere Übergabe an ConPTY via Bracketed Paste Mode vor.
    /// Filtert ESC-Sequenzen zur Ausbruchsverhinderung, normalisiert Zeilenumbrüche
    /// und ersetzt typografische Unicode-Sonderzeichen (Gedankenstriche, Bullets,
    /// typografische Anführungszeichen/Apostrophe), die im ConPTY-Input-Puffer
    /// ansonsten lautlos verschluckt oder verfälscht werden.
    /// </summary>
    /// <summary>
    /// Bricht überlange Zeilen (> maxLineLength, Standard 60 Spalten) an Wortgrenzen (Leerzeichen)
    /// sauber um, damit ConPTY-Terminals und die CLI-TUI nicht in den Treppen-Effekt
    /// (Double-Wrap Clash) geraten.
    /// Einzelne lange Tokens (z. B. ununterbrochene URLs oder Pfade) bleiben unzerteilt.
    /// </summary>
    public static string WrapLongLinesForTerminal(string text, int maxLineLength = 60)
    {
        if (string.IsNullOrEmpty(text) || maxLineLength <= 20) return text;

        var rawLines = text.Replace("\r\n", "\n").Split('\n');
        var result = new StringBuilder(text.Length + 64);

        for (int i = 0; i < rawLines.Length; i++)
        {
            if (i > 0) result.Append('\n');
            string line = rawLines[i];

            if (line.Length <= maxLineLength)
            {
                result.Append(line);
                continue;
            }

            // Ermittle führende Einrückung der Originalzeile
            int indentLen = 0;
            while (indentLen < line.Length && (line[indentLen] == ' ' || line[indentLen] == '\t'))
            {
                indentLen++;
            }
            string baseIndent = line.Substring(0, indentLen);
            string continuationIndent = baseIndent.Length > 0 ? baseIndent + "  " : "  ";

            var words = line.Substring(indentLen).Split(' ');
            var curLine = new StringBuilder();
            curLine.Append(baseIndent);

            bool isFirstWordInLine = true;
            foreach (var word in words)
            {
                if (string.IsNullOrEmpty(word))
                {
                    if (!isFirstWordInLine) curLine.Append(' ');
                    continue;
                }

                int candidateLen = curLine.Length + (isFirstWordInLine ? 0 : 1) + word.Length;
                if (!isFirstWordInLine && candidateLen > maxLineLength)
                {
                    result.Append(curLine.ToString().TrimEnd()).Append('\n');
                    curLine.Clear();
                    curLine.Append(continuationIndent);
                    isFirstWordInLine = true;
                }

                if (!isFirstWordInLine) curLine.Append(' ');
                curLine.Append(word);
                isFirstWordInLine = false;
            }

            if (curLine.Length > 0)
            {
                result.Append(curLine.ToString().TrimEnd());
            }
        }

        return result.ToString();
    }

    /// <summary>
    /// Bereitet Text für die sichere Übergabe an ConPTY via Bracketed Paste Mode vor.
    /// Filtert ESC-Sequenzen zur Ausbruchsverhinderung, bricht überlange Zeilen sauber um,
    /// normalisiert Zeilenumbrüche strikt auf LF ('\n') und ersetzt typografische Unicode-Sonderzeichen
    /// (Gedankenstriche, Bullets, typografische Anführungszeichen/Apostrophe), die im ConPTY-Input-Puffer
    /// ansonsten lautlos verschluckt oder verfälscht werden.
    ///
    /// WICHTIG (Schreibmaschinen- &amp; Zerstückelungs-Schutz):
    /// 1. In Windows ConPTY ist '\r' der physische Tastendruck 'VK_RETURN' (Enter).
    ///    Stehen innerhalb des Bracketed-Paste-Blocks (\x1b[200~ ... \x1b[201~\r) Carriage Returns ('\r'),
    ///    bricht ConPTY den Paste-Modus sofort vorzeitig ab, sendet die Teilzeile ab und tippt
    ///    alle folgenden Zeichen zeichenweise langsam ein (Schreibmaschinen-Effekt).
    ///    Daher werden alle Zeilenumbrüche im Block strikt zu LF ('\n') normalisiert.
    /// 2. agy.exe schneidet Zeilen über 1.000 Zeichen ab (PromptModel.truncateByLineLength @ 0x1431af240).
    ///    Durch WrapLongLinesForTerminal(safeText, maxLineLength: 75) wird garantiert, dass keine
    ///    Zeile diese Grenze überschreitet und der gesamte Prompt als geschlossener 0ms-Block ankommt.
    /// </summary>
    public static string PrepareConPtyPayload(string text, bool preserveLeadingSpace = false, bool includeTrailingCr = true)
    {
        if (string.IsNullOrWhiteSpace(text)) return "\r";
        string safeText = text.Replace("\x1b", "")
                              .Replace('–', '-')   // En-Dash (U+2013)
                              .Replace('—', '-')   // Em-Dash (U+2014)
                              .Replace('•', '-')   // Bullet (U+2022)
                              .Replace('“', '"')   // Anführungszeichen oben (U+201C)
                              .Replace('”', '"')   // Anführungszeichen oben (U+201D)
                              .Replace('„', '"')   // Anführungszeichen unten (U+201E)
                              .Replace('’', '\'')  // Typografischer Apostroph (U+2019)
                              .Replace('‘', '\''); // Typografischer Apostroph (U+2018)

        // Bricht überlange Zeilen an Wortgrenzen sauber um (< 75 Spalten),
        // damit agy.exe's 1.000-Zeichen-Grenze und ConPTY-Puffer niemals überlaufen
        string wrapped = WrapLongLinesForTerminal(safeText, maxLineLength: 75);

        // Strikt LF (\n) für alle Zeilenumbrüche innerhalb von Bracketed Paste.
        // Verhindert VK_RETURN-Abbrüche und stellt sicher, dass BubbleTea den Text als Block empfängt.
        string normalized = wrapped.Replace("\r\n", "\n")
                                   .Replace("\r", "\n");

        string trimmed = normalized.Trim();
        string suffix = includeTrailingCr ? "\x1b[201~\r" : "\x1b[201~";
        if (preserveLeadingSpace && text.StartsWith(" "))
        {
            return $"\x1b[200~ {trimmed}{suffix}";
        }
        return $"\x1b[200~{trimmed}{suffix}";
    }

    /// <summary>
    /// Liefert das Verzeichnis für temporäre Anhänge (Screenshots, Textpuffer).
    /// Liegt im System-Temp-Ordner (außerhalb von ~/.gemini/antigravity-cli/),
    /// damit Antigravity CLI Tools (read_file / view_file) nicht an der internen
    /// System-Protection-Boundary-Sicherheitsgrenze scheitern.
    /// </summary>
    public static string GetTempAttachmentsDirectory()
    {
        string dir = Path.Combine(Path.GetTempPath(), "agy-cli-dashboard", "temp_attachments");
        if (!Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }
        return dir;
    }

    private async void SendPromptToTerminal(bool isLongPress = false, string? oneShotModelId = null)
    {
        if (_isPromptDispatching) return;
        _isPromptDispatching = true;

        try
        {
            _initialTerminalId = null;
            string rawInput = TxtChatInput?.Text ?? string.Empty;
            string text = rawInput.Trim();
            bool hasInputText = !string.IsNullOrWhiteSpace(text);
            bool hasAttachments = _stagedAttachments.Count > 0;
            bool isVoicePending = _isVoicePendingInTerminal || _isVoiceRecordingActive;
            bool wasVoiceRecording = _isVoiceRecordingActive;

            // WICHTIG: Wartezeit sofort berechnen, BEVOR ResetModeToggles() oder State-Clears aufgerufen werden!
            int voiceWaitMs = 0;
            if (wasVoiceRecording)
            {
                voiceWaitMs = CalculateVoiceTranscriptionWaitMs();
                _lastVoiceCalculatedWaitMs = voiceWaitMs;
                _voiceStopTime = DateTime.Now;
            }
            else if (isVoicePending && _voiceStopTime != DateTime.MinValue && _lastVoiceCalculatedWaitMs > 0)
            {
                // Benutzer hat vorab manuell per F5/Button gestoppt: Nur noch die eventuelle Restzeit abwarten
                double elapsedMs = (DateTime.Now - _voiceStopTime).TotalMilliseconds;
                int remainingMs = (int)(_lastVoiceCalculatedWaitMs - elapsedMs);
                voiceWaitMs = remainingMs > 0 ? remainingMs : 0;
                TelemetryLogger.Log($"[Voice] Prior manual stop detected. Remaining wait: {voiceWaitMs}ms (elapsed: {elapsedMs:F0}ms of {_lastVoiceCalculatedWaitMs}ms).");
            }

            if (_isVoiceRecordingActive)
            {
                _isVoiceRecordingActive = false;
                UpdateVoiceButtonState(false, isFinalizing: true);
            }
            else if (isVoicePending)
            {
                UpdateVoiceButtonState(false, isFinalizing: true);
            }
            _isVoicePendingInTerminal = false;

            var activeSession = _terminalSessions.FirstOrDefault(t => t.Id == _activeTerminalId);

            // Sicherheitsnetze für leere Eingaben ohne Anhänge / Voice:
            if (!hasInputText && !hasAttachments && !isVoicePending)
            {
                // Schutz: Reines Whitespace/Leerzeilen (z. B. versehentliches Shift+Enter oder Spaces)
                // Wenn Zeichen im Textfeld stehen (rawInput.Length > 0), war der Benutzer am Formatieren/Tippen.
                // Keinesfalls ein versehentliches '[go]' absenden, sondern Eingabe unberührt lassen!
                if (rawInput.Length > 0)
                {
                    TelemetryLogger.Log("[SendPromptToTerminal] Ignored enter on whitespace-only input (prevents accidental [go] on Shift+Enter).");
                    return;
                }

                // Schutz: Doppel-Enter Debounce (500 ms Cooldown)
                // Verhindert doppeltes Feuern bei schnellem Tastenprellen oder Doppelklick.
                if ((DateTime.Now - _lastPromptSendTime).TotalMilliseconds < 500)
                {
                    TelemetryLogger.Log("[SendPromptToTerminal] Ignored rapid double-Enter for empty [go] (500ms debounce).");
                    return;
                }
            }

            bool isFirstDispatch = activeSession != null && !activeSession.HasPromptBeenDispatched;
            bool wasSessionBusyBeforeSend = !isFirstDispatch &&
                IsSessionBusyForUserPrompt(activeSession, activeSession?.Control ?? ActiveTerminal);
            _lastPromptSendTime = DateTime.Now;

            string rawPromptForRestore = rawInput;
            var stagedAttachmentsBackup = _stagedAttachments.ToList();
            string? convIdBeforeSend = activeSession?.ConversationId;
            (int baseMaxIdx, int baseUserStepIdx) = !string.IsNullOrEmpty(convIdBeforeSend)
                ? Services.DatabaseService.GetLatestConversationStepIndices(convIdBeforeSend)
                : (-1, -1);

            if (hasInputText)
            {
                RecordPromptDraftInHistory(rawInput);
            }

            if (activeSession != null)
            {
                activeSession.IsUsed = true;
                activeSession.HasPendingTurn = true;
                activeSession.LastPromptDispatchedUtc = DateTime.UtcNow;
                if (baseMaxIdx >= 0)
                {
                    activeSession.LastSeenCompletedStepIdx = Math.Max(activeSession.LastSeenCompletedStepIdx, baseMaxIdx);
                    activeSession.DispatchedAtStepIdx = activeSession.LastSeenCompletedStepIdx;
                }
                else if (string.IsNullOrEmpty(activeSession.ConversationId))
                {
                    activeSession.DispatchedAtStepIdx = 0;
                }
                if ((activeSession.Title == "Neuer Chat" || string.IsNullOrWhiteSpace(activeSession.Title)) && hasInputText && !text.Equals("go", StringComparison.OrdinalIgnoreCase))
                {
                    string promptTitle = Services.DatabaseService.CleanUserInputToTitle(text);
                    if (!string.IsNullOrWhiteSpace(promptTitle))
                    {
                        activeSession.Title = promptTitle;
                        RenderWorkspaceTabs();
                    }
                }
            }

        // Long-Press Target (per Rechtsklick markierter Hotbutton) greift nur, wenn Text im Eingabefeld steht.
        // Ohne Text wird bei lange Enter kein Hotbutton abgefeuert, sondern direkt '/plan /goal'.
        bool deepThinkActive = _isDeepThinkEnabled || (isLongPress && hasInputText && _longPressTarget == "deep-think");
        bool subagentActive = _isSubagentModeEnabled || (isLongPress && hasInputText && _longPressTarget == "subagent");
        bool reflectionActive = _isReflectionModeEnabled || (isLongPress && hasInputText && _longPressTarget == "reflection");
        bool projectDocsActive = _isProjectDocsEnabled || (isLongPress && hasInputText && _longPressTarget == "docs");
        bool globalErrorCheckActive = _isGlobalErrorCheckEnabled || (isLongPress && hasInputText && _longPressTarget == "global-error-check");
        bool webResearchActive = _isWebResearchEnabled || (isLongPress && hasInputText && _longPressTarget == "web-research");
        bool e2eTestActive = _isE2ETestModeEnabled || (isLongPress && hasInputText && _longPressTarget == "e2e-test");
        bool deadCodeCheckActive = _isDeadCodeCheckModeEnabled || (isLongPress && hasInputText && _longPressTarget == "dead-code-check");
        bool irrwegCleanupActive = _isIrrwegCleanupModeEnabled || (isLongPress && hasInputText && _longPressTarget == "irrweg-cleanup");
        bool simplifyActive = _isSimplifyModeEnabled || (isLongPress && hasInputText && _longPressTarget == "simplify");
        bool zeroBugActive = _isZeroBugModeEnabled || (isLongPress && hasInputText && _longPressTarget == "zero-bug");
        bool dauTestActive = _isDauTestModeEnabled || (isLongPress && hasInputText && _longPressTarget == "dau-test");
        bool customPromptActive = _isCustomPromptModeEnabled || (isLongPress && hasInputText && _longPressTarget == "custom-prompt");
        bool projectCleanupActive = _isProjectCleanupModeEnabled || (isLongPress && hasInputText && _longPressTarget == "project-cleanup");

        bool isSubagentWebCombined = subagentActive && webResearchActive;

        // Leeres Eingabefeld:
        // 1. Aus Voice-Modus kommend: KEIN '[go]' injizieren!
        // 2. Bei aktiven Dateianhängen (_stagedAttachments): KEIN '[go]' injizieren,
        if (string.IsNullOrWhiteSpace(text))
        {
            if (isVoicePending || hasAttachments)
            {
                text = isLongPress ? "/plan" : string.Empty;
            }
            else
            {
                text = isLongPress ? "/plan /goal" : "[go]";
            }
        }

        // Append Action-States (1:1 agy-desktop-app Logic)
        var sb = new StringBuilder(text);

        if (deepThinkActive)
        {
            sb.Append(" ").Append(DeepThinkPromptText);
        }

        if (isSubagentWebCombined)
        {
            sb.Append(" [Führe vorab eine intensive Internet-Recherche zu dieser Aufgabe durch. Nutze maximal viele Subagents für diese Aufgabe. Antigravity übernimmt zwingend die Endabnahme der Arbeit aller Subagents und behält das Vetorecht, falls ein Subagenten-Schwarm für diese Aufgabe gefährlich ist.]");
        }
        else
        {
            if (subagentActive)
            {
                sb.Append(" [Nutze maximal viele Subagents für diese Aufgabe. Antigravity übernimmt zwingend die Endabnahme der Arbeit aller Subagents und behält das Vetorecht, falls ein Subagenten-Schwarm für diese Aufgabe gefährlich ist.]");
            }

            if (webResearchActive)
            {
                sb.Append(" [Recherchiere zu diesem Thema im Internet, nutze seriöse Quellen.]");
            }
        }

        bool autoReflexionEnabled = activeSession?.IsAutoReflexionEnabled ?? (UcPromptEditor?.TglAutoReflexion?.IsChecked == true);
        if (activeSession != null && !string.IsNullOrEmpty(activeSession.ConversationId))
        {
            SaveChatAutoReflexion(activeSession.ConversationId, autoReflexionEnabled);
        }

        if (reflectionActive)
        {
            sb.Append(sb.Length > 0 ? "\n\n" : "").Append(ReflectionPromptText);
        }

        if (projectDocsActive)
        {
            sb.Append(sb.Length > 0 ? "\n\n" : "").Append("[Nutze für diese Aufgabe dein Projektwissen aus dem docs-Ordner dieses Projekts.]");
        }

        if (globalErrorCheckActive)
        {
            sb.Append(sb.Length > 0 ? "\n\n" : "").Append("[Überprüfe, ob der Fehler auch noch woanders im Projekt auftritt.]");
        }

        if (e2eTestActive)
        {
            sb.Append(sb.Length > 0 ? "\n\n" : "").Append(E2ETestPromptText);
        }

        if (deadCodeCheckActive)
        {
            RecordProjectMaintenanceTimestamp(GetCurrentTargetProjectForMaintenance(), "dead_code_check");
            sb.Append(sb.Length > 0 ? "\n\n" : "").Append(DeadCodeCheckPromptText);
        }

        if (irrwegCleanupActive)
        {
            sb.Append(sb.Length > 0 ? "\n\n" : "").Append(IrrwegCleanupPromptText);
        }

        if (simplifyActive)
        {
            RecordProjectMaintenanceTimestamp(GetCurrentTargetProjectForMaintenance(), "simplify_audit");
            sb.Append(sb.Length > 0 ? "\n\n" : "").Append(SimplifyPromptText);
        }

        if (zeroBugActive)
        {
            RecordProjectMaintenanceTimestamp(GetCurrentTargetProjectForMaintenance(), "zero_bug_audit");
            sb.Append(sb.Length > 0 ? "\n\n" : "").Append(ZeroBugPromptText);
        }

        if (dauTestActive)
        {
            RecordProjectMaintenanceTimestamp(GetCurrentTargetProjectForMaintenance(), "dau_test");
            sb.Append(sb.Length > 0 ? "\n\n" : "").Append(DauTestPromptText);
        }

        if (customPromptActive)
        {
            string cPrompt = GetCustomPromptForCurrentProject();
            if (!string.IsNullOrWhiteSpace(cPrompt))
            {
                if (!cPrompt.StartsWith("[") || !cPrompt.EndsWith("]")) cPrompt = $"[{cPrompt.Trim('[', ']')}]";
                sb.Append(sb.Length > 0 ? "\n\n" : "").Append(cPrompt);
            }
        }

        if (projectCleanupActive)
        {
            RecordMaintenanceTimestamp("project_cleanup");
            sb.Append(sb.Length > 0 ? "\n\n" : "").Append("[").Append(ProjectCleanupPromptText.Trim()).Append("]");
        }

        if (_stagedAttachments.Count == 1)
        {
            sb.Append(sb.Length > 0 ? "\n\n" : "").Append("[Der Benutzer bezieht sich auf die angehängte Datei: \"").Append(_stagedAttachments[0].FilePath).Append("\"]");
        }
        else if (_stagedAttachments.Count > 1)
        {
            sb.Append(sb.Length > 0 ? "\n\n" : "").Append("[Der Benutzer bezieht sich auf folgende Dateien:\n");
            for (int i = 0; i < _stagedAttachments.Count; i++)
            {
                if (i > 0) sb.Append(",\n");
                sb.Append("  \"").Append(_stagedAttachments[i].FilePath).Append('"');
            }
            sb.Append(']');
        }

        text = sb.ToString().Trim();

        // Automatische One-Shot-Modellauswahl für Tiefen-Audits und Spezial-Analysen (immer Gemini-Modelle):
        if (string.IsNullOrWhiteSpace(oneShotModelId))
        {
            if (simplifyActive || zeroBugActive ||
                (!string.IsNullOrEmpty(text) && (
                    text.Contains("[Architektur- & Refactoring-Bedarfsanalyse]", StringComparison.OrdinalIgnoreCase) ||
                    text.Contains("[Overengineering, KISS-Audit & Regressions-Check]", StringComparison.OrdinalIgnoreCase) ||
                    text.Contains("[Zero-Bug-Audit & Reliability-Exterminator]", StringComparison.OrdinalIgnoreCase))))
            {
                oneShotModelId = "gemini-4-argon-high";
            }
            else if (dauTestActive ||
                (!string.IsNullOrEmpty(text) && text.Contains("[DAU- & Robustheits-Audit: Real-User & Chaos-Testing]", StringComparison.OrdinalIgnoreCase)))
            {
                oneShotModelId = "gemini-3.8-flash-high";
            }
            else if (!string.IsNullOrWhiteSpace(_pendingAuditOneShotSlug))
            {
                oneShotModelId = _pendingAuditOneShotSlug;
            }
        }

        var targetControl = activeSession?.Control ?? ActiveTerminal;
        bool isFreshSessionBooting = isFirstDispatch && activeSession != null && (DateTime.UtcNow - activeSession.CreatedAt).TotalMilliseconds < 3500;
        if (targetControl == null || (targetControl.ConPTYTerm == null && !isFreshSessionBooting))
        {
            UpdateVoiceButtonState(false);
            ShowNotice("Kein aktives Terminal", "Bitte öffne zuerst einen Terminal-Tab.", InfoBarSeverity.Warning);
            return;
        }

        // Dynamischer Readiness-Puffer für frische Tabs:
        // Verhindert den Schreibmaschinen-Effekt und Reflow-Abrisse, falls ConPTY den
        // Bracketed-Paste-Modus (\x1b[?2004h) beim CLI-Start noch nicht vollständig scharf geschaltet hat.
        if (isFirstDispatch && activeSession != null)
        {
            double ageMs = (DateTime.UtcNow - activeSession.CreatedAt).TotalMilliseconds;
            if (ageMs < 3500)
            {
                int maxWaitMs = (int)Math.Max(100, 3500 - ageMs);
                int waitedMs = 0;
                TelemetryLogger.Log($"[SendPromptToTerminal] Fresh terminal session detected (age: {ageMs:N0}ms). Buffering prompt for PTY readiness (max wait: {maxWaitMs}ms)...");

                while (waitedMs < maxWaitMs)
                {
                    // Tab-Lifecycle Guard: Tab wurde während des Wartens geschlossen/gelöscht
                    if (!_terminalSessions.Contains(activeSession))
                    {
                        TelemetryLogger.Log("[SendPromptToTerminal] Active session was closed during boot buffer wait. Aborting dispatch (input preserved).");
                        return;
                    }

                    if (targetControl.ConPTYTerm != null)
                    {
                        string? outText = Helpers.TerminalBufferManager.GetOutputLogText(targetControl.ConPTYTerm);
                        if (!string.IsNullOrEmpty(outText))
                        {
                            // Präzise TUI-Marker (ohne ungenauen "agy"-Submatch, der auf Pfade oder Startbefehl matchen würde)
                            if ((outText.Contains("Antigravity", StringComparison.OrdinalIgnoreCase) ||
                                 outText.Contains("Tips:", StringComparison.OrdinalIgnoreCase) ||
                                 outText.Contains("? for shortcuts", StringComparison.OrdinalIgnoreCase) ||
                                 outText.Contains("model:", StringComparison.OrdinalIgnoreCase)) &&
                                (DateTime.UtcNow - activeSession.CreatedAt).TotalMilliseconds >= 1200)
                            {
                                TelemetryLogger.Log($"[SendPromptToTerminal] CLI boot ready early after {waitedMs}ms (total age: {(DateTime.UtcNow - activeSession.CreatedAt).TotalMilliseconds:N0}ms).");
                                break;
                            }
                        }
                    }

                    await Task.Delay(100);
                    waitedMs += 100;
                }
            }
        }

        // Tab-Lifecycle Guard vor dem UI-Clearing und PTY-Schreiben (kein Textverlust bei Abbruch!)
        if (activeSession != null && !_terminalSessions.Contains(activeSession))
        {
            TelemetryLogger.Log("[SendPromptToTerminal] Session was closed before PTY write. Aborting dispatch (input preserved).");
            return;
        }

        if (targetControl.ConPTYTerm == null)
        {
            ShowNotice("Terminal noch nicht bereit", "Das Terminal ist noch nicht initialisiert. Deine Eingabe bleibt im Textfeld erhalten.", InfoBarSeverity.Warning);
            return;
        }

        // UI erst bereinigen, nachdem Ziel-Terminal und Readiness verifiziert wurden
        ClearChatInputAndStagingUi(isVoicePending);

        if (activeSession != null)
        {
            activeSession.HasPromptBeenDispatched = true;
            activeSession.HasPendingTurn = true;
            activeSession.LastPromptDispatchedUtc = DateTime.UtcNow;
        }

        if (string.IsNullOrEmpty(text))
        {
            if (isVoicePending)
            {
                await WaitForVoiceTranscriptionToFinishAsync(targetControl.ConPTYTerm, wasVoiceRecording, voiceWaitMs);

                // Tab-Lifecycle Guard nach dem Voice-Wait
                if ((activeSession != null && !_terminalSessions.Contains(activeSession)) || targetControl.ConPTYTerm == null)
                {
                    return;
                }

                // Im Voice-Modus ohne zusätzlichen getippten Text: Reines Enter (\r) an ConPTY senden,
                // sobald AudioModel State 0 erreicht hat und writeDictation den Text in EditArea geschrieben hat!
                targetControl.ConPTYTerm.WriteToTerm("\r");
                TelemetryLogger.Log("[Voice] Dispatched \\r to ConPTY for voice submission (from SendPromptToTerminal).");

                // Kurzer Sicherheits-Impuls: Falls BubbleTea noch im Idle-Prompt verharrt (z. B. langes Diktat)
                await Task.Delay(100);
                if ((activeSession == null || _terminalSessions.Contains(activeSession)) && targetControl.ConPTYTerm != null)
                {
                    int postPhase = Helpers.TerminalBufferManager.GetTerminalVoiceBannerPhase(targetControl.ConPTYTerm);
                    if (postPhase == 0 && Helpers.TerminalBufferManager.IsTerminalAtIdlePrompt(targetControl.ConPTYTerm))
                    {
                        targetControl.ConPTYTerm.WriteToTerm("\r");
                        TelemetryLogger.Log("[Voice] Dispatched follow-up \\r to guarantee prompt submission.");
                    }
                }
            }
        }
        else
        {
            if (isVoicePending)
            {
                await WaitForVoiceTranscriptionToFinishAsync(targetControl.ConPTYTerm, wasVoiceRecording, voiceWaitMs);

                // Tab-Lifecycle Guard nach dem Voice-Wait
                if ((activeSession != null && !_terminalSessions.Contains(activeSession)) || targetControl.ConPTYTerm == null)
                {
                    RestoreDraftAndAttachmentsIfEmpty(hasInputText ? rawInput : null, stagedAttachmentsBackup);
                    return;
                }
            }
            else
            {
                await ApplyOneShotOrRevertModelOnPtyAsync(activeSession, targetControl, oneShotModelId, wasSessionBusyBeforeSend);
                if ((activeSession != null && !_terminalSessions.Contains(activeSession)) || targetControl.ConPTYTerm == null)
                {
                    RestoreDraftAndAttachmentsIfEmpty(hasInputText ? rawInput : null, stagedAttachmentsBackup);
                    return;
                }
            }

            // Bracketed Paste Mode mit Vorbereitung, Bereinigung typografischer Sonderzeichen & Submit-Garantie
            await DispatchBracketedPasteWithSubmitGuaranteeAsync(activeSession, targetControl, text, isVoicePending);

            if (activeSession != null && !string.IsNullOrWhiteSpace(text))
            {
                _ = TrackPromptDeliveryAndDiagnosticSnapshotAsync(
                    activeSession,
                    targetControl,
                    rawPromptForRestore,
                    text,
                    stagedAttachmentsBackup,
                    baseMaxIdx,
                    baseUserStepIdx,
                    wasSessionBusyBeforeSend);
            }
        }
        _lastPromptSendTime = DateTime.Now;

        string? targetSessionId = activeSession?.Id ?? _activeTerminalId;
        if (!string.IsNullOrEmpty(targetSessionId))
        {
            var targetSession = _terminalSessions.FirstOrDefault(t => t.Id == targetSessionId);
            if (targetSession != null)
            {
                MarkTerminalPromptDispatched(targetSession);
            }
            else
            {
                SetTerminalWorkingState(targetSessionId, true);
            }
        }

        // Fokus nur zurückgeben, wenn der Benutzer noch auf demselben Tab ist
        if (activeSession == null || _activeTerminalId == activeSession.Id)
        {
            TxtChatInput?.Focus(FocusState.Programmatic);
        }

        // Trigger AGY CLI to update chat titles in SQLite
        TriggerPromptResumeSync();
    }
    catch (Exception ex)
    {
        System.Diagnostics.Debug.WriteLine($"Error in SendPromptToTerminal: {ex.Message}");
        TelemetryLogger.Log($"[SendPromptToTerminal Global ERROR] {ex.Message}");
        if (!string.IsNullOrWhiteSpace(TxtChatInput?.Text) == false && !string.IsNullOrWhiteSpace(_lastDispatchedPromptDraft))
        {
            RestoreDraftToChatInputIfEmpty(_lastDispatchedPromptDraft);
        }
    }
    finally
    {
        if (!_isVoiceRecordingActive)
        {
            UpdateVoiceButtonState(false);
        }
        _isPromptDispatching = false;
    }
}

    private static readonly string ReflectionPromptText =
        "[Reflektiere deine letzte Arbeit objektiv und selbstkritisch zwingend über einen neutralen Lese-Subagenten (invoke_subagent, TypeName: 'research', Model: 'flash' / Gemini 3.8 Flash Medium, strikte Beleg-Pflicht Datei:Zeile für Plan vs. git diff ohne eigene Vorab-Selbsteinschätzung) auf eventuelle Fehler oder Auslassungen und korrigiere gefundene Probleme sofort (go).]";

    private void SendDirectReflection()
    {
        PrepareAndDispatchDirectCommand(ReflectionPromptText, null, "Reflexion");
    }

    private static readonly string DeepThinkPromptText =
        "[Führe einen Deep Think durch: Behandle Annahmen im Prompt zunächst als offene Hypothese, suche im Denkschritt zuerst aktiv nach Gegenbeweisen, Risiken und eigenen Denkfehlern, und urteile erst danach rein faktenbasiert.]";

    private static readonly string E2ETestPromptText =
        "[E2E-End-to-End-Test]\n" +
        "Führe einen ganzheitlichen E2E-Test für das aktuelle Projekt durch:\n" +
        "- Web-Projekt / Frontend: Nutze zwingend den integrierten Dashboard KI-Co-Browser\n" +
        "  (automatisch im Split-Screen öffnen und über Co-Browser MCP-Tools testen).\n" +
        "  Prüfe dabei aktiv auch cobrowser_console und cobrowser_network auf versteckte JS-/API-Fehler.\n" +
        "- Desktop-App / Backend-API: Führe den E2E-Test über PowerShell oder das projektspezifische\n" +
        "  Test-Tool aus (beachte beim AGY CLI Dashboard zwingend die Dogfooding-Regel: nur Debug-Build\n" +
        "  'dotnet build -c Debug' ausführen und niemals die laufende Dashboard-Instanz beenden).\n" +
        "- Fasse das Testergebnis übersichtlich als vertikale Liste (keine Markdown-Tabellen) zusammen.";

    private static readonly string DeadCodeCheckPromptText =
        "[Dead Code & UI-Dataflow Bereinigung]\n" +
        "Führe eine mehrstufige Bereinigung für das gesamte Projekt durch (Phase 1 strikt Read-Only):\n\n" +
        "1. Deterministischer Tool-Scan:\n" +
        "   - Starte passende Tools (knip, tsc, linter, roslyn) für ungenutzte Dateien,\n" +
        "     tote Exports und unbenutzte Dependencies (bei Bedarf Installation erfragen).\n" +
        "2. Semantische Top-Down Zombie-Analyse:\n" +
        "   - Prüfe Einstiegspunkte auf formal verknüpften, aber faktisch toten Code\n" +
        "     (Routen/Views ohne UI-Links, veraltete Feature-Flags, ungenutzte Handler).\n" +
        "3. UI- & Reverse-Dataflow-Tracking (Tote Senken):\n" +
        "   - Prüfe Daten-Pipelines von der Bildschirmoberfläche rückwärts:\n" +
        "     Werden berechnete Werte jemals gerendert oder landen sie in 'Write-Only Sinks'?\n" +
        "   - Werden schwere I/O-Scans für Ergebnisse ausgeführt, die gar nicht ankommen?\n" +
        "4. Historische Feature-Archäologie & 3-Ebenen-Regressions-Check:\n" +
        "   - Scanne docs/protocol.md und die jüngste Git-Historie (git log --oneline -n 50)\n" +
        "     gezielt nach abgelösten, migrierten oder refaktorierten Features.\n" +
        "   - Test-Schatten-Prüfung: Prüfe jede Fundstelle gegen die Test-Suiten (tests/, scripts/test_*).\n" +
        "     Wird der Code noch in Tests importiert/assertet, ist er NICHT [Sicher], sondern [Zombie: Test-Kopplung]!\n" +
        "   - ABI- & Speicher-Tabu: Prüfe, ob Felder zu IPC-, Shared-Memory- oder Binär-Structs gehören.\n" +
        "     Niemals löschen, da dies Byte-Offsets verschiebt und Speicher-Abstürze verursacht!\n" +
        "   - Roadmap-Check: Gleiche Fundstellen mit TODO.md ab, um ruhenden Schläfer-Code für geplante\n" +
        "     Features von echtem Müll zu unterscheiden.\n" +
        "   - Gleiche Fundstellen defensiv mit docs/knowledge.md ab (Schutz-Locks/Workarounds).\n" +
        "5. Strukturierter Plan (ohne Markdown-Tabellen):\n" +
        "   - Präsentiere das Ergebnis vertikal strukturiert:\n" +
        "     * [Sicher] 0 Runtime-Aufrufe, 0 Test-Referenzen, 0 ABI-Relevanz, 0 Roadmap-Konflikte (sofort löschbar)\n" +
        "     * [Zombie: Test-Kopplung] Zur Laufzeit tot, erfordert aber synchrone Test-Bereinigung\n" +
        "     * [Vorsicht: ABI / Schläfer] Speicher-Offsets (nur als reserved markierbar) oder offene TODOs\n" +
        "   - Warte vor jeder Löschung oder Codeänderung zwingend auf meine Freigabe ('go').";

    private static readonly string IrrwegCleanupPromptText =
        "[Irrweg-Cleanup & Post-Fix-Bereinigung]\n" +
        "Da die eigentliche Ursache des Problems nun ermittelt ist:\n" +
        "- Gibt es noch obsolete temporäre Fixes oder ungenutzte Workarounds?\n" +
        "- Gibt es aufgeblähte Codeteile, die durch vorherige Lösungsversuche\n" +
        "  entstanden sind und jetzt sauber aufgeräumt werden können?";

    private void PreselectOneShotModelInTerminal(string? oneShotModelId)
    {
        if (string.IsNullOrWhiteSpace(oneShotModelId)) return;

        var activeSession = _terminalSessions.FirstOrDefault(t => t.Id == _activeTerminalId);
        if (activeSession?.AgentType == "clawcode") return;

        string rawCurrent = !string.IsNullOrWhiteSpace(_currentModelId) ? _currentModelId : LoadAgyModelFromSettings();
        string currentCliSlug = string.IsNullOrWhiteSpace(rawCurrent)
            ? "gemini-3.8-flash-high"
            : MapOpenRouterToAgyCliModelId(rawCurrent, rawCurrent);
        string targetSlug = MapOpenRouterToAgyCliModelId(oneShotModelId, oneShotModelId);

        if (activeSession != null)
        {
            if (string.IsNullOrWhiteSpace(activeSession.PendingRevertModelId) &&
                !string.Equals(currentCliSlug, targetSlug, StringComparison.OrdinalIgnoreCase))
            {
                activeSession.PendingRevertModelId = currentCliSlug;
            }
            activeSession.PreselectedOneShotModelId = targetSlug;
        }

        CurrentModelId = targetSlug;

        try
        {
            var pty = (activeSession?.Control ?? ActiveTerminal)?.ConPTYTerm;
            if (pty != null)
            {
                pty.WriteToTerm($"/model {targetSlug}\r");
                TelemetryLogger.Log($"[PreselectOneShotModel] Pre-switched model via standalone command: /model {targetSlug}");
            }
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[PreselectOneShotModel] Error: {ex.Message}");
        }
    }

    private void ClearChatInputAndStagingUi(bool isVoicePending)
    {
        if (TxtChatInput != null)
        {
            _isRecallingPromptHistory = true;
            try
            {
                TxtChatInput.Text = string.Empty;
            }
            finally
            {
                _isRecallingPromptHistory = false;
            }
        }
        _promptHistoryCursor = -1;
        _promptHistoryLiveStash = string.Empty;
        UpdateTokenPeakMeter(true);
        _stagedAttachments.Clear();
        _cachedStagedAttachmentTokens = 0;
        AttachmentStagingControl.Visibility = Visibility.Collapsed;
        if (_lastFilesProjectPath != null)
        {
            UpdateFilesTab(_lastFilesIsGlobal, _lastFilesProjectPath, _lastFilesProjectName ?? "");
        }
        ResetModeToggles();
        if (isVoicePending)
        {
            UpdateVoiceButtonState(false, isFinalizing: true);
        }
    }

    private void RecordPromptDraftInHistory(string rawInput)
    {
        string trimmed = rawInput.Trim();
        if (string.IsNullOrWhiteSpace(trimmed)) return;

        _lastDispatchedPromptDraft = rawInput;
        if (_dispatchedPromptHistory.Count == 0 ||
            !string.Equals(_dispatchedPromptHistory[^1], rawInput, StringComparison.Ordinal))
        {
            _dispatchedPromptHistory.Add(rawInput);
            if (_dispatchedPromptHistory.Count > 25)
            {
                _dispatchedPromptHistory.RemoveAt(0);
            }
        }
        _promptHistoryCursor = -1;
        _promptHistoryLiveStash = string.Empty;
    }

    private void RestoreDraftToChatInputIfEmpty(string? draftText)
    {
        if (string.IsNullOrWhiteSpace(draftText) || TxtChatInput == null) return;
        if (!string.IsNullOrWhiteSpace(TxtChatInput.Text)) return;

        _isRecallingPromptHistory = true;
        try
        {
            TxtChatInput.Text = draftText;
            TxtChatInput.SelectionStart = draftText.Length;
        }
        finally
        {
            _isRecallingPromptHistory = false;
        }
    }

    private void RestoreDraftAndAttachmentsIfEmpty(string? draftText, List<StagedAttachment>? attachmentsBackup)
    {
        if (!string.IsNullOrWhiteSpace(draftText))
        {
            RestoreDraftToChatInputIfEmpty(draftText);
        }

        if (attachmentsBackup != null && attachmentsBackup.Count > 0 && _stagedAttachments.Count == 0)
        {
            foreach (var att in attachmentsBackup)
            {
                _stagedAttachments.Add(att);
            }
            RefreshStagedAttachmentsUi();
        }
    }

    private bool IsSessionBusyForUserPrompt(TerminalTabSession? session, EasyWindowsTerminalControl.EasyTerminalControl? targetControl)
    {
        if (session == null || !session.HasPromptBeenDispatched) return false;
        var pty = targetControl?.ConPTYTerm ?? session.Control?.ConPTYTerm;
        if (pty == null) return false;

        bool isAtIdle = Helpers.TerminalBufferManager.IsTerminalAtIdlePrompt(pty);

        if (!string.IsNullOrEmpty(session.ConversationId))
        {
            var native = Services.DatabaseService.GetNativeConversationWorkingState(session.ConversationId);
            if (native.Evaluated)
            {
                if (native.IsWorking) return true;
                if (ShouldIgnoreIdleDuringDispatchGrace(session, native.CompletedStepIdx)) return true;
                return false;
            }
        }

        if (session.IsWorking && !isAtIdle) return true;
        if (session.HasPendingTurn && (DateTime.UtcNow - session.LastPromptDispatchedUtc).TotalMilliseconds < 4000) return true;
        return false;
    }

    internal async Task DispatchBracketedPasteWithSubmitGuaranteeAsync(
        TerminalTabSession? activeSession,
        EasyWindowsTerminalControl.EasyTerminalControl targetControl,
        string text,
        bool isVoicePending)
    {
        if (targetControl.ConPTYTerm == null) return;

        string payloadText = isVoicePending && !text.StartsWith(" ") ? " " + text : text;

        // 1. Reinen Bracketed-Paste-Block (\x1b[200~...\x1b[201~) OHNE angeklebtes \r senden.
        // Wenn \r im selben Pipe-Write direkt hinter \x1b[201~ klebt, verschluckt BubbleTeas
        // Bracketed-Paste-Parser das Enter-Event regelmäßig im selben Read-Chunk.
        targetControl.ConPTYTerm.WriteToTerm(
            PrepareConPtyPayload(payloadText, preserveLeadingSpace: isVoicePending, includeTrailingCr: false));

        // 2. Settle-Pause: BubbleTea auf Windows benötigt bei gefülltem Puffer/großen Konversationen
        // ausreichend Zeit, um tea.PasteMsg vollständig in der Textarea zu verarbeiten.
        // 65ms gewährt ConPTY und BubbleTea genügend Headroom, ohne für den Benutzer spürbar zu sein.
        await Task.Delay(65);
        if ((activeSession != null && !_terminalSessions.Contains(activeSession)) || targetControl.ConPTYTerm == null)
        {
            return;
        }

        // 3. Enter (\r) als eigenes, isoliertes zweites ConPTY-Paket senden (funktioniert sowohl im Idle-Zustand
        // als auch während eines laufenden Turns für '/btw' oder native agy-Warteschlangen-Nachrichten).
        targetControl.ConPTYTerm.WriteToTerm("\r");
        TelemetryLogger.Log($"[SendPromptToTerminal] Dispatched prompt ({payloadText.Length} chars, isVoicePending={isVoicePending}) via 2-step Bracketed Paste + \\r to ConPTY.");

        // 4. Zweistufiger Sicherheits-Impuls (nach 140ms):
        // BubbleTea kann bei umfangreichen vorangegangenen Markdown-Ausgaben den ersten \r-Impuls
        // verschlucken, wenn dieser während eines internen Layout-Reflows eintrifft.
        // Wir senden diesen Submit-Impuls bedingungslos (solange keine Sprachaufnahme läuft),
        // da das Absenden einer getippten Nachricht an ConPTY immer abgeschlossen werden muss und
        // fragile Terminal-Puffer-Heuristiken (IsTerminalAtIdlePrompt) bei langen Turns fehlschlagen.
        if (!isVoicePending)
        {
            await Task.Delay(140);
            if ((activeSession == null || _terminalSessions.Contains(activeSession)) && targetControl.ConPTYTerm != null)
            {
                int postPhase = Helpers.TerminalBufferManager.GetTerminalVoiceBannerPhase(targetControl.ConPTYTerm);
                if (postPhase == 0)
                {
                    targetControl.ConPTYTerm.WriteToTerm("\r");
                    TelemetryLogger.Log("[SendPromptToTerminal] Dispatched follow-up \\r after Bracketed Paste to guarantee prompt submission.");
                }
            }
        }
    }

    private static async Task WaitForModelSwitchIdleOnPtyAsync(object pty)
    {
        await Task.Delay(300);
        int waited = 300;
        while (waited < 1200)
        {
            if (Helpers.TerminalBufferManager.IsTerminalAtIdlePrompt(pty))
            {
                break;
            }
            await Task.Delay(100);
            waited += 100;
        }
    }

    private async Task ApplyOneShotOrRevertModelOnPtyAsync(
        TerminalTabSession? session,
        EasyWindowsTerminalControl.EasyTerminalControl? targetControl,
        string? oneShotModelId,
        bool isSessionCurrentlyBusy = false)
    {
        var pty = targetControl?.ConPTYTerm;
        if (pty == null || session?.AgentType == "clawcode" || isSessionCurrentlyBusy) return;

        string rawCurrent = !string.IsNullOrWhiteSpace(_currentModelId) ? _currentModelId : LoadAgyModelFromSettings();
        string currentCliSlug = string.IsNullOrWhiteSpace(rawCurrent)
            ? "gemini-3.8-flash-high"
            : MapOpenRouterToAgyCliModelId(rawCurrent, rawCurrent);

        if (!string.IsNullOrWhiteSpace(oneShotModelId))
        {
            string targetSlug = MapOpenRouterToAgyCliModelId(oneShotModelId, oneShotModelId);
            if (session != null &&
                string.IsNullOrWhiteSpace(session.PendingRevertModelId) &&
                !string.Equals(currentCliSlug, targetSlug, StringComparison.OrdinalIgnoreCase))
            {
                session.PendingRevertModelId = currentCliSlug;
                TelemetryLogger.Log($"[OneShotModel] Saved revert target '{currentCliSlug}' for session {session.Id}.");
            }

            CurrentModelId = targetSlug;

            bool alreadyPreselected = session != null &&
                string.Equals(session.PreselectedOneShotModelId, targetSlug, StringComparison.OrdinalIgnoreCase);
            if (session != null)
            {
                session.PreselectedOneShotModelId = null;
            }

            if (!alreadyPreselected)
            {
                pty.WriteToTerm($"/model {targetSlug}\r");
                TelemetryLogger.Log($"[OneShotModel] Dispatched standalone model switch before prompt: /model {targetSlug}");
                await WaitForModelSwitchIdleOnPtyAsync(pty);
            }
        }
        else if (session != null)
        {
            session.PreselectedOneShotModelId = null;
            if (!string.IsNullOrWhiteSpace(session.PendingRevertModelId))
            {
                string revertSlug = session.PendingRevertModelId;
                session.PendingRevertModelId = null;
                CurrentModelId = revertSlug;
                pty.WriteToTerm($"/model {revertSlug}\r");
                TelemetryLogger.Log($"[OneShotModel] Reverted session {session.Id} to '{revertSlug}' before regular prompt.");
                await WaitForModelSwitchIdleOnPtyAsync(pty);
            }
        }
    }

    private async Task TrackPromptDeliveryAndDiagnosticSnapshotAsync(
        TerminalTabSession session,
        EasyWindowsTerminalControl.EasyTerminalControl targetControl,
        string rawPrompt,
        string dispatchedPayloadText,
        List<StagedAttachment>? stagedAttachmentsBackup,
        int baseMaxIdx,
        int baseUserStepIdx,
        bool wasSessionBusyBeforeSend,
        bool isDirectCommand = false)
    {
        string displaySource = !string.IsNullOrWhiteSpace(rawPrompt) ? rawPrompt : dispatchedPayloadText;
        string promptSnippet = displaySource.Length <= 50 ? displaySource : displaySource.Substring(0, 50) + "...";
        promptSnippet = promptSnippet.Replace("\r", " ").Replace("\n", " ");
        bool isSlashCommand = displaySource.TrimStart().StartsWith("/");
        bool isSideQuestion = displaySource.TrimStart().StartsWith("/btw", StringComparison.OrdinalIgnoreCase);
        DateTime promptDispatchedUtc = DateTime.UtcNow;

        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            int recoveryStage = 0;
            int latestUserStep = baseUserStepIdx;
            int latestMaxStep = baseMaxIdx;

            while (sw.ElapsedMilliseconds < 6500)
            {
                await Task.Delay(350);

                if (!_terminalSessions.Contains(session))
                {
                    return;
                }

                // Bei Side-Questions (/btw): Prüfen, ob die ephemere Nebenfrage erfolgreich beantwortet wurde
                if (isSideQuestion && LastSideQuestionCompletedUtc >= promptDispatchedUtc.AddMilliseconds(-500))
                {
                    TelemetryLogger.Log($"[PromptDeliveryCheck] OK: Side-question '/btw' for session {session.ConversationId ?? "unbound"} confirmed completed after {sw.ElapsedMilliseconds}ms.");
                    return;
                }

                string? convId = session.ConversationId;
                if (!string.IsNullOrEmpty(convId))
                {
                    (latestMaxStep, latestUserStep) = Services.DatabaseService.GetLatestConversationStepIndices(convId);
                    bool hasNewUserStep = baseUserStepIdx >= 0 ? latestUserStep > baseUserStepIdx : latestUserStep >= 0;
                    if (hasNewUserStep)
                    {
                        string retryNote = recoveryStage > 0 ? $" (after recovery stage {recoveryStage})" : "";
                        TelemetryLogger.Log($"[PromptDeliveryCheck] OK{retryNote}: Prompt '{promptSnippet}' ({displaySource.Length} chars) confirmed as step {latestUserStep} in {convId}.db after {sw.ElapsedMilliseconds}ms.");
                        return;
                    }

                    // Echter SQLite-Engine-Beweis: Hat der agy-Prozess mit der Bearbeitung begonnen?
                    // NIEMALS das UI-Flag session.IsWorking prüfen, da dieses beim Absenden vom UI-Thread lokal gesetzt wird!
                    // WICHTIG: Wenn die Session vor dem Senden bereits busy war (wasSessionBusyBeforeSend == true),
                    // ist nativeWorking.IsWorking bereits true vom VORHERIGEN Prompt! In diesem Fall darf IsWorking
                    // nur dann als OK gewertet werden, wenn tatsächlich ein neuer Schrittindex gestartet wurde
                    // (hasNewMaxStep oder hasNewEngineStep)!
                    // Side-Questions (/btw) laufen zudem in einer separaten Trajectory und dürfen hier nicht über convId als OK markiert werden.
                    var nativeWorking = Services.DatabaseService.GetNativeConversationWorkingState(convId);
                    bool hasNewMaxStep = baseMaxIdx >= 0 ? latestMaxStep > baseMaxIdx : latestMaxStep >= 0;
                    bool hasNewEngineStep = nativeWorking.Evaluated && (baseMaxIdx >= 0 ? nativeWorking.CompletedStepIdx > baseMaxIdx : nativeWorking.CompletedStepIdx >= 0);

                    if (!isSideQuestion && nativeWorking.Evaluated && nativeWorking.IsWorking && (!wasSessionBusyBeforeSend || hasNewMaxStep || hasNewEngineStep))
                    {
                        string retryNote = recoveryStage > 0 ? $" (after recovery stage {recoveryStage})" : "";
                        TelemetryLogger.Log($"[PromptDeliveryCheck] OK{retryNote}: Engine started working in SQLite ({nativeWorking.Details}) for prompt '{promptSnippet}' after {sw.ElapsedMilliseconds}ms.");
                        return;
                    }

                    if (!isSideQuestion && hasNewMaxStep && !wasSessionBusyBeforeSend)
                    {
                        string retryNote = recoveryStage > 0 ? $" (after recovery stage {recoveryStage})" : "";
                        TelemetryLogger.Log($"[PromptDeliveryCheck] OK{retryNote}: New step {latestMaxStep} detected in {convId}.db for prompt '{promptSnippet}' after {sw.ElapsedMilliseconds}ms.");
                        return;
                    }
                }

                bool triggerStage1 = recoveryStage == 0 && sw.ElapsedMilliseconds >= 1050;
                bool triggerStage2 = recoveryStage == 1 && sw.ElapsedMilliseconds >= 2800;
                if ((triggerStage1 || triggerStage2) && targetControl.ConPTYTerm != null)
                {
                    recoveryStage++;
                    bool engineRunning = false;
                    if (!string.IsNullOrEmpty(convId))
                    {
                        var nw = Services.DatabaseService.GetNativeConversationWorkingState(convId);
                        engineRunning = nw.Evaluated && nw.IsWorking;
                    }

                    if (!engineRunning && !wasSessionBusyBeforeSend && !isSideQuestion)
                    {
                        var curPty = targetControl.ConPTYTerm;
                        bool isPromptEmpty = Helpers.TerminalBufferManager.IsTerminalIdlePromptEmpty(curPty);
                        bool isAtIdle = Helpers.TerminalBufferManager.IsTerminalAtIdlePrompt(curPty);

                        if (isPromptEmpty && !string.IsNullOrWhiteSpace(dispatchedPayloadText))
                        {
                            session.LastPromptDispatchedUtc = DateTime.UtcNow;
                            TelemetryLogger.Log($"[PromptDeliveryCheck] Recovery Stage {recoveryStage} ({sw.ElapsedMilliseconds}ms): '>' prompt is empty; re-dispatching full Bracketed Paste ({dispatchedPayloadText.Length} chars) for '{promptSnippet}'.");
                            await DispatchBracketedPasteWithSubmitGuaranteeAsync(session, targetControl, dispatchedPayloadText, isVoicePending: false);
                        }
                        else if (isAtIdle && !isPromptEmpty)
                        {
                            curPty.WriteToTerm("\r");
                            TelemetryLogger.Log($"[PromptDeliveryCheck] Recovery Stage {recoveryStage} ({sw.ElapsedMilliseconds}ms): Dispatched recovery \r impulse (atIdle={isAtIdle}, promptEmpty={isPromptEmpty}) for '{promptSnippet}'.");
                        }
                    }
                }
            }

            var pty = targetControl.ConPTYTerm;
            bool terminalAtIdle = pty != null && Helpers.TerminalBufferManager.IsTerminalAtIdlePrompt(pty);

            // Wenn das Terminal NICHT am Idle-Prompt wartet (also aktiv arbeitet, streamt oder rendert),
            // hat die CLI den Prompt definitiv übernommen und verarbeitet ihn! Keinesfalls abbrechen oder wiederherstellen.
            if (!terminalAtIdle && !isSideQuestion)
            {
                string runConvId = string.IsNullOrEmpty(session.ConversationId) ? "unbound" : session.ConversationId;
                TelemetryLogger.Log($"[PromptDeliveryCheck] OK: Terminal is actively processing prompt '{promptSnippet}' ({displaySource.Length} chars) in session {runConvId} (atIdle=False, isWorking={session.IsWorking}).");
                return;
            }

            if (wasSessionBusyBeforeSend && !isSideQuestion)
            {
                string busyConvId = string.IsNullOrEmpty(session.ConversationId) ? "unbound" : session.ConversationId;
                TelemetryLogger.Log($"[PromptDeliveryCheck] QUEUED: Prompt '{promptSnippet}' ({displaySource.Length} chars) dispatched while session {busyConvId}.db was busy; held in native CLI queue.");
                return;
            }

            string cleanSnapshot = pty != null
                ? Helpers.TerminalBufferManager.GetCleanOutputLogTail(pty, 1500)
                : "<no-pty>";

            int voicePhase = pty != null ? Helpers.TerminalBufferManager.GetTerminalVoiceBannerPhase(pty) : 0;
            string convIdReport = string.IsNullOrEmpty(session.ConversationId) ? "unbound" : session.ConversationId;

            TelemetryLogger.Log(
                $"[PromptDeliveryCheck] FAILED: Prompt '{promptSnippet}' ({displaySource.Length} chars, isSlashCommand={isSlashCommand}, isSideQuestion={isSideQuestion}, wasBusy={wasSessionBusyBeforeSend}) not confirmed in {convIdReport}.db within 6.5s "
                + $"(baseUserStep={baseUserStepIdx}, latestUserStep={latestUserStep}, isWorking={session.IsWorking}, atIdle={terminalAtIdle}, voicePhase={voicePhase}).\n"
                + $"--- TERMINAL SNAPSHOT BEGIN ---\n{cleanSnapshot}\n--- TERMINAL SNAPSHOT END ---");

            if ((isSlashCommand && !isSideQuestion) || isDirectCommand)
            {
                return;
            }

            if ((!wasSessionBusyBeforeSend || isSideQuestion) && (!string.IsNullOrWhiteSpace(rawPrompt) || (stagedAttachmentsBackup != null && stagedAttachmentsBackup.Count > 0)))
            {
                DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, () =>
                {
                    if (TxtChatInput != null && string.IsNullOrWhiteSpace(TxtChatInput.Text))
                    {
                        RestoreDraftAndAttachmentsIfEmpty(rawPrompt, stagedAttachmentsBackup);
                        if (isSideQuestion)
                        {
                            ShowNotice(
                                "Side-Question nicht verarbeitet",
                                "Antigravity CLI unterstützt '/btw' nicht während einer aktiven Tool-Ausführung. Deine Eingabe wurde wiederhergestellt.",
                                InfoBarSeverity.Warning);
                        }
                        else
                        {
                            ShowNotice(
                                "Eingabe wiederhergestellt",
                                $"Dein Prompt ({rawPrompt.Length:N0} Zeichen) wurde samt Anhängen im Eingabefeld wiederhergestellt, da die CLI keine Bestaetigung gemeldet hat.",
                                InfoBarSeverity.Warning);
                        }
                    }
                });
            }
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[PromptDeliveryCheck ERROR] {ex.Message}");
        }
    }

    private async Task DispatchDirectCommandPayloadAsync(
        TerminalTabSession? activeSession,
        EasyWindowsTerminalControl.EasyTerminalControl targetControl,
        string text,
        string? oneShotModelId,
        bool wasSessionBusy = false,
        int baseMaxIdx = -1,
        int baseUserStepIdx = -1)
    {
        try
        {
            await ApplyOneShotOrRevertModelOnPtyAsync(activeSession, targetControl, oneShotModelId, wasSessionBusy);
            if ((activeSession != null && !_terminalSessions.Contains(activeSession)) || targetControl.ConPTYTerm == null)
            {
                return;
            }

            await DispatchBracketedPasteWithSubmitGuaranteeAsync(activeSession, targetControl, text, isVoicePending: false);
            if (activeSession != null)
            {
                MarkTerminalPromptDispatched(activeSession);
                _ = TrackPromptDeliveryAndDiagnosticSnapshotAsync(
                    activeSession,
                    targetControl,
                    text,
                    text,
                    null,
                    baseMaxIdx,
                    baseUserStepIdx,
                    wasSessionBusy,
                    isDirectCommand: true);
            }
            _lastPromptSendTime = DateTime.Now;
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[DispatchDirectCommandPayloadAsync] Error: {ex.Message}");
        }
    }

    private bool PrepareAndDispatchDirectCommand(string text, string? maintenanceKey = null, string? tabTitle = null, string? oneShotModelId = null)
    {
        if (ActiveTerminal?.ConPTYTerm == null)
        {
            ShowNotice("Kein aktives Terminal", "Bitte öffne zuerst einen Terminal-Tab.", InfoBarSeverity.Warning);
            return false;
        }

        var activeSession = _terminalSessions.FirstOrDefault(t => t.Id == _activeTerminalId);
        if (activeSession != null)
        {
            bool isBooting = (DateTime.UtcNow - activeSession.CreatedAt).TotalMilliseconds < 2500
                && !activeSession.HasPromptBeenDispatched
                && string.IsNullOrEmpty(activeSession.ConversationId);

            if (isBooting)
            {
                ShowNotice("Terminal wird vorbereitet", "Bitte warte einen kurzen Moment, bis die CLI bereit ist, oder nutze den normalen Klick zum Einfügen ins Chatfeld.", InfoBarSeverity.Informational);
                return false;
            }
        }

        if (!string.IsNullOrEmpty(maintenanceKey))
        {
            RecordProjectMaintenanceTimestamp(GetCurrentTargetProjectForMaintenance(), maintenanceKey);
        }

        try
        {
            var targetControl = activeSession?.Control ?? ActiveTerminal;
            bool wasSessionBusy = activeSession != null && IsSessionBusyForUserPrompt(activeSession, targetControl);
            string? convIdBeforeSend = activeSession?.ConversationId;
            (int baseMaxIdx, int baseUserStepIdx) = !string.IsNullOrEmpty(convIdBeforeSend)
                ? Services.DatabaseService.GetLatestConversationStepIndices(convIdBeforeSend)
                : (-1, -1);
            _initialTerminalId = null;
            if (activeSession != null)
            {
                if (!string.IsNullOrEmpty(tabTitle) && (activeSession.Title == "Neuer Chat" || string.IsNullOrWhiteSpace(activeSession.Title)))
                {
                    activeSession.Title = tabTitle;
                    RenderWorkspaceTabs();
                }
                MarkTerminalPromptDispatched(activeSession);
            }
            _lastPromptSendTime = DateTime.Now;
            _ = DispatchDirectCommandPayloadAsync(activeSession, targetControl, text, oneShotModelId, wasSessionBusy, baseMaxIdx, baseUserStepIdx);
            return true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error sending direct command: {ex.Message}");
            return false;
        }
    }

    private void SendDirectE2ETest()
    {
        PrepareAndDispatchDirectCommand(E2ETestPromptText, null, "E2E-Test");
    }

    private void SendDirectDeadCodeCheck()
    {
        PrepareAndDispatchDirectCommand(DeadCodeCheckPromptText, "dead_code_check", "Dead-Code-Check");
    }

    private void SendDirectIrrwegCleanup()
    {
        PrepareAndDispatchDirectCommand(IrrwegCleanupPromptText, null, "Irrweg-Cleanup");
    }

    private static readonly string RefactoringAuditPromptText =
        "[Architektur- & Refactoring-Bedarfsanalyse]\n" +
        "Führe eine tiefgehende Architektur- und Refactoring-Analyse\n" +
        "für dieses Projekt in zwei Phasen durch:\n\n" +
        "Phase 1 (Tiefenanalyse via Read-Only Subagents – KEIN Code):\n" +
        "- Lies Kernmodule und Datenflüsse ein (bei großen Projekten\n" +
        "  parallele Read-Only Subagents) und prüfe 4 Dimensionen:\n" +
        "  1. Architektur & Kopplung: Zu große Dateien, unsaubere\n" +
        "     Vermischung von UI/Logik/IO, zirkuläre Abhängigkeiten.\n" +
        "  2. Komplexität & Redundanz: DRY-Verletzungen, unnötige\n" +
        "     Sonderlocken oder historisch gewachsene Altlasten.\n" +
        "  3. Performance & Ressourcen: Unnötige IO, fehlendes\n" +
        "     Caching, UI-Blockaden oder Speicher-/Event-Leaks.\n" +
        "  4. Stabilität & Fehler: Fragile Zustände, Race-Conditions\n" +
        "     oder verschluckte Exceptions.\n" +
        "- HISTORISCHER REGRESSIONS-GUARD: Gleiche jeden Vorschlag mit\n" +
        "  docs/knowledge.md und docs/protocol.md ab! Schutz-Locks\n" +
        "  oder Workarounds dürfen keinesfalls entfernt werden.\n" +
        "- KEIN OVER-ENGINEERING: Schlage keine akademischen Dummy-\n" +
        "  Interfaces vor. Ignoriere reine Formatierungsfragen.\n" +
        "- ERGEBNIS-FORMAT (WICHTIG: Noch keinerlei Code ändern!):\n" +
        "  Präsentiere eine priorisierte, vertikal strukturierte\n" +
        "  Liste der Top-Baustellen (1 bis max. 7, keine Tabellen):\n" +
        "  • Problem & betroffene Dateien\n" +
        "  • Konkreter Lösungsvorschlag\n" +
        "  • Nutzen (Hoch/Mittel) vs. Risiko (Gering/Mittel/Hoch)\n" +
        "  Warte danach zwingend auf meine Freigabe („go“).\n\n" +
        "Phase 2 (Beweispflichtige Umsetzung nach Freigabe):\n" +
        "- Setze genehmigte Punkte atomar um, ohne APIs zu brechen,\n" +
        "  und verifiziere per Compiler-Build und Test-Suite.";

    private static readonly string SimplifyPromptText =
        "[Overengineering, KISS-Audit & Regressions-Check]\n" +
        "Führe eine strukturierte Code-Vereinfachung in zwei\n" +
        "getrennten Phasen durch:\n\n" +
        "Phase 1 (Analyse via Read-Only Subagents):\n" +
        "- Scanne das Projekt via Read-Only Subagents auf akzidentelle\n" +
        "  Komplexität, unnötige Indirektion und Rube-Goldberg-Logik.\n" +
        "- Identifiziere redundante Abstraktionen, tote Wrapper\n" +
        "  und aufgeblähte Datenstrukturen.\n" +
        "- REGRESSIONS-GUARD: Gleiche Vorschläge mit docs/knowledge.md\n" +
        "  und docs/protocol.md ab! Historische Guards gegen Race-\n" +
        "  Conditions oder ConPTY-Deadlocks dürfen nie weichen!\n" +
        "- WICHTIG: In Phase 1 noch KEINERLEI Code ändern!\n" +
        "- Präsentiere eine vertikale Liste (keine Tabellen) mit\n" +
        "  Nutzen ('spart X Zeilen', 'beseitigt Indirektion') und\n" +
        "  warte zwingend auf meine Freigabe ('go').\n\n" +
        "Phase 2 (Beweispflichtige Umsetzung nach Freigabe):\n" +
        "- Refaktoriere genehmigte Stellen schrittweise auf die\n" +
        "  einfachste robuste Lösung, ohne alte Fehler einzubauen.\n" +
        "- BEWEISPFLICHT: Beweise anhand der Testausgaben zweifelsfrei,\n" +
        "  dass alle Funktionen intakt sind und 0 Fehler auftreten.";

    private void SendDirectSimplify()
    {
        PrepareAndDispatchDirectCommand(SimplifyPromptText, "simplify_audit", "KISS-Audit", "gemini-4-argon-high");
    }

    private static readonly string ZeroBugPromptText =
        "[Zero-Bug-Audit & Reliability-Exterminator]\n" +
        "Führe einen systematischen Bug-Beseitigungs-Lauf für das\n" +
        "aktuelle Projekt durch (TDD & Verification in the Loop):\n\n" +
        "PHASE 1: Read-Only Schwachstellen-Audit (Subagents)\n" +
        "- Setze neutrale Read-Only Subagents ein, um Module auf\n" +
        "  folgende 5 Fehlerkategorien unabhängig zu prüfen:\n" +
        "  1. Concurrency: Race Conditions, Deadlocks, Locks,\n" +
        "     UI-Thread-Verletzungen, ungesicherte Timer/Watcher.\n" +
        "  2. Grenzwerte & Nullability: NullReference, Bounds,\n" +
        "     Off-by-One, ungültige Collections-Zugriffe.\n" +
        "  3. Resource Leaks: Streams, Pipes, Handles, Events.\n" +
        "  4. State & Invariants: Ungültige Zustandsübergänge,\n" +
        "     asynchrone Input-Races, gebrochene Invarianten.\n" +
        "  5. Regressionen: Gleiche Fundstellen mit docs/knowledge.md\n" +
        "     und docs/protocol.md ab! Anti-Patterns prüfen.\n" +
        "- SCHUTZ: Bestehende Guards niemals voreilig entfernen!\n" +
        "- WICHTIG: In Phase 1 KEINERLEI Code-Änderungen vornehmen!\n" +
        "- Präsentiere eine vertikale Liste (keine Tabellen):\n" +
        "  • Priorität (P0 Blocker bis P3 Minor)\n" +
        "  • Datei & Zeilennummer\n" +
        "  • Fehlerursache & Szenario\n" +
        "  • Fix-Vorschlag & Repro-Test-Idee\n" +
        "- STOPPE NACH PHASE 1 und warte zwingend auf Freigabe ('go')!\n\n" +
        "PHASE 2: Failure Reproduction (TDD Red – erst nach 'go')\n" +
        "- Erstelle für genehmigte Fehler isolierte Repro-Tests (Red).\n\n" +
        "PHASE 3: Minimal-Invasive Behebung (Green – nach 'go')\n" +
        "- Behebe die Ursache minimal-invasiv ohne API-Brüche (KISS).\n\n" +
        "PHASE 4: Deterministische Verifikation (nach 'go')\n" +
        "- Führe Test-Suite und Debug-Build aus (Green, 0 Fehler).\n" +
        "- Fasse Ergebnis vertikal mit Vorher-Nachher-Status zusammen.";

    private void SendDirectZeroBug()
    {
        PrepareAndDispatchDirectCommand(ZeroBugPromptText, "zero_bug_audit", "Zero-Bug-Audit", "gemini-4-argon-high");
    }

    private static readonly string DauTestPromptText =
        "[DAU- & Robustheits-Audit: Real-User & Chaos-Testing]\n" +
        "Führe einen zielgruppen-bewussten Robustheits-Test durch,\n" +
        "um fehlerhafte oder unerwartete Eingaben aufzudecken:\n\n" +
        "SCHRITT 1: Kontext & Klassifikation (Read-Only)\n" +
        "- Scanne Masken, Routen, Dialoge und klassifiziere:\n" +
        "  A) Öffentliche UI: RTL/Sonderzeichen, Diakritika, Zoom,\n" +
        "     Autocomplete, Zeitverzögerungen, Grenzwerte.\n" +
        "  B) Interne UI: Doppelklicks (Rage-Clicks), Löschen ohne\n" +
        "     Warnung, Fokusverlust, Trennzeichen-Konflikte.\n" +
        "  C) Partner/B2B: Teil-Kontingente, Überbuchung, Druck.\n\n" +
        "SCHRITT 2: Fokussierte Read-Only-Analyse (3-5 Subagents)\n" +
        "- Prüfe Validierungsfallen, UI-Deadlocks, Datenverlust,\n" +
        "  unklare Fehlermeldungen und Race Conditions.\n\n" +
        "SCHRITT 3: Koordinierte Live-Verifikation (Co-Browser)\n" +
        "- Web/Frontend: Koordiniert über KI-Co-Browser im Split-\n" +
        "  Screen mit cobrowser_console und cobrowser_network.\n" +
        "  SCHUTZ: Niemals echte Produktivdaten modifizieren!\n" +
        "- Desktop-App: Dogfooding beachten (niemals App killen!).\n\n" +
        "SCHRITT 4: Qualitäts-Protokoll & Freigabe-Pflicht\n" +
        "- Fasse Fundstellen vertikal zusammen (keine Tabellen):\n" +
        "  • P0 Blocker: Crashes, 500er, unbehandelte Exceptions\n" +
        "  • P1 Datenverlust: Verlorene Eingaben bei Validierung\n" +
        "  • P2 Frustrationsfalle: Submit blockiert, unklare Texte\n" +
        "  • P3 Usability: Skalierungsprobleme, unklare Buttons\n" +
        "- WICHTIG: Noch KEINE Codeänderungen – warte auf 'go'!";

    private void SendDirectDauTest()
    {
        PrepareAndDispatchDirectCommand(DauTestPromptText, "dau_test", "DAU-Simulationstest", "gemini-3.8-flash-high");
    }

    private static readonly string ProjectCleanupPromptText =
        "Führe einen vollständigen Projekt-Hygiene-Audit durch:\n\n" +
        "Setze für jedes Projekt im Workspace einen Subagenten ein:\n\n" +
        "Phase 1 (Struktur-Check pro Projekt):\n" +
        "- Prüfe _archive/, .gitignore, .geminiignore.\n" +
        "- Lege fehlende Ordner/Dateien mit Standards an.\n\n" +
        "Phase 2 (Mülldateien & Aufräumen pro Projekt):\n" +
        "- Scanne nach Mülldateien (*.tmp, *.bak, alte Dumps).\n" +
        "- Verschiebe Müll sicher nach _archive/ im Projekt.\n\n" +
        "Phase 3 (Ignore-Pflege pro Projekt):\n" +
        "- Trage _archive/ in .gitignore und .geminiignore ein!\n" +
        "- Aktualisiere beide Ignore-Dateien präzise.\n\n" +
        "Phase 4 (Regel-Hygiene & Wildwuchs-Audit):\n" +
        "- Dashboard ist die einzige Regel-Quelle (SSOT).\n" +
        "- Bereinige wilde GEMINI.md in Unterordnern und\n" +
        "  nicht verwaltete Duplikate.\n\n" +
        "Phase 5 (Globale System- & Chat-Hygiene):\n" +
        "- Gründliche Bereinigung unter ~/.gemini/antigravity-cli:\n" +
        "  1. Temp-Anhänge/Screenshots älter als 7 Tage.\n" +
        "  2. Verwaiste Chats in conversation_summaries.db\n" +
        "     (vorab Backup anlegen, VACUUM ausführen).\n" +
        "  3. Verwaiste .lock und .pbtxt Dateien aufräumen.\n\n" +
        "SICHERHEITS-SCHRANKE VOR AUSFÜHRUNG:\n" +
        "- Zeige vertikale Zusammenfassung (keine Tabellen)\n" +
        "  und warte zwingend auf meine Freigabe ('go').";

    private void SendDirectProjectCleanup()
    {
        PrepareAndDispatchDirectCommand($"[{ProjectCleanupPromptText}]", "project_cleanup", "Projekt-Hygiene");
    }

    public static string BuildSingleProjectCleanupPrompt(string projectName)
    {
        string projStr = !string.IsNullOrWhiteSpace(projectName) ? $"für '{projectName}'" : "für das Projekt";
        return
            $"Führe einen Projekt-Hygiene-Audit {projStr} durch:\n\n" +
            "Phase 1 (Struktur-Check):\n" +
            "- Prüfe _archive/, .gitignore, .geminiignore.\n" +
            "- Lege fehlende Ordner/Dateien mit Standards an.\n\n" +
            "Phase 2 (Mülldateien & Aufräumen):\n" +
            "- Scanne nach Mülldateien (*.tmp, *.bak, alte Dumps).\n" +
            "- Verschiebe Müll sicher in den _archive/-Ordner.\n\n" +
            "Phase 3 (Ignore-Pflege):\n" +
            "- Trage _archive/ in .gitignore und .geminiignore ein!\n" +
            "- Aktualisiere beide Ignore-Dateien präzise.\n\n" +
            "Phase 4 (Regel-Hygiene & Wildwuchs-Audit):\n" +
            "- Dashboard ist einzige Quelle für Regeln (SSOT).\n" +
            "- Bereinige wilde GEMINI.md in Unterordnern und\n" +
            "  manuelle Blöcke in Root-GEMINI.md.\n\n" +
            "Phase 5 (Projektbezogene Chat- & Temp-Hygiene):\n" +
            "- Verwaiste Einträge in conversation_summaries.db\n" +
            "  (Backup anlegen, VACUUM) und Temp-Anhänge > 7 Tage.\n\n" +
            "SICHERHEITS-SCHRANKE VOR AUSFÜHRUNG:\n" +
            "- Zeige vertikale Zusammenfassung (keine Tabellen)\n" +
            "  und warte zwingend auf meine Freigabe ('go').";
    }

    private void SendDirectSingleProjectCleanup(string promptText, string projectName)
    {
        RecordProjectMaintenanceTimestamp(projectName, "project_cleanup");
        PrepareAndDispatchDirectCommand($"[{promptText}]", null, "Projekt-Hygiene");
    }

    private void SendDirectGlobalErrorCheck()
    {
        PrepareAndDispatchDirectCommand("[Überprüfe, ob der Fehler auch noch woanders im Projekt auftritt.]", null, "Fehlerprüfung");
    }

    private async void BtnAttachFiles_Click(object sender, RoutedEventArgs e)
    {
        TelemetryLogger.Log($"[Click Trace] {nameof(BtnAttachFiles_Click)} triggered.");
        try
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker();
            picker.ViewMode = Windows.Storage.Pickers.PickerViewMode.List;
            picker.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary;
            picker.FileTypeFilter.Add("*");

            WinRT.Interop.InitializeWithWindow.Initialize(picker, _hwnd);

            var files = await picker.PickMultipleFilesAsync();
            if (files != null && files.Count > 0)
            {
                foreach (var file in files)
                {
                    if (!_stagedAttachments.Any(a => a.FilePath.Equals(file.Path, StringComparison.OrdinalIgnoreCase)))
                    {
                        _stagedAttachments.Add(new StagedAttachment
                        {
                            FileName = file.Name,
                            FilePath = file.Path
                        });
                    }
                }
                RefreshStagedAttachmentsUi();
            }
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"BtnAttachFiles_Click error: {ex.Message}");
            ShowNotice("Anhang-Fehler", $"Fehler beim Auswählen von Dateien: {ex.Message}", InfoBarSeverity.Error);
        }
    }

    private void RefreshStagedAttachmentsUi()
    {
        if (AttachmentStagingControl != null)
        {
            AttachmentStagingControl.Visibility = _stagedAttachments.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        RecalculateStagedAttachmentTokens();
        UpdateTokenPeakMeter(false);
        if (_lastFilesProjectPath != null)
        {
            UpdateFilesTab(_lastFilesIsGlobal, _lastFilesProjectPath, _lastFilesProjectName ?? "");
        }
    }

    private void TxtChatInput_DragOver(object? sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems) || e.DataView.Contains(StandardDataFormats.Text))
        {
            e.AcceptedOperation = (e.AllowedOperations & DataPackageOperation.Copy) != 0
                ? DataPackageOperation.Copy
                : (e.AllowedOperations & DataPackageOperation.Link) != 0
                    ? DataPackageOperation.Link
                    : DataPackageOperation.Move;
            e.DragUIOverride.Caption = "Als Anhang an den Chat übergeben";
            e.DragUIOverride.IsCaptionVisible = true;
            e.DragUIOverride.IsGlyphVisible = true;
        }
    }

    private async void TxtChatInput_Drop(object? sender, DragEventArgs e)
    {
        try
        {
            var filesToAdd = new List<string>();

            if (e.DataView.Contains(StandardDataFormats.StorageItems))
            {
                try
                {
                    var items = await e.DataView.GetStorageItemsAsync();
                    if (items != null)
                    {
                        foreach (var item in items)
                        {
                            if (!string.IsNullOrEmpty(item.Path) && (File.Exists(item.Path) || Directory.Exists(item.Path)))
                            {
                                filesToAdd.Add(item.Path);
                            }
                        }
                    }
                }
                catch (Exception exStorage)
                {
                    TelemetryLogger.Log($"[TxtChatInput_Drop Storage Error] {exStorage.Message}");
                }
            }

            if (filesToAdd.Count == 0 && e.DataView.Contains(StandardDataFormats.Text))
            {
                try
                {
                    string rawText = await e.DataView.GetTextAsync();
                    if (!string.IsNullOrWhiteSpace(rawText))
                    {
                        var lines = rawText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                        foreach (var line in lines)
                        {
                            string candidate = line.Trim().Trim('"');
                            if (File.Exists(candidate) || Directory.Exists(candidate))
                            {
                                filesToAdd.Add(candidate);
                            }
                        }
                    }
                }
                catch (Exception exText)
                {
                    TelemetryLogger.Log($"[TxtChatInput_Drop Text Error] {exText.Message}");
                }
            }

            if (filesToAdd.Count > 0)
            {
                e.Handled = true;
                bool anyAdded = false;
                foreach (var filePath in filesToAdd)
                {
                    if (!_stagedAttachments.Any(a => a.FilePath.Equals(filePath, StringComparison.OrdinalIgnoreCase)))
                    {
                        string name = Path.GetFileName(filePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                        if (string.IsNullOrEmpty(name)) name = filePath;
                        _stagedAttachments.Add(new StagedAttachment
                        {
                            FileName = name,
                            FilePath = filePath
                        });
                        anyAdded = true;
                    }
                }

                if (anyAdded)
                {
                    RefreshStagedAttachmentsUi();
                }

                TxtChatInput?.Focus(FocusState.Programmatic);
            }
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[TxtChatInput_Drop Error] {ex.Message}");
        }
    }

    private async void TxtChatInput_Paste(object? sender, TextControlPasteEventArgs e)
    {
        try
        {
            var dataPackageView = Clipboard.GetContent();
            if (dataPackageView == null) return;

            // 1. Files / StorageItems aus Zwischenablage (z. B. aus Windows Explorer kopiert)
            if (dataPackageView.Contains(StandardDataFormats.StorageItems))
            {
                e.Handled = true;
                var items = await dataPackageView.GetStorageItemsAsync();
                if (items != null && items.Count > 0)
                {
                    foreach (var item in items)
                    {
                        if (item is Windows.Storage.StorageFile file)
                        {
                            if (!_stagedAttachments.Any(a => a.FilePath.Equals(file.Path, StringComparison.OrdinalIgnoreCase)))
                            {
                                _stagedAttachments.Add(new StagedAttachment
                                {
                                    FileName = file.Name,
                                    FilePath = file.Path
                                });
                            }
                        }
                    }
                    if (_stagedAttachments.Count > 0)
                    {
                        RefreshStagedAttachmentsUi();
                    }
                }
                return;
            }

            // 2. Textinhalte aus der Zwischenablage
            if (dataPackageView.Contains(StandardDataFormats.Text))
            {
                e.Handled = true; // Verhindere synchrones, blockierendes WinUI 3 Layouting auf dem UI-Thread

                // Synchronen Zustand VOR dem asynchronen Clipboard-Lesen sichern
                int selStart = TxtChatInput.SelectionStart;
                int selLength = TxtChatInput.SelectionLength;
                string current = TxtChatInput.Text ?? string.Empty;

                if (selStart < 0 || selStart > current.Length) selStart = current.Length;
                if (selLength < 0 || selStart + selLength > current.Length) selLength = 0;

                string text = await dataPackageView.GetTextAsync();
                if (string.IsNullOrEmpty(text)) return;

                // Null-Bytes entfernen, um DirectWrite/PTY Parsing-Fehler zu verhindern
                text = text.Replace("\0", string.Empty);
                if (string.IsNullOrEmpty(text)) return;

                const int MaxDirectPasteChars = 4000;

                if (text.Length <= MaxDirectPasteChars)
                {
                    // Text automatisch in Anführungszeichen setzen, falls nicht bereits umschlossen
                    string textToInsert = text;
                    string trimmed = textToInsert.Trim();
                    if (!string.IsNullOrWhiteSpace(textToInsert) && !(trimmed.Length >= 2 && trimmed.StartsWith("\"") && trimmed.EndsWith("\"")))
                    {
                        textToInsert = $"\"{textToInsert}\"";
                    }

                    int targetCursor = selStart + textToInsert.Length;

                    // Direkte Texteinfügung: Zuerst natives SelectedText probieren (verhindert vollen Text-Reset in WinUI 3)
                    try
                    {
                        TxtChatInput.Focus(FocusState.Programmatic);
                        TxtChatInput.SelectionStart = selStart;
                        TxtChatInput.SelectionLength = selLength;
                        TxtChatInput.SelectedText = textToInsert;
                    }
                    catch
                    {
                        string newText = current.Remove(selStart, selLength).Insert(selStart, textToInsert);
                        TxtChatInput.Text = newText;
                    }

                    int currentLen = (TxtChatInput.Text ?? string.Empty).Length;
                    int safePos = Math.Clamp(targetCursor, 0, currentLen);
                    TxtChatInput.Select(safePos, 0);

                    // WinUI 3 Layout-Pass Absicherung: Dispatcher-Queue stellt sicher,
                    // dass der Cursor auch nach asynchronem WinUI DirectWrite-Layout am Ende des eingefügten Textes bleibt
                    DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, () =>
                    {
                        if (TxtChatInput == null) return;
                        TxtChatInput.Focus(FocusState.Programmatic);
                        int maxLen = (TxtChatInput.Text ?? string.Empty).Length;
                        TxtChatInput.Select(Math.Clamp(targetCursor, 0, maxLen), 0);
                    });
                }
                else
                {
                    // Sehr langer Text / Code-Dump / Logfile: Automatisch als temporäre Anhang-Datei ablegen
                    try
                    {
                        string tempDir = GetTempAttachmentsDirectory();
                        string fileName = $"pasted_text_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..4]}.txt";
                        string filePath = Path.Combine(tempDir, fileName);
                        await File.WriteAllTextAsync(filePath, text);

                        if (!_stagedAttachments.Any(a => a.FilePath.Equals(filePath, StringComparison.OrdinalIgnoreCase)))
                        {
                            _stagedAttachments.Add(new StagedAttachment
                            {
                                FileName = fileName,
                                FilePath = filePath
                            });
                        }
                        RefreshStagedAttachmentsUi();
                        ShowNotice("Großer Text als Anhang bereitgestellt", $"Der eingefügte Inhalt ({text.Length:N0} Zeichen) wurde automatisch als Anhang '{fileName}' abgelegt.", InfoBarSeverity.Informational);
                        TxtChatInput.Focus(FocusState.Programmatic);
                        TxtChatInput.Select(selStart, 0);
                    }
                    catch (Exception exFile)
                    {
                        TelemetryLogger.Log($"[TxtChatInput_Paste StagedAttachment ERROR] {exFile.Message}");
                        TxtChatInput.Text = text;
                        int textLen = (TxtChatInput.Text ?? string.Empty).Length;
                        TxtChatInput.Select(textLen, 0);
                        DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, () =>
                        {
                            if (TxtChatInput == null) return;
                            TxtChatInput.Focus(FocusState.Programmatic);
                            TxtChatInput.Select((TxtChatInput.Text ?? string.Empty).Length, 0);
                        });
                    }
                }
                return;
            }

            // 3. Reines Bild (Bitmap) in Zwischenablage
            if (dataPackageView.Contains(StandardDataFormats.Bitmap))
            {
                e.Handled = true; // Verhindere Standard-Paste im Chatfeld

                try
                {
                    var bitmapStreamRef = await dataPackageView.GetBitmapAsync();
                    if (bitmapStreamRef != null)
                    {
                        using var imageStream = await bitmapStreamRef.OpenReadAsync();
                        var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(imageStream);
                        var softwareBitmap = await decoder.GetSoftwareBitmapAsync(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied);

                        string tempDir = GetTempAttachmentsDirectory();
                        string fileName = $"clipboard_image_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..4]}.png";
                        string filePath = Path.Combine(tempDir, fileName);

                        using (var fileStream = File.Create(filePath))
                        using (var winrtStream = fileStream.AsRandomAccessStream())
                        {
                            var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, winrtStream);
                            encoder.SetSoftwareBitmap(softwareBitmap);
                            await encoder.FlushAsync();
                        }

                        if (!_stagedAttachments.Any(a => a.FilePath.Equals(filePath, StringComparison.OrdinalIgnoreCase)))
                        {
                            _stagedAttachments.Add(new StagedAttachment
                            {
                                FileName = fileName,
                                FilePath = filePath
                            });
                        }
                        RefreshStagedAttachmentsUi();
                        ShowNotice("Bild als Anhang bereitgestellt", $"Bild aus der Zwischenablage wurde als '{fileName}' im Chat bereitgestellt.", InfoBarSeverity.Informational);
                        TxtChatInput.Focus(FocusState.Programmatic);
                    }
                }
                catch (Exception exImg)
                {
                    TelemetryLogger.Log($"[TxtChatInput_Paste Bitmap ERROR] {exImg.Message}");
                    ShowNotice("Bild-Fehler", $"Bild konnte nicht aus der Zwischenablage verarbeitet werden: {exImg.Message}", InfoBarSeverity.Warning);
                }
                return;
            }
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[TxtChatInput_Paste ERROR] {ex.Message}");
        }
    }

    private void BtnRemoveAttachment_Click(object sender, RoutedEventArgs e)
    {
        TelemetryLogger.Log($"[Click Trace] {nameof(BtnRemoveAttachment_Click)} triggered.");
        if (sender is Button btn && btn.Tag is string filePath)
        {
            var item = _stagedAttachments.FirstOrDefault(a => a.FilePath == filePath);
            if (item != null)
            {
                _stagedAttachments.Remove(item);
                RefreshStagedAttachmentsUi();
            }
        }
    }

    private void HandleDualModeButtonAction(ref bool modeFlag, Action directAction, bool? isShiftPressedOverride = null)
    {
        bool isShiftPressed = isShiftPressedOverride
            ?? InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

        if (isShiftPressed || !string.IsNullOrWhiteSpace(TxtChatInput?.Text) || _isVoiceRecordingActive || _isVoicePendingInTerminal)
        {
            modeFlag = !modeFlag;
            UpdateModeButtonVisuals();
        }
        else
        {
            directAction();
        }
    }

    private void Global_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        var key = e.Key;
        var currentFocusedObj = FocusManager.GetFocusedElement(this.Content?.XamlRoot);

        if (key == VirtualKey.Enter)
        {
            if (object.ReferenceEquals(currentFocusedObj, TxtChatInput))
            {
                // Fokus liegt im Chat-Eingabefeld: TxtChatInput_KeyDown / KeyUp wickelt die Verarbeitung und das Senden ab
                return;
            }

            if (_isVoiceRecordingActive || _isVoicePendingInTerminal)
            {
                e.Handled = true;
                HandleVoiceSubmissionOnEnter();
                return;
            }

            if (currentFocusedObj is TextBox otherTb && !object.ReferenceEquals(otherTb, TxtChatInput))
            {
                return;
            }
            if (currentFocusedObj is AutoSuggestBox || currentFocusedObj is PasswordBox)
            {
                return;
            }

            var enterShiftState = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift);
            bool enterIsShiftPressed = enterShiftState.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
            if (object.ReferenceEquals(currentFocusedObj, TxtChatInput) && enterIsShiftPressed)
            {
                return;
            }

            TxtChatInput?.Focus(FocusState.Programmatic);
            return;
        }



        if (key == VirtualKey.B)
        {
            var ctrlStateB = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control);
            var shiftStateB = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift);
            if (ctrlStateB.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down) &&
                shiftStateB.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
            {
                ToggleCoBrowser();
                e.Handled = true;
                return;
            }
        }

        if (key == VirtualKey.D)
        {
            var ctrlStateD = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control);
            var shiftStateD = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift);
            if (ctrlStateD.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down) &&
                !shiftStateD.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
            {
                ToggleTerminalDocumentMode();
                e.Handled = true;
                return;
            }
        }

        if (key == VirtualKey.M)
        {
            var ctrlStateM = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control);
            var shiftStateM = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift);
            if (ctrlStateM.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down) &&
                !shiftStateM.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
            {
                BtnModelSelect_Click(this, new RoutedEventArgs());
                e.Handled = true;
                return;
            }
        }

        if (key == VirtualKey.F5)
        {
            if (currentFocusedObj is not TextBox && currentFocusedObj is not AutoSuggestBox)
            {
                e.Handled = true;
                _ = TriggerTerminalMicroResizeRedrawAsync(showNotice: true);
                return;
            }
        }

        if (key != VirtualKey.NumberPad0 && key != VirtualKey.NumberPad1 &&
            key != VirtualKey.NumberPad2 && key != VirtualKey.NumberPad3 &&
            key != VirtualKey.NumberPad4 && key != VirtualKey.NumberPad5 &&
            key != VirtualKey.NumberPad7 &&
            key != VirtualKey.NumberPad8 && key != VirtualKey.NumberPad9)
        {
            return;
        }

        bool isInputFocused = currentFocusedObj is TextBox || currentFocusedObj is TextBlock || currentFocusedObj is EasyWindowsTerminalControl.EasyTerminalControl;

        var ctrlState = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control);
        bool isCtrlPressed = ctrlState.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

        if (isInputFocused && !isCtrlPressed)
        {
            return;
        }

        var shiftState = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift);
        bool isShiftPressed = shiftState.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

        switch (key)
        {
            case VirtualKey.NumberPad0:
                BtnModelSelect_Click(this, new RoutedEventArgs());
                e.Handled = true;
                break;
            case VirtualKey.NumberPad1:
                if (_isDeepThinkSticky) { e.Handled = true; break; }
                _isDeepThinkEnabled = !_isDeepThinkEnabled;
                UpdateModeButtonVisuals();
                e.Handled = true;
                break;
            case VirtualKey.NumberPad2:
                _isProjectDocsEnabled = !_isProjectDocsEnabled;
                UpdateModeButtonVisuals();
                e.Handled = true;
                break;
            case VirtualKey.NumberPad3:
                _isSubagentModeEnabled = !_isSubagentModeEnabled;
                UpdateModeButtonVisuals();
                e.Handled = true;
                break;
            case VirtualKey.NumberPad4:
                if (isShiftPressed)
                {
                    _isReflectionModeEnabled = !_isReflectionModeEnabled;
                    UpdateModeButtonVisuals();
                }
                else
                {
                    SendDirectReflection();
                }
                e.Handled = true;
                break;
            case VirtualKey.NumberPad5:
                _isWebResearchEnabled = !_isWebResearchEnabled;
                UpdateModeButtonVisuals();
                e.Handled = true;
                break;
            case VirtualKey.NumberPad7:
                HandleDualModeButtonAction(ref _isE2ETestModeEnabled, SendDirectE2ETest, isShiftPressed);
                e.Handled = true;
                break;
            case VirtualKey.NumberPad8:
                HandleDualModeButtonAction(ref _isDeadCodeCheckModeEnabled, SendDirectDeadCodeCheck, isShiftPressed);
                e.Handled = true;
                break;
            case VirtualKey.NumberPad9:
                HandleDualModeButtonAction(ref _isIrrwegCleanupModeEnabled, SendDirectIrrwegCleanup, isShiftPressed);
                e.Handled = true;
                break;
        }
    }



    private void ToggleStickyDeepThinkForCurrentModel()
    {
        _isDeepThinkSticky = !_isDeepThinkSticky;
        _isDeepThinkEnabled = _isDeepThinkSticky;
        _uiStates.IsDeepThinkSticky = _isDeepThinkSticky;

        SaveUiStates();
        UpdateModeButtonVisuals();

        if (_isDeepThinkSticky)
            ShowNotice("[PIN] Deep Think Dauer-Modus AKTIVIERT", "Deep Think bleibt jetzt dauerhaft bei jeder Nachricht aktiv. Erneut Longpress zum Deaktivieren.", InfoBarSeverity.Success);
        else
            ShowNotice("Deep Think Dauer-Modus deaktiviert", "Deep Think ist jetzt wieder im normalen One-Shot-Modus.", InfoBarSeverity.Informational);
    }

    private void BtnDeepThink_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _isDeepThinkBtnLongPressHandled = false;
        if (_deepThinkBtnLongPressTimer == null)
        {
            _deepThinkBtnLongPressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _deepThinkBtnLongPressTimer.Tick += (s, ev) =>
            {
                _deepThinkBtnLongPressTimer?.Stop();
                _isDeepThinkBtnLongPressHandled = true;
                ToggleStickyDeepThinkForCurrentModel();
            };
        }
        _deepThinkBtnLongPressTimer.Stop();
        _deepThinkBtnLongPressTimer.Start();
    }

    private void BtnDeepThink_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        _deepThinkBtnLongPressTimer?.Stop();
    }

    private void BtnDeepThink_Click(object sender, RoutedEventArgs e)
    {
        if (_isDeepThinkBtnLongPressHandled) { _isDeepThinkBtnLongPressHandled = false; return; }
        if (_isDeepThinkSticky) return; // Sticky-Modus nur per Longpress deaktivierbar

        TelemetryLogger.Log($"[Click Trace] {nameof(BtnDeepThink_Click)} triggered.");
        _isDeepThinkEnabled = !_isDeepThinkEnabled;
        UpdateModeButtonVisuals();
    }

    private void BtnDeepThink_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        TelemetryLogger.Log($"[RightClick Trace] {nameof(BtnDeepThink_RightTapped)} triggered.");
        SetLongPressTarget("deep-think");
        e.Handled = true;
    }

    private void BtnProjectDocs_Click(object sender, RoutedEventArgs e)
    {
        TelemetryLogger.Log($"[Click Trace] {nameof(BtnProjectDocs_Click)} triggered.");
        _isProjectDocsEnabled = !_isProjectDocsEnabled;
        UpdateModeButtonVisuals();
    }

    private void BtnProjectDocs_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        TelemetryLogger.Log($"[RightClick Trace] {nameof(BtnProjectDocs_RightTapped)} triggered.");
        SetLongPressTarget("docs");
        e.Handled = true;
    }

    private void BtnGlobalErrorCheck_Click(object sender, RoutedEventArgs e)
    {
        TelemetryLogger.Log($"[Click Trace] {nameof(BtnGlobalErrorCheck_Click)} triggered.");
        HandleDualModeButtonAction(ref _isGlobalErrorCheckEnabled, SendDirectGlobalErrorCheck);
    }

    private void BtnGlobalErrorCheck_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        TelemetryLogger.Log($"[RightClick Trace] {nameof(BtnGlobalErrorCheck_RightTapped)} triggered.");
        SetLongPressTarget("global-error-check");
        e.Handled = true;
    }

    private void BtnSubagent_Click(object sender, RoutedEventArgs e)
    {
        TelemetryLogger.Log($"[Click Trace] {nameof(BtnSubagent_Click)} triggered.");
        _isSubagentModeEnabled = !_isSubagentModeEnabled;
        UpdateModeButtonVisuals();
    }

    private void BtnSubagent_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        TelemetryLogger.Log($"[RightClick Trace] {nameof(BtnSubagent_RightTapped)} triggered.");
        SetLongPressTarget("subagent");
        e.Handled = true;
    }

    private void BtnReflection_Click(object sender, RoutedEventArgs e)
    {
        TelemetryLogger.Log($"[Click Trace] {nameof(BtnReflection_Click)} triggered.");
        var shiftState = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift);
        bool isShiftPressed = shiftState.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

        if (isShiftPressed)
        {
            _isReflectionModeEnabled = !_isReflectionModeEnabled;
            UpdateModeButtonVisuals();
        }
        else
        {
            SendDirectReflection();
        }
    }

    private void BtnReflection_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        TelemetryLogger.Log($"[RightClick Trace] {nameof(BtnReflection_RightTapped)} triggered.");
        SetLongPressTarget("reflection");
        e.Handled = true;
    }

    private void BtnWebResearch_Click(object sender, RoutedEventArgs e)
    {
        TelemetryLogger.Log($"[Click Trace] {nameof(BtnWebResearch_Click)} triggered.");
        _isWebResearchEnabled = !_isWebResearchEnabled;
        UpdateModeButtonVisuals();
    }

    private void BtnWebResearch_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        TelemetryLogger.Log($"[RightClick Trace] {nameof(BtnWebResearch_RightTapped)} triggered.");
        SetLongPressTarget("web-research");
        e.Handled = true;
    }

    private void BtnE2ETest_Click(object sender, RoutedEventArgs e)
    {
        TelemetryLogger.Log($"[Click Trace] {nameof(BtnE2ETest_Click)} triggered.");
        HandleDualModeButtonAction(ref _isE2ETestModeEnabled, SendDirectE2ETest);
    }

    private void BtnE2ETest_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        TelemetryLogger.Log($"[RightClick Trace] {nameof(BtnE2ETest_RightTapped)} triggered.");
        SetLongPressTarget("e2e-test");
        e.Handled = true;
    }

    private void BtnDeadCodeCheck_Click(object sender, RoutedEventArgs e)
    {
        TelemetryLogger.Log($"[Click Trace] {nameof(BtnDeadCodeCheck_Click)} triggered.");
        HandleDualModeButtonAction(ref _isDeadCodeCheckModeEnabled, SendDirectDeadCodeCheck);
    }

    private void BtnDeadCodeCheck_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        TelemetryLogger.Log($"[RightClick Trace] {nameof(BtnDeadCodeCheck_RightTapped)} triggered.");
        SetLongPressTarget("dead-code-check");
        e.Handled = true;
    }

    private void BtnIrrwegCleanup_Click(object sender, RoutedEventArgs e)
    {
        TelemetryLogger.Log($"[Click Trace] {nameof(BtnIrrwegCleanup_Click)} triggered.");
        HandleDualModeButtonAction(ref _isIrrwegCleanupModeEnabled, SendDirectIrrwegCleanup);
    }

    private void BtnIrrwegCleanup_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        TelemetryLogger.Log($"[RightClick Trace] {nameof(BtnIrrwegCleanup_RightTapped)} triggered.");
        SetLongPressTarget("irrweg-cleanup");
        e.Handled = true;
    }

    private void BtnSimplify_Click(object sender, RoutedEventArgs e)
    {
        TelemetryLogger.Log($"[Click Trace] {nameof(BtnSimplify_Click)} triggered.");
        HandleDualModeButtonAction(ref _isSimplifyModeEnabled, SendDirectSimplify);
        if (_isSimplifyModeEnabled) PreselectOneShotModelInTerminal("gemini-4-argon-high");
    }

    private void BtnSimplify_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        TelemetryLogger.Log($"[RightClick Trace] {nameof(BtnSimplify_RightTapped)} triggered.");
        SetLongPressTarget("simplify");
        e.Handled = true;
    }

    private void BtnZeroBug_Click(object sender, RoutedEventArgs e)
    {
        TelemetryLogger.Log($"[Click Trace] {nameof(BtnZeroBug_Click)} triggered.");
        HandleDualModeButtonAction(ref _isZeroBugModeEnabled, SendDirectZeroBug);
        if (_isZeroBugModeEnabled) PreselectOneShotModelInTerminal("gemini-4-argon-high");
    }

    private void BtnZeroBug_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        TelemetryLogger.Log($"[RightClick Trace] {nameof(BtnZeroBug_RightTapped)} triggered.");
        SetLongPressTarget("zero-bug");
        e.Handled = true;
    }

    private void BtnDauTest_Click(object sender, RoutedEventArgs e)
    {
        TelemetryLogger.Log($"[Click Trace] {nameof(BtnDauTest_Click)} triggered.");
        HandleDualModeButtonAction(ref _isDauTestModeEnabled, SendDirectDauTest);
        if (_isDauTestModeEnabled) PreselectOneShotModelInTerminal("gemini-3.8-flash-high");
    }

    private void BtnDauTest_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        TelemetryLogger.Log($"[RightClick Trace] {nameof(BtnDauTest_RightTapped)} triggered.");
        SetLongPressTarget("dau-test");
        e.Handled = true;
    }

    private void BtnProjectCleanup_Click(object sender, RoutedEventArgs e)
    {
        TelemetryLogger.Log($"[Click Trace] {nameof(BtnProjectCleanup_Click)} triggered.");
        var shiftState = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift);
        bool isShiftPressed = shiftState.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

        if (isShiftPressed)
        {
            SendDirectProjectCleanup();
        }
        else
        {
            RecordMaintenanceTimestamp("project_cleanup");
            TxtChatInput.Text = $"[{ProjectCleanupPromptText}]";
            TxtChatInput.SelectionStart = TxtChatInput.Text.Length;
            TxtChatInput.Focus(FocusState.Programmatic);
        }
    }

    private void BtnProjectCleanup_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        TelemetryLogger.Log($"[RightClick Trace] {nameof(BtnProjectCleanup_RightTapped)} triggered.");
        e.Handled = true;

        string currentProj = GetCurrentTargetProjectForMaintenance();
        string singlePrompt = BuildSingleProjectCleanupPrompt(currentProj);

        var shiftState = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift);
        bool isShiftPressed = shiftState.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

        if (isShiftPressed)
        {
            SendDirectSingleProjectCleanup(singlePrompt, currentProj);
        }
        else
        {
            RecordProjectMaintenanceTimestamp(currentProj, "project_cleanup");
            TxtChatInput.Text = $"[{singlePrompt}]";
            TxtChatInput.SelectionStart = TxtChatInput.Text.Length;
            TxtChatInput.Focus(FocusState.Programmatic);
        }
    }



    private void SetLongPressTarget(string targetId)
    {
        if (_longPressTarget == targetId)
        {
            _longPressTarget = string.Empty;
        }
        else
        {
            _longPressTarget = targetId;
        }

        _uiStates.LongPressTarget = _longPressTarget;
        SaveUiStates();
        UpdateModeButtonVisuals();
    }

    private void ResetModeToggles()
    {
        _isDeepThinkEnabled = _isDeepThinkSticky;
        _isProjectDocsEnabled = false;
        _isGlobalErrorCheckEnabled = false;
        _isSubagentModeEnabled = false;
        _isReflectionModeEnabled = false;
        _isWebResearchEnabled = false;
        _isE2ETestModeEnabled = false;
        _isDeadCodeCheckModeEnabled = false;
        _isIrrwegCleanupModeEnabled = false;
        _isSimplifyModeEnabled = false;
        _isZeroBugModeEnabled = false;
        _isDauTestModeEnabled = false;
        _isCustomPromptModeEnabled = false;
        _isProjectCleanupModeEnabled = false;
        _pendingAuditOneShotSlug = null;
        _isVoiceRecordingActive = false;
        _isVoicePendingInTerminal = false;
        _voiceStartTime = DateTime.MinValue;
        _voiceStopTime = DateTime.MinValue;
        _lastVoiceCalculatedWaitMs = 0;
        UpdateVoiceButtonState(false);
        UpdateModeButtonVisuals();
    }

    private void ApplyButtonVisual(
        Button? btn,
        Microsoft.UI.Xaml.Shapes.Path? icon,
        bool isActive,
        string targetId,
        Windows.UI.Color bgActive,
        Windows.UI.Color borderActive,
        Windows.UI.Color strokeActive,
        Brush borderLight,
        Brush textSlate300,
        bool transparentInactiveBg = false,
        int inactiveBorderThickness = 1)
    {
        if (btn == null || icon == null) return;
        bool isTarget = (_longPressTarget == targetId);

        if (isActive)
        {
            btn.Background = new SolidColorBrush(bgActive);
            btn.BorderBrush = new SolidColorBrush(borderActive);
            btn.BorderThickness = new Thickness(isTarget ? 2 : 1);
            icon.Stroke = new SolidColorBrush(strokeActive);
        }
        else
        {
            btn.Background = transparentInactiveBg
                ? new SolidColorBrush(Colors.Transparent)
                : new SolidColorBrush(Windows.UI.Color.FromArgb(255, 38, 42, 52));
            btn.BorderBrush = isTarget ? new SolidColorBrush(strokeActive) : borderLight;
            btn.BorderThickness = new Thickness(isTarget ? 2 : inactiveBorderThickness);
            icon.Stroke = textSlate300;
        }
    }

    private void UpdateModeButtonVisuals()
    {
        if (BtnDeepThink == null || BtnProjectDocs == null || BtnGlobalErrorCheck == null || BtnSubagent == null || BtnReflection == null || BtnWebResearch == null || BtnE2ETest == null || BtnDeadCodeCheck == null || BtnIrrwegCleanup == null || BtnSimplify == null || BtnZeroBug == null || BtnDauTest == null || BtnCustomPrompt == null || BtnProjectCleanup == null) return;

        var borderLight = (Brush)Application.Current.Resources["AgyBorderDefault"];
        var textSlate300 = (Brush)Application.Current.Resources["AgyTextSecondary"];

        // 1. Deep Think (Indigo)
        if (_isDeepThinkSticky)
        {
            BtnDeepThink.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(100, 79, 70, 229));
            BtnDeepThink.BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 129, 140, 248));
            BtnDeepThink.BorderThickness = new Thickness(2);
            IconDeepThink.Stroke = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 165, 180, 252));
            IconDeepThink.Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(80, 129, 140, 248));
            var dtToolTip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            dtToolTip.Children.Add(new Microsoft.UI.Xaml.Controls.ImageIcon { Source = new Microsoft.UI.Xaml.Media.Imaging.SvgImageSource(new Uri("ms-appx:///Assets/Icons/pin.svg")), Width = 14, Height = 14 });
            dtToolTip.Children.Add(new TextBlock { Text = "Deep Think DAUERHAFT AKTIV (Longpress zum Deaktivieren)", VerticalAlignment = VerticalAlignment.Center });
            ToolTipService.SetToolTip(BtnDeepThink, dtToolTip);
        }
        else
        {
            ApplyButtonVisual(
                BtnDeepThink, IconDeepThink, _isDeepThinkEnabled, "deep-think",
                Windows.UI.Color.FromArgb(51, 79, 70, 229),
                Windows.UI.Color.FromArgb(255, 79, 70, 229),
                Windows.UI.Color.FromArgb(255, 129, 140, 248),
                borderLight, textSlate300, transparentInactiveBg: true);
            IconDeepThink.Fill = new SolidColorBrush(Colors.Transparent);
            ToolTipService.SetToolTip(BtnDeepThink, _isDeepThinkEnabled
                ? "Deep Think (einmalig aktiv | Longpress gedrückt halten: dauerhaft an)"
                : "Deep Think (Numpad 1 | Longpress gedrückt halten: dauerhaft an)");
        }

        // 2. Project Docs (Emerald)
        ApplyButtonVisual(BtnProjectDocs, IconProjectDocs, _isProjectDocsEnabled, "docs",
            Windows.UI.Color.FromArgb(51, 5, 150, 105), Windows.UI.Color.FromArgb(255, 16, 185, 129), Windows.UI.Color.FromArgb(255, 52, 211, 153),
            borderLight, textSlate300, transparentInactiveBg: true);

        // 2b. Global Error Check (Amber / Orange)
        ApplyButtonVisual(BtnGlobalErrorCheck, IconGlobalErrorCheck, _isGlobalErrorCheckEnabled, "global-error-check",
            Windows.UI.Color.FromArgb(51, 217, 119, 6), Windows.UI.Color.FromArgb(255, 245, 158, 11), Windows.UI.Color.FromArgb(255, 251, 191, 36),
            borderLight, textSlate300);

        // 3. Subagent & 5. Web Research (combined support: Magenta)
        bool isSubWebCombined = _isSubagentModeEnabled && _isWebResearchEnabled;

        if (isSubWebCombined)
        {
            ApplyButtonVisual(BtnSubagent, IconSubagent, true, "subagent",
                Windows.UI.Color.FromArgb(51, 236, 72, 153), Windows.UI.Color.FromArgb(255, 236, 72, 153), Windows.UI.Color.FromArgb(255, 244, 114, 182),
                borderLight, textSlate300, transparentInactiveBg: true);
            ApplyButtonVisual(BtnWebResearch, IconWebResearch, true, "web-research",
                Windows.UI.Color.FromArgb(51, 236, 72, 153), Windows.UI.Color.FromArgb(255, 236, 72, 153), Windows.UI.Color.FromArgb(255, 244, 114, 182),
                borderLight, textSlate300, transparentInactiveBg: true);
        }
        else
        {
            // 3. Subagent (Blue)
            ApplyButtonVisual(BtnSubagent, IconSubagent, _isSubagentModeEnabled, "subagent",
                Windows.UI.Color.FromArgb(51, 37, 99, 235), Windows.UI.Color.FromArgb(255, 59, 130, 246), Windows.UI.Color.FromArgb(255, 96, 165, 250),
                borderLight, textSlate300, transparentInactiveBg: true);

            // 5. Web Research (Cyan)
            ApplyButtonVisual(BtnWebResearch, IconWebResearch, _isWebResearchEnabled, "web-research",
                Windows.UI.Color.FromArgb(51, 8, 145, 178), Windows.UI.Color.FromArgb(255, 6, 182, 214), Windows.UI.Color.FromArgb(255, 34, 211, 238),
                borderLight, textSlate300, transparentInactiveBg: true);
        }

        // 4. Reflection (Amber)
        ApplyButtonVisual(BtnReflection, IconReflection, _isReflectionModeEnabled, "reflection",
            Windows.UI.Color.FromArgb(51, 217, 119, 6), Windows.UI.Color.FromArgb(255, 245, 158, 11), Windows.UI.Color.FromArgb(255, 251, 191, 36),
            borderLight, textSlate300);

        // 7. E2E Test (Emerald)
        ApplyButtonVisual(BtnE2ETest, IconE2ETest, _isE2ETestModeEnabled, "e2e-test",
            Windows.UI.Color.FromArgb(51, 16, 185, 129), Windows.UI.Color.FromArgb(255, 16, 185, 129), Windows.UI.Color.FromArgb(255, 52, 211, 153),
            borderLight, textSlate300);

        // 8. Dead Code Check (Rose)
        ApplyButtonVisual(BtnDeadCodeCheck, IconDeadCodeCheck, _isDeadCodeCheckModeEnabled, "dead-code-check",
            Windows.UI.Color.FromArgb(51, 244, 63, 94), Windows.UI.Color.FromArgb(255, 244, 63, 94), Windows.UI.Color.FromArgb(255, 251, 113, 133),
            borderLight, textSlate300);

        // 9. Irrweg Cleanup (Amber / Orange)
        ApplyButtonVisual(BtnIrrwegCleanup, IconIrrwegCleanup, _isIrrwegCleanupModeEnabled, "irrweg-cleanup",
            Windows.UI.Color.FromArgb(51, 245, 158, 11), Windows.UI.Color.FromArgb(255, 245, 158, 11), Windows.UI.Color.FromArgb(255, 251, 191, 36),
            borderLight, textSlate300);

        // 9b. Simplify / Overengineering Check (Violet / Purple)
        ApplyButtonVisual(BtnSimplify, IconSimplify, _isSimplifyModeEnabled, "simplify",
            Windows.UI.Color.FromArgb(51, 168, 85, 247), Windows.UI.Color.FromArgb(255, 168, 85, 247), Windows.UI.Color.FromArgb(255, 192, 132, 252),
            borderLight, textSlate300);

        // 9c. Zero-Bug-Audit / Reliability Exterminator (Crimson / Red)
        ApplyButtonVisual(BtnZeroBug, IconZeroBug, _isZeroBugModeEnabled, "zero-bug",
            Windows.UI.Color.FromArgb(51, 239, 68, 68), Windows.UI.Color.FromArgb(255, 239, 68, 68), Windows.UI.Color.FromArgb(255, 248, 113, 113),
            borderLight, textSlate300);

        // 9d. DAU-Simulationstest / Real-User Chaos-Auditing (Banana Yellow / Gold)
        ApplyButtonVisual(BtnDauTest, IconDauTest, _isDauTestModeEnabled, "dau-test",
            Windows.UI.Color.FromArgb(51, 234, 179, 8), Windows.UI.Color.FromArgb(255, 234, 179, 8), Windows.UI.Color.FromArgb(255, 250, 204, 21),
            borderLight, textSlate300);

        // 10. Custom Prompt (Dynamic 1. Prompt Color)
        if (BtnCustomPrompt != null && IconCustomPrompt != null)
        {
            var firstItem = GetFirstCustomPrompt();
            bool hasValidPrompt = (firstItem != null && !string.IsNullOrWhiteSpace(firstItem.Prompt));
            var activeBrush = hasValidPrompt ? HexToBrush(firstItem!.Color) : textSlate300;
            var activeBgColor = hasValidPrompt ? HexToColor(firstItem!.Color, 51) : Windows.UI.Color.FromArgb(51, 139, 92, 246);

            if (_isCustomPromptModeEnabled)
            {
                BtnCustomPrompt.Background = new SolidColorBrush(activeBgColor);
                BtnCustomPrompt.BorderBrush = activeBrush;
                BtnCustomPrompt.BorderThickness = new Thickness(1);
                IconCustomPrompt.Stroke = activeBrush;
                IconCustomPrompt.Fill = new SolidColorBrush(hasValidPrompt ? HexToColor(firstItem!.Color, 60) : Windows.UI.Color.FromArgb(60, 167, 139, 250));
            }
            else
            {
                BtnCustomPrompt.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 38, 42, 52));
                BtnCustomPrompt.BorderBrush = hasValidPrompt ? activeBrush : borderLight;
                BtnCustomPrompt.BorderThickness = new Thickness(hasValidPrompt ? 1.5 : 1);
                IconCustomPrompt.Stroke = hasValidPrompt ? activeBrush : textSlate300;
                IconCustomPrompt.Fill = new SolidColorBrush(Colors.Transparent);
            }
        }

        // 11. Projekt Cleanup & Audit (Cyan/Teal - Sidebar Footer Button)
        if (BtnProjectCleanupSidebar != null && IconProjectCleanupSidebar != null)
        {
            ApplyButtonVisual(BtnProjectCleanupSidebar, IconProjectCleanupSidebar, _isProjectCleanupModeEnabled, "project-cleanup",
                Windows.UI.Color.FromArgb(51, 6, 182, 212), Windows.UI.Color.FromArgb(255, 6, 182, 212), Windows.UI.Color.FromArgb(255, 34, 211, 238),
                borderLight, textSlate300, transparentInactiveBg: true, inactiveBorderThickness: 0);
        }
    }

    private bool _isPulseActive = false;

    private void TxtChatInput_Loaded(object sender, RoutedEventArgs e)
    {
        InitializeTokenPeakMeterFlyout();
        RecalculateStagedAttachmentTokens();
        UpdateChatInputPulse();
        UpdateTokenPeakMeter(false);
    }

    private void TxtChatInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_isRecallingPromptHistory)
        {
            _promptHistoryCursor = -1;
        }
        string text = TxtChatInput?.Text ?? string.Empty;
        bool isEmpty = string.IsNullOrWhiteSpace(text);
        if (isEmpty)
        {
            _pendingAuditOneShotSlug = null;
        }
        UpdateChatInputPulse(isEmpty);
        UpdateTokenPeakMeter(false);
    }

    private void RecalculateStagedAttachmentTokens()
    {
        int total = 0;
        foreach (var att in _stagedAttachments)
        {
            if (string.IsNullOrEmpty(att.FilePath)) continue;
            try
            {
                string ext = Path.GetExtension(att.FilePath).ToLowerInvariant();
                if (ext is ".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp" or ".gif")
                {
                    total += 300;
                }
                else if (File.Exists(att.FilePath))
                {
                    var fi = new FileInfo(att.FilePath);
                    if (fi.Length > 0 && fi.Length < 2_000_000)
                    {
                        total += (int)Math.Ceiling(fi.Length / 3.6);
                    }
                    else if (fi.Length >= 2_000_000)
                    {
                        total += 2000;
                    }
                }
                else
                {
                    total += 150;
                }
            }
            catch
            {
                total += 150;
            }
        }
        _cachedStagedAttachmentTokens = total;
    }

    public void UpdateTokenPeakMeter(bool isSending = false, bool forceFlyoutUpdate = false)
    {
        try
        {
            if (TokenPeakMeterContainer == null || TokenPeakMeterActiveBar == null || TokenPeakMeterBarBorder == null || TokenPeakHoldMarker == null) return;

            var activeSession = _terminalSessions.FirstOrDefault(t => t.Id == _activeTerminalId);
            if (activeSession != null && string.Equals(activeSession.AgentType, "clawcode", StringComparison.OrdinalIgnoreCase))
            {
                TokenPeakMeterContainer.Visibility = Visibility.Collapsed;
                return;
            }
            TokenPeakMeterContainer.Visibility = Visibility.Visible;

            // Kalibrierte Baseline aus Antigravity CLI /context TUI:
            // System prompt (6.2k) + System tools (13.7k) + Skills (0.8k) + Subagents (0.7k) = ~21.4k Tokens
            const int SystemBaseTokens = 21400;
            
            // 1. Obtain History Tokens from In-Memory Cache (0ms latency, zero blocking I/O on UI thread)
            int historyTokens = 0;
            bool isExactServerUsage = false;
            int cachedUserTokens = 0;
            int cachedAgentTokens = 0;
            int cachedToolTokens = 0;
            Services.DatabaseService.NativeContextBreakdown? cachedNativeBreakdown = null;
            if (activeSession != null && !string.IsNullOrEmpty(activeSession.ConversationId))
            {
                string brainPath = ResolveActiveTranscriptPath(activeSession.ConversationId);
                if (_transcriptTokensCache.TryGetValue(brainPath, out var cached))
                {
                    historyTokens = cached.Tokens;
                    isExactServerUsage = cached.IsExactServerUsage;
                    cachedUserTokens = cached.UserTokens;
                    cachedAgentTokens = cached.AgentTokens;
                    cachedToolTokens = cached.ToolTokens;
                    cachedNativeBreakdown = cached.NativeBreakdown;
                }
                else
                {
                    // Asynchronously load history tokens in background without blocking UI thread
                    _ = RefreshTranscriptTokensAsync(brainPath);
                }
            }

            // 2. Calculate Current Prompt Tokens
            string inputText = TxtChatInput?.Text ?? "";
            var sbPrompt = new StringBuilder(inputText);
            if (_isDeepThinkEnabled) sbPrompt.Append(" ").Append(DeepThinkPromptText);
            if (_isSubagentModeEnabled) sbPrompt.Append(" [Nutze maximal viele Subagents für diese Aufgabe...]");
            if (_isWebResearchEnabled) sbPrompt.Append(" [Recherchiere zu diesem Thema im Internet...]");
            if (_isReflectionModeEnabled) sbPrompt.Append(" ").Append(ReflectionPromptText);
            if (_isProjectDocsEnabled) sbPrompt.Append(" [Nutze für diese Aufgabe dein Projektwissen...]");
            if (_isGlobalErrorCheckEnabled) sbPrompt.Append(" [Überprüfe, ob der Fehler auch noch woanders im Projekt auftritt.]");
            if (_isE2ETestModeEnabled) sbPrompt.Append(" ").Append(E2ETestPromptText);
            if (_isDeadCodeCheckModeEnabled) sbPrompt.Append(" ").Append(DeadCodeCheckPromptText);
            if (_isIrrwegCleanupModeEnabled) sbPrompt.Append(" ").Append(IrrwegCleanupPromptText);
            if (_isSimplifyModeEnabled) sbPrompt.Append(" ").Append(SimplifyPromptText);
            if (_isZeroBugModeEnabled) sbPrompt.Append(" ").Append(ZeroBugPromptText);
            if (_isDauTestModeEnabled) sbPrompt.Append(" ").Append(DauTestPromptText);
            if (_isProjectCleanupModeEnabled) sbPrompt.Append("\n\n[").Append(ProjectCleanupPromptText.Trim()).Append("]");
            if (_isCustomPromptModeEnabled)
            {
                string cPrompt = GetCustomPromptForCurrentProject();
                if (!string.IsNullOrWhiteSpace(cPrompt)) sbPrompt.Append(" ").Append(cPrompt);
            }

            if (_stagedAttachments.Count == 1)
            {
                sbPrompt.Append(" [Der Benutzer bezieht sich auf die angehängte Datei: \"").Append(_stagedAttachments[0].FilePath).Append("\"]");
            }
            else if (_stagedAttachments.Count > 1)
            {
                sbPrompt.Append(" [Der Benutzer bezieht sich auf folgende Dateien: ");
                for (int i = 0; i < _stagedAttachments.Count; i++)
                {
                    if (i > 0) sbPrompt.Append(", ");
                    sbPrompt.Append('"').Append(_stagedAttachments[i].FilePath).Append('"');
                }
                sbPrompt.Append(']');
            }

            int promptTextTokens = string.IsNullOrWhiteSpace(sbPrompt.ToString()) ? 0 : (int)Math.Ceiling(sbPrompt.Length / 3.6);
            int promptTokens = promptTextTokens + _cachedStagedAttachmentTokens;
            
            // If exact server usage / native breakdown was returned, historyTokens already contains the base system prompt & tool declarations
            int totalTokens = (isExactServerUsage && historyTokens > 0)
                ? historyTokens + promptTokens
                : SystemBaseTokens + historyTokens + promptTokens;

            // 3. Resolve Dynamic Model Specifications (inkl. Effort-abhängiger Attention-Zonen & Output-Limits)
            var (modelName, maxTokens, greenThreshold, yellowThreshold, maxOutputTokens, outputLimitHint) = GetActiveModelContextSpecsDetailed();
            if (maxTokens <= 0) maxTokens = 1048576.0;
            double rawRatio = totalTokens / maxTokens;
            double ratio = (double.IsNaN(rawRatio) || double.IsInfinity(rawRatio)) ? 0.0 : Math.Clamp(rawRatio, 0.0, 1.0);

            
            double containerHeight = TokenPeakMeterContainer.ActualHeight;
            if (containerHeight <= 0) containerHeight = 600;

            double targetHeight = Math.Max(4, ratio * containerHeight);
            if (double.IsNaN(targetHeight) || double.IsInfinity(targetHeight)) targetHeight = 4;
            TokenPeakMeterActiveBar.Height = targetHeight;

            // 4. Dynamic LED Color Coding based on model-specific thresholds (using dedicated static brushes to avoid shared resource mutation)
            SolidColorBrush targetFgBrush;
            SolidColorBrush targetBadgeBgBrush;

            if (totalTokens <= greenThreshold)
            {
                targetFgBrush = HealthGreenBrush;
                targetBadgeBgBrush = TokenGreenBadgeBgBrush;
            }
            else if (totalTokens <= yellowThreshold)
            {
                targetFgBrush = HealthAmberBrush;
                targetBadgeBgBrush = TokenAmberBadgeBgBrush;
            }
            else
            {
                targetFgBrush = HealthRedBrush;
                targetBadgeBgBrush = TokenRedBadgeBgBrush;
            }

            // Restore global AgyStatusSuccess if it was previously mutated by legacy code
            if (Application.Current.Resources.TryGetValue("AgyStatusSuccess", out var sharedSuccessObj)
                && sharedSuccessObj is SolidColorBrush sharedSuccessBrush
                && (sharedSuccessBrush.Color.R != 16 || sharedSuccessBrush.Color.G != 185 || sharedSuccessBrush.Color.B != 129))
            {
                sharedSuccessBrush.Color = Windows.UI.Color.FromArgb(255, 16, 185, 129);
            }

            if (TokenPeakMeterBarBorder != null && TokenPeakMeterBarBorder.Background != targetFgBrush)
            {
                TokenPeakMeterBarBorder.Background = targetFgBrush;
            }

            // 5. Peak-Hold Behavior (Vertical)
            if (isSending)
            {
                _peakHoldHeight = Math.Max(_peakHoldHeight, targetHeight);
                TokenPeakHoldMarker.Margin = new Thickness(0, 0, 0, Math.Max(0, _peakHoldHeight - 1));
                TokenPeakHoldMarker.Opacity = 1.0;

                if (_peakDecayTimer == null)
                {
                    _peakDecayTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
                    _peakDecayTimer.Tick += PeakDecayTimer_Tick;
                }
                _peakDecayTimer.Stop();
                _peakDecayTimer.Start();
            }
            else if (TokenPeakHoldMarker.Opacity > 0 && targetHeight > _peakHoldHeight)
            {
                _peakHoldHeight = targetHeight;
                TokenPeakHoldMarker.Margin = new Thickness(0, 0, 0, Math.Max(0, _peakHoldHeight - 1));
            }

            // 6. Flyout Daten aktualisieren (Echtzeit-Daten aus Antigravity SQLite /context bzw. Fallback)
            if (FlyoutTokenDetails?.IsOpen == true || isSending || forceFlyoutUpdate)
            {
                string statusLevel = totalTokens switch
                {
                    _ when totalTokens <= greenThreshold => $"Optimal (≤ {greenThreshold / 1000:N0}k)",
                    _ when totalTokens <= yellowThreshold => $"Erweitert ({greenThreshold / 1000:N0}k - {yellowThreshold / 1000:N0}k)",
                    _ => $"Kritisch (> {yellowThreshold / 1000:N0}k)"
                };

                if (TxtTokenFlyoutModelName != null) TxtTokenFlyoutModelName.Text = modelName;
                if (TxtTokenFlyoutStatusLevel != null)
                {
                    TxtTokenFlyoutStatusLevel.Text = statusLevel;
                    if (TxtTokenFlyoutStatusLevel.Foreground != targetFgBrush)
                        TxtTokenFlyoutStatusLevel.Foreground = targetFgBrush;
                }
                if (BdrTokenFlyoutStatusBadge != null)
                {
                    if (BdrTokenFlyoutStatusBadge.Background != targetBadgeBgBrush)
                        BdrTokenFlyoutStatusBadge.Background = targetBadgeBgBrush;
                }
                if (TxtTokenFlyoutUsageNumbers != null) TxtTokenFlyoutUsageNumbers.Text = $"{totalTokens:N0} / {maxTokens:N0} Tokens";
                if (TxtTokenFlyoutRatio != null) TxtTokenFlyoutRatio.Text = $"{ratio:P1}";
                if (PrgTokenFlyoutRatio != null)
                {
                    PrgTokenFlyoutRatio.Value = Math.Clamp(ratio * 100.0, 0.0, 100.0);
                    if (PrgTokenFlyoutRatio.Foreground != targetFgBrush)
                        PrgTokenFlyoutRatio.Foreground = targetFgBrush;
                }

                var sbDetails = new StringBuilder();
                if (cachedNativeBreakdown != null && cachedNativeBreakdown.HasTokenBreakdown)
                {
                    var nb = cachedNativeBreakdown;
                    if (nb.IsAfterCompaction)
                        sbDetails.Append("Token usage by category (nach /compact):");
                    else if (nb.IsAwaitingGeneration)
                        sbDetails.Append("Token usage by category (Echtzeit + laufend):");
                    else
                        sbDetails.Append("Token usage by category (Echtzeit /context):");

                    sbDetails.Append($"\n🔵 User messages: {nb.UserMessagesTokens:N0} Tokens ({(nb.UserMessagesTokens / maxTokens):P1})");
                    sbDetails.Append($"\n🟢 Agent responses: {nb.AgentResponsesTokens:N0} Tokens ({(nb.AgentResponsesTokens / maxTokens):P1})");
                    sbDetails.Append($"\n🟠 Tool calls: {nb.ToolCallsTokens:N0} Tokens ({(nb.ToolCallsTokens / maxTokens):P1})");
                    sbDetails.Append($"\n🗄️ System prompt: {nb.SystemPromptTokens:N0} Tokens ({(nb.SystemPromptTokens / maxTokens):P1})");
                    sbDetails.Append($"\n🗄️ System tools: {nb.SystemToolsTokens:N0} Tokens ({(nb.SystemToolsTokens / maxTokens):P1})");
                    if (nb.SystemOverheadTokens > 0)
                        sbDetails.Append($"\n🗄️ System overhead: {nb.SystemOverheadTokens:N0} Tokens ({(nb.SystemOverheadTokens / maxTokens):P1})");
                    if (nb.RulesTokens > 0)
                        sbDetails.Append($"\n🗄️ Rules: {nb.RulesTokens:N0} Tokens ({(nb.RulesTokens / maxTokens):P1})");
                    if (nb.SkillsTokens > 0)
                        sbDetails.Append($"\n🗄️ Skills: {nb.SkillsTokens:N0} Tokens ({(nb.SkillsTokens / maxTokens):P1})");
                    if (nb.SubagentsTokens > 0)
                        sbDetails.Append($"\n🗄️ Subagents: {nb.SubagentsTokens:N0} Tokens ({(nb.SubagentsTokens / maxTokens):P1})");
                    if (nb.WorkflowsTokens > 0)
                        sbDetails.Append($"\n🗄️ Workflows: {nb.WorkflowsTokens:N0} Tokens ({(nb.WorkflowsTokens / maxTokens):P1})");
                    if (nb.PluginsTokens > 0)
                        sbDetails.Append($"\n🗄️ Plugins: {nb.PluginsTokens:N0} Tokens ({(nb.PluginsTokens / maxTokens):P1})");
                    if (nb.McpToolsTokens > 0)
                        sbDetails.Append($"\n🗄️ MCP tools: {nb.McpToolsTokens:N0} Tokens ({(nb.McpToolsTokens / maxTokens):P1})");
                    if (nb.SystemMessagesTokens > 0)
                        sbDetails.Append($"\n🔴 System messages: {nb.SystemMessagesTokens:N0} Tokens ({(nb.SystemMessagesTokens / maxTokens):P1})");
                    if (promptTokens > 0)
                        sbDetails.Append($"\n✏️ Prompt-Entwurf: ~{promptTokens:N0} Tokens ({(promptTokens / maxTokens):P1})");

                    double freeSpace = Math.Max(0, maxTokens - totalTokens);
                    sbDetails.Append($"\n▫ Free space: {freeSpace:N0} Tokens ({(freeSpace / maxTokens):P1})");

                    int totalServerPrompt = nb.ServerInputTokens + nb.ServerCachedInputTokens;
                    if (totalServerPrompt > 0 && nb.ServerCachedInputTokens > 0)
                    {
                        double cacheRatio = (double)nb.ServerCachedInputTokens / totalServerPrompt;
                        sbDetails.Append($"\n⚡ Context-Cache: {nb.ServerCachedInputTokens:N0} / {totalServerPrompt:N0} Tokens ({cacheRatio:P1})");
                    }
                }
                else
                {
                    int baseSys = isExactServerUsage ? 21400 : SystemBaseTokens;
                    sbDetails.Append("Kategorien (Fallback-Schätzung):");
                    sbDetails.Append($"\n• System & Tools: ~{baseSys:N0} Tokens (Baseline)");
                    if (cachedAgentTokens > 0) sbDetails.Append($"\n• Agent responses: ~{cachedAgentTokens:N0} Tokens");
                    if (cachedToolTokens > 0) sbDetails.Append($"\n• Tool calls & Output: ~{cachedToolTokens:N0} Tokens");
                    if (cachedUserTokens > 0) sbDetails.Append($"\n• User messages: ~{cachedUserTokens:N0} Tokens");
                    if (promptTokens > 0) sbDetails.Append($"\n• Prompt-Entwurf: ~{promptTokens:N0} Tokens");

                    double freeSpace = Math.Max(0, maxTokens - totalTokens);
                    sbDetails.Append($"\n• Free space: ~{freeSpace:N0} Tokens ({(freeSpace / maxTokens):P1})");
                }

                sbDetails.Append($"\n• Attention-Zonen: Optimal ≤ {greenThreshold / 1000:N0}k · Erweitert ≤ {yellowThreshold / 1000:N0}k · Kritisch > {yellowThreshold / 1000:N0}k");
                if (!string.IsNullOrWhiteSpace(outputLimitHint))
                {
                    sbDetails.Append($"\n• Max. Output-Limit: {outputLimitHint}");
                }

                if (TxtTokenFlyoutDetails != null) TxtTokenFlyoutDetails.Text = sbDetails.ToString();
            }
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"UpdateTokenPeakMeter Error: {ex.Message}");
        }
    }

    private void PeakDecayTimer_Tick(object? sender, object e)
    {
        _peakDecayTimer?.Stop();
        var anim = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
        {
            To = 0.0,
            Duration = TimeSpan.FromMilliseconds(600)
        };
        var sb = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
        sb.Children.Add(anim);
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(anim, TokenPeakHoldMarker);
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(anim, "Opacity");
        sb.Completed += (s2, e2) => _peakHoldHeight = 0;
        sb.Begin();
    }

    private static string? ExtractConversationIdFromBrainPath(string brainPath)
    {
        if (string.IsNullOrEmpty(brainPath)) return null;
        var parts = brainPath.Replace('/', '\\').Split('\\');
        for (int i = parts.Length - 2; i >= 0; i--)
        {
            if (parts[i].Equals("brain", StringComparison.OrdinalIgnoreCase) && i + 1 < parts.Length)
            {
                return parts[i + 1];
            }
        }
        return null;
    }

    public async Task RefreshTranscriptTokensAsync(string brainPath)
    {
        if (string.IsNullOrEmpty(brainPath)) return;

        string? convId = ExtractConversationIdFromBrainPath(brainPath);
        bool hasBrainFile = File.Exists(brainPath);
        bool hasDbFile = !string.IsNullOrEmpty(convId) && Services.DatabaseService.TryGetConversationDbWatermark(convId, out _, out _);
        if (!hasBrainFile && !hasDbFile) return;

        var gate = _transcriptRefreshGates.GetOrAdd(brainPath, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(0))
        {
            // Background refresh already in flight for this transcript file, avoid redundant concurrent work
            return;
        }

        try
        {
            bool hasChanged = false;
            Exception? schemaWarning = null;
            await Task.Run(() =>
            {
                try
                {
                    long fiLength = 0;
                    DateTime fiLastWrite = DateTime.MinValue;
                    if (File.Exists(brainPath))
                    {
                        var fi = new FileInfo(brainPath);
                        fiLength = fi.Length;
                        fiLastWrite = fi.LastWriteTimeUtc;
                    }

                    long dbLen = 0;
                    DateTime dbWriteUtc = DateTime.MinValue;
                    if (!string.IsNullOrEmpty(convId))
                    {
                        Services.DatabaseService.TryGetConversationDbWatermark(convId, out dbLen, out dbWriteUtc);
                    }

                    if (_transcriptTokensCache.TryGetValue(brainPath, out var cached) &&
                        cached.Length == fiLength &&
                        cached.LastWriteUtc == fiLastWrite &&
                        cached.DbLength == dbLen &&
                        cached.DbLastWriteUtc == dbWriteUtc)
                    {
                        return;
                    }

                    // 1. Primär: Direkte Echtzeit-Auslese aus conversations/<convId>.db (gen_metadata TokenBreakdown + steps)
                    if (!string.IsNullOrEmpty(convId))
                    {
                        var native = Services.DatabaseService.TryGetNativeContextBreakdown(convId, out schemaWarning);
                        if (native != null && native.TotalTokens > 0)
                        {
                            _transcriptTokensCache[brainPath] = (
                                fiLength,
                                fiLastWrite,
                                dbLen,
                                dbWriteUtc,
                                native.TotalTokens,
                                true,
                                native.UserMessagesTokens,
                                native.AgentResponsesTokens,
                                native.ToolCallsTokens,
                                native);
                            hasChanged = true;
                            return;
                        }
                    }

                    // 2. Fallback: Textbasiertes JSONL-Transkript parsen
                    if (fiLength > 0)
                    {
                        var (tokens, isExact, userTokens, agentTokens, toolTokens) = ParseHistoryTokensFromDisk(brainPath);
                        _transcriptTokensCache[brainPath] = (
                            fiLength,
                            fiLastWrite,
                            dbLen,
                            dbWriteUtc,
                            tokens,
                            isExact,
                            userTokens,
                            agentTokens,
                            toolTokens,
                            null);
                        hasChanged = true;
                    }
                }
                catch (Exception ex)
                {
                    TelemetryLogger.Log($"[RefreshTranscriptTokensAsync Task.Run ERROR] {ex.Message}");
                }
            });

            if (schemaWarning != null)
            {
                NotifyNativeSchemaWarning(schemaWarning);
            }

            if (hasChanged)
            {
                DispatcherQueue?.TryEnqueue(() =>
                {
                    var activeSession = _terminalSessions.FirstOrDefault(t => t.Id == _activeTerminalId);
                    if (activeSession != null && !string.IsNullOrEmpty(activeSession.ConversationId))
                    {
                        string activeBrainPath = ResolveActiveTranscriptPath(activeSession.ConversationId);
                        if (string.Equals(activeBrainPath, brainPath, StringComparison.OrdinalIgnoreCase))
                        {
                            UpdateTokenPeakMeter(false);
                        }
                    }
                });
            }
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"RefreshTranscriptTokensAsync Error: {ex.Message}");
        }
        finally
        {
            gate.Release();
        }
    }

    public static string ResolveActiveTranscriptPath(string convId)
        => Helpers.TranscriptTokenEstimator.ResolveActiveTranscriptPath(convId);

    private static (int Tokens, bool IsExact, int UserTokens, int AgentTokens, int ToolTokens) ParseHistoryTokensFromDisk(string brainPath)
        => Helpers.TranscriptTokenEstimator.ParseHistoryTokensFromDisk(brainPath);

    private (string DisplayName, double MaxTokens, double GreenThreshold, double YellowThreshold) GetActiveModelContextSpecs()
    {
        var (displayName, maxTokens, greenThreshold, yellowThreshold, _, _) = GetActiveModelContextSpecsDetailed();
        return (displayName, maxTokens, greenThreshold, yellowThreshold);
    }

    private (string DisplayName, double MaxTokens, double GreenThreshold, double YellowThreshold, double MaxOutputTokens, string OutputLimitHint) GetActiveModelContextSpecsDetailed()
    {
        string model = "";
        var activeSession = _terminalSessions.FirstOrDefault(t => t.Id == _activeTerminalId);
        if (activeSession != null && string.Equals(activeSession.AgentType, "clawcode", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrEmpty(activeSession.ConversationId))
            {
                model = LoadChatModel(activeSession.ConversationId);
            }
            if (string.IsNullOrWhiteSpace(model))
            {
                model = LoadClawCodeModelFromSettings();
            }
        }
        else
        {
            model = LoadAgyModelFromSettings();
            if (string.IsNullOrWhiteSpace(model) && activeSession != null && !string.IsNullOrEmpty(activeSession.ConversationId))
            {
                string brainPath = ResolveActiveTranscriptPath(activeSession.ConversationId);
                if (_transcriptTokensCache.TryGetValue(brainPath, out var cached) && !string.IsNullOrWhiteSpace(cached.NativeBreakdown?.ModelName))
                {
                    model = cached.NativeBreakdown.ModelName!;
                }
                else
                {
                    model = LoadChatModel(activeSession.ConversationId);
                }
            }
        }

        if (string.IsNullOrWhiteSpace(model))
        {
            model = (CurrentModelId ?? "").Trim();
        }

        return Helpers.TranscriptTokenEstimator.GetModelContextSpecsDetailed(model, _cachedOpenRouterModels);
    }

    private void TokenPeakMeterContainer_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateTokenPeakMeter(false);
    }

    private DispatcherTimer? _tokenMeterHoverTimer;

    private void TokenPeakMeterContainer_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        try
        {
            if (TokenPeakMeterActiveBar != null)
            {
                TokenPeakMeterActiveBar.Opacity = 1.0;
                TokenPeakMeterActiveBar.Width = 6;
            }
            if (TokenPeakMeterTrackBorder != null)
            {
                TokenPeakMeterTrackBorder.Width = 6;
            }
            if (TokenPeakHoldMarker != null)
            {
                TokenPeakHoldMarker.Width = 8;
            }

            // Entprell-Timer für stabiles Hover (200ms) ohne Zeitbegrenzung lazily wiederverwenden
            if (_tokenMeterHoverTimer == null)
            {
                _tokenMeterHoverTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
                _tokenMeterHoverTimer.Tick += (s, args) =>
                {
                    _tokenMeterHoverTimer?.Stop();
                    ShowTokenFlyout(isHover: true);
                };
            }
            _tokenMeterHoverTimer.Stop();
            _tokenMeterHoverTimer.Start();
        }
        catch { }
    }

    private void TokenPeakMeterContainer_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        try
        {
            _tokenMeterHoverTimer?.Stop();

            if (TokenPeakMeterActiveBar != null)
            {
                TokenPeakMeterActiveBar.Opacity = 0.55;
                TokenPeakMeterActiveBar.Width = 4;
            }
            if (TokenPeakMeterTrackBorder != null)
            {
                TokenPeakMeterTrackBorder.Width = 4;
            }
            if (TokenPeakHoldMarker != null)
            {
                TokenPeakHoldMarker.Width = 6;
            }
        }
        catch { }
    }

    private void TokenPeakMeterContainer_Tapped(object sender, TappedRoutedEventArgs e)
    {
        _tokenMeterHoverTimer?.Stop();
        ShowTokenFlyout(isHover: false);
    }

    private void ShowTokenFlyout(bool isHover)
    {
        try
        {
            if (FlyoutTokenDetails == null || TokenPeakMeterContainer == null) return;
            if (FlyoutTokenDetails.IsOpen && isHover) return;
            if (TokenPeakMeterContainer.ContextFlyout?.IsOpen == true) return;

            UpdateTokenPeakMeter(isSending: false, forceFlyoutUpdate: true);

            FlyoutTokenDetails.ShouldConstrainToRootBounds = false;

            var options = new FlyoutShowOptions
            {
                Placement = FlyoutPlacementMode.LeftEdgeAlignedBottom,
                ShowMode = isHover ? FlyoutShowMode.TransientWithDismissOnPointerMoveAway : FlyoutShowMode.Standard
            };
            FlyoutTokenDetails.ShowAt(TokenPeakMeterContainer, options);
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"ShowTokenFlyout Error: {ex.Message}");
        }
    }

    private void BtnTokenFlyoutContext_Click(object sender, RoutedEventArgs e)
    {
        FlyoutTokenDetails?.Hide();
        if (ActiveTerminal?.ConPTYTerm != null)
        {
            ActiveTerminal.ConPTYTerm.WriteToTerm("/context\r");
            ActiveTerminal.Focus(FocusState.Programmatic);
        }
    }

    private void BtnTokenFlyoutCompact_Click(object sender, RoutedEventArgs e)
    {
        FlyoutTokenDetails?.Hide();
        if (ActiveTerminal?.ConPTYTerm != null)
        {
            ActiveTerminal.ConPTYTerm.WriteToTerm("/compact\r");
            ActiveTerminal.Focus(FocusState.Programmatic);
        }
    }

    private async void BtnTokenFlyoutRefresh_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var activeSession = _terminalSessions.FirstOrDefault(t => t.Id == _activeTerminalId);
            if (activeSession != null && !string.IsNullOrEmpty(activeSession.ConversationId))
            {
                string brainPath = ResolveActiveTranscriptPath(activeSession.ConversationId);
                _transcriptTokensCache.TryRemove(brainPath, out _);
                await RefreshTranscriptTokensAsync(brainPath);
                UpdateTokenPeakMeter(isSending: false, forceFlyoutUpdate: true);
            }
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"BtnTokenFlyoutRefresh_Click Error: {ex.Message}");
        }
    }

    private void InitializeTokenPeakMeterFlyout()
    {
        if (TokenPeakMeterContainer == null || TokenPeakMeterContainer.ContextFlyout != null) return;

        var flyout = new MenuFlyout { MenuFlyoutPresenterStyle = (Microsoft.UI.Xaml.Style)Application.Current.Resources["AgyMenuFlyoutPresenterStyle"] };

        var itemContext = new MenuFlyoutItem
        {
            Text = "/context im Terminal öffnen (TUI-Inspektion)",
            Icon = new FontIcon { Glyph = "\uE9D9" }
        };
        itemContext.Click += (s, e) =>
        {
            if (ActiveTerminal?.ConPTYTerm != null)
            {
                ActiveTerminal.ConPTYTerm.WriteToTerm("/context\r");
                ActiveTerminal.Focus(FocusState.Programmatic);
            }
        };

        var itemCompact = new MenuFlyoutItem
        {
            Text = "/compact im Terminal ausführen (Kontext komprimieren)",
            Icon = new FontIcon { Glyph = "\uE749" }
        };
        itemCompact.Click += (s, e) =>
        {
            if (ActiveTerminal?.ConPTYTerm != null)
            {
                ActiveTerminal.ConPTYTerm.WriteToTerm("/compact\r");
                ActiveTerminal.Focus(FocusState.Programmatic);
            }
        };

        var itemRefresh = new MenuFlyoutItem
        {
            Text = "Token-Zähler neu einlesen",
            Icon = new FontIcon { Glyph = "\uE72C" }
        };
        itemRefresh.Click += async (s, e) =>
        {
            var activeSession = _terminalSessions.FirstOrDefault(t => t.Id == _activeTerminalId);
            if (activeSession != null && !string.IsNullOrEmpty(activeSession.ConversationId))
            {
                string brainPath = ResolveActiveTranscriptPath(activeSession.ConversationId);
                _transcriptTokensCache.TryRemove(brainPath, out _);
                await RefreshTranscriptTokensAsync(brainPath);
            }
        };

        flyout.Items.Add(itemContext);
        flyout.Items.Add(itemCompact);
        flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(itemRefresh);

        TokenPeakMeterContainer.ContextFlyout = flyout;
    }

    private void UpdateChatInputPulse(bool? isEmptyOverride = null)
    {
        bool isEmpty = isEmptyOverride ?? string.IsNullOrWhiteSpace(TxtChatInput?.Text);
        if (isEmpty)
        {
            if (!_isPulseActive)
            {
                if (ChatInputPulseBorder.Resources.TryGetValue("ChatInputPulseStoryboard", out object storyboardObj) && storyboardObj is Microsoft.UI.Xaml.Media.Animation.Storyboard storyboard)
                {
                    ChatInputPulseBorder.Visibility = Visibility.Visible;
                    storyboard.Begin();
                    _isPulseActive = true;
                }
            }
        }
        else
        {
            if (_isPulseActive)
            {
                if (ChatInputPulseBorder.Resources.TryGetValue("ChatInputPulseStoryboard", out object storyboardObj) && storyboardObj is Microsoft.UI.Xaml.Media.Animation.Storyboard storyboard)
                {
                    storyboard.Stop();
                    ChatInputPulseBorder.Visibility = Visibility.Collapsed;
                    _isPulseActive = false;
                }
            }
        }
    }

    private void TxtChatInput_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            if (!string.IsNullOrEmpty(_currentRecommendedModelSlug))
            {
                HideOneClickGoBar();
            }
            return;
        }

        if (e.Key == VirtualKey.F5)
        {
            e.Handled = true;
            ToggleVoiceDictation();
            return;
        }

        if (e.Key == VirtualKey.Up && TxtChatInput != null)
        {
            string currentText = TxtChatInput.Text ?? string.Empty;
            bool isInputEmpty = string.IsNullOrWhiteSpace(currentText);
            if ((isInputEmpty || _promptHistoryCursor >= 0) && _dispatchedPromptHistory.Count > 0)
            {
                e.Handled = true;
                if (_promptHistoryCursor < 0)
                {
                    _promptHistoryLiveStash = currentText;
                    _promptHistoryCursor = _dispatchedPromptHistory.Count - 1;
                }
                else if (_promptHistoryCursor > 0)
                {
                    _promptHistoryCursor--;
                }

                string recalled = _dispatchedPromptHistory[_promptHistoryCursor];
                _isRecallingPromptHistory = true;
                try
                {
                    TxtChatInput.Text = recalled;
                    TxtChatInput.SelectionStart = recalled.Length;
                }
                finally
                {
                    _isRecallingPromptHistory = false;
                }
                return;
            }
        }

        if (e.Key == VirtualKey.Down && TxtChatInput != null && _promptHistoryCursor >= 0)
        {
            e.Handled = true;
            string nextText;
            if (_promptHistoryCursor < _dispatchedPromptHistory.Count - 1)
            {
                _promptHistoryCursor++;
                nextText = _dispatchedPromptHistory[_promptHistoryCursor];
            }
            else
            {
                _promptHistoryCursor = -1;
                nextText = _promptHistoryLiveStash;
            }

            _isRecallingPromptHistory = true;
            try
            {
                TxtChatInput.Text = nextText;
                TxtChatInput.SelectionStart = nextText.Length;
            }
            finally
            {
                _isRecallingPromptHistory = false;
            }
            return;
        }

        if (e.Key == VirtualKey.Enter)
        {
            var shiftState = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift);
            bool isShiftPressed = shiftState.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

            if (isShiftPressed)
            {
                if (TxtChatInput != null)
                {
                    TxtChatInput.SelectedText = "\r\n";
                }
                e.Handled = true;
            }
            else
            {
                e.Handled = true;
                if (_enterKeyDownTime == DateTime.MinValue)
                {
                    _enterKeyDownTime = DateTime.Now;
                    StartLongPressTimer();
                }
            }
        }
    }

    private void TxtChatInput_KeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            var shiftState = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift);
            bool isShiftPressed = shiftState.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

            if (!isShiftPressed && _enterKeyDownTime != DateTime.MinValue)
            {
                e.Handled = true;
                double elapsedMs = (DateTime.Now - _enterKeyDownTime).TotalMilliseconds;
                _enterKeyDownTime = DateTime.MinValue;

                bool isLongPress = elapsedMs >= 600 || _isLongPressThresholdReached;
                StopLongPressTimer();
                HideOneClickGoBar();
                SendPromptToTerminal(isLongPress);
            }
        }
    }

    private void BtnSendMessage_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is UIElement el && !e.GetCurrentPoint(el).Properties.IsLeftButtonPressed)
        {
            return;
        }
        _sendBtnPointerDownTime = DateTime.Now;
        StartLongPressTimer();
    }

    private void BtnSendMessage_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
    }

    private void BtnSendMessage_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        StopLongPressTimer();
        _sendBtnPointerDownTime = DateTime.MinValue;
    }

    private void BtnVoice_Click(object sender, RoutedEventArgs e)
    {
        TelemetryLogger.Log($"[Click Trace] {nameof(BtnVoice_Click)} triggered.");
        ToggleVoiceDictation();
    }

    public void ToggleVoiceDictation()
    {
        try
        {
            if (ActiveTerminal == null || ActiveTerminal.ConPTYTerm == null)
            {
                ShowNotice("Kein Terminal aktiv", "Bitte öffne oder wähle zuerst einen aktiven Chat aus.", InfoBarSeverity.Warning);
                return;
            }

            _isVoiceRecordingActive = !_isVoiceRecordingActive;
            if (_isVoiceRecordingActive)
            {
                _voiceStartTime = DateTime.Now;
                _isVoicePendingInTerminal = true;
                UpdateVoiceButtonState(true);
                ActiveTerminal.ConPTYTerm.WriteToTerm("/voice\r");
                FocusTerminalAndSetUserPause();
                TelemetryLogger.Log("[Voice] /voice sent to terminal to start dictation. Active state: True");
            }
            else
            {
                UpdateVoiceButtonState(false);
                _voiceStopTime = DateTime.Now;
                _lastVoiceCalculatedWaitMs = CalculateVoiceTranscriptionWaitMs();
                // Beim manuellen Stoppen niemals '/voice\r' senden, da dies bei bereits vorhandenem
                // transkribiertem Text '/voice' an den Satz anhängen würde. Stattdessen das native F5-Steuersignal (\x1b[15~) nutzen.
                ActiveTerminal.ConPTYTerm.WriteToTerm("\x1b[15~");
                FocusTerminalAndSetUserPause();
                TelemetryLogger.Log("[Voice] F5 (\\x1b[15~) sent to terminal to stop dictation cleanly. Active state: False");
            }
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[Voice ERROR] {ex.Message}");
        }
    }

    private void UpdateVoiceButtonState(bool isRecording, bool isFinalizing = false)
    {
        if (BtnVoice == null) return;

        if (isRecording)
        {
            BtnVoice.Background = (Brush)Application.Current.Resources["AgyCategoryRose"];
            BtnVoice.BorderBrush = (Brush)Application.Current.Resources["AgyCategoryRose"];
            if (IconVoice != null)
            {
                IconVoice.Source = CreateHighResSvg("ms-appx:///Assets/Icons/mic-white.svg");
            }
            ToolTipService.SetToolTip(BtnVoice, "Sprachaufnahme aktiv! Enter oder F5 drücken zum Beenden & Absenden.");
        }
        else if (isFinalizing)
        {
            BtnVoice.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(180, 245, 158, 11));
            BtnVoice.BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 251, 191, 36));
            if (IconVoice != null)
            {
                IconVoice.Source = CreateHighResSvg("ms-appx:///Assets/Icons/mic-white.svg");
            }
            ToolTipService.SetToolTip(BtnVoice, "Sprachtranskription wird im Terminal abgeschlossen und automatisch abgesendet...");
        }
        else
        {
            BtnVoice.Background = (Brush)Application.Current.Resources["AgyCardBg"];
            BtnVoice.BorderBrush = (Brush)Application.Current.Resources["AgyBorderDefault"];
            if (IconVoice != null)
            {
                IconVoice.Source = CreateHighResSvg("ms-appx:///Assets/Icons/mic.svg");
            }
            ToolTipService.SetToolTip(BtnVoice, "Sprach-Diktat (F5 oder /voice)");
        }
    }

    /// <summary>
    /// Synchronisiert das Beenden der Sprachaufnahme deterministisch mit der internen State-Machine
    /// von agy.exe (AudioModel.Banner @ 0x142f3f820 &amp; finishAudio @ 0x142f3fe80):
    /// - Phase 1: "Connecting..." (esc to cancel)
    /// - Phase 2: "Recording" (enter or f5 to finish · esc to discard)
    /// - Phase 3: "Finishing up..." (enter or f5 to insert what you have · esc to discard)
    /// - Phase 0: Inaktiv / Committed (Text steht in EditArea)
    ///
    /// Statt passiv im 10-Sekunden-Flush-Timeout von finishAudio zu verharren, nutzt diese Logik
    /// den nativen "insert what you have"-Mechanismus von AudioModel.HandleKey in agy.exe:
    /// Sobald Phase 3 erkannt wird und das Transkript stabil ist (letzte Wörter empfangen),
    /// sendet das Dashboard aktiv ein Commit-Signal ('\r'), wodurch die CLI die Transkription
    /// ohne Verzögerung (< 100 ms) in die EditArea übernimmt und Phase 0 freigibt.
    /// </summary>
    private async Task WaitForVoiceTranscriptionToFinishAsync(dynamic conPty, bool wasVoiceRecording, int fallbackWaitMs)
    {
        try
        {
            object? conPtyObj = (object?)conPty;
            int prePhase = Helpers.TerminalBufferManager.GetTerminalVoiceBannerPhase(conPtyObj);
            int initialLen = Helpers.TerminalBufferManager.GetOutputLogLength(conPtyObj);

            if (wasVoiceRecording)
            {
                if (prePhase == 1 || prePhase == 2 || prePhase == 0)
                {
                    // Sende F5 (\x1b[15~), um State 2 (Recording) regulär in State 3 (Finishing up...) zu überführen.
                    // Falls prePhase bereits 3 ("Finishing up...") ist, KEIN weiteres F5 senden.
                    conPty.WriteToTerm("\x1b[15~");
                    TelemetryLogger.Log($"[Voice] Dispatched F5 (\\x1b[15~) to stop recording in CLI (prePhase={prePhase}, fallbackWait={fallbackWaitMs}ms).");
                }
                else
                {
                    TelemetryLogger.Log($"[Voice] CLI already in phase {prePhase} ('Finishing up...'). Skipping duplicate F5.");
                }
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var phase3Sw = new System.Diagnostics.Stopwatch();
            var commitSw = new System.Diagnostics.Stopwatch();
            int lastPhase3Len = initialLen;
            long lastLenChangeMs = 0;
            bool commitSignalSent = false;
            bool sawPhase3 = prePhase == 3;
            int lastLoggedPhase = prePhase;

            // Durch die aktive Commit-Beschleunigung via '\r' in Phase 3 wird Phase 0 in der Regel
            // nach 400-800 ms erreicht. Max-Timeout als Sicherheitsnetz drastisch reduzieren.
            int maxTimeoutMs = Math.Clamp(Math.Max(fallbackWaitMs + 1000, 4000), 2500, 8000);

            while (sw.ElapsedMilliseconds < maxTimeoutMs)
            {
                await Task.Delay(40);

                int phase = Helpers.TerminalBufferManager.GetTerminalVoiceBannerPhase(conPtyObj);
                int curLen = Helpers.TerminalBufferManager.GetOutputLogLength(conPtyObj);

                if (phase != lastLoggedPhase)
                {
                    TelemetryLogger.Log($"[Voice] AudioModel banner phase transition: {lastLoggedPhase} -> {phase} at {sw.ElapsedMilliseconds}ms (lenDelta={curLen - initialLen}).");
                    lastLoggedPhase = phase;
                }

                // Solange "Recording" (2) oder "Connecting..." (1) noch sichtbar ist:
                // Kurz warten, bis die TUI auf das F5-Signal reagiert hat (bis ~550 ms).
                if (phase == 1 || phase == 2)
                {
                    if (wasVoiceRecording && sw.ElapsedMilliseconds >= 550 && sw.ElapsedMilliseconds < 650)
                    {
                        // Sicherheits-Retry falls das erste F5 verschluckt wurde, während noch "Recording" aktiv ist
                        conPty.WriteToTerm("\x1b[15~");
                        TelemetryLogger.Log("[Voice] Still in Recording phase after 550ms; re-sent F5 (\\x1b[15~).");
                    }
                    continue;
                }

                // Phase 3: "Finishing up... enter or f5 to insert what you have"
                if (phase == 3)
                {
                    sawPhase3 = true;
                    if (!phase3Sw.IsRunning)
                    {
                        phase3Sw.Start();
                        lastPhase3Len = curLen;
                        lastLenChangeMs = phase3Sw.ElapsedMilliseconds;
                    }
                    else if (curLen != lastPhase3Len)
                    {
                        lastPhase3Len = curLen;
                        lastLenChangeMs = phase3Sw.ElapsedMilliseconds;
                    }

                    long phase3Ms = phase3Sw.ElapsedMilliseconds;
                    long stableMs = phase3Ms - lastLenChangeMs;

                    if (!commitSignalSent)
                    {
                        // Warte, bis die letzten Wörter vom Google Streaming-Server empfangen wurden:
                        // - Bei aktiver Aufnahme (wasVoiceRecording): mind. 320ms in Phase 3 und mind. 160ms stabil (oder Obergrenze 750ms)
                        // - Bei bereits zuvor gestoppter Aufnahme (!wasVoiceRecording): mind. 120ms in Phase 3 und mind. 80ms stabil (oder 350ms)
                        bool isStabilized = wasVoiceRecording
                            ? (phase3Ms >= 320 && stableMs >= 160) || phase3Ms >= 750
                            : (phase3Ms >= 120 && stableMs >= 80) || phase3Ms >= 350;

                        if (isStabilized)
                        {
                            // Sende das native Commit-Signal '\r' an AudioModel.HandleKey in agy.exe
                            // agy.exe führt sofort finishAudio() und writeDictation(..., commit=true) aus und wechselt nach State 0 ("committed").
                            conPty.WriteToTerm("\r");
                            commitSignalSent = true;
                            commitSw.Restart();
                            TelemetryLogger.Log($"[Voice] Phase 3 stabilized after {phase3Ms}ms (stable for {stableMs}ms, curLen={curLen}). Sent \\r commit signal to CLI.");
                        }
                    }
                    else
                    {
                        // Sicherheits-Nachsendung falls das Signal nach 450ms nicht gegriffen hat
                        if (commitSw.ElapsedMilliseconds >= 450 && sw.ElapsedMilliseconds < maxTimeoutMs - 500)
                        {
                            conPty.WriteToTerm("\r");
                            commitSw.Restart();
                            TelemetryLogger.Log("[Voice] Still in Phase 3 after 450ms; re-sent \\r commit signal.");
                        }
                    }
                    continue;
                }

                // phase == 0: Weder "Recording" noch "Finishing up..." ist im aktuellen Frame sichtbar!
                if (phase == 0)
                {
                    // Fall A: Phase 3 wurde zuvor durchlaufen oder Commit-Signal wurde gesendet -> Transkription fertig!
                    if (commitSignalSent || sawPhase3)
                    {
                        // Kurze Beruhigungszeit (60ms), damit BubbleTea das gerenderte Transkript
                        // im EditArea-Widget platziert hat, bevor wir zurückkehren.
                        await Task.Delay(60);
                        int phaseAfterSettle = Helpers.TerminalBufferManager.GetTerminalVoiceBannerPhase(conPtyObj);
                        int lenAfterSettle = Helpers.TerminalBufferManager.GetOutputLogLength(conPtyObj);

                        if (phaseAfterSettle == 0)
                        {
                            TelemetryLogger.Log($"[Voice] Fast transcription finalized & settled in EditArea after {sw.ElapsedMilliseconds}ms (commitSignalSent={commitSignalSent}, lenDelta={lenAfterSettle - initialLen}).");
                            return;
                        }
                    }
                    // Fall B: Aufnahme war bereits vor Drücken von Enter gestoppt und Phase war von Beginn an 0
                    else if (!wasVoiceRecording && prePhase == 0 && sw.ElapsedMilliseconds >= 120)
                    {
                        TelemetryLogger.Log($"[Voice] Fast wait completed at {sw.ElapsedMilliseconds}ms (recording was already stopped before enter).");
                        return;
                    }
                    // Fall C: Bei aktiver Aufnahme (wasVoiceRecording) mindestens 550ms abwarten, ob noch State 2 oder 3 gerendert wird
                    else if (sw.ElapsedMilliseconds >= 550)
                    {
                        TelemetryLogger.Log($"[Voice] Fast wait completed at {sw.ElapsedMilliseconds}ms (phase remained 0 after F5).");
                        return;
                    }
                }

                // Fallback für den Fall, dass der ConPTY-Puffer keine Banner-Strings enthielt:
                if (phase == 0 && sw.ElapsedMilliseconds >= Math.Max(500, fallbackWaitMs))
                {
                    TelemetryLogger.Log($"[Voice] Fallback wait completed after {sw.ElapsedMilliseconds}ms in phase 0.");
                    return;
                }
            }

            TelemetryLogger.Log($"[Voice] Max wait timeout ({maxTimeoutMs}ms) reached (lastPhase={lastLoggedPhase}, commitSignalSent={commitSignalSent}). Proceeding with dispatch.");
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[Voice Wait ERROR] {ex.Message}");
            if (fallbackWaitMs > 0)
            {
                await Task.Delay(fallbackWaitMs);
            }
        }
    }

    /// <summary>
    /// Berechnet die robuste Wartezeit für die Sprachtranskription anhand der tatsächlichen Aufnahmedauer.
    /// Je länger gesprochen wurde, desto größer ist die Audiodatei und desto länger benötigt Whisper/GenAI.
    /// Skaliert sauber auch bei langen Aufnahmen (1–3 Minuten) mit ausreichend Puffer für Upload und Inferenz.
    /// </summary>
    private int CalculateVoiceTranscriptionWaitMs()
    {
        double recordSec = _voiceStartTime != DateTime.MinValue ? (DateTime.Now - _voiceStartTime).TotalSeconds : 5.0;
        _voiceStartTime = DateTime.MinValue;
        // Basis: 1300 ms Mindestwartezeit + 90 ms pro Sekunde Aufnahme, begrenzt auf 1300 bis 25000 ms (25s)
        int waitMs = (int)Math.Clamp(1300 + (recordSec * 90), 1300, 25000);
        TelemetryLogger.Log($"[Voice] Calculated adaptive wait time: {waitMs}ms (based on {recordSec:F1}s recording duration).");
        return waitMs;
    }

    public void HandleVoiceSubmissionOnEnter()
    {
        if (!_isVoiceRecordingActive && !_isVoicePendingInTerminal) return;

        var currentFocused = FocusManager.GetFocusedElement(this.Content?.XamlRoot);
        if (object.ReferenceEquals(currentFocused, TxtChatInput))
        {
            // Focus ist bereits im Eingabefeld; TxtChatInput_KeyUp bzw. SendPromptToTerminal wickelt das Senden ab.
            return;
        }

        if (System.Threading.Interlocked.CompareExchange(ref _isVoiceSubmitting, 1, 0) != 0)
        {
            return;
        }

        try
        {
            TelemetryLogger.Log("[Voice] Enter pressed during voice dictation (terminal/global): delegating to SendPromptToTerminal.");
            SendPromptToTerminal(false);
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[Voice ERROR] Failed to delegate voice prompt to SendPromptToTerminal: {ex.Message}");
        }
        finally
        {
            System.Threading.Interlocked.Exchange(ref _isVoiceSubmitting, 0);
        }
    }

    private void BtnSendMessage_Click(object sender, RoutedEventArgs e)
    {
        TelemetryLogger.Log($"[Click Trace] {nameof(BtnSendMessage_Click)} triggered.");
        double elapsedMs = _sendBtnPointerDownTime != DateTime.MinValue ? (DateTime.Now - _sendBtnPointerDownTime).TotalMilliseconds : 0;
        _sendBtnPointerDownTime = DateTime.MinValue;

        bool isLongPress = elapsedMs >= 600 || _isLongPressThresholdReached;
        StopLongPressTimer();
        HideOneClickGoBar();
        SendPromptToTerminal(isLongPress);
    }

    private void BtnSendMessage_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        TelemetryLogger.Log($"[Click Trace] {nameof(BtnSendMessage_RightTapped)} triggered (One-Shot Model & Effort Flyout).");
        e.Handled = true;
        _sendBtnPointerDownTime = DateTime.MinValue;
        StopLongPressTimer();
        ShowOneShotSendFlyout();
    }

    private void StartLongPressTimer()
    {
        _isLongPressThresholdReached = false;
        _pressStartTime = DateTime.Now;

        var magentaBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 236, 72, 153));
        var blueBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 59, 130, 246));
        var activeBrush = (_longPressTarget == "web-research" || _longPressTarget == "subagent") ? magentaBrush : blueBrush;

        if (ActionBarProgressBar != null)
        {
            ActionBarProgressBar.Width = 0;
            ActionBarProgressBar.Background = activeBrush;
        }

        if (_progressAnimationTimer == null)
        {
            _progressAnimationTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _progressAnimationTimer.Tick += (s, e) =>
            {
                if (_pressStartTime == DateTime.MinValue) return;
                double elapsed = (DateTime.Now - _pressStartTime).TotalMilliseconds;
                double progress = Math.Clamp(elapsed / 600.0, 0.0, 1.0);

                if (ActionBarProgressBar != null)
                {
                    double fullWidth = Math.Max(this.Content?.XamlRoot?.Size.Width ?? 800, 400);
                    ActionBarProgressBar.Width = progress * fullWidth;
                }

                if (progress >= 1.0)
                {
                    _progressAnimationTimer?.Stop();
                }
            };
        }
        _progressAnimationTimer.Stop();
        _progressAnimationTimer.Start();

        if (_longPressTimer == null)
        {
            _longPressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
            _longPressTimer.Tick += (s, e) =>
            {
                _longPressTimer?.Stop();
                _isLongPressThresholdReached = true;
                OnLongPressThresholdReached();
            };
        }
        _longPressTimer.Stop();
        _longPressTimer.Start();
    }

    private void StopLongPressTimer()
    {
        _pressStartTime = DateTime.MinValue;
        _longPressTimer?.Stop();
        _progressAnimationTimer?.Stop();

        if (ActionBarProgressBar != null)
        {
            ActionBarProgressBar.Width = 0;
        }

        if (BtnSendMessage != null)
        {
            BtnSendMessage.Background = (Brush)Application.Current.Resources["AgyAccent"];
        }
    }

    private void OnLongPressThresholdReached()
    {
        var magentaBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 236, 72, 153));
        var blueBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 37, 99, 235));
        var activeBrush = (_longPressTarget == "web-research" || _longPressTarget == "subagent") ? magentaBrush : blueBrush;

        if (ActionBarProgressBar != null)
        {
            double fullWidth = Math.Max(this.Content.XamlRoot?.Size.Width ?? 800, 400);
            ActionBarProgressBar.Width = fullWidth;
            ActionBarProgressBar.Background = activeBrush;
        }

        if (BtnSendMessage != null)
        {
            BtnSendMessage.Background = activeBrush;
        }
    }

    private void FocusTerminalAndSetUserPause()
    {

        if (ActiveTerminal != null)
        {
            ActiveTerminal.Focus(FocusState.Programmatic);
        }
    }


    private void BtnModelSelect_Click(object sender, RoutedEventArgs e)
    {
        TelemetryLogger.Log($"[Click Trace] {nameof(BtnModelSelect_Click)} triggered.");
        try
        {
            var activeSession = GetActiveTerminalSession();
            if (activeSession?.AgentType == "clawcode")
            {
                _ = ShowModelPickerPanel();
            }
            else
            {
                ShowQuickModelSelectFlyout();
            }
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"BtnModelSelect_Click Error: {ex.Message}");
        }
    }

    private void BtnModelSelect_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        TelemetryLogger.Log($"[RightClick Trace] {nameof(BtnModelSelect_RightTapped)} triggered.");
        e.Handled = true;
        try
        {
            var activeSession = GetActiveTerminalSession();
            if (activeSession?.AgentType == "clawcode")
            {
                _ = ShowModelPickerPanel();
                return;
            }

            string effectiveModel = !string.IsNullOrWhiteSpace(_currentModelId) ? _currentModelId : LoadAgyModelFromSettings();
            string curBase = NormalizeModelBaseKey(effectiveModel);
            string curEffort = ExtractEffortLevel(effectiveModel);
            string nextBase = string.Equals(curBase, "gemini-4-argon", StringComparison.OrdinalIgnoreCase)
                ? "gemini-3-8-flash"
                : "gemini-4-argon";

            ApplyQuickAgyModelAndEffort(nextBase, curEffort, closeFlyout: true);
            ShowNotice("Modell gewechselt", $"Aktiv: {FormatAgySettingsModelLabel(nextBase, curEffort)}", InfoBarSeverity.Informational);
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"BtnModelSelect_RightTapped Error: {ex.Message}");
        }
    }

    private void BtnGitStatusBadge_Click(object sender, RoutedEventArgs e)
    {
        TelemetryLogger.Log($"[Click Trace] {nameof(BtnGitStatusBadge_Click)} triggered.");
        if (TabGitBtn != null)
        {
            TabNav_Click(TabGitBtn, new RoutedEventArgs());
        }
    }

    private async void BtnProtocolBadge_Click(object sender, RoutedEventArgs e)
    {
        TelemetryLogger.Log($"[Click Trace] {nameof(BtnProtocolBadge_Click)} triggered.");
        var focus = GetActiveTerminalProjectFocus();
        if (!string.IsNullOrWhiteSpace(focus.ProjectPath))
        {
            string filePath = Path.Combine(focus.ProjectPath, "docs", "protocol.md");
            if (!File.Exists(filePath))
            {
                filePath = Path.Combine(focus.ProjectPath, "docs", "protokoll.md");
            }
            if (!File.Exists(filePath))
            {
                try
                {
                    filePath = Path.Combine(focus.ProjectPath, "docs", "protocol.md");
                    string? dir = Path.GetDirectoryName(filePath);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                    string targetProjName = focus.ProjectName ?? Path.GetFileName(focus.ProjectPath);
                    await File.WriteAllTextAsync(filePath, $"# Protokoll ({targetProjName})\n\n- [{DateTime.Now:yyyy-MM-dd HH:mm}] Initiales Protokoll erstellt.\n");
                    UpdateStatusBadges(immediate: true);
                }
                catch { }
            }

            if (File.Exists(filePath))
            {
                OpenFileInEditor(filePath);
            }
            else
            {
                ShowNotice("Datei nicht gefunden", $"Protokoll nicht gefunden: {filePath}", InfoBarSeverity.Warning);
            }
        }
    }

    private async void BtnKnowledgeBadge_Click(object sender, RoutedEventArgs e)
    {
        TelemetryLogger.Log($"[Click Trace] {nameof(BtnKnowledgeBadge_Click)} triggered.");
        var focus = GetActiveTerminalProjectFocus();
        if (!string.IsNullOrWhiteSpace(focus.ProjectPath))
        {
            string filePath = Path.Combine(focus.ProjectPath, "docs", "knowledge.md");
            if (!File.Exists(filePath))
            {
                try
                {
                    string? dir = Path.GetDirectoryName(filePath);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                    string targetProjName = focus.ProjectName ?? Path.GetFileName(focus.ProjectPath);
                    await File.WriteAllTextAsync(filePath, $"# Wissensdatenbank ({targetProjName})\n\n- [{DateTime.Now:yyyy-MM-dd HH:mm}] Wissensdatenbank initialisiert.\n");
                    UpdateStatusBadges(immediate: true);
                }
                catch { }
            }

            if (File.Exists(filePath))
            {
                OpenFileInEditor(filePath);
            }
            else
            {
                ShowNotice("Datei nicht gefunden", $"Wissensdatenbank nicht gefunden: {filePath}", InfoBarSeverity.Warning);
            }
        }
    }
}

