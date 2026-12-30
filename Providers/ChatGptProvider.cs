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
/// Reads ChatGPT / Codex 5-hour and weekly quota from the local Codex auth file (~/.codex/auth.json).
/// Strictly read-only: never modifies ~/.codex/auth.json or refreshes tokens directly.
/// Token lifecycle is delegated to the official `codex` CLI.
/// </summary>
public sealed class ChatGptProvider : IUsageProvider
{
    private readonly HttpClient _http;

    public ChatGptProvider(HttpClient http) => _http = http;

    public string ProviderId => "chatgpt";
    public string DisplayName => "ChatGPT";

    public bool IsAvailable() =>
        File.Exists(GetAuthPath()) || !string.IsNullOrEmpty(FindExecutable());

    public IReadOnlyList<ServiceUsage> CreatePlaceholders() =>
    [
        new ServiceUsage
        {
            Id = "chatgpt",
            ProviderId = ProviderId,
            DisplayName = "ChatGPT",
            Subtitle = "ChatGPT / Codex",
            OuterColorHex = "#94A3B8",
            InnerColorHex = "#F8FAFC",
            Source = "Codex OAuth (read-only)"
        }
    ];

    public async Task<IReadOnlyList<ServiceUsage>> FetchAsync(CancellationToken ct)
    {
        var chatgpt = CreatePlaceholders()[0];
        var authPath = GetAuthPath();

        if (!File.Exists(authPath))
        {
            chatgpt.NeedsLogin = true;
            chatgpt.StatusNote = "codex login 필요";
            return [chatgpt];
        }

        try
        {
            var raw = await File.ReadAllTextAsync(authPath, ct);
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;

            string? accessToken = null;
            string? accountId = null;

            if (root.TryGetProperty("tokens", out var tokens) && tokens.ValueKind == JsonValueKind.Object)
            {
                if (tokens.TryGetProperty("access_token", out var at)) accessToken = at.GetString();
                if (tokens.TryGetProperty("account_id", out var acc)) accountId = acc.GetString();
            }
            else
            {
                if (root.TryGetProperty("access_token", out var at)) accessToken = at.GetString();
                if (root.TryGetProperty("account_id", out var acc)) accountId = acc.GetString();
            }

            if (string.IsNullOrWhiteSpace(accessToken))
            {
                chatgpt.NeedsLogin = true;
                chatgpt.StatusNote = "ChatGPT 로그인 필요";
                return [chatgpt];
            }

            using var req = new HttpRequestMessage(HttpMethod.Get, "https://chatgpt.com/backend-api/wham/usage");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            if (!string.IsNullOrWhiteSpace(accountId))
                req.Headers.Add("ChatGPT-Account-Id", accountId);
            req.Headers.Add("User-Agent", "ai-quota-widget/0.1");
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var resp = await _http.SendAsync(req, ct);
            if (resp.StatusCode == HttpStatusCode.Unauthorized || resp.StatusCode == HttpStatusCode.Forbidden)
            {
                chatgpt.NeedsLogin = true;
                chatgpt.StatusNote = "세션 만료 · codex login 필요";
                return [chatgpt];
            }

            if (resp.StatusCode == HttpStatusCode.TooManyRequests)
            {
                chatgpt.StatusNote = "요청 제한 (다음 정시에 재시도)";
                return [chatgpt];
            }

            resp.EnsureSuccessStatusCode();
            var body = await resp.Content.ReadAsStringAsync(ct);
            using var usageDoc = JsonDocument.Parse(body);
            var uRoot = usageDoc.RootElement;

            if (uRoot.TryGetProperty("plan_type", out var pt) && pt.ValueKind == JsonValueKind.String)
            {
                var plan = pt.GetString();
                if (!string.IsNullOrWhiteSpace(plan))
                    chatgpt.Subtitle = $"ChatGPT {CultureInfo.InvariantCulture.TextInfo.ToTitleCase(plan)}";
            }

            if (uRoot.TryGetProperty("rate_limit", out var rl) && rl.ValueKind == JsonValueKind.Object)
            {
                ParseWindow(rl, "primary_window", chatgpt);
                ParseWindow(rl, "secondary_window", chatgpt);
            }

            chatgpt.IsConnected = true;
            chatgpt.NeedsLogin = false;
            chatgpt.UpdatedAt = DateTimeOffset.Now;
            chatgpt.StatusNote = "Codex OAuth";
        }
        catch (Exception ex)
        {
            chatgpt.StatusNote = Truncate(ex.Message, 40);
        }

        return [chatgpt];
    }

    public bool TryLaunchLogin(out Task loginTask, out string? errorMessage)
    {
        var exe = FindExecutable();
        if (string.IsNullOrEmpty(exe))
        {
            loginTask = Task.CompletedTask;
            errorMessage = "OpenAI Codex CLI를 찾을 수 없습니다.\nCodex 앱 또는 CLI를 설치한 뒤 'codex login -c cli_auth_credentials_store=file'로 로그인해 주세요.";
            return false;
        }

        loginTask = DesktopHelper.LaunchLoginTerminalAsync(
            "ChatGPT (Codex) 로그인",
            $"& '{exe}' login -c cli_auth_credentials_store=file");
        errorMessage = null;
        return true;
    }

    private static string GetAuthPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "auth.json");

    public static string? FindExecutable()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var codexBinRoot = Path.Combine(localAppData, "OpenAI", "Codex", "bin");
        if (Directory.Exists(codexBinRoot))
        {
            var found = Directory.GetFiles(codexBinRoot, "codex.exe", SearchOption.AllDirectories)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
            if (!string.IsNullOrEmpty(found)) return found;
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir.Trim(), "codex.exe");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static void ParseWindow(JsonElement rl, string propName, ServiceUsage target)
    {
        if (!rl.TryGetProperty(propName, out var win) || win.ValueKind != JsonValueKind.Object)
            return;

        double? remainingPct = null;
        if (win.TryGetProperty("used_percent", out var up) && up.ValueKind == JsonValueKind.Number)
            remainingPct = Math.Clamp(100.0 - up.GetDouble(), 0.0, 100.0);

        DateTimeOffset? resetAt = null;
        if (win.TryGetProperty("reset_at", out var ra) && ra.ValueKind == JsonValueKind.Number)
        {
            var unix = ra.GetInt64();
            if (unix > 0) resetAt = DateTimeOffset.FromUnixTimeSeconds(unix).ToLocalTime();
        }
        else if (win.TryGetProperty("reset_after_seconds", out var ras) && ras.ValueKind == JsonValueKind.Number)
        {
            var secs = ras.GetInt64();
            if (secs > 0) resetAt = DateTimeOffset.Now.AddSeconds(secs);
        }

        long windowSec = 0;
        if (win.TryGetProperty("limit_window_seconds", out var lws) && lws.ValueKind == JsonValueKind.Number)
            windowSec = lws.GetInt64();

        var isWeekly = windowSec > 86400 || (windowSec == 0 && propName == "secondary_window");
        if (isWeekly)
        {
            target.Weekly.RemainingPercent = remainingPct;
            target.Weekly.ResetAt = resetAt;
        }
        else
        {
            target.FiveHour.RemainingPercent = remainingPct;
            target.FiveHour.ResetAt = resetAt;
        }
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..(max - 1)] + "…";
}
