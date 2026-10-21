using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgyCliDashboard.Helpers;

/// <summary>
/// Manages agent self-reflection configurations, SSOT prompts, ignore-rule matching,
/// and native Stop-Hook detection for Antigravity CLI.
/// </summary>
public static class AutoReflectionManager
{
    public static readonly string GlobalPromptTemplatePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".gemini", "antigravity-cli", "hooks", "reflection_prompt.txt");

    private static readonly Encoding s_utf8WithoutBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private static string? _cachedPromptTemplate = null;
    private static DateTime _promptTemplateLastWrite = DateTime.MinValue;
    private static readonly System.Threading.Lock _templateLock = new();

    private const string FallbackPromptTemplate =
        "[SYSTEM-REFLEXION & QUALITÄTS-GATE]\n" +
        "Prüfe alle geänderten Dateien anhand der ermittelten Risikostufe:\n" +
        "{{RISK_DIRECTIVE}}\n" +
        "Geänderte Dateien:\n{{MODIFIED_FILES}}\n" +
        "Stelle sicher, dass der Code warnungs- und fehlerfrei kompiliert, keine Regressionen oder Memory-Leaks einführt und alle Projektregeln einhält.";

    /// <summary>
    /// Liest alle Zeilen einer Datei unter Freigabe für parallele Schreibzugriffe (FileShare.ReadWrite),
    /// um Sharing-Violations bei zeitgleichen Append-Operationen der Antigravity CLI zu verhindern.
    /// </summary>
    public static string[] ReadAllLinesShared(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return Array.Empty<string>();
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(fs, Encoding.UTF8);
            var lines = new List<string>();
            while (reader.ReadLine() is { } line)
            {
                lines.Add(line);
            }
            return lines.ToArray();
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[AutoReflectionManager] ReadAllLinesShared error for {path}: {ex.Message}");
            return Array.Empty<string>();
        }
    }

    /// <summary>
    /// Liest das Ende einer Datei (Standard: letzte 512 KB) unter Freigabe für parallele Schreibzugriffe (FileShare.ReadWrite),
    /// damit große Multi-MB-Transkripte den UI-Thread nicht durch Komplett-Allokationen blockieren.
    /// </summary>
    public static string[] ReadTailLinesShared(string path, int maxBytes = 512 * 1024)
    {
        return AgyCliDashboard.Services.DatabaseService.ReadTailLinesShared(path, maxBytes, includeFirstHeaderLine: false).ToArray();
    }

    private static readonly Regex s_concurrencyRiskRegex = new(
        @"(\block\s*\(|\bSystem\.Threading\.Lock\b|\.EnterScope\s*\(|\bSemaphoreSlim\b|\bMutex\b|\bInterlocked\b|\bTask\.Run\b|\bDispatcherQueue\b|\bThread\b|\basync\s+void\b)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static string NormalizeGitNumstatPath(string rawGitPath)
    {
        if (string.IsNullOrWhiteSpace(rawGitPath)) return string.Empty;
        string p = rawGitPath.Trim().Trim('"');

        // Fall 1: brace rename "pfad/{alt => neu}/datei.cs"
        int braceStart = p.IndexOf('{');
        int braceEnd = p.IndexOf('}', braceStart + 1);
        if (braceStart >= 0 && braceEnd > braceStart)
        {
            string inside = p.Substring(braceStart + 1, braceEnd - braceStart - 1);
            int arrowIdx = inside.IndexOf("=>", StringComparison.Ordinal);
            if (arrowIdx >= 0)
            {
                string newPart = inside.Substring(arrowIdx + 2).Trim();
                p = p.Substring(0, braceStart) + newPart + p.Substring(braceEnd + 1);
            }
        }
        else
        {
            // Fall 2: full rename "alt/datei.cs => neu/datei.cs" oder "alt -> neu"
            int fatArrow = p.IndexOf("=>", StringComparison.Ordinal);
            if (fatArrow >= 0)
            {
                p = p.Substring(fatArrow + 2).Trim();
            }
            else
            {
                int thinArrow = p.IndexOf("->", StringComparison.Ordinal);
                if (thinArrow >= 0)
                {
                    p = p.Substring(thinArrow + 2).Trim();
                }
            }
        }

        return p.Trim('\"', ' ', '\t').Replace('\\', '/');
    }

    public static string GetDeterministicRiskDirective(IEnumerable<string>? files, string? projectCwd = null)
    {
        return GetDeterministicRiskDirective(files?.ToList() ?? (IReadOnlyList<string>)Array.Empty<string>(), projectCwd);
    }

    public static string GetDeterministicRiskDirective(IReadOnlyList<string> modifiedFiles, string? projectCwd = null)
    {
        if (modifiedFiles == null || modifiedFiles.Count == 0)
        {
            return "KEIN CHECK NÖTIG (Stufe 1). Grund: Keine relevanten Dateiänderungen erkannt.";
        }

        var codeExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".cs", ".xaml", ".js", ".ts", ".jsx", ".tsx", ".py", ".rs", ".go", ".cpp", ".c", ".h", ".hpp",
            ".java", ".kt", ".swift", ".ps1", ".psm1", ".sh", ".cmd", ".bat", ".sql", ".razor", ".vue",
            ".css", ".scss", ".less", ".html", ".htm", ".csproj", ".targets", ".props", ".slnx"
        };

        var uiMarkupOnlyExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".xaml", ".css", ".scss", ".less", ".html", ".htm", ".razor", ".vue"
        };

        int codeCount = 0;
        int logicCodeCount = 0;
        bool hasConcurrencyOrSecurityRisk = false;
        var normalizedTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var f in modifiedFiles)
        {
            if (string.IsNullOrWhiteSpace(f)) continue;
            string norm = f.Trim('\"', '\'', ' ', '\t').Replace('\\', '/');
            normalizedTargets.Add(norm);

            string ext = Path.GetExtension(norm);
            if (codeExts.Contains(ext))
            {
                codeCount++;
                if (!uiMarkupOnlyExts.Contains(ext))
                {
                    logicCodeCount++;
                }
            }

            if (norm.Contains("/Services/", StringComparison.OrdinalIgnoreCase) ||
                norm.Contains("/Security/", StringComparison.OrdinalIgnoreCase) ||
                norm.Contains("/.agents/hooks/", StringComparison.OrdinalIgnoreCase) ||
                norm.Contains("/.agents/rules/", StringComparison.OrdinalIgnoreCase))
            {
                if (codeExts.Contains(ext))
                {
                    hasConcurrencyOrSecurityRisk = true;
                }
            }
        }

        // STUFE 1: 0 Quellcode-/UI-Dateien geändert -> IMMER Stufe 1 (unabhängig von der Textzeilen-Anzahl in .md/.json/.txt)
        if (codeCount == 0)
        {
            return "KEIN CHECK NÖTIG (Stufe 1). Grund: Ausschließlich Dokumentations-, Text- oder Konfigurationsdateien geändert (0 Code-/UI-Dateien).";
        }

        int totalChangedLines = 0;
        var matchedInGit = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(projectCwd) && Directory.Exists(projectCwd))
        {
            string numstat = RunGitCommandSafe("diff HEAD --numstat", projectCwd, 800);
            if (string.IsNullOrWhiteSpace(numstat))
            {
                numstat = RunGitCommandSafe("diff --numstat", projectCwd, 800);
            }

            if (!string.IsNullOrWhiteSpace(numstat))
            {
                var lines = numstat.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                foreach (var line in lines)
                {
                    var parts = line.Split('\t');
                    if (parts.Length < 3) continue;

                    string gitPath = NormalizeGitNumstatPath(parts[2]);
                    bool matches = false;
                    foreach (var t in normalizedTargets)
                    {
                        if (string.Equals(t, gitPath, StringComparison.OrdinalIgnoreCase) ||
                            t.EndsWith("/" + gitPath, StringComparison.OrdinalIgnoreCase) ||
                            gitPath.EndsWith("/" + t, StringComparison.OrdinalIgnoreCase))
                        {
                            matches = true;
                            matchedInGit.Add(t);
                        }
                    }

                    if (!matches) continue;

                    if (int.TryParse(parts[0], out int added)) totalChangedLines += added;
                    if (int.TryParse(parts[1], out int deleted)) totalChangedLines += deleted;
                }
            }

            // Concurrency- & Zeilenzählung für neue/untracked Code-Dateien (die noch nicht im Git-Diff stehen)
            foreach (var relOrAbs in normalizedTargets)
            {
                string ext = Path.GetExtension(relOrAbs);
                if (!codeExts.Contains(ext)) continue;

                string fullPath = Path.IsPathRooted(relOrAbs)
                    ? relOrAbs
                    : Path.Combine(projectCwd, relOrAbs.Replace('/', Path.DirectorySeparatorChar));

                if (File.Exists(fullPath))
                {
                    try
                    {
                        string content = File.ReadAllText(fullPath);
                        if (s_concurrencyRiskRegex.IsMatch(content))
                        {
                            hasConcurrencyOrSecurityRisk = true;
                        }
                        if (!matchedInGit.Contains(relOrAbs))
                        {
                            totalChangedLines += content.Split('\n').Length;
                        }
                    }
                    catch { }
                }
            }
        }

        // Sicherheits-Netz: Wenn codeCount > 0 ist, aber totalChangedLines trotzdem 0 blieb (z.B. kein Git-Repo),
        // erzwinge mindestens 15 Zeilen als Schätzwert, damit NIEMALS Stufe 1 bei Code-Änderungen ausgelöst wird.
        if (totalChangedLines <= 0)
        {
            totalChangedLines = codeCount * 15;
        }

        // STUFE 4: Großer Umbau (>= 5 Code-Dateien oder > 150 geänderte Zeilen bei mindestens 1 Code-Datei)
        if (codeCount >= 5 || totalChangedLines > 150)
        {
            return $"PFLICHT-CHECK STUFE 4 (Schwarm-Audit): {codeCount} Code-/UI-Datei(en) und ca. {totalChangedLines} geänderte Zeilen erkannt.";
        }

        // STUFE 3: Mittlere Komplexität, mehrere Logik-Dateien oder Concurrency/Security-Relevanz
        if (hasConcurrencyOrSecurityRisk || logicCodeCount >= 2 || totalChangedLines > 80)
        {
            return $"PFLICHT-CHECK STUFE 3 (Subagenten-Review): {codeCount} Code-/UI-Datei(en) ({totalChangedLines} Zeilen, Concurrency/Kernlogik={hasConcurrencyOrSecurityRisk}).";
        }

        // STUFE 2: Kleine Code-Änderung oder reine UI/Markup-Änderung bis 80 Zeilen
        return $"PFLICHT-CHECK STUFE 2 ( Kompakter Selbst-Check + Build ): {codeCount} Code-/UI-Datei(en) mit ca. {totalChangedLines} geänderten Zeilen.";
    }

    private static string RunGitCommandSafe(string arguments, string workingDirectory, int timeoutMs = 500)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "git",
                Arguments = arguments,
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc == null) return string.Empty;

            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();

            if (!proc.WaitForExit(timeoutMs))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return string.Empty;
            }

            System.Threading.Tasks.Task.WaitAll(new System.Threading.Tasks.Task[] { stdoutTask, stderrTask }, 200);
            return stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// Returns the raw reflection prompt template from disk (SSOT) or built-in fallback.
    /// </summary>
    public static string GetReflectionPromptTemplate()
    {
        lock (_templateLock)
        {
            try
            {
                string? templatePath = null;
                string repoTemplate = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ".agents", "hooks", "reflection_prompt.txt");
                if (File.Exists(repoTemplate))
                {
                    templatePath = repoTemplate;
                }
                else
                {
                    string cwdCandidate = Path.Combine(Directory.GetCurrentDirectory(), ".agents", "hooks", "reflection_prompt.txt");
                    if (File.Exists(cwdCandidate))
                    {
                        templatePath = cwdCandidate;
                    }
                    else if (File.Exists(GlobalPromptTemplatePath))
                    {
                        templatePath = GlobalPromptTemplatePath;
                    }
                }

                if (!string.IsNullOrEmpty(templatePath) && File.Exists(templatePath))
                {
                    var lw = File.GetLastWriteTimeUtc(templatePath);
                    if (_cachedPromptTemplate == null || lw > _promptTemplateLastWrite)
                    {
                        _cachedPromptTemplate = File.ReadAllText(templatePath, Encoding.UTF8);
                        _promptTemplateLastWrite = lw;
                    }
                    if (!string.IsNullOrWhiteSpace(_cachedPromptTemplate))
                    {
                        return _cachedPromptTemplate;
                    }
                }
            }
            catch (Exception ex)
            {
                TelemetryLogger.Log($"[AutoReflectionManager] GetReflectionPromptTemplate error: {ex.Message}");
            }

            return FallbackPromptTemplate;
        }
    }

    /// <summary>
    /// Builds the unified adaptive reflection prompt (Single Source of Truth) across all reflection triggers.
    /// </summary>
    public static string BuildAdaptiveReflectionPrompt(string? modifiedFiles = null, string? projectCwd = null)
    {
        string template = GetReflectionPromptTemplate();
        string filesBlock = string.Empty;
        string riskDirective = string.Empty;
        string fileListStr = string.Empty;

        if (!string.IsNullOrWhiteSpace(modifiedFiles))
        {
            var fileList = modifiedFiles.Split(new[] { ',', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
                                        .Select(f => f.Trim())
                                        .Where(f => !string.IsNullOrEmpty(f))
                                        .Distinct()
                                        .ToList();

            riskDirective = GetDeterministicRiskDirective(fileList, projectCwd);
            fileListStr = string.Join(", ", fileList);
            filesBlock = $"\n\nGeänderte Dateien: {fileListStr}\n{riskDirective}";
        }

        string result = template;
        if (result.Contains("{{RISK_DIRECTIVE}}"))
            result = result.Replace("{{RISK_DIRECTIVE}}", riskDirective);
        if (result.Contains("{{MODIFIED_FILES}}"))
            result = result.Replace("{{MODIFIED_FILES}}", fileListStr);
        if (result.Contains("{MODIFIED_FILES_BLOCK}"))
            result = result.Replace("{MODIFIED_FILES_BLOCK}", filesBlock);

        return result;
    }


    /// <summary>
    /// Scans the latest turn in the transcript for modified files (ignoring documentation and tracking files).
    /// Returns a comma-separated list of relative file paths.
    /// </summary>
    public static string? GetModifiedFilesFromTranscript(string? transcriptPath, string? projectCwd = null)
    {
        return GetModifiedFilesFromTranscriptCore(transcriptPath, projectCwd, out _);
    }

    private static string? GetModifiedFilesFromTranscriptCore(string? transcriptPath, string? projectCwd, out DateTime? lastUserInputUtc)
    {
        lastUserInputUtc = null;
        if (string.IsNullOrWhiteSpace(transcriptPath) || !File.Exists(transcriptPath))
            return null;

        try
        {
            var lines = ReadTailLinesShared(transcriptPath);
            if (lines.Length == 0) return null;

            int lastUserIdx = -1;
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                var line = lines[i];
                if (string.IsNullOrWhiteSpace(line)) continue;
                if (line.Contains("\"type\":\"USER_INPUT\"") || line.Contains("\"type\": \"USER_INPUT\"") ||
                    (line.Contains("\"type\":\"SYSTEM_MESSAGE\"") && line.Contains("Stop hook blocked termination")))
                {
                    lastUserIdx = i;
                    try
                    {
                        using var uDoc = JsonDocument.Parse(line);
                        if (uDoc.RootElement.TryGetProperty("created_at", out var cat) && cat.GetString() is string catStr &&
                            DateTime.TryParse(catStr, out var dt))
                        {
                            lastUserInputUtc = dt.ToUniversalTime();
                        }
                    }
                    catch { }
                    break;
                }
            }

            if (lastUserIdx < 0) return null;

            var modTools = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "replace_file_content", "multi_replace_file_content", "write_to_file",
                "write_file", "new_empty_file", "create_file", "edit_file",
                "apply_patch", "patch_file_content", "save_file", "delete_file",
                "remove_file", "append_file", "append_to_file", "insert_file_content"
            };

            var modifiedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (int i = lastUserIdx; i < lines.Length; i++)
            {
                var line = lines[i];
                if (string.IsNullOrWhiteSpace(line)) continue;

                bool hasModTool = false;
                foreach (var mt in modTools)
                {
                    if (line.IndexOf(mt, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        hasModTool = true;
                        break;
                    }
                }
                if (!hasModTool) continue;

                try
                {
                    using var doc = JsonDocument.Parse(line);
                    // Überspringe fehlerhafte Schritte
                    if (doc.RootElement.TryGetProperty("status", out var statusProp) &&
                        statusProp.GetString()?.Equals("ERROR", StringComparison.OrdinalIgnoreCase) == true)
                    {
                        continue;
                    }

                    if (doc.RootElement.TryGetProperty("tool_calls", out var toolCalls) && toolCalls.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var tc in toolCalls.EnumerateArray())
                        {
                            if (tc.TryGetProperty("name", out var nameProp) && modTools.Contains(nameProp.GetString() ?? "") &&
                                tc.TryGetProperty("args", out var argsProp) && argsProp.ValueKind == JsonValueKind.Object)
                            {
                                string? fPath = null;
                                foreach (var prop in argsProp.EnumerateObject())
                                {
                                    if (prop.Name.Equals("TargetFile", StringComparison.OrdinalIgnoreCase) ||
                                        prop.Name.Equals("TargetFilePath", StringComparison.OrdinalIgnoreCase) ||
                                        prop.Name.Equals("path", StringComparison.OrdinalIgnoreCase) ||
                                        prop.Name.Equals("filePath", StringComparison.OrdinalIgnoreCase) ||
                                        prop.Name.Equals("file", StringComparison.OrdinalIgnoreCase) ||
                                        prop.Name.Equals("AbsolutePath", StringComparison.OrdinalIgnoreCase) ||
                                        prop.Name.Equals("destination", StringComparison.OrdinalIgnoreCase) ||
                                        prop.Name.Equals("file_path", StringComparison.OrdinalIgnoreCase) ||
                                        prop.Name.Equals("target_file", StringComparison.OrdinalIgnoreCase) ||
                                        prop.Name.Equals("target_file_path", StringComparison.OrdinalIgnoreCase) ||
                                        prop.Name.Equals("absolute_path", StringComparison.OrdinalIgnoreCase))
                                    {
                                        fPath = prop.Value.GetString();
                                        if (!string.IsNullOrWhiteSpace(fPath)) break;
                                    }
                                }

                                if (!string.IsNullOrWhiteSpace(fPath))
                                {
                                    string cleanPath = fPath.Trim('\"', '\'', ' ');
                                    if (!IsIgnoredFile(cleanPath, projectCwd))
                                    {
                                        string relPath = cleanPath;
                                        if (!string.IsNullOrWhiteSpace(projectCwd))
                                        {
                                            string normClean = cleanPath.Replace('\\', '/');
                                            string normWork = projectCwd.Replace('\\', '/').TrimEnd('/') + '/';
                                            if (normClean.StartsWith(normWork, StringComparison.OrdinalIgnoreCase))
                                            {
                                                relPath = normClean.Substring(normWork.Length);
                                            }
                                            else if (!Path.IsPathRooted(cleanPath))
                                            {
                                                relPath = cleanPath.Replace('\\', '/');
                                            }
                                            else
                                            {
                                                relPath = Path.GetFileName(cleanPath);
                                            }
                                        }
                                        else
                                        {
                                            relPath = Path.GetFileName(cleanPath);
                                        }
                                        modifiedFiles.Add(relPath.Replace('\\', '/'));
                                    }
                                }
                            }
                        }
                    }
                }
                catch { }
            }

            if (modifiedFiles.Count > 0)
            {
                return string.Join(", ", modifiedFiles);
            }
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[AutoReflectionManager] GetModifiedFilesFromTranscript error: {ex.Message}");
        }

        return null;
    }

    /// <summary>
    /// Gets recent modified files for a session, checking the transcript first and falling back to uncommitted git files.
    /// </summary>
    public static string? GetRecentModifiedFiles(string? transcriptPath, string? projectCwd)
    {
        var fromTranscript = GetModifiedFilesFromTranscriptCore(transcriptPath, projectCwd, out DateTime? lastUserInputUtc);
        if (!string.IsNullOrWhiteSpace(fromTranscript))
            return fromTranscript;

        if (!string.IsNullOrWhiteSpace(projectCwd) && Directory.Exists(projectCwd))
        {
            try
            {
                string gitDir = Path.Combine(projectCwd, ".git");
                if (Directory.Exists(gitDir))
                {
                    string output = RunGitCommandSafe("-c core.quotepath=false status --porcelain", projectCwd, 1000);
                    if (!string.IsNullOrWhiteSpace(output))
                    {
                        var gitFiles = new List<string>();
                        foreach (var rawLine in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            if (rawLine.Length > 3)
                            {
                                string file = rawLine.Substring(3).Trim('\"', '\'', ' ').Replace('\\', '/');
                                if (file.Contains(" -> "))
                                {
                                    var arrowParts = file.Split(new[] { " -> " }, StringSplitOptions.RemoveEmptyEntries);
                                    if (arrowParts.Length > 1) file = arrowParts[1].Trim('\"', '\'', ' ');
                                }

                                if (!IsIgnoredFile(file, projectCwd))
                                {
                                    string fullPath = Path.Combine(projectCwd, file);
                                    if (File.Exists(fullPath))
                                    {
                                        var lastWrite = File.GetLastWriteTimeUtc(fullPath);
                                        if (lastUserInputUtc != null && lastWrite >= lastUserInputUtc.Value)
                                        {
                                            gitFiles.Add(file);
                                        }
                                        else if (lastUserInputUtc == null && (DateTime.UtcNow - lastWrite).TotalSeconds <= 30)
                                        {
                                            gitFiles.Add(file);
                                        }
                                    }
                                }
                            }
                        }
                        if (gitFiles.Count > 0)
                        {
                            return string.Join(", ", gitFiles.Distinct());
                        }
                    }
                }
            }
            catch { }
        }

        return null;
    }

    public class ReflectionIgnoreConfig
    {
        public List<string> IgnoredFiles { get; set; } = new();
        public List<string> IgnoredPaths { get; set; } = new();
    }

    public static readonly string GlobalIgnoreFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".gemini", "antigravity-cli", "reflection_ignore.json");

    public static readonly string GlobalHookScriptPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".gemini", "antigravity-cli", "hooks", "auto_reflection.ps1");

    public static readonly string GlobalHooksConfigPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".gemini", "config", "hooks.json");

    public static readonly string AntigravityHooksConfigPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".gemini", "antigravity-cli", "hooks.json");

    private static DateTime _globalIgnoreLastWrite = DateTime.MinValue;
    private static ReflectionIgnoreConfig _cachedGlobalConfig = new();
    private static readonly System.Threading.Lock _globalConfigLock = new();

    public static void EnsureGlobalIgnoreFileExists()
    {
        try
        {
            if (!File.Exists(GlobalIgnoreFilePath))
            {
                string? dir = Path.GetDirectoryName(GlobalIgnoreFilePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var template = new
                {
                    description = "Zusätzliche globale Dateien und Pfade, die die Auto-Reflexion nicht als Code-Änderungen werten soll.",
                    ignoredFiles = new[]
                    {
                        "error-tracker.json",
                        "error_tracker.json",
                        "fehlerhistorie.md"
                    },
                    ignoredPaths = new[]
                    {
                        "docs/bugs/",
                        "docs/error-reports/",
                        "docs/error-tracker/"
                    }
                };

                string json = JsonSerializer.Serialize(template, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(GlobalIgnoreFilePath, json, s_utf8WithoutBom);
            }

            EnsureGlobalHookConfigured();
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[AutoReflectionManager] EnsureGlobalIgnoreFileExists error: {ex.Message}");
        }
    }

    public static void EnsureProjectIgnoreFileExists(string? projectCwd)
    {
        if (string.IsNullOrWhiteSpace(projectCwd) || !Directory.Exists(projectCwd)) return;
        try
        {
            string ignoreFile = Path.Combine(projectCwd, ".reflectionignore");
            if (!File.Exists(ignoreFile))
            {
                string defaultContent =
                    "# .reflectionignore - Dateien und Ordner, die keinen Auto-Reflexions-Check auslösen\n" +
                    "docs/bugs/\n" +
                    "docs/error-reports/\n" +
                    "docs/error-tracker/\n" +
                    "_archive/\n" +
                    "scripts/test_runner.py\n" +
                    "*.log\n" +
                    "*.lock\n" +
                    "*.tmp\n";
                File.WriteAllText(ignoreFile, defaultContent, s_utf8WithoutBom);
            }
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[AutoReflectionManager] EnsureProjectIgnoreFileExists error: {ex.Message}");
        }
    }

    private static ReflectionIgnoreConfig GetGlobalIgnoreConfig()
    {
        try
        {
            if (!File.Exists(GlobalIgnoreFilePath))
            {
                return _cachedGlobalConfig;
            }

            var lastWrite = File.GetLastWriteTimeUtc(GlobalIgnoreFilePath);
            if (lastWrite != _globalIgnoreLastWrite)
            {
                lock (_globalConfigLock)
                {
                    if (lastWrite != _globalIgnoreLastWrite)
                    {
                        string json = File.ReadAllText(GlobalIgnoreFilePath);
                        using var doc = JsonDocument.Parse(json);
                        var cfg = new ReflectionIgnoreConfig();

                        if (doc.RootElement.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var item in doc.RootElement.EnumerateArray())
                            {
                                string? s = item.GetString();
                                if (!string.IsNullOrWhiteSpace(s))
                                {
                                    if (s.Contains('/') || s.Contains('\\') || s.Contains('*'))
                                        cfg.IgnoredPaths.Add(s.Trim());
                                    else
                                        cfg.IgnoredFiles.Add(s.Trim());
                                }
                            }
                        }
                        else if (doc.RootElement.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var prop in doc.RootElement.EnumerateObject())
                            {
                                if (prop.Name.Equals("ignoredFiles", StringComparison.OrdinalIgnoreCase) ||
                                    prop.Name.Equals("ignoredFileNames", StringComparison.OrdinalIgnoreCase) ||
                                    prop.Name.Equals("files", StringComparison.OrdinalIgnoreCase))
                                {
                                    if (prop.Value.ValueKind == JsonValueKind.Array)
                                    {
                                        foreach (var item in prop.Value.EnumerateArray())
                                        {
                                            string? s = item.GetString();
                                            if (!string.IsNullOrWhiteSpace(s)) cfg.IgnoredFiles.Add(s.Trim());
                                        }
                                    }
                                }
                                else if (prop.Name.Equals("ignoredPaths", StringComparison.OrdinalIgnoreCase) ||
                                         prop.Name.Equals("ignoredPathKeywords", StringComparison.OrdinalIgnoreCase) ||
                                         prop.Name.Equals("paths", StringComparison.OrdinalIgnoreCase))
                                {
                                    if (prop.Value.ValueKind == JsonValueKind.Array)
                                    {
                                        foreach (var item in prop.Value.EnumerateArray())
                                        {
                                            string? s = item.GetString();
                                            if (!string.IsNullOrWhiteSpace(s)) cfg.IgnoredPaths.Add(s.Trim());
                                        }
                                    }
                                }
                            }
                        }

                        _cachedGlobalConfig = cfg;
                        _globalIgnoreLastWrite = lastWrite;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[AutoReflectionManager] Error loading global ignore config: {ex.Message}");
        }

        return _cachedGlobalConfig;
    }

    private static readonly HashSet<string> IgnoredFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "protocol.md",
        "knowledge.md",
        "coordination.json",
        "knowledge_buffer.md",
        "TODO.md",
        "NOTES.md",
        "CHANGELOG.md",
        "changelog.json",
        "version.json",
        "versions.json",
        "update_status.json",
        "telemetry.json",
        "walkthrough.md",
        "implementation_plan.md",
        "plan.md",
        "analysis_results.md",
        "research_notes.md",
        "experiment_results.md",
        "reports.json",
        "report.json",
        "bugs.json",
        "bug_reports.json",
        "error-tracker.json",
        "error_tracker.json",
        "fehlerhistorie.md"
    };

    private static readonly string[] IgnoredPathKeywords = new[]
    {
        "/custom-knowledge/",
        "/.lock/",
        "/.log/",
        "/.agents/orchestrator/",
        "/.agents/sentinel/",
        "/.agents/auditor_",
        "/.agents/challenger_",
        "/.agents/explorer_",
        "/.agents/reviewer_",
        "/.agents/worker_",
        "/docs/bugs/",
        "/docs/error-reports/",
        "/docs/error-tracker/"
    };

    public static bool IsIgnoredFile(string rawPath, string? projectCwd = null)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return true;

        string normalized = rawPath.Trim('\"', '\'', ' ', '\t').Replace('\\', '/');
        string fileName = Path.GetFileName(normalized);

        // 0. Explizite Negation (!pattern) in projektlokaler .reflectionignore hat höchsten Vorrang
        if (!string.IsNullOrWhiteSpace(projectCwd) && IgnoreRuleMatcher.IsReflectionRuleNegated(projectCwd, normalized))
            return false;

        // 1. Projektlokale .reflectionignore über zentrale IgnoreRuleMatcher-Engine (Single Source of Truth)
        if (!string.IsNullOrWhiteSpace(projectCwd) && IgnoreRuleMatcher.IsReflectionRuleIgnored(projectCwd, normalized))
            return true;

        // 2. Hardcoded Ignored File Names
        if (IgnoredFileNames.Contains(fileName))
            return true;

        // 3. Global custom ignored file names
        var globalCfg = GetGlobalIgnoreConfig();
        if (globalCfg.IgnoredFiles.Contains(fileName, StringComparer.OrdinalIgnoreCase))
            return true;

        // 4. Gezielte Ignorierung aller Plan-Markdown-Dateien
        if (fileName.EndsWith(".md", StringComparison.OrdinalIgnoreCase) || fileName.EndsWith(".markdown", StringComparison.OrdinalIgnoreCase))
        {
            if (fileName.EndsWith("plan.md", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith("plan.markdown", StringComparison.OrdinalIgnoreCase) ||
                fileName.StartsWith("plan_", StringComparison.OrdinalIgnoreCase) ||
                fileName.StartsWith("plan-", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (fileName.EndsWith(".lock", StringComparison.OrdinalIgnoreCase) ||
            fileName.EndsWith(".log", StringComparison.OrdinalIgnoreCase) ||
            fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
            return true;

        // 5. Gezielte Ignorierung interner Antigravity-Brain/Log-Pfade
        string slashNorm = normalized.StartsWith('/') ? normalized : "/" + normalized;
        if (slashNorm.Contains("/.gemini/antigravity-cli/brain/", StringComparison.OrdinalIgnoreCase) ||
            slashNorm.Contains("/.system_generated/", StringComparison.OrdinalIgnoreCase) ||
            slashNorm.Contains("/brain/scratch/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // 6. Hardcoded Ignored Path Keywords (sauber verankert mit führendem '/')
        foreach (var keyword in IgnoredPathKeywords)
        {
            if (slashNorm.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
        }

        // 7. Global custom ignored path patterns
        foreach (var p in globalCfg.IgnoredPaths)
        {
            if (MatchesPathPattern(normalized, fileName, p))
                return true;
        }

        return false;
    }

    private static bool MatchesPathPattern(string normalizedPath, string fileName, string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern)) return false;
        string cleanP = pattern.Trim().Replace('\\', '/').TrimStart('/');
        if (cleanP.Contains('*'))
        {
            string rx = Regex.Escape(cleanP)
                .Replace(@"\*\*/", @"(?:.*/)?")
                .Replace(@"/\*\*", @"(?:/.*)?")
                .Replace(@"\*\*", @".*")
                .Replace(@"\*", @"[^/]*")
                .Replace(@"\?", @"[^/]");
            string regexPattern = "(?:^|/)" + rx + "$";
            return Regex.IsMatch(normalizedPath, regexPattern, RegexOptions.IgnoreCase) ||
                   Regex.IsMatch(fileName, regexPattern, RegexOptions.IgnoreCase);
        }
        string anchored = cleanP.TrimEnd('/');
        return normalizedPath.Equals(anchored, StringComparison.OrdinalIgnoreCase) ||
               normalizedPath.StartsWith(anchored + "/", StringComparison.OrdinalIgnoreCase) ||
               normalizedPath.Contains("/" + anchored + "/", StringComparison.OrdinalIgnoreCase) ||
               normalizedPath.EndsWith("/" + anchored, StringComparison.OrdinalIgnoreCase) ||
               fileName.Equals(anchored, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Ensures that the specified project has a local .agents/hooks.json configuring the auto-reflection hook.
    /// This provides highest-priority, project-isolated hook execution for any workspace opened in the Dashboard.
    /// </summary>
    public static void EnsureProjectHookConfigured(string? projectCwd)
    {
        if (string.IsNullOrWhiteSpace(projectCwd) || !Directory.Exists(projectCwd)) return;
        try
        {
            string agentsDir = Path.Combine(projectCwd, ".agents");
            if (!Directory.Exists(agentsDir))
            {
                Directory.CreateDirectory(agentsDir);
            }

            string projectHooksPath = Path.Combine(agentsDir, "hooks.json");
            EnsureHookInConfigFile(projectHooksPath);
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[AutoReflectionManager] EnsureProjectHookConfigured ({projectCwd}) error: {ex.Message}");
        }
    }

    /// <summary>
    /// Ensures that the global auto-reflection hook script and hooks.json files are installed and up-to-date.
    /// This guarantees auto-reflection works automatically across all projects and workspaces.
    /// </summary>
    public static void EnsureGlobalHookConfigured()
    {
        try
        {
            string? hooksDir = Path.GetDirectoryName(GlobalHookScriptPath);
            if (!string.IsNullOrEmpty(hooksDir) && !Directory.Exists(hooksDir))
            {
                Directory.CreateDirectory(hooksDir);
            }

            string repoScriptPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ".agents", "hooks", "auto_reflection.ps1");
            if (!File.Exists(repoScriptPath))
            {
                string? candidate = Path.Combine(Directory.GetCurrentDirectory(), ".agents", "hooks", "auto_reflection.ps1");
                if (File.Exists(candidate)) repoScriptPath = candidate;
            }

            if (File.Exists(repoScriptPath))
            {
                if (!File.Exists(GlobalHookScriptPath) ||
                    File.GetLastWriteTimeUtc(repoScriptPath) > File.GetLastWriteTimeUtc(GlobalHookScriptPath))
                {
                    string scriptContent = File.ReadAllText(repoScriptPath, Encoding.UTF8);
                    File.WriteAllText(GlobalHookScriptPath, scriptContent, s_utf8WithoutBom);
                    TelemetryLogger.Log("[AutoReflectionManager] Global hook script updated from repository.");
                }
            }

            // Sync prompt template to global hooks dir
            string repoTemplatePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ".agents", "hooks", "reflection_prompt.txt");
            if (!File.Exists(repoTemplatePath))
            {
                string? candidate = Path.Combine(Directory.GetCurrentDirectory(), ".agents", "hooks", "reflection_prompt.txt");
                if (File.Exists(candidate)) repoTemplatePath = candidate;
            }

            if (File.Exists(repoTemplatePath))
            {
                if (!File.Exists(GlobalPromptTemplatePath) ||
                    File.GetLastWriteTimeUtc(repoTemplatePath) > File.GetLastWriteTimeUtc(GlobalPromptTemplatePath))
                {
                    string templateContent = File.ReadAllText(repoTemplatePath, Encoding.UTF8);
                    File.WriteAllText(GlobalPromptTemplatePath, templateContent, s_utf8WithoutBom);
                    TelemetryLogger.Log("[AutoReflectionManager] Global prompt template updated from repository.");
                }
            }

            EnsureHookInConfigFile(GlobalHooksConfigPath);
            EnsureHookInConfigFile(AntigravityHooksConfigPath);
            SanitizeAllKnownHooksFiles();
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[AutoReflectionManager] EnsureGlobalHookConfigured error: {ex.Message}");
        }
    }

    public static string GetShellHookCommand() => GetShellHookCommand(GlobalHookScriptPath);

    public static string GetShellHookCommand(string scriptPath)
    {
        if (string.IsNullOrWhiteSpace(scriptPath)) return string.Empty;
        string cleanPath = scriptPath.Trim().Trim('"').Replace('\\', '/');
        if (cleanPath.EndsWith(".js", StringComparison.OrdinalIgnoreCase))
        {
            return $"node \"{cleanPath}\"";
        }

        bool hasPwsh = false;
        try
        {
            string? pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (pathEnv != null)
            {
                foreach (var p in pathEnv.Split(Path.PathSeparator))
                {
                    if (File.Exists(Path.Combine(p, "pwsh.exe")) || File.Exists(Path.Combine(p, "pwsh")))
                    {
                        hasPwsh = true;
                        break;
                    }
                }
            }
        }
        catch { }

        string shell = hasPwsh ? "pwsh" : "powershell";
        return $"{shell} -NoProfile -ExecutionPolicy Bypass -File \"{cleanPath}\"";
    }

    private static bool HasUtf8Bom(string filePath)
    {
        try
        {
            if (!File.Exists(filePath)) return false;
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Span<byte> header = stackalloc byte[3];
            int read = fs.Read(header);
            return read == 3 && header[0] == 0xEF && header[1] == 0xBB && header[2] == 0xBF;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Entfernt die UTF-8 BOM (0xEF 0xBB 0xBF) aus allen globalen und projektlokalen hooks.json-Dateien,
    /// da der Go-JSON-Parser in agy.exe an der BOM mit 'invalid character \ufeff' scheitert.
    /// </summary>
    public static void SanitizeAllKnownHooksFiles()
    {
        try
        {
            EnsureHookInConfigFile(GlobalHooksConfigPath);
            EnsureHookInConfigFile(AntigravityHooksConfigPath);

            string projectsRoot = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", ".."));
            if (!Directory.Exists(projectsRoot))
            {
                projectsRoot = Directory.GetParent(Directory.GetCurrentDirectory())?.FullName ?? string.Empty;
            }
            if (Directory.Exists(projectsRoot))
            {
                foreach (var dir in Directory.EnumerateDirectories(projectsRoot))
                {
                    string hooksPath = Path.Combine(dir, ".agents", "hooks.json");
                    if (File.Exists(hooksPath) && HasUtf8Bom(hooksPath))
                    {
                        EnsureHookInConfigFile(hooksPath);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[AutoReflectionManager] SanitizeAllKnownHooksFiles error: {ex.Message}");
        }
    }

    private static void EnsureHookInConfigFile(string configFilePath, string? hookScriptPath = null)
    {
        try
        {
            string actualScript = string.IsNullOrWhiteSpace(hookScriptPath) ? GlobalHookScriptPath : hookScriptPath;
            string? dir = Path.GetDirectoryName(configFilePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string expectedCmd = GetShellHookCommand(actualScript);
            string normalizedScript = actualScript.Trim().Trim('"').Replace('\\', '/');

            if (!File.Exists(configFilePath))
            {
                var root = new Dictionary<string, object>
                {
                    ["auto-reflection-gate"] = new Dictionary<string, object>
                    {
                        ["Stop"] = new[]
                        {
                            new Dictionary<string, object>
                            {
                                ["type"] = "command",
                                ["command"] = expectedCmd,
                                ["timeout"] = 15
                            }
                        }
                    }
                };

                string json = JsonSerializer.Serialize(root, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(configFilePath, json, s_utf8WithoutBom);
                TelemetryLogger.Log($"[AutoReflectionManager] Created hooks config: {configFilePath}");
            }
            else
            {
                string existing = File.ReadAllText(configFilePath);
                bool needsUpdate = false;
                if (HasUtf8Bom(configFilePath)) needsUpdate = true;

                string escapedCmd = expectedCmd.Replace("\"", "\\\"");

                if (!existing.Contains("auto-reflection", StringComparison.OrdinalIgnoreCase) &&
                    !existing.Contains("auto_reflection", StringComparison.OrdinalIgnoreCase))
                {
                    needsUpdate = true;
                }
                else
                {
                    var existingHooks = new List<string>();
                    try
                    {
                        using var doc = JsonDocument.Parse(existing);
                        if (doc.RootElement.TryGetProperty("auto-reflection-gate", out var gate) &&
                            gate.TryGetProperty("Stop", out var stopArray) &&
                            stopArray.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var item in stopArray.EnumerateArray())
                            {
                                if (item.TryGetProperty("command", out var cmdProp))
                                {
                                    existingHooks.Add(cmdProp.GetString() ?? string.Empty);
                                }
                            }
                        }
                    }
                    catch { }

                    bool alreadyRegistered = existingHooks.Any(cmd =>
                        !string.IsNullOrWhiteSpace(cmd) &&
                        cmd.Replace('\\', '/').Contains(normalizedScript, StringComparison.OrdinalIgnoreCase));

                    if (!alreadyRegistered ||
                        (!existing.Contains(expectedCmd, StringComparison.OrdinalIgnoreCase) &&
                         !existing.Contains(escapedCmd, StringComparison.OrdinalIgnoreCase)))
                    {
                        needsUpdate = true;
                    }
                }

                if (needsUpdate)
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(existing);
                        var dict = new Dictionary<string, object>();
                        foreach (var prop in doc.RootElement.EnumerateObject())
                        {
                            dict[prop.Name] = JsonSerializer.Deserialize<object>(prop.Value.GetRawText())!;
                        }

                        dict["auto-reflection-gate"] = new Dictionary<string, object>
                        {
                            ["Stop"] = new[]
                            {
                                new Dictionary<string, object>
                                {
                                    ["type"] = "command",
                                    ["command"] = expectedCmd,
                                    ["timeout"] = 15
                                }
                            }
                        };

                        string mergedJson = JsonSerializer.Serialize(dict, new JsonSerializerOptions { WriteIndented = true });
                        File.WriteAllText(configFilePath, mergedJson, s_utf8WithoutBom);
                        TelemetryLogger.Log($"[AutoReflectionManager] Updated auto-reflection-gate in {configFilePath}");
                    }
                    catch (Exception ex)
                    {
                        TelemetryLogger.Log($"[AutoReflectionManager] Failed to update {configFilePath}: {ex.Message}");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[AutoReflectionManager] EnsureHookInConfigFile ({configFilePath}) error: {ex.Message}");
        }
    }
}

