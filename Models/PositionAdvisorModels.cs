namespace IndianStockAnalyzer.Models;

public class PositionAdvisorRequest
{
    public List<PositionAdvisorInput> Positions { get; set; } = new();
}

public class PositionAdvisorInput
{
    public string Id { get; set; } = string.Empty;
    public string Symbol { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Sector { get; set; } = string.Empty;
    public decimal BuyPrice { get; set; }
    public decimal Quantity { get; set; }
    public string Style { get; set; } = "swing";
    public string? OpenedAt { get; set; }
    public int MaxHoldDays { get; set; } = 15;
    public decimal InitialStopLoss { get; set; }
    public decimal TrailingStopLoss { get; set; }
    public decimal Target1 { get; set; }
    public decimal Target2 { get; set; }
    public decimal HighestPriceSeen { get; set; }
    public bool Target1Booked { get; set; }
    public bool PlanLocked { get; set; }
    public string Bucket { get; set; } = string.Empty; // "trading" or "core"
    public string StrategyTag { get; set; } = string.Empty; // "Breakout", "SupportCoil", "EvoEarlySM", "Core", "Manual"
    public decimal StructuralFloor { get; set; }
    public DateTime? EntryTimestampUtc { get; set; }
    public string Notes { get; set; } = string.Empty;
    public decimal? LivePriceOverride { get; set; }
    public decimal? DayHighOverride { get; set; }
}

public class PositionAdviceReport
{
    public DateTime GeneratedAtUtc { get; set; } = DateTime.UtcNow;
    public int TotalEvaluated { get; set; }
    public int SellNowCount { get; set; }
    public decimal SellNowValueInr { get; set; }
    public int TrimOrRotateCount { get; set; }
    public decimal TrimOrRotateValueInr { get; set; }
    public int WatchTightStopCount { get; set; }
    public decimal WatchTightStopValueInr { get; set; }
    public int StrongHoldCount { get; set; }
    public decimal StrongHoldValueInr { get; set; }
    public int TradingBucketCount { get; set; }
    public int CoreBucketCount { get; set; }
    public int MicroDustCount { get; set; }
    public List<string> TopRotationCandidates { get; set; } = new();
    public List<PositionAdviceItem> Items { get; set; } = new();
}

public class PositionAdviceItem
{
    public string PositionId { get; set; } = string.Empty;
    public string Symbol { get; set; } = string.Empty;
    public string ResolvedDataSymbol { get; set; } = string.Empty;
    public string ResolvedSector { get; set; } = string.Empty;
    public bool DataAvailable { get; set; }
    public string? DataWarning { get; set; }

    // Decisive Hold vs Sell direction
    public string VerdictCode { get; set; } = "HOLD_TIGHT_STOP"; // SELL_CUT_LOSS, SELL_LOCK_PROFIT, TRIM_BOOK_PROFIT, ROTATE_DEAD_MONEY, HOLD_TIGHT_STOP, STRONG_HOLD
    public string VerdictCategory { get; set; } = "WATCH"; // SELL, TRIM, WATCH, HOLD
    public string VerdictLabel { get; set; } = "🟡 HOLD · TIGHT STOP";
    public int UrgencyRank { get; set; } = 3; // 1=Sell Now, 2=Trim/Rotate, 3=Watch/Tight Stop, 4=Strong Hold
    public string BiasGuardTag { get; set; } = "Trend Check";
    public string HeadlineAction { get; set; } = string.Empty;
    public string ActionRuleSummary { get; set; } = string.Empty;
    public List<string> Drivers { get; set; } = new();

    // Anti-sunk-cost Fresh-Cash Test ("Would you buy this fresh today with cash?")
    public int FreshCashScore { get; set; } // 0..100
    public string WouldBuyFreshToday { get; set; } = "WAIT"; // YES, WAIT, NO

    // Objective price, peak-giveback & breakeven math
    public decimal CurrentPrice { get; set; }
    public decimal PositionValueInr { get; set; }
    public decimal PnlPct { get; set; }
    public decimal PeakPrice { get; set; }
    public decimal DrawdownFromPeakPct { get; set; }
    public decimal ProfitGivebackPct { get; set; }
    public decimal BreakevenClimbNeededPct { get; set; }

    // Concrete "Line in the Sand" trailing/cut floor & Asymmetric Exit Ladder
    public decimal RecommendedStopLoss { get; set; }
    public string RecommendedStopReason { get; set; } = string.Empty;
    public decimal DistanceToStopPct { get; set; }
    public decimal BreakevenPlusTaxStop { get; set; }
    public decimal Chandelier22dStop { get; set; }
    public string ExitLadderStage { get; set; } = "T+0 Initial Risk";
    public int DaysHeld { get; set; }
    public bool IsSettlingPeriod { get; set; } // daysHeld < 3 suppresses behavioral panic sells
    public string ResolvedBucket { get; set; } = "trading"; // "trading" or "core"
    public string ResolvedStrategyTag { get; set; } = "Manual";
    public bool IsMicroDust { get; set; } // Position value < ₹5,000
    public string? CorporateActionWarning { get; set; } // Demerger/split cost-basis anomaly flag

    // Technical & Institutional context
    public string MarketStage { get; set; } = "Unknown";
    public decimal Ema20 { get; set; }
    public decimal Ema50 { get; set; }
    public decimal Sma200 { get; set; }
    public double Rsi14 { get; set; }
    public double Rs60dVsNiftyPct { get; set; }
    public double DownDayRsPct { get; set; }
    public double? DeliveryPct { get; set; }
    public double ChurnRatio { get; set; }
    public double DistributionScore { get; set; }
    public double? PromoterQoQDeltaPct { get; set; }
    public bool IsEvoEarlySmartMoney { get; set; }
    public string? FinancialRating { get; set; }
}
