using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AIUsageWidget.Models;

namespace AIUsageWidget.Providers;

/// <summary>
/// Plugin contract for an AI quota data source.
/// To add a new AI provider, implement this interface in a new file under Providers/
/// and register it in Services/UsageFetcher.cs.
/// </summary>
public interface IUsageProvider
{
    /// <summary>Unique provider identifier (e.g., "claude", "chatgpt", "antigravity").</summary>
    string ProviderId { get; }

    /// <summary>Human-readable provider name shown in menus.</summary>
    string DisplayName { get; }

    /// <summary>Returns true if this provider's CLI or local credential file is detected on the machine.</summary>
    bool IsAvailable();

    /// <summary>Default card metadata (colors, titles, IDs) for this provider.</summary>
    IReadOnlyList<ServiceUsage> CreatePlaceholders();

    /// <summary>Read-only quota fetch. Must never modify another tool's credential files.</summary>
    Task<IReadOnlyList<ServiceUsage>> FetchAsync(CancellationToken ct);

    /// <summary>Launches the provider's official CLI login flow when user clicks Login.</summary>
    bool TryLaunchLogin(out Task loginTask, out string? errorMessage);
}
