namespace IndianStockAnalyzer.Models;

public class UserPortfolioPosition
{
    public string Id { get; set; } = string.Empty;
    public string Symbol { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Sector { get; set; } = "Indian Equity";
    public decimal BuyPrice { get; set; }
    public decimal Quantity { get; set; }

    // Institutional Frozen Entry Plan & Ratchet-Only Position Lifecycle (persisted per user)
    public string Style { get; set; } = "swing"; // "swing" or "positional"
    public string OpenedAt { get; set; } = string.Empty; // YYYY-MM-DD
    public int MaxHoldDays { get; set; } // Time-stop horizon (defaults to 15D swing / 45D positional)
    public decimal InitialStopLoss { get; set; } // Frozen entry stop-loss defining 1R (never moves down)
    public decimal TrailingStopLoss { get; set; } // Active ratchet-only stop-loss (ONLY moves up)
    public decimal Target1 { get; set; } // Frozen Target 1 (partial book + break-even lock)
    public decimal Target2 { get; set; } // Frozen Target 2 (extended runner target)
    public decimal HighestPriceSeen { get; set; } // High watermark since entry
    public bool Target1Booked { get; set; } // True after partial profit booking at T1
    public decimal RealizedPartialPnl { get; set; } // Realized P&L booked from T1 scale-out
    public bool PlanLocked { get; set; } // True once entry SL/T1/T2 are frozen
    public int? ZerodhaGttId { get; set; } // Optional linked Zerodha Kite OCO GTT trigger_id
    public string Bucket { get; set; } = string.Empty; // "trading" (Active Swing/Positional) or "core" (Long-Term Demat)
    public string StrategyTag { get; set; } = string.Empty; // "Breakout", "SupportCoil", "EvoEarlySM", "Core", "Manual"
    public decimal StructuralFloor { get; set; } // Support floor / 1.8*ATR entry structural stop
    public DateTime? EntryTimestampUtc { get; set; } // Exact entry UTC timestamp (enforces 3-day settling gate)
    public string Notes { get; set; } = string.Empty;
}

public class UserRiskSettings
{
    public decimal Capital { get; set; } = 500000m;
    public decimal RiskPerTradePercent { get; set; } = 1.0m;
    public decimal MaxPortfolioExposurePercent { get; set; } = 80m;
    public decimal MaxSectorExposurePercent { get; set; } = 25m;
    public int MaxConcurrentPositions { get; set; } = 10;
}

public class UserPaperTrade
{
    public string Id { get; set; } = string.Empty;
    public string Symbol { get; set; } = string.Empty;
    public string Style { get; set; } = "swing";
    public decimal EntryPrice { get; set; }
    public decimal CurrentPrice { get; set; }
    public decimal StopLoss { get; set; }
    public decimal Target1 { get; set; }
    public decimal Quantity { get; set; }
    public string Notes { get; set; } = string.Empty;
    public string OpenedAt { get; set; } = string.Empty;
}

public class UserJournalEntry
{
    public string Id { get; set; } = string.Empty;
    public string ClosedDate { get; set; } = string.Empty;
    public string Symbol { get; set; } = string.Empty;
    public string Style { get; set; } = "swing";
    public decimal Quantity { get; set; }
    public decimal EntryPrice { get; set; }
    public decimal ExitPrice { get; set; }
    public decimal NetPnl { get; set; }
    public decimal RMultiple { get; set; }
    public string Notes { get; set; } = string.Empty;
}

public class UserAlertRule
{
    public string Id { get; set; } = string.Empty;
    public string Symbol { get; set; } = string.Empty;
    public string Condition { get; set; } = "price_above";
    public decimal Threshold { get; set; }
    public decimal? LastValue { get; set; }
    public bool Triggered { get; set; }
    public string Note { get; set; } = string.Empty;
}

public class UserProfileData
{
    public string UserId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime LastUpdatedUtc { get; set; } = DateTime.UtcNow;
    public List<UserPortfolioPosition> PortfolioPositions { get; set; } = new();
    public UserRiskSettings RiskSettings { get; set; } = new();
    public List<UserPaperTrade> PaperTrades { get; set; } = new();
    public List<UserJournalEntry> JournalEntries { get; set; } = new();
    public List<UserAlertRule> Alerts { get; set; } = new();
}

public class UserProfileSummary
{
    public string UserId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public int PositionCount { get; set; }
    public int PaperTradeCount { get; set; }
    public int AlertCount { get; set; }
    public DateTime LastUpdatedUtc { get; set; }
}

public class SelectUserRequest
{
    public string Name { get; set; } = string.Empty;
}
