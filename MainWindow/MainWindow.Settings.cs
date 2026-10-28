using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using AgyCliDashboard.Helpers;

namespace AgyCliDashboard;

public sealed partial class MainWindow : Window
{
    private string _ruleControlPath => AppConfigPaths.RuleControlPath;
    private string _projectRulesPath => AppConfigPaths.ProjectRulesPath;
    private string _uiStatesFilePath => AppConfigPaths.UiStatesFilePath;

    private void LoadProjectSettings()
    {
        try
        {
            var loaded = Services.FileTimestampCache.GetOrLoadSync(_settingsFilePath, filePath =>
            {
                if (File.Exists(filePath))
                {
                    string json = File.ReadAllText(filePath);
                    return JsonSerializer.Deserialize<ProjectSettingsData>(json, _jsonOptions);
                }
                return null;
            });
            if (loaded != null)
            {
                _projectSettings = loaded;
                if (_projectSettings.TerminalFontSize >= 8 && _projectSettings.TerminalFontSize <= 72)
                {
                    _baseTerminalFontSize = _projectSettings.TerminalFontSize;
                    _fontSize = _baseTerminalFontSize;
                    if (TxtFontSize != null) TxtFontSize.Text = _fontSize.ToString();
                }
            }
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[Settings] Error loading project settings: {ex.Message}");
        }

        _projectSettings ??= new ProjectSettingsData();

        if (_projectSettings.AutoPushIntervalMinutes <= 0)
        {
            _projectSettings.AutoPushIntervalMinutes = 30;
        }

        _projectSettings.EnabledAutoReflexionProjects ??= new List<string>();
        if (_projectSettings.DisabledAutoReflexionProjects == null)
        {
            _projectSettings.DisabledAutoReflexionProjects = new List<string>();
        }

        if (string.IsNullOrWhiteSpace(_projectSettings.BaseFolder) || !Directory.Exists(_projectSettings.BaseFolder))
        {
            _projectSettings.BaseFolder = ProjectSettingsData.GetDefaultBaseFolder();
        }

        TxtProjectsBaseFolder.Text = _projectSettings.BaseFolder;
        ScanAndPopulateProjects();
    }

    private void ScanAndPopulateProjects()
    {
        _allProjects.Clear();
        if (Directory.Exists(_projectSettings.BaseFolder))
        {
            try
            {
                var dirs = Directory.GetDirectories(_projectSettings.BaseFolder);
                var tempProjects = new List<ProjectItemModel>();
                foreach (var dir in dirs)
                {
                    string dirName = Path.GetFileName(dir);
                    bool isHidden = _projectSettings.HiddenProjects.Contains(dirName, StringComparer.OrdinalIgnoreCase);
                    bool isAutoReflexion = !(_projectSettings.DisabledAutoReflexionProjects?.Contains(dirName, StringComparer.OrdinalIgnoreCase) ?? false);
                    var item = new ProjectItemModel
                    {
                        Name = dirName,
                        Path = dir,
                        IsVisible = !isHidden,
                        IsAutoReflexionEnabled = isAutoReflexion
                    };
                    EnsureProjectTodoFile(dir, dirName);
                    tempProjects.Add(item);
                }

                // Sort: Projects alphabetically
                var sorted = tempProjects.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase);

                foreach (var p in sorted)
                {
                    _allProjects.Add(p);
                }
            }
            catch { }
        }
        UpdateProjectComboBox();
    }

    private static void EnsureProjectTodoFile(string dir, string dirName)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return;
            if (!string.IsNullOrWhiteSpace(dirName) && dirName.EndsWith("-public", StringComparison.OrdinalIgnoreCase)) return;
            string todoPath = Path.Combine(dir, "TODO.md");
            string todoLower = Path.Combine(dir, "todo.md");
            if (!File.Exists(todoPath) && !File.Exists(todoLower))
            {
                string content = $"# {dirName} TODOs & Notizen\r\n\r\n- [ ] Erste Projektaufgabe erfassen...\r\n";
                File.WriteAllText(todoPath, content, System.Text.Encoding.UTF8);
            }
        }
        catch { }
    }

    public bool GetProjectAutoReflexionDefault(string? projectName)
    {
        if (string.IsNullOrWhiteSpace(projectName) ||
            projectName.Contains("Global", StringComparison.OrdinalIgnoreCase) ||
            projectName.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            projectName = _projectSettings?.LastSelectedProject;
        }

        if (!string.IsNullOrWhiteSpace(projectName) && (projectName.Contains('/') || projectName.Contains('\\')))
        {
            projectName = Path.GetFileName(projectName.TrimEnd('\\', '/'));
        }

        if (!string.IsNullOrWhiteSpace(projectName) && _projectSettings?.DisabledAutoReflexionProjects != null)
        {
            if (_projectSettings.DisabledAutoReflexionProjects.Contains(projectName, StringComparer.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private void SaveProjectSettings(bool refreshUI = true)
    {
        try
        {
            _projectSettings.BaseFolder = !string.IsNullOrWhiteSpace(TxtProjectsBaseFolder?.Text) 
                ? TxtProjectsBaseFolder.Text 
                : ProjectSettingsData.GetDefaultBaseFolder();
            _projectSettings.HiddenProjects = _allProjects
                .Where(p => !p.IsVisible)
                .Select(p => p.Name)
                .ToList();
            _projectSettings.EnabledAutoReflexionProjects = _allProjects
                .Where(p => p.IsAutoReflexionEnabled)
                .Select(p => p.Name)
                .ToList();
            _projectSettings.DisabledAutoReflexionProjects = _allProjects
                .Where(p => !p.IsAutoReflexionEnabled)
                .Select(p => p.Name)
                .ToList();

            string? dir = Path.GetDirectoryName(_settingsFilePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string json = JsonSerializer.Serialize(_projectSettings, _jsonOptions);
            WriteAllTextAtomic(_settingsFilePath, json);
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"SaveProjectSettings error: {ex.Message}");
        }

        SyncRulesToGeminiMd();

        if (refreshUI)
        {
            UpdateProjectComboBox();
        }
    }

    private void LoadUiStates()
    {
        try
        {
            var loaded = Services.FileTimestampCache.GetOrLoadSync(_uiStatesFilePath, filePath =>
            {
                if (File.Exists(filePath))
                {
                    string json = File.ReadAllText(filePath);
                    return JsonSerializer.Deserialize<UiStatesData>(json, _jsonOptions);
                }
                return null;
            });
            if (loaded != null)
            {
                _uiStates = loaded;
                _longPressTarget = _uiStates.LongPressTarget ?? string.Empty;
                _isDeepThinkSticky = _uiStates.IsDeepThinkSticky;
                if (_isDeepThinkSticky) _isDeepThinkEnabled = true;
                if (ChkRestoreSessions != null) ChkRestoreSessions.IsChecked = _uiStates.RestoreOpenSessionsOnStartup;
            }
            else if (File.Exists(_lastProjectFilePath))
            {
                string proj = File.ReadAllText(_lastProjectFilePath).Trim();
                if (!string.IsNullOrWhiteSpace(proj))
                {
                    _uiStates.LastSelectedProject = proj;
                }
            }
            else if (!string.IsNullOrWhiteSpace(_projectSettings.LastSelectedProject))
            {
                _uiStates.LastSelectedProject = _projectSettings.LastSelectedProject;
            }
            _uiStates.OpenSessions ??= new();
        }
        catch { }
    }

    private void SaveUiStates()
    {
        if (_isRestoringSessions) return;
        try
        {
            _uiStates.LastSelectedProject = GetSelectedProjectName();
            _uiStates.IsSidebarVisible = _isSidebarVisible;

            if (_isSessionsRestored)
            {
                if (_uiStates.RestoreOpenSessionsOnStartup)
                {
                    var sessionsToSave = new List<SavedChatSessionState>();
                    foreach (var s in _terminalSessions)
                    {
                        if (!string.IsNullOrWhiteSpace(s.ConversationId))
                        {
                            sessionsToSave.Add(new SavedChatSessionState
                            {
                                ConversationId = s.ConversationId,
                                Title = s.Title,
                                AgentType = s.AgentType,
                                ProjectName = s.ProjectName,
                                ProjectPath = s.ProjectPath,
                                IsActive = (s.Id == _activeTerminalId),
                                IsAutoReflexionEnabled = s.IsAutoReflexionEnabled,
                                IsTicketSession = s.IsTicketSession
                            });
                        }
                    }
                    _uiStates.OpenSessions = sessionsToSave;

                    var activeSession = _terminalSessions.FirstOrDefault(t => t.Id == _activeTerminalId);
                    _uiStates.LastActiveConversationId = activeSession?.ConversationId;
                }
                else
                {
                    _uiStates.OpenSessions.Clear();
                    _uiStates.LastActiveConversationId = null;
                }
            }

            string json = JsonSerializer.Serialize(_uiStates, _jsonOptions);
            WriteAllTextAtomic(_uiStatesFilePath, json);
            TriggerCoordinationSyncDebounced();
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"SaveUiStates error: {ex.Message}");
        }
    }

    private void RestoreUiLayout()
    {
        _isSidebarVisible = _uiStates.IsSidebarVisible;
        ApplySidebarWidth();
    }

    private void RestoreActiveTab()
    {
        string tabTag = _uiStates.LastActiveTab ?? "chats";
        Button? targetBtn = tabTag switch
        {
            "history" => TabHistoryBtn,
            "prompts" => TabPromptsBtn,
            "files" => TabFilesBtn,
            "docs" => TabDocsBtn,
            "git" => TabGitBtn,
            "notes" => TabNotesBtn,
            "todos" => TabNotesBtn,
            _ => TabChatsBtn
        };

        if (targetBtn != null)
        {
            TabNav_Click(targetBtn, new RoutedEventArgs());
        }
    }

    private string GetSelectedProjectName()
    {
        if (CmbProjectSelector?.SelectedItem != null)
        {
            if (CmbProjectSelector.SelectedItem is ProjectSelectorItemModel psi)
            {
                if (!string.IsNullOrWhiteSpace(psi.Name))
                {
                    return psi.Name;
                }
            }

            string raw = CmbProjectSelector.SelectedItem is ComboBoxItem item
                ? (item.Content?.ToString() ?? string.Empty)
                : (CmbProjectSelector.SelectedItem.ToString() ?? string.Empty);

            if (!string.IsNullOrWhiteSpace(raw))
            {
                return raw;
            }
        }

        if (!string.IsNullOrWhiteSpace(_uiStates.LastSelectedProject))
        {
            return _uiStates.LastSelectedProject;
        }

        return "Alle Projekte (Global)";
    }

    private void UpdateProjectComboBox()
    {
        if (CmbProjectSelector == null) return;

        string target = _uiStates.LastSelectedProject ?? string.Empty;

        CmbProjectSelector.SelectionChanged -= CmbProjectSelector_SelectionChanged;

        var itemsList = new List<ProjectSelectorItemModel>
        {
            new ProjectSelectorItemModel
            {
                Name = "Alle Projekte (Global)",
                DisplayName = "Alle Projekte (Global)",
                IsBoss = false
            }
        };

        // Sort: Projects alphabetically
        var visibleProjects = _allProjects.Where(p => p.IsVisible).ToList();
        var sortedProjects = visibleProjects.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var proj in sortedProjects)
        {
            bool isBoss = false;
            itemsList.Add(new ProjectSelectorItemModel
            {
                Name = proj.Name,
                DisplayName = proj.Name,
                IsBoss = isBoss
            });
        }

        CmbProjectSelector.ItemsSource = itemsList;

        int selectedIndex = 0;
        if (!string.IsNullOrWhiteSpace(target) && !target.Contains("Global", StringComparison.OrdinalIgnoreCase))
        {
            int foundIdx = itemsList.FindIndex(item => string.Equals(item.Name, target, StringComparison.OrdinalIgnoreCase));
            if (foundIdx >= 0) selectedIndex = foundIdx;
        }

        CmbProjectSelector.SelectedIndex = selectedIndex;
        CmbProjectSelector.SelectionChanged += CmbProjectSelector_SelectionChanged;

        UpdateProjectFocusBadgeUI();
    }

    private void BtnProjectSettings_Click(object sender, RoutedEventArgs e)
    {
        TelemetryLogger.Log($"[Click Trace] {nameof(BtnProjectSettings_Click)} triggered.");
        if (PnlInlineProjectSettings != null)
        {
            bool isCurrentlyVisible = PnlInlineProjectSettings.Visibility == Visibility.Visible;
            if (isCurrentlyVisible)
            {
                SaveProjectSettings();
            }
            PnlInlineProjectSettings.Visibility = isCurrentlyVisible ? Visibility.Collapsed : Visibility.Visible;
            if (!isCurrentlyVisible)
            {
                TxtProjectsBaseFolder.Text = _projectSettings.BaseFolder;
                ScanAndPopulateProjects();
                if (ChkRestoreSessions != null)
                {
                    ChkRestoreSessions.IsChecked = _uiStates.RestoreOpenSessionsOnStartup;
                }
                // TicketAutoStart in Community Edition deaktiviert
                UpdateLanguageUiState();
            }
        }
    }

    private void ChkRestoreSessions_Click(object sender, RoutedEventArgs e)
    {
        TelemetryLogger.Log($"[Click Trace] {nameof(ChkRestoreSessions_Click)} triggered.");
        _uiStates.RestoreOpenSessionsOnStartup = ChkRestoreSessions?.IsChecked == true;
        SaveUiStates();
    }

    private void ChkTicketAutoStart_Click(object sender, RoutedEventArgs e) { }

    private bool _isUpdatingLanguageUi = false;

    private void BtnLanguageToggle_Click(object sender, RoutedEventArgs e)
    {
        TelemetryLogger.Log($"[Click Trace] {nameof(BtnLanguageToggle_Click)} triggered.");
        string current = Services.LocalizationService.Instance.CurrentLanguage;
        string newLang = string.Equals(current, "de", StringComparison.OrdinalIgnoreCase) ? "en" : "de";
        _projectSettings.Language = newLang;
        SaveProjectSettings(refreshUI: false);
        Services.LocalizationService.Instance.SetLanguage(newLang);
        ShowNotice(Loc.Tr("Common.Active", "Aktiv"), Loc.Format("Chat.LanguageToggled", newLang.ToUpperInvariant()), InfoBarSeverity.Informational);
    }

    private void CmbLanguage_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingLanguageUi) return;
        TelemetryLogger.Log($"[Selection Trace] {nameof(CmbLanguage_SelectionChanged)} triggered.");
        if (CmbLanguage?.SelectedItem is ComboBoxItem item && item.Tag is string tag)
        {
            if (!string.Equals(_projectSettings.Language, tag, StringComparison.OrdinalIgnoreCase))
            {
                _projectSettings.Language = tag;
                SaveProjectSettings(refreshUI: false);
                Services.LocalizationService.Instance.SetLanguage(tag);
                ShowNotice(Loc.Tr("Common.Active", "Aktiv"), Loc.Format("Chat.LanguageToggled", Services.LocalizationService.Instance.CurrentLanguage.ToUpperInvariant()), InfoBarSeverity.Informational);
            }
        }
    }

    private void UpdateLanguageUiState()
    {
        try
        {
            _isUpdatingLanguageUi = true;
            string current = Services.LocalizationService.Instance.CurrentLanguage;
            if (TxtLanguageIndicator != null)
            {
                TxtLanguageIndicator.Text = current.ToUpperInvariant();
            }
            if (BtnLanguageToggle != null)
            {
                ToolTipService.SetToolTip(BtnLanguageToggle, Loc.Tr("Toolbar.LanguageToggleTooltip", "Sprache wechseln (DE / EN)"));
            }

            if (TxtSettingsTitle != null) TxtSettingsTitle.Text = Loc.Tr("Settings.Title", "Projekteinstellungen");
            if (TxtSettingsBaseFolder != null) TxtSettingsBaseFolder.Text = Loc.Tr("Settings.MasterFolder", "Master-Ordner für Projekte:");
            if (TxtSettingsProjectsVisible != null) TxtSettingsProjectsVisible.Text = Loc.Tr("Settings.ProjectsVisible", "Projekte (Sichtbar):");
            if (TxtSettingsDefaultReflection != null) TxtSettingsDefaultReflection.Text = Loc.Tr("Settings.DefaultReflection", "Standard-Reflexion:");
            if (TxtSettingsRestoreSessions != null) TxtSettingsRestoreSessions.Text = Loc.Tr("Settings.RestoreSessions", "Offene Chats bei Neustart wiederherstellen");
            if (TxtSettingsTicketAutoStart != null) TxtSettingsTicketAutoStart.Text = Loc.Tr("Settings.TicketAutoStart", "Google Chat Ticket Auto-Start aktivieren");
            if (TxtSettingsLanguage != null) TxtSettingsLanguage.Text = Loc.Tr("Settings.LanguageLabel", "Sprache / Language:");
            if (BtnCloseInlineSettings != null) BtnCloseInlineSettings.Content = Loc.Tr("Settings.Done", "Fertig");

            if (CmbLanguage != null)
            {
                string targetTag = string.IsNullOrWhiteSpace(_projectSettings.Language) ? "auto" : _projectSettings.Language.ToLowerInvariant();
                int targetIndex = 0;
                for (int i = 0; i < CmbLanguage.Items.Count; i++)
                {
                    if (CmbLanguage.Items[i] is ComboBoxItem cbi)
                    {
                        string tag = cbi.Tag?.ToString()?.ToLowerInvariant() ?? "";
                        if (tag == "auto") cbi.Content = Loc.Tr("Settings.LanguageAuto", "Automatisch (System)");
                        else if (tag == "de") cbi.Content = Loc.Tr("Settings.LanguageDe", "Deutsch (DE)");
                        else if (tag == "en") cbi.Content = Loc.Tr("Settings.LanguageEn", "English (EN)");

                        if (tag == targetTag)
                        {
                            targetIndex = i;
                        }
                    }
                }
                if (CmbLanguage.SelectedIndex != targetIndex)
                {
                    CmbLanguage.SelectedIndex = targetIndex;
                }
            }
        }
        finally
        {
            _isUpdatingLanguageUi = false;
        }
    }

    private Dictionary<string, List<CustomInjectionItem>> LoadProjectRulesData()
    {
        Dictionary<string, List<CustomInjectionItem>> result = new Dictionary<string, List<CustomInjectionItem>>();
        try
        {
            var loaded = Services.FileTimestampCache.GetOrLoadSync(_projectRulesPath, filePath =>
            {
                if (File.Exists(filePath))
                {
                    string json = File.ReadAllText(filePath);
                    return JsonSerializer.Deserialize<Dictionary<string, List<CustomInjectionItem>>>(json, _jsonOptions);
                }
                return null;
            });
            if (loaded != null)
            {
                foreach (var list in loaded.Values)
                {
                    foreach (var item in list)
                    {
                        if (item.Content != null && item.Content.StartsWith("HINWEIS:", StringComparison.OrdinalIgnoreCase))
                        {
                            item.Content = item.Content.Substring(8).Trim();
                        }
                    }
                }
                result = loaded;
            }
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"LoadProjectRulesData ERROR: {ex.Message}");
        }

        if (!File.Exists(_projectRulesPath))
        {
            SaveProjectRulesData(result);
        }

        return result;
    }

    private readonly object _rulesSyncLock = new();

    private RuleControlData LoadRuleControlData()
    {
        lock (_rulesSyncLock)
        {
            RuleControlData data = new RuleControlData();
            try
            {
                var loaded = Services.FileTimestampCache.GetOrLoadSync(_ruleControlPath, filePath =>
                {
                    if (File.Exists(filePath))
                    {
                        string json = File.ReadAllText(filePath);
                        return JsonSerializer.Deserialize<RuleControlData>(json, _jsonOptions);
                    }
                    return null;
                });
                if (loaded != null) data = loaded;
            }
            catch { }

            if (data.custom_global_injections != null)
            {
                foreach (var item in data.custom_global_injections)
                {
                    if (item.Content != null && item.Content.StartsWith("HINWEIS:", StringComparison.OrdinalIgnoreCase))
                    {
                        item.Content = item.Content.Substring(8).Trim();
                    }
                }
            }

            EnsureDefaultGlobalRules(data);
            return data;
        }
    }

    private static string NormalizeRuleKey(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;
        string clean = name.Trim().ToLowerInvariant();
        // Häufige doppelt kodierte UTF-8 Sequenzen (Mojibake) und Ersatzzeichen auflösen
        clean = clean.Replace("ã¶", "ö").Replace("ã¤", "ä").Replace("ã¼", "ü")
                     .Replace("ã„", "ä").Replace("ã–", "ö").Replace("ãœ", "ü")
                     .Replace("ãÿ", "ß").Replace("â€™", "'").Replace("â€˜", "'")
                     .Replace("â€ž", "\"").Replace("â€œ", "\"").Replace("‚", "'").Replace("‘", "'").Replace("’", "'").Replace("“", "\"").Replace("”", "\"");
        clean = clean.Replace("\ufffd-ffne", "oeffne").Replace("\ufffd-", "").Replace("\ufffd", "");
        // Umlaute für stabilen Namensabgleich normalisieren
        clean = clean.Replace("ö", "oe").Replace("ä", "ae").Replace("ü", "ue").Replace("ß", "ss");
        // Alle Sonderzeichen & Leerzeichen entfernen
        var sb = new StringBuilder();
        foreach (char c in clean)
        {
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    private void EnsureDefaultGlobalRules(RuleControlData data)
    {
        if (data.custom_global_injections == null) data.custom_global_injections = new List<CustomInjectionItem>();

        // 1. Bereits vorhandene Duplikate bereinigen (z. B. durch frühere Kodierungsunterschiede)
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var deduped = new List<CustomInjectionItem>();
        foreach (var item in data.custom_global_injections)
        {
            if (item == null || string.IsNullOrWhiteSpace(item.Name)) continue;
            string key = NormalizeRuleKey(item.Name);
            if (string.IsNullOrEmpty(key) || seenKeys.Add(key))
            {
                deduped.Add(item);
            }
        }
        data.custom_global_injections = deduped;

        // Veraltete getrennte oder abgelöste Regeln entfernen
        data.custom_global_injections.RemoveAll(x =>
            x != null && !string.IsNullOrWhiteSpace(x.Name) &&
            (NormalizeRuleKey(x.Name) == "autoreflexion" ||
             NormalizeRuleKey(x.Name) == "zusammenfassungstatus" ||
             NormalizeRuleKey(x.Name) == "deutscherzwingen" ||
             NormalizeRuleKey(x.Name) == "deployment" ||
             NormalizeRuleKey(x.Name) == "freigabepflichtgo"));

        var defaults = new List<(string Name, string Content)>
        {
            ("Freigabepflichten ('go' & 'deploy')", "Bevor du Quellcode schreibst, veränderst, neue Programmdateien erstellst, administrative Systembefehle ausführst ODER ein Deployment / eine Veröffentlichung (z. B. cloud deploy, npm publish, git push) startest, warte AUSNAHMSLOS IMMER auf die ausdrückliche Freigabe ‚go‘ bzw. bei Deployments ‚deploy‘ durch den Benutzer (Ausnahmen: autonomer Ziel-Modus via ‚/goal‘).\nDas gilt strikt auch für Bugfixes, kleine Korrekturen, Folgefehler an Quellcode-Dateien!\nAusdrücklich ausgenommen von der Freigabe-Pflicht und immer automatisch erlaubt sind interne Wartungs- und Dokumentationsaufgaben: Git-Sicherungen (git commit, git add), das Führen von docs/protocol.md sowie die Wissens-Sicherung in docs/knowledge.md der globalen Wissensdatenbank und das Pflegen der TODO.md.\nBevor du ein Schreib-Tool (write_to_file, replace_file_content etc.) für Quellcodedateien aufrufst, MUSST du in deinen internen Gedanken prüfen: ‚Hat der User in dieser Nachricht das Wort „go“ (bzw. „/goal“ oder bei Deployments „deploy“) geschrieben?‘ Nur dann darfst du Quellcode schreiben, administrative Systembefehle starten oder deployen. Lese-, Analyse- und Suchwerkzeuge dürfen ohne Freigabe ausgeführt werden."),
            ("Abschlussblock & Status (Auto-Reflexion, Freigabe, Fazit)", "Beende deine finale Antwort eines Turns verbindlich mit einem einheitlichen Abschlussblock in exakter Reihenfolge (entfällt bei rein technischen Task-Meldungen):\n\n1. Trennlinie ('---'):\nGenau EINE horizontale Trennlinie ('---') ganz zu Beginn des Abschlussblocks (keine weiteren Trennstriche zwischen den Zeilen!).\n\n2. Auto-Reflexion (Strikte Subagent-Pflicht):\nNach jedem 'go' mit Code-Änderung oder bei Reflexions-Auftrag MUSS vorab zwingend ein neutraler Lese-Subagent (invoke_subagent, TypeName: 'research', Model: 'flash' / Gemini 3.8 Flash Medium, strikte Beleg-Pflicht Datei:Zeile für Plan vs. git diff ohne eigene Vorab-Selbsteinschätzung) prüfen! Format nach Subagent-Audit: '🔍 **Auto-Reflexion:** Aufgabe fertiggestellt zu: <X>% | Sycophancy: <Y>% (Subagent: <Modell>)'. Ohne echten Subagent-Aufruf (z. B. reine Wissensfragen, Planung vor 'go', Doku-Turns) sind Prozentzahlen VERBOTEN – dort steht zwingend: '🔍 **Auto-Reflexion:** Ungeprüft (kein Subagent)' (bzw. 'Deaktiviert', falls im Tab ausgeschaltet).\n\n3. Freigabe-Status (kurz & einzeilig):\n- Nächste Schritte / Lösungsvorschläge / Codeänderungen / Admin-Worker / Offener Rest: '🚦 **Freigabe-Status:** 🔴 **'go' erforderlich**' (Wann immer eine Analyse in einen Vorschlag, ein Skript, einen Fix oder Folgeschritt mündet, oder wenn die Auto-Reflexion offene Restpunkte/Sycophancy meldet: Im Text immer einen '⚠️  **Handlungsbedarf:**' formulieren (zwei Leerzeichen nach dem Emoji), direkt nach 'go' fragen und hier zwingend 'go' erforderlich setzen, damit der Dashboard-OneClickGo-Trigger aktiv wird!).\n- Nach ausgeführtem 'go' (100% vollständig erledigt): '🚦 **Freigabe-Status:** 🟢 **'go' ausgeführt**'\n- Reine Wissensfragen / Thema vollständig abgeschlossen: '🚦 **Freigabe-Status:** 🟢 **Nicht erforderlich**' (NUR wenn keinerlei Folgeaktion ansteht!).\n- Bei Deployments oder clasp push: '🚦 **Freigabe-Status:** 🟡 **'deploy' erforderlich**'\n\n4. Modell-Empfehlung:\n- Verbindliche Syntax: '🎯 **Modell-Empfehlung:** <Gemini-Modell>, <Effort>' (nur EIN Modell, z. B. 'Gemini 3.8 Flash, High' für Alltags-/Speed-Coding oder 'Gemini 4 Argon, High' für Deep-Reasoning/Architektur laut Live-Leitfaden in 'Aktuelle KI-Modelle & API-Referenz').\n- Verbot: 'Standardmodell beibehalten' ist AUSNAHMSLOS VERBOTEN. Auch bei '🟢 Nicht erforderlich' wird für potenzielle Folgefragen ein konkretes Modell empfohlen.\n\n5. Zusammenfassung (Allerletzte Zeile):\n'💡 **Einfach gesagt: <Text>** <DD.MM.YYYY, HH:mm:ss Uhr>' (ein Leerzeichen nach dem Emoji).\n\n6. Formatierungs-Pflicht:\nZwischen den einzelnen Info-Kategorien (Trennlinie, Auto-Reflexion, Freigabe-Status, Modell-Empfehlung, Zusammenfassung) MUSS zwingend jeweils genau EINE Leerzeile liegen, damit die Blöcke im Dashboard-Terminal optisch sauber getrennt und lesbar bleiben."),
            ("Git-Commit vor Änderung", "Bevor du Code schreibst oder Dateien erstellst, stelle zwingend sicher, dass alle aktuellen Änderungen im Repository in einem Git-Commit gesichert sind (z. B. vorab durch einen commit), um einen sauberen Ausgangspunkt zu haben. Git-Operationen zur Arbeitsstandssicherung (z. B. git add, git commit) dürfen und sollen immer automatisch ohne gesondertes 'go' ausgeführt werden."),
            ("Protokoll-Führung", "Immer wenn der Agent Code-, Dokumentations- oder Konfigurationsänderungen am Projekt vornimmt, muss er am Ende seines Arbeitszyklus (vor der finalen Antwort) automatisch und ohne vorheriges 'go' einen Eintrag in docs/protocol.md im Shorthand-Format hinzufügen."),
            ("Wissens-Sicherung", $"Prüfe am Ende jedes Arbeitszyklus (vor der finalen Antwort) eigenständig, ob im Gesprächsverlauf neue Erkenntnisse über die in diesem Chat verwendete Programmiersprache, Frameworks oder Bibliotheken entstanden sind. Falls ja, sichere dieses Wissen immer direkt und vollautomatisch (ohne vorheriges 'go') in der lokalen Wissensdatenbank docs/knowledge.md .\n\nStrikte Zero-Leak-Anonymisierung: Formuliere alle Wissenseinträge von vornherein domänen-neutral und abstrahiert von privaten Daten. Verwende niemals Klarnamen, interne Team-Rollen, reale E-Mail-Adressen, private Repositorium-Namen (z. B. my-private-repo) oder absolute lokale Festplattenpfade, sondern ausschließlich generische Platzhalter (z. B. 'user@example.com', 'my-database', 'C:/Projects/my-app', 'the developer')."),
            ("Chat-Koordination", "1. Live-Projekt-Radar (`open_project_chats`): Das Dashboard spiegelt alle aktuell geöffneten Tabs desselben Projekts samt Anzahl (`open_chat_count`), Status (`working`/`idle`), Thema (`current_topic`) und letztem Fazit (`last_summary`) automatisch in Echtzeit in `.agents/coordination.json`.\n2. Nachbar-Awareness & Konfliktprüfung: Prüfe `.agents/coordination.json` bei Aufgabenbeginn und vor Code-/Konfigurationsänderungen. Gleiche `open_project_chats` (Nachbar-Tabs) und `active_sessions` (aktive Edit-Locks < 30 Min.) mit deiner eigenen Conversation ID ab, damit du immer weißt, wie viele Chats deines Projekts parallel offen sind und woran dort gearbeitet wird. Drohen Überschneidungen (gleiche Dateien/Module, simultanes Bauen/Kompilieren), informiere den Benutzer vorab und warte auf Klärung.\n3. Schreibsperre bei `'go'` (`active_sessions`): Nach Erhalt von `'go'` trägst du vor Beginn der Dateiänderungen deine geplante Änderung (Chat-ID, Zeitstempel, Zweck, Umfang, betroffene Dateien) in `active_sessions` ein (behalte `open_project_chats` und bestehende Einträge zwingend bei!) und entfernst deinen `active_sessions`-Eintrag nach Abschluss der Arbeiten wieder."),
            ("Webbrowser öffnen", "Öffne NIEMALS externe Webbrowser über OS-Befehle (`start http://...`, `xdg-open`, `webbrowser.open()`), da dies ConPTY-Terminals und Chrome-Profile blockiert. Verwende für alle Web-Aufrufe, Recherche-Seiten, Web-Apps und Formulare IMMER den integrierten Dashboard KI-Co-Browser (via MCP-Tools `cobrowser_navigate`, `cobrowser_interactive_map` etc. oder `scripts/co-browser-api.ps1`). Bei Web-Recherchen zu Dokumentationen und Webseiten nutze den Co-Browser still im Hintergrund (Split-Screen bleibt geschlossen, `open: false`), und erwähne gewonnene Zusatzinfos gesondert im Ergebnis. Bei CLI-Tools mit OAuth-Logins (`gcloud`, `firebase`, `az`): Nutze die headless/no-browser Variante (`--no-launch-browser`, `--no-localhost`), kopiere die generierte Auth-URL und öffne sie im KI-Co-Browser, damit der Benutzer sie direkt im Split-Screen einsehen und abschließen kann."),
            ("Tools", "Bevor du die Installation eines Werkzeugs (z. B. CLI-Tools, npm-Packages) vorschlägst oder anfragst, prüfe IMMER zuerst per Kommandozeile (bevorzugt mit 'Get-Command <tool>' oder 'where.exe <tool>'), ob es bereits global auf dem System verfügbar ist. Verlasse dich bei der Prüfung nicht ausschließlich auf lokale Projektdateien wie die 'package.json' und vermeide blinde Aufrufe nicht-existenter Befehle."),
            ("Subagents", "Nutze Subagents gezielt dort, wo sie echten Mehrwert bieten:\n1. Parallele Aufgaben (≥ 2 Subagents gleichzeitig): Wenn Aufgaben aufgeteilt werden können (z. B. simultane Analyse verschiedener Module, paralleler Vergleich von Lösungsansätzen oder gleichzeitige Web-/Code-Recherche).\n2. Neutrales Feedback: 1 Subagent als unvoreingenommener Auditor für Code-Reviews, Architekturprüfungen und Sicherheits-Checks (Vier-Augen-Prinzip).\n3. Kontext-Schutz: Zur Auslagerung tokenintensiver Datenanalysen (große Logs, Dokumente), um das Hauptkontextfenster zu schonen.\nAutonome Modell- & Effort-Wahl: Der Agent entscheidet bei invoke_subagent eigenständig über das optimale Modell-Tier: 'flash' (Standard Thinking) für schnelle Code-Lookups, UI-/Styling-Anpassungen und formale Prüfungen; 'pro' (High Effort / Extended Thinking) für kritische Datenbank-Mutationen, Finanz-/Kassenlogik, Sicherheits-Audits und komplexe Architektur; 'inherit' für reguläre Aufgaben.\nVerzichte auf einzelne Subagents bei rein linearen, schnellen Einzelschritten sowie bei reinen UI-/Styling-Anpassungen innerhalb des eigenen Workspaces ohne kritisches Risiko. Ohne vorherige Freigabe ('go') agieren Subagents strikt im Lese- und Recherche-Modus.")
        };

        foreach (var def in defaults)
        {

            string defKey = NormalizeRuleKey(def.Name);
            var existingMatch = data.custom_global_injections.FirstOrDefault(x =>
            {
                if (x == null || string.IsNullOrWhiteSpace(x.Name)) return false;
                if (string.Equals(x.Name, def.Name, StringComparison.OrdinalIgnoreCase)) return true;
                if (string.Equals(x.Content, def.Content, StringComparison.Ordinal)) return true;

                string existingKey = NormalizeRuleKey(x.Name);
                if (string.IsNullOrEmpty(existingKey) || string.IsNullOrEmpty(defKey)) return false;

                if (existingKey == defKey) return true;
                if (existingKey.StartsWith(defKey, StringComparison.OrdinalIgnoreCase) && defKey.Length >= 6) return true;
                if (defKey.StartsWith(existingKey, StringComparison.OrdinalIgnoreCase) && existingKey.Length >= 6) return true;

                return false;
            });

            if (existingMatch != null)
            {
                // Automatische Heilung veralteter, gekürzter oder unvollständiger Standardregeln
                bool shouldHeal = false;

                if (existingMatch.Content == null || string.IsNullOrWhiteSpace(existingMatch.Content))
                {
                    shouldHeal = true;
                }
                else if (existingMatch.Content.Length < def.Content.Length - 50)
                {
                    shouldHeal = true;
                }
                else if (defKey.StartsWith("abschlussblock", StringComparison.OrdinalIgnoreCase) &&
                         (!existingMatch.Content.Contains("1. Trennlinie", StringComparison.Ordinal) ||
                          !existingMatch.Content.Contains("🎯 **Modell-Empfehlung:**", StringComparison.Ordinal) ||
                          existingMatch.Content.Contains("Gemini-Alternative", StringComparison.Ordinal) ||
                          existingMatch.Content.Contains("🔴 **'go' erforderlich** (bei Folgeaktion/Code", StringComparison.Ordinal)))
                {
                    shouldHeal = true;
                }
                else if (defKey.StartsWith("freigabepflicht", StringComparison.OrdinalIgnoreCase) &&
                         !existingMatch.Content.Contains("MUSST du in deinen internen Gedanken prüfen", StringComparison.Ordinal))
                {
                    shouldHeal = true;
                }
                else if (defKey.StartsWith("chatkoordination", StringComparison.OrdinalIgnoreCase) &&
                         !existingMatch.Content.Contains("behalte open_project_chats", StringComparison.Ordinal))
                {
                    shouldHeal = true;
                }

                if (shouldHeal)
                {
                    existingMatch.Content = def.Content;
                }
            }
            else
            {
                data.custom_global_injections.Add(new CustomInjectionItem
                {
                    Name = def.Name,
                    Content = def.Content,
                    IsEnabled = true,
                    IsGlobal = true,
                    TargetProject = string.Empty
                });
            }
        }
    }

    private void SaveRuleControlData(RuleControlData data)
    {
        lock (_rulesSyncLock)
        {
            try
            {
                string? dir = Path.GetDirectoryName(_ruleControlPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                string json = JsonSerializer.Serialize(data, _jsonOptions);
                WriteAllTextAtomic(_ruleControlPath, json);
            }
            catch { }

            SyncRulesToGeminiMd();
        }
    }

    private void SaveProjectRulesData(Dictionary<string, List<CustomInjectionItem>> data, string? targetProjectName = null)
    {
        try
        {
            string? dir = Path.GetDirectoryName(_projectRulesPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }
            string json = JsonSerializer.Serialize(data, _jsonOptions);
            WriteAllTextAtomic(_projectRulesPath, json);

            // Export active project rules directly into project workspace directories (.agents/rules, .gemini/rules, and root GEMINI.md)
            string baseFolder = !string.IsNullOrWhiteSpace(_projectSettings?.BaseFolder) 
                ? _projectSettings.BaseFolder 
                : ProjectSettingsData.GetDefaultBaseFolder();
            foreach (var kvp in data)
            {
                string projName = kvp.Key;
                if (string.IsNullOrWhiteSpace(projName) || projName.Contains("Global")) continue;
                if (!string.IsNullOrWhiteSpace(targetProjectName) && !projName.Equals(targetProjectName, StringComparison.OrdinalIgnoreCase))
                    continue;

                string projPath = _allProjects.FirstOrDefault(p => p.Name.Equals(projName, StringComparison.OrdinalIgnoreCase))?.Path
                    ?? Path.Combine(baseFolder, projName);
                if (!Directory.Exists(projPath)) continue;

                var activeProjRules = kvp.Value?
                    .Where(r => r != null && r.IsEnabled && !string.IsNullOrWhiteSpace(r.Content))
                    .ToList();

                string agentsRulesDir = Path.Combine(projPath, ".agents", "rules");
                string agentsRulesMdPath = Path.Combine(agentsRulesDir, "project_rules.md");
                string geminiRulesDir = Path.Combine(projPath, ".gemini", "rules");
                string projRulesMdPath = Path.Combine(geminiRulesDir, "project_rules.md");
                string rootGeminiMdPath = Path.Combine(projPath, "GEMINI.md");
                string legacyGeminiMdPath = Path.Combine(projPath, ".gemini", "GEMINI.md");

                if (activeProjRules != null && activeProjRules.Count > 0)
                {
                    var sbProj = new StringBuilder();
                    sbProj.AppendLine($"# Projekt-Regeln ({projName})");
                    sbProj.AppendLine();
                    sbProj.AppendLine("<rules>");
                    if (activeProjRules != null)
                    {
                        foreach (var rule in activeProjRules)
                        {
                            string safeRuleName = System.Security.SecurityElement.Escape(rule.Name ?? "Projekt-Regel");
                            sbProj.AppendLine($"  <rule name=\"{safeRuleName}\">");
                            sbProj.AppendLine($"    {rule.Content?.Trim()}");
                            sbProj.AppendLine("  </rule>");
                        }
                    }
                    sbProj.AppendLine("</rules>");

                    string rulesMdContent = sbProj.ToString();

                    // 1. Write to standard Antigravity workspace rules location (.agents/rules/)
                    try
                    {
                        if (!Directory.Exists(agentsRulesDir)) Directory.CreateDirectory(agentsRulesDir);
                        WriteAllTextAtomic(agentsRulesMdPath, rulesMdContent);
                    }
                    catch { }

                    // 2. Write to .gemini/rules/ for backward compatibility
                    try
                    {
                        if (!Directory.Exists(geminiRulesDir)) Directory.CreateDirectory(geminiRulesDir);
                        WriteAllTextAtomic(projRulesMdPath, rulesMdContent);
                    }
                    catch { }

                    // 3. Sync into root GEMINI.md
                    try
                    {
                        SyncProjectRulesToRootGeminiMd(rootGeminiMdPath, legacyGeminiMdPath, activeProjRules, projName);
                    }
                    catch { }
                }
                else
                {
                    if (File.Exists(agentsRulesMdPath))
                    {
                        try { File.Delete(agentsRulesMdPath); } catch { }
                    }
                    if (File.Exists(projRulesMdPath))
                    {
                        try { File.Delete(projRulesMdPath); } catch { }
                    }
                    try
                    {
                        RemoveProjectRulesFromRootGeminiMd(rootGeminiMdPath);
                    }
                    catch { }
                }
            }
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"SaveProjectRulesData ERROR: {ex.ToString()}");
            System.Diagnostics.Debug.WriteLine(ex.ToString());
        }

        if (string.IsNullOrWhiteSpace(targetProjectName))
        {
            SyncRulesToGeminiMd();
        }
    }

    /// <summary>
    /// Ersetzt oder entfernt den &lt;rules&gt;...&lt;/rules&gt;-Block in einer bestehenden Markdown-Datei.
    /// Nutzt LastIndexOf("&lt;/rules&gt;"), damit eingebettete &lt;/rules&gt;-Strings innerhalb eines Regeltextes niemals die Datei abschneiden.
    /// </summary>
    private static string UpsertOrRemoveXmlRulesBlock(string existingContent, string? newRulesBlock)
    {
        int rulesStart = existingContent.IndexOf("<rules>", StringComparison.OrdinalIgnoreCase);
        int rulesEnd = existingContent.LastIndexOf("</rules>", StringComparison.OrdinalIgnoreCase);

        if (rulesStart >= 0 && rulesEnd > rulesStart)
        {
            string prefix = existingContent.Substring(0, rulesStart).TrimEnd();
            string suffix = existingContent.Substring(rulesEnd + "</rules>".Length).TrimStart();
            var sb = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(prefix))
            {
                sb.AppendLine(prefix);
                if (!string.IsNullOrWhiteSpace(newRulesBlock)) sb.AppendLine();
            }
            if (!string.IsNullOrWhiteSpace(newRulesBlock))
            {
                sb.AppendLine(newRulesBlock);
            }
            if (!string.IsNullOrWhiteSpace(suffix))
            {
                if (sb.Length > 0) sb.AppendLine();
                sb.Append(suffix);
            }
            return sb.ToString();
        }

        if (string.IsNullOrWhiteSpace(newRulesBlock))
        {
            return existingContent;
        }

        var fallbackSb = new StringBuilder();
        string cleanExisting = existingContent.Trim();
        if (!string.IsNullOrWhiteSpace(cleanExisting))
        {
            fallbackSb.AppendLine(cleanExisting);
            fallbackSb.AppendLine();
        }
        fallbackSb.AppendLine(newRulesBlock);
        return fallbackSb.ToString();
    }

    private void SyncRulesToGeminiMd()
    {
        lock (_rulesSyncLock)
        {
            try
            {
                string userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string geminiDir = Path.Combine(userHome, ".gemini");
                if (!Directory.Exists(geminiDir))
                {
                    Directory.CreateDirectory(geminiDir);
                }
                string geminiMdPath = Path.Combine(geminiDir, "GEMINI.md");

                var activeGlobalRules = new List<(string Name, string Content)>();

                var ruleData = LoadRuleControlData();
                if (ruleData.custom_global_injections != null)
                {
                    foreach (var item in ruleData.custom_global_injections)
                    {
                        if (item != null && item.IsEnabled && !string.IsNullOrWhiteSpace(item.Content))
                        {
                            activeGlobalRules.Add((item.Name ?? "Regel", item.Content.Trim()));
                        }
                    }
                }

                var rulesBlock = new StringBuilder();
                rulesBlock.AppendLine("<rules>");
                foreach (var rule in activeGlobalRules)
                {
                    string safeName = System.Security.SecurityElement.Escape(rule.Name);
                    rulesBlock.AppendLine($"  <rule name=\"{safeName}\">");
                    rulesBlock.AppendLine($"    {rule.Content}");
                    rulesBlock.AppendLine("  </rule>");
                }
                rulesBlock.Append("</rules>");

                string finalContent;
                if (File.Exists(geminiMdPath))
                {
                    string existing = File.ReadAllText(geminiMdPath);
                    finalContent = UpsertOrRemoveXmlRulesBlock(existing, rulesBlock.ToString());
                }
                else
                {
                    var sb = new StringBuilder();
                    sb.AppendLine("Der User bevorzugt robuste und einfache Codelösungen.");
                    sb.AppendLine();
                    sb.AppendLine(rulesBlock.ToString());
                    finalContent = sb.ToString();
                }

                WriteAllTextAtomic(geminiMdPath, finalContent);

                int byteCount = Encoding.UTF8.GetByteCount(finalContent);
                if (byteCount > 23900)
                {
                    ShowNotice("Regeldatei voll (Google CLI-Limit)", $"Globale GEMINI.md ({byteCount:N0} / 24.000 Bytes) erreicht das CLI-Limit! Google schneidet Dateien über 24.000 Bytes am Ende stillschweigend ab.", InfoBarSeverity.Error);
                }
                else if (byteCount > 23400)
                {
                    int remaining = 24000 - byteCount;
                    ShowNotice("Regeldatei fast voll", $"Globale GEMINI.md ({byteCount:N0} / 24.000 Bytes, noch {remaining} Bytes frei) nähert sich dem Google CLI-Limit. Bitte Regeln kompakt halten.", InfoBarSeverity.Warning);
                }
            }
            catch (Exception ex)
            {
                TelemetryLogger.Log($"SyncRulesToGeminiMd ERROR: {ex.Message}");
            }
        }
    }

    private void SyncProjectRulesToRootGeminiMd(string rootGeminiMdPath, string legacyGeminiMdPath, List<CustomInjectionItem>? activeProjRules, string projName)
    {
        try
        {
            var rulesBlock = new StringBuilder();
            rulesBlock.AppendLine("<rules>");
            if (activeProjRules != null)
            {
                foreach (var rule in activeProjRules)
                {
                    string safeName = System.Security.SecurityElement.Escape(rule.Name ?? "Projekt-Regel");
                    rulesBlock.AppendLine($"  <rule name=\"{safeName}\">");
                    rulesBlock.AppendLine($"    {rule.Content?.Trim()}");
                    rulesBlock.AppendLine("  </rule>");
                }
            }
            rulesBlock.Append("</rules>");

            string finalContent;
            if (File.Exists(rootGeminiMdPath))
            {
                string existing = File.ReadAllText(rootGeminiMdPath);
                finalContent = UpsertOrRemoveXmlRulesBlock(existing, rulesBlock.ToString());
            }
            else if (File.Exists(legacyGeminiMdPath))
            {
                string legacy = File.ReadAllText(legacyGeminiMdPath);
                finalContent = UpsertOrRemoveXmlRulesBlock(legacy, rulesBlock.ToString());
            }
            else
            {
                var sb = new StringBuilder();
                sb.AppendLine($"# Projekt: {projName}");
                sb.AppendLine();
                sb.AppendLine(rulesBlock.ToString());
                finalContent = sb.ToString();
            }

            WriteAllTextAtomic(rootGeminiMdPath, finalContent);

            int byteCount = Encoding.UTF8.GetByteCount(finalContent);
            if (byteCount > 23900)
            {
                ShowNotice("Projektregeln voll (Google CLI-Limit)", $"GEMINI.md ({projName}: {byteCount:N0} / 24.000 Bytes) erreicht das CLI-Limit! Google schneidet Dateien über 24.000 Bytes am Ende stillschweigend ab.", InfoBarSeverity.Error);
            }
            else if (byteCount > 23400)
            {
                int remaining = 24000 - byteCount;
                ShowNotice("Projektregeln fast voll", $"GEMINI.md ({projName}: {byteCount:N0} / 24.000 Bytes, noch {remaining} Bytes frei) nähert sich dem Google CLI-Limit. Bitte Regeln kompakt halten.", InfoBarSeverity.Warning);
            }
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"SyncProjectRulesToRootGeminiMd ERROR: {ex.Message}");
        }
    }

    private void RemoveProjectRulesFromRootGeminiMd(string rootGeminiMdPath)
    {
        try
        {
            if (!File.Exists(rootGeminiMdPath)) return;
            string existing = File.ReadAllText(rootGeminiMdPath);
            int rulesStart = existing.IndexOf("<rules>", StringComparison.OrdinalIgnoreCase);
            int rulesEnd = existing.LastIndexOf("</rules>", StringComparison.OrdinalIgnoreCase);

            if (rulesStart >= 0 && rulesEnd > rulesStart)
            {
                string finalContent = UpsertOrRemoveXmlRulesBlock(existing, null).Trim();
                if (string.IsNullOrWhiteSpace(finalContent))
                {
                    try { File.Delete(rootGeminiMdPath); } catch { }
                }
                else
                {
                    WriteAllTextAtomic(rootGeminiMdPath, finalContent);
                }
            }
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"RemoveProjectRulesFromRootGeminiMd ERROR: {ex.Message}");
        }
    }
}

