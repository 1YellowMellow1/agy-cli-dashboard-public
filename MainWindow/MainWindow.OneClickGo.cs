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

    private static readonly Regex s_geminiModelAndEffortRegex = new(
        @"(?i)\b(?:google\s*:\s*)?(?:gemini[\s\-]+)?(4(?:[\.\-]0)?[\s\-]*argon|argon|3[\.\-][78][\s\-]*flash|flash)\b(?:[\s,·\-\(\[:]+(low|med|medium|high|niedrig|mittel|hoch)\b)?",
        RegexOptions.Compiled);

    private static readonly Regex s_fallbackModelAndEffortRegex = new(
        @"(?i)\b(opus|sonnet|haiku|gpt[\s\-]*6|codex|gpt[\s\-]*oss)\b[^,\(\n]*?(?:[\s,·\-\(\[:]+(low|med|medium|high|niedrig|mittel|hoch)\b)?",
        RegexOptions.Compiled);

    private void BtnOneClickGo_Click(object sender, RoutedEventArgs e)
    {
        string? targetSlug = _currentRecommendedModelSlug;
        TelemetryLogger.Log($"[EcoSend] Clicked. Executing with recommended Gemini model: {targetSlug}");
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
        ShowOneShotSendFlyout();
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
            UcPromptEditor.TxtEcoSendModelLabel.Text = _currentRecommendedShortLabel ?? _currentRecommendedDisplayLabel ?? "3.8 Flash · High";
        }

        if (UcPromptEditor.BtnEcoSendMessage != null)
        {
            string tooltip = $"Mit Gemini-Empfehlung senden ('go'): {_currentRecommendedDisplayLabel}\n• Linksklick oder [Eingabe]: Einmalig mit {_currentRecommendedDisplayLabel} ausführen\n• Rechtsklick: Einmalige Modell-Auswahl öffnen\n• Blauer Senden-Button: Aktuelles Standardmodell nutzen · [Esc]: Empfehlung ausblenden";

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

                    // Flacker-Schutz: Wenn ein Prompt gerade abgesendet wird, ein Turn aussteht oder innerhalb der Dispatch-Grace-Period liegt,
                    // darf die alte Empfehlung keinesfalls wieder eingeblendet werden!
                    if (_isPromptDispatching || curActive.HasPendingTurn || ShouldIgnoreIdleDuringDispatchGrace(curActive))
                    {
                        HideOneClickGoBar();
                        return;
                    }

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

                        ApplyEcoSendButtonVisuals();
                        TelemetryLogger.Log($"[EcoSend] Active for {convId}: {rec.DisplayLabel} ({rec.RecommendedSlug})");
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
        string? ShortLabel);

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

        bool isArgon;
        string rawEffort = "high";

        // 1. Primär: Erstes explizit genanntes Gemini-Modell im String suchen (ignoriert Klammerzusätze wie "(oder Standardmodell...)" automatisch)
        var geminiMatch = s_geminiModelAndEffortRegex.Match(cleaned);
        if (geminiMatch.Success)
        {
            string modelToken = geminiMatch.Groups[1].Value;
            isArgon = modelToken.Contains("argon", StringComparison.OrdinalIgnoreCase);
            if (geminiMatch.Groups[2].Success)
            {
                rawEffort = geminiMatch.Groups[2].Value.Trim().ToLowerInvariant();
            }
        }
        else
        {
            // 2. Fallback: Falls ein Nicht-Gemini-Modell (Claude/GPT) ohne Gemini-Alternative genannt wurde, strikt auf das passende Gemini-Modell mappen
            var fallbackMatch = s_fallbackModelAndEffortRegex.Match(cleaned);
            if (!fallbackMatch.Success)
            {
                return null;
            }

            string fallbackToken = fallbackMatch.Groups[1].Value;
            isArgon = fallbackToken.Contains("opus", StringComparison.OrdinalIgnoreCase) ||
                      fallbackToken.Contains("6", StringComparison.OrdinalIgnoreCase);
            if (fallbackMatch.Groups[2].Success)
            {
                rawEffort = fallbackMatch.Groups[2].Value.Trim().ToLowerInvariant();
            }
        }

        string effort = rawEffort switch
        {
            "low" or "niedrig" => "low",
            "med" or "medium" or "mittel" => "medium",
            _ => "high"
        };

        string effortShort = effort switch
        {
            "low" => "Low",
            "medium" => "Med",
            _ => "High"
        };

        string targetSlug = isArgon
            ? $"gemini-4-argon-{effort}"
            : $"gemini-3.8-flash-{effort}";

        string displayModel = isArgon ? "Gemini 4 Argon" : "Gemini 3.8 Flash";
        string shortModel = isArgon ? $"4 Argon · {effortShort}" : $"3.8 Flash · {effortShort}";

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

            // 1. Dedizierte Abschlussblock-Kategorie: "🎯 **Modell-Empfehlung:** <Gemini-Modell>, <Effort>"
            var catMatches = s_recCategoryRegex.Matches(lastPlannerContent);
            if (catMatches.Count > 0)
            {
                string rawValue = catMatches[catMatches.Count - 1].Groups[1].Value.Trim();
                var parsed = TryParseSingleModelAndEffort(rawValue);
                if (parsed != null)
                {
                    return new(
                        true,
                        parsed.Value.Slug,
                        parsed.Value.DisplayLabel,
                        parsed.Value.ShortLabel);
                }
                return new(false, null, null, null);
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
