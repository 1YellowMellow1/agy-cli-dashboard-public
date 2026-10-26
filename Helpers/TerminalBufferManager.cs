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

    /// <summary>
    /// Liefert einen ANSI-bereinigten String der letzten Zeichen des ConPTY-Puffers fuer Diagnose-Logging und Snapshots.
    /// </summary>
    public static string GetCleanOutputLogTail(object? conPty, int maxChars = 2000)
    {
        string? rawTail = GetOutputLogTail(conPty, maxChars);
        if (string.IsNullOrWhiteSpace(rawTail)) return string.Empty;
        string withBreaks = AnsiCursorLineBreakRegex.Replace(rawTail, "\n");
        return AnsiRegex.Replace(withBreaks, "").Trim();
    }

    private static readonly Regex AnsiRegex = new(@"\x1B(?:[@-Z\\-_]|\[[0-?]*[ -/]*[@-~])", RegexOptions.Compiled);
    private static readonly Regex AnsiCursorLineBreakRegex = new(@"\x1B\[(?:\d+(?:;\d+)*[Hf]|\d*[JK])", RegexOptions.Compiled);

    /// <summary>
    /// Liest das aktuell im ConPTY-Footer angezeigte Modell samt Effort aus (z. B. "? for shortcuts               Gemini 3.8 Flash · high").
    /// Liefert den bereinigten Modell-String nach dem Trenner (z. B. "Gemini 3.8 Flash · high") oder null, falls kein Footer sichtbar ist.
    /// </summary>
    public static string? TryExtractActiveModelFromFooter(object? conPty)
    {
        if (conPty == null) return null;
        string? rawTail = GetOutputLogTail(conPty, 2500);
        if (string.IsNullOrWhiteSpace(rawTail)) return null;

        string withBreaks = AnsiCursorLineBreakRegex.Replace(rawTail, "\n");
        string tail = AnsiRegex.Replace(withBreaks, "");
        string[] lines = tail.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return null;

        for (int i = lines.Length - 1; i >= Math.Max(0, lines.Length - 8); i--)
        {
            string line = lines[i].Trim();
            int idx = line.IndexOf("? for shortcuts", StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                string after = line.Substring(idx + "? for shortcuts".Length).Trim();
                if (!string.IsNullOrWhiteSpace(after))
                {
                    return after;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Prüft strikt anhand der letzten Zeilen am ConPTY-Puffer-Ende, ob die CLI aktuell am interaktiven Eingabeprompt
    /// wartet oder unmittelbar abgebrochen wurde.
    /// Verhindert Falsch-Positive durch vorherige Turns oder Textausgaben und unterstützt auch mehrzeilige Diktat-Prompts.
    /// </summary>
    public static bool IsTerminalAtIdlePrompt(object? conPty)
    {
        string? rawTail = GetOutputLogTail(conPty, 2500);
        if (string.IsNullOrWhiteSpace(rawTail)) return false;

        string withBreaks = AnsiCursorLineBreakRegex.Replace(rawTail, "\n");
        string tail = AnsiRegex.Replace(withBreaks, "");
        string[] lines = tail.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return false;

        // 1. Suche nach dem Standard-Footer "? for shortcuts" in den letzten bis zu 5 Zeilen
        bool hasShortcutsFooter = false;
        int footerIdx = -1;
        for (int i = lines.Length - 1; i >= Math.Max(0, lines.Length - 5); i--)
        {
            string trimmed = lines[i].Trim();
            if (trimmed.Equals("? for shortcuts", StringComparison.OrdinalIgnoreCase) ||
                trimmed.EndsWith("? for shortcuts", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("? for shortcuts", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Contains("? for shortcuts", StringComparison.OrdinalIgnoreCase))
            {
                hasShortcutsFooter = true;
                footerIdx = i;
                break;
            }
        }

        if (hasShortcutsFooter)
        {
            // Prüfe, ob in den Zeilen darüber irgendwelche aktiven AudioModel-Banner oder Runner-Zustände stehen:
            for (int i = footerIdx; i >= Math.Max(0, footerIdx - 20); i--)
            {
                string line = lines[i];
                if (line.Contains("Finishing up...", StringComparison.Ordinal) ||
                    line.Contains("Recording", StringComparison.Ordinal) ||
                    line.Contains("Connecting...", StringComparison.Ordinal) ||
                    line.Contains("Thinking...", StringComparison.Ordinal) ||
                    line.Contains("esc to cancel", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("esc to interrupt", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            // Wenn kein Runner/Voice aktiv ist und "? for shortcuts" steht:
            // Das Terminal wartet definitiv am Eingabeprompt (auch bei mehrzeiligem Prompt).
            return true;
        }

        // 2. Wenn die allerletzte Zeile selbst der leere Prompt ">" ist (z.B. vor Rendering des Footers):
        string lastLine = lines[^1].Trim();
        if (lastLine.Equals(">") || lastLine.Equals(">?") || lastLine.Equals("?"))
        {
            return true;
        }

        return false;
    }

    private static bool IsHorizontalSeparatorLine(string line)
    {
        string trimmed = line.Trim();
        if (trimmed.Length < 5) return false;
        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            if (c != '─' && c != '-' && c != '━' && c != '═' && c != ' ')
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Prüft, ob die CLI am interaktiven Eingabeprompt ('>') steht UND das Eingabefeld vollkommen leer ist
    /// (d. h. zwischen den beiden horizontalen Trennlinien über '? for shortcuts' steht ausschließlich '>').
    /// Damit lässt sich nach einem ConPTY-Dispatch eindeutig unterscheiden, ob der Bracketed-Paste-Block
    /// komplett verschluckt wurde (Prompt leer -> kompletter Re-Paste nötig) oder ob der Text bereits im
    /// '>' Feld steht und nur der '\r' Submit-Impuls fehlte.
    /// </summary>
    public static bool IsTerminalIdlePromptEmpty(object? conPty)
    {
        if (!IsTerminalAtIdlePrompt(conPty)) return false;

        string? rawTail = GetOutputLogTail(conPty, 2500);
        if (string.IsNullOrWhiteSpace(rawTail)) return false;

        string withBreaks = AnsiCursorLineBreakRegex.Replace(rawTail, "\n");
        string tail = AnsiRegex.Replace(withBreaks, "");
        string[] lines = tail.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return false;

        int footerIdx = -1;
        for (int i = lines.Length - 1; i >= Math.Max(0, lines.Length - 5); i--)
        {
            if (lines[i].Contains("? for shortcuts", StringComparison.OrdinalIgnoreCase))
            {
                footerIdx = i;
                break;
            }
        }

        if (footerIdx < 0)
        {
            return lines[^1].Trim().Equals(">", StringComparison.Ordinal);
        }

        int idx = footerIdx - 1;
        while (idx >= 0 && IsHorizontalSeparatorLine(lines[idx]))
        {
            idx--;
        }

        if (idx < 0) return false;

        int promptBoxLineCount = 0;
        bool sawEmptyChevron = false;
        int minBound = Math.Max(0, idx - 15);
        for (int i = idx; i >= minBound; i--)
        {
            if (IsHorizontalSeparatorLine(lines[i]))
            {
                break;
            }

            string trimmed = lines[i].Trim();
            if (string.IsNullOrEmpty(trimmed)) continue;

            promptBoxLineCount++;
            if (trimmed.Equals(">", StringComparison.Ordinal))
            {
                sawEmptyChevron = true;
            }
            else
            {
                return false;
            }
        }

        return promptBoxLineCount == 1 && sawEmptyChevron;
    }

    /// <summary>
    /// Thread-sicherer Abruf des Textes ab einem bestimmten Zeichen-Offset im Puffer.
    /// </summary>
    public static string? GetOutputLogTextAfterOffset(object? conPty, int offset)
    {
        if (conPty == null) return null;
        try
        {
            PropertyInfo? prop = GetConsoleOutputLogProperty(conPty);
            if (prop?.GetValue(conPty) is StringBuilder sb)
            {
                lock (sb)
                {
                    if (sb.Length <= offset) return string.Empty;
                    int start = Math.Max(0, offset);
                    int length = sb.Length - start;
                    return sb.ToString(start, length);
                }
            }
        }
        catch { }
        return null;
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
    /// 2 = Recording ("Recording" / "enter or f5 to finish|insert")
    /// 3 = Finishing / Flushing ("Finishing up..." / "insert what you have")
    /// </summary>
    public static int GetTerminalVoiceBannerPhase(object? conPty, int minOffset = 0)
    {
        string? rawText = minOffset > 0
            ? GetOutputLogTextAfterOffset(conPty, minOffset)
            : GetOutputLogTail(conPty, 3500);

        if (string.IsNullOrWhiteSpace(rawText)) return 0;

        string withBreaks = AnsiCursorLineBreakRegex.Replace(rawText, "\n");
        string tail = AnsiRegex.Replace(withBreaks, "");
        string[] lines = tail.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return 0;

        // Durchsuche die letzten bis zu 40 Zeilen von unten nach oben.
        // Bei längeren Diktaten (z. B. 6 Zeilen Text) plus Box-Rahmen und Footer
        // liegt das AudioModel-Banner bis zu 12–18 Zeilen über dem Dateiende.
        int startIdx = Math.Max(0, lines.Length - 40);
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
                  line.Contains("to finish", StringComparison.OrdinalIgnoreCase) ||
                  line.Contains("to insert", StringComparison.OrdinalIgnoreCase))) ||
                line.Contains("enter or f5 to", StringComparison.OrdinalIgnoreCase))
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

