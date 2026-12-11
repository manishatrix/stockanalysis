namespace IndianStockAnalyzer.Models;

public class StockQuote
{
    public DateTime Date { get; set; }
    public decimal Open { get; set; }
    public decimal High { get; set; }
    public decimal Low { get; set; }
    public decimal Close { get; set; }
    public long Volume { get; set; }
    public decimal? AdjustedClose { get; set; }
}

public class MacdCrossoverInfo
{
    /// <summary>
    /// Bullish Crossover, Bullish Continuation, Bearish Crossover, Bearish, Neutral
    /// </summary>
    public string State { get; set; } = "Neutral";
    public bool IsBullishCrossover { get; set; }
    public bool IsBearishCrossover { get; set; }
    public int? BarsSinceCrossover { get; set; }
    public decimal? PrevMacdLine { get; set; }
    public decimal? PrevMacdSignal { get; set; }
    public decimal? PrevMacdHistogram { get; set; }
    public bool IsAboveZeroLine { get; set; }
    public bool IsHistogramExpanding { get; set; }
    public bool IsMacdRising { get; set; }

    /// <summary>
    /// Likely to Sustain, Needs Confirmation, Likely Temporary, N/A
    /// </summary>
    public string SustainabilityVerdict { get; set; } = "N/A";
    public bool IsLikelyToSustain { get; set; }
    public bool IsLikelyTemporary { get; set; }
    public int SustainabilityScore { get; set; }
    public string Summary { get; set; } = string.Empty;
    public List<string> SupportingFactors { get; set; } = new();
    public List<string> WarningFactors { get; set; } = new();
}

public class EntryTrapAnalysis
{
    /// <summary>
    /// Safe Entry Zone, Caution, Top-Buying Trap, Falling Knife Trap, Weak/Choppy Trap
    /// </summary>
    public string TrapRisk { get; set; } = "Safe Entry Zone";
    public bool IsTopBuyingTrap { get; set; }
    public bool IsFallingKnifeTrap { get; set; }
    public bool IsChoppyTrap { get; set; }
    public bool IsSafeToBuy { get; set; } = true;
    public decimal ExtensionFromEma20Pct { get; set; }
    public decimal ExtensionFromVwap20Pct { get; set; }
    public string Summary { get; set; } = string.Empty;
    public List<string> TrapWarnings { get; set; } = new();
    public List<string> SafetyConfirmations { get; set; } = new();
}

public class TechnicalIndicators
{
    public decimal? Ema20 { get; set; }
    public decimal? Ema50 { get; set; }
    public decimal? Ema200 { get; set; }
    public decimal? Rsi14 { get; set; }
    public decimal? MacdLine { get; set; }
    public decimal? MacdSignal { get; set; }
    public decimal? MacdHistogram { get; set; }
    public MacdCrossoverInfo MacdCrossover { get; set; } = new();
    public decimal? Atr14 { get; set; }
    public decimal? Adx14 { get; set; }
    public decimal? PlusDi14 { get; set; }
    public decimal? MinusDi14 { get; set; }
    public decimal? Vwap20 { get; set; }
    public decimal? Mfi14 { get; set; }
    public string ObvTrend { get; set; } = "Neutral"; // Accumulation, Bullish Divergence, Neutral, Distribution, Bearish Divergence
    public decimal? ExtensionFromEma20Pct { get; set; }
    public decimal? AtrPercent { get; set; }
    public decimal? VcpContractionRatio { get; set; } // ATR(5) / ATR(20); <= 0.75 = tight volatility squeeze
    public bool IsVcpSqueeze { get; set; }
    public bool IsVolumeDryUpPullback { get; set; }   // Low-volume orderly pullback near 20 EMA in uptrend
    public EntryTrapAnalysis EntryTrap { get; set; } = new();
    public SmartMoneyAnalysis SmartMoney { get; set; } = new();
    public long AvgVolume20 { get; set; }
    public decimal VolumeRatio { get; set; }
    public decimal SupportLevel { get; set; }
    public decimal ResistanceLevel { get; set; }
    public decimal? BollingerUpper { get; set; }
    public decimal? BollingerMiddle { get; set; }
    public decimal? BollingerLower { get; set; }
    public string OverallTrend { get; set; } = "Neutral";
    public bool MinerviniTrendPassed { get; set; }
    public decimal DistanceFrom52WHighPct { get; set; }
    public decimal DistanceFrom52WLowPct { get; set; }
    public bool BreakoutVolumeConfirmed { get; set; }
}

public class ScoreComponent
{
    public string Name { get; set; } = string.Empty;
    public int Score { get; set; }
    public int MaxScore { get; set; }
    public string Detail { get; set; } = string.Empty;
}

public class TradeQualityScore
{
    public int TotalScore { get; set; } // 0 - 100
    public string RatingLabel { get; set; } = "Moderate setup"; // Excellent setup, Strong setup, Moderate setup, Weak setup, Avoid
    public string Disclaimer { get; set; } = "Proposed heuristic weights calibrated via historical backtesting; not guaranteed probabilities.";
    public int TrendStrength { get; set; }       // max 25
    public int MomentumStrength { get; set; }    // max 20
    public int VolumeConfirmation { get; set; }  // max 15
    public int PriceActionAndSupport { get; set; } // max 15
    public int RiskRewardQuality { get; set; }   // max 15
    public int MarketRegimeAlignment { get; set; } // max 10
    public List<ScoreComponent> Breakdown { get; set; } = new();
}

public class EntryZone
{
    public decimal IdealEntry { get; set; }
    public decimal BestEntryPrice { get; set; }
    public decimal DistanceToBestEntryPct { get; set; }
    public string BestEntryReason { get; set; } = string.Empty;
    public decimal AcceptableRangeMin { get; set; }
    public decimal AcceptableRangeMax { get; set; }
    public decimal BreakoutEntry { get; set; }
    public decimal PullbackEntry { get; set; }
    public decimal NoChasePrice { get; set; }
    public bool IsExtendedAboveNoChase { get; set; }
    public string EntryStatus { get; set; } = "In Buy Zone"; // In Buy Zone, Pullback Opportunity, Breakout Trigger, Extended - Do Not Chase, Falling Knife - Await Reclaim
}

public class TimeframeAlignment
{
    public string Timeframe { get; set; } = string.Empty; // 4-Hour, Daily, Weekly, Monthly
    public string Role { get; set; } = string.Empty;      // Entry Structure, Primary Trend, Broader Context, etc.
    public string Trend { get; set; } = "Neutral";        // Bullish, Bearish, Sideways, Neutral
    public decimal? Rsi { get; set; }
    public bool IsAligned { get; set; }
    public string Summary { get; set; } = string.Empty;
}

public class MultiTimeframeConfirmation
{
    public string Strategy { get; set; } = "Swing";
    public string OverallAlignment { get; set; } = "Mixed"; // Aligned Bullish, Partially Aligned, Conflicting
    public int AlignedCount { get; set; }
    public int TotalCount { get; set; }
    public List<TimeframeAlignment> Timeframes { get; set; } = new();
}

public class DataQualityInfo
{
    public string ProviderName { get; set; } = "Yahoo Finance (NSE)";
    public string FreshnessStatus { get; set; } = "EndOfDay"; // Live, Delayed, EndOfDay, SyntheticFallback
    public bool IsLiveQuote { get; set; }
    public bool IsCached { get; set; }
    public DateTime? QuoteTimestampUtc { get; set; }
    public DateTime? LastBarDate { get; set; }
    public int CandleCount { get; set; }
    public bool HasMissingCandles { get; set; }
    public bool CorporateActionsAdjusted { get; set; }
    public int DetectedSplitsCount { get; set; }
    public int DetectedDividendsCount { get; set; }
    public List<string> Warnings { get; set; } = new();
}

public class CorporateEventInfo
{
    public string EventType { get; set; } = string.Empty; // Split, Dividend, Earnings, Corporate Action
    public string Title { get; set; } = string.Empty;
    public DateTime Date { get; set; }
    public bool IsUpcoming { get; set; }
    public string Details { get; set; } = string.Empty;
}

public class TradeSignal
{
    public string Action { get; set; } = "HOLD / NEUTRAL"; // STRONG BUY, BUY, ACCUMULATE, HOLD, SELL
    public string TradingStyle { get; set; } = "Swing Trading"; // Swing Trading vs Positional Trading
    public decimal SuggestedEntry { get; set; }
    public string EntryZoneText { get; set; } = string.Empty;
    public EntryZone EntryZone { get; set; } = new();
    public decimal StopLoss { get; set; }
    public decimal StopLossPercent { get; set; }
    public decimal StructuralStopLoss { get; set; }
    public bool ExceedsMaxRiskLimit { get; set; }
    public string RiskWarning { get; set; } = string.Empty;
    public decimal Target1 { get; set; }
    public decimal Target1Percent { get; set; }
    public decimal Target2 { get; set; }
    public decimal Target2Percent { get; set; }
    public decimal RiskRewardRatio { get; set; }
    public string SetupType { get; set; } = string.Empty;
    public int ConfidenceScore { get; set; }
    public TradeQualityScore QualityScore { get; set; } = new();
    public int WinProbabilityPercent { get; set; }
    public int EmpiricalSetupSampleSize { get; set; }
    public decimal? EmpiricalSetupWinRatePct { get; set; }
    public decimal ExpectedValue { get; set; }
    public string RiskGrade { get; set; } = "B"; // A+, A, B, C (Avoid)
    public string InstitutionalVolumeStatus { get; set; } = "Normal";
    public bool MinerviniTrendPassed { get; set; }
    public List<string> Rationales { get; set; } = new();
    public Dictionary<string, bool> Checklist { get; set; } = new();
    public string MarketRegime { get; set; } = "strong_bullish"; // strong_bullish, weak_bullish, sideways, bearish
    public string RegimeStrategyApplied { get; set; } = "Trend Momentum";
    public string TrailingStopGuideline { get; set; } = string.Empty;
    public string ExecutionAdvice { get; set; } = string.Empty;
    public string PositionSizingGuideline { get; set; } = string.Empty;
    public string TimeHorizon { get; set; } = string.Empty;
    public MultiTimeframeConfirmation? MultiTimeframe { get; set; }
}

public class StockNewsHeadline
{
    public string Title { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public DateTime? PublishedAtUtc { get; set; }
    public string SentimentLabel { get; set; } = "Neutral"; // Positive, Negative, Neutral
    public int HeadlineScore { get; set; }
}

public class StockNewsSentimentInfo
{
    public string Symbol { get; set; } = string.Empty;
    public string Rating { get; set; } = "Neutral"; // Extremely Good News, Good News, Neutral, Bad News, Extremely Bad News
    public int SentimentScore { get; set; } // -100 to +100
    public bool IsTrending { get; set; }
    public int RecentHeadlines7d { get; set; }
    public int TotalHeadlines { get; set; }
    public int PositiveCount { get; set; }
    public int NegativeCount { get; set; }
    public int NeutralCount { get; set; }
    public string Summary { get; set; } = "No recent trending news found.";
    public bool AnalyzedByAi { get; set; }
    public string DataSource { get; set; } = "Google News + Yahoo Finance (14d)";
    public DateTime FetchedAtUtc { get; set; } = DateTime.UtcNow;
    public List<StockNewsHeadline> Headlines { get; set; } = new();
}

public class StockFinancialHealthInfo
{
    public string Symbol { get; set; } = string.Empty;
    public string Rating { get; set; } = "Unavailable"; // Excellent, Good, Bad, Pathetic, Unavailable
    public int FinancialScore { get; set; } // 0 - 100
    public string LatestPeriod { get; set; } = string.Empty;
    public decimal? LatestQuarterlyRevenueCr { get; set; }
    public decimal? LatestQuarterlyNetIncomeCr { get; set; }
    public decimal? RevenueGrowthYoYPct { get; set; }
    public decimal? ProfitGrowthYoYPct { get; set; }
    public decimal? NetProfitMarginPct { get; set; }
    public decimal? OperatingMarginPct { get; set; }
    public decimal? DebtToEquity { get; set; }
    public decimal? TrailingPe { get; set; }
    public decimal? RocePct { get; set; }
    public decimal? RoePct { get; set; }
    public decimal? OperatingCashFlowCr { get; set; }
    public string Summary { get; set; } = "Recent financial statement data unavailable.";
    public List<string> Highlights { get; set; } = new();
    public string DataSource { get; set; } = "Screener.in + Yahoo Finance";
    public DateTime FetchedAtUtc { get; set; } = DateTime.UtcNow;
}

public class GeminiStockVerdictInfo
{
    public string Symbol { get; set; } = string.Empty;
    public string MarketRegime { get; set; } = string.Empty;
    public string OverallRating { get; set; } = "Not Configured"; // Excellent, Good, Cautious, Bad, Not Configured, Unavailable
    public string SwingEntryRating { get; set; } = "Not Configured"; // Excellent, Good, Cautious, Bad
    public string PositionalEntryRating { get; set; } = "Not Configured"; // Excellent, Good, Cautious, Bad
    public string PreferredStyle { get; set; } = "None"; // Swing, Positional, Both, Avoid, None
    public int ConfidenceScore { get; set; } // 0 - 100
    public string Summary { get; set; } = "Configure a Google Gemini API key to get holistic AI entry ratings across technicals, news, and recent financials.";
    public List<string> BullishPoints { get; set; } = new();
    public List<string> RiskFactors { get; set; } = new();
    public bool AnalyzedByGemini { get; set; }
    public string ModelUsed { get; set; } = string.Empty;
    public DateTime AnalyzedAtUtc { get; set; } = DateTime.UtcNow;
}

public class StockIntelligenceReport
{
    public string Symbol { get; set; } = string.Empty;
    public StockNewsSentimentInfo NewsSentiment { get; set; } = new();
    public StockFinancialHealthInfo RecentFinancials { get; set; } = new();
}

public class StockAnalysisResponse
{
    public string Symbol { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string CompanyName { get; set; } = string.Empty;
    public string Sector { get; set; } = "Indian Equity";
    public string Exchange { get; set; } = "NSE";
    public string Currency { get; set; } = "INR";
    public string MarketCategory { get; set; } = "Large Cap";
    public string DetectedMarketRegime { get; set; } = "STRONG_BULLISH";
    public decimal CurrentPrice { get; set; }
    public decimal Change { get; set; }
    public decimal ChangePercent { get; set; }
    public decimal DayHigh { get; set; }
    public decimal DayLow { get; set; }
    public long Volume { get; set; }
    public decimal FiftyTwoWeekHigh { get; set; }
    public decimal FiftyTwoWeekLow { get; set; }
    public List<StockQuote> Quotes { get; set; } = new();
    public TechnicalIndicators Indicators { get; set; } = new();
    public TradeSignal SwingSignal { get; set; } = new();
    public TradeSignal PositionalSignal { get; set; } = new();
    public List<CorporateEventInfo> CorporateEvents { get; set; } = new();
    public DataQualityInfo DataQuality { get; set; } = new();
    public StockAlgoApproval? AlgoConfirmation { get; set; }
    public StockNewsSentimentInfo? NewsSentiment { get; set; }
    public StockFinancialHealthInfo? RecentFinancials { get; set; }
    public GeminiStockVerdictInfo? GeminiVerdict { get; set; }
    public bool IsLiveSource { get; set; } = true;
    public string DataSourceName { get; set; } = "Yahoo Finance (NSE)";
    public DateTime LastUpdated { get; set; } = DateTime.UtcNow;
}

public class WatchlistItem
{
    public string Symbol { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Sector { get; set; } = string.Empty;
    public string Category { get; set; } = "NIFTY 500";
    public decimal Price { get; set; }
    public decimal ChangePercent { get; set; }
    public long Volume { get; set; }
    public decimal VolumeRatio { get; set; }
    public decimal Rsi { get; set; }
    public string SwingAction { get; set; } = string.Empty;
    public string PositionalAction { get; set; } = string.Empty;
    public string SetupType { get; set; } = string.Empty;
    public decimal Target1 { get; set; }
    public decimal StopLoss { get; set; }
    public decimal RiskReward { get; set; }
    public int TradeQualityScore { get; set; }
    public string QualityLabel { get; set; } = string.Empty;
    public int WinProbability { get; set; }
    public string RiskGrade { get; set; } = "B";
    public decimal FavourabilityScore { get; set; }
    public int FavourabilityRank { get; set; }
    public string FavourabilityTag { get; set; } = string.Empty;
    public string FreshnessStatus { get; set; } = "EndOfDay";
    public bool BacktestedAlgoApproved { get; set; }
    public string AlgoApprovalStatus { get; set; } = "PENDING"; // APPROVED, NOT APPROVED, PENDING
    public int AlgoConfirmationProbability { get; set; }
    public decimal AlgoBacktestReturnPct { get; set; }
    public decimal AlgoBacktestWinRatePct { get; set; }
    public bool AlgoEntryTriggeredNow { get; set; }
    public string NewsSentimentRating { get; set; } = string.Empty;
    public bool IsNewsTrending { get; set; }
    public string FinancialsRating { get; set; } = string.Empty;
    public string GeminiOverallRating { get; set; } = string.Empty;
    public string GeminiSwingRating { get; set; } = string.Empty;
    public string GeminiPositionalRating { get; set; } = string.Empty;
    public bool IsAnalyzed { get; set; }
}

public class AlgoGenome
{
    public decimal RsiMin { get; set; } = 44m;
    public decimal RsiMax { get; set; } = 68m;
    public decimal MinVolumeRatio { get; set; } = 1.15m;
    public decimal AtrStopMultiplier { get; set; } = 1.4m;
    public decimal Target1R { get; set; } = 1.7m;
    public decimal Target2R { get; set; } = 2.8m;
    public int MaxHoldingBars { get; set; } = 15;
    public bool RequireEma20AboveEma50 { get; set; } = true;
    public bool RequireAboveEma200 { get; set; } = true;
    public bool RequireMacdPositive { get; set; } = true;
    public bool TrailToBreakevenOnT1 { get; set; } = true;

    public string Describe()
    {
        return $"RSI [{RsiMin:N0}-{RsiMax:N0}] · Vol >= {MinVolumeRatio:N2}x · SL {AtrStopMultiplier:N2}xATR · T1 {Target1R:N1}R / T2 {Target2R:N1}R · Hold <= {MaxHoldingBars}d" +
               (RequireEma20AboveEma50 ? " · EMA20>50" : "") +
               (RequireAboveEma200 ? " · >EMA200" : "") +
               (RequireMacdPositive ? " · MACD+" : "");
    }
}

public class AlgoIterationSnapshot
{
    public int Iteration { get; set; }
    public int CandidatesTested { get; set; }
    public decimal BestFitness { get; set; }
    public int PositiveStocksCount { get; set; }
    public int EvaluatedStocksCount { get; set; }
    public decimal PositiveStocksPercent { get; set; }
    public decimal UniverseAvgReturnPercent { get; set; }
    public decimal UniverseMedianReturnPercent { get; set; }
    public decimal UniverseWinRatePercent { get; set; }
    public decimal UniverseProfitFactor { get; set; }
    public string BestParametersSummary { get; set; } = string.Empty;
}

public class StockAlgoApproval
{
    public string Symbol { get; set; } = string.Empty;
    public bool BacktestedAlgoApproved { get; set; }
    public string ApprovalStatus { get; set; } = "NOT APPROVED";
    public int ConfirmationProbability { get; set; }
    public decimal FullSampleReturnPct { get; set; }
    public decimal OutOfSampleReturnPct { get; set; }
    public decimal WinRatePct { get; set; }
    public decimal ProfitFactor { get; set; }
    public int TotalTrades { get; set; }
    public int OutOfSampleTrades { get; set; }
    public bool EntryTriggeredNow { get; set; }
    public string Rationale { get; set; } = string.Empty;
}

public class UniverseOptimizationResult
{
    public DateTime GeneratedAtUtc { get; set; } = DateTime.UtcNow;
    public int StocksEvaluated { get; set; }
    public int TotalUniverseStocks { get; set; }
    public int ApprovedStocksCount { get; set; }
    public int PositiveReturnStocksCount { get; set; }
    public decimal PositiveReturnStocksPercent { get; set; }
    public decimal OutOfSamplePositivePercent { get; set; }
    public decimal UniverseAvgReturnPercent { get; set; }
    public decimal UniverseMedianReturnPercent { get; set; }
    public decimal UniverseWinRatePercent { get; set; }
    public decimal UniverseProfitFactor { get; set; }
    public long ExecutionMilliseconds { get; set; }
    public AlgoGenome BestGenome { get; set; } = new();
    public List<AlgoIterationSnapshot> Iterations { get; set; } = new();
    public Dictionary<string, StockAlgoApproval> StockApprovals { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public class WatchlistScanStatus
{
    public int TotalSymbols { get; set; }
    public int ProcessedSymbols { get; set; }
    public int AnalyzedSymbols { get; set; }
    public int FailedSymbols { get; set; }
    public bool IsScanning { get; set; }
    public bool IsComplete { get; set; }
    public string Regime { get; set; } = "strong_bullish";
}

public class StockMetadata
{
    public string Symbol { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Sector { get; set; } = string.Empty;
    public string Category { get; set; } = "NIFTY 50";
}

public class SectorStrengthItem
{
    public string Sector { get; set; } = string.Empty;
    public int StockCount { get; set; }
    public int AnalyzedCount { get; set; }
    public decimal AvgChangePercent { get; set; }
    public decimal AvgQualityScore { get; set; }
    public decimal BullishBreadthPct { get; set; }
    public decimal StrengthScore { get; set; }
    public string StrengthRating { get; set; } = "Neutral"; // Leading, Improving, Neutral, Lagging
}

public class MarketRegimeInfo
{
    public string DetectedRegime { get; set; } = "strong_bullish"; // strong_bullish, weak_bullish, sideways, bearish
    public string DisplayName { get; set; } = "🚀 Strong Bullish";
    public string IndexSymbol { get; set; } = "^NSEI";
    public string IndexName { get; set; } = "NIFTY 50";
    public decimal CurrentPrice { get; set; }
    public decimal ChangePercent { get; set; }
    public decimal Ema50 { get; set; }
    public decimal Ema200 { get; set; }
    public decimal DistanceFrom52WHighPct { get; set; }
    public decimal? IndiaVix { get; set; }
    public decimal? IndiaVixChangePercent { get; set; }
    public string VolatilityEnvironment { get; set; } = "Normal";
    public decimal? Nifty500BreadthPct { get; set; }
    public int AdvanceCount { get; set; }
    public int DeclineCount { get; set; }
    public decimal? AdvanceDeclineRatio { get; set; }
    public bool BreadthFromLiveScan { get; set; }
    public int RegimeScore { get; set; }
    public List<SectorStrengthItem> TopSectors { get; set; } = new();
    public string Summary { get; set; } = string.Empty;
    public string RecommendedStrategy { get; set; } = string.Empty;
    public decimal RegimeExposureMultiplier { get; set; } = 1.0m; // Continuous w_reg in [0.0, 1.0]
    public string RecommendedHorizonMode { get; set; } = "Positional (3–8W)";
    public string FeedSourceLabel { get; set; } = "Yahoo Delayed/Live";
    public string DataFreshness { get; set; } = "EndOfDay";
}

public class PositionSizingRequest
{
    public decimal Capital { get; set; } = 500000m;
    public decimal RiskPerTradePercent { get; set; } = 1.0m;
    public decimal MaxPortfolioExposurePercent { get; set; } = 80m;
    public decimal MaxSectorExposurePercent { get; set; } = 25m;
    public int MaxConcurrentPositions { get; set; } = 10;
    public decimal EntryPrice { get; set; }
    public decimal StopLossPrice { get; set; }
    public decimal CurrentPortfolioExposureValue { get; set; }
    public decimal CurrentSectorExposureValue { get; set; }
    public int CurrentOpenPositions { get; set; }
}

public class PositionSizingResult
{
    public decimal MaxPermittedLoss { get; set; }
    public decimal RiskPerShare { get; set; }
    public decimal RiskPercent { get; set; }
    public int RiskBasedQuantity { get; set; }
    public int RecommendedQuantity { get; set; }
    public decimal PositionValue { get; set; }
    public decimal PortfolioAllocationPercent { get; set; }
    public decimal ActualRiskAmount { get; set; }
    public decimal ActualRiskPercent { get; set; }
    public bool IsCappedByConstraint { get; set; }
    public string ConstraintApplied { get; set; } = "None";
    public bool CanOpenPosition { get; set; } = true;
    public string Guidance { get; set; } = string.Empty;
}

public class BacktestRequest
{
    public string Symbol { get; set; } = "RELIANCE.NS";
    public string Strategy { get; set; } = "swing"; // swing or positional
    public string Range { get; set; } = "2y"; // 1y, 2y, 5y
    public decimal InitialCapital { get; set; } = 500000m;
    public decimal RiskPerTradePercent { get; set; } = 1.0m;
    public decimal BrokerageAndTaxesPercent { get; set; } = 0.15m; // per side or round-trip configurable; treated as round-trip cost %
    public decimal SlippagePercent { get; set; } = 0.10m; // per execution side
    public int MinQualityScore { get; set; } = 60;
    public bool UseDynamicRegime { get; set; } = true;
}

public class BacktestTrade
{
    public int TradeNumber { get; set; }
    public string EntryDate { get; set; } = string.Empty;
    public string ExitDate { get; set; } = string.Empty;
    public int HoldingDays { get; set; }
    public decimal EntryPrice { get; set; }
    public decimal ExitPrice { get; set; }
    public decimal StopLoss { get; set; }
    public decimal Target1 { get; set; }
    public decimal Target2 { get; set; }
    public int Quantity { get; set; }
    public string ExitReason { get; set; } = string.Empty; // Stop Loss, Target 2, Time Stop, Trend Exit
    public string MarketRegime { get; set; } = string.Empty;
    public int EntryQualityScore { get; set; }
    public decimal GrossPnl { get; set; }
    public decimal CostsAndSlippage { get; set; }
    public decimal NetPnl { get; set; }
    public decimal ReturnPercent { get; set; }
    public decimal RMultiple { get; set; }
}

public class BacktestRegimePerformance
{
    public string Regime { get; set; } = string.Empty;
    public int TradeCount { get; set; }
    public int WinCount { get; set; }
    public decimal WinRatePercent { get; set; }
    public decimal NetPnl { get; set; }
    public decimal AvgReturnPercent { get; set; }
    public decimal ExpectancyR { get; set; }
}

public class BacktestEquityPoint
{
    public string Date { get; set; } = string.Empty;
    public decimal Equity { get; set; }
    public decimal DrawdownPercent { get; set; }
}

public class BacktestRiskRewardBucket
{
    public string Label { get; set; } = string.Empty;
    public int Count { get; set; }
}

public class BacktestResult
{
    public string Symbol { get; set; } = string.Empty;
    public string Strategy { get; set; } = "swing";
    public string Range { get; set; } = "2y";
    public string StartDate { get; set; } = string.Empty;
    public string EndDate { get; set; } = string.Empty;
    public int BarsEvaluated { get; set; }
    public decimal InitialCapital { get; set; }
    public decimal FinalCapital { get; set; }
    public decimal TotalNetPnl { get; set; }
    public decimal TotalReturnPercent { get; set; }
    public decimal TotalCostsAndSlippage { get; set; }
    public int TotalTrades { get; set; }
    public int WinningTrades { get; set; }
    public int LosingTrades { get; set; }
    public decimal WinRatePercent { get; set; }
    public decimal AvgWinPercent { get; set; }
    public decimal AvgLossPercent { get; set; }
    public decimal AvgPnlPerTrade { get; set; }
    public decimal MaxDrawdownPercent { get; set; }
    public decimal MaxDrawdownAmount { get; set; }
    public decimal ProfitFactor { get; set; }
    public decimal ExpectancyR { get; set; }
    public decimal ExpectancyPercent { get; set; }
    public decimal AvgHoldingDays { get; set; }
    public string ExecutionAssumption { get; set; } = "No look-ahead bias (signal on close[i], fill at open[i+1] + slippage). Conservative stop-first rule when a single bar hits both Stop Loss and Target.";
    public List<string> MethodologyNotes { get; set; } = new();
    public List<BacktestRegimePerformance> PerformanceByRegime { get; set; } = new();
    public List<BacktestRiskRewardBucket> RiskRewardDistribution { get; set; } = new();
    public List<BacktestEquityPoint> EquityCurve { get; set; } = new();
    public List<BacktestTrade> Trades { get; set; } = new();
}

public class UnifiedBuyRecommendation
{
    public int Rank { get; set; }
    public string Symbol { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string CompanyName { get; set; } = string.Empty;
    public string Sector { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public decimal CurrentPrice { get; set; }
    public decimal ChangePercent { get; set; }
    public string RecommendedMode { get; set; } = "Swing"; // Swing or Positional
    public string ActionVerdict { get; set; } = string.Empty; // 🔥 TOP BUY TODAY, ✅ STRONG CANDIDATE, 👀 WAIT PULLBACK, ⛔ AVOID
    public decimal UnifiedScore { get; set; } // 0 - 100
    public int TechnicalQualityScore { get; set; }
    public string SwingAction { get; set; } = string.Empty;
    public string PositionalAction { get; set; } = string.Empty;
    public string SetupType { get; set; } = string.Empty;
    public decimal IdealEntry { get; set; }
    public decimal SuggestedBestEntry { get; set; }
    public decimal DistanceToBestEntryPct { get; set; }
    public string BestEntryReason { get; set; } = string.Empty;
    public decimal EntryRangeMin { get; set; }
    public decimal EntryRangeMax { get; set; }
    public decimal NoChasePrice { get; set; }
    public bool IsExtendedAboveNoChase { get; set; }
    public string MacdCrossoverState { get; set; } = "Neutral";
    public string MacdSustainabilityVerdict { get; set; } = "N/A";
    public int MacdSustainabilityScore { get; set; }
    public string TrapRisk { get; set; } = "Safe Entry Zone";
    public bool IsTrapFlagged { get; set; }
    public decimal? Adx14 { get; set; }
    public decimal? Mfi14 { get; set; }
    public string ObvTrend { get; set; } = "Neutral";
    public string SmartMoneyPhase { get; set; } = "Neutral";
    public int SmartMoneyScore { get; set; }
    public int SmartMoneyAgeDays { get; set; }
    public decimal SmartMoneyRemainingDays { get; set; }
    public int SmartMoneyContinuationProbPct { get; set; }
    public int SmartMoneySustainedTrendProbPct { get; set; }
    public string SmartMoneyDistributionRisk { get; set; } = "Low";
    public bool IsEarlySmartMoneyEntry { get; set; }
    public decimal StopLoss { get; set; }
    public decimal StopLossPercent { get; set; }
    public bool ExceedsMaxRiskLimit { get; set; }
    public decimal Target1 { get; set; }
    public decimal Target2 { get; set; }
    public decimal RiskRewardRatio { get; set; }
    public int MtfAlignedCount { get; set; }
    public int MtfTotalCount { get; set; }
    public string SectorRating { get; set; } = "Neutral";
    public decimal SectorStrengthScore { get; set; }
    public string EvolutionStatus { get; set; } = "NOT RUN";
    public bool BacktestedAlgoApproved { get; set; }
    public bool EvolutionEntryTriggeredNow { get; set; }
    public int UnseenProbabilityPct { get; set; }
    public int UnseenSampleSize { get; set; }
    public decimal HoldoutReturnPct { get; set; }
    public int RecommendedShares { get; set; }
    public decimal PositionValueInr { get; set; }
    public decimal RiskAmountInr { get; set; }
    public string FreshnessStatus { get; set; } = "EndOfDay";
    public string NewsSentimentRating { get; set; } = "Not Scanned";
    public int NewsSentimentScore { get; set; }
    public bool IsNewsTrending { get; set; }
    public string NewsHeadlineSnippet { get; set; } = string.Empty;
    public string FinancialsRating { get; set; } = "Not Scanned";
    public int FinancialsScore { get; set; }
    public string FinancialsSummary { get; set; } = string.Empty;
    public string GeminiOverallRating { get; set; } = string.Empty;
    public string GeminiSwingRating { get; set; } = string.Empty;
    public string GeminiPositionalRating { get; set; } = string.Empty;
    public string GeminiSummary { get; set; } = string.Empty;
    public string WhyRankedHere { get; set; } = string.Empty;
}

public class UnifiedBuyRankingsResponse
{
    public DateTime GeneratedAtUtc { get; set; } = DateTime.UtcNow;
    public string MarketRegime { get; set; } = "weak_bullish";
    public string RegimeDisplayName { get; set; } = string.Empty;
    public string RegimeGuidance { get; set; } = string.Empty;
    public bool EvolutionDataAvailable { get; set; }
    public string EvolutionSummary { get; set; } = string.Empty;
    public int TotalScannedStocks { get; set; }
    public int TopBuyTodayCount { get; set; }
    public int StrongCandidateCount { get; set; }
    public int WaitPullbackCount { get; set; }
    public bool IsScanning { get; set; }
    public string Disclaimer { get; set; } =
        "Quantitative decision-support ranking combining live technical quality, entry zones, sector strength, and unseen walk-forward/holdout validation. Not guaranteed financial advice.";
    public List<UnifiedBuyRecommendation> Recommendations { get; set; } = new();
}
