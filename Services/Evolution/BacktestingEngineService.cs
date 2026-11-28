using IndianStockAnalyzer.Models;

namespace IndianStockAnalyzer.Services.Evolution;

public sealed class ExecutedSimTrade
{
    public string Symbol { get; init; } = string.Empty;
    public string SectorGroup { get; init; } = "Other";
    public DateTime EntryDate { get; init; }
    public DateTime ExitDate { get; init; }
    public int HoldingBars { get; init; }
    public double EntryPrice { get; init; }
    public double ExitPrice { get; init; }
    public double StopLoss { get; init; }
    public double RiskPerShare { get; init; }
    public double GrossReturnFraction { get; init; }
    public double NetReturnFraction { get; init; }
    public double ChargesFraction { get; init; }
    public double RMultiple { get; init; }
    public double LiquidityCapShares { get; init; }
    public MacroRegime5 EntryRegime { get; init; }
    public string ExitReason { get; init; } = string.Empty;
}

public sealed class StockBacktestOutcome
{
    public string Symbol { get; init; } = string.Empty;
    public double NetReturnPct { get; init; }
    public double CagrPct { get; init; }
    public double MaxDrawdownPct { get; init; }
    public double SharpeRatio { get; init; }
    public double ProfitFactor { get; init; }
    public int TotalTrades { get; init; }
    public int WinningTrades { get; init; }
    public double AvgDurationBars { get; init; }
    public double TotalChargesFraction { get; init; }
    public List<ExecutedSimTrade> Trades { get; init; } = new();
}

public interface IBacktestingEngineService
{
    double CalculateRoundTripChargesInr(double buyValueInr, double sellValueInr, IndianEquityChargesConfig charges);
    double EstimateRoundTripCostFraction(IndianEquityChargesConfig charges, double referenceNotionalInr = 100_000.0);
    StockBacktestOutcome SimulateSingleStock(
        PrecomputedStockData stock,
        StrategyGenome genome,
        int startIndex,
        int endIndex,
        EvolutionConfig config);
}

public class BacktestingEngineService : IBacktestingEngineService
{
    private readonly IStrategyGenomeService _genomeService;

    public BacktestingEngineService(IStrategyGenomeService genomeService)
    {
        _genomeService = genomeService;
    }

    public double CalculateRoundTripChargesInr(double buyValueInr, double sellValueInr, IndianEquityChargesConfig c)
    {
        if (buyValueInr <= 0 || sellValueInr <= 0) return 0.0;

        double buyBrok = Math.Min((double)c.BrokerageMaxFlatPerOrderInr, buyValueInr * (double)c.BrokeragePercentPerSide / 100.0);
        double sellBrok = Math.Min((double)c.BrokerageMaxFlatPerOrderInr, sellValueInr * (double)c.BrokeragePercentPerSide / 100.0);

        double turnover = buyValueInr + sellValueInr;
        double stt = turnover * ((double)c.SttPercentPerSide / 100.0);
        double exchangeTxn = turnover * ((double)c.ExchangeTxnChargePercent / 100.0);
        double sebi = turnover * ((double)c.SebiTurnoverFeePercent / 100.0);
        double stampDuty = buyValueInr * ((double)c.StampDutyBuyPercent / 100.0);
        double gst = (buyBrok + sellBrok + exchangeTxn + sebi) * ((double)c.GstOnChargesPercent / 100.0);

        return buyBrok + sellBrok + stt + exchangeTxn + sebi + stampDuty + gst;
    }

    public double EstimateRoundTripCostFraction(IndianEquityChargesConfig charges, double referenceNotionalInr = 100_000.0)
    {
        double total = CalculateRoundTripChargesInr(referenceNotionalInr, referenceNotionalInr, charges);
        return total / Math.Max(1.0, referenceNotionalInr);
    }

    public StockBacktestOutcome SimulateSingleStock(
        PrecomputedStockData s,
        StrategyGenome g,
        int startIndex,
        int endIndex,
        EvolutionConfig config)
    {
        startIndex = Math.Max(60, startIndex);
        endIndex = Math.Min(s.Count - 1, endIndex);
        if (endIndex <= startIndex + 2)
        {
            return new StockBacktestOutcome { Symbol = s.Symbol };
        }

        double slippage = (double)config.Charges.SlippagePercentPerSide / 100.0;
        double partialFrac = g.UsePartialExitAtT1 ? Math.Clamp((double)config.Charges.PartialExitFractionAtT1, 0.25, 0.75) : 0.0;
        double maxLiqFrac = (double)config.MaxLiquidityParticipationFraction;

        double equity = 100.0;
        double peak = 100.0;
        double maxDd = 0.0;
        var tradeReturns = new List<double>();
        var trades = new List<ExecutedSimTrade>();

        bool inPos = false;
        int signalIdx = -1;
        int entryIdx = -1;
        double entryFill = 0.0;
        double initialSl = 0.0;
        double activeSl = 0.0;
        double target1 = 0.0;
        double target2 = 0.0;
        double riskPerShare = 0.0;
        double remainingFraction = 1.0;
        double realizedPartialGross = 0.0;
        bool t1Hit = false;
        double liqCap = 0.0;
        MacroRegime5 entryRegime = MacroRegime5.WeakBullish;

        bool pendingSignal = false;
        int pendingSignalIdx = -1;

        for (int i = startIndex; i <= endIndex; i++)
        {
            // 1. Execute pending signal at next-bar Open + slippage (no look-ahead bias)
            if (!inPos && pendingSignal)
            {
                double nextOpen = s.Open[i];
                double avgVol = s.AvgVol20[pendingSignalIdx];
                if (nextOpen > 0 && avgVol > 0)
                {
                    double fill = nextOpen * (1.0 + slippage);
                    var (sl, t1, t2) = _genomeService.ComputeExitLevels(s, pendingSignalIdx, fill, g);
                    double slDist = fill - sl;
                    if (slDist > fill * 0.005 && slDist < fill * 0.16)
                    {
                        inPos = true;
                        signalIdx = pendingSignalIdx;
                        entryIdx = i;
                        entryFill = fill;
                        initialSl = sl;
                        activeSl = sl;
                        target1 = t1;
                        target2 = t2;
                        riskPerShare = slDist;
                        remainingFraction = 1.0;
                        realizedPartialGross = 0.0;
                        t1Hit = false;
                        liqCap = Math.Max(1.0, avgVol * maxLiqFrac);
                        entryRegime = s.RegimeByBar[pendingSignalIdx];
                    }
                }
                pendingSignal = false;
            }

            // 2. Manage open position on bar i
            if (inPos)
            {
                double? finalExitPx = null;
                string reason = string.Empty;

                // Gap down through stop loss at Open
                if (s.Open[i] <= activeSl)
                {
                    finalExitPx = Math.Max(0.05, s.Open[i] * (1.0 - slippage));
                    reason = t1Hit ? "Trailing Stop (Gap)" : "Stop Loss (Gap)";
                }
                // Conservative collision rule: Low <= SL always executes before High >= Target on same daily candle
                else if (s.Low[i] <= activeSl)
                {
                    finalExitPx = Math.Max(0.05, activeSl * (1.0 - slippage));
                    reason = t1Hit ? "Trailing Stop (Breakeven)" : "Stop Loss";
                }
                else if (s.High[i] >= target2)
                {
                    finalExitPx = target2 * (1.0 - slippage);
                    reason = "Target 2";
                }
                else
                {
                    if (t1Hit && g.TargetMethod == TargetMethodology.TrailingTrendRunner)
                    {
                        activeSl = Math.Max(activeSl, s.Ema20[i] * 0.992);
                    }

                    if (!t1Hit && s.High[i] >= target1)
                    {
                        t1Hit = true;
                        if (partialFrac > 0)
                        {
                            double t1Exit = target1 * (1.0 - slippage);
                            realizedPartialGross += partialFrac * ((t1Exit - entryFill) / entryFill);
                            remainingFraction = 1.0 - partialFrac;
                        }
                        if (g.TrailToBreakevenOnT1)
                        {
                            activeSl = Math.Max(activeSl, entryFill * 1.001);
                        }
                    }

                    int barsHeld = i - entryIdx;
                    bool forceTimeExit = i == endIndex ||
                                         (barsHeld >= g.MaxHoldingBars && (!t1Hit || s.Close[i] < s.Ema20[i])) ||
                                         barsHeld >= g.MaxHoldingBars * 2;
                    if (forceTimeExit)
                    {
                        finalExitPx = Math.Max(0.05, s.Close[i] * (1.0 - slippage));
                        reason = i == endIndex ? "End of Window" : (t1Hit ? "Trailing Trend Exit" : "Time Horizon Exit");
                    }
                }

                if (finalExitPx.HasValue)
                {
                    double remGross = remainingFraction * ((finalExitPx.Value - entryFill) / entryFill);
                    double totalGrossFrac = realizedPartialGross + remGross;
                    double refNotional = 100_000.0;
                    double sellNotional = refNotional * (1.0 + totalGrossFrac);
                    double chargesInr = CalculateRoundTripChargesInr(refNotional, Math.Max(1.0, sellNotional), config.Charges);
                    double chargesFrac = chargesInr / refNotional;
                    double netFrac = totalGrossFrac - chargesFrac;

                    double weightedExitPx = entryFill * (1.0 + totalGrossFrac);
                    double rMult = riskPerShare > 0 ? (weightedExitPx - entryFill) / riskPerShare : 0.0;

                    equity *= Math.Max(0.05, 1.0 + netFrac);
                    if (equity > peak) peak = equity;
                    double dd = peak > 0 ? (peak - equity) / peak * 100.0 : 0.0;
                    if (dd > maxDd) maxDd = dd;

                    tradeReturns.Add(netFrac);
                    trades.Add(new ExecutedSimTrade
                    {
                        Symbol = s.Symbol,
                        SectorGroup = s.SectorGroup,
                        EntryDate = s.Dates[entryIdx],
                        ExitDate = s.Dates[i],
                        HoldingBars = Math.Max(1, i - entryIdx),
                        EntryPrice = Math.Round(entryFill, 2),
                        ExitPrice = Math.Round(weightedExitPx, 2),
                        StopLoss = Math.Round(initialSl, 2),
                        RiskPerShare = Math.Round(riskPerShare, 2),
                        GrossReturnFraction = totalGrossFrac,
                        NetReturnFraction = netFrac,
                        ChargesFraction = chargesFrac,
                        RMultiple = Math.Round(rMult, 2),
                        LiquidityCapShares = liqCap,
                        EntryRegime = entryRegime,
                        ExitReason = reason
                    });

                    inPos = false;
                }
            }

            // 3. Evaluate close of bar i for next-bar entry
            if (!inPos && i < endIndex && _genomeService.ShouldEnter(s, i, g))
            {
                pendingSignal = true;
                pendingSignalIdx = i;
            }
        }

        double years = Math.Max(0.1, (s.Dates[endIndex] - s.Dates[startIndex]).TotalDays / 365.25);
        double netRetPct = equity - 100.0;
        double cagrPct = equity > 0 ? (Math.Pow(equity / 100.0, 1.0 / years) - 1.0) * 100.0 : -100.0;

        double grossWin = tradeReturns.Where(r => r > 0).Sum();
        double grossLoss = Math.Abs(tradeReturns.Where(r => r <= 0).Sum());
        double pf = grossLoss > 0 ? grossWin / grossLoss : (grossWin > 0 ? 5.0 : 0.0);

        double sharpe = 0.0;
        if (tradeReturns.Count >= 3)
        {
            double mean = tradeReturns.Average();
            double std = Math.Sqrt(tradeReturns.Sum(r => Math.Pow(r - mean, 2)) / tradeReturns.Count);
            if (std > 1e-6)
            {
                double tradesPerYear = tradeReturns.Count / years;
                sharpe = (mean / std) * Math.Sqrt(Math.Max(1.0, tradesPerYear));
            }
        }

        return new StockBacktestOutcome
        {
            Symbol = s.Symbol,
            NetReturnPct = netRetPct,
            CagrPct = Math.Clamp(cagrPct, -99.0, 500.0),
            MaxDrawdownPct = maxDd,
            SharpeRatio = Math.Clamp(sharpe, -10.0, 10.0),
            ProfitFactor = Math.Min(25.0, pf),
            TotalTrades = trades.Count,
            WinningTrades = trades.Count(t => t.NetReturnFraction > 0),
            AvgDurationBars = trades.Count > 0 ? trades.Average(t => t.HoldingBars) : 0.0,
            TotalChargesFraction = trades.Sum(t => t.ChargesFraction),
            Trades = trades
        };
    }
}
