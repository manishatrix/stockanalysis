namespace IndianStockAnalyzer.Models;

public class WhatsAppSettingsConfig
{
    public string PhoneNumber { get; set; } = "+918008439238";
    public string Provider { get; set; } = "CallMeBot"; // "CallMeBot", "MetaCloud", "Twilio", "WaMeFallback"
    public string? CallMeBotApiKey { get; set; }
    public string? MetaPhoneNumberId { get; set; }
    public string? MetaAccessToken { get; set; }
    public string? TwilioAccountSid { get; set; }
    public string? TwilioAuthToken { get; set; }
    public string? TwilioFromNumber { get; set; } = "whatsapp:+14155238886";

    public bool AutoSendBuyAlerts { get; set; } = true;
    public bool AutoSendExitReminders { get; set; } = true;
    public bool MonitorManishTradingPositions { get; set; } = true;
    public int MinCertaintyScore { get; set; } = 75;
    public int ReminderRepeatMinutes { get; set; } = 15;
    public decimal TradingCapitalInr { get; set; } = 500_000m;
    public decimal RiskPerTradePct { get; set; } = 1.0m;
}

public class WhatsAppSettingsUpdateRequest
{
    public string? PhoneNumber { get; set; }
    public string? Provider { get; set; }
    public string? CallMeBotApiKey { get; set; }
    public string? MetaPhoneNumberId { get; set; }
    public string? MetaAccessToken { get; set; }
    public string? TwilioAccountSid { get; set; }
    public string? TwilioAuthToken { get; set; }
    public string? TwilioFromNumber { get; set; }
    public bool? AutoSendBuyAlerts { get; set; }
    public bool? AutoSendExitReminders { get; set; }
    public bool? MonitorManishTradingPositions { get; set; }
    public int? MinCertaintyScore { get; set; }
    public int? ReminderRepeatMinutes { get; set; }
    public decimal? TradingCapitalInr { get; set; }
    public decimal? RiskPerTradePct { get; set; }
}

public class WhatsAppSettingsPublicStatus
{
    public string PhoneNumber { get; set; } = "+918008439238";
    public string Provider { get; set; } = "CallMeBot";
    public bool GatewayConfigured { get; set; }
    public string CredentialHint { get; set; } = string.Empty;
    public bool AutoSendBuyAlerts { get; set; } = true;
    public bool AutoSendExitReminders { get; set; } = true;
    public bool MonitorManishTradingPositions { get; set; } = true;
    public int MinCertaintyScore { get; set; } = 75;
    public int ReminderRepeatMinutes { get; set; } = 15;
    public decimal TradingCapitalInr { get; set; } = 500_000m;
    public decimal RiskPerTradePct { get; set; } = 1.0m;
}

public class AlgoTradeOpportunity
{
    public int Rank { get; set; }
    public string Symbol { get; set; } = string.Empty;
    public string CompanyName { get; set; } = string.Empty;
    public string Sector { get; set; } = string.Empty;
    public string LiquidityBucket { get; set; } = "Large/Liquid";
    public string SourceStrategy { get; set; } = "Confirmed Breakout + Evo SM";

    public int CertaintyScore { get; set; } // 0 - 100
    public string CertaintyTier { get; set; } = "HIGH CERTAINTY BUY NOW";
    public bool PassesAllGates { get; set; }

    public decimal CurrentPrice { get; set; }
    public decimal DailyChangePct { get; set; }
    public decimal StopLossPrice { get; set; }
    public decimal RiskPct { get; set; }
    public decimal Target1Price { get; set; }
    public decimal Target2Price { get; set; }
    public decimal BreakevenTriggerPrice { get; set; } // +1.0R price
    public decimal RiskRewardRatio { get; set; }
    public decimal ExpectedValueR { get; set; }

    public int RecommendedShares { get; set; }
    public decimal EstimatedCapitalInr { get; set; }
    public decimal RiskAmountInr { get; set; }

    public bool SectorCapBlocked { get; set; }
    public string SectorCapWarning { get; set; } = string.Empty;
    public bool AlreadyAlertedToday { get; set; }
    public bool AlreadyHeld { get; set; }

    public List<string> Reasons { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
    public string WhatsAppMessagePreview { get; set; } = string.Empty;
    public string WaMeLink { get; set; } = string.Empty;
}

public class AlgoTradeTrackRequest
{
    public string Symbol { get; set; } = string.Empty;
    public string? CompanyName { get; set; }
    public string? Sector { get; set; }
    public decimal EntryPrice { get; set; }
    public int Quantity { get; set; }
    public decimal StopLoss { get; set; }
    public decimal Target1 { get; set; }
    public decimal Target2 { get; set; }
    public string? Strategy { get; set; }
}

public class AlgoTradeTrackedPosition
{
    public string Id { get; set; } = string.Empty;
    public string Symbol { get; set; } = string.Empty;
    public string CompanyName { get; set; } = string.Empty;
    public string Sector { get; set; } = string.Empty;
    public string Strategy { get; set; } = "AlgoTrade Buy";
    public string Origin { get; set; } = "AlgoTrade"; // "AlgoTrade" or "Portfolio"

    public string EntryDateIst { get; set; } = string.Empty;
    public DateTime EntryTimeUtc { get; set; } = DateTime.UtcNow;
    public decimal EntryPrice { get; set; }
    public int Quantity { get; set; }
    public decimal InitialStopLoss { get; set; }
    public decimal ActiveStopLoss { get; set; }
    public decimal Target1 { get; set; }
    public decimal Target2 { get; set; }

    public decimal LastPrice { get; set; }
    public decimal HighestPriceSeen { get; set; }
    public decimal PnlPct { get; set; }
    public decimal PnlInr { get; set; }
    public decimal RMultiple { get; set; }
    public string PriceSource { get; set; } = string.Empty;

    public bool Target1Booked { get; set; }
    public bool BreakevenLocked { get; set; }
    public decimal RealizedPartialPnlInr { get; set; }

    // Active Exit / Profit / Cut-Loss Reminder State
    public string PendingAction { get; set; } = "HOLD"; // "HOLD", "CUT_LOSS", "BOOK_PROFIT_T1", "BOOK_PROFIT_T2", "LOCK_BREAKEVEN", "PROTECT_PROFIT"
    public string PendingActionLabel { get; set; } = "🟢 HOLDING IN PLAN";
    public string PendingActionMessage { get; set; } = string.Empty;
    public int ReminderCount { get; set; }
    public DateTime? LastReminderSentUtc { get; set; }
    public DateTime? SnoozedUntilUtc { get; set; }

    public bool IsClosed { get; set; }
    public decimal? ExitPrice { get; set; }
    public string? ExitReason { get; set; }
    public string? ExitDateIst { get; set; }
}

public class WhatsAppDispatchRecord
{
    public string Id { get; set; } = string.Empty;
    public DateTime SentAtUtc { get; set; } = DateTime.UtcNow;
    public string SentAtIst { get; set; } = string.Empty;
    public string PhoneNumber { get; set; } = "+918008439238";
    public string AlertType { get; set; } = "BUY_NOW"; // BUY_NOW, CUT_LOSS, BOOK_PROFIT_T1, BOOK_PROFIT_T2, LOCK_BREAKEVEN, PROTECT_PROFIT, TEST
    public string Symbol { get; set; } = string.Empty;
    public string MessageText { get; set; } = string.Empty;
    public string ProviderUsed { get; set; } = string.Empty;
    public bool Delivered { get; set; }
    public string DeliveryDetail { get; set; } = string.Empty;
    public string WaMeLink { get; set; } = string.Empty;
}

public class AlgoTradePersistedState
{
    public string LastAlertDateIst { get; set; } = string.Empty;
    public HashSet<string> AlertedBuySymbolsToday { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<AlgoTradeTrackedPosition> Positions { get; set; } = new();
    public List<WhatsAppDispatchRecord> DispatchLog { get; set; } = new();
}

public class AlgoTradeDashboardSnapshot
{
    public DateTime GeneratedAtUtc { get; set; } = DateTime.UtcNow;
    public string LastScanTimeIst { get; set; } = string.Empty;
    public bool MarketHoursActive { get; set; }
    public bool IsMonitoring { get; set; }
    public decimal RegimeExposureMultiplier { get; set; } = 1.0m;
    public string RegimeLabel { get; set; } = string.Empty;
    public string StatusMessage { get; set; } = string.Empty;

    public WhatsAppSettingsPublicStatus WhatsApp { get; set; } = new();
    public int UrgentReminderCount { get; set; }
    public List<AlgoTradeOpportunity> BuyNowCandidates { get; set; } = new();
    public List<AlgoTradeTrackedPosition> ActivePositions { get; set; } = new();
    public List<AlgoTradeTrackedPosition> ClosedPositions { get; set; } = new();
    public List<WhatsAppDispatchRecord> RecentAlerts { get; set; } = new();
}
