using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using AgyCliDashboard.Helpers;

namespace AgyCliDashboard;

public sealed partial class MainWindow : Window
{
    private HashSet<string> _pinnedChatIds = new(StringComparer.OrdinalIgnoreCase);
    private bool _isMultiSelectMode = false;
    private readonly HashSet<string> _openingConvIds = new(StringComparer.OrdinalIgnoreCase);

    private void UcChatSidebar_ExportProjectCloneRequested(object? sender, MarkdownExportMode mode)
    {
        _ = ExportCurrentProjectAsMarkdownCloneAsync(mode);
    }

    private async Task ExportCurrentProjectAsMarkdownCloneAsync(MarkdownExportMode mode = MarkdownExportMode.FullCodeAndConfig)
    {
        try
        {
            var (focusName, focusPath) = GetActiveTerminalProjectFocus();
            string projectPath = (!string.IsNullOrWhiteSpace(focusPath) && Directory.Exists(focusPath))
                ? focusPath
                : GetCurrentProjectPath();

            if (string.IsNullOrWhiteSpace(projectPath) || !Directory.Exists(projectPath))
            {
                ShowNotice("Export fehlgeschlagen", "Das aktuelle Projektverzeichnis konnte nicht gefunden werden.", InfoBarSeverity.Error);
                return;
            }

            string projectName = !string.IsNullOrWhiteSpace(focusName)
                ? focusName
                : (!string.IsNullOrWhiteSpace(GetSelectedProjectName()) && !GetSelectedProjectName().Equals("all", StringComparison.OrdinalIgnoreCase)
                    ? GetSelectedProjectName()
                    : new DirectoryInfo(projectPath).Name);

            string modeLabel = mode == MarkdownExportMode.KnowledgeBaseOnly
                ? "Wissensdatenbank"
                : "Projekt-Klon";

            ShowNotice($"{modeLabel} wird erstellt", $"Exportiere '{projectName}' nach Downloads...", InfoBarSeverity.Informational);

            string downloadsDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

            var result = await Task.Run(() => MarkdownCloneHelper.ExportDirectory(projectPath, downloadsDir, mode, projectName));

            if (result.FileCount == 0)
            {
                string emptyMsg = mode == MarkdownExportMode.KnowledgeBaseOnly
                    ? $"Im Projekt '{projectName}' wurden keine Markdown- oder Textdokumente gefunden."
                    : $"Im Projekt '{projectName}' wurden keine exportierbaren Quellcode-Dateien gefunden.";
                ShowNotice("Keine Dateien exportiert", emptyMsg, InfoBarSeverity.Warning);
                return;
            }

            double totalMb = result.Files.Sum(f => f.SizeMb);
            string binNote = result.ExcludedBinaryCount > 0 && mode == MarkdownExportMode.FullCodeAndConfig
                ? $" ({result.ExcludedBinaryCount} Binärdateien wie .pdf/.png ausgeschlossen)"
                : "";

            if (result.PartsCount > 1)
            {
                ShowNotice($"{modeLabel} in {result.PartsCount} Parts aufgeteilt",
                    $"{result.FileCount} Dateien in {result.PartsCount} Parts im Ordner 'Downloads/{result.FolderName}' gespeichert ({totalMb:F2} MB){binNote}.",
                    InfoBarSeverity.Success);
            }
            else
            {
                var single = result.Files.FirstOrDefault();
                ShowNotice($"{modeLabel} erfolgreich erstellt",
                    $"{result.FileCount} Dateien als '{single.FileName}' im Ordner 'Downloads/{result.FolderName}' gespeichert ({single.SizeMb:F2} MB){binNote}.",
                    InfoBarSeverity.Success);
            }
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"ExportCurrentProjectAsMarkdownClone error: {ex.Message}");
            ShowNotice("Fehler beim Exportieren", $"Der Export konnte nicht erstellt werden: {ex.Message}", InfoBarSeverity.Error);
        }
    }

    private void UcChatSidebar_OpenAgyChatRequested(object? sender, string convId)
    {
        AgyChatSession? chat = null;
        lock (_allMasterChats)
        {
            chat = _allMasterChats.FirstOrDefault(c => c.Id == convId);
        }
        chat ??= _chats.FirstOrDefault(c => c.Id == convId);
        _ = OpenChatWithAgent(chat, convId, "agy");
    }

    private void UcChatSidebar_OpenClawChatRequested(object? sender, string convId)
    {
        AgyChatSession? chat = null;
        lock (_allMasterChats)
        {
            chat = _allMasterChats.FirstOrDefault(c => c.Id == convId);
        }
        chat ??= _chats.FirstOrDefault(c => c.Id == convId);
        _ = OpenChatWithAgent(chat, convId, "clawcode");
    }

    private void UcChatSidebar_PinToggled(object? sender, string convId)
    {
        if (_pinnedChatIds.Contains(convId)) _pinnedChatIds.Remove(convId);
        else _pinnedChatIds.Add(convId);
        SavePinnedChatIds();
        FilterChatsBySelectedProject();
    }

    private async void UcChatSidebar_SingleChatDeleted(object? sender, string targetId)
    {
        int deleted = await DeleteChatFolderAsync(targetId);
        if (deleted > 0)
        {
            ShowNotice("Chat gelöscht", "Der ausgewählte Chat wurde erfolgreich gelöscht.", InfoBarSeverity.Informational);
        }
        else
        {
            ShowNotice("Chat gesperrt", "Der Chat wird noch von einem laufenden CLI-Prozess verwendet und konnte nicht gelöscht werden.", InfoBarSeverity.Warning);
        }
    }

    private async void UcChatSidebar_MultiChatsDeleted(object? sender, List<string> targetIds)
    {
        int deleted = await DeleteChatsAsync(targetIds);
        if (deleted > 0)
        {
            ShowNotice("Chats gelöscht", $"{deleted} Chats wurden erfolgreich gelöscht.", InfoBarSeverity.Informational);
        }
        else
        {
            ShowNotice("Chats gesperrt", "Die ausgewählten Chats sind aktuell gesperrt und konnten nicht gelöscht werden.", InfoBarSeverity.Warning);
        }
    }

    private void UcChatSidebar_MultiSelectChanged(object? sender, bool isMultiSelect)
    {
        _isMultiSelectMode = isMultiSelect;
        if (BtnChatsMore == null) return;
        if (isMultiSelect)
        {
            BtnChatsMore.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(0x4D, 0xEF, 0x44, 0x44));
            BtnChatsMore.BorderBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(0x80, 0xEF, 0x44, 0x44));
        }
        else
        {
            BtnChatsMore.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);
            BtnChatsMore.BorderBrush = (Microsoft.UI.Xaml.Media.SolidColorBrush)Application.Current.Resources["AgyBorderFaint"];
        }
    }

    private void BtnUnpinAll_Click(object sender, RoutedEventArgs e)
    {
        TelemetryLogger.Log($"[Click Trace] {nameof(BtnUnpinAll_Click)} triggered.");
        _pinnedChatIds.Clear();
        SavePinnedChatIds();
        FilterChatsBySelectedProject();
    }

    private void BtnDeleteAllChats_Click(object sender, RoutedEventArgs e)
    {
        TelemetryLogger.Log($"[Click Trace] {nameof(BtnDeleteAllChats_Click)} triggered.");
        UcChatSidebar?.SetMultiSelectMode(!_isMultiSelectMode);
    }

    private void LoadPinnedChatIds()
    {
        try
        {
            var list = Services.FileTimestampCache.GetOrLoadSync(_pinnedFilePath, filePath =>
            {
                if (File.Exists(filePath))
                {
                    string json = File.ReadAllText(filePath);
                    return JsonSerializer.Deserialize<List<string>>(json, _jsonOptions);
                }
                return null;
            });
            if (list != null)
            {
                _pinnedChatIds = new HashSet<string>(list, StringComparer.OrdinalIgnoreCase);
                _ = Task.Run(() => Services.DatabaseService.SyncPinnedChatBackups(_pinnedChatIds.ToList()));
            }
        }
        catch { }
    }

    private void SavePinnedChatIds()
    {
        try
        {
            var ids = _pinnedChatIds.ToList();
            string json = JsonSerializer.Serialize(ids, _jsonOptions);
            WriteAllTextAtomic(_pinnedFilePath, json);
            _ = Task.Run(() => Services.DatabaseService.SyncPinnedChatBackups(ids));
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"SavePinnedChatIds error: {ex.Message}");
        }
    }

    private void FilterChatsBySelectedProject()
    {
        string selectedProject = GetSelectedProjectName();
        bool isGlobal = string.IsNullOrWhiteSpace(selectedProject) || selectedProject.Contains("Global") || selectedProject.Equals("all", StringComparison.OrdinalIgnoreCase);
        string targetProjectPath = isGlobal ? string.Empty : Path.Combine(_projectSettings.BaseFolder, selectedProject);

        AgyChatSession[] snapshot;
        lock (_allMasterChats)
        {
            snapshot = _allMasterChats.ToArray();
        }
        var filtered = new List<(AgyChatSession Chat, bool IsPinned, bool IsMultiSelect, string? FallbackWorkspace)>();
        foreach (var chat in snapshot)
        {
            bool isPinned = _pinnedChatIds.Contains(chat.Id);
            bool isMulti = _isMultiSelectMode;

            if (isGlobal)
            {
                filtered.Add((chat, isPinned, isMulti, null));
            }
            else
            {
                if (!string.IsNullOrEmpty(chat.Workspace))
                {
                    try
                    {
                        string wsUnescaped = Uri.UnescapeDataString(chat.Workspace);
                        if (wsUnescaped.StartsWith("file:///", StringComparison.OrdinalIgnoreCase))
                        {
                            wsUnescaped = wsUnescaped.Substring(8);
                        }
                        string wsClean = wsUnescaped.Replace('/', '\\').TrimEnd('\\');
                        string wsName = Path.GetFileName(wsClean);
                        string targetClean = targetProjectPath.Replace('/', '\\').TrimEnd('\\');

                        if (wsName.Equals(selectedProject, StringComparison.OrdinalIgnoreCase) ||
                            wsClean.Equals(targetClean, StringComparison.OrdinalIgnoreCase) ||
                            wsClean.StartsWith(targetClean + "\\", StringComparison.OrdinalIgnoreCase))
                        {
                            filtered.Add((chat, isPinned, isMulti, null));
                        }
                    }
                    catch (Exception ex)
                    {
                        TelemetryLogger.Log($"FilterChatsBySelectedProject error parsing workspace '{chat.Workspace}': {ex.Message}");
                    }
                }
                else
                {
                    bool belongsToCurrentTerminal = _terminalSessions.Any(t =>
                        string.Equals(t.ConversationId, chat.Id, StringComparison.OrdinalIgnoreCase) &&
                        (string.Equals(t.ProjectName, selectedProject, StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(t.ProjectPath?.Replace('/', '\\').TrimEnd('\\'), targetProjectPath.Replace('/', '\\').TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)));
                    if (belongsToCurrentTerminal)
                    {
                        filtered.Add((chat, isPinned, isMulti, targetProjectPath));
                    }
                }
            }
        }

        var newOrder = filtered.OrderByDescending(c => c.IsPinned).ThenByDescending(c => c.Chat.DisplayDate).ToList();

        DispatcherQueue.TryEnqueue(() =>
        {
            if (_chats.Count == 0)
            {
                foreach (var entry in newOrder)
                {
                    entry.Chat.IsPinned = entry.IsPinned;
                    entry.Chat.IsSelectionModeActive = entry.IsMultiSelect;
                    if (!string.IsNullOrEmpty(entry.FallbackWorkspace) && string.IsNullOrEmpty(entry.Chat.Workspace))
                    {
                        entry.Chat.Workspace = entry.FallbackWorkspace;
                    }
                    _chats.Add(entry.Chat);
                }
                return;
            }

            var newOrderIds = new HashSet<string>(newOrder.Count, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < newOrder.Count; i++)
            {
                newOrderIds.Add(newOrder[i].Chat.Id);
            }

            for (int i = _chats.Count - 1; i >= 0; i--)
            {
                if (!newOrderIds.Contains(_chats[i].Id))
                {
                    _chats.RemoveAt(i);
                }
            }

            var existingById = new Dictionary<string, AgyChatSession>(_chats.Count, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < _chats.Count; i++)
            {
                existingById[_chats[i].Id] = _chats[i];
            }

            for (int i = 0; i < newOrder.Count; i++)
            {
                var entry = newOrder[i];
                var newChat = entry.Chat;
                string resolvedWorkspace = !string.IsNullOrEmpty(newChat.Workspace) ? newChat.Workspace : (entry.FallbackWorkspace ?? string.Empty);
                newChat.IsPinned = entry.IsPinned;
                newChat.IsSelectionModeActive = entry.IsMultiSelect;
                if (!string.IsNullOrEmpty(resolvedWorkspace) && string.IsNullOrEmpty(newChat.Workspace))
                {
                    newChat.Workspace = resolvedWorkspace;
                }

                if (existingById.TryGetValue(newChat.Id, out var existingChat))
                {
                    if (existingChat.Title != newChat.Title) existingChat.Title = newChat.Title;
                    if (existingChat.LastModified != newChat.LastModified) existingChat.LastModified = newChat.LastModified;
                    if (existingChat.StepCount != newChat.StepCount) existingChat.StepCount = newChat.StepCount;
                    if (existingChat.Workspace != resolvedWorkspace) existingChat.Workspace = resolvedWorkspace;
                    if (existingChat.IsPinned != entry.IsPinned) existingChat.IsPinned = entry.IsPinned;
                    if (existingChat.IsSelectionModeActive != entry.IsMultiSelect) existingChat.IsSelectionModeActive = entry.IsMultiSelect;

                    if (i >= _chats.Count || !ReferenceEquals(_chats[i], existingChat))
                    {
                        int currentIndex = _chats.IndexOf(existingChat);
                        if (currentIndex >= 0 && currentIndex != i)
                        {
                            _chats.Move(currentIndex, i);
                        }
                    }
                }
                else
                {
                    _chats.Insert(i, newChat);
                    existingById[newChat.Id] = newChat;
                }
            }
        });
    }

    private async System.Threading.Tasks.Task OpenChatWithAgent(AgyChatSession? chat, string convId, string agentType)
    {
        if (string.IsNullOrEmpty(convId)) return;

        lock (_openingConvIds)
        {
            if (!_openingConvIds.Add(convId))
            {
                TelemetryLogger.Log($"[OpenChatWithAgent] Chat {convId} is already opening in-flight. Ignoring duplicate call.");
                return;
            }
        }

        try
        {
            var conflictingSessions = _terminalSessions.Where(t => t.ConversationId == convId && t.AgentType != agentType).ToList();
            foreach (var sess in conflictingSessions)
            {
                TelemetryLogger.Log($"[OpenChatWithAgent] Closing conflicting tab session {sess.Id} (Agent: {sess.AgentType}) for conv {convId}");
                DisposeTerminalSession(sess);
                if (sess.Control != null) TerminalContainer?.Children.Remove(sess.Control);
                _terminalSessions.Remove(sess);
            }

            var existingTab = _terminalSessions.FirstOrDefault(t => t.ConversationId == convId && t.AgentType == agentType);
            if (existingTab != null)
            {
                CloseInitialPlaceholderTab(exceptSessionId: existingTab.Id);
                SwitchToTerminalTab(existingTab.Id);
                return;
            }

            bool hasUnusedPlaceholder = !string.IsNullOrEmpty(_initialTerminalId) && _terminalSessions.Any(t => t.Id == _initialTerminalId && !t.IsUsed && !t.HasPromptBeenDispatched);
            if (_terminalSessions.Count - (hasUnusedPlaceholder ? 1 : 0) >= MaxTerminalTabs)
            {
                ShowNotice("Tab-Limit erreicht", $"Es können maximal {MaxTerminalTabs} Tabs gleichzeitig geöffnet sein.", InfoBarSeverity.Warning);
                return;
            }

        string title = chat?.Title ?? "Chat";
        string? customCmd = null;

        string savedModel = LoadChatModel(convId);
        if (agentType == "clawcode")
        {
            if (string.IsNullOrEmpty(savedModel) || !savedModel.Contains("/") || savedModel.Contains(" "))
            {
                savedModel = LoadClawCodeModelFromSettings();
            }
            if (string.IsNullOrEmpty(savedModel) || !savedModel.Contains("/") || savedModel.Contains(" "))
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
            SaveChatModel(convId, savedModel);
        }

        bool autoReflexion = LoadChatAutoReflexion(convId);
        if (chat != null) chat.IsAutoReflexionEnabled = autoReflexion;

        string resolvedProjName = string.Empty;
        string resolvedProjPath = string.Empty;
        string baseFolder = !string.IsNullOrWhiteSpace(_projectSettings?.BaseFolder) ? _projectSettings.BaseFolder : ProjectSettingsData.GetDefaultBaseFolder();
        string baseFolderName = Path.GetFileName(baseFolder.TrimEnd('\\', '/'));

        if (chat != null && !string.IsNullOrWhiteSpace(chat.Workspace))
        {
            string ws = chat.Workspace.Trim();
            if (ws.StartsWith("file:///", StringComparison.OrdinalIgnoreCase))
            {
                try { ws = Uri.UnescapeDataString(new Uri(ws).LocalPath); } catch { }
            }

            string cleanWs = ws.Replace('/', '\\').TrimEnd('\\');
            string folderName = Path.GetFileName(cleanWs);

            if (Directory.Exists(cleanWs) &&
                !string.Equals(cleanWs, baseFolder.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(folderName, baseFolderName, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(folderName))
            {
                resolvedProjName = folderName;
                resolvedProjPath = cleanWs;
            }
            else if (!ws.Equals("all", StringComparison.OrdinalIgnoreCase) && !ws.Contains("Global", StringComparison.OrdinalIgnoreCase))
            {
                string candidate = Path.Combine(baseFolder, ws);
                if (Directory.Exists(candidate))
                {
                    resolvedProjName = ws;
                    resolvedProjPath = candidate;
                }
            }
        }

        if (string.IsNullOrEmpty(resolvedProjName))
        {
            string selectedProject = GetSelectedProjectName();
            bool isGlobal = string.IsNullOrWhiteSpace(selectedProject) || selectedProject.Contains("Global") || selectedProject.Equals("all", StringComparison.OrdinalIgnoreCase);
            resolvedProjName = isGlobal ? "Globaler Fokus" : selectedProject;
            resolvedProjPath = isGlobal ? baseFolder : Path.Combine(baseFolder, selectedProject);
        }

        if (agentType == "clawcode")
        {
            if (!TryBuildClawCodeStartupCommand(convId, resolvedProjPath, ref title, out customCmd, out string? error))
            {
                ShowNotice(error?.Contains("OPENROUTER") == true ? "OpenRouter Key fehlt" : "ClawCode Fehler", error ?? "Fehler beim Starten von ClawCode", InfoBarSeverity.Error);
                return;
            }
        }
        else
        {
            title = $"\U0001F680 {title}";
            if (!string.IsNullOrEmpty(convId))
            {
                string transcriptPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity-cli", "brain", convId, ".system_generated", "logs", "transcript.jsonl");
                EnsureChatSummaryInDb(convId, transcriptPath);
            }
        }

        // Vorab-Kollisionsschutz via Presence-Lock:
        // Läuft dieser Chat bereits in einer externen agy-Instanz, warnen wir, statt in "Conversation already open" zu laufen.
        if (Services.DatabaseService.IsPresenceLocked(convId))
        {
            ShowNotice("Chat bereits aktiv", "Dieser Chat wird aktuell bereits von einer anderen CLI-Instanz ausgeführt (Presence-Lock aktiv).", Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning);
            return;
        }

        // Unbenutzten Initial-Platzhalter jetzt unmittelbar vor Erstellung der neuen Session sauber schließen
        CloseInitialPlaceholderTab();

        var newTermSession = CreateNewTerminalSession(title, convId, customCmd, projectName: resolvedProjName, projectPath: resolvedProjPath);
        newTermSession.ConversationId = convId;
        newTermSession.AgentType = agentType;

        SwitchToTerminalTab(newTermSession.Id);
    }
    finally
    {
        lock (_openingConvIds)
        {
            _openingConvIds.Remove(convId);
        }
    }
}

    private void BtnNewChat_Click(object sender, RoutedEventArgs e)
    {
        TelemetryLogger.Log($"[Click Trace] {nameof(BtnNewChat_Click)} triggered.");

        CloseInitialPlaceholderTab();

        if (_terminalSessions.Count >= MaxTerminalTabs)
        {
            ShowNotice("Tab-Limit erreicht", $"Es können maximal {MaxTerminalTabs} Tabs gleichzeitig geöffnet sein.", InfoBarSeverity.Warning);
            return;
        }

        string projName = GetSelectedProjectName();
        bool isGlobal = string.IsNullOrWhiteSpace(projName) || projName.Contains("Global") || projName.Equals("all", StringComparison.OrdinalIgnoreCase);
        string baseFolder = !string.IsNullOrWhiteSpace(_projectSettings?.BaseFolder) ? _projectSettings.BaseFolder : ProjectSettingsData.GetDefaultBaseFolder();
        string projPath = isGlobal ? baseFolder : Path.Combine(baseFolder, projName);

        var session = CreateNewTerminalSession("Neuer Chat", conversationId: null, customStartupCommand: null, projectName: isGlobal ? "Globaler Fokus" : projName, projectPath: projPath);
        _initialTerminalId = session.Id;
        SwitchToTerminalTab(session.Id);
        UpdateProjectFocusBadgeUI();
    }

    private async void BtnRefreshSidebar_Click(object sender, RoutedEventArgs e)
    {
        TelemetryLogger.Log($"[Click Trace] {nameof(BtnRefreshSidebar_Click)} triggered.");
        _ = LoadChatsAsync();
        ScanAndPopulateProjects();
        UpdateActiveTabContent();
        await TriggerTerminalMicroResizeRedrawAsync(showNotice: false);
    }

    private void BtnRefreshSidebar_RightTapped(object sender, Microsoft.UI.Xaml.Input.RightTappedRoutedEventArgs e)
    {
        TelemetryLogger.Log($"[Click Trace] {nameof(BtnRefreshSidebar_RightTapped)} triggered.");
        e.Handled = true;
        ShowSidebarRefreshMenu(sender as FrameworkElement ?? BtnRefreshSidebar);
    }
}
