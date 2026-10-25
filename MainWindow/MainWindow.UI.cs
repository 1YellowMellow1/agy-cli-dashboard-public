using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using System;
using System.IO;
using System.Threading.Tasks;
using AgyCliDashboard.Helpers;

namespace AgyCliDashboard;

public sealed partial class MainWindow : Window
{
    private FileSystemWatcher? _globalKnowledgeWatcher;
    private FileSystemWatcher? _projectFileWatcher;
    private System.Threading.Timer? _badgeDebounceTimer;
    private System.Threading.Timer? _flashResetTimer;
    private readonly object _syncLockBadgeTimer = new object();
    private System.Threading.Timer? _filesTabDebounceTimer;
    private readonly object _syncLockFilesTabTimer = new object();

    private volatile bool _flashGitPending = false;
    private volatile bool _flashProtocolPending = false;
    private volatile bool _flashKnowledgePending = false;

    // Persistente Baseline-Zustände der 3 Status-Badges
    private volatile bool _isGitDirty = false;
    private volatile bool _hasProtocolFile = false;
    private volatile bool _isProtocolFresh = false;
    private volatile bool _hasKnowledgeFile = false;
    private volatile bool _isKnowledgeFresh = false;
    private int _statusBadgeQuerySeq = 0;

    private static readonly SolidColorBrush StatusAmberBg = new(Windows.UI.Color.FromArgb(40, 245, 158, 11));
    private static readonly SolidColorBrush StatusAmberBorder = new(Windows.UI.Color.FromArgb(90, 245, 158, 11));
    private static readonly SolidColorBrush StatusAmberFlashBg = new(Windows.UI.Color.FromArgb(70, 245, 158, 11));
    private static readonly SolidColorBrush StatusAmberFlashBorder = new(Windows.UI.Color.FromArgb(255, 245, 158, 11));

    private static readonly SolidColorBrush StatusEmeraldBg = new(Windows.UI.Color.FromArgb(30, 16, 185, 129));
    private static readonly SolidColorBrush StatusEmeraldBorder = new(Windows.UI.Color.FromArgb(80, 16, 185, 129));
    private static readonly SolidColorBrush StatusEmeraldFlashBg = new(Windows.UI.Color.FromArgb(70, 16, 185, 129));
    private static readonly SolidColorBrush StatusEmeraldFlashBorder = new(Windows.UI.Color.FromArgb(255, 16, 185, 129));

    private static readonly SolidColorBrush StatusFuchsiaBg = new(Windows.UI.Color.FromArgb(30, 217, 70, 239));
    private static readonly SolidColorBrush StatusFuchsiaBorder = new(Windows.UI.Color.FromArgb(80, 217, 70, 239));
    private static readonly SolidColorBrush StatusFuchsiaFlashBg = new(Windows.UI.Color.FromArgb(70, 217, 70, 239));
    private static readonly SolidColorBrush StatusFuchsiaFlashBorder = new(Windows.UI.Color.FromArgb(255, 217, 70, 239));

    private DispatcherTimer? _noticeAutoCloseTimer;

    private void InitStatusBadgesWatcher()
    {
        try
        {
            if (_globalKnowledgeWatcher != null)
            {
                _globalKnowledgeWatcher.Changed -= OnFileSystemEventTriggered;
                _globalKnowledgeWatcher.Created -= OnFileSystemEventTriggered;
                _globalKnowledgeWatcher.Deleted -= OnFileSystemEventTriggered;
                _globalKnowledgeWatcher.Renamed -= OnFileSystemEventTriggered;
                _globalKnowledgeWatcher.Dispose();
                _globalKnowledgeWatcher = null;
            }

            // Global knowledge directory watcher
            string globalKnowledgeDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity-cli", "skills", "knowledge-base", "custom-knowledge");
            if (Directory.Exists(globalKnowledgeDir))
            {
                _globalKnowledgeWatcher = new FileSystemWatcher(globalKnowledgeDir)
                {
                    InternalBufferSize = 64 * 1024,
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.DirectoryName,
                    EnableRaisingEvents = true
                };
                _globalKnowledgeWatcher.Changed += OnFileSystemEventTriggered;
                _globalKnowledgeWatcher.Created += OnFileSystemEventTriggered;
                _globalKnowledgeWatcher.Deleted += OnFileSystemEventTriggered;
                _globalKnowledgeWatcher.Renamed += OnFileSystemEventTriggered;
            }

            UpdateProjectFileWatcher();
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"InitStatusBadgesWatcher error: {ex.Message}");
        }
    }

    private void UpdateProjectFileWatcher()
    {
        try
        {
            if (_projectFileWatcher != null)
            {
                _projectFileWatcher.Changed -= OnFileSystemEventTriggered;
                _projectFileWatcher.Created -= OnFileSystemEventTriggered;
                _projectFileWatcher.Deleted -= OnFileSystemEventTriggered;
                _projectFileWatcher.Renamed -= OnFileSystemEventTriggered;
                _projectFileWatcher.Dispose();
                _projectFileWatcher = null;
            }

            var (focusName, focusPath) = GetActiveTerminalProjectFocus();
            string projectPath = (!string.IsNullOrWhiteSpace(focusPath) && Directory.Exists(focusPath))
                ? focusPath
                : GetCurrentProjectPath();

            if (!string.IsNullOrEmpty(projectPath) && Directory.Exists(projectPath))
            {
                string baseFolder = !string.IsNullOrWhiteSpace(_projectSettings?.BaseFolder)
                    ? _projectSettings.BaseFolder
                    : ProjectSettingsData.GetDefaultBaseFolder();

                bool isRootBaseFolder = string.Equals(projectPath.TrimEnd('\\', '/'), baseFolder.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

                _projectFileWatcher = new FileSystemWatcher(projectPath)
                {
                    InternalBufferSize = 64 * 1024,
                    IncludeSubdirectories = !isRootBaseFolder,
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.DirectoryName,
                    EnableRaisingEvents = true
                };
                _projectFileWatcher.Changed += OnFileSystemEventTriggered;
                _projectFileWatcher.Created += OnFileSystemEventTriggered;
                _projectFileWatcher.Deleted += OnFileSystemEventTriggered;
                _projectFileWatcher.Renamed += OnFileSystemEventTriggered;
            }

            UpdateStatusBadges(immediate: true);
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"UpdateProjectFileWatcher error: {ex.Message}");
        }
    }

    private void OnFileSystemEventTriggered(object sender, FileSystemEventArgs e)
    {
        if (_isWatchersDisposed || DispatcherQueue == null) return;
        if (string.IsNullOrEmpty(e.FullPath)) return;

        string path = e.FullPath;

        // 1. Echtzeitaktualisierung des Dateibaums bei strukturellen Änderungen oder Ignore-Dateien
        bool isStructuralTreeChange = e.ChangeType == WatcherChangeTypes.Created ||
                                      e.ChangeType == WatcherChangeTypes.Deleted ||
                                      e.ChangeType == WatcherChangeTypes.Renamed ||
                                      path.EndsWith(".gitignore", StringComparison.OrdinalIgnoreCase) ||
                                      path.EndsWith(".geminiignore", StringComparison.OrdinalIgnoreCase) ||
                                      path.EndsWith(".reflectionignore", StringComparison.OrdinalIgnoreCase);

        bool isNoise = (path.Contains(".git", StringComparison.OrdinalIgnoreCase) && !path.EndsWith(".gitignore", StringComparison.OrdinalIgnoreCase)) ||
                       path.Contains("\\bin\\", StringComparison.OrdinalIgnoreCase) ||
                       path.Contains("/bin/", StringComparison.OrdinalIgnoreCase) ||
                       path.Contains("\\obj\\", StringComparison.OrdinalIgnoreCase) ||
                       path.Contains("/obj/", StringComparison.OrdinalIgnoreCase) ||
                       path.Contains("\\.vs\\", StringComparison.OrdinalIgnoreCase) ||
                       path.Contains("/.vs/", StringComparison.OrdinalIgnoreCase) ||
                       path.Contains("\\node_modules\\", StringComparison.OrdinalIgnoreCase) ||
                       path.Contains("/node_modules/", StringComparison.OrdinalIgnoreCase) ||
                       path.Contains("\\__pycache__\\", StringComparison.OrdinalIgnoreCase) ||
                       path.Contains("/__pycache__/", StringComparison.OrdinalIgnoreCase) ||
                       path.Contains("\\.pytest_cache\\", StringComparison.OrdinalIgnoreCase) ||
                       path.Contains("/.pytest_cache/", StringComparison.OrdinalIgnoreCase) ||
                       path.Contains("\\.venv\\", StringComparison.OrdinalIgnoreCase) ||
                       path.Contains("/.venv/", StringComparison.OrdinalIgnoreCase) ||
                       path.Contains("\\venv\\", StringComparison.OrdinalIgnoreCase) ||
                       path.Contains("/venv/", StringComparison.OrdinalIgnoreCase) ||
                       path.EndsWith("coordination.json", StringComparison.OrdinalIgnoreCase);

        if (isStructuralTreeChange && !isNoise)
        {
            lock (_syncLockFilesTabTimer)
            {
                if (_projectFileWatcher != null || _globalKnowledgeWatcher != null)
                {
                    _filesTabDebounceTimer ??= new System.Threading.Timer(_ =>
                    {
                        DispatcherQueue?.TryEnqueue(() =>
                        {
                            try
                            {
                                if (string.Equals(_uiStates?.LastActiveTab, "files", StringComparison.OrdinalIgnoreCase) &&
                                    !string.IsNullOrEmpty(_lastFilesProjectPath) &&
                                    Directory.Exists(_lastFilesProjectPath))
                                {
                                    UpdateFilesTab(_lastFilesIsGlobal, _lastFilesProjectPath, _lastFilesProjectName ?? "");
                                }
                            }
                            catch (Exception ex)
                            {
                                TelemetryLogger.Log($"[FilesTab LiveWatcher Debounce Error] {ex.Message}");
                            }
                        });
                    }, null, System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite);

                    _filesTabDebounceTimer.Change(600, System.Threading.Timeout.Infinite);
                }
            }
        }

        // 2. Status-Badges Event Detection
        bool isGitCommitOrBranch = path.Contains(".git", StringComparison.OrdinalIgnoreCase) &&
                                   (path.EndsWith("HEAD", StringComparison.OrdinalIgnoreCase) ||
                                    path.EndsWith("COMMIT_EDITMSG", StringComparison.OrdinalIgnoreCase) ||
                                    path.Contains("refs", StringComparison.OrdinalIgnoreCase));
        bool isProtocol = path.EndsWith("protocol.md", StringComparison.OrdinalIgnoreCase) ||
                          path.EndsWith("protokoll.md", StringComparison.OrdinalIgnoreCase);
        bool isKnowledge = path.EndsWith("knowledge.md", StringComparison.OrdinalIgnoreCase) ||
                           path.Contains("custom-knowledge", StringComparison.OrdinalIgnoreCase);
        bool isCodeChange = !path.Contains(".git", StringComparison.OrdinalIgnoreCase) && !isNoise;

        if (!isGitCommitOrBranch && !isProtocol && !isKnowledge && !isCodeChange) return;

        if (isGitCommitOrBranch) _flashGitPending = true;
        if (isProtocol) _flashProtocolPending = true;
        if (isKnowledge) _flashKnowledgePending = true;

        lock (_syncLockBadgeTimer)
        {
            if (_projectFileWatcher == null && _globalKnowledgeWatcher == null) return;

            _badgeDebounceTimer ??= new System.Threading.Timer(_ =>
            {
                DispatcherQueue?.TryEnqueue(() =>
                {
                    RefreshStatusBadgesAndFlash();
                });
            }, null, System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite);

            _badgeDebounceTimer.Change(800, System.Threading.Timeout.Infinite);
        }
    }

    private void RefreshStatusBadgesAndFlash()
    {
        try
        {
            ApplyBadgeVisuals();

            // Hintergrundabfrage des echten Status anstoßen
            UpdateStatusBadges(immediate: false);

            lock (_syncLockBadgeTimer)
            {
                _flashResetTimer ??= new System.Threading.Timer(_ =>
                {
                    DispatcherQueue?.TryEnqueue(() =>
                    {
                        ResetBadgeVisuals();
                    });
                }, null, System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite);

                _flashResetTimer.Change(1800, System.Threading.Timeout.Infinite);
            }
        }
        catch { }
    }

    private void ApplyBadgeVisuals()
    {
        try
        {
            var defaultBorder = (Brush)Application.Current.Resources["AgyBorderDefault"];
            var defaultBg = (Brush)Application.Current.Resources["AgySurfaceBg"];

            if (BtnGitStatusBadge != null)
            {
                BtnGitStatusBadge.BorderBrush = _flashGitPending ? StatusAmberFlashBorder : defaultBorder;
                BtnGitStatusBadge.Background = _flashGitPending ? StatusAmberFlashBg : defaultBg;
            }

            if (BtnProtocolBadge != null)
            {
                BtnProtocolBadge.BorderBrush = _flashProtocolPending ? StatusEmeraldFlashBorder : defaultBorder;
                BtnProtocolBadge.Background = _flashProtocolPending ? StatusEmeraldFlashBg : defaultBg;
            }

            if (BtnKnowledgeBadge != null)
            {
                BtnKnowledgeBadge.BorderBrush = _flashKnowledgePending ? StatusFuchsiaFlashBorder : defaultBorder;
                BtnKnowledgeBadge.Background = _flashKnowledgePending ? StatusFuchsiaFlashBg : defaultBg;
            }
        }
        catch { }
    }

    private void ResetBadgeVisuals()
    {
        try
        {
            _flashGitPending = false;
            _flashProtocolPending = false;
            _flashKnowledgePending = false;

            ApplyBadgeVisuals();
        }
        catch { }
    }

    private readonly System.Threading.SemaphoreSlim _statusBadgeGitGate = new(1, 1);

    public void UpdateStatusBadges(bool immediate = false)
    {
        var (focusName, focusPath) = GetActiveTerminalProjectFocus();
        string projectPath = (!string.IsNullOrWhiteSpace(focusPath) && Directory.Exists(focusPath))
            ? focusPath
            : GetCurrentProjectPath();

        int seq = System.Threading.Interlocked.Increment(ref _statusBadgeQuerySeq);

        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            if (!immediate)
            {
                await System.Threading.Tasks.Task.Delay(150);
            }
            if (seq != _statusBadgeQuerySeq) return;

            bool lockTaken = false;
            try
            {
                lockTaken = await _statusBadgeGitGate.WaitAsync(TimeSpan.FromSeconds(5));
                if (!lockTaken || seq != _statusBadgeQuerySeq) return;

                string gitTooltip = "Git-Zentrale (Kein Repository gefunden)";
                bool isGitDirty = false;

                // 1. Git-Status
                if (!string.IsNullOrEmpty(projectPath) && Directory.Exists(Path.Combine(projectPath, ".git")))
                {
                    try
                    {
                        var psiBranch = new System.Diagnostics.ProcessStartInfo("git", "rev-parse --abbrev-ref HEAD")
                        {
                            WorkingDirectory = projectPath
                        };
                        psiBranch.EnvironmentVariables["GIT_TERMINAL_PROMPT"] = "0";
                        var branchRes = await ProcessRunner.RunAsync(psiBranch, TimeSpan.FromSeconds(3));
                        string branchName = (branchRes.ExitCode == 0 && !string.IsNullOrWhiteSpace(branchRes.StandardOutput))
                            ? branchRes.StandardOutput.Trim()
                            : "master";

                        if (seq != _statusBadgeQuerySeq) return;

                        var psiStatus = new System.Diagnostics.ProcessStartInfo("git", "status --porcelain")
                        {
                            WorkingDirectory = projectPath
                        };
                        psiStatus.EnvironmentVariables["GIT_TERMINAL_PROMPT"] = "0";
                        var statusRes = await ProcessRunner.RunAsync(psiStatus, TimeSpan.FromSeconds(3));

                        int uncommittedCount = 0;
                        if (statusRes.ExitCode == 0 && !string.IsNullOrWhiteSpace(statusRes.StandardOutput))
                        {
                            uncommittedCount = statusRes.StandardOutput.Trim().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Length;
                        }
                        isGitDirty = uncommittedCount > 0;

                        if (seq != _statusBadgeQuerySeq) return;

                        var psiLog = new System.Diagnostics.ProcessStartInfo("git", "log -1 --format=\"%cd | %s\" --date=format:\"%d.%m.%Y %H:%M\"")
                        {
                            WorkingDirectory = projectPath
                        };
                        psiLog.EnvironmentVariables["GIT_TERMINAL_PROMPT"] = "0";
                        var logRes = await ProcessRunner.RunAsync(psiLog, TimeSpan.FromSeconds(3));
                        string lastCommit = (logRes.ExitCode == 0 && !string.IsNullOrWhiteSpace(logRes.StandardOutput))
                            ? logRes.StandardOutput.Trim()
                            : "Keine Commits vorhanden";

                        if (isGitDirty)
                        {
                            gitTooltip = $"Git-Zentrale · Branch: {branchName}\n⚠️ {uncommittedCount} ungespeicherte Änderung(en)\nLetzter Commit: {lastCommit}\n\nKlick: Git-Seitenleiste öffnen";
                        }
                        else
                        {
                            gitTooltip = $"Git-Zentrale · Branch: {branchName}\n✓ Arbeitsverzeichnis sauber\nLetzter Commit: {lastCommit}\n\nKlick: Git-Seitenleiste öffnen";
                        }
                    }
                    catch (Exception gEx)
                    {
                        gitTooltip = $"Git-Zentrale · Fehler: {gEx.Message}\nKlick: Git-Seitenleiste öffnen";
                    }
                }

                if (seq != _statusBadgeQuerySeq) return;

                // 2. Protokoll-Status
                bool hasProtocol = false;
                bool isProtocolFresh = false;
                string protocolTooltip = "Projekt-Protokoll: docs/protocol.md (Noch nicht angelegt)\n\nKlick: Protokoll-Datei jetzt anlegen";
                if (!string.IsNullOrEmpty(projectPath))
                {
                    string protoFile = Path.Combine(projectPath, "docs", "protocol.md");
                    if (!File.Exists(protoFile)) protoFile = Path.Combine(projectPath, "docs", "protokoll.md");

                    if (File.Exists(protoFile))
                    {
                        hasProtocol = true;
                        var fi = new FileInfo(protoFile);
                        var lastMod = fi.LastWriteTime;
                        isProtocolFresh = (DateTime.Now - lastMod).TotalHours < 24;
                        string freshLabel = isProtocolFresh ? "✓ Heute/kürzlich gepflegt" : "Älterer Stand";
                        protocolTooltip = $"Projekt-Protokoll: docs/protocol.md\n{freshLabel} ({lastMod:dd.MM.yyyy HH:mm} Uhr)\n\nKlick: Öffnet docs/protocol.md im Editor";
                    }
                }

                // 3. Wissensdatenbank-Status
                bool hasKnowledge = false;
                bool isKnowledgeFresh = false;
                string globalKnowledgeDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity-cli", "skills", "knowledge-base", "custom-knowledge");
                int globalDocCount = 0;
                if (Directory.Exists(globalKnowledgeDir))
                {
                    try { globalDocCount = Directory.GetFiles(globalKnowledgeDir, "*.md").Length; } catch { }
                }

                string knowledgeTooltip = $"Wissensdatenbank: docs/knowledge.md (Noch nicht angelegt)\nGlobales Wissen: {globalDocCount} Dokument(e)\n\nKlick: Öffnet oder erstellt docs/knowledge.md";
                if (!string.IsNullOrEmpty(projectPath))
                {
                    string knowFile = Path.Combine(projectPath, "docs", "knowledge.md");
                    if (File.Exists(knowFile))
                    {
                        hasKnowledge = true;
                        var fi = new FileInfo(knowFile);
                        var lastMod = fi.LastWriteTime;
                        isKnowledgeFresh = (DateTime.Now - lastMod).TotalHours < 24;
                        string freshLabel = isKnowledgeFresh ? "✓ Heute/kürzlich gepflegt" : "Älterer Stand";
                        knowledgeTooltip = $"Wissensdatenbank: docs/knowledge.md\n{freshLabel} ({lastMod:dd.MM.yyyy HH:mm} Uhr)\nGlobales Wissen: {globalDocCount} Dokument(e)\n\nKlick: Öffnet docs/knowledge.md im Editor";
                    }
                }

                if (seq != _statusBadgeQuerySeq) return;

                DispatcherQueue?.TryEnqueue(() =>
                {
                    if (seq != _statusBadgeQuerySeq) return;

                    _isGitDirty = isGitDirty;
                    _hasProtocolFile = hasProtocol;
                    _isProtocolFresh = isProtocolFresh;
                    _hasKnowledgeFile = hasKnowledge;
                    _isKnowledgeFresh = isKnowledgeFresh;

                    if (BtnGitStatusBadge != null)
                    {
                        Helpers.TooltipHelper.SetToolTip(BtnGitStatusBadge, gitTooltip);
                    }
                    if (BtnProtocolBadge != null)
                    {
                        Helpers.TooltipHelper.SetToolTip(BtnProtocolBadge, protocolTooltip);
                    }
                    if (BtnKnowledgeBadge != null)
                    {
                        Helpers.TooltipHelper.SetToolTip(BtnKnowledgeBadge, knowledgeTooltip);
                    }

                    if (!_flashGitPending && !_flashProtocolPending && !_flashKnowledgePending)
                    {
                        ApplyBadgeVisuals();
                    }
                });
            }
            finally
            {
                if (lockTaken)
                {
                    try { _statusBadgeGitGate.Release(); } catch { }
                }
            }
        });
    }

    private string GetCurrentProjectPath()
    {
        string selected = GetSelectedProjectName();
            string baseFolder = !string.IsNullOrWhiteSpace(_projectSettings?.BaseFolder)
                ? _projectSettings.BaseFolder
                : ProjectSettingsData.GetDefaultBaseFolder();

        if (string.IsNullOrWhiteSpace(selected) || selected.Contains("Global", StringComparison.OrdinalIgnoreCase) || selected.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            return baseFolder;
        }
        return Path.Combine(baseFolder, selected);
    }



    private void ShowNotice(string title, string message, InfoBarSeverity severity = InfoBarSeverity.Informational)
    {
        if (DispatcherQueue != null && !DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => ShowNotice(title, message, severity));
            return;
        }

        if (UcHeader != null)
        {
            Windows.UI.Color color = severity switch
            {
                InfoBarSeverity.Success => Windows.UI.Color.FromArgb(255, 16, 185, 129),
                InfoBarSeverity.Warning => Windows.UI.Color.FromArgb(255, 245, 158, 11),
                InfoBarSeverity.Error => Windows.UI.Color.FromArgb(255, 239, 68, 68),
                _ => Windows.UI.Color.FromArgb(255, 59, 130, 246)
            };
            UcHeader.ShowNotification(title, message, new SolidColorBrush(color));

            if (_noticeAutoCloseTimer == null)
            {
                _noticeAutoCloseTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
                _noticeAutoCloseTimer.Tick += (s, e) =>
                {
                    _noticeAutoCloseTimer?.Stop();
                    UcHeader?.HideNotification();
                };
            }
            _noticeAutoCloseTimer.Stop();
            _noticeAutoCloseTimer.Start();
        }
    }

    private void BtnCloseHeaderNotice_Click(object sender, RoutedEventArgs e)
    {
        _noticeAutoCloseTimer?.Stop();
        UcHeader?.HideNotification();
    }

    private void ShowMockupNotice(string featureName)
    {
        ShowNotice($"UI-Attrappe: {featureName}", $"Die Funktion '{featureName}' ist im derzeitigen UI-Prototyp noch ein Mockup (Attrappe).", InfoBarSeverity.Informational);
    }
}
