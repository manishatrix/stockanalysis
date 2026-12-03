namespace IndianStockAnalyzer.Models;

/// <summary>
/// Exact 12-gene rule-learning chromosome from Part II (Section 11.2) of
/// "Genetic Algorithm Portfolio Selection on the Nifty 500: Adaptation and Validation".
/// Feature weights (genes 1-7) are L1-normalized so sum(|w_i|) == 1.
/// </summary>
public class Nifty500RuleGenome
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];

    // Genes 1-7: Cross-sectional percentile-rank feature weights in [-1, 1], L1-normalized
    public double WMom20 { get; set; } = 0.20;
    public double WMom60 { get; set; } = 0.25;
    public double WRs60 { get; set; } = 0.20;
    public double WRev5 { get; set; } = 0.05;
    public double WTrend { get; set; } = 0.15;
    public double WLowVol { get; set; } = 0.10;
    public double WVolSurge { get; set; } = 0.05;

    // Genes 8-12: Portfolio construction, risk & regime controls
    public int K { get; set; } = 20;                    // 10 to 30 positions
    public int R { get; set; } = 15;                    // 5 to 21 trading days between rebalances
    public double StopAtr { get; set; } = 2.5;          // 1.5 to 4.0 x ATR(14) stop (next-open exit)
    public double RankBuffer { get; set; } = 1.6;       // 1.0 to 2.5 x K retention buffer
    public double RegimeExposure { get; set; } = 0.35;  // 0.0 to 1.0 equity allocation when Nifty 500 < 100 SMA

    public static readonly double[] LowerBounds = { -1, -1, -1, -1, -1, -1, -1, 10, 5, 1.5, 1.0, 0.0 };
    public static readonly double[] UpperBounds = {  1,  1,  1,  1,  1,  1,  1, 30, 21, 4.0, 2.5, 1.0 };

    public void NormalizeAndClamp()
    {
        WMom20 = Math.Clamp(WMom20, -1.0, 1.0);
        WMom60 = Math.Clamp(WMom60, -1.0, 1.0);
        WRs60 = Math.Clamp(WRs60, -1.0, 1.0);
        WRev5 = Math.Clamp(WRev5, -1.0, 1.0);
        WTrend = Math.Clamp(WTrend, -1.0, 1.0);
        WLowVol = Math.Clamp(WLowVol, -1.0, 1.0);
        WVolSurge = Math.Clamp(WVolSurge, -1.0, 1.0);

        double l1 = Math.Abs(WMom20) + Math.Abs(WMom60) + Math.Abs(WRs60) + Math.Abs(WRev5)
                  + Math.Abs(WTrend) + Math.Abs(WLowVol) + Math.Abs(WVolSurge);
        if (l1 > 1e-9)
        {
            WMom20 = Math.Round(WMom20 / l1, 4);
            WMom60 = Math.Round(WMom60 / l1, 4);
            WRs60 = Math.Round(WRs60 / l1, 4);
            WRev5 = Math.Round(WRev5 / l1, 4);
            WTrend = Math.Round(WTrend / l1, 4);
            WLowVol = Math.Round(WLowVol / l1, 4);
            WVolSurge = Math.Round(WVolSurge / l1, 4);
        }
        else
        {
            WMom60 = 1.0;
        }

        K = Math.Clamp(K, 10, 30);
        R = Math.Clamp(R, 5, 21);
        StopAtr = Math.Round(Math.Clamp(StopAtr, 1.5, 4.0), 2);
        RankBuffer = Math.Round(Math.Clamp(RankBuffer, 1.0, 2.5), 2);
        RegimeExposure = Math.Round(Math.Clamp(RegimeExposure, 0.0, 1.0), 2);
    }

    public double[] ToVector() => new[]
    {
        WMom20, WMom60, WRs60, WRev5, WTrend, WLowVol, WVolSurge,
        (double)K, (double)R, StopAtr, RankBuffer, RegimeExposure
    };

    public double[] ToNormalizedVector()
    {
        var raw = ToVector();
        var norm = new double[12];
        for (int i = 0; i < 12; i++)
        {
            norm[i] = (raw[i] - LowerBounds[i]) / (UpperBounds[i] - LowerBounds[i]);
        }
        return norm;
    }

    public static Nifty500RuleGenome FromVector(double[] v)
    {
        var g = new Nifty500RuleGenome
        {
            WMom20 = v[0],
            WMom60 = v[1],
            WRs60 = v[2],
            WRev5 = v[3],
            WTrend = v[4],
            WLowVol = v[5],
            WVolSurge = v[6],
            K = (int)Math.Round(v[7]),
            R = (int)Math.Round(v[8]),
            StopAtr = v[9],
            RankBuffer = v[10],
            RegimeExposure = v[11]
        };
        g.NormalizeAndClamp();
        return g;
    }

    public static double NormalizedDistance(Nifty500RuleGenome a, Nifty500RuleGenome b)
    {
        var va = a.ToNormalizedVector();
        var vb = b.ToNormalizedVector();
        double sumSq = 0.0;
        for (int i = 0; i < 12; i++)
        {
            double d = va[i] - vb[i];
            sumSq += d * d;
        }
        return Math.Sqrt(sumSq / 12.0);
    }

    public Nifty500RuleGenome Clone() => FromVector(ToVector());

    public string Describe()
        => $"K={K}, Rebal={R}D, Stop={StopAtr:F1}ATR, Buf={RankBuffer:F1}x, BearExp={RegimeExposure:P0} | w=[M20:{WMom20:+0.00;-0.00}, M60:{WMom60:+0.00;-0.00}, RS60:{WRs60:+0.00;-0.00}, Rev5:{WRev5:+0.00;-0.00}, Tr:{WTrend:+0.00;-0.00}, LV:{WLowVol:+0.00;-0.00}, VS:{WVolSurge:+0.00;-0.00}]";
}

public class Nifty500RuleGaConfig
{
    public string HistoricalRange { get; set; } = "max"; // "max" (1999-present) or "5y" fallback
    public int PopulationSize { get; set; } = 96;        // Scales up to 240-400
    public int MaxGenerations { get; set; } = 45;        // Early stops on 90D validation slice
    public double EliteFraction { get; set; } = 0.05;    // 5% distinct elites (Section 14)
    public double MinEliteDistance { get; set; } = 0.05; // Normalized Euclidean distance
    public int InitialTournamentK { get; set; } = 3;     // Adaptive 2..5 (Section 14)
    public double BlxAlpha { get; set; } = 0.30;         // BLX-alpha crossover (Section 15)
    public double CrossoverRate { get; set; } = 0.80;
    public double InitialMutationSigma { get; set; } = 0.10;
    public double MinMutationSigma { get; set; } = 0.02;
    public double BaseImmigrantFraction { get; set; } = 0.05;
    public double CollapseImmigrantFraction { get; set; } = 0.20;
    public double DiversityCollapseThreshold { get; set; } = 0.10;
    public int ValidationSliceDays { get; set; } = 90;   // Last 90 trading days for early stopping (Section 13)
    public int EarlyStopPatienceChecks { get; set; } = 4;
    public int[] RandomSeeds { get; set; } = new[] { 20261203, 133742, 424242 };
    public int TrainYears { get; set; } = 5;             // Rolling training window (Section 18.4)
    public int TestMonths { get; set; } = 12;            // Step size (12m or 6m)
    public int HoldoutYears { get; set; } = 3;           // Untouched final 3 years (Section 18.4)
    public bool UseAnchoredWindow { get; set; } = false; // Rolling vs Anchored
    public double TurnoverCapAnnual { get; set; } = 12.0;
    public double TurnoverPenaltyWeight { get; set; } = 0.05;
    public double MaxSingleStockWeight { get; set; } = 0.10;
    public double MaxSectorWeight { get; set; } = 0.25;
    public bool UseInverseAtrWeighting { get; set; } = true;
    public bool ApplyStcgTax20Pct { get; set; } = true;
    public bool RunPermutationNullTest { get; set; } = true;
    public int NullTestRepetitions { get; set; } = 8;
    public bool RunPlateauRobustness { get; set; } = true;
    public string ComputeMode { get; set; } = "auto"; // "auto" (CUDA GPU if available), "gpu", or "cpu" (AVX2 SIMD)
}

public class RuleBacktestMetrics
{
    public decimal NetCagrPct { get; set; }
    public decimal AfterTaxCagrPct { get; set; }         // After 20% Indian STCG tax (Section 5 & 17)
    public decimal TotalNetReturnPct { get; set; }
    public decimal NetSharpeRatio { get; set; }          // Excess over time-varying India Rf, 250 trading days
    public decimal SortinoRatio { get; set; }
    public decimal CalmarRatio { get; set; }
    public decimal MaxDrawdownPct { get; set; }
    public decimal AnnualTurnover { get; set; }
    public int RoundTripTrades { get; set; }
    public decimal HitRatePct { get; set; }
    public decimal PayoffRatio { get; set; }
    public decimal AvgHoldingDays { get; set; }
    public decimal Top5PctProfitSharePct { get; set; }   // Profit concentration diagnostic (Section 12)
    public decimal AvgCashAllocationPct { get; set; }
    public decimal FitnessScore { get; set; }
    public decimal BootstrapSharpeCiLow { get; set; }
    public decimal BootstrapSharpeCiHigh { get; set; }
    public decimal DeflatedSharpeProbabilityPct { get; set; } // Bailey & Lopez de Prado DSR (Section 4 & 20)
}

public class RuleWalkForwardWindowResult
{
    public int WindowIndex { get; set; }
    public string TrainPeriod { get; set; } = string.Empty;
    public string TestPeriod { get; set; } = string.Empty;
    public decimal TrainSharpe { get; set; }
    public decimal ValidationSharpe { get; set; }
    public decimal TestNetCagrPct { get; set; }
    public decimal TestSharpe { get; set; }
    public decimal TestMaxDrawdownPct { get; set; }
    public decimal TestAnnualTurnover { get; set; }
    public int TestTrades { get; set; }
    public int EarlyStoppedAtGen { get; set; }
    public decimal FinalDiversity { get; set; }
    public Nifty500RuleGenome SelectedGenome { get; set; } = new();
}

public class BaselineComparisonItem
{
    public string Name { get; set; } = string.Empty;
    public decimal NetCagrPct { get; set; }
    public decimal NetSharpe { get; set; }
    public decimal MaxDrawdownPct { get; set; }
    public decimal AnnualTurnover { get; set; }
    public string Notes { get; set; } = string.Empty;
}

public class PermutationNullTestResult
{
    public int Repetitions { get; set; }
    public decimal RealValidationFitness { get; set; }
    public decimal NullMedianFitness { get; set; }
    public decimal NullP95Fitness { get; set; }
    public decimal NullMaxFitness { get; set; }
    public bool PassedNullTest { get; set; }
    public string Summary { get; set; } = string.Empty;
}

public class RegimePerformanceBreakdown
{
    public string Regime { get; set; } = string.Empty; // Bull, Bear, Sideways
    public int TradingDays { get; set; }
    public decimal AnnualizedReturnPct { get; set; }
    public decimal NetSharpe { get; set; }
    public decimal MaxDrawdownPct { get; set; }
}

public class RollingSharpePoint
{
    public string PeriodEnd { get; set; } = string.Empty;
    public decimal Rolling3YrOosSharpe { get; set; }
    public decimal Rolling3YrCagrPct { get; set; }
}

public class RuleGaTodayPick
{
    public int Rank { get; set; }
    public string Symbol { get; set; } = string.Empty;
    public string CompanyName { get; set; } = string.Empty;
    public string Sector { get; set; } = string.Empty;
    public decimal CurrentPrice { get; set; }
    public decimal CompositeRuleScore { get; set; }
    public decimal SuggestedWeightPct { get; set; }
    public decimal StopLossPrice { get; set; }
    public decimal Mom20RankPct { get; set; }
    public decimal Mom60RankPct { get; set; }
    public decimal Rs60RankPct { get; set; }
    public decimal LowVolRankPct { get; set; }
}

public class Nifty500RuleGaReport
{
    public string RunId { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public DateTime GeneratedAtUtc { get; set; } = DateTime.UtcNow;
    public double ElapsedSeconds { get; set; }
    public string ComputeBackendUsed { get; set; } = "CPU AVX2 SIMD";
    public bool UsedGpuAcceleration { get; set; }
    public double EvaluationsPerSecond { get; set; }
    public string DataSpan { get; set; } = string.Empty;
    public int TotalTradingDays { get; set; }
    public int TotalUniverseStocks { get; set; }
    public int AvgEligibleStocksPerDay { get; set; }
    public bool UsedLongHistory1999 { get; set; }
    public int TotalEvaluationsCount { get; set; }
    public Nifty500RuleGaConfig Config { get; set; } = new();
    public Nifty500RuleGenome ChampionGenome { get; set; } = new();
    public decimal PlateauMedianFitness { get; set; }
    public decimal SeedConvergenceDistance { get; set; } // Lower = independent seeds agree (Section 16)
    public decimal TrainToTestSharpeGap { get; set; }

    public RuleBacktestMetrics ChainedOosMetrics { get; set; } = new();
    public string HoldoutPeriod { get; set; } = string.Empty;
    public RuleBacktestMetrics FinalHoldoutMetrics { get; set; } = new();
    public RuleBacktestMetrics DoubleCostStressMetrics { get; set; } = new();

    public List<BaselineComparisonItem> Baselines { get; set; } = new();
    public decimal RandomPortfolioMedianSharpe { get; set; }
    public decimal RandomPortfolioP95Sharpe { get; set; }
    public decimal GaPercentileVsRandom { get; set; }

    public PermutationNullTestResult? NullTest { get; set; }
    public List<RegimePerformanceBreakdown> RegimeBreakdown { get; set; } = new();
    public List<RollingSharpePoint> Rolling3YearEdgeDecay { get; set; } = new();
    public List<RuleWalkForwardWindowResult> WalkForwardWindows { get; set; } = new();
    public List<RuleGaTodayPick> TodayPortfolioPicks { get; set; } = new();

    public bool PassedValidationGates { get; set; }
    public string HonestVerdict { get; set; } = string.Empty;
    public List<string> Warnings { get; set; } = new();
}
