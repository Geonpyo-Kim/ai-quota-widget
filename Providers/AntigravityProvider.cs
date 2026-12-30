using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AIUsageWidget.Models;
using AIUsageWidget.Services;

namespace AIUsageWidget.Providers;

/// <summary>
/// Reads Google Antigravity quota pools via the official `agy usage --json` CLI command.
/// Strictly read-only.
/// </summary>
public sealed class AntigravityProvider : IUsageProvider
{
    public string ProviderId => "antigravity";
    public string DisplayName => "Antigravity";

    public bool IsAvailable() => !string.IsNullOrEmpty(FindExecutable());

    public IReadOnlyList<ServiceUsage> CreatePlaceholders() =>
    [
        new ServiceUsage
        {
            Id = "antigravity",
            ProviderId = ProviderId,
            DisplayName = "Antigravity",
            Subtitle = "Gemini Models",
            OuterColorHex = "#4E9AF1",
            InnerColorHex = "#7DD3FC",
            Source = "agy usage"
        },
        new ServiceUsage
        {
            Id = "antigravity_3p",
            ProviderId = ProviderId,
            DisplayName = "AGY (3rd-party)",
            Subtitle = "Claude · GPT Models",
            OuterColorHex = "#A78BFA",
            InnerColorHex = "#F0ABFC",
            Source = "agy usage"
        }
    ];

    public async Task<IReadOnlyList<ServiceUsage>> FetchAsync(CancellationToken ct)
    {
        var list = CreatePlaceholders();
        var agyGemini = list[0];
        var agy3p = list[1];

        var agyPath = FindExecutable();
        if (string.IsNullOrEmpty(agyPath))
        {
            agyGemini.NeedsLogin = true;
            agyGemini.StatusNote = "agy CLI 미설치";
            agy3p.NeedsLogin = true;
            agy3p.StatusNote = "agy CLI 미설치";
            return list;
        }

        try
        {
            var (exitCode, stdout, stderr) = await RunProcessAsync(agyPath, "usage --json", 25000, ct);
            if (exitCode != 0 || string.IsNullOrWhiteSpace(stdout))
            {
                var err = string.IsNullOrWhiteSpace(stderr) ? "agy login 필요" : Truncate(stderr.Trim(), 50);
                agyGemini.NeedsLogin = true;
                agyGemini.StatusNote = err;
                agy3p.NeedsLogin = true;
                agy3p.StatusNote = err;
                return list;
            }

            var jsonStart = stdout.IndexOf('{');
            var jsonEnd = stdout.LastIndexOf('}');
            if (jsonStart < 0 || jsonEnd <= jsonStart)
                throw new InvalidDataException("agy JSON 응답 형식 오류");

            var jsonText = stdout.Substring(jsonStart, jsonEnd - jsonStart + 1);
            using var doc = JsonDocument.Parse(jsonText);
            var root = doc.RootElement;

            if (root.TryGetProperty("command", out var cmd) &&
                cmd.TryGetProperty("data", out var data) &&
                data.TryGetProperty("groups", out var groups) &&
                groups.ValueKind == JsonValueKind.Array)
            {
                var now = DateTimeOffset.Now;
                foreach (var group in groups.EnumerateArray())
                {
                    var groupName = group.TryGetProperty("name", out var gn) ? gn.GetString() ?? "" : "";
                    if (!group.TryGetProperty("buckets", out var buckets) || buckets.ValueKind != JsonValueKind.Array)
                        continue;

                    foreach (var bucket in buckets.EnumerateArray())
                    {
                        var id = bucket.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                        var window = bucket.TryGetProperty("window", out var wEl) ? wEl.GetString() ?? "" : "";

                        double? remainingPct = null;
                        if (bucket.TryGetProperty("remaining_fraction", out var rf) && rf.ValueKind == JsonValueKind.Number)
                            remainingPct = Math.Clamp(rf.GetDouble() * 100.0, 0.0, 100.0);

                        DateTimeOffset? resetAt = null;
                        if (bucket.TryGetProperty("reset_time", out var rt) && rt.ValueKind == JsonValueKind.String)
                        {
                            if (DateTimeOffset.TryParse(rt.GetString(), CultureInfo.InvariantCulture,
                                DateTimeStyles.AssumeUniversal, out var parsed))
                            {
                                resetAt = parsed.ToLocalTime();
                            }
                        }

                        var isGeminiPool = id.StartsWith("gemini", StringComparison.OrdinalIgnoreCase) ||
                                           groupName.Contains("Gemini", StringComparison.OrdinalIgnoreCase);
                        var target = isGeminiPool ? agyGemini : agy3p;

                        if (window.Equals("weekly", StringComparison.OrdinalIgnoreCase) ||
                            id.Contains("weekly", StringComparison.OrdinalIgnoreCase))
                        {
                            target.Weekly.RemainingPercent = remainingPct;
                            target.Weekly.ResetAt = resetAt;
                        }
                        else if (window.Equals("5h", StringComparison.OrdinalIgnoreCase) ||
                                 id.Contains("5h", StringComparison.OrdinalIgnoreCase))
                        {
                            target.FiveHour.RemainingPercent = remainingPct;
                            target.FiveHour.ResetAt = resetAt;
                        }

                        target.IsConnected = true;
                        target.NeedsLogin = false;
                        target.UpdatedAt = now;
                        target.StatusNote = "agy usage";
                    }
                }
            }
            else
            {
                agyGemini.NeedsLogin = true;
                agyGemini.StatusNote = "agy 로그인 필요";
                agy3p.NeedsLogin = true;
                agy3p.StatusNote = "agy 로그인 필요";
            }
        }
        catch (Exception ex)
        {
            agyGemini.StatusNote = Truncate(ex.Message, 40);
            agy3p.StatusNote = Truncate(ex.Message, 40);
        }

        return list;
    }

    public bool TryLaunchLogin(out Task loginTask, out string? errorMessage)
    {
        var exe = FindExecutable();
        if (string.IsNullOrEmpty(exe))
        {
            loginTask = Task.CompletedTask;
            errorMessage = "Antigravity CLI(agy)를 찾을 수 없습니다.\nPowerShell에서 'irm https://antigravity.google/cli/install.ps1 | iex'로 설치한 뒤 다시 시도해 주세요.";
            return false;
        }

        loginTask = DesktopHelper.LaunchLoginTerminalAsync("Antigravity 로그인", $"& '{exe}' login");
        errorMessage = null;
        return true;
    }

    public static string? FindExecutable()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var direct = Path.Combine(localAppData, "agy", "bin", "agy.exe");
        if (File.Exists(direct)) return direct;

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir.Trim(), "agy.exe");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static async Task<(int exitCode, string stdout, string stderr)> RunProcessAsync(
        string fileName, string arguments, int timeoutMs, CancellationToken ct)
    {
        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            }
        };

        proc.Start();
        try { proc.StandardInput.Close(); } catch { }
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeoutMs);

        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(true); } catch { }
            return (-1, "", "시간 초과");
        }

        return (proc.ExitCode, await stdoutTask, await stderrTask);
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..(max - 1)] + "…";
}
