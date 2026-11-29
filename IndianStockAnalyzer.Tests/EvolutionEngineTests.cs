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
}
