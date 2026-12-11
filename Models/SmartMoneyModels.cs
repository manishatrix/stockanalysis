namespace IndianStockAnalyzer.Models;

/// <summary>
/// Single session entry inside a developing Smart Money accumulation timeline (Day 0 -> Day t).
/// </summary>
public class SmartMoneyTimelineEntry
{
    public int DayIndex { get; set; }           // 0 = Estimated Accumulation Start (Day 0)
    public string Date { get; set; } = string.Empty;
    public decimal Close { get; set; }
    public decimal DailyChangePct { get; set; }
    public decimal RelativeVolume { get; set; }
    public decimal CloseLocationValue { get; set; }
    public string EvidenceLabel { get; set; } = string.Empty; // Volume surge, Absorption, Confirmation, Continued buying, Monitor
}

/// <summary>
/// Full Smart Money Early Detection, Survival Continuation & Distribution Intelligence
/// for a single stock (computed strictly causally from end-of-day OHLCV + Nifty benchmark).
/// </summary>
public class SmartMoneyAnalysis
{
    // Headline Dashboard KPIs (Section 8)
    public int AccumulationScore { get; set; }          // 0 - 100
    public int DistributionScore { get; set; }          // 0 - 100
    /// <summary>
    /// 5 Market States (Section 4) + Neutral:
    /// Initial Buying, Active Accumulation, Breakout After Accumulation,
    /// Accumulation Weakening, Distribution, Neutral
    /// </summary>
    public string CurrentPhase { get; set; } = "Neutral";
    public string PotentialNextPhase { get; set; } = "Awaiting Accumulation";
    public string DistributionRisk { get; set; } = "Low"; // Low, Moderate, High
    public bool IsEarlyEntryOpportunity { get; set; }

    // Accumulation Age vs Expected Remaining Life (Sections 4, 5 & 10)
    public DateTime? AccumulationStartDate { get; set; } // Day 0
    public int AccumulationAgeDays { get; set; }         // Elapsed days t since Day 0
    public decimal PriceChangeSinceDay0Pct { get; set; }
    public decimal ExpectedRemainingDays { get; set; }   // E[T - t | T > t, X_t]

    // Survival Analysis Continuation Probabilities: P(T > t + k | T > t, X_t)
    public int ContinuationProb1dPct { get; set; }
    public int ContinuationProb3dPct { get; set; }
    public int ContinuationProb5dPct { get; set; }
    public int ContinuationProb10dPct { get; set; }

    // Calibrated Probability of Sustained Upward Trend
    public int SustainedTrendProbPct { get; set; }
    public int HistoricalEpisodesAnalyzed { get; set; }
    public decimal HistoricalPositiveFollowThroughPct { get; set; }

    // Microstructure Footprints (Sections 3A & 3B + Z-Score / Delivery / Institutional Deals)
    public decimal RelativeVolume { get; set; }
    public decimal CloseLocationValue { get; set; }       // (C - L) / (H - L) in 0..1
    public decimal LowerWickRecoveryRatio { get; set; }   // (min(O,C) - L) / (H - L)
    public decimal UpDownVolumeRatio10d { get; set; }
    public decimal ObvSlope10d { get; set; }              // Normalized by 20D avg volume
    public decimal RelativeStrength10dPct { get; set; }   // Stock 10D return - Nifty 10D return
    public int AbsorptionScore { get; set; }              // 0 - 100 (high volume + contained move + strong close)
    public int AccumulationSessionsLast10 { get; set; }
    public string DeliveryProxyNote { get; set; } = "OHLCV Absorption Proxy (NSE delivery % pending sync)";

    // Institutional Design Writeup Upgrades (Sections 1, 5, 6, 9)
    public string HeadlineLabel { get; set; } = "No clear institutional pattern"; // Honest wording: never "smart money detected"
    public int ProbCiLowPct { get; set; }
    public int ProbCiHighPct { get; set; }
    public int ProbSampleSize { get; set; }
    public string ProbFormattedSummary { get; set; } = string.Empty; // e.g. "62% [54%-70%], n=140"

    // 3-State Bayesian / HMM Posterior (None / Accumulating / Distributing)
    public int BayesianNonePct { get; set; } = 70;
    public int BayesianAccumulatingPct { get; set; } = 15;
    public int BayesianDistributingPct { get; set; } = 15;
    public int BayesianUncertaintyWidthPct { get; set; } = 30; // Wide on Day 0, narrows with confirming evidence

    // Per-stock Z-Score Normalized Features, Liquidity Bucket & External NSE Data
    public string LiquidityBucket { get; set; } = "Mid Liquidity"; // Large/Liquid, Mid Liquidity, Small/Illiquid
    public decimal MedianDailyTurnoverCr { get; set; }
    public decimal RelVolZScore { get; set; }
    public decimal EffectiveInstVol { get; set; }         // RelVol * (Deliv% / SMA60(Deliv%))
    public decimal EffectiveInstVolZScore { get; set; }   // 60D causal z-score of EffectiveInstVol
    public decimal ChurnRatio { get; set; }               // z(RelVol) - z(Deliv%): > +2.0 isolates HFT/speculative churn
    public bool IsIntradayChurnFlagged { get; set; }      // True when RelVol >= 2.0x & DelivZ < -1.0
    public decimal AmihudImpactZScore { get; set; }       // Negative = unusually low price impact per Rs volume (absorption)
    public decimal Cmf20 { get; set; }                    // Chaikin Money Flow (-1 to +1)
    public decimal DownDayRsPct { get; set; }             // Excess return vs Nifty on Nifty down days
    public decimal? DeliveryPct { get; set; }             // Actual NSE Bhavcopy Delivery %
    public decimal? DeliveryPctZScore { get; set; }       // Z-score vs stock's own 80D delivery % history
    public decimal? DeliveryQtySurgeRatio { get; set; }   // Today Delivery Qty / 40D avg Delivery Qty
    public decimal? MaxDeliveryQtySurge3d { get; set; }   // Peak Delivery Qty / 40D avg over last 3 sessions
    public decimal? AvgTicketSizeZScore { get; set; }     // Z-score of (Turnover / NumTrades) — isolates institutional order size vs retail/HFT
    public decimal? DeliveryTrend10v40 { get; set; }      // 10D avg Delivery% minus 40D avg Delivery% (stealth multi-week drift)
    public decimal? CumDeliverySurge15d { get; set; }     // 15D cumulative DelivQty / 40D baseline
    public decimal? RangeCompressionRatio { get; set; }   // ATR(5) / ATR(20) VCP base tightness
    public List<string> MatchedDiscoveredPatterns { get; set; } = new();
    public bool HasRecentBulkBlockBuy { get; set; }
    public bool HasRecentBulkBlockSell { get; set; }
    public string BulkBlockSummary { get; set; } = string.Empty;

    // Point-in-Time Published Quarterly FII/DII Shareholding (strictly PublicationDate <= today)
    public string LatestShareholdingPeriod { get; set; } = string.Empty;
    public string LatestShareholdingPubDate { get; set; } = string.Empty;
    public decimal? LatestFiiPct { get; set; }
    public decimal? LatestDiiPct { get; set; }
    public decimal? LatestInstitutionalPct { get; set; }
    public decimal? LatestInstQoQDeltaPct { get; set; }
    public decimal? LatestPromoterPct { get; set; }
    public decimal? LatestPromoterQoQDeltaPct { get; set; }

    // Quiet Pre-Breakout Structural Context (strictly causal)
    public bool IsStage2Uptrend { get; set; }
    public decimal ExtFromSma20Pct { get; set; }
    public decimal Rs60dVsNiftyPct { get; set; }
    public decimal SectorRs60dPct { get; set; }

    // Classical Wyckoff Accumulation / Distribution Action State (strictly causal)
    public string WyckoffPhase { get; set; } = string.Empty;        // e.g. "Phase C — Spring", "Phase D — SOS Breakout", "Phase D — LPS Pullback", "Phase C — UTAD Trap", "Phase D — SOW Breakdown"
    public string WyckoffActionState { get; set; } = "NEUTRAL";     // BUY_POINT | WATCH_BASE | SELL_POINT | REDUCE_WARN | NEUTRAL
    public string WyckoffActionLabel { get; set; } = string.Empty;  // "🟢 BUYING POINT" | "🟡 ACCUMULATING (WATCH)" | "🔴 SELLING POINT" | "🟠 DISTRIB — TIGHTEN SL"
    public string WyckoffRuleReason { get; set; } = string.Empty;   // Exact price/volume rule explanation
    public decimal WyckoffKeyLevel { get; set; }                    // Breakout ceiling (Accum) or Breakdown floor (Distrib)

    public List<SmartMoneyTimelineEntry> RecentTimeline { get; set; } = new();
    public List<string> EvidencePoints { get; set; } = new();
    public List<string> WarningPoints { get; set; } = new();
    public string Summary { get; set; } = string.Empty;
}

/// <summary>
/// Single NSE Bhavcopy delivery bar keyed strictly to PublicationDate (no look-ahead).
/// </summary>
public class DeliveryBarRecord
{
    public DateTime TradeDate { get; set; }
    public DateTime PublicationDate { get; set; } // Same evening after NSE close (~18:00 IST)
    public long TotalTradedQty { get; set; }
    public long DeliveryQty { get; set; }
    public decimal DeliveryPct { get; set; }
    public decimal TurnoverLakhs { get; set; }
    public long NumTrades { get; set; }
}

/// <summary>
/// Single NSE Bulk or Block deal keyed strictly to PublicationDate.
/// </summary>
public class InstitutionalDealRecord
{
    public DateTime TradeDate { get; set; }
    public DateTime PublicationDate { get; set; }
    public string Symbol { get; set; } = string.Empty; // NSE ticker without .NS
    public string ClientName { get; set; } = string.Empty;
    public string DealType { get; set; } = "BULK"; // BULK or BLOCK
    public string Side { get; set; } = "BUY";      // BUY or SELL
    public long Quantity { get; set; }
    public decimal Price { get; set; }
    public bool IsLongHorizonInstitution { get; set; }
}

/// <summary>
/// Single SEBI XBRL quarterly shareholding filing keyed strictly to PublicationDate (submission_date).
/// </summary>
public class ShareholdingQuarterRecord
{
    public string Symbol { get; set; } = string.Empty;
    public string Period { get; set; } = string.Empty;          // e.g. "2026-09"
    public DateTime QuarterEndDate { get; set; }                // e.g. 2026-09-30 (filing_date)
    public DateTime PublicationDate { get; set; }               // e.g. 2026-10-21 (submission_date — when market could see it!)
    public decimal? PromoterPct { get; set; }
    public decimal? FiiPct { get; set; }
    public decimal? DiiPct { get; set; }
    public decimal InstitutionalPct { get; set; }               // FII + DII (or Public - NonInst on older taxonomies)
    public decimal? PublicPct { get; set; }
    public decimal? NonInstPct { get; set; }
    public decimal? InstQoQDeltaPct { get; set; }               // Change vs immediately prior quarter
    public decimal? FiiQoQDeltaPct { get; set; }
    public decimal? DiiQoQDeltaPct { get; set; }
    public decimal? PromoterQoQDeltaPct { get; set; }           // Promoter QoQ delta (flags promoter dumping < -1%)
}

/// <summary>
/// Point-in-time NSE index membership interval from nse-historical-membership (mitigates survivorship bias).
/// </summary>
public class IndexMembershipInterval
{
    public string IndexName { get; set; } = string.Empty;
    public string Symbol { get; set; } = string.Empty;
    public DateTime ValidFrom { get; set; }
    public DateTime? ValidTo { get; set; }                      // null = currently active constituent
}

/// <summary>
/// Persistent manifest of local NSE institutional archive (Bhavcopy delivery, Bulk/Block deals, PIT Shareholding & Index Membership).
/// </summary>
public class InstitutionalWarehouseManifest
{
    public DateTime LastUpdatedUtc { get; set; }
    public string LastScrapedIstDate { get; set; } = string.Empty;
    public int BhavcopyDaysArchived { get; set; }
    public int SymbolsWithDelivery { get; set; }
    public string EarliestDeliveryDate { get; set; } = string.Empty;
    public string LatestDeliveryDate { get; set; } = string.Empty;
    public int TotalBulkBlockDealsArchived { get; set; }
    public int LongHorizonInstitutionalDeals { get; set; }
    public string LatestDealDate { get; set; } = string.Empty;
    public int ShareholdingSymbolsArchived { get; set; }
    public int ShareholdingQuartersArchived { get; set; }
    public string EarliestShareholdingDate { get; set; } = string.Empty;
    public string LatestShareholdingDate { get; set; } = string.Empty;
    public int IndexMembershipIntervalsArchived { get; set; }
    public string StatusMessage { get; set; } = "Not synced yet";
}

/// <summary>
/// Separate model performance metrics on the final held-out test fold.
/// </summary>
public class SmartMoneyModelMetrics
{
    public string ModelName { get; set; } = string.Empty;
    public int TestSampleCount { get; set; }
    public decimal BaseRatePct { get; set; }
    public decimal BrierScore { get; set; }
    public decimal BrierSkillVsBaseRatePct { get; set; }
    public decimal TopDecilePrecisionPct { get; set; }
    public decimal LiftOverBaseRate { get; set; }
    public decimal PrecisionAtTop5PerDayPct { get; set; }
    public decimal PrecisionAtTop10PerDayPct { get; set; }
    public decimal NetCostAdjAvg10dReturnPct { get; set; }
    public decimal NetCostAdjAvg60dReturnPct { get; set; }
    public decimal NetVsEwNifty500Avg60dReturnPct { get; set; }
    public decimal Breakout60dHitRatePct { get; set; }
    public int Top5SampleCount { get; set; }
    public int Top10SampleCount { get; set; }
}

/// <summary>
/// Per-label model outcome to measure whether independent external-anchor labels agree (Section 3).
/// </summary>
public class SmartMoneyLabelModelReport
{
    public string LabelName { get; set; } = string.Empty;
    public string LabelSource { get; set; } = string.Empty;
    public string LabelStrength { get; set; } = string.Empty; // Strong, Moderate, Weak (outcome)
    public int TrainSamples { get; set; }
    public int TestSamples { get; set; }
    public decimal BaseRatePct { get; set; }
    public decimal CalibratedBrierScore { get; set; }
    public decimal TopQuartilePrecisionPct { get; set; }
    public decimal LiftOverBaseRate { get; set; }
    public string Notes { get; set; } = string.Empty;
}

/// <summary>
/// Null controls: shuffled labels and permuted volume (Section 8).
/// </summary>
public class SmartMoneyNullControlReport
{
    public decimal RealModelLift { get; set; }
    public decimal RealModelBrier { get; set; }
    public decimal ShuffledLabelLift { get; set; }
    public decimal ShuffledLabelBrier { get; set; }
    public decimal PermutedVolumeLift { get; set; }
    public decimal PermutedVolumeBrier { get; set; }
    public decimal SingleDeliveryFeatureLift { get; set; }
    public decimal SingleDeliveryFeatureBrier { get; set; }
    public decimal SingleDeliveryFeatureP5Pct { get; set; }
    public bool BeatsSingleDeliveryFeature { get; set; }
    public bool PassedNullControls { get; set; }
    public string Summary { get; set; } = string.Empty;
}

/// <summary>
/// Equal-budget benchmark of GA vs Random Search across multiple seeds (Section 6).
/// </summary>
public class SmartMoneyGaVsRandomReport
{
    public int EvaluationBudget { get; set; }
    public int SeedsTested { get; set; }
    public decimal GaMeanOosFitness { get; set; }
    public decimal RandomSearchMeanOosFitness { get; set; }
    public bool GaBeatRandomSearch { get; set; }
    public string Verdict { get; set; } = string.Empty;
}

/// <summary>
/// One round of the iterative Try -> Run -> Evaluate -> Refine pattern discovery loop (strictly inside Discovery CV).
/// </summary>
public class IterativeDiscoveryRoundRecord
{
    public int RoundNumber { get; set; }
    public string HypothesisName { get; set; } = string.Empty;
    public int FeaturesUsedCount { get; set; }
    public string ModelSpec { get; set; } = string.Empty;
    public decimal CvLiftOverBaseRate { get; set; }
    public decimal CvPrecisionAtTop5Pct { get; set; }
    public decimal CvBrierScore { get; set; }
    public decimal CvNetCostAdj10dReturnPct { get; set; }
    public bool BecameNewChampion { get; set; }
}

/// <summary>
/// Concrete human-readable institutional pre-announcement pattern discovered on training data and validated unseen out-of-sample.
/// </summary>
public class DiscoveredPatternRule
{
    public string PatternName { get; set; } = string.Empty;
    public string RuleDescription { get; set; } = string.Empty;
    public int DiscoverySampleCount { get; set; }
    public decimal DiscoveryLift { get; set; }
    public int UnseenSampleCount { get; set; }
    public decimal UnseenHitRatePct { get; set; }
    public decimal UnseenLiftOverBaseRate { get; set; }
    public decimal UnseenNetCostAdj10dReturnPct { get; set; }
    public decimal UnseenNetCostAdj60dReturnPct { get; set; }
    public decimal UnseenNetVsEw60dReturnPct { get; set; }
    public bool ValidatedOutOfSample { get; set; }
}

/// <summary>
/// Ranked feature importance from the locked champion pattern discovery model.
/// </summary>
public class SmartMoneyFeatureImportance
{
    public string FeatureName { get; set; } = string.Empty;
    public decimal ImportancePct { get; set; }
    public string Direction { get; set; } = "+";
}

/// <summary>
/// Sequential unseen out-of-sample walk-forward window evaluation (touched ONCE after discovery locks).
/// </summary>
public class SmartMoneyWalkForwardWindow
{
    public int WindowIndex { get; set; }
    public string DateRange { get; set; } = string.Empty;
    public int SampleCount { get; set; }
    public decimal BaseRatePct { get; set; }
    public decimal TopDecilePrecisionPct { get; set; }
    public decimal LiftOverBaseRate { get; set; }
    public decimal PrecisionAtTop5PerDayPct { get; set; }
    public decimal BrierScore { get; set; }
    public decimal NetCostAdj10dReturnPct { get; set; }
    public decimal NetCostAdj60dReturnPct { get; set; }
    public decimal NetVsEw60dReturnPct { get; set; }
}

/// <summary>
/// Full audit of the iterative deep pattern discovery loop + multi-window unseen walk-forward verification.
/// </summary>
public class DeepPatternDiscoveryReport
{
    public int TotalFeaturesEngineered { get; set; }
    public int SelectedFeatureCount { get; set; }
    public int TotalDiscoveryRoundsRun { get; set; }
    public int ConvergenceRound { get; set; }
    public bool ConfidenceGatePassed { get; set; }
    public string ChampionConfigSummary { get; set; } = string.Empty;
    public string ConfidenceGateSummary { get; set; } = string.Empty;
    public List<IterativeDiscoveryRoundRecord> DiscoveryRounds { get; set; } = new();
    public List<DiscoveredPatternRule> DiscoveredPatterns { get; set; } = new();
    public List<SmartMoneyFeatureImportance> TopFeatures { get; set; } = new();
    public List<SmartMoneyWalkForwardWindow> WalkForwardWindows { get; set; } = new();
}

/// <summary>
/// Breakdown by liquidity tier or market regime (Section 8).
/// </summary>
public class SmartMoneySegmentBreakdown
{
    public string SegmentName { get; set; } = string.Empty;
    public int SampleCount { get; set; }
    public decimal BaseRatePct { get; set; }
    public decimal TopBucketPrecisionPct { get; set; }
    public decimal LiftOverBaseRate { get; set; }
    public decimal NetCostAdj10dReturnPct { get; set; }
    public decimal NetCostAdj60dReturnPct { get; set; }
    public decimal NetVsEw60dReturnPct { get; set; }
}

/// <summary>
/// 10-Gene Smart Money GA Chromosome (Section 6 of smartmoneyearlydetector.txt).
/// </summary>
public class SmartMoneyGaGenome
{
    public double RelVolThreshold { get; set; } = 1.45;           // 1.25 - 1.85
    public double MinClvThreshold { get; set; } = 0.58;           // 0.52 - 0.68
    public int ObvLookback { get; set; } = 25;                    // 15 - 35 days (+20d expanded)
    public int RsLookback { get; set; } = 30;                     // 15 - 40 days (+20d expanded)
    public int AccumWindow { get; set; } = 22;                    // 15 - 30 days (+20d expanded)
    public double MaxEarlyPriceExtensionPct { get; set; } = 5.5;  // 2.5 - 8.5%
    public double MinUpDownVolRatio { get; set; } = 1.25;         // 1.15 - 1.65
    public int MinAccumSessions { get; set; } = 5;                // 4 - 10 sessions
    public double DistributionSensitivity { get; set; } = 0.68;   // 0.62 - 0.85
    public int DurationHorizonDays { get; set; } = 25;            // 15 - 35 days (+20d expanded)

    // Training-only regularized logistic calibration parameters (zero OOS leakage)
    public double CalibrationSlope { get; set; } = 1.0;
    public double CalibrationIntercept { get; set; } = 0.0;
    // Feature weights: [kmLogit, niftyRegime, prox52wHigh, ema20VsEma50, absorptionTight, rsVsNifty, distAndExt]
    public double[] CalibrationWeights { get; set; } = { 0.25, 0.45, 0.35, 0.35, 0.30, 0.20, -0.45 };

    // Realistic institutional accumulation bounds (+20d wider lookback windows to capture multi-week stealth buying)
    public static readonly double[] Lower = { 1.25, 0.52, 15, 15, 15, 2.5, 1.15, 4,  0.62, 15 };
    public static readonly double[] Upper = { 1.85, 0.68, 35, 40, 30, 8.5, 1.65, 10, 0.85, 35 };

    public double[] ToVector() => new[]
    {
        RelVolThreshold, MinClvThreshold, (double)ObvLookback, (double)RsLookback,
        (double)AccumWindow, MaxEarlyPriceExtensionPct, MinUpDownVolRatio,
        (double)MinAccumSessions, DistributionSensitivity, (double)DurationHorizonDays
    };

    public static SmartMoneyGaGenome FromVector(double[] v)
    {
        int accumWin = Math.Clamp((int)Math.Round(v[4]), (int)Lower[4], (int)Upper[4]);
        int maxAllowedSess = Math.Max((int)Lower[7], Math.Min((int)Upper[7], accumWin - 1));
        return new SmartMoneyGaGenome
        {
            RelVolThreshold = Math.Round(Math.Clamp(v[0], Lower[0], Upper[0]), 2),
            MinClvThreshold = Math.Round(Math.Clamp(v[1], Lower[1], Upper[1]), 2),
            ObvLookback = Math.Clamp((int)Math.Round(v[2]), (int)Lower[2], (int)Upper[2]),
            RsLookback = Math.Clamp((int)Math.Round(v[3]), (int)Lower[3], (int)Upper[3]),
            AccumWindow = accumWin,
            MaxEarlyPriceExtensionPct = Math.Round(Math.Clamp(v[5], Lower[5], Upper[5]), 1),
            MinUpDownVolRatio = Math.Round(Math.Clamp(v[6], Lower[6], Upper[6]), 2),
            MinAccumSessions = Math.Clamp((int)Math.Round(v[7]), (int)Lower[7], maxAllowedSess),
            DistributionSensitivity = Math.Round(Math.Clamp(v[8], Lower[8], Upper[8]), 2),
            DurationHorizonDays = Math.Clamp((int)Math.Round(v[9]), (int)Lower[9], (int)Upper[9])
        };
    }

    public SmartMoneyGaGenome Clone()
    {
        var c = FromVector(ToVector());
        c.CalibrationSlope = CalibrationSlope;
        c.CalibrationIntercept = CalibrationIntercept;
        c.CalibrationWeights = (double[])CalibrationWeights.Clone();
        return c;
    }

    public string Describe()
        => $"RelVol>={RelVolThreshold:F2}x, CLV>={MinClvThreshold:F2}, OBV({ObvLookback}D), RS({RsLookback}D), Win={AccumWindow}D, MaxEarlyExt<={MaxEarlyPriceExtensionPct:F1}%, UpDnVol>={MinUpDownVolRatio:F2}x, MinSess={MinAccumSessions}, DistSens={DistributionSensitivity:F2}, Hor={DurationHorizonDays}D";
}

public class SmartMoneyCalibrationBin
{
    public string PredictedBand { get; set; } = string.Empty; // e.g. "40-55%", "55-70%", "70-85%", "85%+"
    public int SampleCount { get; set; }
    public decimal AvgPredictedProbPct { get; set; }
    public decimal ActualContinuationRatePct { get; set; }
    public decimal AvgForward10dReturnPct { get; set; }
}

public class SmartMoneyOpportunityItem
{
    public int Rank { get; set; }
    public string Symbol { get; set; } = string.Empty;
    public string CompanyName { get; set; } = string.Empty;
    public string Sector { get; set; } = string.Empty;
    public decimal CurrentPrice { get; set; }
    public int AccumulationScore { get; set; }
    public string CurrentPhase { get; set; } = string.Empty;
    public int AccumulationAgeDays { get; set; }
    public decimal ExpectedRemainingDays { get; set; }
    public int ContinuationProb5dPct { get; set; }
    public int SustainedTrendProbPct { get; set; }
    public string DistributionRisk { get; set; } = "Low";
    public decimal PriceChangeSinceDay0Pct { get; set; }
    public decimal RelativeVolume { get; set; }
    public decimal RelativeStrength10dPct { get; set; }
    public decimal OpportunityRankScore { get; set; }
    public string Summary { get; set; } = string.Empty;

    // Honest probability interval + Bayesian + NSE Delivery/Deal evidence (Section 9)
    public string HeadlineLabel { get; set; } = "Pattern consistent with accumulation";
    public int ProbCiLowPct { get; set; }
    public int ProbCiHighPct { get; set; }
    public int ProbSampleSize { get; set; }
    public string LiquidityBucket { get; set; } = "Mid Liquidity";
    public decimal? DeliveryPct { get; set; }
    public decimal? DeliveryPctZScore { get; set; }
    public decimal? DeliveryQtySurgeRatio { get; set; }
    public decimal? AvgTicketSizeZScore { get; set; }
    public decimal? CumDeliverySurge15d { get; set; }
    public List<string> MatchedDiscoveredPatterns { get; set; } = new();
    public decimal EffectiveInstVol { get; set; }
    public decimal ChurnRatio { get; set; }
    public bool IsIntradayChurnFlagged { get; set; }
    public bool HasRecentBulkBlockBuy { get; set; }
    public int BayesianAccumulatingPct { get; set; }
    public decimal? LatestInstitutionalPct { get; set; }
    public decimal? LatestInstQoQDeltaPct { get; set; }
    public decimal? LatestPromoterQoQDeltaPct { get; set; }
    public string LatestShareholdingPeriod { get; set; } = string.Empty;
    public bool IsStage2Uptrend { get; set; }
    public decimal ExtFromSma20Pct { get; set; }
    public decimal SectorRs60dPct { get; set; }
    public string EvidenceSummary { get; set; } = string.Empty;

    // Classical Wyckoff Buying-Point / Selling-Point Classification
    public string WyckoffPhase { get; set; } = string.Empty;
    public string WyckoffActionState { get; set; } = "NEUTRAL";     // BUY_POINT | WATCH_BASE | SELL_POINT | REDUCE_WARN | NEUTRAL
    public string WyckoffActionLabel { get; set; } = string.Empty;
    public string WyckoffRuleReason { get; set; } = string.Empty;
    public decimal WyckoffKeyLevel { get; set; }
}

public class SmartMoneyGaReport
{
    public string RunId { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public DateTime GeneratedAtUtc { get; set; } = DateTime.UtcNow;
    public double ElapsedSeconds { get; set; }
    public int StocksScanned { get; set; }
    public int HistoricalEpisodesMined { get; set; }
    public string TrainPeriod { get; set; } = string.Empty;
    public string CalibrationPeriod { get; set; } = string.Empty;
    public string OutOfSamplePeriod { get; set; } = string.Empty;

    public SmartMoneyGaGenome EvolvedGenome { get; set; } = new();

    // 4 Cooperating GA Model Metrics (Section 10)
    public decimal Ga1EarlyDetectionPrecisionPct { get; set; }
    public decimal Ga1AvgEarlyEntryExtensionPct { get; set; }
    public decimal Ga2OosContinuationAccuracyPct { get; set; }
    public decimal Ga3DurationMaeDays { get; set; }
    public decimal MedianDurationBaselineMaeDays { get; set; }
    public bool SurvivalBeatMedianBaseline { get; set; }
    public decimal Ga4DistributionAvoidanceDropPct { get; set; }
    public decimal OosAvg10dReturnAfterSignalPct { get; set; }
    public decimal OosNetCostAdj10dReturnPct { get; set; }
    public decimal OosNetCostAdj60dReturnPct { get; set; }
    public decimal OosNetVsEwNifty50060dReturnPct { get; set; }
    public decimal OosBreakout60dHitRatePct { get; set; }
    public decimal OosPositiveFollowThroughPct { get; set; }
    public decimal OosFitnessScore { get; set; }

    // Institutional Pipeline Audit Trail & Validation Rigor (Sections 1-11)
    public List<string> PipelineStagesCompleted { get; set; } = new();
    public InstitutionalWarehouseManifest InstitutionalData { get; set; } = new();
    public SmartMoneyModelMetrics LogisticBaseline { get; set; } = new();
    public SmartMoneyModelMetrics GbdtChallenger { get; set; } = new();
    public string SelectedModelName { get; set; } = "Regularized Logistic Baseline";
    public string CalibrationMethod { get; set; } = "Platt + PAVA Isotonic on Dedicated Calibration Fold";
    public int CalibrationFoldSamples { get; set; }
    public int UniqueTestDatesClustered { get; set; }
    public decimal DateClusteredTStat { get; set; }
    public decimal DateClusteredPValue { get; set; }
    public List<SmartMoneyLabelModelReport> MultiLabelModels { get; set; } = new();
    public decimal CrossLabelAgreementPct { get; set; }
    public SmartMoneyNullControlReport NullControls { get; set; } = new();
    public SmartMoneyGaVsRandomReport GaVsRandomSearch { get; set; } = new();
    public DeepPatternDiscoveryReport DeepDiscovery { get; set; } = new();
    public List<SmartMoneySegmentBreakdown> LiquidityBreakdown { get; set; } = new();
    public List<SmartMoneySegmentBreakdown> RegimeBreakdown { get; set; } = new();

    public List<SmartMoneyCalibrationBin> ProbabilityCalibration { get; set; } = new();
    public List<SmartMoneyOpportunityItem> TopAccumulationOpportunities { get; set; } = new();
    public List<SmartMoneyOpportunityItem> HighDistributionWarnings { get; set; } = new();
    public string HonestVerdict { get; set; } = string.Empty;
}
