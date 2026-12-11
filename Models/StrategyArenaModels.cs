namespace IndianStockAnalyzer.Models;

public sealed class StrategyArenaPosition
{
    public string Id { get; set; } = string.Empty;
    public string ProfileId { get; set; } = string.Empty;
    public string ProfileLabel { get; set; } = string.Empty;
    public string ExecutionWindow { get; set; } = "OPEN_30M"; // OPEN_30M (09:45 IST) | CLOSE_30M (15:00 IST)
    public string Symbol { get; set; } = string.Empty;
    public string CompanyName { get; set; } = string.Empty;
    public string Sector { get; set; } = "Other";
    public string SignalReason { get; set; } = string.Empty;
    public string EntryDateIst { get; set; } = string.Empty; // yyyy-MM-dd
    public DateTime EntryUtc { get; set; } = DateTime.UtcNow;
    public decimal EntryPrice { get; set; }
    public int Quantity { get; set; }
    public decimal InvestedInr { get; set; }
    public decimal LastPrice { get; set; }
    public int TradingDaysHeld { get; set; }
    public int TargetHoldDays { get; set; } = 5;
    public decimal NetReturnPct { get; set; }
    public decimal NetPnlInr { get; set; }

    // Populated on 5-day square-off
    public bool IsClosed { get; set; }
    public string? ExitDateIst { get; set; }
    public DateTime? ExitUtc { get; set; }
    public decimal? ExitPrice { get; set; }
    public string? ExitReason { get; set; }

    // Nifty 50 benchmark attribution (separates true stock-picking alpha from rising-market beta)
    public decimal? NiftyEntryPrice { get; set; }
    public decimal? NiftyExitPrice { get; set; }
    public decimal? NiftyReturnPct { get; set; }
    public decimal? AlphaVsNiftyPct { get; set; }
    public string? NiftyRegime { get; set; } // UP (>= +0.75%) | SIDEWAYS (-0.75%..+0.75%) | DOWN (<= -0.75%)
}

public sealed class StrategyArenaProfileState
{
    public string ProfileId { get; set; } = string.Empty;       // e.g. "arena_wyckoff_open30m"
    public string DisplayName { get; set; } = string.Empty;     // e.g. "Arena_Wyckoff_Open30m"
    public string StrategyKey { get; set; } = string.Empty;     // WYCKOFF | SMARTMONEY_WYCKOFF | K12_GENE | TOMORROW_GAINERS
    public string ExecutionWindow { get; set; } = "OPEN_30M";   // OPEN_30M (09:45 IST) | CLOSE_30M (15:00 IST)
    public string ExecutionWindowLabel { get; set; } = "🌅 09:45 IST (Open+30m)";
    public string DashboardSource { get; set; } = string.Empty; // Human-readable strategy description
    public string EntryRuleSummary { get; set; } = string.Empty;
    public decimal StartingCapitalInr { get; set; } = 500_000m;
    public string? LastTradeDateIst { get; set; }
    public List<StrategyArenaPosition> OpenPositions { get; set; } = new();
    public List<StrategyArenaPosition> ClosedPositions { get; set; } = new();
}

public sealed class StrategyArenaProfileMetrics
{
    public int LeaderboardRank { get; set; }
    public string ProfileId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string StrategyKey { get; set; } = string.Empty;
    public string ExecutionWindow { get; set; } = "OPEN_30M";
    public string ExecutionWindowLabel { get; set; } = string.Empty;
    public string DashboardSource { get; set; } = string.Empty;
    public string EntryRuleSummary { get; set; } = string.Empty;
    public decimal StartingCapitalInr { get; set; } = 500_000m;
    public decimal DeployedCapitalInr { get; set; }
    public decimal DeployedReturnPct { get; set; }
    public decimal CurrentEquityInr { get; set; } = 500_000m;
    public decimal TotalNetPnlInr { get; set; }
    public decimal TotalNetReturnPct { get; set; }
    public decimal RealizedPnlInr { get; set; }
    public decimal UnrealizedPnlInr { get; set; }
    public int OpenCount { get; set; }
    public int MaxOpenSlots { get; set; } = 10;
    public int ClosedCount { get; set; }
    public int WinningClosedCount { get; set; }
    public decimal WinRatePct { get; set; }
    public decimal AvgClosedReturnPct { get; set; }
    public decimal ProfitFactor { get; set; }
    public string? LastTradeDateIst { get; set; }
}

public sealed class StrategyArenaPersistedState
{
    public DateTime LastUpdatedUtc { get; set; } = DateTime.UtcNow;
    public int MandatoryHoldTradingDays { get; set; } = 5;
    public int MaxNewBuysPerDayPerProfile { get; set; } = 3;
    public int MaxOpenPositionsPerProfile { get; set; } = 10;
    public decimal PerTradeNotionalInr { get; set; } = 50_000m;
    public decimal RoundTripCostPct { get; set; } = 0.38m;
    public List<StrategyArenaProfileState> Profiles { get; set; } = new();
}

public sealed class StrategyArenaReport
{
    public DateTime GeneratedAtUtc { get; set; } = DateTime.UtcNow;
    public string GeneratedAtIst { get; set; } = string.Empty;
    public string StatusMessage { get; set; } = string.Empty;
    public int MandatoryHoldTradingDays { get; set; } = 5;
    public int MaxNewBuysPerDayPerProfile { get; set; } = 3;
    public int MaxOpenPositionsPerProfile { get; set; } = 10;
    public decimal PerTradeNotionalInr { get; set; } = 50_000m;
    public decimal RoundTripCostPct { get; set; } = 0.38m;
    public string LeadingProfileSummary { get; set; } = string.Empty;
    public string TimingComparisonSummary { get; set; } = string.Empty;
    public bool IsMarketOpenNow { get; set; }
    public string ActiveWindowNow { get; set; } = "CLOSED"; // OPEN_30M | CLOSE_30M | LIVE_MONITOR | CLOSED
    public List<StrategyArenaProfileMetrics> Leaderboard { get; set; } = new();
    public List<StrategyArenaPosition> AllOpenPositions { get; set; } = new();
    public List<StrategyArenaPosition> RecentClosedPositions { get; set; } = new();
}

public sealed class ArenaRegimeBucketStats
{
    public string Regime { get; set; } = "ALL"; // ALL | UP | SIDEWAYS | DOWN | SIDEWAYS_OR_DOWN
    public int ClosedTrades { get; set; }
    public int Wins { get; set; }
    public decimal WinRatePct { get; set; }
    public decimal AvgNetReturnPct { get; set; }
    public decimal AvgNiftyReturnPct { get; set; }
    public decimal AvgAlphaVsNiftyPct { get; set; }
    public decimal TotalNetPnlInr { get; set; }
    public int BeatNiftyCount { get; set; }
    public decimal BeatNiftyPct { get; set; }
}

public sealed class ArenaProfileAttributionSummary
{
    public string ProfileId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string StrategyKey { get; set; } = string.Empty;
    public string ExecutionWindow { get; set; } = "OPEN_30M";
    public string ExecutionWindowLabel { get; set; } = string.Empty;
    public string DashboardSource { get; set; } = string.Empty;
    public ArenaRegimeBucketStats AllClosed { get; set; } = new() { Regime = "ALL" };
    public ArenaRegimeBucketStats NiftyUp { get; set; } = new() { Regime = "UP" };
    public ArenaRegimeBucketStats NiftySideways { get; set; } = new() { Regime = "SIDEWAYS" };
    public ArenaRegimeBucketStats NiftyDown { get; set; } = new() { Regime = "DOWN" };
    public ArenaRegimeBucketStats NiftySidewaysOrDown { get; set; } = new() { Regime = "SIDEWAYS_OR_DOWN" };
    public string AlphaVerdictCode { get; set; } = "AWAITING_DATA";
    public string AlphaVerdictLabel { get; set; } = "⏳ Awaiting Squared-Off Trades";
    public string AlphaVerdictDetail { get; set; } = string.Empty;
}

public sealed class ArenaSquaredOffAttributionReport
{
    public DateTime GeneratedAtUtc { get; set; } = DateTime.UtcNow;
    public string GeneratedAtIst { get; set; } = string.Empty;
    public string? FilterProfileId { get; set; }
    public bool IncludesOpenPreview { get; set; }
    public decimal NiftyUpDownThresholdPct { get; set; } = 0.75m;
    public int TotalClosedTrades { get; set; }
    public int TotalOpenPreviewTrades { get; set; }
    public string OverallVerdictSummary { get; set; } = string.Empty;
    public List<ArenaProfileAttributionSummary> ProfileAttribution { get; set; } = new();
    public List<StrategyArenaPosition> SquaredOffTrades { get; set; } = new();
    public List<StrategyArenaPosition> OpenPreviewTrades { get; set; } = new();
}
