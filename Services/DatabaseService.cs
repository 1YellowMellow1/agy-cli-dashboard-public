using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace AgyCliDashboard.Services;

public class DatabaseService : IDatabaseService
{
    private static readonly string BrainPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity-cli", "brain");
    private static readonly string ConversationsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity-cli", "conversations");
    private static readonly string DbPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity-cli", "conversation_summaries.db");
    public static readonly string JetboxPbPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity-cli", "jetbox_summaries_proto.pb");
    public static readonly string PresencePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity-cli", "presence");
    public static readonly string PinnedBackupsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity-cli", "pinned_backups");
    public static bool IsProtobufTurboActive { get; private set; }
    public static string LoaderStatusMessage { get; private set; } = "Initialisierung...";
    private static readonly string TranscriptCachePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity-cli", "dashboard_transcript_cache.json");

    public class TranscriptCacheItem
    {
        public long LastWriteTicks { get; set; }
        public string? FallbackTitle { get; set; }
        public int StepCount { get; set; }
        public DateTime? CreatedAtUtc { get; set; }
        public DateTime? FirstUserInputUtc { get; set; }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, TranscriptCacheItem> _transcriptCache = new(StringComparer.OrdinalIgnoreCase);
    private static bool _isCacheLoaded = false;
    private static readonly object _cacheLock = new();

    public static void EnsureTranscriptCacheLoaded()
    {
        if (_isCacheLoaded) return;
        lock (_cacheLock)
        {
            if (_isCacheLoaded) return;
            try
            {
                if (File.Exists(TranscriptCachePath))
                {
                    string json = File.ReadAllText(TranscriptCachePath);
                    var dict = JsonSerializer.Deserialize<Dictionary<string, TranscriptCacheItem>>(json);
                    if (dict != null)
                    {
                        foreach (var kvp in dict)
                        {
                            _transcriptCache[kvp.Key] = kvp.Value;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                TelemetryLogger.Log($"[DatabaseService] EnsureTranscriptCacheLoaded error: {ex.Message}");
            }
            finally
            {
                _isCacheLoaded = true;
            }
        }
    }

    public static void SaveTranscriptCache()
    {
        lock (_cacheLock)
        {
            string tmp = TranscriptCachePath + ".tmp";
            try
            {
                var dict = new Dictionary<string, TranscriptCacheItem>(StringComparer.OrdinalIgnoreCase);
                foreach (var kvp in _transcriptCache)
                {
                    dict[kvp.Key] = new TranscriptCacheItem
                    {
                        LastWriteTicks = kvp.Value.LastWriteTicks,
                        StepCount = kvp.Value.StepCount,
                        FallbackTitle = kvp.Value.FallbackTitle,
                        CreatedAtUtc = kvp.Value.CreatedAtUtc,
                        FirstUserInputUtc = kvp.Value.FirstUserInputUtc
                    };
                }
                string json = JsonSerializer.Serialize(dict);
                File.WriteAllText(tmp, json);
                File.Move(tmp, TranscriptCachePath, true);
            }
            catch (Exception ex)
            {
                TelemetryLogger.Log($"[DatabaseService] SaveTranscriptCache error: {ex.Message}");
            }
            finally
            {
                try
                {
                    if (File.Exists(tmp)) File.Delete(tmp);
                }
                catch { }
            }
        }
    }

    /// <summary>
    /// Sichert angepinnte Chats (.db und transcript.jsonl) in pinned_backups/ und stellt fehlende
    /// Konversationen bei aggressivem CLI-Pruning (nach 10-12 Tagen) automatisch wieder her.
    /// </summary>
    public static void SyncPinnedChatBackups(IEnumerable<string>? pinnedIds)
    {
        if (pinnedIds == null) return;
        var pinnedSet = new HashSet<string>(pinnedIds.Where(id => !string.IsNullOrWhiteSpace(id)), StringComparer.OrdinalIgnoreCase);
        if (pinnedSet.Count == 0) return;

        try
        {
            if (!Directory.Exists(PinnedBackupsPath))
            {
                Directory.CreateDirectory(PinnedBackupsPath);
            }

            foreach (var convId in pinnedSet)
            {
                try
                {
                    string backupDir = Path.Combine(PinnedBackupsPath, convId);
                    string originalDb = Path.Combine(ConversationsPath, $"{convId}.db");
                    string origTranscriptDir = Path.Combine(BrainPath, convId, ".system_generated", "logs");
                    string originalTranscript = Path.Combine(origTranscriptDir, "transcript.jsonl");

                    string backupDb = Path.Combine(backupDir, $"{convId}.db");
                    string backupTranscript = Path.Combine(backupDir, "transcript.jsonl");

                    bool origDbExists = File.Exists(originalDb);
                    bool backupDbExists = File.Exists(backupDb);

                    // 1. Restore-Fall: Original .db fehlt (wurde von agy.exe bereinigt), aber Backup existiert!
                    if (!origDbExists && backupDbExists)
                    {
                        try
                        {
                            if (!Directory.Exists(ConversationsPath)) Directory.CreateDirectory(ConversationsPath);
                            File.Copy(backupDb, originalDb, true);
                            File.SetLastWriteTimeUtc(originalDb, DateTime.UtcNow);

                            if (File.Exists(backupTranscript) && !File.Exists(originalTranscript))
                            {
                                if (!Directory.Exists(origTranscriptDir)) Directory.CreateDirectory(origTranscriptDir);
                                File.Copy(backupTranscript, originalTranscript, true);
                                File.SetLastWriteTimeUtc(originalTranscript, DateTime.UtcNow);
                            }

                            // Sicherstellen, dass die Konversation auch wieder in conversation_summaries.db registriert ist
                            try
                            {
                                string wsPath = Environment.CurrentDirectory;
                                var dbSvc = new DatabaseService();
                                dbSvc.EnsureChatSummary(convId, wsPath, 0, -1);
                            }
                            catch { }

                            TelemetryLogger.Log($"[DatabaseService] Restored pruned pinned chat from backup: {convId}");
                        }
                        catch (Exception rx)
                        {
                            TelemetryLogger.Log($"[DatabaseService] Error restoring pinned chat {convId}: {rx.Message}");
                        }
                        continue;
                    }

                    // 2. Backup-Fall: Original existiert -> sichern, falls Backup fehlt oder älter ist
                    if (origDbExists)
                    {
                        if (!Directory.Exists(backupDir)) Directory.CreateDirectory(backupDir);

                        var origDbFi = new FileInfo(originalDb);
                        if (!backupDbExists || File.GetLastWriteTimeUtc(backupDb) < origDbFi.LastWriteTimeUtc)
                        {
                            using (var src = new FileStream(originalDb, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                            using (var dst = new FileStream(backupDb, FileMode.Create, FileAccess.Write, FileShare.None))
                            {
                                src.CopyTo(dst);
                            }
                            File.SetLastWriteTimeUtc(backupDb, origDbFi.LastWriteTimeUtc);
                        }

                        if (File.Exists(originalTranscript))
                        {
                            var origTrFi = new FileInfo(originalTranscript);
                            if (!File.Exists(backupTranscript) || File.GetLastWriteTimeUtc(backupTranscript) < origTrFi.LastWriteTimeUtc)
                            {
                                using (var src = new FileStream(originalTranscript, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                                using (var dst = new FileStream(backupTranscript, FileMode.Create, FileAccess.Write, FileShare.None))
                                {
                                    src.CopyTo(dst);
                                }
                                File.SetLastWriteTimeUtc(backupTranscript, origTrFi.LastWriteTimeUtc);
                            }
                        }
                    }
                }
                catch (Exception cx)
                {
                    TelemetryLogger.Log($"[DatabaseService] Error syncing backup for chat {convId}: {cx.Message}");
                }
            }

            // 3. Bereinigung: Veraltete Backups entfernen, die nicht mehr angepinnt sind
            try
            {
                var existingDirs = Directory.GetDirectories(PinnedBackupsPath);
                foreach (var dir in existingDirs)
                {
                    string dirName = Path.GetFileName(dir);
                    if (!pinnedSet.Contains(dirName))
                    {
                        try
                        {
                            Directory.Delete(dir, true);
                        }
                        catch { }
                    }
                }
            }
            catch { }
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[DatabaseService] SyncPinnedChatBackups error: {ex.Message}");
        }
    }

    private static readonly Regex WorkspaceUriRegex = new(@"[A-Za-z]:\\[^""\n\r<\]]+|[A-Za-z]:\/[^""\n\r<\]]+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex WorkspaceCleanRegex = new(@"(\.\\n|\\n- |\\n1\. | an:\\n|`.*$|' and .*$| im Detail\..*$|^s:\\n.*$|^e:\\n.*$).*", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    public static readonly Regex SubagentConvIdRegex = new(
        @"(?:\\""|"")conversationId(?:\\""|"")\s*:\s*(?:\\""|"")([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})(?:\\""|"")",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    public static readonly Regex SubagentTimerRegex = new(
        @"(?:\\""|"")TimerCondition(?:\\""|"")\s*:\s*(?:\\""|"")([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})(?:\\""|"")",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    public static readonly Regex SubagentManageRegex = new(
        @"(?:\\""|"")ConversationIds(?:\\""|"")\s*:\s*\[\s*(?:\\""|"")([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public async Task<List<AgyChatSession>> LoadChatsAsync()
    {
        return await Task.Run(() =>
        {
            var chats = new List<AgyChatSession>();
            var dbSummaries = new Dictionary<string, (string Title, string Workspace, string ParentId, DateTime LastModified, int StepCount)>(StringComparer.OrdinalIgnoreCase);
            var subagentIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var knownTopLevelIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1. Primär: High-Speed Protobuf-Lader (jetbox_summaries_proto.pb)
            int pbLoadedCount = 0;
            if (File.Exists(JetboxPbPath))
            {
                try
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    var pbSummaries = JetboxProtoReader.ReadSummaries(JetboxPbPath);
                    sw.Stop();
                    if (pbSummaries != null && pbSummaries.Count > 0)
                    {
                        foreach (var item in pbSummaries)
                        {
                            string title = item.Title;
                            string workspace = item.WorkspacePath;
                            if (!string.IsNullOrEmpty(workspace))
                            {
                                workspace = NormalizePath(workspace);
                            }
                            dbSummaries[item.ConversationId] = (title, workspace, item.ParentId ?? string.Empty, item.LastModified, item.StepCount);

                            if (item.IsSubagent && !string.IsNullOrEmpty(item.ConversationId))
                            {
                                subagentIds.Add(item.ConversationId);
                            }
                            else if (!string.IsNullOrEmpty(item.ConversationId) && !item.IsSubagent)
                            {
                                knownTopLevelIds.Add(item.ConversationId);
                            }

                            if (item.SubagentIds != null && item.SubagentIds.Count > 0)
                            {
                                foreach (var sId in item.SubagentIds)
                                {
                                    if (!string.IsNullOrEmpty(sId))
                                        subagentIds.Add(sId);
                                }
                            }
                        }
                        pbLoadedCount = dbSummaries.Count;
                        IsProtobufTurboActive = true;
                        LoaderStatusMessage = $"⚡ Turbo-Lader ({pbLoadedCount} Chats in {sw.ElapsedMilliseconds} ms geladen)";
                        TelemetryLogger.Log($"[DatabaseService] {LoaderStatusMessage}");
                    }
                }
                catch (Exception ex)
                {
                    IsProtobufTurboActive = false;
                    LoaderStatusMessage = $"🐢 Fallback: Protobuf-Fehler ({ex.Message})";
                    TelemetryLogger.Log($"[DatabaseService] Protobuf loader fallback to SQLite: {ex.Message}");
                }
            }

            // 2. Ergänzung & Fallback: SQLite-Datenbank (für ältere Chats >30 Tage oder wenn Protobuf fehlt)
            if (File.Exists(DbPath))
            {
                try
                {
                    using var conn = new SqliteConnection($"Data Source={DbPath};Mode=ReadOnly;Default Timeout=5;");
                    conn.Open();
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "SELECT conversation_id, title, workspace_uris, parent_conversation_id, last_modified_time, preview, step_count FROM conversation_summaries";
                    using var reader = cmd.ExecuteReader();
                    int sqliteAdded = 0;
                    while (reader.Read())
                    {
                        string id = reader.IsDBNull(0) ? "" : reader.GetString(0);
                        if (string.IsNullOrEmpty(id)) continue;

                        string parentId = reader.IsDBNull(3) ? "" : reader.GetString(3);
                        if (!string.IsNullOrWhiteSpace(parentId))
                        {
                            subagentIds.Add(id);
                        }
                        else
                        {
                            knownTopLevelIds.Add(id);
                        }

                        // Nur ergänzen, wenn nicht bereits via Protobuf geladen
                        if (dbSummaries.ContainsKey(id)) continue;

                        string title = reader.IsDBNull(1) ? "" : reader.GetString(1);
                        string preview = reader.IsDBNull(5) ? "" : reader.GetString(5);
                        int dbStepCount = reader.IsDBNull(6) ? 0 : reader.GetInt32(6);

                        if (IsValidAgyTitle(preview, dbStepCount) && (string.IsNullOrWhiteSpace(title) || title.Equals("Neuer Chat", StringComparison.OrdinalIgnoreCase) || title.Equals("Untitled", StringComparison.OrdinalIgnoreCase)))
                        {
                            title = preview;
                        }
                        string uris = reader.IsDBNull(2) ? "" : reader.GetString(2);
                        DateTime modTime = DateTime.MinValue;
                        if (!reader.IsDBNull(4) && DateTime.TryParse(reader.GetString(4), out DateTime parsed))
                        {
                            modTime = parsed;
                        }

                        string workspace = string.Empty;
                        if (!string.IsNullOrEmpty(uris))
                        {
                            try
                            {
                                using var uriDoc = JsonDocument.Parse(uris);
                                if (uriDoc.RootElement.ValueKind == JsonValueKind.Array && uriDoc.RootElement.GetArrayLength() > 0)
                                {
                                    string rawFirst = uriDoc.RootElement[0].GetString() ?? "";
                                    if (!string.IsNullOrEmpty(rawFirst))
                                    {
                                        workspace = NormalizeWorkspaceUri(rawFirst);
                                    }
                                }
                            }
                            catch
                            {
                                try
                                {
                                    string unescaped = Uri.UnescapeDataString(uris);
                                    var match = WorkspaceUriRegex.Match(unescaped);
                                    if (match.Success)
                                    {
                                        workspace = NormalizeWorkspaceUri(match.Value);
                                    }
                                }
                                catch
                                {
                                    var match = WorkspaceUriRegex.Match(uris);
                                    if (match.Success)
                                    {
                                        workspace = NormalizeWorkspaceUri(match.Value);
                                    }
                                }
                            }
                        }

                        if (!string.IsNullOrEmpty(workspace))
                        {
                            workspace = WorkspaceCleanRegex.Replace(workspace, "");
                            int newlineIndex = workspace.IndexOfAny(new[] { '\n', '\r' });
                            if (newlineIndex >= 0)
                            {
                                workspace = workspace.Substring(0, newlineIndex);
                            }
                            workspace = NormalizePath(workspace.TrimEnd('.', ',', ';', ':', ' '));
                        }

                        dbSummaries[id] = (title, workspace, parentId, modTime, dbStepCount);
                        sqliteAdded++;
                    }

                    if (pbLoadedCount == 0)
                    {
                        IsProtobufTurboActive = false;
                        LoaderStatusMessage = $"🐢 SQLite-Modus ({dbSummaries.Count} Chats geladen)";
                        TelemetryLogger.Log($"[DatabaseService] {LoaderStatusMessage}");
                    }
                    else if (sqliteAdded > 0)
                    {
                        TelemetryLogger.Log($"[DatabaseService] Hybrid-Loader: {sqliteAdded} ältere Archiv-Chats aus SQLite ergänzt (Total: {dbSummaries.Count}).");
                    }
                }
                catch (Exception ex)
                {
                    TelemetryLogger.Log($"DatabaseService.LoadChatsAsync DB error: {ex.Message}");
                }
            }

            if (knownTopLevelIds.Count > 0)
            {
                subagentIds.ExceptWith(knownTopLevelIds);
            }

            if (Directory.Exists(BrainPath))
            {
                EnsureTranscriptCacheLoaded();
                bool transcriptCacheDirty = false;
                var directories = Directory.GetDirectories(BrainPath);
                CheckBrainTripwire(directories);

                foreach (var dir in directories)
                {
                    string dirName = Path.GetFileName(dir);
                    if (dirName.Equals("scratch", StringComparison.OrdinalIgnoreCase) ||
                        dirName.StartsWith("sync-knowledge-", StringComparison.OrdinalIgnoreCase) ||
                        dirName.StartsWith("proofabc-", StringComparison.OrdinalIgnoreCase) ||
                        dirName.StartsWith("test_", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    bool hasParentInDb = dbSummaries.TryGetValue(dirName, out var summary) &&
                                         !string.IsNullOrWhiteSpace(summary.ParentId);

                    if (hasParentInDb || subagentIds.Contains(dirName))
                    {
                        continue;
                    }

                    string transcriptFile = Path.Combine(dir, ".system_generated", "logs", "transcript.jsonl");
                    if (File.Exists(transcriptFile))
                    {
                        _transcriptCache.TryGetValue(dirName, out var cachedMeta);

                        DateTime dirCreation = cachedMeta?.CreatedAtUtc != null && cachedMeta.CreatedAtUtc != DateTime.MinValue
                            ? cachedMeta.CreatedAtUtc.Value.ToLocalTime()
                            : Directory.GetCreationTime(dir);

                        DateTime fileWrite = cachedMeta != null && cachedMeta.LastWriteTicks > 0
                            ? new DateTime(cachedMeta.LastWriteTicks, DateTimeKind.Utc).ToLocalTime()
                            : File.GetLastWriteTime(transcriptFile);

                        bool isRecent = (DateTime.Now - dirCreation).TotalMinutes < 30 || (DateTime.Now - fileWrite).TotalMinutes < 30;

                        if (summary == default && !isRecent)
                        {
                            continue;
                        }

                        int stepCount = summary.StepCount;
                        if (stepCount <= 0 && cachedMeta != null && cachedMeta.StepCount > 0)
                        {
                            stepCount = cachedMeta.StepCount;
                        }
                        else if (stepCount <= 0)
                        {
                            try
                            {
                                using (var countStream = new FileStream(transcriptFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                                using (var countReader = new StreamReader(countStream))
                                {
                                    while (countReader.ReadLine() != null) stepCount++;
                                }
                                if (stepCount > 0)
                                {
                                    cachedMeta ??= _transcriptCache.GetOrAdd(dirName, _ => new TranscriptCacheItem());
                                    cachedMeta.StepCount = stepCount;
                                    if (cachedMeta.LastWriteTicks <= 0)
                                    {
                                        cachedMeta.LastWriteTicks = fileWrite.ToUniversalTime().Ticks;
                                    }
                                    transcriptCacheDirty = true;
                                }
                            }
                            catch { }
                        }

                        try
                        {
                            DateTime dbLastMod = summary.LastModified;
                            DateTime lastModified = dbLastMod != DateTime.MinValue
                                ? (dbLastMod > fileWrite ? dbLastMod : fileWrite)
                                : (fileWrite != DateTime.MinValue ? fileWrite : Directory.GetLastWriteTime(dir));

                            DateTime createdAt = dirCreation != DateTime.MinValue ? dirCreation : lastModified;
                            string title = summary.Title;
                            string workspace = summary.Workspace;

                            if (string.IsNullOrWhiteSpace(title) || title.Equals("Neuer Chat", StringComparison.OrdinalIgnoreCase) || title.Equals("Untitled", StringComparison.OrdinalIgnoreCase))
                            {
                                if (cachedMeta != null && !string.IsNullOrWhiteSpace(cachedMeta.FallbackTitle))
                                {
                                    title = cachedMeta.FallbackTitle;
                                }
                                else
                                {
                                    string? fallback = ExtractFallbackTitleFromTranscript(transcriptFile, saveImmediately: false);
                                    if (!string.IsNullOrWhiteSpace(fallback))
                                    {
                                        title = fallback;
                                        if (cachedMeta != null) cachedMeta.FallbackTitle = fallback;
                                        transcriptCacheDirty = true;
                                    }
                                    else if (string.IsNullOrWhiteSpace(title))
                                    {
                                        title = "Neuer Chat";
                                    }
                                }
                            }

                            if (!string.IsNullOrEmpty(title) && (title.Contains("[AUTONOMER GOOGLE-CHAT-MODUS") || title.Contains("[EXECUTIVE CO-PILOT MODUS") || title.Contains("AKTIVES TICKET [") || title.StartsWith("💬 Google Chat") || title.StartsWith("💬 Chat:")))
                            {
                                DateTime dt = createdAt != DateTime.MinValue ? createdAt.ToLocalTime() : lastModified.ToLocalTime();
                                title = $"Google Chat ({dt:dd.MM.yyyy, HH:mm})";
                            }

                            chats.Add(new AgyChatSession
                            {
                                Id = dirName,
                                Title = title,
                                CreatedAt = createdAt,
                                LastModified = lastModified,
                                Workspace = workspace,
                                StepCount = stepCount
                            });
                        }
                        catch { }
                    }
                }

                if (transcriptCacheDirty)
                {
                    SaveTranscriptCache();
                }
            }

            return chats;
        });
    }

    private static readonly string TripwireLogPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity-cli", "dashboard_tripwire.log");
    private static readonly string BrainSnapshotPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity-cli", "dashboard_brain_snapshot.json");
    private static readonly object _snapshotLock = new();
    private static HashSet<string>? _brainSnapshot;

    private static HashSet<string> LoadBrainSnapshotLocked()
    {
        if (_brainSnapshot != null) return _brainSnapshot;
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (File.Exists(BrainSnapshotPath))
            {
                var ids = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(BrainSnapshotPath));
                if (ids != null) foreach (var id in ids) set.Add(id);
            }
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[Tripwire] Snapshot load error: {ex.Message}");
        }
        _brainSnapshot = set;
        return set;
    }

    private static void SaveBrainSnapshotLocked()
    {
        try
        {
            if (_brainSnapshot == null) return;
            string tmp = BrainSnapshotPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_brainSnapshot.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList()));
            File.Move(tmp, BrainSnapshotPath, true);
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[Tripwire] Snapshot save error: {ex.Message}");
        }
    }

    /// <summary>Entfernt vom Dashboard bewusst gelöschte Chats aus dem Snapshot, damit sie nicht als "verschwunden" gemeldet werden.</summary>
    private static void ForgetInBrainSnapshot(IEnumerable<string> ids)
    {
        try
        {
            lock (_snapshotLock)
            {
                var snap = LoadBrainSnapshotLocked();
                bool changed = false;
                foreach (var id in ids) if (snap.Remove(id)) changed = true;
                if (changed) SaveBrainSnapshotLocked();
            }
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[Tripwire] Forget error: {ex.Message}");
        }
    }

    /// <summary>Vergleicht die aktuellen Brain-Ordner mit dem letzten Snapshot. Ordner, die ohne Dashboard-Löschung
    /// verschwunden sind, werden in dashboard_tripwire.log protokolliert (Erkennung externer Löschvorgänge).</summary>
    private static void CheckBrainTripwire(string[] brainDirectories)
    {
        try
        {
            var current = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var dir in brainDirectories)
            {
                string name = Path.GetFileName(dir);
                if (Guid.TryParse(name, out _)) current.Add(name);
            }

            lock (_snapshotLock)
            {
                bool firstRun = !File.Exists(BrainSnapshotPath) && _brainSnapshot == null;
                var snap = LoadBrainSnapshotLocked();
                var vanished = snap.Where(id => !current.Contains(id)).ToList();
                if (vanished.Count > 0 && !firstRun)
                {
                    string msg = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} TRIPWIRE: {vanished.Count} brain folder(s) vanished without dashboard deletion (remaining: {current.Count}). IDs: {string.Join(", ", vanished.Take(100))}";
                    TelemetryLogger.Log("[Tripwire] " + msg);
                    try { File.AppendAllText(TripwireLogPath, msg + Environment.NewLine); } catch { }
                }

                if (!snap.SetEquals(current))
                {
                    snap.Clear();
                    foreach (var id in current) snap.Add(id);
                    SaveBrainSnapshotLocked();
                }
            }
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[Tripwire] Check error: {ex.Message}");
        }
    }

    public async Task<List<string>> DeleteChatSessionAsync(string conversationId)
    {
        return await Task.Run(() =>
        {
            if (IsPresenceLocked(conversationId))
            {
                TelemetryLogger.Log($"[DatabaseService] Deletion of '{conversationId}' aborted: Chat is currently locked and active in a CLI process.");
                return new List<string>();
            }

            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var failed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var (topologyOk, topLevelIds, parentMap) = LoadSummaryTopology();
            if (!topologyOk)
            {
                TelemetryLogger.Log($"[DatabaseService] Deletion of '{conversationId}' aborted: summary DB topology unreadable (fail-closed).");
                return new List<string>();
            }
            DeleteChatRecursiveInternal(conversationId, visited, failed, topLevelIds, parentMap);

            // Nur wirklich gelöschte Chats melden (bei DB-Fehler bleibt der Chat unverändert bestehen).
            var deleted = visited.Where(id => !failed.Contains(id)).ToList();
            TelemetryLogger.Log($"[DatabaseService] Deletion finished for '{conversationId}': {deleted.Count} deleted, {failed.Count} failed. IDs: {string.Join(", ", deleted)}");

            bool dirty = false;
            foreach (var id in deleted)
            {
                if (_transcriptCache.TryRemove(id, out _)) dirty = true;
            }
            if (dirty) SaveTranscriptCache();
            ForgetInBrainSnapshot(deleted);
            return deleted;
        });
    }

    /// <summary>Liest einmalig alle Top-Level-IDs und die Eltern-Zuordnung (id → parent) aus der Summary-DB und Protobuf-Zusammenfassung.
    /// Ok=false, wenn die DB existiert, aber nicht gelesen werden konnte (dann darf nicht gelöscht werden).</summary>
    private static (bool Ok, HashSet<string> TopLevel, Dictionary<string, string> ParentMap) LoadSummaryTopology()
    {
        var topLevel = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var parentMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(DbPath))
        {
            try
            {
                using var conn = new SqliteConnection($"Data Source={DbPath};Mode=ReadOnly;Default Timeout=5;");
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT conversation_id, parent_conversation_id FROM conversation_summaries";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    if (reader.IsDBNull(0)) continue;
                    string id = reader.GetString(0);
                    string parent = reader.IsDBNull(1) ? "" : reader.GetString(1);
                    if (string.IsNullOrWhiteSpace(id)) continue;
                    parentMap[id] = parent ?? "";
                    if (string.IsNullOrWhiteSpace(parent)) topLevel.Add(id);
                }
            }
            catch (Exception ex)
            {
                TelemetryLogger.Log($"[DatabaseService] LoadSummaryTopology error: {ex.Message}");
                return (false, topLevel, parentMap);
            }
        }

        if (File.Exists(JetboxPbPath))
        {
            try
            {
                var pbSummaries = JetboxProtoReader.ReadSummaries(JetboxPbPath);
                if (pbSummaries != null)
                {
                    foreach (var itm in pbSummaries)
                    {
                        if (string.IsNullOrWhiteSpace(itm.ConversationId)) continue;
                        if (itm.IsSubagent && !string.IsNullOrWhiteSpace(itm.ParentId))
                        {
                            if (!parentMap.TryGetValue(itm.ConversationId, out var existingParent) || string.IsNullOrWhiteSpace(existingParent))
                            {
                                parentMap[itm.ConversationId] = itm.ParentId;
                                topLevel.Remove(itm.ConversationId);
                            }
                        }
                        else if (!itm.IsSubagent && string.IsNullOrWhiteSpace(itm.ParentId))
                        {
                            if (!parentMap.ContainsKey(itm.ConversationId))
                            {
                                parentMap[itm.ConversationId] = string.Empty;
                                topLevel.Add(itm.ConversationId);
                            }
                        }
                    }
                }
            }
            catch { }
        }

        return (true, topLevel, parentMap);
    }

    private void DeleteChatRecursiveInternal(string convId, HashSet<string> visited, HashSet<string> failed,
        HashSet<string> topLevelIds, Dictionary<string, string> parentMap)
    {
        if (string.IsNullOrWhiteSpace(convId) || visited.Contains(convId))
            return;
        visited.Add(convId);

        TelemetryLogger.Log($"[DatabaseService] Starting deep deletion for conversation ID: '{convId}'");

        var subagentIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kvp in parentMap)
        {
            if (string.Equals(kvp.Value, convId, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kvp.Key))
            {
                subagentIds.Add(kvp.Key);
            }
        }

        foreach (var childId in subagentIds)
        {
            // Fail-closed: Nur Kinder kaskadieren, deren Elternschaft in der DB belegt ist.
            // Top-Level-Chats, Kinder fremder Eltern und unbekannte IDs sind tabu.
            if (topLevelIds.Contains(childId))
            {
                TelemetryLogger.Log($"[DatabaseService] Cascade skipped top-level chat '{childId}' (referenced by '{convId}').");
                continue;
            }
            if (!parentMap.TryGetValue(childId, out var childParent) || string.IsNullOrWhiteSpace(childParent))
            {
                TelemetryLogger.Log($"[DatabaseService] Cascade skipped '{childId}': no DB parent relation proven (referenced by '{convId}').");
                continue;
            }
            if (!string.Equals(childParent, convId, StringComparison.OrdinalIgnoreCase) && !visited.Contains(childParent))
            {
                TelemetryLogger.Log($"[DatabaseService] Cascade skipped '{childId}': belongs to foreign parent '{childParent}'.");
                continue;
            }
            DeleteChatRecursiveInternal(childId, visited, failed, topLevelIds, parentMap);
        }

        // 1. DB-Zeile ZUERST löschen. Schlägt das fehl, bleibt der Chat komplett unangetastet
        // (kein Geister-Eintrag mit bereits gelöschtem Ordner).
        if (!TryDeleteSummaryRow(convId))
        {
            failed.Add(convId);
            TelemetryLogger.Log($"[DatabaseService] Deletion of '{convId}' aborted: DB row could not be removed, folders left untouched.");
            return;
        }

        // 2. Erst danach Ordner und Konversations-DB entfernen (Snapshot vorher aktualisieren, kein Tripwire-Fehlalarm).
        ForgetInBrainSnapshot(new[] { convId });
        string brainFolder = Path.Combine(BrainPath, convId);
        if (Directory.Exists(brainFolder))
        {
            try
            {
                Directory.Delete(brainFolder, true);
                TelemetryLogger.Log($"[DatabaseService] Deleted brain folder: {brainFolder}");
            }
            catch (Exception ex)
            {
                TelemetryLogger.Log($"[DatabaseService] Error deleting brain folder '{brainFolder}': {ex.Message}");
            }
        }

        string convFolder = Path.Combine(ConversationsPath, convId);
        if (Directory.Exists(convFolder))
        {
            try
            {
                Directory.Delete(convFolder, true);
                TelemetryLogger.Log($"[DatabaseService] Deleted conversation folder: {convFolder}");
            }
            catch (Exception ex)
            {
                TelemetryLogger.Log($"[DatabaseService] Error deleting conversation folder '{convFolder}': {ex.Message}");
            }
        }

        string convDbFile = Path.Combine(ConversationsPath, $"{convId}.db");
        if (File.Exists(convDbFile))
        {
            try
            {
                File.Delete(convDbFile);
                TelemetryLogger.Log($"[DatabaseService] Deleted conversation DB file: {convDbFile}");
            }
            catch (Exception ex)
            {
                TelemetryLogger.Log($"[DatabaseService] Error deleting conversation DB file '{convDbFile}': {ex.Message}");
            }
        }

        string lockFilePath = Path.Combine(PresencePath, $"{convId}.lock");
        if (File.Exists(lockFilePath))
        {
            try
            {
                File.Delete(lockFilePath);
                TelemetryLogger.Log($"[DatabaseService] Deleted presence lock file: {lockFilePath}");
            }
            catch (Exception ex)
            {
                TelemetryLogger.Log($"[DatabaseService] Error deleting presence lock file '{lockFilePath}': {ex.Message}");
            }
        }
    }

    /// <summary>Löscht nur die eigene Zeile des Chats (Kinder löschen ihre Zeile in ihrer eigenen Rekursion).
    /// Liefert true, wenn keine DB existiert oder die Zeile entfernt wurde.</summary>
    private static bool TryDeleteSummaryRow(string convId)
    {
        if (!File.Exists(DbPath)) return true;

        int maxRetries = 3;
        for (int attempt = 1; attempt <= maxRetries; attempt++)
        {
            try
            {
                using var conn = new SqliteConnection($"Data Source={DbPath};Default Timeout=10;");
                conn.Open();
                using (var pragmaCmd = conn.CreateCommand())
                {
                    pragmaCmd.CommandText = "PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL; PRAGMA busy_timeout = 5000;";
                    pragmaCmd.ExecuteNonQuery();
                }
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "DELETE FROM conversation_summaries WHERE conversation_id = @convId";
                cmd.Parameters.AddWithValue("@convId", convId);
                int rows = cmd.ExecuteNonQuery();
                TelemetryLogger.Log($"[DatabaseService] Removed {rows} row(s) for '{convId}' from DB.");
                return true;
            }
            catch (Exception ex)
            {
                TelemetryLogger.Log($"[DatabaseService] Error deleting DB entry for '{convId}' (attempt {attempt}/{maxRetries}): {ex.Message}");
                if (attempt < maxRetries) Thread.Sleep(250);
            }
        }
        return false;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _parentConversationIdCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object _subagentCacheLock = new();
    private static HashSet<string>? _cachedSubagentIds;
    private static long _subagentCachePbLen = -1;
    private static long _subagentCachePbTicks = -1;
    private static long _subagentCacheDbLen = -1;
    private static long _subagentCacheDbTicks = -1;

    public static async Task<HashSet<string>> CollectSubagentIdsAsync(string? brainPath = null)
    {
        long pbLen = 0, pbTicks = 0, dbLen = 0, dbTicks = 0;
        try
        {
            var pbFi = new FileInfo(JetboxPbPath);
            if (pbFi.Exists) { pbLen = pbFi.Length; pbTicks = pbFi.LastWriteTimeUtc.Ticks; }
            var dbFi = new FileInfo(DbPath);
            if (dbFi.Exists) { dbLen = dbFi.Length; dbTicks = dbFi.LastWriteTimeUtc.Ticks; }
        }
        catch { }

        lock (_subagentCacheLock)
        {
            if (_cachedSubagentIds != null &&
                pbLen == _subagentCachePbLen && pbTicks == _subagentCachePbTicks &&
                dbLen == _subagentCacheDbLen && dbTicks == _subagentCacheDbTicks)
            {
                return new HashSet<string>(_cachedSubagentIds, StringComparer.OrdinalIgnoreCase);
            }
        }

        var subagentIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var knownTopLevelIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Primär: Subagents direkt aus jetbox_summaries_proto.pb laden (<5 ms)
        if (pbLen > 0)
        {
            try
            {
                var pbSummaries = JetboxProtoReader.ReadSummaries(JetboxPbPath);
                if (pbSummaries != null && pbSummaries.Count > 0)
                {
                    foreach (var item in pbSummaries)
                    {
                        if (item.IsSubagent && !string.IsNullOrEmpty(item.ConversationId))
                        {
                            subagentIds.Add(item.ConversationId);
                            if (!string.IsNullOrEmpty(item.ParentId))
                            {
                                _parentConversationIdCache[item.ConversationId] = item.ParentId;
                            }
                        }
                        else if (!string.IsNullOrEmpty(item.ConversationId) && !item.IsSubagent)
                        {
                            knownTopLevelIds.Add(item.ConversationId);
                            _parentConversationIdCache.TryAdd(item.ConversationId, string.Empty);
                        }

                        if (item.SubagentIds != null && item.SubagentIds.Count > 0)
                        {
                            foreach (var sId in item.SubagentIds)
                            {
                                if (!string.IsNullOrEmpty(sId))
                                {
                                    subagentIds.Add(sId);
                                    if (!string.IsNullOrEmpty(item.ConversationId))
                                    {
                                        _parentConversationIdCache[sId] = item.ConversationId;
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                TelemetryLogger.Log($"[DatabaseService] CollectSubagentIdsAsync Protobuf error: {ex.Message}");
            }
        }

        // 2. Ergänzung & Fallback: SQLite conversation_summaries.db (<2 ms)
        if (dbLen > 0)
        {
            try
            {
                using var conn = new SqliteConnection($"Data Source={DbPath};Mode=ReadOnly;Default Timeout=3;");
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT conversation_id, parent_conversation_id FROM conversation_summaries";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    if (!reader.IsDBNull(0))
                    {
                        string id = reader.GetString(0);
                        string parent = reader.IsDBNull(1) ? "" : reader.GetString(1);
                        if (!string.IsNullOrWhiteSpace(id))
                        {
                            if (!string.IsNullOrWhiteSpace(parent))
                            {
                                subagentIds.Add(id);
                                _parentConversationIdCache[id] = parent;
                            }
                            else
                            {
                                knownTopLevelIds.Add(id);
                                _parentConversationIdCache[id] = string.Empty;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                TelemetryLogger.Log($"[DatabaseService] CollectSubagentIdsAsync SQLite error: {ex.Message}");
            }
        }

        if (knownTopLevelIds.Count > 0)
        {
            subagentIds.ExceptWith(knownTopLevelIds);
        }

        lock (_subagentCacheLock)
        {
            _cachedSubagentIds = new HashSet<string>(subagentIds, StringComparer.OrdinalIgnoreCase);
            _subagentCachePbLen = pbLen;
            _subagentCachePbTicks = pbTicks;
            _subagentCacheDbLen = dbLen;
            _subagentCacheDbTicks = dbTicks;
        }

        return await Task.FromResult(subagentIds);
    }

    private static bool IsValidAgyTitle(string preview, int dbStepCount)
    {
        if (dbStepCount < 2) return false;
        if (string.IsNullOrWhiteSpace(preview)) return false;
        if (preview.Length < 3 || preview.Length > 80) return false;
        if (preview.Contains('{') || preview.Contains('}') || preview.Contains('<') || preview.Contains('>')) return false;
        if (preview.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || preview.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    private static readonly Regex UserRequestRegex = new(@"<USER_REQUEST>([\s\S]*?)<\/USER_REQUEST>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex BracketInstructionsRegex = new(@"\[[\s\S]*?\]", RegexOptions.Compiled);
    private static readonly Regex SlashCommandsRegex = new(@"\/(plan|goal|schedule|grill-me|learn|resume)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex XmlTagsRegex = new(@"<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex WhitespaceCollapseRegex = new(@"\s+", RegexOptions.Compiled);

    public static (string? Title, DateTime? CreatedAtUtc, DateTime? LastInputUtc) ExtractFallbackInfoFromTranscript(string transcriptFilePath, bool saveImmediately = true)
    {
        if (string.IsNullOrEmpty(transcriptFilePath) || !File.Exists(transcriptFilePath)) return (null, null, null);

        EnsureTranscriptCacheLoaded();
        string convId = string.Empty;
        var parts = transcriptFilePath.Replace('/', '\\').Split('\\');
        for (int i = parts.Length - 2; i >= 0; i--)
        {
            if (parts[i].Equals("brain", StringComparison.OrdinalIgnoreCase) && i + 1 < parts.Length)
            {
                convId = parts[i + 1];
                break;
            }
        }

        long writeTicks = 0;
        try { writeTicks = File.GetLastWriteTimeUtc(transcriptFilePath).Ticks; } catch { }

        if (!string.IsNullOrEmpty(convId) && _transcriptCache.TryGetValue(convId, out var cached) && cached.LastWriteTicks == writeTicks && !string.IsNullOrWhiteSpace(cached.FallbackTitle))
        {
            DateTime lastInput = new DateTime(cached.LastWriteTicks, DateTimeKind.Utc);
            return (cached.FallbackTitle, cached.FirstUserInputUtc, lastInput);
        }

        string? foundTitle = null;
        DateTime? foundCreatedAtUtc = null;
        DateTime? firstUserInputUtc = null;
        DateTime? lastInputUtc = null;
        int lineCount = 0;

        try
        {
            using var fs = new FileStream(transcriptFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(fs);
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                if (!string.IsNullOrWhiteSpace(line)) lineCount++;
                if (!line.Contains("\"USER_INPUT\"", StringComparison.Ordinal) && !line.Contains("\"USER_EXPLICIT\"", StringComparison.Ordinal)) continue;

                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    bool isUserStep = (root.TryGetProperty("type", out var typeProp) && typeProp.GetString() == "USER_INPUT") ||
                                      (root.TryGetProperty("source", out var srcProp) && srcProp.GetString() == "USER_EXPLICIT");
                    if (isUserStep)
                    {
                        if (root.TryGetProperty("created_at", out var catProp))
                        {
                            if (DateTimeOffset.TryParse(catProp.GetString(), out var dto))
                            {
                                if (firstUserInputUtc == null)
                                {
                                    firstUserInputUtc = dto.UtcDateTime;
                                }
                                if (foundCreatedAtUtc == null)
                                {
                                    foundCreatedAtUtc = dto.UtcDateTime;
                                }
                                lastInputUtc = dto.UtcDateTime;
                            }
                        }

                        if (string.IsNullOrWhiteSpace(foundTitle) && root.TryGetProperty("content", out var contentProp))
                        {
                            string rawContent = contentProp.GetString() ?? "";
                            string clean;
                            if (rawContent.Contains("[AUTONOMER GOOGLE-CHAT-MODUS") || rawContent.Contains("[EXECUTIVE CO-PILOT MODUS") || rawContent.Contains("AKTIVES TICKET [") || rawContent.Contains("programme\\chat.ps1"))
                            {
                                DateTime dt = (firstUserInputUtc ?? foundCreatedAtUtc)?.ToLocalTime() ?? DateTime.Now;
                                foundTitle = $"Google Chat ({dt:dd.MM.yyyy, HH:mm})";
                                clean = "";
                            }
                            else
                            {
                                clean = CleanUserInputToTitle(rawContent);
                            }
                            if (!string.IsNullOrWhiteSpace(clean))
                            {
                                foundTitle = clean;
                            }
                        }
                    }
                }
                catch { }
            }
        }
        catch { }

        if (foundCreatedAtUtc == null && File.Exists(transcriptFilePath))
        {
            try
            {
                foundCreatedAtUtc = File.GetCreationTimeUtc(transcriptFilePath);
            }
            catch { }
        }

        if (lastInputUtc == null && File.Exists(transcriptFilePath))
        {
            try
            {
                lastInputUtc = File.GetLastWriteTimeUtc(transcriptFilePath);
            }
            catch { }
        }

        if (!string.IsNullOrEmpty(convId) && writeTicks > 0)
        {
            var entry = _transcriptCache.GetOrAdd(convId, _ => new TranscriptCacheItem());
            if (!string.IsNullOrWhiteSpace(foundTitle)) entry.FallbackTitle = foundTitle;
            if (foundCreatedAtUtc != null) entry.CreatedAtUtc = foundCreatedAtUtc;
            entry.FirstUserInputUtc = firstUserInputUtc;
            if (lineCount > 0) entry.StepCount = lineCount;
            entry.LastWriteTicks = writeTicks;
            if (saveImmediately)
            {
                SaveTranscriptCache();
            }
        }

        return (foundTitle, firstUserInputUtc, lastInputUtc);
    }

    public static string? ExtractFallbackTitleFromTranscript(string transcriptFilePath, bool saveImmediately = true)
    {
        return ExtractFallbackInfoFromTranscript(transcriptFilePath, saveImmediately).Title;
    }

    public static string CleanUserInputToTitle(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";

        // 1. Extract content within <USER_REQUEST> if present
        var matchReq = UserRequestRegex.Match(raw);
        string text = matchReq.Success ? matchReq.Groups[1].Value : raw;

        // 2. Remove [bracketed instructions] - falls der Text jedoch vollständig aus Klammern besteht (z. B. Action-Prompts wie [Suchlauf] oder [Dead-Code]), Klammern entpacken statt leeren Titel zu erzeugen
        string textWithoutBrackets = BracketInstructionsRegex.Replace(text, " ");
        string testCollapse = WhitespaceCollapseRegex.Replace(textWithoutBrackets, " ").Trim();
        if (!string.IsNullOrWhiteSpace(testCollapse))
        {
            text = textWithoutBrackets;
        }
        else
        {
            text = text.Replace('[', ' ').Replace(']', ' ');
        }

        // 3. Remove slash commands
        text = SlashCommandsRegex.Replace(text, " ");

        // 4. Remove other XML / HTML tags like <ADDITIONAL_METADATA>...</ADDITIONAL_METADATA>
        text = XmlTagsRegex.Replace(text, " ");

        // 5. Collapse all whitespace/newlines
        text = WhitespaceCollapseRegex.Replace(text, " ").Trim();

        if (string.IsNullOrWhiteSpace(text)) return "";

        // 6. If it starts with 'go ' and has further text, strip leading 'go '
        if (text.StartsWith("go ", StringComparison.OrdinalIgnoreCase))
        {
            text = text.Substring(3).Trim();
        }

        // If it's just 'go', '[go]' or pure control words, return empty string so next input can be checked
        if (text.Equals("go", StringComparison.OrdinalIgnoreCase) || text.Equals("[go]", StringComparison.OrdinalIgnoreCase) || text.Equals("/goal", StringComparison.OrdinalIgnoreCase) || text.Equals("[/plan go]", StringComparison.OrdinalIgnoreCase) || text.Equals("/plan [go]", StringComparison.OrdinalIgnoreCase) || text.Equals("/plan /goal", StringComparison.OrdinalIgnoreCase))
        {
            return "";
        }

        if (text.Length > 45)
        {
            text = text.Substring(0, 42).TrimEnd() + "...";
        }

        return text;
    }

    public static List<string> ReadTailLinesShared(string filePath, int maxBytes = 524288, bool includeFirstHeaderLine = true)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return result;

        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 32768);
            long fileLen = fs.Length;
            if (fileLen == 0) return result;

            string? firstHeaderLine = null;
            bool jumpedToTail = fileLen > maxBytes;

            if (jumpedToTail)
            {
                if (includeFirstHeaderLine)
                {
                    using var headerReader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 4096, leaveOpen: true);
                    firstHeaderLine = headerReader.ReadLine();
                }
                fs.Seek(-maxBytes, SeekOrigin.End);
            }
            else
            {
                fs.Seek(0, SeekOrigin.Begin);
            }

            using var tailReader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 32768, leaveOpen: true);

            if (jumpedToTail)
            {
                // Erste Zeile nach dem Seek(-maxBytes) ist mitten im Byte-Stream angeschnitten -> zwingend verwerfen!
                _ = tailReader.ReadLine();
                if (includeFirstHeaderLine && !string.IsNullOrWhiteSpace(firstHeaderLine))
                {
                    result.Add(firstHeaderLine);
                }
            }

            string? line;
            while ((line = tailReader.ReadLine()) != null)
            {
                if (!string.IsNullOrWhiteSpace(line))
                {
                    result.Add(line);
                }
            }
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[ReadTailLinesShared Error] {ex.Message}");
        }

        return result;
    }

    public static string NormalizeWorkspaceUri(string? rawUri)
    {
        if (string.IsNullOrWhiteSpace(rawUri)) return string.Empty;
        string clean = rawUri.Trim().Trim('\"', '[', ']');
        if (clean.StartsWith("file:///", StringComparison.OrdinalIgnoreCase))
        {
            clean = clean.Substring(8);
        }
        try
        {
            clean = Uri.UnescapeDataString(clean);
        }
        catch { }
        return clean.Replace('/', '\\').TrimEnd('\\');
    }

    public static string NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        try
        {
            string unescaped = Uri.UnescapeDataString(path.Trim());
            if (unescaped.StartsWith("file:///", StringComparison.OrdinalIgnoreCase))
            {
                unescaped = unescaped.Substring(8);
            }
            else if (unescaped.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            {
                unescaped = unescaped.Substring(7);
            }
            string cleaned = unescaped.Replace('/', '\\').TrimEnd('\\');
            if (cleaned.Length == 2 && char.IsLetter(cleaned[0]) && cleaned[1] == ':')
            {
                cleaned += "\\";
            }
            if (cleaned.Length >= 2 && char.IsLetter(cleaned[0]) && cleaned[1] == ':')
            {
                string full = Path.GetFullPath(cleaned);
                return full.Length > 3 ? full.TrimEnd('\\') : full;
            }
            return cleaned;
        }
        catch
        {
            return (path ?? string.Empty).Replace('/', '\\').TrimEnd('\\');
        }
    }

    public sealed class NativeWorkingStateResult
    {
        public bool IsWorking { get; set; }
        public bool Evaluated { get; set; }
        public int CompletedStepIdx { get; set; } = -1;
        public string? Source { get; set; }
        public string? Details { get; set; }
        public Exception? SchemaError { get; set; }
    }

    /// <summary>
    /// Prüft, ob eine physische Presence-Lockdatei für die Konversation existiert.
    /// </summary>
    public static bool HasPresenceLockFile(string conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return false;
        string lockFilePath = Path.Combine(PresencePath, $"{conversationId}.lock");
        return File.Exists(lockFilePath);
    }

    /// <summary>
    /// Prüft in ~1 Mikrosekunde über native Windows-Betriebssystem-Locks, ob für die Konversations-ID
    /// ein aktiver CLI-Prozess (agy.exe) läuft.
    /// Gibt true zurück, wenn die Datei exklusiv von agy.exe gesperrt ist (Session aktiv).
    /// Gibt false zurück, wenn die Datei entsperrt ist (Session geschlossen/beendet) oder nicht existiert.
    /// </summary>
    public static bool IsPresenceLocked(string conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return false;

        string lockFilePath = Path.Combine(PresencePath, $"{conversationId}.lock");
        if (!File.Exists(lockFilePath)) return false;

        try
        {
            // Versuche die Datei exklusiv zu öffnen.
            // Hält agy.exe die Datei gesperrt (store.acquirePresenceLock via FileShare.None),
            // schlägt Open mit einer IOException fehl -> Prozess läuft aktiv!
            using var fs = new FileStream(lockFilePath, FileMode.Open, FileAccess.Read, FileShare.None);
            return false; // Konnte exklusiv geöffnet werden -> agy.exe läuft NICHT mehr!
        }
        catch (IOException)
        {
            // Datei ist vom Betriebssystem gesperrt -> agy.exe hält den Presence-Lock aktiv!
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            // Zugriff verweigert wegen exklusiver Sperre -> ebenfalls aktiv!
            return true;
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[PresenceLock] Error checking lock for {conversationId}: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Löst für eine (Subagent-)Konversation die oberste Eltern-ConversationId (Wurzel-Tab) auf.
    /// Falls keine Eltern-Konversation existiert, wird die übergebene conversationId selbst zurückgegeben.
    /// </summary>
    public static string ResolveRootConversationId(string conversationId)
    {
        if (string.IsNullOrEmpty(conversationId)) return conversationId;
        string current = conversationId;
        for (int depth = 0; depth < 4; depth++)
        {
            string? parent = TryGetParentConversationId(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
            current = parent;
        }
        return current;
    }

    public static string? TryGetParentConversationId(string conversationId)
    {
        if (string.IsNullOrEmpty(conversationId)) return null;
        if (_parentConversationIdCache.TryGetValue(conversationId, out string? cachedParent))
        {
            return string.IsNullOrEmpty(cachedParent) ? null : cachedParent;
        }

        if (File.Exists(DbPath))
        {
            try
            {
                using var conn = new SqliteConnection($"Data Source={DbPath};Mode=ReadOnly;Default Timeout=2;");
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT parent_conversation_id FROM conversation_summaries WHERE conversation_id = @id LIMIT 1;";
                cmd.Parameters.AddWithValue("@id", conversationId);
                using var reader = cmd.ExecuteReader();
                if (reader.Read())
                {
                    string raw = reader.IsDBNull(0) ? string.Empty : (reader.GetString(0) ?? string.Empty);
                    _parentConversationIdCache[conversationId] = raw;
                    return string.IsNullOrWhiteSpace(raw) ? null : raw;
                }
            }
            catch { }
        }

        if (File.Exists(JetboxPbPath))
        {
            try
            {
                var pbSummaries = JetboxProtoReader.ReadSummaries(JetboxPbPath);
                if (pbSummaries != null)
                {
                    foreach (var item in pbSummaries)
                    {
                        if (string.Equals(item.ConversationId, conversationId, StringComparison.OrdinalIgnoreCase))
                        {
                            string pId = item.ParentId ?? string.Empty;
                            _parentConversationIdCache[conversationId] = pId;
                            return string.IsNullOrWhiteSpace(pId) ? null : pId;
                        }
                        if (item.SubagentIds != null && item.SubagentIds.Any(s => string.Equals(s, conversationId, StringComparison.OrdinalIgnoreCase)) && !string.IsNullOrEmpty(item.ConversationId))
                        {
                            _parentConversationIdCache[conversationId] = item.ConversationId;
                            return item.ConversationId;
                        }
                    }
                }
            }
            catch { }
        }

        return null;
    }

    /// <summary>
    /// Prüft, ob ein Transkript eine ephemere Side-Question (/btw) ist und ob diese bereits beantwortet wurde.
    /// Side-Questions beginnen mit '&lt;USER_REQUEST&gt;\nThis is a side question from the user' und erhalten
    /// bei erfolgreicher Beantwortung als zweiten Schritt einen MODEL-Eintrag mit status DONE.
    /// </summary>
    public static (bool IsSideQuestion, bool IsCompleted) CheckSideQuestionTranscript(string transcriptFilePath)
    {
        if (string.IsNullOrEmpty(transcriptFilePath) || !File.Exists(transcriptFilePath))
            return (false, false);

        try
        {
            using var fs = new FileStream(transcriptFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(fs, System.Text.Encoding.UTF8);

            string? line1 = reader.ReadLine();
            if (line1 == null || !line1.Contains("This is a side question from the user"))
            {
                return (false, false);
            }

            string? line2 = reader.ReadLine();
            bool completed = line2 != null && line2.Contains("\"source\":\"MODEL\"") && line2.Contains("\"status\":\"DONE\"");
            return (true, completed);
        }
        catch
        {
            return (false, false);
        }
    }

    private static readonly Regex SubagentSenderRegex = new(@"(?:sender|conversationId|conversation_id)[`'\""]?\s*[:=]\s*[`'\""]?([a-f0-9\-]{36})", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// Prüft, ob ein Transkript von einem autonomen Hintergrund-Subagenten stammt.
    /// Subagenten beginnen mit einem SYSTEM_MESSAGE-Schritt, der die Aufforderung samt 'sender=&lt;parentId&gt;' enthält.
    /// Erkennt Subagenten in Mikrosekunden ab der ersten Zeile auf der Festplatte, noch bevor conversation_summaries.db
    /// oder Protobuf aktualisiert wurden, und cached die Eltern-Kind-Beziehung.
    /// </summary>
    public static (bool IsSubagent, string? ParentId) CheckSubagentTranscript(string transcriptFilePath)
    {
        if (string.IsNullOrEmpty(transcriptFilePath) || !File.Exists(transcriptFilePath))
            return (false, null);

        try
        {
            string convId = string.Empty;
            var parts = transcriptFilePath.Replace('/', '\\').Split('\\');
            for (int i = parts.Length - 2; i >= 0; i--)
            {
                if (parts[i].Equals("brain", StringComparison.OrdinalIgnoreCase) && i + 1 < parts.Length)
                {
                    convId = parts[i + 1];
                    break;
                }
            }

            if (!string.IsNullOrEmpty(convId) && _parentConversationIdCache.TryGetValue(convId, out var cachedParent))
            {
                if (!string.IsNullOrEmpty(cachedParent))
                {
                    return (true, cachedParent);
                }
            }

            using var fs = new FileStream(transcriptFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(fs, System.Text.Encoding.UTF8);

            string? line1 = reader.ReadLine();
            if (line1 == null)
                return (false, null);

            if (line1.Contains("\"type\":\"SYSTEM_MESSAGE\"") || line1.Contains("\"source\":\"SYSTEM\""))
            {
                if (line1.Contains("<SYSTEM_MESSAGE>") || line1.Contains("sender="))
                {
                    string? parentId = null;
                    var match = SubagentSenderRegex.Match(line1);
                    if (match.Success)
                    {
                        parentId = match.Groups[1].Value;
                    }

                    if (!string.IsNullOrEmpty(convId) && !string.IsNullOrEmpty(parentId))
                    {
                        _parentConversationIdCache[convId] = parentId;
                    }

                    return (true, parentId);
                }
            }

            return (false, null);
        }
        catch
        {
            return (false, null);
        }
    }

    /// <summary>
    /// Prüft eine einzelne Session-Datenbank conversations/&lt;id&gt;.db auf aktive Schritte (status 2/8, idx &gt; lastCompletedStepIdx oder laufende Background-Task-Steps mit status 2).
    /// </summary>
    /// <summary>
    /// Ermittelt den aktuell hoechsten idx und den hoechsten User-Input-idx (step_type == 14) in conversations/<convId>.db.
    /// Liefert (-1, -1), falls die DB nicht existiert oder nicht lesbar ist.
    /// </summary>
    public static (int MaxIdx, int MaxUserStepIdx) GetLatestConversationStepIndices(string convId)
    {
        if (string.IsNullOrEmpty(convId)) return (-1, -1);
        string sessionDbPath = Path.Combine(ConversationsPath, $"{convId}.db");
        if (!File.Exists(sessionDbPath)) return (-1, -1);

        try
        {
            using var conn = new SqliteConnection($"Data Source={sessionDbPath};Mode=ReadOnly;Default Timeout=2;");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COALESCE(MAX(idx), -1), COALESCE(MAX(CASE WHEN step_type = 14 THEN idx ELSE -1 END), -1) FROM steps;";
            using var reader = cmd.ExecuteReader();
            if (reader.Read())
            {
                int maxIdx = reader.IsDBNull(0) ? -1 : reader.GetInt32(0);
                int maxUserStep = reader.IsDBNull(1) ? -1 : reader.GetInt32(1);
                return (maxIdx, maxUserStep);
            }
        }
        catch { }
        return (-1, -1);
    }

    private static bool TryEvaluateSingleConversationDb(string convId, out bool isWorking, out string details, out int completedStepIdx, out Exception? schemaError)
    {
        isWorking = false;
        details = string.Empty;
        completedStepIdx = -1;
        schemaError = null;

        string sessionDbPath = Path.Combine(ConversationsPath, $"{convId}.db");
        if (!File.Exists(sessionDbPath)) return false;

        string lockFilePath = Path.Combine(PresencePath, $"{convId}.lock");
        if (File.Exists(lockFilePath) && !IsPresenceLocked(convId))
        {
            details = "lock released";
            return true;
        }

        try
        {
            using var conn = new SqliteConnection($"Data Source={sessionDbPath};Mode=ReadOnly;Default Timeout=2;");
            conn.Open();

            int idx = -1;
            int stepType = 0;
            int status = 0;
            bool hasStep = false;

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT idx, step_type, status FROM steps ORDER BY idx DESC LIMIT 1;";
                using var reader = cmd.ExecuteReader();
                if (reader.Read())
                {
                    hasStep = true;
                    idx = reader.IsDBNull(0) ? 0 : reader.GetInt32(0);
                    stepType = reader.IsDBNull(1) ? 0 : reader.GetInt32(1);
                    status = reader.IsDBNull(2) ? 0 : reader.GetInt32(2);
                }
            }

            if (!hasStep) return false;

            DateTime lastDbWriteUtc = File.GetLastWriteTimeUtc(sessionDbPath);
            string walPath = sessionDbPath + "-wal";
            if (File.Exists(walPath))
            {
                DateTime walWriteUtc = File.GetLastWriteTimeUtc(walPath);
                if (walWriteUtc > lastDbWriteUtc) lastDbWriteUtc = walWriteUtc;
            }

            bool isRecentStepActivity = (DateTime.UtcNow - lastDbWriteUtc).TotalMinutes < 10;
            details = $"step={idx}, type={stepType}, status={status}";

            // 1a. Status 2 = Running (Tool), 8 = Streaming (Model) => bei aktueller Aktivität sofort aktiv
            if ((status == 2 || status == 8) && isRecentStepActivity)
            {
                isWorking = true;
                return true;
            }

            // 1b. Prüfe executor_metadata auf den letzten abgeschlossenen/abgebrochenen Turn-Index (Protobuf Feld 3):
            // Solange idx > lastCompletedStepIdx ist, befindet sich die KI mitten im Turn (z. B. Deep-Think-Pause
            // oder Zwischen-PLANNER_RESPONSE vor Tool-Call), auch wenn step_type == 15 länger als 15s steht!
            int lastCompletedStepIdx = -1;
            try
            {
                using var execCmd = conn.CreateCommand();
                execCmd.CommandText = "SELECT substr(data, 1, 256) FROM executor_metadata ORDER BY idx DESC LIMIT 1;";
                if (execCmd.ExecuteScalar() is byte[] execBytes && execBytes.Length > 0)
                {
                    lastCompletedStepIdx = TryParseExecutorLastStepIdx(execBytes);
                }
            }
            catch
            {
                // Falls executor_metadata nicht existiert, bleibt lastCompletedStepIdx = -1
            }

            // Wenn executor_metadata bereits Einträge hat (lastCompletedStepIdx >= 0), beweist idx > lastCompletedStepIdx
            // eindeutig einen laufenden Turn (da agy.exe bei Turn-Ende sofort lastCompletedStepIdx = idx setzt).
            // Nur im allerersten Turn (lastCompletedStepIdx < 0) begrenzen wir einen fertigen stepType == 15 (status == 3) auf 15s.
            bool isActiveTurnStep = (lastCompletedStepIdx >= 0 || stepType != 15 || status != 3)
                ? isRecentStepActivity
                : (DateTime.UtcNow - lastDbWriteUtc).TotalSeconds < 15;

            if (status != 6 && status != 4 && status != 5 && !(idx == 0 && stepType == 101))
            {
                if (idx > lastCompletedStepIdx && isActiveTurnStep)
                {
                    isWorking = true;
                    details = $"step={idx}, type={stepType}, status={status}, exec_last={lastCompletedStepIdx} (thinking)";
                    return true;
                }
            }

            // 1c. Prüfe, ob ein vorheriger Schritt im aktuellen Turn noch als Hintergrund-Task (status == 2 RUNNING) läuft,
            // während der Haupt-Agent seinen Vordergrund-Turn (stepType == 15, status == 3, idx == lastCompletedStepIdx) beendet hat.
            // Sobald der Hintergrund-Task oder Timer endet oder abgebrochen wird, setzt agy.exe dessen status sofort auf 3, 6 oder 7!
            if (isRecentStepActivity && status == 3)
            {
                using var bgCmd = conn.CreateCommand();
                bgCmd.CommandText = "SELECT idx, step_type, metadata, task_details FROM steps WHERE idx > @minIdx AND status = 2 ORDER BY idx DESC;";
                bgCmd.Parameters.AddWithValue("@minIdx", Math.Max(0, idx - 50));
                using var bgReader = bgCmd.ExecuteReader();
                while (bgReader.Read())
                {
                    int bgIdx = bgReader.IsDBNull(0) ? 0 : bgReader.GetInt32(0);
                    int bgType = bgReader.IsDBNull(1) ? 0 : bgReader.GetInt32(1);

                    // Daemon-Tasks (IsDaemon=true, stehende Cron-Schedules oder Timer) sind langlebige Hintergrundprozesse,
                    // die einen fertigen Vordergrund-Turn nicht als 'aktiv arbeitend' blockieren dürfen.
                    bool isDaemonOrCron = false;
                    if (!bgReader.IsDBNull(2) && bgReader[2] is byte[] metaBytes && metaBytes.Length > 0)
                    {
                        var span = metaBytes.AsSpan();
                        isDaemonOrCron = span.IndexOf("IsDaemon"u8) >= 0 || span.IndexOf("CronExpression"u8) >= 0;
                    }
                    if (!isDaemonOrCron && !bgReader.IsDBNull(3) && bgReader[3] is byte[] taskBytes && taskBytes.Length > 0)
                    {
                        var span = taskBytes.AsSpan();
                        isDaemonOrCron = span.IndexOf("Cron:"u8) >= 0 || span.IndexOf("IsDaemon"u8) >= 0;
                    }

                    if (isDaemonOrCron)
                    {
                        continue;
                    }

                    isWorking = true;
                    details = $"bg_step={bgIdx}, type={bgType}, status=2 (running background task)";
                    return true;
                }
            }

            if (idx == 0 && stepType == 101)
            {
                completedStepIdx = 0;
            }
            else if (idx > 0 && (stepType == 15 || lastCompletedStepIdx >= idx) && status == 3)
            {
                completedStepIdx = Math.Max(idx, lastCompletedStepIdx);
            }
            else if (lastCompletedStepIdx >= 0)
            {
                completedStepIdx = lastCompletedStepIdx;
            }
            else
            {
                completedStepIdx = 0;
            }

            isWorking = false;
            return true;
        }
        catch (SqliteException ex)
        {
            if (ex.SqliteErrorCode == 1 && (ex.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("no such column", StringComparison.OrdinalIgnoreCase)))
            {
                schemaError = ex;
                TelemetryLogger.Log($"[NativeTrigger SchemaWarning] conversations/{convId}.db: {ex.Message}");
            }
            else
            {
                TelemetryLogger.Log($"[NativeTrigger SqliteInfo] conversations/{convId}.db: {ex.Message} (Code: {ex.SqliteErrorCode})");
            }
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[NativeTrigger Error] conversations/{convId}.db: {ex.Message}");
        }

        return false;
    }

    /// <summary>
    /// Prüft das Transkript der Konversation auf frisch gestartete Subagenten im aktuellen Turn,
    /// falls deren parent_conversation_id noch nicht in conversation_summaries.db synchronisiert wurde,
    /// und verifiziert deren Arbeitszustand direkt gegen conversations/&lt;subagentId&gt;.db.
    /// </summary>
    private static bool HasActiveTranscriptTasksOrSubagents(string conversationId, out string details)
    {
        details = string.Empty;
        try
        {
            string transcriptPath = Path.Combine(BrainPath, conversationId, ".system_generated", "logs", "transcript.jsonl");
            if (!File.Exists(transcriptPath)) return false;

            DateTime lastWriteUtc = File.GetLastWriteTimeUtc(transcriptPath);
            if ((DateTime.UtcNow - lastWriteUtc).TotalMinutes >= 10) return false;

            using var fs = new FileStream(transcriptPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length == 0) return false;

            long readLen = Math.Min(65536, fs.Length);
            fs.Seek(-readLen, SeekOrigin.End);

            byte[] buf = new byte[readLen];
            int read = fs.Read(buf, 0, (int)readLen);
            string tail = System.Text.Encoding.UTF8.GetString(buf, 0, read);

            string[] lines = tail.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0) return false;

            int lastUserIdx = 0;
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                string line = lines[i];
                if (line.Contains("\"USER_INPUT\"") || line.Contains("\"USER_EXPLICIT\""))
                {
                    lastUserIdx = i;
                    break;
                }
            }

            var activeSubagents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (int i = lastUserIdx; i < lines.Length; i++)
            {
                string line = lines[i];

                if (line.Contains("\"INTERRUPTED\"") || line.Contains("\"The stream was interrupted") || line.Contains("\"ERROR_MESSAGE\""))
                {
                    activeSubagents.Clear();
                    continue;
                }

                if (line.Contains("Created the following subagents") || line.Contains("\"name\":\"invoke_subagent\""))
                {
                    var matches = Regex.Matches(line, @"(?:conversationId|conversation_id)[`'\""]?\s*[:=]\s*[`'\""]?([a-f0-9\-]{36})", RegexOptions.IgnoreCase);
                    foreach (Match m in matches)
                    {
                        string subId = m.Groups[1].Value;
                        activeSubagents.Add(subId);
                        _parentConversationIdCache[subId] = conversationId;
                    }
                }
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

            foreach (var subId in activeSubagents)
            {
                if (TryEvaluateSingleConversationDb(subId, out bool subWorking, out string subDet, out _, out _))
                {
                    if (subWorking)
                    {
                        details = $"transcript_subagent={subId} ({subDet})";
                        return true;
                    }
                }
                else if ((DateTime.UtcNow - lastWriteUtc).TotalSeconds < 15)
                {
                    details = $"transcript_subagent={subId} (starting)";
                    return true;
                }
            }
        }
        catch { }

        return false;
    }

    /// <summary>
    /// Liest den nativen Arbeitszustand einer Antigravity-Sitzung direkt aus den Google SQLite-Datenbanken aus.
    /// Liefert SchemaError zurück, falls Google das Schema (Spalten/Tabellen) geändert hat, damit das Dashboard sofort warnen kann.
    /// </summary>
    public static NativeWorkingStateResult GetNativeConversationWorkingState(string conversationId)
    {
        if (string.IsNullOrEmpty(conversationId))
            return new NativeWorkingStateResult { Evaluated = false };

        var result = new NativeWorkingStateResult();

        // 0. Zero-CPU Concurrency & Zombie-Check via Windows Presence-Lock:
        // Wenn eine .lock-Datei existiert, aber nicht mehr gesperrt ist,
        // ist der agy.exe-Prozess definitiv beendet. Dies eliminiert verwaiste Zombie-Pulse bei Abstürzen in 0 ms.
        string lockFilePath = Path.Combine(PresencePath, $"{conversationId}.lock");
        if (File.Exists(lockFilePath) && !IsPresenceLocked(conversationId))
        {
            result.Evaluated = true;
            result.IsWorking = false;
            result.Source = "presence_lock";
            result.Details = "Lockfile exists and is unlocked (CLI process terminated)";
            return result;
        }

        // 1. Primär: Session-Transaktions-Datenbank conversations/<id>.db (Tabelle steps)
        if (TryEvaluateSingleConversationDb(conversationId, out bool selfWorking, out string selfDetails, out int selfCompletedStepIdx, out Exception? selfSchemaErr))
        {
            result.Evaluated = true;
            result.CompletedStepIdx = selfCompletedStepIdx;
            result.Source = "conversations.steps";
            result.Details = selfDetails;
            if (selfSchemaErr != null) result.SchemaError = selfSchemaErr;

            if (selfWorking)
            {
                result.IsWorking = true;
                result.CompletedStepIdx = -1;
                return result;
            }
        }
        else if (selfSchemaErr != null)
        {
            result.SchemaError = selfSchemaErr;
        }

        // 2. Sekundär & Ergänzung: conversation_summaries.db
        // Wenn status explizit 'CASCADE_RUN_STATUS_RUNNING' ist (z. B. während des allerersten Turns einer neuen Konversation,
        // wenn executor_metadata noch leer ist und ein Zwischenschritt länger als 15s dauert), arbeitet die Sitzung aktiv.
        // Ein bloßes nachhängendes not_fully_idle=1 bei gleichzeitigem status='CASCADE_RUN_STATUS_IDLE' darf ein
        // abgeschlossenes Turn-Ende aus Schritt 1 (result.Evaluated == true) hingegen niemals überschreiben.
        if (File.Exists(DbPath))
        {
            try
            {
                using var conn = new SqliteConnection($"Data Source={DbPath};Mode=ReadOnly;Default Timeout=2;");
                conn.Open();

                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT not_fully_idle, status FROM conversation_summaries WHERE conversation_id = @id LIMIT 1;";
                    cmd.Parameters.AddWithValue("@id", conversationId);
                    using var reader = cmd.ExecuteReader();
                    if (reader.Read())
                    {
                        int notFullyIdle = reader.IsDBNull(0) ? 0 : reader.GetInt32(0);
                        string status = reader.IsDBNull(1) ? "" : reader.GetString(1);

                        bool isExplicitlyRunning = string.Equals(status, "CASCADE_RUN_STATUS_RUNNING", StringComparison.OrdinalIgnoreCase);
                        bool isSummaryRunning = isExplicitlyRunning ||
                                                (!result.Evaluated && notFullyIdle == 1 && !status.EndsWith("_IDLE", StringComparison.OrdinalIgnoreCase));

                        if (isSummaryRunning)
                        {
                            result.Evaluated = true;
                            result.IsWorking = true;
                            result.CompletedStepIdx = -1;
                            result.Source = "conversation_summaries";
                            result.Details = $"not_fully_idle={notFullyIdle}, status={status}";
                            return result;
                        }
                        else if (!result.Evaluated)
                        {
                            result.Evaluated = true;
                            result.IsWorking = false;
                            result.Source = "conversation_summaries";
                            result.Details = $"not_fully_idle={notFullyIdle}, status={status}";
                        }
                    }
                }

                // 2b. Prüfe alle Kind-Konversationen (Subagenten mit parent_conversation_id = @id):
                // Wenn der Haupt-Agent seinen Vordergrund-Turn beendet hat (um auf Subagenten zu warten),
                // arbeiten die Subagenten in ihren eigenen conversations/<childId>.db weiter!
                var childIds = new List<(string Id, int NotFullyIdle, string Status)>();
                using (var childCmd = conn.CreateCommand())
                {
                    childCmd.CommandText = "SELECT conversation_id, not_fully_idle, status FROM conversation_summaries WHERE parent_conversation_id = @id;";
                    childCmd.Parameters.AddWithValue("@id", conversationId);
                    using var childReader = childCmd.ExecuteReader();
                    while (childReader.Read())
                    {
                        if (!childReader.IsDBNull(0))
                        {
                            string cId = childReader.GetString(0);
                            int cNfi = childReader.IsDBNull(1) ? 0 : childReader.GetInt32(1);
                            string cStat = childReader.IsDBNull(2) ? "" : childReader.GetString(2);
                            if (!string.IsNullOrWhiteSpace(cId))
                            {
                                _parentConversationIdCache[cId] = conversationId;
                                childIds.Add((cId, cNfi, cStat));
                            }
                        }
                    }
                }

                foreach (var child in childIds)
                {
                    // Primär die echte conversations/<childId>.db prüfen, damit kein veraltetes child.NotFullyIdle=1
                    // einen bereits fertigen Subagenten dauerhaft als aktiv meldet!
                    if (TryEvaluateSingleConversationDb(child.Id, out bool childWorking, out string childDetails, out _, out _))
                    {
                        if (childWorking)
                        {
                            result.Evaluated = true;
                            result.IsWorking = true;
                            result.CompletedStepIdx = -1;
                            result.Source = "subagent_steps";
                            result.Details = $"subagent={child.Id} ({childDetails})";
                            return result;
                        }
                    }
                    else if (string.Equals(child.Status, "CASCADE_RUN_STATUS_RUNNING", StringComparison.OrdinalIgnoreCase) ||
                             (child.NotFullyIdle == 1 && !child.Status.EndsWith("_IDLE", StringComparison.OrdinalIgnoreCase)))
                    {
                        result.Evaluated = true;
                        result.IsWorking = true;
                        result.CompletedStepIdx = -1;
                        result.Source = "subagent_summary";
                        result.Details = $"subagent={child.Id}, not_fully_idle={child.NotFullyIdle}, status={child.Status}";
                        return result;
                    }
                }
            }
            catch (SqliteException ex)
            {
                if (ex.SqliteErrorCode == 1 && (ex.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("no such column", StringComparison.OrdinalIgnoreCase)))
                {
                    result.SchemaError = ex;
                    TelemetryLogger.Log($"[NativeTrigger SchemaWarning] conversation_summaries.db: {ex.Message}");
                }
                else
                {
                    TelemetryLogger.Log($"[NativeTrigger SqliteInfo] conversation_summaries.db: {ex.Message} (Code: {ex.SqliteErrorCode})");
                }
            }
            catch (Exception ex)
            {
                TelemetryLogger.Log($"[NativeTrigger Error] conversation_summaries.db: {ex.Message}");
            }
        }

        // 3. Prüfe noch laufende asynchrone Background-Tasks (z. B. run_command mit task-ID) oder frisch gestartete Subagenten im aktuellen Turn:
        if (!result.IsWorking && HasActiveTranscriptTasksOrSubagents(conversationId, out string asyncDetails))
        {
            result.Evaluated = true;
            result.IsWorking = true;
            result.CompletedStepIdx = -1;
            result.Source = "transcript_async";
            result.Details = asyncDetails;
            return result;
        }

        return result;
    }

    private static int TryParseExecutorLastStepIdx(ReadOnlySpan<byte> buf)
    {
        int pos = 0;
        while (pos < buf.Length)
        {
            if (!TryReadProtobufVarint(buf, ref pos, out ulong tag)) break;
            int fieldNumber = (int)(tag >> 3);
            int wireType = (int)(tag & 0x07);

            if (wireType == 0)
            {
                if (!TryReadProtobufVarint(buf, ref pos, out ulong val)) break;
                if (fieldNumber == 3)
                {
                    return (int)val;
                }
            }
            else if (wireType == 1)
            {
                if (pos + 8 > buf.Length) break;
                pos += 8;
            }
            else if (wireType == 2)
            {
                if (!TryReadProtobufVarint(buf, ref pos, out ulong len)) break;
                if (len > (ulong)(buf.Length - pos)) break;
                pos += (int)len;
            }
            else if (wireType == 5)
            {
                if (pos + 4 > buf.Length) break;
                pos += 4;
            }
            else
            {
                break;
            }
        }
        return -1;
    }

    private static bool TryReadProtobufVarint(ReadOnlySpan<byte> buf, ref int pos, out ulong value)
    {
        value = 0;
        int shift = 0;
        while (pos < buf.Length && shift < 64)
        {
            byte b = buf[pos++];
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return true;
            shift += 7;
        }
        return false;
    }

    public sealed class NativeTurnMetricsResult
    {
        public bool Evaluated { get; set; }
        public bool IsWorking { get; set; }
        public double LatencySeconds { get; set; }
        public double? FirstTokenSeconds { get; set; }
        public double? RawFirstTokenSeconds { get; set; }
        public double TotalModelSeconds { get; set; }
        public double TotalThinkingSeconds { get; set; }
        public double TotalToolSeconds { get; set; }
        public int ModelStepCount { get; set; }
        public int ThinkingTokenCount { get; set; }
        public int OutputTokenCount { get; set; }
        public long CachedInputTokens { get; set; }
        public long RequestCost { get; set; }
        public string ActivePhase { get; set; } = "FERTIG";
        public DateTime UtcTimestamp { get; set; }
        public bool HasError { get; set; }
        public string? ErrorMessage { get; set; }
        public Exception? SchemaError { get; set; }
    }

    private sealed class CachedTurnStepSnapshot
    {
        public long DbWriteTicks { get; set; }
        public long WalWriteTicks { get; set; }
        public double UserStartUnixSec { get; set; }
        public double MaxTimestampUnixSec { get; set; }
        public double? FirstNetTtft { get; set; }
        public double? FirstRawTtft { get; set; }
        public double CompletedModelSec { get; set; }
        public double TotalThinkingSec { get; set; }
        public int ModelStepCount { get; set; }
        public int ThinkingTokenCount { get; set; }
        public int OutputTokenCount { get; set; }
        public long CachedInputTokens { get; set; }
        public long RequestCost { get; set; }
        public List<(double Start, double End, bool IsRunningTool)> ToolIntervals { get; set; } = new();
        public double? RunningModelStepStartUnixSec { get; set; }
        public bool HasRunningToolStep { get; set; }
        public bool HasError { get; set; }
        public string? ErrorMessage { get; set; }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, CachedTurnStepSnapshot> _turnStepSnapshotCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Liest die nanosekundengenauen Turn- und Latenz-Metriken (CortexStepMetadata &amp; CortexStepGeneratorMetadata)
    /// direkt über die binäre Protobuf/SQLite-Schnittstelle aus conversations/&lt;id&gt;.db.
    /// </summary>
    public static NativeTurnMetricsResult TryGetNativeTurnMetrics(string? conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId))
            return new NativeTurnMetricsResult { Evaluated = false };

        string sessionDbPath = Path.Combine(ConversationsPath, $"{conversationId}.db");
        if (!File.Exists(sessionDbPath))
            return new NativeTurnMetricsResult { Evaluated = false };

        var nativeState = GetNativeConversationWorkingState(conversationId);
        if (nativeState.SchemaError != null)
        {
            return new NativeTurnMetricsResult
            {
                Evaluated = false,
                SchemaError = nativeState.SchemaError
            };
        }

        bool isWorking = nativeState.Evaluated && nativeState.IsWorking;

        long dbTicks = 0;
        long walTicks = 0;
        try
        {
            dbTicks = File.GetLastWriteTimeUtc(sessionDbPath).Ticks;
            string walPath = sessionDbPath + "-wal";
            if (File.Exists(walPath))
            {
                walTicks = File.GetLastWriteTimeUtc(walPath).Ticks;
            }
        }
        catch { }

        if (!_turnStepSnapshotCache.TryGetValue(conversationId, out var snap) ||
            snap.DbWriteTicks != dbTicks ||
            snap.WalWriteTicks != walTicks)
        {
            snap = LoadTurnStepSnapshotFromDb(sessionDbPath, dbTicks, walTicks, out var schemaErr);
            if (schemaErr != null)
            {
                return new NativeTurnMetricsResult
                {
                    Evaluated = false,
                    SchemaError = schemaErr
                };
            }
            if (snap == null)
            {
                return new NativeTurnMetricsResult { Evaluated = false };
            }
            _turnStepSnapshotCache[conversationId] = snap;
        }

        double nowUnixSec = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
        double totalModelSec = snap.CompletedModelSec;
        string activePhase = "FERTIG";

        var mergedIntervals = new List<(double Start, double End)>(snap.ToolIntervals.Count);
        foreach (var ti in snap.ToolIntervals)
        {
            double end = (isWorking && ti.IsRunningTool) ? Math.Max(ti.Start, nowUnixSec) : ti.End;
            if (end >= ti.Start)
            {
                mergedIntervals.Add((ti.Start, end));
            }
        }

        double totalToolSec = 0;
        if (mergedIntervals.Count > 0)
        {
            mergedIntervals.Sort((a, b) => a.Start.CompareTo(b.Start));
            double curStart = mergedIntervals[0].Start;
            double curEnd = mergedIntervals[0].End;
            for (int i = 1; i < mergedIntervals.Count; i++)
            {
                var next = mergedIntervals[i];
                if (next.Start <= curEnd)
                {
                    if (next.End > curEnd) curEnd = next.End;
                }
                else
                {
                    totalToolSec += (curEnd - curStart);
                    curStart = next.Start;
                    curEnd = next.End;
                }
            }
            totalToolSec += (curEnd - curStart);
        }

        if (isWorking)
        {
            if (snap.HasRunningToolStep)
            {
                activePhase = "TOOL";
            }
            else
            {
                activePhase = "KI";
                if (snap.RunningModelStepStartUnixSec.HasValue)
                {
                    totalModelSec += Math.Max(0, nowUnixSec - snap.RunningModelStepStartUnixSec.Value);
                }
                else if (snap.MaxTimestampUnixSec > 0 && nowUnixSec > snap.MaxTimestampUnixSec)
                {
                    totalModelSec += (nowUnixSec - snap.MaxTimestampUnixSec);
                }
            }

            double activeElapsedSec = Math.Max(0.5, nowUnixSec - snap.UserStartUnixSec);
            DateTime startUtc = DateTimeOffset.FromUnixTimeMilliseconds((long)(snap.UserStartUnixSec * 1000)).UtcDateTime;

            return new NativeTurnMetricsResult
            {
                Evaluated = true,
                IsWorking = true,
                LatencySeconds = activeElapsedSec,
                FirstTokenSeconds = snap.FirstNetTtft,
                RawFirstTokenSeconds = snap.FirstRawTtft,
                TotalModelSeconds = Math.Max(0, totalModelSec),
                TotalThinkingSeconds = Math.Max(0, snap.TotalThinkingSec),
                TotalToolSeconds = Math.Max(0, totalToolSec),
                ModelStepCount = snap.ModelStepCount,
                ThinkingTokenCount = snap.ThinkingTokenCount,
                OutputTokenCount = snap.OutputTokenCount,
                CachedInputTokens = snap.CachedInputTokens,
                RequestCost = snap.RequestCost,
                ActivePhase = activePhase,
                UtcTimestamp = startUtc,
                HasError = snap.HasError,
                ErrorMessage = snap.ErrorMessage
            };
        }
        else
        {
            double endUnix = snap.MaxTimestampUnixSec >= snap.UserStartUnixSec ? snap.MaxTimestampUnixSec : snap.UserStartUnixSec;
            double totalDurationSec = Math.Max(0.1, endUnix - snap.UserStartUnixSec);
            DateTime endUtc = DateTimeOffset.FromUnixTimeMilliseconds((long)(endUnix * 1000)).UtcDateTime;

            return new NativeTurnMetricsResult
            {
                Evaluated = true,
                IsWorking = false,
                LatencySeconds = totalDurationSec,
                FirstTokenSeconds = snap.FirstNetTtft,
                RawFirstTokenSeconds = snap.FirstRawTtft,
                TotalModelSeconds = Math.Max(0, totalModelSec),
                TotalThinkingSeconds = Math.Max(0, snap.TotalThinkingSec),
                TotalToolSeconds = Math.Max(0, totalToolSec),
                ModelStepCount = snap.ModelStepCount,
                ThinkingTokenCount = snap.ThinkingTokenCount,
                OutputTokenCount = snap.OutputTokenCount,
                CachedInputTokens = snap.CachedInputTokens,
                RequestCost = snap.RequestCost,
                ActivePhase = "FERTIG",
                UtcTimestamp = endUtc,
                HasError = snap.HasError,
                ErrorMessage = snap.ErrorMessage
            };
        }
    }

    private static CachedTurnStepSnapshot? LoadTurnStepSnapshotFromDb(string sessionDbPath, long dbTicks, long walTicks, out Exception? schemaError)
    {
        schemaError = null;
        try
        {
            using var conn = new SqliteConnection($"Data Source={sessionDbPath};Mode=ReadOnly;Default Timeout=2;");
            conn.Open();

            var snap = new CachedTurnStepSnapshot
            {
                DbWriteTicks = dbTicks,
                WalWriteTicks = walTicks
            };

            bool hasAnyRow = false;

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"
                    SELECT idx, step_type, status, metadata, error_details
                    FROM steps
                    WHERE idx >= COALESCE((SELECT idx FROM steps WHERE step_type = 14 ORDER BY idx DESC LIMIT 1), 0)
                    ORDER BY idx ASC;";

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    int stepType = reader.IsDBNull(1) ? 0 : reader.GetInt32(1);
                    int status = reader.IsDBNull(2) ? 0 : reader.GetInt32(2);
                    byte[]? metaBytes = !reader.IsDBNull(3) ? (byte[])reader.GetValue(3) : null;
                    byte[]? errBytes = !reader.IsDBNull(4) ? (byte[])reader.GetValue(4) : null;

                    ParseCortexStepMetadata(
                        metaBytes,
                        out double createdAt,
                        out double viewableAt,
                        out double finishedGenAt,
                        out double completedAt,
                        out double startedAt,
                        out int outTokens,
                        out int thinkTokens,
                        out long cachedTokens,
                        out long reqCost);

                    snap.CachedInputTokens += cachedTokens;
                    snap.RequestCost += reqCost;

                    if (!hasAnyRow)
                    {
                        if (createdAt <= 0) continue;
                        hasAnyRow = true;
                        snap.UserStartUnixSec = createdAt;
                        snap.MaxTimestampUnixSec = createdAt;
                    }

                    if (createdAt > snap.MaxTimestampUnixSec) snap.MaxTimestampUnixSec = createdAt;
                    if (viewableAt > snap.MaxTimestampUnixSec) snap.MaxTimestampUnixSec = viewableAt;
                    if (finishedGenAt > snap.MaxTimestampUnixSec) snap.MaxTimestampUnixSec = finishedGenAt;
                    if (completedAt > snap.MaxTimestampUnixSec) snap.MaxTimestampUnixSec = completedAt;
                    if (startedAt > snap.MaxTimestampUnixSec) snap.MaxTimestampUnixSec = startedAt;

                    snap.RunningModelStepStartUnixSec = null;
                    if (stepType == 15 || stepType == 14 || stepType == 101)
                    {
                        snap.HasRunningToolStep = false;
                    }

                    if (stepType == 15) // CORTEX_STEP_TYPE_PLANNER_RESPONSE
                    {
                        snap.ModelStepCount++;
                        snap.OutputTokenCount += outTokens;
                        snap.ThinkingTokenCount += thinkTokens;

                        if (createdAt > 0 && viewableAt >= createdAt)
                        {
                            double stepRawTtft = viewableAt - createdAt;
                            double stepThinkSec = thinkTokens > 0 ? Math.Min(stepRawTtft * 0.85, thinkTokens / 85.0) : 0.0;
                            double stepNetTtft = Math.Max(0.1, stepRawTtft - stepThinkSec);
                            snap.TotalThinkingSec += stepThinkSec;

                            if (!snap.FirstNetTtft.HasValue)
                            {
                                snap.FirstNetTtft = stepNetTtft;
                                snap.FirstRawTtft = stepRawTtft;
                            }
                        }

                        double endM = finishedGenAt >= createdAt ? finishedGenAt : (completedAt >= createdAt ? completedAt : 0);
                        if (createdAt > 0 && endM >= createdAt)
                        {
                            snap.CompletedModelSec += (endM - createdAt);
                        }
                        else if (createdAt > 0)
                        {
                            snap.RunningModelStepStartUnixSec = createdAt;
                        }
                    }
                    else if (stepType == 132) // CORTEX_STEP_TYPE_GENERIC (Tool Call)
                    {
                        double tStart = startedAt > 0 ? startedAt : createdAt;
                        bool isRunningTool = (status == 2);
                        if (isRunningTool)
                        {
                            snap.HasRunningToolStep = true;
                        }
                        double tEnd = completedAt >= tStart ? completedAt : tStart;
                        if (tStart > 0)
                        {
                            snap.ToolIntervals.Add((tStart, tEnd, isRunningTool));
                        }
                    }

                    if (status == 7 || stepType == 17) // CORTEX_STEP_STATUS_ERROR or ERROR_MESSAGE
                    {
                        snap.HasError = true;
                        string? msg = TryParseErrorDetailsMessage(errBytes);
                        if (!string.IsNullOrWhiteSpace(msg))
                        {
                            snap.ErrorMessage = msg;
                        }
                    }
                    else if (status == 3 && (stepType == 15 || stepType == 132))
                    {
                        // Nachfolgender erfolgreicher Modell- oder Tool-Schritt heilt transiente Zwischenfehler im ReAct-Loop
                        snap.HasError = false;
                        snap.ErrorMessage = null;
                    }
                }
            }

            if (!hasAnyRow || snap.UserStartUnixSec <= 0)
                return null;

            // Fallback auf gen_metadata (CortexStepGeneratorMetadata.time_to_first_token), falls viewable_at nicht gesetzt war
            if (!snap.FirstNetTtft.HasValue && snap.ModelStepCount > 0)
            {
                try
                {
                    using var genCmd = conn.CreateCommand();
                    genCmd.CommandText = "SELECT data FROM gen_metadata ORDER BY idx DESC LIMIT 1;";
                    if (genCmd.ExecuteScalar() is byte[] genBytes && genBytes.Length > 0)
                    {
                        if (TryParseGenMetadataTtft(genBytes, out double rawGenTtft, out int genThinkTokens) && rawGenTtft > 0)
                        {
                            double thinkSec = genThinkTokens > 0 ? Math.Min(rawGenTtft * 0.85, genThinkTokens / 85.0) : 0.0;
                            snap.FirstRawTtft = rawGenTtft;
                            snap.FirstNetTtft = Math.Max(0.1, rawGenTtft - thinkSec);
                        }
                    }
                }
                catch { }
            }

            return snap;
        }
        catch (SqliteException ex)
        {
            if (ex.SqliteErrorCode == 1 && (ex.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("no such column", StringComparison.OrdinalIgnoreCase)))
            {
                schemaError = ex;
                TelemetryLogger.Log($"[NativeTurnMetrics SchemaWarning] {sessionDbPath}: {ex.Message}");
            }
            return null;
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[NativeTurnMetrics Error] {sessionDbPath}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Liest historische Netto-TTFT-Werte direkt aus den binären CortexStepMetadata-Blobs
    /// der neuesten Konversations-Datenbanken (conversations/*.db) für den Inferenz-Trend.
    /// </summary>
    public static List<(DateTime TimestampUtc, double LatencySeconds)> GetRecentNativeInferenceSamples(int maxConversations = 5, int maxStepsPerConv = 20)
    {
        var samples = new List<(DateTime TimestampUtc, double LatencySeconds)>();
        if (!Directory.Exists(ConversationsPath)) return samples;

        try
        {
            var recentDbs = new DirectoryInfo(ConversationsPath)
                .GetFiles("*.db")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Take(maxConversations)
                .ToList();

            foreach (var dbFile in recentDbs)
            {
                try
                {
                    using var conn = new SqliteConnection($"Data Source={dbFile.FullName};Mode=ReadOnly;Default Timeout=2;");
                    conn.Open();
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = $"SELECT metadata FROM steps WHERE step_type = 15 ORDER BY idx DESC LIMIT {maxStepsPerConv};";
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        if (reader.IsDBNull(0)) continue;
                        byte[] metaBytes = (byte[])reader.GetValue(0);
                        ParseCortexStepMetadata(
                            metaBytes,
                            out double createdAt,
                            out double viewableAt,
                            out _,
                            out _,
                            out _,
                            out _,
                            out int thinkTokens);

                        if (createdAt > 0 && viewableAt > createdAt)
                        {
                            double rawTtft = viewableAt - createdAt;
                            if (rawTtft > 0.05 && rawTtft < 120)
                            {
                                double thinkSec = thinkTokens > 0 ? Math.Min(rawTtft * 0.85, thinkTokens / 85.0) : 0.0;
                                double netTtft = Math.Max(0.1, rawTtft - thinkSec);
                                DateTime dtUtc = DateTimeOffset.FromUnixTimeMilliseconds((long)(createdAt * 1000)).UtcDateTime;
                                samples.Add((dtUtc, netTtft));
                            }
                        }
                    }
                }
                catch { }
            }
        }
        catch { }

        return samples;
    }

    private static void ParseCortexStepMetadata(
        ReadOnlySpan<byte> buf,
        out double createdAt,
        out double viewableAt,
        out double finishedGenAt,
        out double completedAt,
        out double startedAt,
        out int outputTokens,
        out int thinkingTokens)
    {
        ParseCortexStepMetadata(
            buf,
            out createdAt,
            out viewableAt,
            out finishedGenAt,
            out completedAt,
            out startedAt,
            out outputTokens,
            out thinkingTokens,
            out _,
            out _);
    }

    private static void ParseCortexStepMetadata(
        ReadOnlySpan<byte> buf,
        out double createdAt,
        out double viewableAt,
        out double finishedGenAt,
        out double completedAt,
        out double startedAt,
        out int outputTokens,
        out int thinkingTokens,
        out long cachedInputTokens,
        out long requestCost)
    {
        createdAt = 0;
        viewableAt = 0;
        finishedGenAt = 0;
        completedAt = 0;
        startedAt = 0;
        outputTokens = 0;
        thinkingTokens = 0;
        cachedInputTokens = 0;
        requestCost = 0;

        if (buf.IsEmpty) return;

        int pos = 0;
        while (pos < buf.Length)
        {
            if (!TryReadProtobufVarint(buf, ref pos, out ulong tag)) break;
            int fieldNum = (int)(tag >> 3);
            int wireType = (int)(tag & 0x07);

            if (wireType == 0)
            {
                if (!TryReadProtobufVarint(buf, ref pos, out ulong val)) break;
                if (fieldNum == 14)
                {
                    requestCost = (long)val;
                }
            }
            else if (wireType == 2)
            {
                if (!TryReadProtobufVarint(buf, ref pos, out ulong len)) break;
                if (len > (ulong)(buf.Length - pos)) break;
                int subLen = (int)len;
                var sub = buf.Slice(pos, subLen);
                pos += subLen;

                switch (fieldNum)
                {
                    case 1:
                        createdAt = ParseProtobufTimestampOrDuration(sub);
                        break;
                    case 6:
                        viewableAt = ParseProtobufTimestampOrDuration(sub);
                        break;
                    case 7:
                        finishedGenAt = ParseProtobufTimestampOrDuration(sub);
                        break;
                    case 8:
                        completedAt = ParseProtobufTimestampOrDuration(sub);
                        break;
                    case 9:
                        ParseModelUsageTokens(sub, out outputTokens, out thinkingTokens, out cachedInputTokens);
                        break;
                    case 32:
                        startedAt = ParseProtobufTimestampOrDuration(sub);
                        break;
                }
            }
            else if (wireType == 1)
            {
                if (pos + 8 > buf.Length) break;
                pos += 8;
            }
            else if (wireType == 5)
            {
                if (pos + 4 > buf.Length) break;
                pos += 4;
            }
            else
            {
                break;
            }
        }
    }

    private static void ParseModelUsageTokens(ReadOnlySpan<byte> buf, out int outputTokens, out int thinkingTokens)
    {
        ParseModelUsageTokens(buf, out outputTokens, out thinkingTokens, out _);
    }

    private static void ParseModelUsageTokens(ReadOnlySpan<byte> buf, out int outputTokens, out int thinkingTokens, out long cachedInputTokens)
    {
        outputTokens = 0;
        thinkingTokens = 0;
        cachedInputTokens = 0;
        int pos = 0;
        while (pos < buf.Length)
        {
            if (!TryReadProtobufVarint(buf, ref pos, out ulong tag)) break;
            int fieldNum = (int)(tag >> 3);
            int wireType = (int)(tag & 0x07);

            if (wireType == 0)
            {
                if (!TryReadProtobufVarint(buf, ref pos, out ulong val)) break;
                if (fieldNum == 5) cachedInputTokens = (long)val;
                else if (fieldNum == 9) outputTokens = (int)val;
                else if (fieldNum == 10) thinkingTokens = (int)val;
            }
            else if (wireType == 2)
            {
                if (!TryReadProtobufVarint(buf, ref pos, out ulong len)) break;
                if (len > (ulong)(buf.Length - pos)) break;
                pos += (int)len;
            }
            else if (wireType == 1)
            {
                if (pos + 8 > buf.Length) break;
                pos += 8;
            }
            else if (wireType == 5)
            {
                if (pos + 4 > buf.Length) break;
                pos += 4;
            }
            else
            {
                break;
            }
        }
    }

    private static bool TryParseGenMetadataTtft(ReadOnlySpan<byte> buf, out double rawTtftSec, out int thinkingTokens)
    {
        rawTtftSec = 0;
        thinkingTokens = 0;
        int pos = 0;
        while (pos < buf.Length)
        {
            if (!TryReadProtobufVarint(buf, ref pos, out ulong tag)) break;
            int fieldNum = (int)(tag >> 3);
            int wireType = (int)(tag & 0x07);

            if (wireType == 2)
            {
                if (!TryReadProtobufVarint(buf, ref pos, out ulong len)) break;
                if (len > (ulong)(buf.Length - pos)) break;
                int subLen = (int)len;
                var sub = buf.Slice(pos, subLen);
                pos += subLen;

                if (fieldNum == 1) // ChatModelMetadata (messageMetadata)
                {
                    int p2 = 0;
                    while (p2 < sub.Length)
                    {
                        if (!TryReadProtobufVarint(sub, ref p2, out ulong t2)) break;
                        int f2 = (int)(t2 >> 3);
                        int w2 = (int)(t2 & 0x07);
                        if (w2 == 0)
                        {
                            if (!TryReadProtobufVarint(sub, ref p2, out _)) break;
                        }
                        else if (w2 == 2)
                        {
                            if (!TryReadProtobufVarint(sub, ref p2, out ulong l2)) break;
                            if (l2 > (ulong)(sub.Length - p2)) break;
                            var s2 = sub.Slice(p2, (int)l2);
                            p2 += (int)l2;
                            if (f2 == 4)
                            {
                                ParseModelUsageTokens(s2, out _, out thinkingTokens);
                            }
                            else if (f2 == 11) // time_to_first_token (Duration)
                            {
                                rawTtftSec = ParseProtobufTimestampOrDuration(s2);
                            }
                        }
                        else if (w2 == 1) { if (p2 + 8 > sub.Length) break; p2 += 8; }
                        else if (w2 == 5) { if (p2 + 4 > sub.Length) break; p2 += 4; }
                        else break;
                    }
                }
            }
            else if (wireType == 0)
            {
                if (!TryReadProtobufVarint(buf, ref pos, out _)) break;
            }
            else if (wireType == 1) { if (pos + 8 > buf.Length) break; pos += 8; }
            else if (wireType == 5) { if (pos + 4 > buf.Length) break; pos += 4; }
            else break;
        }
        return rawTtftSec > 0;
    }

    private static string? TryParseErrorDetailsMessage(ReadOnlySpan<byte> buf)
    {
        if (buf.IsEmpty) return null;
        int pos = 0;
        while (pos < buf.Length)
        {
            if (!TryReadProtobufVarint(buf, ref pos, out ulong tag)) break;
            int fieldNum = (int)(tag >> 3);
            int wireType = (int)(tag & 0x07);

            if (wireType == 2)
            {
                if (!TryReadProtobufVarint(buf, ref pos, out ulong len)) break;
                if (len > (ulong)(buf.Length - pos)) break;
                int subLen = (int)len;
                var sub = buf.Slice(pos, subLen);
                pos += subLen;

                if ((fieldNum == 2 || fieldNum == 1) && subLen > 0)
                {
                    try
                    {
                        string msg = System.Text.Encoding.UTF8.GetString(sub).Trim();
                        if (!string.IsNullOrWhiteSpace(msg)) return msg;
                    }
                    catch { }
                }
            }
            else if (wireType == 0)
            {
                if (!TryReadProtobufVarint(buf, ref pos, out _)) break;
            }
            else if (wireType == 1) { if (pos + 8 > buf.Length) break; pos += 8; }
            else if (wireType == 5) { if (pos + 4 > buf.Length) break; pos += 4; }
            else break;
        }
        return null;
    }

    private static double ParseProtobufTimestampOrDuration(ReadOnlySpan<byte> buf)
    {
        int pos = 0;
        long seconds = 0;
        long nanos = 0;
        while (pos < buf.Length)
        {
            if (!TryReadProtobufVarint(buf, ref pos, out ulong tag)) break;
            int fieldNum = (int)(tag >> 3);
            int wireType = (int)(tag & 0x07);
            if (wireType == 0)
            {
                if (!TryReadProtobufVarint(buf, ref pos, out ulong val)) break;
                if (fieldNum == 1) seconds = (long)val;
                else if (fieldNum == 2) nanos = (long)val;
            }
            else
            {
                break;
            }
        }
        return seconds + (nanos * 1e-9);
    }

    public sealed class NativeContextBreakdown
    {
        public int TotalTokens { get; set; }
        public int EstimatedTokensUsed { get; set; }
        public int ServerInputTokens { get; set; }
        public int ServerCachedInputTokens { get; set; }
        public int ServerOutputTokens { get; set; }
        public int ServerThinkingTokens { get; set; }
        public int UserMessagesTokens { get; set; }
        public int AgentResponsesTokens { get; set; }
        public int ToolCallsTokens { get; set; }
        public int SystemPromptTokens { get; set; }
        public int SystemToolsTokens { get; set; }
        public int SystemOverheadTokens { get; set; }
        public int RulesTokens { get; set; }
        public int SkillsTokens { get; set; }
        public int SubagentsTokens { get; set; }
        public int WorkflowsTokens { get; set; }
        public int PluginsTokens { get; set; }
        public int McpToolsTokens { get; set; }
        public int SystemMessagesTokens { get; set; }
        public string? ModelName { get; set; }
        public bool HasTokenBreakdown { get; set; }
        public bool IsAwaitingGeneration { get; set; }
        public bool IsAfterCompaction { get; set; }
        public int MaxChatMessagesStepIdx { get; set; } = -1;
    }

    public static bool TryGetConversationDbWatermark(string conversationId, out long combinedLength, out DateTime maxLastWriteUtc)
    {
        combinedLength = 0;
        maxLastWriteUtc = DateTime.MinValue;
        if (string.IsNullOrWhiteSpace(conversationId)) return false;

        string dbPath = Path.Combine(ConversationsPath, $"{conversationId}.db");
        if (!File.Exists(dbPath)) return false;

        try
        {
            var fiDb = new FileInfo(dbPath);
            combinedLength = fiDb.Length;
            maxLastWriteUtc = fiDb.LastWriteTimeUtc;

            string walPath = dbPath + "-wal";
            if (File.Exists(walPath))
            {
                var fiWal = new FileInfo(walPath);
                combinedLength += fiWal.Length;
                if (fiWal.LastWriteTimeUtc > maxLastWriteUtc)
                {
                    maxLastWriteUtc = fiWal.LastWriteTimeUtc;
                }
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Liest die exakten Echtzeit-Kontextdaten (analog zum /context TUI-Fenster in agy.exe: ContextModel.collectStats)
    /// direkt aus der lokalen SQLite-Datenbank conversations/&lt;id&gt;.db (Tabelle gen_metadata + neueste steps) aus.
    /// </summary>
    public static NativeContextBreakdown? TryGetNativeContextBreakdown(string conversationId, out Exception? schemaError)
    {
        schemaError = null;
        if (string.IsNullOrWhiteSpace(conversationId)) return null;

        string sessionDbPath = Path.Combine(ConversationsPath, $"{conversationId}.db");
        if (!File.Exists(sessionDbPath)) return null;

        try
        {
            using var conn = new SqliteConnection($"Data Source={sessionDbPath};Mode=ReadOnly;Default Timeout=2;");
            conn.Open();

            byte[]? latestGenBytes = null;
            using (var genCmd = conn.CreateCommand())
            {
                genCmd.CommandText = "SELECT data FROM gen_metadata ORDER BY idx DESC LIMIT 1;";
                if (genCmd.ExecuteScalar() is byte[] raw && raw.Length > 0)
                {
                    latestGenBytes = raw;
                }
            }

            var result = new NativeContextBreakdown();
            int maxGenStepIdx = -1;

            if (latestGenBytes != null)
            {
                ParseGenMetadataForContext(latestGenBytes, result, out maxGenStepIdx);
            }

            // Nur falls der allerletzte Eintrag kein TokenBreakdown enthält (z.B. reiner Zwischen-Eintrag),
            // suche rückwärts den neuesten Eintrag mit einem validen TokenBreakdown, ohne dessen Step-Baseline zu überschreiben.
            if (!result.HasTokenBreakdown)
            {
                using var fullCmd = conn.CreateCommand();
                fullCmd.CommandText = "SELECT data FROM gen_metadata WHERE length(data) >= 500 ORDER BY idx DESC LIMIT 5;";
                using var fallbackReader = fullCmd.ExecuteReader();
                while (fallbackReader.Read())
                {
                    if (!fallbackReader.IsDBNull(0) && fallbackReader.GetValue(0) is byte[] rawCandidate && rawCandidate.Length > 0)
                    {
                        var candidate = new NativeContextBreakdown();
                        ParseGenMetadataForContext(rawCandidate, candidate, out int candidateMaxStepIdx);
                        if (candidate.HasTokenBreakdown)
                        {
                            if (result.ServerInputTokens + result.ServerCachedInputTokens > 0)
                            {
                                candidate.ServerInputTokens = result.ServerInputTokens;
                                candidate.ServerCachedInputTokens = result.ServerCachedInputTokens;
                                candidate.ServerOutputTokens = result.ServerOutputTokens;
                                candidate.ServerThinkingTokens = result.ServerThinkingTokens;
                            }
                            if (!string.IsNullOrEmpty(result.ModelName))
                            {
                                candidate.ModelName = result.ModelName;
                            }
                            result = candidate;
                            maxGenStepIdx = candidateMaxStepIdx;
                            break;
                        }
                    }
                }
            }

            int baselineStepIdx = (result.HasTokenBreakdown && result.MaxChatMessagesStepIdx >= 0)
                ? result.MaxChatMessagesStepIdx
                : maxGenStepIdx;

            // Prüfe auf neuere Schritte in steps (inkl. der im letzten Turn erzeugten PLANNER_RESPONSE, /compact Checkpoint oder laufendem Turn)
            using (var stepCmd = conn.CreateCommand())
            {
                stepCmd.CommandText = @"
                    SELECT idx, step_type, status, metadata, length(step_payload), substr(step_payload, 1, 2048)
                    FROM steps
                    WHERE idx > @maxGenIdx
                    ORDER BY idx ASC;";
                stepCmd.Parameters.AddWithValue("@maxGenIdx", baselineStepIdx);

                using var reader = stepCmd.ExecuteReader();
                while (reader.Read())
                {
                    int idx = reader.IsDBNull(0) ? 0 : reader.GetInt32(0);
                    int stepType = reader.IsDBNull(1) ? 0 : reader.GetInt32(1);
                    int status = reader.IsDBNull(2) ? 0 : reader.GetInt32(2);
                    byte[]? metaBytes = !reader.IsDBNull(3) ? (byte[])reader.GetValue(3) : null;
                    int payloadLen = reader.IsDBNull(4) ? 0 : reader.GetInt32(4);
                    byte[]? payloadPrefix = !reader.IsDBNull(5) ? (byte[])reader.GetValue(5) : null;

                    // Abgeschlossener CHECKPOINT (step_type == 23, status == 3) neuer als letzte Generation -> /compact!
                    if (stepType == 23 && status == 3)
                    {
                        result.IsAfterCompaction = true;
                        result.UserMessagesTokens = 0;
                        result.AgentResponsesTokens = 0;
                        result.ToolCallsTokens = 0;
                        result.SystemMessagesTokens = 0;
                    }

                    ParseCortexStepMetadata(
                        metaBytes,
                        out _,
                        out _,
                        out _,
                        out _,
                        out _,
                        out int stepOutTokens,
                        out int stepThinkTokens);

                    int stepEstTokens = EstimateStepTokens(stepType, payloadLen, payloadPrefix, stepOutTokens);

                    if (stepType == 14) // USER_INPUT
                    {
                        result.UserMessagesTokens += stepEstTokens;
                        result.IsAwaitingGeneration = true;
                    }
                    else if (stepType == 15 || stepType == 23) // PLANNER_RESPONSE or CHECKPOINT
                    {
                        result.AgentResponsesTokens += stepEstTokens;
                        if (stepThinkTokens > 0)
                        {
                            result.ServerThinkingTokens += stepThinkTokens;
                        }
                    }
                    else if (stepType == 101) // SYSTEM_MESSAGE
                    {
                        result.SystemMessagesTokens += stepEstTokens;
                    }
                    else if (stepType == 132) // GENERIC (Tool Call)
                    {
                        result.ToolCallsTokens += stepEstTokens;
                    }
                }
            }

            // Berechne System-Overhead, falls Server-Input-Tokens höher liegen als der geschätzte Breakdown (exakt wie ContextModel.collectStats)
            int sumCategories =
                result.UserMessagesTokens +
                result.AgentResponsesTokens +
                result.ToolCallsTokens +
                result.SystemMessagesTokens +
                result.SystemPromptTokens +
                result.SystemToolsTokens +
                result.SystemOverheadTokens +
                result.RulesTokens +
                result.SkillsTokens +
                result.SubagentsTokens +
                result.WorkflowsTokens +
                result.PluginsTokens +
                result.McpToolsTokens;

            if (result.HasTokenBreakdown || sumCategories > 0)
            {
                result.TotalTokens = sumCategories;
            }
            else if (result.EstimatedTokensUsed > 0)
            {
                result.TotalTokens = result.EstimatedTokensUsed;
            }
            else
            {
                int srvTotal = result.ServerInputTokens + result.ServerCachedInputTokens + result.ServerOutputTokens;
                result.TotalTokens = srvTotal;
            }

            return result.TotalTokens > 0 ? result : null;
        }
        catch (SqliteException ex)
        {
            if (ex.SqliteErrorCode == 1 && (ex.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("no such column", StringComparison.OrdinalIgnoreCase)))
            {
                schemaError = ex;
                TelemetryLogger.Log($"[NativeContextBreakdown SchemaWarning] {sessionDbPath}: {ex.Message}");
            }
            return null;
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[NativeContextBreakdown Error] {sessionDbPath}: {ex.Message}");
            return null;
        }
    }

    private static int EstimateStepTokens(int stepType, int payloadLen, byte[]? payloadPrefix, int stepOutTokens)
    {
        if (stepOutTokens > 0)
        {
            return stepOutTokens;
        }

        if (payloadLen <= 0)
        {
            return 0;
        }

        if (stepType == 14) // USER_INPUT
        {
            return Math.Clamp(payloadLen / 4, 1, 25000);
        }

        if (stepType == 15 || stepType == 23) // PLANNER_RESPONSE or CHECKPOINT
        {
            return Math.Clamp(payloadLen / 4, 1, 32000);
        }

        if (stepType == 132) // GENERIC (Tool Call / Tool Output)
        {
            if (payloadPrefix != null && payloadPrefix.Length > 0)
            {
                // Use Latin1 to safely inspect raw ASCII markers and MIME types without throwing or allocating invalid sequences
                string prefixStr = Encoding.Latin1.GetString(payloadPrefix);
                bool isBinary = prefixStr.Contains("Showing binary file of type", StringComparison.OrdinalIgnoreCase);

                if (isBinary)
                {
                    string lower = prefixStr.ToLowerInvariant();
                    if (lower.Contains("video/") || lower.Contains(".mp4") || lower.Contains(".webm") || lower.Contains(".mov") || lower.Contains(".avi") || lower.Contains(".mkv"))
                    {
                        // Gemini / multimodal video frames (~258 tokens/sec, typical 10-30s clips = 2.5k - 15k tokens)
                        return Math.Clamp(payloadLen / 1000, 2500, 15000);
                    }
                    if (lower.Contains("image/") || lower.Contains(".jpg") || lower.Contains(".jpeg") || lower.Contains(".png") || lower.Contains(".gif") || lower.Contains(".webp") || lower.Contains(".bmp") || lower.Contains(".ico"))
                    {
                        // Multimodal images (~258 to 1,200 tokens)
                        return Math.Clamp(payloadLen / 3000, 500, 1500);
                    }
                    if (lower.Contains("audio/") || lower.Contains(".mp3") || lower.Contains(".wav") || lower.Contains(".ogg") || lower.Contains(".m4a") || lower.Contains(".flac"))
                    {
                        // Multimodal audio (~32 tokens/sec)
                        return Math.Clamp(payloadLen / 2000, 800, 4000);
                    }
                    if (lower.Contains("application/pdf") || lower.Contains(".pdf"))
                    {
                        // Multimodal PDF pages (~500 tokens/page)
                        return Math.Clamp(payloadLen / 2000, 1000, 6000);
                    }
                    return 1000;
                }
            }

            // Normal text tool output: AGY CLI truncates tool output sent to the LLM context at ~12k-15k tokens
            return Math.Clamp(payloadLen / 4, 1, 15000);
        }

        return Math.Clamp(payloadLen / 4, 1, 8000);
    }

    private static void ParseGenMetadataForContext(ReadOnlySpan<byte> buf, NativeContextBreakdown target, out int maxStepIdx)
    {
        maxStepIdx = -1;
        int pos = 0;
        while (pos < buf.Length)
        {
            if (!TryReadProtobufVarint(buf, ref pos, out ulong tag)) break;
            int fieldNum = (int)(tag >> 3);
            int wireType = (int)(tag & 0x07);

            if (wireType == 0)
            {
                if (!TryReadProtobufVarint(buf, ref pos, out ulong val)) break;
                if (fieldNum == 2 && (int)val > maxStepIdx)
                {
                    maxStepIdx = (int)val;
                }
            }
            else if (wireType == 2)
            {
                if (!TryReadProtobufVarint(buf, ref pos, out ulong len)) break;
                if (len > (ulong)(buf.Length - pos)) break;
                var sub = buf.Slice(pos, (int)len);
                pos += (int)len;

                if (fieldNum == 1) // chat_model (ChatModelMetadata)
                {
                    ParseChatModelMetadataForContext(sub, target);
                }
                else if (fieldNum == 2) // step_indices (packed repeated uint32)
                {
                    int p2 = 0;
                    while (p2 < sub.Length)
                    {
                        if (!TryReadProtobufVarint(sub, ref p2, out ulong sIdx)) break;
                        if ((int)sIdx > maxStepIdx) maxStepIdx = (int)sIdx;
                    }
                }
                else if (fieldNum == 3) // planner_config (CascadePlannerConfig)
                {
                    string? cfgModel = TryExtractStringField(sub, 28);
                    if (!string.IsNullOrWhiteSpace(cfgModel))
                    {
                        target.ModelName = cfgModel;
                    }
                }
            }
            else if (wireType == 1) { if (pos + 8 > buf.Length) break; pos += 8; }
            else if (wireType == 5) { if (pos + 4 > buf.Length) break; pos += 4; }
            else break;
        }
    }

    private static void ParseChatModelMetadataForContext(ReadOnlySpan<byte> buf, NativeContextBreakdown target)
    {
        int pos = 0;
        while (pos < buf.Length)
        {
            if (!TryReadProtobufVarint(buf, ref pos, out ulong tag)) break;
            int fieldNum = (int)(tag >> 3);
            int wireType = (int)(tag & 0x07);

            if (wireType == 0)
            {
                if (!TryReadProtobufVarint(buf, ref pos, out _)) break;
            }
            else if (wireType == 2)
            {
                if (!TryReadProtobufVarint(buf, ref pos, out ulong len)) break;
                if (len > (ulong)(buf.Length - pos)) break;
                var sub = buf.Slice(pos, (int)len);
                pos += (int)len;

                if (fieldNum == 4) // usage (ModelUsageStats)
                {
                    ParseFullModelUsageStats(
                        sub,
                        out int inTok,
                        out int cacheTok,
                        out int outTok,
                        out int thinkTok);
                    target.ServerInputTokens = inTok;
                    target.ServerCachedInputTokens = cacheTok;
                    target.ServerOutputTokens = outTok;
                    target.ServerThinkingTokens = thinkTok;
                }
                else if (fieldNum == 9) // chat_start_metadata (ChatStartMetadata)
                {
                    ParseChatStartMetadataForContext(sub, target);
                }
                else if (fieldNum == 19 && string.IsNullOrWhiteSpace(target.ModelName) && sub.Length > 0) // response_model
                {
                    try { target.ModelName = System.Text.Encoding.UTF8.GetString(sub).Trim(); } catch { }
                }
            }
            else if (wireType == 1) { if (pos + 8 > buf.Length) break; pos += 8; }
            else if (wireType == 5) { if (pos + 4 > buf.Length) break; pos += 4; }
            else break;
        }
    }

    private static void ParseFullModelUsageStats(
        ReadOnlySpan<byte> buf,
        out int inputTokens,
        out int cachedInputTokens,
        out int outputTokens,
        out int thinkingTokens)
    {
        inputTokens = 0;
        cachedInputTokens = 0;
        outputTokens = 0;
        thinkingTokens = 0;

        int pos = 0;
        while (pos < buf.Length)
        {
            if (!TryReadProtobufVarint(buf, ref pos, out ulong tag)) break;
            int fieldNum = (int)(tag >> 3);
            int wireType = (int)(tag & 0x07);

            if (wireType == 0)
            {
                if (!TryReadProtobufVarint(buf, ref pos, out ulong val)) break;
                switch (fieldNum)
                {
                    case 2: inputTokens = (int)val; break;
                    case 3: outputTokens = (int)val; break;
                    case 5: cachedInputTokens = (int)val; break;
                    case 10: thinkingTokens = (int)val; break;
                }
            }
            else if (wireType == 2)
            {
                if (!TryReadProtobufVarint(buf, ref pos, out ulong len)) break;
                if (len > (ulong)(buf.Length - pos)) break;
                pos += (int)len;
            }
            else if (wireType == 1) { if (pos + 8 > buf.Length) break; pos += 8; }
            else if (wireType == 5) { if (pos + 4 > buf.Length) break; pos += 4; }
            else break;
        }
    }

    private static void ParseChatStartMetadataForContext(ReadOnlySpan<byte> buf, NativeContextBreakdown target)
    {
        int pos = 0;
        while (pos < buf.Length)
        {
            if (!TryReadProtobufVarint(buf, ref pos, out ulong tag)) break;
            int fieldNum = (int)(tag >> 3);
            int wireType = (int)(tag & 0x07);

            if (wireType == 0)
            {
                if (!TryReadProtobufVarint(buf, ref pos, out _)) break;
            }
            else if (wireType == 2)
            {
                if (!TryReadProtobufVarint(buf, ref pos, out ulong len)) break;
                if (len > (ulong)(buf.Length - pos)) break;
                var sub = buf.Slice(pos, (int)len);
                pos += (int)len;

                if (fieldNum == 10) // context_window_metadata (ContextWindowMetadata)
                {
                    ParseContextWindowMetadata(sub, target);
                }
            }
            else if (wireType == 1) { if (pos + 8 > buf.Length) break; pos += 8; }
            else if (wireType == 5) { if (pos + 4 > buf.Length) break; pos += 4; }
            else break;
        }
    }

    private static void ParseContextWindowMetadata(ReadOnlySpan<byte> buf, NativeContextBreakdown target)
    {
        int pos = 0;
        while (pos < buf.Length)
        {
            if (!TryReadProtobufVarint(buf, ref pos, out ulong tag)) break;
            int fieldNum = (int)(tag >> 3);
            int wireType = (int)(tag & 0x07);

            if (wireType == 0)
            {
                if (!TryReadProtobufVarint(buf, ref pos, out ulong val)) break;
                if (fieldNum == 1) // estimated_tokens_used
                {
                    target.EstimatedTokensUsed = (int)val;
                }
            }
            else if (wireType == 2)
            {
                if (!TryReadProtobufVarint(buf, ref pos, out ulong len)) break;
                if (len > (ulong)(buf.Length - pos)) break;
                var sub = buf.Slice(pos, (int)len);
                pos += (int)len;

                if (fieldNum == 3 && sub.Length > 0) // token_breakdown (TokenBreakdown)
                {
                    ParseTokenBreakdown(sub, target);
                }
            }
            else if (wireType == 1) { if (pos + 8 > buf.Length) break; pos += 8; }
            else if (wireType == 5) { if (pos + 4 > buf.Length) break; pos += 4; }
            else break;
        }
    }

    private static void ParseTokenBreakdown(ReadOnlySpan<byte> buf, NativeContextBreakdown target)
    {
        int pos = 0;
        while (pos < buf.Length)
        {
            if (!TryReadProtobufVarint(buf, ref pos, out ulong tag)) break;
            int fieldNum = (int)(tag >> 3);
            int wireType = (int)(tag & 0x07);

            if (wireType == 0)
            {
                if (!TryReadProtobufVarint(buf, ref pos, out ulong val)) break;
                if (fieldNum == 2 && target.EstimatedTokensUsed == 0) // total_tokens
                {
                    target.EstimatedTokensUsed = (int)val;
                }
            }
            else if (wireType == 2)
            {
                if (!TryReadProtobufVarint(buf, ref pos, out ulong len)) break;
                if (len > (ulong)(buf.Length - pos)) break;
                var sub = buf.Slice(pos, (int)len);
                pos += (int)len;

                if (fieldNum == 1) // groups (TopLevelTokenGroup)
                {
                    ParseTopLevelTokenGroup(sub, target);
                    target.HasTokenBreakdown = true;
                }
            }
            else if (wireType == 1) { if (pos + 8 > buf.Length) break; pos += 8; }
            else if (wireType == 5) { if (pos + 4 > buf.Length) break; pos += 4; }
            else break;
        }
    }

    private static void ParseTopLevelTokenGroup(ReadOnlySpan<byte> buf, NativeContextBreakdown target)
    {
        int tokenType = 0;
        int groupTokens = 0;

        // First pass: read group type and num_tokens
        int pos = 0;
        while (pos < buf.Length)
        {
            if (!TryReadProtobufVarint(buf, ref pos, out ulong tag)) break;
            int fieldNum = (int)(tag >> 3);
            int wireType = (int)(tag & 0x07);

            if (wireType == 0)
            {
                if (!TryReadProtobufVarint(buf, ref pos, out ulong val)) break;
                if (fieldNum == 2) tokenType = (int)val;
                else if (fieldNum == 4) groupTokens = (int)val;
            }
            else if (wireType == 2)
            {
                if (!TryReadProtobufVarint(buf, ref pos, out ulong len)) break;
                if (len > (ulong)(buf.Length - pos)) break;
                pos += (int)len;
            }
            else if (wireType == 1) { if (pos + 8 > buf.Length) break; pos += 8; }
            else if (wireType == 5) { if (pos + 4 > buf.Length) break; pos += 4; }
            else break;
        }

        // Second pass: process children where applicable (TOKEN_TYPE_SYSTEM_PROMPT = 1, TOKEN_TYPE_CHAT_MESSAGES = 7)
        if (tokenType == 1) // TOKEN_TYPE_SYSTEM_PROMPT
        {
            int extractedFromSysPrompt = 0;
            pos = 0;
            while (pos < buf.Length)
            {
                if (!TryReadProtobufVarint(buf, ref pos, out ulong tag)) break;
                int fieldNum = (int)(tag >> 3);
                int wireType = (int)(tag & 0x07);

                if (wireType == 0)
                {
                    if (!TryReadProtobufVarint(buf, ref pos, out _)) break;
                }
                else if (wireType == 2)
                {
                    if (!TryReadProtobufVarint(buf, ref pos, out ulong len)) break;
                    if (len > (ulong)(buf.Length - pos)) break;
                    var sub = buf.Slice(pos, (int)len);
                    pos += (int)len;

                    if (fieldNum == 5) // children (TokenGroup)
                    {
                        ParseTokenGroupChild(sub, out string childName, out int childTokens);
                        if (string.Equals(childName, "skills", StringComparison.OrdinalIgnoreCase))
                        {
                            target.SkillsTokens += childTokens;
                            extractedFromSysPrompt += childTokens;
                        }
                        else if (string.Equals(childName, "subagents", StringComparison.OrdinalIgnoreCase))
                        {
                            target.SubagentsTokens += childTokens;
                            extractedFromSysPrompt += childTokens;
                        }
                        else if (string.Equals(childName, "flows", StringComparison.OrdinalIgnoreCase))
                        {
                            target.WorkflowsTokens += childTokens;
                            extractedFromSysPrompt += childTokens;
                        }
                    }
                }
                else if (wireType == 1) { if (pos + 8 > buf.Length) break; pos += 8; }
                else if (wireType == 5) { if (pos + 4 > buf.Length) break; pos += 4; }
                else break;
            }

            target.SystemPromptTokens += Math.Max(0, groupTokens - extractedFromSysPrompt);
        }
        else if (tokenType == 2) // TOKEN_TYPE_TOOLS
        {
            target.SystemToolsTokens += groupTokens;
        }
        else if (tokenType == 3) // TOKEN_TYPE_RULES
        {
            target.RulesTokens += groupTokens;
        }
        else if (tokenType == 4) // TOKEN_TYPE_MCP_TOOLS
        {
            target.McpToolsTokens += groupTokens;
        }
        else if (tokenType == 5) // TOKEN_TYPE_SKILLS
        {
            target.SkillsTokens += groupTokens;
        }
        else if (tokenType == 6) // TOKEN_TYPE_SUBAGENTS
        {
            target.SubagentsTokens += groupTokens;
        }
        else if (tokenType == 7) // TOKEN_TYPE_CHAT_MESSAGES (chatTokensByCategory)
        {
            int userTok = 0;
            int agentTok = 0;
            int toolTok = 0;
            int sysMsgTok = 0;
            bool hasChildren = false;

            pos = 0;
            while (pos < buf.Length)
            {
                if (!TryReadProtobufVarint(buf, ref pos, out ulong tag)) break;
                int fieldNum = (int)(tag >> 3);
                int wireType = (int)(tag & 0x07);

                if (wireType == 0)
                {
                    if (!TryReadProtobufVarint(buf, ref pos, out _)) break;
                }
                else if (wireType == 2)
                {
                    if (!TryReadProtobufVarint(buf, ref pos, out ulong len)) break;
                    if (len > (ulong)(buf.Length - pos)) break;
                    var sub = buf.Slice(pos, (int)len);
                    pos += (int)len;

                    if (fieldNum == 5) // children (TokenGroup: "<idx>: <STEP_TYPE>")
                    {
                        hasChildren = true;
                        ParseTokenGroupChild(sub, out string childName, out int childTokens);
                        int colonIdx = childName.IndexOf(": ", StringComparison.Ordinal);
                        if (colonIdx > 0 && int.TryParse(childName.AsSpan(0, colonIdx), out int childStepIdx) && childStepIdx > target.MaxChatMessagesStepIdx)
                        {
                            target.MaxChatMessagesStepIdx = childStepIdx;
                        }
                        string stepTypeName = colonIdx >= 0 ? childName.Substring(colonIdx + 2) : childName;

                        if (string.Equals(stepTypeName, "USER_INPUT", StringComparison.OrdinalIgnoreCase))
                        {
                            userTok += childTokens;
                        }
                        else if (string.Equals(stepTypeName, "PLANNER_RESPONSE", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(stepTypeName, "CHECKPOINT", StringComparison.OrdinalIgnoreCase))
                        {
                            agentTok += childTokens;
                        }
                        else if (string.Equals(stepTypeName, "SYSTEM_MESSAGE", StringComparison.OrdinalIgnoreCase))
                        {
                            sysMsgTok += childTokens;
                        }
                        else
                        {
                            toolTok += childTokens;
                        }
                    }
                }
                else if (wireType == 1) { if (pos + 8 > buf.Length) break; pos += 8; }
                else if (wireType == 5) { if (pos + 4 > buf.Length) break; pos += 4; }
                else break;
            }

            if (hasChildren)
            {
                target.UserMessagesTokens += userTok;
                target.AgentResponsesTokens += agentTok;
                target.ToolCallsTokens += toolTok;
                target.SystemMessagesTokens += sysMsgTok;
            }
            else
            {
                target.AgentResponsesTokens += groupTokens;
            }
        }
        else if (tokenType == 8 || tokenType == 10) // TOKEN_TYPE_WORKFLOWS or TOKEN_TYPE_FLOWS
        {
            target.WorkflowsTokens += groupTokens;
        }
        else if (tokenType == 9) // TOKEN_TYPE_PLUGINS
        {
            target.PluginsTokens += groupTokens;
        }
        else // TOKEN_TYPE_UNSPECIFIED (0)
        {
            target.SystemOverheadTokens += groupTokens;
        }
    }

    private static void ParseTokenGroupChild(ReadOnlySpan<byte> buf, out string name, out int numTokens)
    {
        name = string.Empty;
        numTokens = 0;

        int pos = 0;
        while (pos < buf.Length)
        {
            if (!TryReadProtobufVarint(buf, ref pos, out ulong tag)) break;
            int fieldNum = (int)(tag >> 3);
            int wireType = (int)(tag & 0x07);

            if (wireType == 0)
            {
                if (!TryReadProtobufVarint(buf, ref pos, out ulong val)) break;
                if (fieldNum == 3) numTokens = (int)val;
            }
            else if (wireType == 2)
            {
                if (!TryReadProtobufVarint(buf, ref pos, out ulong len)) break;
                if (len > (ulong)(buf.Length - pos)) break;
                var sub = buf.Slice(pos, (int)len);
                pos += (int)len;

                if (fieldNum == 1 && sub.Length > 0)
                {
                    try { name = System.Text.Encoding.UTF8.GetString(sub); } catch { }
                }
            }
            else if (wireType == 1) { if (pos + 8 > buf.Length) break; pos += 8; }
            else if (wireType == 5) { if (pos + 4 > buf.Length) break; pos += 4; }
            else break;
        }
    }

    private static string? TryExtractStringField(ReadOnlySpan<byte> buf, int targetFieldNum)
    {
        int pos = 0;
        while (pos < buf.Length)
        {
            if (!TryReadProtobufVarint(buf, ref pos, out ulong tag)) break;
            int fieldNum = (int)(tag >> 3);
            int wireType = (int)(tag & 0x07);

            if (wireType == 0)
            {
                if (!TryReadProtobufVarint(buf, ref pos, out _)) break;
            }
            else if (wireType == 2)
            {
                if (!TryReadProtobufVarint(buf, ref pos, out ulong len)) break;
                if (len > (ulong)(buf.Length - pos)) break;
                var sub = buf.Slice(pos, (int)len);
                pos += (int)len;

                if (fieldNum == targetFieldNum && sub.Length > 0)
                {
                    try { return System.Text.Encoding.UTF8.GetString(sub).Trim(); } catch { return null; }
                }
            }
            else if (wireType == 1) { if (pos + 8 > buf.Length) break; pos += 8; }
            else if (wireType == 5) { if (pos + 4 > buf.Length) break; pos += 4; }
            else break;
        }
        return null;
    }

    public sealed class RewindTurnInfo
    {
        public int TurnNumber { get; set; }
        public int StepIndex { get; set; }
        public int StepsBackFromCurrent { get; set; }
        public string FullPromptText { get; set; } = string.Empty;
        public string PreviewText { get; set; } = string.Empty;
        public DateTime CreatedAtLocal { get; set; }
        public int ToolCallsCount { get; set; }
        public int ModifiedFilesCount { get; set; }
        public bool IsCleared { get; set; }
    }

    /// <summary>
    /// Liest analog zu agy.exe (*RewindModel).populate alle USER_INPUT-Turns (step_type == 14)
    /// sowie die zugehörigen Tool-/Datei-Metadaten (step_type == 132) direkt aus conversations/&lt;id&gt;.db.
    /// </summary>
    public static List<RewindTurnInfo> TryGetRewindHistory(string? conversationId)
    {
        var turns = new List<RewindTurnInfo>();
        if (string.IsNullOrWhiteSpace(conversationId))
            return turns;

        string sessionDbPath = Path.Combine(ConversationsPath, $"{conversationId.Trim()}.db");
        if (!File.Exists(sessionDbPath))
            return turns;

        try
        {
            using var conn = new SqliteConnection($"Data Source={sessionDbPath};Mode=ReadOnly;Default Timeout=2;");
            conn.Open();

            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                SELECT idx, step_type, status, metadata,
                       CASE WHEN step_type = 14 THEN step_payload ELSE NULL END
                FROM steps
                ORDER BY idx ASC;";

            var currentModifiedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                int idx = reader.IsDBNull(0) ? 0 : reader.GetInt32(0);
                int stepType = reader.IsDBNull(1) ? 0 : reader.GetInt32(1);
                int status = reader.IsDBNull(2) ? 0 : reader.GetInt32(2);
                byte[]? metaBytes = !reader.IsDBNull(3) ? (byte[])reader.GetValue(3) : null;

                if (stepType == 14) // CORTEX_STEP_TYPE_USER_INPUT
                {
                    byte[]? payloadBytes = !reader.IsDBNull(4) ? (byte[])reader.GetValue(4) : null;
                    string rawText = ExtractUserInputTextFromStepPayload(payloadBytes);
                    string cleanedPrompt = CleanUserPromptForRestore(rawText);

                    string preview = string.IsNullOrWhiteSpace(cleanedPrompt)
                        ? "(Leere Nachricht)"
                        : Regex.Replace(cleanedPrompt, @"\s+", " ").Trim();
                    if (preview.Length > 84)
                    {
                        preview = preview.Substring(0, 81) + "…";
                    }

                    ParseCortexStepMetadata(metaBytes, out double createdAtUnix, out _, out _, out _, out _, out _, out _);
                    DateTime createdAtLocal = createdAtUnix > 0
                        ? DateTimeOffset.FromUnixTimeMilliseconds((long)(createdAtUnix * 1000)).LocalDateTime
                        : DateTime.Now;

                    currentModifiedFiles.Clear();
                    turns.Add(new RewindTurnInfo
                    {
                        StepIndex = idx,
                        FullPromptText = cleanedPrompt,
                        PreviewText = preview,
                        CreatedAtLocal = createdAtLocal,
                        IsCleared = (status == 5) // CORTEX_STEP_STATUS_CLEARED nach /compact
                    });
                }
                else if (stepType == 132 && turns.Count > 0) // CORTEX_STEP_TYPE_GENERIC (Tool Call)
                {
                    var currentTurn = turns[^1];
                    currentTurn.ToolCallsCount++;
                    if (metaBytes != null && metaBytes.Length > 0 && TryExtractModifiedFileFromStepMetadata(metaBytes, out string? targetFile) && !string.IsNullOrWhiteSpace(targetFile))
                    {
                        currentModifiedFiles.Add(targetFile);
                        currentTurn.ModifiedFilesCount = currentModifiedFiles.Count;
                    }
                }
            }

            int total = turns.Count;
            for (int i = 0; i < total; i++)
            {
                turns[i].TurnNumber = i + 1;
                // In agy.exe (*RewindModel).populate steht am Ende (Index total) der virtuelle Eintrag "(current)".
                // Der letzte Turn (Index total - 1) benötigt exakt 1x KeyUp (\x1b[A), Turn i benötigt (total - i)x KeyUp.
                turns[i].StepsBackFromCurrent = total - i;
            }
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[TryGetRewindHistory] Error reading {sessionDbPath}: {ex.Message}");
        }

        return turns;
    }

    private static string ExtractUserInputTextFromStepPayload(byte[]? payloadBytes)
    {
        if (payloadBytes == null || payloadBytes.Length == 0)
            return string.Empty;

        ReadOnlySpan<byte> buf = payloadBytes;
        int pos = 0;
        while (pos < buf.Length)
        {
            if (!TryReadProtobufVarint(buf, ref pos, out ulong tag)) break;
            int fieldNum = (int)(tag >> 3);
            int wireType = (int)(tag & 0x07);

            if (wireType == 0)
            {
                if (!TryReadProtobufVarint(buf, ref pos, out _)) break;
            }
            else if (wireType == 2)
            {
                if (!TryReadProtobufVarint(buf, ref pos, out ulong len)) break;
                if (len > (ulong)(buf.Length - pos)) break;
                var sub = buf.Slice(pos, (int)len);
                pos += (int)len;

                if (fieldNum == 19) // CortexStep.user_input (CortexStepUserInput)
                {
                    // Primär: Feld 2 (user_response / query String)
                    string? directQuery = TryExtractStringField(sub, 2);
                    if (!string.IsNullOrWhiteSpace(directQuery))
                        return directQuery;

                    // Fallback: Feld 3 (repeated TextOrScopeItem -> Feld 1 Text)
                    var sb = new System.Text.StringBuilder();
                    int p2 = 0;
                    while (p2 < sub.Length)
                    {
                        if (!TryReadProtobufVarint(sub, ref p2, out ulong t2)) break;
                        int f2 = (int)(t2 >> 3);
                        int w2 = (int)(t2 & 0x07);
                        if (w2 == 0)
                        {
                            if (!TryReadProtobufVarint(sub, ref p2, out _)) break;
                        }
                        else if (w2 == 2)
                        {
                            if (!TryReadProtobufVarint(sub, ref p2, out ulong l2)) break;
                            if (l2 > (ulong)(sub.Length - p2)) break;
                            var itemSpan = sub.Slice(p2, (int)l2);
                            p2 += (int)l2;
                            if (f2 == 3)
                            {
                                string? chunk = TryExtractStringField(itemSpan, 1);
                                if (!string.IsNullOrEmpty(chunk))
                                {
                                    sb.Append(chunk);
                                }
                            }
                        }
                        else if (w2 == 1) { if (p2 + 8 > sub.Length) break; p2 += 8; }
                        else if (w2 == 5) { if (p2 + 4 > sub.Length) break; p2 += 4; }
                        else break;
                    }
                    return sb.ToString().Trim();
                }
            }
            else if (wireType == 1) { if (pos + 8 > buf.Length) break; pos += 8; }
            else if (wireType == 5) { if (pos + 4 > buf.Length) break; pos += 4; }
            else break;
        }

        return string.Empty;
    }

    private static string CleanUserPromptForRestore(string rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
            return string.Empty;

        string text = rawText.Trim();
        int attachIdx = text.IndexOf("[Der Benutzer bezieht sich auf folgende Datei", StringComparison.OrdinalIgnoreCase);
        if (attachIdx > 0)
        {
            text = text.Substring(0, attachIdx).Trim();
        }
        return text;
    }

    private static bool TryExtractModifiedFileFromStepMetadata(ReadOnlySpan<byte> metaBuf, out string? targetFile)
    {
        targetFile = null;
        int pos = 0;
        while (pos < metaBuf.Length)
        {
            if (!TryReadProtobufVarint(metaBuf, ref pos, out ulong tag)) break;
            int fieldNum = (int)(tag >> 3);
            int wireType = (int)(tag & 0x07);

            if (wireType == 0)
            {
                if (!TryReadProtobufVarint(metaBuf, ref pos, out _)) break;
            }
            else if (wireType == 2)
            {
                if (!TryReadProtobufVarint(metaBuf, ref pos, out ulong len)) break;
                if (len > (ulong)(metaBuf.Length - pos)) break;
                var sub = metaBuf.Slice(pos, (int)len);
                pos += (int)len;

                if (fieldNum == 4) // CortexStepMetadata.tool_call (ToolCall)
                {
                    string? toolName = TryExtractStringField(sub, 2);
                    if (string.IsNullOrWhiteSpace(toolName))
                        return false;

                    bool isEditTool = toolName.Equals("replace_file_content", StringComparison.OrdinalIgnoreCase)
                                   || toolName.Equals("multi_replace_file_content", StringComparison.OrdinalIgnoreCase)
                                   || toolName.Equals("write_to_file", StringComparison.OrdinalIgnoreCase);
                    if (!isEditTool)
                        return false;

                    string? argsJson = TryExtractStringField(sub, 3);
                    if (!string.IsNullOrWhiteSpace(argsJson))
                    {
                        var m = Regex.Match(argsJson, "\"TargetFile\"\\s*:\\s*\"([^\"]+)\"", RegexOptions.IgnoreCase);
                        if (m.Success)
                        {
                            targetFile = m.Groups[1].Value;
                            return true;
                        }
                    }
                }
            }
            else if (wireType == 1) { if (pos + 8 > metaBuf.Length) break; pos += 8; }
            else if (wireType == 5) { if (pos + 4 > metaBuf.Length) break; pos += 4; }
            else break;
        }
        return false;
    }

    public void EnsureChatSummary(string convId, string workspacePath, int stepCount, int lastUserStep)
    {
        try
        {
            if (string.IsNullOrEmpty(convId) || !File.Exists(DbPath)) return;

            if (stepCount <= 0)
            {
                string singleConvDb = Path.Combine(ConversationsPath, $"{convId}.db");
                if (File.Exists(singleConvDb))
                {
                    try
                    {
                        using var convConn = new SqliteConnection($"Data Source={singleConvDb};Mode=ReadOnly;Default Timeout=3;");
                        convConn.Open();
                        using var countCmd = convConn.CreateCommand();
                        countCmd.CommandText = "SELECT COUNT(*), COALESCE(MAX(CASE WHEN step_type = 14 THEN idx ELSE -1 END), -1) FROM steps;";
                        using var reader = countCmd.ExecuteReader();
                        if (reader.Read())
                        {
                            stepCount = reader.GetInt32(0);
                            lastUserStep = reader.GetInt32(1);
                        }
                    }
                    catch { }
                }
            }

            string nowUtc = DateTime.UtcNow.ToString("o");
            string workspaceUri = "file:///" + workspacePath.Replace('\\', '/');
            string workspaceJson = JsonSerializer.Serialize(new[] { workspaceUri });

            using var conn = new SqliteConnection($"Data Source={DbPath};Default Timeout=10;");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO conversation_summaries (conversation_id, parent_conversation_id, title, preview, workspace_uris, step_count, last_user_input_step_index, last_modified_time, last_user_input_time)
                VALUES (@id, '', 'Neuer Chat', '', @workspaceUris, @stepCount, @lastUserStep, @nowUtc, @nowUtc)
                ON CONFLICT(conversation_id) DO UPDATE SET
                    step_count = excluded.step_count,
                    last_user_input_step_index = CASE WHEN excluded.last_user_input_step_index >= 0 THEN excluded.last_user_input_step_index ELSE last_user_input_step_index END,
                    last_modified_time = excluded.last_modified_time,
                    last_user_input_time = excluded.last_user_input_time;";
            cmd.Parameters.AddWithValue("@id", convId);
            cmd.Parameters.AddWithValue("@workspaceUris", workspaceJson);
            cmd.Parameters.AddWithValue("@stepCount", stepCount);
            cmd.Parameters.AddWithValue("@lastUserStep", lastUserStep);
            cmd.Parameters.AddWithValue("@nowUtc", nowUtc);
            cmd.ExecuteNonQuery();

            TelemetryLogger.Log($"[DatabaseService] EnsureChatSummary direct metadata for convId '{convId}' (StepCount: {stepCount}, LastUserStep: {lastUserStep}).");
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[DatabaseService] EnsureChatSummary error for convId '{convId}': {ex.Message}");
        }
    }

    public string? GetWorkspaceUris(string convId)
    {
        try
        {
            if (string.IsNullOrEmpty(convId) || !File.Exists(DbPath)) return null;

            using var conn = new SqliteConnection($"Data Source={DbPath};Mode=ReadOnly;Default Timeout=5;");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT workspace_uris FROM conversation_summaries WHERE conversation_id = @id LIMIT 1";
            cmd.Parameters.AddWithValue("@id", convId);
            return cmd.ExecuteScalar()?.ToString();
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[DatabaseService] GetWorkspaceUris error for '{convId}': {ex.Message}");
            return null;
        }
    }
}

