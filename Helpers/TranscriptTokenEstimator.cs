using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgyCliDashboard.Services;

namespace AgyCliDashboard.Helpers;

public static class TranscriptTokenEstimator
{
    private static readonly Regex TruncatedBytesRegex = new(
        @"<truncated\s+(\d+)\s+bytes>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string ResolveActiveTranscriptPath(string convId)
    {
        if (string.IsNullOrEmpty(convId)) return string.Empty;
        string logDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".gemini", "antigravity-cli", "brain", convId, ".system_generated", "logs");
        string fullPath = Path.Combine(logDir, "transcript_full.jsonl");
        if (File.Exists(fullPath) && new FileInfo(fullPath).Length > 0)
        {
            return fullPath;
        }
        return Path.Combine(logDir, "transcript.jsonl");
    }

    public static List<string> ReadTranscriptLinesWindow(string filePath, long maxTailBytes, out bool wasTailSeeked)
    {
        wasTailSeeked = false;
        var lines = new List<string>(256);
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536);
        if (maxTailBytes > 0 && fs.Length > maxTailBytes)
        {
            fs.Seek(-maxTailBytes, SeekOrigin.End);
            wasTailSeeked = true;
        }
        using var reader = new StreamReader(fs, Encoding.UTF8);
        if (wasTailSeeked)
        {
            // Mögliche angeschnittene erste Zeile nach Seek überspringen
            reader.ReadLine();
        }
        string? l;
        while ((l = reader.ReadLine()) != null)
        {
            if (!string.IsNullOrWhiteSpace(l))
            {
                lines.Add(l);
            }
        }
        return lines;
    }

    public static (int Tokens, bool IsExact, int UserTokens, int AgentTokens, int ToolTokens) ParseHistoryTokensFromDisk(string brainPath)
    {
        try
        {
            // Prefer transcript_full.jsonl if available to avoid undercounting truncated tool contents
            string fileToRead = brainPath;
            if (brainPath.EndsWith("transcript.jsonl", StringComparison.OrdinalIgnoreCase))
            {
                string fullCandidate = brainPath.Substring(0, brainPath.Length - "transcript.jsonl".Length) + "transcript_full.jsonl";
                if (File.Exists(fullCandidate) && new FileInfo(fullCandidate).Length > 0)
                {
                    fileToRead = fullCandidate;
                }
            }

            const long TailSeekWindowBytes = 2 * 1024 * 1024; // 2 MB Tail-Window verhindert 80-MB-Full-Scans
            var lines = ReadTranscriptLinesWindow(fileToRead, TailSeekWindowBytes, out bool wasTailSeeked);
            if (lines.Count == 0)
            {
                return (0, false, 0, 0, 0);
            }

            // 1. Check if the latest turn(s) contain exact API usageMetadata / usage tokens
            int latestUsageIndex = -1;
            int? latestUsageTokens = null;

            for (int i = lines.Count - 1; i >= 0; i--)
            {
                int? usageTokens = ExtractExactUsageTokens(lines[i]);
                if (usageTokens.HasValue && usageTokens.Value > 0)
                {
                    latestUsageIndex = i;
                    latestUsageTokens = usageTokens.Value;
                    break;
                }
            }

            // Fallback / Slice detection: Scan backwards to locate the latest Compaction / Summary checkpoint
            int lastCompactionIndex = -1;
            for (int i = lines.Count - 1; i >= 0; i--)
            {
                if (IsCompactionOrSummaryLine(lines[i]))
                {
                    lastCompactionIndex = i;
                    break;
                }
            }

            // Falls im 2-MB-Tail weder exakte Server-Tokens noch ein Compaction-Checkpoint lagen,
            // einmalig auf Voll-Scan ab Byte 0 zurückfallen, damit die Heuristik vollständig bleibt.
            if (wasTailSeeked && latestUsageIndex < 0 && lastCompactionIndex < 0)
            {
                lines = ReadTranscriptLinesWindow(fileToRead, 0, out _);
                if (lines.Count == 0)
                {
                    return (0, false, 0, 0, 0);
                }

                for (int i = lines.Count - 1; i >= 0; i--)
                {
                    int? usageTokens = ExtractExactUsageTokens(lines[i]);
                    if (usageTokens.HasValue && usageTokens.Value > 0)
                    {
                        latestUsageIndex = i;
                        latestUsageTokens = usageTokens.Value;
                        break;
                    }
                }

                for (int i = lines.Count - 1; i >= 0; i--)
                {
                    if (IsCompactionOrSummaryLine(lines[i]))
                    {
                        lastCompactionIndex = i;
                        break;
                    }
                }
            }

            double accumulatedTokens = 0;
            double userTokensAccum = 0;
            double agentTokensAccum = 0;
            double toolTokensAccum = 0;
            bool isExact = false;

            int startIndex = (lastCompactionIndex >= 0) ? lastCompactionIndex : 0;
            for (int i = startIndex; i < lines.Count; i++)
            {
                var (t, u, a, tl) = CategorizeAndEstimateTokensForJsonLine(lines[i]);
                userTokensAccum += u;
                agentTokensAccum += a;
                toolTokensAccum += tl;

                // Only accumulate heuristic total if no server exact usage was found or if step occurred after server usage
                if (latestUsageIndex < 0 || i > latestUsageIndex)
                {
                    accumulatedTokens += t;
                }
            }

            if (latestUsageIndex >= 0 && latestUsageTokens.HasValue)
            {
                isExact = true;
                accumulatedTokens += latestUsageTokens.Value;
            }

            int computedTokens = (int)Math.Max(0, Math.Ceiling(accumulatedTokens));
            int computedUser = (int)Math.Max(0, Math.Ceiling(userTokensAccum));
            int computedAgent = (int)Math.Max(0, Math.Ceiling(agentTokensAccum));
            int computedTool = (int)Math.Max(0, Math.Ceiling(toolTokensAccum));
            return (computedTokens, isExact, computedUser, computedAgent, computedTool);
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"ParseHistoryTokensFromDisk Error: {ex.Message}");
            return (0, false, 0, 0, 0);
        }
    }

    public static int? ExtractExactUsageTokens(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;

        // Fast string pre-filter: skip expensive JSON parsing if no token-related keywords exist
        if (!line.Contains("usage", StringComparison.OrdinalIgnoreCase) &&
            !line.Contains("tokens", StringComparison.OrdinalIgnoreCase) &&
            !line.Contains("totalTokenCount", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;

            // 0. Native Antigravity CLI step metrics (top-level input_tokens + cache_read_tokens + output_tokens)
            int agyIn = (root.TryGetProperty("input_tokens", out var inTok) && inTok.TryGetInt32(out int inVal)) ? inVal : 0;
            int agyCache = (root.TryGetProperty("cache_read_tokens", out var cTok) && cTok.TryGetInt32(out int cVal)) ? cVal : 0;
            int agyOut = (root.TryGetProperty("output_tokens", out var oTok) && oTok.TryGetInt32(out int oVal)) ? oVal : 0;
            if (agyIn + agyCache > 0)
            {
                return agyIn + agyCache + agyOut;
            }

            // 1. Google Gemini: usageMetadata (camelCase) or usage_metadata (snake_case)
            if (root.TryGetProperty("usageMetadata", out var um) || root.TryGetProperty("usage_metadata", out um))
            {
                if (um.ValueKind == JsonValueKind.Object)
                {
                    if (um.TryGetProperty("totalTokenCount", out var tt) && tt.TryGetInt32(out int total)) return total;
                    if (um.TryGetProperty("total_token_count", out var tt2) && tt2.TryGetInt32(out int total2)) return total2;
                    if (um.TryGetProperty("promptTokenCount", out var pt) && pt.TryGetInt32(out int prompt)) return prompt;
                    if (um.TryGetProperty("prompt_token_count", out var pt2) && pt2.TryGetInt32(out int prompt2)) return prompt2;
                }
            }

            // 2. OpenAI / OpenRouter / Claude: usage
            if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                if (usage.TryGetProperty("total_tokens", out var tt) && tt.TryGetInt32(out int total)) return total;
                if (usage.TryGetProperty("prompt_tokens", out var pt) && pt.TryGetInt32(out int prompt))
                {
                    int comp = (usage.TryGetProperty("completion_tokens", out var ct) && ct.TryGetInt32(out int c)) ? c : 0;
                    return prompt + comp;
                }
                if (usage.TryGetProperty("input_tokens", out var it) && it.TryGetInt32(out int input))
                {
                    int output = (usage.TryGetProperty("output_tokens", out var ot) && ot.TryGetInt32(out int o)) ? o : 0;
                    return input + output;
                }
            }

            // 3. Generic tokens object / field
            if (root.TryGetProperty("tokens", out var tokens))
            {
                if (tokens.ValueKind == JsonValueKind.Number && tokens.TryGetInt32(out int directCount)) return directCount;
                if (tokens.ValueKind == JsonValueKind.Object)
                {
                    if (tokens.TryGetProperty("total", out var tt) && tt.TryGetInt32(out int total)) return total;
                    if (tokens.TryGetProperty("input", out var inp) && inp.TryGetInt32(out int i))
                    {
                        int outp = (tokens.TryGetProperty("output", out var o) && o.TryGetInt32(out int outVal)) ? outVal : 0;
                        return i + outp;
                    }
                }
            }
        }
        catch { }

        return null;
    }

    public static bool IsCompactionOrSummaryLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return false;

        // 1. Direct /compact slash command in transcript
        if (line.Contains("/compact", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // 2. Skip normal user inputs
        if (line.Contains("\"type\":\"USER_INPUT\"", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // 3. Explicit JSON type markers for compactions
        if (line.Contains("\"type\":\"SUMMARY\"", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("\"type\":\"COMPACT\"", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("\"type\":\"COMPACTION\"", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("\"type\":\"CONTEXT_SUMMARY\"", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("\"type\":\"CONTEXT_RESET\"", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // 4. CHECKPOINT: In AGY, CHECKPOINT is used for git/state snapshots AND for resumes from compactions.
        // We must ONLY treat it as a compaction boundary if it explicitly carries compaction/truncation content!
        if (line.Contains("\"type\":\"CHECKPOINT\"", StringComparison.OrdinalIgnoreCase))
        {
            return line.Contains("Resuming from a compaction", StringComparison.OrdinalIgnoreCase) ||
                   line.Contains("lost access to the full conversation history", StringComparison.OrdinalIgnoreCase) ||
                   line.Contains("<summary>", StringComparison.OrdinalIgnoreCase) ||
                   line.Contains("<context_summary>", StringComparison.OrdinalIgnoreCase) ||
                   line.Contains("<!-- context_compacted -->", StringComparison.OrdinalIgnoreCase);
        }

        // 5. Context summary markers in content (exclude bare HTML5 <summary> tags to avoid false positives in web code)
        if (line.Contains("<context_summary>", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("<conversation_summary>", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Auto-Compacted", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Context compacted", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Conversation compacted", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Context truncated", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Chat komprimiert", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Chatverlauf komprimiert", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("<!-- context_compacted -->", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    public static (double Total, double User, double Agent, double Tool) CategorizeAndEstimateTokensForJsonLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return (0, 0, 0, 0);

        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;

            string source = root.TryGetProperty("source", out var sProp) ? (sProp.GetString() ?? "") : "";
            string type = root.TryGetProperty("type", out var tProp) ? (tProp.GetString() ?? "") : "";

            double user = 0;
            double agent = 0;
            double tool = 0;

            if (root.TryGetProperty("content", out var contentProp) && contentProp.ValueKind == JsonValueKind.String)
            {
                string text = contentProp.GetString() ?? "";
                if (!string.IsNullOrEmpty(text))
                {
                    double cTokens = text.Length / 3.6;

                    // If content was truncated in transcript.jsonl (e.g. "<truncated 1234 bytes>"), add the bounded truncated volume
                    if (text.Contains("<truncated ", StringComparison.OrdinalIgnoreCase))
                    {
                        var truncMatch = TruncatedBytesRegex.Match(text);
                        if (truncMatch.Success && int.TryParse(truncMatch.Groups[1].Value, out int truncatedBytes))
                        {
                            // In AGY CLI, truncated tool outputs are capped before being sent to the model context.
                            // Cap extra truncated tokens so massive disk files don't inject millions of phantom tokens.
                            double extraTokens = Math.Min(12000.0, truncatedBytes / 3.6);
                            cTokens = Math.Min(15000.0, cTokens + extraTokens);
                        }
                    }

                    if (text.Contains("Showing binary file of type", StringComparison.OrdinalIgnoreCase))
                    {
                        string lower = text.ToLowerInvariant();
                        if (lower.Contains("video/") || lower.Contains(".mp4") || lower.Contains(".webm") || lower.Contains(".mov"))
                        {
                            cTokens = 4000.0;
                        }
                        else if (lower.Contains("image/") || lower.Contains(".jpg") || lower.Contains(".jpeg") || lower.Contains(".png") || lower.Contains(".webp"))
                        {
                            cTokens = 1000.0;
                        }
                        else if (lower.Contains("audio/") || lower.Contains(".mp3") || lower.Contains(".wav"))
                        {
                            cTokens = 2000.0;
                        }
                        else if (lower.Contains("pdf"))
                        {
                            cTokens = 2500.0;
                        }
                        else
                        {
                            cTokens = 1000.0;
                        }
                    }

                    if (string.Equals(source, "USER_EXPLICIT", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(source, "USER", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(type, "USER_INPUT", StringComparison.OrdinalIgnoreCase))
                    {
                        user += cTokens;
                    }
                    else if (string.Equals(source, "MODEL", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(type, "PLANNER_RESPONSE", StringComparison.OrdinalIgnoreCase))
                    {
                        agent += cTokens;
                    }
                    else
                    {
                        tool += cTokens;
                    }
                }
            }

            if (root.TryGetProperty("media", out var mediaProp) && mediaProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var m in mediaProp.EnumerateArray())
                {
                    string mime = m.TryGetProperty("mime_type", out var mt) ? (mt.GetString() ?? "").ToLowerInvariant() : "";
                    if (mime.StartsWith("video/")) tool += 4000.0;
                    else if (mime.StartsWith("image/")) tool += 1000.0;
                    else if (mime.StartsWith("audio/")) tool += 2000.0;
                    else tool += 1000.0;
                }
            }

            if (root.TryGetProperty("thinking", out var thinkingProp) && thinkingProp.ValueKind == JsonValueKind.String)
            {
                string thinkingText = thinkingProp.GetString() ?? "";
                if (!string.IsNullOrEmpty(thinkingText))
                {
                    agent += thinkingText.Length / 3.6;
                }
            }

            if (root.TryGetProperty("tool_calls", out var toolCallsProp) && toolCallsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var tc in toolCallsProp.EnumerateArray())
                {
                    tool += 45; // Overhead per tool call
                    if (tc.TryGetProperty("arguments", out var argsProp) || tc.TryGetProperty("args", out argsProp) || tc.TryGetProperty("parameters", out argsProp))
                    {
                        string rawArgs = argsProp.GetRawText();
                        if (!string.IsNullOrEmpty(rawArgs))
                        {
                            tool += rawArgs.Length / 3.6;
                        }
                    }
                    else
                    {
                        string rawTc = tc.GetRawText();
                        if (!string.IsNullOrEmpty(rawTc) && rawTc.Length > 50)
                        {
                            tool += rawTc.Length / 3.6;
                        }
                    }
                }
            }

            double total = 35 + user + agent + tool; // 35 envelope overhead per message step
            return (total, user, agent, tool);
        }
        catch
        {
            // Fallback estimation for non-standard or truncated JSON line
            double fallback = line.Length / 9.0;
            return (fallback, 0, fallback, 0);
        }
    }

    public static (string DisplayName, double MaxTokens, double GreenThreshold, double YellowThreshold) GetModelContextSpecs(
        string model,
        IEnumerable<OpenRouterModelItem>? cachedOpenRouterModels)
    {
        var (displayName, maxTokens, greenThreshold, yellowThreshold, _, _) = GetModelContextSpecsDetailed(model, cachedOpenRouterModels);
        return (displayName, maxTokens, greenThreshold, yellowThreshold);
    }

    public static (string DisplayName, double MaxTokens, double GreenThreshold, double YellowThreshold, double MaxOutputTokens, string OutputLimitHint) GetModelContextSpecsDetailed(
        string model,
        IEnumerable<OpenRouterModelItem>? cachedOpenRouterModels)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            model = "gemini-3.8-flash-high";
        }

        string lower = model.ToLowerInvariant().Trim();
        string norm = lower.Replace("-", " ").Replace("_", " ");
        string reasoningSuffix = "";
        bool isHighEffort = false;

        if (lower.EndsWith("-high") || lower.Contains("-high") || lower.Contains(" (high)") || lower.EndsWith(" high"))
        {
            reasoningSuffix = " (High)";
            isHighEffort = true;
        }
        else if (lower.EndsWith("-medium") || lower.Contains("-medium") || lower.Contains(" (medium)") || lower.EndsWith(" medium"))
        {
            reasoningSuffix = " (Medium)";
        }
        else if (lower.EndsWith("-low") || lower.Contains("-low") || lower.Contains(" (low)") || lower.EndsWith(" low"))
        {
            reasoningSuffix = " (Low)";
        }
        else if (lower.Contains("thinking") || lower.Contains("-thinking"))
        {
            reasoningSuffix = " (Thinking)";
            isHighEffort = true;
        }

        // 1. Gemini 4 Argon (agy: gemini-4-argon-low/medium/high) -> 1.048.576 Tokens (Unified Context)
        // Output: 65.536 Tokens synchron (inkl. Thinking, min. 32k empfohlen) / bis 1.048.576 via Long Decode (background=true, 64k Hops)
        if (norm.Contains("gemini 4") || norm.Contains("argon"))
        {
            double green = isHighEffort ? 150000.0 : 180000.0;
            double yellow = isHighEffort ? 400000.0 : 450000.0;
            return ($"Gemini 4 Argon{reasoningSuffix}", 1048576.0, green, yellow, 65536.0, "65.536 Tokens synchron (inkl. Thinking) · bis 1M Long Decode");
        }

        // 2. Gemini 3.8 Flash (agy: gemini-3.8-flash-low/medium/high) -> 1.048.576 Tokens (1M)
        // Output: 65.536 Tokens (inkl. Thinking)
        if (norm.Contains("gemini 3.8") || norm.Contains("3.8 flash"))
        {
            double green = isHighEffort ? 85000.0 : 100000.0;
            double yellow = isHighEffort ? 250000.0 : 280000.0;
            return ($"Gemini 3.8 Flash{reasoningSuffix}", 1048576.0, green, yellow, 65536.0, "65.536 Tokens (inkl. Thinking)");
        }

        // 3. Claude Opus 5.5 (agy: claude-opus-5-5-low/medium/high) -> 1.000.000 Tokens (1M nativ, AGY Checkpointer @ 840k)
        // Output: 128.000 Tokens (Adaptive Thinking)
        if (norm.Contains("claude") && (norm.Contains("opus 5.5") || norm.Contains("opus 5 5") || (norm.Contains("opus") && (norm.Contains("5.5") || norm.Contains("5 5")))))
        {
            double green = isHighEffort ? 160000.0 : 200000.0;
            double yellow = isHighEffort ? 450000.0 : 500000.0;
            return ($"Claude Opus 5.5{reasoningSuffix}", 1000000.0, green, yellow, 128000.0, "128.000 Tokens (Adaptive Thinking · AGY Checkpointer @ 840k)");
        }

        // 4. Claude Sonnet 5.5 (agy: claude-sonnet-5-5-low/medium/high) -> 1.000.000 Tokens (1M nativ, AGY Checkpointer @ 840k)
        // Output: 128.000 Tokens (Hybrid Reasoning)
        if (norm.Contains("claude") && (norm.Contains("sonnet 5.5") || norm.Contains("sonnet 5 5") || (norm.Contains("sonnet") && (norm.Contains("5.5") || norm.Contains("5 5")))))
        {
            double green = isHighEffort ? 120000.0 : 150000.0;
            double yellow = isHighEffort ? 350000.0 : 400000.0;
            return ($"Claude Sonnet 5.5{reasoningSuffix}", 1000000.0, green, yellow, 128000.0, "128.000 Tokens (Hybrid Reasoning · AGY Checkpointer @ 840k)");
        }

        // 5. OpenAI GPT-OSS 120B (agy: gpt-oss-120b-medium) -> 131.072 Tokens (128k RoPE/YaRN; AGY Checkpointer Limit @ 80k / Threshold @ 50k)
        // Architektur: 117B MoE mit 5,1B aktiven Parametern, alternierende 128-Token Banded Window Attention & 64:8 GQA
        if (norm.Contains("gpt oss") || norm.Contains("120b"))
        {
            return ($"GPT-OSS 120B{reasoningSuffix}", 131072.0, 32000.0, 64000.0, 117964.0, "117.964 Tokens API (8.192 AGY Checkpointer · Limit @ 80k)");
        }

        // 6. Gemini 3.7 Flash -> 1.048.576 Tokens (1M)
        if (norm.Contains("gemini 3.7") || norm.Contains("3.7 flash"))
        {
            double green = isHighEffort ? 80000.0 : 95000.0;
            return ($"Gemini 3.7 Flash{reasoningSuffix}", 1048576.0, green, 250000.0, 65536.0, "65.536 Tokens (inkl. Thinking)");
        }

        // 7. Gemini 3.6 Flash -> 1.048.576 Tokens (1M)
        if (norm.Contains("gemini 3.6") || norm.Contains("3.6 flash"))
        {
            return ($"Gemini 3.6 Flash{reasoningSuffix}", 1048576.0, 70000.0, 200000.0, 65536.0, "65.536 Tokens");
        }

        // 8. Claude Haiku 5.5, Claude Fable 5.1 & Claude 4.6-4.8 Extended (1M Context)
        if (norm.Contains("claude") && (norm.Contains("haiku 5.5") || norm.Contains("haiku 5 5") || norm.Contains("fable") ||
            norm.Contains("5.5") || norm.Contains("5 5") || norm.Contains("5.1") || norm.Contains("5 1") ||
            norm.Contains("4.8") || norm.Contains("4.7") || norm.Contains("4.6") || norm.Contains("4 8") || norm.Contains("4 7") || norm.Contains("4 6")))
        {
            if (norm.Contains("haiku"))
            {
                return ($"Claude Haiku 5.5{reasoningSuffix}", 1000000.0, 100000.0, 300000.0, 64000.0, "64.000 Tokens");
            }
            string claudeName = "Claude (1M)";
            if (norm.Contains("fable")) claudeName = "Claude Fable 5.1";
            else if (norm.Contains("opus 4.6") || (norm.Contains("4.6") && norm.Contains("opus")) || (norm.Contains("4 6") && norm.Contains("opus"))) claudeName = "Claude Opus 4.6";
            else if (norm.Contains("sonnet 4.6") || (norm.Contains("4.6") && norm.Contains("sonnet")) || (norm.Contains("4 6") && norm.Contains("sonnet"))) claudeName = "Claude Sonnet 4.6";
            else if (norm.Contains("opus")) claudeName = "Claude Opus (Extended)";
            else if (norm.Contains("sonnet")) claudeName = "Claude Sonnet (Extended)";
            return ($"{claudeName}{reasoningSuffix}", 1000000.0, 140000.0, 420000.0, 128000.0, "128.000 Tokens");
        }

        // 9. OpenAI GPT-6.1 Sol Pro & GPT-6.1 Sol -> 1.100.000 Tokens (1,1M)
        if (norm.Contains("gpt 6.1") || norm.Contains("6.1 sol") || norm.Contains("sol pro"))
        {
            bool isPro = norm.Contains("pro");
            string solName = isPro ? "GPT-6.1 Sol Pro" : "GPT-6.1 Sol";
            double green = isPro ? 160000.0 : 140000.0;
            double yellow = isPro ? 450000.0 : 400000.0;
            return ($"{solName}{reasoningSuffix}", 1100000.0, green, yellow, 128000.0, "128.000 Tokens");
        }

        // 10. OpenAI GPT-5.3-Codex & GPT-5.2-Codex -> 400.000 Tokens (400k)
        if (norm.Contains("gpt 5.3") || norm.Contains("gpt 5.2") || norm.Contains("codex"))
        {
            string codexName = norm.Contains("5.2") ? "GPT-5.2-Codex" : "GPT-5.3-Codex";
            return ($"{codexName}{reasoningSuffix}", 400000.0, 80000.0, 220000.0, 128000.0, "128.000 Tokens");
        }

        // 11. OpenAI o3 Pro & o4 Mini High -> 200.000 Tokens (200k)
        if (norm.Contains("o3 pro") || norm.Contains("o4 mini"))
        {
            if (norm.Contains("o4"))
            {
                return ("OpenAI o4 Mini High", 200000.0, 50000.0, 120000.0, 100000.0, "100.000 Tokens (Reasoning)");
            }
            return ($"OpenAI o3 Pro{reasoningSuffix}", 200000.0, 50000.0, 120000.0, 100000.0, "100.000 Tokens (Reasoning)");
        }

        // 12. DeepSeek V4.1 Flash / V4 Flash Vision / V4 Pro -> 1.000.000 Tokens (1M)
        if (norm.Contains("deepseek") && (norm.Contains("v4") || norm.Contains("4.1") || norm.Contains("4 1")))
        {
            string dsV4Name = "DeepSeek V4.1 Flash";
            if (norm.Contains("vision")) dsV4Name = "DeepSeek V4 Flash Vision";
            else if (norm.Contains("pro")) dsV4Name = "DeepSeek V4 Pro";
            return ($"{dsV4Name}{reasoningSuffix}", 1000000.0, 120000.0, 350000.0, 65536.0, "65.536 Tokens");
        }

        // 13. Meta Llama 4 Scout (1,3M) & Maverick (1M)
        if (norm.Contains("llama 4"))
        {
            if (norm.Contains("scout"))
            {
                return ($"Llama 4 Scout{reasoningSuffix}", 1310720.0, 120000.0, 350000.0, 32768.0, "32.768 Tokens");
            }
            return ($"Llama 4 Maverick{reasoningSuffix}", 1048576.0, 120000.0, 350000.0, 32768.0, "32.768 Tokens");
        }

        // 14. xAI Grok 4.7 / 4.6 -> 500.000 Tokens (500k)
        if (norm.Contains("grok 4"))
        {
            string grokName = norm.Contains("4.6") ? "Grok 4.6" : "Grok 4.7";
            return ($"{grokName}{reasoningSuffix}", 500000.0, 100000.0, 250000.0, 65536.0, "65.536 Tokens");
        }

        // 15. Dynamic lookup from OpenRouter cache for uncalibrated / custom models
        string baseKey = MainWindow.NormalizeModelBaseKey(model);
        var orMatch = cachedOpenRouterModels?.FirstOrDefault(m =>
            string.Equals(m.Id, model, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(m.Name, model, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(m.DisplayName, model, StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrEmpty(m.Id) && model.StartsWith(m.Id, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrEmpty(m.Name) && model.StartsWith(m.Name, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrEmpty(baseKey) && string.Equals(MainWindow.NormalizeModelBaseKey(m.Id), baseKey, StringComparison.OrdinalIgnoreCase)));
        if (orMatch != null && orMatch.ContextLength > 0)
        {
            double max = orMatch.ContextLength;
            string disp = orMatch.DisplayName;
            if (!string.IsNullOrEmpty(reasoningSuffix) && !disp.Contains(reasoningSuffix, StringComparison.OrdinalIgnoreCase))
            {
                disp += reasoningSuffix;
            }
            double maxOut = Math.Min(max, 65536.0);
            return (disp, max, Math.Round(max * 0.15), Math.Round(max * 0.45), maxOut, $"{maxOut:N0} Tokens");
        }

        // 16. Legacy Gemini Pro Models (Gemini 3.1 Pro, 2.5 Pro, 1.5 Pro)
        if (norm.Contains("gemini 3.1 pro") || (norm.Contains("3.1") && norm.Contains("pro")))
        {
            return ($"Gemini 3.1 Pro{reasoningSuffix}", 1048576.0, 120000.0, 350000.0, 65536.0, "65.536 Tokens");
        }
        if (norm.Contains("gemini 2.5 pro") || norm.Contains("gemini 1.5 pro") || (norm.Contains("gemini") && norm.Contains("pro")))
        {
            string proName = "Gemini Pro";
            if (norm.Contains("2.5")) proName = "Gemini 2.5 Pro";
            else if (norm.Contains("1.5")) proName = "Gemini 1.5 Pro";
            return ($"{proName}{reasoningSuffix}", 2000000.0, 150000.0, 500000.0, 65536.0, "65.536 Tokens");
        }

        // 17. Legacy Claude Models (3.7 / 3.5 Sonnet / Haiku) -> 200.000 Tokens
        if (norm.Contains("claude 3.7") || norm.Contains("3.7 sonnet") || (norm.Contains("claude") && norm.Contains("3 7")))
        {
            return ($"Claude 3.7 Sonnet{reasoningSuffix}", 200000.0, 64000.0, 140000.0, 64000.0, "64.000 Tokens");
        }
        if (norm.Contains("claude"))
        {
            string claudeName = "Claude";
            if (norm.Contains("3.5") || norm.Contains("3 5")) claudeName = "Claude 3.5 Sonnet";
            else if (norm.Contains("haiku")) claudeName = "Claude 3.5 Haiku";
            return ($"{claudeName}{reasoningSuffix}", 200000.0, 40000.0, 130000.0, 8192.0, "8.192 Tokens");
        }

        // 18. Legacy OpenAI GPT-4o / GPT-4.5 / o1 / o3 -> 128.000 Tokens
        if (norm.Contains("gpt 4o") || norm.Contains("gpt 4") || norm.Contains("o1") || norm.Contains("o3"))
        {
            string gptName = "GPT-4o";
            if (norm.Contains("o1")) gptName = "OpenAI o1";
            else if (norm.Contains("o3")) gptName = "OpenAI o3";
            else if (norm.Contains("4.5")) gptName = "GPT-4.5";
            return ($"{gptName}{reasoningSuffix}", 128000.0, 32000.0, 80000.0, 16384.0, "16.384 Tokens");
        }

        // 19. Legacy DeepSeek V3 / R1 -> 128.000 Tokens
        if (norm.Contains("deepseek"))
        {
            string dsName = norm.Contains("r1") ? "DeepSeek R1" : "DeepSeek V3";
            return ($"{dsName}{reasoningSuffix}", 128000.0, 32000.0, 80000.0, 16384.0, "16.384 Tokens");
        }

        // 20. Gemini Flash Family Fallback -> 1.048.576 Tokens (1M)
        string displayName = "Gemini Flash";
        if (norm.Contains("3.5")) displayName = "Gemini 3.5 Flash";
        else if (norm.Contains("2.5")) displayName = "Gemini 2.5 Flash";
        else if (norm.Contains("1.5")) displayName = "Gemini 1.5 Flash";

        return ($"{displayName}{reasoningSuffix}", 1048576.0, 85000.0, 250000.0, 65536.0, "65.536 Tokens");
    }

    /// <summary>
    /// Berechnet eine zonen-kalibrierte visuelle Balkenhöhe (0.0 bis 1.0) für das vertikale LED-Meter:
    /// - Grüne Zone (0 .. greenThreshold)       -> 0% bis 40% der Balkenhöhe
    /// - Gelbe Zone (green .. yellowThreshold)  -> 40% bis 75% der Balkenhöhe
    /// - Rote Zone  (yellow .. maxTokens)       -> 75% bis 100% der Balkenhöhe
    /// Dadurch bleibt die Anzeige auch bei 1M-Kontextfenstern in den kritischen Attention-Zonen präzise ablesbar.
    /// </summary>
    public static double CalculateZoneCalibratedBarRatio(double totalTokens, double maxTokens, double greenThreshold, double yellowThreshold)
    {
        if (totalTokens <= 0 || maxTokens <= 0 || double.IsNaN(totalTokens) || double.IsInfinity(totalTokens))
            return 0.0;

        if (greenThreshold <= 0 || yellowThreshold <= greenThreshold || yellowThreshold >= maxTokens)
        {
            return Math.Clamp(totalTokens / maxTokens, 0.0, 1.0);
        }

        if (totalTokens <= greenThreshold)
        {
            return Math.Clamp((totalTokens / greenThreshold) * 0.40, 0.0, 0.40);
        }

        if (totalTokens <= yellowThreshold)
        {
            double span = yellowThreshold - greenThreshold;
            return Math.Clamp(0.40 + ((totalTokens - greenThreshold) / span) * 0.35, 0.40, 0.75);
        }

        double redSpan = maxTokens - yellowThreshold;
        return Math.Clamp(0.75 + ((totalTokens - yellowThreshold) / redSpan) * 0.25, 0.75, 1.0);
    }
}
