using System.Collections.Concurrent;
using IndianStockAnalyzer.Models;

namespace IndianStockAnalyzer.Services.Evolution;

public interface IEvolutionEngineService
{
    EvolutionExperimentRecord? GetCurrentExperiment();
    EvolutionExperimentRecord? GetLatestCompletedExperiment(string? marketRegime = null);
    Task<EvolutionExperimentRecord> StartExperimentAsync(EvolutionConfig? config = null, CancellationToken ct = default, bool ifNotRunning = false);
    bool PauseCurrentExperiment();
    Task<bool> ResumeExperimentAsync(string? experimentId = null, CancellationToken ct = default);
    bool CancelCurrentExperiment();
    Task<EvolutionExperimentRecord?> InitializeFromPersistenceAsync(CancellationToken ct = default);
    Task<List<EvolutionExperimentRecord>> ListExperimentsAsync(CancellationToken ct = default);
    Task<List<ApprovedAlgorithmRecord>> GetApprovedRegistryAsync(CancellationToken ct = default);
}

/// <summary>
/// Multi-stage self-evolving Nifty 500 research engine with configurable population/generations/multi-seed
/// search, adaptive mutation/crossover, diversity & stagnation monitoring, walk-forward + untouched holdout
/// validation, hierarchical sector/stock adaptation, and disk checkpoint recovery.
/// </summary>
public class EvolutionEngineService : IEvolutionEngineService
{
    private readonly IUniverseDataService _universeDataService;
    private readonly IMarketRegimeService _regimeService;
    private readonly ITechnicalIndicatorService _indicatorService;
    private readonly IStrategyGenomeService _genomeService;
    private readonly IGeneticOperatorsService _operators;
    private readonly IBacktestingEngineService _backtester;
    private readonly IPortfolioSimulationService _portfolioSim;
    private readonly IFitnessEvaluationService _fitness;
    private readonly IWalkForwardValidationService _walkForward;
    private readonly IStrategyApprovalService _approvalService;
    private readonly IEvolutionPersistenceService _persistence;
    private readonly IEvolutionReportingService _reporting;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<EvolutionEngineService> _logger;

    private readonly object _runLock = new();
    private EvolutionExperimentRecord? _currentExperiment;
    private EvolutionExperimentRecord? _lastCompletedExperiment;
    private readonly ConcurrentDictionary<string, EvolutionExperimentRecord> _completedByRegime = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _runCts;

    public EvolutionEngineService(
        IUniverseDataService universeDataService,
        IMarketRegimeService regimeService,
        ITechnicalIndicatorService indicatorService,
        IStrategyGenomeService genomeService,
        IGeneticOperatorsService operators,
        IBacktestingEngineService backtester,
        IPortfolioSimulationService portfolioSim,
        IFitnessEvaluationService fitness,
        IWalkForwardValidationService walkForward,
        IStrategyApprovalService approvalService,
        IEvolutionPersistenceService persistence,
        IEvolutionReportingService reporting,
        IHostApplicationLifetime lifetime,
        ILogger<EvolutionEngineService> logger)
    {
        _universeDataService = universeDataService;
        _regimeService = regimeService;
        _indicatorService = indicatorService;
        _genomeService = genomeService;
        _operators = operators;
        _backtester = backtester;
        _portfolioSim = portfolioSim;
        _fitness = fitness;
        _walkForward = walkForward;
        _approvalService = approvalService;
        _persistence = persistence;
        _reporting = reporting;
        _lifetime = lifetime;
        _logger = logger;
    }

    public EvolutionExperimentRecord? GetCurrentExperiment() => _currentExperiment;

    public EvolutionExperimentRecord? GetLatestCompletedExperiment(string? marketRegime = null)
    {
        if (!string.IsNullOrWhiteSpace(marketRegime))
        {
            string norm = GeneticOperatorsService.NormalizeTargetRegime(marketRegime);
            if (norm != "all" && _completedByRegime.TryGetValue(norm, out var regimeExp) && regimeExp.StockReports.Count > 0)
            {
                return regimeExp;
            }
            if (_completedByRegime.TryGetValue("all", out var allExp) && allExp.StockReports.Count > 0)
            {
                return allExp;
            }
        }

        if (_currentExperiment != null && !_currentExperiment.IsRunning && _currentExperiment.StockReports.Count > 0)
        {
            return _currentExperiment;
        }
        return _lastCompletedExperiment ?? _currentExperiment;
    }

    public async Task<EvolutionExperimentRecord?> InitializeFromPersistenceAsync(CancellationToken ct = default)
    {
        if (_currentExperiment != null) return _currentExperiment;
        var all = await _persistence.ListExperimentsAsync(ct);
        foreach (var exp in all
                     .Where(e => e.StockReports.Count > 0)
                     .OrderByDescending(e => e.CompletedAtUtc ?? e.StartedAtUtc))
        {
            string key = GeneticOperatorsService.NormalizeTargetRegime(exp.Config?.TargetMarketRegime);
            _completedByRegime.TryAdd(key, exp);
            _lastCompletedExperiment ??= exp;
        }

        var latest = all
            .OrderByDescending(e => e.StockReports.Count > 0 || e.IsRunning)
            .ThenByDescending(e => e.StartedAtUtc)
            .FirstOrDefault();
        if (latest != null)
        {
            if (latest.IsRunning)
            {
                latest.IsRunning = false;
                latest.IsPaused = true;
                latest.LifecycleState = "PAUSED";
                latest.StatusMessage = $"Recovered checkpoint at Generation {latest.CurrentGeneration}/{latest.TotalGenerations}. Click Resume to continue.";
                await _persistence.SaveExperimentAsync(latest, ct);
            }
            _currentExperiment = latest;
        }
        return _currentExperiment;
    }

    public Task<List<EvolutionExperimentRecord>> ListExperimentsAsync(CancellationToken ct = default)
        => _persistence.ListExperimentsAsync(ct);

    public Task<List<ApprovedAlgorithmRecord>> GetApprovedRegistryAsync(CancellationToken ct = default)
        => _persistence.LoadApprovedRegistryAsync(ct);

    public async Task<EvolutionExperimentRecord> StartExperimentAsync(EvolutionConfig? config = null, CancellationToken ct = default, bool ifNotRunning = false)
    {
        var cfg = NormalizeConfig(config ?? new EvolutionConfig());

        EvolutionExperimentRecord record;
        CancellationTokenSource linkedCts;
        lock (_runLock)
        {
            if (ifNotRunning && _currentExperiment != null && _currentExperiment.IsRunning)
            {
                return _currentExperiment;
            }

            if (_currentExperiment != null && _currentExperiment.IsRunning)
            {
                _currentExperiment.IsCancelled = true;
                _currentExperiment.IsRunning = false;
                _currentExperiment.LifecycleState = "CANCELLED";
                _currentExperiment.StatusMessage = "Superseded by a new evolution experiment.";
                _runCts?.Cancel();
            }

            record = new EvolutionExperimentRecord
            {
                Config = cfg,
                TotalGenerations = cfg.Generations * cfg.RandomSeeds.Length,
                LifecycleState = "RESEARCHING",
                IsRunning = true,
                StatusMessage = "Loading & validating full Nifty 500 historical OHLCV dataset..."
            };

            _currentExperiment = record;
            _runCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.ApplicationStopping);
            linkedCts = _runCts;
        }

        await _persistence.SaveExperimentAsync(record, ct);
        _ = Task.Run(() => ExecuteExperimentLoopAsync(record, startFromCheckpoint: false, linkedCts.Token));
        return record;
    }

    public bool PauseCurrentExperiment()
    {
        lock (_runLock)
        {
            if (_currentExperiment == null || !_currentExperiment.IsRunning) return false;
            _currentExperiment.IsPaused = true;
            _currentExperiment.IsRunning = false;
            _currentExperiment.LifecycleState = "PAUSED";
            _currentExperiment.StatusMessage = $"Paused at Generation {_currentExperiment.CurrentGeneration}/{_currentExperiment.TotalGenerations}.";
            _runCts?.Cancel();
            return true;
        }
    }

    public async Task<bool> ResumeExperimentAsync(string? experimentId = null, CancellationToken ct = default)
    {
        EvolutionExperimentRecord? target = !string.IsNullOrWhiteSpace(experimentId)
            ? await _persistence.LoadExperimentAsync(experimentId, ct)
            : (_currentExperiment ?? await _persistence.LoadLatestExperimentAsync(ct));

        if (target == null || target.IsRunning || target.CompletedAtUtc.HasValue) return false;

        CancellationTokenSource linkedCts;
        lock (_runLock)
        {
            target.IsPaused = false;
            target.IsCancelled = false;
            target.IsRunning = true;
            target.LifecycleState = "TRAINING";
            target.StatusMessage = $"Resuming from Generation {target.CurrentGeneration}/{target.TotalGenerations}...";
            _currentExperiment = target;
            _runCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.ApplicationStopping);
            linkedCts = _runCts;
        }

        await _persistence.SaveExperimentAsync(target, ct);
        _ = Task.Run(() => ExecuteExperimentLoopAsync(target, startFromCheckpoint: true, linkedCts.Token));
        return true;
    }

    public bool CancelCurrentExperiment()
    {
        lock (_runLock)
        {
            if (_currentExperiment == null) return false;
            if (_currentExperiment.IsRunning)
            {
                _currentExperiment.IsCancelled = true;
                _currentExperiment.IsRunning = false;
                _currentExperiment.LifecycleState = "CANCELLED";
                _currentExperiment.StatusMessage = "Evolution cancelled by user.";
                _runCts?.Cancel();
                return true;
            }
            return false;
        }
    }

    private async Task ExecuteExperimentLoopAsync(EvolutionExperimentRecord record, bool startFromCheckpoint, CancellationToken ct)
    {
        try
        {
            var cfg = record.Config;

            // Phase 3: Full 500-stock Data Readiness & Causal Precomputation
            record.LifecycleState = "RESEARCHING";
            record.StatusMessage = "Fetching & validating Nifty 500 historical OHLCV data...";
            var dataset = await _universeDataService.LoadAndValidateUniverseAsync(
                cfg.HistoricalRange,
                (done, total, msg) =>
                {
                    record.StatusMessage = msg;
                },
                ct);

            record.DataReadiness = dataset.ReadinessReport;
            await _persistence.SaveExperimentAsync(record, ct);

            var (niftyMap, regimeMap) = _regimeService.BuildCausalRegimeTimeline(dataset);
            var precomputedBySymbol = new ConcurrentDictionary<string, PrecomputedStockData>(StringComparer.OrdinalIgnoreCase);

            var eligibleStocksRaw = dataset.Stocks.Values.Where(s => s.Readiness.EligibleForSwing).ToList();
            Parallel.ForEach(eligibleStocksRaw, stock =>
            {
                precomputedBySymbol[stock.Metadata.Symbol] = _indicatorService.PrecomputeStock(stock, niftyMap, regimeMap);
            });

            var precomputedList = precomputedBySymbol.Values.OrderBy(s => s.Symbol, StringComparer.OrdinalIgnoreCase).ToList();
            _indicatorService.PopulateCrossSectionalMomentumRanks(precomputedList);
            var (devStartDt, devEndDt, _, _) = _walkForward.GetGlobalDateBoundaries(precomputedList, cfg);
            if (precomputedList.Count == 0)
            {
                record.LifecycleState = "INSUFFICIENT EVIDENCE";
                record.FinalApprovalStatus = StrategyApprovalStatus.InsufficientEvidence;
                record.ApprovalReason = "No stocks had sufficient clean historical data for optimization.";
                record.IsRunning = false;
                record.CompletedAtUtc = DateTime.UtcNow;
                await _persistence.SaveExperimentAsync(record, ct);
                return;
            }

            // Phase 4: Multi-Seed, Multi-Generation Evolution Engine
            record.LifecycleState = "TRAINING";
            var allEvaluatedPool = new List<EvaluatedCandidate>();
            EvaluatedCandidate? historicalBestOverall = null;
            EvaluatedCandidate? historicalBestSwing = null;
            EvaluatedCandidate? historicalBestPositional = null;

            // If resuming, reconstruct historical elites from saved generation records
            int completedGlobalGens = startFromCheckpoint ? record.GenerationHistory.Count : 0;
            if (startFromCheckpoint && record.GenerationHistory.Count > 0)
            {
                foreach (var gh in record.GenerationHistory)
                {
                    allEvaluatedPool.AddRange(gh.TopElites);
                }
                historicalBestOverall = allEvaluatedPool.OrderByDescending(c => c.CombinedFitness).FirstOrDefault();
                historicalBestSwing = allEvaluatedPool.Where(c => c.Genome.Mode == StrategyMode.Swing).OrderByDescending(c => c.CombinedFitness).FirstOrDefault();
                historicalBestPositional = allEvaluatedPool.Where(c => c.Genome.Mode == StrategyMode.Positional).OrderByDescending(c => c.CombinedFitness).FirstOrDefault();
            }

            int globalGenCounter = 0;
            for (int seedIdx = 0; seedIdx < cfg.RandomSeeds.Length; seedIdx++)
            {
                int seed = cfg.RandomSeeds[seedIdx];
                var rng = new Random(seed);
                var population = _operators.CreateInitialPopulation(cfg.PopulationSize, cfg.Mode, rng, cfg.TargetMarketRegime);
                double adaptiveMutationRate = (double)cfg.InitialMutationRate;
                decimal seedBestFitness = 0m;
                int stagnantGens = 0;

                // Restore population from last checkpoint of this seed if resuming
                int resumeGenStart = 1;
                if (startFromCheckpoint)
                {
                    var seedHistory = record.GenerationHistory.Where(h => h.SeedIndex == seedIdx).OrderBy(h => h.Generation).ToList();
                    if (seedHistory.Count >= cfg.Generations)
                    {
                        globalGenCounter += cfg.Generations;
                        continue;
                    }
                    if (seedHistory.Count > 0)
                    {
                        var lastGen = seedHistory[^1];
                        resumeGenStart = lastGen.Generation + 1;
                        globalGenCounter += seedHistory.Count;
                        seedBestFitness = lastGen.BestFitness;
                        if (lastGen.TopElites.Count > 0)
                        {
                            population = BuildNextPopulation(lastGen.TopElites, cfg, rng, (double)lastGen.AdaptiveMutationRate, lastGen.StagnationDetected, out _, out _, out _);
                        }
                    }
                }

                for (int gen = resumeGenStart; gen <= cfg.Generations; gen++)
                {
                    ct.ThrowIfCancellationRequested();
                    globalGenCounter++;
                    record.CurrentSeedIndex = seedIdx + 1;
                    record.CurrentGeneration = globalGenCounter;
                    record.StatusMessage = $"Seed {seedIdx + 1}/{cfg.RandomSeeds.Length} · Gen {gen}/{cfg.Generations} · Evaluating {cfg.PopulationSize} genomes across {precomputedList.Count} stocks...";

                    // Evaluate entire candidate population across eligible universe (In-Sample & Walk-Forward Dev window; Holdout untouched!)
                    var evaluatedBag = new ConcurrentBag<EvaluatedCandidate>();
                    Parallel.ForEach(
                        population,
                        new ParallelOptions { MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount), CancellationToken = ct },
                        genome =>
                        {
                            var ev = EvaluateCandidateOnDevelopmentWindow(genome, precomputedList, cfg, devStartDt, devEndDt);
                            evaluatedBag.Add(ev);
                        });

                    var ranked = evaluatedBag.OrderByDescending(e => e.CombinedFitness).ToList();
                    allEvaluatedPool.AddRange(ranked.Take(10));

                    var genBest = ranked[0];
                    decimal medianFitness = ranked[ranked.Count / 2].CombinedFitness;
                    decimal worstFitness = ranked[^1].CombinedFitness;

                    var bestSwingInGen = ranked.FirstOrDefault(r => r.Genome.Mode == StrategyMode.Swing);
                    var bestPosInGen = ranked.FirstOrDefault(r => r.Genome.Mode == StrategyMode.Positional);

                    if (historicalBestOverall == null || genBest.CombinedFitness > historicalBestOverall.CombinedFitness)
                    {
                        historicalBestOverall = genBest;
                    }
                    if (bestSwingInGen != null && (historicalBestSwing == null || bestSwingInGen.CombinedFitness > historicalBestSwing.CombinedFitness))
                    {
                        historicalBestSwing = bestSwingInGen;
                    }
                    if (bestPosInGen != null && (historicalBestPositional == null || bestPosInGen.CombinedFitness > historicalBestPositional.CombinedFitness))
                    {
                        historicalBestPositional = bestPosInGen;
                    }

                    bool improved = genBest.CombinedFitness > seedBestFitness + 0.15m;
                    string reason;
                    if (gen == 1)
                    {
                        seedBestFitness = genBest.CombinedFitness;
                        reason = $"Initial diverse population baseline ({genBest.Genome.Summary}).";
                    }
                    else if (improved)
                    {
                        decimal delta = genBest.CombinedFitness - seedBestFitness;
                        seedBestFitness = genBest.CombinedFitness;
                        stagnantGens = 0;
                        adaptiveMutationRate = Math.Max((double)cfg.InitialMutationRate * 0.7, adaptiveMutationRate * 0.9);
                        reason = $"Fitness improved by +{delta:N2} via {genBest.Genome.Origin} (CAGR {genBest.WalkForwardMetrics.PortfolioCagrPercent:N1}%, Sharpe {genBest.WalkForwardMetrics.PortfolioSharpeRatio:N2}, DD {genBest.WalkForwardMetrics.PortfolioMaxDrawdownPercent:N1}%).";
                    }
                    else
                    {
                        stagnantGens++;
                        reason = $"No fitness improvement ({genBest.CombinedFitness:N2} vs peak {seedBestFitness:N2}); stagnation count {stagnantGens}.";
                    }

                    bool stagnation = stagnantGens >= 4;
                    if (stagnation)
                    {
                        adaptiveMutationRate = Math.Min(0.65, adaptiveMutationRate + 0.12);
                        reason += " Stagnation detected: boosted mutation & injected new strategy families.";
                        stagnantGens = 0;
                    }

                    double diversity = _genomeService.ComputePopulationDiversity(population);
                    int eliteCount = Math.Max(2, (int)Math.Ceiling(cfg.PopulationSize * (double)cfg.EliteFraction));
                    var elites = ranked.Take(eliteCount).ToList();

                    population = BuildNextPopulation(elites, cfg, rng, adaptiveMutationRate, stagnation, out int mutCount, out int crossCount, out int expCount);

                    record.GenerationHistory.Add(new GenerationHistoryRecord
                    {
                        SeedIndex = seedIdx,
                        RandomSeed = seed,
                        Generation = gen,
                        PopulationSize = cfg.PopulationSize,
                        StocksEvaluated = precomputedList.Count,
                        BestFitness = genBest.CombinedFitness,
                        MedianFitness = medianFitness,
                        WorstFitness = worstFitness,
                        HistoricalBestFitness = historicalBestOverall.CombinedFitness,
                        PopulationDiversity = (decimal)diversity,
                        MutationCount = mutCount,
                        CrossoverCount = crossCount,
                        ExplorationCount = expCount,
                        StagnationDetected = stagnation,
                        AdaptiveMutationRate = Math.Round((decimal)adaptiveMutationRate, 3),
                        ImprovementReason = reason,
                        BestGenome = genBest.Genome,
                        BestMetrics = genBest.WalkForwardMetrics,
                        TopElites = elites.Take(5).ToList()
                    });

                    record.BestOverallGenome = historicalBestOverall.Genome;
                    record.BestGlobalSwingGenome = (historicalBestSwing ?? historicalBestOverall).Genome;
                    record.BestGlobalPositionalGenome = (historicalBestPositional ?? historicalBestOverall).Genome;
                    record.BestInSampleMetrics = historicalBestOverall.InSampleMetrics;
                    record.StrategyFamilyRankings = _reporting.BuildStrategyFamilyRankings(allEvaluatedPool);

                    await _persistence.SaveExperimentAsync(record, ct);
                }
            }

            // Phase 5: Multi-Fold Walk-Forward + Final Untouched Holdout Validation
            var finalGenome = (historicalBestOverall ?? allEvaluatedPool.OrderByDescending(c => c.CombinedFitness).First()).Genome;
            var finalSwing = (historicalBestSwing ?? historicalBestOverall!).Genome;
            var finalPositional = (historicalBestPositional ?? historicalBestOverall!).Genome;

            record.LifecycleState = "WALK-FORWARD VALIDATION";
            record.StatusMessage = "Running multi-fold chronological walk-forward validation with embargo & untouched holdout...";
            await _persistence.SaveExperimentAsync(record, ct);

            var wfReport = _walkForward.ValidateGenome(precomputedList, finalGenome, cfg);
            record.WalkForwardReport = wfReport;

            record.LifecycleState = "HOLDOUT VALIDATION";
            record.StatusMessage = "Evaluating approval gate, hierarchical sector adaptations & 501-stock research reports...";
            var (approvalStatus, approvalReason) = _approvalService.EvaluateUniverseApproval(wfReport);
            record.FinalApprovalStatus = approvalStatus;
            record.ApprovalReason = approvalReason;

            // Layer B: Sector adaptations
            var sectorReports = _reporting.BuildSectorAdaptations(precomputedList, finalGenome, cfg, new Random(cfg.RandomSeeds[0] + 7));
            record.SectorReports = sectorReports;
            var sectorMap = sectorReports.ToDictionary(s => s.SectorGroup, s => s.AdaptedGenome, StringComparer.OrdinalIgnoreCase);

            // Layer C + Per-Stock Independent Research Reports
            record.StockReports = _reporting.BuildPerStockReports(
                dataset.ReadinessReport,
                precomputedBySymbol,
                finalSwing,
                finalPositional,
                finalGenome,
                sectorMap,
                cfg);

            // Original vs New Benchmark Comparison
            int totalCandidatesTested = record.GenerationHistory.Sum(g => g.PopulationSize);
            record.ComparisonVsOriginal = _reporting.BuildOriginalVsNewComparison(precomputedList, wfReport, totalCandidatesTested, cfg);

            record.LifecycleState = approvalStatus switch
            {
                StrategyApprovalStatus.ApprovedForPaperTrading => "APPROVED FOR PAPER TRADING",
                StrategyApprovalStatus.InsufficientEvidence => "INSUFFICIENT EVIDENCE",
                _ => "REJECTED"
            };
            record.StatusMessage = approvalReason;
            record.IsRunning = false;
            record.CompletedAtUtc = DateTime.UtcNow;
            _lastCompletedExperiment = record;
            _completedByRegime[GeneticOperatorsService.NormalizeTargetRegime(cfg.TargetMarketRegime)] = record;

            await _persistence.SaveExperimentAsync(record, ct);

            if (approvalStatus == StrategyApprovalStatus.ApprovedForPaperTrading)
            {
                await _persistence.SaveApprovedAlgorithmAsync(new ApprovedAlgorithmRecord
                {
                    ExperimentId = record.ExperimentId,
                    SoftwareVersion = record.SoftwareVersion,
                    Mode = cfg.Mode,
                    Status = approvalStatus,
                    Genome = finalGenome,
                    Validation = wfReport,
                    HoldoutCagrPct = wfReport.FinalHoldoutMetrics.PortfolioCagrPercent,
                    HoldoutSharpe = wfReport.FinalHoldoutMetrics.PortfolioSharpeRatio,
                    HoldoutMaxDrawdownPct = wfReport.FinalHoldoutMetrics.PortfolioMaxDrawdownPercent,
                    Notes = approvalReason
                }, ct);
            }
        }
        catch (OperationCanceledException) when (record.IsPaused || record.IsCancelled || ct.IsCancellationRequested)
        {
            record.IsRunning = false;
            if (!record.IsCancelled && !record.IsPaused)
            {
                record.IsPaused = true;
                record.LifecycleState = "PAUSED";
                record.StatusMessage = $"Paused at Generation {record.CurrentGeneration}/{record.TotalGenerations}.";
            }
            try
            {
                await _persistence.SaveExperimentAsync(record, CancellationToken.None);
            }
            catch (Exception saveEx)
            {
                _logger.LogWarning(saveEx, "Failed saving paused/cancelled state for experiment {ExperimentId}.", record.ExperimentId);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Evolution experiment {ExperimentId} failed.", record.ExperimentId);
            record.IsRunning = false;
            record.LifecycleState = "REJECTED";
            record.StatusMessage = $"Evolution error: {ex.Message}";
            try
            {
                await _persistence.SaveExperimentAsync(record, CancellationToken.None);
            }
            catch (Exception saveEx)
            {
                _logger.LogWarning(saveEx, "Failed saving error state for experiment {ExperimentId}.", record.ExperimentId);
            }
        }
    }

    private EvaluatedCandidate EvaluateCandidateOnDevelopmentWindow(
        StrategyGenome genome,
        IReadOnlyList<PrecomputedStockData> stocks,
        EvolutionConfig config,
        DateTime devStart,
        DateTime devEnd)
    {
        double totalDays = Math.Max(1.0, (devEnd - devStart).TotalDays);
        DateTime trainEndDt = devStart.AddDays(totalDays * 0.65);
        DateTime valStartDt = trainEndDt.AddDays(Math.Max(1, config.EmbargoBars));

        var isOutcomes = new List<StockBacktestOutcome>(stocks.Count);
        var wfOutcomes = new List<StockBacktestOutcome>(stocks.Count);

        foreach (var s in stocks)
        {
            var (ts, te) = _walkForward.FindIndexRange(s, devStart, trainEndDt);
            if (ts >= 0) isOutcomes.Add(_backtester.SimulateSingleStock(s, genome, ts, te, config));

            var (vs, ve) = _walkForward.FindIndexRange(s, valStartDt, devEnd);
            if (vs >= 0) wfOutcomes.Add(_backtester.SimulateSingleStock(s, genome, vs, ve, config));
        }

        if (isOutcomes.Count == 0 || wfOutcomes.Count == 0)
        {
            return new EvaluatedCandidate { Genome = genome };
        }

        var isMetrics = _portfolioSim.SimulateUniversePortfolio(isOutcomes, config, devStart, trainEndDt, genome.ComplexityScore, includePortfolioCurve: true);
        var wfMetrics = _portfolioSim.SimulateUniversePortfolio(wfOutcomes, config, valStartDt, devEnd, genome.ComplexityScore, includePortfolioCurve: true);

        _fitness.ComputeCompositeFitness(isMetrics, null, genome.ComplexityScore);
        decimal combined = _fitness.ComputeCompositeFitness(isMetrics, wfMetrics, genome.ComplexityScore);

        return new EvaluatedCandidate
        {
            Genome = genome,
            InSampleMetrics = isMetrics,
            WalkForwardMetrics = wfMetrics,
            CombinedFitness = combined
        };
    }

    private List<StrategyGenome> BuildNextPopulation(
        List<EvaluatedCandidate> elites,
        EvolutionConfig cfg,
        Random rng,
        double mutationRate,
        bool injectNewFamily,
        out int mutationCount,
        out int crossoverCount,
        out int explorationCount)
    {
        var next = new List<StrategyGenome>(cfg.PopulationSize);
        mutationCount = 0;
        crossoverCount = 0;
        explorationCount = 0;

        foreach (var e in elites)
        {
            next.Add(_genomeService.CloneWithNewId(e.Genome, "Elite"));
        }

        int targetExploration = Math.Max(2, (int)Math.Round(cfg.PopulationSize * (double)cfg.RandomExplorationFraction));
        for (int i = 0; i < targetExploration && next.Count < cfg.PopulationSize; i++)
        {
            next.Add(_operators.CreateRandomGenome(cfg.Mode, rng, "Exploration", cfg.TargetMarketRegime));
            explorationCount++;
        }

        while (next.Count < cfg.PopulationSize)
        {
            var p1 = elites[rng.Next(elites.Count)].Genome;
            if (rng.NextDouble() < (double)cfg.InitialCrossoverRate && elites.Count >= 2)
            {
                var p2 = elites[rng.Next(elites.Count)].Genome;
                var child = _operators.Crossover(p1, p2, rng, cfg.TargetMarketRegime);
                if (rng.NextDouble() < mutationRate)
                {
                    child = _operators.Mutate(child, rng, mutationRate * 0.7, injectNewFamily, cfg.TargetMarketRegime);
                }
                next.Add(child);
                crossoverCount++;
            }
            else
            {
                next.Add(_operators.Mutate(p1, rng, mutationRate, injectNewFamily, cfg.TargetMarketRegime));
                mutationCount++;
            }
        }

        return next;
    }

    private static EvolutionConfig NormalizeConfig(EvolutionConfig cfg)
    {
        cfg.TargetMarketRegime = GeneticOperatorsService.NormalizeTargetRegime(cfg.TargetMarketRegime);
        cfg.PopulationSize = Math.Clamp(cfg.PopulationSize, 12, 120);
        cfg.Generations = Math.Clamp(cfg.Generations, 3, 100);
        cfg.EliteFraction = Math.Clamp(cfg.EliteFraction, 0.05m, 0.30m);
        cfg.RandomExplorationFraction = Math.Clamp(cfg.RandomExplorationFraction, 0.05m, 0.30m);
        cfg.WalkForwardFolds = Math.Clamp(cfg.WalkForwardFolds, 2, 5);
        cfg.HoldoutFraction = Math.Clamp(cfg.HoldoutFraction, 0.10m, 0.30m);
        if (cfg.RandomSeeds == null || cfg.RandomSeeds.Length == 0) cfg.RandomSeeds = new[] { 20261128 };
        return cfg;
    }
}
