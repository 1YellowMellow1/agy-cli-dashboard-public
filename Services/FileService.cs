using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace AgyCliDashboard.Services;

public class FileService
{
    public List<string> GetDirectories(string dirPath, bool showHidden = false)
    {
        if (!Directory.Exists(dirPath)) return new List<string>();

        try
        {
            var query = Directory.GetDirectories(dirPath)
                .Select(d => Path.GetFileName(d));

            if (!showHidden)
            {
                query = query.Where(d => !d.StartsWith(".") &&
                                         !d.Equals("node_modules", StringComparison.OrdinalIgnoreCase) &&
                                         !d.Equals("bin", StringComparison.OrdinalIgnoreCase) &&
                                         !d.Equals("obj", StringComparison.OrdinalIgnoreCase));
            }

            return query.OrderBy(d => d).ToList();
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"FileService.GetDirectories Error: {ex.Message}");
            return new List<string>();
        }
    }

    public List<string> GetFiles(string dirPath, bool showHidden = false)
    {
        if (!Directory.Exists(dirPath)) return new List<string>();

        try
        {
            var query = Directory.GetFiles(dirPath)
                .Select(f => Path.GetFileName(f));

            if (!showHidden)
            {
                query = query.Where(f => (!f.StartsWith(".") ||
                                         f.Equals(".gitignore", StringComparison.OrdinalIgnoreCase) ||
                                         f.Equals(".geminiignore", StringComparison.OrdinalIgnoreCase) ||
                                         f.Equals(".cursorrules", StringComparison.OrdinalIgnoreCase) ||
                                         f.Equals(".clinerules", StringComparison.OrdinalIgnoreCase) ||
                                         f.Equals(".editorconfig", StringComparison.OrdinalIgnoreCase) ||
                                         f.Equals(".env.example", StringComparison.OrdinalIgnoreCase)) &&
                                        !f.EndsWith(".user", StringComparison.OrdinalIgnoreCase));
            }

            return query.OrderBy(f => f).ToList();
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"FileService.GetFiles Error: {ex.Message}");
            return new List<string>();
        }
    }

    public static void WriteAllTextAtomic(string filePath, string content)
    {
        string? tempFile = null;
        try
        {
            string dir = Path.GetDirectoryName(filePath) ?? AppDomain.CurrentDomain.BaseDirectory;
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

            tempFile = Path.Combine(dir, $"{Path.GetFileName(filePath)}.{Guid.NewGuid():N}.tmp");
            File.WriteAllText(tempFile, content, System.Text.Encoding.UTF8);
            File.Move(tempFile, filePath, true);
            tempFile = null;
            FileTimestampCache.Invalidate(filePath);
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"FileService.WriteAllTextAtomic error for '{filePath}': {ex.Message}");
            try
            {
                File.WriteAllText(filePath, content, System.Text.Encoding.UTF8);
                FileTimestampCache.Invalidate(filePath);
            }
            catch (Exception fallbackEx)
            {
                TelemetryLogger.Log($"FileService.WriteAllTextAtomic fallback error for '{filePath}': {fallbackEx.Message}");
            }
        }
        finally
        {
            if (tempFile != null && File.Exists(tempFile))
            {
                try { File.Delete(tempFile); } catch { }
            }
        }
    }

    public static async Task WriteAllTextAtomicAsync(string filePath, string content)
    {
        string? tempFile = null;
        try
        {
            string dir = Path.GetDirectoryName(filePath) ?? AppDomain.CurrentDomain.BaseDirectory;
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

            tempFile = Path.Combine(dir, $"{Path.GetFileName(filePath)}.{Guid.NewGuid():N}.tmp");
            await File.WriteAllTextAsync(tempFile, content, System.Text.Encoding.UTF8);
            File.Move(tempFile, filePath, true);
            tempFile = null;
            FileTimestampCache.Invalidate(filePath);
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"FileService.WriteAllTextAtomicAsync error for '{filePath}': {ex.Message}");
            try
            {
                await File.WriteAllTextAsync(filePath, content, System.Text.Encoding.UTF8);
                FileTimestampCache.Invalidate(filePath);
            }
            catch (Exception fallbackEx)
            {
                TelemetryLogger.Log($"FileService.WriteAllTextAtomicAsync fallback error for '{filePath}': {fallbackEx.Message}");
            }
        }
        finally
        {
            if (tempFile != null && File.Exists(tempFile))
            {
                try { File.Delete(tempFile); } catch { }
            }
        }
    }
}
