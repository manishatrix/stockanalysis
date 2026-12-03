using IndianStockAnalyzer.Models;

namespace IndianStockAnalyzer.Services;

public class BacktestService : IBacktestService
{
    private readonly IMarketDataProvider _marketDataProvider;
    private readonly ITechnicalAnalysisService _taService;
    private readonly IPositionSizingService _positionSizingService;
    private readonly ILocalHistoricalDataStore? _localStore;
    private readonly ILogger<BacktestService> _logger;

    public BacktestService(
        IMarketDataProvider marketDataProvider,
        ITechnicalAnalysisService taService,
        IPositionSizingService positionSizingService,
        ILogger<BacktestService> logger,
        ILocalHistoricalDataStore? localStore = null)
    {
        _marketDataProvider = marketDataProvider;
        _taService = taService;
        _positionSizingService = positionSizingService;
        _logger = logger;
        _localStore = localStore;
    }

    public async Task<BacktestResult> RunBacktestAsync(BacktestRequest request, CancellationToken ct = default)
    {
        string symbol = NormalizeSymbol(request.Symbol);
        string range = string.IsNullOrWhiteSpace(request.Range) ? "2y" : request.Range.Trim().ToLowerInvariant();
        request.Symbol = symbol;
        request.Range = range;

        List<StockQuote> stockQuotes;
        if (_localStore != null)
        {
            var (localQuotes, _, _, _) = await _localStore.GetOrSyncHistoryAsync(symbol, range, forceDeltaSync: false, ct);
            stockQuotes = localQuotes.Count >= 40
                ? localQuotes
                : (await _marketDataProvider.FetchChartAsync(symbol, range, includeExtendedData: false, ct)).DailyQuotes;
        }
        else
        {
            stockQuotes = (await _marketDataProvider.FetchChartAsync(symbol, range, includeExtendedData: false, ct)).DailyQuotes;
        }

        List<StockQuote>? benchmarkQuotes = null;
        if (request.UseDynamicRegime)
        {
            try
            {
                if (_localStore != null)
                {
                    var (benchLocal, _, _, _) = await _localStore.GetOrSyncHistoryAsync("^NSEI", range, forceDeltaSync: false, ct);
                    benchmarkQuotes = benchLocal.Count >= 40
                        ? benchLocal
                        : (await _marketDataProvider.FetchChartAsync("^NSEI", range, includeExtendedData: false, ct)).DailyQuotes;
                }
                else
                {
                    var niftyChart = await _marketDataProvider.FetchChartAsync("^NSEI", range, includeExtendedData: false, ct);
                    benchmarkQuotes = niftyChart.DailyQuotes;
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Could not fetch ^NSEI history for dynamic regime backtesting; defaulting to strong_bullish.");
            }
        }

        return SimulateStrategy(stockQuotes, benchmarkQuotes, request);
    }

    public BacktestResult SimulateStrategy(List<StockQuote> stockQuotes, List<StockQuote>? benchmarkQuotes, BacktestRequest request)
    {
        var quotes = stockQuotes?
            .OrderBy(q => q.Date)
            .GroupBy(q => q.Date.Date)
            .Select(g => g.Last())
            .ToList() ?? new List<StockQuote>();

        string strategy = (request.Strategy ?? "swing").Trim().ToLowerInvariant() == "positional" ? "positional" : "swing";
        decimal initialCapital = request.InitialCapital > 0 ? request.InitialCapital : 500000m;
        decimal riskPct = Math.Clamp(request.RiskPerTradePercent, 0.25m, 5m);
        decimal costPct = Math.Clamp(request.BrokerageAndTaxesPercent, 0m, 2m) / 100m; // round-trip cost %
        decimal slippagePct = Math.Clamp(request.SlippagePercent, 0m, 1m) / 100m;     // per side
        int minScore = Math.Clamp(request.MinQualityScore, 0, 95);
        int maxHoldingBars = strategy == "positional" ? 40 : 15;
        int warmupBars = Math.Min(60, Math.Max(25, quotes.Count / 4));

        var result = new BacktestResult
        {
            Symbol = request.Symbol,
            Strategy = strategy,
            Range = request.Range,
            InitialCapital = initialCapital,
            FinalCapital = initialCapital,
            BarsEvaluated = quotes.Count,
            StartDate = quotes.Count > 0 ? quotes[0].Date.ToString("yyyy-MM-dd") : string.Empty,
            EndDate = quotes.Count > 0 ? quotes[^1].Date.ToString("yyyy-MM-dd") : string.Empty,
            MethodologyNotes = new List<string>
            {
                "No look-ahead bias: indicators & trade signals on bar i use strictly quotes[0..i]; entries fill on bar i+1 Open + slippage.",
                "Conservative intraday tie-breaker: if a bar's Low <= StopLoss AND High >= Target, Stop Loss executes first.",
                $"Costs applied: {request.BrokerageAndTaxesPercent:N2}% round-trip brokerage/taxes + {request.SlippagePercent:N2}% slippage per side.",
                $"Survivorship bias note: single-symbol or current-constituent tests reflect today's listed universe."
            }
        };

        if (quotes.Count < warmupBars + 5)
        {
            result.MethodologyNotes.Add("Insufficient historical bars (< 30) to run simulation.");
            return result;
        }

        // Pre-index benchmark closes by date for O(1) lookup without look-ahead
        var benchByDate = benchmarkQuotes?
            .OrderBy(b => b.Date)
            .GroupBy(b => b.Date.Date)
            .Select(g => g.Last())
            .ToList();

        decimal cashEquity = initialCapital;
        decimal peakEquity = initialCapital;
        decimal maxDrawdownPct = 0m;
        decimal maxDrawdownAmt = 0m;

        var trades = new List<BacktestTrade>();
        var equityCurve = new List<BacktestEquityPoint>();

        bool inPosition = false;
        int entryIndex = 0;
        decimal entryPrice = 0m;
        decimal stopLoss = 0m;
        decimal activeStop = 0m;
        decimal target1 = 0m;
        decimal target2 = 0m;
        decimal initialRiskPerShare = 0m;
        int qty = 0;
        bool target1Reached = false;
        string entryRegime = "strong_bullish";
        int entryQuality = 0;

        // Pending signal generated on close[i] to fill on open[i+1]
        TradeSignal? pendingSignal = null;
        string pendingRegime = "strong_bullish";

        for (int i = warmupBars; i < quotes.Count; i++)
        {
            var bar = quotes[i];

            // 1. Execute pending entry on today's Open (strictly avoiding look-ahead bias)
            if (!inPosition && pendingSignal != null)
            {
                decimal fillEntry = Math.Round(bar.Open * (1m + slippagePct), 2);
                decimal slDist = fillEntry - pendingSignal.StopLoss;
                if (slDist > 0m && fillEntry <= pendingSignal.EntryZone.NoChasePrice * 1.02m)
                {
                    var sizing = _positionSizingService.Calculate(new PositionSizingRequest
                    {
                        Capital = cashEquity,
                        RiskPerTradePercent = riskPct,
                        MaxPortfolioExposurePercent = 100m,
                        MaxSectorExposurePercent = 100m,
                        MaxConcurrentPositions = 1,
                        EntryPrice = fillEntry,
                        StopLossPrice = pendingSignal.StopLoss
                    });

                    if (sizing.RecommendedQuantity > 0)
                    {
                        inPosition = true;
                        entryIndex = i;
                        entryPrice = fillEntry;
                        stopLoss = pendingSignal.StopLoss;
                        activeStop = stopLoss;
                        target1 = Math.Max(pendingSignal.Target1, fillEntry * 1.02m);
                        target2 = Math.Max(pendingSignal.Target2, target1 * 1.02m);
                        initialRiskPerShare = fillEntry - stopLoss;
                        qty = sizing.RecommendedQuantity;
                        target1Reached = false;
                        entryRegime = pendingRegime;
                        entryQuality = pendingSignal.QualityScore.TotalScore;
                    }
                }
                pendingSignal = null;
            }

            // 2. Manage open position on bar i
            if (inPosition)
            {
                decimal? exitPrice = null;
                string exitReason = string.Empty;

                // Gap down below active stop at Open
                if (bar.Open <= activeStop)
                {
                    exitPrice = Math.Round(bar.Open * (1m - slippagePct), 2);
                    exitReason = target1Reached ? "Target 1 + Breakeven Trail (Gap)" : "Stop Loss (Gap)";
                }
                // Conservative stop-first rule if Low touches Stop Loss (even if High also touches Target)
                else if (bar.Low <= activeStop)
                {
                    exitPrice = Math.Round(activeStop * (1m - slippagePct), 2);
                    exitReason = target1Reached ? "Target 1 + Breakeven Trail" : "Stop Loss";
                }
                else if (bar.High >= target2)
                {
                    exitPrice = Math.Round(target2 * (1m - slippagePct), 2);
                    exitReason = "Target 2";
                }
                else
                {
                    if (!target1Reached && bar.High >= target1)
                    {
                        target1Reached = true;
                        activeStop = entryPrice; // Move stop to breakeven
                    }

                    if (i - entryIndex >= maxHoldingBars || i == quotes.Count - 1)
                    {
                        exitPrice = Math.Round(bar.Close * (1m - slippagePct), 2);
                        exitReason = i == quotes.Count - 1 ? "End of Test Close" : "Time Horizon Exit";
                    }
                }

                if (exitPrice.HasValue)
                {
                    decimal grossPnl = (exitPrice.Value - entryPrice) * qty;
                    decimal notional = (entryPrice + exitPrice.Value) * qty * 0.5m;
                    decimal txCosts = Math.Round(notional * costPct, 2);
                    decimal slippageCost = Math.Round(((entryPrice / (1m + slippagePct)) * slippagePct + (exitPrice.Value / Math.Max(0.01m, 1m - slippagePct)) * slippagePct) * qty, 2);
                    decimal netPnl = Math.Round(grossPnl - txCosts, 2);

                    cashEquity = Math.Max(1000m, cashEquity + netPnl);
                    decimal posCost = entryPrice * qty;
                    decimal retPct = posCost > 0 ? Math.Round((netPnl / posCost) * 100m, 2) : 0m;
                    decimal rMultiple = initialRiskPerShare > 0
                        ? Math.Round((exitPrice.Value - entryPrice) / initialRiskPerShare, 2)
                        : 0m;

                    trades.Add(new BacktestTrade
                    {
                        TradeNumber = trades.Count + 1,
                        EntryDate = quotes[entryIndex].Date.ToString("yyyy-MM-dd"),
                        ExitDate = bar.Date.ToString("yyyy-MM-dd"),
                        HoldingDays = Math.Max(1, i - entryIndex),
                        EntryPrice = entryPrice,
                        ExitPrice = exitPrice.Value,
                        StopLoss = stopLoss,
                        Target1 = target1,
                        Target2 = target2,
                        Quantity = qty,
                        ExitReason = exitReason,
                        MarketRegime = entryRegime,
                        EntryQualityScore = entryQuality,
                        GrossPnl = Math.Round(grossPnl, 2),
                        CostsAndSlippage = Math.Round(txCosts + slippageCost, 2),
                        NetPnl = netPnl,
                        ReturnPercent = retPct,
                        RMultiple = rMultiple
                    });

                    inPosition = false;
                }
            }

            // Mark-to-market equity & drawdown
            decimal markToMarket = inPosition ? cashEquity + ((bar.Close - entryPrice) * qty) : cashEquity;
            if (markToMarket > peakEquity) peakEquity = markToMarket;
            decimal ddAmt = peakEquity - markToMarket;
            decimal ddPct = peakEquity > 0 ? (ddAmt / peakEquity) * 100m : 0m;
            if (ddPct > maxDrawdownPct)
            {
                maxDrawdownPct = ddPct;
                maxDrawdownAmt = ddAmt;
            }

            if (i % 2 == 0 || i == quotes.Count - 1)
            {
                equityCurve.Add(new BacktestEquityPoint
                {
                    Date = bar.Date.ToString("yyyy-MM-dd"),
                    Equity = Math.Round(markToMarket, 2),
                    DrawdownPercent = Math.Round(ddPct, 2)
                });
            }

            // 3. Evaluate close[i] for NEXT bar entry (only if flat and not on last bar)
            if (!inPosition && i < quotes.Count - 1)
            {
                var historySlice = quotes.GetRange(0, i + 1);
                decimal high52 = historySlice.Skip(Math.Max(0, historySlice.Count - 252)).Max(q => q.High);
                decimal low52 = historySlice.Skip(Math.Max(0, historySlice.Count - 252)).Min(q => q.Low);
                string regime = DetermineHistoricalRegime(benchByDate, bar.Date);

                var ind = _taService.CalculateIndicators(historySlice, bar.Close, bar.Volume, high52, low52);
                var sig = strategy == "positional"
                    ? _taService.GeneratePositionalSignal(historySlice, ind, bar.Close, high52, low52, regime)
                    : _taService.GenerateSwingSignal(historySlice, ind, bar.Close, high52, low52, regime);

                bool isBuyAction = (sig.Action.Contains("BUY") || sig.Action.Contains("ACCUMULATE")) &&
                                   !sig.Action.Contains("AVOID") &&
                                   !sig.Action.Contains("SELL");

                if (isBuyAction && sig.QualityScore.TotalScore >= minScore)
                {
                    pendingSignal = sig;
                    pendingRegime = regime;
                }
            }
        }

        // Aggregate summary statistics
        result.FinalCapital = Math.Round(cashEquity, 2);
        result.TotalNetPnl = Math.Round(cashEquity - initialCapital, 2);
        result.TotalReturnPercent = Math.Round(((cashEquity - initialCapital) / initialCapital) * 100m, 2);
        result.TotalCostsAndSlippage = Math.Round(trades.Sum(t => t.CostsAndSlippage), 2);
        result.TotalTrades = trades.Count;
        result.WinningTrades = trades.Count(t => t.NetPnl > 0);
        result.LosingTrades = trades.Count(t => t.NetPnl <= 0);
        result.WinRatePercent = trades.Count > 0 ? Math.Round((decimal)result.WinningTrades / trades.Count * 100m, 1) : 0m;

        var wins = trades.Where(t => t.NetPnl > 0).ToList();
        var losses = trades.Where(t => t.NetPnl <= 0).ToList();
        result.AvgWinPercent = wins.Count > 0 ? Math.Round(wins.Average(t => t.ReturnPercent), 2) : 0m;
        result.AvgLossPercent = losses.Count > 0 ? Math.Round(losses.Average(t => t.ReturnPercent), 2) : 0m;
        result.AvgPnlPerTrade = trades.Count > 0 ? Math.Round(trades.Average(t => t.NetPnl), 2) : 0m;
        result.MaxDrawdownPercent = Math.Round(maxDrawdownPct, 2);
        result.MaxDrawdownAmount = Math.Round(maxDrawdownAmt, 2);

        decimal grossProfitSum = wins.Sum(t => t.NetPnl);
        decimal grossLossSum = Math.Abs(losses.Sum(t => t.NetPnl));
        result.ProfitFactor = grossLossSum > 0 ? Math.Round(grossProfitSum / grossLossSum, 2) : (grossProfitSum > 0 ? 99m : 0m);
        result.ExpectancyR = trades.Count > 0 ? Math.Round(trades.Average(t => t.RMultiple), 2) : 0m;
        result.ExpectancyPercent = trades.Count > 0 ? Math.Round(trades.Average(t => t.ReturnPercent), 2) : 0m;
        result.AvgHoldingDays = trades.Count > 0 ? Math.Round((decimal)trades.Average(t => t.HoldingDays), 1) : 0m;

        result.PerformanceByRegime = trades
            .GroupBy(t => t.MarketRegime)
            .Select(g => new BacktestRegimePerformance
            {
                Regime = g.Key,
                TradeCount = g.Count(),
                WinCount = g.Count(t => t.NetPnl > 0),
                WinRatePercent = Math.Round((decimal)g.Count(t => t.NetPnl > 0) / g.Count() * 100m, 1),
                NetPnl = Math.Round(g.Sum(t => t.NetPnl), 2),
                AvgReturnPercent = Math.Round(g.Average(t => t.ReturnPercent), 2),
                ExpectancyR = Math.Round(g.Average(t => t.RMultiple), 2)
            })
            .OrderByDescending(r => r.TradeCount)
            .ToList();

        result.RiskRewardDistribution = new List<BacktestRiskRewardBucket>
        {
            new() { Label = "< -1R", Count = trades.Count(t => t.RMultiple < -1.0m) },
            new() { Label = "-1R to 0R", Count = trades.Count(t => t.RMultiple >= -1.0m && t.RMultiple <= 0m) },
            new() { Label = "0R to +1R", Count = trades.Count(t => t.RMultiple > 0m && t.RMultiple <= 1.0m) },
            new() { Label = "+1R to +2R", Count = trades.Count(t => t.RMultiple > 1.0m && t.RMultiple <= 2.0m) },
            new() { Label = "> +2R", Count = trades.Count(t => t.RMultiple > 2.0m) }
        };

        result.EquityCurve = equityCurve;
        result.Trades = trades;
        return result;
    }

    private static string DetermineHistoricalRegime(List<StockQuote>? benchQuotes, DateTime asOfDate)
    {
        if (benchQuotes == null || benchQuotes.Count < 60) return "strong_bullish";
        var slice = benchQuotes.Where(b => b.Date.Date <= asOfDate.Date).ToList();
        if (slice.Count < 60) return "strong_bullish";

        var closes = slice.Select(q => q.Close).ToList();
        decimal price = closes[^1];
        decimal ema50 = QuickEma(closes, 50);
        decimal ema200 = closes.Count >= 200 ? QuickEma(closes, 200) : QuickEma(closes, Math.Min(100, closes.Count));
        decimal high52 = slice.Skip(Math.Max(0, slice.Count - 252)).Max(q => q.High);
        decimal dist52 = high52 > 0 ? ((high52 - price) / high52) * 100m : 5m;

        if (price > ema50 && ema50 > ema200 && dist52 <= 8m) return "strong_bullish";
        if (price > ema200 && (price > ema50 || ema50 > ema200)) return "weak_bullish";
        if (price < ema50 && price < ema200) return "bearish";
        return "sideways";
    }

    private static decimal QuickEma(List<decimal> values, int period)
    {
        if (values.Count < period) return values.LastOrDefault();
        decimal k = 2.0m / (period + 1.0m);
        decimal ema = values.Take(period).Average();
        for (int i = period; i < values.Count; i++)
        {
            ema = (values[i] - ema) * k + ema;
        }
        return ema;
    }

    private static string NormalizeSymbol(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return "RELIANCE.NS";
        string clean = input.Trim().ToUpperInvariant();
        if (clean.StartsWith("^") || clean.Contains('.')) return clean;
        return $"{clean}.NS";
    }
}
