using Microsoft.UI.Xaml;
using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace AgyCliDashboard;

public sealed partial class MainWindow : Window
{
    private string? _currentRecommendedModelSlug = null;

    private static readonly Regex s_recStatusRegex = new(
        @"(?i)(?:Freigabe-Status:\*\*|Freigabe-Status:).*?(?:🔴|\ud83d\udd34).*?(?:'go'\s*erforderlich|go\s*erforderlich)",
        RegexOptions.Compiled);

    private static readonly Regex s_recRecommendationRegex = new(
        @"(?i)\(Empfehlung:\s*([^,\)]+),\s*([^\)]+)\)",
        RegexOptions.Compiled);

    private static readonly Regex s_recExecutedRegex = new(
        @"(?i)(?:Freigabe-Status:\*\*|Freigabe-Status:).*?(?:🟢|\ud83d\udfe2).*?(?:'go'\s*ausgeführt|Nicht\s*erforderlich)",
        RegexOptions.Compiled);

    private void BtnOneClickGo_Click(object sender, RoutedEventArgs e)
    {
        string? targetSlug = _currentRecommendedModelSlug;
        TelemetryLogger.Log($"[OneClickGo] Clicked. Executing with recommended model: {targetSlug}");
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

    private void BtnDismissOneClickGo_Click(object sender, RoutedEventArgs e)
    {
        HideOneClickGoBar();
    }

    public void HideOneClickGoBar()
    {
        _currentRecommendedModelSlug = null;
        if (UcPromptEditor?.BdrOneClickGoBar != null)
        {
            UcPromptEditor.BdrOneClickGoBar.Visibility = Visibility.Collapsed;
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

        Task.Run(() =>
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

                DispatcherQueue?.TryEnqueue(() =>
                {
                    var curActive = _terminalSessions.FirstOrDefault(t => t.Id == _activeTerminalId);
                    if (curActive == null || !string.Equals(curActive.ConversationId, convId, StringComparison.OrdinalIgnoreCase))
                        return;

                    if (rec.IsGoRequired && !string.IsNullOrEmpty(rec.RecommendedSlug))
                    {
                        _currentRecommendedModelSlug = rec.RecommendedSlug;
                        if (UcPromptEditor?.TxtRecommendedModelBadge != null)
                        {
                            UcPromptEditor.TxtRecommendedModelBadge.Text = rec.DisplayLabel;
                        }
                        if (UcPromptEditor?.BdrOneClickGoBar != null)
                        {
                            UcPromptEditor.BdrOneClickGoBar.Visibility = Visibility.Visible;
                        }
                        TelemetryLogger.Log($"[RecommendationBanner] Shown for {convId}: {rec.DisplayLabel} ({rec.RecommendedSlug})");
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

    internal static (bool IsGoRequired, string? RecommendedSlug, string? DisplayLabel) ParseModelRecommendationFromTranscript(string filePath)
    {
        try
        {
            var tailLines = Services.DatabaseService.ReadTailLinesShared(filePath, 64 * 1024);
            if (tailLines.Count == 0) return (false, null, null);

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
                            lastPlannerContent = contentElem.GetString();
                            break;
                        }
                    }
                    catch { }
                }
            }

            if (encounteredUserAfterPlanner || string.IsNullOrWhiteSpace(lastPlannerContent))
            {
                return (false, null, null);
            }

            if (s_recExecutedRegex.IsMatch(lastPlannerContent))
            {
                return (false, null, null);
            }

            if (!s_recStatusRegex.IsMatch(lastPlannerContent))
            {
                return (false, null, null);
            }

            var match = s_recRecommendationRegex.Match(lastPlannerContent);
            if (!match.Success)
            {
                return (true, "gemini-3.8-flash-high", "Gemini 3.8 Flash (High)");
            }

            string rawModel = match.Groups[1].Value.Trim();
            string rawEffort = match.Groups[2].Value.Trim().ToLowerInvariant();

            if (rawModel.Contains('<') || rawModel.Contains('>'))
            {
                return (false, null, null);
            }

            string baseKey = NormalizeModelBaseKey(rawModel);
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

            string displayModel = baseKey switch
            {
                "gemini-4-argon" => "Gemini 4 Argon",
                "gemini-3-8-flash" => "Gemini 3.8 Flash",
                "claude-opus-5-5" => "Claude Opus 5.5",
                "claude-sonnet-5-5" => "Claude Sonnet 5.5",
                "gpt-oss-120b" => "GPT-OSS 120B",
                _ => rawModel
            };

            string targetSlug = MapOpenRouterToAgyCliModelId(baseKey, $"dummy-{effort}");
            return (true, targetSlug, $"{displayModel} ({effortShort})");
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"[ParseModelRecommendation Error] {ex.Message}");
            return (false, null, null);
        }
    }
}
