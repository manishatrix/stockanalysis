namespace IndianStockAnalyzer.Models;

/// <summary>
/// Single stock ranked on the "Breakout Momentum (Anti-Fizzle)" screener:
/// Fresh breakout above 20D/50D/60D base resistance verified with technical, NSE Bhavcopy delivery,
/// PIT SEBI shareholding, sector strength, and cached fundamental guardrails.
/// </summary>
public class BreakoutScreenerItem
{
    public int Rank { get; set; }
    public string Symbol { get; set; } = string.Empty;
    public string CompanyName { get; set; } = string.Empty;
    public string Sector { get; set; } = string.Empty;
    public string LiquidityBucket { get; set; } = "Large/Liquid";
    public decimal CurrentPrice { get; set; }
    public decimal DailyChangePct { get; set; }

    // Breakout quality & anti-fizzle scoring
    public string BreakoutBucket { get; set; } = "Confirmed Breakout"; // "Confirmed Breakout" vs "Pre-Breakout Base"
    public string BreakoutType { get; set; } = "50D Base Breakout";
    public decimal BreakoutLevel { get; set; }
    public decimal High52wPrice { get; set; }
    public int DaysSinceBreakout { get; set; }
    public decimal ExtensionAboveBreakoutPct { get; set; }
    public decimal PriorBaseRangePct { get; set; }
    public int MomentumCarryScore { get; set; }          // 0 - 100
    public string FizzleRiskLabel { get; set; } = "Low"; // Low, Moderate, Elevated
    public bool IsEvoEarlySmartMoney { get; set; }       // True when Evolution Lab Stage-2 (MomRank>=74%) + Early SM Accum
    public string EarlySmTag { get; set; } = string.Empty;
    public decimal CrossSectionalMomRankPct { get; set; }
    public decimal InformationRatio60d { get; set; }     // Beta & Sector-Neutral IR_60d
    public decimal ResidualAlpha60dPct { get; set; }     // Pure stock-specific 60D alpha
    public decimal Idas15d { get; set; }                 // Institutional Delivery Absorption Score (15D)
    public decimal ExpectedValueR { get; set; }          // Regime-weighted E[R]
    public string PriceFeedSource { get; set; } = "Warehouse EOD";

    // Full technical & institutional confirmation telemetry
    public decimal RelativeVolume { get; set; }
    public decimal CloseLocationValue { get; set; }
    public decimal UpperWickPct { get; set; }
    public decimal Rsi14 { get; set; }
    public decimal MacdHist { get; set; }
    public bool IsStage2Uptrend { get; set; }
    public decimal DistFrom52wHighPct { get; set; }
    public decimal Rs60dVsNiftyPct { get; set; }
    public decimal SectorRs60dPct { get; set; }
    public decimal DownDayRsPct { get; set; }
    public decimal? DeliveryPct { get; set; }
    public decimal? DeliveryPctZScore { get; set; }
    public decimal? CumDeliverySurge15d { get; set; }
    public decimal ChurnRatio { get; set; }
    public decimal? AvgTicketSizeZScore { get; set; }
    public decimal? LatestInstQoQDeltaPct { get; set; }
    public decimal? LatestPromoterQoQDeltaPct { get; set; }
    public string CachedFinancialRating { get; set; } = string.Empty;
    public string CachedFinancialSummary { get; set; } = string.Empty;

    // Actionable levels
    public decimal StopLossPrice { get; set; }
    public decimal RiskPct { get; set; }
    public decimal Target1Price { get; set; }
    public decimal Target2Price { get; set; }
    public decimal RiskRewardRatio { get; set; }

    public List<string> PassedChecks { get; set; } = new();
    public List<string> CautionFlags { get; set; } = new();
    public string Summary { get; set; } = string.Empty;
}

/// <summary>
/// Single stock ranked on the "Support Zone Coils (About to Rise)" screener:
/// Languishing at a proven multi-month support floor (>= 2 touches, never broken) with
/// empirically validated turn-up, delivery absorption, and trend/fundamental guardrails.
/// </summary>
public class SupportCoilScreenerItem
{
    public int Rank { get; set; }
    public string Symbol { get; set; } = string.Empty;
    public string CompanyName { get; set; } = string.Empty;
    public string Sector { get; set; } = string.Empty;
    public string LiquidityBucket { get; set; } = "Large/Liquid";
    public decimal CurrentPrice { get; set; }
    public decimal DailyChangePct { get; set; }

    // Support zone & reversal inflection metrics
    public decimal SupportFloorPrice { get; set; }
    public decimal ResistanceCeilingPrice { get; set; }
    public decimal DistAboveSupportPct { get; set; }
    public decimal UpsideToResistancePct { get; set; }
    public int SupportTouchCount { get; set; }
    public int BaseDurationDays { get; set; }
    public int SupportReadinessScore { get; set; }         // 0 - 100
    public string TurnStatus { get; set; } = "Turning Up"; // Turning Up Now, Higher-Low Hold, Quiet Base Accum
    public string CoilStage { get; set; } = "Turning Up";  // "Turning Up" (CLV >= 0.60) vs "Coiling (Watch)"
    public bool HasDownDayInstAccum { get; set; }          // Validated OOS edge: Down-Day RS >= +0.30% + Fresh 5D Deliv >= 1.15x
    public string EarlySmTag { get; set; } = string.Empty;
    public decimal InformationRatio60d { get; set; }
    public decimal Idas15d { get; set; }
    public decimal ExpectedValueR { get; set; }
    public string PriceFeedSource { get; set; } = "Warehouse EOD";

    // Full technical & institutional confirmation telemetry
    public bool AboveSma200 { get; set; }
    public bool HigherLowFormed { get; set; }
    public decimal Rsi14 { get; set; }
    public decimal Rsi5dChange { get; set; }
    public int MacdRisingDays { get; set; }
    public decimal CloseLocationValue { get; set; }
    public decimal DownDayRsPct { get; set; }
    public decimal SectorRs60dPct { get; set; }
    public decimal? DeliveryPct { get; set; }
    public decimal? DeliveryPctZScore { get; set; }
    public decimal? CumDeliverySurge15d { get; set; }
    public decimal ChurnRatio { get; set; }
    public decimal? LatestInstQoQDeltaPct { get; set; }
    public decimal? LatestPromoterQoQDeltaPct { get; set; }
    public string CachedFinancialRating { get; set; } = string.Empty;
    public string CachedFinancialSummary { get; set; } = string.Empty;

    // Actionable levels
    public decimal StopLossPrice { get; set; }
    public decimal RiskPct { get; set; }
    public decimal Target1Price { get; set; }
    public decimal Target2Price { get; set; }
    public decimal RiskRewardRatio { get; set; }

    public List<string> PassedChecks { get; set; } = new();
    public List<string> CautionFlags { get; set; } = new();
    public string Summary { get; set; } = string.Empty;
}

/// <summary>
/// Strictly causal chronological backtest audit metrics (Discovery vs Unseen OOS Holdout)
/// measured net of NSE STT/brokerage/slippage against both Nifty 50 and Equal-Weight Nifty 500.
/// </summary>
public class ScreenerBacktestStats
{
    public string PeriodLabel { get; set; } = string.Empty;
    public int SampleCount { get; set; }
    public int UniqueDates { get; set; }
    public decimal Avg20dVsNifty50Pct { get; set; }
    public decimal Avg20dVsEwNifty500Pct { get; set; }
    public decimal Avg60dVsNifty50Pct { get; set; }
    public decimal Avg60dVsEwNifty500Pct { get; set; }
    public decimal DateClusteredTStat60d { get; set; }
    public decimal NeweyWestHacTStat60d { get; set; }
    public int FrictionCostBps { get; set; } = 38;
    public decimal FailureRatePct { get; set; }           // 5D Fizzle % (Breakouts) or 15D Support Break % (Support)
    public decimal BaselineFailureRatePct { get; set; }   // Unfiltered baseline failure % for honest comparison
    public decimal HoldOrFollowThroughPct { get; set; }   // 100 - FailureRatePct
    public decimal Rally40dHitRatePct { get; set; }       // Hits +10% before -6% stop within 40D
    public decimal WinRate60dVsNifty50Pct { get; set; }
}

/// <summary>
/// Combined live screener + 6-year empirical validation report for both dedicated screens.
/// </summary>
public class BreakoutSupportScreenerReport
{
    public DateTime GeneratedAtUtc { get; set; } = DateTime.UtcNow;
    public double ElapsedSeconds { get; set; }
    public int StocksScanned { get; set; }
    public string LatestMarketDate { get; set; } = string.Empty;
    public decimal Nifty500Breadth50DmaPct { get; set; }
    public decimal RegimeExposureMultiplier { get; set; } = 1.0m; // Continuous w_reg in [0.0, 1.0]
    public string RecommendedHorizonMode { get; set; } = "Positional (3–8W)";
    public string FeedSourceBanner { get; set; } = "Warehouse EOD";

    // Screen 1: Fresh Breakouts That Carry Momentum
    public List<BreakoutScreenerItem> BreakoutMomentumPicks { get; set; } = new();
    public ScreenerBacktestStats BreakoutDiscoveryStats { get; set; } = new();
    public ScreenerBacktestStats BreakoutOosStats { get; set; } = new();
    public string BreakoutValidationVerdict { get; set; } = string.Empty;

    // Screen 2: Long Support Zone Coils About to Rise
    public List<SupportCoilScreenerItem> SupportCoilPicks { get; set; } = new();
    public ScreenerBacktestStats SupportDiscoveryStats { get; set; } = new();
    public ScreenerBacktestStats SupportOosStats { get; set; } = new();
    public string SupportValidationVerdict { get; set; } = string.Empty;
}
