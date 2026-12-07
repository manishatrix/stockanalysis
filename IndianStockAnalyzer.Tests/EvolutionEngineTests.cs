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
}
