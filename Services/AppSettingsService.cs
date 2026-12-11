using System.Text.Json;
using IndianStockAnalyzer.Models;

namespace IndianStockAnalyzer.Services;

public sealed class LocalAppSettings
{
    public string? GeminiApiKey { get; set; }
    public string GeminiModel { get; set; } = "gemini-3-flash-preview";
    public ZerodhaSettingsConfig Zerodha { get; set; } = new();
    public WhatsAppSettingsConfig WhatsApp { get; set; } = new();
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public interface IAppSettingsService
{
    string? GetGeminiApiKey();
    string GetGeminiModel();
    bool HasGeminiApiKey();
    string GetGeminiKeySource();
    Task SaveGeminiSettingsAsync(string? apiKey, string? model = null, CancellationToken ct = default);

    ZerodhaSettingsConfig GetZerodhaSettings();
    Task SaveZerodhaConfigAsync(ZerodhaConfigUpdateRequest req, CancellationToken ct = default);
    Task SaveZerodhaSessionAsync(string accessToken, string sessionDateIst, string? userId, string? userName, string? email, CancellationToken ct = default);
    Task ClearZerodhaSessionAsync(CancellationToken ct = default);

    WhatsAppSettingsConfig GetWhatsAppSettings();
    Task SaveWhatsAppSettingsAsync(WhatsAppSettingsUpdateRequest req, CancellationToken ct = default);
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

    public ZerodhaSettingsConfig GetZerodhaSettings()
    {
        var z = _cached.Zerodha ?? new ZerodhaSettingsConfig();
        string? apiKey = !string.IsNullOrWhiteSpace(z.ApiKey)
            ? z.ApiKey.Trim()
            : (Environment.GetEnvironmentVariable("ZERODHA_API_KEY")?.Trim() ?? _configuration["Zerodha:ApiKey"]?.Trim());
        string? apiSecret = !string.IsNullOrWhiteSpace(z.ApiSecret)
            ? z.ApiSecret.Trim()
            : (Environment.GetEnvironmentVariable("ZERODHA_API_SECRET")?.Trim() ?? _configuration["Zerodha:ApiSecret"]?.Trim());

        return new ZerodhaSettingsConfig
        {
            ApiKey = apiKey,
            ApiSecret = apiSecret,
            AccessToken = z.AccessToken?.Trim(),
            SessionDateIst = z.SessionDateIst?.Trim(),
            UserId = z.UserId?.Trim(),
            UserName = z.UserName?.Trim(),
            Email = z.Email?.Trim(),
            DryRunMode = z.DryRunMode,
            MaxOrderValueInr = z.MaxOrderValueInr > 0 ? z.MaxOrderValueInr : 100000m,
            AutoPlaceGttOnBuy = z.AutoPlaceGttOnBuy,
            UpdatedAtUtc = z.UpdatedAtUtc
        };
    }

    public async Task SaveZerodhaConfigAsync(ZerodhaConfigUpdateRequest req, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            _cached.Zerodha ??= new ZerodhaSettingsConfig();
            if (req.ApiKey != null)
            {
                string trimmed = req.ApiKey.Trim();
                if (!string.Equals(_cached.Zerodha.ApiKey, trimmed, StringComparison.Ordinal))
                {
                    _cached.Zerodha.ApiKey = string.IsNullOrWhiteSpace(trimmed) ? null : trimmed;
                    _cached.Zerodha.AccessToken = null;
                    _cached.Zerodha.SessionDateIst = null;
                }
            }
            if (!string.IsNullOrWhiteSpace(req.ApiSecret))
            {
                _cached.Zerodha.ApiSecret = req.ApiSecret.Trim();
            }
            if (req.DryRunMode.HasValue)
            {
                _cached.Zerodha.DryRunMode = req.DryRunMode.Value;
            }
            if (req.MaxOrderValueInr.HasValue && req.MaxOrderValueInr.Value >= 1000m)
            {
                _cached.Zerodha.MaxOrderValueInr = Math.Round(req.MaxOrderValueInr.Value, 2);
            }
            if (req.AutoPlaceGttOnBuy.HasValue)
            {
                _cached.Zerodha.AutoPlaceGttOnBuy = req.AutoPlaceGttOnBuy.Value;
            }
            _cached.Zerodha.UpdatedAtUtc = DateTime.UtcNow;
            _cached.UpdatedAtUtc = DateTime.UtcNow;

            var json = JsonSerializer.Serialize(_cached, new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(_settingsPath, json, ct);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task SaveZerodhaSessionAsync(
        string accessToken,
        string sessionDateIst,
        string? userId,
        string? userName,
        string? email,
        CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            _cached.Zerodha ??= new ZerodhaSettingsConfig();
            _cached.Zerodha.AccessToken = accessToken.Trim();
            _cached.Zerodha.SessionDateIst = sessionDateIst.Trim();
            _cached.Zerodha.UserId = userId?.Trim();
            _cached.Zerodha.UserName = userName?.Trim();
            _cached.Zerodha.Email = email?.Trim();
            _cached.Zerodha.UpdatedAtUtc = DateTime.UtcNow;
            _cached.UpdatedAtUtc = DateTime.UtcNow;

            var json = JsonSerializer.Serialize(_cached, new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(_settingsPath, json, ct);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task ClearZerodhaSessionAsync(CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            _cached.Zerodha ??= new ZerodhaSettingsConfig();
            _cached.Zerodha.AccessToken = null;
            _cached.Zerodha.SessionDateIst = null;
            _cached.Zerodha.UpdatedAtUtc = DateTime.UtcNow;
            _cached.UpdatedAtUtc = DateTime.UtcNow;

            var json = JsonSerializer.Serialize(_cached, new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(_settingsPath, json, ct);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public WhatsAppSettingsConfig GetWhatsAppSettings()
    {
        var w = _cached.WhatsApp ?? new WhatsAppSettingsConfig();
        return new WhatsAppSettingsConfig
        {
            PhoneNumber = string.IsNullOrWhiteSpace(w.PhoneNumber) ? "+918008439238" : w.PhoneNumber.Trim(),
            Provider = string.IsNullOrWhiteSpace(w.Provider) ? "CallMeBot" : w.Provider.Trim(),
            CallMeBotApiKey = !string.IsNullOrWhiteSpace(w.CallMeBotApiKey) ? w.CallMeBotApiKey.Trim() : Environment.GetEnvironmentVariable("CALLMEBOT_API_KEY")?.Trim(),
            MetaPhoneNumberId = !string.IsNullOrWhiteSpace(w.MetaPhoneNumberId) ? w.MetaPhoneNumberId.Trim() : Environment.GetEnvironmentVariable("META_WA_PHONE_ID")?.Trim(),
            MetaAccessToken = !string.IsNullOrWhiteSpace(w.MetaAccessToken) ? w.MetaAccessToken.Trim() : Environment.GetEnvironmentVariable("META_WA_TOKEN")?.Trim(),
            TwilioAccountSid = !string.IsNullOrWhiteSpace(w.TwilioAccountSid) ? w.TwilioAccountSid.Trim() : Environment.GetEnvironmentVariable("TWILIO_ACCOUNT_SID")?.Trim(),
            TwilioAuthToken = !string.IsNullOrWhiteSpace(w.TwilioAuthToken) ? w.TwilioAuthToken.Trim() : Environment.GetEnvironmentVariable("TWILIO_AUTH_TOKEN")?.Trim(),
            TwilioFromNumber = string.IsNullOrWhiteSpace(w.TwilioFromNumber) ? "whatsapp:+14155238886" : w.TwilioFromNumber.Trim(),
            AutoSendBuyAlerts = w.AutoSendBuyAlerts,
            AutoSendExitReminders = w.AutoSendExitReminders,
            MonitorManishTradingPositions = w.MonitorManishTradingPositions,
            MinCertaintyScore = Math.Clamp(w.MinCertaintyScore <= 0 ? 75 : w.MinCertaintyScore, 50, 95),
            ReminderRepeatMinutes = Math.Clamp(w.ReminderRepeatMinutes <= 0 ? 15 : w.ReminderRepeatMinutes, 5, 180),
            TradingCapitalInr = w.TradingCapitalInr >= 10_000m ? w.TradingCapitalInr : 500_000m,
            RiskPerTradePct = Math.Clamp(w.RiskPerTradePct <= 0m ? 1.0m : w.RiskPerTradePct, 0.25m, 3.0m)
        };
    }

    public async Task SaveWhatsAppSettingsAsync(WhatsAppSettingsUpdateRequest req, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            _cached.WhatsApp ??= new WhatsAppSettingsConfig();
            if (!string.IsNullOrWhiteSpace(req.PhoneNumber)) _cached.WhatsApp.PhoneNumber = WhatsAppAlertService.FormatE164(req.PhoneNumber);
            if (!string.IsNullOrWhiteSpace(req.Provider)) _cached.WhatsApp.Provider = req.Provider.Trim();
            if (req.CallMeBotApiKey != null && !string.IsNullOrWhiteSpace(req.CallMeBotApiKey)) _cached.WhatsApp.CallMeBotApiKey = req.CallMeBotApiKey.Trim();
            if (req.MetaPhoneNumberId != null && !string.IsNullOrWhiteSpace(req.MetaPhoneNumberId)) _cached.WhatsApp.MetaPhoneNumberId = req.MetaPhoneNumberId.Trim();
            if (req.MetaAccessToken != null && !string.IsNullOrWhiteSpace(req.MetaAccessToken)) _cached.WhatsApp.MetaAccessToken = req.MetaAccessToken.Trim();
            if (req.TwilioAccountSid != null && !string.IsNullOrWhiteSpace(req.TwilioAccountSid)) _cached.WhatsApp.TwilioAccountSid = req.TwilioAccountSid.Trim();
            if (req.TwilioAuthToken != null && !string.IsNullOrWhiteSpace(req.TwilioAuthToken)) _cached.WhatsApp.TwilioAuthToken = req.TwilioAuthToken.Trim();
            if (!string.IsNullOrWhiteSpace(req.TwilioFromNumber)) _cached.WhatsApp.TwilioFromNumber = req.TwilioFromNumber.Trim();
            if (req.AutoSendBuyAlerts.HasValue) _cached.WhatsApp.AutoSendBuyAlerts = req.AutoSendBuyAlerts.Value;
            if (req.AutoSendExitReminders.HasValue) _cached.WhatsApp.AutoSendExitReminders = req.AutoSendExitReminders.Value;
            if (req.MonitorManishTradingPositions.HasValue) _cached.WhatsApp.MonitorManishTradingPositions = req.MonitorManishTradingPositions.Value;
            if (req.MinCertaintyScore.HasValue) _cached.WhatsApp.MinCertaintyScore = Math.Clamp(req.MinCertaintyScore.Value, 50, 95);
            if (req.ReminderRepeatMinutes.HasValue) _cached.WhatsApp.ReminderRepeatMinutes = Math.Clamp(req.ReminderRepeatMinutes.Value, 5, 180);
            if (req.TradingCapitalInr.HasValue) _cached.WhatsApp.TradingCapitalInr = Math.Max(10_000m, req.TradingCapitalInr.Value);
            if (req.RiskPerTradePct.HasValue) _cached.WhatsApp.RiskPerTradePct = Math.Clamp(req.RiskPerTradePct.Value, 0.25m, 3.0m);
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
