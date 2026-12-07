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

    // Microstructure Footprints (Sections 3A & 3B)
    public decimal RelativeVolume { get; set; }
    public decimal CloseLocationValue { get; set; }       // (C - L) / (H - L) in 0..1
    public decimal LowerWickRecoveryRatio { get; set; }   // (min(O,C) - L) / (H - L)
    public decimal UpDownVolumeRatio10d { get; set; }
    public decimal ObvSlope10d { get; set; }              // Normalized by 20D avg volume
    public decimal RelativeStrength10dPct { get; set; }   // Stock 10D return - Nifty 10D return
    public int AbsorptionScore { get; set; }              // 0 - 100 (high volume + contained move + strong close)
    public int AccumulationSessionsLast10 { get; set; }
    public string DeliveryProxyNote { get; set; } = "OHLCV Absorption Proxy (NSE delivery % optional)";

    public List<SmartMoneyTimelineEntry> RecentTimeline { get; set; } = new();
    public List<string> EvidencePoints { get; set; } = new();
    public List<string> WarningPoints { get; set; } = new();
    public string Summary { get; set; } = string.Empty;
}

/// <summary>
/// 10-Gene Smart Money GA Chromosome (Section 6 of smartmoneyearlydetector.txt).
/// </summary>
public class SmartMoneyGaGenome
{
    public double RelVolThreshold { get; set; } = 1.45;           // 1.15 - 2.40
    public double MinClvThreshold { get; set; } = 0.58;           // 0.48 - 0.80
    public int ObvLookback { get; set; } = 10;                    // 5 - 15 days
    public int RsLookback { get; set; } = 10;                     // 5 - 20 days
    public int AccumWindow { get; set; } = 6;                     // 3 - 10 days
    public double MaxEarlyPriceExtensionPct { get; set; } = 5.0;  // 2.0 - 8.5%
    public double MinUpDownVolRatio { get; set; } = 1.30;         // 1.05 - 2.20
    public int MinAccumSessions { get; set; } = 3;                // 2 - 6 sessions
    public double DistributionSensitivity { get; set; } = 0.65;   // 0.55 - 0.88
    public int DurationHorizonDays { get; set; } = 10;            // 5 - 15 days

    // Training-only regularized logistic calibration parameters (zero OOS leakage)
    public double CalibrationSlope { get; set; } = 1.0;
    public double CalibrationIntercept { get; set; } = 0.0;
    // Feature weights: [kmLogit, niftyRegime, prox52wHigh, ema20VsEma50, absorptionTight, rsVsNifty, distAndExt]
    public double[] CalibrationWeights { get; set; } = { 0.25, 0.45, 0.35, 0.35, 0.30, 0.20, -0.45 };

    public static readonly double[] Lower = { 1.35, 0.55, 5,  5,  4, 2.0, 1.20, 3, 0.55, 5 };
    public static readonly double[] Upper = { 2.40, 0.80, 15, 20, 10, 7.5, 2.20, 6, 0.88, 15 };

    public double[] ToVector() => new[]
    {
        RelVolThreshold, MinClvThreshold, (double)ObvLookback, (double)RsLookback,
        (double)AccumWindow, MaxEarlyPriceExtensionPct, MinUpDownVolRatio,
        (double)MinAccumSessions, DistributionSensitivity, (double)DurationHorizonDays
    };

    public static SmartMoneyGaGenome FromVector(double[] v) => new()
    {
        RelVolThreshold = Math.Round(Math.Clamp(v[0], Lower[0], Upper[0]), 2),
        MinClvThreshold = Math.Round(Math.Clamp(v[1], Lower[1], Upper[1]), 2),
        ObvLookback = Math.Clamp((int)Math.Round(v[2]), (int)Lower[2], (int)Upper[2]),
        RsLookback = Math.Clamp((int)Math.Round(v[3]), (int)Lower[3], (int)Upper[3]),
        AccumWindow = Math.Clamp((int)Math.Round(v[4]), (int)Lower[4], (int)Upper[4]),
        MaxEarlyPriceExtensionPct = Math.Round(Math.Clamp(v[5], Lower[5], Upper[5]), 1),
        MinUpDownVolRatio = Math.Round(Math.Clamp(v[6], Lower[6], Upper[6]), 2),
        MinAccumSessions = Math.Clamp((int)Math.Round(v[7]), (int)Lower[7], (int)Upper[7]),
        DistributionSensitivity = Math.Round(Math.Clamp(v[8], Lower[8], Upper[8]), 2),
        DurationHorizonDays = Math.Clamp((int)Math.Round(v[9]), (int)Lower[9], (int)Upper[9])
    };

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
}

public class SmartMoneyGaReport
{
    public string RunId { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public DateTime GeneratedAtUtc { get; set; } = DateTime.UtcNow;
    public double ElapsedSeconds { get; set; }
    public int StocksScanned { get; set; }
    public int HistoricalEpisodesMined { get; set; }
    public string TrainPeriod { get; set; } = string.Empty;
    public string OutOfSamplePeriod { get; set; } = string.Empty;

    public SmartMoneyGaGenome EvolvedGenome { get; set; } = new();

    // 4 Cooperating GA Model Metrics (Section 10)
    public decimal Ga1EarlyDetectionPrecisionPct { get; set; }
    public decimal Ga1AvgEarlyEntryExtensionPct { get; set; }
    public decimal Ga2OosContinuationAccuracyPct { get; set; }
    public decimal Ga3DurationMaeDays { get; set; }
    public decimal Ga4DistributionAvoidanceDropPct { get; set; }
    public decimal OosAvg10dReturnAfterSignalPct { get; set; }
    public decimal OosPositiveFollowThroughPct { get; set; }
    public decimal OosFitnessScore { get; set; }

    public List<SmartMoneyCalibrationBin> ProbabilityCalibration { get; set; } = new();
    public List<SmartMoneyOpportunityItem> TopAccumulationOpportunities { get; set; } = new();
    public List<SmartMoneyOpportunityItem> HighDistributionWarnings { get; set; } = new();
    public string HonestVerdict { get; set; } = string.Empty;
}
