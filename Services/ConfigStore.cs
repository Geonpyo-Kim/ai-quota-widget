using System;
using System.IO;
using System.Text.Json;
using AIUsageWidget.Models;

namespace AIUsageWidget.Services;

public static class ConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public static string ConfigDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AIUsageWidget");

    public static string ConfigPath => Path.Combine(ConfigDir, "config.json");

    public static WidgetConfig Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var json = File.ReadAllText(ConfigPath);
                var cfg = JsonSerializer.Deserialize<WidgetConfig>(json);
                if (cfg != null) return cfg;
            }
        }
        catch
        {
            // Fall back to default config
        }
        return new WidgetConfig();
    }

    public static void Save(WidgetConfig config)
    {
        try
        {
            Directory.CreateDirectory(ConfigDir);
            var json = JsonSerializer.Serialize(config, JsonOptions);
            File.WriteAllText(ConfigPath, json);
        }
        catch
        {
            // Ignore write errors
        }
    }
}
