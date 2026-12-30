using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AIUsageWidget.Models;
using AIUsageWidget.Services;

namespace AIUsageWidget.Providers;

/// <summary>
/// Reads Claude 5-hour and weekly quota from the local Claude Code OAuth session.
/// Strictly read-only: never modifies ~/.claude/.credentials.json or refreshes tokens directly.
/// Token lifecycle is delegated to the official `claude` CLI.
/// </summary>
public sealed class ClaudeProvider : IUsageProvider
{
    private readonly HttpClient _http;

    public ClaudeProvider(HttpClient http) => _http = http;

    public string ProviderId => "claude";
    public string DisplayName => "Claude";

    public bool IsAvailable() =>
        File.Exists(GetCredentialsPath()) || !string.IsNullOrEmpty(FindExecutable());

    public IReadOnlyList<ServiceUsage> CreatePlaceholders() =>
    [
        new ServiceUsage
        {
            Id = "claude",
            ProviderId = ProviderId,
            DisplayName = "Claude",
            Subtitle = "Claude Settings",
            OuterColorHex = "#F97316",
            InnerColorHex = "#FDBA74",
            Source = "Claude OAuth (read-only)"
        }
    ];

    public async Task<IReadOnlyList<ServiceUsage>> FetchAsync(CancellationToken ct)
    {
        var claude = CreatePlaceholders()[0];
        var credPath = GetCredentialsPath();

        if (!File.Exists(credPath))
        {
            claude.NeedsLogin = true;
            claude.StatusNote = "claude auth login 필요";
            return [claude];
        }

        try
        {
            var raw = await File.ReadAllTextAsync(credPath, ct);
            using var doc = JsonDocument.Parse(raw);
            if (!doc.RootElement.TryGetProperty("claudeAiOauth", out var oauth) || oauth.ValueKind != JsonValueKind.Object)
            {
                claude.NeedsLogin = true;
                claude.StatusNote = "claude auth login 필요";
                return [claude];
            }

            var accessToken = oauth.TryGetProperty("accessToken", out var atEl) ? atEl.GetString() : null;
            if (oauth.TryGetProperty("subscriptionType", out var subEl) && subEl.ValueKind == JsonValueKind.String)
            {
                var sub = subEl.GetString();
                if (!string.IsNullOrWhiteSpace(sub))
                    claude.Subtitle = $"Claude {CultureInfo.InvariantCulture.TextInfo.ToTitleCase(sub)}";
            }

            var scopes = oauth.TryGetProperty("scopes", out var scEl) && scEl.ValueKind == JsonValueKind.Array
                ? scEl.EnumerateArray().Select(x => x.GetString() ?? "").ToList()
                : new List<string>();

            if (string.IsNullOrWhiteSpace(accessToken))
            {
                claude.NeedsLogin = true;
                claude.StatusNote = "토큰 없음 · 로그인 필요";
                return [claude];
            }

            using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.anthropic.com/api/oauth/usage");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            req.Headers.Add("anthropic-beta", "oauth-2025-04-20");
            req.Headers.Add("User-Agent", "ai-quota-widget/0.1");
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var resp = await _http.SendAsync(req, ct);
            if (resp.StatusCode == HttpStatusCode.Unauthorized || resp.StatusCode == HttpStatusCode.Forbidden)
            {
                claude.NeedsLogin = true;
                claude.StatusNote = scopes.Contains("user:profile")
                    ? "세션 만료 · claude auth login 필요"
                    : "권한 부족 · claude auth login 필요";
                return [claude];
            }

            if (resp.StatusCode == HttpStatusCode.TooManyRequests)
            {
                claude.StatusNote = "요청 제한 (다음 정시에 재시도)";
                return [claude];
            }

            resp.EnsureSuccessStatusCode();
            var body = await resp.Content.ReadAsStringAsync(ct);
            using var usageDoc = JsonDocument.Parse(body);
            var root = usageDoc.RootElement;

            if (root.TryGetProperty("five_hour", out var fh) && fh.ValueKind == JsonValueKind.Object)
            {
                if (fh.TryGetProperty("utilization", out var u) && u.ValueKind == JsonValueKind.Number)
                    claude.FiveHour.RemainingPercent = Math.Clamp(100.0 - u.GetDouble(), 0.0, 100.0);
                if (fh.TryGetProperty("resets_at", out var r) && r.ValueKind == JsonValueKind.String &&
                    DateTimeOffset.TryParse(r.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
                    claude.FiveHour.ResetAt = dt.ToLocalTime();
            }

            if (root.TryGetProperty("seven_day", out var sd) && sd.ValueKind == JsonValueKind.Object)
            {
                if (sd.TryGetProperty("utilization", out var u) && u.ValueKind == JsonValueKind.Number)
                    claude.Weekly.RemainingPercent = Math.Clamp(100.0 - u.GetDouble(), 0.0, 100.0);
                if (sd.TryGetProperty("resets_at", out var r) && r.ValueKind == JsonValueKind.String &&
                    DateTimeOffset.TryParse(r.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
                    claude.Weekly.ResetAt = dt.ToLocalTime();
            }

            claude.IsConnected = true;
            claude.NeedsLogin = false;
            claude.UpdatedAt = DateTimeOffset.Now;
            claude.StatusNote = "Claude OAuth";
        }
        catch (Exception ex)
        {
            claude.StatusNote = Truncate(ex.Message, 40);
        }

        return [claude];
    }

    public bool TryLaunchLogin(out Task loginTask, out string? errorMessage)
    {
        var exe = FindExecutable();
        if (string.IsNullOrEmpty(exe))
        {
            loginTask = Task.CompletedTask;
            errorMessage = "Claude Code CLI(claude)를 찾을 수 없습니다.\nhttps://code.claude.com 에서 설치한 뒤 'claude auth login'으로 로그인해 주세요.";
            return false;
        }

        loginTask = DesktopHelper.LaunchLoginTerminalAsync("Claude 로그인", $"& '{exe}' auth login");
        errorMessage = null;
        return true;
    }

    private static string GetCredentialsPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", ".credentials.json");

    public static string? FindExecutable()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var localBin = Path.Combine(userProfile, ".local", "bin", "claude.exe");
        if (File.Exists(localBin)) return localBin;

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir.Trim(), "claude.exe");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..(max - 1)] + "…";
}
