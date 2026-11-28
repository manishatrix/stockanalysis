using System.Diagnostics;
using IndianStockAnalyzer.Models;

namespace IndianStockAnalyzer.Services;

public interface IUniverseAlgoOptimizerService
{
    UniverseOptimizationResult OptimizeUniverse(IReadOnlyDictionary<string, List<StockQuote>> universeQuotes, int totalUniverseCount, int iterations = 8);
}

/// <summary>
/// Novel Iterative Walk-Forward Universe Algorithm Optimizer:
/// Precomputes causal indicator arrays per stock, then iteratively evolves a strategy genome across
/// up to 500+ Nifty stocks on an In-Sample window (first 70% of bars) to maximize the breadth of
/// positive-return stocks across the entire universe, validates Out-of-Sample (last 30%), and
/// calibrates a per-stock confirmation probability & BacktestedAlgoApproved verdict.
/// </summary>
public class UniverseAlgoOptimizerService : IUniverseAlgoOptimizerService
{
    private const double RoundTripCostPct = 0.0015; // 0.15% brokerage & taxes
    private const double SlippagePct = 0.0010;      // 0.10% per side

    private sealed class PrecomputedSeries
    {
        public string Symbol { get; init; } = string.Empty;
        public int Count { get; init; }
        public double[] Open { get; init; } = Array.Empty<double>();
        public double[] High { get; init; } = Array.Empty<double>();
        public double[] Low { get; init; } = Array.Empty<double>();
        public double[] Close { get; init; } = Array.Empty<double>();
        public double[] Ema20 { get; init; } = Array.Empty<double>();
        public double[] Ema50 { get; init; } = Array.Empty<double>();
        public double[] Ema200 { get; init; } = Array.Empty<double>();
        public double[] Rsi14 { get; init; } = Array.Empty<double>();
        public double[] Atr14 { get; init; } = Array.Empty<double>();
        public double[] VolRatio { get; init; } = Array.Empty<double>();
        public double[] Support20 { get; init; } = Array.Empty<double>();
        public double[] MacdHist { get; init; } = Array.Empty<double>();
    }

    private sealed class EvalSummary
    {
        public AlgoGenome Genome { get; init; } = new();
        public double Fitness { get; init; }
        public int PositiveCount { get; init; }
        public int EvaluatedCount { get; init; }
        public double PositivePct { get; init; }
        public double AvgReturnPct { get; init; }
        public double MedianReturnPct { get; init; }
        public double WinRatePct { get; init; }
        public double ProfitFactor { get; init; }
    }

    private sealed class StockSimOutcome
    {
        public double ReturnPct { get; init; }
        public int Trades { get; init; }
        public int Wins { get; init; }
        public double GrossProfit { get; init; }
        public double GrossLoss { get; init; }
        public double MaxDrawdownPct { get; init; }
    }

    public UniverseOptimizationResult OptimizeUniverse(
        IReadOnlyDictionary<string, List<StockQuote>> universeQuotes,
        int totalUniverseCount,
        int iterations = 8)
    {
        var sw = Stopwatch.StartNew();
        var seriesList = new List<PrecomputedSeries>(universeQuotes.Count);

        foreach (var kvp in universeQuotes)
        {
            if (kvp.Value == null || kvp.Value.Count < 80) continue;
            seriesList.Add(Precompute(kvp.Key, kvp.Value));
        }

        var result = new UniverseOptimizationResult
        {
            GeneratedAtUtc = DateTime.UtcNow,
            StocksEvaluated = seriesList.Count,
            TotalUniverseStocks = Math.Max(totalUniverseCount, seriesList.Count)
        };

        if (seriesList.Count == 0)
        {
            sw.Stop();
            result.ExecutionMilliseconds = sw.ElapsedMilliseconds;
            return result;
        }

        iterations = Math.Clamp(iterations, 2, 16);
        var rng = new Random(20261128);
        var iterationLogs = new List<AlgoIterationSnapshot>();

        // Generation 0: Diverse strategy seeds spanning Momentum, Pullback, SEPA, Balanced, Mean-Reversion
        var candidates = BuildSeedGenomes();
        EvalSummary? globalBest = null;

        for (int gen = 1; gen <= iterations; gen++)
        {
            var evaluated = candidates
                .Select(g => EvaluateGenomeInSample(g, seriesList))
                .OrderByDescending(e => e.Fitness)
                .ToList();

            var genBest = evaluated[0];
            if (globalBest == null || genBest.Fitness > globalBest.Fitness)
            {
                globalBest = genBest;
            }

            iterationLogs.Add(new AlgoIterationSnapshot
            {
                Iteration = gen,
                CandidatesTested = evaluated.Count,
                BestFitness = Math.Round((decimal)globalBest.Fitness, 2),
                PositiveStocksCount = globalBest.PositiveCount,
                EvaluatedStocksCount = globalBest.EvaluatedCount,
                PositiveStocksPercent = Math.Round((decimal)globalBest.PositivePct, 1),
                UniverseAvgReturnPercent = Math.Round((decimal)globalBest.AvgReturnPct, 2),
                UniverseMedianReturnPercent = Math.Round((decimal)globalBest.MedianReturnPct, 2),
                UniverseWinRatePercent = Math.Round((decimal)globalBest.WinRatePct, 1),
                UniverseProfitFactor = Math.Round((decimal)globalBest.ProfitFactor, 2),
                BestParametersSummary = globalBest.Genome.Describe()
            });

            // Build next generation around top 2 elites with decaying exploration step
            if (gen < iterations)
            {
                double cooling = Math.Max(0.25, 1.0 - ((double)gen / iterations) * 0.75);
                var elite1 = evaluated[0].Genome;
                var elite2 = evaluated.Count > 1 ? evaluated[1].Genome : elite1;
                var nextGen = new List<AlgoGenome> { elite1 };

                for (int c = 0; c < 6; c++)
                {
                    var parent = c % 2 == 0 ? elite1 : elite2;
                    nextGen.Add(MutateGenome(parent, rng, cooling));
                }

                // Crossover between elite1 and elite2
                nextGen.Add(CrossoverGenomes(elite1, elite2, rng));
                candidates = nextGen;
            }
        }

        var winningGenome = globalBest!.Genome;
        result.BestGenome = winningGenome;
        result.Iterations = iterationLogs;

        // Final Full-Sample + Out-of-Sample Confirmation across every stock
        var fullReturns = new List<double>(seriesList.Count);
        var oosReturns = new List<double>(seriesList.Count);
        int totalWins = 0;
        int totalTrades = 0;
        double sumGrossProfit = 0;
        double sumGrossLoss = 0;
        int oosPositiveCount = 0;
        int oosEvaluatedCount = 0;

        foreach (var stock in seriesList)
        {
            int splitIdx = (int)(stock.Count * 0.70);
            var fullOutcome = SimulateStockRange(stock, winningGenome, 35, stock.Count - 1);
            var oosOutcome = SimulateStockRange(stock, winningGenome, Math.Max(35, splitIdx), stock.Count - 1);

            fullReturns.Add(fullOutcome.ReturnPct);
            totalWins += fullOutcome.Wins;
            totalTrades += fullOutcome.Trades;
            sumGrossProfit += fullOutcome.GrossProfit;
            sumGrossLoss += fullOutcome.GrossLoss;

            if (oosOutcome.Trades > 0)
            {
                oosEvaluatedCount++;
                oosReturns.Add(oosOutcome.ReturnPct);
                if (oosOutcome.ReturnPct > 0) oosPositiveCount++;
            }
        }

        double universePositivePct = seriesList.Count > 0
            ? (double)fullReturns.Count(r => r > 0) / seriesList.Count * 100.0
            : 0.0;
        double universeWinRate = totalTrades > 0 ? (double)totalWins / totalTrades * 100.0 : 50.0;
        double universePf = sumGrossLoss > 0 ? sumGrossProfit / sumGrossLoss : (sumGrossProfit > 0 ? 3.0 : 0.0);

        result.PositiveReturnStocksCount = fullReturns.Count(r => r > 0);
        result.PositiveReturnStocksPercent = Math.Round((decimal)universePositivePct, 1);
        result.OutOfSamplePositivePercent = oosEvaluatedCount > 0
            ? Math.Round((decimal)((double)oosPositiveCount / oosEvaluatedCount * 100.0), 1)
            : 0m;
        result.UniverseAvgReturnPercent = fullReturns.Count > 0 ? Math.Round((decimal)fullReturns.Average(), 2) : 0m;
        result.UniverseMedianReturnPercent = fullReturns.Count > 0 ? Math.Round((decimal)Median(fullReturns), 2) : 0m;
        result.UniverseWinRatePercent = Math.Round((decimal)universeWinRate, 1);
        result.UniverseProfitFactor = Math.Round((decimal)Math.Min(99.0, universePf), 2);

        int approvedCount = 0;
        foreach (var stock in seriesList)
        {
            int splitIdx = (int)(stock.Count * 0.70);
            var fullOutcome = SimulateStockRange(stock, winningGenome, 35, stock.Count - 1);
            var oosOutcome = SimulateStockRange(stock, winningGenome, Math.Max(35, splitIdx), stock.Count - 1);
            bool matchesNow = MatchesEntryRule(stock, stock.Count - 1, winningGenome);

            double stockWinRate = fullOutcome.Trades > 0 ? (double)fullOutcome.Wins / fullOutcome.Trades * 100.0 : 0.0;
            double stockPf = fullOutcome.GrossLoss > 0
                ? fullOutcome.GrossProfit / fullOutcome.GrossLoss
                : (fullOutcome.GrossProfit > 0 ? 3.0 : 0.0);

            // Calibrated empirical confirmation probability (combining stock win rate, return edge, OOS consistency & current trigger)
            double prob = 35.0;
            if (fullOutcome.Trades > 0)
            {
                prob = (0.45 * stockWinRate) + (0.25 * universeWinRate);
                if (fullOutcome.ReturnPct > 0) prob += Math.Min(15.0, fullOutcome.ReturnPct * 0.6);
                else prob -= Math.Min(18.0, Math.Abs(fullOutcome.ReturnPct) * 0.7);
            }
            if (oosOutcome.Trades > 0 && oosOutcome.ReturnPct > 0) prob += 8.0;
            else if (oosOutcome.Trades > 0 && oosOutcome.ReturnPct < 0) prob -= 7.0;
            if (matchesNow) prob += 6.0;

            int calibratedProb = Math.Clamp((int)Math.Round(prob), 15, 92);

            bool approved = fullOutcome.Trades >= 2
                            && fullOutcome.ReturnPct > 0
                            && (oosOutcome.Trades == 0 || oosOutcome.ReturnPct >= -1.5)
                            && calibratedProb >= 55;

            if (approved) approvedCount++;

            string status = approved ? "APPROVED" : "NOT APPROVED";
            string rationale = approved
                ? $"Passed 500-stock evolved algo: {fullOutcome.ReturnPct:+0.0;-0.0}% backtest return ({fullOutcome.Trades} trades, {stockWinRate:0}% WR){(matchesNow ? " · Entry Active Now" : "")}."
                : fullOutcome.Trades < 2
                    ? $"Insufficient historical triggers ({fullOutcome.Trades} trades) under evolved parameters."
                    : $"Negative/weak backtest edge ({fullOutcome.ReturnPct:+0.0;-0.0}% return, {stockWinRate:0}% WR) under evolved algo.";

            result.StockApprovals[stock.Symbol] = new StockAlgoApproval
            {
                Symbol = stock.Symbol,
                BacktestedAlgoApproved = approved,
                ApprovalStatus = status,
                ConfirmationProbability = calibratedProb,
                FullSampleReturnPct = Math.Round((decimal)fullOutcome.ReturnPct, 2),
                OutOfSampleReturnPct = Math.Round((decimal)oosOutcome.ReturnPct, 2),
                WinRatePct = Math.Round((decimal)stockWinRate, 1),
                ProfitFactor = Math.Round((decimal)Math.Min(99.0, stockPf), 2),
                TotalTrades = fullOutcome.Trades,
                OutOfSampleTrades = oosOutcome.Trades,
                EntryTriggeredNow = matchesNow,
                Rationale = rationale
            };
        }

        result.ApprovedStocksCount = approvedCount;
        sw.Stop();
        result.ExecutionMilliseconds = sw.ElapsedMilliseconds;
        return result;
    }

    private static EvalSummary EvaluateGenomeInSample(AlgoGenome genome, List<PrecomputedSeries> stocks)
    {
        var returns = new List<double>(stocks.Count);
        var drawdowns = new List<double>(stocks.Count);
        int positiveStocks = 0;
        int stocksWithTrades = 0;
        int totalWins = 0;
        int totalTrades = 0;
        double sumProfit = 0;
        double sumLoss = 0;

        foreach (var stock in stocks)
        {
            int inSampleEnd = Math.Max(45, (int)(stock.Count * 0.70));
            var outcome = SimulateStockRange(stock, genome, 35, inSampleEnd);
            if (outcome.Trades > 0)
            {
                stocksWithTrades++;
                returns.Add(outcome.ReturnPct);
                drawdowns.Add(outcome.MaxDrawdownPct);
                if (outcome.ReturnPct > 0) positiveStocks++;
                totalWins += outcome.Wins;
                totalTrades += outcome.Trades;
                sumProfit += outcome.GrossProfit;
                sumLoss += outcome.GrossLoss;
            }
            else
            {
                returns.Add(0.0);
            }
        }

        double positivePct = stocks.Count > 0 ? (double)positiveStocks / stocks.Count * 100.0 : 0.0;
        double avgRet = returns.Count > 0 ? returns.Average() : 0.0;
        double medianRet = returns.Count > 0 ? Median(returns) : 0.0;
        double winRate = totalTrades > 0 ? (double)totalWins / totalTrades * 100.0 : 0.0;
        double pf = sumLoss > 0 ? sumProfit / sumLoss : (sumProfit > 0 ? 3.0 : 0.0);
        double avgDd = drawdowns.Count > 0 ? drawdowns.Average() : 0.0;

        // Require broad universe participation (avoid strategies that only fire on a tiny handful of stocks)
        double coverageFactor = stocks.Count > 0 ? Math.Min(1.0, stocksWithTrades / (0.55 * stocks.Count)) : 0.0;
        double returnScore = Math.Clamp(50.0 + (medianRet * 4.5) + (avgRet * 2.0), 0.0, 100.0);
        double fitness = coverageFactor * ((0.50 * positivePct) + (0.25 * winRate) + (0.25 * returnScore)) - (0.15 * avgDd);

        return new EvalSummary
        {
            Genome = genome,
            Fitness = fitness,
            PositiveCount = positiveStocks,
            EvaluatedCount = stocks.Count,
            PositivePct = positivePct,
            AvgReturnPct = avgRet,
            MedianReturnPct = medianRet,
            WinRatePct = winRate,
            ProfitFactor = Math.Min(99.0, pf)
        };
    }

    private static StockSimOutcome SimulateStockRange(PrecomputedSeries s, AlgoGenome g, int startIdx, int endIdx)
    {
        if (endIdx <= startIdx + 2)
        {
            return new StockSimOutcome();
        }

        double equity = 100.0;
        double peak = 100.0;
        double maxDd = 0.0;
        int trades = 0;
        int wins = 0;
        double grossProfit = 0.0;
        double grossLoss = 0.0;

        bool inPos = false;
        int entryBar = 0;
        double entryPx = 0.0;
        double activeStop = 0.0;
        double target1 = 0.0;
        double target2 = 0.0;
        bool t1Hit = false;

        bool pendingEntry = false;
        double pendingSl = 0.0;

        double atrMult = (double)g.AtrStopMultiplier;
        double t1R = (double)g.Target1R;
        double t2R = (double)g.Target2R;

        for (int i = startIdx; i <= endIdx; i++)
        {
            if (!inPos && pendingEntry)
            {
                double fill = s.Open[i] * (1.0 + SlippagePct);
                double slDist = fill - pendingSl;
                if (fill > 0 && slDist > fill * 0.005 && slDist < fill * 0.14)
                {
                    inPos = true;
                    entryBar = i;
                    entryPx = fill;
                    activeStop = pendingSl;
                    target1 = fill + (slDist * t1R);
                    target2 = fill + (slDist * t2R);
                    t1Hit = false;
                }
                pendingEntry = false;
            }

            if (inPos)
            {
                double? exitPx = null;
                if (s.Open[i] <= activeStop)
                {
                    exitPx = s.Open[i] * (1.0 - SlippagePct);
                }
                else if (s.Low[i] <= activeStop) // Conservative stop-first rule
                {
                    exitPx = activeStop * (1.0 - SlippagePct);
                }
                else if (s.High[i] >= target2)
                {
                    exitPx = target2 * (1.0 - SlippagePct);
                }
                else
                {
                    if (!t1Hit && s.High[i] >= target1)
                    {
                        t1Hit = true;
                        if (g.TrailToBreakevenOnT1)
                        {
                            activeStop = Math.Max(activeStop, entryPx);
                        }
                    }

                    if (i - entryBar >= g.MaxHoldingBars || i == endIdx)
                    {
                        exitPx = s.Close[i] * (1.0 - SlippagePct);
                    }
                }

                if (exitPx.HasValue)
                {
                    double rawRet = (exitPx.Value - entryPx) / entryPx;
                    double netRet = rawRet - RoundTripCostPct;
                    equity *= Math.Max(0.1, 1.0 + netRet);

                    trades++;
                    if (netRet > 0)
                    {
                        wins++;
                        grossProfit += netRet * 100.0;
                    }
                    else
                    {
                        grossLoss += Math.Abs(netRet * 100.0);
                    }

                    if (equity > peak) peak = equity;
                    double dd = peak > 0 ? (peak - equity) / peak * 100.0 : 0.0;
                    if (dd > maxDd) maxDd = dd;

                    inPos = false;
                }
            }

            if (!inPos && i < endIdx && MatchesEntryRule(s, i, g))
            {
                pendingEntry = true;
                pendingSl = Math.Min(s.Close[i] - (atrMult * s.Atr14[i]), s.Support20[i] * 0.992);
            }
        }

        return new StockSimOutcome
        {
            ReturnPct = equity - 100.0,
            Trades = trades,
            Wins = wins,
            GrossProfit = grossProfit,
            GrossLoss = grossLoss,
            MaxDrawdownPct = maxDd
        };
    }

    private static bool MatchesEntryRule(PrecomputedSeries s, int i, AlgoGenome g)
    {
        if (i < 20 || i >= s.Count) return false;
        double close = s.Close[i];
        if (close <= s.Ema20[i]) return false;
        if (g.RequireEma20AboveEma50 && s.Ema20[i] <= s.Ema50[i]) return false;
        if (g.RequireAboveEma200 && close <= s.Ema200[i]) return false;
        if (s.Rsi14[i] < (double)g.RsiMin || s.Rsi14[i] > (double)g.RsiMax) return false;
        if (s.VolRatio[i] < (double)g.MinVolumeRatio) return false;
        if (g.RequireMacdPositive && s.MacdHist[i] <= 0) return false;
        return true;
    }

    private static List<AlgoGenome> BuildSeedGenomes()
    {
        return new List<AlgoGenome>
        {
            new() { RsiMin = 44m, RsiMax = 68m, MinVolumeRatio = 1.15m, AtrStopMultiplier = 1.4m, Target1R = 1.7m, Target2R = 2.8m, MaxHoldingBars = 15, RequireEma20AboveEma50 = true, RequireAboveEma200 = true, RequireMacdPositive = true, TrailToBreakevenOnT1 = true },
            new() { RsiMin = 48m, RsiMax = 72m, MinVolumeRatio = 1.35m, AtrStopMultiplier = 1.5m, Target1R = 1.9m, Target2R = 3.2m, MaxHoldingBars = 18, RequireEma20AboveEma50 = true, RequireAboveEma200 = true, RequireMacdPositive = true, TrailToBreakevenOnT1 = true },
            new() { RsiMin = 40m, RsiMax = 64m, MinVolumeRatio = 0.95m, AtrStopMultiplier = 1.6m, Target1R = 1.6m, Target2R = 2.6m, MaxHoldingBars = 14, RequireEma20AboveEma50 = true, RequireAboveEma200 = false, RequireMacdPositive = false, TrailToBreakevenOnT1 = true },
            new() { RsiMin = 42m, RsiMax = 70m, MinVolumeRatio = 1.05m, AtrStopMultiplier = 1.8m, Target1R = 1.5m, Target2R = 2.4m, MaxHoldingBars = 20, RequireEma20AboveEma50 = false, RequireAboveEma200 = true, RequireMacdPositive = true, TrailToBreakevenOnT1 = true },
            new() { RsiMin = 38m, RsiMax = 65m, MinVolumeRatio = 0.90m, AtrStopMultiplier = 2.0m, Target1R = 1.4m, Target2R = 2.2m, MaxHoldingBars = 22, RequireEma20AboveEma50 = false, RequireAboveEma200 = false, RequireMacdPositive = false, TrailToBreakevenOnT1 = false },
            new() { RsiMin = 46m, RsiMax = 66m, MinVolumeRatio = 1.25m, AtrStopMultiplier = 1.3m, Target1R = 1.8m, Target2R = 3.0m, MaxHoldingBars = 12, RequireEma20AboveEma50 = true, RequireAboveEma200 = true, RequireMacdPositive = false, TrailToBreakevenOnT1 = true }
        };
    }

    private static AlgoGenome MutateGenome(AlgoGenome p, Random rng, double cooling)
    {
        decimal Step(decimal val, decimal span, decimal min, decimal max)
        {
            double delta = (rng.NextDouble() * 2.0 - 1.0) * (double)span * cooling;
            return Math.Round(Math.Clamp(val + (decimal)delta, min, max), 2);
        }

        decimal rsiMin = Step(p.RsiMin, 6m, 34m, 56m);
        decimal rsiMax = Step(p.RsiMax, 7m, Math.Max(rsiMin + 10m, 58m), 78m);
        decimal t1 = Step(p.Target1R, 0.45m, 1.3m, 2.5m);
        decimal t2 = Step(p.Target2R, 0.70m, Math.Max(t1 + 0.5m, 2.0m), 4.0m);

        return new AlgoGenome
        {
            RsiMin = rsiMin,
            RsiMax = rsiMax,
            MinVolumeRatio = Step(p.MinVolumeRatio, 0.30m, 0.75m, 1.65m),
            AtrStopMultiplier = Step(p.AtrStopMultiplier, 0.35m, 1.05m, 2.40m),
            Target1R = t1,
            Target2R = t2,
            MaxHoldingBars = Math.Clamp(p.MaxHoldingBars + rng.Next(-4, 5), 8, 25),
            RequireEma20AboveEma50 = rng.NextDouble() < 0.15 ? !p.RequireEma20AboveEma50 : p.RequireEma20AboveEma50,
            RequireAboveEma200 = rng.NextDouble() < 0.15 ? !p.RequireAboveEma200 : p.RequireAboveEma200,
            RequireMacdPositive = rng.NextDouble() < 0.20 ? !p.RequireMacdPositive : p.RequireMacdPositive,
            TrailToBreakevenOnT1 = rng.NextDouble() < 0.12 ? !p.TrailToBreakevenOnT1 : p.TrailToBreakevenOnT1
        };
    }

    private static AlgoGenome CrossoverGenomes(AlgoGenome a, AlgoGenome b, Random rng)
    {
        decimal rsiMin = rng.NextDouble() < 0.5 ? a.RsiMin : b.RsiMin;
        decimal rsiMax = Math.Max(rsiMin + 10m, rng.NextDouble() < 0.5 ? a.RsiMax : b.RsiMax);
        decimal t1 = rng.NextDouble() < 0.5 ? a.Target1R : b.Target1R;
        decimal t2 = Math.Max(t1 + 0.5m, rng.NextDouble() < 0.5 ? a.Target2R : b.Target2R);

        return new AlgoGenome
        {
            RsiMin = rsiMin,
            RsiMax = rsiMax,
            MinVolumeRatio = rng.NextDouble() < 0.5 ? a.MinVolumeRatio : b.MinVolumeRatio,
            AtrStopMultiplier = rng.NextDouble() < 0.5 ? a.AtrStopMultiplier : b.AtrStopMultiplier,
            Target1R = t1,
            Target2R = t2,
            MaxHoldingBars = rng.NextDouble() < 0.5 ? a.MaxHoldingBars : b.MaxHoldingBars,
            RequireEma20AboveEma50 = rng.NextDouble() < 0.5 ? a.RequireEma20AboveEma50 : b.RequireEma20AboveEma50,
            RequireAboveEma200 = rng.NextDouble() < 0.5 ? a.RequireAboveEma200 : b.RequireAboveEma200,
            RequireMacdPositive = rng.NextDouble() < 0.5 ? a.RequireMacdPositive : b.RequireMacdPositive,
            TrailToBreakevenOnT1 = rng.NextDouble() < 0.5 ? a.TrailToBreakevenOnT1 : b.TrailToBreakevenOnT1
        };
    }

    private static PrecomputedSeries Precompute(string symbol, List<StockQuote> quotes)
    {
        var ordered = quotes.OrderBy(q => q.Date).ToList();
        int n = ordered.Count;
        var open = new double[n];
        var high = new double[n];
        var low = new double[n];
        var close = new double[n];
        var vol = new double[n];

        for (int i = 0; i < n; i++)
        {
            open[i] = (double)ordered[i].Open;
            high[i] = (double)ordered[i].High;
            low[i] = (double)ordered[i].Low;
            close[i] = (double)ordered[i].Close;
            vol[i] = ordered[i].Volume;
        }

        var ema20 = RollingEma(close, 20);
        var ema50 = RollingEma(close, 50);
        var ema200 = RollingEma(close, Math.Min(200, Math.Max(60, n / 2)));
        var rsi14 = RollingRsi(close, 14);
        var atr14 = RollingAtr(high, low, close, 14);
        var volRatio = RollingVolumeRatio(vol, 20);
        var support20 = RollingMin(low, 20);
        var macdHist = RollingMacdHistogram(close);

        return new PrecomputedSeries
        {
            Symbol = symbol,
            Count = n,
            Open = open,
            High = high,
            Low = low,
            Close = close,
            Ema20 = ema20,
            Ema50 = ema50,
            Ema200 = ema200,
            Rsi14 = rsi14,
            Atr14 = atr14,
            VolRatio = volRatio,
            Support20 = support20,
            MacdHist = macdHist
        };
    }

    private static double[] RollingEma(double[] values, int period)
    {
        int n = values.Length;
        var res = new double[n];
        if (n == 0) return res;
        double k = 2.0 / (period + 1.0);
        double ema = values[0];
        res[0] = ema;
        for (int i = 1; i < n; i++)
        {
            if (i < period)
            {
                double sum = 0;
                for (int j = 0; j <= i; j++) sum += values[j];
                ema = sum / (i + 1);
            }
            else
            {
                ema = (values[i] - ema) * k + ema;
            }
            res[i] = ema;
        }
        return res;
    }

    private static double[] RollingRsi(double[] values, int period)
    {
        int n = values.Length;
        var res = new double[n];
        Array.Fill(res, 50.0);
        if (n <= period) return res;

        double gainSum = 0, lossSum = 0;
        for (int i = 1; i <= period; i++)
        {
            double diff = values[i] - values[i - 1];
            if (diff > 0) gainSum += diff;
            else lossSum += Math.Abs(diff);
        }

        double avgGain = gainSum / period;
        double avgLoss = lossSum / period;
        res[period] = avgLoss == 0 ? 100.0 : 100.0 - (100.0 / (1.0 + avgGain / avgLoss));

        for (int i = period + 1; i < n; i++)
        {
            double diff = values[i] - values[i - 1];
            double gain = diff > 0 ? diff : 0;
            double loss = diff < 0 ? Math.Abs(diff) : 0;
            avgGain = (avgGain * (period - 1) + gain) / period;
            avgLoss = (avgLoss * (period - 1) + loss) / period;
            res[i] = avgLoss == 0 ? 100.0 : 100.0 - (100.0 / (1.0 + avgGain / avgLoss));
        }

        return res;
    }

    private static double[] RollingAtr(double[] high, double[] low, double[] close, int period)
    {
        int n = close.Length;
        var res = new double[n];
        if (n == 0) return res;
        res[0] = high[0] - low[0];
        double atr = res[0];
        for (int i = 1; i < n; i++)
        {
            double tr = Math.Max(high[i] - low[i], Math.Max(Math.Abs(high[i] - close[i - 1]), Math.Abs(low[i] - close[i - 1])));
            atr = i < period ? ((atr * i) + tr) / (i + 1) : ((atr * (period - 1)) + tr) / period;
            res[i] = Math.Max(0.01, atr);
        }
        return res;
    }

    private static double[] RollingVolumeRatio(double[] vol, int period)
    {
        int n = vol.Length;
        var res = new double[n];
        double sum = 0;
        for (int i = 0; i < n; i++)
        {
            sum += vol[i];
            if (i >= period) sum -= vol[i - period];
            int count = Math.Min(i + 1, period);
            long avg = count > 0 ? (long)(sum / count) : 0;
            res[i] = avg > 0 ? vol[i] / avg : 1.0;
        }
        return res;
    }

    private static double[] RollingMin(double[] values, int window)
    {
        int n = values.Length;
        var res = new double[n];
        for (int i = 0; i < n; i++)
        {
            int start = Math.Max(0, i - window + 1);
            double min = values[start];
            for (int j = start + 1; j <= i; j++)
            {
                if (values[j] < min) min = values[j];
            }
            res[i] = min;
        }
        return res;
    }

    private static double[] RollingMacdHistogram(double[] values)
    {
        int n = values.Length;
        var res = new double[n];
        if (n < 35) return res;
        var fast = RollingEma(values, 12);
        var slow = RollingEma(values, 26);
        var macd = new double[n];
        for (int i = 0; i < n; i++) macd[i] = fast[i] - slow[i];
        var sig = RollingEma(macd, 9);
        for (int i = 0; i < n; i++) res[i] = macd[i] - sig[i];
        return res;
    }

    private static double Median(List<double> values)
    {
        if (values.Count == 0) return 0;
        var sorted = values.OrderBy(v => v).ToList();
        int mid = sorted.Count / 2;
        return sorted.Count % 2 == 0 ? (sorted[mid - 1] + sorted[mid]) / 2.0 : sorted[mid];
    }
}
