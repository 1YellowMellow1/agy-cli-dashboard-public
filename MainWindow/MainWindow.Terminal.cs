using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Windows.System;
using Windows.ApplicationModel.DataTransfer;

namespace AgyCliDashboard;

public sealed partial class MainWindow : Window
{
    public const int MaxTerminalTabs = 20;

    private readonly Dictionary<string, List<Action>> _terminalEventUnsubscribers = new();

    private bool _isRestoringSessions = false;
    private bool _isSessionsRestored = false;

    private void RestoreSavedSessions()
    {
        if (!_uiStates.RestoreOpenSessionsOnStartup || _uiStates.OpenSessions == null || _uiStates.OpenSessions.Count == 0)
        {
            _isSessionsRestored = true;
            var initialTerm = CreateNewTerminalSession("Neuer Chat");
            _activeTerminalId = initialTerm.Id;
            _initialTerminalId = initialTerm.Id;
            SwitchToTerminalTab(initialTerm.Id);
            return;
        }

        string userBrainDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity-cli", "brain");
        string baseFolder = !string.IsNullOrWhiteSpace(_projectSettings?.BaseFolder) ? _projectSettings.BaseFolder : ProjectSettingsData.GetDefaultBaseFolder();

        string? activeSessionIdToFocus = null;
        int restoredCount = 0;

        _isRestoringSessions = true;
        try
        {
            var primarySavedSession = _uiStates.OpenSessions.FirstOrDefault(s => s.IsActive || (!string.IsNullOrEmpty(_uiStates.LastActiveConversationId) && string.Equals(s.ConversationId, _uiStates.LastActiveConversationId, StringComparison.OrdinalIgnoreCase))) ?? _uiStates.OpenSessions.FirstOrDefault();
            foreach (var savedState in _uiStates.OpenSessions)
            {
                if (string.IsNullOrWhiteSpace(savedState.ConversationId)) continue;

                if (_terminalSessions.Any(t => string.Equals(t.ConversationId, savedState.ConversationId, StringComparison.OrdinalIgnoreCase)))
                {
                    TelemetryLogger.Log($"[RestoreSession] Conversation already open, skipping duplicate: {savedState.ConversationId}");
                    continue;
                }

                string chatFolder = Path.Combine(userBrainDir, savedState.ConversationId);
                if (!Directory.Exists(chatFolder))
                {
                    TelemetryLogger.Log($"[RestoreSession] Conversation folder not found, skipping: {savedState.ConversationId}");
                    continue;
                }

                if (_terminalSessions.Count >= MaxTerminalTabs)
                {
                    TelemetryLogger.Log($"[RestoreSession] Max terminal tabs reached ({MaxTerminalTabs}), stopping restore.");
                    break;
                }

                try
                {
                    string projName = savedState.ProjectName;
                    string projPath = savedState.ProjectPath;
                    if (string.IsNullOrWhiteSpace(projPath) || !Directory.Exists(projPath))
                    {
                        projName = "Globaler Fokus";
                        projPath = baseFolder;
                    }

                    string agentType = string.Equals(savedState.AgentType, "clawcode", StringComparison.OrdinalIgnoreCase) ? "clawcode" : "agy";
                    string title = savedState.Title?.Trim() ?? "Chat";
                    if (string.Equals(title, "Neuer Chat", StringComparison.OrdinalIgnoreCase))
                    {
                        title = "Chat";
                    }

                    if (title.StartsWith("\U0001F680")) title = title.Substring("\U0001F680".Length).TrimStart();
                    if (title.StartsWith("\U0001F980")) title = title.Substring("\U0001F980".Length).TrimStart();

                    string? customCmd = null;
                    if (agentType == "clawcode")
                    {
                        if (TryBuildClawCodeStartupCommand(savedState.ConversationId, projPath, ref title, out string? clawStartupCmd, out _))
                        {
                            customCmd = clawStartupCmd;
                        }
                        else
                        {
                            agentType = "agy";
                            title = $"\U0001F680 {title}";
                        }
                    }
                    else
                    {
                        title = $"\U0001F680 {title}";
                    }

                    bool isTargetActive = (savedState == primarySavedSession);
                    bool isLazy = !isTargetActive;
                    var session = CreateNewTerminalSession(title, savedState.ConversationId, customCmd, projectName: projName, projectPath: projPath, isLazy: isLazy);
                    session.ConversationId = savedState.ConversationId;
                    session.AgentType = agentType;
                    session.IsUsed = true;
                    session.HasPromptBeenDispatched = true;
                    session.IsAutoReflexionEnabled = savedState.IsAutoReflexionEnabled;
                    session.IsTicketSession = savedState.IsTicketSession;
                    if (!string.IsNullOrEmpty(session.ConversationId))
                    {
                        SaveChatAutoReflexion(session.ConversationId, session.IsAutoReflexionEnabled);
                    }

                    restoredCount++;

                    if (isTargetActive)
                    {
                        activeSessionIdToFocus = session.Id;
                    }
                }
                catch (Exception ex)
                {
                    TelemetryLogger.Log($"[RestoreSession] Error restoring chat '{savedState.ConversationId}': {ex.Message}");
                }
            }
        }
        finally
        {
            _isRestoringSessions = false;
        }

        _isSessionsRestored = true;

        if (restoredCount == 0 || _terminalSessions.Count == 0)
        {
            var initialTerm = CreateNewTerminalSession("Neuer Chat");
            _activeTerminalId = initialTerm.Id;
            _initialTerminalId = initialTerm.Id;
            SwitchToTerminalTab(initialTerm.Id);
        }
        else
        {
            _initialTerminalId = null;
            string targetId = activeSessionIdToFocus ?? _terminalSessions.Last().Id;
            SwitchToTerminalTab(targetId);
        }
    }

    private TerminalTabSession CreateNewTerminalSession(string title, string? conversationId = null, string? customStartupCommand = null, string? projectName = null, string? projectPath = null, bool isLazy = false)
    {
        return CreateTerminalSessionInternal(title, conversationId, customStartupCommand, projectName, projectPath, isLazy);
    }

    private TerminalTabSession CreateTerminalSessionInternal(string title, string? conversationId, string? customStartupCommand, string? projectName, string? projectPath, bool isLazy = false)
    {
        TelemetryLogger.Log($"[Terminal Trace] Creating terminal session: '{title}', ConvId: '{conversationId}', Custom: {customStartupCommand != null}");

        // Vorab-Schutz: Wenn bereits ein Tab für diesen Chat offen ist, diesen aktivieren statt duplizieren
        if (!_isRestoringSessions && !string.IsNullOrEmpty(conversationId))
        {
            var existingTab = _terminalSessions.FirstOrDefault(t => t.IsUsed && string.Equals(t.ConversationId, conversationId, StringComparison.OrdinalIgnoreCase));
            if (existingTab != null)
            {
                TelemetryLogger.Log($"[Terminal] Chat '{conversationId}' already open in tab '{existingTab.Id}'. Focusing existing tab.");
                SwitchToTerminalTab(existingTab.Id);
                return existingTab;
            }
        }

        string startupCmd;
        string sessionId = Guid.NewGuid().ToString("N");

        string sessionProjName = projectName ?? string.Empty;
        string sessionProjPath = projectPath ?? string.Empty;
        string baseFolder = !string.IsNullOrWhiteSpace(_projectSettings?.BaseFolder) ? _projectSettings.BaseFolder : ProjectSettingsData.GetDefaultBaseFolder();
        string baseFolderName = Path.GetFileName(baseFolder.TrimEnd('\\', '/'));

        // 1. Falls kein Projektname übergeben wurde, aber eine conversationId vorliegt: Workspace aus Chat ermitteln
        if (string.IsNullOrEmpty(sessionProjName) && !string.IsNullOrEmpty(conversationId))
        {
            AgyChatSession? existingChat = null;
            lock (_allMasterChats)
            {
                existingChat = _allMasterChats.FirstOrDefault(c => string.Equals(c.Id, conversationId, StringComparison.OrdinalIgnoreCase));
            }
            existingChat ??= _chats.FirstOrDefault(c => string.Equals(c.Id, conversationId, StringComparison.OrdinalIgnoreCase));

            if (existingChat != null && !string.IsNullOrWhiteSpace(existingChat.Workspace))
            {
                string ws = existingChat.Workspace.Trim();
                if (ws.StartsWith("file:///", StringComparison.OrdinalIgnoreCase))
                {
                    try { ws = Uri.UnescapeDataString(new Uri(ws).LocalPath); } catch { }
                }

                if (Directory.Exists(ws) || ws.Contains('\\') || ws.Contains('/'))
                {
                    string cleanWs = ws.Replace('/', '\\').TrimEnd('\\');
                    string folderName = Path.GetFileName(cleanWs);

                    // Nur als konkretes Projekt werten, wenn es nicht der Root-Basisordner selbst ist
                    if (!string.Equals(cleanWs, baseFolder.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(folderName, baseFolderName, StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(folderName))
                    {
                        sessionProjName = folderName;
                        sessionProjPath = cleanWs;
                    }
                }
                else if (!ws.Equals("all", StringComparison.OrdinalIgnoreCase) && !ws.Contains("Global", StringComparison.OrdinalIgnoreCase))
                {
                    string candidate = Path.Combine(baseFolder, ws);
                    if (Directory.Exists(candidate))
                    {
                        sessionProjName = ws;
                        sessionProjPath = candidate;
                    }
                }
            }
        }

        // 2. Falls immer noch kein Projektname ermittelt wurde: UI-Auswahl / State heranziehen
        if (string.IsNullOrEmpty(sessionProjName))
        {
            string selectedProject = projectName ?? GetSelectedProjectName();
            if ((string.IsNullOrWhiteSpace(selectedProject) || selectedProject.Contains("Global") || selectedProject.Equals("all", StringComparison.OrdinalIgnoreCase)) &&
                !string.IsNullOrWhiteSpace(_uiStates.LastSelectedProject) && !_uiStates.LastSelectedProject.Contains("Global"))
            {
                selectedProject = _uiStates.LastSelectedProject;
            }

            bool isGlobal = string.IsNullOrWhiteSpace(selectedProject) || selectedProject.Contains("Global") || selectedProject.Equals("all", StringComparison.OrdinalIgnoreCase);
            sessionProjName = isGlobal ? "Globaler Fokus" : selectedProject;
        }

        // 3. sessionProjPath sicherstellen und validieren
        bool isGlobalProj = string.IsNullOrWhiteSpace(sessionProjName) || sessionProjName.Contains("Global", StringComparison.OrdinalIgnoreCase) || sessionProjName.Equals("all", StringComparison.OrdinalIgnoreCase) || sessionProjName.Equals("Globaler Fokus", StringComparison.OrdinalIgnoreCase);
        if (isGlobalProj)
        {
            sessionProjName = "Globaler Fokus";
            sessionProjPath = baseFolder;
        }
        else if (string.IsNullOrEmpty(sessionProjPath) || !Directory.Exists(sessionProjPath))
        {
            sessionProjPath = Path.Combine(baseFolder, sessionProjName);
        }

        // Automatische Ausfallsicherheit: Lokale .agents/hooks.json und .reflectionignore für Projekt sicherstellen
        if (!isGlobalProj && !string.IsNullOrEmpty(sessionProjPath) && Directory.Exists(sessionProjPath))
        {
            string targetPath = sessionProjPath;
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                Helpers.AutoReflectionManager.EnsureProjectHookConfigured(targetPath);
                Helpers.AutoReflectionManager.EnsureProjectIgnoreFileExists(targetPath);
            });
        }

        // 4. ConPTY Startup-Befehl generieren
        if (!string.IsNullOrEmpty(customStartupCommand))
        {
            startupCmd = customStartupCommand;
        }
        else
        {
            string agyCmd = string.IsNullOrEmpty(conversationId) ? "agy" : $"agy --conversation {conversationId}";
            if (!isGlobalProj && !string.IsNullOrEmpty(sessionProjPath) && Directory.Exists(sessionProjPath))
            {
                startupCmd = $"cmd.exe /k chcp 65001 >nul & cd /d \"{sessionProjPath}\" & cls & {agyCmd}";
            }
            else
            {
                if (Directory.Exists(baseFolder))
                    startupCmd = $"cmd.exe /k chcp 65001 >nul & cd /d \"{baseFolder}\" & cls & {agyCmd}";
                else
                    startupCmd = $"cmd.exe /k chcp 65001 >nul & cls & {agyCmd}";
            }
        }

        bool autoReflexion = GetProjectAutoReflexionDefault(sessionProjName);
        if (!string.IsNullOrEmpty(conversationId))
        {
            autoReflexion = LoadChatAutoReflexion(conversationId, sessionProjName);
        }

        var session = new TerminalTabSession
        {
            Id = sessionId,
            Title = title,
            Control = null,
            StartupCommandLine = startupCmd,
            CustomStartupCommand = customStartupCommand,
            ConversationId = conversationId,
            AgentType = customStartupCommand != null && customStartupCommand.Contains("claw") ? "clawcode" : "agy",
            ProjectName = sessionProjName,
            ProjectPath = sessionProjPath,
            IsUsed = !string.IsNullOrEmpty(conversationId) || customStartupCommand != null,
            HasPromptBeenDispatched = !string.IsNullOrEmpty(conversationId) || customStartupCommand != null,
            IsAutoReflexionEnabled = autoReflexion,
            CreatedAt = DateTime.UtcNow
        };

        _terminalSessions.Add(session);

        if (!isLazy)
        {
            InitializeTerminalControlForSession(session);
        }
        else
        {
            TelemetryLogger.Log($"[Terminal Lazy Restore] Tab placeholder created for session {sessionId} ('{title}', conv: '{conversationId}'). ConPTY process deferred until activated.");
        }

        _ = RefreshCliVersionDisplayAsync(forceRemoteCheck: false);

        return session;
    }

    private void EnsureTerminalControlInitialized(TerminalTabSession? session)
    {
        if (session == null || session.Control != null) return;
        InitializeTerminalControlForSession(session);
    }

    private void InitializeTerminalControlForSession(TerminalTabSession session)
    {
        if (session == null || session.Control != null) return;

        string startupCmd = session.StartupCommandLine ?? string.Empty;
        if (string.IsNullOrEmpty(startupCmd))
        {
            string baseFolder = !string.IsNullOrWhiteSpace(_projectSettings?.BaseFolder) ? _projectSettings.BaseFolder : ProjectSettingsData.GetDefaultBaseFolder();
            bool isGlobalProj = string.IsNullOrWhiteSpace(session.ProjectName) || session.ProjectName.Contains("Global", StringComparison.OrdinalIgnoreCase) || session.ProjectName.Equals("all", StringComparison.OrdinalIgnoreCase) || session.ProjectName.Equals("Globaler Fokus", StringComparison.OrdinalIgnoreCase);

            if (!string.IsNullOrEmpty(session.CustomStartupCommand))
            {
                startupCmd = session.CustomStartupCommand;
            }
            else
            {
                string agyCmd = string.IsNullOrEmpty(session.ConversationId) ? "agy" : $"agy --conversation {session.ConversationId}";
                if (!isGlobalProj && !string.IsNullOrEmpty(session.ProjectPath) && Directory.Exists(session.ProjectPath))
                {
                    startupCmd = $"cmd.exe /k chcp 65001 >nul & cd /d \"{session.ProjectPath}\" & cls & {agyCmd}";
                }
                else
                {
                    if (Directory.Exists(baseFolder))
                        startupCmd = $"cmd.exe /k chcp 65001 >nul & cd /d \"{baseFolder}\" & cls & {agyCmd}";
                    else
                        startupCmd = $"cmd.exe /k chcp 65001 >nul & cls & {agyCmd}";
                }
            }
            session.StartupCommandLine = startupCmd;
        }

        TelemetryLogger.Log($"[Terminal Lazy Init] Spawning ConPTY process for session {session.Id} ('{session.Title}') - Cmd: {startupCmd}");

        // AGY CLI ConPTY Umgebungsvariablen setzen (Go erwartet \"true\" bzw. bei Inaktivität gar keine Variable/null)
        Environment.SetEnvironmentVariable("AGY_CLI_DISABLE_LATEX", _projectSettings?.DisableCliLatexRendering == true ? "true" : null);
        Environment.SetEnvironmentVariable("AGY_CLI_HIDE_LOGO", _projectSettings?.HideCliLogo == true ? "true" : null);
        Environment.SetEnvironmentVariable("AGY_CLI_HIDE_ACCOUNT_INFO", _projectSettings?.HideCliAccountInfo == true ? "true" : null);

        bool isCurrentlyActive = (session.Id == _activeTerminalId);

        var termControl = new EasyWindowsTerminalControl.EasyTerminalControl
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Margin = new Thickness(0),
            StartupCommandLine = startupCmd,
            LogConPTYOutput = true,
            FontSizeWhenSettingTheme = _fontSize,
            FontFamilyWhenSettingTheme = new FontFamily("Consolas"),
            Visibility = isCurrentlyActive ? Visibility.Visible : Visibility.Collapsed,
            Width = isCurrentlyActive ? double.NaN : 0,
            Height = isCurrentlyActive ? double.NaN : 0
        };

        termControl.PreviewKeyDown += (s, e) =>
        {
            if (e.Key == VirtualKey.Enter && (_isVoiceRecordingActive || _isVoicePendingInTerminal))
            {
                e.Handled = true;
                HandleVoiceSubmissionOnEnter();
                return;
            }

            var ctrlState = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control);
            bool isCtrlDown = ctrlState.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

            if (e.Key == VirtualKey.Escape)
            {
                SetTerminalWorkingState(session.Id, false, forceReset: true);
            }
            else if (isCtrlDown && (e.Key == VirtualKey.C || e.Key == VirtualKey.Insert))
            {
                if (this.TryCopyTerminalSelection(termControl))
                {
                    e.Handled = true;
                }
                else
                {
                    // Kein Text markiert -> STRG+C dient dem Abbruch des laufenden Vorgangs
                    SetTerminalWorkingState(session.Id, false, forceReset: true);
                }
            }
            else if (e.Key != VirtualKey.Control && e.Key != VirtualKey.Shift && e.Key != VirtualKey.Menu && e.Key != VirtualKey.CapitalLock)
            {
                session.IsUsed = true;
                if (e.Key == VirtualKey.Enter)
                {
                    MarkTerminalPromptDispatched(session);
                }
                if (session.Id == _initialTerminalId)
                {
                    _initialTerminalId = null;
                }
            }
        };

        termControl.RightTapped += (s, e) =>
        {
            if (this.TryCopyTerminalSelection(termControl))
            {
                e.Handled = true;
            }
        };

        bool isUrlEventsAttached = false;
        termControl.Loaded += (s, e) =>
        {
            if (isUrlEventsAttached) return;
            isUrlEventsAttached = true;
            try
            {
                var innerTerminal = termControl.Terminal;

                if (innerTerminal != null)
                {
                    try
                    {
                        var targetObj = (object)innerTerminal;
                        var events = targetObj.GetType().GetEvents(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);

                        TelemetryLogger.Log($"[Terminal Events] Found {events.Length} events on innerTerminal: {string.Join(", ", events.Select(ev => ev.Name))}");

                        foreach (var openUrlEvt in events.Where(ev => ev.Name.IndexOf("Url", StringComparison.OrdinalIgnoreCase) >= 0 || 
                                                                     ev.Name.IndexOf("Link", StringComparison.OrdinalIgnoreCase) >= 0 || 
                                                                     ev.Name.IndexOf("Hyperlink", StringComparison.OrdinalIgnoreCase) >= 0))
                        {
                            TelemetryLogger.Log($"[Terminal Event Match] Attaching to event: {openUrlEvt.Name} on {targetObj.GetType().Name}");
                            if (openUrlEvt.EventHandlerType != null)
                            {
                                var invoke = openUrlEvt.EventHandlerType.GetMethod("Invoke");
                                if (invoke != null)
                                {
                                    var parameters = invoke.GetParameters();
                                    if (parameters.Length >= 2)
                                    {
                                        var paramExprs = parameters.Select(p => System.Linq.Expressions.Expression.Parameter(p.ParameterType, p.Name)).ToArray();
                                        Action<object, object> onUrlClicked = (sObj, aObj) =>
                                        {
                                            try
                                            {
                                                if (aObj != null)
                                                {
                                                    var props = aObj.GetType().GetProperties();
                                                    var targetProp = props.FirstOrDefault(p => p.Name.Equals("Uri", StringComparison.OrdinalIgnoreCase) || p.Name.Equals("Url", StringComparison.OrdinalIgnoreCase) || p.Name.Equals("Link", StringComparison.OrdinalIgnoreCase));
                                                    string? urlStr = targetProp?.GetValue(aObj)?.ToString();
                                                    if (!string.IsNullOrWhiteSpace(urlStr))
                                                    {
                                                        TelemetryLogger.Log($"[Terminal OpenURL] Copying link to clipboard (browser launch disabled): {urlStr}");
                                                        DispatcherQueue?.TryEnqueue(() => CopyUrlToClipboard(urlStr));
                                                    }
                                                }
                                            }
                                            catch (Exception ex)
                                            {
                                                TelemetryLogger.Log($"[Terminal OpenURL Click Exception] {ex.Message}");
                                            }
                                        };

                                        var callExpr = System.Linq.Expressions.Expression.Call(
                                             System.Linq.Expressions.Expression.Constant(onUrlClicked.Target),
                                             onUrlClicked.Method,
                                             System.Linq.Expressions.Expression.Convert(paramExprs[0], typeof(object)),
                                             System.Linq.Expressions.Expression.Convert(paramExprs[1], typeof(object))
                                        );

                                        var lambda = System.Linq.Expressions.Expression.Lambda(openUrlEvt.EventHandlerType, callExpr, paramExprs);
                                        var compiledLambda = lambda.Compile();
                                        openUrlEvt.AddEventHandler(targetObj, compiledLambda);

                                        if (!_terminalEventUnsubscribers.ContainsKey(session.Id))
                                        {
                                            _terminalEventUnsubscribers[session.Id] = new List<Action>();
                                        }
                                        _terminalEventUnsubscribers[session.Id].Add(() => openUrlEvt.RemoveEventHandler(targetObj, compiledLambda));
                                    }
                                }
                            }
                        }

                        // Inner Terminal Input-Überwachung: Direkte Tastatureingaben im PTY erfassen
                        var inputEvt = events.FirstOrDefault(ev => ev.Name.Equals("CharacterReceived", StringComparison.OrdinalIgnoreCase) || 
                                                                   ev.Name.Equals("KeyDown", StringComparison.OrdinalIgnoreCase));
                        if (inputEvt?.EventHandlerType != null)
                        {
                            var invoke = inputEvt.EventHandlerType.GetMethod("Invoke");
                            if (invoke != null)
                            {
                                var parameters = invoke.GetParameters();
                                if (parameters.Length >= 2)
                                {
                                    var paramExprs = parameters.Select(p => System.Linq.Expressions.Expression.Parameter(p.ParameterType, p.Name)).ToArray();
                                    Action<object, object> onTerminalActivity = (sObj, aObj) =>
                                    {
                                        session.IsUsed = true;
                                        if (session.Id == _initialTerminalId)
                                        {
                                            _initialTerminalId = null;
                                        }
                                    };

                                    var callExpr = System.Linq.Expressions.Expression.Call(
                                         System.Linq.Expressions.Expression.Constant(onTerminalActivity.Target),
                                         onTerminalActivity.Method,
                                         System.Linq.Expressions.Expression.Convert(paramExprs[0], typeof(object)),
                                         System.Linq.Expressions.Expression.Convert(paramExprs[1], typeof(object))
                                    );

                                    var lambda = System.Linq.Expressions.Expression.Lambda(inputEvt.EventHandlerType, callExpr, paramExprs);
                                    var compiledLambda = lambda.Compile();
                                    inputEvt.AddEventHandler(targetObj, compiledLambda);

                                    if (!_terminalEventUnsubscribers.ContainsKey(session.Id))
                                    {
                                        _terminalEventUnsubscribers[session.Id] = new List<Action>();
                                    }
                                    _terminalEventUnsubscribers[session.Id].Add(() => inputEvt.RemoveEventHandler(targetObj, compiledLambda));
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        TelemetryLogger.Log($"[Terminal OpenURL Setup Exception] {ex.Message}");
                    }
                }
            }
            catch { }
            ApplyFontSizeAndFamily(termControl, _fontSize);
        };
        ApplyFontSizeAndFamily(termControl, _fontSize);

        session.Control = termControl;

        if (TerminalContainer != null)
        {
            TerminalContainer.Children.Add(termControl);
        }
    }

    private bool TryCopyTerminalSelection(EasyWindowsTerminalControl.EasyTerminalControl termControl)
    {
        if (termControl == null) return false;
        try
        {
            var innerTerminal = termControl.Terminal;
            if (innerTerminal != null)
            {
                var type = innerTerminal.GetType();

                var getSelTextMethod = type.GetMethod("GetSelectedText", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                if (getSelTextMethod != null)
                {
                    try
                    {
                        var textObj = getSelTextMethod.Invoke(innerTerminal, null);
                        string? text = textObj as string;
                        if (!string.IsNullOrEmpty(text))
                        {
                            var dataPackage = new DataPackage();
                            dataPackage.SetText(text);
                            Clipboard.SetContent(dataPackage);
                            TelemetryLogger.Log($"[TryCopyTerminalSelection] Copied selected text ({text.Length} chars) via GetSelectedText().");
                            return true;
                        }
                    }
                    catch (Exception exGet)
                    {
                        TelemetryLogger.Log($"[TryCopyTerminalSelection GetSelectedText Error] {exGet.Message}");
                    }
                }

                bool hasSelection = false;
                var hasSelProp = type.GetProperty("HasSelection");
                if (hasSelProp != null && hasSelProp.GetValue(innerTerminal) is bool b)
                {
                    hasSelection = b;
                }

                var selTextProp = type.GetProperty("SelectedText") ?? type.GetProperty("Selection");
                string? selText = null;
                if (selTextProp != null)
                {
                    selText = selTextProp.GetValue(innerTerminal) as string;
                    if (!string.IsNullOrWhiteSpace(selText))
                    {
                        hasSelection = true;
                    }
                }

                if (hasSelection)
                {
                    if (!string.IsNullOrEmpty(selText))
                    {
                        var dataPackage = new DataPackage();
                        dataPackage.SetText(selText);
                        Clipboard.SetContent(dataPackage);
                        TelemetryLogger.Log($"[TryCopyTerminalSelection] Copied selected text ({selText.Length} chars) via selTextProp.");
                        return true;
                    }

                    var copyMethods = type.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                                          .Where(m => m.Name.Contains("CopySelection") || m.Name.Equals("Copy", StringComparison.OrdinalIgnoreCase))
                                          .ToList();

                    foreach (var copyMethod in copyMethods)
                    {
                        try
                        {
                            var parameters = copyMethod.GetParameters();
                            if (parameters.Length == 0)
                            {
                                copyMethod.Invoke(innerTerminal, null);
                                TelemetryLogger.Log($"[TryCopyTerminalSelection] Invoked {copyMethod.Name}().");
                                return true;
                            }
                            else if (parameters.Length == 1 && parameters[0].ParameterType == typeof(bool))
                            {
                                copyMethod.Invoke(innerTerminal, new object[] { false });
                                TelemetryLogger.Log($"[TryCopyTerminalSelection] Invoked {copyMethod.Name}(false).");
                                return true;
                            }
                        }
                        catch { }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[TryCopyTerminalSelection ERROR] {ex.Message}");
        }

        return false;
    }

    private bool IsTerminalSessionCurrentlyVisible(TerminalTabSession? session)
    {
        if (session == null || !string.Equals(_activeTerminalId, session.Id, StringComparison.OrdinalIgnoreCase))
            return false;

        return string.IsNullOrEmpty(_currentEditingFilePath) || session.IsDocumentViewActive;
    }

    public static bool ShouldIgnoreIdleDuringDispatchGrace(TerminalTabSession? session, int completedStepIdx = -1)
    {
        if (session == null) return false;
        double elapsedMs = (DateTime.UtcNow - session.LastPromptDispatchedUtc).TotalMilliseconds;
        if (elapsedMs > 4500) return false;

        if (completedStepIdx > 0 && session.DispatchedAtStepIdx >= 0 && completedStepIdx > session.DispatchedAtStepIdx)
        {
            return false;
        }

        return true;
    }

    public void MarkTerminalPromptDispatched(TerminalTabSession? session)
    {
        if (session == null) return;
        session.IsUsed = true;
        session.HasPromptBeenDispatched = true;
        session.LastPromptDispatchedUtc = DateTime.UtcNow;
        session.DispatchedAtStepIdx = string.IsNullOrEmpty(session.ConversationId) ? 0 : session.LastSeenCompletedStepIdx;
        session.HasPendingTurn = true;
        session.HasUnreadCompletion = false;
        if (session.Id == _initialTerminalId)
        {
            _initialTerminalId = null;
        }
        SetTerminalWorkingState(session.Id, true);
    }

    private readonly List<Microsoft.UI.Xaml.Media.Animation.Storyboard> _activeTabPulseStoryboards = new();

    private void RenderWorkspaceTabs(bool force = false)
    {
        if (DispatcherQueue != null && !DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => RenderWorkspaceTabs(force));
            return;
        }

        if (PnlWorkspaceTabs == null) return;
        if (_isTabDragging) return;

        var sb = new System.Text.StringBuilder();
        foreach (var ts in _terminalSessions)
        {
            bool isActive = IsTerminalSessionCurrentlyVisible(ts);
            bool isCloseable = _terminalSessions.Count > 1;
            sb.Append($"term:{ts.Id}:{ts.Title}:{isActive}:{ts.IsDocumentViewActive}:{isCloseable}:{ts.IsWorking}:{ts.HasUnreadCompletion}:{ts.IsTicketSession};");
        }
        foreach (var path in _openTabFilePaths)
        {
            bool isActive = string.Equals(_currentEditingFilePath, path, StringComparison.OrdinalIgnoreCase);
            sb.Append($"file:{path}:{isActive};");
        }
        string signature = sb.ToString();

        if (!force && signature == _lastRenderedTabsSignature && PnlWorkspaceTabs.Children.Count > 0)
        {
            return;
        }
        _lastRenderedTabsSignature = signature;

        for (int i = 0; i < _activeTabPulseStoryboards.Count; i++)
        {
            try { _activeTabPulseStoryboards[i].Stop(); } catch { }
        }
        _activeTabPulseStoryboards.Clear();
        PnlWorkspaceTabs.Children.Clear();

        Border? activeBorder = null;
        foreach (var ts in _terminalSessions)
        {
            bool isTerminalActive = IsTerminalSessionCurrentlyVisible(ts);
            bool isCloseable = _terminalSessions.Count > 1;
            var termBorder = CreateWorkspaceTabBorder(ts.Title, isTerminalActive, isCloseable, tag: "terminal:" + ts.Id, agentType: ts.AgentType, isDocActive: ts.IsDocumentViewActive && isTerminalActive, isWorking: ts.IsWorking, hasUnreadCompletion: ts.HasUnreadCompletion, isTicketSession: ts.IsGoogleChat);
            PnlWorkspaceTabs.Children.Add(termBorder);
            if (isTerminalActive) activeBorder = termBorder;
        }

        foreach (var path in _openTabFilePaths)
        {
            bool isActive = string.Equals(_currentEditingFilePath, path, StringComparison.OrdinalIgnoreCase);
            string title = Path.GetFileName(path);
            var fileBorder = CreateWorkspaceTabBorder(title, isActive, isCloseable: true, tag: path);
            PnlWorkspaceTabs.Children.Add(fileBorder);
            if (isActive) activeBorder = fileBorder;
        }

        if (activeBorder != null)
        {
            activeBorder.Loaded += (s, e) =>
            {
                try { activeBorder.StartBringIntoView(); } catch { }
                UpdateWorkspaceTabScrollButtons();
            };
            if (activeBorder.IsLoaded)
            {
                try { activeBorder.StartBringIntoView(); } catch { }
            }
        }

        UpdateOpenRouterBalanceVisibility();
        UpdateAssociatedCoBrowserChat();
        UpdateWorkspaceTabScrollButtons();
    }

    public void SetTerminalWorkingState(string? idOrConvId, bool isWorking, int completedStepIdx = -1, bool forceReset = false)
    {
        if (string.IsNullOrEmpty(idOrConvId)) return;

        if (DispatcherQueue != null && !DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => SetTerminalWorkingState(idOrConvId, isWorking, completedStepIdx, forceReset));
            return;
        }

        var session = _terminalSessions.FirstOrDefault(t => 
            string.Equals(t.Id, idOrConvId, StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrEmpty(t.ConversationId) && string.Equals(t.ConversationId, idOrConvId, StringComparison.OrdinalIgnoreCase)));

        if (session == null) return;

        if (!isWorking && !forceReset && ShouldIgnoreIdleDuringDispatchGrace(session, completedStepIdx))
        {
            return;
        }

        bool isCurrentlyVisibleTerminalTab = IsTerminalSessionCurrentlyVisible(session);
        bool wasWorking = session.IsWorking;
        bool prevUnread = session.HasUnreadCompletion;

        if (isWorking)
        {
            session.IsWorking = true;
            session.HasPendingTurn = true;
            if (!wasWorking)
            {
                session.LastWorkingStateChangedUtc = DateTime.UtcNow;
            }
            if (session.HasUnreadCompletion)
            {
                session.HasUnreadCompletion = false;
            }
        }
        else
        {
            if (forceReset)
            {
                session.IsWorking = false;
                session.HasPendingTurn = false;
                if (wasWorking)
                {
                    session.LastWorkingStateChangedUtc = DateTime.UtcNow;
                }
                if (completedStepIdx >= 0)
                {
                    session.LastSeenCompletedStepIdx = completedStepIdx;
                }
                if (isCurrentlyVisibleTerminalTab)
                {
                    session.HasUnreadCompletion = false;
                }
            }
            else
            {
                bool hasNewCompletedStep = completedStepIdx > 0 &&
                                           session.LastSeenCompletedStepIdx >= 0 &&
                                           completedStepIdx > session.LastSeenCompletedStepIdx;

                bool noStepExecutedSinceDispatch = completedStepIdx >= 0 &&
                                                   session.DispatchedAtStepIdx >= 0 &&
                                                   completedStepIdx <= session.DispatchedAtStepIdx &&
                                                   (DateTime.UtcNow - session.LastPromptDispatchedUtc).TotalSeconds < 15;

                bool turnJustCompleted = (wasWorking || session.HasPendingTurn || hasNewCompletedStep) && !noStepExecutedSinceDispatch;

                session.IsWorking = false;
                session.HasPendingTurn = false;
                if (wasWorking)
                {
                    session.LastWorkingStateChangedUtc = DateTime.UtcNow;
                }

                if (completedStepIdx >= 0)
                {
                    session.LastSeenCompletedStepIdx = completedStepIdx;
                }
                else if (wasWorking && isCurrentlyVisibleTerminalTab)
                {
                    session.LastSeenCompletedStepIdx = -1;
                }

                if (isCurrentlyVisibleTerminalTab)
                {
                    session.HasUnreadCompletion = false;
                }
                else if (turnJustCompleted)
                {
                    session.HasUnreadCompletion = true;
                }

                if (turnJustCompleted && !string.IsNullOrWhiteSpace(session.PendingRevertModelId))
                {
                    SchedulePostTurnModelRevert(session);
                }
            }
        }

        if (wasWorking != session.IsWorking) TriggerCoordinationSyncDebounced();
        if (wasWorking != session.IsWorking || prevUnread != session.HasUnreadCompletion)
        {
            RenderWorkspaceTabs();
        }

        if (session.Id == _activeTerminalId)
        {
            bool isAtIdlePrompt = session.Control?.ConPTYTerm != null &&
                Helpers.TerminalBufferManager.IsTerminalAtIdlePrompt(session.Control.ConPTYTerm);

            bool isDispatchingOrPending = _isPromptDispatching || session.HasPendingTurn || ShouldIgnoreIdleDuringDispatchGrace(session);

            if ((session.IsWorking && !isAtIdlePrompt) || isDispatchingOrPending)
            {
                HideOneClickGoBar();
            }
            else
            {
                UpdateRecommendationBanner(session.ConversationId);
            }
        }
    }

    private async void SchedulePostTurnModelRevert(TerminalTabSession session)
    {
        try
        {
            await Task.Delay(450);
            if (!_terminalSessions.Contains(session) || session.IsWorking || string.IsNullOrWhiteSpace(session.PendingRevertModelId))
            {
                return;
            }

            var pty = session.Control?.ConPTYTerm;
            if (pty == null || !Helpers.TerminalBufferManager.IsTerminalAtIdlePrompt(pty))
            {
                return;
            }

            string revertSlug = session.PendingRevertModelId;
            session.PendingRevertModelId = null;
            session.PreselectedOneShotModelId = null;

            if (session.Id == _activeTerminalId)
            {
                CurrentModelId = revertSlug;
            }

            pty.WriteToTerm($"/model {revertSlug}\r");
            TelemetryLogger.Log($"[OneShotModel] Auto-reverted session {session.Id} to '{revertSlug}' after turn completion.");
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[OneShotModel] Auto-revert error: {ex.Message}");
        }
    }

    private Border CreateWorkspaceTabBorder(string title, bool isActive, bool isCloseable, string tag, string agentType = "agy", bool isDocActive = false, bool isWorking = false, bool hasUnreadCompletion = false, bool isTicketSession = false)
    {
        bool showUnreadHighlight = hasUnreadCompletion && !isActive && !isWorking;

        var border = new Border
        {
            Background = (Brush)Application.Current.Resources[isActive ? "AgyTabActiveBg" : (showUnreadHighlight ? "AgyAccentSubtle" : "AgySurfaceBg")],
            BorderBrush = isDocActive
                ? (Brush)Application.Current.Resources["AgyDocAccent"]
                : (Brush)Application.Current.Resources[isActive ? "AgyAccent" : (showUnreadHighlight ? "AgyBorderStrong" : "AgyBorderFaint")],
            BorderThickness = new Thickness(1, isActive ? 2 : 1, 1, 0),
            CornerRadius = new CornerRadius(6, 6, 0, 0),
            MinWidth = 100,
            MaxWidth = 200,
            Height = 32,
            Padding = new Thickness(10, 4, 8, 4),
            Tag = tag
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        if (showUnreadHighlight)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        }
        if (isCloseable)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        }

        bool isTerminal = tag.StartsWith("terminal");
        FrameworkElement iconElement;
        bool isGoogleChat = isTerminal && (isTicketSession || (!string.IsNullOrEmpty(title) && (
            title.StartsWith("Google Chat (", StringComparison.OrdinalIgnoreCase) ||
            title.StartsWith("Executive Chat (", StringComparison.OrdinalIgnoreCase))));
        if (isGoogleChat)
        {
            iconElement = new ImageIcon
            {
                Source = CreateHighResSvg("ms-appx:///Assets/Icons/google-chat.svg"),
                Width = 14,
                Height = 14,
                Margin = new Thickness(0, 0, 6, 0),
                Opacity = (isActive || showUnreadHighlight) ? 1.0 : 0.85
            };
        }
        else if (isTerminal && string.Equals(agentType, "clawcode", StringComparison.OrdinalIgnoreCase))
        {
            iconElement = new TextBlock
            {
                Text = "🦞",
                FontSize = 14.4,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
        }
        else
        {
            string iconPath = isTerminal
                ? "ms-appx:///Assets/Icons/antigravity-logo.svg"
                : "ms-appx:///Assets/Icons/file-text.svg";

            iconElement = new ImageIcon
            {
                Source = CreateHighResSvg(iconPath),
                Width = 13,
                Height = 13,
                Margin = new Thickness(0, 0, 6, 0),
                Opacity = (isActive || showUnreadHighlight) ? 1.0 : 0.75
            };
        }
        Grid.SetColumn(iconElement, 0);

        if (isWorking)
        {
            var anim = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
            {
                From = 1.0,
                To = 0.2,
                Duration = new Duration(TimeSpan.FromMilliseconds(650)),
                AutoReverse = true,
                RepeatBehavior = Microsoft.UI.Xaml.Media.Animation.RepeatBehavior.Forever
            };
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(anim, iconElement);
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(anim, "Opacity");

            var pulseStoryboard = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
            pulseStoryboard.Children.Add(anim);
            _activeTabPulseStoryboards.Add(pulseStoryboard);
            border.Loaded += (s, e) => { try { pulseStoryboard.Begin(); } catch { } };
            border.Unloaded += (s, e) => { try { pulseStoryboard.Stop(); } catch { } };
            if (border.IsLoaded)
            {
                try { pulseStoryboard.Begin(); } catch { }
            }
        }

        string displayTitle = title ?? "Unbenannt";
        if (displayTitle.StartsWith("\U0001F9BE ") || displayTitle.StartsWith("🦞 ")) displayTitle = displayTitle.Substring(displayTitle.IndexOf(' ') + 1);
        if (displayTitle.StartsWith("\U0001F980 ") || displayTitle.StartsWith("🦀 ")) displayTitle = displayTitle.Substring(displayTitle.IndexOf(' ') + 1);
        if (displayTitle.StartsWith("\U0001F680 ") || displayTitle.StartsWith("🚀 ")) displayTitle = displayTitle.Substring(displayTitle.IndexOf(' ') + 1);

        var txt = new TextBlock
        {
            Text = displayTitle,
            FontSize = 12.5,
            FontWeight = (isActive || showUnreadHighlight) ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
            Foreground = (Brush)Application.Current.Resources[(isActive || showUnreadHighlight) ? "AgyTextPrimary" : "AgyTextSecondary"],
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(txt, 1);

        grid.Children.Add(iconElement);
        grid.Children.Add(txt);

        int nextColIndex = 2;
        if (showUnreadHighlight)
        {
            var unreadDot = new Microsoft.UI.Xaml.Shapes.Ellipse
            {
                Width = 6,
                Height = 6,
                Fill = (Brush)Application.Current.Resources["AgyStatusInfo"],
                Margin = new Thickness(6, 0, 2, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(unreadDot, nextColIndex++);
            grid.Children.Add(unreadDot);
        }

        if (isCloseable)
        {
            var closeBtn = new Button
            {
                Width = 18,
                Height = 18,
                Padding = new Thickness(0),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(4),
                Margin = new Thickness(6, 0, 0, 0),
                Tag = tag
            };
            ToolTipService.SetToolTip(closeBtn, isTerminal ? "Terminal-Tab schließen" : "Datei schließen");
            closeBtn.Content = new ImageIcon { Source = CreateHighResSvg("ms-appx:///Assets/Icons/x.svg"), Width = 9, Height = 9, Opacity = 0.65 };
            closeBtn.Click += (s, e) =>
            {
                if (tag.StartsWith("terminal:"))
                {
                    string termId = tag.Substring("terminal:".Length);
                    CloseTerminalTab(termId);
                }
                else
                {
                    CloseFileTab(tag);
                }
            };
            Grid.SetColumn(closeBtn, nextColIndex);
            grid.Children.Add(closeBtn);
        }

        border.Child = grid;

        border.PointerPressed += (s, e) =>
        {
            if (e.OriginalSource is DependencyObject dep && FindParent<Button>(dep) != null)
            {
                return;
            }

            var ptrPt = e.GetCurrentPoint(border);
            if (ptrPt.Properties.IsRightButtonPressed || ptrPt.Properties.PointerUpdateKind == Microsoft.UI.Input.PointerUpdateKind.RightButtonPressed)
            {
                return;
            }

            if (ptrPt.Properties.IsMiddleButtonPressed || ptrPt.Properties.PointerUpdateKind == Microsoft.UI.Input.PointerUpdateKind.MiddleButtonPressed)
            {
                if (tag.StartsWith("terminal:"))
                {
                    if (_terminalSessions.Count > 1)
                    {
                        string termId = tag.Substring("terminal:".Length);
                        CloseTerminalTab(termId);
                    }
                }
                else if (tag != "terminal")
                {
                    CloseFileTab(tag);
                }
                e.Handled = true;
                return;
            }

            if (ptrPt.Properties.IsLeftButtonPressed)
            {
                if (!StartTabDragTracking(border, tag, e))
                {
                    ActivateWorkspaceTabByTag(tag);
                }
                e.Handled = true;
            }
        };

        border.PointerMoved += (s, e) =>
        {
            OnWorkspaceTabPointerMoved(border, e);
        };

        border.PointerReleased += (s, e) =>
        {
            OnWorkspaceTabPointerReleased(border, e);
        };

        border.PointerCaptureLost += (s, e) =>
        {
            CancelTabDrag();
        };

        border.PointerCanceled += (s, e) =>
        {
            CancelTabDrag();
        };

        // Context Menu (Rechtsklick mit Shift) auf dem Tab
        var tabFlyout = new MenuFlyout { MenuFlyoutPresenterStyle = (Microsoft.UI.Xaml.Style)Application.Current.Resources["AgyMenuFlyoutPresenterStyle"] };

        var openLastResponseItem = new MenuFlyoutItem
        {
            Text = "Letzte KI-Antwort im Editor öffnen",
            Icon = new ImageIcon { Source = CreateHighResSvg("ms-appx:///Assets/Icons/file-text.svg") }
        };
        openLastResponseItem.Click += (s, e) =>
        {
            if (tag.StartsWith("terminal:"))
            {
                string termId = tag.Substring("terminal:".Length);
                SwitchToTerminalTab(termId);
            }
            else if (tag == "terminal")
            {
                SwitchToTerminalTab();
            }
            OpenLastResponseInEditor();
        };
        tabFlyout.Items.Add(openLastResponseItem);
        tabFlyout.Items.Add(new MenuFlyoutSeparator());

        if (isCloseable)
        {
            var closeItem = new MenuFlyoutItem
            {
                Text = "Tab schließen",
                Icon = new ImageIcon { Source = CreateHighResSvg("ms-appx:///Assets/Icons/x.svg") }
            };
            closeItem.Click += (s, e) =>
            {
                if (tag.StartsWith("terminal:"))
                {
                    string termId = tag.Substring("terminal:".Length);
                    CloseTerminalTab(termId);
                }
                else
                {
                    CloseFileTab(tag);
                }
            };
            tabFlyout.Items.Add(closeItem);
        }

        bool hasMultipleTabs = (_terminalSessions.Count + _openTabFilePaths.Count) > 1;

        var closeOthersItem = new MenuFlyoutItem
        {
            Text = "Andere Tabs schließen",
            IsEnabled = hasMultipleTabs
        };
        closeOthersItem.Click += (s, e) =>
        {
            if (tag.StartsWith("terminal:"))
            {
                string termId = tag.Substring("terminal:".Length);
                SwitchToTerminalTab(termId);
                BtnCloseOtherTabs_Click(s, e);
            }
            else
            {
                _openTabFilePaths.RemoveAll(p => !string.Equals(p, tag, StringComparison.OrdinalIgnoreCase));
                if (!string.Equals(_currentEditingFilePath, tag, StringComparison.OrdinalIgnoreCase))
                {
                    OpenFileInEditor(tag);
                }
                RenderWorkspaceTabs(force: true);
                ShowNotice("Tab-Verwaltung", $"Andere Tabs geschlossen. '{Path.GetFileName(tag)}' bleibt geöffnet.", InfoBarSeverity.Informational);
            }
        };
        tabFlyout.Items.Add(closeOthersItem);

        if (_openTabFilePaths.Count > 0)
        {
            var closeAllFilesItem = new MenuFlyoutItem
            {
                Text = "Alle Dateitabs schließen"
            };
            closeAllFilesItem.Click += (s, e) =>
            {
                _openTabFilePaths.Clear();
                SwitchToTerminalTab();
                RenderWorkspaceTabs(force: true);
            };
            tabFlyout.Items.Add(closeAllFilesItem);
        }

        if (!tag.StartsWith("terminal"))
        {
            tabFlyout.Items.Add(new MenuFlyoutSeparator());
            var copyPathItem = new MenuFlyoutItem
            {
                Text = "Dateipfad kopieren",
                Icon = new ImageIcon { Source = CreateHighResSvg("ms-appx:///Assets/Icons/copy.svg") }
            };
            copyPathItem.Click += (s, e) =>
            {
                var dp = new DataPackage();
                dp.SetText(tag);
                Clipboard.SetContent(dp);
                ShowNotice("Kopiert", $"Pfad kopiert: {tag}", InfoBarSeverity.Informational);
            };
            tabFlyout.Items.Add(copyPathItem);
        }

        border.RightTapped += (s, e) =>
        {
            e.Handled = true;
            bool isShift = (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Shift) & Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down;
            if (isShift)
            {
                tabFlyout.ShowAt(border);
                return;
            }

            string? targetTermId = tag.StartsWith("terminal:") ? tag.Substring("terminal:".Length) : null;
            bool isCurrentTab = (targetTermId != null && targetTermId == _activeTerminalId) || (tag == "terminal" && string.IsNullOrEmpty(_activeTerminalId));

            if (isCurrentTab)
            {
                TelemetryLogger.Log("[WorkspaceTab RightTapped] Toggle zwischen Terminal und formatierter Dokumenten-Ansicht.");
                ToggleTerminalDocumentMode();
            }
            else
            {
                if (targetTermId != null)
                {
                    SwitchToTerminalTab(targetTermId);
                }
                else if (tag == "terminal")
                {
                    SwitchToTerminalTab();
                }

                TelemetryLogger.Log("[WorkspaceTab RightTapped] Tab-Wechsel & Wechsel in Dokumenten-Ansicht.");
                ToggleTerminalDocumentMode(forceState: true);
            }
        };

        string tabTooltip;
        if (isTerminal)
        {
            string statePrefix = isWorking
                ? "🤖 KI arbeitet... · "
                : (showUnreadHighlight ? "● KI fertig (Neue Antwort) · " : string.Empty);
            tabTooltip = isDocActive
                ? $"{title}\n({statePrefix}Dokumentenmodus aktiv · Rechtsklick: Zurück zum Terminal · Strg+D)"
                : $"{title}\n({statePrefix}Terminalmodus · Rechtsklick: In formatiertes RTF-Dokument wechseln · Strg+D)";
        }
        else
        {
            tabTooltip = $"{title} ({tag})\n(Datei im Editor)";
        }
        ToolTipService.SetToolTip(border, tabTooltip);

        return border;
    }

    // ==========================================
    // Tab Drag & Drop Reordering (Browser-Style)
    // ==========================================
    private Border? _draggedTabBorder = null;
    private string? _draggedTabTag = null;
    private Microsoft.UI.Xaml.Input.Pointer? _tabDragPointer = null;
    private Windows.Foundation.Point _tabDragStartPos;
    private bool _isTabDragging = false;
    private int _tabDragStartIndex = -1;
    private int _tabDragCurrentTargetIndex = -1;
    private int _tabDragMinIndex = 0;
    private int _tabDragMaxIndex = 0;
    private double[] _tabSlotRestingLefts = Array.Empty<double>();
    private double[] _tabSlotWidths = Array.Empty<double>();
    private double[] _tabSlotCenters = Array.Empty<double>();

    private bool StartTabDragTracking(Border border, string tag, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (PnlWorkspaceTabs == null) return false;

        bool captured = false;
        try
        {
            captured = border.CapturePointer(e.Pointer);
        }
        catch
        {
            captured = false;
        }

        if (captured)
        {
            _draggedTabBorder = border;
            _draggedTabTag = tag;
            _tabDragPointer = e.Pointer;
            _tabDragStartPos = e.GetCurrentPoint(PnlWorkspaceTabs).Position;
            _isTabDragging = false;
            _tabDragStartIndex = -1;
            _tabDragCurrentTargetIndex = -1;
            return true;
        }
        return false;
    }

    private void OnWorkspaceTabPointerMoved(Border border, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (_draggedTabBorder != border || _draggedTabBorder == null || PnlWorkspaceTabs == null) return;

        var currentPos = e.GetCurrentPoint(PnlWorkspaceTabs).Position;
        double deltaX = currentPos.X - _tabDragStartPos.X;

        if (!_isTabDragging)
        {
            if (Math.Abs(deltaX) > 6)
            {
                _isTabDragging = true;
                if (!InitializeTabDragLayout(border))
                {
                    CancelTabDrag();
                    return;
                }
            }
        }

        if (_isTabDragging)
        {
            UpdateTabDrag(border, deltaX);
            e.Handled = true;
        }
    }

    private bool InitializeTabDragLayout(Border border)
    {
        if (PnlWorkspaceTabs == null || _draggedTabTag == null) return false;

        int totalCount = PnlWorkspaceTabs.Children.Count;
        if (totalCount <= 1) return false;

        int startIndex = PnlWorkspaceTabs.Children.IndexOf(border);
        if (startIndex < 0) return false;

        bool isTerminal = _draggedTabTag.StartsWith("terminal");
        int termCount = _terminalSessions.Count;

        if (isTerminal)
        {
            _tabDragMinIndex = 0;
            _tabDragMaxIndex = Math.Min(termCount - 1, totalCount - 1);
        }
        else
        {
            _tabDragMinIndex = termCount;
            _tabDragMaxIndex = totalCount - 1;
        }

        if (_tabDragMinIndex >= _tabDragMaxIndex || startIndex < _tabDragMinIndex || startIndex > _tabDragMaxIndex)
        {
            return false;
        }

        _tabDragStartIndex = startIndex;
        _tabDragCurrentTargetIndex = startIndex;

        _tabSlotRestingLefts = new double[totalCount];
        _tabSlotWidths = new double[totalCount];
        _tabSlotCenters = new double[totalCount];

        for (int i = 0; i < totalCount; i++)
        {
            if (PnlWorkspaceTabs.Children[i] is FrameworkElement el)
            {
                try
                {
                    var pt = el.TransformToVisual(PnlWorkspaceTabs).TransformPoint(new Windows.Foundation.Point(0, 0));
                    _tabSlotRestingLefts[i] = pt.X;
                    _tabSlotWidths[i] = el.ActualWidth;
                    _tabSlotCenters[i] = pt.X + (el.ActualWidth / 2.0);
                }
                catch
                {
                    return false;
                }
            }
        }

        Canvas.SetZIndex(border, 100);
        border.Opacity = 0.90;
        try
        {
            border.BorderBrush = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["AgyAccent"];
        }
        catch { }

        return true;
    }

    private void UpdateTabDrag(Border border, double deltaX)
    {
        if (PnlWorkspaceTabs == null || _tabDragStartIndex < 0 || _tabSlotCenters.Length == 0) return;

        border.RenderTransform = new Microsoft.UI.Xaml.Media.TranslateTransform { X = deltaX };

        double draggedWidth = _tabSlotWidths[_tabDragStartIndex];
        double initialCenter = _tabSlotCenters[_tabDragStartIndex];
        double currentCenter = initialCenter + deltaX;

        int newTargetIndex = _tabDragStartIndex;

        if (deltaX > 0)
        {
            for (int k = _tabDragStartIndex + 1; k <= _tabDragMaxIndex; k++)
            {
                if (currentCenter > _tabSlotCenters[k])
                {
                    newTargetIndex = k;
                }
                else
                {
                    break;
                }
            }
        }
        else if (deltaX < 0)
        {
            for (int k = _tabDragStartIndex - 1; k >= _tabDragMinIndex; k--)
            {
                if (currentCenter < _tabSlotCenters[k])
                {
                    newTargetIndex = k;
                }
                else
                {
                    break;
                }
            }
        }

        _tabDragCurrentTargetIndex = Math.Clamp(newTargetIndex, _tabDragMinIndex, _tabDragMaxIndex);

        double shiftDistance = draggedWidth + 4.0;

        for (int i = _tabDragMinIndex; i <= _tabDragMaxIndex; i++)
        {
            if (i == _tabDragStartIndex) continue;

            if (PnlWorkspaceTabs.Children[i] is UIElement el)
            {
                double targetShift = 0;

                if (_tabDragCurrentTargetIndex > _tabDragStartIndex)
                {
                    if (i > _tabDragStartIndex && i <= _tabDragCurrentTargetIndex)
                    {
                        targetShift = -shiftDistance;
                    }
                }
                else if (_tabDragCurrentTargetIndex < _tabDragStartIndex)
                {
                    if (i >= _tabDragCurrentTargetIndex && i < _tabDragStartIndex)
                    {
                        targetShift = shiftDistance;
                    }
                }

                if (el.RenderTransform is Microsoft.UI.Xaml.Media.TranslateTransform tt)
                {
                    tt.X = targetShift;
                }
                else
                {
                    el.RenderTransform = new Microsoft.UI.Xaml.Media.TranslateTransform { X = targetShift };
                }
            }
        }

        CheckTabDragAutoScroll(border);
    }

    private void CheckTabDragAutoScroll(Border border)
    {
        if (SvWorkspaceTabs == null) return;
        try
        {
            var pt = border.TransformToVisual(SvWorkspaceTabs).TransformPoint(new Windows.Foundation.Point(0, 0));
            double left = pt.X;
            double right = pt.X + border.ActualWidth;
            double viewportWidth = SvWorkspaceTabs.ActualWidth;

            if (left < 30 && SvWorkspaceTabs.HorizontalOffset > 0)
            {
                double target = Math.Max(0, SvWorkspaceTabs.HorizontalOffset - 12);
                SvWorkspaceTabs.ChangeView(target, null, null, disableAnimation: true);
            }
            else if (right > viewportWidth - 30 && SvWorkspaceTabs.HorizontalOffset < SvWorkspaceTabs.ScrollableWidth)
            {
                double target = Math.Min(SvWorkspaceTabs.ScrollableWidth, SvWorkspaceTabs.HorizontalOffset + 12);
                SvWorkspaceTabs.ChangeView(target, null, null, disableAnimation: true);
            }
        }
        catch { }
    }

    private void OnWorkspaceTabPointerReleased(Border border, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (_draggedTabBorder != border) return;

        bool wasDragging = _isTabDragging;
        string? tag = _draggedTabTag;
        int srcIdx = _tabDragStartIndex;
        int dstIdx = _tabDragCurrentTargetIndex;

        FinishTabDrag(commit: true);

        if (!string.IsNullOrEmpty(tag))
        {
            ActivateWorkspaceTabByTag(tag);
        }

        e.Handled = true;
    }

    private void CancelTabDrag()
    {
        FinishTabDrag(commit: false);
    }

    private void FinishTabDrag(bool commit)
    {
        if (_draggedTabBorder == null) return;

        var draggedBorder = _draggedTabBorder;
        string? tag = _draggedTabTag;
        var pointer = _tabDragPointer;
        int srcIdx = _tabDragStartIndex;
        int dstIdx = _tabDragCurrentTargetIndex;
        bool wasDragging = _isTabDragging;

        _draggedTabBorder = null;
        _draggedTabTag = null;
        _tabDragPointer = null;
        _isTabDragging = false;
        _tabDragStartIndex = -1;
        _tabDragCurrentTargetIndex = -1;

        if (pointer != null)
        {
            try { draggedBorder.ReleasePointerCapture(pointer); } catch { }
        }

        if (PnlWorkspaceTabs != null)
        {
            foreach (var child in PnlWorkspaceTabs.Children)
            {
                if (child is UIElement el)
                {
                    el.RenderTransform = null;
                    el.Opacity = 1.0;
                    Canvas.SetZIndex(el, 0);
                }
            }
        }

        if (commit && wasDragging && srcIdx >= 0 && dstIdx >= 0 && srcIdx != dstIdx && !string.IsNullOrEmpty(tag))
        {
            ApplyTabReorder(tag, srcIdx, dstIdx);
        }
    }

    private void ApplyTabReorder(string tag, int srcIdx, int dstIdx)
    {
        try
        {
            if (tag.StartsWith("terminal"))
            {
                int termCount = _terminalSessions.Count;
                if (srcIdx >= 0 && srcIdx < termCount && dstIdx >= 0 && dstIdx < termCount && srcIdx != dstIdx)
                {
                    _terminalSessions.Move(srcIdx, dstIdx);
                    SaveUiStates();
                    TelemetryLogger.Log($"[TabDrag] Reordered terminal session '{tag}' from index {srcIdx} to {dstIdx}");
                }
            }
            else
            {
                int termCount = _terminalSessions.Count;
                int fileSrc = srcIdx - termCount;
                int fileDst = dstIdx - termCount;
                if (fileSrc >= 0 && fileSrc < _openTabFilePaths.Count &&
                    fileDst >= 0 && fileDst < _openTabFilePaths.Count &&
                    fileSrc != fileDst)
                {
                    string path = _openTabFilePaths[fileSrc];
                    _openTabFilePaths.RemoveAt(fileSrc);
                    _openTabFilePaths.Insert(fileDst, path);
                    TelemetryLogger.Log($"[TabDrag] Reordered file tab '{path}' from index {fileSrc} to {fileDst}");
                }
            }
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[TabDrag] Error applying tab reorder: {ex.Message}");
        }
    }

    private void ActivateWorkspaceTabByTag(string tag)
    {
        if (tag.StartsWith("terminal:"))
        {
            string termId = tag.Substring("terminal:".Length);
            SwitchToTerminalTab(termId);
        }
        else if (tag == "terminal")
        {
            SwitchToTerminalTab();
        }
        else
        {
            if (string.Equals(_currentEditingFilePath, tag, StringComparison.OrdinalIgnoreCase))
            {
                SwitchToTab(tag);
            }
            else
            {
                OpenFileInEditor(tag);
            }
        }
    }

    private void SvWorkspaceTabs_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (SvWorkspaceTabs == null) return;
        var ptrPt = e.GetCurrentPoint(SvWorkspaceTabs);
        int delta = ptrPt.Properties.MouseWheelDelta;
        if (delta == 0) return;

        double targetOffset;
        if (ptrPt.Properties.IsHorizontalMouseWheel)
        {
            targetOffset = SvWorkspaceTabs.HorizontalOffset + delta;
        }
        else
        {
            // Vertikales Mausrad: nach unten drehen (negativer Delta) scrollt nach rechts (+)
            // nach oben drehen (positiver Delta) scrollt nach links (-)
            targetOffset = SvWorkspaceTabs.HorizontalOffset - (delta * 1.2);
        }

        targetOffset = Math.Clamp(targetOffset, 0, Math.Max(0, SvWorkspaceTabs.ScrollableWidth));
        SvWorkspaceTabs.ChangeView(targetOffset, null, null, disableAnimation: false);
        e.Handled = true;
        UpdateWorkspaceTabScrollButtons();
    }

    private void SvWorkspaceTabs_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        UpdateWorkspaceTabScrollButtons();
    }

    private void SvWorkspaceTabs_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateWorkspaceTabScrollButtons();
    }

    private void BtnScrollTabsLeft_Click(object sender, RoutedEventArgs e)
    {
        if (SvWorkspaceTabs == null) return;
        double targetOffset = Math.Max(0, SvWorkspaceTabs.HorizontalOffset - 160);
        SvWorkspaceTabs.ChangeView(targetOffset, null, null, disableAnimation: false);
        UpdateWorkspaceTabScrollButtons();
    }

    private void BtnScrollTabsRight_Click(object sender, RoutedEventArgs e)
    {
        if (SvWorkspaceTabs == null) return;
        double targetOffset = Math.Min(SvWorkspaceTabs.ScrollableWidth, SvWorkspaceTabs.HorizontalOffset + 160);
        SvWorkspaceTabs.ChangeView(targetOffset, null, null, disableAnimation: false);
        UpdateWorkspaceTabScrollButtons();
    }

    private void FlyoutWorkspaceTabsList_Opening(object? sender, object e)
    {
        PopulateWorkspaceTabsFlyout();
    }

    private void PopulateWorkspaceTabsFlyout()
    {
        if (FlyoutWorkspaceTabsList == null) return;
        FlyoutWorkspaceTabsList.Items.Clear();

        if (_terminalSessions.Count > 0)
        {
            foreach (var ts in _terminalSessions)
            {
                bool isActive = IsTerminalSessionCurrentlyVisible(ts);
                bool hasUnread = ts.HasUnreadCompletion && !isActive && !ts.IsWorking;
                bool isTicket = ts.IsGoogleChat;
                string iconPath = isTicket
                    ? "ms-appx:///Assets/Icons/google-chat.svg"
                    : string.Equals(ts.AgentType, "clawcode", StringComparison.OrdinalIgnoreCase)
                    ? "ms-appx:///Assets/Icons/clawcode-logo.svg"
                    : "ms-appx:///Assets/Icons/antigravity-logo.svg";

                string prefix = isActive ? "●  " : (hasUnread ? "◆  " : "    ");
                var item = new MenuFlyoutItem
                {
                    Text = prefix + (ts.Title ?? "Terminal"),
                    FontWeight = (isActive || hasUnread) ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
                    Icon = new ImageIcon { Source = CreateHighResSvg(iconPath), Width = 14, Height = 14 }
                };
                string termId = ts.Id;
                item.Click += (s, e) =>
                {
                    SwitchToTerminalTab(termId);
                };
                FlyoutWorkspaceTabsList.Items.Add(item);
            }
        }

        if (_terminalSessions.Count > 0 && _openTabFilePaths.Count > 0)
        {
            FlyoutWorkspaceTabsList.Items.Add(new MenuFlyoutSeparator());
        }

        if (_openTabFilePaths.Count > 0)
        {
            foreach (var filePath in _openTabFilePaths)
            {
                bool isActive = string.Equals(_currentEditingFilePath, filePath, StringComparison.OrdinalIgnoreCase);
                string rawName = Path.GetFileName(filePath);
                string fileName = string.IsNullOrEmpty(rawName) ? filePath : rawName;

                var item = new MenuFlyoutItem
                {
                    Text = (isActive ? "●  " : "    ") + fileName,
                    FontWeight = isActive ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
                    Icon = new ImageIcon { Source = CreateHighResSvg("ms-appx:///Assets/Icons/file-text.svg"), Width = 14, Height = 14 }
                };
                string capturedPath = filePath;
                item.Click += (s, e) =>
                {
                    if (string.Equals(_currentEditingFilePath, capturedPath, StringComparison.OrdinalIgnoreCase))
                    {
                        SwitchToTab(capturedPath);
                    }
                    else
                    {
                        OpenFileInEditor(capturedPath);
                    }
                };
                FlyoutWorkspaceTabsList.Items.Add(item);
            }
        }

        if (FlyoutWorkspaceTabsList.Items.Count == 0)
        {
            FlyoutWorkspaceTabsList.Items.Add(new MenuFlyoutItem { Text = "Keine Tabs geöffnet", IsEnabled = false });
        }
    }

    private void UpdateWorkspaceTabScrollButtons()
    {
        if (SvWorkspaceTabs == null) return;

        DispatcherQueue?.TryEnqueue(() =>
        {
            if (SvWorkspaceTabs == null) return;
            double scrollable = SvWorkspaceTabs.ScrollableWidth;
            double offset = SvWorkspaceTabs.HorizontalOffset;

            bool hasOverflow = scrollable > 4;

            if (BtnScrollTabsLeft != null)
            {
                BtnScrollTabsLeft.Visibility = hasOverflow ? Visibility.Visible : Visibility.Collapsed;
                BtnScrollTabsLeft.IsEnabled = offset > 4;
                BtnScrollTabsLeft.Opacity = (offset > 4) ? 1.0 : 0.35;
            }

            if (BtnScrollTabsRight != null)
            {
                BtnScrollTabsRight.Visibility = hasOverflow ? Visibility.Visible : Visibility.Collapsed;
                BtnScrollTabsRight.IsEnabled = offset < (scrollable - 4);
                BtnScrollTabsRight.Opacity = (offset < (scrollable - 4)) ? 1.0 : 0.35;
            }

            int totalTabs = _terminalSessions.Count + _openTabFilePaths.Count;
            if (BtnOpenTabsList != null)
            {
                BtnOpenTabsList.Visibility = (totalTabs > 1 || hasOverflow) ? Visibility.Visible : Visibility.Collapsed;
            }
        });
    }

    private void SwitchToTerminalTab(string? terminalId = null)
    {
        ResetModeToggles();
        SaveActiveEditorFileIfDirty();
        _currentEditingFilePath = null;
        if (!string.IsNullOrEmpty(terminalId) && _terminalSessions.Any(t => t.Id == terminalId))
        {
            _activeTerminalId = terminalId;
        }
        else if (_terminalSessions.Count > 0)
        {
            if (string.IsNullOrEmpty(_activeTerminalId) || !_terminalSessions.Any(t => t.Id == _activeTerminalId))
            {
                _activeTerminalId = _terminalSessions[0].Id;
            }
        }
        else
        {
            _activeTerminalId = string.Empty;
        }

        var activeSession = _terminalSessions.FirstOrDefault(t => t.Id == _activeTerminalId);
        if (activeSession != null && activeSession.HasUnreadCompletion)
        {
            activeSession.HasUnreadCompletion = false;
        }
        bool isDocView = activeSession != null && activeSession.IsDocumentViewActive;

        foreach (var ts in _terminalSessions)
        {
            if (ts.Id == _activeTerminalId && !isDocView)
            {
                EnsureTerminalControlInitialized(ts);
                if (ts.Control == null) continue;
                ts.Control.Visibility = Visibility.Visible;
                ts.Control.Width = double.NaN;
                ts.Control.Height = double.NaN;
                ts.Control.UpdateLayout();
                ApplyFontSizeAndFamily(ts.Control, _fontSize);
            }
            else
            {
                if (ts.Control == null) continue;
                if (ts.Control == null) continue;
            ts.Control.Visibility = Visibility.Collapsed;
                ts.Control.Width = 0;
                ts.Control.Height = 0;
            }
        }

        if (isDocView)
        {
            if (ColTerminal != null) ColTerminal.Width = new GridLength(0);
            if (ColEditorSplitter != null) ColEditorSplitter.Width = new GridLength(0);
            if (ColEditor != null) ColEditor.Width = new GridLength(1, GridUnitType.Star);
            if (SplitterEditor != null) SplitterEditor.Visibility = Visibility.Collapsed;
            if (TerminalContainer != null) TerminalContainer.Visibility = Visibility.Collapsed;
            if (UcEditor != null) UcEditor.Visibility = Visibility.Visible;
            UpdateWorkspaceModeButton(isDocumentMode: true);
        }
        else
        {
            if (ColTerminal != null) ColTerminal.Width = new GridLength(1, GridUnitType.Star);
            if (ColEditorSplitter != null) ColEditorSplitter.Width = new GridLength(0);
            if (ColEditor != null) ColEditor.Width = new GridLength(0);
            if (SplitterEditor != null) SplitterEditor.Visibility = Visibility.Collapsed;
            if (TerminalContainer != null) TerminalContainer.Visibility = Visibility.Visible;
            if (UcEditor != null) UcEditor.Visibility = Visibility.Collapsed;
            UpdateWorkspaceModeButton(isDocumentMode: false);
        }
        RenderWorkspaceTabs();

        if (!string.IsNullOrEmpty(_activeTerminalId))
        {
            if (activeSession != null)
            {
                var (focusProjName, _) = GetActiveTerminalProjectFocus();
                string targetProject = string.IsNullOrWhiteSpace(focusProjName) || focusProjName.Contains("Global") ? "Alle Projekte (Global)" : focusProjName;
                if (!string.Equals(_uiStates.LastSelectedProject, targetProject, StringComparison.OrdinalIgnoreCase))
                {
                    _uiStates.LastSelectedProject = targetProject;
                    _projectSettings.LastSelectedProject = targetProject;
                    UpdateProjectComboBox();
                    UpdateActiveTabContent();
                    UpdateProjectFileWatcher();
                }
                else
                {
                    UpdateStatusBadges(immediate: true);
                }

                if (activeSession?.Control != null) Helpers.TerminalBufferManager.EnforceBufferLimit(activeSession.Control);
                try
                {
                    TxtChatInput?.Focus(FocusState.Programmatic);
                }
                catch { }

                if (activeSession != null && !string.IsNullOrEmpty(activeSession.ConversationId))
                {
                    string savedModel = LoadChatModel(activeSession.ConversationId);
                    if (activeSession.AgentType == "clawcode")
                    {
                        if (string.IsNullOrEmpty(savedModel) || !savedModel.Contains('/') || savedModel.Contains(' '))
                        {
                            savedModel = LoadClawCodeModelFromSettings();
                        }
                        if (string.IsNullOrEmpty(savedModel) || !savedModel.Contains('/') || savedModel.Contains(' '))
                        {
                            savedModel = ProjectSettingsData.DefaultClawCodeModel;
                        }

                        WriteModelToClawSettings(savedModel);
                    }
                    else
                    {
                        if (string.IsNullOrEmpty(savedModel))
                        {
                            savedModel = LoadAgyModelFromSettings();
                        }
                    }

                    if (!string.IsNullOrEmpty(savedModel))
                    {
                        if (TxtModelName != null) CurrentModelId = savedModel;
                        SaveChatModel(activeSession.ConversationId, savedModel);
                    }
                }

                _isUpdatingTglAutoReflexion = true;
                try
                {
                    if (UcPromptEditor?.TglAutoReflexion != null)
                    {
                        UcPromptEditor.TglAutoReflexion.IsChecked = activeSession?.IsAutoReflexionEnabled == true;
                    }
                }
                finally
                {
                    _isUpdatingTglAutoReflexion = false;
                }
            }
        }

        UpdateProjectFocusBadgeUI();
        UpdateTokenPeakMeter(false);
        UpdateRecommendationBanner(activeSession?.ConversationId);

        // Sidebar-Overlays verbergen, die zum vorherigen Kontext gehörten
        HideModelPickerPanel();
        if (UcTerminalShortcuts != null) UcTerminalShortcuts.Visibility = Visibility.Collapsed;
        if (PnlSystemCheckPanel != null) PnlSystemCheckPanel.Visibility = Visibility.Collapsed;

        // Forciertes Live-Update für geöffnete Sidebar-Panels bei Tabwechsel
        if (string.Equals(_uiStates.LastActiveTab, "history", StringComparison.OrdinalIgnoreCase) ||
            (string.Equals(_uiStates.LastActiveTab, "prompts", StringComparison.OrdinalIgnoreCase) && UcPromptsSidebar?.IsTemplatesMode == false))
        {
            UpdatePromptsTab(force: true);
        }

        SaveUiStates();
    }

    private void SwitchToTab(string filePath)
    {
        _currentEditingFilePath = filePath;
        foreach (var ts in _terminalSessions)
        {
            ts.IsDocumentViewActive = false;
            if (ts.Control == null) continue;
            ts.Control.Visibility = Visibility.Collapsed;
            ts.Control.Width = 0;
            ts.Control.Height = 0;
        }

        if (ColTerminal != null) ColTerminal.Width = new GridLength(0);
        if (ColEditorSplitter != null) ColEditorSplitter.Width = new GridLength(0);
        if (ColEditor != null) ColEditor.Width = new GridLength(1, GridUnitType.Star);
        if (SplitterEditor != null) SplitterEditor.Visibility = Visibility.Collapsed;

        if (TerminalContainer != null) TerminalContainer.Visibility = Visibility.Collapsed;
        if (EditorContainer != null) EditorContainer.Visibility = Visibility.Visible;
        if (UcEditor != null) UcEditor.Visibility = Visibility.Visible;
        UpdateWorkspaceModeButton(isDocumentMode: false);
        RenderWorkspaceTabs();
    }

    private void CloseTerminalTab(string terminalId)
    {
        var session = _terminalSessions.FirstOrDefault(t => t.Id == terminalId);
        if (session != null)
        {
            if (_terminalSessions.Count == 1)
            {
                var newSess = CreateNewTerminalSession("Neuer Chat");
                _activeTerminalId = newSess.Id;
                _initialTerminalId = newSess.Id;

                DisposeTerminalSession(session);
                if (session.Control != null) TerminalContainer?.Children.Remove(session.Control);
                _terminalSessions.Remove(session);

                SwitchToTerminalTab(newSess.Id);
                RefreshActiveTerminal(forceRestart: false, showNotice: false);
                return;
            }

            DisposeTerminalSession(session);
            TerminalContainer?.Children.Remove(session.Control);
            _terminalSessions.Remove(session);

            if (_activeTerminalId == terminalId)
            {
                _activeTerminalId = string.Empty;
            }
        }

        EnsureAtLeastOneTerminalSession();
        if (!string.IsNullOrEmpty(_activeTerminalId))
        {
            RefreshActiveTerminal(forceRestart: false, showNotice: false);
        }
        SaveUiStates();
    }

    private void EnsureAtLeastOneTerminalSession()
    {
        if (_terminalSessions == null || _terminalSessions.Count == 0)
        {
            TelemetryLogger.Log("[Terminal] No terminal sessions remaining after deletion. Opening a new terminal session automatically.");
            var newSess = CreateNewTerminalSession("Neuer Chat");
            _activeTerminalId = newSess.Id;
            _initialTerminalId = newSess.Id;
            SwitchToTerminalTab(newSess.Id);
        }
        else if (string.IsNullOrEmpty(_activeTerminalId) || !_terminalSessions.Any(s => s.Id == _activeTerminalId))
        {
            string currentProject = GetSelectedProjectName();
            bool isCurrentGlobal = string.IsNullOrWhiteSpace(currentProject) || currentProject.Contains("Global", StringComparison.OrdinalIgnoreCase) || currentProject.Equals("all", StringComparison.OrdinalIgnoreCase);

            var sameProjectSession = _terminalSessions.LastOrDefault(s =>
            {
                bool isSessionGlobal = string.IsNullOrWhiteSpace(s.ProjectName) || s.ProjectName.Contains("Global", StringComparison.OrdinalIgnoreCase) || s.ProjectName.Equals("all", StringComparison.OrdinalIgnoreCase);
                if (isCurrentGlobal && isSessionGlobal) return true;
                return !isCurrentGlobal && !isSessionGlobal && string.Equals(s.ProjectName, currentProject, StringComparison.OrdinalIgnoreCase);
            });
            
            var targetSession = sameProjectSession ?? _terminalSessions.LastOrDefault();
            if (targetSession != null)
            {
                _activeTerminalId = targetSession.Id;
            }
            else
            {
                TelemetryLogger.Log("[Terminal] No remaining sessions. Creating a new one automatically.");
                var newSess = CreateNewTerminalSession("Neuer Chat");
                _activeTerminalId = newSess.Id;
                _initialTerminalId = newSess.Id;
            }
            SwitchToTerminalTab(_activeTerminalId);
        }
        else
        {
            RenderWorkspaceTabs(force: true);
        }
    }

    private void CloseInitialPlaceholderTab(string? exceptSessionId = null)
    {
        if (string.IsNullOrEmpty(_initialTerminalId)) return;
        if (_initialTerminalId == exceptSessionId) return;

        var placeholder = _terminalSessions.FirstOrDefault(t => t.Id == _initialTerminalId);
        if (placeholder != null)
        {
            // 1. Wenn bereits eine ConversationId existiert, ist es NIEMALS ein ungenutzter Platzhalter!
            if (!string.IsNullOrEmpty(placeholder.ConversationId))
            {
                _initialTerminalId = null;
                return;
            }

            // 2. Wenn der Tab explizit als genutzt oder abgesendet markiert ist:
            if (placeholder.IsUsed || placeholder.HasPromptBeenDispatched)
            {
                _initialTerminalId = null;
                return;
            }

            // 3. Wenn der Tab bereits einen individuellen Titel erhalten hat (nicht mehr "Neuer Chat" oder leer):
            if (!string.IsNullOrWhiteSpace(placeholder.Title) && !placeholder.Title.Equals("Neuer Chat", StringComparison.OrdinalIgnoreCase))
            {
                _initialTerminalId = null;
                return;
            }

            // 4. ConPTY-Puffer prüfen: Wenn die CLI bereits substantiellen Output geliefert hat oder aktiv arbeitet:
            if (placeholder.Control?.ConPTYTerm != null)
            {
                string? buffer = Helpers.TerminalBufferManager.GetOutputLogText(placeholder.Control.ConPTYTerm);
                if (!string.IsNullOrEmpty(buffer))
                {
                    // Ein reiner ungenutzter Start-Prompt hat typischerweise < 1500 Zeichen.
                    // Wenn Benutzereingaben, Werkzeuge oder aktiver Output vorliegen, schützen!
                    if (buffer.Contains("USER_INPUT", StringComparison.OrdinalIgnoreCase) ||
                        buffer.Contains("Running", StringComparison.OrdinalIgnoreCase) ||
                        buffer.Contains("tool", StringComparison.OrdinalIgnoreCase) ||
                        buffer.Length > 4000)
                    {
                        TelemetryLogger.Log($"[Terminal Cleanup] Retaining placeholder tab '{placeholder.Title}' (ID: {placeholder.Id}) due to active terminal output ({buffer.Length} chars).");
                        placeholder.IsUsed = true;
                        _initialTerminalId = null;
                        return;
                    }
                }
            }

            TelemetryLogger.Log($"[Terminal Cleanup] Closing unused initial placeholder tab '{placeholder.Title}' (ID: {placeholder.Id})");
            DisposeTerminalSession(placeholder);
            TerminalContainer?.Children.Remove(placeholder.Control);
            _terminalSessions.Remove(placeholder);

            if (_activeTerminalId == placeholder.Id)
            {
                _activeTerminalId = string.Empty;
            }
            RenderWorkspaceTabs(force: true);
        }

        _initialTerminalId = null;
    }

    private void DisposeTerminalSession(TerminalTabSession session)
    {
        try
        {
            if (_terminalEventUnsubscribers.TryGetValue(session.Id, out var unsubscribers))
            {
                foreach (var unsub in unsubscribers)
                {
                    try { unsub(); } catch { }
                }
                _terminalEventUnsubscribers.Remove(session.Id);
            }

            DisposeTerminalControl(session.Control);
        }
        catch { }
    }

    private void DisposeTerminalControl(EasyWindowsTerminalControl.EasyTerminalControl? control)
    {
        if (control == null) return;
        try
        {
            var conPty = control.ConPTYTerm;
            int pid = 0;
            IDisposable? disposablePty = conPty as IDisposable;
            if (conPty != null)
            {
                try
                {
                    var processProp = conPty.GetType().GetProperty("Process");
                    if (processProp != null)
                    {
                        var procObj = processProp.GetValue(conPty);
                        if (procObj is System.Diagnostics.Process p)
                        {
                            pid = p.Id;
                        }
                        else if (procObj != null)
                        {
                            try
                            {
                                dynamic dynProc = procObj;
                                try { pid = (int)dynProc.Id; } catch { }
                                if (pid == 0) try { pid = (int)dynProc.ProcessId; } catch { }
                                if (pid == 0) try { pid = (int)dynProc.Pid; } catch { }
                                if (pid == 0) try { pid = (int)dynProc.Process.Id; } catch { }
                            }
                            catch { }

                            if (pid == 0)
                            {
                                foreach (var prop in procObj.GetType().GetProperties())
                                {
                                    if (prop.Name == "Id" || prop.Name == "ProcessId" || prop.Name == "Pid")
                                    {
                                        try { pid = Convert.ToInt32(prop.GetValue(procObj)); break; } catch { }
                                    }
                                }
                            }
                        }
                    }

                    var consoleField = conPty.GetType().GetField("TheConsole", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                    if (consoleField != null)
                    {
                        var consoleObj = consoleField.GetValue(conPty);
                        if (consoleObj != null)
                        {
                            disposablePty ??= consoleObj as IDisposable;
                            if (pid == 0)
                            {
                                try
                                {
                                    dynamic dynConsole = consoleObj;
                                    try { pid = (int)dynConsole.ProcessId; } catch { }
                                    if (pid == 0) try { pid = (int)dynConsole.Id; } catch { }
                                    if (pid == 0) try { pid = (int)dynConsole.Pid; } catch { }
                                    if (pid == 0) try { pid = (int)dynConsole.Process.Id; } catch { }
                                }
                                catch { }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    TelemetryLogger.Log($"[Terminal Cleanup] Error extracting PID: {ex.Message}");
                }

                TelemetryLogger.Log($"[Terminal Cleanup] Extracted PID: {pid}");

                Helpers.TerminalBufferManager.ClearBuffer(control);

                try { conPty.CloseStdinToApp(); } catch { }
                try { (conPty as Microsoft.Terminal.Wpf.ITerminalConnection)?.Close(); } catch { }

                if (pid > 0)
                {
                    KillProcessTreeAndDispose(pid, disposablePty);
                }
                else
                {
                    try { disposablePty?.Dispose(); } catch { }
                }

                try { (conPty.ConsoleOutStream as IDisposable)?.Dispose(); } catch { }
                try { control.DisconnectConPTYTerm(); } catch { }
            }

            // WinUI 3 TermControl entkoppeln (Connection loesen).
            // WICHTIG: Niemals 'termContainer.Dispose()' aufrufen! Der HwndHost in Microsoft.Terminal.WinUI3.dll
            // hat einen Bug in DestroyWindow(): CheckAccess() liefert fest 'false' und DispatcherInvoke/Enqueue
            // fuehrt die Action auf dem UI-Thread sofort synchron aus -> endlose Rekursion & StackOverflow (0xc00000fd).
            var innerTerminal = control.Terminal;
            if (innerTerminal != null)
            {
                try { innerTerminal.Connection = null; } catch { }
            }
        }
        catch { }
    }

    private void KillProcessTreeAndDispose(int pid, IDisposable? ptyDisposable)
    {
        try
        {
            if (pid > 0)
            {
                try
                {
                    using var proc = System.Diagnostics.Process.GetProcessById(pid);
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(2000);
                }
                catch (ArgumentException) { /* Process already exited */ }
                catch (InvalidOperationException) { /* Process already exited */ }
                catch (System.ComponentModel.Win32Exception) { /* Access denied or already exited */ }
            }
        }
        catch { }
        finally
        {
            try { ptyDisposable?.Dispose(); } catch { }
        }
    }

    private void ShowSidebarRefreshMenu(FrameworkElement? targetElement)
    {
        if (targetElement == null) return;
        try
        {
            var flyout = new MenuFlyout { MenuFlyoutPresenterStyle = (Microsoft.UI.Xaml.Style)Application.Current.Resources["AgyMenuFlyoutPresenterStyle"] };

            var itemRefreshWorkspace = new MenuFlyoutItem
            {
                Text = "Workspace neu einlesen (Chats, Projekte, Git)",
                Icon = new ImageIcon { Source = CreateHighResSvg("ms-appx:///Assets/Icons/folder.svg") }
            };
            ToolTipService.SetToolTip(itemRefreshWorkspace, "Liest alle Chats, Projektdateien, Git-Status und Notizen frisch ein.");
            itemRefreshWorkspace.Click += (s, args) =>
            {
                _ = LoadChatsAsync();
                ScanAndPopulateProjects();
                UpdateActiveTabContent();
                AnimateRedrawButtonIcon();
            };
            flyout.Items.Add(itemRefreshWorkspace);

            var itemSoft = new MenuFlyoutItem
            {
                Text = "Terminal neu rendern (Soft-Redraw) [F5]",
                Icon = new ImageIcon { Source = CreateHighResSvg("ms-appx:///Assets/Icons/refresh-cw.svg") }
            };
            ToolTipService.SetToolTip(itemSoft, "Führt einen 40ms Micro-Resize aus, um ConPTY neu zu zeichnen, ohne laufende Befehle abzubrechen.");
            itemSoft.Click += async (s, args) => await TriggerTerminalMicroResizeRedrawAsync(showNotice: true);
            flyout.Items.Add(itemSoft);

            var itemRefit = new MenuFlyoutItem
            {
                Text = "Puffer bereinigen & Re-Fit",
                Icon = new ImageIcon { Source = CreateHighResSvg("ms-appx:///Assets/Icons/zap.svg") }
            };
            ToolTipService.SetToolTip(itemRefit, "Prüft Puffer-Grenzen, Schriftgröße und Fenstermaße.");
            itemRefit.Click += (s, args) => RefreshActiveTerminal(forceRestart: false, showNotice: true);
            flyout.Items.Add(itemRefit);

            flyout.Items.Add(new MenuFlyoutSeparator());

            var itemRestart = new MenuFlyoutItem
            {
                Text = "Sitzung komplett neustarten (Hard-Reset)",
                Icon = new ImageIcon { Source = CreateHighResSvg("ms-appx:///Assets/Icons/history.svg") }
            };
            ToolTipService.SetToolTip(itemRestart, "Beendet den Prozess und startet eine neue Terminal-Sitzung.");
            itemRestart.Click += (s, args) => RefreshActiveTerminal(forceRestart: true, showNotice: true);
            flyout.Items.Add(itemRestart);

            flyout.ShowAt(targetElement);
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[ShowSidebarRefreshMenu Error] {ex.Message}");
        }
    }

    private bool _isMicroResizeInProgress = false;

    public async Task TriggerTerminalMicroResizeRedrawAsync(bool showNotice = false)
    {
        if (_isMicroResizeInProgress) return;
        _isMicroResizeInProgress = true;

        try
        {
            TelemetryLogger.Log("[Terminal Redraw] TriggerTerminalMicroResizeRedrawAsync starting.");
            AnimateRedrawButtonIcon();

            if (!string.IsNullOrEmpty(_currentEditingFilePath))
            {
                OpenFileInEditor(_currentEditingFilePath);
                if (showNotice) ShowNotice("Datei aktualisiert", $"'{Path.GetFileName(_currentEditingFilePath)}' neu geladen.", InfoBarSeverity.Informational);
                return;
            }

            var session = _terminalSessions.FirstOrDefault(t => t.Id == _activeTerminalId) ?? _terminalSessions.FirstOrDefault();
            if (session?.Control == null)
            {
                if (showNotice) ShowNotice("Terminal Redraw", "Keine aktive Konsole gefunden.", InfoBarSeverity.Warning);
                return;
            }

            var term = session.Control;
            // Micro-Resize Nudge: Margins um 4 Pixel verändern, damit ConPTY ein echtes ResizePseudoConsole-Event empfängt
            var origMargin = term.Margin;
            term.Margin = new Thickness(origMargin.Left, origMargin.Top, origMargin.Right + 4, origMargin.Bottom);
            term.UpdateLayout();

            // Kurze Latenz für ConPTY / WinUI Terminal Pipeline
            await Task.Delay(40);

            // Ursprüngliche Ausrichtung wiederherstellen
            term.Margin = origMargin;
            term.UpdateLayout();

            // Puffergröße validieren & Schrift anwenden
            Helpers.TerminalBufferManager.EnforceBufferLimit(term);
            ApplyFontSizeAndFamily(term, _fontSize);

            // Fokus nahtlos zurücksetzen
            try
            {
                term.Focus(FocusState.Programmatic);
            }
            catch { }

            if (showNotice)
            {
                ShowNotice("Terminal neu gerendert", "Anzeigepuffer wurde erfolgreich per Micro-Resize neu gezeichnet.", InfoBarSeverity.Informational);
            }
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[TriggerTerminalMicroResizeRedrawAsync Error] {ex.Message}");
        }
        finally
        {
            _isMicroResizeInProgress = false;
        }
    }

    private void AnimateRedrawButtonIcon()
    {
        try
        {
            if (RotateRefreshSidebar != null)
            {
                var anim = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
                {
                    From = 0,
                    To = 360,
                    Duration = new Duration(TimeSpan.FromMilliseconds(450)),
                    EnableDependentAnimation = true
                };
                Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(anim, RotateRefreshSidebar);
                Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(anim, "Angle");

                var sb = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
                sb.Children.Add(anim);
                sb.Begin();
            }
        }
        catch { }
    }

    private void BtnRefreshTerminal_Click(object sender, RoutedEventArgs e)
    {
        TelemetryLogger.Log($"[Click Trace] {nameof(BtnRefreshTerminal_Click)} triggered.");
        if (!string.IsNullOrEmpty(_currentEditingFilePath))
        {
            OpenFileInEditor(_currentEditingFilePath);
            ShowNotice("Datei neu geladen", $"'{Path.GetFileName(_currentEditingFilePath)}' wurde von der Festplatte aktualisiert.", InfoBarSeverity.Informational);
        }
        else
        {
            RefreshActiveTerminal(forceRestart: true);
        }
    }

    private void RefreshActiveTerminal(bool forceRestart = false, bool showNotice = true)
    {
        if (string.IsNullOrEmpty(_activeTerminalId) && _terminalSessions.Count > 0)
        {
            _activeTerminalId = _terminalSessions[0].Id;
        }

        var session = _terminalSessions.FirstOrDefault(t => t.Id == _activeTerminalId);
        if (session == null) return;

        if (forceRestart)
        {
            TelemetryLogger.Log($"[Terminal Refresh] Force restarting terminal session {session.Id} ('{session.Title}').");
            string title = session.Title;
            string? convId = session.ConversationId;
            string? agentType = session.AgentType;

            string? customCmd = null;
            if (agentType == "clawcode" || (session.Control?.StartupCommandLine != null && session.Control.StartupCommandLine.Contains("claw")))
            {
                customCmd = session.Control?.StartupCommandLine;
            }

            string? projName = session.ProjectName;
            string? projPath = session.ProjectPath;

            DisposeTerminalSession(session);
            if (TerminalContainer != null && session.Control != null)
            {
                TerminalContainer.Children.Remove(session.Control);
            }
            _terminalSessions.Remove(session);

            var newSess = CreateNewTerminalSession(title, convId, customCmd, projName, projPath);
            SwitchToTerminalTab(newSess.Id);
            if (showNotice) ShowNotice("Terminal-Session neu gestartet", $"Die CLI-Session '{title}' wurde neu initialisiert.", InfoBarSeverity.Success);
            return;
        }

        TelemetryLogger.Log($"[Terminal Refresh] Performing layout re-fit & font theme update for active terminal {session.Id}.");
        EnsureTerminalControlInitialized(session);
        if (session.Control != null)
        {
            Helpers.TerminalBufferManager.EnforceBufferLimit(session.Control);
            session.Control.Visibility = Visibility.Visible;
            session.Control.Width = double.NaN;
            session.Control.Height = double.NaN;
            session.Control.UpdateLayout();
            ApplyFontSizeAndFamily(session.Control, _fontSize);
            try
            {
                session.Control.Focus(FocusState.Programmatic);
            }
            catch { }
        }
        if (showNotice) ShowNotice("Terminal Re-Fit", "Das Terminal-Layout wurde neu berechnet und gerendert.", InfoBarSeverity.Informational);
    }

    private void BtnCloseOtherTabs_Click(object sender, RoutedEventArgs e)
    {
        TelemetryLogger.Log($"[Click Trace] {nameof(BtnCloseOtherTabs_Click)} triggered.");

        if (!string.IsNullOrEmpty(_currentEditingFilePath))
        {
            string activeFile = _currentEditingFilePath;
            _openTabFilePaths.RemoveAll(p => !string.Equals(p, activeFile, StringComparison.OrdinalIgnoreCase));
            RenderWorkspaceTabs(force: true);
            ShowNotice("Tab-Verwaltung", $"Andere Tabs geschlossen. '{Path.GetFileName(activeFile)}' bleibt geöffnet.", InfoBarSeverity.Informational);
        }
        else
        {
            _openTabFilePaths.Clear();

            var otherSessions = _terminalSessions.Where(s => s.Id != _activeTerminalId).ToList();
            foreach (var session in otherSessions)
            {
                DisposeTerminalSession(session);
                if (session.Control != null) TerminalContainer?.Children.Remove(session.Control);
                _terminalSessions.Remove(session);
            }

            if (!string.IsNullOrEmpty(_activeTerminalId))
            {
                SwitchToTerminalTab(_activeTerminalId);
            }
            else
            {
                EnsureAtLeastOneTerminalSession();
            }
            RenderWorkspaceTabs(force: true);
            ShowNotice("Tab-Verwaltung", "Andere Tabs geschlossen.", InfoBarSeverity.Informational);
        }
    }

    private bool TryBuildClawCodeStartupCommand(
        string conversationId,
        string workingDirectory,
        ref string title,
        out string? startupCommand,
        out string? errorMessage)
    {
        startupCommand = null;
        errorMessage = "Externer Agent ist in der Community Edition nicht aktiviert.";
        return false;
    }
}


