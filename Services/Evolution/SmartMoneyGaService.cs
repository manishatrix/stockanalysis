using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using IndianStockAnalyzer.Models;

namespace IndianStockAnalyzer.Services.Evolution;

public interface ISmartMoneyGaService
{
    SmartMoneyGaReport? GetLatestReport();
    SmartMoneyGaGenome? GetLatestEvolvedGenome();
    bool IsRunning { get; }
    string StatusMessage { get; }
    Task<SmartMoneyGaReport> RunSmartMoneyGaAsync(CancellationToken ct = default);
    Task<SmartMoneyGaReport> RunSmartMoneyGaOnDatasetAsync(UniverseHistoricalDataset dataset, CancellationToken ct = default);
}

/// <summary>
/// 4-Model Smart Money Genetic Algorithm (smartmoneyearlydetector.txt Sections 6, 7, 9C, 10):
/// Evolves a 10-gene institutional footprint & survival chromosome across the Nifty 500 universe
/// with chronological walk-forward split + 15-bar embargo gap, evaluates OOS probability calibration,
/// and ranks live Early Accumulation Opportunities vs High Distribution Warnings.
/// </summary>
public class SmartMoneyGaService : ISmartMoneyGaService
{
    private const int EmbargoBars = 15;
    private const int MaxBarsPerStockForGa = 1500; // ~6 years of NSE sessions
    private const int PopulationSize = 24;
    private const int Generations = 14;

    private readonly IUniverseDataService _universeDataService;
    private readonly ILogger<SmartMoneyGaService> _logger;
    private readonly string _reportPath;
    private readonly SemaphoreSlim _runLock = new(1, 1);
    private SmartMoneyGaReport? _latestReport;

    public bool IsRunning { get; private set; }
    public string StatusMessage { get; private set; } = "Idle";

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private sealed class PreparedStock
    {
        public string Symbol { get; init; } = string.Empty;
        public string CompanyName { get; init; } = string.Empty;
        public string Sector { get; init; } = string.Empty;
        public List<StockQuote> Quotes { get; init; } = new();
        public int TrainEndIdx { get; init; }
        public int TestStartIdx { get; init; }
        public double AvgDailyTurnover { get; init; }
    }

    private sealed class EvalMetrics
    {
        public int TotalEpisodes;
        public int PositiveEpisodes;
        public int FalseBreakdowns;
        public double SumEntryExtensionPct;
        public double SumForward10dReturnPct;

        // GA 2: Continuation probability calibration
        public int ContSamples;
        public int ContCorrect;
        public double SumBrier;

        // GA 3: Remaining duration MAE
        public int DurSamples;
        public double SumDurAbsErr;

        // GA 4: Distribution warning avoidance
        public int DistSignals;
        public int DistCorrectAvoid;
        public double SumDistForward10dReturnPct;

        // Calibration bins (0: <45%, 1: 45-60%, 2: 60-75%, 3: 75%+)
        public readonly int[] BinCount = new int[4];
        public readonly double[] BinPredSum = new double[4];
        public readonly int[] BinActualCont = new int[4];
        public readonly double[] BinFwd10Sum = new double[4];

        public double Ga1PrecisionPct => TotalEpisodes > 0 ? (double)PositiveEpisodes / TotalEpisodes * 100.0 : 0.0;
        public double Ga1AvgExtPct => TotalEpisodes > 0 ? SumEntryExtensionPct / TotalEpisodes : 0.0;
        public double Ga2AccuracyPct => ContSamples > 0 ? (double)ContCorrect / ContSamples * 100.0 : 0.0;
        public double Ga3DurationMae => DurSamples > 0 ? SumDurAbsErr / DurSamples : 6.0;
        public double Ga4AvgDropAvoidedPct => DistSignals > 0 ? -(SumDistForward10dReturnPct / DistSignals) : 0.0;
        public double AvgFwd10dPct => TotalEpisodes > 0 ? SumForward10dReturnPct / TotalEpisodes : 0.0;
        public double FalseSignalRatePct => TotalEpisodes > 0 ? (double)FalseBreakdowns / TotalEpisodes * 100.0 : 50.0;

        public double ComputeFitness(SmartMoneyGaGenome g)
        {
            if (TotalEpisodes < 25) return -100.0 + TotalEpisodes * 2.0;

            double earlyPrec = Ga1PrecisionPct;
            double contAcc = Ga2AccuracyPct;
            double brierSkill = ContSamples > 0 ? Math.Clamp((0.25 - (SumBrier / ContSamples)) * 400.0, -35.0, 45.0) : 0.0;
            double durScore = Math.Clamp(100.0 - Ga3DurationMae * 12.0, 0.0, 100.0);
            double distScore = DistSignals >= 10
                ? Math.Clamp(50.0 + Ga4AvgDropAvoidedPct * 10.0 + ((double)DistCorrectAvoid / DistSignals - 0.5) * 45.0, 0.0, 100.0)
                : 40.0;

            int hiCnt = BinCount[2] + BinCount[3];
            int loCnt = BinCount[0] + BinCount[1];
            double hiFwd10 = hiCnt > 0 ? (BinFwd10Sum[2] + BinFwd10Sum[3]) / hiCnt : AvgFwd10dPct;
            double loFwd10 = loCnt > 0 ? (BinFwd10Sum[0] + BinFwd10Sum[1]) / loCnt : 0.0;
            double separationBonus = (hiCnt >= 10 && loCnt >= 10)
                ? Math.Clamp((hiFwd10 - loFwd10) * 8.0, -15.0, 25.0)
                : 0.0;

            double returnBonus = Math.Clamp(AvgFwd10dPct * 12.0, -30.0, 40.0) + Math.Clamp(hiFwd10 * 8.0, -20.0, 30.0);
            double latePenalty = Math.Max(0.0, Ga1AvgExtPct - g.MaxEarlyPriceExtensionPct * 0.70) * 6.0;
            double falsePenalty = Math.Max(0.0, FalseSignalRatePct - 20.0) * 1.1;

            return 0.24 * earlyPrec
                 + 0.20 * contAcc
                 + 0.12 * durScore
                 + 0.14 * distScore
                 + 0.22 * brierSkill
                 + returnBonus
                 + separationBonus
                 - latePenalty
                 - falsePenalty;
        }
    }

    public SmartMoneyGaService(
        IUniverseDataService universeDataService,
        IHostEnvironment environment,
        ILogger<SmartMoneyGaService> logger)
    {
        _universeDataService = universeDataService;
        _logger = logger;
        var evoDir = Path.Combine(environment.ContentRootPath, "data", "evolution");
        Directory.CreateDirectory(evoDir);
        _reportPath = Path.Combine(evoDir, "smart_money_ga_latest.json");
        TryLoadPersistedReport();
    }

    public SmartMoneyGaReport? GetLatestReport() => _latestReport;
    public SmartMoneyGaGenome? GetLatestEvolvedGenome() => _latestReport?.EvolvedGenome;

    public async Task<SmartMoneyGaReport> RunSmartMoneyGaAsync(CancellationToken ct = default)
    {
        await _runLock.WaitAsync(ct);
        try
        {
            IsRunning = true;
            StatusMessage = "Loading Nifty 500 local warehouse for Smart Money 4-Model GA...";
            var dataset = await _universeDataService.LoadAndValidateUniverseAsync(
                "max",
                (done, total, msg) => StatusMessage = msg,
                ct);

            var report = await Task.Run(() => ExecutePipeline(dataset, ct), ct);
            _latestReport = report;
            try
            {
                await File.WriteAllTextAsync(_reportPath, JsonSerializer.Serialize(report, JsonOpts), ct);
            }
            catch (Exception ioEx)
            {
                _logger.LogDebug(ioEx, "Could not persist smart_money_ga_latest.json");
            }

            StatusMessage = $"Completed ({report.ElapsedSeconds:F1}s): {report.TopAccumulationOpportunities.Count} early accumulation opps, OOS precision {report.Ga1EarlyDetectionPrecisionPct:F1}%.";
            return report;
        }
        finally
        {
            IsRunning = false;
            _runLock.Release();
        }
    }

    public async Task<SmartMoneyGaReport> RunSmartMoneyGaOnDatasetAsync(UniverseHistoricalDataset dataset, CancellationToken ct = default)
    {
        await _runLock.WaitAsync(ct);
        try
        {
            IsRunning = true;
            StatusMessage = "Running Smart Money 4-Model GA on supplied dataset...";
            var report = await Task.Run(() => ExecutePipeline(dataset, ct), ct);
            _latestReport = report;
            StatusMessage = $"Completed ({report.ElapsedSeconds:F1}s).";
            return report;
        }
        finally
        {
            IsRunning = false;
            _runLock.Release();
        }
    }

    private SmartMoneyGaReport ExecutePipeline(UniverseHistoricalDataset dataset, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var benchmark = dataset.BenchmarkNifty50Quotes;

        // 1. Strict global calendar Train/OOS split + 21-calendar-day embargo (zero IPO date overlap!)
        DateTime globalMinDate = DateTime.MaxValue, globalMaxDate = DateTime.MinValue;
        var slicedStocks = new List<(string Symbol, ValidatedStockHistory Hist, List<StockQuote> Slice)>(dataset.Stocks.Count);
        foreach (var kv in dataset.Stocks)
        {
            var qs = kv.Value.Quotes;
            if (qs == null || qs.Count < 140) continue;
            var slice = qs.Count > MaxBarsPerStockForGa
                ? qs.GetRange(qs.Count - MaxBarsPerStockForGa, MaxBarsPerStockForGa)
                : qs;
            if (slice[0].Date < globalMinDate) globalMinDate = slice[0].Date;
            if (slice[^1].Date > globalMaxDate) globalMaxDate = slice[^1].Date;
            slicedStocks.Add((kv.Key, kv.Value, slice));
        }

        if (slicedStocks.Count == 0)
        {
            return new SmartMoneyGaReport
            {
                ElapsedSeconds = Math.Round(sw.Elapsed.TotalSeconds, 2),
                HonestVerdict = "No stocks met minimum 140-bar requirement for Smart Money 4-Model GA."
            };
        }

        double totalCalDays = Math.Max(180.0, (globalMaxDate - globalMinDate).TotalDays);
        DateTime oosStartDate = globalMinDate.AddDays(totalCalDays * 0.68).Date;
        DateTime trainEndDate = oosStartDate.AddDays(-21).Date;

        var allStocks = new List<PreparedStock>(slicedStocks.Count);
        DateTime minTrainDate = DateTime.MaxValue, maxTrainDate = DateTime.MinValue;
        DateTime minTestDate = DateTime.MaxValue, maxTestDate = DateTime.MinValue;

        foreach (var (sym, hist, slice) in slicedStocks)
        {
            int n = slice.Count;
            int trainEnd = -1;
            int testStart = -1;
            for (int i = 0; i < n; i++)
            {
                if (slice[i].Date.Date <= trainEndDate) trainEnd = i;
                if (testStart < 0 && slice[i].Date.Date >= oosStartDate) testStart = i;
            }
            if (testStart < 0 || n - testStart < 35) continue;

            double turnover = 0;
            int tStart = Math.Max(0, n - 60);
            for (int i = tStart; i < n; i++)
                turnover += (double)slice[i].Close * Math.Max(0L, slice[i].Volume);
            turnover /= Math.Max(1, n - tStart);

            if (trainEnd >= 60)
            {
                if (slice[0].Date < minTrainDate) minTrainDate = slice[0].Date;
                if (slice[trainEnd].Date > maxTrainDate) maxTrainDate = slice[trainEnd].Date;
            }
            if (slice[testStart].Date < minTestDate) minTestDate = slice[testStart].Date;
            if (slice[n - 1].Date > maxTestDate) maxTestDate = slice[n - 1].Date;

            allStocks.Add(new PreparedStock
            {
                Symbol = sym,
                CompanyName = string.IsNullOrWhiteSpace(hist.Metadata.Name) ? sym : hist.Metadata.Name,
                Sector = string.IsNullOrWhiteSpace(hist.Metadata.Sector) ? "Diversified" : hist.Metadata.Sector,
                Quotes = slice,
                TrainEndIdx = trainEnd,
                TestStartIdx = testStart,
                AvgDailyTurnover = turnover
            });
        }

        if (allStocks.Count == 0)
        {
            return new SmartMoneyGaReport
            {
                ElapsedSeconds = Math.Round(sw.Elapsed.TotalSeconds, 2),
                HonestVerdict = "No stocks had sufficient out-of-sample bars for Smart Money 4-Model GA."
            };
        }

        var gaSubset = allStocks
            .Where(s => s.TrainEndIdx >= 70)
            .OrderByDescending(s => s.AvgDailyTurnover)
            .Take(Math.Min(140, allStocks.Count))
            .ToList();
        if (gaSubset.Count == 0) gaSubset = allStocks;

        // 2. Evolve 10-Gene Smart Money GA on Training Block (chronological, embargoed from OOS)
        StatusMessage = $"Evolving 10-gene Smart Money chromosome ({PopulationSize} pop x {Generations} gens across {gaSubset.Count} liquid Nifty 500 stocks)...";
        var rng = new Random(20260420);
        var pop = new List<SmartMoneyGaGenome>(PopulationSize)
        {
            new SmartMoneyGaGenome() // Seed baseline default chromosome
        };

        while (pop.Count < PopulationSize)
            pop.Add(RandomGenome(rng));

        SmartMoneyGaGenome bestGenome = pop[0].Clone();
        double bestTrainFitness = double.NegativeInfinity;

        for (int gen = 0; gen < Generations; gen++)
        {
            ct.ThrowIfCancellationRequested();
            StatusMessage = $"Smart Money GA Generation {gen + 1}/{Generations}...";

            var scores = new double[pop.Count];
            Parallel.For(0, pop.Count, idx =>
            {
                var m = EvaluateGenomeRange(gaSubset, benchmark, pop[idx], isOutOfSample: false);
                scores[idx] = m.ComputeFitness(pop[idx]);
            });

            // Rank population descending
            var order = Enumerable.Range(0, pop.Count)
                .OrderByDescending(i => scores[i])
                .ToArray();

            if (scores[order[0]] > bestTrainFitness)
            {
                bestTrainFitness = scores[order[0]];
                bestGenome = pop[order[0]].Clone();
            }

            if (gen == Generations - 1) break;

            // Elitism (top 4) + Tournament + BLX-alpha Crossover + Annealed Mutation
            double mutSigma = 0.22 * (1.0 - (double)gen / Generations) + 0.04;
            var nextPop = new List<SmartMoneyGaGenome>(PopulationSize);
            for (int e = 0; e < Math.Min(4, pop.Count); e++)
                nextPop.Add(pop[order[e]].Clone());

            // Inject 2 random immigrants to prevent premature convergence
            nextPop.Add(RandomGenome(rng));
            nextPop.Add(RandomGenome(rng));

            while (nextPop.Count < PopulationSize)
            {
                var p1 = TournamentSelect(pop, scores, rng);
                var p2 = TournamentSelect(pop, scores, rng);
                var child = CrossoverAndMutate(p1, p2, mutSigma, rng);
                nextPop.Add(child);
            }

            pop = nextPop;
        }

        // 2.5 Fit Training-Only 7-Feature Logistic Calibration (zero OOS leakage!)
        StatusMessage = "Fitting training-only 7-feature logistic calibration on evolved Smart Money genome...";
        FitPlattCalibrationOnTrain(allStocks.Where(s => s.TrainEndIdx >= 70).ToList(), benchmark, bestGenome);

        // 3. Full Out-of-Sample Evaluation across ALL stocks (strictly disjoint calendar block)
        StatusMessage = $"Validating evolved 10-gene Smart Money genome Out-of-Sample across {allStocks.Count} stocks...";
        var oosMetrics = EvaluateGenomeRange(allStocks, benchmark, bestGenome, isOutOfSample: true);

        // 4. Live Today Scan across ALL stocks using evolved genome (Section 10 ranking)
        StatusMessage = $"Scanning {allStocks.Count} stocks for Today's Early Smart Money Opportunities & Distribution Warnings...";
        var oppBag = new ConcurrentBag<SmartMoneyOpportunityItem>();
        var distBag = new ConcurrentBag<SmartMoneyOpportunityItem>();

        Parallel.ForEach(allStocks, stock =>
        {
            var analysis = SmartMoneyDetectorService.AnalyzeSeries(stock.Quotes, benchmark, bestGenome);
            var lastClose = stock.Quotes[^1].Close;

            // Section 10 Early Entry Advantage Ranking:
            // Rewards young age, high remaining life, strong 5D continuation & sustained trend,
            // high accumulation score, low extension from Day 0, and penalizes late-stage / distribution risk.
            if (analysis.CurrentPhase is "Initial Buying" or "Active Accumulation" or "Breakout After Accumulation"
                && analysis.DistributionRisk != "High"
                && analysis.ContinuationProb5dPct >= 53
                && analysis.AccumulationScore >= 56)
            {
                double earlyAgeBonus = analysis.AccumulationAgeDays <= 3 ? 16.0
                    : analysis.AccumulationAgeDays <= 6 ? 8.0
                    : Math.Max(-14.0, (7 - analysis.AccumulationAgeDays) * 2.5);
                double remLifeScore = Math.Min(24.0, (double)analysis.ExpectedRemainingDays * 3.2);
                double extPenalty = Math.Max(0.0, (double)analysis.PriceChangeSinceDay0Pct - bestGenome.MaxEarlyPriceExtensionPct) * 2.5;
                double distPenalty = analysis.DistributionRisk == "Moderate" ? 10.0 : 0.0;

                double rankScore =
                    0.30 * analysis.AccumulationScore +
                    0.26 * analysis.ContinuationProb5dPct +
                    0.22 * analysis.SustainedTrendProbPct +
                    0.12 * analysis.AbsorptionScore +
                    earlyAgeBonus +
                    remLifeScore -
                    extPenalty -
                    distPenalty;

                oppBag.Add(new SmartMoneyOpportunityItem
                {
                    Symbol = stock.Symbol,
                    CompanyName = stock.CompanyName,
                    Sector = stock.Sector,
                    CurrentPrice = Math.Round(lastClose, 2),
                    AccumulationScore = analysis.AccumulationScore,
                    CurrentPhase = analysis.CurrentPhase,
                    AccumulationAgeDays = analysis.AccumulationAgeDays,
                    ExpectedRemainingDays = analysis.ExpectedRemainingDays,
                    ContinuationProb5dPct = analysis.ContinuationProb5dPct,
                    SustainedTrendProbPct = analysis.SustainedTrendProbPct,
                    DistributionRisk = analysis.DistributionRisk,
                    PriceChangeSinceDay0Pct = analysis.PriceChangeSinceDay0Pct,
                    RelativeVolume = analysis.RelativeVolume,
                    RelativeStrength10dPct = analysis.RelativeStrength10dPct,
                    OpportunityRankScore = Math.Round((decimal)rankScore, 1),
                    Summary = analysis.Summary
                });
            }
            else if (analysis.CurrentPhase == "Distribution" || analysis.DistributionRisk == "High")
            {
                distBag.Add(new SmartMoneyOpportunityItem
                {
                    Symbol = stock.Symbol,
                    CompanyName = stock.CompanyName,
                    Sector = stock.Sector,
                    CurrentPrice = Math.Round(lastClose, 2),
                    AccumulationScore = analysis.DistributionScore, // Display distribution severity in score column
                    CurrentPhase = analysis.CurrentPhase,
                    AccumulationAgeDays = analysis.AccumulationAgeDays,
                    ExpectedRemainingDays = 0m,
                    ContinuationProb5dPct = analysis.ContinuationProb5dPct,
                    SustainedTrendProbPct = analysis.SustainedTrendProbPct,
                    DistributionRisk = analysis.DistributionRisk,
                    PriceChangeSinceDay0Pct = analysis.PriceChangeSinceDay0Pct,
                    RelativeVolume = analysis.RelativeVolume,
                    RelativeStrength10dPct = analysis.RelativeStrength10dPct,
                    OpportunityRankScore = analysis.DistributionScore,
                    Summary = analysis.Summary
                });
            }
        });

        var topOpps = oppBag
            .OrderByDescending(x => x.OpportunityRankScore)
            .Take(30)
            .ToList();
        for (int i = 0; i < topOpps.Count; i++) topOpps[i].Rank = i + 1;

        var topDist = distBag
            .OrderByDescending(x => x.OpportunityRankScore)
            .Take(15)
            .ToList();
        for (int i = 0; i < topDist.Count; i++) topDist[i].Rank = i + 1;

        // Build Section 9C Probability Calibration Table (realistic equity continuation bands)
        string[] bandLabels = { "< 45%", "45% - 53%", "53% - 60%", "60%+" };
        var calBins = new List<SmartMoneyCalibrationBin>(4);
        for (int b = 0; b < 4; b++)
        {
            int cnt = oosMetrics.BinCount[b];
            calBins.Add(new SmartMoneyCalibrationBin
            {
                PredictedBand = bandLabels[b],
                SampleCount = cnt,
                AvgPredictedProbPct = cnt > 0 ? Math.Round((decimal)(oosMetrics.BinPredSum[b] / cnt), 1) : 0m,
                ActualContinuationRatePct = cnt > 0 ? Math.Round((decimal)((double)oosMetrics.BinActualCont[b] / cnt * 100.0), 1) : 0m,
                AvgForward10dReturnPct = cnt > 0 ? Math.Round((decimal)(oosMetrics.BinFwd10Sum[b] / cnt), 2) : 0m
            });
        }

        double oosFitness = oosMetrics.ComputeFitness(bestGenome);
        bool calibratedMonotonic =
            calBins[3].SampleCount > 0 && calBins[1].SampleCount > 0 &&
            calBins[3].ActualContinuationRatePct >= calBins[1].ActualContinuationRatePct - 3m;

        string verdict = oosMetrics.Ga1PrecisionPct >= 56 && oosMetrics.AvgFwd10dPct > 0.5 && oosMetrics.Ga2AccuracyPct >= 55
            ? $"VALIDATED OOS EDGE: {oosMetrics.Ga1PrecisionPct:F1}% early accumulation follow-through (+{oosMetrics.AvgFwd10dPct:F2}% avg 10D return), {oosMetrics.Ga2AccuracyPct:F1}% continuation accuracy, {oosMetrics.Ga3DurationMae:F1}d duration MAE{(calibratedMonotonic ? ", well-calibrated survival bands." : ".")}"
            : oosMetrics.Ga1PrecisionPct >= 50
                ? $"MODERATE OOS SIGNAL: {oosMetrics.Ga1PrecisionPct:F1}% follow-through ({oosMetrics.AvgFwd10dPct:+0.00;-0.00;0.00}% avg 10D), {oosMetrics.Ga2AccuracyPct:F1}% continuation accuracy — combine with trend/MACD & anti-trap filters."
                : $"MIXED OOS REGIME: {oosMetrics.Ga1PrecisionPct:F1}% follow-through in recent hold-out — use Smart Money footprints primarily for early absorption screening and Distribution Risk avoidance.";

        sw.Stop();

        return new SmartMoneyGaReport
        {
            ElapsedSeconds = Math.Round(sw.Elapsed.TotalSeconds, 2),
            StocksScanned = allStocks.Count,
            HistoricalEpisodesMined = oosMetrics.TotalEpisodes,
            TrainPeriod = minTrainDate < DateTime.MaxValue ? $"{minTrainDate:yyyy-MM-dd} to {maxTrainDate:yyyy-MM-dd}" : "N/A",
            OutOfSamplePeriod = minTestDate < DateTime.MaxValue ? $"{minTestDate:yyyy-MM-dd} to {maxTestDate:yyyy-MM-dd}" : "N/A",
            EvolvedGenome = bestGenome,
            Ga1EarlyDetectionPrecisionPct = Math.Round((decimal)oosMetrics.Ga1PrecisionPct, 1),
            Ga1AvgEarlyEntryExtensionPct = Math.Round((decimal)oosMetrics.Ga1AvgExtPct, 2),
            Ga2OosContinuationAccuracyPct = Math.Round((decimal)oosMetrics.Ga2AccuracyPct, 1),
            Ga3DurationMaeDays = Math.Round((decimal)oosMetrics.Ga3DurationMae, 2),
            Ga4DistributionAvoidanceDropPct = Math.Round((decimal)oosMetrics.Ga4AvgDropAvoidedPct, 2),
            OosAvg10dReturnAfterSignalPct = Math.Round((decimal)oosMetrics.AvgFwd10dPct, 2),
            OosPositiveFollowThroughPct = Math.Round((decimal)oosMetrics.Ga1PrecisionPct, 1),
            OosFitnessScore = Math.Round((decimal)oosFitness, 2),
            ProbabilityCalibration = calBins,
            TopAccumulationOpportunities = topOpps,
            HighDistributionWarnings = topDist,
            HonestVerdict = verdict
        };
    }

    private static EvalMetrics EvaluateGenomeRange(
        List<PreparedStock> stocks,
        List<StockQuote> benchmark,
        SmartMoneyGaGenome genome,
        bool isOutOfSample)
    {
        var agg = new EvalMetrics();
        object mergeLock = new();

        Parallel.ForEach(
            stocks,
            () => new EvalMetrics(),
            (stock, loopState, local) =>
            {
                var features = SmartMoneyDetectorService.ComputeCausalFeatures(stock.Quotes, benchmark, genome, out bool hasBench);
                var episodes = SmartMoneyDetectorService.DetectCausalEpisodes(features, genome, out _, out _, out _);

                int rangeStart = isOutOfSample ? stock.TestStartIdx : 30;
                int rangeEnd = isOutOfSample ? features.Length - 11 : stock.TrainEndIdx - 11;
                if (rangeEnd <= rangeStart) return local;

                // Strictly causal KM survival curve built ONLY from completed episodes strictly prior to evaluation block
                var priorCompleted = new List<SmartMoneyDetectorService.HistoricalEpisode>();
                foreach (var ep in episodes)
                {
                    if (!ep.Censored && ep.EndIdx < rangeStart)
                        priorCompleted.Add(ep);
                }

                // Track evaluated episodes inside [rangeStart, rangeEnd]
                foreach (var ep in episodes)
                {
                    if (ep.Censored) continue;
                    if (ep.TriggerIdx < rangeStart || ep.TriggerIdx > rangeEnd) continue;

                    local.TotalEpisodes++;
                    if (ep.PositiveFollowThrough) local.PositiveEpisodes++;
                    if (ep.Forward10dReturnPct <= -3.0) local.FalseBreakdowns++;
                    local.SumEntryExtensionPct += ep.EntryExtensionPct;
                    local.SumForward10dReturnPct += ep.Forward10dReturnPct;

                    // Compute causal KM survival using episodes completed strictly BEFORE this episode's trigger
                    double[] km = SmartMoneyDetectorService.ComputeKaplanMeierSurvival(priorCompleted, maxDays: 25);

                    int evalIdx = ep.TriggerIdx;
                    int ageAtEval = Math.Max(0, evalIdx - ep.Day0Idx);
                    var f = features[evalIdx];
                    int accumScore = Math.Clamp((int)Math.Round(f.AccumBarScore), 0, 100);
                    int distScore = Math.Clamp((int)Math.Round(f.DistBarScore), 0, 100);

                    int accumSess10 = 0;
                    int s10Start = Math.Max(0, evalIdx - 9);
                    for (int k = s10Start; k <= evalIdx; k++)
                        if (features[k].AccumBarScore >= 52 && features[k].DistBarScore < 52) accumSess10++;

                    int clampedAge = Math.Clamp(ageAtEval, 0, 20);
                    double sAtT = Math.Max(0.05, km[clampedAge]);
                    double kmBase5d = Math.Clamp(km[Math.Min(25, clampedAge + 5)] / sAtT, 0.05, 0.95);

                    double rawLogit = SmartMoneyDetectorService.ComputeContinuationLogit(
                        f, accumScore, distScore, accumSess10, ageAtEval, ep.EntryExtensionPct, kmBase5d, genome, hasBench);
                    double pred5d = SmartMoneyDetectorService.ApplyPlattCalibration(rawLogit, genome);

                    double equivHazard = Math.Clamp(
                        Math.Log(Math.Clamp(pred5d, 0.04, 0.95)) / Math.Log(Math.Clamp(kmBase5d, 0.05, 0.94)),
                        0.35, 3.20);

                    double predRem = 0.0;
                    for (int k = 1; k <= 16; k++)
                    {
                        int tgt = Math.Min(25, clampedAge + k);
                        predRem += Math.Clamp(Math.Pow(Math.Clamp(km[tgt] / sAtT, 0.02, 0.99), equivHazard), 0.03, 0.95);
                    }

                    int actualRemaining = Math.Max(0, ep.EndIdx - evalIdx);
                    bool actualContinued = ep.TrueBullishContinuation;

                    local.ContSamples++;
                    if ((pred5d >= 0.50) == actualContinued) local.ContCorrect++;
                    double y = actualContinued ? 1.0 : 0.0;
                    local.SumBrier += (pred5d - y) * (pred5d - y);

                    local.DurSamples++;
                    local.SumDurAbsErr += Math.Abs(predRem - Math.Min(16, actualRemaining));

                    // Calibration bin (Section 9C: <45%, 45-53%, 53-60%, 60%+)
                    double predPct = pred5d * 100.0;
                    int bin = predPct < 45.0 ? 0 : predPct < 53.0 ? 1 : predPct < 60.0 ? 2 : 3;
                    local.BinCount[bin]++;
                    local.BinPredSum[bin] += predPct;
                    if (actualContinued) local.BinActualCont[bin]++;
                    local.BinFwd10Sum[bin] += ep.Forward10dReturnPct;

                    if (ep.EndIdx <= rangeEnd)
                        priorCompleted.Add(ep);
                }

                // GA 4: Evaluate EARLY Distribution warnings near highs (cooldown of 10 bars)
                int lastDistBar = -100;
                for (int i = rangeStart; i <= rangeEnd; i++)
                {
                    if (i - lastDistBar < 10) continue;
                    var f = features[i];
                    bool nearHighs = f.Close >= f.High20Prior * 0.90 || f.High >= f.High20Prior * 0.95;
                    if (nearHighs && f.DistBarScore >= 64.0 && f.DistBarScore > f.AccumBarScore + 10.0 && f.Close > 0)
                    {
                        lastDistBar = i;
                        double fwd10 = (features[i + 10].Close - f.Close) / f.Close * 100.0;
                        local.DistSignals++;
                        local.SumDistForward10dReturnPct += fwd10;
                        if (fwd10 <= 0.5) local.DistCorrectAvoid++;
                    }
                }

                return local;
            },
            local =>
            {
                lock (mergeLock)
                {
                    agg.TotalEpisodes += local.TotalEpisodes;
                    agg.PositiveEpisodes += local.PositiveEpisodes;
                    agg.FalseBreakdowns += local.FalseBreakdowns;
                    agg.SumEntryExtensionPct += local.SumEntryExtensionPct;
                    agg.SumForward10dReturnPct += local.SumForward10dReturnPct;
                    agg.ContSamples += local.ContSamples;
                    agg.ContCorrect += local.ContCorrect;
                    agg.SumBrier += local.SumBrier;
                    agg.DurSamples += local.DurSamples;
                    agg.SumDurAbsErr += local.SumDurAbsErr;
                    agg.DistSignals += local.DistSignals;
                    agg.DistCorrectAvoid += local.DistCorrectAvoid;
                    agg.SumDistForward10dReturnPct += local.SumDistForward10dReturnPct;
                    for (int b = 0; b < 4; b++)
                    {
                        agg.BinCount[b] += local.BinCount[b];
                        agg.BinPredSum[b] += local.BinPredSum[b];
                        agg.BinActualCont[b] += local.BinActualCont[b];
                        agg.BinFwd10Sum[b] += local.BinFwd10Sum[b];
                    }
                }
            });

        return agg;
    }

    /// <summary>
    /// Fits exact L2-regularized 7-feature logistic calibration strictly on the chronological Training Block
    /// (zero out-of-sample leakage!) via 8x8 Newton-Raphson.
    /// </summary>
    private static void FitPlattCalibrationOnTrain(
        List<PreparedStock> trainStocks,
        List<StockQuote> benchmark,
        SmartMoneyGaGenome genome)
    {
        if (trainStocks.Count == 0) return;

        var samples = new ConcurrentBag<(double[] Feats, double Label)>();
        Parallel.ForEach(trainStocks, stock =>
        {
            int rangeEnd = stock.TrainEndIdx - 11;
            if (rangeEnd <= 35) return;

            var features = SmartMoneyDetectorService.ComputeCausalFeatures(stock.Quotes, benchmark, genome, out bool hasBench);
            var episodes = SmartMoneyDetectorService.DetectCausalEpisodes(features, genome, out _, out _, out _);
            var priorCompleted = new List<SmartMoneyDetectorService.HistoricalEpisode>();

            foreach (var ep in episodes)
            {
                if (ep.Censored) continue;
                if (ep.TriggerIdx < 30 || ep.TriggerIdx > rangeEnd) continue;

                double[] km = SmartMoneyDetectorService.ComputeKaplanMeierSurvival(priorCompleted, maxDays: 25);
                int evalIdx = ep.TriggerIdx;
                int ageAtEval = Math.Max(0, evalIdx - ep.Day0Idx);
                var f = features[evalIdx];
                int distScore = Math.Clamp((int)Math.Round(f.DistBarScore), 0, 100);

                int clampedAge = Math.Clamp(ageAtEval, 0, 20);
                double sAtT = Math.Max(0.05, km[clampedAge]);
                double kmBase5d = Math.Clamp(km[Math.Min(25, clampedAge + 5)] / sAtT, 0.05, 0.95);

                var fv = new double[SmartMoneyDetectorService.CalibrationFeatureCount];
                SmartMoneyDetectorService.ExtractCalibrationFeatures(f, distScore, ep.EntryExtensionPct, kmBase5d, hasBench, fv);
                samples.Add((fv, ep.TrueBullishContinuation ? 1.0 : 0.0));

                if (ep.EndIdx <= rangeEnd)
                    priorCompleted.Add(ep);
            }
        });

        var list = samples.ToList();
        int d = SmartMoneyDetectorService.CalibrationFeatureCount;
        if (list.Count < 40)
        {
            genome.CalibrationSlope = 1.0;
            genome.CalibrationIntercept = 0.0;
            return;
        }

        int m = d + 1;
        var theta = new double[m];
        const double l2 = 0.005; // Light regularization preserves true feature separation without overfitting
        int n = list.Count;

        double posRate = Math.Clamp(list.Average(s => s.Label), 0.05, 0.95);
        theta[d] = Math.Log(posRate / (1.0 - posRate));

        var grad = new double[m];
        var hess = new double[m, m];
        var xRow = new double[m];

        for (int iter = 0; iter < 15; iter++)
        {
            Array.Clear(grad, 0, m);
            Array.Clear(hess, 0, m * m);

            foreach (var (fv, y) in list)
            {
                double lin = theta[d];
                for (int j = 0; j < d; j++)
                {
                    xRow[j] = fv[j];
                    lin += theta[j] * fv[j];
                }
                xRow[d] = 1.0;

                lin = Math.Clamp(lin, -10.0, 10.0);
                double p = 1.0 / (1.0 + Math.Exp(-lin));
                double err = p - y;
                double wt = Math.Max(1e-5, p * (1.0 - p));

                for (int r = 0; r < m; r++)
                {
                    grad[r] += err * xRow[r];
                    double wx = wt * xRow[r];
                    for (int c = r; c < m; c++)
                        hess[r, c] += wx * xRow[c];
                }
            }

            for (int r = 0; r < m; r++)
            {
                grad[r] /= n;
                if (r < d) grad[r] += l2 * theta[r];
                for (int c = r; c < m; c++)
                {
                    hess[r, c] /= n;
                    if (r == c) hess[r, c] += (r < d ? l2 : 1e-4);
                    hess[c, r] = hess[r, c];
                }
            }

            var delta = SolveLinearSystem(hess, grad, m);
            if (delta == null) break;

            double maxStep = 0.0;
            for (int r = 0; r < m; r++)
            {
                double step = Math.Clamp(delta[r], -1.0, 1.0);
                theta[r] = Math.Clamp(theta[r] - step, r < d ? -1.5 : -2.5, r < d ? 1.5 : 2.5);
                maxStep = Math.Max(maxStep, Math.Abs(step));
            }
            if (maxStep < 1e-5) break;
        }

        genome.CalibrationSlope = 1.0;
        genome.CalibrationIntercept = Math.Round(theta[d], 4);
        genome.CalibrationWeights = Enumerable.Range(0, d).Select(j => Math.Round(theta[j], 4)).ToArray();
    }

    private static double[]? SolveLinearSystem(double[,] aIn, double[] bIn, int n)
    {
        var a = (double[,])aIn.Clone();
        var b = (double[])bIn.Clone();

        for (int col = 0; col < n; col++)
        {
            int pivot = col;
            double maxVal = Math.Abs(a[col, col]);
            for (int r = col + 1; r < n; r++)
            {
                double v = Math.Abs(a[r, col]);
                if (v > maxVal) { maxVal = v; pivot = r; }
            }
            if (maxVal < 1e-12) return null;

            if (pivot != col)
            {
                for (int c = col; c < n; c++) (a[col, c], a[pivot, c]) = (a[pivot, c], a[col, c]);
                (b[col], b[pivot]) = (b[pivot], b[col]);
            }

            double diag = a[col, col];
            for (int r = col + 1; r < n; r++)
            {
                double factor = a[r, col] / diag;
                for (int c = col; c < n; c++) a[r, c] -= factor * a[col, c];
                b[r] -= factor * b[col];
            }
        }

        var x = new double[n];
        for (int r = n - 1; r >= 0; r--)
        {
            double sum = b[r];
            for (int c = r + 1; c < n; c++) sum -= a[r, c] * x[c];
            x[r] = sum / a[r, r];
        }
        return x;
    }

    private static SmartMoneyGaGenome RandomGenome(Random rng)
    {
        var v = new double[SmartMoneyGaGenome.Lower.Length];
        for (int i = 0; i < v.Length; i++)
            v[i] = SmartMoneyGaGenome.Lower[i] + rng.NextDouble() * (SmartMoneyGaGenome.Upper[i] - SmartMoneyGaGenome.Lower[i]);
        return SmartMoneyGaGenome.FromVector(v);
    }

    private static SmartMoneyGaGenome TournamentSelect(List<SmartMoneyGaGenome> pop, double[] scores, Random rng)
    {
        int best = rng.Next(pop.Count);
        for (int t = 0; t < 2; t++)
        {
            int cand = rng.Next(pop.Count);
            if (scores[cand] > scores[best]) best = cand;
        }
        return pop[best];
    }

    private static SmartMoneyGaGenome CrossoverAndMutate(SmartMoneyGaGenome a, SmartMoneyGaGenome b, double mutSigma, Random rng)
    {
        var va = a.ToVector();
        var vb = b.ToVector();
        var vc = new double[va.Length];
        const double alpha = 0.25;

        for (int i = 0; i < va.Length; i++)
        {
            double lo = Math.Min(va[i], vb[i]);
            double hi = Math.Max(va[i], vb[i]);
            double span = hi - lo;
            double val = (lo - alpha * span) + rng.NextDouble() * (span * (1.0 + 2.0 * alpha));

            if (rng.NextDouble() < 0.30)
            {
                double u1 = 1.0 - rng.NextDouble();
                double u2 = 1.0 - rng.NextDouble();
                double z = Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Sin(2.0 * Math.PI * u2);
                val += z * mutSigma * (SmartMoneyGaGenome.Upper[i] - SmartMoneyGaGenome.Lower[i]);
            }

            vc[i] = val;
        }

        return SmartMoneyGaGenome.FromVector(vc);
    }

    private void TryLoadPersistedReport()
    {
        try
        {
            if (File.Exists(_reportPath))
            {
                var json = File.ReadAllText(_reportPath);
                _latestReport = JsonSerializer.Deserialize<SmartMoneyGaReport>(json);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not load persisted smart_money_ga_latest.json");
        }
    }
}
