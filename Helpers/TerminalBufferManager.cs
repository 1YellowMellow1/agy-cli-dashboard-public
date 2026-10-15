using System;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using EasyWindowsTerminalControl;

namespace AgyCliDashboard.Helpers;

public static class TerminalBufferManager
{
    private const int MaxCharacterLimit = 300_000; // ~300 KB max buffer (~5,000 lines)
    private const int TrimTargetLength = 150_000;  // Retain newest 150 KB when limit reached
    private static PropertyInfo? _consoleOutputLogProp;
    private static volatile bool _propertySearched;

    public static PropertyInfo? GetConsoleOutputLogProperty(object conPty)
    {
        if (!_propertySearched)
        {
            _consoleOutputLogProp = conPty.GetType().GetProperty("ConsoleOutputLog", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            _propertySearched = true;
        }
        return _consoleOutputLogProp;
    }

    /// <summary>
    /// Thread-safely extracts the current text from the ConPTY console output log buffer.
    /// </summary>
    public static string? GetOutputLogText(object? conPty)
    {
        if (conPty == null) return null;
        try
        {
            PropertyInfo? prop = GetConsoleOutputLogProperty(conPty);
            if (prop?.GetValue(conPty) is StringBuilder sb)
            {
                lock (sb)
                {
                    return sb.ToString();
                }
            }
        }
        catch { }
        return null;
    }

    /// <summary>
    /// Restricts the ConPTY console output log buffer to prevent unbounded RAM growth.
    /// Call this periodically or during terminal output events / tab switches.
    /// </summary>
    public static void EnforceBufferLimit(EasyTerminalControl? termControl)
    {
        if (termControl == null) return;

        try
        {
            object? conPty = termControl.ConPTYTerm;
            if (conPty == null) return;

            PropertyInfo? prop = GetConsoleOutputLogProperty(conPty);
            if (prop?.GetValue(conPty) is StringBuilder sb)
            {
                lock (sb)
                {
                    if (sb.Length > MaxCharacterLimit)
                    {
                        int removeCount = sb.Length - TrimTargetLength;
                        if (removeCount > 0 && removeCount < sb.Length)
                        {
                            if (char.IsLowSurrogate(sb[removeCount]))
                            {
                                removeCount++;
                            }
                            if (removeCount < sb.Length)
                            {
                                sb.Remove(0, removeCount);
                                TelemetryLogger.Log($"[Terminal RAM Safeguard] Trimmed {removeCount} chars from ConPTY output buffer. Remaining: {sb.Length} chars.");
                            }
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[Terminal RAM Safeguard Error] {ex.Message}");
        }
    }

    /// <summary>
    /// Clears the ConPTY console output log buffer completely upon terminal session disposal.
    /// </summary>
    public static void ClearBuffer(EasyTerminalControl? termControl)
    {
        if (termControl == null) return;

        try
        {
            object? conPty = termControl.ConPTYTerm;
            if (conPty == null) return;

            PropertyInfo? prop = GetConsoleOutputLogProperty(conPty);
            if (prop?.GetValue(conPty) is StringBuilder sb)
            {
                lock (sb)
                {
                    sb.Clear();
                }
            }
        }
        catch { }
    }

    /// <summary>
    /// Thread-sicherer Abruf ausschließlich des Puffer-Endes (Tail), ohne den gesamten Puffer in RAM zu duplizieren.
    /// </summary>
    public static string? GetOutputLogTail(object? conPty, int maxChars = 2000)
    {
        if (conPty == null) return null;
        try
        {
            PropertyInfo? prop = GetConsoleOutputLogProperty(conPty);
            if (prop?.GetValue(conPty) is StringBuilder sb)
            {
                lock (sb)
                {
                    if (sb.Length == 0) return string.Empty;
                    int startIndex = Math.Max(0, sb.Length - maxChars);
                    int length = sb.Length - startIndex;
                    return sb.ToString(startIndex, length);
                }
            }
        }
        catch { }
        return null;
    }

    private static readonly Regex AnsiRegex = new(@"\x1B(?:[@-Z\\-_]|\[[0-?]*[ -/]*[@-~])", RegexOptions.Compiled);

    /// <summary>
    /// Prüft strikt anhand der letzten Zeilen am ConPTY-Puffer-Ende, ob die CLI aktuell am interaktiven Eingabeprompt
    /// wartet oder unmittelbar abgebrochen wurde.
    /// Verhindert Falsch-Positive durch vorherige Turns oder Textausgaben und bereinigt ANSI-Escape-Sequenzen.
    /// </summary>
    public static bool IsTerminalAtIdlePrompt(object? conPty)
    {
        string? rawTail = GetOutputLogTail(conPty, 1000);
        if (string.IsNullOrWhiteSpace(rawTail)) return false;

        string tail = AnsiRegex.Replace(rawTail, "");
        string[] lines = tail.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return false;

        // Prüfe ausschließlich die letzten 1 bis 3 Zeilen am tatsächlichen Puffer-Ende
        string lastLine = lines[^1].Trim();
        string secondLastLine = lines.Length >= 2 ? lines[^2].Trim() : string.Empty;
        string thirdLastLine = lines.Length >= 3 ? lines[^3].Trim() : string.Empty;

        // 1. Wenn die allerletzte Zeile der Standard-Footer "? for shortcuts" ist:
        if (lastLine.Equals("? for shortcuts", StringComparison.OrdinalIgnoreCase) ||
            lastLine.EndsWith("? for shortcuts", StringComparison.OrdinalIgnoreCase))
        {
            // Steht direkt darüber der Eingabeprompt ">" (evtl. mit Abbruch-Hinweis darüber)?
            if (secondLastLine.StartsWith(">") || secondLastLine.Equals(">") ||
                thirdLastLine.StartsWith(">") ||
                secondLastLine.Contains("Interrupted", StringComparison.OrdinalIgnoreCase) ||
                thirdLastLine.Contains("Interrupted", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        // 2. Wenn die allerletzte Zeile selbst der leere Prompt ">" ist (z.B. vor Rendering des Footers):
        if (lastLine.Equals(">") || lastLine.Equals(">?") || lastLine.Equals("?"))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Gibt die aktuelle Zeichenlänge des ConPTY-Ausgabepuffers zurück (0 falls nicht verfügbar).
    /// </summary>
    public static int GetOutputLogLength(object? conPty)
    {
        if (conPty == null) return 0;
        try
        {
            PropertyInfo? prop = GetConsoleOutputLogProperty(conPty);
            if (prop?.GetValue(conPty) is StringBuilder sb)
            {
                lock (sb)
                {
                    return sb.Length;
                }
            }
        }
        catch { }
        return 0;
    }

    /// <summary>
    /// Ermittelt den aktuellen Zustand der nativen agy.exe AudioModel-State-Machine anhand der zuletzt
    /// gerenderten Zeilen am ConPTY-Puffer-Ende (AudioModel.Banner @ 0x142f3f820):
    /// 0 = Inaktiv / Transkription vollständig in EditArea eingefügt (Banner leer)
    /// 1 = Connecting ("Connecting..." / "esc to cancel")
    /// 2 = Recording ("Recording" / "enter or f5 to finish")
    /// 3 = Finishing / Flushing ("Finishing up..." / "insert what you have")
    /// </summary>
    public static int GetTerminalVoiceBannerPhase(object? conPty)
    {
        string? rawTail = GetOutputLogTail(conPty, 1600);
        if (string.IsNullOrWhiteSpace(rawTail)) return 0;

        string tail = AnsiRegex.Replace(rawTail, "");
        string[] lines = tail.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return 0;

        // Untersuche das aktuellste gerenderte Screen-Frame am Puffer-Ende (die letzten bis zu 6 nicht-leeren Zeilen).
        // Da BubbleTea den Footer ("? for shortcuts") und die Input-Box bei jedem Frame-Update neu zeichnet,
        // befindet sich das aktive AudioModel-Banner immer in den allerletzten Zeilen des Streams.
        int startIdx = Math.Max(0, lines.Length - 6);
        for (int i = lines.Length - 1; i >= startIdx; i--)
        {
            string line = lines[i];
            if (line.Contains("Finishing up...", StringComparison.Ordinal) ||
                line.Contains("insert what you have", StringComparison.OrdinalIgnoreCase))
            {
                return 3;
            }
            if ((line.Contains("Recording", StringComparison.Ordinal) &&
                 (line.Contains("esc to discard", StringComparison.OrdinalIgnoreCase) ||
                  line.Contains("f5 to finish", StringComparison.OrdinalIgnoreCase))) ||
                line.Contains("enter or f5 to finish", StringComparison.OrdinalIgnoreCase))
            {
                return 2;
            }
            if (line.Contains("Connecting...", StringComparison.Ordinal) &&
                line.Contains("esc to cancel", StringComparison.OrdinalIgnoreCase))
            {
                return 1;
            }
        }

        return 0;
    }
}

