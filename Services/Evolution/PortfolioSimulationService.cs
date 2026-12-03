using IndianStockAnalyzer.Models;

namespace IndianStockAnalyzer.Services.Evolution;

public interface IPortfolioSimulationService
{
    StrategyPerformanceMetrics SimulateUniversePortfolio(
        IReadOnlyList<StockBacktestOutcome> stockOutcomes,
        EvolutionConfig config,
        DateTime windowStart,
        DateTime windowEnd,
        int complexityScore,
        bool includePortfolioCurve = true);
}

/// <summary>
/// Simulates a realistic capital-weighted equity portfolio across the Nifty 500 trade stream
/// enforcing InitialCapital, RiskPerTradePercent, MaxSimultaneousPositions, and liquidity share caps,
/// alongside equal-weighted universe breadth & consistency metrics.
/// </summary>
public class PortfolioSimulationService : IPortfolioSimulationService
{
    private readonly IBacktestingEngineService _backtestingEngine;

    public PortfolioSimulationService(IBacktestingEngineService backtestingEngine)
    {
        _backtestingEngine = backtestingEngine;
    }

    public StrategyPerformanceMetrics SimulateUniversePortfolio(
        IReadOnlyList<StockBacktestOutcome> stockOutcomes,
        EvolutionConfig config,
        DateTime windowStart,
        DateTime windowEnd,
        int complexityScore,
        bool includePortfolioCurve = true)
    {
        int totalStocks = stockOutcomes.Count;
        var withTrades = stockOutcomes.Where(s => s.TotalTrades > 0).ToList();
        var allTrades = stockOutcomes.SelectMany(s => s.Trades).ToList();

        var metrics = new StrategyPerformanceMetrics
        {
            StocksEvaluated = totalStocks,
            StocksWithTrades = withTrades.Count,
            PositiveStocksCount = withTrades.Count(s => s.NetReturnPct > 0),
            PositiveStocksBreadthPercent = totalStocks > 0
                ? Math.Round((decimal)withTrades.Count(s => s.NetReturnPct > 0) / totalStocks * 100m, 1)
                : 0m,
            TotalTrades = allTrades.Count,
            WinningTrades = allTrades.Count(t => t.NetReturnFraction > 0),
            LosingTrades = allTrades.Count(t => t.NetReturnFraction <= 0)
        };

        if (allTrades.Count == 0)
        {
            return metrics;
        }

        metrics.WinRatePercent = Math.Round((decimal)metrics.WinningTrades / allTrades.Count * 100m, 1);
        metrics.EqualWeightedMeanReturnPercent = Math.Round((decimal)stockOutcomes.Average(s => s.NetReturnPct), 2);
        metrics.EqualWeightedMedianReturnPercent = Math.Round((decimal)Median(stockOutcomes.Select(s => s.NetReturnPct).ToList()), 2);
        metrics.AvgTradeExpectancyPercent = Math.Round((decimal)(allTrades.Average(t => t.NetReturnFraction) * 100.0), 2);
        metrics.AvgTradeExpectancyR = Math.Round((decimal)allTrades.Average(t => t.RMultiple), 2);
        metrics.AvgHoldingBars = Math.Round((decimal)allTrades.Average(t => t.HoldingBars), 1);

        double grossWin = allTrades.Where(t => t.NetReturnFraction > 0).Sum(t => t.NetReturnFraction);
        double grossLoss = Math.Abs(allTrades.Where(t => t.NetReturnFraction <= 0).Sum(t => t.NetReturnFraction));
        double pf = grossLoss > 0 ? grossWin / grossLoss : (grossWin > 0 ? 5.0 : 0.0);
        metrics.ProfitFactor = Math.Round((decimal)Math.Min(25.0, pf), 2);

        // Regime breakdown & consistency
        var regimeReturns = new Dictionary<string, decimal>();
        foreach (MacroRegime5 reg in Enum.GetValues<MacroRegime5>())
        {
            var rTrades = allTrades.Where(t => t.EntryRegime == reg).ToList();
            if (rTrades.Count > 0)
            {
                regimeReturns[reg.ToString()] = Math.Round((decimal)(rTrades.Average(t => t.NetReturnFraction) * 100.0), 2);
            }
        }
        metrics.ReturnByRegime = regimeReturns;
        int positiveRegimes = regimeReturns.Values.Count(v => v > 0);
        metrics.RegimeConsistencyScore = regimeReturns.Count > 0
            ? Math.Round((decimal)positiveRegimes / regimeReturns.Count * 100m, 1)
            : 50m;

        // Capital-weighted portfolio simulation (chronological event queue)
        double capital = (double)Math.Max(10_000m, config.InitialCapital);
        double initialCapital = capital;
        double riskFraction = (double)Math.Clamp(config.RiskPerTradePercent, 0.2m, 5m) / 100.0;
        int maxSlots = Math.Max(1, config.MaxSimultaneousPositions);

        // Full chronological portfolio simulation with open-slot concurrency, sector cap, regime scaling & capital budget
        var orderedCandidates = allTrades.OrderBy(t => t.EntryDate).ThenBy(t => t.Symbol).ToList();
        var activePositions = new List<(ExecutedSimTrade Trade, int Qty, double BuyValue)>();
        double cash = initialCapital;
        double peakEq = initialCapital;
        double maxPortfolioDd = 0.0;
        double totalCharges = 0.0;
        double turnoverSum = 0.0;
        var periodReturns = new List<double>();
        double prevEq = initialCapital;

        var allEventDates = orderedCandidates.SelectMany(t => new[] { t.EntryDate, t.ExitDate }).Distinct().OrderBy(d => d).ToList();
        int tradeCursor = 0;

        foreach (var dt in allEventDates)
        {
            // Close positions exiting on dt
            for (int p = activePositions.Count - 1; p >= 0; p--)
            {
                var pos = activePositions[p];
                if (pos.Trade.ExitDate <= dt)
                {
                    double sellVal = pos.Qty * pos.Trade.ExitPrice;
                    double charges = _backtestingEngine.CalculateRoundTripChargesInr(pos.BuyValue, sellVal, config.Charges);
                    cash += sellVal - charges;
                    totalCharges += charges;
                    turnoverSum += pos.BuyValue + sellVal;
                    activePositions.RemoveAt(p);
                }
            }

            // Open new trades starting on dt while regime-scaled slots, sector concentration cap & cash permit
            while (tradeCursor < orderedCandidates.Count && orderedCandidates[tradeCursor].EntryDate <= dt)
            {
                var tr = orderedCandidates[tradeCursor++];
                if (tr.EntryDate < dt) continue;

                double regimeScale = config.EnableRegimeExposureScaling
                    ? tr.EntryRegime switch
                    {
                        MacroRegime5.StrongBullish => 1.0,
                        MacroRegime5.WeakBullish => 0.85,
                        MacroRegime5.Sideways => 0.55,
                        MacroRegime5.WeakBearish => 0.30,
                        MacroRegime5.StrongBearish => 0.15,
                        _ => 0.75
                    }
                    : 1.0;

                int effectiveMaxSlots = Math.Max(1, (int)Math.Round(maxSlots * regimeScale));
                if (activePositions.Count >= effectiveMaxSlots) continue;

                double totalEq = cash + activePositions.Sum(p => p.BuyValue);
                double sectorUsed = activePositions
                    .Where(p => string.Equals(p.Trade.SectorGroup, tr.SectorGroup, StringComparison.OrdinalIgnoreCase))
                    .Sum(p => p.BuyValue);
                double sectorRemaining = Math.Max(0.0, totalEq * (double)config.MaxSectorExposureFraction - sectorUsed);

                double riskBudget = totalEq * riskFraction * regimeScale;
                int riskQty = tr.RiskPerShare > 0 ? (int)Math.Floor(riskBudget / tr.RiskPerShare) : 0;
                int slotQty = (int)Math.Floor((totalEq / maxSlots) / Math.Max(1.0, tr.EntryPrice));
                int sectorQty = (int)Math.Floor(sectorRemaining / Math.Max(1.0, tr.EntryPrice));
                int cashQty = (int)Math.Floor((cash * 0.98) / Math.Max(1.0, tr.EntryPrice));
                int liqQty = (int)Math.Floor(tr.LiquidityCapShares);
                int qty = Math.Min(riskQty, Math.Min(slotQty, Math.Min(sectorQty, Math.Min(cashQty, liqQty))));
                if (qty <= 0) continue;

                double buyVal = qty * tr.EntryPrice;
                cash -= buyVal;
                activePositions.Add((tr, qty, buyVal));
            }

            double markEq = cash + activePositions.Sum(p => p.BuyValue);
            if (markEq > peakEq) peakEq = markEq;
            double dd = peakEq > 0 ? (peakEq - markEq) / peakEq * 100.0 : 0.0;
            if (dd > maxPortfolioDd) maxPortfolioDd = dd;

            if (prevEq > 0)
            {
                periodReturns.Add((markEq - prevEq) / prevEq);
            }
            prevEq = markEq;
        }

        // Settle any remaining active positions at end
        foreach (var pos in activePositions)
        {
            double sellVal = pos.Qty * pos.Trade.ExitPrice;
            double charges = _backtestingEngine.CalculateRoundTripChargesInr(pos.BuyValue, sellVal, config.Charges);
            cash += sellVal - charges;
            totalCharges += charges;
            turnoverSum += pos.BuyValue + sellVal;
        }

        double years = Math.Max(0.25, (windowEnd - windowStart).TotalDays / 365.25);
        double periodsPerYear = periodReturns.Count / years;
        PopulatePortfolioMetrics(metrics, initialCapital, cash, maxPortfolioDd, totalCharges, turnoverSum, periodReturns, windowStart, windowEnd, Math.Max(12.0, periodsPerYear));
        return metrics;
    }

    private static void PopulatePortfolioMetrics(
        StrategyPerformanceMetrics metrics,
        double initialCapital,
        double finalCapital,
        double maxDdPct,
        double totalCharges,
        double totalTurnover,
        List<double> periodReturns,
        DateTime windowStart,
        DateTime windowEnd,
        double annualizationFactor)
    {
        double years = Math.Max(0.25, (windowEnd - windowStart).TotalDays / 365.25);
        double totalRetPct = (finalCapital - initialCapital) / initialCapital * 100.0;
        double cagrPct = finalCapital > 0 ? (Math.Pow(finalCapital / initialCapital, 1.0 / years) - 1.0) * 100.0 : -99.0;

        double sharpe = 0.0;
        double sortino = 0.0;
        if (periodReturns.Count >= 4)
        {
            // Era-aware Indian 10Y G-Sec risk-free rate (Section 5 of Nifty 500 GA writeup)
            int midYear = windowStart.AddDays((windowEnd - windowStart).TotalDays / 2.0).Year;
            double annualRf = midYear <= 2014 ? 0.075 : midYear <= 2019 ? 0.0675 : midYear <= 2021 ? 0.055 : 0.070;
            double rfPerPeriod = annualRf / Math.Max(1.0, annualizationFactor);
            var excess = periodReturns.Select(r => r - rfPerPeriod).ToList();
            double meanEx = excess.Average();
            double stdAll = Math.Sqrt(excess.Sum(e => e * e) / excess.Count);
            var downside = excess.Where(e => e < 0).ToList();
            double stdDown = downside.Count > 0 ? Math.Sqrt(downside.Sum(e => e * e) / excess.Count) : 0.0;

            if (stdAll > 1e-7) sharpe = (meanEx / stdAll) * Math.Sqrt(annualizationFactor);
            if (stdDown > 1e-7) sortino = (meanEx / stdDown) * Math.Sqrt(annualizationFactor);
            else if (meanEx > 0) sortino = sharpe * 1.35;
        }

        metrics.PortfolioTotalReturnPercent = Math.Round((decimal)totalRetPct, 2);
        metrics.PortfolioCagrPercent = Math.Round((decimal)Math.Clamp(cagrPct, -99.0, 250.0), 2);
        metrics.PortfolioSharpeRatio = Math.Round((decimal)Math.Clamp(sharpe, -8.0, 8.0), 2);
        metrics.PortfolioSortinoRatio = Math.Round((decimal)Math.Clamp(sortino, -10.0, 12.0), 2);
        metrics.PortfolioMaxDrawdownPercent = Math.Round((decimal)maxDdPct, 2);
        metrics.TotalChargesAndSlippageInr = Math.Round((decimal)totalCharges, 2);
        metrics.TurnoverRatio = Math.Round((decimal)((totalTurnover / Math.Max(1.0, initialCapital)) / years), 2);
    }

    private static double Median(List<double> values)
    {
        if (values.Count == 0) return 0.0;
        var sorted = values.OrderBy(v => v).ToList();
        int mid = sorted.Count / 2;
        return sorted.Count % 2 == 0 ? (sorted[mid - 1] + sorted[mid]) / 2.0 : sorted[mid];
    }
}
