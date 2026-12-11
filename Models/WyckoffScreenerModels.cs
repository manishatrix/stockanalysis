namespace IndianStockAnalyzer.Models;

public sealed class WyckoffScreenerPick
{
    public int Rank { get; set; }
    public int TierPriority { get; set; } // 1=LPS (Best), 2=Spring, 3=Fresh SOS, 4=Tight Base Watchlist, 9=Sell Point
    public string Symbol { get; set; } = string.Empty;
    public string CompanyName { get; set; } = string.Empty;
    public string Sector { get; set; } = "Other";
    public decimal CurrentPrice { get; set; }
    public decimal DailyChangePct { get; set; }
    public string PriceSource { get; set; } = "EOD";

    // Strict Wyckoff Schematic Classification
    public string WyckoffTier { get; set; } = string.Empty;        // "LPS_PULLBACK" | "SPRING" | "FRESH_SOS" | "TIGHT_BASE_WATCH" | "UTAD_SELL" | "SOW_SELL" | "LPSY_SELL"
    public string WyckoffStageLabel { get; set; } = string.Empty;  // "Phase D — LPS Pullback" etc.
    public string ActionVerdict { get; set; } = string.Empty;      // "🏆 BEST BUY (LPS)" | "🟢 BUY (SPRING)" | "🟢 BUY (FRESH SOS)" | "👀 WATCH BASE" | "🔴 SELL (UTAD)"
    public decimal WyckoffScore { get; set; }                      // 0..100 strict composite score

    // Trading Range & Strict Pullback / Pivot Geometry
    public decimal BaseFloorPrice { get; set; }
    public decimal BaseCeilingPrice { get; set; }
    public decimal BaseWidthPct { get; set; }
    public decimal DistFromCeilingPct { get; set; }
    public decimal PullbackFromSosHighPct { get; set; }
    public decimal ExtFromSma20Pct { get; set; }
    public decimal ExtFromSma200Pct { get; set; }

    // Effort vs Result (Volume, CLV & NSE Delivery)
    public decimal TodayRelVol { get; set; }
    public decimal BreakoutMaxRelVol { get; set; }
    public decimal UpDownVolRatio20d { get; set; }
    public decimal AtrCompressionRatio { get; set; }
    public decimal Clv { get; set; }
    public decimal Rsi14 { get; set; }
    public decimal? DeliveryPct { get; set; }
    public decimal? CumDeliverySurge15d { get; set; }
    public decimal AvgDailyTurnoverCr { get; set; }

    // Strict Trade Levels (No-Chase Structural Stop & Target)
    public decimal StructuralStopLoss { get; set; }
    public decimal StopRiskPct { get; set; }
    public decimal Target1Price { get; set; }
    public decimal RiskRewardRatio { get; set; }

    // Exact Proof Checklist (every strict gate passed)
    public List<string> StrictRulesPassed { get; set; } = new();
    public string ActionSummary { get; set; } = string.Empty;
}

public sealed class WyckoffStrictRejectionStats
{
    public int UniverseScanned { get; set; }
    public int LiquidEligible { get; set; }
    public int RejectedBelowStage2 { get; set; }
    public int RejectedBadBaseGeometry { get; set; }
    public int RejectedExtendedChased { get; set; }
    public int RejectedWeakVolumeOrClv { get; set; }
    public int RejectedPullbackTooHeavyVol { get; set; }
    public int RejectedLowDeliveryOrChurn { get; set; }
    public int PassedStrictBuyTotal { get; set; }
    public int PassedLpsCount { get; set; }
    public int PassedSpringCount { get; set; }
    public int PassedFreshSosCount { get; set; }
    public int PassedBaseWatchCount { get; set; }
    public int StrictSellWarningsCount { get; set; }
}

public sealed class WyckoffScreenerReport
{
    public DateTime GeneratedAtUtc { get; set; } = DateTime.UtcNow;
    public string GeneratedAtIst { get; set; } = string.Empty;
    public double ElapsedSeconds { get; set; }
    public bool IsLiveOverlayActive { get; set; }
    public string ActiveBarDateIst { get; set; } = string.Empty;
    public int LiveBarsSynthesizedCount { get; set; }
    public string StatusMessage { get; set; } = string.Empty;
    public WyckoffStrictRejectionStats Stats { get; set; } = new();
    public List<WyckoffScreenerPick> StrictBuyPicks { get; set; } = new();     // Ranked strictly: Tier 1 LPS -> Tier 2 Spring -> Tier 3 Fresh SOS
    public List<WyckoffScreenerPick> CoilingWatchlist { get; set; } = new();   // Tier 4 Tight Stage-2 Bases approaching trigger (NOT buyable yet)
    public List<WyckoffScreenerPick> StrictSellWarnings { get; set; } = new(); // Strict UTAD / SOW / LPSY distribution sell points
}
