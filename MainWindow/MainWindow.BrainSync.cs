using Microsoft.UI.Xaml;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

namespace AgyCliDashboard;

public sealed partial class MainWindow : Window
{
    private readonly object _syncLockBrainTimer = new object();
    private FileSystemWatcher? _jetboxWatcher;
    private Timer? _jetboxDebounceTimer;
    private FileSystemWatcher? _conversationsWatcher;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Timer> _conversationDebounceTimers = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _conversationEvalSeq = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _lastNativeSchemaWarningTime = DateTime.MinValue;
    private Timer? _coordinationSyncDebounceTimer;
    private readonly object _coordinationSyncLock = new object();
    private readonly HashSet<string> _trackedCoordinationProjectPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _lastCoordinationSignatures = new(StringComparer.OrdinalIgnoreCase);

    public void NotifyNativeSchemaWarning(Exception ex)
    {
        if (ex == null) return;
        if ((DateTime.UtcNow - _lastNativeSchemaWarningTime).TotalSeconds < 60) return;
        _lastNativeSchemaWarningTime = DateTime.UtcNow;

        TelemetryLogger.Log($"[NativeSchemaWarning] Raising visible user alert: {ex.Message}");
        DispatcherQueue?.TryEnqueue(() =>
        {
            ShowNotice("Antigravity Status-Warnung",
                $"Natives SQLite-Schema nicht lesbar ({ex.Message}) – Fallback auf PTY-Puffer & Protobuf aktiv. Optimierung greift nicht.",
                Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning);
        });
    }

    private void TriggerBrainDebounced()
    {
        lock (_syncLockBrainTimer)
        {
            if (_brainWatcher == null) return;

            _brainWatcherTimer ??= new Timer(_ =>
            {
                DispatcherQueue?.TryEnqueue(() =>
                {
                    _ = LoadChatsAsync();
                });
            }, null, Timeout.Infinite, Timeout.Infinite);

            _brainWatcherTimer.Change(1200, Timeout.Infinite);
        }
    }

    private async void ProcessTranscriptChanged(string changedFilePath)
    {
        try
        {
            TelemetryLogger.Log($"[BrainSync] ProcessTranscriptChanged called for: {changedFilePath}");
            if (string.IsNullOrEmpty(changedFilePath) || !File.Exists(changedFilePath)) return;

            string? convId = null;
            var parts = changedFilePath.Replace('/', '\\').Split('\\');
            for (int i = parts.Length - 2; i >= 0; i--)
            {
                if (parts[i].Equals("brain", StringComparison.OrdinalIgnoreCase) && i + 1 < parts.Length)
                {
                    convId = parts[i + 1];
                    break;
                }
            }

            if (!string.IsNullOrEmpty(convId))
            {
                if (convId.StartsWith("sync-knowledge-", StringComparison.OrdinalIgnoreCase)) return;

                // Ephemere Side-Questions (/btw) erkennen: Laufen in eigener Trajectory, aktualisieren jedoch den Side-Question-Watchdog
                var (isSideQ, isSideQCompleted) = Services.DatabaseService.CheckSideQuestionTranscript(changedFilePath);
                if (isSideQ)
                {
                    if (isSideQCompleted)
                    {
                        LastSideQuestionCompletedUtc = DateTime.UtcNow;
                        TelemetryLogger.Log($"[BrainSync] Side-question (/btw) '{convId}' completed successfully.");
                    }
                    else
                    {
                        TelemetryLogger.Log($"[BrainSync] Side-question (/btw) '{convId}' in progress or aborted.");
                    }
                    return; // Side-Questions niemals an UI-Tabs binden oder als normale Master-Chats anlegen!
                }

                // Subagent check done asynchronously on background thread:
                // Sofortige Subagent-Erkennung ab Zeile 1 der Transkriptdatei
                var (isSubagent, subagentParentId) = Services.DatabaseService.CheckSubagentTranscript(changedFilePath);
                if (!isSubagent)
                {
                    // Fallback auf SQLite / Protobuf Cache
                    string? cachedParent = Services.DatabaseService.TryGetParentConversationId(convId);
                    if (!string.IsNullOrEmpty(cachedParent))
                    {
                        isSubagent = true;
                        subagentParentId = cachedParent;
                    }
                }

                if (isSubagent)
                {
                    // Self-Healing: Falls versehentlich bereits ein UI-Terminal-Tab an diesen Subagenten gebunden war, sofort lösen!
                    DispatcherQueue?.TryEnqueue(() =>
                    {
                        var wronglyBound = _terminalSessions.FirstOrDefault(t => string.Equals(t.ConversationId, convId, StringComparison.OrdinalIgnoreCase));
                        if (wronglyBound != null)
                        {
                            TelemetryLogger.Log($"[BrainSync] Self-healing: Detaching subagent convId '{convId}' from wrongly bound tab '{wronglyBound.Title}' ({wronglyBound.Id}).");
                            wronglyBound.ConversationId = null;
                        }
                    });

                    if (!string.IsNullOrEmpty(subagentParentId))
                    {
                        string rootConvId = Services.DatabaseService.ResolveRootConversationId(subagentParentId);
                        long subSeq = _conversationEvalSeq.AddOrUpdate(rootConvId, 1, (_, prev) => prev + 1);
                        var parentNative = Services.DatabaseService.GetNativeConversationWorkingState(rootConvId);
                        if (parentNative.SchemaError != null)
                        {
                            NotifyNativeSchemaWarning(parentNative.SchemaError);
                        }
                        if (parentNative.Evaluated)
                        {
                            DispatcherQueue?.TryEnqueue(() =>
                            {
                                if (_conversationEvalSeq.TryGetValue(rootConvId, out var latestSubSeq) && subSeq < latestSubSeq) return;
                                SetTerminalWorkingState(rootConvId, parentNative.IsWorking, parentNative.CompletedStepIdx);
                            });
                        }
                    }
                    TelemetryLogger.Log($"[BrainSync] Subagent transcript change for convId: {convId} (parent: {subagentParentId ?? "unknown"}) forwarded to parent working state.");
                    return; // Subagenten NIEMALS an Tabs binden und NIEMALS als Master-Chats anlegen!
                }
                // Subagenten werden nicht als eigene Tabs/Chats angelegt, aktualisieren aber den Arbeitsstatus ihres Eltern-Tabs!
                try
                {
                    string brainPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity-cli", "brain");
                    var subIds = await Services.DatabaseService.CollectSubagentIdsAsync(brainPath);
                    string? parentConvId = Services.DatabaseService.TryGetParentConversationId(convId);
                    if (!string.IsNullOrEmpty(parentConvId) || subIds.Contains(convId))
                    {
                        if (!string.IsNullOrEmpty(parentConvId))
                        {
                            string rootConvId = Services.DatabaseService.ResolveRootConversationId(parentConvId);
                            long subSeq = _conversationEvalSeq.AddOrUpdate(rootConvId, 1, (_, prev) => prev + 1);
                            var parentNative = Services.DatabaseService.GetNativeConversationWorkingState(rootConvId);
                            if (parentNative.SchemaError != null)
                            {
                                NotifyNativeSchemaWarning(parentNative.SchemaError);
                            }
                            if (parentNative.Evaluated)
                            {
                                DispatcherQueue?.TryEnqueue(() =>
                                {
                                    if (_conversationEvalSeq.TryGetValue(rootConvId, out var latestSubSeq) && subSeq < latestSubSeq) return;
                                    SetTerminalWorkingState(rootConvId, parentNative.IsWorking, parentNative.CompletedStepIdx);
                                });
                            }
                        }
                        TelemetryLogger.Log($"[BrainSync] Subagent transcript change for convId: {convId} (parent: {parentConvId ?? "unknown"}) forwarded to parent working state.");
                        return;
                    }
                }
                catch { }

                // Offload synchronous file I/O & SQLite checks onto background Task.Run
                var evalResult = await Task.Run(() =>
                {
                    EnsureChatSummaryInDb(convId, changedFilePath);
                    var (fb, firstUtc, lastUtc) = Services.DatabaseService.ExtractFallbackInfoFromTranscript(changedFilePath);
                    DateTime transTimeUtc = firstUtc ?? File.GetCreationTimeUtc(changedFilePath);
                    DateTime actTimeUtc = lastUtc ?? File.GetLastWriteTimeUtc(changedFilePath);

                    long s = _conversationEvalSeq.AddOrUpdate(convId, 1, (_, prev) => prev + 1);
                    var ns = Services.DatabaseService.GetNativeConversationWorkingState(convId);
                    bool working = ns.Evaluated ? ns.IsWorking : CheckIfTranscriptIsWorking(changedFilePath);
                    var (topic, summary) = ExtractLatestTopicAndSummaryFromTranscript(changedFilePath);
                    string projDir = ResolveChatProjectPath(convId);
                    string normProjDir = Services.DatabaseService.NormalizePath(projDir);
                    string bFolder = Services.DatabaseService.NormalizePath(!string.IsNullOrWhiteSpace(_projectSettings?.BaseFolder) ? _projectSettings.BaseFolder : ProjectSettingsData.GetDefaultBaseFolder());
                    bool locked = Services.DatabaseService.IsPresenceLocked(convId);
                    DateTime modLocal = actTimeUtc.ToLocalTime();

                    return (fb, firstUtc, transTimeUtc, actTimeUtc, modLocal, s, ns, working, topic, summary, normProjDir, bFolder, locked);
                });

                var (fallback, firstInputUtc, transcriptTimeUtc, activityTimeUtc, modifiedLocal, seq, nativeState, isWorking, latestTopic, latestSummary, normChatProjDir, baseFolder, isNewConvLocked) = evalResult;
                if (nativeState.SchemaError != null)
                {
                    NotifyNativeSchemaWarning(nativeState.SchemaError);
                }

                _ = RefreshTranscriptTokensAsync(changedFilePath);

                DispatcherQueue?.TryEnqueue(() => 
                {
                    if (_conversationEvalSeq.TryGetValue(convId, out var latestSeq) && seq < latestSeq) return;

                    UpdateTokenPeakMeter(false);

                    // Leichtgewichtiges In-Place-Update der Sidebar-Zeitstempel/Schritte ohne vollen LoadChatsAsync-Reload
                    lock (_allMasterChats)
                    {
                        var mc = _allMasterChats.FirstOrDefault(c => string.Equals(c.Id, convId, StringComparison.OrdinalIgnoreCase));
                        if (mc != null)
                        {
                            mc.LastModified = modifiedLocal;
                            if (nativeState.CompletedStepIdx > 0 && nativeState.CompletedStepIdx + 1 > mc.StepCount)
                            {
                                mc.StepCount = nativeState.CompletedStepIdx + 1;
                            }
                        }
                    }
                    var sidebarChat = _chats.FirstOrDefault(c => string.Equals(c.Id, convId, StringComparison.OrdinalIgnoreCase));
                    if (sidebarChat != null)
                    {
                        if (sidebarChat.LastModified != modifiedLocal) sidebarChat.LastModified = modifiedLocal;
                        if (nativeState.CompletedStepIdx > 0 && nativeState.CompletedStepIdx + 1 > sidebarChat.StepCount)
                        {
                            sidebarChat.StepCount = nativeState.CompletedStepIdx + 1;
                        }
                    }

                    var matchingSession = _terminalSessions.FirstOrDefault(t => string.Equals(t.ConversationId, convId, StringComparison.OrdinalIgnoreCase));
                    SetTerminalWorkingState(convId, isWorking, nativeState.CompletedStepIdx);

                    if (matchingSession != null)
                    {
                        // Falls in _allMasterChats bereits ein echter KI-Titel vorliegt, synchronisiere ihn direkt
                        if (!string.IsNullOrWhiteSpace(latestTopic)) matchingSession.CurrentTopic = latestTopic;
                        if (!string.IsNullOrWhiteSpace(latestSummary)) matchingSession.LastSummary = latestSummary;
                        TriggerCoordinationSyncDebounced();
                        string? realTitle = null;
                        lock (_allMasterChats)
                        {
                            var mc = _allMasterChats.FirstOrDefault(c => string.Equals(c.Id, convId, StringComparison.OrdinalIgnoreCase));
                            if (mc != null && !string.IsNullOrWhiteSpace(mc.Title) &&
                                !mc.Title.Equals("Neuer Chat", StringComparison.OrdinalIgnoreCase) &&
                                !mc.Title.StartsWith("Chat:", StringComparison.OrdinalIgnoreCase))
                            {
                                realTitle = mc.Title;
                            }
                        }

                        bool isGoogleChatSession = matchingSession.IsGoogleChat;
                        if (isGoogleChatSession)
                        {
                            if (!matchingSession.Title.StartsWith("Google Chat (", StringComparison.OrdinalIgnoreCase) &&
                                !matchingSession.Title.StartsWith("Executive Chat (", StringComparison.OrdinalIgnoreCase))
                            {
                                matchingSession.Title = $"Google Chat ({DateTime.Now:dd.MM.yyyy, HH:mm})";
                            }
                            lock (_allMasterChats)
                            {
                                var mc = _allMasterChats.FirstOrDefault(c => string.Equals(c.Id, convId, StringComparison.OrdinalIgnoreCase));
                                if (mc != null && mc.Title != matchingSession.Title)
                                {
                                    mc.Title = matchingSession.Title;
                                }
                            }
                        }
                        else if (!string.IsNullOrEmpty(realTitle) && matchingSession.Title != realTitle)
                        {
                            matchingSession.Title = realTitle;
                            RenderWorkspaceTabs();
                        }
                        else if ((matchingSession.Title == "Neuer Chat" || string.IsNullOrWhiteSpace(matchingSession.Title)) && !string.IsNullOrWhiteSpace(fallback))
                        {
                            matchingSession.Title = fallback;
                            RenderWorkspaceTabs();
                        }

                        if (string.Equals(_uiStates.LastActiveTab, "history", StringComparison.OrdinalIgnoreCase) ||
                        (string.Equals(_uiStates.LastActiveTab, "prompts", StringComparison.OrdinalIgnoreCase) && UcPromptsSidebar?.IsTemplatesMode == false))
                    {
                        UpdatePromptsTab();
                    }
                        return;
                    }

                    // 2. Dynamisch einen ungebundenen (oder nach /undo beim 1. Turn verwaisten) Tab mit der ConversationId verknüpfen
                    // WICHTIG: Strikte Tab- & Projekt-Isolierung:
                    // a) Altersschutz: Das Transkript bzw. dessen letzte Aktivität muss zeitlich NACH (oder max. 30s vor) der Erstellung des Tabs entstanden sein. Alte Chats dürfen niemals freie Tabs kapern!
                    // b) Projektschutz: Der Projektpfad muss exakt übereinstimmen (oder Tab ist "Globaler Fokus" und Chat liegt im Root-Verzeichnis).
                    // c) Rebinding-Schutz: Hatte ein Tab bereits eine ConversationId, darf er nur dann neu gebunden werden, wenn deren Prozess-Lock (.lock) von agy.exe freigegeben wurde (z. B. nach /undo beim 1. Schritt oder /new), während die neue convId aktiv gesperrt ist!
                    // d) Subagenten-Schutz: Transkripte ohne reale Benutzer-Eingabe (firstInputUtc == null) dürfen NIEMALS an interaktive UI-Terminal-Tabs gebunden werden!

                    if (firstInputUtc == null)
                    {
                        TelemetryLogger.Log($"[BrainSync] Skipping dynamic tab binding for convId '{convId}' - no user input steps found (autonomous background subagent).");
                        return;
                    }

                    var candidateSessions = _terminalSessions.Where(t => 
                    {
                        bool isUnbound = string.IsNullOrEmpty(t.ConversationId);
                        bool isOrphanedAfterUndoOrNew = !isUnbound &&
                            isNewConvLocked &&
                            Services.DatabaseService.HasPresenceLockFile(t.ConversationId!) &&
                            !Services.DatabaseService.IsPresenceLocked(t.ConversationId!) &&
                            (DateTime.UtcNow - transcriptTimeUtc).TotalMinutes <= 10 &&
                            ((DateTime.UtcNow - t.LastPromptDispatchedUtc).TotalMinutes <= 10 || t.Id == _activeTerminalId);

                        if (!isUnbound && !isOrphanedAfterUndoOrNew) return false;
                        if (string.IsNullOrEmpty(t.ProjectPath)) return false;
                        if (isUnbound && !t.HasPromptBeenDispatched) return false;
                        if (!(t.IsUsed || t.HasPromptBeenDispatched)) return false;

                        bool projMatch =
                            string.Equals(Services.DatabaseService.NormalizePath(t.ProjectPath), normChatProjDir, StringComparison.OrdinalIgnoreCase) ||
                            (t.ProjectName == "Globaler Fokus" && normChatProjDir.StartsWith(Services.DatabaseService.NormalizePath(t.ProjectPath), StringComparison.OrdinalIgnoreCase)) ||
                            (string.Equals(normChatProjDir, baseFolder, StringComparison.OrdinalIgnoreCase) && t.Id == _activeTerminalId);
                        if (!projMatch) return false;

                        DateTime refTimeUtc = t.LastPromptDispatchedUtc > t.CreatedAt ? t.LastPromptDispatchedUtc : t.CreatedAt;
                        bool timeMatch =
                            transcriptTimeUtc >= (t.CreatedAt - TimeSpan.FromSeconds(30)) &&
                            (transcriptTimeUtc <= (refTimeUtc + TimeSpan.FromHours(2)) || (DateTime.UtcNow - t.LastPromptDispatchedUtc).TotalMinutes <= 15) &&
                            (t.CreatedAt >= DateTime.UtcNow.AddHours(-12) || (DateTime.UtcNow - t.LastPromptDispatchedUtc).TotalMinutes <= 30);

                        return timeMatch;
                    }).ToList();

                    var unlinkedSession = candidateSessions.FirstOrDefault(t => string.IsNullOrEmpty(t.ConversationId) && t.HasPromptBeenDispatched && t.Id == _activeTerminalId)
                                          ?? candidateSessions.FirstOrDefault(t => string.IsNullOrEmpty(t.ConversationId) && t.HasPromptBeenDispatched)
                                          ?? candidateSessions.FirstOrDefault(t => t.HasPromptBeenDispatched && t.Id == _activeTerminalId)
                                          ?? candidateSessions.FirstOrDefault(t => t.HasPromptBeenDispatched)
                                          ?? candidateSessions.FirstOrDefault(t => t.IsUsed && t.Id == _activeTerminalId)
                                          ?? candidateSessions.FirstOrDefault(t => t.IsUsed);


                    if (unlinkedSession != null)
                    {
                        string? oldConvId = unlinkedSession.ConversationId;
                        unlinkedSession.ConversationId = convId;
                        if (isWorking && !nativeState.Evaluated && unlinkedSession.Control?.ConPTYTerm != null)
                        {
                            bool isRecentlyDispatched = (DateTime.UtcNow - unlinkedSession.LastPromptDispatchedUtc).TotalMilliseconds <= 4500;
                            if (!isRecentlyDispatched && Helpers.TerminalBufferManager.IsTerminalAtIdlePrompt(unlinkedSession.Control.ConPTYTerm))
                            {
                                isWorking = false;
                            }
                        }
                        unlinkedSession.IsUsed = true;
                        unlinkedSession.HasPromptBeenDispatched = true;
                        if (unlinkedSession.Id == _initialTerminalId)
                        {
                            _initialTerminalId = null;
                        }
                        SaveChatAutoReflexion(convId, unlinkedSession.IsAutoReflexionEnabled);

                        if (!string.IsNullOrEmpty(normChatProjDir) && Directory.Exists(normChatProjDir) &&
                            !string.Equals(normChatProjDir, Services.DatabaseService.NormalizePath(Environment.CurrentDirectory), StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(normChatProjDir, baseFolder, StringComparison.OrdinalIgnoreCase))
                        {
                            unlinkedSession.ProjectPath = normChatProjDir;
                            unlinkedSession.ProjectName = Path.GetFileName(normChatProjDir.TrimEnd('\\', '/'));
                        }

                        TelemetryLogger.Log($"[BrainSync] Dynamically linked tab session {unlinkedSession.Id} (prevConvId: {oldConvId ?? "none"}, Project: {unlinkedSession.ProjectPath}) to convId {convId}");
                        EnsureChatSummaryInDb(convId, changedFilePath);
                        SaveUiStates();

                        // Prüfen, ob in _allMasterChats bereits ein echter Titel vorliegt
                        string? realTitle = null;
                        lock (_allMasterChats)
                        {
                            var mc = _allMasterChats.FirstOrDefault(c => string.Equals(c.Id, convId, StringComparison.OrdinalIgnoreCase));
                            if (mc != null && !string.IsNullOrWhiteSpace(mc.Title) &&
                                !mc.Title.Equals("Neuer Chat", StringComparison.OrdinalIgnoreCase) &&
                                !mc.Title.StartsWith("Chat:", StringComparison.OrdinalIgnoreCase))
                            {
                                realTitle = mc.Title;
                            }
                        }

                        bool isGoogleChatSession = unlinkedSession.IsGoogleChat;
                        if (isGoogleChatSession)
                        {
                            if (!unlinkedSession.Title.StartsWith("Google Chat (", StringComparison.OrdinalIgnoreCase) &&
                                !unlinkedSession.Title.StartsWith("Executive Chat (", StringComparison.OrdinalIgnoreCase))
                            {
                                unlinkedSession.Title = $"Google Chat ({DateTime.Now:dd.MM.yyyy, HH:mm})";
                            }
                            lock (_allMasterChats)
                            {
                                var mc = _allMasterChats.FirstOrDefault(c => string.Equals(c.Id, convId, StringComparison.OrdinalIgnoreCase));
                                if (mc != null && mc.Title != unlinkedSession.Title)
                                {
                                    mc.Title = unlinkedSession.Title;
                                }
                            }
                        }
                        else if (!string.IsNullOrEmpty(realTitle) && unlinkedSession.Title != realTitle)
                        {
                            unlinkedSession.Title = realTitle;
                        }
                        else if (!string.IsNullOrEmpty(oldConvId) || unlinkedSession.Title == "Neuer Chat" || string.IsNullOrWhiteSpace(unlinkedSession.Title))
                        {
                            if (!string.IsNullOrWhiteSpace(fallback))
                            {
                                unlinkedSession.Title = fallback;
                            }
                        }

                        SetTerminalWorkingState(unlinkedSession.Id, isWorking, nativeState.CompletedStepIdx);
                        if (!string.IsNullOrWhiteSpace(latestTopic)) unlinkedSession.CurrentTopic = latestTopic;
                        if (!string.IsNullOrWhiteSpace(latestSummary)) unlinkedSession.LastSummary = latestSummary;
                        TriggerCoordinationSyncDebounced();
                        RenderWorkspaceTabs();
                    }
                    else
                    {
                        TelemetryLogger.Log($"[BrainSync] Notice: Transcript change for convId '{convId}' (Project: '{normChatProjDir}', CreatedAt: {transcriptTimeUtc:O}, Activity: {activityTimeUtc:O}) not linked to any tab (no matching unlinked session found).");
                    }

                    if (string.Equals(_uiStates.LastActiveTab, "history", StringComparison.OrdinalIgnoreCase) ||
                        (string.Equals(_uiStates.LastActiveTab, "prompts", StringComparison.OrdinalIgnoreCase) && UcPromptsSidebar?.IsTemplatesMode == false))
                    {
                        UpdatePromptsTab();
                    }
                });
            }
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[AutoSync ERROR] ProcessTranscriptChanged: {ex.Message}");
        }
    }

    private string ResolveChatProjectPath(string convId)
    {
        if (string.IsNullOrEmpty(convId)) return Services.DatabaseService.NormalizePath(Environment.CurrentDirectory);

        // 1. Check _allMasterChats for the chat's actual recorded Workspace
        AgyChatSession? chat = null;
        if (_allMasterChats != null)
        {
            lock (_allMasterChats)
            {
                chat = _allMasterChats.FirstOrDefault(c => string.Equals(c.Id, convId, StringComparison.OrdinalIgnoreCase));
            }
        }
        if (chat != null && !string.IsNullOrWhiteSpace(chat.Workspace))
        {
            string ws = Services.DatabaseService.NormalizePath(chat.Workspace);
            if (Directory.Exists(ws)) return ws;
        }

        // 2. Check workspace_uris directly via DatabaseService
        try
        {
            var val = _databaseService.GetWorkspaceUris(convId);
            if (!string.IsNullOrEmpty(val))
            {
                try
                {
                    using var uriDoc = System.Text.Json.JsonDocument.Parse(val);
                    if (uriDoc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array && uriDoc.RootElement.GetArrayLength() > 0)
                    {
                        string rawFirst = uriDoc.RootElement[0].GetString() ?? "";
                        string ws = Services.DatabaseService.NormalizePath(rawFirst);
                        if (Directory.Exists(ws)) return ws;
                    }
                }
                catch
                {
                    string unescaped = Uri.UnescapeDataString(val);
                    var match = System.Text.RegularExpressions.Regex.Match(unescaped, @"[A-Za-z]:\\[^""\n\r<\]]+|[A-Za-z]:\/[^""\n\r<\]]+");
                    if (match.Success)
                    {
                        string ws = Services.DatabaseService.NormalizePath(match.Value);
                        if (Directory.Exists(ws)) return ws;
                    }
                }
            }
        }
        catch { }

        // 3. Fallback: Check if there is an active session explicitly bound to convId
        TerminalTabSession[] sessionsSnapshot;
        try { sessionsSnapshot = _terminalSessions.ToArray(); } catch { sessionsSnapshot = Array.Empty<TerminalTabSession>(); }
        var boundSession = sessionsSnapshot.FirstOrDefault(t => string.Equals(t.ConversationId, convId, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrEmpty(boundSession?.ProjectPath))
        {
            string ws = Services.DatabaseService.NormalizePath(boundSession.ProjectPath);
            if (Directory.Exists(ws)) return ws;
        }

        return Services.DatabaseService.NormalizePath(Environment.CurrentDirectory);
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Timer> _transcriptDebounceTimers = new(StringComparer.OrdinalIgnoreCase);

    private void OnBrainTranscriptChanged(object sender, FileSystemEventArgs e)
    {
        if (_isWatchersDisposed || DispatcherQueue == null) return;
        lock (_syncLockBrainTimer)
        {
            if (_brainWatcher == null) return;

            if (e.ChangeType == WatcherChangeTypes.Changed || e.ChangeType == WatcherChangeTypes.Created)
            {
                string fullPath = e.FullPath;
                var timer = _transcriptDebounceTimers.GetOrAdd(fullPath, path => new Timer(state =>
                {
                    if (state is string p)
                    {
                        try
                        {
                            ProcessTranscriptChanged(p);
                        }
                        catch { }
                    }
                }, path, Timeout.Infinite, Timeout.Infinite));

                try { timer.Change(150, Timeout.Infinite); } catch { }
            }
        }

        // Vollen LoadChatsAsync-Reload nur bei neuen/gelöschten Dateien oder noch unbekannten ConversationIds auslösen
        bool needsFullReload = e.ChangeType != WatcherChangeTypes.Changed;
        if (!needsFullReload && !string.IsNullOrEmpty(e.FullPath))
        {
            string? convId = null;
            var parts = e.FullPath.Replace('/', '\\').Split('\\');
            for (int i = parts.Length - 2; i >= 0; i--)
            {
                if (parts[i].Equals("brain", StringComparison.OrdinalIgnoreCase) && i + 1 < parts.Length)
                {
                    convId = parts[i + 1];
                    break;
                }
            }

            if (!string.IsNullOrEmpty(convId) && !convId.StartsWith("sync-knowledge-", StringComparison.OrdinalIgnoreCase))
            {
                string? parentId = Services.DatabaseService.TryGetParentConversationId(convId);
                if (string.IsNullOrEmpty(parentId))
                {
                    bool knownInMaster;
                    lock (_allMasterChats)
                    {
                        knownInMaster = _allMasterChats.Any(c => string.Equals(c.Id, convId, StringComparison.OrdinalIgnoreCase));
                    }
                    if (!knownInMaster)
                    {
                        needsFullReload = true;
                    }
                }
            }
        }

        if (needsFullReload)
        {
            TriggerBrainDebounced();
        }
    }

    private void OnConversationDbChanged(object sender, FileSystemEventArgs e)
    {
        if (_isWatchersDisposed || DispatcherQueue == null) return;
        try
        {
            string fileName = Path.GetFileName(e.Name ?? "");
            if (string.IsNullOrEmpty(fileName)) return;

            string convId = fileName;
            int dotIdx = convId.IndexOf(".db", StringComparison.OrdinalIgnoreCase);
            if (dotIdx > 0)
            {
                convId = convId.Substring(0, dotIdx);
            }
            if (convId.Length < 30 || convId.StartsWith("sync-knowledge-", StringComparison.OrdinalIgnoreCase)) return;

            var timer = _conversationDebounceTimers.GetOrAdd(convId, cid => new Timer(state =>
            {
                if (state is string id)
                {
                    try
                    {
                        string targetId = Services.DatabaseService.ResolveRootConversationId(id);
                        long seq = _conversationEvalSeq.AddOrUpdate(targetId, 1, (_, prev) => prev + 1);
                        var native = Services.DatabaseService.GetNativeConversationWorkingState(targetId);
                        if (native.SchemaError != null)
                        {
                            NotifyNativeSchemaWarning(native.SchemaError);
                        }

                        _ = RefreshTranscriptTokensAsync(ResolveActiveTranscriptPath(targetId));

                        if (native.Evaluated)
                        {
                            DispatcherQueue?.TryEnqueue(() =>
                            {
                                if (_conversationEvalSeq.TryGetValue(targetId, out var latestSeq) && seq < latestSeq)
                                {
                                    return;
                                }
                                SetTerminalWorkingState(targetId, native.IsWorking, native.CompletedStepIdx);
                            });
                        }
                    }
                    catch { }
                }
            }, convId, Timeout.Infinite, Timeout.Infinite));

            try { timer.Change(100, Timeout.Infinite); } catch { }
        }
        catch { }
    }

    private void OnJetboxSummariesChanged(object sender, FileSystemEventArgs e)
    {
        if (_isWatchersDisposed || DispatcherQueue == null) return;
        try
        {
            lock (_syncLockBrainTimer)
            {
                if (_isWatchersDisposed) return;
                _jetboxDebounceTimer ??= new Timer(_ =>
                {
                    DispatcherQueue?.TryEnqueue(() =>
                    {
                        _ = LoadChatsAsync();
                    });
                });
                _jetboxDebounceTimer.Change(250, Timeout.Infinite);
            }
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[JetboxWatcher] Debounce error: {ex.Message}");
        }
    }

    private void OnBrainTranscriptRenamed(object sender, RenamedEventArgs e)
    {
        if (_isWatchersDisposed || DispatcherQueue == null) return;
        TriggerBrainDebounced();
    }

    private void InitBrainWatcher()
    {
        try
        {
            string brainPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity-cli", "brain");
            if (!Directory.Exists(brainPath))
                Directory.CreateDirectory(brainPath);

            if (_brainWatcher != null)
            {
                _brainWatcher.EnableRaisingEvents = false;
                _brainWatcher.Changed -= OnBrainTranscriptChanged;
                _brainWatcher.Created -= OnBrainTranscriptChanged;
                _brainWatcher.Deleted -= OnBrainTranscriptChanged;
                _brainWatcher.Renamed -= OnBrainTranscriptRenamed;
                _brainWatcher.Dispose();
                _brainWatcher = null;
            }

            string convPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity-cli", "conversations");
            if (Directory.Exists(convPath))
            {
                if (_conversationsWatcher != null)
                {
                    _conversationsWatcher.EnableRaisingEvents = false;
                    _conversationsWatcher.Changed -= OnConversationDbChanged;
                    _conversationsWatcher.Created -= OnConversationDbChanged;
                    _conversationsWatcher.Dispose();
                    _conversationsWatcher = null;
                }

                _conversationsWatcher = new FileSystemWatcher(convPath, "*.db*")
                {
                    IncludeSubdirectories = false,
                    EnableRaisingEvents = true
                };

                _conversationsWatcher.Changed += OnConversationDbChanged;
                _conversationsWatcher.Created += OnConversationDbChanged;
            }

            string agyDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity-cli");
            if (Directory.Exists(agyDir))
            {
                if (_jetboxWatcher != null)
                {
                    _jetboxWatcher.EnableRaisingEvents = false;
                    _jetboxWatcher.Changed -= OnJetboxSummariesChanged;
                    _jetboxWatcher.Created -= OnJetboxSummariesChanged;
                    _jetboxWatcher.Dispose();
                    _jetboxWatcher = null;
                }

                _jetboxWatcher = new FileSystemWatcher(agyDir, "jetbox_summaries_proto.pb")
                {
                    IncludeSubdirectories = false,
                    EnableRaisingEvents = true
                };

                _jetboxWatcher.Changed += OnJetboxSummariesChanged;
                _jetboxWatcher.Created += OnJetboxSummariesChanged;
            }

            _brainWatcher = new FileSystemWatcher(brainPath, "transcript.jsonl")
            {
                IncludeSubdirectories = true,
                EnableRaisingEvents = true
            };

            _brainWatcher.Changed += OnBrainTranscriptChanged;
            _brainWatcher.Created += OnBrainTranscriptChanged;
            _brainWatcher.Deleted += OnBrainTranscriptChanged;
            _brainWatcher.Renamed += OnBrainTranscriptRenamed;
        }
        catch { }
    }

    /// <summary>
    /// Wird nach dem Senden eines Prompts aufgerufen, um die Chat-Liste latenzfrei zu aktualisieren.
    /// Das frühere /resume PTY-Hintergrundterminal wurde vollständig abgelöst durch die
    /// native Protobuf-Feld-15-Auslese (summary_annotations) und den FileSystemWatcher auf jetbox_summaries_proto.pb.
    /// </summary>
    private void TriggerPromptResumeSync()
    {
        _ = LoadChatsAsync();
    }

    public void TriggerCoordinationSyncDebounced()
    {
        if (_isWatchersDisposed || _isRestoringSessions) return;
        lock (_coordinationSyncLock)
        {
            _coordinationSyncDebounceTimer ??= new Timer(_ =>
            {
                try
                {
                    SyncOpenProjectChatsCoordination();
                }
                catch (Exception ex)
                {
                    TelemetryLogger.Log($"[CoordinationSync ERROR] {ex.Message}");
                }
            }, null, Timeout.Infinite, Timeout.Infinite);

            try { _coordinationSyncDebounceTimer.Change(300, Timeout.Infinite); } catch { }
        }
    }

    private void SyncOpenProjectChatsCoordination()
    {
        if (_isWatchersDisposed || _isRestoringSessions) return;

        TerminalTabSession[] sessionsSnapshot;
        string activeTermId;
        try
        {
            sessionsSnapshot = _terminalSessions.ToArray();
            activeTermId = _activeTerminalId;
        }
        catch
        {
            return;
        }

        string baseFolder = Services.DatabaseService.NormalizePath(
            !string.IsNullOrWhiteSpace(_projectSettings?.BaseFolder)
                ? _projectSettings.BaseFolder
                : ProjectSettingsData.GetDefaultBaseFolder());

        var sessionsByProject = new Dictionary<string, List<TerminalTabSession>>(StringComparer.OrdinalIgnoreCase);

        foreach (var s in sessionsSnapshot)
        {
            if (s == null) continue;
            if (string.IsNullOrWhiteSpace(s.ConversationId) && !s.HasPromptBeenDispatched && !s.IsWorking)
            {
                continue;
            }

            string projPath = !string.IsNullOrWhiteSpace(s.ProjectPath)
                ? Services.DatabaseService.NormalizePath(s.ProjectPath)
                : (!string.IsNullOrWhiteSpace(s.ConversationId) ? Services.DatabaseService.NormalizePath(ResolveChatProjectPath(s.ConversationId)) : string.Empty);

            if (string.IsNullOrWhiteSpace(projPath) || !Directory.Exists(projPath))
            {
                continue;
            }

            if (string.Equals(projPath, baseFolder, StringComparison.OrdinalIgnoreCase) &&
                !File.Exists(Path.Combine(projPath, ".agents", "coordination.json")))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(s.ConversationId) &&
                (string.IsNullOrWhiteSpace(s.CurrentTopic) || string.IsNullOrWhiteSpace(s.LastSummary)))
            {
                try
                {
                    string tPath = ResolveActiveTranscriptPath(s.ConversationId);
                    var (topic, summary) = ExtractLatestTopicAndSummaryFromTranscript(tPath);
                    if (!string.IsNullOrWhiteSpace(topic) && string.IsNullOrWhiteSpace(s.CurrentTopic))
                    {
                        s.CurrentTopic = topic;
                    }
                    if (!string.IsNullOrWhiteSpace(summary) && string.IsNullOrWhiteSpace(s.LastSummary))
                    {
                        s.LastSummary = summary;
                    }
                }
                catch { }
            }

            if (!sessionsByProject.TryGetValue(projPath, out var list))
            {
                list = new List<TerminalTabSession>();
                sessionsByProject[projPath] = list;
            }
            list.Add(s);
        }

        HashSet<string> allTargetPaths;
        lock (_coordinationSyncLock)
        {
            foreach (var p in sessionsByProject.Keys)
            {
                _trackedCoordinationProjectPaths.Add(p);
            }
            allTargetPaths = new HashSet<string>(_trackedCoordinationProjectPaths, StringComparer.OrdinalIgnoreCase);
        }

        foreach (string projPath in allTargetPaths)
        {
            try
            {
                sessionsByProject.TryGetValue(projPath, out var openList);
                openList ??= new List<TerminalTabSession>();

                string agentsDir = Path.Combine(projPath, ".agents");
                string coordPath = Path.Combine(agentsDir, "coordination.json");

                if (openList.Count == 0 && !File.Exists(coordPath))
                {
                    continue;
                }

                var preservedActiveSessions = new List<JsonElement>();
                string existingRaw = string.Empty;
                if (File.Exists(coordPath))
                {
                    try
                    {
                        using var fs = new FileStream(coordPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        using var reader = new StreamReader(fs, Encoding.UTF8);
                        existingRaw = reader.ReadToEnd();
                        if (!string.IsNullOrWhiteSpace(existingRaw))
                        {
                            using var doc = JsonDocument.Parse(existingRaw);
                            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                                doc.RootElement.TryGetProperty("active_sessions", out var actProp) &&
                                actProp.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var item in actProp.EnumerateArray())
                                {
                                    bool isStale = false;
                                    if (item.ValueKind == JsonValueKind.Object &&
                                        item.TryGetProperty("timestamp", out var tsProp) &&
                                        tsProp.ValueKind == JsonValueKind.String &&
                                        DateTimeOffset.TryParse(tsProp.GetString(), out var tsDto))
                                    {
                                        if ((DateTimeOffset.UtcNow - tsDto).TotalMinutes > 45)
                                        {
                                            isStale = true;
                                        }
                                    }
                                    if (!isStale)
                                    {
                                        preservedActiveSessions.Add(item.Clone());
                                    }
                                }
                            }
                        }
                    }
                    catch { }
                }

                var openChatsPayload = openList.Select(s =>
                {
                    string cleanTitle = (s.Title ?? "Chat").Trim();
                    if (cleanTitle.StartsWith("\U0001F680")) cleanTitle = cleanTitle.Substring("\U0001F680".Length).TrimStart();
                    if (cleanTitle.StartsWith("\U0001F980")) cleanTitle = cleanTitle.Substring("\U0001F980".Length).TrimStart();

                    DateTime lastAct = s.LastWorkingStateChangedUtc > s.CreatedAt ? s.LastWorkingStateChangedUtc : s.CreatedAt;
                    if (s.LastPromptDispatchedUtc > lastAct) lastAct = s.LastPromptDispatchedUtc;

                    string topic = !string.IsNullOrWhiteSpace(s.CurrentTopic) ? s.CurrentTopic : cleanTitle;

                    return new
                    {
                        conversation_id = s.ConversationId ?? ("pending-" + s.Id),
                        title = cleanTitle,
                        status = s.IsWorking ? "working" : "idle",
                        is_focused_tab = (s.Id == activeTermId),
                        last_activity_utc = lastAct.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ"),
                        current_topic = topic,
                        last_summary = s.LastSummary ?? string.Empty
                    };
                }).ToList();

                string sigPayload = JsonSerializer.Serialize(new
                {
                    open_chat_count = openChatsPayload.Count,
                    open_project_chats = openChatsPayload,
                    active_sessions = preservedActiveSessions
                });

                if (_lastCoordinationSignatures.TryGetValue(coordPath, out var prevSig) &&
                    string.Equals(prevSig, sigPayload, StringComparison.Ordinal) &&
                    existingRaw.Contains("\"open_project_chats\"", StringComparison.Ordinal))
                {
                    continue;
                }

                if (!Directory.Exists(agentsDir))
                {
                    Directory.CreateDirectory(agentsDir);
                }

                var fullPayload = new
                {
                    open_chat_count = openChatsPayload.Count,
                    updated_at_utc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                    open_project_chats = openChatsPayload,
                    active_sessions = preservedActiveSessions
                };

                string jsonOut = JsonSerializer.Serialize(fullPayload, new JsonSerializerOptions { WriteIndented = true });
                using (var outFs = new FileStream(coordPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
                using (var writer = new StreamWriter(outFs, new UTF8Encoding(false)))
                {
                    writer.Write(jsonOut);
                }

                _lastCoordinationSignatures[coordPath] = sigPayload;
            }
            catch (Exception ex)
            {
                TelemetryLogger.Log($"[CoordinationSync] Error writing coordination.json for {projPath}: {ex.Message}");
            }
        }
    }

    public static (string Topic, string Summary) ExtractLatestTopicAndSummaryFromTranscript(string filePath)
    {
        if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath)) return (string.Empty, string.Empty);

        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length == 0) return (string.Empty, string.Empty);

            long readLen = Math.Min(65536, fs.Length);
            fs.Seek(-readLen, SeekOrigin.End);

            byte[] buf = new byte[readLen];
            int read = fs.Read(buf, 0, (int)readLen);
            string tail = Encoding.UTF8.GetString(buf, 0, read);

            string[] lines = tail.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0) return (string.Empty, string.Empty);

            int startIdx = (fs.Length > readLen && lines.Length > 1) ? 1 : 0;

            var userPrompts = new List<string>();
            string latestSummary = string.Empty;

            for (int i = startIdx; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (string.IsNullOrWhiteSpace(line) || !line.StartsWith("{") || !line.EndsWith("}")) continue;

                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    string source = root.TryGetProperty("source", out var sProp) && sProp.ValueKind == JsonValueKind.String ? sProp.GetString() ?? "" : "";
                    string type = root.TryGetProperty("type", out var tProp) && tProp.ValueKind == JsonValueKind.String ? tProp.GetString() ?? "" : "";

                    bool isUserInput = string.Equals(source, "USER_INPUT", StringComparison.OrdinalIgnoreCase) ||
                                       string.Equals(source, "USER_EXPLICIT", StringComparison.OrdinalIgnoreCase) ||
                                       string.Equals(type, "USER_INPUT", StringComparison.OrdinalIgnoreCase);

                    if (isUserInput && root.TryGetProperty("content", out var cProp) && cProp.ValueKind == JsonValueKind.String)
                    {
                        string raw = cProp.GetString() ?? "";
                        var reqMatch = Regex.Match(raw, @"<USER_REQUEST>([\s\S]*?)</USER_REQUEST>", RegexOptions.IgnoreCase);
                        string reqText = reqMatch.Success ? reqMatch.Groups[1].Value.Trim() : raw.Trim();
                        string cleaned = CleanPromptForDisplay(reqText);
                        cleaned = Regex.Replace(cleaned, @"\s+", " ").Trim();
                        if (!string.IsNullOrWhiteSpace(cleaned))
                        {
                            userPrompts.Add(cleaned);
                        }
                    }
                    else if ((string.Equals(type, "PLANNER_RESPONSE", StringComparison.OrdinalIgnoreCase) ||
                              (string.IsNullOrEmpty(type) && string.Equals(source, "MODEL", StringComparison.OrdinalIgnoreCase))) &&
                             root.TryGetProperty("content", out var mProp) && mProp.ValueKind == JsonValueKind.String)
                    {
                        string mContent = mProp.GetString() ?? "";
                        string sum = ExtractAssistantSummary(mContent);
                        if (!string.IsNullOrWhiteSpace(sum))
                        {
                            latestSummary = sum;
                        }
                    }
                }
                catch { }
            }

            string latestTopic = string.Empty;
            if (userPrompts.Count > 0)
            {
                string last = userPrompts[userPrompts.Count - 1];
                bool isShortConfirmation = last.Length <= 14 && (
                    last.Equals("[go]", StringComparison.OrdinalIgnoreCase) ||
                    last.Equals("go", StringComparison.OrdinalIgnoreCase) ||
                    last.Equals("[deploy]", StringComparison.OrdinalIgnoreCase) ||
                    last.Equals("deploy", StringComparison.OrdinalIgnoreCase) ||
                    last.Equals("ja", StringComparison.OrdinalIgnoreCase) ||
                    last.Equals("ok", StringComparison.OrdinalIgnoreCase) ||
                    last.Equals("weiter", StringComparison.OrdinalIgnoreCase));

                if (isShortConfirmation && userPrompts.Count >= 2)
                {
                    string prev = userPrompts[userPrompts.Count - 2];
                    latestTopic = $"{last} -> {prev}";
                }
                else
                {
                    latestTopic = last;
                }
            }

            if (latestTopic.Length > 220) latestTopic = latestTopic.Substring(0, 217) + "...";
            if (latestSummary.Length > 240) latestSummary = latestSummary.Substring(0, 237) + "...";

            return (latestTopic, latestSummary);
        }
        catch
        {
            return (string.Empty, string.Empty);
        }
    }

    public static bool CheckIfTranscriptIsWorking(string filePath)
    {
        if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath)) return false;

        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length == 0) return false;

            long readLen = Math.Min(131072, fs.Length);
            fs.Seek(-readLen, SeekOrigin.End);

            byte[] buf = new byte[readLen];
            int read = fs.Read(buf, 0, (int)readLen);
            string tail = Encoding.UTF8.GetString(buf, 0, read);

            string[] lines = tail.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0) return false;

            int startIdx = (fs.Length > readLen && lines.Length > 1) ? 1 : 0;

            // 1. Finde den Start des aktuellen Turns (jüngstes USER_INPUT)
            int lastUserIdx = startIdx;
            for (int i = lines.Length - 1; i >= startIdx; i--)
            {
                string line = lines[i];
                if (line.Contains("\"USER_INPUT\"") || line.Contains("\"USER_EXPLICIT\""))
                {
                    lastUserIdx = i;
                    break;
                }
            }

            // 2. Erfasse asynchrone Hintergrund-Tasks und Subagenten im aktuellen Turn
            var activeTasks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var activeSubagents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (int i = lastUserIdx; i < lines.Length; i++)
            {
                string line = lines[i];

                // Background Task gestartet? (z.B. task-177, nur echte RUNNING-Steps und keine schedule-Timer)
                if (line.Contains("task-") && line.Contains("\"status\":\"RUNNING\"") && !line.Contains("Task Description: Timer:") &&
                    (line.Contains("background task with task id") || line.Contains("Tool is running as a background task")))
                {
                    var matches = Regex.Matches(line, @"task-(\d+)", RegexOptions.IgnoreCase);
                    foreach (Match m in matches)
                    {
                        activeTasks.Add("task-" + m.Groups[1].Value);
                    }
                }
                // Background Task abgeschlossen, abgebrochen oder beendet?
                else if (activeTasks.Count > 0 && (
                    (line.Contains("sender=") && line.Contains("task-")) ||
                    line.Contains("finished with result") ||
                    line.Contains("Status: DONE") ||
                    line.Contains("was canceled") ||
                    line.Contains("was cancelled") ||
                    line.Contains("Tool execution was canceled") ||
                    ((line.Contains("Task \"") || line.Contains("Task \\\"")) && (line.Contains("cancelled") || line.Contains("canceled") || line.Contains("killed"))) ||
                    ((line.Contains("Task id \"") || line.Contains("Task id \\\"")) && (line.Contains("finished") || line.Contains("canceled") || line.Contains("cancelled") || line.Contains("killed") || line.Contains("failed")))
                ))
                {
                    var matches = Regex.Matches(line, @"task-(\d+)", RegexOptions.IgnoreCase);
                    foreach (Match m in matches)
                    {
                        activeTasks.Remove("task-" + m.Groups[1].Value);
                    }
                }

                // Subagent gestartet?
                if (line.Contains("Created the following subagents") || line.Contains("\"name\":\"invoke_subagent\""))
                {
                    var matches = Regex.Matches(line, @"(?:conversationId|conversation_id)[`'\""]?\s*[:=]\s*[`'\""]?([a-f0-9\-]{36})", RegexOptions.IgnoreCase);
                    foreach (Match m in matches)
                    {
                        activeSubagents.Add(m.Groups[1].Value);
                    }
                }
                // Subagent geantwortet oder abgeschlossen?
                else if (activeSubagents.Count > 0 && (
                    line.Contains("sender=") ||
                    line.Contains("\"sender\":") ||
                    (line.Contains("manage_subagents") && (line.Contains("\"kill\"") || line.Contains("'kill'")))
                ))
                {
                    var matches = Regex.Matches(line, @"(?:sender|conversationId|conversation_id)[`'\""]?\s*[:=]\s*[`'\""]?([a-f0-9\-]{36})", RegexOptions.IgnoreCase);
                    foreach (Match m in matches)
                    {
                        activeSubagents.Remove(m.Groups[1].Value);
                    }
                }

                if (line.Contains("\"kill_all\"") || line.Contains("'kill_all'"))
                {
                    activeSubagents.Clear();
                }
            }

            // 3. Wenn asynchrone Tasks oder Subagenten aktiv sind: Tab pulsiert im Hintergrund
            if (activeTasks.Count > 0)
            {
                TelemetryLogger.Log($"[CheckIfTranscriptIsWorking] Active tasks still running: {string.Join(", ", activeTasks)}");
                return true;
            }

            if (activeSubagents.Count > 0)
            {
                TelemetryLogger.Log($"[CheckIfTranscriptIsWorking] Active subagents still running: {string.Join(", ", activeSubagents)}");
                return true;
            }

            // 4. Wenn keine asynchronen Tasks/Subagenten aktiv sind: Letzten signifikanten Schritt rückwärts prüfen
            for (int i = lines.Length - 1; i >= Math.Max(startIdx, lastUserIdx); i--)
            {
                string line = lines[i].Trim();
                if (i == lines.Length - 1 && line.StartsWith("{") && !line.EndsWith("}")) return true;
                if (string.IsNullOrWhiteSpace(line) || !line.StartsWith("{")) continue;

                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;

                    string type = root.TryGetProperty("type", out var tProp) && tProp.ValueKind == JsonValueKind.String ? tProp.GetString() ?? "" : "";
                    string source = root.TryGetProperty("source", out var sProp) && sProp.ValueKind == JsonValueKind.String ? sProp.GetString() ?? "" : "";
                    string status = root.TryGetProperty("status", out var stProp) && stProp.ValueKind == JsonValueKind.String ? stProp.GetString() ?? "" : "";

                    // Fehler- und Abbruchschritte sofort als Inaktivität werten (außer Tool-Fehler vom Typ GENERIC, nach denen die KI weiterarbeitet)
                    if (string.Equals(type, "ERROR_MESSAGE", StringComparison.OrdinalIgnoreCase) ||
                        (!string.Equals(type, "GENERIC", StringComparison.OrdinalIgnoreCase) && string.Equals(status, "ERROR", StringComparison.OrdinalIgnoreCase)) ||
                        string.Equals(status, "INTERRUPTED", StringComparison.OrdinalIgnoreCase) ||
                        line.Contains("\"The stream was interrupted") ||
                        line.Contains("\"status\":\"INTERRUPTED\""))
                    {
                        TelemetryLogger.Log($"[CheckIfTranscriptIsWorking] Step {type}/{status} indicates error or interruption. Working state: false.");
                        return false;
                    }

                    // Modell hat geantwortet:
                    if (string.Equals(type, "PLANNER_RESPONSE", StringComparison.OrdinalIgnoreCase))
                    {
                        bool hasTools = false;
                        if (root.TryGetProperty("tool_calls", out var tcProp) &&
                            tcProp.ValueKind == JsonValueKind.Array &&
                            tcProp.GetArrayLength() > 0)
                        {
                            hasTools = true;
                        }

                        if (!hasTools && string.Equals(status, "DONE", StringComparison.OrdinalIgnoreCase))
                        {
                            // Finale Antwort an den Benutzer: Turn abgeschlossen!
                            return false;
                        }

                        if (hasTools)
                        {
                            return true;
                        }
                    }

                    if (string.Equals(type, "USER_INPUT", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(source, "USER_INPUT", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(source, "USER_EXPLICIT", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }

                    if (string.Equals(type, "GENERIC", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
                catch
                {
                    // Incomplete leading slice of buffer, skip to previous line
                }
            }
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[CheckIfTranscriptIsWorking ERROR] {ex.Message}");
        }

        return false;
    }
}
