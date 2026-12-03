namespace IndianStockAnalyzer.Models;

public enum StrategyMode
{
    Swing,
    Positional,
    Combined
}

public enum SwingStrategyFamily
{
    MomentumBreakout,
    EmaPullback,
    TrendContinuation,
    RelativeStrengthBreakout,
    VolumeExpansion,
    VolatilityContractionBreakout,
    SupportBounce,
    RangeBreakout,
    CrossSectionalMomentumBreakout,
    LowVolMomentumPullback,
    MeanReversionOversoldBounce
}

public enum PositionalStrategyFamily
{
    Stage2TrendFollowing,
    Ema50200StructuralTrend,
    MultiWeekBreakout,
    SectorRelativeStrength,
    LongTermMomentum,
    ConsolidationBreakout,
    TrendPullback,
    RiskAdjustedMomentumFactor,
    DualMomentumSectorLeader
}

public enum StopLossMethodology
{
    AtrMultiple,
    SwingLowSupport,
    AtrAndSupportHybrid,
    EmaAnchor
}

public enum TargetMethodology
{
    RiskRewardMultiple,
    ResistanceAndAtrHybrid,
    TrailingTrendRunner
}

public enum MacroRegime5
{
    StrongBullish,
    WeakBullish,
    Sideways,
    WeakBearish,
    StrongBearish
}

public enum StrategyApprovalStatus
{
    Researching,
    Training,
    WalkForwardValidation,
    HoldoutValidation,
    ApprovedForPaperTrading,
    Rejected,
    InsufficientEvidence
}

public class IndianEquityChargesConfig
{
    public decimal BrokeragePercentPerSide { get; set; } = 0.03m;       // Discount/hybrid brokerage %
    public decimal BrokerageMaxFlatPerOrderInr { get; set; } = 20m;    // ₹20 cap per order
    public decimal SttPercentPerSide { get; set; } = 0.10m;            // 0.1% STT on delivery buy & sell
    public decimal ExchangeTxnChargePercent { get; set; } = 0.00297m;  // NSE equity CM txn charge
    public decimal SebiTurnoverFeePercent { get; set; } = 0.0001m;     // ₹10 per crore
    public decimal StampDutyBuyPercent { get; set; } = 0.015m;         // 0.015% buy-side delivery stamp duty
    public decimal GstOnChargesPercent { get; set; } = 18.0m;          // 18% GST on brokerage + exchange + SEBI
    public decimal SlippagePercentPerSide { get; set; } = 0.10m;        // Execution slippage per side
    public decimal PartialExitFractionAtT1 { get; set; } = 0.50m;      // Book 50% at T1, trail balance
}

public class EvolutionConfig
{
    public StrategyMode Mode { get; set; } = StrategyMode.Combined;
    public string TargetMarketRegime { get; set; } = "all"; // all, strong_bullish, weak_bullish, sideways, bearish
    public int PopulationSize { get; set; } = 64;
    public int Generations { get; set; } = 30;
    public decimal EliteFraction { get; set; } = 0.10m;                // Top 10%
    public decimal InitialMutationRate { get; set; } = 0.30m;
    public decimal InitialCrossoverRate { get; set; } = 0.65m;
    public decimal RandomExplorationFraction { get; set; } = 0.12m;    // 10-15% fresh random exploration
    public int[] RandomSeeds { get; set; } = new[] { 20261128, 133742, 424242, 777333 };
    public string HistoricalRange { get; set; } = "5y";
    public int WalkForwardFolds { get; set; } = 4;
    public int EmbargoBars { get; set; } = 5;
    public decimal HoldoutFraction { get; set; } = 0.20m;              // Final untouched 20% (~1y) holdout
    public decimal InitialCapital { get; set; } = 1_000_000m;
    public decimal RiskPerTradePercent { get; set; } = 1.0m;
    public int MaxSimultaneousPositions { get; set; } = 12;
    public decimal MaxSectorExposureFraction { get; set; } = 0.25m;        // Max 25% of portfolio in one sector
    public bool EnableRegimeExposureScaling { get; set; } = true;          // Scale equity allocation by 5-regime risk
    public decimal MaxLiquidityParticipationFraction { get; set; } = 0.05m; // Max 5% of daily bar volume
    public IndianEquityChargesConfig Charges { get; set; } = new();
    public bool EnableHierarchicalSectorEvolution { get; set; } = true;
    public bool EnableStockSpecialization { get; set; } = true;
}

public class StrategyGenome
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public string Origin { get; set; } = "Seed"; // Seed, Mutation, Crossover, Exploration, SectorAdapted, StockAdapted
    public StrategyMode Mode { get; set; } = StrategyMode.Swing;
    public SwingStrategyFamily SwingFamily { get; set; } = SwingStrategyFamily.MomentumBreakout;
    public PositionalStrategyFamily PositionalFamily { get; set; } = PositionalStrategyFamily.Stage2TrendFollowing;
    public bool AllowInStrongBullish { get; set; } = true;
    public bool AllowInWeakBullish { get; set; } = true;
    public bool AllowInSideways { get; set; } = false;
    public bool AllowInWeakBearish { get; set; } = false;
    public bool AllowInStrongBearish { get; set; } = false;

    public decimal RsiMin { get; set; } = 45m;
    public decimal RsiMax { get; set; } = 68m;
    public decimal MinVolumeRatio { get; set; } = 1.25m;
    public decimal MinRelativeStrengthPct { get; set; } = 0m;
    public decimal MinCrossSectionalMomentumPct { get; set; } = 50m; // Top 50% Nifty 500 risk-adj momentum
    public decimal MaxAnnualizedVolatilityPct { get; set; } = 55m;   // Low-vol factor guardrail
    public decimal MinAvgDailyTurnoverCrores { get; set; } = 2.0m;   // Institutional liquidity >= ₹2 Cr/day
    public decimal VolatilitySqueezeMaxWidthPct { get; set; } = 12m;

    public StopLossMethodology StopMethod { get; set; } = StopLossMethodology.AtrAndSupportHybrid;
    public TargetMethodology TargetMethod { get; set; } = TargetMethodology.ResistanceAndAtrHybrid;
    public decimal AtrStopMultiplier { get; set; } = 1.5m;
    public decimal Target1R { get; set; } = 1.7m;
    public decimal Target2R { get; set; } = 3.0m;
    public int MaxHoldingBars { get; set; } = 15;

    public bool RequireEma20AboveEma50 { get; set; } = true;
    public bool RequireEma50AboveEma200 { get; set; } = false;
    public bool RequireAboveEma200 { get; set; } = true;
    public bool RequireMacdPositive { get; set; } = true;
    public bool TrailToBreakevenOnT1 { get; set; } = true;
    public bool UsePartialExitAtT1 { get; set; } = true;

    public int ComplexityScore { get; set; }
    public string Summary { get; set; } = string.Empty;
}

public class StockDataReadinessItem
{
    public string Symbol { get; set; } = string.Empty;
    public string CompanyName { get; set; } = string.Empty;
    public string Sector { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public DateTime? FirstBarDate { get; set; }
    public DateTime? LastBarDate { get; set; }
    public int ValidTradingBars { get; set; }
    public int DuplicateCandlesRemoved { get; set; }
    public int InvalidCandlesRemoved { get; set; }
    public decimal MissingDataPercent { get; set; }
    public string CorporateActionStatus { get; set; } = "Unknown";
    public string DataQualityStatus { get; set; } = "Unavailable"; // Valid, PartialHistory, Degraded, Unavailable
    public bool EligibleForSwing { get; set; }
    public bool EligibleForPositional { get; set; }
    public string IneligibilityReason { get; set; } = string.Empty;
}

public class UniverseDataReadinessReport
{
    public DateTime GeneratedAtUtc { get; set; } = DateTime.UtcNow;
    public int TotalConstituents { get; set; }
    public int AvailableStocks { get; set; }
    public int UnavailableStocks { get; set; }
    public int SwingEligibleCount { get; set; }
    public int PositionalEligibleCount { get; set; }
    public int CorporateActionsAdjustedCount { get; set; }
    public string SurvivorshipBiasLimitation { get; set; } =
        "Current-constituent historical test: point-in-time historical Nifty 500 membership changes (delistings/additions) are not available in the free public feed; results reflect today's listed Nifty 500 constituents.";
    public List<StockDataReadinessItem> Stocks { get; set; } = new();
}

public class StrategyPerformanceMetrics
{
    public int StocksEvaluated { get; set; }
    public int StocksWithTrades { get; set; }
    public int PositiveStocksCount { get; set; }
    public decimal PositiveStocksBreadthPercent { get; set; }
    public int TotalTrades { get; set; }
    public int WinningTrades { get; set; }
    public int LosingTrades { get; set; }
    public decimal WinRatePercent { get; set; }
    public decimal EqualWeightedMeanReturnPercent { get; set; }
    public decimal EqualWeightedMedianReturnPercent { get; set; }
    public decimal AvgTradeExpectancyPercent { get; set; }
    public decimal AvgTradeExpectancyR { get; set; }
    public decimal ProfitFactor { get; set; }
    public decimal PortfolioCagrPercent { get; set; }
    public decimal PortfolioTotalReturnPercent { get; set; }
    public decimal PortfolioSharpeRatio { get; set; }
    public decimal PortfolioSortinoRatio { get; set; }
    public decimal PortfolioMaxDrawdownPercent { get; set; }
    public decimal AvgHoldingBars { get; set; }
    public decimal TotalChargesAndSlippageInr { get; set; }
    public decimal TurnoverRatio { get; set; }
    public decimal RegimeConsistencyScore { get; set; }
    public Dictionary<string, decimal> ReturnByRegime { get; set; } = new();
    public decimal CompositeFitness { get; set; }
    public List<string> PenaltyReasons { get; set; } = new();
}

public class EvaluatedCandidate
{
    public StrategyGenome Genome { get; set; } = new();
    public StrategyPerformanceMetrics InSampleMetrics { get; set; } = new();
    public StrategyPerformanceMetrics WalkForwardMetrics { get; set; } = new();
    public decimal CombinedFitness { get; set; }
}

public class WalkForwardFoldResult
{
    public int FoldIndex { get; set; }
    public string TrainWindow { get; set; } = string.Empty;
    public string ValidationWindow { get; set; } = string.Empty;
    public int EmbargoBars { get; set; }
    public StrategyPerformanceMetrics TrainMetrics { get; set; } = new();
    public StrategyPerformanceMetrics ValidationMetrics { get; set; } = new();
    public decimal DegradationPercent { get; set; }
}

public class WalkForwardValidationReport
{
    public List<WalkForwardFoldResult> Folds { get; set; } = new();
    public StrategyPerformanceMetrics AggregateWalkForward { get; set; } = new();
    public StrategyPerformanceMetrics FinalHoldoutMetrics { get; set; } = new();
    public string HoldoutWindow { get; set; } = string.Empty;
    public decimal InSampleToWalkForwardDegradationPct { get; set; }
    public decimal InSampleToHoldoutDegradationPct { get; set; }
    public decimal ProbabilityOfLossPercent { get; set; }
    public decimal ProbabilityOfBacktestOverfittingPercent { get; set; }
    public string OverfittingDiagnostic { get; set; } = "Pending";
    public bool PassedValidation { get; set; }
}

public class GenerationHistoryRecord
{
    public int SeedIndex { get; set; }
    public int RandomSeed { get; set; }
    public int Generation { get; set; }
    public int PopulationSize { get; set; }
    public int StocksEvaluated { get; set; }
    public decimal BestFitness { get; set; }
    public decimal MedianFitness { get; set; }
    public decimal WorstFitness { get; set; }
    public decimal HistoricalBestFitness { get; set; }
    public decimal PopulationDiversity { get; set; }
    public int MutationCount { get; set; }
    public int CrossoverCount { get; set; }
    public int ExplorationCount { get; set; }
    public bool StagnationDetected { get; set; }
    public decimal AdaptiveMutationRate { get; set; }
    public string ImprovementReason { get; set; } = string.Empty;
    public StrategyGenome BestGenome { get; set; } = new();
    public StrategyPerformanceMetrics BestMetrics { get; set; } = new();
    public List<EvaluatedCandidate> TopElites { get; set; } = new();
}

public class SectorEvolutionReport
{
    public string SectorGroup { get; set; } = string.Empty;
    public int StockCount { get; set; }
    public StrategyGenome AdaptedGenome { get; set; } = new();
    public StrategyPerformanceMetrics WalkForwardMetrics { get; set; } = new();
    public decimal ImprovementOverGlobalFitness { get; set; }
}

public class StrategyFamilyRankingItem
{
    public string StrategyFamily { get; set; } = string.Empty;
    public string Category { get; set; } = "Swing";
    public int CandidatesEvaluated { get; set; }
    public decimal BestFitness { get; set; }
    public decimal AvgWalkForwardReturnPct { get; set; }
    public decimal AvgSharpe { get; set; }
    public decimal AvgWinRatePct { get; set; }
}

public class StockResearchReport
{
    public string Symbol { get; set; } = string.Empty;
    public string CompanyName { get; set; } = string.Empty;
    public string Sector { get; set; } = string.Empty;
    public string SectorGroup { get; set; } = string.Empty;
    public string ApprovalStatus { get; set; } = "INSUFFICIENT EVIDENCE";
    public bool BacktestedAlgoApproved { get; set; }
    public int CalibratedProbabilityPct { get; set; }
    public int ProbabilitySampleSize { get; set; }
    public string ProbabilityReliability { get; set; } = "Low";
    public string BestSwingStrategy { get; set; } = string.Empty;
    public string BestPositionalStrategy { get; set; } = string.Empty;
    public StrategyGenome SelectedGenome { get; set; } = new();
    public string EntryConditionsSummary { get; set; } = string.Empty;
    public string StopLossMethodologySummary { get; set; } = string.Empty;
    public string TargetMethodologySummary { get; set; } = string.Empty;
    public int TotalTrades { get; set; }
    public int WinningTrades { get; set; }
    public int LosingTrades { get; set; }
    public decimal WinRatePct { get; set; }
    public decimal NetReturnPct { get; set; }
    public decimal CagrPct { get; set; }
    public decimal ProfitFactor { get; set; }
    public decimal MaxDrawdownPct { get; set; }
    public decimal SharpeRatio { get; set; }
    public decimal AvgTradeDurationBars { get; set; }
    public decimal OutOfSampleReturnPct { get; set; }
    public decimal HoldoutReturnPct { get; set; }
    public Dictionary<string, decimal> RegimeReturns { get; set; } = new();
    public decimal StrategyStabilityScore { get; set; }
    public string DataQualityStatus { get; set; } = string.Empty;
    public bool EntryTriggeredNow { get; set; }
    public bool UsedStockSpecialization { get; set; }
    public decimal BuyPreferenceScore { get; set; }
    public int BuyPreferenceRank { get; set; }
    public string Rationale { get; set; } = string.Empty;
}

public class OptimizerComparisonReport
{
    public int OriginalCandidateStrategiesCount { get; set; }
    public int NewCandidateStrategiesCount { get; set; }
    public string OriginalValidationMethod { get; set; } = "Single 70/30 In-Sample / Out-of-Sample Split";
    public string NewValidationMethod { get; set; } = "Multi-Fold Chronological Walk-Forward + Embargo + Untouched Holdout + PBO";
    public decimal OriginalPortfolioCagrPct { get; set; }
    public decimal NewPortfolioCagrPct { get; set; }
    public decimal OriginalMaxDrawdownPct { get; set; }
    public decimal NewMaxDrawdownPct { get; set; }
    public decimal OriginalSharpe { get; set; }
    public decimal NewSharpe { get; set; }
    public decimal OriginalSortino { get; set; }
    public decimal NewSortino { get; set; }
    public decimal OriginalOutOfSampleReturnPct { get; set; }
    public decimal NewOutOfSampleReturnPct { get; set; }
    public decimal OriginalStabilityScore { get; set; }
    public decimal NewStabilityScore { get; set; }
    public string HonestVerdict { get; set; } = string.Empty;
}

public class ApprovedAlgorithmRecord
{
    public string RecordId { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string ExperimentId { get; set; } = string.Empty;
    public DateTime ApprovedAtUtc { get; set; } = DateTime.UtcNow;
    public string SoftwareVersion { get; set; } = "2.0.0";
    public StrategyMode Mode { get; set; }
    public StrategyApprovalStatus Status { get; set; }
    public StrategyGenome Genome { get; set; } = new();
    public WalkForwardValidationReport Validation { get; set; } = new();
    public decimal HoldoutCagrPct { get; set; }
    public decimal HoldoutSharpe { get; set; }
    public decimal HoldoutMaxDrawdownPct { get; set; }
    public string Notes { get; set; } = string.Empty;
}

public class EvolutionExperimentRecord
{
    public string ExperimentId { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string SoftwareVersion { get; set; } = "2.0.0";
    public DateTime StartedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedAtUtc { get; set; }
    public string LifecycleState { get; set; } = "RESEARCHING"; // RESEARCHING, TRAINING, WALK-FORWARD VALIDATION, HOLDOUT VALIDATION, APPROVED FOR PAPER TRADING, REJECTED, INSUFFICIENT EVIDENCE, PAUSED, CANCELLED
    public bool IsRunning { get; set; }
    public bool IsPaused { get; set; }
    public bool IsCancelled { get; set; }
    public int CurrentSeedIndex { get; set; }
    public int CurrentGeneration { get; set; }
    public int TotalGenerations { get; set; }
    public bool IsEliteRefresh { get; set; } // True for fast daily re-evaluation of saved elites
    public string? SourceEliteExperimentId { get; set; } // Prior experiment whose saved elites were refreshed or warm-started
    public DateTime? ElitesEvolvedAtUtc { get; set; } // Timestamp of the last full multi-generation evolution
    public string StatusMessage { get; set; } = "Initializing";
    public EvolutionConfig Config { get; set; } = new();
    public UniverseDataReadinessReport? DataReadiness { get; set; }
    public StrategyGenome? BestGlobalSwingGenome { get; set; }
    public StrategyGenome? BestGlobalPositionalGenome { get; set; }
    public StrategyGenome? BestOverallGenome { get; set; }
    public StrategyPerformanceMetrics? BestInSampleMetrics { get; set; }
    public WalkForwardValidationReport? WalkForwardReport { get; set; }
    public StrategyApprovalStatus FinalApprovalStatus { get; set; } = StrategyApprovalStatus.Researching;
    public string ApprovalReason { get; set; } = string.Empty;
    public List<GenerationHistoryRecord> GenerationHistory { get; set; } = new();
    public List<StrategyFamilyRankingItem> StrategyFamilyRankings { get; set; } = new();
    public List<SectorEvolutionReport> SectorReports { get; set; } = new();
    public List<StockResearchReport> StockReports { get; set; } = new();
    public OptimizerComparisonReport? ComparisonVsOriginal { get; set; }
}
