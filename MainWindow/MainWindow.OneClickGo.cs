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
        @"(?i)(?:Freigabe-Status:\*\*|Freigabe-Status:).*?(?:🟢|\ud83d\udfe2).*?(?:'go'\s*ausgeführt|nicht\s*erforderlich|keine\s*freigabe)",
        RegexOptions.Compiled);

    private static readonly Regex s_effortExtractRegex = new(
        @"(?i)\b(xhigh|high|med|medium|low|max|minimal|none|niedrig|mittel|hoch)\b",
        RegexOptions.Compiled);

    private static readonly Regex s_genericGeminiRegex = new(
        @"(?i)\b(?:google\s*:\s*)?(?:gemini[\s\-]+)?([0-9]+(?:\.[0-9]+)?[\s\-]*(?:flash|argon|pro)|argon|flash)\b",
        RegexOptions.Compiled);

    private static readonly Regex s_fallbackModelRegex = new(
        @"(?i)\b(opus|sonnet|haiku|gpt[\s\-]*6|codex|gpt[\s\-]*oss|deepseek|llama)\b",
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

    private void ApplyEcoSendButtonVisuals(bool isActionPending = false, bool isFullyMatching = false)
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
            string tooltip;
            if (isActionPending && isFullyMatching)
            {
                tooltip = $"Mit Freigabe senden ('go'): {_currentRecommendedDisplayLabel}\n• Linksklick: 'go' auf aktuellem Modell senden\n• Rechtsklick: Einmalige Modell-Auswahl öffnen\n• [Eingabe] oder blauer Senden-Button: Regulär senden · [Esc]: Ausblenden";
            }
            else if (isActionPending && !isFullyMatching)
            {
                tooltip = $"Mit Freigabe & Modell-Empfehlung senden ('go'): {_currentRecommendedDisplayLabel}\n• Linksklick: Einmalig 'go' mit {_currentRecommendedDisplayLabel} ausführen\n• Rechtsklick: Einmalige Modell-Auswahl öffnen\n• [Eingabe] oder blauer Senden-Button: Aktuelles Standardmodell nutzen · [Esc]: Empfehlung ausblenden";
            }
            else
            {
                tooltip = $"Mit Modell-Empfehlung senden: {_currentRecommendedDisplayLabel}\n• Linksklick: Einmalig mit {_currentRecommendedDisplayLabel} ausführen\n• Rechtsklick: Einmalige Modell-Auswahl öffnen\n• [Eingabe] oder blauer Senden-Button: Aktuelles Standardmodell nutzen · [Esc]: Empfehlung ausblenden";
            }

            string quotaContext = "";
            var quota = _cachedUserQuota;
            if (quota != null && quota.IsSuccess)
            {
                if (quota.BurnOpportunity?.IsActive == true)
                {
                    quotaContext = $"\n⚡ 7d-Wochen-Endspurt: Wochen-Reset in {Services.AgyQuotaService.FormatTimeSpanHuman(quota.BurnOpportunity.TimeToReset)} · Volle Rechenleistung freigegeben";
                }
                else if (quota.BurnRateAnalysis?.OverallAlertLevel is Services.QuotaAlertLevel.Warning or Services.QuotaAlertLevel.Critical)
                {
                    quotaContext = "\n⚠️ Kontingent-Sparmodus: Defensiver Token-Verbrauch aktiv";
                }
            }

            tooltip += quotaContext;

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
                        string? effectiveCurrent = GetEffectiveActiveModelSlug(curActive);
                        bool isFullyMatching = IsModelAndEffortMatchingActive(rec.RecommendedSlug, effectiveCurrent);

                        // Wenn eine Freigabe-Aktion ('go' / 'deploy') ansteht, bleibt der grüne One-Click-Go-Button
                        // IMMER sichtbar, damit der Benutzer bequem per Klick 'go' absenden kann!
                        // Nur wenn KEINE Freigabe erforderlich ist UND das empfohlene Modell samt Effort
                        // bereits exakt aktiv ist, wird der Button ausgeblendet.
                        if (!rec.IsActionPending && isFullyMatching)
                        {
                            HideOneClickGoBar();
                            TelemetryLogger.Log($"[EcoSend] Suppressed for {convId}: model and effort already active ({rec.RecommendedSlug}) and no action pending");
                            return;
                        }

                        _currentRecommendedModelSlug = rec.RecommendedSlug;
                        _currentRecommendedDisplayLabel = rec.DisplayLabel;
                        _currentRecommendedShortLabel = rec.ShortLabel;

                        ApplyEcoSendButtonVisuals(rec.IsActionPending, isFullyMatching);
                        TelemetryLogger.Log($"[EcoSend] Active for {convId}: {rec.DisplayLabel} ({rec.RecommendedSlug}), IsActionPending={rec.IsActionPending}, IsFullyMatching={isFullyMatching}");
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

    private string? GetEffectiveActiveModelSlug(TerminalTabSession session)
    {
        try
        {
            if (session.Control?.ConPTYTerm != null)
            {
                string? footerModel = Helpers.TerminalBufferManager.TryExtractActiveModelFromFooter(session.Control.ConPTYTerm);
                if (!string.IsNullOrWhiteSpace(footerModel))
                {
                    var parsed = TryParseSingleModelAndEffort(footerModel);
                    if (parsed != null && !string.IsNullOrEmpty(parsed.Value.Slug))
                    {
                        return parsed.Value.Slug;
                    }
                    return footerModel;
                }
            }
        }
        catch { }

        if (!string.IsNullOrWhiteSpace(session.PreselectedOneShotModelId))
            return session.PreselectedOneShotModelId;

        if (!string.IsNullOrWhiteSpace(session.PendingRevertModelId))
            return session.PendingRevertModelId;

        if (!string.IsNullOrWhiteSpace(session.LastEnforcedModelSlug))
            return session.LastEnforcedModelSlug;

        if (!string.IsNullOrEmpty(session.ConversationId))
        {
            string chatModel = LoadChatModel(session.ConversationId);
            if (!string.IsNullOrWhiteSpace(chatModel))
                return chatModel;
        }

        if (!string.IsNullOrWhiteSpace(_currentModelId))
            return _currentModelId;

        return LoadAgyModelFromSettings();
    }

    internal sealed record ParsedModelRecommendation(
        bool HasRecommendation,
        string? RecommendedSlug,
        string? DisplayLabel,
        string? ShortLabel,
        bool IsActionPending = false);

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

        bool isArgon = false;
        string rawEffort = "high";

        // 1. Effort extrahieren (beliebige Trenner: Komma, Bindestrich, Bullet, Doppelpunkt, Klammer etc.)
        var effortMatch = s_effortExtractRegex.Match(cleaned);
        if (effortMatch.Success)
        {
            rawEffort = effortMatch.Value.Trim().ToLowerInvariant();
        }

        // 2. Primär: Gemini-Modell dynamisch und versions-agnostisch erkennen
        var geminiMatch = s_genericGeminiRegex.Match(cleaned);
        if (geminiMatch.Success)
        {
            string modelToken = geminiMatch.Groups[1].Value.ToLowerInvariant();
            isArgon = modelToken.Contains("argon") || modelToken.Contains("pro");
        }
        else
        {
            // 3. Fallback: Drittanbieter-Modell auf das passende Gemini-Tier mappen
            var fallbackMatch = s_fallbackModelRegex.Match(cleaned);
            if (!fallbackMatch.Success)
            {
                return null;
            }

            string fallbackToken = fallbackMatch.Groups[1].Value.ToLowerInvariant();
            isArgon = fallbackToken.Contains("opus") || fallbackToken.Contains("6") || fallbackToken.Contains("codex");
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
            var tailLines = Services.DatabaseService.ReadTailLinesShared(filePath, 512 * 1024);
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
                    catch
                    {
                        // Fallback: Falls die Zeile sehr lang war oder JSON-Parsing scheitert, aber Modell-Empfehlung enthält
                        if (line.Contains("Modell-Empfehlung", StringComparison.OrdinalIgnoreCase))
                        {
                            var directMatch = s_recCategoryRegex.Match(line);
                            if (directMatch.Success)
                            {
                                lastPlannerContent = directMatch.Value;
                                break;
                            }
                        }
                    }
                }
            }

            if (encounteredUserAfterPlanner || string.IsNullOrWhiteSpace(lastPlannerContent))
            {
                return new(false, null, null, null, false);
            }

            if (s_recExecutedRegex.IsMatch(lastPlannerContent))
            {
                return new(false, null, null, null, false);
            }

            bool isActionPending = s_recStatusRegex.IsMatch(lastPlannerContent) ||
                                   lastPlannerContent.Contains("deploy erforderlich", StringComparison.OrdinalIgnoreCase);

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
                        parsed.Value.ShortLabel,
                        isActionPending);
                }
                return new(false, null, null, null, false);
            }

            // 2. Fallback für ältere Transkripte: Inline "(Empfehlung: <Modell>, <Effort>)" bei "🔴 'go' erforderlich"
            if (!isActionPending)
            {
                return new(false, null, null, null, false);
            }

            var match = s_recRecommendationRegex.Match(lastPlannerContent);
            if (!match.Success)
            {
                return new(true, "gemini-3.8-flash-high", "Gemini 3.8 Flash (High)", "3.8 Flash · High", true);
            }

            string legacySegment = $"{match.Groups[1].Value.Trim()}, {match.Groups[2].Value.Trim()}";
            var legacyParsed = TryParseSingleModelAndEffort(legacySegment);
            if (legacyParsed == null)
            {
                return new(false, null, null, null, false);
            }

            return new(true, legacyParsed.Value.Slug, legacyParsed.Value.DisplayLabel, legacyParsed.Value.ShortLabel, true);
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[ParseModelRecommendation Error] {ex.Message}");
            return new(false, null, null, null);
        }
    }
}
