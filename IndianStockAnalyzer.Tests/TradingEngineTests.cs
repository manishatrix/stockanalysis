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
}
