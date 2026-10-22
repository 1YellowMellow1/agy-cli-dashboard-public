using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AgyCliDashboard.Services;

namespace AgyCliDashboard;

public sealed partial class MainWindow : Window
{
    private async Task LoadChatsAsync()
    {
        if (Interlocked.CompareExchange(ref _isLoadChatsRunning, 1, 0) != 0)
        {
            Interlocked.Exchange(ref _pendingLoadChatsRequest, 1);
            TelemetryLogger.Log("LoadChatsAsync skipped due to concurrent execution, queued pending refresh.");
            return;
        }
        try
        {
            TelemetryLogger.Log("LoadChatsAsync started.");
            var tempChats = await _databaseService.LoadChatsAsync();
            if (!DatabaseService.IsProtobufTurboActive && File.Exists(DatabaseService.JetboxPbPath))
            {
                NotifyProtobufFallbackWarning(DatabaseService.LoaderStatusMessage);
            }

            TelemetryLogger.Log($"LoadChatsAsync: {tempChats.Count} tempChats generated. Syncing with _terminalSessions ({_terminalSessions.Count} active sessions).");

            lock (_allMasterChats)
            {
                _allMasterChats.Clear();
                foreach (var chat in tempChats)
                {
                    _allMasterChats.Add(chat);
                }
            }

            string baseFolder = Services.DatabaseService.NormalizePath(!string.IsNullOrWhiteSpace(_projectSettings?.BaseFolder) ? _projectSettings.BaseFolder : ProjectSettingsData.GetDefaultBaseFolder());
            foreach (var chat in tempChats.OrderByDescending(c => c.DisplayDate))
            {
                var existingSession = _terminalSessions.FirstOrDefault(t => string.Equals(t.ConversationId, chat.Id, StringComparison.OrdinalIgnoreCase));
                if (existingSession == null)
                {
                    // Fallback: Falls der Tab noch ungebunden ist, aber im selben Projekt liegt und zeitnah erstellt wurde.
                    // WICHTIG: Strikter Tab- & Session-Schutz gegen Tab-Hijacking:
                    // 1. Initial-Platzhalter (_initialTerminalId) oder unbenutzte Tabs (!IsUsed && !HasPromptBeenDispatched) dürfen NIEMALS gekapert werden!
                    // 2. Zeitstempel-Abgleich erfolgt strikt auf chat.CreatedAt (wann der Chat entstand), NICHT auf DisplayDate/LastModified (letzte Aktivität)!
                    // 3. Nur brandneue Chats (StepCount <= 2) können aus einem frischen Tab stammen - bestehende Chats mit Historie werden ignoriert.
                    string normChatWs = Services.DatabaseService.NormalizePath(chat.Workspace);
                    if (!string.IsNullOrEmpty(normChatWs) && !string.Equals(normChatWs, baseFolder, StringComparison.OrdinalIgnoreCase) && chat.StepCount <= 5)
                    {
                        DateTime chatCreatedUtc = chat.CreatedAt.Kind == DateTimeKind.Utc
                            ? chat.CreatedAt
                            : chat.CreatedAt.ToUniversalTime();

                        if (chatCreatedUtc != DateTime.MinValue)
                        {
                            bool isChatLocked = Services.DatabaseService.IsPresenceLocked(chat.Id);

                            var candidateSessions = _terminalSessions.Where(t => 
                            {
                                bool isUnbound = string.IsNullOrEmpty(t.ConversationId) && chat.StepCount <= 2;
                                bool isOrphanedAfterUndoOrNew = !string.IsNullOrEmpty(t.ConversationId) &&
                                    isChatLocked &&
                                    Services.DatabaseService.HasPresenceLockFile(t.ConversationId!) &&
                                    !Services.DatabaseService.IsPresenceLocked(t.ConversationId!) &&
                                    (DateTime.UtcNow - chatCreatedUtc).TotalMinutes <= 10 &&
                                    ((DateTime.UtcNow - t.LastPromptDispatchedUtc).TotalMinutes <= 10 || t.Id == _activeTerminalId);

                                if (!isUnbound && !isOrphanedAfterUndoOrNew) return false;
                                if (!(t.IsUsed || t.HasPromptBeenDispatched)) return false;
                                if (string.IsNullOrEmpty(t.ProjectPath)) return false;
                                if (!string.Equals(Services.DatabaseService.NormalizePath(t.ProjectPath), normChatWs, StringComparison.OrdinalIgnoreCase)) return false;

                                DateTime refTimeUtc = t.LastPromptDispatchedUtc > t.CreatedAt ? t.LastPromptDispatchedUtc : t.CreatedAt;
                                return chatCreatedUtc >= t.CreatedAt.AddSeconds(-30) &&
                                       (chatCreatedUtc <= refTimeUtc.AddHours(2) || (DateTime.UtcNow - t.LastPromptDispatchedUtc).TotalMinutes <= 15) &&
                                       (t.CreatedAt >= DateTime.UtcNow.AddHours(-12) || (DateTime.UtcNow - t.LastPromptDispatchedUtc).TotalMinutes <= 30);
                            }).ToList();

                            existingSession = candidateSessions.FirstOrDefault(t => string.IsNullOrEmpty(t.ConversationId) && t.HasPromptBeenDispatched && t.Id == _activeTerminalId)
                                              ?? candidateSessions.FirstOrDefault(t => string.IsNullOrEmpty(t.ConversationId) && t.HasPromptBeenDispatched)
                                              ?? candidateSessions.FirstOrDefault(t => t.HasPromptBeenDispatched && t.Id == _activeTerminalId)
                                              ?? candidateSessions.FirstOrDefault(t => t.HasPromptBeenDispatched)
                                              ?? candidateSessions.FirstOrDefault(t => t.IsUsed && t.Id == _activeTerminalId)
                                              ?? candidateSessions.FirstOrDefault(t => t.IsUsed);

                            if (existingSession != null)
                            {
                                string? prevConvId = existingSession.ConversationId;
                                existingSession.ConversationId = chat.Id;
                                existingSession.IsUsed = true;
                                existingSession.HasPromptBeenDispatched = true;
                                if (existingSession.Id == _initialTerminalId)
                                {
                                    _initialTerminalId = null;
                                }
                                var native = Services.DatabaseService.GetNativeConversationWorkingState(chat.Id);
                                if (native.Evaluated)
                                {
                                    SetTerminalWorkingState(existingSession.Id, native.IsWorking, native.CompletedStepIdx);
                                }
                                TelemetryLogger.Log($"LoadChatsAsync: Bound session {existingSession.Id} (prevConvId: {prevConvId ?? "none"}) to convId '{chat.Id}'.");
                                SaveUiStates();
                            }
                        }
                    }
                }

                if (existingSession != null)
                {
                    if (!string.IsNullOrWhiteSpace(chat.Title) &&
                        !chat.Title.Equals("Neuer Chat", StringComparison.OrdinalIgnoreCase) &&
                        !chat.Title.StartsWith("Chat:", StringComparison.OrdinalIgnoreCase))
                    {
                        if (existingSession.Title != chat.Title)
                        {
                            TelemetryLogger.Log($"LoadChatsAsync: Syncing existing session {existingSession.Id} (ConvId: {existingSession.ConversationId}) to Title: '{chat.Title}'. Old Title was: '{existingSession.Title}'.");
                            existingSession.Title = chat.Title;
                        }
                    }
                }
            }

            TelemetryLogger.Log("LoadChatsAsync: Calling FilterChatsBySelectedProject and RenderWorkspaceTabs.");
            try
            {
                FilterChatsBySelectedProject();
                RenderWorkspaceTabs();
                DispatcherQueue?.TryEnqueue(() =>
                {
                    if (BtnRefreshSidebar != null)
                    {
                        ToolTipService.SetToolTip(BtnRefreshSidebar, $"Workspace aktualisieren\nStatus: {Services.DatabaseService.LoaderStatusMessage}");
                    }
                });
                TelemetryLogger.Log($"LoadChatsAsync: Filter and Render completed successfully. Status: {Services.DatabaseService.LoaderStatusMessage}");
            }
            catch (Exception ex)
            {
                TelemetryLogger.Log($"LoadChatsAsync ERROR: {ex.Message}\n{ex.StackTrace}");
            }
        }
        finally
        {
            Interlocked.Exchange(ref _isLoadChatsRunning, 0);
            if (Interlocked.Exchange(ref _pendingLoadChatsRequest, 0) == 1)
            {
                TelemetryLogger.Log("LoadChatsAsync: Executing queued pending refresh.");
                _ = Task.Delay(1200).ContinueWith(_ => DispatcherQueue?.TryEnqueue(() => _ = LoadChatsAsync()));
            }
        }
    }

    private async Task<int> DeleteChatFolderAsync(string convId)
    {
        return await DeleteChatsAsync([convId]);
    }

    private async Task<int> DeleteChatsAsync(IEnumerable<string> convIds)
    {
        var targetIdSet = new HashSet<string>(convIds.Where(id => !string.IsNullOrWhiteSpace(id)), StringComparer.OrdinalIgnoreCase);
        if (targetIdSet.Count == 0) return 0;

        try
        {
            var preMatchingSessions = _terminalSessions
                .Where(s => !string.IsNullOrEmpty(s.ConversationId) && targetIdSet.Contains(s.ConversationId))
                .ToList();

            foreach (var sess in preMatchingSessions)
            {
                TelemetryLogger.Log($"[DeleteChat] Closing active terminal tab session {sess.Id} before deleting conv {sess.ConversationId}");
                DisposeTerminalSession(sess);
                if (sess.Control != null) TerminalContainer?.Children.Remove(sess.Control);
                _terminalSessions.Remove(sess);
                if (_activeTerminalId == sess.Id)
                {
                    _activeTerminalId = string.Empty;
                }
            }
            if (preMatchingSessions.Count > 0)
            {
                RenderWorkspaceTabs();
                await Task.Delay(80);
            }
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[DeleteChat Pre-Cleanup Error] {ex.Message}");
        }

        var allDeletedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in targetIdSet)
        {
            var deleted = await _databaseService.DeleteChatSessionAsync(id);
            foreach (var d in deleted) allDeletedIds.Add(d);
        }

        try
        {
            var matchingSessions = _terminalSessions
                .Where(s => !string.IsNullOrEmpty(s.ConversationId) && allDeletedIds.Contains(s.ConversationId))
                .ToList();

            foreach (var sess in matchingSessions)
            {
                TelemetryLogger.Log($"[DeleteChat] Closing active terminal tab session {sess.Id} for conv {sess.ConversationId}");
                DisposeTerminalSession(sess);
                if (sess.Control != null) TerminalContainer?.Children.Remove(sess.Control);
                _terminalSessions.Remove(sess);
                if (_activeTerminalId == sess.Id)
                {
                    _activeTerminalId = string.Empty;
                }
            }
            RenderWorkspaceTabs();
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[DeleteChat Terminal Cleanup Error] {ex.Message}");
        }

        lock (_allMasterChats)
        {
            _allMasterChats.RemoveAll(c => allDeletedIds.Contains(c.Id));
        }
        foreach (var id in allDeletedIds)
        {
            _pinnedChatIds.Remove(id);
        }

        EnsureAtLeastOneTerminalSession();
        if (!string.IsNullOrEmpty(_activeTerminalId))
        {
            SwitchToTerminalTab(_activeTerminalId);
            RefreshActiveTerminal(forceRestart: false, showNotice: false);
        }
        SavePinnedChatIds();
        FilterChatsBySelectedProject();
        return allDeletedIds.Count;
    }

    // [WARNUNG] VERBOT FÜR KI-AGENTEN (Antigravity, Claude, GPT, Gemini, etc.):
    // Diese Methode darf KEINE Chat-Titel (title, preview) in die SQLite-Datenbank schreiben!
    // Chat-Titel werden AUSSCHLIESSLICH von AGY CLI selbst generiert und via /resume aktualisiert.
    // Jeder Versuch, hier eigene Fallback-Titel zu setzen (z.B. aus dem ersten User-Prompt),
    // führt dazu, dass der AGY-generierte Titel überschrieben oder blockiert wird.
    // ERLAUBT: step_count, last_user_input_step_index, last_modified_time, workspace_uris
    // VERBOTEN: title, preview – FINGER WEG!
    private void EnsureChatSummaryInDb(string convId, string transcriptFilePath)
    {
        try
        {
            if (string.IsNullOrEmpty(convId) || !File.Exists(transcriptFilePath)) return;

            string dbPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity-cli", "conversation_summaries.db");
            if (!File.Exists(dbPath)) return;

            int maxStep = 0;
            int lastUserStep = -1;

            string singleConvDb = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity-cli", "conversations", $"{convId}.db");
            if (File.Exists(singleConvDb))
            {
                // Schneller nativer Pfad: SQLite ermittelt stepCount und lastUserStep direkt ohne Dateiscan
                maxStep = -1;
                lastUserStep = -1;
            }
            else
            {
                using (var fs = new FileStream(transcriptFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var reader = new StreamReader(fs))
                {
                    string? line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        try
                        {
                            using var doc = JsonDocument.Parse(line);
                            var root = doc.RootElement;
                            if (root.TryGetProperty("step_index", out var stepProp) && stepProp.TryGetInt32(out int step))
                            {
                                if (step > maxStep) maxStep = step;
                                if (root.TryGetProperty("source", out var srcProp) && srcProp.GetString() == "USER_EXPLICIT")
                                {
                                    lastUserStep = step;
                                }
                            }
                        }
                        catch { }
                    }
                }
            }

            int stepCount = maxStep >= 0 ? maxStep + 1 : 0;
            string nowUtc = DateTime.UtcNow.ToString("o");
            
            string baseFolder = Services.DatabaseService.NormalizePath(!string.IsNullOrWhiteSpace(_projectSettings?.BaseFolder) ? _projectSettings.BaseFolder : ProjectSettingsData.GetDefaultBaseFolder());
            string workspacePath = baseFolder;
            try
            {
                var masterChatsRef = _allMasterChats;
                if (masterChatsRef != null)
                {
                    AgyChatSession? existingChat;
                    lock (masterChatsRef)
                    {
                        existingChat = masterChatsRef.FirstOrDefault(c => string.Equals(c.Id, convId, StringComparison.OrdinalIgnoreCase));
                    }
                    if (existingChat != null && !string.IsNullOrEmpty(existingChat.Workspace) && !string.Equals(Services.DatabaseService.NormalizePath(existingChat.Workspace), baseFolder, StringComparison.OrdinalIgnoreCase))
                    {
                        workspacePath = Services.DatabaseService.NormalizePath(existingChat.Workspace);
                    }
                }

                if (string.Equals(workspacePath, baseFolder, StringComparison.OrdinalIgnoreCase))
                {
                    TerminalTabSession? boundSession = null;
                    TerminalTabSession? activeSession = null;
                    try
                    {
                        var sessionsSnapshot = _terminalSessions.ToArray();
                        boundSession = sessionsSnapshot.FirstOrDefault(t => string.Equals(t.ConversationId, convId, StringComparison.OrdinalIgnoreCase));
                        activeSession = sessionsSnapshot.FirstOrDefault(t => t.Id == _activeTerminalId);
                    }
                    catch { }

                    if (!string.IsNullOrEmpty(boundSession?.ProjectPath) && Directory.Exists(boundSession.ProjectPath) && !string.Equals(Services.DatabaseService.NormalizePath(boundSession.ProjectPath), baseFolder, StringComparison.OrdinalIgnoreCase))
                    {
                        workspacePath = Services.DatabaseService.NormalizePath(boundSession.ProjectPath);
                    }
                    else if (boundSession == null && string.IsNullOrEmpty(activeSession?.ConversationId) && !string.IsNullOrEmpty(activeSession?.ProjectPath) && Directory.Exists(activeSession.ProjectPath) && !string.Equals(Services.DatabaseService.NormalizePath(activeSession.ProjectPath), baseFolder, StringComparison.OrdinalIgnoreCase))
                    {
                        workspacePath = Services.DatabaseService.NormalizePath(activeSession.ProjectPath);
                    }
                }
            }
            catch { }

            _databaseService.EnsureChatSummary(convId, workspacePath, stepCount, lastUserStep);
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[AutoSync Direct DB ERROR] {ex.Message}");
        }
    }

    private DateTime _lastProtobufFallbackWarningTime = DateTime.MinValue;

    private void NotifyProtobufFallbackWarning(string details)
    {
        if ((DateTime.UtcNow - _lastProtobufFallbackWarningTime).TotalSeconds < 60) return;
        _lastProtobufFallbackWarningTime = DateTime.UtcNow;

        DispatcherQueue?.TryEnqueue(() =>
        {
            ShowNotice("Antigravity Chat-Lader Fallback",
                $"Protobuf-Turbo konnte nicht geladen werden ({details}). Das Dashboard ist automatisch und unterbrechungsfrei auf SQLite zurückgesprungen.",
                InfoBarSeverity.Warning);
        });
    }
}
