using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AgyCliDashboard.Services;

public sealed class QuotaBucketInfo
{
    public string BucketId { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string Description { get; init; } = "";
    public string Window { get; init; } = "";
    public double RemainingFraction { get; init; }
    public DateTimeOffset? ResetTimeUtc { get; init; }

    public double RemainingPercent => Math.Clamp(RemainingFraction * 100.0, 0.0, 100.0);
    public int RoundedPercent => (int)Math.Round(RemainingPercent, MidpointRounding.AwayFromZero);

    public string FormatProgressBar(int width = 16)
    {
        int filled = (int)Math.Round(Math.Clamp(RemainingFraction, 0.0, 1.0) * width, MidpointRounding.AwayFromZero);
        filled = Math.Clamp(filled, 0, width);
        return $"[{new string('█', filled)}{new string('░', width - filled)}]";
    }

    public string FormatRefreshInfo()
    {
        if (!ResetTimeUtc.HasValue)
            return !string.IsNullOrWhiteSpace(Description) ? Description : "k. A.";

        TimeSpan remaining = ResetTimeUtc.Value - DateTimeOffset.UtcNow;
        DateTime localReset = ResetTimeUtc.Value.ToLocalTime().DateTime;

        if (remaining <= TimeSpan.Zero)
            return "Refresh läuft...";

        int totalHours = (int)Math.Floor(remaining.TotalHours);
        int mins = remaining.Minutes;

        if (string.Equals(Window, "weekly", StringComparison.OrdinalIgnoreCase) || totalHours >= 24)
        {
            return $"Refresh in {totalHours}h {mins}m ({remaining.Days}d {remaining.Hours}h · {localReset:ddd, dd.MM. HH:mm} Uhr)";
        }

        if (totalHours > 0)
        {
            return $"Refresh in {totalHours}h {mins}m ({localReset:HH:mm} Uhr)";
        }

        return $"Refresh in {Math.Max(1, mins)}m ({localReset:HH:mm} Uhr)";
    }
}

public enum QuotaAlertLevel
{
    Normal,
    Warning,
    Critical
}

public sealed class QuotaSnapshot
{
    public DateTime TimestampUtc { get; init; } = DateTime.UtcNow;
    public double Gemini5hRemainingPercent { get; init; }
    public double GeminiWeeklyRemainingPercent { get; init; }
    public DateTimeOffset? Gemini5hResetUtc { get; init; }
    public DateTimeOffset? GeminiWeeklyResetUtc { get; init; }
}

public sealed class QuotaBurnRateBucketAnalysis
{
    public string BucketId { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public double CurrentPercent { get; init; }
    public double BurnRatePercentPerHour { get; init; }
    public double ShortTermBurnRatePercentPerHour { get; init; }
    public double SessionBurnRatePercentPerHour { get; init; }
    public double CycleAvgBurnRatePercentPerHour { get; init; }
    public double LinearExpectedPercent { get; init; }
    public double BudgetBufferPercent { get; init; }
    public double CycleElapsedPercent { get; init; }
    public TimeSpan CycleTotalDuration { get; init; }
    public TimeSpan CycleElapsedTime { get; init; }
    public bool IsHighWorkTolerated { get; init; }
    public string HighWorkStatusText { get; init; } = "";
    public TimeSpan? EstimatedRunway { get; init; }
    public DateTimeOffset? EstimatedExhaustionUtc { get; init; }
    public TimeSpan? TimeToReset { get; init; }
    public DateTimeOffset? ResetTimeUtc { get; init; }
    public double BurnUpRatio { get; init; }
    public QuotaAlertLevel AlertLevel { get; init; } = QuotaAlertLevel.Normal;
    public TimeSpan? DeficitTime { get; init; }
    public double ConsumedPercentInWindow { get; init; }
}

public sealed class QuotaBurnOpportunity
{
    public bool IsActive { get; init; }
    public string TriggerBucketDisplayName { get; init; } = "";
    public double RemainingPercent { get; init; }
    public TimeSpan TimeToReset { get; init; }
    public double SurplusPercent { get; init; }
    public string Headline { get; init; } = "";
    public string Details { get; init; } = "";
    public string Recommendation { get; init; } = "";
    public string BadgeGlyph { get; init; } = "⚡";
}

public sealed class QuotaBurnRateAnalysis
{
    public QuotaAlertLevel OverallAlertLevel { get; init; } = QuotaAlertLevel.Normal;
    public QuotaBurnRateBucketAnalysis? Weekly { get; init; }
    public QuotaBurnRateBucketAnalysis? FiveHour { get; init; }
    public int SampleCount { get; init; }
    public TimeSpan ObservationWindow { get; init; }
    public bool HasActiveConsumption { get; init; }
    public bool IsHighWorkTolerated { get; init; }
    public string WarningHeadline { get; init; } = "";
    public string WarningDetails { get; init; } = "";
    public QuotaBurnOpportunity? BurnOpportunity { get; init; }
}

public sealed class AgyQuotaSummaryResult
{
    public bool IsSuccess { get; init; }
    public string? AccountEmail { get; init; }
    public QuotaBucketInfo? Gemini5h { get; init; }
    public QuotaBucketInfo? GeminiWeekly { get; init; }
    public QuotaBucketInfo? ThirdParty5h { get; init; }
    public QuotaBucketInfo? ThirdPartyWeekly { get; init; }
    public DateTime RetrievedAtLocal { get; init; } = DateTime.Now;
    public string? ErrorMessage { get; init; }
    public QuotaBurnRateAnalysis? BurnRateAnalysis { get; set; }
    public QuotaBurnOpportunity? BurnOpportunity => BurnRateAnalysis?.BurnOpportunity;

    public string HeaderBadgeText
    {
        get
        {
            if (!IsSuccess || (Gemini5h == null && GeminiWeekly == null))
                return "5h: -- · 7d: --";

            string p5h = Gemini5h != null ? $"{Gemini5h.RoundedPercent}%" : "--";
            string p7d = GeminiWeekly != null ? $"{GeminiWeekly.RoundedPercent}%" : "--";
            return $"5h: {p5h} · 7d: {p7d}";
        }
    }

    public double MinGeminiPercent
    {
        get
        {
            if (Gemini5h != null && GeminiWeekly != null)
                return Math.Min(Gemini5h.RemainingPercent, GeminiWeekly.RemainingPercent);
            if (Gemini5h != null)
                return Gemini5h.RemainingPercent;
            if (GeminiWeekly != null)
                return GeminiWeekly.RemainingPercent;
            return 100.0;
        }
    }
}

/// <summary>
/// Reads real-time Antigravity CLI (/usage) quota limits directly from Google Cloud Code Assist API
/// using the OAuth credential persisted by agy.exe in Windows Credential Manager ("gemini:antigravity").
/// </summary>
public sealed class AgyQuotaService
{
    public static AgyQuotaService Instance { get; } = new();

    private const string CredentialTargetName = "gemini:antigravity";
    private const uint CRED_TYPE_GENERIC = 1;
    private const string DefaultQuotaProject = "aicode-consumers";
    private const string CloudCodeBaseUrl = "https://daily-cloudcode-pa.googleapis.com";
    private const string FallbackCloudCodeBaseUrl = "https://cloudcode-pa.googleapis.com";
    private const string CliUserAgent = "antigravity/cli/1.4.2 (windows/amd64)";

    private static readonly HttpClient _httpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(8)
    };

    private string _cachedProject = DefaultQuotaProject;
    private string? _refreshedAccessToken;
    private DateTimeOffset _refreshedTokenExpiry = DateTimeOffset.MinValue;
    private static List<string>? _cachedBinarySecrets;
    private static readonly object _binaryScanLock = new();

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CREDENTIAL
    {
        public uint Flags;
        public uint Type;
        public IntPtr TargetName;
        public IntPtr Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public IntPtr TargetAlias;
        public IntPtr UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredRead(string target, uint type, int reservedFlag, out IntPtr credentialPtr);

    [DllImport("advapi32.dll", EntryPoint = "CredFree", SetLastError = true)]
    private static extern void CredFree(IntPtr cred);

    private AgyQuotaService() { }

    public async Task<AgyQuotaSummaryResult> GetQuotaSummaryAsync(CancellationToken ct = default)
    {
        try
        {
            if (!TryReadWinCredential(out string? accessToken, out string? refreshToken, out DateTimeOffset expiry, out string? clientId, out string? email))
            {
                return new AgyQuotaSummaryResult
                {
                    IsSuccess = false,
                    ErrorMessage = "Kein Antigravity-Login im Windows-Tresor (gemini:antigravity) gefunden."
                };
            }

            // Use cached refreshed token if WinCred token is expired
            if (expiry <= DateTimeOffset.UtcNow.AddSeconds(30))
            {
                if (!string.IsNullOrEmpty(_refreshedAccessToken) && _refreshedTokenExpiry > DateTimeOffset.UtcNow.AddSeconds(30))
                {
                    accessToken = _refreshedAccessToken;
                }
                else if (!string.IsNullOrEmpty(refreshToken) && !string.IsNullOrEmpty(clientId))
                {
                    string? refreshed = await TryRefreshAccessTokenAsync(refreshToken, clientId, ct).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(refreshed))
                    {
                        accessToken = refreshed;
                    }
                }
            }

            if (string.IsNullOrEmpty(accessToken))
            {
                return new AgyQuotaSummaryResult
                {
                    IsSuccess = false,
                    AccountEmail = email,
                    ErrorMessage = "OAuth Access-Token leer oder abgelaufen."
                };
            }

            // Attempt 1: Query quota with current project against primary CLI endpoint (daily-cloudcode-pa)
            var (status, jsonBody) = await PostRetrieveQuotaAsync(CloudCodeBaseUrl, accessToken, _cachedProject, ct).ConfigureAwait(false);

            // If 401 Unauthorized, try refreshing token once
            if (status == HttpStatusCode.Unauthorized && !string.IsNullOrEmpty(refreshToken) && !string.IsNullOrEmpty(clientId))
            {
                string? refreshed = await TryRefreshAccessTokenAsync(refreshToken, clientId, ct).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(refreshed))
                {
                    accessToken = refreshed;
                    (status, jsonBody) = await PostRetrieveQuotaAsync(CloudCodeBaseUrl, accessToken, _cachedProject, ct).ConfigureAwait(false);
                }
            }

            // If 403 Forbidden, resolve project dynamically via loadCodeAssist
            if (status == HttpStatusCode.Forbidden)
            {
                string? resolvedProj = await TryResolveProjectViaLoadCodeAssistAsync(CloudCodeBaseUrl, accessToken, ct).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(resolvedProj) && !string.Equals(resolvedProj, _cachedProject, StringComparison.Ordinal))
                {
                    _cachedProject = resolvedProj;
                    (status, jsonBody) = await PostRetrieveQuotaAsync(CloudCodeBaseUrl, accessToken, _cachedProject, ct).ConfigureAwait(false);
                }
            }

            if (status == HttpStatusCode.OK && !string.IsNullOrWhiteSpace(jsonBody))
            {
                var parsed = ParseQuotaResponse(jsonBody, email);
                if (parsed.IsSuccess)
                {
                    RecordSnapshot(parsed);
                    parsed.BurnRateAnalysis = AnalyzeBurnRate(parsed);
                    return parsed;
                }
            }

            // Fallback: Query general cloudcode-pa endpoint if daily endpoint failed or returned no Gemini buckets
            var (fbStatus, fbBody) = await PostRetrieveQuotaAsync(FallbackCloudCodeBaseUrl, accessToken, _cachedProject, ct).ConfigureAwait(false);
            if (fbStatus == HttpStatusCode.OK && !string.IsNullOrWhiteSpace(fbBody))
            {
                var fbParsed = ParseQuotaResponse(fbBody, email);
                if (fbParsed.IsSuccess)
                {
                    RecordSnapshot(fbParsed);
                    fbParsed.BurnRateAnalysis = AnalyzeBurnRate(fbParsed);
                    return fbParsed;
                }
            }

            return new AgyQuotaSummaryResult
            {
                IsSuccess = false,
                AccountEmail = email,
                ErrorMessage = $"Google Cloud Code API Status {(int)status} ({status})"
            };
        }
        catch (Exception ex)
        {
            return new AgyQuotaSummaryResult
            {
                IsSuccess = false,
                ErrorMessage = ex.Message
            };
        }
    }

    private static async Task<(HttpStatusCode Status, string Body)> PostRetrieveQuotaAsync(string baseUrl, string accessToken, string project, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1internal:retrieveUserQuotaSummary");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        req.Headers.TryAddWithoutValidation("User-Agent", CliUserAgent);
        string payload = JsonSerializer.Serialize(new { project });
        req.Content = new StringContent(payload, Encoding.UTF8, "application/json");

        using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
        string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return (resp.StatusCode, body);
    }

    private static async Task<string?> TryResolveProjectViaLoadCodeAssistAsync(string baseUrl, string accessToken, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1internal:loadCodeAssist");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            req.Headers.TryAddWithoutValidation("User-Agent", CliUserAgent);
            const string bodyJson = "{\"metadata\":{\"ideType\":\"ANTIGRAVITY\",\"platform\":\"WINDOWS_AMD64\",\"pluginType\":\"GEMINI\"}}";
            req.Content = new StringContent(bodyJson, Encoding.UTF8, "application/json");

            using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("cloudaicompanionProject", out var projEl) && projEl.ValueKind == JsonValueKind.String)
            {
                return projEl.GetString();
            }
        }
        catch { }
        return null;
    }

    private async Task<string?> TryRefreshAccessTokenAsync(string refreshToken, string clientId, CancellationToken ct)
    {
        try
        {
            var secrets = GetBinaryClientSecrets();
            foreach (string secret in secrets)
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, "https://oauth2.googleapis.com/token");
                req.Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["client_id"] = clientId,
                    ["client_secret"] = secret,
                    ["refresh_token"] = refreshToken,
                    ["grant_type"] = "refresh_token"
                });

                using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) continue;

                string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("access_token", out var atEl) && atEl.ValueKind == JsonValueKind.String)
                {
                    string? newToken = atEl.GetString();
                    int expiresIn = doc.RootElement.TryGetProperty("expires_in", out var expEl) && expEl.TryGetInt32(out int sec) ? sec : 3500;
                    if (!string.IsNullOrEmpty(newToken))
                    {
                        _refreshedAccessToken = newToken;
                        _refreshedTokenExpiry = DateTimeOffset.UtcNow.AddSeconds(expiresIn);
                        return newToken;
                    }
                }
            }
        }
        catch { }
        return null;
    }

    private static List<string> GetBinaryClientSecrets()
    {
        lock (_binaryScanLock)
        {
            if (_cachedBinarySecrets != null)
                return _cachedBinarySecrets;

            _cachedBinarySecrets = new List<string>();
            try
            {
                string exePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agy", "bin", "agy.exe");
                if (!File.Exists(exePath))
                    return _cachedBinarySecrets;

                using var fs = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                byte[] buffer = new byte[fs.Length];
                int read = fs.Read(buffer, 0, buffer.Length);
                string ascii = Encoding.ASCII.GetString(buffer, 0, read);
                var matches = Regex.Matches(ascii, @"GOCSPX-[A-Za-z0-9_\-]{20,36}");
                foreach (Match m in matches)
                {
                    if (!_cachedBinarySecrets.Contains(m.Value))
                    {
                        _cachedBinarySecrets.Add(m.Value);
                    }
                }
            }
            catch { }
            return _cachedBinarySecrets;
        }
    }

    private static AgyQuotaSummaryResult ParseQuotaResponse(string json, string? email)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        // Support both direct { "groups": [...] } and wrapped { "response": { "groups": [...] } }
        if (root.TryGetProperty("response", out var wrapped) && wrapped.ValueKind == JsonValueKind.Object)
        {
            root = wrapped;
        }

        QuotaBucketInfo? gemini5h = null;
        QuotaBucketInfo? geminiWeekly = null;
        QuotaBucketInfo? thirdParty5h = null;
        QuotaBucketInfo? thirdPartyWeekly = null;

        if (root.TryGetProperty("groups", out var groupsEl) && groupsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var group in groupsEl.EnumerateArray())
            {
                if (!group.TryGetProperty("buckets", out var bucketsEl) || bucketsEl.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var bucket in bucketsEl.EnumerateArray())
                {
                    var info = ParseBucket(bucket);
                    if (info == null) continue;

                    switch (info.BucketId)
                    {
                        case "gemini-5h":
                        case "gemini-session":
                            gemini5h = info;
                            break;
                        case "gemini-weekly":
                            geminiWeekly = info;
                            break;
                        case "3p-5h":
                        case "claude-gpt-session":
                            thirdParty5h = info;
                            break;
                        case "3p-weekly":
                        case "claude-gpt-weekly":
                            thirdPartyWeekly = info;
                            break;
                    }
                }
            }
        }

        return new AgyQuotaSummaryResult
        {
            IsSuccess = gemini5h != null || geminiWeekly != null,
            AccountEmail = email,
            Gemini5h = gemini5h,
            GeminiWeekly = geminiWeekly,
            ThirdParty5h = thirdParty5h,
            ThirdPartyWeekly = thirdPartyWeekly,
            RetrievedAtLocal = DateTime.Now
        };
    }

    private static QuotaBucketInfo? ParseBucket(JsonElement b)
    {
        string bucketId = b.TryGetProperty("bucketId", out var idEl) ? idEl.GetString() ?? "" : "";
        if (string.IsNullOrEmpty(bucketId)) return null;

        string displayName = b.TryGetProperty("displayName", out var dnEl) ? dnEl.GetString() ?? "" : "";
        string description = b.TryGetProperty("description", out var descEl) ? descEl.GetString() ?? "" : "";
        string window = b.TryGetProperty("window", out var winEl) ? winEl.GetString() ?? "" : "";

        double remainingFraction = 0.0;
        if (b.TryGetProperty("remainingFraction", out var rfEl) && rfEl.TryGetDouble(out double rf))
        {
            remainingFraction = rf;
        }

        DateTimeOffset? resetTimeUtc = null;
        if (b.TryGetProperty("resetTime", out var rtEl) && rtEl.ValueKind == JsonValueKind.String)
        {
            if (DateTimeOffset.TryParse(rtEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsedRt))
            {
                resetTimeUtc = parsedRt;
            }
        }

        return new QuotaBucketInfo
        {
            BucketId = bucketId,
            DisplayName = displayName,
            Description = description,
            Window = window,
            RemainingFraction = remainingFraction,
            ResetTimeUtc = resetTimeUtc
        };
    }

    private static bool TryReadWinCredential(
        out string? accessToken,
        out string? refreshToken,
        out DateTimeOffset expiry,
        out string? clientId,
        out string? email)
    {
        accessToken = null;
        refreshToken = null;
        expiry = DateTimeOffset.MinValue;
        clientId = null;
        email = null;

        if (!CredRead(CredentialTargetName, CRED_TYPE_GENERIC, 0, out IntPtr credPtr) || credPtr == IntPtr.Zero)
            return false;

        try
        {
            var cred = Marshal.PtrToStructure<CREDENTIAL>(credPtr);
            if (cred.CredentialBlob == IntPtr.Zero || cred.CredentialBlobSize == 0)
                return false;

            byte[] blob = new byte[cred.CredentialBlobSize];
            Marshal.Copy(cred.CredentialBlob, blob, 0, (int)cred.CredentialBlobSize);
            string json = Encoding.UTF8.GetString(blob);

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("token", out var tokenEl) && tokenEl.ValueKind == JsonValueKind.Object)
            {
                if (tokenEl.TryGetProperty("access_token", out var atEl))
                    accessToken = atEl.GetString();
                if (tokenEl.TryGetProperty("refresh_token", out var rtEl))
                    refreshToken = rtEl.GetString();
                if (tokenEl.TryGetProperty("expiry", out var expEl) && expEl.ValueKind == JsonValueKind.String)
                {
                    if (DateTimeOffset.TryParse(expEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
                        expiry = dto;
                }
            }

            if (root.TryGetProperty("id_token", out var idtEl) && idtEl.ValueKind == JsonValueKind.String)
            {
                ExtractJwtClaims(idtEl.GetString(), out clientId, out email);
            }

            return !string.IsNullOrEmpty(accessToken) || !string.IsNullOrEmpty(refreshToken);
        }
        catch
        {
            return false;
        }
        finally
        {
            CredFree(credPtr);
        }
    }

    private static void ExtractJwtClaims(string? jwt, out string? aud, out string? email)
    {
        aud = null;
        email = null;
        if (string.IsNullOrWhiteSpace(jwt)) return;

        try
        {
            string[] parts = jwt.Split('.');
            if (parts.Length < 2) return;

            string payload = parts[1].Replace('-', '+').Replace('_', '/');
            int mod = payload.Length % 4;
            if (mod > 0) payload += new string('=', 4 - mod);

            byte[] bytes = Convert.FromBase64String(payload);
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.TryGetProperty("aud", out var audEl) && audEl.ValueKind == JsonValueKind.String)
                aud = audEl.GetString();
            if (doc.RootElement.TryGetProperty("email", out var emEl) && emEl.ValueKind == JsonValueKind.String)
                email = emEl.GetString();
        }
        catch { }
    }

    private readonly List<QuotaSnapshot> _snapshots = new();
    private readonly object _snapshotLock = new();
    private bool _snapshotsLoadedFromDisk = false;

    public QuotaBurnRateAnalysis? LastBurnRateAnalysis { get; private set; }

    public static string FormatTimeSpanHuman(TimeSpan ts)
    {
        if (ts <= TimeSpan.Zero) return "0m";
        if (ts.TotalDays >= 1.0)
        {
            return $"{(int)ts.TotalDays}d {ts.Hours}h";
        }
        if (ts.TotalHours >= 1.0)
        {
            return $"{(int)ts.TotalHours}h {ts.Minutes}m";
        }
        return $"{Math.Max(1, (int)ts.TotalMinutes)}m";
    }

    private void EnsureSnapshotsLoaded()
    {
        if (_snapshotsLoadedFromDisk) return;
        lock (_snapshotLock)
        {
            if (_snapshotsLoadedFromDisk) return;
            _snapshotsLoadedFromDisk = true;
            try
            {
                string cacheFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agy-cli-dashboard", "quota_history.json");
                if (File.Exists(cacheFile))
                {
                    string json = File.ReadAllText(cacheFile);
                    var list = JsonSerializer.Deserialize<List<QuotaSnapshot>>(json);
                    if (list != null && list.Count > 0)
                    {
                        DateTime cutoff = DateTime.UtcNow.AddDays(-7.5);
                        _snapshots.AddRange(list.Where(s => s.TimestampUtc >= cutoff));
                    }
                }
            }
            catch { }
        }
    }

    private void SaveSnapshotsToDisk()
    {
        try
        {
            string cacheDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agy-cli-dashboard");
            Directory.CreateDirectory(cacheDir);
            string cacheFile = Path.Combine(cacheDir, "quota_history.json");

            List<QuotaSnapshot> copy;
            lock (_snapshotLock)
            {
                copy = _snapshots.ToList();
            }

            string json = JsonSerializer.Serialize(copy);
            File.WriteAllText(cacheFile, json);
        }
        catch { }
    }

    private void RecordSnapshot(AgyQuotaSummaryResult result)
    {
        if (!result.IsSuccess) return;

        EnsureSnapshotsLoaded();

        double g5 = result.Gemini5h?.RemainingPercent ?? 100.0;
        double gw = result.GeminiWeekly?.RemainingPercent ?? 100.0;
        var g5Reset = result.Gemini5h?.ResetTimeUtc;
        var gwReset = result.GeminiWeekly?.ResetTimeUtc;

        bool savedNeeded = false;
        lock (_snapshotLock)
        {
            DateTime now = DateTime.UtcNow;
            _snapshots.RemoveAll(s => (now - s.TimestampUtc).TotalDays > 7.5);

            if (_snapshots.Count > 0)
            {
                var last = _snapshots[^1];
                if ((now - last.TimestampUtc).TotalSeconds < 5.0 &&
                    Math.Abs(last.Gemini5hRemainingPercent - g5) < 0.001 &&
                    Math.Abs(last.GeminiWeeklyRemainingPercent - gw) < 0.001)
                {
                    return;
                }
            }

            _snapshots.Add(new QuotaSnapshot
            {
                TimestampUtc = now,
                Gemini5hRemainingPercent = g5,
                GeminiWeeklyRemainingPercent = gw,
                Gemini5hResetUtc = g5Reset,
                GeminiWeeklyResetUtc = gwReset
            });

            // Langzeit-Kompaktierung: Letzte 4 Stunden in voller Auflösung behalten,
            // ältere Datenpunkte auf maximal 1 Snapshot alle 15 Minuten ausdünnen (<= 400 Snapshots für 7 Tage).
            if (_snapshots.Count > 400)
            {
                DateTime highResCutoff = now.AddHours(-4);
                var highRes = _snapshots.Where(s => s.TimestampUtc >= highResCutoff).ToList();
                var older = _snapshots.Where(s => s.TimestampUtc < highResCutoff).OrderBy(s => s.TimestampUtc).ToList();
                var prunedOlder = new List<QuotaSnapshot>();
                DateTime lastKept = DateTime.MinValue;
                foreach (var snap in older)
                {
                    if ((snap.TimestampUtc - lastKept).TotalMinutes >= 15.0)
                    {
                        prunedOlder.Add(snap);
                        lastKept = snap.TimestampUtc;
                    }
                }
                _snapshots.Clear();
                _snapshots.AddRange(prunedOlder);
                _snapshots.AddRange(highRes);
            }
            savedNeeded = true;
        }

        if (savedNeeded)
        {
            Task.Run(SaveSnapshotsToDisk);
        }
    }

    public QuotaBurnRateAnalysis AnalyzeBurnRate(AgyQuotaSummaryResult currentResult, TimeSpan? preferredWindow = null)
    {
        EnsureSnapshotsLoaded();
        DateTime now = DateTime.UtcNow;
        List<QuotaSnapshot> history;

        lock (_snapshotLock)
        {
            history = _snapshots.OrderBy(s => s.TimestampUtc).ToList();
        }

        if (history.Count < 2)
        {
            var analysis = new QuotaBurnRateAnalysis
            {
                OverallAlertLevel = QuotaAlertLevel.Normal,
                SampleCount = history.Count,
                ObservationWindow = TimeSpan.Zero,
                BurnOpportunity = EvaluateBurnOpportunity(currentResult, null, null, history)
            };
            LastBurnRateAnalysis = analysis;
            return analysis;
        }

        var oldest = history[0];
        var newest = history[^1];
        TimeSpan actualWindow = newest.TimestampUtc - oldest.TimestampUtc;

        var weeklyAnalysis = AnalyzeBucket(
            bucketId: "gemini-weekly",
            displayName: "Wochen-Limit",
            currentPercent: currentResult.GeminiWeekly?.RemainingPercent ?? newest.GeminiWeeklyRemainingPercent,
            resetTimeUtc: currentResult.GeminiWeekly?.ResetTimeUtc ?? newest.GeminiWeeklyResetUtc,
            totalCycleDuration: TimeSpan.FromDays(7),
            history: history);

        var fiveHourAnalysis = AnalyzeBucket(
            bucketId: "gemini-5h",
            displayName: "5-Stunden-Limit",
            currentPercent: currentResult.Gemini5h?.RemainingPercent ?? newest.Gemini5hRemainingPercent,
            resetTimeUtc: currentResult.Gemini5h?.ResetTimeUtc ?? newest.Gemini5hResetUtc,
            totalCycleDuration: TimeSpan.FromHours(5),
            history: history);

        QuotaAlertLevel overall = QuotaAlertLevel.Normal;
        if (weeklyAnalysis.AlertLevel == QuotaAlertLevel.Critical || fiveHourAnalysis.AlertLevel == QuotaAlertLevel.Critical)
        {
            overall = QuotaAlertLevel.Critical;
        }
        else if (weeklyAnalysis.AlertLevel == QuotaAlertLevel.Warning || fiveHourAnalysis.AlertLevel == QuotaAlertLevel.Warning)
        {
            overall = QuotaAlertLevel.Warning;
        }

        bool active = weeklyAnalysis.BurnRatePercentPerHour > 0.05 || fiveHourAnalysis.BurnRatePercentPerHour > 0.05;
        bool highWorkTolerated = (weeklyAnalysis.IsHighWorkTolerated || fiveHourAnalysis.IsHighWorkTolerated) && overall == QuotaAlertLevel.Normal;

        string headline = "";
        string details = "";

        if (overall == QuotaAlertLevel.Critical)
        {
            var worst = weeklyAnalysis.AlertLevel == QuotaAlertLevel.Critical ? weeklyAnalysis : fiveHourAnalysis;
            headline = $"KOLLISIONSKURS: {worst.DisplayName} erschöpft vor Reset!";
            string runwayStr = worst.EstimatedRunway.HasValue ? FormatTimeSpanHuman(worst.EstimatedRunway.Value) : "k. A.";
            string deficitStr = worst.DeficitTime.HasValue ? FormatTimeSpanHuman(worst.DeficitTime.Value) : "k. A.";
            details = $"Tempo: -{worst.BurnRatePercentPerHour:0.0}%/h · Reichweite: noch ~{runwayStr} · Kollaps {deficitStr} vor Reset!";
        }
        else if (overall == QuotaAlertLevel.Warning)
        {
            var worst = weeklyAnalysis.AlertLevel == QuotaAlertLevel.Warning ? weeklyAnalysis : fiveHourAnalysis;
            headline = $"WARNUNG: {worst.DisplayName} läuft knapp bis zum Reset.";
            string runwayStr = worst.EstimatedRunway.HasValue ? FormatTimeSpanHuman(worst.EstimatedRunway.Value) : "k. A.";
            string reason = !string.IsNullOrEmpty(worst.HighWorkStatusText)
                ? $" · {worst.HighWorkStatusText}"
                : (worst.BudgetBufferPercent < 0 && worst.CurrentPercent < 40.0 ? " (Puffer fast erschöpft)" : "");
            details = $"Tempo: -{worst.BurnRatePercentPerHour:0.0}%/h · Reichweite: noch ~{runwayStr}{reason}";
        }
        else if (highWorkTolerated)
        {
            var hw = (weeklyAnalysis.IsHighWorkTolerated && weeklyAnalysis.BurnRatePercentPerHour > 0.05)
                ? weeklyAnalysis
                : (fiveHourAnalysis.IsHighWorkTolerated ? fiveHourAnalysis : weeklyAnalysis);
            headline = "High-Work-Phase: Kontingent-Puffer komfortabel";
            string wRunway = hw.EstimatedRunway.HasValue ? $" · Reichweite: ~{FormatTimeSpanHuman(hw.EstimatedRunway.Value)}" : "";
            string sign = hw.BudgetBufferPercent >= 0 ? "+" : "";
            details = $"Sprint: -{hw.ShortTermBurnRatePercentPerHour:0.0}%/h · Session: -{hw.SessionBurnRatePercentPerHour:0.0}%/h · Polster: {sign}{hw.BudgetBufferPercent:0.0}% (nachhaltig bis Reset){wRunway}";
        }
        else if (active)
        {
            var w = weeklyAnalysis.BurnRatePercentPerHour > 0.05 ? weeklyAnalysis : fiveHourAnalysis;
            string runwayStr = w.EstimatedRunway.HasValue ? $" · Reichweite: ~{FormatTimeSpanHuman(w.EstimatedRunway.Value)}" : "";
            string polsterSign = w.BudgetBufferPercent >= 0 ? "+" : "";
            details = $"Verbrauchstempo: -{w.BurnRatePercentPerHour:0.0}%/h{runwayStr} · Nachhaltig bis Reset (Polster: {polsterSign}{w.BudgetBufferPercent:0.0}%)";
        }

        var burnOpp = EvaluateBurnOpportunity(currentResult, weeklyAnalysis, fiveHourAnalysis, history);

        var res = new QuotaBurnRateAnalysis
        {
            OverallAlertLevel = overall,
            Weekly = weeklyAnalysis,
            FiveHour = fiveHourAnalysis,
            SampleCount = history.Count,
            ObservationWindow = actualWindow,
            HasActiveConsumption = active,
            IsHighWorkTolerated = highWorkTolerated,
            WarningHeadline = headline,
            WarningDetails = details,
            BurnOpportunity = burnOpp
        };

        LastBurnRateAnalysis = res;
        return res;
    }

    public static double EstimateWeeklyTo5hRatio(List<QuotaSnapshot>? history)
    {
        if (history != null && history.Count >= 2)
        {
            double sumDelta5 = 0.0;
            double sumDeltaW = 0.0;
            for (int i = 1; i < history.Count; i++)
            {
                var prev = history[i - 1];
                var curr = history[i];
                // Nur zusammenhängende Verbrauchsintervalle ohne Reset auswerten
                if (prev.Gemini5hResetUtc.HasValue && curr.Gemini5hResetUtc.HasValue &&
                    prev.Gemini5hResetUtc == curr.Gemini5hResetUtc &&
                    prev.GeminiWeeklyResetUtc.HasValue && curr.GeminiWeeklyResetUtc.HasValue &&
                    prev.GeminiWeeklyResetUtc == curr.GeminiWeeklyResetUtc)
                {
                    double d5 = prev.Gemini5hRemainingPercent - curr.Gemini5hRemainingPercent;
                    double dW = prev.GeminiWeeklyRemainingPercent - curr.GeminiWeeklyRemainingPercent;
                    if (d5 > 0.05 && dW >= 0.0)
                    {
                        sumDelta5 += d5;
                        sumDeltaW += dW;
                    }
                }
            }

            if (sumDelta5 >= 1.0 && sumDeltaW > 0.05)
            {
                double measuredRatio = sumDeltaW / sumDelta5;
                return Math.Clamp(measuredRatio, 0.10, 0.35);
            }
        }

        // Standard-Erwartungswert bei unzureichenden Verbrauchsdaten: ~0.22 (ca. 4,5x 5h-Volumen pro Woche)
        return 0.22;
    }

    public static QuotaBurnOpportunity? EvaluateBurnOpportunity(
        AgyQuotaSummaryResult result,
        QuotaBurnRateBucketAnalysis? weekly = null,
        QuotaBurnRateBucketAnalysis? fiveHour = null,
        List<QuotaSnapshot>? history = null)
    {
        if (!result.IsSuccess) return null;

        double p5 = fiveHour?.CurrentPercent ?? (result.Gemini5h?.RemainingPercent ?? 0.0);
        double pw = weekly?.CurrentPercent ?? (result.GeminiWeekly?.RemainingPercent ?? 100.0);

        // Safety Gate: Weekly quota must be safe from collision / exhaustion
        double wBuf = weekly?.BudgetBufferPercent ?? 0.0;
        bool weeklyAlert = weekly?.AlertLevel is QuotaAlertLevel.Warning or QuotaAlertLevel.Critical;
        if (weeklyAlert || pw < 40.0 || wBuf < 0.0)
        {
            return null;
        }

        // Geschätzte Kosten des verbleibenden 5h-Kontingents auf das Wochenlimit prüfen
        double weeklyCostRatio = EstimateWeeklyTo5hRatio(history);
        double estimatedWeeklyCost = p5 * weeklyCostRatio;
        if (wBuf - estimatedWeeklyCost < -3.0)
        {
            return null;
        }

        // 1. Check 5h-Window Burn Opportunity
        TimeSpan? t5 = fiveHour?.TimeToReset;
        if (!t5.HasValue && result.Gemini5h?.ResetTimeUtc.HasValue == true)
        {
            var diff = result.Gemini5h.ResetTimeUtc.Value - DateTimeOffset.UtcNow;
            if (diff > TimeSpan.Zero) t5 = diff;
        }

        if (t5.HasValue && t5.Value > TimeSpan.Zero)
        {
            var rem = t5.Value;
            double buf5 = fiveHour?.BudgetBufferPercent ?? (p5 - (rem.TotalMinutes / 300.0 * 100.0));

            // Conditions for 5h-burn:
            // - Imminent reset (<= 60 mins) with large surplus (buf >= +35% or p5 >= 70%)
            // - Or <= 45 mins with p5 >= 55%
            // - Or <= 25 mins with p5 >= 40%
            bool is5hBurn = (rem <= TimeSpan.FromMinutes(60) && (buf5 >= 35.0 || p5 >= 70.0))
                         || (rem <= TimeSpan.FromMinutes(45) && p5 >= 55.0)
                         || (rem <= TimeSpan.FromMinutes(25) && p5 >= 40.0);

            if (is5hBurn)
            {
                string tStr = FormatTimeSpanHuman(rem);
                double surplus = buf5 > 0 ? buf5 : Math.Max(0.0, p5 - (rem.TotalMinutes / 300.0 * 100.0));
                string wBufSign = wBuf >= 0 ? "+" : "";
                return new QuotaBurnOpportunity
                {
                    IsActive = true,
                    TriggerBucketDisplayName = "5-Stunden-Limit",
                    RemainingPercent = p5,
                    TimeToReset = rem,
                    SurplusPercent = surplus,
                    Headline = $"⚡ 5h-Reset in {tStr} bei {p5:0.0}% Rest!",
                    Details = $"5-Stunden-Reset steht kurz bevor ({tStr}). Woche: {pw:0.0}% (Polster: {wBufSign}{wBuf:0.0}%, max. 5h-Wochenlast: ~{estimatedWeeklyCost:0.0}%).",
                    Recommendation = "Guter Zeitpunkt für rechenintensive Tasks oder Deep Think (5h-Fenster verfällt beim Reset; Wochen-Polster bleibt gewahrt).",
                    BadgeGlyph = "⚡"
                };
            }
        }

        // 2. Check Weekly-Window Endspurt
        TimeSpan? tw = weekly?.TimeToReset;
        if (!tw.HasValue && result.GeminiWeekly?.ResetTimeUtc.HasValue == true)
        {
            var diffW = result.GeminiWeekly.ResetTimeUtc.Value - DateTimeOffset.UtcNow;
            if (diffW > TimeSpan.Zero) tw = diffW;
        }

        if (tw.HasValue && tw.Value > TimeSpan.Zero)
        {
            var remW = tw.Value;
            double bufW = weekly?.BudgetBufferPercent ?? 0.0;
            if (remW <= TimeSpan.FromHours(8) && (bufW >= 25.0 || pw >= 45.0))
            {
                string tStr = FormatTimeSpanHuman(remW);
                return new QuotaBurnOpportunity
                {
                    IsActive = true,
                    TriggerBucketDisplayName = "Wochen-Limit",
                    RemainingPercent = pw,
                    TimeToReset = remW,
                    SurplusPercent = bufW > 0 ? bufW : pw,
                    Headline = $"🚀 WOCHEN-ENDSPURT: Wochen-Reset in {tStr} bei {pw:0.0}% Rest!",
                    Details = $"Wochenlimit wird in {tStr} erneuert. Verbleibendes Kontingent kann voll ausgeschöpft werden.",
                    Recommendation = "Große Refactorings, Multi-Agent-Läufe und maximale Inferenz-Tiefe freigegeben!",
                    BadgeGlyph = "🚀"
                };
            }
        }

        return null;
    }

    private static QuotaBurnRateBucketAnalysis AnalyzeBucket(
        string bucketId,
        string displayName,
        double currentPercent,
        DateTimeOffset? resetTimeUtc,
        TimeSpan totalCycleDuration,
        List<QuotaSnapshot> history)
    {
        DateTime now = DateTime.UtcNow;
        TimeSpan? timeToReset = null;
        if (resetTimeUtc.HasValue)
        {
            var diff = resetTimeUtc.Value - DateTimeOffset.UtcNow;
            timeToReset = diff > TimeSpan.Zero ? diff : TimeSpan.Zero;
        }

        // 1. Cycle & Glide-Path Calculations (Gesamter Zeitraum)
        TimeSpan elapsed = TimeSpan.Zero;
        double elapsedHours = 0.0;
        double linearExpected = currentPercent;
        double bufferDelta = 0.0;
        double cycleElapsedPct = 0.0;

        if (timeToReset.HasValue && totalCycleDuration.TotalHours > 0)
        {
            double remHours = Math.Clamp(timeToReset.Value.TotalHours, 0.0, totalCycleDuration.TotalHours);
            elapsed = totalCycleDuration - TimeSpan.FromHours(remHours);
            if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
            elapsedHours = elapsed.TotalHours;

            // Mathematisch konsistente Aufteilung: cycleElapsedPct + linearExpected = 100%
            cycleElapsedPct = Math.Clamp((elapsedHours / totalCycleDuration.TotalHours) * 100.0, 0.0, 100.0);
            linearExpected = Math.Clamp((remHours / totalCycleDuration.TotalHours) * 100.0, 0.0, 100.0);
            bufferDelta = currentPercent - linearExpected;
        }

        double totalCycleConsumed = Math.Max(0.0, 100.0 - currentPercent);
        // Mindestdivisor (15 Min) nur zur Glättung der Zyklus-Durchschnittsrate am Zyklusanfang
        double avgRateElapsedHours = Math.Max(elapsedHours, 0.25);
        double cycleAvgBurnRate = avgRateElapsedHours > 0 ? totalCycleConsumed / avgRateElapsedHours : 0.0;

        // 2. Short-term Sprint Rate (letzte 20-30 Min)
        DateTime shortCutoff = now.AddMinutes(-25);
        var shortSnapshots = history.Where(s => s.TimestampUtc >= shortCutoff).OrderBy(s => s.TimestampUtc).ToList();
        if (resetTimeUtc.HasValue)
        {
            if (bucketId == "gemini-5h")
            {
                shortSnapshots = shortSnapshots.Where(s => !s.Gemini5hResetUtc.HasValue || s.Gemini5hResetUtc == resetTimeUtc).ToList();
            }
            else if (bucketId == "gemini-weekly")
            {
                shortSnapshots = shortSnapshots.Where(s => !s.GeminiWeeklyResetUtc.HasValue || s.GeminiWeeklyResetUtc == resetTimeUtc).ToList();
            }
        }
        double shortOldestPercent = currentPercent;
        double shortWindowHours = 0.0;
        if (shortSnapshots.Count > 0)
        {
            var sOld = shortSnapshots[0];
            shortOldestPercent = (bucketId == "gemini-5h") ? sOld.Gemini5hRemainingPercent : sOld.GeminiWeeklyRemainingPercent;
            shortWindowHours = (now - sOld.TimestampUtc).TotalHours;
        }
        double shortConsumed = Math.Max(0.0, shortOldestPercent - currentPercent);
        double shortBurnRate = (shortConsumed > 0.02 && shortWindowHours > 0.05) ? shortConsumed / shortWindowHours : 0.0;

        // 3. Session Rate (letzte 2-3 Stunden)
        DateTime sessionCutoff = now.AddHours(-2.5);
        var sessionSnapshots = history.Where(s => s.TimestampUtc >= sessionCutoff).OrderBy(s => s.TimestampUtc).ToList();
        if (resetTimeUtc.HasValue)
        {
            if (bucketId == "gemini-5h")
            {
                sessionSnapshots = sessionSnapshots.Where(s => !s.Gemini5hResetUtc.HasValue || s.Gemini5hResetUtc == resetTimeUtc).ToList();
            }
            else if (bucketId == "gemini-weekly")
            {
                sessionSnapshots = sessionSnapshots.Where(s => !s.GeminiWeeklyResetUtc.HasValue || s.GeminiWeeklyResetUtc == resetTimeUtc).ToList();
            }
        }
        double sessionOldestPercent = shortOldestPercent;
        double sessionWindowHours = shortWindowHours;
        if (sessionSnapshots.Count > 0)
        {
            var sesOld = sessionSnapshots[0];
            sessionOldestPercent = (bucketId == "gemini-5h") ? sesOld.Gemini5hRemainingPercent : sesOld.GeminiWeeklyRemainingPercent;
            sessionWindowHours = (now - sesOld.TimestampUtc).TotalHours;
        }
        double sessionConsumed = Math.Max(0.0, sessionOldestPercent - currentPercent);
        double sessionBurnRate = (sessionConsumed > 0.02 && sessionWindowHours > 0.2) ? sessionConsumed / sessionWindowHours : shortBurnRate;

        // 4. Primary Burn Rate & Runway
        double displayBurnRate = shortBurnRate > 0.05 ? shortBurnRate : sessionBurnRate;

        TimeSpan? runway = null;
        DateTimeOffset? exhaustionUtc = null;
        TimeSpan? deficit = null;
        double ratio = 0.0;
        QuotaAlertLevel level = QuotaAlertLevel.Normal;
        bool isHighWorkTolerated = false;
        string highWorkStatus = "";

        bool isWeekly = (bucketId == "gemini-weekly");

        if (displayBurnRate > 0.05)
        {
            double runwayHours = currentPercent / displayBurnRate;
            runway = TimeSpan.FromHours(runwayHours);
            exhaustionUtc = DateTimeOffset.UtcNow + runway.Value;

            if (timeToReset.HasValue && timeToReset.Value > TimeSpan.Zero && resetTimeUtc.HasValue)
            {
                ratio = timeToReset.Value.TotalHours / runwayHours;
                if (exhaustionUtc < resetTimeUtc.Value)
                {
                    deficit = resetTimeUtc.Value - exhaustionUtc.Value;
                }
            }
        }

        // 5. Intelligent Multi-Tier Evaluation: High-Work Tolerance vs. True Collisions
        if (isWeekly)
        {
            double sustainableRate = timeToReset.HasValue && timeToReset.Value.TotalHours > 0
                ? (currentPercent / timeToReset.Value.TotalHours)
                : 0.0;

            // Stufe 1: Hohes Restbudget (>= 70%) -> Inferenz-Sprints sind normale Arbeitsphasen, KEIN Budget-Mangel!
            if (currentPercent >= 70.0)
            {
                // Warnung nur bei extremem Dauerfeuer / runaway Script (> 20%/h Session-Dauerbrenner oder Session-Verbrauch > 25%)
                if (sessionBurnRate > 20.0 && sessionConsumed >= 25.0)
                {
                    level = QuotaAlertLevel.Warning;
                    highWorkStatus = "⚠️ Ungewöhnlich hoher Dauerverbrauch (>20%/h)";
                }
                else
                {
                    isHighWorkTolerated = true;
                    level = QuotaAlertLevel.Normal;
                    string sign = bufferDelta >= 0 ? "+" : "";
                    highWorkStatus = $"🔥 High-Work toleriert · Polster: {sign}{bufferDelta:0.0}%";
                }
            }
            // Stufe 2: Mittleres Restbudget (40% - 70%)
            else if (currentPercent >= 40.0)
            {
                // Fall A: Positives oder neutrales Polster (>= -3.0%) -> Arbeitsphase im Rahmen
                if (bufferDelta >= -3.0)
                {
                    // Warnung nur bei intensivem Dauersprint, wenn Session-Verbrauch signifikant ist
                    if (sessionBurnRate > 6.0 && sessionConsumed >= 15.0)
                    {
                        level = QuotaAlertLevel.Warning;
                        highWorkStatus = "⚠️ Hoher Session-Verbrauch im Wochenverlauf";
                    }
                    else
                    {
                        isHighWorkTolerated = true;
                        level = QuotaAlertLevel.Normal;
                        string sign = bufferDelta >= 0 ? "+" : "";
                        highWorkStatus = $"🔥 High-Work toleriert · Polster: {sign}{bufferDelta:0.0}%";
                    }
                }
                else // bufferDelta < -3.0% (bereits spürbarer Rückstand gegenüber linearem Soll)
                {
                    if (displayBurnRate > sustainableRate * 1.3 && shortConsumed >= 0.5 && ratio > 1.25)
                    {
                        level = QuotaAlertLevel.Warning;
                        highWorkStatus = "⚠️ Wochen-Rückstand: Verbrauch übersteigt nachhaltige Rate";
                    }
                    else
                    {
                        // Moderater Verbrauch trotz Rückstand wird noch toleriert
                        isHighWorkTolerated = true;
                        level = QuotaAlertLevel.Normal;
                        highWorkStatus = $"🔥 Arbeitsphase toleriert · Polster: {bufferDelta:0.0}%";
                    }
                }
            }
            // Stufe 3: Kritisches Restbudget (< 40%)
            else
            {
                if (displayBurnRate > 0.05 && ratio > 1.0)
                {
                    if (currentPercent < 20.0 || (deficit.HasValue && deficit.Value > TimeSpan.FromHours(24)))
                    {
                        level = QuotaAlertLevel.Critical;
                        highWorkStatus = "🚨 Kollisionskurs: Wochen-Limit erschöpft vor Reset";
                    }
                    else if (deficit.HasValue && deficit.Value > TimeSpan.FromHours(4))
                    {
                        level = QuotaAlertLevel.Warning;
                        highWorkStatus = "⚠️ Wochen-Limit läuft knapp bis zum Reset";
                    }
                }
                else if (bufferDelta >= 0.0 && currentPercent >= 25.0)
                {
                    isHighWorkTolerated = true;
                    level = QuotaAlertLevel.Normal;
                    highWorkStatus = $"🔥 High-Work toleriert · Polster: +{bufferDelta:0.0}%";
                }
            }

            // Sicherheits-Leitplanke bei absolut niedrigem Restbudget (< 15%)
            if (currentPercent < 15.0 && displayBurnRate > 0.05 && ratio > 1.0)
            {
                level = QuotaAlertLevel.Critical;
                highWorkStatus = "🚨 Kritisches Restbudget (< 15%) erschöpft vor Reset";
            }
        }
        else
        {
            // 5-STUNDEN-LIMIT (5h Kurzzyklus)
            // Stufe 1: Hohes Restbudget (>= 70%) -> Inferenz-Sprints sind normale Arbeitsphasen, KEIN Mangel!
            if (currentPercent >= 70.0)
            {
                // Warnung nur bei extrem aggressivem Dauerfeuer, das das gesamte Kontingent in < 1.5h verbraucht (>50%/h)
                if (displayBurnRate > 50.0 && runway.HasValue && runway.Value < TimeSpan.FromHours(1.5))
                {
                    level = QuotaAlertLevel.Warning;
                    highWorkStatus = "⚠️ Extremer 5h-Sprint (>50%/h)";
                }
                else
                {
                    isHighWorkTolerated = true;
                    level = QuotaAlertLevel.Normal;
                    highWorkStatus = timeToReset.HasValue && timeToReset.Value <= TimeSpan.FromHours(2.5)
                        ? "🔥 5h-Sprint toleriert (Reset steht bevor)"
                        : "🔥 5h-Sprint toleriert (Komfortables Budget)";
                }
            }
            // Stufe 2: Mittleres Restbudget (40% - 70%)
            else if (currentPercent >= 40.0)
            {
                if (timeToReset.HasValue && timeToReset.Value <= TimeSpan.FromHours(1.5))
                {
                    isHighWorkTolerated = true;
                    level = QuotaAlertLevel.Normal;
                    highWorkStatus = "🔥 5h-Sprint toleriert (Reset < 1.5h)";
                }
                else if (displayBurnRate > 0.05 && ratio > 1.25 && deficit.HasValue && deficit.Value > TimeSpan.FromMinutes(45))
                {
                    level = QuotaAlertLevel.Warning;
                    highWorkStatus = "⚠️ 5h-Verbrauch übersteigt Reset-Reichweite";
                }
            }
            // Stufe 3: Kritisches Restbudget (< 40%)
            else
            {
                if (displayBurnRate > 0.05 && ratio > 1.0)
                {
                    if (currentPercent < 20.0 || (deficit.HasValue && deficit.Value > TimeSpan.FromMinutes(40)))
                    {
                        level = QuotaAlertLevel.Critical;
                    }
                    else if (deficit.HasValue && deficit.Value > TimeSpan.FromMinutes(15))
                    {
                        level = QuotaAlertLevel.Warning;
                    }
                }
            }

            // Sicherheits-Leitplanke bei absolut niedrigem Restbudget (< 15%)
            if (currentPercent < 15.0 && displayBurnRate > 0.05 && ratio > 1.0)
            {
                level = QuotaAlertLevel.Critical;
            }
        }

        return new QuotaBurnRateBucketAnalysis
        {
            BucketId = bucketId,
            DisplayName = displayName,
            CurrentPercent = currentPercent,
            BurnRatePercentPerHour = displayBurnRate,
            ShortTermBurnRatePercentPerHour = shortBurnRate,
            SessionBurnRatePercentPerHour = sessionBurnRate,
            CycleAvgBurnRatePercentPerHour = cycleAvgBurnRate,
            LinearExpectedPercent = linearExpected,
            BudgetBufferPercent = bufferDelta,
            CycleElapsedPercent = cycleElapsedPct,
            CycleTotalDuration = totalCycleDuration,
            CycleElapsedTime = elapsed,
            IsHighWorkTolerated = isHighWorkTolerated,
            HighWorkStatusText = highWorkStatus,
            EstimatedRunway = runway,
            EstimatedExhaustionUtc = exhaustionUtc,
            TimeToReset = timeToReset,
            ResetTimeUtc = resetTimeUtc,
            BurnUpRatio = ratio,
            AlertLevel = level,
            DeficitTime = deficit,
            ConsumedPercentInWindow = shortConsumed
        };
    }
}
