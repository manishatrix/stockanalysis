using IndianStockAnalyzer.Models;
using IndianStockAnalyzer.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IndianStockAnalyzer.Tests;

public class TradingEngineTests
{
    private static List<StockQuote> BuildTrendingQuotes(int count = 240, decimal startPrice = 400m, decimal dailyDrift = 0.002m)
    {
        var list = new List<StockQuote>();
        decimal price = startPrice;
        var dt = new DateTime(2025, 1, 1);

        for (int i = 0; i < count; i++)
        {
            while (dt.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            {
                dt = dt.AddDays(1);
            }

            decimal wave = (decimal)Math.Sin(i * 0.25) * 0.006m;
            decimal close = Math.Round(price * (1m + dailyDrift + wave), 2);
            decimal open = Math.Round(price, 2);
            decimal high = Math.Round(Math.Max(open, close) * 1.01m, 2);
            decimal low = Math.Round(Math.Min(open, close) * 0.99m, 2);
            long vol = i == count - 1 ? 2_500_000 : 1_000_000;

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
    public void TradeQualityScore_HasExact100PointWeightsAndValidRating()
    {
        var ta = new TechnicalAnalysisService();
        var quotes = BuildTrendingQuotes(240, 400m, 0.0025m);
        decimal lastClose = quotes[^1].Close;
        decimal high52 = quotes.Max(q => q.High);
        decimal low52 = quotes.Min(q => q.Low);

        var ind = ta.CalculateIndicators(quotes, lastClose, quotes[^1].Volume, high52, low52);
        var swing = ta.GenerateSwingSignal(quotes, ind, lastClose, high52, low52, "strong_bullish");
        var qs = swing.QualityScore;

        int componentSum = qs.TrendStrength + qs.MomentumStrength + qs.VolumeConfirmation +
                           qs.PriceActionAndSupport + qs.RiskRewardQuality + qs.MarketRegimeAlignment;

        Assert.Equal(qs.TotalScore, componentSum);
        Assert.InRange(qs.TotalScore, 0, 100);
        Assert.InRange(qs.TrendStrength, 0, 25);
        Assert.InRange(qs.MomentumStrength, 0, 20);
        Assert.InRange(qs.VolumeConfirmation, 0, 15);
        Assert.InRange(qs.PriceActionAndSupport, 0, 15);
        Assert.InRange(qs.RiskRewardQuality, 0, 15);
        Assert.InRange(qs.MarketRegimeAlignment, 0, 10);
        Assert.Equal(6, qs.Breakdown.Count);
        Assert.False(string.IsNullOrWhiteSpace(qs.RatingLabel));
    }

    [Fact]
    public void EntryZone_PopulatesAllFivePriceLevels_AndDetectsExtendedPrice()
    {
        var ta = new TechnicalAnalysisService();
        var quotes = BuildTrendingQuotes(220, 1000m, 0.002m);
        decimal high52 = quotes.Max(q => q.High);
        decimal low52 = quotes.Min(q => q.Low);
        decimal lastClose = quotes[^1].Close;

        var ind = ta.CalculateIndicators(quotes, lastClose, quotes[^1].Volume, high52, low52);
        var signal = ta.GenerateSwingSignal(quotes, ind, lastClose * 1.15m, high52 * 1.15m, low52, "strong_bullish");

        Assert.True(signal.EntryZone.IdealEntry > 0);
        Assert.True(signal.EntryZone.AcceptableRangeMin <= signal.EntryZone.IdealEntry);
        Assert.True(signal.EntryZone.AcceptableRangeMax >= signal.EntryZone.IdealEntry);
        Assert.True(signal.EntryZone.BreakoutEntry > 0);
        Assert.True(signal.EntryZone.PullbackEntry > 0);
        Assert.True(signal.EntryZone.NoChasePrice >= signal.EntryZone.AcceptableRangeMax);
        Assert.True(signal.EntryZone.IsExtendedAboveNoChase);
        Assert.Contains("HOLD", signal.Action);
    }

    [Fact]
    public void SwingStopLoss_IsNotArtificiallyTightened_WhenStructuralRiskExceedsLimit()
    {
        var ta = new TechnicalAnalysisService();
        var quotes = BuildTrendingQuotes(120, 500m, 0.001m);
        // Simulate wide recent swing low (12% below current price)
        quotes[^5].Low = quotes[^1].Close * 0.88m;
        decimal currentPrice = quotes[^1].Close;
        decimal high52 = quotes.Max(q => q.High);
        decimal low52 = quotes.Min(q => q.Low);

        var ind = ta.CalculateIndicators(quotes, currentPrice, quotes[^1].Volume, high52, low52);
        var signal = ta.GenerateSwingSignal(quotes, ind, currentPrice, high52, low52, "strong_bullish");

        Assert.True(signal.StopLossPercent > 5.5m);
        Assert.Equal(signal.StructuralStopLoss, signal.StopLoss);
        Assert.True(signal.ExceedsMaxRiskLimit);
        Assert.False(string.IsNullOrWhiteSpace(signal.RiskWarning));
    }

    [Fact]
    public void PositionSizing_MatchesFormula_AndEnforcesSectorAndPositionLimits()
    {
        var svc = new PositionSizingService();

        // Exact example from newfeatures.txt: Capital 5,00,000, Risk 1%, Entry 500, SL 480 => Q = 250
        var exact = svc.Calculate(new PositionSizingRequest
        {
            Capital = 500000m,
            RiskPerTradePercent = 1.0m,
            MaxPortfolioExposurePercent = 80m,
            MaxSectorExposurePercent = 25m,
            MaxConcurrentPositions = 10,
            EntryPrice = 500m,
            StopLossPrice = 480m
        });

        Assert.True(exact.CanOpenPosition);
        Assert.Equal(5000m, exact.MaxPermittedLoss);
        Assert.Equal(20m, exact.RiskPerShare);
        Assert.Equal(250, exact.RiskBasedQuantity);
        Assert.Equal(250, exact.RecommendedQuantity);
        Assert.Equal(125000m, exact.PositionValue);
        Assert.False(exact.IsCappedByConstraint);

        // Sector exposure cap: 25% of 5,00,000 = 1,25,000; if 75,000 already in sector, max budget = 50,000 => max 100 shares
        var sectorCapped = svc.Calculate(new PositionSizingRequest
        {
            Capital = 500000m,
            RiskPerTradePercent = 1.0m,
            MaxPortfolioExposurePercent = 80m,
            MaxSectorExposurePercent = 25m,
            MaxConcurrentPositions = 10,
            EntryPrice = 500m,
            StopLossPrice = 480m,
            CurrentSectorExposureValue = 75000m
        });

        Assert.True(sectorCapped.IsCappedByConstraint);
        Assert.Equal(100, sectorCapped.RecommendedQuantity);
        Assert.Contains("Sector", sectorCapped.ConstraintApplied);

        // Max concurrent positions block
        var maxPosBlocked = svc.Calculate(new PositionSizingRequest
        {
            Capital = 500000m,
            EntryPrice = 500m,
            StopLossPrice = 480m,
            MaxConcurrentPositions = 5,
            CurrentOpenPositions = 5
        });

        Assert.False(maxPosBlocked.CanOpenPosition);
        Assert.Equal(0, maxPosBlocked.RecommendedQuantity);
    }

    [Fact]
    public void BacktestService_AppliesConservativeStopFirstRule_WhenBarHitsBothStopAndTarget()
    {
        var ta = new TechnicalAnalysisService();
        var sizing = new PositionSizingService();
        var backtest = new BacktestService(
            YahooFinanceMarketDataProvider.WithHttpClient(new HttpClient(), NullLogger<YahooFinanceMarketDataProvider>.Instance),
            ta,
            sizing,
            NullLogger<BacktestService>.Instance);

        var quotes = BuildTrendingQuotes(140, 500m, 0.003m);
        // Spike volume near bar 125 to trigger entry on bar 126, then make bar 127 touch BOTH extreme low (stop) and extreme high (target)
        quotes[125].Volume = 3_500_000;
        quotes[127].Low = 10m;
        quotes[127].High = 5000m;

        var res = backtest.SimulateStrategy(quotes, null, new BacktestRequest
        {
            Symbol = "TEST.NS",
            Strategy = "swing",
            InitialCapital = 500000m,
            RiskPerTradePercent = 1.0m,
            BrokerageAndTaxesPercent = 0.15m,
            SlippagePercent = 0.10m,
            MinQualityScore = 50,
            UseDynamicRegime = false
        });

        Assert.NotEmpty(res.EquityCurve);
        Assert.Equal(5, res.RiskRewardDistribution.Count);
        if (res.Trades.Any(t => t.EntryDate == quotes[126].Date.ToString("yyyy-MM-dd")))
        {
            var ambiguousTrade = res.Trades.First(t => t.EntryDate == quotes[126].Date.ToString("yyyy-MM-dd"));
            Assert.Contains("Stop Loss", ambiguousTrade.ExitReason);
        }
    }

    [Fact]
    public void QuoteFreshness_NeverClassifiesCachedQuoteAsLive()
    {
        var (freshness, isLive) = YahooFinanceMarketDataProvider.ClassifyFreshness("REGULAR", DateTime.UtcNow, isCached: true);
        Assert.False(isLive);
        Assert.NotEqual("Live", freshness);
    }

    [Fact]
    public void MultiTimeframeConfirmation_CoversThreeTimeframesForSwingAndPositional()
    {
        var ta = new TechnicalAnalysisService();
        var quotes = BuildTrendingQuotes(260, 500m, 0.002m);
        decimal lastClose = quotes[^1].Close;
        decimal high52 = quotes.Max(q => q.High);
        decimal low52 = quotes.Min(q => q.Low);
        var ind = ta.CalculateIndicators(quotes, lastClose, quotes[^1].Volume, high52, low52);

        var swing = ta.GenerateSwingSignal(quotes, ind, lastClose, high52, low52, "strong_bullish");
        var positional = ta.GeneratePositionalSignal(quotes, ind, lastClose, high52, low52, "weak_bullish");

        Assert.NotNull(swing.MultiTimeframe);
        Assert.Equal(3, swing.MultiTimeframe!.TotalCount);
        Assert.Contains(swing.MultiTimeframe.Timeframes, t => t.Timeframe.Contains("4-Hour"));
        Assert.Contains(swing.MultiTimeframe.Timeframes, t => t.Timeframe == "Daily");
        Assert.Contains(swing.MultiTimeframe.Timeframes, t => t.Timeframe == "Weekly");

        Assert.NotNull(positional.MultiTimeframe);
        Assert.Equal(3, positional.MultiTimeframe!.TotalCount);
        Assert.Contains(positional.MultiTimeframe.Timeframes, t => t.Timeframe == "Daily");
        Assert.Contains(positional.MultiTimeframe.Timeframes, t => t.Timeframe == "Weekly");
        Assert.Contains(positional.MultiTimeframe.Timeframes, t => t.Timeframe == "Monthly");
    }

    [Fact]
    public void UniverseAlgoOptimizer_IterativelyOptimizes500Stocks_AndProducesApprovalsAndProbabilities()
    {
        var optimizer = new UniverseAlgoOptimizerService();
        var universe = new Dictionary<string, List<StockQuote>>(StringComparer.OrdinalIgnoreCase);

        // Build 500 synthetic stocks (mix of strong uptrenders, choppy mean-reverters, and downtrenders)
        for (int s = 0; s < 500; s++)
        {
            decimal drift = s < 320 ? 0.0022m : (s < 430 ? 0.0005m : -0.0020m);
            var quotes = BuildTrendingQuotes(180, 100m + (s % 50) * 10m, drift);
            // Add periodic volume surges so entry rules trigger
            for (int b = 40; b < quotes.Count; b += 12)
            {
                quotes[b].Volume = 2_400_000;
            }
            universe[$"STOCK{s}.NS"] = quotes;
        }

        var result = optimizer.OptimizeUniverse(universe, 500, iterations: 6);

        Assert.Equal(500, result.StocksEvaluated);
        Assert.Equal(6, result.Iterations.Count);
        Assert.Equal(500, result.StockApprovals.Count);
        // Fitness must be non-decreasing across iterations (elitism preserved)
        for (int i = 1; i < result.Iterations.Count; i++)
        {
            Assert.True(result.Iterations[i].BestFitness >= result.Iterations[i - 1].BestFitness);
        }

        // Uptrending stocks should achieve approval with higher confirmation probability than downtrending stocks
        Assert.True(result.ApprovedStocksCount > 0);
        Assert.True(result.PositiveReturnStocksPercent > 40m);

        var strongStock = result.StockApprovals["STOCK10.NS"];
        var weakStock = result.StockApprovals["STOCK490.NS"];
        Assert.InRange(strongStock.ConfirmationProbability, 15, 92);
        Assert.InRange(weakStock.ConfirmationProbability, 15, 92);
        Assert.True(strongStock.BacktestedAlgoApproved);
        Assert.Equal("APPROVED", strongStock.ApprovalStatus);
        Assert.False(weakStock.BacktestedAlgoApproved);
        Assert.True(strongStock.ConfirmationProbability > weakStock.ConfirmationProbability);
    }

    [Fact]
    public void UnifiedBuyRanking_RanksApprovedNonExtendedLeaderAboveExtendedOrRejected()
    {
        var sizing = new PositionSizingService();
        var itemTop = new WatchlistItem
        {
            Symbol = "TOP.NS", DisplayName = "TOP", Name = "Top Leader", Sector = "Banking", Category = "NIFTY 50",
            Price = 500m, ChangePercent = 2.1m, SwingAction = "STRONG BUY", PositionalAction = "BUY",
            TradeQualityScore = 88, StopLoss = 480m, Target1 = 540m, RiskReward = 2.0m, IsAnalyzed = true
        };
        var fullTop = new StockAnalysisResponse
        {
            Symbol = "TOP.NS",
            SwingSignal = new TradeSignal
            {
                Action = "STRONG BUY", StopLoss = 480m, StopLossPercent = 4.0m, Target1 = 540m, Target2 = 570m, RiskRewardRatio = 2.0m,
                QualityScore = new TradeQualityScore { TotalScore = 88 },
                EntryZone = new EntryZone { IdealEntry = 500m, AcceptableRangeMin = 496m, AcceptableRangeMax = 504m, NoChasePrice = 510m, IsExtendedAboveNoChase = false },
                MultiTimeframe = new MultiTimeframeConfirmation { AlignedCount = 3, TotalCount = 3 }
            }
        };
        var evoTop = new StockResearchReport
        {
            Symbol = "TOP.NS", BacktestedAlgoApproved = true, ApprovalStatus = "APPROVED FOR PAPER TRADING",
            EntryTriggeredNow = true, CalibratedProbabilityPct = 68, ProbabilitySampleSize = 12, HoldoutReturnPct = 8.5m
        };
        var secLead = new SectorStrengthItem { Sector = "Banking", StrengthRating = "Leading", StrengthScore = 78m };

        var itemRejected = new WatchlistItem
        {
            Symbol = "REJ.NS", DisplayName = "REJ", Name = "Rejected Ext", Sector = "Metals", Category = "MID CAP",
            Price = 500m, ChangePercent = 0.5m, SwingAction = "HOLD / NEUTRAL", PositionalAction = "HOLD / NEUTRAL",
            TradeQualityScore = 55, StopLoss = 470m, Target1 = 530m, RiskReward = 1.0m, IsAnalyzed = true
        };
        var evoRejected = new StockResearchReport
        {
            Symbol = "REJ.NS", BacktestedAlgoApproved = false, ApprovalStatus = "REJECTED",
            EntryTriggeredNow = false, CalibratedProbabilityPct = 35, ProbabilitySampleSize = 10, HoldoutReturnPct = -6.0m
        };

        var topRec = StockDataService.BuildUnifiedRecommendation(itemTop, fullTop, secLead, evoTop, 500000m, 1.0m, sizing);
        var rejRec = StockDataService.BuildUnifiedRecommendation(itemRejected, null, null, evoRejected, 500000m, 1.0m, sizing);

        Assert.Equal("🔥 TOP BUY TODAY", topRec.ActionVerdict);
        Assert.Equal(250, topRec.RecommendedShares);
        Assert.True(topRec.UnifiedScore > rejRec.UnifiedScore);
        Assert.NotEqual("🔥 TOP BUY TODAY", rejRec.ActionVerdict);
    }

    [Fact]
    public void StockIntelligence_ClassifiesAllNewsSentimentTiers()
    {
        var now = DateTime.UtcNow;

        var extremelyGood = StockIntelligenceService.ClassifyNewsSentiment("TEST.NS", new[]
        {
            new StockNewsHeadline { Title = "Company posts blockbuster Q4 with record profit and mega order win", PublishedAtUtc = now.AddHours(-6) },
            new StockNewsHeadline { Title = "Brokerage upgrades to buy after stellar results and share buyback", PublishedAtUtc = now.AddDays(-1) },
            new StockNewsHeadline { Title = "Shares hit all-time high on USFDA approval and bonus issue", PublishedAtUtc = now.AddDays(-2) }
        });
        Assert.Equal("Extremely Good News", extremelyGood.Rating);
        Assert.True(extremelyGood.IsTrending);
        Assert.True(extremelyGood.SentimentScore >= 42);

        var good = StockIntelligenceService.ClassifyNewsSentiment("TEST.NS", new[]
        {
            new StockNewsHeadline { Title = "Company reports steady growth and new partnership expansion", PublishedAtUtc = now.AddDays(-3) },
            new StockNewsHeadline { Title = "Analysts maintain upbeat outlook on margin expansion", PublishedAtUtc = now.AddDays(-5) }
        });
        Assert.Equal("Good News", good.Rating);

        var bad = StockIntelligenceService.ClassifyNewsSentiment("TEST.NS", new[]
        {
            new StockNewsHeadline { Title = "Stock slips on margin pressure and weak demand slowdown", PublishedAtUtc = now.AddDays(-2) },
            new StockNewsHeadline { Title = "Brokerage cuts target citing headwinds", PublishedAtUtc = now.AddDays(-4) }
        });
        Assert.Equal("Bad News", bad.Rating);

        var extremelyBad = StockIntelligenceService.ClassifyNewsSentiment("TEST.NS", new[]
        {
            new StockNewsHeadline { Title = "SEBI ban and ED raid trigger crash amid accounting irregularity fraud", PublishedAtUtc = now.AddHours(-5) },
            new StockNewsHeadline { Title = "Auditor resigns as net loss widens and company defaults", PublishedAtUtc = now.AddDays(-1) },
            new StockNewsHeadline { Title = "Stock plummets to 52-week low after whistleblower probe", PublishedAtUtc = now.AddDays(-2) }
        });
        Assert.Equal("Extremely Bad News", extremelyBad.Rating);
        Assert.True(extremelyBad.IsTrending);
        Assert.True(extremelyBad.SentimentScore <= -42);
    }

    [Fact]
    public void StockIntelligence_GradesRecentFinancialsAcrossAllFourTiers()
    {
        var excellent = StockIntelligenceService.EvaluateFinancialHealth("EXC.NS", new FinancialMetricsInput
        {
            LatestPeriod = "2026-06-30",
            LatestQuarterlyRevenue = 125_000_000_000m,
            PriorYearQuarterlyRevenue = 100_000_000_000m,
            LatestQuarterlyNetIncome = 24_000_000_000m,
            PriorYearQuarterlyNetIncome = 17_000_000_000m,
            TotalDebt = 15_000_000_000m,
            StockholdersEquity = 120_000_000_000m,
            OperatingCashFlow = 30_000_000_000m,
            RecentQuartersChecked = 4,
            RecentLossQuartersCount = 0
        });
        Assert.Equal("Excellent", excellent.Rating);
        Assert.True(excellent.FinancialScore >= 75);

        var good = StockIntelligenceService.EvaluateFinancialHealth("GOOD.NS", new FinancialMetricsInput
        {
            LatestPeriod = "2026-06-30",
            LatestQuarterlyRevenue = 108_000_000_000m,
            PriorYearQuarterlyRevenue = 100_000_000_000m,
            LatestQuarterlyNetIncome = 9_500_000_000m,
            PriorYearQuarterlyNetIncome = 9_000_000_000m,
            TotalDebt = 50_000_000_000m,
            StockholdersEquity = 90_000_000_000m,
            RecentQuartersChecked = 4,
            RecentLossQuartersCount = 0
        });
        Assert.Equal("Good", good.Rating);
        Assert.InRange(good.FinancialScore, 55, 77);

        var bad = StockIntelligenceService.EvaluateFinancialHealth("BAD.NS", new FinancialMetricsInput
        {
            LatestPeriod = "2026-06-30",
            LatestQuarterlyRevenue = 94_000_000_000m,
            PriorYearQuarterlyRevenue = 100_000_000_000m,
            LatestQuarterlyNetIncome = 3_500_000_000m,
            PriorYearQuarterlyNetIncome = 5_000_000_000m,
            TotalDebt = 95_000_000_000m,
            StockholdersEquity = 60_000_000_000m,
            RecentQuartersChecked = 4,
            RecentLossQuartersCount = 0
        });
        Assert.Equal("Bad", bad.Rating);
        Assert.InRange(bad.FinancialScore, 35, 54);

        var pathetic = StockIntelligenceService.EvaluateFinancialHealth("PATH.NS", new FinancialMetricsInput
        {
            LatestPeriod = "2026-06-30",
            LatestQuarterlyRevenue = 70_000_000_000m,
            PriorYearQuarterlyRevenue = 100_000_000_000m,
            LatestQuarterlyNetIncome = -12_000_000_000m,
            PriorYearQuarterlyNetIncome = 4_000_000_000m,
            TotalDebt = 200_000_000_000m,
            StockholdersEquity = 50_000_000_000m,
            OperatingCashFlow = -15_000_000_000m,
            RecentQuartersChecked = 4,
            RecentLossQuartersCount = 3
        });
        Assert.Equal("Pathetic", pathetic.Rating);
        Assert.True(pathetic.FinancialScore < 35);
    }

    [Fact]
    public void UnifiedBuyRanking_IncorporatesNewsAndFinancialsAndBlocksSevereRedFlags()
    {
        var sizing = new PositionSizingService();
        var item = new WatchlistItem
        {
            Symbol = "LEAD.NS", DisplayName = "LEAD", Name = "Leader Corp", Sector = "IT", Category = "NIFTY 50",
            Price = 500m, ChangePercent = 1.8m, SwingAction = "STRONG BUY", PositionalAction = "BUY",
            TradeQualityScore = 82, StopLoss = 480m, Target1 = 540m, RiskReward = 2.0m, IsAnalyzed = true
        };
        var full = new StockAnalysisResponse
        {
            Symbol = "LEAD.NS",
            SwingSignal = new TradeSignal
            {
                Action = "STRONG BUY", StopLoss = 480m, StopLossPercent = 4.0m, Target1 = 540m, Target2 = 570m, RiskRewardRatio = 2.0m,
                QualityScore = new TradeQualityScore { TotalScore = 82 },
                EntryZone = new EntryZone { IdealEntry = 500m, AcceptableRangeMin = 496m, AcceptableRangeMax = 504m, NoChasePrice = 510m, IsExtendedAboveNoChase = false },
                MultiTimeframe = new MultiTimeframeConfirmation { AlignedCount = 3, TotalCount = 3 }
            }
        };
        var evo = new StockResearchReport
        {
            Symbol = "LEAD.NS", BacktestedAlgoApproved = true, ApprovalStatus = "APPROVED FOR PAPER TRADING",
            EntryTriggeredNow = true, CalibratedProbabilityPct = 65, ProbabilitySampleSize = 10, HoldoutReturnPct = 7.0m
        };

        var bullishIntel = new StockIntelligenceReport
        {
            Symbol = "LEAD.NS",
            NewsSentiment = new StockNewsSentimentInfo { Rating = "Extremely Good News", SentimentScore = 68, IsTrending = true },
            RecentFinancials = new StockFinancialHealthInfo { Rating = "Excellent", FinancialScore = 88 }
        };
        var redFlagIntel = new StockIntelligenceReport
        {
            Symbol = "LEAD.NS",
            NewsSentiment = new StockNewsSentimentInfo { Rating = "Extremely Bad News", SentimentScore = -72, IsTrending = true },
            RecentFinancials = new StockFinancialHealthInfo { Rating = "Pathetic", FinancialScore = 18 }
        };

        var bullRec = StockDataService.BuildUnifiedRecommendation(item, full, null, evo, 500000m, 1.0m, sizing, bullishIntel);
        var redRec = StockDataService.BuildUnifiedRecommendation(item, full, null, evo, 500000m, 1.0m, sizing, redFlagIntel);

        Assert.Equal("🔥 TOP BUY TODAY", bullRec.ActionVerdict);
        Assert.Equal("Extremely Good News", bullRec.NewsSentimentRating);
        Assert.Equal("Excellent", bullRec.FinancialsRating);
        Assert.True(bullRec.UnifiedScore > redRec.UnifiedScore);
        Assert.NotEqual("🔥 TOP BUY TODAY", redRec.ActionVerdict);
    }

    [Fact]
    public void ApplyOptimizationApprovals_AlwaysPrefersEvolutionLabOverNewerLegacyQuickOptimizer()
    {
        var item = new WatchlistItem { Symbol = "TEST.NS", DisplayName = "TEST", IsAnalyzed = true };

        var evoExp = new EvolutionExperimentRecord
        {
            ExperimentId = "evo-auth",
            CompletedAtUtc = DateTime.UtcNow.AddMinutes(-2),
            StockReports = new List<StockResearchReport>
            {
                new()
                {
                    Symbol = "TEST.NS",
                    BacktestedAlgoApproved = false,
                    ApprovalStatus = "REJECTED",
                    CalibratedProbabilityPct = 38,
                    NetReturnPct = -4.2m
                }
            }
        };

        var newerLegacyOpt = new UniverseOptimizationResult
        {
            GeneratedAtUtc = DateTime.UtcNow, // newer than Evolution Lab (e.g., finished after watchlist scan)
            StockApprovals = new Dictionary<string, StockAlgoApproval>(StringComparer.OrdinalIgnoreCase)
            {
                ["TEST.NS"] = new()
                {
                    Symbol = "TEST.NS",
                    BacktestedAlgoApproved = true,
                    ApprovalStatus = "APPROVED",
                    ConfirmationProbability = 72,
                    FullSampleReturnPct = 15.0m
                }
            }
        };

        StockDataService.ApplyOptimizationApprovals(new[] { item }, newerLegacyOpt, evoExp);

        Assert.False(item.BacktestedAlgoApproved);
        Assert.Equal("REJECTED", item.AlgoApprovalStatus);
        Assert.Equal(38, item.AlgoConfirmationProbability);
    }

    [Fact]
    public void StockIntelligence_DropsStaleNewsOlderThan21Days_AndKeepsFresh14dNews()
    {
        var now = new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);
        var mixed = new[]
        {
            new StockNewsHeadline { Title = "RELIANCE promoters buy shares amid rebound", PublishedAtUtc = now.AddDays(-3) },
            new StockNewsHeadline { Title = "RELIANCE crashed 6 months ago", PublishedAtUtc = now.AddDays(-170) },
            new StockNewsHeadline { Title = "RELIANCE old news 40 days ago", PublishedAtUtc = now.AddDays(-40) }
        };

        var fresh = StockIntelligenceService.FilterToFreshRelevantHeadlines("RELIANCE.NS", "Reliance Industries Ltd", mixed, now);
        Assert.Single(fresh);
        Assert.Contains("promoters buy", fresh[0].Title);
    }

    [Fact]
    public void StockIntelligence_ParsesGeminiAiStructuredJsonAnalysis()
    {
        var headlines = new List<StockNewsHeadline>
        {
            new() { Title = "Reliance promoters buy 4.26 lakh shares as stock rebounds", Source = "Kotak Neo", PublishedAtUtc = DateTime.UtcNow.AddDays(-2) },
            new() { Title = "JPMorgan sets target Rs 1,675 on Reliance", Source = "ET", PublishedAtUtc = DateTime.UtcNow.AddDays(-3) }
        };

        string aiJson = """
        {
          "rating": "Extremely Good News",
          "sentimentScore": 74,
          "isTrending": true,
          "summary": "Strong promoter accumulation backed by a major JPMorgan bullish target signals high institutional confidence.",
          "headlineLabels": ["Positive", "Positive"]
        }
        """;

        var parsed = StockIntelligenceService.TryParseGeminiNewsAnalysis(aiJson, "RELIANCE.NS", headlines, "gemini-2.5-flash");
        Assert.NotNull(parsed);
        Assert.True(parsed!.AnalyzedByAi);
        Assert.Equal("Extremely Good News", parsed.Rating);
        Assert.Equal(74, parsed.SentimentScore);
        Assert.True(parsed.IsTrending);
        Assert.Equal(2, parsed.PositiveCount);
        Assert.Contains("promoter accumulation", parsed.Summary);
    }

    [Fact]
    public void StockIntelligence_ParsesScreenerInFinancialTablesCorrectly()
    {
        string sampleHtml = """
        <ul id="top-ratios">
          <li><span class="name">Stock P/E</span><span class="value"><span class="number">22.5</span></span></li>
          <li><span class="name">ROCE</span><span class="value"><span class="number">24.8</span>%</span></li>
          <li><span class="name">ROE</span><span class="value"><span class="number">19.2</span>%</span></li>
        </ul>
        <section id="quarters">
          <table>
            <thead><tr><th></th><th>Sep 2025</th><th>Dec 2025</th><th>Mar 2026</th><th>Jun 2026</th><th>Sep 2026</th></tr></thead>
            <tbody>
              <tr><td>Sales +</td><td>1,000</td><td>1,050</td><td>1,100</td><td>1,180</td><td>1,260</td></tr>
              <tr><td>Operating Profit</td><td>220</td><td>240</td><td>260</td><td>280</td><td>310</td></tr>
              <tr><td>Net Profit</td><td>150</td><td>165</td><td>180</td><td>195</td><td>215</td></tr>
            </tbody>
          </table>
        </section>
        <section id="balance-sheet">
          <table>
            <thead><tr><th></th><th>Mar 2025</th><th>Mar 2026</th></tr></thead>
            <tbody>
              <tr><td>Equity Capital</td><td>100</td><td>100</td></tr>
              <tr><td>Reserves</td><td>1,900</td><td>2,400</td></tr>
              <tr><td>Borrowings</td><td>600</td><td>500</td></tr>
            </tbody>
          </table>
        </section>
        <section id="cash-flow">
          <table>
            <thead><tr><th></th><th>Mar 2025</th><th>Mar 2026</th></tr></thead>
            <tbody>
              <tr><td>Cash from Operating Activity</td><td>520</td><td>680</td></tr>
            </tbody>
          </table>
        </section>
        """;

        var parsed = StockIntelligenceService.ParseScreenerHtml(sampleHtml, "Screener.in (Consolidated)");
        Assert.NotNull(parsed);
        Assert.Equal("Sep 2026", parsed!.LatestPeriod);
        Assert.Equal(22.5m, parsed.TrailingPe);
        Assert.Equal(24.8m, parsed.RocePct);

        var health = StockIntelligenceService.EvaluateFinancialHealth("SUZLON.NS", parsed);
        Assert.Equal("Excellent", health.Rating);
        Assert.Equal(26.0m, health.RevenueGrowthYoYPct);
        Assert.Equal(43.3m, health.ProfitGrowthYoYPct);
        Assert.Equal(0.20m, health.DebtToEquity);
        Assert.Equal("Screener.in (Consolidated)", health.DataSource);
    }

    private sealed class CountingHttpHandler : HttpMessageHandler
    {
        public int RequestCount { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        }
    }

    [Fact]
    public async Task StockIntelligence_Persists12HourCacheAndCapsFetchesToTwiceDaily()
    {
        string tempCache = Path.Combine(Path.GetTempPath(), $"bharatstock_intel_cache_{Guid.NewGuid():N}");
        try
        {
            var handler = new CountingHttpHandler();
            using var client = new HttpClient(handler);
            var svc1 = StockIntelligenceService.WithHttpClient(client, NullLogger<StockIntelligenceService>.Instance, appSettings: null, cacheDir: tempCache);

            await svc1.GetStockIntelligenceAsync("RELIANCE.NS", "Reliance Industries");
            int countAfterFirst = handler.RequestCount;
            Assert.True(countAfterFirst > 0);

            // Second call (even with forceRefresh: true) within 12h must reuse disk/memory cache => ZERO new external requests!
            await svc1.GetStockIntelligenceAsync("RELIANCE.NS", "Reliance Industries", forceRefresh: true);
            Assert.Equal(countAfterFirst, handler.RequestCount);

            // Fresh service instance (simulating app restart) must load from disk cache => ZERO new external requests!
            var svc2 = StockIntelligenceService.WithHttpClient(client, NullLogger<StockIntelligenceService>.Instance, appSettings: null, cacheDir: tempCache);
            await svc2.GetStockIntelligenceAsync("RELIANCE.NS", "Reliance Industries", forceRefresh: true);
            Assert.Equal(countAfterFirst, handler.RequestCount);
        }
        finally
        {
            if (Directory.Exists(tempCache)) Directory.Delete(tempCache, recursive: true);
        }
    }

    [Fact]
    public void StockIntelligence_ParsesGeminiHolisticEntryVerdictAcrossAllFourTiers()
    {
        string json = """
        {
          "overallRating": "Good",
          "swingEntryRating": "Cautious",
          "positionalEntryRating": "Excellent",
          "preferredStyle": "Positional",
          "confidenceScore": 82,
          "summary": "Strong Stage-2 trend backed by +24% profit growth and promoter buying, though slightly extended short-term for swing.",
          "bullishPoints": ["24% YoY profit growth with 22% ROCE", "Fresh promoter buying news"],
          "riskFactors": ["Near 20D resistance; avoid chasing gap-ups"]
        }
        """;

        var verdict = StockIntelligenceService.TryParseGeminiStockVerdict(json, "RELIANCE.NS", "strong_bullish", "gemini-2.5-flash");
        Assert.NotNull(verdict);
        Assert.True(verdict!.AnalyzedByGemini);
        Assert.Equal("Good", verdict.OverallRating);
        Assert.Equal("Cautious", verdict.SwingEntryRating);
        Assert.Equal("Excellent", verdict.PositionalEntryRating);
        Assert.Equal("Positional", verdict.PreferredStyle);
        Assert.Equal(82, verdict.ConfidenceScore);
        Assert.Equal(2, verdict.BullishPoints.Count);
        Assert.Single(verdict.RiskFactors);

        string badJson = """{"overallRating":"Bad","swingEntryRating":"Bad","positionalEntryRating":"Bad","preferredStyle":"Avoid","confidenceScore":78,"summary":"Weak earnings and bearish breakdown."}""";
        var badVerdict = StockIntelligenceService.TryParseGeminiStockVerdict(badJson, "WEAK.NS", "bearish", "gemini-2.5-flash");
        Assert.NotNull(badVerdict);
        Assert.Equal("Bad", badVerdict!.OverallRating);
        Assert.Equal("Avoid", badVerdict.PreferredStyle);
    }

    private sealed class FakeGeminiAppSettings : IAppSettingsService
    {
        public ZerodhaSettingsConfig ZerodhaConfig { get; set; } = new();
        public string? GetGeminiApiKey() => "test-gemini-api-key-placeholder";
        public string GetGeminiModel() => "gemini-3-flash-preview";
        public bool HasGeminiApiKey() => true;
        public string GetGeminiKeySource() => "Test";
        public Task SaveGeminiSettingsAsync(string? apiKey, string? model = null, CancellationToken ct = default) => Task.CompletedTask;
        public ZerodhaSettingsConfig GetZerodhaSettings() => ZerodhaConfig;
        public Task SaveZerodhaConfigAsync(ZerodhaConfigUpdateRequest req, CancellationToken ct = default) => Task.CompletedTask;
        public Task SaveZerodhaSessionAsync(string accessToken, string sessionDateIst, string? userId, string? userName, string? email, CancellationToken ct = default)
        {
            ZerodhaConfig.AccessToken = accessToken;
            ZerodhaConfig.SessionDateIst = sessionDateIst;
            ZerodhaConfig.UserId = userId;
            ZerodhaConfig.UserName = userName;
            return Task.CompletedTask;
        }
        public Task ClearZerodhaSessionAsync(CancellationToken ct = default)
        {
            ZerodhaConfig.AccessToken = null;
            ZerodhaConfig.SessionDateIst = null;
            return Task.CompletedTask;
        }
        public WhatsAppSettingsConfig GetWhatsAppSettings() => new();
        public Task SaveWhatsAppSettingsAsync(WhatsAppSettingsUpdateRequest req, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class TrackingHttpHandler : HttpMessageHandler
    {
        public int GeminiCallCount { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.Host.Contains("generativelanguage.googleapis.com", StringComparison.OrdinalIgnoreCase) == true)
            {
                GeminiCallCount++;
            }
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""{"news":[{"title":"Reliance Industries wins mega order","publisher":"Mint","link":"https://example.com/r","providerPublishTime":1795900000}]}""")
            });
        }
    }

    [Fact]
    public async Task StockIntelligence_DoesNotCallGeminiAutomaticallyByDefault()
    {
        string tempCache = Path.Combine(Path.GetTempPath(), $"bharatstock_noautogem_{Guid.NewGuid():N}");
        try
        {
            var handler = new TrackingHttpHandler();
            using var client = new HttpClient(handler);
            var svc = StockIntelligenceService.WithHttpClient(
                client,
                NullLogger<StockIntelligenceService>.Instance,
                appSettings: new FakeGeminiAppSettings(),
                cacheDir: tempCache);

            var report = await svc.GetStockIntelligenceAsync("RELIANCE.NS", "Reliance Industries");
            Assert.Equal(0, handler.GeminiCallCount);
            Assert.False(report.NewsSentiment.AnalyzedByAi);

            var onDemand = svc.BuildOnDemandGeminiVerdict("RELIANCE.NS", "strong_bullish");
            Assert.Equal("On Demand", onDemand.OverallRating);
            Assert.False(onDemand.AnalyzedByGemini);
        }
        finally
        {
            if (Directory.Exists(tempCache)) Directory.Delete(tempCache, recursive: true);
        }
    }

    [Fact]
    public void UserPortfolioPosition_NormalizesLegacyAndEnforcesRatchetStopLossInvariant()
    {
        var positions = new List<UserPortfolioPosition>
        {
            // Legacy position (backward compatible with older manish.json)
            new()
            {
                Id = "legacy-1",
                Symbol = "NYKAA.NS",
                BuyPrice = 350.65m,
                Quantity = 10
            },
            // Locked trade plan where trailing stop accidentally dipped below initial stop -> must clamp UP to initial stop
            new()
            {
                Id = "locked-1",
                Symbol = "RELIANCE.NS",
                Style = "positional",
                BuyPrice = 300m,
                Quantity = 20,
                InitialStopLoss = 250m,
                TrailingStopLoss = 230m,
                Target1 = 330m,
                Target2 = 360m,
                HighestPriceSeen = 290m
            },
            // Trailed-up break-even runner -> must preserve higher trailing stop
            new()
            {
                Id = "runner-1",
                Symbol = "BEL.NS",
                Style = "swing",
                BuyPrice = 300m,
                Quantity = 10,
                InitialStopLoss = 250m,
                TrailingStopLoss = 300m,
                Target1 = 330m,
                Target2 = 360m,
                HighestPriceSeen = 342m,
                Target1Booked = true,
                RealizedPartialPnl = 300m
            }
        };

        UserProfilePersistenceService.NormalizePortfolioPositions(positions);

        // Legacy stays unlocked and gets clean defaults
        Assert.False(positions[0].PlanLocked);
        Assert.Equal("swing", positions[0].Style);
        Assert.Equal(15, positions[0].MaxHoldDays);
        Assert.Equal(350.65m, positions[0].HighestPriceSeen);

        // Ratchet invariant: TrailingStopLoss never drops below InitialStopLoss
        Assert.True(positions[1].PlanLocked);
        Assert.Equal("positional", positions[1].Style);
        Assert.Equal(45, positions[1].MaxHoldDays);
        Assert.Equal(250m, positions[1].TrailingStopLoss);
        Assert.Equal(300m, positions[1].HighestPriceSeen);

        // Higher break-even trailing stop & partial T1 state preserved
        Assert.True(positions[2].PlanLocked);
        Assert.Equal(300m, positions[2].TrailingStopLoss);
        Assert.Equal(342m, positions[2].HighestPriceSeen);
        Assert.True(positions[2].Target1Booked);
        Assert.Equal(300m, positions[2].RealizedPartialPnl);
    }

    private sealed class MockKiteHandler : HttpMessageHandler
    {
        public List<(string Method, string Url, string Body, string AuthHeader, string KiteVer)> Calls { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : string.Empty;
            string auth = request.Headers.TryGetValues("Authorization", out var a) ? string.Join(",", a) : string.Empty;
            string ver = request.Headers.TryGetValues("X-Kite-Version", out var v) ? string.Join(",", v) : string.Empty;
            string url = request.RequestUri?.ToString() ?? string.Empty;
            Calls.Add((request.Method.Method, url, body, auth, ver));

            if (url.EndsWith("/orders/regular"))
            {
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"status":"success","data":{"order_id":"261130000123456"}}""")
                };
            }
            if (url.EndsWith("/gtt/triggers"))
            {
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"status":"success","data":{"trigger_id":987654}}""")
                };
            }
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""{"status":"success","data":{}}""")
            };
        }
    }

    [Fact]
    public void ZerodhaKite_ComputesChecksumSymbolMappingAndTickSize()
    {
        string checksum = ZerodhaKiteService.ComputeSessionChecksum("mykey", "mytoken", "mysecret");
        Assert.Equal(64, checksum.Length);
        Assert.Equal(checksum, checksum.ToLowerInvariant());

        var nse = ZerodhaKiteService.ToKiteExchangeAndSymbol("RELIANCE.NS");
        Assert.Equal(("NSE", "RELIANCE"), nse);

        var bse = ZerodhaKiteService.ToKiteExchangeAndSymbol("500325.BO");
        Assert.Equal(("BSE", "500325"), bse);

        Assert.Equal(350.65m, ZerodhaKiteService.RoundToTickSize(350.64m));
        Assert.Equal(350.70m, ZerodhaKiteService.RoundToTickSize(350.68m));
    }

    [Fact]
    public async Task ZerodhaKite_EnforcesMaxCapDryRunAndLiveOcoGttFlow()
    {
        var handler = new MockKiteHandler();
        using var client = new HttpClient(handler);
        var settings = new FakeGeminiAppSettings
        {
            ZerodhaConfig = new ZerodhaSettingsConfig
            {
                ApiKey = "kite_test_key",
                ApiSecret = "kite_test_secret",
                AccessToken = "kite_test_access",
                SessionDateIst = YahooFinanceMarketDataProvider.GetIstNow().ToString("yyyy-MM-dd"),
                UserId = "AB1234",
                UserName = "Manish",
                DryRunMode = true,
                MaxOrderValueInr = 50000m
            }
        };

        var svc = ZerodhaKiteService.WithHttpClient(client, settings, NullLogger<ZerodhaKiteService>.Instance);

        // 1. Oversized order blocked by safety cap even in Dry-Run
        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.PlaceOrderAsync(new ZerodhaOrderRequest
        {
            Symbol = "RELIANCE.NS",
            TransactionType = "BUY",
            OrderType = "LIMIT",
            Product = "CNC",
            Quantity = 100,
            Price = 1400m
        }));
        Assert.Empty(handler.Calls);

        // 2. Dry-Run order succeeds with ZERO live HTTP calls to Zerodha
        var dry = await svc.PlaceOrderAsync(new ZerodhaOrderRequest
        {
            Symbol = "NYKAA.NS",
            TransactionType = "BUY",
            OrderType = "LIMIT",
            Product = "CNC",
            Quantity = 10,
            Price = 350.65m,
            AttachOcoGtt = true,
            StopLossPrice = 320m,
            TargetPrice = 395m
        });
        Assert.True(dry.Success);
        Assert.True(dry.IsDryRun);
        Assert.NotNull(dry.GttTriggerId);
        Assert.Empty(handler.Calls);

        // 3. LIVE mode sends exact Kite Connect v3 /orders/regular + /gtt/triggers (two-leg OCO)
        settings.ZerodhaConfig.DryRunMode = false;
        var live = await svc.PlaceOrderAsync(new ZerodhaOrderRequest
        {
            Symbol = "NYKAA.NS",
            TransactionType = "BUY",
            OrderType = "LIMIT",
            Product = "CNC",
            Quantity = 10,
            Price = 350.65m,
            AttachOcoGtt = true,
            StopLossPrice = 320m,
            TargetPrice = 395m
        });

        Assert.True(live.Success);
        Assert.False(live.IsDryRun);
        Assert.Equal("261130000123456", live.OrderId);
        Assert.Equal(987654, live.GttTriggerId);
        Assert.Equal(2, handler.Calls.Count);
        Assert.Equal("3", handler.Calls[0].KiteVer);
        Assert.Equal("token kite_test_key:kite_test_access", handler.Calls[0].AuthHeader);
        Assert.Contains("tradingsymbol=NYKAA", handler.Calls[0].Body);
        Assert.Contains("type=two-leg", handler.Calls[1].Body);

        // 4. Kite Publisher payload works WITHOUT Static IP or AccessToken
        settings.ZerodhaConfig.AccessToken = null;
        var pub = svc.BuildPublisherPayload(new ZerodhaOrderRequest
        {
            Symbol = "RELIANCE.NS",
            TransactionType = "BUY",
            OrderType = "LIMIT",
            Product = "CNC",
            Variety = "regular",
            Quantity = 5,
            Price = 1380.12m
        });
        Assert.Equal("https://kite.zerodha.com/connect/basket", pub.ActionUrl);
        Assert.Equal("kite_test_key", pub.ApiKey);
        Assert.Equal("NSE", pub.Exchange);
        Assert.Equal("RELIANCE", pub.TradingSymbol);
        Assert.Equal(1380.10m, pub.EffectivePrice);
        Assert.Contains("\"tradingsymbol\":\"RELIANCE\"", pub.DataJson);
        Assert.Contains("\"product\":\"CNC\"", pub.DataJson);
    }

    [Fact]
    public void MacdBullishCrossover_InStage2UptrendWithVolume_ClassifiedAsLikelyToSustainAndTriggersBuy()
    {
        var ta = new TechnicalAnalysisService();
        var quotes = new List<StockQuote>();
        var dt = new DateTime(2025, 1, 1);
        decimal price = 300m;

        // 195 bars realistic Stage-2 uptrend with normal swings (EMA20 > EMA50 > EMA200, realistic RSI ~55-62)
        for (int i = 0; i < 195; i++)
        {
            while (dt.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) dt = dt.AddDays(1);
            decimal wave = (decimal)Math.Sin(i * 0.55) * 0.011m;
            decimal open = Math.Round(price, 2);
            decimal close = Math.Round(price * (1.0022m + wave), 2);
            quotes.Add(new StockQuote
            {
                Date = dt,
                Open = open,
                High = Math.Round(Math.Max(open, close) * 1.006m, 2),
                Low = Math.Round(Math.Min(open, close) * 0.994m, 2),
                Close = close,
                Volume = 1_000_000
            });
            price = close;
            dt = dt.AddDays(1);
        }

        // 7 bars controlled pullback so MACD dips just below Signal line while staying above zero & EMA50/EMA200
        for (int i = 0; i < 7; i++)
        {
            while (dt.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) dt = dt.AddDays(1);
            decimal open = Math.Round(price, 2);
            decimal close = Math.Round(price * 0.9965m, 2);
            quotes.Add(new StockQuote
            {
                Date = dt,
                Open = open,
                High = Math.Round(open * 1.003m, 2),
                Low = Math.Round(close * 0.997m, 2),
                Close = close,
                Volume = 850_000
            });
            price = close;
            dt = dt.AddDays(1);
        }

        // 6 bars institutional rebound on expanding volume to trigger a fresh bullish MACD line crossover above zero
        decimal[] reboundSteps = { 1.004m, 1.006m, 1.007m, 1.008m, 1.010m, 1.011m };
        long[] reboundVols = { 1_050_000, 1_150_000, 1_250_000, 1_450_000, 1_750_000, 2_150_000 };
        for (int i = 0; i < reboundSteps.Length; i++)
        {
            while (dt.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) dt = dt.AddDays(1);
            decimal open = Math.Round(price, 2);
            decimal close = Math.Round(price * reboundSteps[i], 2);
            quotes.Add(new StockQuote
            {
                Date = dt,
                Open = open,
                High = Math.Round(close * 1.004m, 2),
                Low = Math.Round(open * 0.997m, 2),
                Close = close,
                Volume = reboundVols[i]
            });
            price = close;
            dt = dt.AddDays(1);
        }

        decimal lastClose = quotes[^1].Close;
        decimal high52 = quotes.Max(q => q.High);
        decimal low52 = quotes.Min(q => q.Low);

        var ind = ta.CalculateIndicators(quotes, lastClose, quotes[^1].Volume, high52, low52);
        var swing = ta.GenerateSwingSignal(quotes, ind, lastClose, high52, low52, "strong_bullish");
        var positional = ta.GeneratePositionalSignal(quotes, ind, lastClose, high52, low52, "strong_bullish");

        Assert.True(ind.MacdCrossover.IsBullishCrossover, $"Expected fresh bullish crossover, got State={ind.MacdCrossover.State}, MACD={ind.MacdLine}, Sig={ind.MacdSignal}, Hist={ind.MacdHistogram}");
        Assert.Equal("Bullish Crossover", ind.MacdCrossover.State);
        Assert.True(ind.MacdCrossover.IsLikelyToSustain, $"Expected Likely to Sustain, got {ind.MacdCrossover.SustainabilityVerdict} ({ind.MacdCrossover.SustainabilityScore}): {ind.MacdCrossover.Summary}");
        Assert.False(ind.MacdCrossover.IsLikelyTemporary);
        Assert.Equal("Likely to Sustain", ind.MacdCrossover.SustainabilityVerdict);
        Assert.True(ind.MacdCrossover.SustainabilityScore >= 68);
        Assert.True(swing.Checklist["MACD Bullish Crossover (Sustained)"]);
        Assert.True(positional.Checklist["MACD Bullish Crossover (Sustained)"]);
        Assert.True(
            swing.Action.Contains("BUY") || swing.Action.Contains("ACCUMULATE"),
            $"Expected BUY/STRONG BUY/ACCUMULATE on sustained MACD crossover, got {swing.Action} ({swing.SetupType})");
    }

    [Fact]
    public void MacdBullishCrossover_InDowntrendWithWeakVolume_ClassifiedAsLikelyTemporaryAndBlockedFromBuy()
    {
        var ta = new TechnicalAnalysisService();
        var quotes = new List<StockQuote>();
        var dt = new DateTime(2025, 1, 1);
        decimal price = 900m;

        // 205 bars steady Stage-4 downtrend (below EMA50 & EMA200, MACD deeply negative)
        for (int i = 0; i < 205; i++)
        {
            while (dt.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) dt = dt.AddDays(1);
            decimal open = Math.Round(price, 2);
            decimal close = Math.Round(price * 0.9965m, 2);
            quotes.Add(new StockQuote
            {
                Date = dt,
                Open = open,
                High = Math.Round(open * 1.003m, 2),
                Low = Math.Round(close * 0.996m, 2),
                Close = close,
                Volume = 1_500_000
            });
            price = close;
            dt = dt.AddDays(1);
        }

        // Sharp dip followed by tiny low-volume dead-cat bounce to nudge MACD slightly above Signal line
        decimal[] bounceSteps = { 0.985m, 0.992m, 1.006m, 1.008m, 1.004m, 1.001m };
        for (int i = 0; i < bounceSteps.Length; i++)
        {
            while (dt.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) dt = dt.AddDays(1);
            decimal open = Math.Round(price, 2);
            decimal close = Math.Round(price * bounceSteps[i], 2);
            quotes.Add(new StockQuote
            {
                Date = dt,
                Open = open,
                High = Math.Round(Math.Max(open, close) * 1.003m, 2),
                Low = Math.Round(Math.Min(open, close) * 0.997m, 2),
                Close = close,
                Volume = 750_000 // weak 0.5x volume
            });
            price = close;
            dt = dt.AddDays(1);
        }

        decimal lastClose = quotes[^1].Close;
        decimal high52 = quotes.Max(q => q.High);
        decimal low52 = quotes.Min(q => q.Low);

        var ind = ta.CalculateIndicators(quotes, lastClose, quotes[^1].Volume, high52, low52);
        var swing = ta.GenerateSwingSignal(quotes, ind, lastClose, high52, low52, "strong_bullish");

        Assert.True(ind.MacdCrossover.IsBullishCrossover, $"Expected fresh bullish crossover in downtrend, got State={ind.MacdCrossover.State}, MACD={ind.MacdLine}, Sig={ind.MacdSignal}");
        Assert.True(ind.MacdCrossover.IsLikelyTemporary, $"Expected Likely Temporary, got {ind.MacdCrossover.SustainabilityVerdict} ({ind.MacdCrossover.SustainabilityScore}): {ind.MacdCrossover.Summary}");
        Assert.False(ind.MacdCrossover.IsLikelyToSustain);
        Assert.Equal("Likely Temporary", ind.MacdCrossover.SustainabilityVerdict);
        Assert.False(swing.Checklist["MACD Bullish Crossover (Sustained)"]);
        Assert.DoesNotContain("BUY", swing.Action);
        Assert.Contains(swing.Rationales, r => r.Contains("Temporary", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void MacdBearishCrossover_IsDetectedAndNeverClassifiedAsSustainedBuy()
    {
        var ta = new TechnicalAnalysisService();
        var quotes = new List<StockQuote>();
        var dt = new DateTime(2025, 1, 1);
        decimal price = 400m;

        for (int i = 0; i < 160; i++)
        {
            while (dt.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) dt = dt.AddDays(1);
            decimal open = Math.Round(price, 2);
            decimal close = Math.Round(price * 1.004m, 2);
            quotes.Add(new StockQuote { Date = dt, Open = open, High = close * 1.004m, Low = open * 0.997m, Close = close, Volume = 1_000_000 });
            price = close;
            dt = dt.AddDays(1);
        }

        // Sharp reversal down over 3 sessions so MACD crosses below Signal within the fresh 0-3 bar window
        decimal[] dropSteps = { 0.990m, 0.982m, 0.978m };
        for (int i = 0; i < dropSteps.Length; i++)
        {
            while (dt.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) dt = dt.AddDays(1);
            decimal open = Math.Round(price, 2);
            decimal close = Math.Round(price * dropSteps[i], 2);
            quotes.Add(new StockQuote { Date = dt, Open = open, High = open * 1.002m, Low = close * 0.996m, Close = close, Volume = 1_800_000 });
            price = close;
            dt = dt.AddDays(1);
        }

        decimal lastClose = quotes[^1].Close;
        decimal high52 = quotes.Max(q => q.High);
        decimal low52 = quotes.Min(q => q.Low);

        var ind = ta.CalculateIndicators(quotes, lastClose, quotes[^1].Volume, high52, low52);

        Assert.True(ind.MacdCrossover.IsBearishCrossover, $"Expected Bearish Crossover, got State={ind.MacdCrossover.State}, MACD={ind.MacdLine}, Sig={ind.MacdSignal}");
        Assert.Equal("Bearish Crossover", ind.MacdCrossover.State);
        Assert.False(ind.MacdCrossover.IsLikelyToSustain);
    }

    [Fact]
    public void TopBuyingTrap_BlocksBuyAndSuggestsLowerPullbackBestEntry()
    {
        var ta = new TechnicalAnalysisService();
        var quotes = BuildTrendingQuotes(210, 500m, 0.0018m);
        var dt = quotes[^1].Date.AddDays(1);
        decimal price = quotes[^1].Close;

        // Parabolic 6-bar blow-off spike (+14%) to create classic top-buying trap
        for (int i = 0; i < 6; i++)
        {
            while (dt.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) dt = dt.AddDays(1);
            decimal open = Math.Round(price, 2);
            decimal close = Math.Round(price * 1.023m, 2);
            quotes.Add(new StockQuote
            {
                Date = dt,
                Open = open,
                High = Math.Round(close * 1.006m, 2),
                Low = Math.Round(open * 0.998m, 2),
                Close = close,
                Volume = 2_200_000
            });
            price = close;
            dt = dt.AddDays(1);
        }

        decimal lastClose = quotes[^1].Close;
        decimal high52 = quotes.Max(q => q.High);
        decimal low52 = quotes.Min(q => q.Low);

        var ind = ta.CalculateIndicators(quotes, lastClose, quotes[^1].Volume, high52, low52);
        var swing = ta.GenerateSwingSignal(quotes, ind, lastClose, high52, low52, "strong_bullish");

        Assert.NotNull(ind.Adx14);
        Assert.NotNull(ind.Vwap20);
        Assert.NotNull(ind.Mfi14);
        Assert.True(ind.EntryTrap.IsTopBuyingTrap, $"Expected Top-Buying Trap, got {ind.EntryTrap.TrapRisk}: {ind.EntryTrap.Summary}");
        Assert.DoesNotContain("BUY", swing.Action);
        Assert.True(swing.SuggestedEntry < lastClose, $"Expected Best Entry ({swing.SuggestedEntry}) strictly below current price ({lastClose})");
        Assert.Equal(swing.EntryZone.BestEntryPrice, swing.SuggestedEntry);
        Assert.False(string.IsNullOrWhiteSpace(swing.EntryZone.BestEntryReason));
    }

    [Fact]
    public void FallingKnifeTrap_BlocksBuyAndSuggestsHigherReclaimBestEntry()
    {
        var ta = new TechnicalAnalysisService();
        var quotes = new List<StockQuote>();
        var dt = new DateTime(2025, 1, 1);
        decimal price = 1000m;

        // 200-bar steady decline + 6-bar accelerating waterfall selloff on heavy selling volume
        for (int i = 0; i < 200; i++)
        {
            while (dt.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) dt = dt.AddDays(1);
            decimal open = Math.Round(price, 2);
            decimal close = Math.Round(price * 0.997m, 2);
            quotes.Add(new StockQuote { Date = dt, Open = open, High = open * 1.003m, Low = close * 0.996m, Close = close, Volume = 1_100_000 });
            price = close;
            dt = dt.AddDays(1);
        }
        for (int i = 0; i < 6; i++)
        {
            while (dt.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) dt = dt.AddDays(1);
            decimal open = Math.Round(price, 2);
            decimal close = Math.Round(price * 0.982m, 2);
            quotes.Add(new StockQuote { Date = dt, Open = open, High = open * 1.002m, Low = close * 0.995m, Close = close, Volume = 2_400_000 });
            price = close;
            dt = dt.AddDays(1);
        }

        decimal lastClose = quotes[^1].Close;
        decimal high52 = quotes.Max(q => q.High);
        decimal low52 = quotes.Min(q => q.Low);

        var ind = ta.CalculateIndicators(quotes, lastClose, quotes[^1].Volume, high52, low52);
        var swing = ta.GenerateSwingSignal(quotes, ind, lastClose, high52, low52, "strong_bullish");
        var pos = ta.GeneratePositionalSignal(quotes, ind, lastClose, high52, low52, "strong_bullish");

        Assert.True(ind.EntryTrap.IsFallingKnifeTrap, $"Expected Falling Knife Trap, got {ind.EntryTrap.TrapRisk}: {ind.EntryTrap.Summary}");
        Assert.Contains("AVOID", swing.Action);
        Assert.Contains("AVOID", pos.Action);
        Assert.True(swing.SuggestedEntry > lastClose, $"Expected Reclaim Best Entry ({swing.SuggestedEntry}) strictly above falling price ({lastClose})");
        Assert.True(pos.SuggestedEntry > lastClose, $"Expected Positional Reclaim Best Entry ({pos.SuggestedEntry}) strictly above falling price ({lastClose})");
    }

    [Fact]
    public void SmartMoneyDetector_DetectsEarlyAccumulationAbsorptionAndMonotonicSurvivalCurve()
    {
        var quotes = new List<StockQuote>();
        var bench = new List<StockQuote>();
        var dt = new DateTime(2025, 1, 1);
        decimal price = 250m;
        decimal nPrice = 24000m;

        // 120 bars of normal base with two prior completed accumulation episodes + final 3 bars of fresh institutional absorption
        for (int i = 0; i < 120; i++)
        {
            while (dt.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) dt = dt.AddDays(1);
            bool inPriorAccum = (i >= 35 && i <= 42) || (i >= 70 && i <= 76);
            bool inFreshAccum = i >= 117;

            decimal open, high, low, close;
            long vol;
            if (inPriorAccum || inFreshAccum)
            {
                // High volume + contained price rise + strong lower-wick recovery & high CLV (supply absorption)
                open = Math.Round(price, 2);
                low = Math.Round(price * 0.985m, 2);
                close = Math.Round(price * 1.011m, 2);
                high = Math.Round(close * 1.002m, 2);
                vol = 2_600_000;
            }
            else if (i == 44 || i == 45 || i == 78 || i == 79)
            {
                // Clean distribution end to prior episodes so Kaplan-Meier has completed historical episodes
                open = Math.Round(price, 2);
                high = Math.Round(price * 1.015m, 2);
                close = Math.Round(price * 0.978m, 2);
                low = Math.Round(close * 0.996m, 2);
                vol = 2_400_000;
            }
            else
            {
                decimal drift = (i % 2 == 0) ? 1.001m : 0.9995m;
                open = Math.Round(price, 2);
                close = Math.Round(price * drift, 2);
                high = Math.Round(Math.Max(open, close) * 1.006m, 2);
                low = Math.Round(Math.Min(open, close) * 0.994m, 2);
                vol = 900_000;
            }

            quotes.Add(new StockQuote { Date = dt, Open = open, High = high, Low = low, Close = close, Volume = vol });
            bench.Add(new StockQuote { Date = dt, Open = nPrice, High = nPrice * 1.003m, Low = nPrice * 0.997m, Close = nPrice, Volume = 10_000_000 });
            price = close;
            dt = dt.AddDays(1);
        }

        var sm = SmartMoneyDetectorService.AnalyzeSeries(quotes, bench);

        Assert.Contains(sm.CurrentPhase, new[] { "Initial Buying", "Active Accumulation", "Breakout After Accumulation" });
        Assert.NotNull(sm.AccumulationStartDate);
        Assert.True(sm.AccumulationScore >= 60, $"Expected AccumulationScore >= 60, got {sm.AccumulationScore}");
        Assert.True(sm.AbsorptionScore >= 50, $"Expected AbsorptionScore >= 50, got {sm.AbsorptionScore}");
        Assert.Equal("Low", sm.DistributionRisk);
        Assert.True(sm.ExpectedRemainingDays > 2.0m, $"Expected remaining days > 2, got {sm.ExpectedRemainingDays}");
        Assert.True(sm.ContinuationProb1dPct >= sm.ContinuationProb3dPct);
        Assert.True(sm.ContinuationProb3dPct >= sm.ContinuationProb5dPct);
        Assert.True(sm.ContinuationProb5dPct >= sm.ContinuationProb10dPct);
        Assert.True(sm.SustainedTrendProbPct >= 50, $"Expected SustainedTrendProbPct >= 50, got {sm.SustainedTrendProbPct}");
        Assert.NotEmpty(sm.RecentTimeline);
        Assert.Equal(0, sm.RecentTimeline[0].DayIndex);
    }

    [Fact]
    public void SmartMoneyDetector_DetectsHeavyDistributionAndBlocksSwingBuy()
    {
        var ta = new TechnicalAnalysisService();
        var quotes = new List<StockQuote>();
        var dt = new DateTime(2025, 1, 1);
        decimal price = 400m;

        // 195-bar steady uptrend so stock sits cleanly above EMA 50/200
        for (int i = 0; i < 195; i++)
        {
            while (dt.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) dt = dt.AddDays(1);
            decimal open = Math.Round(price, 2);
            decimal close = Math.Round(price * 1.0025m, 2);
            quotes.Add(new StockQuote
            {
                Date = dt,
                Open = open,
                High = Math.Round(close * 1.004m, 2),
                Low = Math.Round(open * 0.996m, 2),
                Close = close,
                Volume = 1_000_000
            });
            price = close;
            dt = dt.AddDays(1);
        }

        // 5 consecutive heavy-volume churning / upper-wick rejection distribution bars at highs
        for (int i = 0; i < 5; i++)
        {
            while (dt.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) dt = dt.AddDays(1);
            decimal open = Math.Round(price * 1.005m, 2);
            decimal high = Math.Round(price * 1.032m, 2);
            decimal close = Math.Round(price * 0.986m, 2);
            decimal low = Math.Round(close * 0.996m, 2);
            quotes.Add(new StockQuote
            {
                Date = dt,
                Open = open,
                High = high,
                Low = low,
                Close = close,
                Volume = 3_200_000
            });
            price = close;
            dt = dt.AddDays(1);
        }

        decimal lastClose = quotes[^1].Close;
        decimal high52 = quotes.Max(q => q.High);
        decimal low52 = quotes.Min(q => q.Low);

        var ind = ta.CalculateIndicators(quotes, lastClose, quotes[^1].Volume, high52, low52);
        var swing = ta.GenerateSwingSignal(quotes, ind, lastClose, high52, low52, "strong_bullish");

        Assert.Equal("Distribution", ind.SmartMoney.CurrentPhase);
        Assert.Equal("High", ind.SmartMoney.DistributionRisk);
        Assert.True(ind.SmartMoney.DistributionScore >= 64);
        Assert.DoesNotContain("BUY", swing.Action);
    }

    [Fact]
    public void QuantUpgrades_DetectVcpSqueezeVduPullbackAndCalibrateTripleBarrierProbability()
    {
        var ta = new TechnicalAnalysisService();
        var quotes = new List<StockQuote>();
        var dt = new DateTime(2024, 6, 1);
        decimal price = 500m;

        // 220-bar Stage-2 uptrend with wider historical ranges, then 6-bar tight VCP coil + low-volume dry-up pullback near 20 EMA
        for (int i = 0; i < 220; i++)
        {
            while (dt.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) dt = dt.AddDays(1);
            decimal open = Math.Round(price, 2);
            decimal step = (i % 7 == 0) ? 0.992m : 1.003m;
            decimal close = Math.Round(price * step, 2);
            decimal hi = Math.Round(Math.Max(open, close) * 1.018m, 2);
            decimal lo = Math.Round(Math.Min(open, close) * 0.982m, 2);
            quotes.Add(new StockQuote { Date = dt, Open = open, High = hi, Low = lo, Close = close, Volume = 1_500_000 });
            price = close;
            dt = dt.AddDays(1);
        }

        // 6 tight VCP contraction bars with drying-up volume on mild pullback
        for (int i = 0; i < 6; i++)
        {
            while (dt.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) dt = dt.AddDays(1);
            decimal open = Math.Round(price, 2);
            decimal close = Math.Round(price * (i % 2 == 0 ? 0.998m : 1.001m), 2);
            decimal hi = Math.Round(Math.Max(open, close) * 1.004m, 2);
            decimal lo = Math.Round(Math.Min(open, close) * 0.996m, 2);
            quotes.Add(new StockQuote { Date = dt, Open = open, High = hi, Low = lo, Close = close, Volume = 650_000 });
            price = close;
            dt = dt.AddDays(1);
        }

        decimal lastClose = quotes[^1].Close;
        decimal high52 = quotes.Max(q => q.High);
        decimal low52 = quotes.Min(q => q.Low);

        var ind = ta.CalculateIndicators(quotes, lastClose, quotes[^1].Volume, high52, low52);
        var swing = ta.GenerateSwingSignal(quotes, ind, lastClose, high52, low52, "strong_bullish");

        Assert.NotNull(ind.VcpContractionRatio);
        Assert.True(ind.VcpContractionRatio <= 0.75m, $"Expected tight VCP ratio <= 0.75, got {ind.VcpContractionRatio}");
        Assert.True(ind.IsVcpSqueeze, "Expected VCP Squeeze to be detected on tight coiling Stage-2 base");
        Assert.True(ind.IsVolumeDryUpPullback, "Expected Volume Dry-Up (VDU) pullback to be detected");
        Assert.False(ind.EntryTrap.IsTopBuyingTrap);
        Assert.True(swing.EmpiricalSetupSampleSize >= 4, $"Expected Triple-Barrier sample size >= 4, got {swing.EmpiricalSetupSampleSize}");
        Assert.InRange(swing.WinProbabilityPercent, 22, 72);
    }

    [Fact]
    public void UnifiedBuyRanking_DisqualifiesChoppyTrapBearishSwingMacdObvDistributionBadFinancialsAndWeakeningSm()
    {
        var sizing = new PositionSizingService();
        static (WatchlistItem Item, StockAnalysisResponse Full, StockResearchReport Evo) MakeCleanBase()
        {
            var item = new WatchlistItem
            {
                Symbol = "CLEAN.NS", DisplayName = "CLEAN", Name = "Clean Corp", Sector = "Capital Goods", Category = "NIFTY 500",
                Price = 500m, ChangePercent = 1.4m, SwingAction = "STRONG BUY", PositionalAction = "BUY",
                TradeQualityScore = 82, StopLoss = 480m, Target1 = 540m, RiskReward = 2.0m, IsAnalyzed = true
            };
            var full = new StockAnalysisResponse
            {
                Symbol = "CLEAN.NS",
                Indicators = new TechnicalIndicators
                {
                    Adx14 = 28m, PlusDi14 = 26m, MinusDi14 = 12m, ObvTrend = "Accumulation", AtrPercent = 2.4m,
                    MacdCrossover = new MacdCrossoverInfo { State = "Bullish Continuation", IsLikelyToSustain = true, SustainabilityScore = 72 },
                    EntryTrap = new EntryTrapAnalysis { TrapRisk = "Safe Entry Zone", IsTopBuyingTrap = false, IsFallingKnifeTrap = false, IsChoppyTrap = false },
                    SmartMoney = new SmartMoneyAnalysis { CurrentPhase = "Active Accumulation", AccumulationScore = 68, DistributionRisk = "Low", SustainedTrendProbPct = 62 }
                },
                SwingSignal = new TradeSignal
                {
                    Action = "STRONG BUY", StopLoss = 480m, StopLossPercent = 4.0m, Target1 = 540m, Target2 = 570m, RiskRewardRatio = 2.0m,
                    QualityScore = new TradeQualityScore { TotalScore = 82 },
                    EntryZone = new EntryZone { IdealEntry = 500m, BestEntryPrice = 500m, AcceptableRangeMin = 496m, AcceptableRangeMax = 504m, NoChasePrice = 512m, IsExtendedAboveNoChase = false },
                    MultiTimeframe = new MultiTimeframeConfirmation { AlignedCount = 3, TotalCount = 3 }
                }
            };
            var evo = new StockResearchReport
            {
                Symbol = "CLEAN.NS", BacktestedAlgoApproved = true, ApprovalStatus = "APPROVED FOR PAPER TRADING",
                EntryTriggeredNow = true, CalibratedProbabilityPct = 64, ProbabilitySampleSize = 15, HoldoutReturnPct = 12.0m
            };
            return (item, full, evo);
        }

        // Clean baseline -> TOP BUY TODAY
        var (baseItem, baseFull, baseEvo) = MakeCleanBase();
        var cleanRec = StockDataService.BuildUnifiedRecommendation(baseItem, baseFull, null, baseEvo, 500000m, 1.0m, sizing);
        Assert.Equal("🔥 TOP BUY TODAY", cleanRec.ActionVerdict);

        // 1. Weak/Choppy Trap (ADX < 16) -> blocked from TOP BUY TODAY and STRONG CANDIDATE
        var (chopItem, chopFull, chopEvo) = MakeCleanBase();
        chopFull.Indicators!.Adx14 = 12m;
        chopFull.Indicators.EntryTrap!.IsChoppyTrap = true;
        chopFull.Indicators.EntryTrap.TrapRisk = "Weak/Choppy Trap";
        var chopRec = StockDataService.BuildUnifiedRecommendation(chopItem, chopFull, null, chopEvo, 500000m, 1.0m, sizing);
        Assert.Equal("👀 WAIT PULLBACK", chopRec.ActionVerdict);
        Assert.True(chopRec.IsTrapFlagged);

        // 2. Bearish MACD on Swing -> blocked from TOP BUY TODAY
        var (macdItem, macdFull, macdEvo) = MakeCleanBase();
        macdFull.Indicators!.MacdCrossover = new MacdCrossoverInfo { State = "Bearish", IsLikelyToSustain = false };
        var macdRec = StockDataService.BuildUnifiedRecommendation(macdItem, macdFull, null, macdEvo, 500000m, 1.0m, sizing);
        Assert.NotEqual("🔥 TOP BUY TODAY", macdRec.ActionVerdict);

        // 3. OBV Distribution -> blocked from TOP BUY TODAY
        var (obvItem, obvFull, obvEvo) = MakeCleanBase();
        obvFull.Indicators!.ObvTrend = "Distribution";
        var obvRec = StockDataService.BuildUnifiedRecommendation(obvItem, obvFull, null, obvEvo, 500000m, 1.0m, sizing);
        Assert.NotEqual("🔥 TOP BUY TODAY", obvRec.ActionVerdict);

        // 4. Smart Money Accumulation Weakening -> blocked from TOP BUY TODAY
        var (smItem, smFull, smEvo) = MakeCleanBase();
        smFull.Indicators!.SmartMoney!.CurrentPhase = "Accumulation Weakening";
        var smRec = StockDataService.BuildUnifiedRecommendation(smItem, smFull, null, smEvo, 500000m, 1.0m, sizing);
        Assert.NotEqual("🔥 TOP BUY TODAY", smRec.ActionVerdict);

        // 5. Bad Financials -> blocked from TOP BUY TODAY
        var (finItem, finFull, finEvo) = MakeCleanBase();
        var badFinIntel = new StockIntelligenceReport
        {
            Symbol = "CLEAN.NS",
            RecentFinancials = new StockFinancialHealthInfo { Rating = "Bad", FinancialScore = 38 }
        };
        var finRec = StockDataService.BuildUnifiedRecommendation(finItem, finFull, null, finEvo, 500000m, 1.0m, sizing, badFinIntel);
        Assert.NotEqual("🔥 TOP BUY TODAY", finRec.ActionVerdict);
    }

    [Fact]
    public void StockUniverse_PurgesDummyPlaceholderTickers()
    {
        string dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir) && !File.Exists(Path.Combine(dir, "data", "nifty500.csv")))
        {
            dir = Directory.GetParent(dir)?.FullName ?? string.Empty;
        }
        Assert.True(File.Exists(Path.Combine(dir, "data", "nifty500.csv")), "Could not locate data/nifty500.csv from test output directory");

        var universe = StockDataService.LoadStockUniverse(dir);
        Assert.True(universe.Count >= 490);
        Assert.DoesNotContain(universe, s => s.Symbol.StartsWith("DUMMY", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(universe, s => s.Name.StartsWith("Dummy ", StringComparison.OrdinalIgnoreCase));
    }
}
