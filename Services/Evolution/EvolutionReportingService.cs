using IndianStockAnalyzer.Models;

namespace IndianStockAnalyzer.Services.Evolution;

public interface IEvolutionReportingService
{
    List<SectorEvolutionReport> BuildSectorAdaptations(
        IReadOnlyList<PrecomputedStockData> stocks,
        StrategyGenome globalGenome,
        EvolutionConfig config,
        Random rng);

    List<StockResearchReport> BuildPerStockReports(
        UniverseDataReadinessReport readiness,
        IReadOnlyDictionary<string, PrecomputedStockData> precomputedBySymbol,
        StrategyGenome bestSwingGenome,
        StrategyGenome bestPositionalGenome,
        StrategyGenome bestOverallGenome,
        IReadOnlyDictionary<string, StrategyGenome> sectorGenomes,
        EvolutionConfig config);

    List<StrategyFamilyRankingItem> BuildStrategyFamilyRankings(IEnumerable<EvaluatedCandidate> evaluatedPool);

    OptimizerComparisonReport BuildOriginalVsNewComparison(
        IReadOnlyList<PrecomputedStockData> stocks,
        WalkForwardValidationReport newValidation,
        int totalNewCandidatesEvaluated,
        EvolutionConfig config);
}

public class EvolutionReportingService : IEvolutionReportingService
{
    private readonly IStrategyGenomeService _genomeService;
    private readonly IGeneticOperatorsService _operators;
    private readonly IBacktestingEngineService _backtester;
    private readonly IPortfolioSimulationService _portfolioSim;
    private readonly IFitnessEvaluationService _fitness;
    private readonly IWalkForwardValidationService _walkForward;
    private readonly IStrategyApprovalService _approvalService;

    public EvolutionReportingService(
        IStrategyGenomeService genomeService,
        IGeneticOperatorsService operators,
        IBacktestingEngineService backtester,
        IPortfolioSimulationService portfolioSim,
        IFitnessEvaluationService fitness,
        IWalkForwardValidationService walkForward,
        IStrategyApprovalService approvalService)
    {
        _genomeService = genomeService;
        _operators = operators;
        _backtester = backtester;
        _portfolioSim = portfolioSim;
        _fitness = fitness;
        _walkForward = walkForward;
        _approvalService = approvalService;
    }

    /// <summary>
    /// Layer B: Sector-specific adaptation starting from Global best genome.
    /// Evaluated strictly inside the development window (never touching Holdout).
    /// </summary>
    public List<SectorEvolutionReport> BuildSectorAdaptations(
        IReadOnlyList<PrecomputedStockData> stocks,
        StrategyGenome globalGenome,
        EvolutionConfig config,
        Random rng)
    {
        var results = new List<SectorEvolutionReport>();
        if (!config.EnableHierarchicalSectorEvolution) return results;

        foreach (var group in stocks.GroupBy(s => s.SectorGroup).OrderByDescending(g => g.Count()))
        {
            var sectorStocks = group.ToList();
            if (sectorStocks.Count < 3) continue;

            var globalEval = EvaluateOnDevWindow(sectorStocks, globalGenome, config);
            var bestGenome = globalGenome;
            var bestMetrics = globalEval;

            // Try 12 localized sector mutations strictly on dev window (first 85%)
            for (int m = 0; m < 12; m++)
            {
                var candidate = _operators.Mutate(globalGenome, rng, 0.35, injectNewFamily: m < 4, config.TargetMarketRegime);
                candidate.Origin = "SectorAdapted";
                var metrics = EvaluateOnDevWindow(sectorStocks, candidate, config);
                if (metrics.CompositeFitness > bestMetrics.CompositeFitness + 1.0m)
                {
                    bestGenome = candidate;
                    bestMetrics = metrics;
                }
            }

            results.Add(new SectorEvolutionReport
            {
                SectorGroup = group.Key,
                StockCount = sectorStocks.Count,
                AdaptedGenome = bestGenome,
                WalkForwardMetrics = bestMetrics,
                ImprovementOverGlobalFitness = Math.Round(bestMetrics.CompositeFitness - globalEval.CompositeFitness, 2)
            });
        }

        return results.OrderByDescending(r => r.WalkForwardMetrics.CompositeFitness).ToList();
    }

    /// <summary>
    /// Layer C + Section 9: Produces an independent research report for EVERY Nifty 500 constituent.
    /// Never silently skips unavailable stocks; applies stock specialization strictly on In-Sample data
    /// with complexity penalty and without touching Holdout.
    /// </summary>
    public List<StockResearchReport> BuildPerStockReports(
        UniverseDataReadinessReport readiness,
        IReadOnlyDictionary<string, PrecomputedStockData> precomputedBySymbol,
        StrategyGenome bestSwingGenome,
        StrategyGenome bestPositionalGenome,
        StrategyGenome bestOverallGenome,
        IReadOnlyDictionary<string, StrategyGenome> sectorGenomes,
        EvolutionConfig config)
    {
        var reports = new List<StockResearchReport>(readiness.Stocks.Count);
        var localRng = new Random(90210);

        foreach (var item in readiness.Stocks)
        {
            if (!precomputedBySymbol.TryGetValue(item.Symbol, out var s) || !item.EligibleForSwing)
            {
                reports.Add(new StockResearchReport
                {
                    Symbol = item.Symbol,
                    CompanyName = item.CompanyName,
                    Sector = item.Sector,
                    SectorGroup = _genomeService.CloneWithNewId(bestOverallGenome, "").Origin, // unused
                    ApprovalStatus = "INSUFFICIENT EVIDENCE",
                    BacktestedAlgoApproved = false,
                    CalibratedProbabilityPct = 0,
                    ProbabilitySampleSize = 0,
                    ProbabilityReliability = "Insufficient",
                    BestSwingStrategy = "N/A",
                    BestPositionalStrategy = "N/A",
                    SelectedGenome = bestOverallGenome,
                    DataQualityStatus = item.DataQualityStatus,
                    Rationale = string.IsNullOrWhiteSpace(item.IneligibilityReason)
                        ? "Insufficient clean historical data."
                        : item.IneligibilityReason
                });
                reports[^1].SectorGroup = item.Sector;
                continue;
            }

            // Determine starting genome across Sector/Global, BestSwing, BestPositional on development window [60..inSampleEnd] (strictly NO Holdout!)
            var baseCandidates = new List<StrategyGenome>
            {
                sectorGenomes.TryGetValue(s.SectorGroup, out var secGenome) ? secGenome : bestOverallGenome,
                bestSwingGenome
            };
            if (item.EligibleForPositional)
            {
                baseCandidates.Add(bestPositionalGenome);
            }

            var (inSampleEnd, holdoutStart) = _walkForward.GetHoldoutBoundary(s.Count, config);
            int wfStart = Math.Max(60, (int)(inSampleEnd * 0.65));

            var chosenGenome = baseCandidates[0];
            double bestDevScore = double.NegativeInfinity;
            foreach (var cand in baseCandidates.DistinctBy(c => c.Id))
            {
                var devWf = _backtester.SimulateSingleStock(s, cand, wfStart, inSampleEnd, config);
                var devIs = _backtester.SimulateSingleStock(s, cand, 60, wfStart, config);
                double score = (devWf.TotalTrades >= 3 ? devWf.NetReturnPct : -25.0) +
                               (devIs.TotalTrades >= 4 ? devIs.NetReturnPct * 0.4 : -25.0) -
                               (devWf.MaxDrawdownPct * 0.35);
                if (score > bestDevScore)
                {
                    bestDevScore = score;
                    chosenGenome = cand;
                }
            }

            // Layer C: Optional stock-specific specialization strictly on In-Sample [60..wfStart], penalized for complexity
            bool specialized = false;
            if (config.EnableStockSpecialization && s.Count >= 320 && wfStart > 120)
            {
                var baseIs = _backtester.SimulateSingleStock(s, chosenGenome, 60, wfStart, config);
                double baseScore = baseIs.TotalTrades >= 5 ? baseIs.NetReturnPct - (baseIs.MaxDrawdownPct * 0.4) : -50.0;
                for (int k = 0; k < 4; k++)
                {
                    var cand = _operators.Mutate(chosenGenome, localRng, 0.25, injectNewFamily: false, config.TargetMarketRegime);
                    cand.Origin = "StockAdapted";
                    var candIs = _backtester.SimulateSingleStock(s, cand, 60, wfStart, config);
                    double candScore = candIs.TotalTrades >= 6
                        ? candIs.NetReturnPct - (candIs.MaxDrawdownPct * 0.4) - (cand.ComplexityScore * 0.8)
                        : -50.0;
                    if (candScore > baseScore + 6.0)
                    {
                        chosenGenome = cand;
                        baseScore = candScore;
                        specialized = true;
                    }
                }
            }

            // Evaluate Swing & Positional best strategies on this stock
            var swingOutcome = _backtester.SimulateSingleStock(s, bestSwingGenome, 60, s.Count - 1, config);
            var posOutcome = item.EligibleForPositional
                ? _backtester.SimulateSingleStock(s, bestPositionalGenome, 60, s.Count - 1, config)
                : new StockBacktestOutcome { Symbol = s.Symbol };

            // Evaluate Chosen Genome across Full, Walk-Forward [wfStart..inSampleEnd], and Untouched Holdout [holdoutStart..^1]
            var fullOutcome = _backtester.SimulateSingleStock(s, chosenGenome, 60, s.Count - 1, config);
            var wfOutcome = _backtester.SimulateSingleStock(s, chosenGenome, wfStart, inSampleEnd, config);
            var holdoutOutcome = _backtester.SimulateSingleStock(s, chosenGenome, holdoutStart, s.Count - 1, config);
            bool entryNow = _genomeService.ShouldEnter(s, s.Count - 1, chosenGenome);

            // Cross-model Smart Money Distribution Guardrail: never flag BUY CANDIDATE NOW during active Institutional Distribution
            bool activeInstitutionalDistribution = false;
            if (s.Count >= 60)
            {
                int tailStart = Math.Max(0, s.Count - 140);
                var tailQuotes = new List<StockQuote>(s.Count - tailStart);
                for (int ti = tailStart; ti < s.Count; ti++)
                {
                    tailQuotes.Add(new StockQuote
                    {
                        Date = s.Dates[ti],
                        Open = (decimal)s.Open[ti],
                        High = (decimal)s.High[ti],
                        Low = (decimal)s.Low[ti],
                        Close = (decimal)s.Close[ti],
                        Volume = (long)Math.Max(0.0, s.Volume[ti])
                    });
                }
                var smCheck = SmartMoneyDetectorService.AnalyzeSeries(tailQuotes);
                if (smCheck.CurrentPhase == "Distribution" || smCheck.DistributionRisk == "High")
                {
                    activeInstitutionalDistribution = true;
                    entryNow = false;
                }
            }

            var (status, approved, prob, sampleN, reliability, rationale) =
                _approvalService.EvaluateStockApproval(fullOutcome, wfOutcome, holdoutOutcome, item.EligibleForSwing, entryNow);

            if (activeInstitutionalDistribution)
            {
                rationale += " ⚠️ Active Institutional Distribution detected — live buy trigger suppressed.";
            }

            var regimeReturns = new Dictionary<string, decimal>();
            foreach (MacroRegime5 reg in Enum.GetValues<MacroRegime5>())
            {
                var rTrades = fullOutcome.Trades.Where(t => t.EntryRegime == reg).ToList();
                if (rTrades.Count > 0)
                {
                    regimeReturns[reg.ToString()] = Math.Round((decimal)(rTrades.Average(t => t.NetReturnFraction) * 100.0), 2);
                }
            }

            int posRegimes = regimeReturns.Values.Count(v => v > 0);
            decimal stability = regimeReturns.Count > 0
                ? Math.Round((decimal)posRegimes / regimeReturns.Count * 100m, 1)
                : 0m;

            reports.Add(new StockResearchReport
            {
                Symbol = s.Symbol,
                CompanyName = s.CompanyName,
                Sector = s.Sector,
                SectorGroup = s.SectorGroup,
                ApprovalStatus = status,
                BacktestedAlgoApproved = approved,
                CalibratedProbabilityPct = prob,
                ProbabilitySampleSize = sampleN,
                ProbabilityReliability = reliability,
                BestSwingStrategy = $"{bestSwingGenome.SwingFamily} ({swingOutcome.NetReturnPct:+0.0;-0.0}%)",
                BestPositionalStrategy = item.EligibleForPositional
                    ? $"{bestPositionalGenome.PositionalFamily} ({posOutcome.NetReturnPct:+0.0;-0.0}%)"
                    : "Ineligible (<220 bars)",
                SelectedGenome = chosenGenome,
                EntryConditionsSummary = chosenGenome.Summary,
                StopLossMethodologySummary = $"{chosenGenome.StopMethod} ({chosenGenome.AtrStopMultiplier:N2}x ATR)",
                TargetMethodologySummary = $"{chosenGenome.TargetMethod} (T1 {chosenGenome.Target1R:N1}R / T2 {chosenGenome.Target2R:N1}R)",
                TotalTrades = fullOutcome.TotalTrades,
                WinningTrades = fullOutcome.WinningTrades,
                LosingTrades = fullOutcome.TotalTrades - fullOutcome.WinningTrades,
                WinRatePct = fullOutcome.TotalTrades > 0
                    ? Math.Round((decimal)fullOutcome.WinningTrades / fullOutcome.TotalTrades * 100m, 1)
                    : 0m,
                NetReturnPct = Math.Round((decimal)fullOutcome.NetReturnPct, 2),
                CagrPct = Math.Round((decimal)fullOutcome.CagrPct, 2),
                ProfitFactor = Math.Round((decimal)fullOutcome.ProfitFactor, 2),
                MaxDrawdownPct = Math.Round((decimal)fullOutcome.MaxDrawdownPct, 2),
                SharpeRatio = Math.Round((decimal)fullOutcome.SharpeRatio, 2),
                AvgTradeDurationBars = Math.Round((decimal)fullOutcome.AvgDurationBars, 1),
                OutOfSampleReturnPct = Math.Round((decimal)wfOutcome.NetReturnPct, 2),
                HoldoutReturnPct = Math.Round((decimal)holdoutOutcome.NetReturnPct, 2),
                RegimeReturns = regimeReturns,
                StrategyStabilityScore = stability,
                DataQualityStatus = item.DataQualityStatus,
                EntryTriggeredNow = entryNow,
                UsedStockSpecialization = specialized,
                BuyPreferenceScore = ComputeBuyPreferenceScore(
                    approved,
                    entryNow,
                    status,
                    prob,
                    (decimal)holdoutOutcome.NetReturnPct,
                    (decimal)wfOutcome.NetReturnPct,
                    (decimal)fullOutcome.SharpeRatio,
                    stability,
                    (decimal)fullOutcome.NetReturnPct),
                Rationale = rationale
            });
        }

        var ranked = reports
            .OrderByDescending(r => r.BuyPreferenceScore)
            .ThenByDescending(r => r.CalibratedProbabilityPct)
            .ThenByDescending(r => r.HoldoutReturnPct)
            .ThenByDescending(r => r.NetReturnPct)
            .ToList();

        for (int idx = 0; idx < ranked.Count; idx++)
        {
            ranked[idx].BuyPreferenceRank = idx + 1;
        }

        return ranked;
    }

    private static decimal ComputeBuyPreferenceScore(
        bool approved,
        bool entryTriggeredNow,
        string status,
        int prob,
        decimal holdoutRet,
        decimal oosRet,
        decimal sharpe,
        decimal stability,
        decimal netRet)
    {
        decimal score = 0m;
        if (approved) score += 1000m;
        else if (status != "INSUFFICIENT EVIDENCE") score += 200m;

        if (entryTriggeredNow) score += approved ? 400m : 100m;
        score += prob * 2.5m;
        // Cap single-stock holdout/WF outliers (e.g. +214% outlier) so consistent multi-trade leaders rank highest
        score += Math.Clamp(holdoutRet, -25m, 40m);
        score += Math.Clamp(oosRet, -25m, 40m) * 0.8m;
        score += Math.Clamp(sharpe * 10m, -20m, 30m);
        score += stability * 0.3m;
        score += Math.Clamp(netRet * 0.12m, -15m, 20m);
        return Math.Round(score, 2);
    }

    public List<StrategyFamilyRankingItem> BuildStrategyFamilyRankings(IEnumerable<EvaluatedCandidate> evaluatedPool)
    {
        return evaluatedPool
            .GroupBy(c => c.Genome.Mode == StrategyMode.Positional
                ? ("Positional", c.Genome.PositionalFamily.ToString())
                : ("Swing", c.Genome.SwingFamily.ToString()))
            .Select(g => new StrategyFamilyRankingItem
            {
                Category = g.Key.Item1,
                StrategyFamily = g.Key.Item2,
                CandidatesEvaluated = g.Count(),
                BestFitness = Math.Round(g.Max(x => x.CombinedFitness), 2),
                AvgWalkForwardReturnPct = Math.Round(g.Average(x => x.WalkForwardMetrics.PortfolioCagrPercent), 2),
                AvgSharpe = Math.Round(g.Average(x => x.WalkForwardMetrics.PortfolioSharpeRatio), 2),
                AvgWinRatePct = Math.Round(g.Average(x => x.WalkForwardMetrics.WinRatePercent), 1)
            })
            .OrderByDescending(r => r.BestFitness)
            .ToList();
    }

    public OptimizerComparisonReport BuildOriginalVsNewComparison(
        IReadOnlyList<PrecomputedStockData> stocks,
        WalkForwardValidationReport newValidation,
        int totalNewCandidatesEvaluated,
        EvolutionConfig config)
    {
        // Evaluate the original fixed-baseline genome on the EXACT SAME walk-forward & holdout windows
        // so the comparison is completely honest and apples-to-apples!
        var originalBaselineGenome = new StrategyGenome
        {
            Origin = "OriginalBaseline",
            Mode = StrategyMode.Swing,
            SwingFamily = SwingStrategyFamily.TrendContinuation,
            AllowInStrongBullish = true,
            AllowInWeakBullish = true,
            AllowInSideways = true,
            AllowInWeakBearish = false,
            AllowInStrongBearish = false,
            RsiMin = 44m,
            RsiMax = 68m,
            MinVolumeRatio = 1.15m,
            StopMethod = StopLossMethodology.AtrAndSupportHybrid,
            TargetMethod = TargetMethodology.RiskRewardMultiple,
            AtrStopMultiplier = 1.4m,
            Target1R = 1.7m,
            Target2R = 2.8m,
            MaxHoldingBars = 15,
            RequireEma20AboveEma50 = true,
            RequireAboveEma200 = true,
            RequireMacdPositive = true,
            TrailToBreakevenOnT1 = true,
            UsePartialExitAtT1 = false
        };
        originalBaselineGenome.ComplexityScore = _genomeService.ComputeComplexity(originalBaselineGenome);
        originalBaselineGenome.Summary = _genomeService.DescribeGenome(originalBaselineGenome);

        var origValidation = _walkForward.ValidateGenome(stocks, originalBaselineGenome, config);

        var origHo = origValidation.FinalHoldoutMetrics;
        var newHo = newValidation.FinalHoldoutMetrics;

        string verdict = newHo.PortfolioCagrPercent > origHo.PortfolioCagrPercent &&
                         newHo.PortfolioSharpeRatio >= origHo.PortfolioSharpeRatio
            ? $"New engine outperformed original baseline on untouched holdout ({newHo.PortfolioCagrPercent:+0.0;-0.0}% vs {origHo.PortfolioCagrPercent:+0.0;-0.0}% CAGR, Sharpe {newHo.PortfolioSharpeRatio:N2} vs {origHo.PortfolioSharpeRatio:N2})."
            : $"Unseen holdout results are mixed/lower than original baseline ({newHo.PortfolioCagrPercent:+0.0;-0.0}% vs {origHo.PortfolioCagrPercent:+0.0;-0.0}% CAGR); strategy approval gate enforces strict holdout discipline rather than claiming unverified gains.";

        return new OptimizerComparisonReport
        {
            OriginalCandidateStrategiesCount = 50,
            NewCandidateStrategiesCount = totalNewCandidatesEvaluated,
            OriginalPortfolioCagrPct = origHo.PortfolioCagrPercent,
            NewPortfolioCagrPct = newHo.PortfolioCagrPercent,
            OriginalMaxDrawdownPct = origHo.PortfolioMaxDrawdownPercent,
            NewMaxDrawdownPct = newHo.PortfolioMaxDrawdownPercent,
            OriginalSharpe = origHo.PortfolioSharpeRatio,
            NewSharpe = newHo.PortfolioSharpeRatio,
            OriginalSortino = origHo.PortfolioSortinoRatio,
            NewSortino = newHo.PortfolioSortinoRatio,
            OriginalOutOfSampleReturnPct = origValidation.AggregateWalkForward.PortfolioCagrPercent,
            NewOutOfSampleReturnPct = newValidation.AggregateWalkForward.PortfolioCagrPercent,
            OriginalStabilityScore = origValidation.AggregateWalkForward.RegimeConsistencyScore,
            NewStabilityScore = newValidation.AggregateWalkForward.RegimeConsistencyScore,
            HonestVerdict = verdict
        };
    }

    private StrategyPerformanceMetrics EvaluateOnDevWindow(
        IReadOnlyList<PrecomputedStockData> stocks,
        StrategyGenome genome,
        EvolutionConfig config)
    {
        var outcomes = new List<StockBacktestOutcome>(stocks.Count);
        DateTime minDt = DateTime.MaxValue, maxDt = DateTime.MinValue;
        foreach (var s in stocks)
        {
            var (inSampleEnd, _) = _walkForward.GetHoldoutBoundary(s.Count, config);
            if (inSampleEnd <= 65) continue;
            if (s.Dates[60] < minDt) minDt = s.Dates[60];
            if (s.Dates[inSampleEnd] > maxDt) maxDt = s.Dates[inSampleEnd];
            outcomes.Add(_backtester.SimulateSingleStock(s, genome, 60, inSampleEnd, config));
        }

        if (outcomes.Count == 0) return new StrategyPerformanceMetrics();
        var metrics = _portfolioSim.SimulateUniversePortfolio(outcomes, config, minDt, maxDt, genome.ComplexityScore, includePortfolioCurve: false);
        _fitness.ComputeCompositeFitness(metrics, null, genome.ComplexityScore);
        return metrics;
    }
}
