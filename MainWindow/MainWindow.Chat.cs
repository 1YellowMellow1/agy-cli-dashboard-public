using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Windows.UI;

namespace AgyCliDashboard;

public sealed partial class MainWindow : Window
{
    private static readonly SolidColorBrush SotaCyanHeaderBrush = new(Color.FromArgb(255, 56, 189, 248));
    private static readonly SolidColorBrush FavAmberHeaderBrush = new(Color.FromArgb(255, 234, 179, 8));
    private static readonly SolidColorBrush Slate148HeaderBrush = new(Color.FromArgb(255, 148, 163, 184));


    private static readonly System.Threading.SemaphoreSlim _dashboardChatConfigLock = new(1, 1);

    private sealed record DashboardChatConfigCacheEntry(string SelectedModel, bool? IsAutoReflexionEnabled);

    private static string GetDashboardChatConfigPath(string convId)
    {
        string brainPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity-cli", "brain");
        return Path.Combine(brainPath, convId, "dashboard_chat.json");
    }

    private static DashboardChatConfigCacheEntry? LoadDashboardChatConfigCached(string convId)
    {
        if (string.IsNullOrWhiteSpace(convId)) return null;
        string path = GetDashboardChatConfigPath(convId);
        return Services.FileTimestampCache.GetOrLoadSync(path, filePath =>
        {
            if (!File.Exists(filePath)) return null;
            string json = File.ReadAllText(filePath);
            using JsonDocument doc = JsonDocument.Parse(json);
            string selectedModel = string.Empty;
            if (doc.RootElement.TryGetProperty("SelectedModel", out JsonElement modelElem))
            {
                selectedModel = modelElem.GetString() ?? string.Empty;
            }
            bool? isAutoReflexion = null;
            if (doc.RootElement.TryGetProperty("IsAutoReflexionEnabled", out JsonElement autoElem) &&
                (autoElem.ValueKind == JsonValueKind.True || autoElem.ValueKind == JsonValueKind.False))
            {
                isAutoReflexion = autoElem.GetBoolean();
            }
            return new DashboardChatConfigCacheEntry(selectedModel, isAutoReflexion);
        });
    }

    private string? ResolveProjectNameForConversation(string convId)
    {
        if (string.IsNullOrEmpty(convId)) return null;
        lock (_allMasterChats)
        {
            var ch = _allMasterChats.FirstOrDefault(c => string.Equals(c.Id, convId, StringComparison.OrdinalIgnoreCase));
            if (ch != null && !string.IsNullOrWhiteSpace(ch.Workspace))
            {
                return Path.GetFileName(ch.Workspace.Trim().TrimEnd('\\', '/'));
            }
        }
        return null;
    }

    private async Task UpdateDashboardChatConfigAsync(string convId, string? newModel = null, bool? newAutoReflexion = null)
    {
        if (string.IsNullOrWhiteSpace(convId)) return;
        await _dashboardChatConfigLock.WaitAsync();
        try
        {
            string path = GetDashboardChatConfigPath(convId);
            string? dir = Path.GetDirectoryName(path);
            if (dir != null) Directory.CreateDirectory(dir);

            string selectedModel = newModel ?? string.Empty;
            bool isAutoReflexion = newAutoReflexion ?? GetProjectAutoReflexionDefault(ResolveProjectNameForConversation(convId));

            if (File.Exists(path))
            {
                try
                {
                    string json = await File.ReadAllTextAsync(path);
                    using JsonDocument doc = JsonDocument.Parse(json);
                    if (newModel == null && doc.RootElement.TryGetProperty("SelectedModel", out JsonElement modelElem))
                    {
                        selectedModel = modelElem.GetString() ?? string.Empty;
                    }
                    if (!newAutoReflexion.HasValue &&
                        doc.RootElement.TryGetProperty("IsAutoReflexionEnabled", out JsonElement autoElem) &&
                        (autoElem.ValueKind == JsonValueKind.True || autoElem.ValueKind == JsonValueKind.False))
                    {
                        isAutoReflexion = autoElem.GetBoolean();
                    }
                }
                catch { }
            }

            var data = new { SelectedModel = selectedModel, IsAutoReflexionEnabled = isAutoReflexion };
            await WriteAllTextAtomicAsync(path, JsonSerializer.Serialize(data));
            Services.FileTimestampCache.Invalidate(path);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"UpdateDashboardChatConfigAsync Error: {ex.Message}");
        }
        finally
        {
            _dashboardChatConfigLock.Release();
        }
    }

    private Task SaveChatModelAsync(string convId, string modelName)
        => UpdateDashboardChatConfigAsync(convId, newModel: modelName);

    private void SaveChatModel(string convId, string modelName)
    {
        _ = SaveChatModelAsync(convId, modelName);
    }

    public Task SaveChatAutoReflexionAsync(string convId, bool isEnabled)
        => UpdateDashboardChatConfigAsync(convId, newAutoReflexion: isEnabled);

    public void SaveChatAutoReflexion(string convId, bool isEnabled)
    {
        _ = SaveChatAutoReflexionAsync(convId, isEnabled);
    }

    public bool LoadChatAutoReflexion(string? convId, string? projectName = null)
    {
        if (!string.IsNullOrWhiteSpace(convId))
        {
            try
            {
                var cached = LoadDashboardChatConfigCached(convId);
                if (cached?.IsAutoReflexionEnabled is bool res)
                {
                    return res;
                }
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"LoadChatAutoReflexion Error: {ex.Message}"); }
        }

        if (string.IsNullOrWhiteSpace(projectName) && !string.IsNullOrEmpty(convId))
        {
            projectName = ResolveProjectNameForConversation(convId);
        }

        return GetProjectAutoReflexionDefault(projectName);
    }

    private string LoadChatModel(string convId)
    {
        try
        {
            return LoadDashboardChatConfigCached(convId)?.SelectedModel ?? string.Empty;
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"LoadChatModel Error: {ex.Message}"); }
        return string.Empty;
    }

    private string LoadAgyModelFromSettings()
    {
        try
        {
            string settingsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity-cli", "settings.json");
            return Services.FileTimestampCache.GetOrLoadSync(settingsPath, filePath =>
            {
                if (File.Exists(filePath))
                {
                    string json = File.ReadAllText(filePath);
                    using JsonDocument doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("model", out JsonElement modelElem))
                    {
                        string? val = modelElem.GetString();
                        if (!string.IsNullOrWhiteSpace(val)) return val.Trim();
                    }
                }
                return string.Empty;
            }) ?? string.Empty;
        }
        catch { }
        return string.Empty;
    }

    private string LoadClawCodeModelFromSettings()
    {
        try
        {
            string userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string clawSettingsPath = Path.Combine(userHome, ".claw", "settings.json");
            return Services.FileTimestampCache.GetOrLoadSync(clawSettingsPath, filePath =>
            {
                if (File.Exists(filePath))
                {
                    string json = File.ReadAllText(filePath);
                    using JsonDocument doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("model", out JsonElement modelElem))
                    {
                        string? val = modelElem.GetString();
                        if (!string.IsNullOrEmpty(val) && val.Contains('/')) return val;
                    }
                }
                return string.Empty;
            }) ?? string.Empty;
        }
        catch { }
        return string.Empty;
    }

    private async Task ShowModelPickerPanel()
    {
        HideCustomPromptEditorPanel();
        if (UcModelPicker != null) UcModelPicker.Visibility = Visibility.Visible;
        if (PnlModelPicker != null) PnlModelPicker.Visibility = Visibility.Visible;
        if (TxtModelSearch != null) TxtModelSearch.Text = string.Empty;
        _modelFilterProvider = "";
        _modelFilterFreeOnly = false;
        _modelFilterFavoritesOnly = false;
        _showPriceScore = false;
        if (BtnTogglePriceScore != null)
        {
            BtnTogglePriceScore.IsChecked = false;
            BtnTogglePriceScore.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 148, 163, 184));
            BtnTogglePriceScore.BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 51, 65, 85));
            BtnTogglePriceScore.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 15, 23, 42));
        }
        var models = await FetchOpenRouterModelsAsync(forceRefresh: false);
        PopulateModelProviderComboBox();
        RenderModelPickerList(models, string.Empty);
    }

    private void HideModelPickerPanel()
    {
        if (UcModelPicker != null) UcModelPicker.Visibility = Visibility.Collapsed;
        if (PnlModelPicker != null) PnlModelPicker.Visibility = Visibility.Collapsed;
    }

    private void BtnModelPickerBack_Click(object sender, RoutedEventArgs e)
    {
        HideModelPickerPanel();
    }

    private async void BtnRefreshModels_Click(object sender, RoutedEventArgs e)
    {
        var models = await FetchOpenRouterModelsAsync(forceRefresh: true);
        RenderModelPickerList(models, TxtModelSearch?.Text ?? string.Empty);
    }

    private void TxtModelSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        RenderModelPickerList(_cachedOpenRouterModels, TxtModelSearch?.Text ?? string.Empty);
    }

    private void RenderModelPickerList(List<OpenRouterModelItem> allModels, string query)
    {
        if (UcModelPicker == null) return;
        query = query.Trim().ToLowerInvariant();

        foreach (var m in allModels)
        {
            m.IsFavorite = _favoriteModelIds.Contains(m.Id);
        }

        var filtered = string.IsNullOrEmpty(query)
            ? allModels.ToList()
            : allModels.Where(m => m.Id.ToLowerInvariant().Contains(query) || m.Name.ToLowerInvariant().Contains(query)).ToList();

        if (!string.IsNullOrEmpty(_modelFilterProvider))
        {
            filtered = filtered.Where(m => string.Equals(m.Provider, _modelFilterProvider, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        if (_modelFilterFreeOnly)
        {
            filtered = filtered.Where(m => m.IsFree).ToList();
        }

        if (_modelFilterFavoritesOnly)
        {
            filtered = filtered.Where(m => m.IsFavorite).ToList();
        }

        if (TxtModelCount != null)
        {
            TxtModelCount.Text = $"({filtered.Count} Modelle)";
        }

        string currentModel = CurrentModelId;

        double maxPrice = 0;
        if (filtered.Count > 0)
        {
            maxPrice = filtered.Max(m => m.PromptPrice + m.CompletionPrice);
        }

        IOrderedEnumerable<OpenRouterModelItem> SortModels(IEnumerable<OpenRouterModelItem> models)
        {
            return _modelSortMode switch
            {
                "price_asc" => models.OrderBy(m => m.PromptPrice).ThenBy(m => m.DisplayName),
                "price_desc" => models.OrderByDescending(m => m.PromptPrice).ThenBy(m => m.DisplayName),
                "ctx_desc" => models.OrderByDescending(m => m.ContextLength).ThenBy(m => m.DisplayName),
                _ => models.OrderBy(m => m.DisplayName)
            };
        }

        // 1. SOTA (State of the Art Frontier-Modelle: 1 Top-Modell pro AI-Lab)
        List<OpenRouterModelItem> sotaModels = new();
        if (!_modelFilterFavoritesOnly)
        {
            sotaModels = GetFrontierModels(filtered);
        }
        var sotaIds = new HashSet<string>(sotaModels.Select(m => m.Id), StringComparer.OrdinalIgnoreCase);

        // 2. Favoriten (persönlich markierte Modelle)
        var favorites = SortModels(filtered.Where(m => m.IsFavorite)).ToList();

        // 3. Alle übrigen Modelle (weder Favorit noch bereits in SOTA enthalten)
        var others = SortModels(filtered.Where(m => !m.IsFavorite && !sotaIds.Contains(m.Id))).ToList();

        var list = new List<ModelPickerListItemViewModel>();

        // SOTA Section rendern
        if (sotaModels.Count > 0)
        {
            list.Add(new ModelPickerHeaderViewModel
            {
                Title = "⚡ STATE OF THE ART",
                HeaderBrush = SotaCyanHeaderBrush,
                ShowTopDivider = false
            });

            foreach (var model in sotaModels)
            {
                list.Add(CreateModelRowViewModel(model, currentModel, maxPrice));
            }
        }

        // Favoriten Section rendern
        if (favorites.Count > 0)
        {
            list.Add(new ModelPickerHeaderViewModel
            {
                Title = "★ FAVORITEN",
                HeaderBrush = FavAmberHeaderBrush,
                ShowTopDivider = sotaModels.Count > 0
            });

            foreach (var model in favorites)
            {
                list.Add(CreateModelRowViewModel(model, currentModel, maxPrice));
            }
        }

        // Restliche Modelle Section rendern
        if (others.Count > 0)
        {
            if (sotaModels.Count > 0 || favorites.Count > 0)
            {
                list.Add(new ModelPickerHeaderViewModel
                {
                    Title = "ALLE OPENROUTER MODELLE",
                    HeaderBrush = Slate148HeaderBrush,
                    ShowTopDivider = true
                });
            }

            foreach (var model in others)
            {
                list.Add(CreateModelRowViewModel(model, currentModel, maxPrice));
            }
        }

        if (filtered.Count == 0)
        {
            list.Add(new ModelPickerHeaderViewModel
            {
                Title = "Keine passenden Modelle gefunden.",
                HeaderBrush = Slate148HeaderBrush,
                ShowTopDivider = false
            });
        }

        VisibleModels.Clear();
        foreach (var item in list)
        {
            VisibleModels.Add(item);
        }
    }

    private static readonly string[] FrontierProviders = new[]
    {
        "anthropic",
        "openai",
        "google",
        "deepseek",
        "x-ai",
        "qwen",
        "meta-llama",
        "mistralai",
        "moonshotai",
        "minimax"
    };

    private List<OpenRouterModelItem> GetFrontierModels(IEnumerable<OpenRouterModelItem> sourceModels)
    {
        var result = new List<OpenRouterModelItem>();
        var modelsList = sourceModels.ToList();

        foreach (var provider in FrontierProviders)
        {
            var candidates = modelsList.Where(m =>
            {
                if (!string.Equals(m.Provider, provider, StringComparison.OrdinalIgnoreCase))
                    return false;

                string id = m.Id.ToLowerInvariant();
                string name = (m.Name ?? string.Empty).ToLowerInvariant();

                // Keine speziellen Varianten (:free, :batch, :exact)
                if (id.EndsWith(":free") || id.EndsWith(":batch") || id.EndsWith(":exact"))
                    return false;

                // Keine Guard- oder Moderationsmodelle
                if (id.Contains("guard") || id.Contains("moderation") || id.Contains("safety"))
                    return false;

                // Keine reinen Bild-, Audio- oder Video-Generatoren
                if (m.IsImageModel || id.Contains("banana") || id.Contains("imagen") ||
                    id.Contains("diffusion") || id.Contains("lyria") ||
                    name.Contains("image") || name.Contains("audio") || name.Contains("clip"))
                    return false;

                return true;
            }).ToList();

            if (candidates.Count == 0) continue;

            // Google: Gemini bevorzugen vor Gemma Open-Weights
            if (string.Equals(provider, "google", StringComparison.OrdinalIgnoreCase))
            {
                var geminis = candidates.Where(m => m.Id.Contains("gemini", StringComparison.OrdinalIgnoreCase)).ToList();
                if (geminis.Count > 0) candidates = geminis;
            }

            // Leichtgewichts- / Mini-Modelle herausfiltern, falls vollwertige Flagships existieren
            var nonLightweight = candidates.Where(m =>
            {
                string id = m.Id.ToLowerInvariant();
                return !(id.Contains("haiku") || id.Contains("flash-lite") || id.Contains("nano") ||
                         id.Contains("scout") || id.Contains("small") || id.Contains("-lite") ||
                         id.Contains("mini") || id.Contains("micro") || id.Contains("ministral") ||
                         id.Contains("devstral"));
            }).ToList();

            if (nonLightweight.Count > 0)
            {
                candidates = nonLightweight;
            }

            // Ranking nach Recency (Created), Flagship-Tier & Benchmark (IntelligenceIndex)
            var topModel = candidates
                .OrderByDescending(m =>
                {
                    string id = m.Id.ToLowerInvariant();
                    double score = m.Created;

                    // Oberstes Flagship-Tier
                    if (id.Contains("argon") || id.Contains("opus") || id.Contains("sol-pro") ||
                        id.Contains("max-prime") || id.Contains("maverick") || id.Contains("mistral-large"))
                    {
                        score += 30.0 * 86400.0 * 10;
                    }
                    else if (id.Contains("max") || id.Contains("ultra") || id.Contains("pro"))
                    {
                        score += 15.0 * 86400.0 * 10;
                    }
                    else if (id.Contains("sonnet") || id.Contains("sol"))
                    {
                        score += 7.0 * 86400.0 * 10;
                    }

                    if (m.IntelligenceIndex > 0)
                    {
                        score += m.IntelligenceIndex * 86400.0 * 2.0;
                    }

                    return score;
                })
                .FirstOrDefault();

            if (topModel != null)
            {
                result.Add(topModel);
            }
        }

        return result;
    }

    internal static string NormalizeModelBaseKey(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return string.Empty;
        string s = id.Trim().ToLowerInvariant();
        if (s.StartsWith("google:")) s = s.Substring(7).Trim();
        else if (s.StartsWith("anthropic:")) s = s.Substring(10).Trim();
        else if (s.StartsWith("openai:")) s = s.Substring(7).Trim();

        int slashIdx = s.LastIndexOf('/');
        if (slashIdx >= 0 && slashIdx < s.Length - 1)
        {
            s = s.Substring(slashIdx + 1);
        }

        string[] suffixes = { " (high)", " (medium)", " (low)", " (xhigh)", " (max)", "-xhigh", "-high", "-medium", "-low", "-max" };
        foreach (var suf in suffixes)
        {
            if (s.EndsWith(suf, StringComparison.Ordinal))
            {
                s = s.Substring(0, s.Length - suf.Length).Trim();
                break;
            }
        }

        return s.Replace('.', '-').Replace(' ', '-');
    }

    private static bool IsModelMatchingActive(string openRouterId, string currentModel)
    {
        if (string.IsNullOrWhiteSpace(openRouterId) || string.IsNullOrWhiteSpace(currentModel)) return false;
        if (string.Equals(openRouterId, currentModel, StringComparison.OrdinalIgnoreCase)) return true;

        string keyA = NormalizeModelBaseKey(openRouterId);
        string keyB = NormalizeModelBaseKey(currentModel);
        return !string.IsNullOrEmpty(keyA) && string.Equals(keyA, keyB, StringComparison.OrdinalIgnoreCase);
    }

    private sealed record QuickAgyModelOption(
        string BaseKey,
        string DisplayName,
        string Subtitle,
        string ContextBadge,
        bool SupportsEffort,
        bool IsFlagship);

    private static readonly QuickAgyModelOption[] QuickAgyModels =
    {
        new("gemini-4-argon", "Gemini 4 Argon", "Google Flaggschiff · Deep Reasoning", "1M", true, true),
        new("gemini-3-8-flash", "Gemini 3.8 Flash", "Google Standard · High-Speed", "1M", true, false),
        new("claude-opus-5-5", "Claude Opus 5.5", "Anthropic Flaggschiff · Architektur", "1M", true, true),
        new("claude-sonnet-5-5", "Claude Sonnet 5.5", "Anthropic Coding · Ausgewogen", "1M", true, false),
        new("gpt-oss-120b", "GPT-OSS 120B", "Open-Weights · Fester Effort (Medium)", "128k", false, false)
    };

    internal static string ExtractEffortLevel(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return "high";
        string curLower = modelId.Trim().ToLowerInvariant();
        if (curLower.EndsWith("-low", StringComparison.Ordinal) || curLower.EndsWith(" (low)", StringComparison.Ordinal))
            return "low";
        if (curLower.EndsWith("-medium", StringComparison.Ordinal) || curLower.EndsWith(" (medium)", StringComparison.Ordinal))
            return "medium";
        if (string.Equals(NormalizeModelBaseKey(modelId), "gpt-oss-120b", StringComparison.OrdinalIgnoreCase))
            return "medium";
        return "high";
    }

    private static string CapitalizeEffort(string effort) => effort switch
    {
        "low" => "Low",
        "medium" => "Medium",
        _ => "High"
    };

    internal static string FormatAgySettingsModelLabel(string baseKey, string effort)
    {
        string capEffort = CapitalizeEffort(effort);
        return baseKey switch
        {
            "gemini-4-argon" => $"Gemini 4 Argon ({capEffort})",
            "gemini-3-8-flash" => $"Gemini 3.8 Flash ({capEffort})",
            "claude-opus-5-5" => $"Claude Opus 5.5 ({capEffort})",
            "claude-sonnet-5-5" => $"Claude Sonnet 5.5 ({capEffort})",
            "gpt-oss-120b" => "GPT-OSS 120B (Medium)",
            _ => baseKey
        };
    }

    private static string MapOpenRouterToAgyCliModelId(string modelId, string? currentModelId)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return modelId;

        string effort = ExtractEffortLevel(currentModelId);
        string baseKey = NormalizeModelBaseKey(modelId);
        return baseKey switch
        {
            "gemini-4-argon" => $"gemini-4-argon-{effort}",
            "gemini-3-8-flash" => $"gemini-3.8-flash-{effort}",
            "claude-opus-5-5" => $"claude-opus-5-5-{effort}",
            "claude-sonnet-5-5" => $"claude-sonnet-5-5-{effort}",
            "gpt-oss-120b" => "gpt-oss-120b-medium",
            _ => modelId
        };
    }

    private void UpdateModelPillVisuals()
    {
        try
        {
            if (TxtModelName == null) return;

            var activeSession = GetActiveTerminalSession();
            bool isClawCode = activeSession != null && string.Equals(activeSession.AgentType, "clawcode", StringComparison.OrdinalIgnoreCase);

            string effectiveModel = _currentModelId;
            if (string.IsNullOrWhiteSpace(effectiveModel))
            {
                effectiveModel = isClawCode ? LoadClawCodeModelFromSettings() : LoadAgyModelFromSettings();
            }

            if (string.IsNullOrWhiteSpace(effectiveModel))
            {
                TxtModelName.Text = "Modell";
                return;
            }

            string baseKey = NormalizeModelBaseKey(effectiveModel);
            string effort = ExtractEffortLevel(effectiveModel);
            string effortShort = effort switch
            {
                "low" => "Low",
                "medium" => "Med",
                _ => "High"
            };

            string pillText = baseKey switch
            {
                "gemini-4-argon" => $"4 Argon · {effortShort}",
                "gemini-3-8-flash" => $"3.8 Flash · {effortShort}",
                "claude-opus-5-5" => $"Opus 5.5 · {effortShort}",
                "claude-sonnet-5-5" => $"Sonnet 5.5 · {effortShort}",
                "gpt-oss-120b" => "GPT-OSS · Med",
                _ => FormatFallbackPillName(effectiveModel)
            };

            TxtModelName.Text = pillText;

            var btn = UcPromptEditor?.BtnModelSelect;
            if (btn != null)
            {
                bool isFlagship = !isClawCode && (string.Equals(baseKey, "gemini-4-argon", StringComparison.OrdinalIgnoreCase) ||
                                                  string.Equals(baseKey, "claude-opus-5-5", StringComparison.OrdinalIgnoreCase));
                if (isFlagship)
                {
                    btn.Background = new SolidColorBrush(Color.FromArgb(40, 79, 70, 229));
                    btn.BorderBrush = new SolidColorBrush(Color.FromArgb(150, 129, 140, 248));
                    TxtModelName.Foreground = new SolidColorBrush(Color.FromArgb(255, 199, 210, 254));
                }
                else
                {
                    btn.Background = (Brush)Application.Current.Resources["AgySurfaceSubtle"];
                    btn.BorderBrush = (Brush)Application.Current.Resources["AgyBorderFaint"];
                    TxtModelName.Foreground = (Brush)Application.Current.Resources["AgyTextSecondary"];
                }
            }

            if (UcPromptEditor?.FlyoutModelQuickSelect?.IsOpen == true)
            {
                PopulateQuickModelFlyout();
            }

            if (UcPromptEditor?.FlyoutOneShotSend?.IsOpen == true)
            {
                PopulateOneShotSendFlyout();
            }
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"UpdateModelPillVisuals Error: {ex.Message}");
        }
    }

    private static string FormatFallbackPillName(string rawModel)
    {
        string s = rawModel.Trim();
        int slashIdx = s.LastIndexOf('/');
        if (slashIdx >= 0 && slashIdx < s.Length - 1)
        {
            s = s.Substring(slashIdx + 1);
        }
        if (s.Length > 18)
        {
            s = s.Substring(0, 17) + "…";
        }
        return s;
    }

    private void ShowQuickModelSelectFlyout()
    {
        try
        {
            var flyout = UcPromptEditor?.FlyoutModelQuickSelect;
            var targetBtn = UcPromptEditor?.BtnModelSelect;
            if (flyout == null || targetBtn == null) return;

            if (flyout.IsOpen)
            {
                flyout.Hide();
                return;
            }

            PopulateQuickModelFlyout();
            flyout.ShouldConstrainToRootBounds = false;
            flyout.ShowAt(targetBtn, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions
            {
                Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.TopEdgeAlignedLeft
            });
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"ShowQuickModelSelectFlyout Error: {ex.Message}");
        }
    }

    private void PopulateQuickModelFlyout()
    {
        var listPanel = UcPromptEditor?.PnlQuickModelList;
        if (listPanel == null) return;

        string effectiveModel = !string.IsNullOrWhiteSpace(_currentModelId) ? _currentModelId : LoadAgyModelFromSettings();
        if (string.IsNullOrWhiteSpace(effectiveModel))
        {
            effectiveModel = "gemini-3.8-flash-high";
        }

        string activeBaseKey = NormalizeModelBaseKey(effectiveModel);
        string activeEffort = ExtractEffortLevel(effectiveModel);

        listPanel.Children.Clear();

        foreach (var opt in QuickAgyModels)
        {
            bool isActive = string.Equals(opt.BaseKey, activeBaseKey, StringComparison.OrdinalIgnoreCase);

            var rowGrid = new Grid { ColumnSpacing = 8 };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var leftStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            leftStack.Children.Add(new TextBlock
            {
                Text = opt.DisplayName,
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = isActive
                    ? new SolidColorBrush(Color.FromArgb(255, 248, 250, 252))
                    : (Brush)Application.Current.Resources["AgyTextPrimary"]
            });
            leftStack.Children.Add(new TextBlock
            {
                Text = opt.Subtitle,
                FontSize = 11,
                Foreground = (Brush)Application.Current.Resources["AgyTextMuted"]
            });
            Grid.SetColumn(leftStack, 0);
            rowGrid.Children.Add(leftStack);

            var rightStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
            var ctxBorder = new Border
            {
                Background = (Brush)Application.Current.Resources["AgyCardBg"],
                BorderBrush = (Brush)Application.Current.Resources["AgyBorderStrong"],
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 1, 5, 1),
                Child = new TextBlock
                {
                    Text = opt.ContextBadge,
                    FontSize = 10,
                    Foreground = (Brush)Application.Current.Resources["AgyTextMuted"]
                }
            };
            rightStack.Children.Add(ctxBorder);

            if (isActive)
            {
                var activeBadge = new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(255, 16, 46, 41)),
                    BorderBrush = (Brush)Application.Current.Resources["AgyStatusSuccess"],
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(6, 1, 6, 1),
                    Child = new TextBlock
                    {
                        Text = "Aktiv",
                        FontSize = 10,
                        FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                        Foreground = (Brush)Application.Current.Resources["AgyStatusSuccess"]
                    }
                };
                rightStack.Children.Add(activeBadge);
            }

            Grid.SetColumn(rightStack, 1);
            rowGrid.Children.Add(rightStack);

            var rowBtn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(10, 7, 10, 7),
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Background = isActive
                    ? new SolidColorBrush(Color.FromArgb(35, 16, 185, 129))
                    : new SolidColorBrush(Color.FromArgb(255, 15, 23, 42)),
                BorderBrush = isActive
                    ? new SolidColorBrush(Color.FromArgb(180, 16, 185, 129))
                    : new SolidColorBrush(Color.FromArgb(255, 30, 41, 59)),
                Content = rowGrid,
                Tag = opt.BaseKey
            };

            string capturedKey = opt.BaseKey;
            bool capturedSupportsEffort = opt.SupportsEffort;
            rowBtn.Click += (_, _) =>
            {
                string currentEff = ExtractEffortLevel(!string.IsNullOrWhiteSpace(_currentModelId) ? _currentModelId : LoadAgyModelFromSettings());
                ApplyQuickAgyModelAndEffort(capturedKey, capturedSupportsEffort ? currentEff : "medium", closeFlyout: true);
            };

            listPanel.Children.Add(rowBtn);
        }

        bool activeSupportsEffort = !string.Equals(activeBaseKey, "gpt-oss-120b", StringComparison.OrdinalIgnoreCase);
        if (!activeSupportsEffort)
        {
            activeEffort = "medium";
        }

        StyleEffortButton(UcPromptEditor?.BtnQuickEffortLow, string.Equals(activeEffort, "low", StringComparison.OrdinalIgnoreCase), activeSupportsEffort);
        StyleEffortButton(UcPromptEditor?.BtnQuickEffortMedium, string.Equals(activeEffort, "medium", StringComparison.OrdinalIgnoreCase), true);
        StyleEffortButton(UcPromptEditor?.BtnQuickEffortHigh, string.Equals(activeEffort, "high", StringComparison.OrdinalIgnoreCase), activeSupportsEffort);

        if (UcPromptEditor?.TxtQuickEffortBadge != null)
        {
            UcPromptEditor.TxtQuickEffortBadge.Text = CapitalizeEffort(activeEffort);
        }

        if (UcPromptEditor?.TxtQuickEffortDescription != null)
        {
            UcPromptEditor.TxtQuickEffortDescription.Text = !activeSupportsEffort
                ? "GPT-OSS 120B arbeitet fest mit ausgewogenem Effort (Medium)"
                : activeEffort switch
                {
                    "low" => "Schnellste Antworten mit leichtem Reasoning für einfache Aufgaben",
                    "medium" => "Ausgewogene Geschwindigkeit und Reasoning-Qualität für den Alltag",
                    _ => "Maximales Reasoning-Budget für komplexe Architektur & Fehlersuche"
                };
        }
    }

    private static void StyleEffortButton(Button? btn, bool isSelected, bool isEnabled)
    {
        if (btn == null) return;
        btn.IsEnabled = isEnabled;
        if (isSelected)
        {
            btn.Background = new SolidColorBrush(Color.FromArgb(65, 79, 70, 229));
            btn.BorderBrush = new SolidColorBrush(Color.FromArgb(255, 129, 140, 248));
            btn.Foreground = new SolidColorBrush(Color.FromArgb(255, 224, 231, 255));
        }
        else
        {
            btn.Background = new SolidColorBrush(Color.FromArgb(255, 15, 23, 42));
            btn.BorderBrush = new SolidColorBrush(Color.FromArgb(255, 51, 65, 85));
            btn.Foreground = new SolidColorBrush(Color.FromArgb(255, 148, 163, 184));
        }
    }

    private void ApplyQuickAgyModelAndEffort(string baseKey, string effort, bool closeFlyout)
    {
        if (string.IsNullOrWhiteSpace(baseKey)) return;
        if (string.Equals(baseKey, "gpt-oss-120b", StringComparison.OrdinalIgnoreCase))
        {
            effort = "medium";
        }

        string targetSlug = MapOpenRouterToAgyCliModelId(baseKey, $"dummy-{effort}");
        CurrentModelId = targetSlug;

        var activeTermSession = GetActiveTerminalSession();
        if (activeTermSession != null && !string.IsNullOrEmpty(activeTermSession.ConversationId))
        {
            SaveChatModel(activeTermSession.ConversationId, targetSlug);
        }

        bool sentToPty = false;
        try
        {
            if (ActiveTerminal?.ConPTYTerm != null)
            {
                ActiveTerminal.ConPTYTerm.WriteToTerm($"/model {targetSlug}\r");
                sentToPty = true;
            }
        }
        catch { }

        if (!sentToPty)
        {
            _ = WriteModelToAgySettingsAsync(FormatAgySettingsModelLabel(baseKey, effort));
        }

        if (closeFlyout)
        {
            UcPromptEditor?.FlyoutModelQuickSelect?.Hide();
            TxtChatInput?.Focus(FocusState.Programmatic);
        }
        else
        {
            PopulateQuickModelFlyout();
        }
    }

    private void BtnQuickEffort_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string targetEffort) return;

        string effectiveModel = !string.IsNullOrWhiteSpace(_currentModelId) ? _currentModelId : LoadAgyModelFromSettings();
        string currentBaseKey = NormalizeModelBaseKey(effectiveModel);
        if (string.IsNullOrWhiteSpace(currentBaseKey))
        {
            currentBaseKey = "gemini-3-8-flash";
        }

        ApplyQuickAgyModelAndEffort(currentBaseKey, targetEffort, closeFlyout: false);
    }

    private void BtnFlyoutOpenCatalog_Click(object sender, RoutedEventArgs e)
    {
        UcPromptEditor?.FlyoutModelQuickSelect?.Hide();
        _ = ShowModelPickerPanel();
    }

    private void ShowOneShotSendFlyout()
    {
        try
        {
            var flyout = UcPromptEditor?.FlyoutOneShotSend;
            var targetBtn = UcPromptEditor?.BtnSendMessage;
            if (flyout == null || targetBtn == null)
            {
                SendPromptToTerminal(isLongPress: false, oneShotModelId: "gemini-4-argon-high");
                return;
            }

            if (flyout.IsOpen)
            {
                flyout.Hide();
                return;
            }

            PopulateOneShotSendFlyout();
            flyout.ShouldConstrainToRootBounds = false;
            flyout.ShowAt(targetBtn, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions
            {
                Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.TopEdgeAlignedRight
            });
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"ShowOneShotSendFlyout Error: {ex.Message}");
            SendPromptToTerminal(isLongPress: false, oneShotModelId: "gemini-4-argon-high");
        }
    }

    private void PopulateOneShotSendFlyout()
    {
        var listPanel = UcPromptEditor?.PnlOneShotModelList;
        if (listPanel == null) return;

        string effectiveModel = !string.IsNullOrWhiteSpace(_currentModelId) ? _currentModelId : LoadAgyModelFromSettings();
        if (string.IsNullOrWhiteSpace(effectiveModel))
        {
            effectiveModel = "gemini-3.8-flash-high";
        }

        string activeBaseKey = NormalizeModelBaseKey(effectiveModel);
        string activeEffort = ExtractEffortLevel(effectiveModel);
        if (string.Equals(activeBaseKey, "gpt-oss-120b", StringComparison.OrdinalIgnoreCase))
        {
            activeEffort = "medium";
        }

        string activeEffortShort = activeEffort switch
        {
            "low" => "Low",
            "medium" => "Med",
            _ => "High"
        };

        string activeShortLabel = activeBaseKey switch
        {
            "gemini-4-argon" => $"4 Argon · {activeEffortShort}",
            "gemini-3-8-flash" => $"3.8 Flash · {activeEffortShort}",
            "claude-opus-5-5" => $"Opus 5.5 · {activeEffortShort}",
            "claude-sonnet-5-5" => $"Sonnet 5.5 · {activeEffortShort}",
            "gpt-oss-120b" => "GPT-OSS · Med",
            _ => FormatFallbackPillName(effectiveModel)
        };

        if (UcPromptEditor?.TxtOneShotReturnBadge != null)
        {
            UcPromptEditor.TxtOneShotReturnBadge.Text = $"Danach: {activeShortLabel}";
        }

        listPanel.Children.Clear();

        (string Key, string Label)[] effortOptions =
        {
            ("low", "Low"),
            ("medium", "Med"),
            ("high", "High")
        };

        foreach (var opt in QuickAgyModels)
        {
            bool isCurrentBase = string.Equals(opt.BaseKey, activeBaseKey, StringComparison.OrdinalIgnoreCase);
            string capturedKey = opt.BaseKey;
            bool capturedSupportsEffort = opt.SupportsEffort;
            string defaultEffort = opt.SupportsEffort ? "high" : "medium";

            var rowGrid = new Grid { ColumnSpacing = 8 };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var leftStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };

            var titleLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            titleLine.Children.Add(new TextBlock
            {
                Text = opt.DisplayName,
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 248, 250, 252)),
                VerticalAlignment = VerticalAlignment.Center
            });

            var ctxBorder = new Border
            {
                Background = (Brush)Application.Current.Resources["AgyCardBg"],
                BorderBrush = (Brush)Application.Current.Resources["AgyBorderStrong"],
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 1, 5, 1),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = opt.ContextBadge,
                    FontSize = 9.5,
                    Foreground = (Brush)Application.Current.Resources["AgyTextMuted"]
                }
            };
            titleLine.Children.Add(ctxBorder);

            if (isCurrentBase)
            {
                var stdBadge = new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(255, 16, 46, 41)),
                    BorderBrush = (Brush)Application.Current.Resources["AgyStatusSuccess"],
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(5, 1, 5, 1),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = "Standard",
                        FontSize = 9.5,
                        FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                        Foreground = (Brush)Application.Current.Resources["AgyStatusSuccess"]
                    }
                };
                titleLine.Children.Add(stdBadge);
            }

            leftStack.Children.Add(titleLine);
            leftStack.Children.Add(new TextBlock
            {
                Text = opt.Subtitle,
                FontSize = 11,
                Foreground = (Brush)Application.Current.Resources["AgyTextMuted"],
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            var leftBtn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(4, 2, 4, 2),
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(0),
                Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
                Content = leftStack
            };
            ToolTipService.SetToolTip(leftBtn, $"Sofort einmalig mit {opt.DisplayName} ({CapitalizeEffort(defaultEffort)}) senden");
            leftBtn.Click += (_, _) => ExecuteOneShotSend(capturedKey, defaultEffort);

            Grid.SetColumn(leftBtn, 0);
            rowGrid.Children.Add(leftBtn);

            var effortStack = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                VerticalAlignment = VerticalAlignment.Center
            };

            if (opt.SupportsEffort)
            {
                foreach (var (effKey, effLabel) in effortOptions)
                {
                    bool isCurrentExact = isCurrentBase && string.Equals(activeEffort, effKey, StringComparison.OrdinalIgnoreCase);
                    bool isHigh = string.Equals(effKey, "high", StringComparison.OrdinalIgnoreCase);
                    string capturedEff = effKey;

                    var effBtn = new Button
                    {
                        MinWidth = 42,
                        Height = 27,
                        Padding = new Thickness(7, 0, 7, 0),
                        CornerRadius = new CornerRadius(6),
                        BorderThickness = new Thickness(1),
                        FontSize = 11,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                        Content = effLabel,
                        Background = isCurrentExact
                            ? new SolidColorBrush(Color.FromArgb(45, 16, 185, 129))
                            : isHigh
                                ? new SolidColorBrush(Color.FromArgb(60, 79, 70, 229))
                                : new SolidColorBrush(Color.FromArgb(255, 20, 30, 52)),
                        BorderBrush = isCurrentExact
                            ? new SolidColorBrush(Color.FromArgb(200, 16, 185, 129))
                            : isHigh
                                ? new SolidColorBrush(Color.FromArgb(210, 129, 140, 248))
                                : new SolidColorBrush(Color.FromArgb(255, 51, 65, 85)),
                        Foreground = isCurrentExact
                            ? new SolidColorBrush(Color.FromArgb(255, 167, 243, 208))
                            : isHigh
                                ? new SolidColorBrush(Color.FromArgb(255, 224, 231, 255))
                                : new SolidColorBrush(Color.FromArgb(255, 203, 213, 225))
                    };
                    ToolTipService.SetToolTip(effBtn, $"Einmalig mit {opt.DisplayName} ({CapitalizeEffort(effKey)}) senden");
                    effBtn.Click += (_, _) => ExecuteOneShotSend(capturedKey, capturedEff);
                    effortStack.Children.Add(effBtn);
                }
            }
            else
            {
                bool isCurrentExact = isCurrentBase;
                var medBtn = new Button
                {
                    MinWidth = 52,
                    Height = 27,
                    Padding = new Thickness(8, 0, 8, 0),
                    CornerRadius = new CornerRadius(6),
                    BorderThickness = new Thickness(1),
                    FontSize = 11,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Content = "Med",
                    Background = isCurrentExact
                        ? new SolidColorBrush(Color.FromArgb(45, 16, 185, 129))
                        : new SolidColorBrush(Color.FromArgb(255, 20, 30, 52)),
                    BorderBrush = isCurrentExact
                        ? new SolidColorBrush(Color.FromArgb(200, 16, 185, 129))
                        : new SolidColorBrush(Color.FromArgb(255, 51, 65, 85)),
                    Foreground = isCurrentExact
                        ? new SolidColorBrush(Color.FromArgb(255, 167, 243, 208))
                        : new SolidColorBrush(Color.FromArgb(255, 203, 213, 225))
                };
                ToolTipService.SetToolTip(medBtn, $"Einmalig mit {opt.DisplayName} (Medium) senden");
                medBtn.Click += (_, _) => ExecuteOneShotSend(capturedKey, "medium");
                effortStack.Children.Add(medBtn);
            }

            Grid.SetColumn(effortStack, 1);
            rowGrid.Children.Add(effortStack);

            var rowBorder = new Border
            {
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(8, 5, 8, 5),
                Background = isCurrentBase
                    ? new SolidColorBrush(Color.FromArgb(22, 16, 185, 129))
                    : opt.IsFlagship
                        ? new SolidColorBrush(Color.FromArgb(22, 79, 70, 229))
                        : new SolidColorBrush(Color.FromArgb(255, 15, 23, 42)),
                BorderBrush = isCurrentBase
                    ? new SolidColorBrush(Color.FromArgb(130, 16, 185, 129))
                    : opt.IsFlagship
                        ? new SolidColorBrush(Color.FromArgb(95, 99, 102, 241))
                        : new SolidColorBrush(Color.FromArgb(255, 30, 41, 59)),
                Child = rowGrid
            };

            listPanel.Children.Add(rowBorder);
        }
    }

    private void ExecuteOneShotSend(string baseKey, string effort)
    {
        try { UcPromptEditor?.FlyoutOneShotSend?.Hide(); } catch { }

        if (string.Equals(baseKey, "gpt-oss-120b", StringComparison.OrdinalIgnoreCase))
        {
            effort = "medium";
        }

        string targetSlug = MapOpenRouterToAgyCliModelId(baseKey, $"dummy-{effort}");
        TelemetryLogger.Log($"[OneShotSend] Selected one-shot model & effort: {targetSlug}");
        SendPromptToTerminal(isLongPress: false, oneShotModelId: targetSlug);
    }

    private async Task WriteModelToAgySettingsAsync(string modelLabel)
    {
        if (string.IsNullOrWhiteSpace(modelLabel)) return;
        string settingsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity-cli", "settings.json");

        try
        {
            string? dir = Path.GetDirectoryName(settingsPath);
            if (dir != null) Directory.CreateDirectory(dir);

            System.Text.Json.Nodes.JsonObject jsonNode;
            if (File.Exists(settingsPath))
            {
                string json = await File.ReadAllTextAsync(settingsPath);
                jsonNode = System.Text.Json.Nodes.JsonNode.Parse(json) as System.Text.Json.Nodes.JsonObject ?? new System.Text.Json.Nodes.JsonObject();
            }
            else
            {
                jsonNode = new System.Text.Json.Nodes.JsonObject();
            }

            jsonNode["model"] = modelLabel;
            await WriteAllTextAtomicAsync(settingsPath, jsonNode.ToJsonString(_jsonOptions));
        }
        catch (Exception ex)
        {
            TelemetryLogger.Log($"WriteModelToAgySettingsAsync Error: {ex.Message}");
        }
    }

    private ModelPickerRowViewModel CreateModelRowViewModel(OpenRouterModelItem model, string currentModel, double maxPrice)
    {
        bool isActive = IsModelMatchingActive(model.Id, currentModel);

        string priceDisplay;
        if (_showPriceScore)
        {
            if (model.IsFree) priceDisplay = "Score: 0/100 (Kostenlos)";
            else if (maxPrice > 0)
            {
                double score = ((model.PromptPrice + model.CompletionPrice) / maxPrice) * 100.0;
                int scoreInt = Math.Max(1, (int)Math.Round(score));
                priceDisplay = $"Relative Kosten: {scoreInt}/100";
            }
            else priceDisplay = "Score: 0/100";
        }
        else
        {
            if (model.IsFree)
            {
                priceDisplay = "Kostenlos";
            }
            else
            {
                double inPer1M = model.PromptPrice * 1_000_000;
                double outPer1M = model.CompletionPrice * 1_000_000;
                priceDisplay = $"In: ${inPer1M:0.##} / 1M  •  Out: ${outPer1M:0.##} / 1M";
            }
        }

        return new ModelPickerRowViewModel(model)
        {
            IsActive = isActive,
            PriceDisplay = priceDisplay
        };
    }

    private void ToggleFavoriteModel(string modelId)
    {
        if (_favoriteModelIds.Contains(modelId))
            _favoriteModelIds.Remove(modelId);
        else
            _favoriteModelIds.Add(modelId);

        SaveFavoriteModels();

        RenderModelPickerList(_cachedOpenRouterModels, TxtModelSearch?.Text ?? string.Empty);
    }

    private TerminalTabSession? GetActiveTerminalSession()
    {
        return _terminalSessions.FirstOrDefault(t => t.Id == _activeTerminalId) ?? _terminalSessions.FirstOrDefault();
    }

    private void SelectModel(string modelId)
    {
        if (string.IsNullOrEmpty(modelId)) return;

        var activeTermSession = GetActiveTerminalSession();
        bool isClawCode = activeTermSession != null && string.Equals(activeTermSession.AgentType, "clawcode", StringComparison.OrdinalIgnoreCase);
        string targetModelId = isClawCode ? modelId : MapOpenRouterToAgyCliModelId(modelId, _currentModelId);

        CurrentModelId = targetModelId;

        if (activeTermSession != null && !string.IsNullOrEmpty(activeTermSession.ConversationId))
        {
            SaveChatModel(activeTermSession.ConversationId, targetModelId);
        }

        WriteModelToClawSettings(modelId);

        try
        {
            if (ActiveTerminal != null && ActiveTerminal.ConPTYTerm != null)
            {
                ActiveTerminal.ConPTYTerm.WriteToTerm($"/model {targetModelId}\r");
            }
        }
        catch { }

        HideModelPickerPanel();
    }

    private void WriteModelToClawSettings(string modelName) { }
}

