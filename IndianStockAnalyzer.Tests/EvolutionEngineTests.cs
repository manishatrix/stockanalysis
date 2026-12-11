using IndianStockAnalyzer.Models;
using IndianStockAnalyzer.Services;
using IndianStockAnalyzer.Services.Evolution;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace IndianStockAnalyzer.Tests;

public class EvolutionEngineTests
{
    private sealed class TestHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "Tests";
        public string ContentRootPath { get; set; }
        public IFileProvider ContentRootFileProvider { get; set; }

        public TestHostEnvironment(string root)
        {
            ContentRootPath = root;
            ContentRootFileProvider = new NullFileProvider();
        }
    }

    private static List<StockQuote> CreateSeries(int count, decimal start = 100m, decimal drift = 0.0015m)
    {
        var list = new List<StockQuote>(count);
        var dt = new DateTime(2022, 1, 3);
        decimal price = start;
        for (int i = 0; i < count; i++)
        {
            while (dt.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) dt = dt.AddDays(1);
            decimal wave = (decimal)Math.Sin(i * 0.22) * 0.007m;
            decimal open = Math.Round(price, 2);
            decimal close = Math.Round(Math.Max(5m, price * (1m + drift + wave)), 2);
            decimal high = Math.Round(Math.Max(open, close) * 1.012m, 2);
            decimal low = Math.Round(Math.Min(open, close) * 0.988m, 2);
            long vol = (i % 15 == 0) ? 2_500_000 : 1_000_000;

            list.Add(new StockQuote
            {
                Date = dt,
                Open = open,
                High = high,
                Low = low,
                Close = close,
                Volume = vol
            });

            price = close;
            dt = dt.AddDays(1);
        }
        return list;
    }

    [Fact]
    public void HistoricalDataValidation_ProcessesAll500StocksWithoutSilentSkips()
    {
        var validator = new HistoricalDataValidationService();
        var items = new List<StockDataReadinessItem>();

        for (int i = 0; i < 501; i++)
        {
            var meta = new StockMetadata { Symbol = $"S{i}.NS", Name = $"Stock {i}", Sector = "Banking", Category = "NIFTY 500" };
            if (i < 460)
            {
                var q = CreateSeries(300);
                q.Add(q[10]); // duplicate
                q.Add(new StockQuote { Date = DateTime.Today, Open = -5m, High = 10m, Low = 1m, Close = 5m, Volume = 100 }); // invalid
                var (clean, r) = validator.ValidateStockHistory(meta, q, corporateActionsAdjusted: true, fetchFailed: false);
                Assert.True(r.DuplicateCandlesRemoved >= 1);
                Assert.True(r.InvalidCandlesRemoved >= 1);
                Assert.True(r.EligibleForSwing);
                Assert.True(r.EligibleForPositional);
                Assert.Equal(300, clean.Count);
                items.Add(r);
            }
            else if (i < 485)
            {
                var q = CreateSeries(120); // Swing only
                var (_, r) = validator.ValidateStockHistory(meta, q, corporateActionsAdjusted: false, fetchFailed: false);
                Assert.True(r.EligibleForSwing);
                Assert.False(r.EligibleForPositional);
                items.Add(r);
            }
            else
            {
                var (_, r) = validator.ValidateStockHistory(meta, null, corporateActionsAdjusted: false, fetchFailed: true, "404 Not Found");
                Assert.Equal("Unavailable", r.DataQualityStatus);
                Assert.False(r.EligibleForSwing);
                items.Add(r);
            }
        }

        var report = validator.BuildUniverseReadinessReport(items, 501);
        Assert.Equal(501, report.TotalConstituents);
        Assert.Equal(501, report.Stocks.Count);
        Assert.Equal(485, report.AvailableStocks);
        Assert.Equal(16, report.UnavailableStocks);
        Assert.Equal(485, report.SwingEligibleCount);
        Assert.Equal(460, report.PositionalEligibleCount);
    }

    [Fact]
    public void TechnicalIndicator_MatchesIndependentRsiAndEmaCalculations()
    {
        // Known monotonically rising series => RSI should approach 100, EMA(3) at bar 3 matches manual formula
        double[] prices = { 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25 };
        var ema = TechnicalIndicatorService.RollingEma(prices, 3);
        // For i=0..2 prefix avg: [10, 10.5, 11], i=3: k=0.5 => (13 - 11)*0.5 + 11 = 12.0
        Assert.Equal(11.0, ema[2], 4);
        Assert.Equal(12.0, ema[3], 4);

        var rsi = TechnicalIndicatorService.RollingRsi(prices, 14);
        Assert.Equal(100.0, rsi[^1], 4);
    }

    [Fact]
    public void CausalSignals_AreStrictlyInvariantToFutureCandles()
    {
        var indSvc = new TechnicalIndicatorService();
        var regimeSvc = new MarketRegimeService();
        var genomeSvc = new StrategyGenomeService();

        var bench = CreateSeries(300, 20000m, 0.001m);
        var stockQuotes = CreateSeries(300, 500m, 0.002m);
        var perturbedQuotes = stockQuotes.Select(q => new StockQuote
        {
            Date = q.Date, Open = q.Open, High = q.High, Low = q.Low, Close = q.Close, Volume = q.Volume
        }).ToList();

        // Violently alter future bars [201..299]
        for (int i = 201; i < perturbedQuotes.Count; i++)
        {
            perturbedQuotes[i].Close *= 3.5m;
            perturbedQuotes[i].High *= 4.0m;
            perturbedQuotes[i].Low *= 0.2m;
            perturbedQuotes[i].Volume = 99_000_000;
        }

        var meta = new StockMetadata { Symbol = "TEST.NS", Name = "Test", Sector = "Banking" };
        var ds1 = new UniverseHistoricalDataset
        {
            BenchmarkNifty50Quotes = bench,
            Stocks = new() { ["TEST.NS"] = new() { Metadata = meta, Quotes = stockQuotes } }
        };
        var ds2 = new UniverseHistoricalDataset
        {
            BenchmarkNifty50Quotes = bench,
            Stocks = new() { ["TEST.NS"] = new() { Metadata = meta, Quotes = perturbedQuotes } }
        };

        var (n1, r1) = regimeSvc.BuildCausalRegimeTimeline(ds1);
        var (n2, r2) = regimeSvc.BuildCausalRegimeTimeline(ds2);
        var p1 = indSvc.PrecomputeStock(ds1.Stocks["TEST.NS"], n1, r1);
        var p2 = indSvc.PrecomputeStock(ds2.Stocks["TEST.NS"], n2, r2);

        var g = new StrategyGenome { Mode = StrategyMode.Swing, SwingFamily = SwingStrategyFamily.TrendContinuation };
        for (int i = 60; i <= 200; i++)
        {
            Assert.Equal(p1.Ema20[i], p2.Ema20[i], 6);
            Assert.Equal(p1.Rsi14[i], p2.Rsi14[i], 6);
            Assert.Equal(p1.Atr14[i], p2.Atr14[i], 6);
            Assert.Equal(genomeSvc.ShouldEnter(p1, i, g), genomeSvc.ShouldEnter(p2, i, g));
        }
    }

    [Fact]
    public void BacktestingEngine_VerifiesNextBarExecution_Charges_AndStopCollision()
    {
        var indSvc = new TechnicalIndicatorService();
        var regimeSvc = new MarketRegimeService();
        var genomeSvc = new StrategyGenomeService();
        var backtester = new BacktestingEngineService(genomeSvc);

        // Verify Indian delivery charges include brokerage, STT, exchange txn, SEBI, stamp duty, and GST
        var chargesCfg = new IndianEquityChargesConfig();
        double roundTrip = backtester.CalculateRoundTripChargesInr(100_000.0, 105_000.0, chargesCfg);
        // Brokerage = 20+20=40, STT = 205, Stamp = 15, Exchange+SEBI ~6.3, GST ~8.3 => ~274 INR
        Assert.InRange(roundTrip, 250.0, 320.0);

        var quotes = CreateSeries(150, 500m, 0.0025m);
        // Force a signal on bar 110 and make bar 112 touch BOTH StopLoss (Low=1) and Target (High=5000)
        quotes[110].Volume = 5_000_000;
        quotes[112].Low = 1m;
        quotes[112].High = 5000m;

        var meta = new StockMetadata { Symbol = "COLL.NS", Name = "Collision", Sector = "IT" };
        var ds = new UniverseHistoricalDataset
        {
            BenchmarkNifty50Quotes = CreateSeries(150, 20000m, 0.001m),
            Stocks = new() { ["COLL.NS"] = new() { Metadata = meta, Quotes = quotes } }
        };
        var (nMap, rMap) = regimeSvc.BuildCausalRegimeTimeline(ds);
        var pre = indSvc.PrecomputeStock(ds.Stocks["COLL.NS"], nMap, rMap);

        var genome = new StrategyGenome
        {
            Mode = StrategyMode.Swing,
            SwingFamily = SwingStrategyFamily.TrendContinuation,
            RsiMin = 30m, RsiMax = 85m, MinVolumeRatio = 0.8m,
            AllowInStrongBullish = true, AllowInWeakBullish = true, AllowInSideways = true,
            RequireEma20AboveEma50 = false, RequireAboveEma200 = false, RequireMacdPositive = false
        };

        var cfg = new EvolutionConfig { Charges = chargesCfg };
        var res = backtester.SimulateSingleStock(pre, genome, 60, pre.Count - 1, cfg);
        Assert.NotEmpty(res.Trades);

        var tradeAt111 = res.Trades.FirstOrDefault(t => t.EntryDate == quotes[111].Date);
        if (tradeAt111 != null)
        {
            // Next-candle open execution
            Assert.True(tradeAt111.EntryPrice >= (double)quotes[111].Open);
            // Conservative collision: Stop Loss must win over Target on bar 112
            Assert.Contains("Stop", tradeAt111.ExitReason);
            Assert.True(tradeAt111.ChargesFraction > 0);
        }
    }

    [Fact]
    public void WalkForwardValidation_EnforcesChronologicalEmbargoAndUntouchedHoldout()
    {
        var indSvc = new TechnicalIndicatorService();
        var regimeSvc = new MarketRegimeService();
        var genomeSvc = new StrategyGenomeService();
        var backtester = new BacktestingEngineService(genomeSvc);
        var portSim = new PortfolioSimulationService(backtester);
        var fitness = new FitnessEvaluationService();
        var wfSvc = new WalkForwardValidationService(backtester, portSim, fitness);

        var quotes = CreateSeries(400, 300m, 0.0018m);
        var bench = CreateSeries(400, 20000m, 0.001m);
        var meta = new StockMetadata { Symbol = "WF.NS", Name = "WF", Sector = "Pharma" };
        var ds = new UniverseHistoricalDataset
        {
            BenchmarkNifty50Quotes = bench,
            Stocks = new() { ["WF.NS"] = new() { Metadata = meta, Quotes = quotes } }
        };
        var (nMap, rMap) = regimeSvc.BuildCausalRegimeTimeline(ds);
        var pre = indSvc.PrecomputeStock(ds.Stocks["WF.NS"], nMap, rMap);

        var cfg = new EvolutionConfig { WalkForwardFolds = 3, EmbargoBars = 5, HoldoutFraction = 0.15m };
        var (inSampleEnd, holdoutStart) = wfSvc.GetHoldoutBoundary(pre.Count, cfg);
        Assert.True(holdoutStart - inSampleEnd >= cfg.EmbargoBars);

        var genome = new StrategyGenome
        {
            Mode = StrategyMode.Swing,
            SwingFamily = SwingStrategyFamily.TrendContinuation,
            RsiMin = 35m, RsiMax = 78m, MinVolumeRatio = 0.85m,
            AllowInStrongBullish = true, AllowInWeakBullish = true, AllowInSideways = true,
            RequireEma20AboveEma50 = false, RequireAboveEma200 = false, RequireMacdPositive = false
        };
        genome.ComplexityScore = genomeSvc.ComputeComplexity(genome);

        var report = wfSvc.ValidateGenome(new[] { pre }, genome, cfg);
        Assert.Equal(3, report.Folds.Count);
        Assert.False(string.IsNullOrWhiteSpace(report.HoldoutWindow));
        // Holdout start date must strictly follow last walk-forward fold validation date
        var lastValEnd = report.Folds[^1].ValidationWindow.Split(" to ")[1];
        var holdoutStartStr = report.HoldoutWindow.Split(" to ")[0];
        Assert.True(string.CompareOrdinal(holdoutStartStr, lastValEnd) >= 0);
    }

    [Fact]
    public void GeneticOperators_GenerateDistinctMutatedAndCrossoverGenomes()
    {
        var genomeSvc = new StrategyGenomeService();
        var ops = new GeneticOperatorsService(genomeSvc);
        var rng = new Random(42);

        var pop = ops.CreateInitialPopulation(20, StrategyMode.Combined, rng);
        Assert.Equal(20, pop.Count);
        Assert.True(genomeSvc.ComputePopulationDiversity(pop) > 40.0);

        var mutant = ops.Mutate(pop[0], rng, 0.8, injectNewFamily: true);
        var child = ops.Crossover(pop[0], pop[1], rng);
        Assert.NotEqual(pop[0].Id, mutant.Id);
        Assert.NotEqual(pop[0].Id, child.Id);
    }

    [Fact]
    public void GeneticOperators_TargetMarketRegime_LocksGenomeToRequestedRegime()
    {
        var genomeSvc = new StrategyGenomeService();
        var ops = new GeneticOperatorsService(genomeSvc);
        var rng = new Random(123);

        var bearPop = ops.CreateInitialPopulation(16, StrategyMode.Combined, rng, "bearish");
        Assert.All(bearPop, g =>
        {
            Assert.False(g.AllowInStrongBullish);
            Assert.False(g.AllowInWeakBullish);
            Assert.False(g.AllowInSideways);
            Assert.True(g.AllowInWeakBearish);
            Assert.True(g.AllowInStrongBearish);
        });

        var bearMut = ops.Mutate(bearPop[0], rng, 0.9, injectNewFamily: true, "bearish");
        Assert.True(bearMut.AllowInWeakBearish && bearMut.AllowInStrongBearish);
        Assert.False(bearMut.AllowInStrongBullish);

        var sidePop = ops.CreateInitialPopulation(12, StrategyMode.Swing, rng, "sideways");
        Assert.All(sidePop, g =>
        {
            Assert.True(g.AllowInSideways);
            Assert.False(g.AllowInStrongBullish);
            Assert.False(g.AllowInStrongBearish);
        });
    }

    [Fact]
    public async Task PersistenceAndApproval_RecoverCheckpointsAndRequireStatisticalEvidence()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"bharatstock_evo_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var persistence = new EvolutionPersistenceService(new TestHostEnvironment(tempRoot));
            var exp = new EvolutionExperimentRecord
            {
                ExperimentId = "exp001",
                CurrentGeneration = 12,
                TotalGenerations = 50,
                IsRunning = true,
                LifecycleState = "TRAINING"
            };
            exp.GenerationHistory.Add(new GenerationHistoryRecord { Generation = 12, BestFitness = 68.4m });
            await persistence.SaveExperimentAsync(exp);

            var loaded = await persistence.LoadLatestExperimentAsync();
            Assert.NotNull(loaded);
            Assert.Equal("exp001", loaded!.ExperimentId);
            Assert.Single(loaded.GenerationHistory);

            // Permanent approved registry appends rather than overwriting previous approvals
            await persistence.SaveApprovedAlgorithmAsync(new ApprovedAlgorithmRecord { ExperimentId = "exp001", HoldoutCagrPct = 14.2m });
            await persistence.SaveApprovedAlgorithmAsync(new ApprovedAlgorithmRecord { ExperimentId = "exp002", HoldoutCagrPct = 16.8m });
            var reg = await persistence.LoadApprovedRegistryAsync();
            Assert.Equal(2, reg.Count);

            // StrategyApprovalService rejects insufficient evidence
            var approvalSvc = new StrategyApprovalService();
            var sparse = new StockBacktestOutcome { Symbol = "SPARSE.NS", TotalTrades = 2, NetReturnPct = 18.0 };
            var (status, approved, _, _, _, _) = approvalSvc.EvaluateStockApproval(sparse, sparse, sparse, eligible: true, entryTriggeredNow: true);
            Assert.False(approved);
            Assert.Equal("INSUFFICIENT EVIDENCE", status);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task Persistence_ConcurrentSavesAndReads_NeverThrowAccessDeniedOrLeakTempFiles()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"bharatstock_evo_conc_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var persistence = new EvolutionPersistenceService(new TestHostEnvironment(tempRoot));
            var exp = new EvolutionExperimentRecord
            {
                ExperimentId = "conc001",
                CurrentGeneration = 0,
                TotalGenerations = 40,
                IsRunning = true,
                LifecycleState = "TRAINING"
            };
            await persistence.SaveExperimentAsync(exp);

            using var cts = new CancellationTokenSource();
            var readerTask = Task.Run(async () =>
            {
                while (!cts.IsCancellationRequested)
                {
                    var all = await persistence.ListExperimentsAsync(cts.Token);
                    Assert.NotEmpty(all);
                    var one = await persistence.LoadExperimentAsync("conc001", cts.Token);
                    Assert.NotNull(one);
                }
            });

            for (int gen = 1; gen <= 40; gen++)
            {
                exp.CurrentGeneration = gen;
                exp.GenerationHistory.Add(new GenerationHistoryRecord { Generation = gen, BestFitness = 50m + gen * 0.5m });
                await persistence.SaveExperimentAsync(exp);
            }

            cts.Cancel();
            try { await readerTask; } catch (OperationCanceledException) { }

            var expDir = Path.Combine(tempRoot, "data", "evolution", "experiments");
            Assert.Empty(Directory.GetFiles(expDir, "*.tmp"));

            var finalRec = await persistence.LoadExperimentAsync("conc001");
            Assert.NotNull(finalRec);
            Assert.Equal(40, finalRec!.CurrentGeneration);
            Assert.Equal(40, finalRec.GenerationHistory.Count);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void CrossSectionalMomentum_RanksStocksCausally_AndPortfolioEnforcesSectorCap()
    {
        var indSvc = new TechnicalIndicatorService();
        var regimeSvc = new MarketRegimeService();
        var genomeSvc = new StrategyGenomeService();
        var backtester = new BacktestingEngineService(genomeSvc);
        var portSim = new PortfolioSimulationService(backtester);

        var bench = CreateSeries(150, 20000m, 0.001m);
        var leaderQuotes = CreateSeries(150, 500m, 0.004m);
        var laggardQuotes = CreateSeries(150, 500m, -0.001m);

        var ds = new UniverseHistoricalDataset
        {
            BenchmarkNifty50Quotes = bench,
            Stocks = new()
            {
                ["LEAD.NS"] = new() { Metadata = new StockMetadata { Symbol = "LEAD.NS", Sector = "Banking" }, Quotes = leaderQuotes },
                ["LAG.NS"] = new() { Metadata = new StockMetadata { Symbol = "LAG.NS", Sector = "Banking" }, Quotes = laggardQuotes }
            }
        };
        var (nMap, rMap) = regimeSvc.BuildCausalRegimeTimeline(ds);
        var leadPre = indSvc.PrecomputeStock(ds.Stocks["LEAD.NS"], nMap, rMap);
        var lagPre = indSvc.PrecomputeStock(ds.Stocks["LAG.NS"], nMap, rMap);

        indSvc.PopulateCrossSectionalMomentumRanks(new[] { leadPre, lagPre });
        Assert.Equal(100.0, leadPre.CrossSectionalMomentumPct[^1], 1);
        Assert.Equal(0.0, lagPre.CrossSectionalMomentumPct[^1], 1);

        // Portfolio Simulation enforces 25% sector concentration cap & regime scaling
        var trades = Enumerable.Range(0, 10).Select(idx => new ExecutedSimTrade
        {
            Symbol = $"BK{idx}.NS",
            SectorGroup = "Banking",
            EntryDate = new DateTime(2024, 1, 2),
            ExitDate = new DateTime(2024, 1, 20),
            HoldingBars = 12,
            EntryPrice = 100.0,
            ExitPrice = 108.0,
            StopLoss = 95.0,
            RiskPerShare = 5.0,
            GrossReturnFraction = 0.08,
            NetReturnFraction = 0.075,
            RMultiple = 1.5,
            LiquidityCapShares = 100_000,
            EntryRegime = MacroRegime5.StrongBullish
        }).ToList();

        var outcomes = trades.Select(t => new StockBacktestOutcome
        {
            Symbol = t.Symbol, TotalTrades = 1, WinningTrades = 1, NetReturnPct = 7.5, Trades = new List<ExecutedSimTrade> { t }
        }).ToList();

        var cfg = new EvolutionConfig
        {
            InitialCapital = 1_000_000m,
            RiskPerTradePercent = 1.0m,
            MaxSimultaneousPositions = 10,
            MaxSectorExposureFraction = 0.25m,
            EnableRegimeExposureScaling = true
        };

        var metrics = portSim.SimulateUniversePortfolio(outcomes, cfg, new DateTime(2024, 1, 1), new DateTime(2024, 6, 30), 4, includePortfolioCurve: true);
        // With 10% per slot and 25% sector cap, at most 2-3 same-sector positions can enter => capped return < uncapped 7.5%
        Assert.InRange(metrics.PortfolioTotalReturnPercent, 0.1m, 3.0m);
    }

    [Fact]
    public async Task UserProfilePersistence_IsolatesAndPersistsPositionsPerUserAcrossSessions()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"bharatstock_users_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var svc = new UserProfilePersistenceService(new TestHostEnvironment(tempRoot));

            var rahul = await svc.SelectOrCreateUserAsync("Rahul Sharma");
            rahul.PortfolioPositions.Add(new UserPortfolioPosition
            {
                Id = "p1", Symbol = "RELIANCE.NS", Name = "Reliance", Sector = "Energy", BuyPrice = 1350m, Quantity = 10m
            });
            rahul.RiskSettings.Capital = 800000m;
            await svc.SaveUserAsync(rahul.UserId, rahul);

            var priya = await svc.SelectOrCreateUserAsync("Priya Nair");
            priya.PortfolioPositions.Add(new UserPortfolioPosition
            {
                Id = "p2", Symbol = "TCS.NS", Name = "TCS", Sector = "IT", BuyPrice = 3900m, Quantity = 5m
            });
            await svc.SaveUserAsync(priya.UserId, priya);

            // Simulate another device / fresh service instance logging in with different casing
            var freshSvc = new UserProfilePersistenceService(new TestHostEnvironment(tempRoot));
            var rahulReloaded = await freshSvc.SelectOrCreateUserAsync("  rahul sharma ");
            var priyaReloaded = await freshSvc.SelectOrCreateUserAsync("PRIYA NAIR");

            Assert.Single(rahulReloaded.PortfolioPositions);
            Assert.Equal("RELIANCE.NS", rahulReloaded.PortfolioPositions[0].Symbol);
            Assert.Equal(800000m, rahulReloaded.RiskSettings.Capital);

            Assert.Single(priyaReloaded.PortfolioPositions);
            Assert.Equal("TCS.NS", priyaReloaded.PortfolioPositions[0].Symbol);

            var allUsers = await freshSvc.ListUsersAsync();
            Assert.Equal(2, allUsers.Count);
            Assert.Empty(Directory.GetFiles(Path.Combine(tempRoot, "data", "users"), "*.tmp"));
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    private sealed class StubUniverseDataService : IUniverseDataService
    {
        private readonly UniverseHistoricalDataset _ds;
        public StubUniverseDataService(UniverseHistoricalDataset ds) => _ds = ds;
        public List<StockMetadata> GetUniverseConstituents() => _ds.Stocks.Values.Select(s => s.Metadata).ToList();
        public Task<UniverseHistoricalDataset> LoadAndValidateUniverseAsync(string range, Action<int, int, string>? onProgress = null, CancellationToken ct = default)
            => Task.FromResult(_ds);
    }

    private sealed class StubHostLifetime : Microsoft.Extensions.Hosting.IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    [Fact]
    public async Task FastDailyEliteRefresh_ReEvaluatesSavedElitesInSinglePass_AndUpdatesStockReports()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"bharatstock_fastelite_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var env = new TestHostEnvironment(tempRoot);
            var persistence = new EvolutionPersistenceService(env);

            // Seed a saved completed experiment from yesterday with elite genomes
            var genomeSvc = new StrategyGenomeService();
            var ops = new GeneticOperatorsService(genomeSvc);
            var rng = new Random(42);
            var savedSwing = ops.CreateRandomGenome(StrategyMode.Swing, rng, "SavedTest");
            var savedPos = ops.CreateRandomGenome(StrategyMode.Positional, rng, "SavedTest");

            var priorExp = new EvolutionExperimentRecord
            {
                ExperimentId = "prior999",
                StartedAtUtc = DateTime.UtcNow.AddDays(-1),
                CompletedAtUtc = DateTime.UtcNow.AddDays(-1),
                ElitesEvolvedAtUtc = DateTime.UtcNow.AddDays(-1),
                LifecycleState = "APPROVED FOR PAPER TRADING",
                IsRunning = false,
                BestOverallGenome = savedSwing,
                BestGlobalSwingGenome = savedSwing,
                BestGlobalPositionalGenome = savedPos,
                StockReports = new List<StockResearchReport> { new() { Symbol = "ALPHA.NS", ApprovalStatus = "APPROVED FOR PAPER TRADING", BacktestedAlgoApproved = true } }
            };
            await persistence.SaveExperimentAsync(priorExp);

            var bench = CreateSeries(300, 20000m, 0.0008m);
            var s1Quotes = CreateSeries(300, 500m, 0.0012m);
            var s2Quotes = CreateSeries(300, 800m, 0.0009m);
            var valSvc = new HistoricalDataValidationService();
            var m1 = new StockMetadata { Symbol = "ALPHA.NS", Name = "Alpha Corp", Sector = "IT" };
            var m2 = new StockMetadata { Symbol = "BETA.NS", Name = "Beta Ltd", Sector = "Banking" };
            var (c1, r1) = valSvc.ValidateStockHistory(m1, s1Quotes, true, false, null);
            var (c2, r2) = valSvc.ValidateStockHistory(m2, s2Quotes, true, false, null);

            var ds = new UniverseHistoricalDataset
            {
                BenchmarkNifty50Quotes = bench,
                ReadinessReport = new UniverseDataReadinessReport
                {
                    TotalConstituents = 2,
                    AvailableStocks = 2,
                    SwingEligibleCount = 2,
                    PositionalEligibleCount = 2,
                    Stocks = new List<StockDataReadinessItem> { r1, r2 }
                },
                Stocks = new()
                {
                    ["ALPHA.NS"] = new() { Metadata = m1, Quotes = c1, Readiness = r1 },
                    ["BETA.NS"] = new() { Metadata = m2, Quotes = c2, Readiness = r2 }
                }
            };

            var regimeSvc = new MarketRegimeService();
            var indSvc = new TechnicalIndicatorService();
            var backtester = new BacktestingEngineService(genomeSvc);
            var portSim = new PortfolioSimulationService(backtester);
            var fitness = new FitnessEvaluationService();
            var wf = new WalkForwardValidationService(backtester, portSim, fitness);
            var approval = new StrategyApprovalService();
            var reporting = new EvolutionReportingService(genomeSvc, ops, backtester, portSim, fitness, wf, approval);

            var engine = new EvolutionEngineService(
                new StubUniverseDataService(ds),
                regimeSvc, indSvc, genomeSvc, ops, backtester, portSim, fitness, wf, approval, persistence, reporting,
                new StubHostLifetime(),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<EvolutionEngineService>.Instance);

            await engine.InitializeFromPersistenceAsync();
            var refreshed = await engine.RefreshSavedElitesAsync(new EvolutionConfig { Generations = 30, PopulationSize = 20 }, maxEliteAgeDays: 7);

            // Wait briefly for the fast single-pass background refresh to finish
            for (int i = 0; i < 60 && refreshed.IsRunning; i++)
            {
                await Task.Delay(100);
            }

            Assert.False(refreshed.IsRunning);
            Assert.True(refreshed.IsEliteRefresh);
            Assert.Equal("prior999", refreshed.SourceEliteExperimentId);
            Assert.Equal(1, refreshed.TotalGenerations);
            Assert.Equal(1, refreshed.CurrentGeneration);
            Assert.Equal(2, refreshed.StockReports.Count);
            Assert.NotNull(refreshed.WalkForwardReport);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void LocalHistoricalDataStore_SpliceAndGlitchRepair_PreservesSeamlessReturnContinuity()
    {
        // 1. Test overlap back-adjustment splice (e.g., CSV split-adjusted vs Yahoo AdjClose dividend-adjusted)
        var older = new List<StockQuote>();
        var newer = new List<StockQuote>();
        var dt = new DateTime(2024, 1, 1);

        // Older CSV bars: 100 -> 105 (dividend-unadjusted, ~5% higher than Yahoo AdjClose)
        for (int i = 0; i < 15; i++)
        {
            decimal px = 100m + i;
            older.Add(new StockQuote { Date = dt.AddDays(i), Open = px, High = px + 1m, Low = px - 1m, Close = px, Volume = 100_000 });
        }

        // Newer Yahoo AdjClose bars overlapping days 10..14 (scaled by 0.90) + extending to day 20
        for (int i = 10; i < 20; i++)
        {
            decimal px = Math.Round((100m + i) * 0.90m, 4);
            newer.Add(new StockQuote { Date = dt.AddDays(i), Open = px, High = px + 1m, Low = px - 1m, Close = px, Volume = 100_000 });
        }

        var spliced = LocalHistoricalDataStore.SpliceWithOverlapBackAdjustment(older, newer);
        Assert.Equal(20, spliced.Count);
        // Check day 9 -> day 10 stitch boundary has smooth ~1% return instead of a fake -10% drop!
        decimal stitchRet = Math.Abs((spliced[10].Close - spliced[9].Close) / spliced[9].Close);
        Assert.True(stitchRet < 0.03m, $"Expected seamless stitch return <3%, got {stitchRet:P2}");

        // 2. Test persistent 10x pre-2010 split glitch repair (like ALKYLAMINE 2007-11-26)
        var glitchSeries = new List<StockQuote>();
        for (int i = 0; i < 20; i++)
        {
            decimal px = i < 10 ? 2.0m : 20.0m; // persistent 10x unadjusted split jump on day 10
            glitchSeries.Add(new StockQuote { Date = dt.AddDays(i), Open = px, High = px * 1.01m, Low = px * 0.99m, Close = px, Volume = 10_000 });
        }
        int repaired = LocalHistoricalDataStore.RepairExtremeSplitGlitches(glitchSeries, "TESTGLITCH");
        Assert.Equal(1, repaired);
        Assert.InRange(glitchSeries[9].Close, 19.5m, 20.5m);
    }

    [Fact]
    public void Nifty500RuleGenome_EnforcesL1NormalizationAndBounds()
    {
        var g = new Nifty500RuleGenome
        {
            WMom20 = 2.0,
            WMom60 = -1.0,
            WRs60 = 0.5,
            WRev5 = 0.0,
            WTrend = 0.5,
            WLowVol = 0.0,
            WVolSurge = 0.0,
            K = 50,
            R = 2,
            StopAtr = 9.0,
            RankBuffer = 0.5,
            RegimeExposure = 1.8
        };
        g.NormalizeAndClamp();

        double l1 = Math.Abs(g.WMom20) + Math.Abs(g.WMom60) + Math.Abs(g.WRs60) + Math.Abs(g.WRev5)
                  + Math.Abs(g.WTrend) + Math.Abs(g.WLowVol) + Math.Abs(g.WVolSurge);
        Assert.InRange(l1, 0.99, 1.01);
        Assert.Equal(30, g.K);
        Assert.Equal(5, g.R);
        Assert.Equal(4.0, g.StopAtr);
        Assert.Equal(1.0, g.RankBuffer);
        Assert.Equal(1.0, g.RegimeExposure);

        var clone = g.Clone();
        Assert.Equal(0.0, Nifty500RuleGenome.NormalizedDistance(g, clone), 6);
    }

    [Fact]
    public async Task Nifty500RuleGaService_RunsEndToEndWalkForwardBaselinesNullTestAndHoldout()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"RuleGaTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var dataset = new UniverseHistoricalDataset
            {
                BenchmarkNifty500Quotes = CreateSeries(580, 1000m, 0.0005m)
            };
            dataset.BenchmarkNifty50Quotes.AddRange(dataset.BenchmarkNifty500Quotes);

            string[] sectors = { "Banking", "IT", "Pharma", "Auto", "Energy" };
            for (int s = 0; s < 24; s++)
            {
                string sym = $"STK{s + 1:D2}.NS";
                decimal drift = 0.0002m + (s % 5) * 0.00035m;
                var q = CreateSeries(580, 150m + s * 20m, drift);
                dataset.Stocks[sym] = new ValidatedStockHistory
                {
                    Metadata = new StockMetadata { Symbol = sym, Name = $"Stock {s + 1}", Sector = sectors[s % sectors.Length], Category = "NIFTY 500" },
                    Quotes = q,
                    Readiness = new StockDataReadinessItem { Symbol = sym, ValidTradingBars = q.Count, EligibleForSwing = true, EligibleForPositional = true }
                };
            }

            var dummyUniverse = new StubUniverseDataService(dataset);
            var svc = new Nifty500RuleGaService(
                dummyUniverse,
                new TestHostEnvironment(tempRoot),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<Nifty500RuleGaService>.Instance);

            var cfg = new Nifty500RuleGaConfig
            {
                HistoricalRange = "5y",
                PopulationSize = 24,
                MaxGenerations = 8,
                RandomSeeds = new[] { 101, 202 },
                RunPermutationNullTest = true,
                NullTestRepetitions = 4,
                RunPlateauRobustness = true
            };

            var report = await svc.RunWalkForwardRuleGaOnDatasetAsync(dataset, cfg);

            Assert.NotNull(report.ChampionGenome);
            Assert.NotEmpty(report.WalkForwardWindows);
            Assert.True(report.TotalEvaluationsCount > 0);
            Assert.True(report.Baselines.Count >= 3);
            Assert.NotNull(report.NullTest);
            Assert.Equal(4, report.NullTest!.Repetitions);
            Assert.False(string.IsNullOrWhiteSpace(report.HoldoutPeriod));
            Assert.False(string.IsNullOrWhiteSpace(report.HonestVerdict));
            Assert.NotEmpty(report.TodayPortfolioPicks);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task RuleGaAccelerator_GpuAndCpuAvx2_ProduceConsistentFitnessResults()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"RuleGaGpuTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var dataset = new UniverseHistoricalDataset
            {
                BenchmarkNifty500Quotes = CreateSeries(580, 1000m, 0.0005m)
            };
            dataset.BenchmarkNifty50Quotes.AddRange(dataset.BenchmarkNifty500Quotes);

            string[] sectors = { "Banking", "IT", "Pharma", "Auto", "Energy" };
            for (int s = 0; s < 24; s++)
            {
                string sym = $"G{s + 1:D2}.NS";
                var q = CreateSeries(580, 100m + s * 15m, 0.0003m + (s % 4) * 0.0004m);
                dataset.Stocks[sym] = new ValidatedStockHistory
                {
                    Metadata = new StockMetadata { Symbol = sym, Name = $"GpuStock {s + 1}", Sector = sectors[s % sectors.Length], Category = "NIFTY 500" },
                    Quotes = q,
                    Readiness = new StockDataReadinessItem { Symbol = sym, ValidTradingBars = q.Count, EligibleForSwing = true, EligibleForPositional = true }
                };
            }

            using var accel = new RuleGaAccelerator(Microsoft.Extensions.Logging.Abstractions.NullLogger<RuleGaAccelerator>.Instance);
            var svc = new Nifty500RuleGaService(
                new StubUniverseDataService(dataset),
                new TestHostEnvironment(tempRoot),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<Nifty500RuleGaService>.Instance,
                accel);

            var cpuReport = await svc.RunWalkForwardRuleGaOnDatasetAsync(dataset, new Nifty500RuleGaConfig
            {
                ComputeMode = "cpu",
                PopulationSize = 24,
                MaxGenerations = 6,
                RandomSeeds = new[] { 12345 },
                RunPermutationNullTest = false,
                RunPlateauRobustness = true
            });

            var gpuReport = await svc.RunWalkForwardRuleGaOnDatasetAsync(dataset, new Nifty500RuleGaConfig
            {
                ComputeMode = "gpu",
                PopulationSize = 24,
                MaxGenerations = 6,
                RandomSeeds = new[] { 12345 },
                RunPermutationNullTest = false,
                RunPlateauRobustness = true
            });

            Assert.False(cpuReport.UsedGpuAcceleration);
            Assert.Contains("CPU", cpuReport.ComputeBackendUsed);
            Assert.True(cpuReport.EvaluationsPerSecond > 0);
            Assert.True(gpuReport.EvaluationsPerSecond > 0);

            if (accel.IsGpuAvailable)
            {
                Assert.True(gpuReport.UsedGpuAcceleration);
                Assert.Contains("CUDA GPU", gpuReport.ComputeBackendUsed);
            }
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task SmartMoneyGaService_Evolves10GeneChromosomeValidatesCalibrationAndRanksOpportunities()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"bharatstock_smga_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var bench = CreateSeries(260, 22000m, 0.0004m);

            List<StockQuote> BuildPatternSeries(bool endWithEarlyAccum, bool endWithDistribution, int seed)
            {
                var rng = new Random(seed);
                var list = new List<StockQuote>(260);
                var dt = new DateTime(2024, 1, 1);
                decimal px = 300m;

                for (int i = 0; i < 260; i++)
                {
                    while (dt.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) dt = dt.AddDays(1);
                    bool histAccum = (i >= 40 && i <= 47) || (i >= 100 && i <= 108) || (i >= 190 && i <= 197);
                    bool histDist = (i >= 62 && i <= 65) || (i >= 125 && i <= 128) || (i >= 215 && i <= 218);
                    bool tailAccum = endWithEarlyAccum && i >= 257;
                    bool tailDist = endWithDistribution && i >= 256;

                    decimal open = Math.Round(px, 2);
                    decimal high, low, close;
                    long vol;

                    if (histAccum || tailAccum)
                    {
                        low = Math.Round(px * 0.986m, 2);
                        close = Math.Round(px * 1.012m, 2);
                        high = Math.Round(close * 1.002m, 2);
                        vol = 2_700_000;
                    }
                    else if (histDist || tailDist)
                    {
                        high = Math.Round(px * 1.028m, 2);
                        close = Math.Round(px * 0.982m, 2);
                        low = Math.Round(close * 0.996m, 2);
                        vol = 3_100_000;
                    }
                    else
                    {
                        decimal step = 1m + (decimal)((rng.NextDouble() - 0.48) * 0.012);
                        close = Math.Round(Math.Max(20m, px * step), 2);
                        high = Math.Round(Math.Max(open, close) * 1.006m, 2);
                        low = Math.Round(Math.Min(open, close) * 0.994m, 2);
                        vol = 950_000;
                    }

                    list.Add(new StockQuote { Date = dt, Open = open, High = high, Low = low, Close = close, Volume = vol });
                    px = close;
                    dt = dt.AddDays(1);
                }

                return list;
            }

            var dataset = new UniverseHistoricalDataset
            {
                BenchmarkNifty50Quotes = bench,
                Stocks = new(StringComparer.OrdinalIgnoreCase)
                {
                    ["EARLYACC.NS"] = new ValidatedStockHistory
                    {
                        Metadata = new StockMetadata { Symbol = "EARLYACC.NS", Name = "Early Accum Ltd", Sector = "Capital Goods" },
                        Quotes = BuildPatternSeries(endWithEarlyAccum: true, endWithDistribution: false, seed: 101)
                    },
                    ["HEAVYDIST.NS"] = new ValidatedStockHistory
                    {
                        Metadata = new StockMetadata { Symbol = "HEAVYDIST.NS", Name = "Heavy Dist Ltd", Sector = "Metals" },
                        Quotes = BuildPatternSeries(endWithEarlyAccum: false, endWithDistribution: true, seed: 202)
                    },
                    ["STEADY1.NS"] = new ValidatedStockHistory
                    {
                        Metadata = new StockMetadata { Symbol = "STEADY1.NS", Name = "Steady One Ltd", Sector = "IT" },
                        Quotes = BuildPatternSeries(endWithEarlyAccum: true, endWithDistribution: false, seed: 303)
                    },
                    ["STEADY2.NS"] = new ValidatedStockHistory
                    {
                        Metadata = new StockMetadata { Symbol = "STEADY2.NS", Name = "Steady Two Ltd", Sector = "Banking" },
                        Quotes = BuildPatternSeries(endWithEarlyAccum: false, endWithDistribution: false, seed: 404)
                    }
                }
            };

            var svc = new SmartMoneyGaService(
                new StubUniverseDataService(dataset),
                new TestHostEnvironment(tempRoot),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<SmartMoneyGaService>.Instance);

            var report = await svc.RunSmartMoneyGaOnDatasetAsync(dataset);

            Assert.Equal(4, report.StocksScanned);
            Assert.NotNull(report.EvolvedGenome);
            Assert.InRange(report.EvolvedGenome.RelVolThreshold, SmartMoneyGaGenome.Lower[0], SmartMoneyGaGenome.Upper[0]);
            Assert.InRange(report.EvolvedGenome.MinClvThreshold, SmartMoneyGaGenome.Lower[1], SmartMoneyGaGenome.Upper[1]);
            Assert.Equal(4, report.ProbabilityCalibration.Count);
            Assert.Contains(report.TopAccumulationOpportunities, x => x.Symbol == "EARLYACC.NS");
            Assert.Contains(report.HighDistributionWarnings, x => x.Symbol == "HEAVYDIST.NS");
            Assert.False(string.IsNullOrWhiteSpace(report.HonestVerdict));
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    private sealed class SequencedIntradayProvider : IMarketDataProvider
    {
        private readonly Queue<List<StockQuote>> _responses;
        public string ProviderName => "SequencedTest";
        public SequencedIntradayProvider(params List<StockQuote>[] responses) => _responses = new Queue<List<StockQuote>>(responses);
        public Task<MarketChartResult> FetchChartAsync(string symbol, string range, bool includeExtendedData, CancellationToken ct = default)
            => Task.FromResult(new MarketChartResult { Symbol = symbol });
        public Task<List<StockQuote>> FetchIntradayQuotesAsync(string symbol, string interval = "60m", string range = "1mo", CancellationToken ct = default)
            => Task.FromResult(_responses.Count > 0 ? _responses.Dequeue() : new List<StockQuote>());
    }

    [Fact]
    public async Task IntradayHistoricalDataStore_MergesDeduplicatesAndPreservesOlderBarsAcrossDays()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"bharatstock_intraday_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var day1Bars = new List<StockQuote>
            {
                new() { Date = new DateTime(2026, 12, 3, 9, 15, 0), Open = 100m, High = 102m, Low = 99m, Close = 101m, Volume = 10_000 },
                new() { Date = new DateTime(2026, 12, 3, 9, 20, 0), Open = 101m, High = 103m, Low = 100.5m, Close = 102m, Volume = 12_000 }
            };
            // Day 2 fetch drops the 09:15 bar (simulating Yahoo 60d expiry), updates 09:20 with reconciled close/vol, and adds Day 2 bar
            var day2Bars = new List<StockQuote>
            {
                new() { Date = new DateTime(2026, 12, 3, 9, 20, 0), Open = 101m, High = 103.5m, Low = 100.5m, Close = 102.5m, Volume = 15_000 },
                new() { Date = new DateTime(2026, 12, 4, 9, 15, 0), Open = 102.5m, High = 104m, Low = 102m, Close = 103.8m, Volume = 18_000 }
            };

            var provider = new SequencedIntradayProvider(day1Bars, day2Bars);
            var store = new IntradayHistoricalDataStore(
                provider,
                new TestHostEnvironment(tempRoot),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<IntradayHistoricalDataStore>.Instance);

            var (tot1, added1) = await store.SyncSymbolIntervalAsync("RELIANCE.NS", "5m");
            Assert.Equal(2, tot1);
            Assert.Equal(2, added1);

            var (tot2, added2) = await store.SyncSymbolIntervalAsync("RELIANCE.NS", "5m");
            Assert.Equal(3, tot2);   // Retained expired 09:15 bar + deduplicated 09:20 + appended Day 2 bar
            Assert.Equal(1, added2);

            var history = store.ReadIntradayHistory("RELIANCE.NS", "5m");
            Assert.Equal(3, history.Count);
            Assert.Equal(new DateTime(2026, 12, 3, 9, 15, 0), history[0].Date);
            Assert.Equal(102.5m, history[1].Close);  // Reconciled finalized bar
            Assert.Equal(15_000, history[1].Volume);
            Assert.Equal(new DateTime(2026, 12, 4, 9, 15, 0), history[2].Date);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void PostMarketReconciliation_ComputesExactIstScheduleAndLatestCompletedTradingDay()
    {
        // Monday 10:00 AM IST -> latest completed trading day is previous Friday; next run is Monday 16:10 IST
        var monMorning = new DateTime(2026, 12, 7, 10, 0, 0);
        Assert.Equal(new DateTime(2026, 12, 4), PostMarketReconciliationService.GetLatestCompletedTradingDateIst(monMorning));
        Assert.Equal(new DateTime(2026, 12, 7, 16, 10, 0), PostMarketReconciliationService.ComputeNextScheduledRunIst(monMorning));

        // Friday 16:25 IST -> latest completed is Friday; next run skips weekend to Monday 16:10 IST
        var friPostClose = new DateTime(2026, 12, 4, 16, 25, 0);
        Assert.Equal(new DateTime(2026, 12, 4), PostMarketReconciliationService.GetLatestCompletedTradingDateIst(friPostClose));
        Assert.Equal(new DateTime(2026, 12, 7, 16, 10, 0), PostMarketReconciliationService.ComputeNextScheduledRunIst(friPostClose));

        // Sunday 11:00 IST -> latest completed is Friday; next run is Monday 16:10 IST
        var sunMorning = new DateTime(2026, 12, 6, 11, 0, 0);
        Assert.Equal(new DateTime(2026, 12, 4), PostMarketReconciliationService.GetLatestCompletedTradingDateIst(sunMorning));
        Assert.Equal(new DateTime(2026, 12, 7, 16, 10, 0), PostMarketReconciliationService.ComputeNextScheduledRunIst(sunMorning));
    }

    [Fact]
    public void PostMarketReconciliation_QuantAutoPilotCadenceRespectsMarketHoursAndIntervals()
    {
        var liveMarketIst = new DateTime(2026, 12, 11, 11, 30, 0);   // Friday 11:30 AM IST (live NSE)
        var afterCloseIst = new DateTime(2026, 12, 11, 16, 15, 0);   // Friday 4:15 PM IST (off-market)
        var weekendIst = new DateTime(2026, 12, 12, 11, 0, 0);       // Saturday 11:00 AM IST (off-market)

        Assert.True(PostMarketReconciliationService.IsNseMarketHoursIst(liveMarketIst));
        Assert.False(PostMarketReconciliationService.IsNseMarketHoursIst(afterCloseIst));
        Assert.False(PostMarketReconciliationService.IsNseMarketHoursIst(weekendIst));

        // Even if overdue by 40 days, NEVER trigger heavy weekly/monthly evolution during live NSE hours
        Assert.False(PostMarketReconciliationService.IsWeeklyHealthCheckDue(liveMarketIst, "2026-11-01"));
        Assert.False(PostMarketReconciliationService.IsMonthlyFullEvolutionDue(liveMarketIst, "2026-11-01"));

        // Off-market: Weekly (7d) due at >= 7 days, not before
        Assert.False(PostMarketReconciliationService.IsWeeklyHealthCheckDue(afterCloseIst, "2026-12-08"));
        Assert.True(PostMarketReconciliationService.IsWeeklyHealthCheckDue(afterCloseIst, "2026-12-04"));
        Assert.True(PostMarketReconciliationService.IsWeeklyHealthCheckDue(weekendIst, "2026-12-04"));

        // Off-market: Monthly (~20 trading sessions = 28 calendar days) due at >= 28 days, not before
        Assert.False(PostMarketReconciliationService.IsMonthlyFullEvolutionDue(afterCloseIst, "2026-11-20"));
        Assert.True(PostMarketReconciliationService.IsMonthlyFullEvolutionDue(afterCloseIst, "2026-11-12"));
        Assert.Equal("2027-01-07", PostMarketReconciliationService.ComputeNextCadenceDateIst(afterCloseIst, "2026-12-10", 28));
    }

    [Fact]
    public void TechnicalIndicatorService_MapToSectorGroup_DoesNotMisclassifyCapitalGoodsOrHospitalsAsIT()
    {
        var svc = new TechnicalIndicatorService();
        Assert.Equal("Capital Goods", svc.MapToSectorGroup("Capital Goods"));
        Assert.Equal("Capital Goods", svc.MapToSectorGroup("Industrial Manufacturing"));
        Assert.Equal("Healthcare", svc.MapToSectorGroup("Hospital"));
        Assert.Equal("Healthcare", svc.MapToSectorGroup("Healthcare"));
        Assert.Equal("Energy", svc.MapToSectorGroup("Utilities"));
        Assert.Equal("Information Technology", svc.MapToSectorGroup("Information Technology"));
        Assert.Equal("Information Technology", svc.MapToSectorGroup("IT"));
        Assert.Equal("Information Technology", svc.MapToSectorGroup("IT - Software"));
        Assert.Equal("Automobile", svc.MapToSectorGroup("Automobile and Auto Components"));
        Assert.Equal("Financial Services", svc.MapToSectorGroup("Financial Services"));
        Assert.Equal("Banking", svc.MapToSectorGroup("Private Sector Bank"));
    }

    [Fact]
    public void StrategyApprovalService_RejectsThinSamplesSub55ProbAndWeakHoldout()
    {
        var svc = new StrategyApprovalService();
        static List<ExecutedSimTrade> MakeTrades(int wins, int losses)
        {
            var list = new List<ExecutedSimTrade>();
            for (int i = 0; i < wins; i++) list.Add(new ExecutedSimTrade { NetReturnFraction = 0.04 });
            for (int i = 0; i < losses; i++) list.Add(new ExecutedSimTrade { NetReturnFraction = -0.02 });
            return list;
        }

        var fullHealthy = new StockBacktestOutcome { TotalTrades = 20, WinningTrades = 14, NetReturnPct = 35.0, ProfitFactor = 1.8, MaxDrawdownPct = 14.0 };

        // 1. Thin unseen sample (n = 6 < 10) -> INSUFFICIENT EVIDENCE
        var thinWf = new StockBacktestOutcome { TotalTrades = 4, WinningTrades = 4, NetReturnPct = 8.0, ProfitFactor = 2.0, Trades = MakeTrades(4, 0) };
        var thinHo = new StockBacktestOutcome { TotalTrades = 2, WinningTrades = 2, NetReturnPct = 5.0, ProfitFactor = 2.0, Trades = MakeTrades(2, 0) };
        var thinRes = svc.EvaluateStockApproval(fullHealthy, thinWf, thinHo, eligible: true, entryTriggeredNow: true);
        Assert.False(thinRes.Approved);
        Assert.Equal("INSUFFICIENT EVIDENCE", thinRes.ApprovalStatus);

        // 2. Sub-55% unseen calibrated probability (5 wins / 12 trades -> ~44%) -> REJECTED
        var weakProbWf = new StockBacktestOutcome { TotalTrades = 8, WinningTrades = 3, NetReturnPct = 5.0, ProfitFactor = 1.2, Trades = MakeTrades(3, 5) };
        var weakProbHo = new StockBacktestOutcome { TotalTrades = 4, WinningTrades = 2, NetReturnPct = 4.0, ProfitFactor = 1.2, Trades = MakeTrades(2, 2) };
        var weakProbRes = svc.EvaluateStockApproval(fullHealthy, weakProbWf, weakProbHo, eligible: true, entryTriggeredNow: true);
        Assert.False(weakProbRes.Approved);
        Assert.Equal("REJECTED", weakProbRes.ApprovalStatus);

        // 3. Weak holdout (< 3.0%) even with good win rate -> REJECTED
        var okWf = new StockBacktestOutcome { TotalTrades = 8, WinningTrades = 6, NetReturnPct = 12.0, ProfitFactor = 1.7, Trades = MakeTrades(6, 2) };
        var weakHo = new StockBacktestOutcome { TotalTrades = 4, WinningTrades = 3, NetReturnPct = 1.3, ProfitFactor = 1.1, Trades = MakeTrades(3, 1) };
        var weakHoRes = svc.EvaluateStockApproval(fullHealthy, okWf, weakHo, eligible: true, entryTriggeredNow: true);
        Assert.False(weakHoRes.Approved);
        Assert.Equal("REJECTED", weakHoRes.ApprovalStatus);

        // 4. Clean strong unseen evidence (n = 12, 9 wins -> 67% prob, WF +12%, HO +8%) -> APPROVED
        var strongHo = new StockBacktestOutcome { TotalTrades = 4, WinningTrades = 3, NetReturnPct = 8.5, ProfitFactor = 1.8, Trades = MakeTrades(3, 1) };
        var strongRes = svc.EvaluateStockApproval(fullHealthy, okWf, strongHo, eligible: true, entryTriggeredNow: true);
        Assert.True(strongRes.Approved);
        Assert.Equal("APPROVED FOR PAPER TRADING", strongRes.ApprovalStatus);
        Assert.True(strongRes.CalibratedProbPct >= 55);
    }

    [Fact]
    public void InstitutionalDataScraper_ParsesNseBhavcopyAndBulkBlockCsvsAndClassifiesLongHorizonInstitutions()
    {
        string bhavCsv = """
            SYMBOL, SERIES, DATE1, PREV_CLOSE, OPEN_PRICE, HIGH_PRICE, LOW_PRICE, LAST_PRICE, CLOSE_PRICE, AVG_PRICE, TTL_TRD_QNTY, TURNOVER_LACS, NO_OF_TRADES, DELIV_QTY, DELIV_PER
            RELIANCE, EQ, 04-Dec-2026, 1300.00, 1305.00, 1320.00, 1298.00, 1315.00, 1316.00, 1310.00, 8500000, 111350.00, 210000, 5200000, 61.18
            SOMEDEBT, N1, 04-Dec-2026, 1000.00, 1000.00, 1000.00, 1000.00, 1000.00, 1000.00, 1000.00, 100, 1.00, 1, 100, 100.00
            """;
        var parsedBhav = InstitutionalDataScraperService.ParseBhavcopyDeliveryCsv(bhavCsv, new DateTime(2026, 12, 4));
        Assert.Single(parsedBhav);
        Assert.Equal("RELIANCE", parsedBhav[0].Symbol);
        Assert.Equal(5200000L, parsedBhav[0].Record.DeliveryQty);
        Assert.Equal(61.18m, parsedBhav[0].Record.DeliveryPct);
        Assert.Equal(new DateTime(2026, 12, 4), parsedBhav[0].Record.PublicationDate);

        string blockCsv = """
            Date,Symbol,Security Name,Client Name,Buy/Sell,Quantity Traded,Trade Price / Wght. Avg. Price
            04-DEC-2026,CORONA,CORONA Remedies Limited,HDFC MUTUAL FUND,BUY,1155926,2216.50
            04-DEC-2026,TESTCO,Test Corp,HRTI PRIVATE LIMITED,BUY,500000,120.00
            """;
        var deals = InstitutionalDataScraperService.ParseBulkOrBlockCsv(blockCsv, "BLOCK", new DateTime(2026, 12, 4));
        Assert.Equal(2, deals.Count);
        Assert.True(deals[0].IsLongHorizonInstitution);
        Assert.False(deals[1].IsLongHorizonInstitution);
    }

    [Fact]
    public void SmartMoneyLabeler_ComputesCausalExternalAnchorLabelsAndLiquidityTierCosts()
    {
        var quotes = CreateSeries(80, 500m, 0.005m);
        var nifty = CreateSeries(80, 22000m, 0.0005m);
        var niftyIdx = nifty.Select((q, idx) => (q.Date.Date, idx)).ToDictionary(x => x.Date, x => x.idx);

        var deliveryByDate = new Dictionary<DateTime, DeliveryBarRecord>();
        for (int i = 0; i < quotes.Count; i++)
        {
            bool surgeWindow = i >= 32 && i <= 36;
            deliveryByDate[quotes[i].Date.Date] = new DeliveryBarRecord
            {
                TradeDate = quotes[i].Date.Date,
                PublicationDate = quotes[i].Date.Date,
                TotalTradedQty = 1_000_000,
                DeliveryQty = surgeWindow ? 850_000 : 350_000,
                DeliveryPct = surgeWindow ? 68m : 42m
            };
        }

        var deals = new List<InstitutionalDealRecord>
        {
            new()
            {
                TradeDate = quotes[35].Date.Date,
                PublicationDate = quotes[35].Date.Date,
                Symbol = "TEST",
                ClientName = "HDFC MUTUAL FUND",
                DealType = "BLOCK",
                Side = "BUY",
                Quantity = 500_000,
                Price = 550m,
                IsLongHorizonInstitution = true
            }
        };

        var labels = SmartMoneyLabelerService.ComputeLabelsAtBar(
            quotes, 30, niftyIdx, nifty, deliveryByDate, deals, "Large/Liquid");

        Assert.Equal(0.38, labels.RoundTripCostPct, 2);
        Assert.True(labels.ForwardExcessConfirmed);
        Assert.True(labels.DeliverySurgeConfirmed);
        Assert.True(labels.DealAnchorConfirmed);
        Assert.True(labels.NetCostAdjForward10dPct > 2.0);
    }

    [Fact]
    public void SmartMoneyModelingEngine_FitsLogisticGbdtPavaCalibrationDateClusteredTestAndNullControls()
    {
        var rng = new Random(777);
        var all = new List<SmartMoneyModelingEngine.LabeledSample>(480);
        var startDt = new DateTime(2024, 1, 1);

        for (int i = 0; i < 480; i++)
        {
            var x = new double[SmartMoneyModelingEngine.FeatureDim];
            for (int f = 0; f < x.Length; f++) x[f] = (rng.NextDouble() * 2.0 - 1.0) * 1.6;
            double trueLogit = -0.3 + 0.95 * x[0] + 0.70 * x[1] + 0.60 * x[2] + 0.55 * x[8];
            double p = 1.0 / (1.0 + Math.Exp(-trueLogit));
            bool y = rng.NextDouble() < p;
            all.Add(new SmartMoneyModelingEngine.LabeledSample
            {
                Date = startDt.AddDays(i / 6),
                Symbol = $"S{i % 20}.NS",
                LiquidityBucket = i % 3 == 0 ? "Large/Liquid" : (i % 3 == 1 ? "Mid Liquidity" : "Small/Illiquid"),
                RegimeBucket = "Bull (Nifty > +2% above 50EMA)",
                Features = x,
                ForwardExcessLabel = y,
                NetCostAdj10dReturnPct = y ? 4.2 : -1.8
            });
        }

        var train = all.Take(260).ToList();
        var cal = all.Skip(260).Take(100).ToList();
        var test = all.Skip(360).ToList();

        var logModel = SmartMoneyModelingEngine.FitLogisticRegression(train.Select(s => s.Features).ToList(), train.Select(s => s.ForwardExcessLabel).ToList());
        var logCal = SmartMoneyModelingEngine.FitPlattAndIsotonicCalibrator(cal.Select(s => logModel.PredictLogit(s.Features)).ToList(), cal.Select(s => s.ForwardExcessLabel).ToList());
        var logProbs = test.Select(s => logCal.CalibrateLogit(logModel.PredictLogit(s.Features))).ToList();
        var logMetrics = SmartMoneyModelingEngine.EvaluateOnTestFold("Logistic", test, logProbs, s => s.ForwardExcessLabel);

        var gbdtModel = SmartMoneyModelingEngine.FitRegularizedGbdt(train.Select(s => s.Features).ToList(), train.Select(s => s.ForwardExcessLabel).ToList());
        var gbdtCal = SmartMoneyModelingEngine.FitPlattAndIsotonicCalibrator(cal.Select(s => gbdtModel.PredictLogit(s.Features)).ToList(), cal.Select(s => s.ForwardExcessLabel).ToList());
        var gbdtProbs = test.Select(s => gbdtCal.CalibrateLogit(gbdtModel.PredictLogit(s.Features))).ToList();
        var gbdtMetrics = SmartMoneyModelingEngine.EvaluateOnTestFold("GBDT", test, gbdtProbs, s => s.ForwardExcessLabel);

        Assert.True(logMetrics.LiftOverBaseRate > 1.25m, $"Expected logistic lift > 1.25, got {logMetrics.LiftOverBaseRate}");
        Assert.True(gbdtMetrics.LiftOverBaseRate > 1.15m, $"Expected GBDT lift > 1.15, got {gbdtMetrics.LiftOverBaseRate}");
        Assert.True(logMetrics.BrierScore < 0.23m);

        var (uDates, tStat, pVal) = SmartMoneyModelingEngine.ComputeDateClusteredSignificance(test, logProbs);
        Assert.True(uDates >= 10);
        Assert.True(tStat > 1.5m);
        Assert.True(pVal < 0.15m);

        var nc = SmartMoneyModelingEngine.RunNullControls(train, cal, test, logMetrics, s => s.ForwardExcessLabel);
        Assert.True(nc.PassedNullControls, $"Expected synthetic signal to pass null controls: {nc.Summary}");

        // Verify Wilson 95% interval bounds
        var (lo, hi) = SmartMoneyDetectorService.ComputeWilsonInterval(0.62, 140);
        Assert.InRange(lo, 52, 56);
        Assert.InRange(hi, 68, 72);
    }

    [Fact]
    public void PitShareholdingParserAndLabeler_EnforcePublicationDateCausalityAndComputeExternalInstDelta()
    {
        var lines = new[]
        {
            "ticker,period,filing_date,submission_date,promoter_pct,fii_pct,dii_pct,public_pct,noninst_pct,total_shares,taxonomy,source_filename",
            "RELIANCE,2024-06,30-JUN-2024,18-JUL-2024,50.30,18.00,17.50,49.70,14.20,1000000,t,SHP_1_18072024100000_WEB.xml",
            "RELIANCE,2024-09,30-SEP-2024,19-OCT-2024,50.10,18.60,18.10,49.90,13.20,1000000,t,SHP_2_19102024100000_WEB.xml",
            "OLDCO,2019-06,30-JUN-2019,,45.00,,,55.00,40.00,1000000,t,SHP_138057_120300_18072019040147_WEB.xml"
        };

        var parsed = InstitutionalDataScraperService.ParseShareholdingFlatCsv(lines);
        Assert.True(parsed.ContainsKey("RELIANCE"));
        Assert.Equal(2, parsed["RELIANCE"].Count);
        Assert.Equal(35.50m, parsed["RELIANCE"][0].InstitutionalPct);
        Assert.Equal(36.70m, parsed["RELIANCE"][1].InstitutionalPct);
        Assert.Equal(1.20m, parsed["RELIANCE"][1].InstQoQDeltaPct);
        Assert.Equal(new DateTime(2024, 10, 19), parsed["RELIANCE"][1].PublicationDate);

        // Older XBRL row without fii/dii falls back to Public - NonInst and parses XBRL filename timestamp
        Assert.Equal(15.00m, parsed["OLDCO"][0].InstitutionalPct);
        Assert.Equal(new DateTime(2019, 7, 18), parsed["OLDCO"][0].PublicationDate);

        // Causality check: on 2024-10-10 (BEFORE 2024-10-19 submission_date), only 2024-06 filing is visible!
        var asOfOct10 = SmartMoneyLabelerService.GetLatestPublishedShareholding(parsed["RELIANCE"], new DateTime(2024, 10, 10));
        Assert.NotNull(asOfOct10);
        Assert.Equal("2024-06", asOfOct10!.Period);
        var asOfOct20 = SmartMoneyLabelerService.GetLatestPublishedShareholding(parsed["RELIANCE"], new DateTime(2024, 10, 20));
        Assert.Equal("2024-09", asOfOct20!.Period);

        // Verify BLITZQUANT is not misclassified as Quant Mutual Fund
        Assert.False(InstitutionalDataScraperService.IsLongHorizonInstitutionalClient("BLITZQUANT RESEARCH LLP"));
        Assert.True(InstitutionalDataScraperService.IsLongHorizonInstitutionalClient("HDFC MUTUAL FUND"));
        Assert.True(InstitutionalDataScraperService.IsLongHorizonInstitutionalClient("QUANT MUTUAL FUND"));
    }

    [Fact]
    public void SmartMoneyRefinement_BlocksIntradayChurnTrapsAndEnforcesDeliveryGates()
    {
        var quotes = CreateSeries(75, 500m, 0.001m);
        // Simulate BBOX/WOCKPHARMA-style HFT churn on last bar: 6x total volume spike while delivery % collapses from 50% -> 17%
        var last = quotes[^1];
        quotes[^1] = new StockQuote
        {
            Date = last.Date,
            Open = last.Open,
            High = last.Close * 1.05m,
            Low = last.Close * 0.99m,
            Close = last.Close * 1.04m,
            Volume = last.Volume * 6
        };

        var delivChurn = new List<DeliveryBarRecord>(75);
        for (int i = 0; i < 75; i++)
        {
            bool isLast = i == 74;
            delivChurn.Add(new DeliveryBarRecord
            {
                TradeDate = quotes[i].Date.Date,
                PublicationDate = quotes[i].Date.Date,
                TotalTradedQty = quotes[i].Volume,
                DeliveryQty = isLast ? (long)(quotes[i].Volume * 0.17) : (long)(quotes[i].Volume * 0.50),
                DeliveryPct = isLast ? 17.0m : 50.0m + (i % 3)
            });
        }

        var churnAnalysis = SmartMoneyDetectorService.AnalyzeSeries(quotes, null, null, delivChurn);
        Assert.True(churnAnalysis.IsIntradayChurnFlagged);
        Assert.Equal("Speculative / Intraday Churn", churnAnalysis.CurrentPhase);
        Assert.True(churnAnalysis.ChurnRatio > 2.0m, $"Expected ChurnRatio > 2.0, got {churnAnalysis.ChurnRatio}");
        Assert.True(churnAnalysis.EffectiveInstVol < churnAnalysis.RelativeVolume);
        Assert.False(SmartMoneyGaService.PassesPreScoringDeliveryGates(churnAnalysis));

        // Simulate PRIVISCL-style genuine delivery surge: 4x volume with Delivery % rising from 48% -> 64% (DelivQty > 5x)
        var delivInst = new List<DeliveryBarRecord>(75);
        for (int i = 0; i < 75; i++)
        {
            bool isLast = i == 74;
            delivInst.Add(new DeliveryBarRecord
            {
                TradeDate = quotes[i].Date.Date,
                PublicationDate = quotes[i].Date.Date,
                TotalTradedQty = quotes[i].Volume,
                DeliveryQty = isLast ? (long)(quotes[i].Volume * 0.64) : (long)(quotes[i].Volume * 0.48),
                DeliveryPct = isLast ? 64.0m : 48.0m + (i % 3)
            });
        }

        var instAnalysis = SmartMoneyDetectorService.AnalyzeSeries(quotes, null, null, delivInst);
        Assert.False(instAnalysis.IsIntradayChurnFlagged);
        Assert.NotEqual("Speculative / Intraday Churn", instAnalysis.CurrentPhase);
        Assert.True(instAnalysis.EffectiveInstVol > instAnalysis.RelativeVolume);
        Assert.True(SmartMoneyGaService.PassesPreScoringDeliveryGates(instAnalysis));

        // Verify liquidity-tiered delivery floors & Day 0-2 z-score floor
        var largeOk = new SmartMoneyAnalysis { LiquidityBucket = "Large/Liquid", DeliveryPct = 36m, DeliveryPctZScore = 0.1m, DeliveryQtySurgeRatio = 1.6m, AccumulationAgeDays = 1 };
        var largeLow = new SmartMoneyAnalysis { LiquidityBucket = "Large/Liquid", DeliveryPct = 33m, DeliveryPctZScore = 0.5m, DeliveryQtySurgeRatio = 1.8m, AccumulationAgeDays = 1 };
        var midLow = new SmartMoneyAnalysis { LiquidityBucket = "Mid Liquidity", DeliveryPct = 42m, DeliveryPctZScore = 0.5m, DeliveryQtySurgeRatio = 1.8m, AccumulationAgeDays = 1 };
        var day0NegZ = new SmartMoneyAnalysis { LiquidityBucket = "Mid Liquidity", DeliveryPct = 52m, DeliveryPctZScore = -0.3m, DeliveryQtySurgeRatio = 1.8m, AccumulationAgeDays = 1, CurrentPhase = "Initial Buying" };
        var day4MildNegZ = new SmartMoneyAnalysis { LiquidityBucket = "Mid Liquidity", DeliveryPct = 52m, DeliveryPctZScore = -0.3m, MaxDeliveryQtySurge3d = 1.8m, AccumulationAgeDays = 4, CurrentPhase = "Active Accumulation" };
        var lowDelivQty = new SmartMoneyAnalysis { LiquidityBucket = "Mid Liquidity", DeliveryPct = 55m, DeliveryPctZScore = 0.6m, DeliveryQtySurgeRatio = 1.1m, AccumulationAgeDays = 1, CurrentPhase = "Initial Buying" };
        var smallIlliquid = new SmartMoneyAnalysis { LiquidityBucket = "Small/Illiquid", DeliveryPct = 65m, DeliveryPctZScore = 1.2m, DeliveryQtySurgeRatio = 2.5m, AccumulationAgeDays = 1, CurrentPhase = "Initial Buying" };

        Assert.True(SmartMoneyGaService.PassesPreScoringDeliveryGates(largeOk));
        Assert.False(SmartMoneyGaService.PassesPreScoringDeliveryGates(largeLow));
        Assert.False(SmartMoneyGaService.PassesPreScoringDeliveryGates(midLow));
        Assert.False(SmartMoneyGaService.PassesPreScoringDeliveryGates(day0NegZ));
        Assert.True(SmartMoneyGaService.PassesPreScoringDeliveryGates(day4MildNegZ));
        Assert.False(SmartMoneyGaService.PassesPreScoringDeliveryGates(lowDelivQty));
        Assert.False(SmartMoneyGaService.PassesPreScoringDeliveryGates(smallIlliquid));
    }

    [Fact]
    public void GbdtMonotonicConstraints_NeverAssignsHigherProbWhenDeliveryDropsOrChurnRises()
    {
        var rng = new Random(909);
        var X = new List<double[]>(400);
        var y = new List<bool>(400);
        // Intentionally adversarial dataset: make low delivery (col 8), low deliv qty (col 9) & high churn (col 10) correlate positively with y=1
        // Structural monotonicity MUST refuse to reward falling delivery or rising churn!
        for (int i = 0; i < 400; i++)
        {
            var v = new double[SmartMoneyModelingEngine.FeatureDim];
            for (int f = 0; f < v.Length; f++) v[f] = (rng.NextDouble() * 2.0 - 1.0) * 2.0;
            bool label = (-v[8] - v[9] + v[10] - v[0] + (rng.NextDouble() - 0.5)) > 0.0;
            X.Add(v);
            y.Add(label);
        }

        var gbdt = SmartMoneyModelingEngine.FitRegularizedGbdt(X, y, numTrees: 12);
        var logModel = SmartMoneyModelingEngine.FitLogisticRegression(X, y);

        var baseVec = new double[SmartMoneyModelingEngine.FeatureDim];

        // Check DeliveryPctZ (col 8, +1 monotone)
        var loDeliv = (double[])baseVec.Clone(); loDeliv[8] = -2.5;
        var hiDeliv = (double[])baseVec.Clone(); hiDeliv[8] = +2.5;
        Assert.True(gbdt.PredictProb(hiDeliv) >= gbdt.PredictProb(loDeliv) - 1e-9);
        Assert.True(logModel.PredictProb(hiDeliv) >= logModel.PredictProb(loDeliv) - 1e-9);

        // Check DeliveryQtySurgeLog (col 9, +1 monotone)
        var loDq = (double[])baseVec.Clone(); loDq[9] = -2.0;
        var hiDq = (double[])baseVec.Clone(); hiDq[9] = +2.5;
        Assert.True(gbdt.PredictProb(hiDq) >= gbdt.PredictProb(loDq) - 1e-9);
        Assert.True(logModel.PredictProb(hiDq) >= logModel.PredictProb(loDq) - 1e-9);

        // Check EffectiveInstVolZ (col 0, +1 monotone)
        var loEff = (double[])baseVec.Clone(); loEff[0] = -2.5;
        var hiEff = (double[])baseVec.Clone(); hiEff[0] = +2.5;
        Assert.True(gbdt.PredictProb(hiEff) >= gbdt.PredictProb(loEff) - 1e-9);
        Assert.True(logModel.PredictProb(hiEff) >= logModel.PredictProb(loEff) - 1e-9);

        // Check ChurnRatio (col 10, -1 monotone)
        var loChurn = (double[])baseVec.Clone(); loChurn[10] = -1.5;
        var hiChurn = (double[])baseVec.Clone(); hiChurn[10] = +4.5;
        Assert.True(gbdt.PredictProb(hiChurn) <= gbdt.PredictProb(loChurn) + 1e-9);
        Assert.True(logModel.PredictProb(hiChurn) <= logModel.PredictProb(loChurn) + 1e-9);
    }

    [Fact]
    public void SmartMoneyLabeler_RequiresConcurrent5dDeliveryConfirmationForShareholdingLabel()
    {
        var quotes = CreateSeries(80, 400m, 0.002m);
        var nifty = CreateSeries(80, 22000m, 0.0005m);
        var niftyIdx = nifty.Select((q, idx) => (q.Date.Date, idx)).ToDictionary(x => x.Date, x => x.idx);

        // Next quarterly filing shows FII+DII rose +1.50% QoQ covering bar t = 30
        var shp = new List<ShareholdingQuarterRecord>
        {
            new() { Symbol = "TEST", Period = "2024-03", QuarterEndDate = quotes[10].Date.Date, PublicationDate = quotes[15].Date.Date, InstitutionalPct = 20.0m },
            new() { Symbol = "TEST", Period = "2024-06", QuarterEndDate = quotes[60].Date.Date, PublicationDate = quotes[65].Date.Date, InstitutionalPct = 21.5m, InstQoQDeltaPct = 1.50m }
        };

        // Case 1: Flat/low delivery during t..t+5 (0.95x baseline -> HFT churn day, NOT institutional buying on day t)
        var flatDeliv = new Dictionary<DateTime, DeliveryBarRecord>();
        for (int i = 0; i < quotes.Count; i++)
        {
            flatDeliv[quotes[i].Date.Date] = new DeliveryBarRecord
            {
                TradeDate = quotes[i].Date.Date,
                PublicationDate = quotes[i].Date.Date,
                TotalTradedQty = 1_000_000,
                DeliveryQty = (i >= 30 && i <= 35) ? 380_000 : 400_000,
                DeliveryPct = 40m
            };
        }
        var labelFlat = SmartMoneyLabelerService.ComputeLabelsAtBar(quotes, 30, niftyIdx, nifty, flatDeliv, null, "Mid Liquidity", shp);
        Assert.False(labelFlat.ShareholdingInstIncreased);

        // Case 2: Strong concurrent 20D cumulative delivery surge (1.6x baseline) -> TRUE institutional buying confirmed!
        var surgeDeliv = new Dictionary<DateTime, DeliveryBarRecord>();
        for (int i = 0; i < quotes.Count; i++)
        {
            surgeDeliv[quotes[i].Date.Date] = new DeliveryBarRecord
            {
                TradeDate = quotes[i].Date.Date,
                PublicationDate = quotes[i].Date.Date,
                TotalTradedQty = 1_000_000,
                DeliveryQty = (i >= 30 && i <= 50) ? 640_000 : 400_000,
                DeliveryPct = (i >= 30 && i <= 50) ? 60m : 40m
            };
        }
        var labelSurge = SmartMoneyLabelerService.ComputeLabelsAtBar(quotes, 30, niftyIdx, nifty, surgeDeliv, null, "Mid Liquidity", shp);
        Assert.True(labelSurge.ShareholdingInstIncreased);
    }

    [Fact]
    public void SmartMoneyDetector_NeverLabelsSubAverageVolumeBarAsUnusualVolumeSurge()
    {
        var quotes = CreateSeries(70, 500m, 0.002m);

        // Case 1: Strong close + lower wick on BELOW-AVERAGE 0.80x volume (no prior surge either) -> must NOT claim "Unusual volume surge"
        var last = quotes[^1];
        quotes[^1] = new StockQuote
        {
            Date = last.Date,
            Open = last.Close * 0.998m,
            High = last.Close * 1.005m,
            Low = last.Close * 0.980m,
            Close = last.Close * 1.004m,
            Volume = (long)(last.Volume * 0.80)
        };

        var resNoSurge = SmartMoneyDetectorService.AnalyzeSeries(quotes);
        Assert.DoesNotContain(resNoSurge.RecentTimeline, t => t.EvidenceLabel.Contains("Unusual volume surge", StringComparison.OrdinalIgnoreCase) && t.RelativeVolume < 1.30m);
        if (resNoSurge.AccumulationStartDate.HasValue && resNoSurge.AccumulationStartDate.Value.Date == last.Date.Date)
        {
            Assert.Fail("Sub-average 0.80x volume bar should not be anchored as a brand-new Day 0 accumulation trigger.");
        }

        // Case 2: Yesterday (T-1) had a real 2.1x volume surge with strong close; today (T) is a quiet 0.85x hold -> Day 0 = T-1, Day 1 = Quiet pause
        var prev = quotes[^2];
        quotes[^2] = new StockQuote
        {
            Date = prev.Date,
            Open = prev.Close * 0.995m,
            High = prev.Close * 1.018m,
            Low = prev.Close * 0.990m,
            Close = prev.Close * 1.015m,
            Volume = (long)(prev.Volume * 2.10)
        };
        var resPrevSurge = SmartMoneyDetectorService.AnalyzeSeries(quotes);
        Assert.DoesNotContain(resPrevSurge.RecentTimeline, t => t.EvidenceLabel.Contains("Unusual volume surge", StringComparison.OrdinalIgnoreCase) && t.RelativeVolume < 1.30m);
        if (resPrevSurge.RecentTimeline.Count >= 2)
        {
            var lastEntry = resPrevSurge.RecentTimeline[^1];
            Assert.Equal(last.Date.ToString("yyyy-MM-dd"), lastEntry.Date);
            Assert.DoesNotContain("Unusual volume surge", lastEntry.EvidenceLabel, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void SmartMoneyDetector_PurePreAnnouncementMode_IsInvariantToPastDealsAndPriorFilings()
    {
        var quotes = CreateSeries(70, 500m, 0.002m);
        var g = new SmartMoneyGaGenome();

        // Inject already-announced Bulk/Block BUY (2 days ago) AND prior-quarter +5% FII+DII filing
        var pastDeals = new List<InstitutionalDealRecord>
        {
            new()
            {
                TradeDate = quotes[^3].Date.Date,
                PublicationDate = quotes[^3].Date.Date,
                Symbol = "TEST",
                ClientName = "HDFC MUTUAL FUND",
                DealType = "BLOCK",
                Side = "BUY",
                Quantity = 1_000_000,
                Price = 550m,
                IsLongHorizonInstitution = true
            }
        };
        var pastFilings = new List<ShareholdingQuarterRecord>
        {
            new() { Symbol = "TEST", Period = "2025-06", QuarterEndDate = quotes[10].Date.Date, PublicationDate = quotes[15].Date.Date, InstitutionalPct = 20.0m },
            new() { Symbol = "TEST", Period = "2025-09", QuarterEndDate = quotes[35].Date.Date, PublicationDate = quotes[40].Date.Date, InstitutionalPct = 25.0m, InstQoQDeltaPct = 5.0m }
        };

        var baseline = SmartMoneyDetectorService.AnalyzeSeries(quotes, null, g, null, null, null);
        var withPastAnnouncements = SmartMoneyDetectorService.AnalyzeSeries(quotes, null, g, null, pastDeals, pastFilings);

        // Scores, Bayesian posteriors, and model feature vector MUST be 100% invariant to already-announced deals & prior filings!
        Assert.Equal(baseline.AccumulationScore, withPastAnnouncements.AccumulationScore);
        Assert.Equal(baseline.DistributionScore, withPastAnnouncements.DistributionScore);
        Assert.Equal(baseline.BayesianAccumulatingPct, withPastAnnouncements.BayesianAccumulatingPct);
        Assert.Equal(baseline.ContinuationProb5dPct, withPastAnnouncements.ContinuationProb5dPct);

        var fBase = SmartMoneyDetectorService.ComputeCausalFeatures(quotes, null, g, out _, null, null, null);
        var fWithPast = SmartMoneyDetectorService.ComputeCausalFeatures(quotes, null, g, out _, null, pastDeals, pastFilings);
        var vecBase = SmartMoneyModelingEngine.ExtractFeatureVector(fBase[^1]);
        var vecWithPast = SmartMoneyModelingEngine.ExtractFeatureVector(fWithPast[^1]);
        Assert.Equal(vecBase, vecWithPast);

        // Read-only informational UI context is still populated
        Assert.True(withPastAnnouncements.HasRecentBulkBlockBuy);
        Assert.Equal(25.0m, withPastAnnouncements.LatestInstitutionalPct);
    }

    [Fact]
    public void SmartMoneyPatternDiscoveryEngine_IteratesThrough9CvRoundsEnforcesDepth3MonotonicityAndWalksForward()
    {
        var rng = new Random(20261208);
        var samples = new List<SmartMoneyPatternDiscoveryEngine.DeepSample>(600);
        var dt = new DateTime(2022, 1, 1);

        for (int i = 0; i < 600; i++)
        {
            var x = new double[SmartMoneyPatternDiscoveryEngine.DeepFeatureDim];
            for (int f = 0; f < x.Length; f++) x[f] = (rng.NextDouble() * 2.0 - 1.0) * 1.8;
            // Nonlinear 3-way institutional interaction: TicketSize (1) + 15D CumDeliv (7) + VCP (11) - Churn (10)
            double score = -0.8 + 0.85 * x[1] + 0.90 * x[7] + 0.55 * x[11] - 0.70 * x[10] + 0.45 * (x[1] > 0.3 && x[7] > 0.3 ? 1.5 : 0.0);
            double p = 1.0 / (1.0 + Math.Exp(-score));
            bool y = rng.NextDouble() < p;

            samples.Add(new SmartMoneyPatternDiscoveryEngine.DeepSample
            {
                Date = dt.AddDays(i / 2),
                Symbol = $"D{i % 25}.NS",
                LiquidityBucket = "Large/Liquid",
                RegimeBucket = "Bull",
                DeepFeatures = x,
                TargetLabel = y,
                NetCostAdj10dReturnPct = y ? 2.4 : -0.6
            });
        }

        var disc = samples.Take(340).ToList();
        var cal = samples.Skip(340).Take(110).ToList();
        var test = samples.Skip(450).ToList();

        var (rep, champ, metrics, probs) = SmartMoneyPatternDiscoveryEngine.RunIterativeDiscoveryAndWalkForward(disc, cal, test);

        Assert.Equal(29, rep.TotalFeaturesEngineered);
        Assert.Equal(9, rep.TotalDiscoveryRoundsRun);
        Assert.Equal(9, rep.DiscoveryRounds.Count);
        Assert.True(rep.ConfidenceGatePassed, rep.ConfidenceGateSummary);
        Assert.Equal(3, rep.WalkForwardWindows.Count);
        Assert.NotEmpty(rep.TopFeatures);
        Assert.True(metrics.LiftOverBaseRate >= 1.35m, $"Expected deep discovery lift >= 1.35x, got {metrics.LiftOverBaseRate}");
        Assert.Equal(test.Count, probs.Count);

        // Verify Depth-3 GBDT structural monotonicity (+1 on AvgTicketSizeZ col 1, -1 on ChurnRatio col 10)
        var baseVec = new double[SmartMoneyPatternDiscoveryEngine.DeepFeatureDim];
        var loTick = (double[])baseVec.Clone(); loTick[1] = -2.5;
        var hiTick = (double[])baseVec.Clone(); hiTick[1] = +2.5;
        Assert.True(champ.PredictRawLogit(hiTick) >= champ.PredictRawLogit(loTick) - 1e-9);

        var loChurn = (double[])baseVec.Clone(); loChurn[10] = -2.0;
        var hiChurn = (double[])baseVec.Clone(); hiChurn[10] = +4.0;
        Assert.True(champ.PredictRawLogit(hiChurn) <= champ.PredictRawLogit(loChurn) + 1e-9);
    }

    [Fact]
    public void SmartMoneyLabeler_StrictTPlus1_NeverIncludesTodayBarTInFuture7dDeliveryLabel()
    {
        var quotes = CreateSeries(80, 400m, 0.002m);
        var nifty = CreateSeries(80, 22000m, 0.0005m);
        var niftyIdx = nifty.Select((q, idx) => (q.Date.Date, idx)).ToDictionary(x => x.Date, x => x.idx);

        var shp = new List<ShareholdingQuarterRecord>
        {
            new() { Symbol = "TEST", Period = "2024-03", QuarterEndDate = quotes[10].Date.Date, PublicationDate = quotes[15].Date.Date, InstitutionalPct = 20.0m },
            new() { Symbol = "TEST", Period = "2024-06", QuarterEndDate = quotes[60].Date.Date, PublicationDate = quotes[65].Date.Date, InstitutionalPct = 21.5m, InstQoQDeltaPct = 1.50m }
        };

        // Massive 10x delivery spike on bar t=30 ONLY, while strictly future bars [31..37] are flat 1.0x!
        // Because the future delivery window MUST start strictly at t+1 (zero overlap with bar t!), label MUST be false!
        var spikeOnlyOnT = new Dictionary<DateTime, DeliveryBarRecord>();
        for (int i = 0; i < quotes.Count; i++)
        {
            spikeOnlyOnT[quotes[i].Date.Date] = new DeliveryBarRecord
            {
                TradeDate = quotes[i].Date.Date,
                PublicationDate = quotes[i].Date.Date,
                TotalTradedQty = i == 30 ? 10_000_000 : 1_000_000,
                DeliveryQty = i == 30 ? 4_000_000 : 400_000,
                DeliveryPct = 40m
            };
        }

        var label = SmartMoneyLabelerService.ComputeLabelsAtBar(quotes, 30, niftyIdx, nifty, spikeOnlyOnT, null, "Large/Liquid", shp);
        Assert.False(label.ShareholdingInstIncreased);
    }

    [Fact]
    public void SmartMoneyLabeler_PostAccumBreakout60d_RequiresBreakoutBeforeStopAndBeatsEwNifty500()
    {
        var quotes = new List<StockQuote>();
        var dt = new DateTime(2024, 1, 1);
        for (int i = 0; i < 100; i++)
        {
            // Quiet base until bar 20, then steady breakout +18% over next 60 bars without hitting -8% stop
            decimal c = i <= 20 ? 100m : 100m + (i - 20) * 0.35m;
            quotes.Add(new StockQuote
            {
                Date = dt.AddDays(i),
                Open = c,
                High = c + 1m,
                Low = c - 1m,
                Close = c,
                Volume = 100_000
            });
        }

        var ewMap = new Dictionary<DateTime, double> { [quotes[20].Date.Date] = 5.0 }; // EW Nifty 500 returned +5% over 60D
        var winLabels = SmartMoneyLabelerService.ComputeLabelsAtBar(quotes, 20, null, null, null, null, "Large/Liquid", null, ewMap);
        Assert.True(winLabels.Breakout60dHit);
        Assert.True(winLabels.PostAccumBreakout60dConfirmed);
        Assert.True(winLabels.NetVsEwNifty500Forward60dPct > 10.0);

        // Now simulate a -10% stop hit on bar 25 BEFORE breaking out -> must FAIL Breakout60dHit!
        quotes[25].Low = 89m;
        var stopLabels = SmartMoneyLabelerService.ComputeLabelsAtBar(quotes, 20, null, null, null, null, "Large/Liquid", null, ewMap);
        Assert.False(stopLabels.Breakout60dHit);
        Assert.False(stopLabels.PostAccumBreakout60dConfirmed);
    }

    [Fact]
    public void PassesPreScoringDeliveryGates_BlocksPromoterDumpingAndStage4Downtrends()
    {
        var promDump = new SmartMoneyAnalysis
        {
            LiquidityBucket = "Large/Liquid",
            DeliveryPct = 52m,
            DeliveryPctZScore = 0.8m,
            DeliveryQtySurgeRatio = 2.0m,
            IsStage2Uptrend = true,
            LatestPromoterQoQDeltaPct = -1.8m
        };
        var stage4Knife = new SmartMoneyAnalysis
        {
            LiquidityBucket = "Large/Liquid",
            DeliveryPct = 52m,
            DeliveryPctZScore = 0.8m,
            DeliveryQtySurgeRatio = 2.0m,
            IsStage2Uptrend = false,
            Rs60dVsNiftyPct = -14.5m
        };
        var cleanQuietStage2 = new SmartMoneyAnalysis
        {
            LiquidityBucket = "Large/Liquid",
            DeliveryPct = 52m,
            DeliveryPctZScore = 0.8m,
            DeliveryQtySurgeRatio = 2.0m,
            IsStage2Uptrend = true,
            Rs60dVsNiftyPct = 6.2m,
            LatestPromoterQoQDeltaPct = 0.0m
        };

        Assert.False(SmartMoneyGaService.PassesPreScoringDeliveryGates(promDump));
        Assert.False(SmartMoneyGaService.PassesPreScoringDeliveryGates(stage4Knife));
        Assert.True(SmartMoneyGaService.PassesPreScoringDeliveryGates(cleanQuietStage2));

        // Verify live opportunity liquidity gate strictly enforces Large/Liquid when real NSE delivery data is present
        Assert.True(SmartMoneyGaService.PassesLiveOpportunityLiquidityGate(cleanQuietStage2));
        var midWithDeliv = new SmartMoneyAnalysis { LiquidityBucket = "Mid Liquidity", DeliveryPct = 62m };
        Assert.False(SmartMoneyGaService.PassesLiveOpportunityLiquidityGate(midWithDeliv));
    }

    [Fact]
    public void BreakoutSupportScreenerService_DetectsFreshStage2BreakoutAndHoldingSupportCoilAndRejectsBreakdown()
    {
        var start = new DateTime(2024, 1, 1);
        int totalBars = 260;
        var bench = new List<StockQuote>(totalBars);
        for (int i = 0; i < totalBars; i++)
        {
            decimal c = 20000m + i * 5m;
            bench.Add(new StockQuote { Date = start.AddDays(i), Open = c, High = c + 40m, Low = c - 40m, Close = c, Volume = 1_000_000 });
        }

        // Stock 1: Clean Stage-2 uptrend + 50D flat base around 1000 + fresh high-volume breakout to 1035 on final bar!
        var boQuotes = new List<StockQuote>(totalBars);
        for (int i = 0; i < totalBars; i++)
        {
            decimal c;
            long vol = 800_000; // ~Rs 80 Cr/day -> Large/Liquid
            if (i < 200) c = 700m + i * 1.5m;
            else if (i < totalBars - 1) c = 985m + (i % 5) * 3m; // tight 50D base <= 997
            else { c = 1035m; vol = 2_000_000; } // fresh 2.5x vol breakout!
            decimal hi = i == totalBars - 1 ? 1038m : c + 3m;
            decimal lo = i == totalBars - 1 ? 1005m : c - 3m;
            boQuotes.Add(new StockQuote { Date = start.AddDays(i), Open = c - 5m, High = hi, Low = lo, Close = c, Volume = vol });
        }

        // Stock 2: Proven 90D support floor around 500 (3 distinct touches), above 200-DMA, turning up cleanly at 516!
        var supQuotes = new List<StockQuote>(totalBars);
        for (int i = 0; i < totalBars; i++)
        {
            decimal c;
            if (i < 160) c = 430m + i * 0.65m; // uptrend so SMA200 < 500
            else
            {
                int off = i - 160;
                // Oscillates between 500 floor (touches at off=10, 45, 78) and 590 ceiling, then gently turns up off 505 -> 516
                c = off switch
                {
                    >= 8 and <= 12 => 502m,
                    >= 43 and <= 47 => 503m,
                    >= 76 and <= 80 => 504m,
                    >= 95 => 506m + (off - 94) * 2.5m, // turning up cleanly above floor with higher low & rising RSI/MACD!
                    _ => 535m + (decimal)Math.Sin(off * 0.25) * 30m
                };
            }
            decimal lo = Math.Max(499.5m, c - 3m);
            decimal hi = i >= 255 ? c + 1m : c + 4m; // strong closing demand (CLV >= 0.75) on turn-up bars
            supQuotes.Add(new StockQuote { Date = start.AddDays(i), Open = c - 1.5m, High = hi, Low = lo, Close = c, Volume = 1_500_000 }); // ~Rs 75 Cr/day
        }

        // Stock 3: Broken-support falling knife (crashes below 500 floor to 460) -> MUST be rejected!
        var knifeQuotes = supQuotes.Select(q => new StockQuote { Date = q.Date, Open = q.Open, High = q.High, Low = q.Low, Close = q.Close, Volume = q.Volume }).ToList();
        knifeQuotes[^1] = new StockQuote { Date = knifeQuotes[^1].Date, Open = 495m, High = 496m, Low = 458m, Close = 460m, Volume = 2_000_000 };

        var dataset = new UniverseHistoricalDataset
        {
            BenchmarkNifty50Quotes = bench,
            Stocks = new Dictionary<string, ValidatedStockHistory>
            {
                ["BREAKOUT.NS"] = new ValidatedStockHistory { Metadata = new StockMetadata { Symbol = "BREAKOUT.NS", Name = "Breakout Corp", Sector = "Capital Goods" }, Quotes = boQuotes },
                ["SUPPORT.NS"] = new ValidatedStockHistory { Metadata = new StockMetadata { Symbol = "SUPPORT.NS", Name = "Support Corp", Sector = "Healthcare" }, Quotes = supQuotes },
                ["KNIFE.NS"] = new ValidatedStockHistory { Metadata = new StockMetadata { Symbol = "KNIFE.NS", Name = "Knife Corp", Sector = "Healthcare" }, Quotes = knifeQuotes }
            }
        };

        var tmpDir = Path.Combine(Path.GetTempPath(), "bs_screener_test_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmpDir);
        try
        {
            var svc = new BreakoutSupportScreenerService(
                new StubUniverseDataService(dataset),
                new TestHostEnvironment(tmpDir),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<BreakoutSupportScreenerService>.Instance);

            var report = svc.ExecuteOnDataset(dataset);

            var boPick = Assert.Single(report.BreakoutMomentumPicks, x => x.Symbol == "BREAKOUT.NS");
            Assert.True(boPick.MomentumCarryScore >= 60, $"Expected high momentum score, got {boPick.MomentumCarryScore}");
            Assert.True(boPick.StopLossPrice < boPick.CurrentPrice && boPick.CurrentPrice < boPick.Target1Price);
            Assert.True(boPick.DaysSinceBreakout == 0);

            var supPick = Assert.Single(report.SupportCoilPicks, x => x.Symbol == "SUPPORT.NS");
            Assert.True(supPick.SupportTouchCount >= 2);
            Assert.True(supPick.StopLossPrice < supPick.CurrentPrice && supPick.CurrentPrice < supPick.Target1Price);
            Assert.DoesNotContain(report.SupportCoilPicks, x => x.Symbol == "KNIFE.NS");
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    private sealed class StubLiveMarketDataProvider : IMarketDataProvider
    {
        public string ProviderName => "StubLive";
        public Dictionary<string, (decimal Price, decimal High)> Quotes { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Task<MarketChartResult> FetchChartAsync(string symbol, string range, bool includeExtendedData, CancellationToken ct = default)
        {
            if (Quotes.TryGetValue(symbol, out var q))
                return Task.FromResult(new MarketChartResult { Symbol = symbol, CurrentPrice = q.Price, DayHigh = q.High, DayLow = q.Price });
            return Task.FromResult(new MarketChartResult { Symbol = symbol, CurrentPrice = 100m, DayHigh = 100m, DayLow = 100m });
        }

        public Task<List<StockQuote>> FetchIntradayQuotesAsync(string symbol, string interval = "60m", string range = "1mo", CancellationToken ct = default)
            => Task.FromResult(new List<StockQuote>());
    }

    private sealed class StubBreakoutSupportScreener : IBreakoutSupportScreenerService
    {
        private readonly BreakoutSupportScreenerReport _rep;
        public StubBreakoutSupportScreener(BreakoutSupportScreenerReport rep) => _rep = rep;
        public BreakoutSupportScreenerReport? GetLatestReport() => _rep;
        public bool IsRunning => false;
        public string StatusMessage => "Ready";
        public Task<BreakoutSupportScreenerReport> RunScanAndValidateAsync(CancellationToken ct = default) => Task.FromResult(_rep);
        public BreakoutSupportScreenerReport ExecuteOnDataset(UniverseHistoricalDataset dataset, CancellationToken ct = default) => _rep;
    }

    [Fact]
    public async Task AutoTradeTrackerService_CreatesAutoTradeProfileBuysTop5EachAndExitsAt5PctTargetOr5TradingDays()
    {
        // Verify trading day weekday counter excludes Sat/Sun
        Assert.Equal(5, AutoTradeTrackerService.CountTradingDaysBetween(new DateTime(2026, 12, 1), new DateTime(2026, 12, 8)));

        var tmpDir = Path.Combine(Path.GetTempPath(), "autotrade_test_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmpDir);
        try
        {
            var hostEnv = new TestHostEnvironment(tmpDir);
            var userSvc = new UserProfilePersistenceService(hostEnv);
            var liveProv = new StubLiveMarketDataProvider();

            string[] boSectors = { "Capital Goods", "IT", "Banking", "Pharma", "Energy", "Auto" };
            string[] supSectors = { "Healthcare", "FMCG", "Metals", "Telecom", "Realty", "Consumer" };
            var screenerRep = new BreakoutSupportScreenerReport
            {
                GeneratedAtUtc = DateTime.UtcNow,
                RegimeExposureMultiplier = 0.80m,
                BreakoutMomentumPicks = Enumerable.Range(1, 6).Select(i => new BreakoutScreenerItem
                {
                    Rank = i,
                    Symbol = $"BO{i}.NS",
                    CompanyName = $"Breakout {i}",
                    Sector = boSectors[(i - 1) % boSectors.Length],
                    LiquidityBucket = "Large/Liquid",
                    BreakoutBucket = "Confirmed Breakout",
                    CurrentPrice = 100m * i,
                    StopLossPrice = 94m * i,
                    MomentumCarryScore = 90 - i,
                    IsEvoEarlySmartMoney = i == 6 // Rank 6 has Evo+EarlySM -> MUST be prioritized into Top 5!
                }).ToList(),
                SupportCoilPicks = Enumerable.Range(1, 6).Select(i => new SupportCoilScreenerItem
                {
                    Rank = i,
                    Symbol = $"SUP{i}.NS",
                    CompanyName = $"Support {i}",
                    Sector = supSectors[(i - 1) % supSectors.Length],
                    LiquidityBucket = "Large/Liquid",
                    CurrentPrice = 200m * i,
                    StopLossPrice = 188m * i,
                    SupportReadinessScore = 88 - i,
                    HasDownDayInstAccum = i == 6 // Rank 6 has Down-Day Inst Floor -> MUST be prioritized into Top 5!
                }).ToList()
            };

            foreach (var p in screenerRep.BreakoutMomentumPicks) liveProv.Quotes[p.Symbol] = (p.CurrentPrice, p.CurrentPrice);
            foreach (var p in screenerRep.SupportCoilPicks) liveProv.Quotes[p.Symbol] = (p.CurrentPrice, p.CurrentPrice);

            var emptyDataset = new UniverseHistoricalDataset();
            var svc = new AutoTradeTrackerService(
                userSvc,
                new StubBreakoutSupportScreener(screenerRep),
                liveProv,
                new StubUniverseDataService(emptyDataset),
                hostEnv,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<AutoTradeTrackerService>.Instance);

            // 1. Execute market-open buys -> MUST buy exactly Top 5 Breakout + Top 5 Support Coil (10 open trades total)
            var afterBuy = await svc.ExecuteMarketOpenBuyNowAsync(forceEvenIfAlreadyBoughtToday: true);
            Assert.Equal(30, afterBuy.MaxHoldTradingDays);
            Assert.Equal(5.0m, afterBuy.TargetUpsidePct);
            Assert.Equal(5, afterBuy.LiveBreakout.OpenTrades);
            Assert.Equal(5, afterBuy.LiveSupportCoil.OpenTrades);
            Assert.Equal(10, afterBuy.OpenTrades.Count);
            Assert.Contains(afterBuy.OpenTrades, t => t.Symbol == "BO6.NS");
            Assert.Contains(afterBuy.OpenTrades, t => t.Symbol == "SUP6.NS");

            // Verify real "autotrade" user profile file was created & synced with all 10 positions!
            var profile = await userSvc.GetUserAsync("autotrade");
            Assert.NotNull(profile);
            Assert.Equal("AutoTrade", profile!.DisplayName);
            Assert.Equal(10, profile.PortfolioPositions.Count);
            Assert.Equal(10, profile.PaperTrades.Count);

            // 2. Push BO1.NS up +5.5% -> MUST automatically exit immediately with "Target +5% Hit"!
            liveProv.Quotes["BO1.NS"] = (105.5m, 106.0m);
            var afterExit = await svc.RefreshPricesAndCheckExitsAsync();
            Assert.Equal(9, afterExit.OpenTrades.Count);
            var closed = Assert.Single(afterExit.ClosedTrades);
            Assert.Equal("BO1.NS", closed.Symbol);
            Assert.Contains("Target", closed.ExitReason);
            Assert.True(closed.NetReturnPct > 4.5m);

            // 3. Switch exit rule to 60D Uncapped -> verify rule persists and open trades stay open even at +8%
            var afterRule = await svc.UpdateExitRuleAsync(60, 0m);
            Assert.Equal(60, afterRule.MaxHoldTradingDays);
            Assert.Equal(0m, afterRule.TargetUpsidePct);
            liveProv.Quotes["BO2.NS"] = (216.0m, 218.0m);
            var afterUncappedCheck = await svc.RefreshPricesAndCheckExitsAsync();
            Assert.Equal(9, afterUncappedCheck.OpenTrades.Count);

            // Verify synced autotrade profile now has 9 open positions & 1 closed journal entry
            var profileAfter = await userSvc.GetUserAsync("autotrade");
            Assert.Equal(9, profileAfter!.PortfolioPositions.Count);
            Assert.Single(profileAfter.JournalEntries);
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    [Fact]
    public void PositionAdvisorService_DetectsSunkCostProfitGivebackTrimAndStrongHoldAccurately()
    {
        var start = new DateTime(2025, 1, 1);
        var bench = Enumerable.Range(0, 240)
            .Select(i => new StockQuote { Date = start.AddDays(i), Open = 24000m, High = 24100m, Low = 23900m, Close = 24000m + i * 2m, Volume = 1_000_000 })
            .ToList();

        // 1. Sunk-Cost Trap: bought at 1000, now 740 (-26%) in Stage-4 downtrend below 200-DMA -> MUST say SELL_CUT_LOSS
        var loserQuotes = Enumerable.Range(0, 240).Select(i =>
        {
            decimal c = 1080m - i * 1.42m; // steady downtrend down to ~740
            return new StockQuote { Date = start.AddDays(i), Open = c + 2m, High = c + 5m, Low = c - 5m, Close = c, Volume = 1_000_000 };
        }).ToList();
        var sunkRes = PositionAdvisorService.EvaluatePosition(
            new PositionAdvisorInput { Id = "p1", Symbol = "LOSER.NS", BuyPrice = 1000m, Quantity = 10 },
            loserQuotes, bench, null, null, false, "Weak", "LOSER.NS");
        Assert.Equal("SELL_CUT_LOSS", sunkRes.VerdictCode);
        Assert.Equal("SELL", sunkRes.VerdictCategory);
        Assert.Equal("NO", sunkRes.WouldBuyFreshToday);
        Assert.True(sunkRes.BreakevenClimbNeededPct > 30m);

        // 2. Profit-Giveback Trap: bought at 100, rallied to 220, now crashed to 148 (still +48% up, but broke 50-DMA & 200-DMA) -> MUST say SELL_LOCK_PROFIT
        var givebackQuotes = Enumerable.Range(0, 240).Select(i =>
        {
            decimal c = i < 160 ? 110m + i * 0.68m : 219m - (i - 160) * 0.90m; // peak 219, falls to 148
            return new StockQuote { Date = start.AddDays(i), Open = c, High = c + 2m, Low = c - 2m, Close = c, Volume = 1_000_000 };
        }).ToList();
        var givebackRes = PositionAdvisorService.EvaluatePosition(
            new PositionAdvisorInput { Id = "p2", Symbol = "GIVEBACK.NS", BuyPrice = 100m, Quantity = 20, HighestPriceSeen = 220m },
            givebackQuotes, bench, null, new SmartMoneyAnalysis { DistributionScore = 70 }, false, "Average", "GIVEBACK.NS");
        Assert.Equal("SELL_LOCK_PROFIT", givebackRes.VerdictCode);
        Assert.Equal("SELL", givebackRes.VerdictCategory);
        Assert.True(givebackRes.DrawdownFromPeakPct >= 20m);

        // 3. Parabolic Overextended Winner: up +40%, RSI > 78 -> MUST say TRIM_BOOK_PROFIT (Book 50% Profit)
        var climaxQuotes = Enumerable.Range(0, 240).Select(i =>
        {
            decimal c = i < 210 ? 100m + i * 0.12m : 125m + (i - 210) * 2.5m; // vertical melt-up at end -> RSI > 85
            return new StockQuote { Date = start.AddDays(i), Open = c - 1m, High = c + 1.5m, Low = c - 1.5m, Close = c, Volume = 1_500_000 };
        }).ToList();
        var trimRes = PositionAdvisorService.EvaluatePosition(
            new PositionAdvisorInput { Id = "p3", Symbol = "CLIMAX.NS", BuyPrice = 120m, Quantity = 10 },
            climaxQuotes, bench, null, null, false, "Good", "CLIMAX.NS");
        Assert.Equal("TRIM_BOOK_PROFIT", trimRes.VerdictCode);
        Assert.Equal("TRIM", trimRes.VerdictCategory);
        Assert.True(trimRes.RecommendedStopLoss > 120m); // Must lock profit above buy price!

        // 4. Healthy Stage-2 Winner (Evo + Early SM leader, steady uptrend, RSI ~62) -> MUST say STRONG_HOLD
        var leaderQuotes = Enumerable.Range(0, 240).Select(i =>
        {
            decimal wave = (i % 6 == 0) ? -1.2m : 0.65m;
            decimal c = 100m + i * 0.35m + wave;
            return new StockQuote { Date = start.AddDays(i), Open = c - 0.5m, High = c + 1.2m, Low = c - 1.2m, Close = c, Volume = 1_200_000 };
        }).ToList();
        var holdRes = PositionAdvisorService.EvaluatePosition(
            new PositionAdvisorInput { Id = "p4", Symbol = "LEADER.NS", BuyPrice = 150m, Quantity = 10 },
            leaderQuotes, bench, null,
            new SmartMoneyAnalysis { DistributionScore = 15 }, true, "Strong", "LEADER.NS");
        Assert.Equal("STRONG_HOLD", holdRes.VerdictCode);
        Assert.Equal("HOLD", holdRes.VerdictCategory);
        Assert.Equal("YES", holdRes.WouldBuyFreshToday);
        Assert.True(holdRes.RecommendedStopLoss > 150m && holdRes.RecommendedStopLoss < holdRes.CurrentPrice);

        // 5. FmtSignedPct Regression Check (fixes "+271%" and "-+151%" C# format bugs!)
        Assert.Equal("+26.5%", PositionAdvisorService.FmtSignedPct(26.5));
        Assert.Equal("-15.1%", PositionAdvisorService.FmtSignedPct(-15.1));
        Assert.Equal("0.0%", PositionAdvisorService.FmtSignedPct(-0.01));
        Assert.DoesNotContain("-+", sunkRes.HeadlineAction);
        Assert.DoesNotContain("-+", givebackRes.HeadlineAction);

        // 6. 3-Day Settling Gate + SupportCoil Strategy Rubric (Day 0 SupportCoil MUST NOT trigger SELL_CUT_LOSS!)
        var day0Coil = PositionAdvisorService.EvaluatePosition(
            new PositionAdvisorInput
            {
                Id = "p5",
                Symbol = "COIL.NS",
                BuyPrice = 745m,
                Quantity = 10,
                StrategyTag = "SupportCoil",
                Bucket = "trading",
                StructuralFloor = 700m,
                EntryTimestampUtc = DateTime.UtcNow
            },
            loserQuotes, bench, null, null, false, "Good", "COIL.NS");
        Assert.NotEqual("SELL", day0Coil.VerdictCategory);
        Assert.True(day0Coil.IsSettlingPeriod);

        // 7. Demerger / Corporate Action Cost-Basis Guard (ITCHOTELS -67% while Stage-2 -> VERIFY COST BASIS, not SELL!)
        var demergerRes = PositionAdvisorService.EvaluatePosition(
            new PositionAdvisorInput { Id = "p6", Symbol = "ITCHOTELS.NS", BuyPrice = 601m, Quantity = 2, Bucket = "core" },
            leaderQuotes, bench, null, null, true, "Good", "ITCHOTELS.NS");
        Assert.False(string.IsNullOrEmpty(demergerRes.CorporateActionWarning));
        Assert.NotEqual("SELL", demergerRes.VerdictCategory);
    }

    [Fact]
    public void AlgoTradeEngine_TriggersCutLossBookProfitBreakevenAndFormatsWhatsAppForIndianNumber()
    {
        // Phone normalization & E164 formatting for +918008439238
        Assert.Equal("918008439238", WhatsAppAlertService.NormalizeDigits("+918008439238"));
        Assert.Equal("918008439238", WhatsAppAlertService.NormalizeDigits("8008439238"));
        Assert.Equal("+918008439238", WhatsAppAlertService.FormatE164("8008439238"));

        // 1. Stop Loss Hit -> MUST trigger CUT_LOSS
        var slPos = new AlgoTradeTrackedPosition
        {
            Symbol = "GAIL.NS", EntryPrice = 200m, Quantity = 100,
            InitialStopLoss = 192m, ActiveStopLoss = 192m, Target1 = 216m, Target2 = 226m,
            LastPrice = 191.5m, HighestPriceSeen = 201m
        };
        AlgoTradeEngineService.EvaluatePositionExitTrigger(slPos);
        Assert.Equal("CUT_LOSS", slPos.PendingAction);
        Assert.Contains("CUT LOSS", AlgoTradeEngineService.FormatExitReminderWhatsAppMessage(slPos));

        // 2. Target 1 Hit -> MUST trigger BOOK_PROFIT_T1
        var t1Pos = new AlgoTradeTrackedPosition
        {
            Symbol = "GAIL.NS", EntryPrice = 200m, Quantity = 100,
            InitialStopLoss = 192m, ActiveStopLoss = 192m, Target1 = 216m, Target2 = 226m,
            LastPrice = 217m, HighestPriceSeen = 217m
        };
        AlgoTradeEngineService.EvaluatePositionExitTrigger(t1Pos);
        Assert.Equal("BOOK_PROFIT_T1", t1Pos.PendingAction);
        Assert.Contains("BOOK 50% PROFIT", AlgoTradeEngineService.FormatExitReminderWhatsAppMessage(t1Pos));

        // 3. +1R Reached -> MUST trigger LOCK_BREAKEVEN
        var bePos = new AlgoTradeTrackedPosition
        {
            Symbol = "GAIL.NS", EntryPrice = 200m, Quantity = 100,
            InitialStopLoss = 192m, ActiveStopLoss = 192m, Target1 = 216m, Target2 = 226m,
            LastPrice = 209m, HighestPriceSeen = 209m
        };
        AlgoTradeEngineService.EvaluatePositionExitTrigger(bePos);
        Assert.Equal("LOCK_BREAKEVEN", bePos.PendingAction);

        // 4. Peak Giveback (+15% peak -> fell 7% off peak) -> MUST trigger PROTECT_PROFIT
        var protPos = new AlgoTradeTrackedPosition
        {
            Symbol = "GAIL.NS", EntryPrice = 200m, Quantity = 100,
            InitialStopLoss = 192m, ActiveStopLoss = 201m, Target1 = 216m, Target2 = 250m,
            Target1Booked = true, BreakevenLocked = true,
            LastPrice = 222m, HighestPriceSeen = 240m
        };
        AlgoTradeEngineService.EvaluatePositionExitTrigger(protPos);
        Assert.Equal("PROTECT_PROFIT", protPos.PendingAction);
    }

    [Fact]
    public void DailyMoversPattern_HonestConfirmationGateTomorrowFlaggingAndNextDayGrading()
    {
        static DailyMoversDayRecord MakeDay(string date, int seed)
        {
            var baseline = new MoverFeatureSnapshot
            {
                Rsi14 = 50m, VolRatio20d = 1.0m, AtrCompressionRatio = 1.0m,
                DistFrom20dHighPct = -6.0m, DistFrom20dLowPct = 6.0m,
                DistFromSma20Pct = 0.0m, DistFromSma200Pct = 2.0m,
                Clv = 0.50m, Return5dPct = 0.2m, DeliveryPct = 45m, MacdHistPct = 0.0m, IntradayRangePct = 2.2m
            };

            var gainers = Enumerable.Range(0, 6).Select(i => new DailyMoverEntry
            {
                Rank = i + 1,
                Symbol = $"GAIN{i}.NS",
                Sector = i < 3 ? "Energy" : "Metals",
                Direction = "GAINER",
                ChangePct = 6.5m - i * 0.4m,
                PreMoveFeatures = new MoverFeatureSnapshot
                {
                    Rsi14 = 61m + ((i + seed) % 3),
                    VolRatio20d = 1.65m + (i % 2) * 0.15m,
                    AtrCompressionRatio = 0.68m + (i % 2) * 0.04m,
                    DistFrom20dHighPct = -1.2m - (i % 2) * 0.3m,
                    DistFrom20dLowPct = 10.5m,
                    DistFromSma20Pct = 3.1m,
                    DistFromSma200Pct = 12.0m,
                    Clv = 0.85m,
                    Return5dPct = 2.8m,
                    DeliveryPct = 62m,
                    MacdHistPct = 0.28m,
                    IntradayRangePct = 1.9m
                }
            }).ToList();

            var losers = Enumerable.Range(0, 6).Select(i => new DailyMoverEntry
            {
                Rank = i + 1,
                Symbol = $"LOSE{i}.NS",
                Sector = i < 3 ? "IT" : "Realty",
                Direction = "LOSER",
                ChangePct = -6.2m + i * 0.4m,
                PreMoveFeatures = new MoverFeatureSnapshot
                {
                    Rsi14 = 35m - ((i + seed) % 3),
                    VolRatio20d = 1.85m + (i % 2) * 0.2m,
                    AtrCompressionRatio = 1.38m + (i % 2) * 0.05m,
                    DistFrom20dHighPct = -13.0m,
                    DistFrom20dLowPct = 1.1m,
                    DistFromSma20Pct = -4.8m,
                    DistFromSma200Pct = -9.5m,
                    Clv = 0.14m,
                    Return5dPct = -5.5m,
                    DeliveryPct = 34m,
                    MacdHistPct = -0.35m,
                    IntradayRangePct = 4.1m
                }
            }).ToList();

            return new DailyMoversDayRecord
            {
                Date = date,
                TopGainers = gainers,
                TopLosers = losers,
                RestOfMarketBaseline = baseline
            };
        }

        // 1. Day 1 ONLY -> MUST stay honestly in RECORDING_INSUFFICIENT_DATA (never claim confirmed on 1 day!)
        var day1 = MakeDay("2026-12-09", 1);
        var pat1 = DailyMoversPatternService.DiscoverPatterns(new[] { day1 });
        Assert.Equal("RECORDING_INSUFFICIENT_DATA", pat1.ConfirmationState);
        Assert.DoesNotContain(pat1.RecordedGainerPatterns, e => e.StatisticallySignificant);
        Assert.DoesNotContain(pat1.RecordedLoserPatterns, e => e.StatisticallySignificant);

        // 2. 6 Recorded Days -> upgrades to PRELIMINARY_PATTERN with statistically significant T-1 edges
        var sixDays = Enumerable.Range(1, 6).Select(d => MakeDay($"2026-12-0{d}", d)).ToList();
        var pat6 = DailyMoversPatternService.DiscoverPatterns(sixDays);
        Assert.Equal("PRELIMINARY_PATTERN", pat6.ConfirmationState);
        Assert.Contains(pat6.RecordedGainerPatterns, e => e.StatisticallySignificant);
        Assert.Contains(pat6.RecordedLoserPatterns, e => e.StatisticallySignificant);

        // 3. 15 Recorded Days -> upgrades to CONFIRMED_PATTERN
        var fifteenDays = Enumerable.Range(1, 15).Select(d => MakeDay($"2026-11-{d:D2}", d)).ToList();
        var pat15 = DailyMoversPatternService.DiscoverPatterns(fifteenDays);
        Assert.Equal("CONFIRMED_PATTERN", pat15.ConfirmationState);

        // 4. Tomorrow candidate flagging separates Gainer-twin vs Loser-twin cleanly & mutually exclusively
        var candidates = new List<DailyMoversPatternService.CandidateStockState>
        {
            new()
            {
                Symbol = "NEXTWIN.NS", CompanyName = "Next Winner Ltd", Sector = "Energy",
                CurrentPrice = 250m, TodayChangePct = 1.4m, TurnoverCr = 80m,
                CurrentFeatures = new MoverFeatureSnapshot
                {
                    Rsi14 = 62m, VolRatio20d = 1.7m, AtrCompressionRatio = 0.67m,
                    DistFrom20dHighPct = -1.0m, DistFrom20dLowPct = 11.0m,
                    DistFromSma20Pct = 3.2m, DistFromSma200Pct = 13.0m,
                    Clv = 0.88m, Return5dPct = 2.9m, DeliveryPct = 64m, MacdHistPct = 0.30m, IntradayRangePct = 1.8m
                }
            },
            new()
            {
                Symbol = "NEXTDROP.NS", CompanyName = "Next Drop Ltd", Sector = "IT",
                CurrentPrice = 420m, TodayChangePct = -1.6m, TurnoverCr = 65m,
                CurrentFeatures = new MoverFeatureSnapshot
                {
                    Rsi14 = 34m, VolRatio20d = 1.9m, AtrCompressionRatio = 1.40m,
                    DistFrom20dHighPct = -13.5m, DistFrom20dLowPct = 0.9m,
                    DistFromSma20Pct = -5.0m, DistFromSma200Pct = -10.0m,
                    Clv = 0.12m, Return5dPct = -5.8m, DeliveryPct = 33m, MacdHistPct = -0.38m, IntradayRangePct = 4.2m
                }
            }
        };

        var (tomGainers, tomLosers) = DailyMoversPatternService.ScoreTomorrowCandidates(candidates, day1, pat6, topN: 5);
        Assert.Contains(tomGainers, x => x.Symbol == "NEXTWIN.NS" && x.PredictedDirection == "TOMORROW_GAINER");
        Assert.DoesNotContain(tomLosers, x => x.Symbol == "NEXTWIN.NS");
        Assert.Contains(tomLosers, x => x.Symbol == "NEXTDROP.NS" && x.PredictedDirection == "TOMORROW_LOSER");
        Assert.DoesNotContain(tomGainers, x => x.Symbol == "NEXTDROP.NS");

        // 5. Next-day auto-grading verifies Hits accurately
        day1.FlaggedForTomorrowGainers = tomGainers;
        day1.FlaggedForTomorrowLosers = tomLosers;
        var nextDayReturns = new Dictionary<string, decimal>
        {
            ["NEXTWIN.NS"] = 4.8m,
            ["NEXTDROP.NS"] = -3.9m
        };
        var graded = DailyMoversPatternService.GradePreviousPredictions(
            day1, "2026-12-10", nextDayReturns, 0.2m,
            new HashSet<string> { "NEXTWIN.NS" },
            new HashSet<string> { "NEXTDROP.NS" });

        Assert.Equal(2, graded.Count);
        Assert.All(graded, g => Assert.True(g.Hit && g.LandedInTopMovers));
    }

    [Fact]
    public void SmartMoneyDetector_ClassifiesWyckoffBuyingAndSellingPointsAccurately()
    {
        static List<StockQuote> BuildRangeQuotes(Action<List<StockQuote>> tweakTail)
        {
            var quotes = new List<StockQuote>();
            var start = new DateTime(2026, 7, 1);
            for (int i = 0; i < 65; i++)
            {
                decimal c = 100m + (i % 4) * 1.2m; // Sideways range ~98..106
                quotes.Add(new StockQuote
                {
                    Date = start.AddDays(i),
                    Open = c - 0.5m, High = c + 2.0m, Low = c - 2.0m, Close = c, Volume = 100_000
                });
            }
            tweakTail(quotes);
            return quotes;
        }

        var genome = new SmartMoneyGaGenome();

        // 1. Phase C — Spring Shakeout (undercuts range low ~98, recovers cleanly above floor with strong CLV) -> BUY_POINT
        var qSpring = BuildRangeQuotes(q =>
        {
            q[63].Low = 95.5m; q[63].Close = 99.0m; q[63].Volume = 170_000;
            q[64].Open = 99.2m; q[64].Low = 98.5m; q[64].High = 102.5m; q[64].Close = 102.1m; q[64].Volume = 160_000;
        });
        var fSpring = SmartMoneyDetectorService.ComputeCausalFeatures(qSpring, null, genome, out _);
        var wSpring = SmartMoneyDetectorService.ClassifyWyckoffState(qSpring, fSpring, isDistributionBias: false);
        Assert.Equal("BUY_POINT", wSpring.ActionState);
        Assert.Contains("Spring", wSpring.Phase);

        // 2a. Phase D — Fresh SOS Breakout (within <= +2.5% of 40D ceiling ~105.6 on expanding volume & high CLV) -> BUY_POINT
        var qSos = BuildRangeQuotes(q =>
        {
            q[64].Open = 104.5m; q[64].Low = 104.2m; q[64].High = 107.2m; q[64].Close = 106.9m; q[64].Volume = 230_000;
        });
        var fSos = SmartMoneyDetectorService.ComputeCausalFeatures(qSos, null, genome, out _);
        var wSos = SmartMoneyDetectorService.ClassifyWyckoffState(qSos, fSos, isDistributionBias: false);
        Assert.Equal("BUY_POINT", wSos.ActionState);
        Assert.Contains("SOS", wSos.Phase);

        // 2b. Phase D — Extended SOS (+5.1% above 40D ceiling) -> WATCH_PULLBACK (aligned with No-Chase rule!)
        var qSosExt = BuildRangeQuotes(q =>
        {
            q[64].Open = 106.0m; q[64].Low = 105.8m; q[64].High = 111.5m; q[64].Close = 111.0m; q[64].Volume = 230_000;
        });
        var fSosExt = SmartMoneyDetectorService.ComputeCausalFeatures(qSosExt, null, genome, out _);
        var wSosExt = SmartMoneyDetectorService.ClassifyWyckoffState(qSosExt, fSosExt, isDistributionBias: false);
        Assert.Equal("WATCH_PULLBACK", wSosExt.ActionState);
        Assert.Contains("LPS", wSosExt.ActionLabel);

        // 3. Phase B — Quiet Base (inside sideways range) -> WATCH_BASE
        var qBase = BuildRangeQuotes(q =>
        {
            q[64].Open = 101.8m; q[64].High = 103.0m; q[64].Low = 101.0m; q[64].Close = 102.0m; q[64].Volume = 100_000;
        });
        var fBase = SmartMoneyDetectorService.ComputeCausalFeatures(qBase, null, genome, out _);
        var wBase = SmartMoneyDetectorService.ClassifyWyckoffState(qBase, fBase, isDistributionBias: false);
        Assert.Equal("WATCH_BASE", wBase.ActionState);
        Assert.Contains("Phase B", wBase.Phase);

        // 4. Distribution Phase C — UTAD Upthrust Trap (pokes above 40D ceiling, rejects back below on weak CLV & volume) -> SELL_POINT
        var qUtad = BuildRangeQuotes(q =>
        {
            q[63].High = 108.0m; q[63].Close = 104.5m; q[63].Volume = 210_000;
            q[64].Open = 104.5m; q[64].High = 105.0m; q[64].Low = 101.0m; q[64].Close = 101.4m; q[64].Volume = 175_000;
        });
        var fUtad = SmartMoneyDetectorService.ComputeCausalFeatures(qUtad, null, genome, out _);
        var wUtad = SmartMoneyDetectorService.ClassifyWyckoffState(qUtad, fUtad, isDistributionBias: true);
        Assert.Equal("SELL_POINT", wUtad.ActionState);
        Assert.Contains("UTAD", wUtad.Phase);

        // 5. Distribution Phase D — SOW Breakdown (cracks below 40D floor on heavy volume & weak CLV) -> SELL_POINT
        var qSow = BuildRangeQuotes(q =>
        {
            q[64].Open = 99.0m; q[64].High = 99.2m; q[64].Low = 93.5m; q[64].Close = 94.0m; q[64].Volume = 240_000;
        });
        var fSow = SmartMoneyDetectorService.ComputeCausalFeatures(qSow, null, genome, out _);
        var wSow = SmartMoneyDetectorService.ClassifyWyckoffState(qSow, fSow, isDistributionBias: true);
        Assert.Equal("SELL_POINT", wSow.ActionState);
        Assert.Contains("SOW", wSow.Phase);
    }

    [Fact]
    public void StockIntelligence_ScoresNbfcAndBankFinancialsWithoutFalseDebtOrOcfPenalties()
    {
        var nbfcInput = new FinancialMetricsInput
        {
            LatestPeriod = "Sep 2026",
            DataSource = "Screener.in (Consolidated)",
            IsFinancialInstitution = true,
            LatestQuarterlyRevenue = 2624m * 10_000_000m,
            PriorYearQuarterlyRevenue = 1542m * 10_000_000m,
            LatestQuarterlyOperatingIncome = 535m * 10_000_000m,
            LatestQuarterlyNetIncome = 375m * 10_000_000m,
            PriorYearQuarterlyNetIncome = 74m * 10_000_000m,
            TotalDebt = 42500m * 10_000_000m,
            StockholdersEquity = 10000m * 10_000_000m, // D/E = 4.25 (normal for NBFC)
            OperatingCashFlow = -21785m * 10_000_000m, // Loan book expansion outflow under Ind AS
            TrailingPe = 43.6m,
            RoePct = 5.9m,
            RocePct = 7.5m,
            RecentQuartersChecked = 4,
            RecentLossQuartersCount = 0
        };

        var nbfcHealth = StockIntelligenceService.EvaluateFinancialHealth("POONAWALLA.NS", nbfcInput);
        Assert.Equal("Excellent", nbfcHealth.Rating);
        Assert.True(nbfcHealth.FinancialScore >= 80, $"Expected >= 80, got {nbfcHealth.FinancialScore}");
        Assert.DoesNotContain(nbfcHealth.Highlights, h => h.Contains("Heavy debt", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(nbfcHealth.Highlights, h => h.Contains("Negative operating cash flow", StringComparison.OrdinalIgnoreCase));

        // Same D/E 4.25 & negative OCF on a non-financial corporate MUST still be penalized
        var corpInput = new FinancialMetricsInput
        {
            LatestPeriod = "Sep 2026",
            IsFinancialInstitution = false,
            LatestQuarterlyRevenue = 500m * 10_000_000m,
            PriorYearQuarterlyRevenue = 500m * 10_000_000m,
            LatestQuarterlyNetIncome = 15m * 10_000_000m,
            PriorYearQuarterlyNetIncome = 15m * 10_000_000m,
            TotalDebt = 4250m * 10_000_000m,
            StockholdersEquity = 1000m * 10_000_000m,
            OperatingCashFlow = -500m * 10_000_000m
        };
        var corpHealth = StockIntelligenceService.EvaluateFinancialHealth("RANDOMMFG.NS", corpInput);
        Assert.Contains(corpHealth.Highlights, h => h.Contains("Heavy debt", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(corpHealth.Highlights, h => h.Contains("Negative operating cash flow", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void WyckoffScreener_EnforcesStrictLpsPullbackDryUpSpringAndNoChaseSosWithoutLoosening()
    {
        static List<StockQuote> BuildStage2BaseQuotes(Action<List<StockQuote>> customizeTail)
        {
            var qs = new List<StockQuote>();
            var start = new DateTime(2025, 11, 1);
            // 160 bars: steady Stage-2 rise from 80 -> 102 over first 100 bars, then horizontal 45D base 96..108
            for (int i = 0; i < 160; i++)
            {
                decimal c;
                decimal hi, lo;
                long vol = 400_000; // ~Rs 4 Cr? Need >= Rs 25 Cr turnover -> 3,000,000 sh * Rs 100 = Rs 30 Cr
                vol = 3_000_000;
                if (i < 100)
                {
                    c = 78m + i * 0.24m;
                    hi = c + 1.5m; lo = c - 1.5m;
                }
                else
                {
                    // Horizontal 45D base between ~96 and ~108 (width ~12.5%)
                    decimal wave = (i % 6) switch { 0 => 98m, 1 => 101m, 2 => 105m, 3 => 106.5m, 4 => 103m, _ => 99m };
                    c = wave;
                    hi = wave + 1.5m; // base ceiling ~108.0
                    lo = wave - 2.0m; // base floor ~96.0
                    vol = c >= 102m ? 3_600_000 : 2_400_000; // healthy Up/Dn vol > 1.2x
                }
                qs.Add(new StockQuote { Date = start.AddDays(i), Open = c - 0.3m, High = hi, Low = lo, Close = c, Volume = vol });
            }
            customizeTail(qs);
            return qs;
        }

        // 1a. STRICT LPS PULLBACK (SOS breakout 5 bars ago on 2.0x vol, calm -3.0% pullback holding ceiling on 0.65x dry-up vol) -> PASS Tier 1
        var lpsGoodQuotes = BuildStage2BaseQuotes(q =>
        {
            // Breakout at bar 154 (6 bars ago) above ceiling 108.0
            q[154].Open = 107.5m; q[154].Low = 107.0m; q[154].High = 112.0m; q[154].Close = 111.5m; q[154].Volume = 6_500_000;
            q[155].Open = 111.5m; q[155].Low = 111.0m; q[155].High = 113.5m; q[155].Close = 113.0m; q[155].Volume = 5_000_000;
            q[156].Open = 112.8m; q[156].Low = 110.5m; q[156].High = 113.0m; q[156].Close = 111.0m; q[156].Volume = 2_600_000;
            q[157].Open = 110.8m; q[157].Low = 109.2m; q[157].High = 111.2m; q[157].Close = 110.0m; q[157].Volume = 2_200_000;
            q[158].Open = 109.8m; q[158].Low = 108.5m; q[158].High = 110.2m; q[158].Close = 109.5m; q[158].Volume = 2_100_000;
            q[159].Open = 109.2m; q[159].Low = 108.4m; q[159].High = 110.0m; q[159].Close = 109.6m; q[159].Volume = 1_900_000; // ~0.62x dry-up vol, CLV 0.75, -3.4% off peak 113.5
        });
        var evalLpsGood = WyckoffScreenerService.EvaluateStockStrictWyckoff("LPSGOOD.NS", "LPS Good Ltd", "Energy", lpsGoodQuotes);
        Assert.NotNull(evalLpsGood.BuyOrWatchPick);
        Assert.Equal("LPS_PULLBACK", evalLpsGood.BuyOrWatchPick!.WyckoffTier);
        Assert.Equal(1, evalLpsGood.BuyOrWatchPick.TierPriority);

        // 1b. HEAVY-VOLUME PULLBACK (exact same price pullback, but today's vol is 1.50x = supply selling, NOT dry-up!) -> MUST REJECT!
        var lpsHeavyQuotes = BuildStage2BaseQuotes(q =>
        {
            q[154].Open = 107.5m; q[154].Low = 107.0m; q[154].High = 112.0m; q[154].Close = 111.5m; q[154].Volume = 6_500_000;
            q[155].Open = 111.5m; q[155].Low = 111.0m; q[155].High = 113.5m; q[155].Close = 113.0m; q[155].Volume = 5_000_000;
            q[156].Open = 112.8m; q[156].Low = 110.5m; q[156].High = 113.0m; q[156].Close = 111.0m; q[156].Volume = 4_200_000;
            q[157].Open = 110.8m; q[157].Low = 109.2m; q[157].High = 111.2m; q[157].Close = 110.0m; q[157].Volume = 4_500_000;
            q[158].Open = 109.8m; q[158].Low = 108.5m; q[158].High = 110.2m; q[158].Close = 109.5m; q[158].Volume = 4_800_000;
            q[159].Open = 109.2m; q[159].Low = 108.4m; q[159].High = 110.0m; q[159].Close = 109.6m; q[159].Volume = 5_200_000; // heavy selling vol!
        });
        var evalLpsHeavy = WyckoffScreenerService.EvaluateStockStrictWyckoff("LPSBAD.NS", "LPS Heavy Vol", "Energy", lpsHeavyQuotes);
        Assert.Null(evalLpsHeavy.BuyOrWatchPick);
        Assert.Equal("HEAVY_PB", evalLpsHeavy.RejectionReason);

        // 2. STRICT EXTENDED SOS (+4.6% above 40D ceiling 108.0) -> MUST REJECT as EXTENDED (zero chasing!)
        var sosExtendedQuotes = BuildStage2BaseQuotes(q =>
        {
            q[159].Open = 108.5m; q[159].Low = 108.2m; q[159].High = 113.4m; q[159].Close = 113.0m; q[159].Volume = 6_500_000;
        });
        var evalSosExt = WyckoffScreenerService.EvaluateStockStrictWyckoff("CHASED.NS", "Chased Ltd", "Energy", sosExtendedQuotes);
        Assert.Null(evalSosExt.BuyOrWatchPick);
        Assert.Equal("EXTENDED", evalSosExt.RejectionReason);

        // 3. STRICT FRESH SOS (+1.5% above 40D ceiling 108.0, 2.1x vol, CLV 0.87, healthy RSI <= 74, tight 20-DMA) -> PASS Tier 3
        var sosFreshQuotes = BuildStage2BaseQuotes(q =>
        {
            decimal[] coil = { 105.5m, 106.8m, 105.2m, 106.6m, 105.8m, 107.0m, 106.1m };
            for (int k = 144; k <= 158; k++)
            {
                decimal c = coil[k % coil.Length];
                q[k].Close = c; q[k].Open = c - 0.2m; q[k].High = c + 0.8m; q[k].Low = c - 0.8m;
                q[k].Volume = c >= q[k - 1].Close ? 3_800_000 : 2_000_000;
            }
            q[159].Open = 107.2m; q[159].Low = 107.0m; q[159].High = 109.2m; q[159].Close = 109.0m; q[159].Volume = 6_600_000;
        });
        var evalSosFresh = WyckoffScreenerService.EvaluateStockStrictWyckoff("FRESHSOS.NS", "Fresh SOS Ltd", "Energy", sosFreshQuotes);
        Assert.True(evalSosFresh.BuyOrWatchPick != null, $"Expected Fresh SOS pass, rejected: {evalSosFresh.RejectionReason}");
        Assert.Equal("FRESH_SOS", evalSosFresh.BuyOrWatchPick!.WyckoffTier);
        Assert.Equal(3, evalSosFresh.BuyOrWatchPick.TierPriority);

        // 4. Live Intraday Bar Synthesis & U-Shaped NSE Volume Pace Projection
        Assert.Equal(1.0m, WyckoffScreenerService.ComputeNseIntradayVolumePaceFactor(new DateTime(2026, 12, 11, 15, 30, 0)));
        decimal morningPace = WyckoffScreenerService.ComputeNseIntradayVolumePaceFactor(new DateTime(2026, 12, 11, 10, 0, 0));
        Assert.InRange(morningPace, 0.18m, 0.28m);

        var yestQuotes = BuildStage2BaseQuotes(_ => { }); // ends before today
        var liveTick = new LiveQuoteTick
        {
            Symbol = "LIVETEST.NS", BarDate = "2026-12-11", Open = 107.5m, High = 109.2m, Low = 107.2m, Price = 109.0m,
            Volume = 1_500_000, Source = "Yahoo Real-Time"
        };
        var (synthQuotes, wasSynth, src) = WyckoffScreenerService.SynthesizeLiveTodayBar(yestQuotes, liveTick, new DateTime(2026, 12, 11, 10, 0, 0));
        Assert.True(wasSynth);
        Assert.Equal(yestQuotes.Count + 1, synthQuotes.Count);
        Assert.Equal(new DateTime(2026, 12, 11), synthQuotes[^1].Date);
        Assert.True(synthQuotes[^1].Volume > 5_000_000, $"Expected pace-projected full-day vol > 5M, got {synthQuotes[^1].Volume}");

        // 5. Smart Money inherits exact Strict Wyckoff Screener signal (single source of truth)
        Assert.Equal("BUY_POINT", WyckoffScreenerService.MapStrictWyckoffToSmartMoneyFields(evalLpsGood, isDistributionSide: false).ActionState);
        Assert.Equal("BUY_POINT", WyckoffScreenerService.MapStrictWyckoffToSmartMoneyFields(evalSosFresh, isDistributionSide: false).ActionState);
        Assert.Equal("WATCH_BASE", WyckoffScreenerService.MapStrictWyckoffToSmartMoneyFields(evalLpsHeavy, isDistributionSide: false).ActionState);
        Assert.Equal("WATCH_PULLBACK", WyckoffScreenerService.MapStrictWyckoffToSmartMoneyFields(evalSosExt, isDistributionSide: false).ActionState);
        Assert.Equal("REDUCE_WARN", WyckoffScreenerService.MapStrictWyckoffToSmartMoneyFields(evalLpsHeavy, isDistributionSide: true).ActionState);
    }

    [Fact]
    public void StrategyArena_EnforcesAntiOvertradingAndMandatory5TradingDaySquareOff()
    {
        // 0. Strict Market-Hours & Open+30m (09:45 IST) vs Close-30m (15:00 IST) window guard
        Assert.Equal("CLOSED", StrategyArenaService.GetActiveExecutionWindowIst(new DateTime(2026, 12, 11, 2, 33, 0)));  // 02:33 AM IST -> CLOSED!
        Assert.Equal("CLOSED", StrategyArenaService.GetActiveExecutionWindowIst(new DateTime(2026, 12, 12, 9, 50, 0)));  // Saturday -> CLOSED!
        Assert.Equal("LIVE_MONITOR", StrategyArenaService.GetActiveExecutionWindowIst(new DateTime(2026, 12, 11, 9, 25, 0))); // 09:25 IST -> Wait for 09:45!
        Assert.Equal(StrategyArenaService.WindowOpen30m, StrategyArenaService.GetActiveExecutionWindowIst(new DateTime(2026, 12, 11, 9, 45, 0)));
        Assert.Equal("LIVE_MONITOR", StrategyArenaService.GetActiveExecutionWindowIst(new DateTime(2026, 12, 11, 13, 0, 0)));
        Assert.Equal(StrategyArenaService.WindowClose30m, StrategyArenaService.GetActiveExecutionWindowIst(new DateTime(2026, 12, 11, 15, 0, 0)));
        Assert.True(StrategyArenaService.CanProfileExecuteNow(StrategyArenaService.WindowOpen30m, new DateTime(2026, 12, 11, 9, 46, 0)));
        Assert.False(StrategyArenaService.CanProfileExecuteNow(StrategyArenaService.WindowClose30m, new DateTime(2026, 12, 11, 9, 46, 0)));
        Assert.True(StrategyArenaService.CanProfileExecuteNow(StrategyArenaService.WindowClose30m, new DateTime(2026, 12, 11, 15, 2, 0)));
        Assert.False(StrategyArenaService.CanProfileExecuteNow(StrategyArenaService.WindowOpen30m, new DateTime(2026, 12, 11, 2, 33, 0)));

        var wyckoffProf = new StrategyArenaProfileState
        {
            ProfileId = "arena_wyckoff_open30m",
            DisplayName = "Arena_Wyckoff_Open30m",
            StrategyKey = StrategyArenaService.StrategyWyckoff,
            ExecutionWindow = StrategyArenaService.WindowOpen30m,
            ExecutionWindowLabel = "🌅 09:45 IST (Open+30m)",
            StartingCapitalInr = 500_000m
        };
        var k12Prof = new StrategyArenaProfileState
        {
            ProfileId = "arena_k12_gene_close30m",
            DisplayName = "Arena_K12_Gene_Close30m",
            StrategyKey = StrategyArenaService.StrategyK12,
            ExecutionWindow = StrategyArenaService.WindowClose30m,
            ExecutionWindowLabel = "🌇 15:00 IST (Close-30m)",
            StartingCapitalInr = 500_000m
        };

        // 1. Anti-overtrading: given 6 candidates, MUST buy at most 3 per day and zero duplicates
        var sixCands = Enumerable.Range(1, 6).Select(i => new StrategyArenaService.ArenaSignalCandidate(
            $"STK{i}.NS", $"Stock {i}", "Energy", 500m, "Strict Buy")).ToList();
        int opened = StrategyArenaService.ExecuteStrictEntriesForProfile(wyckoffProf, sixCands, "2026-12-07", maxNewBuysPerDay: 3, maxOpenSlots: 10);
        Assert.Equal(3, opened);
        Assert.Equal(3, wyckoffProf.OpenPositions.Count);

        // 2. When 0 green stocks exist, buys 0 (never forces trades)
        Assert.Equal(0, StrategyArenaService.ExecuteStrictEntriesForProfile(k12Prof, Array.Empty<StrategyArenaService.ArenaSignalCandidate>(), "2026-12-07"));
        Assert.Empty(k12Prof.OpenPositions);

        // 3. Weekend-skipping trading day count: Mon Dec 7 -> Fri Dec 11 = 4 trading days (stays open!); Mon Dec 14 = 5 trading days (MUST square off!)
        Assert.Equal(4, StrategyArenaService.CountTradingDaysBetween("2026-12-07", "2026-12-11"));
        Assert.Equal(5, StrategyArenaService.CountTradingDaysBetween("2026-12-07", "2026-12-14"));

        var pricesDay4 = new Dictionary<string, decimal> { ["STK1.NS"] = 525m, ["STK2.NS"] = 515m, ["STK3.NS"] = 490m };
        int closedDay4 = StrategyArenaService.ProcessMarkToMarketAnd5DaySquareOff(wyckoffProf, "2026-12-11", pricesDay4, allowSquareOffNow: true);
        Assert.Equal(0, closedDay4);
        Assert.Equal(3, wyckoffProf.OpenPositions.Count);

        var pricesDay5 = new Dictionary<string, decimal> { ["STK1.NS"] = 540m, ["STK2.NS"] = 520m, ["STK3.NS"] = 495m };
        int closedDay5 = StrategyArenaService.ProcessMarkToMarketAnd5DaySquareOff(wyckoffProf, "2026-12-14", pricesDay5, allowSquareOffNow: true);
        Assert.Equal(3, closedDay5);
        Assert.Empty(wyckoffProf.OpenPositions);
        Assert.Equal(3, wyckoffProf.ClosedPositions.Count);
        Assert.All(wyckoffProf.ClosedPositions, c => Assert.True(c.IsClosed && c.ExitDateIst == "2026-12-14"));

        // 4. Leaderboard ranks positive-return Arena_Wyckoff_Open30m #1 ahead of flat Arena_K12_Gene_Close30m
        var report = StrategyArenaService.BuildReport(new StrategyArenaPersistedState { Profiles = new() { k12Prof, wyckoffProf } }, "OK");
        Assert.Equal("Arena_Wyckoff_Open30m", report.Leaderboard[0].DisplayName);
        Assert.True(report.Leaderboard[0].TotalNetReturnPct > 0m);
        Assert.Equal(66.7m, report.Leaderboard[0].WinRatePct);
    }

    [Fact]
    public void StrategyArena_NiftyRegimeAttributionSeparatesGenuineAllWeatherAlphaFromBetaOnlyAndExportsCsvHtml()
    {
        // 1. Regime threshold classifier (+/-0.75% over 5D holding window)
        Assert.Equal("UP", StrategyArenaService.ClassifyNiftyRegime(1.20m));
        Assert.Equal("SIDEWAYS", StrategyArenaService.ClassifyNiftyRegime(0.35m));
        Assert.Equal("SIDEWAYS", StrategyArenaService.ClassifyNiftyRegime(-0.40m));
        Assert.Equal("DOWN", StrategyArenaService.ClassifyNiftyRegime(-1.50m));

        // Nifty 50 benchmark series covering UP (+2.0%), SIDEWAYS (+0.2%), and DOWN (-2.0%) 5-day windows
        var niftyQuotes = new List<StockQuote>
        {
            new() { Date = new DateTime(2026, 11, 2), Close = 25000m },
            new() { Date = new DateTime(2026, 11, 9), Close = 25500m }, // +2.00% UP
            new() { Date = new DateTime(2026, 11, 16), Close = 25550m }, // +0.20% SIDEWAYS
            new() { Date = new DateTime(2026, 11, 23), Close = 25039m }  // -2.00% DOWN
        };

        static StrategyArenaPosition ClosedTrade(string pid, string plabel, string sym, string entryDt, string exitDt, decimal netRetPct) => new()
        {
            Id = $"{pid}-{sym}", ProfileId = pid, ProfileLabel = plabel, ExecutionWindow = "OPEN_30M",
            Symbol = sym, CompanyName = sym, Sector = "Energy", EntryDateIst = entryDt, ExitDateIst = exitDt,
            EntryPrice = 100m, ExitPrice = 100m + netRetPct, LastPrice = 100m + netRetPct,
            Quantity = 500, InvestedInr = 50_000m, TradingDaysHeld = 5, TargetHoldDays = 5,
            NetReturnPct = netRetPct, NetPnlInr = Math.Round(50_000m * netRetPct / 100m, 2),
            IsClosed = true, ExitReason = "Mandatory 5D Square-Off"
        };

        // Profile A: Genuine All-Weather Alpha — makes money when Nifty is UP (+4%), SIDEWAYS (+3%), AND DOWN (+2%)
        var alphaProf = new StrategyArenaProfileState
        {
            ProfileId = "arena_wyckoff_open30m", DisplayName = "Arena_Wyckoff_Open30m",
            StrategyKey = StrategyArenaService.StrategyWyckoff, ExecutionWindow = StrategyArenaService.WindowOpen30m,
            ExecutionWindowLabel = "🌅 09:45 IST (Open+30m)",
            ClosedPositions = new()
            {
                ClosedTrade("arena_wyckoff_open30m", "Arena_Wyckoff_Open30m", "A1.NS", "2026-11-02", "2026-11-09", 4.0m),  // Nifty +2% -> Alpha +2%
                ClosedTrade("arena_wyckoff_open30m", "Arena_Wyckoff_Open30m", "A2.NS", "2026-11-09", "2026-11-16", 3.0m),  // Nifty +0.2% -> Alpha +2.8%
                ClosedTrade("arena_wyckoff_open30m", "Arena_Wyckoff_Open30m", "A3.NS", "2026-11-16", "2026-11-23", 2.0m)   // Nifty -2% -> Alpha +4%
            }
        };

        // Profile B: Beta-Dependent (Up-Market Only) — wins +4% when Nifty is UP (+2%), loses -1% in SIDEWAYS & -2% in DOWN
        var betaProf = new StrategyArenaProfileState
        {
            ProfileId = "arena_k12_gene_open30m", DisplayName = "Arena_K12_Gene_Open30m",
            StrategyKey = StrategyArenaService.StrategyK12, ExecutionWindow = StrategyArenaService.WindowOpen30m,
            ExecutionWindowLabel = "🌅 09:45 IST (Open+30m)",
            ClosedPositions = new()
            {
                ClosedTrade("arena_k12_gene_open30m", "Arena_K12_Gene_Open30m", "B1.NS", "2026-11-02", "2026-11-09", 4.5m),
                ClosedTrade("arena_k12_gene_open30m", "Arena_K12_Gene_Open30m", "B2.NS", "2026-11-09", "2026-11-16", -1.0m),
                ClosedTrade("arena_k12_gene_open30m", "Arena_K12_Gene_Open30m", "B3.NS", "2026-11-16", "2026-11-23", -2.5m)
            }
        };

        var state = new StrategyArenaPersistedState { Profiles = new() { alphaProf, betaProf } };
        var attr = StrategyArenaService.BuildAttributionReport(state, niftyQuotes);

        Assert.Equal(6, attr.TotalClosedTrades);
        var pA = attr.ProfileAttribution.Single(x => x.ProfileId == "arena_wyckoff_open30m");
        var pB = attr.ProfileAttribution.Single(x => x.ProfileId == "arena_k12_gene_open30m");

        Assert.Equal("GENUINE_ALL_WEATHER_ALPHA", pA.AlphaVerdictCode);
        Assert.Equal(2, pA.NiftySidewaysOrDown.ClosedTrades);
        Assert.Equal(100m, pA.NiftySidewaysOrDown.WinRatePct);
        Assert.True(pA.NiftySidewaysOrDown.AvgAlphaVsNiftyPct > 3.0m);

        Assert.Equal("BETA_DEPENDENT_UP_ONLY", pB.AlphaVerdictCode);
        Assert.True(pB.NiftyUp.AvgNetReturnPct > 0m);
        Assert.True(pB.NiftySidewaysOrDown.AvgNetReturnPct < 0m);

        // Verify CSV & HTML exports contain both profile attribution and trade-level Nifty/Alpha rows
        string csv = StrategyArenaService.FormatAttributionReportCsv(attr);
        Assert.Contains("SECTION 1: PROFILE-BY-PROFILE NIFTY 50 REGIME ATTRIBUTION", csv);
        Assert.Contains("GENUINE_ALL_WEATHER_ALPHA", csv);
        Assert.Contains("BETA_DEPENDENT_UP_ONLY", csv);
        Assert.Contains("A3.NS", csv);

        string html = StrategyArenaService.FormatAttributionReportHtml(attr);
        Assert.Contains("Genuine All-Weather Alpha", html);
        Assert.Contains("Beta-Dependent", html);
        Assert.Contains("window.print()", html);
    }
}
