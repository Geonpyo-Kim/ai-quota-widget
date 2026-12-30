using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AIUsageWidget.Models;
using AIUsageWidget.Providers;

namespace AIUsageWidget.Services;

/// <summary>
/// Central registry & coordinator for all AI quota providers.
/// Add new IUsageProvider implementations here to expose them automatically.
/// </summary>
public sealed class UsageFetcher
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(18)
    };

    public IReadOnlyList<IUsageProvider> Providers { get; }

    public UsageFetcher()
    {
        Providers =
        [
            new AntigravityProvider(),
            new ClaudeProvider(Http),
            new ChatGptProvider(Http)
        ];
    }

    public List<ServiceUsage> GetAllPlaceholders() =>
        Providers.SelectMany(p => p.CreatePlaceholders()).ToList();

    public List<IUsageProvider> GetActiveProviders(bool autoDetect)
    {
        if (!autoDetect)
            return Providers.ToList();

        var detected = Providers.Where(p => p.IsAvailable()).ToList();
        // If nothing is installed/logged in yet, show all supported providers so users see onboarding buttons.
        return detected.Count > 0 ? detected : Providers.ToList();
    }

    public async Task<List<ServiceUsage>> FetchActiveAsync(bool autoDetect, CancellationToken ct = default)
    {
        var active = GetActiveProviders(autoDetect);
        var tasks = active.Select(p => p.FetchAsync(ct)).ToList();
        var results = await Task.WhenAll(tasks);
        return results.SelectMany(r => r).ToList();
    }

    public IUsageProvider? FindProviderForService(string serviceId)
    {
        foreach (var provider in Providers)
        {
            if (provider.ProviderId.Equals(serviceId, StringComparison.OrdinalIgnoreCase))
                return provider;
            if (provider.CreatePlaceholders().Any(s => s.Id.Equals(serviceId, StringComparison.OrdinalIgnoreCase)))
                return provider;
        }
        return null;
    }
}
