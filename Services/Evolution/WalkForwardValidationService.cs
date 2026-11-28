using IndianStockAnalyzer.Models;

namespace IndianStockAnalyzer.Services.Evolution;

public interface IWalkForwardValidationService
{
    WalkForwardValidationReport ValidateGenome(
        IReadOnlyList<PrecomputedStockData> stocks,
        StrategyGenome genome,
        EvolutionConfig config);

    (int InSampleEndIndex, int HoldoutStartIndex) GetHoldoutBoundary(int barCount, EvolutionConfig config);

    (DateTime DevStart, DateTime DevEnd, DateTime HoldoutStart, DateTime HoldoutEnd) GetGlobalDateBoundaries(
        IReadOnlyList<PrecomputedStockData> stocks,
        EvolutionConfig config);

    (int StartIdx, int EndIdx) FindIndexRange(PrecomputedStockData stock, DateTime startDate, DateTime endDate);
}

/// <summary>
/// Performs multi-fold chronological walk-forward validation using uniform global calendar
/// date boundaries (preventing IPO date leakage across folds) with embargo gaps,
/// followed by evaluation on the untouched final holdout window.
/// </summary>
public class WalkForwardValidationService : IWalkForwardValidationService
{
    private readonly IBacktestingEngineService _backtester;
    private readonly IPortfolioSimulationService _portfolioSim;
    private readonly IFitnessEvaluationService _fitness;

    public WalkForwardValidationService(
        IBacktestingEngineService backtester,
        IPortfolioSimulationService portfolioSim,
        IFitnessEvaluationService fitness)
    {
        _backtester = backtester;
        _portfolioSim = portfolioSim;
        _fitness = fitness;
    }

    public (int InSampleEndIndex, int HoldoutStartIndex) GetHoldoutBoundary(int barCount, EvolutionConfig config)
    {
        double holdoutFrac = (double)Math.Clamp(config.HoldoutFraction, 0.10m, 0.30m);
        int holdoutBars = Math.Max(30, (int)Math.Floor(barCount * holdoutFrac));
        int holdoutStart = Math.Max(90, barCount - holdoutBars);
        int inSampleEnd = Math.Max(70, holdoutStart - Math.Max(0, config.EmbargoBars));
        return (inSampleEnd, holdoutStart);
    }

    public (DateTime DevStart, DateTime DevEnd, DateTime HoldoutStart, DateTime HoldoutEnd) GetGlobalDateBoundaries(
        IReadOnlyList<PrecomputedStockData> stocks,
        EvolutionConfig config)
    {
        var globalDates = stocks
            .SelectMany(s => s.Dates)
            .Distinct()
            .OrderBy(d => d)
            .ToList();

        if (globalDates.Count < 100)
        {
            var fallbackStart = globalDates.FirstOrDefault();
            var fallbackEnd = globalDates.LastOrDefault();
            return (fallbackStart, fallbackEnd, fallbackEnd, fallbackEnd);
        }

        double holdoutFrac = (double)Math.Clamp(config.HoldoutFraction, 0.10m, 0.30m);
        int holdoutBars = Math.Max(30, (int)Math.Floor(globalDates.Count * holdoutFrac));
        int holdoutStartIdx = Math.Max(90, globalDates.Count - holdoutBars);
        int devEndIdx = Math.Max(70, holdoutStartIdx - Math.Max(0, config.EmbargoBars));
        int devStartIdx = Math.Min(60, devEndIdx - 20);

        return (globalDates[devStartIdx], globalDates[devEndIdx], globalDates[holdoutStartIdx], globalDates[^1]);
    }

    public (int StartIdx, int EndIdx) FindIndexRange(PrecomputedStockData stock, DateTime startDate, DateTime endDate)
    {
        if (stock.Count < 70) return (-1, -1);

        int startIdx = Array.BinarySearch(stock.Dates, startDate);
        if (startIdx < 0) startIdx = ~startIdx;
        startIdx = Math.Max(60, startIdx);

        int endIdx = Array.BinarySearch(stock.Dates, endDate);
        if (endIdx < 0) endIdx = (~endIdx) - 1;
        endIdx = Math.Min(stock.Count - 1, endIdx);

        if (endIdx <= startIdx + 10) return (-1, -1);
        return (startIdx, endIdx);
    }

    public WalkForwardValidationReport ValidateGenome(
        IReadOnlyList<PrecomputedStockData> stocks,
        StrategyGenome genome,
        EvolutionConfig config)
    {
        var report = new WalkForwardValidationReport();
        if (stocks.Count == 0) return report;

        var globalDates = stocks.SelectMany(s => s.Dates).Distinct().OrderBy(d => d).ToList();
        if (globalDates.Count < 120) return report;

        int folds = Math.Clamp(config.WalkForwardFolds, 2, 5);
        int embargo = Math.Max(0, config.EmbargoBars);
        double holdoutFrac = (double)Math.Clamp(config.HoldoutFraction, 0.10m, 0.30m);
        int holdoutBars = Math.Max(30, (int)Math.Floor(globalDates.Count * holdoutFrac));
        int holdoutStartGlobalIdx = Math.Max(90, globalDates.Count - holdoutBars);
        int devEndGlobalIdx = Math.Max(70, holdoutStartGlobalIdx - embargo);

        var aggWfOutcomes = new List<StockBacktestOutcome>();
        var holdoutOutcomes = new List<StockBacktestOutcome>();
        var foldTrainCagrs = new List<decimal>();
        var foldValCagrs = new List<decimal>();

        // 1. Chronological Expanding Walk-Forward Folds using UNIFORM global calendar dates
        for (int f = 1; f <= folds; f++)
        {
            double trainRatio = 0.45 + (0.35 * f / folds);
            double nextRatio = f == folds ? 1.0 : 0.45 + (0.35 * (f + 1) / folds);

            int trEndG = Math.Min(devEndGlobalIdx - 15, Math.Max(80, (int)(devEndGlobalIdx * trainRatio)));
            int vaStartG = Math.Min(devEndGlobalIdx - 10, trEndG + embargo + 1);
            int vaEndG = f == folds ? devEndGlobalIdx : Math.Min(devEndGlobalIdx, (int)(devEndGlobalIdx * nextRatio));
            if (vaEndG <= vaStartG + 10) continue;

            DateTime trStartDt = globalDates[60];
            DateTime trEndDt = globalDates[trEndG];
            DateTime vaStartDt = globalDates[vaStartG];
            DateTime vaEndDt = globalDates[vaEndG];

            var trainOutcomes = new List<StockBacktestOutcome>(stocks.Count);
            var valOutcomes = new List<StockBacktestOutcome>(stocks.Count);

            foreach (var s in stocks)
            {
                var (ts, te) = FindIndexRange(s, trStartDt, trEndDt);
                if (ts >= 0) trainOutcomes.Add(_backtester.SimulateSingleStock(s, genome, ts, te, config));

                var (vs, ve) = FindIndexRange(s, vaStartDt, vaEndDt);
                if (vs >= 0) valOutcomes.Add(_backtester.SimulateSingleStock(s, genome, vs, ve, config));
            }

            if (trainOutcomes.Count == 0 || valOutcomes.Count == 0) continue;

            var trainMetrics = _portfolioSim.SimulateUniversePortfolio(trainOutcomes, config, trStartDt, trEndDt, genome.ComplexityScore, includePortfolioCurve: true);
            var valMetrics = _portfolioSim.SimulateUniversePortfolio(valOutcomes, config, vaStartDt, vaEndDt, genome.ComplexityScore, includePortfolioCurve: true);

            _fitness.ComputeCompositeFitness(trainMetrics, null, genome.ComplexityScore);
            _fitness.ComputeCompositeFitness(trainMetrics, valMetrics, genome.ComplexityScore);

            decimal deg = trainMetrics.PortfolioCagrPercent - valMetrics.PortfolioCagrPercent;
            foldTrainCagrs.Add(trainMetrics.PortfolioCagrPercent);
            foldValCagrs.Add(valMetrics.PortfolioCagrPercent);
            aggWfOutcomes.AddRange(valOutcomes);

            report.Folds.Add(new WalkForwardFoldResult
            {
                FoldIndex = f,
                TrainWindow = $"{trStartDt:yyyy-MM-dd} to {trEndDt:yyyy-MM-dd}",
                ValidationWindow = $"{vaStartDt:yyyy-MM-dd} to {vaEndDt:yyyy-MM-dd}",
                EmbargoBars = embargo,
                TrainMetrics = trainMetrics,
                ValidationMetrics = valMetrics,
                DegradationPercent = Math.Round(deg, 2)
            });
        }

        // 2. Final Untouched Holdout Evaluation (uniform calendar dates, never seen during evolution!)
        DateTime hoStartDt = globalDates[holdoutStartGlobalIdx];
        DateTime hoEndDt = globalDates[^1];
        foreach (var s in stocks)
        {
            var (hs, he) = FindIndexRange(s, hoStartDt, hoEndDt);
            if (hs >= 0)
            {
                holdoutOutcomes.Add(_backtester.SimulateSingleStock(s, genome, hs, he, config));
            }
        }

        if (report.Folds.Count > 0)
        {
            var aggWf = new StrategyPerformanceMetrics
            {
                StocksEvaluated = stocks.Count,
                StocksWithTrades = aggWfOutcomes.Where(o => o.TotalTrades > 0).Select(o => o.Symbol).Distinct().Count(),
                PositiveStocksCount = aggWfOutcomes.GroupBy(o => o.Symbol).Count(g => g.Sum(x => x.NetReturnPct) > 0),
                TotalTrades = report.Folds.Sum(x => x.ValidationMetrics.TotalTrades),
                WinningTrades = report.Folds.Sum(x => x.ValidationMetrics.WinningTrades),
                LosingTrades = report.Folds.Sum(x => x.ValidationMetrics.LosingTrades),
                WinRatePercent = Math.Round(report.Folds.Average(x => x.ValidationMetrics.WinRatePercent), 1),
                PortfolioCagrPercent = Math.Round(report.Folds.Average(x => x.ValidationMetrics.PortfolioCagrPercent), 2),
                PortfolioTotalReturnPercent = Math.Round(report.Folds.Average(x => x.ValidationMetrics.PortfolioTotalReturnPercent), 2),
                PortfolioSharpeRatio = Math.Round(report.Folds.Average(x => x.ValidationMetrics.PortfolioSharpeRatio), 2),
                PortfolioSortinoRatio = Math.Round(report.Folds.Average(x => x.ValidationMetrics.PortfolioSortinoRatio), 2),
                PortfolioMaxDrawdownPercent = Math.Round(report.Folds.Max(x => x.ValidationMetrics.PortfolioMaxDrawdownPercent), 2),
                ProfitFactor = Math.Round(report.Folds.Average(x => x.ValidationMetrics.ProfitFactor), 2),
                EqualWeightedMeanReturnPercent = Math.Round(report.Folds.Average(x => x.ValidationMetrics.EqualWeightedMeanReturnPercent), 2),
                EqualWeightedMedianReturnPercent = Math.Round(report.Folds.Average(x => x.ValidationMetrics.EqualWeightedMedianReturnPercent), 2),
                RegimeConsistencyScore = Math.Round(report.Folds.Average(x => x.ValidationMetrics.RegimeConsistencyScore), 1),
                CompositeFitness = Math.Round(report.Folds.Average(x => x.ValidationMetrics.CompositeFitness), 2)
            };
            aggWf.PositiveStocksBreadthPercent = stocks.Count > 0
                ? Math.Round((decimal)aggWf.PositiveStocksCount / stocks.Count * 100m, 1)
                : 0m;
            report.AggregateWalkForward = aggWf;
            report.InSampleToWalkForwardDegradationPct = Math.Round(foldTrainCagrs.Average() - foldValCagrs.Average(), 2);
        }

        if (holdoutOutcomes.Count > 0)
        {
            report.HoldoutWindow = $"{hoStartDt:yyyy-MM-dd} to {hoEndDt:yyyy-MM-dd}";
            var holdoutMetrics = _portfolioSim.SimulateUniversePortfolio(
                holdoutOutcomes,
                config,
                hoStartDt,
                hoEndDt,
                genome.ComplexityScore,
                includePortfolioCurve: true);
            _fitness.ComputeCompositeFitness(holdoutMetrics, null, genome.ComplexityScore);
            report.FinalHoldoutMetrics = holdoutMetrics;

            decimal avgTrainCagr = foldTrainCagrs.Count > 0 ? foldTrainCagrs.Average() : 0m;
            report.InSampleToHoldoutDegradationPct = Math.Round(avgTrainCagr - holdoutMetrics.PortfolioCagrPercent, 2);

            int negativeStockCount = holdoutOutcomes.Count(h => h.TotalTrades > 0 && h.NetReturnPct <= 0);
            int tradedHoldoutStocks = holdoutOutcomes.Count(h => h.TotalTrades > 0);
            report.ProbabilityOfLossPercent = tradedHoldoutStocks > 0
                ? Math.Round((decimal)negativeStockCount / tradedHoldoutStocks * 100m, 1)
                : 100m;
        }

        int losingFolds = foldValCagrs.Count(c => c <= 0m);
        double pbo = foldValCagrs.Count > 0 ? ((double)losingFolds / foldValCagrs.Count * 60.0) : 50.0;
        if (report.InSampleToHoldoutDegradationPct > 8m) pbo += Math.Min(35.0, (double)(report.InSampleToHoldoutDegradationPct - 8m) * 2.0);
        if (report.FinalHoldoutMetrics.PortfolioCagrPercent <= 0m) pbo += 25.0;
        report.ProbabilityOfBacktestOverfittingPercent = Math.Round((decimal)Math.Clamp(pbo, 2.0, 98.0), 1);

        report.OverfittingDiagnostic = report.ProbabilityOfBacktestOverfittingPercent switch
        {
            <= 25m => "Low Overfitting Risk (Robust Out-of-Sample & Holdout)",
            <= 45m => "Moderate Overfitting Risk (Monitor Holdout Degradation)",
            _ => "High Overfitting Risk (Unstable Out-of-Sample Edge)"
        };

        report.PassedValidation =
            report.AggregateWalkForward.TotalTrades >= 40 &&
            report.AggregateWalkForward.PortfolioCagrPercent > 0m &&
            report.FinalHoldoutMetrics.TotalTrades >= 15 &&
            report.FinalHoldoutMetrics.PortfolioCagrPercent > 0m &&
            report.ProbabilityOfBacktestOverfittingPercent <= 48m;

        return report;
    }
}
