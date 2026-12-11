using IndianStockAnalyzer.Models;

namespace IndianStockAnalyzer.Services.Evolution;

/// <summary>
/// Deep Iterative Pattern Discovery & Multi-Window Walk-Forward Engine:
/// 1. Engineers 24 strictly pre-announcement multi-week institutional microstructure & Bhavcopy ticket-size features.
/// 2. Runs iterative Try -> Run -> Prune -> Refine rounds strictly on internal 3-fold Purged Expanding CV inside the
///    Discovery Block (never peeking at the Calibration Fold or Final Unseen Walk-Forward Holdout!).
/// 3. Trains Depth-2 & Depth-3 Monotonic Regularized GBDTs + Regularized Logistic + Blended Ensembles.
/// 4. Applies a Confidence Gate before locking ONE Champion model, calibrates on Dedicated Calibration Fold,
///    and verifies ONCE across 3 sequential Unseen Walk-Forward Windows + Human-Readable Pattern Validation.
/// </summary>
public static class SmartMoneyPatternDiscoveryEngine
{
    public const int DeepFeatureDim = 29;

    public static readonly string[] FeatureNames =
    {
        "EffectiveInstVolZ (80D)",
        "AvgTicketSizeZ (₹/Trade)",
        "AvgTicketTrend (10v40D)",
        "DeliveryPctZ (80D)",
        "DeliveryTrend (5v40D)",
        "DeliveryTrend (10v40D)",
        "CumDeliverySurge (5D)",
        "CumDeliverySurge (15D)",
        "Stealth Deliv-Price Div (15D)",
        "DeliveryQtySurge (1D log)",
        "ChurnRatio (VolZ - DelivZ)",
        "VCP Range Compression",
        "Amihud Absorption (10D)",
        "CMF (20D)",
        "CMF (40D)",
        "CLV Mean (5D)",
        "Accum Sessions Count (15D)",
        "Up/Down Vol Ratio (30D)",
        "OBV Slope",
        "Nifty Down-Day RS (30D)",
        "Down-Day Win Rate (20D)",
        "RS vs Nifty",
        "RS Acceleration (5v20D)",
        "Base Proximity & Liquidity",
        "Sector 60D RS vs Nifty",
        "Stage-2 Quiet Base (SMA20)",
        "Stock 60D RS vs Nifty",
        "PIT Fresh Inst Entry (-PriorQ)",
        "PIT Promoter Stability (QoQ)"
    };

    // Structural monotonicity: +1 on institutional delivery/ticket/sector/RS/fresh-entry/promoter-stability, -1 on HFT ChurnRatio
    public static readonly int[] MonotoneConstraints =
    {
        +1, +1, +1, +1, +1, +1, +1, +1, +1, +1, -1,
         0,  0,  0,  0,  0,  0,  0,  0,  0,  0,  0,  0,  0,
        +1,  0, +1, +1, +1
    };

    public sealed class DeepSample
    {
        public DateTime Date { get; init; }
        public string Symbol { get; init; } = string.Empty;
        public string LiquidityBucket { get; init; } = "Mid Liquidity";
        public string RegimeBucket { get; init; } = "Sideways / Transition";
        public double[] DeepFeatures { get; init; } = new double[DeepFeatureDim];
        public bool TargetLabel { get; init; }
        public double NetCostAdj10dReturnPct { get; init; }
        public double? NetCostAdj60dReturnPct { get; init; }
        public double? NetVsEwNifty50060dReturnPct { get; init; }
        public bool? Breakout60dHit { get; init; }
        public SmartMoneyDetectorService.BarFeature RawFeature { get; init; }
    }

    public sealed class MonotoneTreeNode
    {
        public bool IsLeaf { get; init; }
        public double LeafValue { get; init; }
        public int FeatureIndex { get; init; }
        public double Threshold { get; init; }
        public MonotoneTreeNode? Left { get; init; }
        public MonotoneTreeNode? Right { get; init; }

        public double Predict(double[] x)
        {
            var cur = this;
            while (!cur.IsLeaf)
                cur = x[cur.FeatureIndex] <= cur.Threshold ? cur.Left! : cur.Right!;
            return cur.LeafValue;
        }
    }

    public sealed class DeepMonotoneGbdt
    {
        public double BaseLogOdds { get; init; }
        public double LearningRate { get; init; } = 0.06;
        public List<MonotoneTreeNode> Trees { get; init; } = new();
        public double[] FeatureGainTotals { get; init; } = new double[DeepFeatureDim];

        public double PredictLogit(double[] x)
        {
            double z = BaseLogOdds;
            foreach (var t in Trees) z += LearningRate * t.Predict(x);
            return Math.Clamp(z, -8.0, 8.0);
        }
    }

    public sealed class DeepLogistic
    {
        public double Intercept { get; init; }
        public double[] Weights { get; init; } = new double[DeepFeatureDim];
        public int[] ActiveFeatures { get; init; } = Array.Empty<int>();

        public double PredictLogit(double[] x)
        {
            double z = Intercept;
            for (int k = 0; k < ActiveFeatures.Length; k++)
            {
                int f = ActiveFeatures[k];
                z += Weights[f] * x[f];
            }
            return Math.Clamp(z, -8.0, 8.0);
        }
    }

    public sealed class LockedDeepChampion
    {
        public string ModelName { get; init; } = string.Empty;
        public DeepLogistic? LogisticPart { get; init; }
        public DeepMonotoneGbdt? GbdtPart { get; init; }
        public double GbdtBlendWeight { get; init; } // 0 = pure logistic, 1 = pure GBDT, 0.5 = 50/50 ensemble
        public SmartMoneyModelingEngine.Calibrator Calibrator { get; init; } = new();

        public double PredictRawLogit(double[] x)
        {
            if (GbdtPart != null && LogisticPart != null)
                return (1.0 - GbdtBlendWeight) * LogisticPart.PredictLogit(x) + GbdtBlendWeight * GbdtPart.PredictLogit(x);
            if (GbdtPart != null) return GbdtPart.PredictLogit(x);
            if (LogisticPart != null) return LogisticPart.PredictLogit(x);
            return 0.0;
        }

        public double PredictCalibratedProb(double[] x) => Calibrator.CalibrateLogit(PredictRawLogit(x));
    }

    public static double[] ExtractDeepFeatureVector(SmartMoneyDetectorService.BarFeature f)
    {
        double delivQtyLog = f.DeliveryQtySurgeRatio.HasValue
            ? Math.Clamp(Math.Log(Math.Max(0.25, f.DeliveryQtySurgeRatio.Value)) * 2.0, -3.0, 4.0)
            : 0.0;
        double cum5Log = Math.Clamp(Math.Log(Math.Max(0.25, f.CumDeliverySurge5d)) * 2.0, -3.0, 4.0);
        double cum15Log = Math.Clamp(Math.Log(Math.Max(0.25, f.CumDeliverySurge15d)) * 2.2, -3.0, 4.0);
        double ticketTrendLog = Math.Clamp(Math.Log(Math.Max(0.4, f.AvgTicketSizeTrend10v40)) * 3.0, -3.0, 3.0);
        double vcpTight = Math.Clamp((1.0 - f.RangeCompressionRatio) * 3.0, -2.5, 2.5);
        double proxAndLiq = Math.Clamp((20.0 - f.DistFrom250dHighPct) / 15.0 + Math.Log10(Math.Max(1.0, f.MedianDailyTurnoverCr)) * 0.4 - 0.8, -3.0, 3.0);
        double secRs60 = Math.Clamp(f.SectorRs60dPct / 8.0, -3.0, 3.0);
        double stage2Quiet = f.IsStage2Uptrend
            ? (f.ExtFromSma20Pct >= -5.0 && f.ExtFromSma20Pct <= 6.0 ? 1.4 : (f.ExtFromSma20Pct > 10.0 ? -0.4 : 0.4))
            : -1.2;
        double stockRs60 = Math.Clamp(f.Rs60dVsNiftyPct / 15.0, -3.0, 3.0);
        // Fresh/Early Institutional Entry: strictly causal PIT filing (<= barDate).
        // PriorQ <= 0% (not yet crowded!) scores POSITIVE; already-reported +1%..+3% jump scores NEGATIVE!
        double freshInstEntry = f.HasPriorPublishedShareholding
            ? Math.Clamp(-f.PriorPublishedInstQoQDelta / 1.5, -2.5, 2.5)
            : 0.0;
        // Promoter Stability: steady/buying >= -0.1% is constructive; promoter dumping < -1.0% is strongly penalized!
        double promStability = f.PriorPublishedPromoterQoQDelta.HasValue
            ? (f.PriorPublishedPromoterQoQDelta.Value <= -1.0 ? -2.2
                : f.PriorPublishedPromoterQoQDelta.Value >= -0.1 ? 0.6
                : Math.Clamp(f.PriorPublishedPromoterQoQDelta.Value * 1.5, -2.0, 1.5))
            : 0.0;

        return new[]
        {
            Math.Clamp(f.EffectiveInstVolZScore, -3.5, 3.5),          // 0
            Math.Clamp(f.AvgTicketSizeZScore ?? 0.0, -3.5, 3.5),      // 1
            ticketTrendLog,                                           // 2
            Math.Clamp(f.DeliveryPctZScore ?? 0.0, -4.0, 4.0),        // 3
            Math.Clamp(f.DeliveryTrend5v40 / 8.0, -3.5, 3.5),         // 4
            Math.Clamp(f.DeliveryTrend10v40 / 8.0, -3.5, 3.5),        // 5
            cum5Log,                                                  // 6
            cum15Log,                                                 // 7
            Math.Clamp(f.DeliveryPriceDivergence15d, -2.0, 4.0),      // 8
            delivQtyLog,                                              // 9
            Math.Clamp(f.ChurnRatio, -4.0, 6.0),                      // 10 (-1 monotone)
            vcpTight,                                                 // 11
            Math.Clamp(f.AmihudAbsorption10d, -3.0, 3.0),             // 12
            Math.Clamp(f.Cmf20 * 3.0, -3.0, 3.0),                     // 13
            Math.Clamp(f.Cmf40 * 3.0, -3.0, 3.0),                     // 14
            Math.Clamp((f.ClvMean5d - 0.50) * 4.0, -2.5, 2.5),        // 15
            Math.Clamp((f.AccumDaysCount15d - 2.0) / 2.5, -2.0, 3.5), // 16
            Math.Clamp((f.UpDownVolRatio - 1.10) * 1.6, -2.5, 3.0),   // 17
            Math.Clamp(f.ObvSlope * 2.0, -3.0, 3.0),                  // 18
            Math.Clamp(f.DownDayRsPct / 1.5, -3.0, 3.0),              // 19
            Math.Clamp((f.DownDayWinRate20d - 0.50) * 4.0, -2.5, 2.5),// 20
            Math.Clamp(f.RsVsNiftyPct / 5.0, -3.0, 3.0),              // 21
            Math.Clamp(f.RsSlope5v20 / 4.0, -3.0, 3.0),               // 22
            proxAndLiq,                                               // 23
            secRs60,                                                  // 24 (+1 monotone)
            stage2Quiet,                                              // 25
            stockRs60,                                                // 26 (+1 monotone)
            freshInstEntry,                                           // 27 (+1 monotone)
            promStability                                             // 28 (+1 monotone)
        };
    }

    public static List<string> MatchLivePatterns(
        SmartMoneyDetectorService.BarFeature delivRef,
        SmartMoneyDetectorService.BarFeature cur)
    {
        var matched = new List<string>();
        foreach (var p in PatternArchetypes)
        {
            if (p.Matcher(delivRef, cur))
                matched.Add(p.Name);
        }
        return matched;
    }

    private sealed record PatternArchetype(
        string Name,
        string Description,
        Func<SmartMoneyDetectorService.BarFeature, SmartMoneyDetectorService.BarFeature, bool> Matcher);

    private static readonly PatternArchetype[] PatternArchetypes =
    {
        new(
            "Quiet Pre-Breakout Sector Leader",
            "Stage-2 + Quiet Base (SMA20 ext -5%..+6%) + Sector 60D RS > +3% + Fresh Inst (PriorQ <= 0%) + Promoter Steady + Multi-Wk Deliv",
            (d, c) => c.IsStage2Uptrend && c.ExtFromSma20Pct >= -5.0 && c.ExtFromSma20Pct <= 6.0 && c.SectorRs60dPct > 3.0
                      && c.HasPriorPublishedShareholding && c.PriorPublishedInstQoQDelta <= 0.0
                      && (!c.PriorPublishedPromoterQoQDelta.HasValue || c.PriorPublishedPromoterQoQDelta.Value >= -0.1)
                      && (d.CumDeliverySurge15d >= 1.15 || d.DeliveryTrend10v40 >= 3.0) && d.ChurnRatio <= 1.2),
        new(
            "Stealth 15D Delivery Base",
            "15D Cum Delivery >= 1.25x + 10v40D Deliv% >= +3pp + VCP ATR5/20 <= 0.88 + Churn <= 1.2",
            (d, c) => d.CumDeliverySurge15d >= 1.25 && d.DeliveryTrend10v40 >= 3.0 && c.RangeCompressionRatio <= 0.88 && d.ChurnRatio <= 1.2),
        new(
            "Institutional Ticket-Size Surge",
            "Avg ₹/Trade z >= +0.8 + 10v40D Ticket >= 1.10x + Deliv% z >= +0.2 + 5D CLV >= 0.54",
            (d, c) => (d.AvgTicketSizeZScore ?? -9) >= 0.8 && d.AvgTicketSizeTrend10v40 >= 1.10 && (d.DeliveryPctZScore ?? -9) >= 0.2 && c.ClvMean5d >= 0.54),
        new(
            "Stealth Delivery-Price Divergence",
            "15D Deliv-Price Divergence >= 0.65 (high delivery in tight base) + 15D Cum Deliv >= 1.25x + Low Amihud impact",
            (d, c) => d.DeliveryPriceDivergence15d >= 0.65 && d.CumDeliverySurge15d >= 1.25 && c.AmihudAbsorption10d >= 0.2),
        new(
            "Down-Day Institutional Support",
            "Beat Nifty on >= 65% of red days (20D) + Down-Day RS >= +0.5% + Deliv% z >= 0 + CMF40 > 0.04",
            (d, c) => c.DownDayWinRate20d >= 0.65 && c.DownDayRsPct >= 0.5 && (d.DeliveryPctZScore ?? -9) >= 0.0 && c.Cmf40 >= 0.04),
        new(
            "Multi-Week Absorption Cluster",
            ">= 4 constructive accum bars in 15D + EffInstVol z >= +0.6 + 30D Up/Dn Vol >= 1.25x + Churn <= 1.2",
            (d, c) => c.AccumDaysCount15d >= 4 && d.EffectiveInstVolZScore >= 0.6 && c.UpDownVolRatio >= 1.25 && d.ChurnRatio <= 1.2),
        new(
            "VCP Volatility Coil + Delivery Drift",
            "Tight VCP coil (ATR5/20 <= 0.78) + 5v40D Deliv% >= +3.5pp + Within 18% of 52W high",
            (d, c) => c.RangeCompressionRatio <= 0.78 && d.DeliveryTrend5v40 >= 3.5 && c.DistFrom250dHighPct <= 18.0 && c.ClvMean5d >= 0.52),
        new(
            "Large/Liquid Stealth Wave",
            "Large/Liquid (>= ₹50 Cr/day) + 5D Cum Deliv >= 1.30x + Avg Ticket z >= +0.4 + Down-Day RS >= +0.2%",
            (d, c) => c.MedianDailyTurnoverCr >= 50.0 && d.CumDeliverySurge5d >= 1.30 && (d.AvgTicketSizeZScore ?? 0) >= 0.4 && c.DownDayRsPct >= 0.2 && d.ChurnRatio <= 1.2)
    };

    private sealed record CandidateConfig(
        string Name,
        int[] FeatureIndices,
        bool UseLogistic,
        bool UseGbdt,
        double GbdtBlend,
        int MaxDepth,
        int NumTrees,
        double LearningRate,
        double L2Lambda,
        string SpecLabel);

    /// <summary>
    /// Executes the full Iterative Discovery Loop (strictly inside Discovery Block CV) -> Confidence Gate ->
    /// Dedicated Calibration Fold -> Locked Multi-Window Unseen Walk-Forward Verification.
    /// </summary>
    public static (DeepPatternDiscoveryReport Report, LockedDeepChampion Champion, SmartMoneyModelMetrics FinalTestMetrics, List<double> FinalTestProbs)
        RunIterativeDiscoveryAndWalkForward(
            List<DeepSample> discoverySamples,
            List<DeepSample> calSamples,
            List<DeepSample> testSamples,
            CancellationToken ct = default)
    {
        var report = new DeepPatternDiscoveryReport { TotalFeaturesEngineered = DeepFeatureDim };
        if (discoverySamples.Count < 80 || calSamples.Count < 25 || testSamples.Count < 25)
        {
            report.ConfidenceGateSummary = "Insufficient multi-year samples for iterative deep discovery.";
            return (report, new LockedDeepChampion { ModelName = "Insufficient Data" }, new SmartMoneyModelMetrics(), new List<double>());
        }

        // Build 3 chronological Purged Expanding CV folds strictly inside discoverySamples (75d embargo for 60D horizon)
        var cvFolds = BuildInternalPurgedCvFolds(discoverySamples, numFolds: 3, embargoDays: 75);
        int[] allFeatures = Enumerable.Range(0, DeepFeatureDim).ToArray();

        // Round 0: Univariate signal ranking strictly on Discovery Block (for principled feature pruning)
        var rankedFeatures = RankFeaturesByUnivariateDiscoverySignal(discoverySamples);
        int[] top16 = rankedFeatures.Take(16).ToArray();
        int[] top12 = rankedFeatures.Take(12).ToArray();
        int[] top8 = rankedFeatures.Take(8).ToArray();

        // Iterative hypothesis queue: Round 1 (Baseline) -> Pruned -> Depth-2 GBDT -> Depth-3 GBDT -> Ensembles
        var roundsPlan = new List<CandidateConfig>
        {
            new($"R1: All-{DeepFeatureDim} Logistic Baseline", allFeatures, true, false, 0.0, 0, 0, 0.0, 12.0, $"Logistic({DeepFeatureDim}f, L2=12)"),
            new("R2: Top-12 Pruned Logistic", top12, true, false, 0.0, 0, 0, 0.0, 10.0, "Logistic(12f, L2=10)"),
            new("R3: Top-16 Depth-2 Monotonic GBDT", top16, false, true, 1.0, 2, 24, 0.07, 16.0, "GBDT(16f, d=2, t=24, lr=0.07)"),
            new($"R4: All-{DeepFeatureDim} Depth-3 Monotonic GBDT", allFeatures, false, true, 1.0, 3, 28, 0.06, 22.0, $"GBDT({DeepFeatureDim}f, d=3, t=28, lr=0.06)"),
            new("R5: Top-16 Depth-3 High-Reg GBDT", top16, false, true, 1.0, 3, 32, 0.05, 28.0, "GBDT(16f, d=3, t=32, lr=0.05)"),
            new("R6: Top-12 Depth-3 Stealth Ensemble", top12, true, true, 0.55, 3, 28, 0.06, 22.0, "Ensemble(45% Log + 55% d=3 GBDT, 12f)"),
            new($"R7: All-{DeepFeatureDim} Deep Pattern Ensemble", allFeatures, true, true, 0.60, 3, 32, 0.05, 24.0, $"Ensemble(40% Log + 60% d=3 GBDT, {DeepFeatureDim}f)")
        };

        CandidateConfig bestConfig = roundsPlan[0];
        double bestCvComposite = double.NegativeInfinity;
        double round1CvComposite = 0.0;
        double bestCvLift = 1.0;
        double bestCvBrierSkill = 0.0;
        int convergenceRound = 1;
        int roundNum = 0;

        foreach (var cfg in roundsPlan)
        {
            ct.ThrowIfCancellationRequested();
            roundNum++;
            var (cvLift, cvP5, cvBrier, cvBrierSkill, cvNet10) = EvaluateConfigOnInternalCv(cvFolds, cfg);
            double composite = ComputeDiscoveryCompositeScore(cvLift, cvP5, cvBrierSkill, cvNet10);
            if (roundNum == 1) round1CvComposite = composite;

            bool isChamp = composite > bestCvComposite + 0.05;
            if (isChamp)
            {
                bestCvComposite = composite;
                bestConfig = cfg;
                bestCvLift = cvLift;
                bestCvBrierSkill = cvBrierSkill;
                convergenceRound = roundNum;
            }

            report.DiscoveryRounds.Add(new IterativeDiscoveryRoundRecord
            {
                RoundNumber = roundNum,
                HypothesisName = cfg.Name,
                FeaturesUsedCount = cfg.FeatureIndices.Length,
                ModelSpec = cfg.SpecLabel,
                CvLiftOverBaseRate = Math.Round((decimal)cvLift, 2),
                CvPrecisionAtTop5Pct = Math.Round((decimal)cvP5, 1),
                CvBrierScore = Math.Round((decimal)cvBrier, 4),
                CvNetCostAdj10dReturnPct = Math.Round((decimal)cvNet10, 2),
                BecameNewChampion = isChamp
            });
        }

        // Round 8 & 9: Local Iterative Refinement around the winning champion (shrinkage + feature refinement)
        var refinements = new List<CandidateConfig>
        {
            bestConfig with
            {
                Name = $"R8: Refine Champion (Tighter Reg + Top-{(bestConfig.FeatureIndices.Length > 12 ? 12 : 8)})",
                FeatureIndices = bestConfig.FeatureIndices.Length > 12 ? top12 : top8,
                L2Lambda = bestConfig.L2Lambda * 1.4,
                LearningRate = Math.Max(0.035, bestConfig.LearningRate * 0.85),
                SpecLabel = $"{bestConfig.SpecLabel} [Tighter L2]"
            },
            bestConfig with
            {
                Name = "R9: Refine Champion (Deeper Trees / Lower LR)",
                UseGbdt = true,
                GbdtBlend = bestConfig.UseLogistic ? 0.50 : 1.0,
                MaxDepth = 3,
                NumTrees = Math.Max(34, bestConfig.NumTrees + 6),
                LearningRate = 0.045,
                L2Lambda = Math.Max(26.0, bestConfig.L2Lambda * 1.2),
                SpecLabel = $"Refined d=3 t={Math.Max(34, bestConfig.NumTrees + 6)} lr=0.045"
            }
        };

        foreach (var rCfg in refinements)
        {
            ct.ThrowIfCancellationRequested();
            roundNum++;
            var (cvLift, cvP5, cvBrier, cvBrierSkill, cvNet10) = EvaluateConfigOnInternalCv(cvFolds, rCfg);
            double composite = ComputeDiscoveryCompositeScore(cvLift, cvP5, cvBrierSkill, cvNet10);
            bool isChamp = composite > bestCvComposite + 0.05;
            if (isChamp)
            {
                bestCvComposite = composite;
                bestConfig = rCfg;
                bestCvLift = cvLift;
                bestCvBrierSkill = cvBrierSkill;
                convergenceRound = roundNum;
            }
            report.DiscoveryRounds.Add(new IterativeDiscoveryRoundRecord
            {
                RoundNumber = roundNum,
                HypothesisName = rCfg.Name,
                FeaturesUsedCount = rCfg.FeatureIndices.Length,
                ModelSpec = rCfg.SpecLabel,
                CvLiftOverBaseRate = Math.Round((decimal)cvLift, 2),
                CvPrecisionAtTop5Pct = Math.Round((decimal)cvP5, 1),
                CvBrierScore = Math.Round((decimal)cvBrier, 4),
                CvNetCostAdj10dReturnPct = Math.Round((decimal)cvNet10, 2),
                BecameNewChampion = isChamp
            });
        }

        // Confidence Gate: verify discovery beat baseline or cleared CV Lift & Brier thresholds before walking forward!
        bool gatePassed = bestCvLift >= 1.15 && bestCvBrierSkill > 0.0;
        report.TotalDiscoveryRoundsRun = roundNum;
        report.ConvergenceRound = convergenceRound;
        report.SelectedFeatureCount = bestConfig.FeatureIndices.Length;
        report.ChampionConfigSummary = $"{bestConfig.Name} ({bestConfig.SpecLabel})";
        report.ConfidenceGatePassed = gatePassed;
        report.ConfidenceGateSummary = gatePassed
            ? $"CONFIDENCE GATE PASSED (Round {convergenceRound}/{roundNum}): Internal 3-fold Purged CV Lift {bestCvLift:F2}x, Brier Skill +{bestCvBrierSkill:F1}% (Composite {bestCvComposite:F1} vs R1 {round1CvComposite:F1}) — locked for Unseen Walk-Forward."
            : $"CONFIDENCE GATE CAUTION: Internal CV Lift {bestCvLift:F2}x, Brier Skill {bestCvBrierSkill:+0.0;-0.0}% — walking forward in hypothesis-only mode.";

        // Fit the SINGLE LOCKED CHAMPION on full discoverySamples, calibrate strictly on Dedicated Calibration Fold
        var champion = FitLockedChampion(discoverySamples, calSamples, bestConfig);

        // Extract top feature importances from the locked champion
        report.TopFeatures = ExtractFeatureImportances(champion, bestConfig.FeatureIndices);

        // Evaluate ONCE across 3 sequential Unseen Walk-Forward Windows on testSamples
        var testProbs = testSamples.Select(s => champion.PredictCalibratedProb(s.DeepFeatures)).ToList();
        var fullTestMetrics = EvaluateDeepSamples(champion.ModelName, testSamples, testProbs);
        report.WalkForwardWindows = EvaluateSequentialWalkForwardWindows(testSamples, testProbs, numWindows: 3);

        // Discover & Validate Human-Readable Institutional Pattern Archetypes (Discovery -> Unseen Walk-Forward)
        report.DiscoveredPatterns = MineAndValidatePatternArchetypes(discoverySamples, testSamples);

        return (report, champion, fullTestMetrics, testProbs);
    }

    private static List<(List<DeepSample> Train, List<DeepSample> Val)> BuildInternalPurgedCvFolds(
        List<DeepSample> ordered, int numFolds, int embargoDays)
    {
        var folds = new List<(List<DeepSample>, List<DeepSample>)>();
        int n = ordered.Count;
        if (n < 60) return folds;

        // Expanding chronological splits: [0..45% -> 45..63%], [0..63% -> 63..81%], [0..81% -> 81..100%]
        double[] cuts = { 0.45, 0.63, 0.81, 1.00 };
        for (int f = 0; f < numFolds; f++)
        {
            int valStartIdx = (int)(n * cuts[f]);
            int valEndIdx = (int)(n * cuts[f + 1]);
            if (valStartIdx < 25 || valEndIdx - valStartIdx < 15) continue;

            DateTime valStartDate = ordered[valStartIdx].Date;
            DateTime trainCutoff = valStartDate.AddDays(-embargoDays);

            var tr = ordered.Take(valStartIdx).Where(s => s.Date <= trainCutoff).ToList();
            var va = ordered.Skip(valStartIdx).Take(valEndIdx - valStartIdx).ToList();
            if (tr.Count >= 25 && va.Count >= 15)
                folds.Add((tr, va));
        }
        return folds;
    }

    private static int[] RankFeaturesByUnivariateDiscoverySignal(List<DeepSample> discovery)
    {
        int n = discovery.Count;
        int posCnt = discovery.Count(s => s.TargetLabel);
        int negCnt = Math.Max(1, n - posCnt);
        if (posCnt < 5) return Enumerable.Range(0, DeepFeatureDim).ToArray();

        var scores = new (int Idx, double Score)[DeepFeatureDim];
        for (int f = 0; f < DeepFeatureDim; f++)
        {
            double posSum = 0.0, negSum = 0.0, allSum = 0.0, allSq = 0.0;
            foreach (var s in discovery)
            {
                double v = s.DeepFeatures[f];
                allSum += v;
                allSq += v * v;
                if (s.TargetLabel) posSum += v;
                else negSum += v;
            }
            double mean = allSum / n;
            double std = Math.Sqrt(Math.Max(1e-6, (allSq / n) - mean * mean));
            double diff = (posSum / posCnt - negSum / negCnt) / std;

            // Respect monotonic sign direction when ranking
            int mc = MonotoneConstraints[f];
            double effectiveSignal = mc > 0 ? Math.Max(0.0, diff)
                : mc < 0 ? Math.Max(0.0, -diff)
                : Math.Abs(diff);
            scores[f] = (f, effectiveSignal);
        }

        return scores.OrderByDescending(x => x.Score).Select(x => x.Idx).ToArray();
    }

    private static (double Lift, double P5, double Brier, double BrierSkill, double Net10)
        EvaluateConfigOnInternalCv(List<(List<DeepSample> Train, List<DeepSample> Val)> folds, CandidateConfig cfg)
    {
        if (folds.Count == 0) return (1.0, 0.0, 0.25, 0.0, 0.0);

        double sumLift = 0, sumP5 = 0, sumBrier = 0, sumSkill = 0, sumNet10 = 0;
        int valid = 0;

        foreach (var (tr, va) in folds)
        {
            // Light internal split for Platt calibration on tail 20% of tr
            int split = Math.Max(20, (int)(tr.Count * 0.80));
            var subTr = tr.Take(split).ToList();
            var subCal = tr.Skip(split).ToList();
            if (subCal.Count < 10) subCal = subTr;

            var model = FitLockedChampion(subTr, subCal, cfg);
            var probs = va.Select(s => model.PredictCalibratedProb(s.DeepFeatures)).ToList();
            var m = EvaluateDeepSamples(cfg.Name, va, probs);
            sumLift += (double)m.LiftOverBaseRate;
            sumP5 += (double)m.PrecisionAtTop5PerDayPct;
            sumBrier += (double)m.BrierScore;
            sumSkill += (double)m.BrierSkillVsBaseRatePct;
            sumNet10 += m.NetVsEwNifty500Avg60dReturnPct != 0m ? (double)m.NetVsEwNifty500Avg60dReturnPct : (double)m.NetCostAdjAvg10dReturnPct;
            valid++;
        }

        if (valid == 0) return (1.0, 0.0, 0.25, 0.0, 0.0);
        return (sumLift / valid, sumP5 / valid, sumBrier / valid, sumSkill / valid, sumNet10 / valid);
    }

    private static double ComputeDiscoveryCompositeScore(double lift, double p5Pct, double brierSkillPct, double net10Pct)
        => (brierSkillPct * 2.5) + (lift * 14.0) + (p5Pct * 0.65) + Math.Clamp(net10Pct * 6.0, -8.0, 12.0);

    private static LockedDeepChampion FitLockedChampion(
        List<DeepSample> train,
        List<DeepSample> cal,
        CandidateConfig cfg)
    {
        var X = train.Select(s => s.DeepFeatures).ToList();
        var y = train.Select(s => s.TargetLabel).ToList();

        DeepLogistic? logPart = cfg.UseLogistic
            ? FitDeepLogistic(X, y, cfg.FeatureIndices, cfg.L2Lambda)
            : null;
        DeepMonotoneGbdt? gbdtPart = cfg.UseGbdt
            ? FitDeepMonotoneGbdt(X, y, cfg.FeatureIndices, cfg.MaxDepth, cfg.NumTrees, cfg.LearningRate, cfg.L2Lambda)
            : null;

        var pre = new LockedDeepChampion
        {
            ModelName = $"Deep Discovery Champion: {cfg.Name}",
            LogisticPart = logPart,
            GbdtPart = gbdtPart,
            GbdtBlendWeight = cfg.GbdtBlend
        };

        var calLogits = cal.Select(s => pre.PredictRawLogit(s.DeepFeatures)).ToList();
        var calY = cal.Select(s => s.TargetLabel).ToList();
        var calibrator = SmartMoneyModelingEngine.FitPlattAndIsotonicCalibrator(calLogits, calY);

        return new LockedDeepChampion
        {
            ModelName = pre.ModelName,
            LogisticPart = logPart,
            GbdtPart = gbdtPart,
            GbdtBlendWeight = cfg.GbdtBlend,
            Calibrator = calibrator
        };
    }

    private static DeepLogistic FitDeepLogistic(
        IReadOnlyList<double[]> X,
        IReadOnlyList<bool> y,
        int[] activeFeatures,
        double l2Lambda)
    {
        int n = X.Count;
        int m = activeFeatures.Length;
        if (n < 15 || m == 0) return new DeepLogistic { ActiveFeatures = activeFeatures };

        int p = m + 1;
        var beta = new double[p];
        double baseRate = Math.Clamp(y.Count(v => v) / (double)n, 0.03, 0.97);
        beta[0] = Math.Log(baseRate / (1.0 - baseRate));

        for (int iter = 0; iter < 14; iter++)
        {
            var grad = new double[p];
            var hess = new double[p, p];

            for (int i = 0; i < n; i++)
            {
                var xi = X[i];
                double z = beta[0];
                for (int a = 0; a < m; a++) z += beta[a + 1] * xi[activeFeatures[a]];
                double prob = Sigmoid(Math.Clamp(z, -10.0, 10.0));
                double diff = (y[i] ? 1.0 : 0.0) - prob;
                double w = Math.Max(1e-4, prob * (1.0 - prob));

                grad[0] += diff;
                hess[0, 0] += w;
                for (int a = 0; a < m; a++)
                {
                    double xa = xi[activeFeatures[a]];
                    grad[a + 1] += diff * xa;
                    hess[0, a + 1] += w * xa;
                    hess[a + 1, 0] += w * xa;
                    for (int b = a; b < m; b++)
                    {
                        double hab = w * xa * xi[activeFeatures[b]];
                        hess[a + 1, b + 1] += hab;
                        if (b != a) hess[b + 1, a + 1] += hab;
                    }
                }
            }

            hess[0, 0] += 0.25;
            for (int a = 1; a < p; a++)
            {
                grad[a] -= l2Lambda * beta[a];
                hess[a, a] += l2Lambda;
            }

            if (!SolveLinearSystem(hess, grad, out var step)) break;
            double maxStep = 0.0;
            for (int a = 0; a < p; a++)
            {
                double s = Math.Clamp(step[a], -1.2, 1.2);
                beta[a] += s;
                if (a >= 1)
                {
                    int mc = MonotoneConstraints[activeFeatures[a - 1]];
                    if (mc > 0 && beta[a] < 0.0) beta[a] = 0.0;
                    else if (mc < 0 && beta[a] > 0.0) beta[a] = 0.0;
                }
                maxStep = Math.Max(maxStep, Math.Abs(s));
            }
            if (maxStep < 1e-4) break;
        }

        var weights = new double[DeepFeatureDim];
        for (int a = 0; a < m; a++)
        {
            int f = activeFeatures[a];
            double w = Math.Clamp(beta[a + 1], -2.5, 2.5);
            if (MonotoneConstraints[f] > 0) w = Math.Max(0.0, w);
            else if (MonotoneConstraints[f] < 0) w = Math.Min(0.0, w);
            weights[f] = w;
        }

        return new DeepLogistic
        {
            Intercept = Math.Clamp(beta[0], -4.5, 4.5),
            Weights = weights,
            ActiveFeatures = activeFeatures
        };
    }

    /// <summary>
    /// Depth-2 / Depth-3 Monotonic Regularized Gradient Boosted Decision Trees using quantile thresholds.
    /// Enforces exact XGBoost/LightGBM parent-child monotonic bounds at every node!
    /// </summary>
    public static DeepMonotoneGbdt FitDeepMonotoneGbdt(
        IReadOnlyList<double[]> X,
        IReadOnlyList<bool> y,
        int[] activeFeatures,
        int maxDepth = 3,
        int numTrees = 28,
        double learningRate = 0.06,
        double l2Lambda = 22.0,
        double minChildHessian = 10.0)
    {
        int n = X.Count;
        var gainTotals = new double[DeepFeatureDim];
        if (n < 30 || activeFeatures.Length == 0)
            return new DeepMonotoneGbdt { FeatureGainTotals = gainTotals };

        double baseRate = Math.Clamp(y.Count(v => v) / (double)n, 0.03, 0.97);
        double baseLogOdds = Math.Log(baseRate / (1.0 - baseRate));
        var preds = new double[n];
        Array.Fill(preds, baseLogOdds);

        // Precompute 6 quantile thresholds per active feature for fast split evaluation
        var thresholds = new double[DeepFeatureDim][];
        foreach (int f in activeFeatures)
        {
            var col = new double[n];
            for (int i = 0; i < n; i++) col[i] = X[i][f];
            Array.Sort(col);
            thresholds[f] = new[]
            {
                col[(int)(n * 0.14)],
                col[(int)(n * 0.28)],
                col[(int)(n * 0.43)],
                col[(int)(n * 0.57)],
                col[(int)(n * 0.72)],
                col[(int)(n * 0.86)]
            };
        }

        var g = new double[n];
        var h = new double[n];
        var allIdx = Enumerable.Range(0, n).ToList();
        var trees = new List<MonotoneTreeNode>(numTrees);

        for (int t = 0; t < numTrees; t++)
        {
            for (int i = 0; i < n; i++)
            {
                double p = Sigmoid(Math.Clamp(preds[i], -8.0, 8.0));
                g[i] = p - (y[i] ? 1.0 : 0.0);
                h[i] = Math.Max(1e-4, p * (1.0 - p));
            }

            var root = BuildMonotoneNode(
                X, allIdx, g, h, activeFeatures, thresholds,
                depth: 0, maxDepth: Math.Clamp(maxDepth, 1, 3),
                lambda: l2Lambda, minChildH: minChildHessian,
                minBound: -1.8, maxBound: 1.8, gainTotals: gainTotals);

            if (root.IsLeaf) break;
            trees.Add(root);
            for (int i = 0; i < n; i++)
                preds[i] += learningRate * root.Predict(X[i]);
        }

        return new DeepMonotoneGbdt
        {
            BaseLogOdds = baseLogOdds,
            LearningRate = learningRate,
            Trees = trees,
            FeatureGainTotals = gainTotals
        };
    }

    private static MonotoneTreeNode BuildMonotoneNode(
        IReadOnlyList<double[]> X,
        List<int> indices,
        double[] g,
        double[] h,
        int[] activeFeatures,
        double[][] thresholds,
        int depth,
        int maxDepth,
        double lambda,
        double minChildH,
        double minBound,
        double maxBound,
        double[] gainTotals)
    {
        double sumG = 0.0, sumH = 0.0;
        foreach (int i in indices) { sumG += g[i]; sumH += h[i]; }
        double leafW = Math.Clamp(-sumG / (sumH + lambda), minBound, maxBound);

        if (depth >= maxDepth || indices.Count < 24 || sumH < minChildH * 2.0)
            return new MonotoneTreeNode { IsLeaf = true, LeafValue = leafW };

        double parentScore = (sumG * sumG) / (sumH + lambda);
        int bestF = -1;
        double bestThr = 0.0;
        double bestGain = 1e-4;
        double bestWL = 0.0, bestWR = 0.0;

        foreach (int f in activeFeatures)
        {
            int mono = MonotoneConstraints[f];
            var thrs = thresholds[f];
            for (int k = 0; k < thrs.Length; k++)
            {
                double thr = thrs[k];
                double lg = 0.0, lh = 0.0;
                foreach (int i in indices)
                {
                    if (X[i][f] <= thr) { lg += g[i]; lh += h[i]; }
                }
                double rg = sumG - lg;
                double rh = sumH - lh;
                if (lh < minChildH || rh < minChildH) continue;

                double wL = Math.Clamp(-lg / (lh + lambda), minBound, maxBound);
                double wR = Math.Clamp(-rg / (rh + lambda), minBound, maxBound);
                if (mono > 0 && wL > wR + 1e-9) continue;
                if (mono < 0 && wL < wR - 1e-9) continue;

                double gain = 0.5 * ((lg * lg) / (lh + lambda) + (rg * rg) / (rh + lambda) - parentScore);
                if (gain > bestGain)
                {
                    bestGain = gain;
                    bestF = f;
                    bestThr = thr;
                    bestWL = wL;
                    bestWR = wR;
                }
            }
        }

        if (bestF < 0)
            return new MonotoneTreeNode { IsLeaf = true, LeafValue = leafW };

        gainTotals[bestF] += bestGain;

        var leftIdx = new List<int>(indices.Count / 2);
        var rightIdx = new List<int>(indices.Count / 2);
        foreach (int i in indices)
        {
            if (X[i][bestF] <= bestThr) leftIdx.Add(i);
            else rightIdx.Add(i);
        }

        int splitMono = MonotoneConstraints[bestF];
        double mid = 0.5 * (bestWL + bestWR);
        double leftMin = splitMono < 0 ? Math.Max(minBound, mid) : minBound;
        double leftMax = splitMono > 0 ? Math.Min(maxBound, mid) : maxBound;
        double rightMin = splitMono > 0 ? Math.Max(minBound, mid) : minBound;
        double rightMax = splitMono < 0 ? Math.Min(maxBound, mid) : maxBound;

        var leftChild = BuildMonotoneNode(X, leftIdx, g, h, activeFeatures, thresholds, depth + 1, maxDepth, lambda, minChildH, leftMin, leftMax, gainTotals);
        var rightChild = BuildMonotoneNode(X, rightIdx, g, h, activeFeatures, thresholds, depth + 1, maxDepth, lambda, minChildH, rightMin, rightMax, gainTotals);

        return new MonotoneTreeNode
        {
            IsLeaf = false,
            FeatureIndex = bestF,
            Threshold = bestThr,
            Left = leftChild,
            Right = rightChild
        };
    }

    private static List<SmartMoneyFeatureImportance> ExtractFeatureImportances(LockedDeepChampion champ, int[] activeFeatures)
    {
        var raw = new double[DeepFeatureDim];
        if (champ.GbdtPart != null)
        {
            double gSum = champ.GbdtPart.FeatureGainTotals.Sum();
            if (gSum > 1e-9)
                for (int f = 0; f < DeepFeatureDim; f++)
                    raw[f] += champ.GbdtBlendWeight * (champ.GbdtPart.FeatureGainTotals[f] / gSum);
        }
        if (champ.LogisticPart != null)
        {
            double wSum = activeFeatures.Sum(f => Math.Abs(champ.LogisticPart.Weights[f]));
            if (wSum > 1e-9)
                foreach (int f in activeFeatures)
                    raw[f] += (1.0 - champ.GbdtBlendWeight) * (Math.Abs(champ.LogisticPart.Weights[f]) / wSum);
        }

        double total = raw.Sum();
        if (total <= 1e-9) return new List<SmartMoneyFeatureImportance>();

        return Enumerable.Range(0, DeepFeatureDim)
            .Where(f => raw[f] > 1e-6)
            .OrderByDescending(f => raw[f])
            .Take(10)
            .Select(f =>
            {
                string dir = MonotoneConstraints[f] > 0 ? "+"
                    : MonotoneConstraints[f] < 0 ? "-"
                    : (champ.LogisticPart != null && champ.LogisticPart.Weights[f] < 0 ? "-" : "+");
                return new SmartMoneyFeatureImportance
                {
                    FeatureName = FeatureNames[f],
                    ImportancePct = Math.Round((decimal)(raw[f] / total * 100.0), 1),
                    Direction = dir
                };
            })
            .ToList();
    }

    private static List<SmartMoneyWalkForwardWindow> EvaluateSequentialWalkForwardWindows(
        List<DeepSample> testSamples,
        List<double> testProbs,
        int numWindows)
    {
        var windows = new List<SmartMoneyWalkForwardWindow>();
        int n = testSamples.Count;
        if (n < 30) return windows;

        int chunkSize = n / numWindows;
        for (int w = 0; w < numWindows; w++)
        {
            int start = w * chunkSize;
            int count = (w == numWindows - 1) ? (n - start) : chunkSize;
            if (count < 10) continue;

            var subS = testSamples.GetRange(start, count);
            var subP = testProbs.GetRange(start, count);
            var m = EvaluateDeepSamples($"WF-{w + 1}", subS, subP);

            windows.Add(new SmartMoneyWalkForwardWindow
            {
                WindowIndex = w + 1,
                DateRange = $"{subS[0].Date:yyyy-MM-dd} to {subS[^1].Date:yyyy-MM-dd}",
                SampleCount = count,
                BaseRatePct = m.BaseRatePct,
                TopDecilePrecisionPct = m.TopDecilePrecisionPct,
                LiftOverBaseRate = m.LiftOverBaseRate,
                PrecisionAtTop5PerDayPct = m.PrecisionAtTop5PerDayPct,
                BrierScore = m.BrierScore,
                NetCostAdj10dReturnPct = m.NetCostAdjAvg10dReturnPct,
                NetCostAdj60dReturnPct = m.NetCostAdjAvg60dReturnPct,
                NetVsEw60dReturnPct = m.NetVsEwNifty500Avg60dReturnPct
            });
        }

        return windows;
    }

    private static List<DiscoveredPatternRule> MineAndValidatePatternArchetypes(
        List<DeepSample> discovery,
        List<DeepSample> unseenTest)
    {
        double discBase = discovery.Count > 0 ? discovery.Count(s => s.TargetLabel) / (double)discovery.Count : 0.1;
        double testBase = unseenTest.Count > 0 ? unseenTest.Count(s => s.TargetLabel) / (double)unseenTest.Count : 0.1;

        var results = new List<DiscoveredPatternRule>();
        foreach (var arch in PatternArchetypes)
        {
            var discHits = discovery.Where(s => arch.Matcher(s.RawFeature, s.RawFeature)).ToList();
            var testHits = unseenTest.Where(s => arch.Matcher(s.RawFeature, s.RawFeature)).ToList();
            if (discHits.Count < 10 && testHits.Count < 5) continue;

            double discRate = discHits.Count > 0 ? discHits.Count(s => s.TargetLabel) / (double)discHits.Count : 0.0;
            double discLift = discBase > 1e-4 ? discRate / discBase : 1.0;

            double testRate = testHits.Count > 0 ? testHits.Count(s => s.TargetLabel) / (double)testHits.Count : 0.0;
            double testLift = testBase > 1e-4 ? testRate / testBase : 1.0;
            double testNet10 = testHits.Count > 0 ? testHits.Average(s => s.NetCostAdj10dReturnPct) : 0.0;
            var testHits60 = testHits.Where(s => s.NetCostAdj60dReturnPct.HasValue).ToList();
            double testNet60 = testHits60.Count > 0 ? testHits60.Average(s => s.NetCostAdj60dReturnPct!.Value) : 0.0;
            var testHitsEw60 = testHits.Where(s => s.NetVsEwNifty50060dReturnPct.HasValue).ToList();
            double testEw60 = testHitsEw60.Count > 0 ? testHitsEw60.Average(s => s.NetVsEwNifty50060dReturnPct!.Value) : 0.0;

            bool validated = testHits.Count >= 15 && testLift >= 1.15 && (testHitsEw60.Count > 0 ? testEw60 > 0.0 : testNet10 >= 0.0);

            results.Add(new DiscoveredPatternRule
            {
                PatternName = arch.Name,
                RuleDescription = arch.Description,
                DiscoverySampleCount = discHits.Count,
                DiscoveryLift = Math.Round((decimal)discLift, 2),
                UnseenSampleCount = testHits.Count,
                UnseenHitRatePct = Math.Round((decimal)(testRate * 100.0), 1),
                UnseenLiftOverBaseRate = Math.Round((decimal)testLift, 2),
                UnseenNetCostAdj10dReturnPct = Math.Round((decimal)testNet10, 2),
                UnseenNetCostAdj60dReturnPct = Math.Round((decimal)testNet60, 2),
                UnseenNetVsEw60dReturnPct = Math.Round((decimal)testEw60, 2),
                ValidatedOutOfSample = validated
            });
        }

        return results
            .OrderByDescending(r => r.ValidatedOutOfSample)
            .ThenByDescending(r => r.UnseenLiftOverBaseRate)
            .ToList();
    }

    private static SmartMoneyModelMetrics EvaluateDeepSamples(
        string name,
        IReadOnlyList<DeepSample> samples,
        IReadOnlyList<double> probs)
    {
        var wrapped = samples.Select(s => new SmartMoneyModelingEngine.LabeledSample
        {
            Date = s.Date,
            Symbol = s.Symbol,
            LiquidityBucket = s.LiquidityBucket,
            RegimeBucket = s.RegimeBucket,
            ForwardExcessLabel = s.TargetLabel,
            NetCostAdj10dReturnPct = s.NetCostAdj10dReturnPct,
            NetCostAdj60dReturnPct = s.NetCostAdj60dReturnPct,
            NetVsEwNifty50060dReturnPct = s.NetVsEwNifty50060dReturnPct,
            Breakout60dHit = s.Breakout60dHit
        }).ToList();

        return SmartMoneyModelingEngine.EvaluateOnTestFold(name, wrapped, probs, s => s.ForwardExcessLabel);
    }

    private static bool SolveLinearSystem(double[,] a, double[] b, out double[] x)
    {
        int n = b.Length;
        x = new double[n];
        var m = new double[n, n + 1];
        for (int i = 0; i < n; i++)
        {
            for (int j = 0; j < n; j++) m[i, j] = a[i, j];
            m[i, n] = b[i];
        }
        for (int col = 0; col < n; col++)
        {
            int pivot = col;
            double maxVal = Math.Abs(m[col, col]);
            for (int r = col + 1; r < n; r++)
            {
                double v = Math.Abs(m[r, col]);
                if (v > maxVal) { maxVal = v; pivot = r; }
            }
            if (maxVal < 1e-11) return false;
            if (pivot != col)
                for (int c = col; c <= n; c++) (m[col, c], m[pivot, c]) = (m[pivot, c], m[col, c]);
            double diag = m[col, col];
            for (int c = col; c <= n; c++) m[col, c] /= diag;
            for (int r = 0; r < n; r++)
            {
                if (r == col) continue;
                double factor = m[r, col];
                if (Math.Abs(factor) < 1e-14) continue;
                for (int c = col; c <= n; c++) m[r, c] -= factor * m[col, c];
            }
        }
        for (int i = 0; i < n; i++) x[i] = m[i, n];
        return true;
    }

    private static double Sigmoid(double z) => 1.0 / (1.0 + Math.Exp(-z));
}
