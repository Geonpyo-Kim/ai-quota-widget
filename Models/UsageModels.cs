using System;
using System.Collections.Generic;

namespace AIUsageWidget.Models;

public sealed class QuotaWindow
{
    public double? RemainingPercent { get; set; }
    public DateTimeOffset? ResetAt { get; set; }

    public double ClampedRemaining =>
        RemainingPercent.HasValue ? Math.Clamp(RemainingPercent.Value, 0.0, 100.0) : 0.0;
}

public sealed class ServiceUsage
{
    public string Id { get; set; } = "";
    public string ProviderId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public string OuterColorHex { get; set; } = "#4E9AF1";
    public string InnerColorHex { get; set; } = "#7DD3FC";
    public QuotaWindow Weekly { get; set; } = new();
    public QuotaWindow FiveHour { get; set; } = new();
    public bool IsConnected { get; set; }
    public bool NeedsLogin { get; set; }
    public string StatusNote { get; set; } = "";
    public string Source { get; set; } = "";
    public DateTimeOffset? UpdatedAt { get; set; }

    /// <summary>
    /// Lower remaining percentage (the bottleneck between Weekly and 5-hour limits).
    /// </summary>
    public double? HeadlineRemainingPercent
    {
        get
        {
            if (Weekly.RemainingPercent.HasValue && FiveHour.RemainingPercent.HasValue)
                return Math.Min(Weekly.ClampedRemaining, FiveHour.ClampedRemaining);
            if (Weekly.RemainingPercent.HasValue)
                return Weekly.ClampedRemaining;
            if (FiveHour.RemainingPercent.HasValue)
                return FiveHour.ClampedRemaining;
            return null;
        }
    }

    public string HeadlineLabel
    {
        get
        {
            if (!Weekly.RemainingPercent.HasValue && !FiveHour.RemainingPercent.HasValue)
                return NeedsLogin ? "로그인" : "대기";
            if (Weekly.RemainingPercent.HasValue && FiveHour.RemainingPercent.HasValue)
            {
                if (Weekly.ClampedRemaining >= 99.95 && FiveHour.ClampedRemaining >= 99.95)
                    return "여유";
                return Weekly.ClampedRemaining <= FiveHour.ClampedRemaining ? "주간" : "5시간";
            }
            return Weekly.RemainingPercent.HasValue ? "주간" : "5시간";
        }
    }
}

public sealed class WidgetConfig
{
    public double? Left { get; set; }
    public double? Top { get; set; }
    public bool SnapTopRight { get; set; } = true;
    public bool AlwaysOnTop { get; set; } = false;
    public bool PinToDesktop { get; set; } = true;
    public bool EnableNotifications { get; set; } = true;
    public bool AutoDetectProviders { get; set; } = true;
    public HashSet<string> HiddenServiceIds { get; set; } = new();
    public DateTimeOffset? LastRefreshUtc { get; set; }
    public List<ServiceUsage> CachedServices { get; set; } = new();
}
