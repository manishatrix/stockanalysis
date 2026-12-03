namespace IndianStockAnalyzer.Models;

public sealed class ZerodhaSettingsConfig
{
    public string? ApiKey { get; set; }
    public string? ApiSecret { get; set; }
    public string? AccessToken { get; set; }
    public string? SessionDateIst { get; set; }
    public string? UserId { get; set; }
    public string? UserName { get; set; }
    public string? Email { get; set; }
    public bool DryRunMode { get; set; } = true; // Safety default: simulate orders until explicitly switched to Live
    public decimal MaxOrderValueInr { get; set; } = 100000m; // Per-order safety guardrail (₹1,00,000 default)
    public bool AutoPlaceGttOnBuy { get; set; } = true;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class ZerodhaConfigUpdateRequest
{
    public string? ApiKey { get; set; }
    public string? ApiSecret { get; set; }
    public bool? DryRunMode { get; set; }
    public decimal? MaxOrderValueInr { get; set; }
    public bool? AutoPlaceGttOnBuy { get; set; }
}

public sealed class ZerodhaStatusResponse
{
    public bool Configured { get; set; }
    public bool HasApiKey { get; set; }
    public bool Connected { get; set; }
    public bool SessionExpired { get; set; }
    public string ApiKeyMasked { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    public string SessionDateIst { get; set; } = string.Empty;
    public bool DryRunMode { get; set; } = true;
    public decimal MaxOrderValueInr { get; set; } = 100000m;
    public bool AutoPlaceGttOnBuy { get; set; } = true;
    public string LoginUrl { get; set; } = string.Empty;
    public string RedirectUrl { get; set; } = string.Empty;
    public string TierNote { get; set; } = "Free Personal Tier supported (Orders, GTT, Holdings, Positions & Margins; live quotes stay on Yahoo Finance).";
}

public sealed class ZerodhaOrderRequest
{
    public string Symbol { get; set; } = string.Empty; // e.g. RELIANCE.NS or RELIANCE
    public string Exchange { get; set; } = "NSE"; // NSE or BSE
    public string TransactionType { get; set; } = "BUY"; // BUY or SELL
    public string OrderType { get; set; } = "LIMIT"; // LIMIT, MARKET, SL, SL-M
    public string Product { get; set; } = "CNC"; // CNC (Delivery), MIS (Intraday), NRML
    public string Variety { get; set; } = "regular"; // regular or amo
    public int Quantity { get; set; }
    public decimal Price { get; set; }
    public decimal TriggerPrice { get; set; }
    public decimal ReferenceLtp { get; set; } // Used for guardrail calculation & OCO GTT last_price
    public bool AttachOcoGtt { get; set; }
    public decimal StopLossPrice { get; set; }
    public decimal TargetPrice { get; set; }
    public string Tag { get; set; } = "BharatStockAI";
}

public sealed class ZerodhaOrderResult
{
    public bool Success { get; set; }
    public bool IsDryRun { get; set; }
    public string OrderId { get; set; } = string.Empty;
    public int? GttTriggerId { get; set; }
    public string Exchange { get; set; } = "NSE";
    public string TradingSymbol { get; set; } = string.Empty;
    public string TransactionType { get; set; } = string.Empty;
    public int Quantity { get; set; }
    public decimal EffectivePrice { get; set; }
    public decimal EstimatedValueInr { get; set; }
    public string Message { get; set; } = string.Empty;
    public string? GttMessage { get; set; }
}

public sealed class ZerodhaPublisherPayload
{
    public string ActionUrl { get; set; } = "https://kite.zerodha.com/connect/basket";
    public string ApiKey { get; set; } = string.Empty;
    public string DataJson { get; set; } = "[]";
    public string Exchange { get; set; } = "NSE";
    public string TradingSymbol { get; set; } = string.Empty;
    public string TransactionType { get; set; } = "BUY";
    public int Quantity { get; set; }
    public decimal EffectivePrice { get; set; }
    public decimal EstimatedValueInr { get; set; }
}

public sealed class ZerodhaGttRequest
{
    public string Symbol { get; set; } = string.Empty;
    public string Exchange { get; set; } = "NSE";
    public int Quantity { get; set; }
    public decimal LastPrice { get; set; }
    public decimal StopLossPrice { get; set; }
    public decimal TargetPrice { get; set; }
    public string Product { get; set; } = "CNC";
}

public sealed class ZerodhaGttResult
{
    public bool Success { get; set; }
    public bool IsDryRun { get; set; }
    public int TriggerId { get; set; }
    public string Message { get; set; } = string.Empty;
}

public sealed class ZerodhaHoldingItem
{
    public string Symbol { get; set; } = string.Empty; // RELIANCE.NS
    public string TradingSymbol { get; set; } = string.Empty;
    public string Exchange { get; set; } = "NSE";
    public int Quantity { get; set; }
    public int T1Quantity { get; set; }
    public decimal AveragePrice { get; set; }
    public decimal LastPrice { get; set; }
    public decimal Pnl { get; set; }
    public decimal DayChangePercent { get; set; }
}

public sealed class ZerodhaOrderBookItem
{
    public string OrderId { get; set; } = string.Empty;
    public string TradingSymbol { get; set; } = string.Empty;
    public string Exchange { get; set; } = string.Empty;
    public string TransactionType { get; set; } = string.Empty;
    public string OrderType { get; set; } = string.Empty;
    public string Product { get; set; } = string.Empty;
    public int Quantity { get; set; }
    public int FilledQuantity { get; set; }
    public decimal Price { get; set; }
    public decimal AveragePrice { get; set; }
    public string Status { get; set; } = string.Empty;
    public string StatusMessage { get; set; } = string.Empty;
    public string OrderTimestamp { get; set; } = string.Empty;
}

public sealed class ZerodhaGttSummary
{
    public int TriggerId { get; set; }
    public string Type { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string TradingSymbol { get; set; } = string.Empty;
    public string Exchange { get; set; } = string.Empty;
    public decimal LastPrice { get; set; }
    public List<decimal> TriggerValues { get; set; } = new();
    public int Quantity { get; set; }
    public string CreatedAt { get; set; } = string.Empty;
}

public sealed class ZerodhaMarginsSummary
{
    public bool Enabled { get; set; }
    public decimal NetAvailableInr { get; set; }
    public decimal CashAvailableInr { get; set; }
    public decimal UsedMarginInr { get; set; }
}

public sealed class ZerodhaAccountOverview
{
    public bool Connected { get; set; }
    public bool DryRunMode { get; set; }
    public string UserId { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    public ZerodhaMarginsSummary Margins { get; set; } = new();
    public List<ZerodhaHoldingItem> Holdings { get; set; } = new();
    public List<ZerodhaOrderBookItem> Orders { get; set; } = new();
    public List<ZerodhaGttSummary> Gtts { get; set; } = new();
    public string? ErrorMessage { get; set; }
}
