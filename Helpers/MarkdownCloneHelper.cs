using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace AgyCliDashboard.Helpers;

public enum MarkdownExportMode
{
    FullCodeAndConfig,
    KnowledgeBaseOnly
}

public class MarkdownCloneResult
{
    public int FileCount { get; set; }
    public int PartsCount { get; set; }
    public string FolderName { get; set; } = string.Empty;
    public string ExportFolder { get; set; } = string.Empty;
    public List<(string FileName, double SizeMb)> Files { get; set; } = new();
    public int ExcludedBinaryCount { get; set; }
}

public static class MarkdownCloneHelper
{
    public static readonly HashSet<string> ExcludedDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", ".idea", "bin", "obj", "node_modules", "_archive",
        "packages", "TestResults", ".angular", ".next", ".nuxt", "dist", "build",
        ".pytest_cache", "__pycache__", ".venv", "venv", ".output", ".turbo",
        ".gradle", ".cargo", "target", "vendor"
    };

    public static readonly HashSet<string> ExcludedBinaryExts = new(StringComparer.OrdinalIgnoreCase)
    {
        // Executables and libraries
        ".dll", ".exe", ".pdb", ".so", ".dylib", ".a", ".lib", ".obj", ".o",
        ".class", ".jar", ".war", ".ear", ".pyc", ".pyd", ".pyo", ".node", ".wasm",
        // Images
        ".png", ".jpg", ".jpeg", ".gif", ".ico", ".svg", ".webp", ".bmp", ".tiff", ".tif", ".psd", ".ai",
        // Audio and Video
        ".mp3", ".mp4", ".wav", ".ogg", ".flac", ".avi", ".mov", ".mkv", ".webm", ".m4a", ".aac",
        // Fonts
        ".woff", ".woff2", ".ttf", ".eot", ".otf",
        // Archives & Packages
        ".zip", ".tar", ".gz", ".7z", ".rar", ".bz2", ".xz", ".zst", ".nupkg", ".vsix", ".msi", ".cab", ".iso", ".dmg",
        // Databases, snapshots & binary serialization
        ".db", ".sqlite", ".sqlite3", ".db3", ".pb", ".bin", ".dat", ".parquet", ".arrow",
        // Documents (binary formats)
        ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".odt", ".ods", ".odp",
        // IDE & Temporary
        ".lock", ".suo", ".user", ".tmp", ".cache"
    };

    public static readonly HashSet<string> KnowledgeBaseExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".md", ".markdown", ".mdown", ".mkd", ".txt", ".text", ".rst", ".adoc"
    };

    public static readonly Dictionary<string, string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        { ".cs", "csharp" },
        { ".xaml", "xml" },
        { ".xml", "xml" },
        { ".json", "json" },
        { ".md", "markdown" },
        { ".markdown", "markdown" },
        { ".txt", "text" },
        { ".text", "text" },
        { ".rst", "rst" },
        { ".adoc", "asciidoc" },
        { ".js", "javascript" },
        { ".mjs", "javascript" },
        { ".cjs", "javascript" },
        { ".ts", "typescript" },
        { ".mts", "typescript" },
        { ".cts", "typescript" },
        { ".html", "html" },
        { ".htm", "html" },
        { ".css", "css" },
        { ".scss", "scss" },
        { ".sass", "sass" },
        { ".less", "less" },
        { ".ps1", "powershell" },
        { ".psm1", "powershell" },
        { ".cmd", "batch" },
        { ".bat", "batch" },
        { ".sh", "bash" },
        { ".bash", "bash" },
        { ".zsh", "bash" },
        { ".py", "python" },
        { ".pyw", "python" },
        { ".sql", "sql" },
        { ".yaml", "yaml" },
        { ".yml", "yaml" },
        { ".toml", "toml" },
        { ".ini", "ini" },
        { ".cfg", "ini" },
        { ".conf", "ini" },
        { ".props", "xml" },
        { ".targets", "xml" },
        { ".csproj", "xml" },
        { ".sln", "text" },
        { ".slnx", "xml" },
        { ".env", "shell" },
        { ".gitignore", "gitignore" },
        { ".gitattributes", "gitattributes" },
        { ".editorconfig", "editorconfig" },
        { ".rs", "rust" },
        { ".go", "go" },
        { ".c", "c" },
        { ".cpp", "cpp" },
        { ".h", "c" },
        { ".hpp", "cpp" },
        { ".java", "java" },
        { ".kt", "kotlin" },
        { ".kts", "kotlin" },
        { ".swift", "swift" },
        { ".php", "php" },
        { ".rb", "ruby" },
        { ".lua", "lua" },
        { ".dart", "dart" }
    };

    public static bool IsBinaryFile(string filePath)
    {
        string ext = Path.GetExtension(filePath);
        if (ExcludedBinaryExts.Contains(ext)) return true;

        try
        {
            var fi = new FileInfo(filePath);
            if (fi.Length == 0) return false;

            byte[] buffer = new byte[Math.Min(8192, (int)fi.Length)];
            int bytesRead;
            using (var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                bytesRead = stream.Read(buffer, 0, buffer.Length);
            }
            if (bytesRead == 0) return false;

            for (int i = 0; i < bytesRead; i++)
            {
                if (buffer[i] == 0)
                {
                    // Explizite Text-/Wissenserweiterungen (.md, .txt etc.) nicht hart verwerfen,
                    // sondern beim Text-Export bereinigen (z. B. bei fehlerhaften OCR-Ligaturen)
                    if (TextExtensions.ContainsKey(ext) || KnowledgeBaseExtensions.Contains(ext))
                    {
                        return false;
                    }
                    return true;
                }
            }
        }
        catch
        {
            return true;
        }

        return false;
    }

    public static MarkdownCloneResult ExportDirectory(string sourcePath, string targetBaseDir, MarkdownExportMode mode, string? customProjectName = null)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !Directory.Exists(sourcePath))
        {
            throw new DirectoryNotFoundException($"Verzeichnis nicht gefunden: {sourcePath}");
        }

        string projectName = !string.IsNullOrWhiteSpace(customProjectName)
            ? customProjectName
            : new DirectoryInfo(sourcePath).Name;

        string timestamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
        string folderSuffix = mode == MarkdownExportMode.KnowledgeBaseOnly ? "Wissen_Export" : "Export";
        string exportFolder = Path.Combine(targetBaseDir, $"{projectName}_{folderSuffix}_{timestamp}");

        if (!Directory.Exists(exportFolder))
        {
            Directory.CreateDirectory(exportFolder);
        }

        var allFiles = new List<string>();
        int excludedBinaries = 0;

        void CollectFiles(string currentDir)
        {
            try
            {
                var dirInfo = new DirectoryInfo(currentDir);
                if (ExcludedDirs.Contains(dirInfo.Name)) return;

                foreach (var file in Directory.EnumerateFiles(currentDir))
                {
                    string ext = Path.GetExtension(file);

                    // Mode-spezifischer Filter
                    if (mode == MarkdownExportMode.KnowledgeBaseOnly)
                    {
                        if (!KnowledgeBaseExtensions.Contains(ext))
                        {
                            continue;
                        }
                    }
                    else
                    {
                        if (ExcludedBinaryExts.Contains(ext))
                        {
                            excludedBinaries++;
                            continue;
                        }
                    }

                    // Binärdatei-Prüfung (Null-Bytes Heuristik)
                    if (IsBinaryFile(file))
                    {
                        excludedBinaries++;
                        continue;
                    }

                    // Keine Dateien über 1.5 MB
                    try
                    {
                        var fi = new FileInfo(file);
                        if (fi.Length > 1_500_000) continue;
                    }
                    catch
                    {
                        continue;
                    }

                    allFiles.Add(file);
                }

                foreach (var subDir in Directory.EnumerateDirectories(currentDir))
                {
                    var subInfo = new DirectoryInfo(subDir);
                    if (!ExcludedDirs.Contains(subInfo.Name))
                    {
                        CollectFiles(subDir);
                    }
                }
            }
            catch
            {
                // Unzugängliche Ordner überspringen
            }
        }

        CollectFiles(sourcePath);
        allFiles.Sort(StringComparer.OrdinalIgnoreCase);

        // Google NotebookLM / Gemini Notebook Spezifikation: Max. 500.000 Wörter / 200 MB pro Datei.
        // Bei reinem UTF-8-Text entsprechen 2,0 MB rund 280.000 bis 350.000 Wörtern.
        // Damit bleibt der Export garantiert sicher unter der harten Google-Wortgrenze und exportiert
        // typische Wissensdatenbanken komplett an einem Stück als 1 einzige saubere Datei.
        int maxPartSizeBytes = mode == MarkdownExportMode.KnowledgeBaseOnly ? 2_000_000 : 1_800_000;

        var fileChunks = new List<(string RelPath, string Ext, string Lang, int Lines, string Content, int ApproxBytes)>();
        foreach (var file in allFiles)
        {
            try
            {
                string relPath = Path.GetRelativePath(sourcePath, file).Replace('\\', '/');
                string ext = Path.GetExtension(file);
                string lang = TextExtensions.TryGetValue(ext, out var l) ? l : "";
                string content = File.ReadAllText(file, Encoding.UTF8);
                if (content.Contains('\0'))
                {
                    content = content.Replace("\0", "");
                }
                int lineCount = content.Split('\n').Length;
                int approxBytes = Encoding.UTF8.GetByteCount(content) + 250;
                fileChunks.Add((relPath, ext, lang, lineCount, content, approxBytes));
            }
            catch
            {
                // Lesefehler oder gesperrte Dateien überspringen
            }
        }

        var parts = new List<List<(string RelPath, string Ext, string Lang, int Lines, string Content, int ApproxBytes)>>();
        var currentPart = new List<(string RelPath, string Ext, string Lang, int Lines, string Content, int ApproxBytes)>();
        int currentPartBytes = 0;

        foreach (var chunk in fileChunks)
        {
            if (currentPart.Count > 0 && (currentPartBytes + chunk.ApproxBytes) > maxPartSizeBytes)
            {
                parts.Add(currentPart);
                currentPart = new List<(string RelPath, string Ext, string Lang, int Lines, string Content, int ApproxBytes)>();
                currentPartBytes = 0;
            }

            currentPart.Add(chunk);
            currentPartBytes += chunk.ApproxBytes;
        }

        if (currentPart.Count > 0)
        {
            parts.Add(currentPart);
        }

        int totalParts = parts.Count;
        var writtenFiles = new List<(string FileName, double SizeMb)>();
        int totalFilesExported = 0;

        string fileTypePrefix = mode == MarkdownExportMode.KnowledgeBaseOnly ? "Wissen" : "Klon";

        if (totalParts == 0)
        {
            string targetFileName = $"{projectName}_{fileTypePrefix}_{timestamp}.md";
            string targetFilePath = Path.Combine(exportFolder, targetFileName);
            var sb = new StringBuilder();
            string headerTitle = mode == MarkdownExportMode.KnowledgeBaseOnly ? "KI-Wissensdatenbank" : "Projekt-Klon";
            sb.AppendLine($"# {headerTitle}: {projectName}");
            sb.AppendLine($"**Projektpfad:** `{sourcePath}`  ");
            sb.AppendLine($"**Exportiert am:** {DateTime.Now:dd.MM.yyyy HH:mm:ss} Uhr  ");
            sb.AppendLine();
            string emptyNotice = mode == MarkdownExportMode.KnowledgeBaseOnly
                ? "*Keine passenden Wissensdokumente (.md / .txt) im Projekt gefunden.*"
                : "*Keine passenden Text-/Quellcode-Dateien im Projekt gefunden.*";
            sb.AppendLine(emptyNotice);
            File.WriteAllText(targetFilePath, sb.ToString(), Encoding.UTF8);
            writtenFiles.Add((targetFileName, 0.01));
            return new MarkdownCloneResult
            {
                FileCount = 0,
                PartsCount = 1,
                FolderName = Path.GetFileName(exportFolder),
                ExportFolder = exportFolder,
                Files = writtenFiles,
                ExcludedBinaryCount = excludedBinaries
            };
        }

        for (int i = 0; i < totalParts; i++)
        {
            int partIndex = i + 1;
            var partItems = parts[i];
            string partSuffix = totalParts > 1 ? $"_Part{partIndex}" : "";
            string targetFileName = $"{projectName}_{fileTypePrefix}_{timestamp}{partSuffix}.md";
            string targetFilePath = Path.Combine(exportFolder, targetFileName);

            var sb = new StringBuilder();
            string modeTitle = mode == MarkdownExportMode.KnowledgeBaseOnly
                ? $"KI-Wissensdatenbank (NotebookLM): {projectName}"
                : $"Projekt-Klon: {projectName}";

            sb.AppendLine($"# {modeTitle}{(totalParts > 1 ? $" (Teil {partIndex} von {totalParts})" : "")}");
            sb.AppendLine($"**Projektpfad:** `{sourcePath}`  ");
            sb.AppendLine($"**Modus:** {(mode == MarkdownExportMode.KnowledgeBaseOnly ? "KI-Wissensdatenbank (Menschliche Sprache / .md & .txt)" : "Vollständiger Klon (Quellcode & Konfiguration, ohne Binärdateien)")}  ");
            sb.AppendLine($"**Exportiert am:** {DateTime.Now:dd.MM.yyyy HH:mm:ss} Uhr  ");
            sb.AppendLine($"**Dateien in diesem Teil:** {partItems.Count}{(totalParts > 1 ? $" (Gesamt: {fileChunks.Count})" : "")}  ");
            if (excludedBinaries > 0 && mode == MarkdownExportMode.FullCodeAndConfig)
            {
                sb.AppendLine($"**Ausgeschlossene Binärdateien:** {excludedBinaries} (.pdf, .png, .db, .exe etc. übersprungen)  ");
            }
            sb.AppendLine();
            sb.AppendLine("> [!NOTE]");
            string noteLimit = mode == MarkdownExportMode.KnowledgeBaseOnly ? "<= 2.0 MB (unter 500k Wörter für Gemini Notebook)" : "<= 1.8 MB";
            sb.AppendLine($"> Optimiert für **Google NotebookLM** und LLM-Codeanalysen (Aufteilung in Parts {noteLimit}).");
            sb.AppendLine();
            sb.AppendLine("---");
            sb.AppendLine();

            sb.AppendLine("## Dateiverzeichnis (Inhaltsverzeichnis)");
            sb.AppendLine();
            foreach (var item in partItems)
            {
                string anchor = $"file-{item.RelPath.ToLowerInvariant().Replace('.', '-').Replace('/', '-').Replace(' ', '-')}";
                sb.AppendLine($"- [{item.RelPath}](#{anchor}) *({item.Lines} Zeilen)*");
            }
            sb.AppendLine();
            sb.AppendLine("---");
            sb.AppendLine();

            foreach (var item in partItems)
            {
                if (mode == MarkdownExportMode.KnowledgeBaseOnly || item.Lang == "markdown")
                {
                    sb.AppendLine("---");
                    sb.AppendLine($"## File: {item.RelPath}");
                    sb.AppendLine($"> **Pfad:** `{item.RelPath}` | **Umfang:** {item.Lines} Zeilen");
                    sb.AppendLine();
                    sb.AppendLine(item.Content);
                    sb.AppendLine();
                    sb.AppendLine("---");
                    sb.AppendLine();
                }
                else
                {
                    sb.AppendLine($"## File: {item.RelPath}");
                    sb.AppendLine($"> **Pfad:** `{item.RelPath}` | **Sprache:** `{item.Lang}` | **Umfang:** {item.Lines} Zeilen");
                    sb.AppendLine();
                    string fence = GetAdaptiveFence(item.Content);
                    sb.AppendLine($"{fence}{item.Lang}");
                    sb.AppendLine(item.Content);
                    sb.AppendLine(fence);
                    sb.AppendLine();
                }
                totalFilesExported++;
            }

            File.WriteAllText(targetFilePath, sb.ToString(), Encoding.UTF8);
            var fi = new FileInfo(targetFilePath);
            writtenFiles.Add((targetFileName, fi.Length / (1024.0 * 1024.0)));
        }

        return new MarkdownCloneResult
        {
            FileCount = totalFilesExported,
            PartsCount = totalParts,
            FolderName = Path.GetFileName(exportFolder),
            ExportFolder = exportFolder,
            Files = writtenFiles,
            ExcludedBinaryCount = excludedBinaries
        };
    }

    public static MarkdownCloneResult ExportSingleFile(string sourceFilePath, string targetBaseDir, MarkdownExportMode mode = MarkdownExportMode.FullCodeAndConfig)
    {
        if (string.IsNullOrWhiteSpace(sourceFilePath) || !File.Exists(sourceFilePath))
        {
            throw new FileNotFoundException($"Datei nicht gefunden: {sourceFilePath}");
        }

        if (IsBinaryFile(sourceFilePath))
        {
            throw new InvalidOperationException($"Die Datei ist eine Binärdatei und kann nicht als Markdown exportiert werden.");
        }

        string itemName = Path.GetFileName(sourceFilePath);
        string fileBaseName = Path.GetFileNameWithoutExtension(sourceFilePath);
        string timestamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
        string ext = Path.GetExtension(sourceFilePath);
        string lang = TextExtensions.TryGetValue(ext, out var l) ? l : "";
        string rawContent = File.ReadAllText(sourceFilePath, Encoding.UTF8);
        if (rawContent.Contains('\0'))
        {
            rawContent = rawContent.Replace("\0", "");
        }

        int maxPartSizeBytes = mode == MarkdownExportMode.KnowledgeBaseOnly ? 2_000_000 : 1_800_000;
        int rawByteCount = Encoding.UTF8.GetByteCount(rawContent);

        // Einzeldateien bis 2.0 MB / 1.8 MB immer unzerstückelt als 1 saubere Datei exportieren
        if (rawByteCount <= maxPartSizeBytes)
        {
            string targetFileName = $"{fileBaseName}_{timestamp}.md";
            string targetFilePath = Path.Combine(targetBaseDir, targetFileName);

            string finalOutput;
            if (mode == MarkdownExportMode.KnowledgeBaseOnly || lang == "markdown")
            {
                // Für NotebookLM und Markdown-Dateien: Direkter, nativer Markdown-Inhalt ohne Codeblock-Fences
                finalOutput = rawContent;
            }
            else
            {
                var sb = new StringBuilder();
                sb.AppendLine($"# Datei-Export: {itemName}");
                sb.AppendLine($"**Dateipfad:** `{sourceFilePath}`  ");
                sb.AppendLine($"**Exportiert am:** {DateTime.Now:dd.MM.yyyy HH:mm:ss} Uhr  ");
                sb.AppendLine($"**Zeilen:** {rawContent.Split('\n').Length}  ");
                sb.AppendLine();
                sb.AppendLine("> [!NOTE]");
                sb.AppendLine("> Optimiert für **Google NotebookLM** und LLM-Codeanalysen.");
                sb.AppendLine();
                sb.AppendLine("---");
                sb.AppendLine();
                sb.AppendLine($"## File: {itemName}");
                sb.AppendLine($"> **Sprache:** `{lang}` | **Umfang:** {rawContent.Split('\n').Length} Zeilen");
                sb.AppendLine();
                string fence = GetAdaptiveFence(rawContent);
                sb.AppendLine($"{fence}{lang}");
                sb.AppendLine(rawContent);
                sb.AppendLine(fence);
                finalOutput = sb.ToString();
            }

            File.WriteAllText(targetFilePath, finalOutput, Encoding.UTF8);
            var fi = new FileInfo(targetFilePath);
            return new MarkdownCloneResult
            {
                FileCount = 1,
                PartsCount = 1,
                FolderName = "Downloads",
                ExportFolder = targetBaseDir,
                Files = new List<(string FileName, double SizeMb)> { (targetFileName, fi.Length / (1024.0 * 1024.0)) },
                ExcludedBinaryCount = 0
            };
        }

        // Falls eine Einzeldatei tatsächlich größer als 2 MB sein sollte (extrem selten bei Text),
        // wird sie erst dann an Absatzgrenzen geteilt:
        string exportFolder = Path.Combine(targetBaseDir, $"{fileBaseName}_Export_{timestamp}");
        if (!Directory.Exists(exportFolder))
        {
            Directory.CreateDirectory(exportFolder);
        }

        var lines = rawContent.Split('\n');
        var parts = new List<List<string>>();
        var currentPartLines = new List<string>();
        int currentPartBytes = 0;

        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            int lineBytes = Encoding.UTF8.GetByteCount(line) + 1;

            if (currentPartLines.Count > 0 && (currentPartBytes + lineBytes) > maxPartSizeBytes)
            {
                parts.Add(currentPartLines);
                currentPartLines = new List<string>();
                currentPartBytes = 0;
            }

            currentPartLines.Add(line);
            currentPartBytes += lineBytes;
        }

        if (currentPartLines.Count > 0)
        {
            parts.Add(currentPartLines);
        }

        int totalParts = parts.Count;
        var writtenFiles = new List<(string FileName, double SizeMb)>();

        for (int p = 0; p < totalParts; p++)
        {
            int partIndex = p + 1;
            string partFileName = $"{fileBaseName}_Part{partIndex}_{timestamp}.md";
            string partFilePath = Path.Combine(exportFolder, partFileName);

            var partContent = string.Join('\n', parts[p]);
            string finalPartOutput;

            if (mode == MarkdownExportMode.KnowledgeBaseOnly || lang == "markdown")
            {
                var sb = new StringBuilder();
                sb.AppendLine($"# {itemName} (Teil {partIndex} von {totalParts})");
                sb.AppendLine();
                sb.AppendLine(partContent);
                finalPartOutput = sb.ToString();
            }
            else
            {
                var sb = new StringBuilder();
                sb.AppendLine($"# Datei-Export: {itemName} (Teil {partIndex} von {totalParts})");
                sb.AppendLine($"**Dateipfad:** `{sourceFilePath}`  ");
                sb.AppendLine($"**Exportiert am:** {DateTime.Now:dd.MM.yyyy HH:mm:ss} Uhr  ");
                sb.AppendLine();
                sb.AppendLine("---");
                sb.AppendLine();
                sb.AppendLine($"## File: {itemName} (Teil {partIndex})");
                sb.AppendLine($"> **Sprache:** `{lang}`");
                sb.AppendLine();
                string fence = GetAdaptiveFence(partContent);
                sb.AppendLine($"{fence}{lang}");
                sb.AppendLine(partContent);
                sb.AppendLine(fence);
                finalPartOutput = sb.ToString();
            }

            File.WriteAllText(partFilePath, finalPartOutput, Encoding.UTF8);
            var fi = new FileInfo(partFilePath);
            writtenFiles.Add((partFileName, fi.Length / (1024.0 * 1024.0)));
        }

        return new MarkdownCloneResult
        {
            FileCount = 1,
            PartsCount = totalParts,
            FolderName = Path.GetFileName(exportFolder),
            ExportFolder = exportFolder,
            Files = writtenFiles,
            ExcludedBinaryCount = 0
        };
    }

    public static string GetAdaptiveFence(string content)
    {
        if (string.IsNullOrEmpty(content)) return "```";
        int maxBackticks = 0;
        int current = 0;
        foreach (char c in content)
        {
            if (c == '`')
            {
                current++;
                if (current > maxBackticks) maxBackticks = current;
            }
            else
            {
                current = 0;
            }
        }
        int fenceLen = Math.Max(3, maxBackticks + 1);
        return new string('`', fenceLen);
    }
}
