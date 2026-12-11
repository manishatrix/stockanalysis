namespace IndianStockAnalyzer.Models;

/// <summary>
/// Single automated paper trade executed by the "autotrade" user profile
/// (either Top-5 Breakout Momentum or Top-5 Support Zone Coil).
/// Exit rule: Sell at +5.0% upside target OR after 5 trading days, whichever comes first.
/// </summary>
public class AutoTradeRecord
{
    public string Id { get; set; } = string.Empty;
    public string StrategyBucket { get; set; } = "Breakout"; // "Breakout" or "SupportCoil"
    public int ScreenerRank { get; set; }
    public int ScreenerScore { get; set; }
    public string Symbol { get; set; } = string.Empty;
    public string CompanyName { get; set; } = string.Empty;
    public string Sector { get; set; } = string.Empty;

    public string EntryDateIst { get; set; } = string.Empty; // YYYY-MM-DD
    public DateTime EntryTimeUtc { get; set; }
    public decimal EntryPrice { get; set; }
    public decimal StructuralFloor { get; set; }             // Persisted structural support / 1.8x ATR floor
    public decimal TargetPrice { get; set; }                 // EntryPrice * (1 + TargetPct/100)
    public decimal Quantity { get; set; }
    public decimal AllocatedNotionalInr { get; set; }
    public decimal RegimeMultiplierAtEntry { get; set; } = 1.0m;

    public decimal LastPrice { get; set; }
    public decimal HighestPriceSeen { get; set; }
    public int TradingDaysHeld { get; set; }

    public bool IsClosed { get; set; }
    public string? ExitDateIst { get; set; }
    public DateTime? ExitTimeUtc { get; set; }
    public decimal? ExitPrice { get; set; }
    public string ExitReason { get; set; } = "Open";         // "Open", "Target +5% Hit", "5-Day Time Exit"

    public decimal GrossReturnPct { get; set; }
    public decimal NetReturnPct { get; set; }                // After 0.38% NSE round-trip STT/brokerage/slippage
    public decimal NetPnlInr { get; set; }
}

/// <summary>
/// Performance breakdown for one strategy bucket (Breakout Momentum, Support Zone Coil, or Combined 50/50).
/// </summary>
public class AutoTradeBucketMetrics
{
    public string BucketName { get; set; } = string.Empty;
    public int TotalTrades { get; set; }
    public int OpenTrades { get; set; }
    public int ClosedTrades { get; set; }
    public int Target5PctHits { get; set; }
    public int TimeExit5dCount { get; set; }
    public decimal TargetHitRatePct { get; set; }
    public decimal WinRatePct { get; set; }
    public decimal AvgGrossReturnPct { get; set; }
    public decimal AvgNetReturnPct { get; set; }             // Per trade net of NSE costs
    public decimal RealizedProfitPct { get; set; }           // Cumulative realized % on allocated capital
    public decimal UnrealizedProfitPct { get; set; }         // Open positions mark-to-market %
    public decimal TotalNetProfitPct { get; set; }           // Realized + Unrealized %
    public decimal TotalNetPnlInr { get; set; }
    public decimal TotalCapitalDeployedInr { get; set; }
    public decimal ProfitFactor { get; set; }
    public decimal AvgHoldDays { get; set; }
}

/// <summary>
/// Historical simulation of the EXACT same 5-day / +5% exit rule (Top 5/day Breakout vs Top 5/day Support Coil vs Combined)
/// across Discovery (2020-2025) and Unseen OOS (2025-2026) so users see immediately which approach won historically.
/// </summary>
public class AutoTradeRuleBacktestComparison
{
    public string PeriodLabel { get; set; } = string.Empty;
    public AutoTradeBucketMetrics BreakoutMetrics { get; set; } = new();
    public AutoTradeBucketMetrics SupportCoilMetrics { get; set; } = new();
    public AutoTradeBucketMetrics CombinedMetrics { get; set; } = new();
    public string WinnerLabel { get; set; } = string.Empty;
    public string Verdict { get; set; } = string.Empty;
}

/// <summary>
/// Persisted state & full tracking report for the "autotrade" user profile.
/// </summary>
public class AutoTradeLedgerState
{
    public string UserId { get; set; } = "autotrade";
    public string DisplayName { get; set; } = "AutoTrade";
    public bool AutoEnabled { get; set; } = true;
    public int TopNPerBucket { get; set; } = 5;
    public decimal TargetUpsidePct { get; set; } = 5.0m;
    public int MaxHoldTradingDays { get; set; } = 30; // Data-validated default: 30D/+5% (74-76% WR, PF 1.52+); configurable to 5D/30D/60D
    public decimal AllocationPerTradeInr { get; set; } = 20000m;
    public decimal RoundTripCostPct { get; set; } = 0.38m;
    public string LastBuyDateIst { get; set; } = string.Empty;
    public DateTime? LastMonitorCheckUtc { get; set; }
    public List<AutoTradeRecord> Trades { get; set; } = new();
    public AutoTradeRuleBacktestComparison? DiscoveryBacktest { get; set; }
    public AutoTradeRuleBacktestComparison? OosBacktest { get; set; }
}

/// <summary>
/// API response payload for the AutoTrade Tracking & Comparison Report UI.
/// </summary>
public class AutoTradeTrackingReport
{
    public string UserId { get; set; } = "autotrade";
    public string DisplayName { get; set; } = "AutoTrade";
    public bool AutoEnabled { get; set; } = true;
    public bool IsRunning { get; set; }
    public string StatusMessage { get; set; } = string.Empty;
    public string LastBuyDateIst { get; set; } = string.Empty;
    public DateTime? LastMonitorCheckUtc { get; set; }
    public string NextScheduledMarketOpenIst { get; set; } = string.Empty;

    public int TopNPerBucket { get; set; } = 5;
    public decimal TargetUpsidePct { get; set; } = 5.0m;
    public int MaxHoldTradingDays { get; set; } = 30; // Data-validated default: 30D/+5% (74-76% WR, PF 1.52+); configurable to 5D/30D/60D
    public decimal AllocationPerTradeInr { get; set; } = 20000m;

    // Live forward tracking metrics
    public AutoTradeBucketMetrics LiveBreakout { get; set; } = new();
    public AutoTradeBucketMetrics LiveSupportCoil { get; set; } = new();
    public AutoTradeBucketMetrics LiveCombined { get; set; } = new();
    public string LiveComparisonWinner { get; set; } = "Collecting Live Data";
    public string LiveComparisonVerdict { get; set; } = string.Empty;

    // 6-Year historical validation of THIS EXACT 5-day / +5% rule
    public AutoTradeRuleBacktestComparison? DiscoveryBacktest { get; set; }
    public AutoTradeRuleBacktestComparison? OosBacktest { get; set; }

    public List<AutoTradeRecord> OpenTrades { get; set; } = new();
    public List<AutoTradeRecord> ClosedTrades { get; set; } = new();
}
