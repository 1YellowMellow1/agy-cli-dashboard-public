using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace AgyCliDashboard;

public sealed partial class MainWindow : Window
{
    private string? _currentRecommendedModelSlug = null;
    private string? _currentRecommendedDisplayLabel = null;
    private string? _currentRecommendedShortLabel = null;
    private string? _currentAltModelSlug = null;
    private string? _currentAltDisplayLabel = null;
    private string? _currentAltShortLabel = null;

    private static readonly Regex s_recCategoryRegex = new(
        @"(?im)^\s*(?:[-*•]\s*)?(?:🎯|\ud83c\udfaf|🤖|\ud83e\udd16|⚡)?\s*\*{0,2}Modell-Empfehlung:?\*{0,2}:?\s*(.+)$",
        RegexOptions.Compiled);

    private static readonly Regex s_recStatusRegex = new(
        @"(?i)(?:Freigabe-Status:\*\*|Freigabe-Status:).*?(?:🔴|\ud83d\udd34).*?(?:'go'\s*erforderlich|go\s*erforderlich)",
        RegexOptions.Compiled);

    private static readonly Regex s_recRecommendationRegex = new(
        @"(?i)\(Empfehlung:\s*([^,\)]+),\s*([^\)]+)\)",
        RegexOptions.Compiled);

    private static readonly Regex s_recExecutedRegex = new(
        @"(?i)(?:Freigabe-Status:\*\*|Freigabe-Status:).*?(?:🟢|\ud83d\udfe2).*?(?:'go'\s*ausgeführt)",
        RegexOptions.Compiled);

    private static readonly Regex s_altSplitRegex = new(
        @"^(.*?)(?:\(\s*(?:Alt|Alternative|Gemini-Alternative)\s*:\s*([^\)]+)\)|\[\s*(?:Alt|Alternative|Gemini-Alternative)\s*:\s*([^\]]+)\]|(?:\s+/\s+|\s+\|\s+)(.+))$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex s_effortTailRegex = new(
        @"(?i)^(.+?)(?:[\s,·\-]+\(?\s*(low|med|medium|high|niedrig|mittel|hoch)\s*\)?|\s*\(\s*(low|med|medium|high|niedrig|mittel|hoch)\s*\))$",
        RegexOptions.Compiled);

    private void BtnOneClickGo_Click(object sender, RoutedEventArgs e)
    {
        string? targetSlug = _currentRecommendedModelSlug;
        TelemetryLogger.Log($"[EcoSend] Clicked. Executing with recommended model: {targetSlug}");
        HideOneClickGoBar();

        if (!string.IsNullOrEmpty(targetSlug))
        {
            SendPromptToTerminal(isLongPress: false, oneShotModelId: targetSlug);
        }
        else
        {
            SendPromptToTerminal(isLongPress: false);
        }
    }

    private void BtnEcoSend_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        e.Handled = true;
        if (!string.IsNullOrEmpty(_currentAltModelSlug) &&
            !string.IsNullOrEmpty(_currentAltDisplayLabel) &&
            !string.IsNullOrEmpty(_currentAltShortLabel))
        {
            (_currentRecommendedModelSlug, _currentAltModelSlug) = (_currentAltModelSlug, _currentRecommendedModelSlug);
            (_currentRecommendedDisplayLabel, _currentAltDisplayLabel) = (_currentAltDisplayLabel, _currentRecommendedDisplayLabel);
            (_currentRecommendedShortLabel, _currentAltShortLabel) = (_currentAltShortLabel, _currentRecommendedShortLabel);
            ApplyEcoSendButtonVisuals();
            TelemetryLogger.Log($"[EcoSend] Right-click toggled to alternative model: {_currentRecommendedDisplayLabel} ({_currentRecommendedModelSlug})");
        }
        else
        {
            ShowOneShotSendFlyout();
        }
    }

    private void BtnDismissOneClickGo_Click(object sender, RoutedEventArgs e)
    {
        HideOneClickGoBar();
    }

    public void HideOneClickGoBar()
    {
        _currentRecommendedModelSlug = null;
        _currentRecommendedDisplayLabel = null;
        _currentRecommendedShortLabel = null;
        _currentAltModelSlug = null;
        _currentAltDisplayLabel = null;
        _currentAltShortLabel = null;

        if (UcPromptEditor?.BdrOneClickGoBar != null)
        {
            UcPromptEditor.BdrOneClickGoBar.Visibility = Visibility.Collapsed;
        }
        if (UcPromptEditor?.BtnEcoSendMessage != null)
        {
            UcPromptEditor.BtnEcoSendMessage.Visibility = Visibility.Collapsed;
        }
    }

    private void ApplyEcoSendButtonVisuals()
    {
        if (UcPromptEditor == null) return;

        if (UcPromptEditor.BdrOneClickGoBar != null)
        {
            UcPromptEditor.BdrOneClickGoBar.Visibility = Visibility.Collapsed;
        }

        if (string.IsNullOrEmpty(_currentRecommendedModelSlug))
        {
            if (UcPromptEditor.BtnEcoSendMessage != null)
            {
                UcPromptEditor.BtnEcoSendMessage.Visibility = Visibility.Collapsed;
            }
            return;
        }

        if (UcPromptEditor.TxtEcoSendModelLabel != null)
        {
            UcPromptEditor.TxtEcoSendModelLabel.Text = _currentRecommendedShortLabel ?? _currentRecommendedDisplayLabel ?? "Empfehlung";
        }

        if (UcPromptEditor.BtnEcoSendMessage != null)
        {
            string tooltip = !string.IsNullOrEmpty(_currentAltDisplayLabel)
                ? $"Mit Empfehlung senden ('go'): {_currentRecommendedDisplayLabel}\n• Linksklick oder [Eingabe]: Einmalig mit {_currentRecommendedDisplayLabel} ausführen\n• Rechtsklick: Umschalten auf Gemini-Alternative ({_currentAltDisplayLabel})\n• Blauer Senden-Button: Aktuelles Standardmodell nutzen · [Esc]: Empfehlung ausblenden"
                : $"Mit Empfehlung senden ('go'): {_currentRecommendedDisplayLabel}\n• Linksklick oder [Eingabe]: Einmalig mit {_currentRecommendedDisplayLabel} ausführen\n• Blauer Senden-Button: Aktuelles Standardmodell nutzen · [Esc]: Empfehlung ausblenden";

            ToolTipService.SetToolTip(UcPromptEditor.BtnEcoSendMessage, tooltip);
            UcPromptEditor.BtnEcoSendMessage.Visibility = Visibility.Visible;
        }
    }

    public void UpdateRecommendationBanner(string? convId)
    {
        if (string.IsNullOrEmpty(convId))
        {
            HideOneClickGoBar();
            return;
        }

        var activeSession = _terminalSessions.FirstOrDefault(t => t.Id == _activeTerminalId);
        if (activeSession == null || !string.Equals(activeSession.ConversationId, convId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        HideOneClickGoBar();

        Task.Run(async () =>
        {
            try
            {
                string brainDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity-cli", "brain", convId, ".system_generated", "logs");
                string transcriptPath = Path.Combine(brainDir, "transcript_full.jsonl");
                if (!File.Exists(transcriptPath))
                {
                    transcriptPath = Path.Combine(brainDir, "transcript.jsonl");
                }
                if (!File.Exists(transcriptPath)) return;

                var rec = ParseModelRecommendationFromTranscript(transcriptPath);
                if (!rec.HasRecommendation)
                {
                    // Kurzer Nachlauf-Check (250 ms), falls SQLite-Idle vor dem Flush von transcript.jsonl gefeuert hat
                    await Task.Delay(250).ConfigureAwait(false);
                    rec = ParseModelRecommendationFromTranscript(transcriptPath);
                }

                DispatcherQueue?.TryEnqueue(() =>
                {
                    var curActive = _terminalSessions.FirstOrDefault(t => t.Id == _activeTerminalId);
                    if (curActive == null || !string.Equals(curActive.ConversationId, convId, StringComparison.OrdinalIgnoreCase))
                        return;

                    bool isAtIdlePrompt = curActive.Control?.ConPTYTerm != null &&
                        Helpers.TerminalBufferManager.IsTerminalAtIdlePrompt(curActive.Control.ConPTYTerm);

                    if (curActive.IsWorking && !isAtIdlePrompt)
                    {
                        HideOneClickGoBar();
                        return;
                    }

                    if (rec.HasRecommendation && !string.IsNullOrEmpty(rec.RecommendedSlug))
                    {
                        _currentRecommendedModelSlug = rec.RecommendedSlug;
                        _currentRecommendedDisplayLabel = rec.DisplayLabel;
                        _currentRecommendedShortLabel = rec.ShortLabel;
                        _currentAltModelSlug = rec.AltSlug;
                        _currentAltDisplayLabel = rec.AltDisplayLabel;
                        _currentAltShortLabel = rec.AltShortLabel;

                        ApplyEcoSendButtonVisuals();
                        TelemetryLogger.Log($"[EcoSend] Active for {convId}: {rec.DisplayLabel} ({rec.RecommendedSlug}), Alt: {rec.AltDisplayLabel ?? "none"}");
                    }
                    else
                    {
                        HideOneClickGoBar();
                    }
                });
            }
            catch (Exception ex)
            {
                TelemetryLogger.Log($"[UpdateRecommendationBanner Error] {ex.Message}");
            }
        });
    }

    internal sealed record ParsedModelRecommendation(
        bool HasRecommendation,
        string? RecommendedSlug,
        string? DisplayLabel,
        string? ShortLabel,
        string? AltSlug = null,
        string? AltDisplayLabel = null,
        string? AltShortLabel = null);

    private static (string Slug, string DisplayLabel, string ShortLabel)? TryParseSingleModelAndEffort(string? rawSegment)
    {
        if (string.IsNullOrWhiteSpace(rawSegment)) return null;

        string cleaned = rawSegment.Replace("**", "").Replace("*", "").Replace("`", "").Trim();
        if (string.IsNullOrWhiteSpace(cleaned) || cleaned.Contains('<') || cleaned.Contains('>'))
            return null;

        if (cleaned.StartsWith("Standardmodell", StringComparison.OrdinalIgnoreCase) ||
            cleaned.StartsWith("Keine", StringComparison.OrdinalIgnoreCase) ||
            cleaned.StartsWith("Nicht erforderlich", StringComparison.OrdinalIgnoreCase) ||
            cleaned.StartsWith("Beibehalten", StringComparison.OrdinalIgnoreCase) ||
            cleaned.Equals("-", StringComparison.Ordinal))
        {
            return null;
        }

        string rawModel = cleaned;
        string rawEffort = "high";

        var tailMatch = s_effortTailRegex.Match(cleaned);
        if (tailMatch.Success)
        {
            rawModel = tailMatch.Groups[1].Value.Trim();
            rawEffort = (tailMatch.Groups[2].Success ? tailMatch.Groups[2].Value : tailMatch.Groups[3].Value).Trim().ToLowerInvariant();
        }

        string baseKey = NormalizeModelBaseKey(rawModel);
        baseKey = baseKey switch
        {
            "4-argon" or "argon" => "gemini-4-argon",
            "3-8-flash" or "flash" => "gemini-3-8-flash",
            "opus-5-5" or "opus" => "claude-opus-5-5",
            "sonnet-5-5" or "sonnet" => "claude-sonnet-5-5",
            _ => baseKey
        };

        bool isKnownModel = baseKey is "gemini-4-argon" or "gemini-3-8-flash" or "claude-opus-5-5" or "claude-sonnet-5-5" or "gpt-oss-120b"
            || baseKey.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase)
            || baseKey.StartsWith("claude-", StringComparison.OrdinalIgnoreCase)
            || baseKey.StartsWith("gpt-", StringComparison.OrdinalIgnoreCase);

        if (!isKnownModel) return null;

        string effort = rawEffort switch
        {
            "low" or "niedrig" => "low",
            "med" or "medium" or "mittel" => "medium",
            _ => "high"
        };

        if (string.Equals(baseKey, "gpt-oss-120b", StringComparison.OrdinalIgnoreCase))
        {
            effort = "medium";
        }

        string effortShort = effort switch
        {
            "low" => "Low",
            "medium" => "Med",
            _ => "High"
        };

        string displayModel = baseKey switch
        {
            "gemini-4-argon" => "Gemini 4 Argon",
            "gemini-3-8-flash" => "Gemini 3.8 Flash",
            "claude-opus-5-5" => "Claude Opus 5.5",
            "claude-sonnet-5-5" => "Claude Sonnet 5.5",
            "gpt-oss-120b" => "GPT-OSS 120B",
            _ => rawModel.Trim()
        };

        string shortModel = baseKey switch
        {
            "gemini-4-argon" => $"4 Argon · {effortShort}",
            "gemini-3-8-flash" => $"3.8 Flash · {effortShort}",
            "claude-opus-5-5" => $"Opus 5.5 · {effortShort}",
            "claude-sonnet-5-5" => $"Sonnet 5.5 · {effortShort}",
            "gpt-oss-120b" => "GPT-OSS · Med",
            _ => $"{displayModel} · {effortShort}"
        };

        string targetSlug = MapOpenRouterToAgyCliModelId(baseKey, $"dummy-{effort}");
        return (targetSlug, $"{displayModel} ({effortShort})", shortModel);
    }

    internal static ParsedModelRecommendation ParseModelRecommendationFromTranscript(string filePath)
    {
        try
        {
            var tailLines = Services.DatabaseService.ReadTailLinesShared(filePath, 64 * 1024);
            if (tailLines.Count == 0) return new(false, null, null, null);

            string? lastPlannerContent = null;
            bool encounteredUserAfterPlanner = false;

            for (int i = tailLines.Count - 1; i >= 0; i--)
            {
                string line = tailLines[i];
                if (string.IsNullOrWhiteSpace(line)) continue;

                if (line.Contains("\"type\":\"USER_INPUT\"") || line.Contains("\"type\": \"USER_INPUT\""))
                {
                    if (lastPlannerContent == null)
                    {
                        encounteredUserAfterPlanner = true;
                        break;
                    }
                }

                if (line.Contains("\"type\":\"PLANNER_RESPONSE\"") || line.Contains("\"type\": \"PLANNER_RESPONSE\""))
                {
                    try
                    {
                        using var doc = System.Text.Json.JsonDocument.Parse(line);
                        if (doc.RootElement.TryGetProperty("content", out var contentElem))
                        {
                            string? c = contentElem.GetString();
                            if (!string.IsNullOrWhiteSpace(c))
                            {
                                lastPlannerContent = c;
                                break;
                            }
                        }
                    }
                    catch { }
                }
            }

            if (encounteredUserAfterPlanner || string.IsNullOrWhiteSpace(lastPlannerContent))
            {
                return new(false, null, null, null);
            }

            if (s_recExecutedRegex.IsMatch(lastPlannerContent))
            {
                return new(false, null, null, null);
            }

            // 1. Neue dedizierte Abschlussblock-Kategorie: "🎯 **Modell-Empfehlung:** <Modell>, <Effort> (Alt: ...)"
            var catMatches = s_recCategoryRegex.Matches(lastPlannerContent);
            if (catMatches.Count > 0)
            {
                string rawValue = catMatches[catMatches.Count - 1].Groups[1].Value.Trim();
                string primaryPart = rawValue;
                string? altPart = null;

                var splitMatch = s_altSplitRegex.Match(rawValue);
                if (splitMatch.Success)
                {
                    primaryPart = splitMatch.Groups[1].Value.Trim();
                    altPart = splitMatch.Groups[2].Success ? splitMatch.Groups[2].Value.Trim()
                            : splitMatch.Groups[3].Success ? splitMatch.Groups[3].Value.Trim()
                            : splitMatch.Groups[4].Value.Trim();
                }

                var primaryParsed = TryParseSingleModelAndEffort(primaryPart);
                if (primaryParsed != null)
                {
                    var altParsed = TryParseSingleModelAndEffort(altPart);
                    return new(
                        true,
                        primaryParsed.Value.Slug,
                        primaryParsed.Value.DisplayLabel,
                        primaryParsed.Value.ShortLabel,
                        altParsed?.Slug,
                        altParsed?.DisplayLabel,
                        altParsed?.ShortLabel);
                }
            }

            // 2. Fallback für ältere Transkripte: Inline "(Empfehlung: <Modell>, <Effort>)" bei "🔴 'go' erforderlich"
            if (!s_recStatusRegex.IsMatch(lastPlannerContent))
            {
                return new(false, null, null, null);
            }

            var match = s_recRecommendationRegex.Match(lastPlannerContent);
            if (!match.Success)
            {
                return new(true, "gemini-3.8-flash-high", "Gemini 3.8 Flash (High)", "3.8 Flash · High");
            }

            string legacySegment = $"{match.Groups[1].Value.Trim()}, {match.Groups[2].Value.Trim()}";
            var legacyParsed = TryParseSingleModelAndEffort(legacySegment);
            if (legacyParsed == null)
            {
                return new(false, null, null, null);
            }

            return new(true, legacyParsed.Value.Slug, legacyParsed.Value.DisplayLabel, legacyParsed.Value.ShortLabel);
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[ParseModelRecommendation Error] {ex.Message}");
            return new(false, null, null, null);
        }
    }
}
