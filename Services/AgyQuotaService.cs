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
                    return parsed;
            }

            // Fallback: Query general cloudcode-pa endpoint if daily endpoint failed or returned no Gemini buckets
            var (fbStatus, fbBody) = await PostRetrieveQuotaAsync(FallbackCloudCodeBaseUrl, accessToken, _cachedProject, ct).ConfigureAwait(false);
            if (fbStatus == HttpStatusCode.OK && !string.IsNullOrWhiteSpace(fbBody))
            {
                return ParseQuotaResponse(fbBody, email);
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
}
