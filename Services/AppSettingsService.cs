using System.Text.Json;

namespace IndianStockAnalyzer.Services;

public sealed class LocalAppSettings
{
    public string? GeminiApiKey { get; set; }
    public string GeminiModel { get; set; } = "gemini-3-flash-preview";
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public interface IAppSettingsService
{
    string? GetGeminiApiKey();
    string GetGeminiModel();
    bool HasGeminiApiKey();
    string GetGeminiKeySource();
    Task SaveGeminiSettingsAsync(string? apiKey, string? model = null, CancellationToken ct = default);
}

/// <summary>
/// Persists optional local runtime settings (such as the user's Google Gemini API key)
/// under data/app_settings.json on disk, with fallback to GEMINI_API_KEY env var and appsettings.json.
/// </summary>
public class AppSettingsService : IAppSettingsService
{
    private readonly string _settingsPath;
    private readonly IConfiguration _configuration;
    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private LocalAppSettings _cached = new();

    public AppSettingsService(IHostEnvironment environment, IConfiguration configuration)
    {
        _configuration = configuration;
        var dataDir = Path.Combine(environment.ContentRootPath, "data");
        Directory.CreateDirectory(dataDir);
        _settingsPath = Path.Combine(dataDir, "app_settings.json");
        LoadFromDiskSync();
    }

    public string? GetGeminiApiKey()
    {
        if (!string.IsNullOrWhiteSpace(_cached.GeminiApiKey))
            return _cached.GeminiApiKey.Trim();

        var envKey = Environment.GetEnvironmentVariable("GEMINI_API_KEY");
        if (!string.IsNullOrWhiteSpace(envKey))
            return envKey.Trim();

        var cfgKey = _configuration["Gemini:ApiKey"];
        if (!string.IsNullOrWhiteSpace(cfgKey))
            return cfgKey.Trim();

        return null;
    }

    public string GetGeminiModel()
    {
        if (!string.IsNullOrWhiteSpace(_cached.GeminiModel))
        {
            var m = _cached.GeminiModel.Trim();
            // Automatically migrate deprecated Gemini 2.0/2.5 Flash model names that return HTTP 404
            if (m.Equals("gemini-2.5-flash", StringComparison.OrdinalIgnoreCase) ||
                m.Equals("gemini-2.0-flash", StringComparison.OrdinalIgnoreCase) ||
                m.Equals("gemini-2.5-flash-lite", StringComparison.OrdinalIgnoreCase))
            {
                return "gemini-3-flash-preview";
            }
            return m;
        }

        return _configuration["Gemini:Model"] ?? "gemini-3-flash-preview";
    }

    public bool HasGeminiApiKey() => !string.IsNullOrWhiteSpace(GetGeminiApiKey());

    public string GetGeminiKeySource()
    {
        if (!string.IsNullOrWhiteSpace(_cached.GeminiApiKey)) return "Local App Settings";
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GEMINI_API_KEY"))) return "Environment Variable";
        if (!string.IsNullOrWhiteSpace(_configuration["Gemini:ApiKey"])) return "appsettings.json";
        return "Not Configured";
    }

    public async Task SaveGeminiSettingsAsync(string? apiKey, string? model = null, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            _cached.GeminiApiKey = string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim();
            if (!string.IsNullOrWhiteSpace(model))
            {
                _cached.GeminiModel = model.Trim();
            }
            _cached.UpdatedAtUtc = DateTime.UtcNow;

            var json = JsonSerializer.Serialize(_cached, new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(_settingsPath, json, ct);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private void LoadFromDiskSync()
    {
        try
        {
            if (!File.Exists(_settingsPath)) return;
            var json = File.ReadAllText(_settingsPath);
            var loaded = JsonSerializer.Deserialize<LocalAppSettings>(json);
            if (loaded != null) _cached = loaded;
        }
        catch
        {
            // Keep defaults if unreadable
        }
    }
}
