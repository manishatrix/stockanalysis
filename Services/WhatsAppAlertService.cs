using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using IndianStockAnalyzer.Models;

namespace IndianStockAnalyzer.Services;

public interface IWhatsAppAlertService
{
    WhatsAppSettingsPublicStatus GetPublicStatus();
    string BuildWaMeLink(string phoneNumber, string message);
    Task<WhatsAppDispatchRecord> SendMessageAsync(
        string alertType,
        string symbol,
        string messageText,
        CancellationToken ct = default);
}

/// <summary>
/// Multi-provider WhatsApp alert dispatcher targeting the user's configured number (default +918008439238):
///   1. CallMeBot Free Personal WhatsApp API (https://api.callmebot.com/whatsapp.php) — 100% free background push
///   2. Meta WhatsApp Cloud API v21.0 (https://graph.facebook.com/v21.0/{phoneId}/messages)
///   3. Twilio WhatsApp API (https://api.twilio.com/2010-04-01/Accounts/{sid}/Messages.json)
///   4. Direct WhatsApp Click-to-Chat Fallback (https://wa.me/{digits}?text=...) — always generated on every alert
///      so even before an API key is pasted, every Buy/Sell/Cut-Loss alert is logged with a 1-click WhatsApp link.
/// </summary>
public sealed class WhatsAppAlertService : IWhatsAppAlertService
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IAppSettingsService _appSettings;
    private readonly ILogger<WhatsAppAlertService> _logger;

    public WhatsAppAlertService(
        IHttpClientFactory httpClientFactory,
        IAppSettingsService appSettings,
        ILogger<WhatsAppAlertService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _appSettings = appSettings;
        _logger = logger;
    }

    public static string NormalizeDigits(string? phone)
    {
        string raw = string.IsNullOrWhiteSpace(phone) ? "+918008439238" : phone.Trim();
        var sb = new StringBuilder(raw.Length);
        foreach (char ch in raw)
            if (char.IsDigit(ch)) sb.Append(ch);
        string digits = sb.ToString();
        if (digits.Length == 10) digits = "91" + digits;
        return string.IsNullOrEmpty(digits) ? "918008439238" : digits;
    }

    public static string FormatE164(string? phone) => "+" + NormalizeDigits(phone);

    public string BuildWaMeLink(string phoneNumber, string message)
        => $"https://wa.me/{NormalizeDigits(phoneNumber)}?text={Uri.EscapeDataString(message ?? string.Empty)}";

    public WhatsAppSettingsPublicStatus GetPublicStatus()
    {
        var cfg = _appSettings.GetWhatsAppSettings();
        string provider = string.IsNullOrWhiteSpace(cfg.Provider) ? "CallMeBot" : cfg.Provider.Trim();
        bool configured = provider switch
        {
            "CallMeBot" => !string.IsNullOrWhiteSpace(cfg.CallMeBotApiKey),
            "MetaCloud" => !string.IsNullOrWhiteSpace(cfg.MetaPhoneNumberId) && !string.IsNullOrWhiteSpace(cfg.MetaAccessToken),
            "Twilio" => !string.IsNullOrWhiteSpace(cfg.TwilioAccountSid) && !string.IsNullOrWhiteSpace(cfg.TwilioAuthToken),
            _ => false
        };

        string hint = provider switch
        {
            "CallMeBot" => MaskSecret(cfg.CallMeBotApiKey, "CallMeBot API Key"),
            "MetaCloud" => MaskSecret(cfg.MetaAccessToken, "Meta Cloud Token"),
            "Twilio" => MaskSecret(cfg.TwilioAccountSid, "Twilio SID"),
            _ => "Click-to-Chat (wa.me) + Browser Alerts"
        };

        return new WhatsAppSettingsPublicStatus
        {
            PhoneNumber = FormatE164(cfg.PhoneNumber),
            Provider = provider,
            GatewayConfigured = configured,
            CredentialHint = hint,
            AutoSendBuyAlerts = cfg.AutoSendBuyAlerts,
            AutoSendExitReminders = cfg.AutoSendExitReminders,
            MonitorManishTradingPositions = cfg.MonitorManishTradingPositions,
            MinCertaintyScore = cfg.MinCertaintyScore,
            ReminderRepeatMinutes = cfg.ReminderRepeatMinutes,
            TradingCapitalInr = cfg.TradingCapitalInr,
            RiskPerTradePct = cfg.RiskPerTradePct
        };
    }

    public async Task<WhatsAppDispatchRecord> SendMessageAsync(
        string alertType,
        string symbol,
        string messageText,
        CancellationToken ct = default)
    {
        var cfg = _appSettings.GetWhatsAppSettings();
        string phoneE164 = FormatE164(cfg.PhoneNumber);
        string digits = NormalizeDigits(cfg.PhoneNumber);
        string provider = string.IsNullOrWhiteSpace(cfg.Provider) ? "CallMeBot" : cfg.Provider.Trim();
        var nowIst = YahooFinanceMarketDataProvider.GetIstNow();

        var record = new WhatsAppDispatchRecord
        {
            Id = $"WA-{nowIst:HHmmss}-{Guid.NewGuid().ToString("N")[..5]}",
            SentAtUtc = DateTime.UtcNow,
            SentAtIst = nowIst.ToString("dd MMM HH:mm:ss IST", CultureInfo.InvariantCulture),
            PhoneNumber = phoneE164,
            AlertType = alertType,
            Symbol = symbol,
            MessageText = messageText,
            ProviderUsed = provider,
            WaMeLink = BuildWaMeLink(phoneE164, messageText)
        };

        try
        {
            if (provider.Equals("CallMeBot", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(cfg.CallMeBotApiKey))
            {
                var client = _httpClientFactory.CreateClient("MarketData");
                string url = $"https://api.callmebot.com/whatsapp.php?phone={Uri.EscapeDataString(digits)}&text={Uri.EscapeDataString(messageText)}&apikey={Uri.EscapeDataString(cfg.CallMeBotApiKey.Trim())}";
                using var resp = await client.GetAsync(url, ct);
                string body = await resp.Content.ReadAsStringAsync(ct);
                record.Delivered = resp.IsSuccessStatusCode && !body.Contains("APIKey is invalid", StringComparison.OrdinalIgnoreCase);
                record.DeliveryDetail = record.Delivered
                    ? $"Delivered via CallMeBot to {phoneE164}"
                    : $"CallMeBot returned HTTP {(int)resp.StatusCode}: {Truncate(body, 140)}";
                return record;
            }

            if (provider.Equals("MetaCloud", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(cfg.MetaPhoneNumberId)
                && !string.IsNullOrWhiteSpace(cfg.MetaAccessToken))
            {
                var client = _httpClientFactory.CreateClient("MarketData");
                string url = $"https://graph.facebook.com/v21.0/{Uri.EscapeDataString(cfg.MetaPhoneNumberId.Trim())}/messages";
                var payload = new
                {
                    messaging_product = "whatsapp",
                    to = digits,
                    type = "text",
                    text = new { body = messageText }
                };
                using var req = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
                };
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cfg.MetaAccessToken.Trim());
                using var resp = await client.SendAsync(req, ct);
                string body = await resp.Content.ReadAsStringAsync(ct);
                record.Delivered = resp.IsSuccessStatusCode;
                record.DeliveryDetail = record.Delivered
                    ? $"Delivered via Meta WhatsApp Cloud API to {phoneE164}"
                    : $"Meta API HTTP {(int)resp.StatusCode}: {Truncate(body, 140)}";
                return record;
            }

            if (provider.Equals("Twilio", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(cfg.TwilioAccountSid)
                && !string.IsNullOrWhiteSpace(cfg.TwilioAuthToken))
            {
                var client = _httpClientFactory.CreateClient("MarketData");
                string sid = cfg.TwilioAccountSid.Trim();
                string url = $"https://api.twilio.com/2010-04-01/Accounts/{Uri.EscapeDataString(sid)}/Messages.json";
                string from = string.IsNullOrWhiteSpace(cfg.TwilioFromNumber) ? "whatsapp:+14155238886" : cfg.TwilioFromNumber.Trim();
                if (!from.StartsWith("whatsapp:", StringComparison.OrdinalIgnoreCase)) from = "whatsapp:" + from;

                using var req = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new FormUrlEncodedContent(new Dictionary<string, string>
                    {
                        ["From"] = from,
                        ["To"] = $"whatsapp:{phoneE164}",
                        ["Body"] = messageText
                    })
                };
                string basic = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{sid}:{cfg.TwilioAuthToken.Trim()}"));
                req.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
                using var resp = await client.SendAsync(req, ct);
                string body = await resp.Content.ReadAsStringAsync(ct);
                record.Delivered = resp.IsSuccessStatusCode;
                record.DeliveryDetail = record.Delivered
                    ? $"Delivered via Twilio WhatsApp to {phoneE164}"
                    : $"Twilio HTTP {(int)resp.StatusCode}: {Truncate(body, 140)}";
                return record;
            }

            // No automated gateway key saved yet: record cleanly with 1-click wa.me link + clear 30s CallMeBot setup note!
            record.ProviderUsed = "WaMeFallback";
            record.Delivered = false;
            record.DeliveryDetail = $"Queued with 1-click wa.me link for {phoneE164}. Paste a free CallMeBot API key (or Meta/Twilio key) above to enable silent background WhatsApp pushes.";
            return record;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "WhatsApp dispatch error for {Symbol} ({AlertType})", symbol, alertType);
            record.Delivered = false;
            record.DeliveryDetail = $"Dispatch error: {Truncate(ex.Message, 140)} (use 1-click wa.me link)";
            return record;
        }
    }

    private static string MaskSecret(string? value, string label)
    {
        if (string.IsNullOrWhiteSpace(value)) return $"{label} not set";
        string v = value.Trim();
        return v.Length > 6 ? $"{v[..3]}•••{v[^2..]}" : "••••";
    }

    private static string Truncate(string s, int max)
        => string.IsNullOrEmpty(s) ? string.Empty : (s.Length <= max ? s : s[..max] + "...");
}
