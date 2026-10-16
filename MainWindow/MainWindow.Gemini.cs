using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace AgyCliDashboard;

public sealed partial class MainWindow : Window
{
    private string? _currentGeminiProjectPath;
    private string? _currentGeminiProjectName;
    private bool _currentGeminiIsGlobal;

    private void InitGeminiSidebar()
    {
        if (UcGeminiSidebar != null)
        {
            UcGeminiSidebar.InjectProjectRequested += UcGeminiSidebar_InjectProjectRequested;
            UcGeminiSidebar.InjectFileRequested += UcGeminiSidebar_InjectFileRequested;
            UcGeminiSidebar.InjectGitDiffRequested += UcGeminiSidebar_InjectGitDiffRequested;
            UcGeminiSidebar.ExpandSplitRequested += UcGeminiSidebar_ExpandSplitRequested;
        }
    }

    public void DisposeGeminiSidebar()
    {
        if (UcGeminiSidebar != null)
        {
            UcGeminiSidebar.InjectProjectRequested -= UcGeminiSidebar_InjectProjectRequested;
            UcGeminiSidebar.InjectFileRequested -= UcGeminiSidebar_InjectFileRequested;
            UcGeminiSidebar.InjectGitDiffRequested -= UcGeminiSidebar_InjectGitDiffRequested;
            UcGeminiSidebar.ExpandSplitRequested -= UcGeminiSidebar_ExpandSplitRequested;
            UcGeminiSidebar.Dispose();
        }
    }

    public void UpdateGeminiTab(bool isGlobal, string projectPath, string projectName)
    {
        try
        {
            _currentGeminiIsGlobal = isGlobal;
            _currentGeminiProjectPath = projectPath;
            _currentGeminiProjectName = !string.IsNullOrWhiteSpace(projectName) ? projectName : "Global";

            UcGeminiSidebar?.SetProjectBadge(_currentGeminiProjectName);

            if (UcGeminiSidebar?.Visibility == Visibility.Visible)
            {
                _ = UcGeminiSidebar.EnsureInitializedAsync();
            }
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[GeminiTab] UpdateGeminiTab error: {ex.Message}");
        }
    }

    private async void UcGeminiSidebar_InjectProjectRequested(object? sender, EventArgs e)
    {
        try
        {
            string projPath = _currentGeminiProjectPath ?? string.Empty;
            string projName = _currentGeminiProjectName ?? "Global";

            if (string.IsNullOrWhiteSpace(projPath) || !Directory.Exists(projPath))
            {
                var focus = GetActiveTerminalProjectFocus();
                if (!string.IsNullOrWhiteSpace(focus.ProjectPath) && Directory.Exists(focus.ProjectPath))
                {
                    projPath = focus.ProjectPath;
                    projName = focus.ProjectName ?? Path.GetFileName(projPath);
                }
            }

            if (string.IsNullOrWhiteSpace(projPath) || !Directory.Exists(projPath))
            {
                UcGeminiSidebar?.ShowStatusMessage("Kein Projektpfad gefunden");
                return;
            }

            var sb = new StringBuilder();
            sb.AppendLine($"# Projekt-Kontext: {projName}");
            sb.AppendLine($"Pfad: `{projPath}`");
            sb.AppendLine();

            // 1. Verzeichnisstruktur (Top 2 Ebenen, exklusive Caches)
            sb.AppendLine("## Projekt-Struktur:");
            sb.AppendLine("```text");
            try
            {
                var topDirs = Directory.GetDirectories(projPath)
                    .Select(Path.GetFileName)
                    .Where(d => !string.IsNullOrEmpty(d) && !d.StartsWith(".") && d != "bin" && d != "obj" && d != "node_modules" && d != "_archive")
                    .Take(15);
                foreach (var d in topDirs)
                {
                    sb.AppendLine($"📁 {d}/");
                }

                var topFiles = Directory.GetFiles(projPath)
                    .Select(Path.GetFileName)
                    .Where(f => !string.IsNullOrEmpty(f) && !f.StartsWith(".") && !f.EndsWith(".exe") && !f.EndsWith(".dll"))
                    .Take(20);
                foreach (var f in topFiles)
                {
                    sb.AppendLine($"📄 {f}");
                }
            }
            catch { }
            sb.AppendLine("```");
            sb.AppendLine();

            // 2. GEMINI.md oder TODO.md anhängen falls vorhanden (kompakt)
            string geminiMd = Path.Combine(projPath, "GEMINI.md");
            if (File.Exists(geminiMd))
            {
                try
                {
                    string content = await File.ReadAllTextAsync(geminiMd);
                    if (content.Length > 2500) content = content.Substring(0, 2500) + "\n... [gekürzt]";
                    sb.AppendLine("## GEMINI.md (Auszug):");
                    sb.AppendLine("```markdown");
                    sb.AppendLine(content.Trim());
                    sb.AppendLine("```");
                    sb.AppendLine();
                }
                catch { }
            }

            string todoMd = Path.Combine(projPath, "TODO.md");
            if (File.Exists(todoMd))
            {
                try
                {
                    string content = await File.ReadAllTextAsync(todoMd);
                    if (content.Length > 1500) content = content.Substring(0, 1500) + "\n... [gekürzt]";
                    sb.AppendLine("## TODO.md (Auszug):");
                    sb.AppendLine("```markdown");
                    sb.AppendLine(content.Trim());
                    sb.AppendLine("```");
                    sb.AppendLine();
                }
                catch { }
            }

            sb.AppendLine("Bitte nimm diesen Projekt-Kontext als Grundlage für unsere nächsten Schritte.");

            if (UcGeminiSidebar != null)
            {
                await UcGeminiSidebar.InjectPromptTextAsync(sb.ToString());
            }
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[GeminiTab] InjectProject error: {ex.Message}");
            UcGeminiSidebar?.ShowStatusMessage("Fehler beim Erfassen des Kontexts");
        }
    }

    private async void UcGeminiSidebar_InjectFileRequested(object? sender, EventArgs e)
    {
        try
        {
            string? targetFile = null;

            // 1. Wenn aktuell eine Datei im Editor offen ist, fragen bzw. direkt nutzen
            if (!string.IsNullOrEmpty(_currentEditingFilePath) && File.Exists(_currentEditingFilePath))
            {
                targetFile = _currentEditingFilePath;
            }
            else
            {
                // FilePicker öffnen
                var picker = new Windows.Storage.Pickers.FileOpenPicker();
                picker.FileTypeFilter.Add("*");
                IntPtr hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);

                var file = await picker.PickSingleFileAsync();
                if (file != null)
                {
                    targetFile = file.Path;
                }
            }

            if (string.IsNullOrEmpty(targetFile) || !File.Exists(targetFile))
            {
                return;
            }

            var fi = new FileInfo(targetFile);
            if (fi.Length > 2_000_000)
            {
                UcGeminiSidebar?.ShowStatusMessage("Datei zu groß (> 2 MB)");
                return;
            }

            string fileName = Path.GetFileName(targetFile);
            string content = await File.ReadAllTextAsync(targetFile);
            if (content.Length > 30000)
            {
                content = content.Substring(0, 30000) + "\n\n... [Datei zu groß für Chat-Injektion gekürzt]";
            }

            string ext = Path.GetExtension(targetFile).TrimStart('.').ToLowerInvariant();
            string codeLang = ext switch
            {
                "cs" => "csharp",
                "js" => "javascript",
                "ts" => "typescript",
                "json" => "json",
                "xml" or "xaml" => "xml",
                "md" => "markdown",
                "ps1" => "powershell",
                "py" => "python",
                _ => ext
            };

            var sb = new StringBuilder();
            sb.AppendLine($"# Datei-Kontext: {fileName}");
            sb.AppendLine($"Pfad: `{targetFile}`");
            sb.AppendLine();
            sb.AppendLine($"```{codeLang}");
            sb.AppendLine(content);
            sb.AppendLine("```");

            if (UcGeminiSidebar != null)
            {
                await UcGeminiSidebar.InjectPromptTextAsync(sb.ToString());
            }
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[GeminiTab] InjectFile error: {ex.Message}");
            UcGeminiSidebar?.ShowStatusMessage("Fehler beim Einfügen der Datei");
        }
    }

    private async void UcGeminiSidebar_InjectGitDiffRequested(object? sender, EventArgs e)
    {
        try
        {
            string projPath = _currentGeminiProjectPath ?? string.Empty;
            if (string.IsNullOrWhiteSpace(projPath) || !Directory.Exists(projPath))
            {
                var focus = GetActiveTerminalProjectFocus();
                if (!string.IsNullOrWhiteSpace(focus.ProjectPath) && Directory.Exists(focus.ProjectPath))
                {
                    projPath = focus.ProjectPath;
                }
            }

            if (string.IsNullOrWhiteSpace(projPath) || !Directory.Exists(projPath))
            {
                UcGeminiSidebar?.ShowStatusMessage("Kein Projektpfad gefunden");
                return;
            }

            if (!Directory.Exists(Path.Combine(projPath, ".git")))
            {
                UcGeminiSidebar?.ShowStatusMessage("Kein Git-Repository");
                return;
            }

            string status = await RunGitCommandSilentAsync(projPath, "status --short");
            string diff = await RunGitCommandSilentAsync(projPath, "diff");

            if (string.IsNullOrWhiteSpace(status) && string.IsNullOrWhiteSpace(diff))
            {
                UcGeminiSidebar?.ShowStatusMessage("Git-Arbeitsverzeichnis ist sauber");
                return;
            }

            var sb = new StringBuilder();
            sb.AppendLine($"# Aktuelle Git-Änderungen: {_currentGeminiProjectName ?? "Projekt"}");
            sb.AppendLine($"Pfad: `{projPath}`");
            sb.AppendLine();

            if (!string.IsNullOrWhiteSpace(status))
            {
                sb.AppendLine("## Status (`git status --short`):");
                sb.AppendLine("```text");
                sb.AppendLine(status.Trim());
                sb.AppendLine("```");
                sb.AppendLine();
            }

            if (!string.IsNullOrWhiteSpace(diff))
            {
                if (diff.Length > 20000)
                {
                    diff = diff.Substring(0, 20000) + "\n\n... [Diff für Chat gekürzt]";
                }
                sb.AppendLine("## Diff (`git diff`):");
                sb.AppendLine("```diff");
                sb.AppendLine(diff.Trim());
                sb.AppendLine("```");
                sb.AppendLine();
            }

            sb.AppendLine("Bitte analysiere diese Änderungen und prüfe auf mögliche Fehler oder Optimierungen.");

            if (UcGeminiSidebar != null)
            {
                await UcGeminiSidebar.InjectPromptTextAsync(sb.ToString());
            }
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[GeminiTab] InjectGitDiff error: {ex.Message}");
            UcGeminiSidebar?.ShowStatusMessage("Fehler beim Abrufen des Git-Diffs");
        }
    }

    private static async Task<string> RunGitCommandSilentAsync(string workingDir, string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo("git", arguments)
            {
                WorkingDirectory = workingDir
            };
            var res = await Helpers.ProcessRunner.RunAsync(psi, TimeSpan.FromSeconds(4));
            return res.ExitCode == 0 ? res.StandardOutput : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private async void UcGeminiSidebar_ExpandSplitRequested(object? sender, EventArgs e)
    {
        try
        {
            // Öffnet Gemini großflächig im Co-Browser Split-Screen rechts neben dem Terminal
            await OpenCoBrowserAsync("https://gemini.google.com/app?hl=de");
            ShowNotice("Gemini im Split-Screen geöffnet", "Google Gemini wurde im großen Arbeitsbereich neben dem Terminal bereitgestellt.", InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[GeminiTab] ExpandSplit error: {ex.Message}");
        }
    }
}
