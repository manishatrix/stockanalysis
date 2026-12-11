namespace IndianStockAnalyzer.Models;

/// <summary>
/// Strictly causal feature vector capturing a stock's technical &amp; institutional state on a single bar
/// (used at T-1 to characterize what preceded today's top gainers/losers, and at T-0 to scan for tomorrow's movers).
/// </summary>
public sealed class MoverFeatureSnapshot
{
    public decimal Rsi14 { get; set; }
    public decimal VolRatio20d { get; set; }
    public decimal AtrCompressionRatio { get; set; }
    public decimal DistFrom20dHighPct { get; set; }
    public decimal DistFrom20dLowPct { get; set; }
    public decimal DistFromSma20Pct { get; set; }
    public decimal DistFromSma200Pct { get; set; }
    public decimal Clv { get; set; }
    public decimal Return5dPct { get; set; }
    public decimal DeliveryPct { get; set; }
    public decimal DeliveryRatio { get; set; }
    public decimal MacdHistPct { get; set; }
    public decimal IntradayRangePct { get; set; }
}

public sealed class DailyMoverEntry
{
    public int Rank { get; set; }
    public string Symbol { get; set; } = string.Empty;
    public string CompanyName { get; set; } = string.Empty;
    public string Sector { get; set; } = "Other";
    public string Direction { get; set; } = "GAINER"; // GAINER | LOSER
    public decimal ClosePrice { get; set; }
    public decimal PrevClose { get; set; }
    public decimal ChangePct { get; set; }
    public long Volume { get; set; }
    public decimal VolRatioToday { get; set; }
    public decimal TurnoverCr { get; set; }
    public string PriceSource { get; set; } = "EOD";
    public MoverFeatureSnapshot PreMoveFeatures { get; set; } = new();
    public MoverFeatureSnapshot TodayFeatures { get; set; } = new();
    public List<string> KeyPreMoveTraits { get; set; } = new();
}

public sealed class MoverPredictionFlag
{
    public int Rank { get; set; }
    public string Symbol { get; set; } = string.Empty;
    public string CompanyName { get; set; } = string.Empty;
    public string Sector { get; set; } = "Other";
    public string PredictedDirection { get; set; } = "TOMORROW_GAINER"; // TOMORROW_GAINER | TOMORROW_LOSER
    public decimal CurrentPrice { get; set; }
    public decimal TodayChangePct { get; set; }
    public decimal MatchScorePct { get; set; }
    public decimal SimilarityToTodayPct { get; set; }
    public decimal SimilarityToHistoryPct { get; set; }
    public string ConfidenceTier { get; set; } = "EARLY WATCH"; // HIGH MATCH | MODERATE MATCH | EARLY WATCH
    public string PatternBasis { get; set; } = string.Empty;
    public bool TopSectorMatch { get; set; }
    public List<string> MatchedTraits { get; set; } = new();
    public MoverFeatureSnapshot CurrentFeatures { get; set; } = new();
}

public sealed class MoverPredictionOutcome
{
    public string PredictionDate { get; set; } = string.Empty;
    public string EvaluatedDate { get; set; } = string.Empty;
    public string Symbol { get; set; } = string.Empty;
    public string PredictedDirection { get; set; } = "TOMORROW_GAINER";
    public decimal MatchScorePct { get; set; }
    public decimal NextDayReturnPct { get; set; }
    public decimal MarketMedianReturnPct { get; set; }
    public decimal AlphaVsMedianPct { get; set; }
    public bool Hit { get; set; }
    public bool LandedInTopMovers { get; set; }
}

public sealed class DailyMoversDayRecord
{
    public string Date { get; set; } = string.Empty; // yyyy-MM-dd
    public string RecordedAtIst { get; set; } = string.Empty;
    public bool IsFinalEod { get; set; }
    public int UniverseCount { get; set; }
    public decimal MarketMedianChangePct { get; set; }
    public int AdvanceCount { get; set; }
    public int DeclineCount { get; set; }
    public List<DailyMoverEntry> TopGainers { get; set; } = new();
    public List<DailyMoverEntry> TopLosers { get; set; } = new();
    public MoverFeatureSnapshot RestOfMarketBaseline { get; set; } = new();
    public List<MoverPredictionFlag> FlaggedForTomorrowGainers { get; set; } = new();
    public List<MoverPredictionFlag> FlaggedForTomorrowLosers { get; set; } = new();
    public List<MoverPredictionOutcome> GradedFromPreviousDay { get; set; } = new();
}

public sealed class PatternFeatureEdge
{
    public string FeatureKey { get; set; } = string.Empty;
    public string FeatureLabel { get; set; } = string.Empty;
    public string Direction { get; set; } = "GAINER"; // GAINER | LOSER
    public decimal MoverMean { get; set; }
    public decimal BaselineMean { get; set; }
    public decimal BaselineStd { get; set; }
    public decimal TStat { get; set; }
    public decimal EffectSizeD { get; set; }
    public int SampleCount { get; set; }
    public bool StatisticallySignificant { get; set; }
    public string RuleSummary { get; set; } = string.Empty;
}

public sealed class SectorClusterStat
{
    public string Sector { get; set; } = string.Empty;
    public int MoverCount { get; set; }
    public decimal SharePct { get; set; }
    public decimal AvgChangePct { get; set; }
}

public sealed class PredictionTrackRecordSummary
{
    public int TotalGradedDays { get; set; }
    public int TotalGradedPicks { get; set; }
    public int GainerPicks { get; set; }
    public decimal GainerHitRatePct { get; set; }
    public decimal GainerAvgNextDayRetPct { get; set; }
    public int LoserPicks { get; set; }
    public decimal LoserHitRatePct { get; set; }
    public decimal LoserAvgNextDayRetPct { get; set; }
    public List<MoverPredictionOutcome> RecentOutcomes { get; set; } = new();
}

public sealed class PatternDiscoverySummary
{
    public int RecordedDaysCount { get; set; }
    public int MinDaysForPreliminary { get; set; } = 5;
    public int MinDaysForConfirmed { get; set; } = 15;
    public string ConfirmationState { get; set; } = "RECORDING_INSUFFICIENT_DATA"; // RECORDING_INSUFFICIENT_DATA | PRELIMINARY_PATTERN | CONFIRMED_PATTERN
    public string ConfirmationHeadline { get; set; } = string.Empty;
    public string ConfirmationExplanation { get; set; } = string.Empty;
    public List<PatternFeatureEdge> RecordedGainerPatterns { get; set; } = new();
    public List<PatternFeatureEdge> RecordedLoserPatterns { get; set; } = new();
    public List<SectorClusterStat> HotGainerSectors { get; set; } = new();
    public List<SectorClusterStat> WeakLoserSectors { get; set; } = new();
    public int HistoricalBaselineDays { get; set; }
    public List<PatternFeatureEdge> HistoricalGainerPatterns { get; set; } = new();
    public List<PatternFeatureEdge> HistoricalLoserPatterns { get; set; } = new();
    public PredictionTrackRecordSummary TrackRecord { get; set; } = new();
}

public sealed class DailyMoversDayTimelineItem
{
    public string Date { get; set; } = string.Empty;
    public string RecordedAtIst { get; set; } = string.Empty;
    public bool IsFinalEod { get; set; }
    public decimal MarketMedianChangePct { get; set; }
    public string TopGainerSummary { get; set; } = string.Empty;
    public string TopLoserSummary { get; set; } = string.Empty;
    public int FlaggedGainersCount { get; set; }
    public int FlaggedLosersCount { get; set; }
    public int GradedHits { get; set; }
    public int GradedTotal { get; set; }
}

public sealed class DailyMoversPersistedHistory
{
    public DateTime LastUpdatedUtc { get; set; } = DateTime.UtcNow;
    public string StoragePath { get; set; } = "data/evolution/daily_movers_history.json";
    public List<DailyMoversDayRecord> Days { get; set; } = new();
}

public sealed class DailyMoversDashboardSnapshot
{
    public DateTime GeneratedAtUtc { get; set; } = DateTime.UtcNow;
    public string StatusMessage { get; set; } = string.Empty;
    public string JsonArchivePath { get; set; } = "data/evolution/daily_movers_history.json";
    public int TotalRecordedDays { get; set; }
    public bool IsLiveOverlayActive { get; set; }
    public DailyMoversDayRecord? TodayRecord { get; set; }
    public PatternDiscoverySummary PatternSummary { get; set; } = new();
    public List<MoverPredictionFlag> FlaggedTomorrowGainers { get; set; } = new();
    public List<MoverPredictionFlag> FlaggedTomorrowLosers { get; set; } = new();
    public List<DailyMoversDayTimelineItem> RecordedDaysTimeline { get; set; } = new();
}
