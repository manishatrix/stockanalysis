using IndianStockAnalyzer.Models;

namespace IndianStockAnalyzer.Services.Evolution;

public interface IStrategyGenomeService
{
    bool ShouldEnter(PrecomputedStockData s, int barIndex, StrategyGenome g);
    (double StopLoss, double Target1, double Target2) ComputeExitLevels(PrecomputedStockData s, int signalBarIndex, double entryFillPrice, StrategyGenome g);
    int ComputeComplexity(StrategyGenome g);
    string DescribeGenome(StrategyGenome g);
    double ComputePopulationDiversity(IReadOnlyList<StrategyGenome> population);
    StrategyGenome CloneWithNewId(StrategyGenome source, string origin);
}

public class StrategyGenomeService : IStrategyGenomeService
{
    public bool ShouldEnter(PrecomputedStockData s, int i, StrategyGenome g)
    {
        if (i < 60 || i >= s.Count) return false;

        // 1. Market Regime Gate
        var regime = s.RegimeByBar[i];
        bool regimeAllowed = regime switch
        {
            MacroRegime5.StrongBullish => g.AllowInStrongBullish,
            MacroRegime5.WeakBullish => g.AllowInWeakBullish,
            MacroRegime5.Sideways => g.AllowInSideways,
            MacroRegime5.WeakBearish => g.AllowInWeakBearish,
            MacroRegime5.StrongBearish => g.AllowInStrongBearish,
            _ => true
        };
        if (!regimeAllowed) return false;

        // 2. Institutional Quant Liquidity, Low-Volatility & Cross-Sectional Factor Gates
        if (s.AvgTurnover20Crores[i] > 0 && s.AvgTurnover20Crores[i] < (double)g.MinAvgDailyTurnoverCrores) return false;
        if (s.AnnualizedVolatility20Pct[i] > (double)g.MaxAnnualizedVolatilityPct) return false;
        if (s.CrossSectionalMomentumPct[i] < (double)g.MinCrossSectionalMomentumPct) return false;

        // 3. Common Momentum & Volume Gates
        double rsi = s.Rsi14[i];
        bool isMeanReversion = g.Mode == StrategyMode.Swing && g.SwingFamily == SwingStrategyFamily.MeanReversionOversoldBounce;
        if (!isMeanReversion && (rsi < (double)g.RsiMin || rsi > (double)g.RsiMax)) return false;
        if (s.VolRatio[i] < (double)g.MinVolumeRatio) return false;

        double close = s.Close[i];
        if (!isMeanReversion && g.RequireEma20AboveEma50 && s.Ema20[i] <= s.Ema50[i]) return false;
        if (g.RequireEma50AboveEma200 && s.Ema50[i] <= s.Ema200[i]) return false;
        if (g.RequireAboveEma200 && close <= s.Ema200[i]) return false;
        if (!isMeanReversion && g.RequireMacdPositive && s.MacdHist[i] <= 0) return false;

        // 4. Strategy Family Logic (Swing vs Positional)
        bool isPositional = g.Mode == StrategyMode.Positional ||
                            (g.Mode == StrategyMode.Combined && g.MaxHoldingBars >= 20);

        if (!isPositional)
        {
            return g.SwingFamily switch
            {
                SwingStrategyFamily.MomentumBreakout =>
                    close > s.Ema20[i] && close >= s.Resistance20[i - 1] * 0.992,
                SwingStrategyFamily.EmaPullback =>
                    close >= s.Ema20[i] * 0.985 && close <= s.Ema20[i] * 1.025 && s.Close[i - 1] <= s.Close[i],
                SwingStrategyFamily.TrendContinuation =>
                    close > s.Ema20[i] && s.Ema20[i] > s.Ema50[i] && s.Close[i] > s.Close[i - 3],
                SwingStrategyFamily.RelativeStrengthBreakout =>
                    s.RelativeStrength20Pct[i] >= (double)g.MinRelativeStrengthPct && close > s.Ema20[i],
                SwingStrategyFamily.VolumeExpansion =>
                    s.VolRatio[i] >= Math.Max(1.35, (double)g.MinVolumeRatio) && close > s.Open[i] && close > s.Ema20[i],
                SwingStrategyFamily.VolatilityContractionBreakout =>
                    s.BbWidthPct[i - 1] <= (double)g.VolatilitySqueezeMaxWidthPct && close > s.Resistance20[i - 1] * 0.99,
                SwingStrategyFamily.SupportBounce =>
                    s.Low[i] <= s.Support20[i - 1] * 1.025 && close > s.Open[i] && rsi <= 58.0,
                SwingStrategyFamily.RangeBreakout =>
                    close > s.Resistance20[i - 1] && s.VolRatio[i] >= 1.1,
                SwingStrategyFamily.CrossSectionalMomentumBreakout =>
                    s.CrossSectionalMomentumPct[i] >= Math.Max(65.0, (double)g.MinCrossSectionalMomentumPct) &&
                    close > s.Ema20[i] && close >= s.Resistance20[i - 1] * 0.98,
                SwingStrategyFamily.LowVolMomentumPullback =>
                    s.AnnualizedVolatility20Pct[i] <= Math.Min(42.0, (double)g.MaxAnnualizedVolatilityPct) &&
                    s.Ema20[i] > s.Ema50[i] && close >= s.Ema20[i] * 0.975 && close <= s.Ema20[i] * 1.03 && close >= s.Close[i - 1],
                SwingStrategyFamily.MeanReversionOversoldBounce =>
                    close > s.Ema200[i] && rsi <= 45.0 && close > s.Open[i] && s.Low[i] <= s.Support20[i - 1] * 1.03,
                _ => close > s.Ema20[i]
            };
        }

        return g.PositionalFamily switch
        {
            PositionalStrategyFamily.Stage2TrendFollowing =>
                close > s.Ema50[i] && s.Ema50[i] > s.Ema200[i] && close > s.Ema20[i],
            PositionalStrategyFamily.Ema50200StructuralTrend =>
                s.Ema50[i] > s.Ema200[i] && close >= s.Ema50[i] * 0.985,
            PositionalStrategyFamily.MultiWeekBreakout =>
                close >= s.Resistance60[i - 1] * 0.995 && close > s.Ema50[i],
            PositionalStrategyFamily.SectorRelativeStrength =>
                s.RelativeStrength20Pct[i] >= Math.Max(1.5, (double)g.MinRelativeStrengthPct) && close > s.Ema50[i],
            PositionalStrategyFamily.LongTermMomentum =>
                s.Return60Pct[i] >= 6.0 && close > s.Ema50[i] && s.Ema50[i] > s.Ema200[i],
            PositionalStrategyFamily.ConsolidationBreakout =>
                s.BbWidthPct[i - 1] <= (double)g.VolatilitySqueezeMaxWidthPct * 1.25 && close >= s.Resistance60[i - 1] * 0.99,
            PositionalStrategyFamily.TrendPullback =>
                s.Ema50[i] > s.Ema200[i] && close >= s.Ema50[i] * 0.97 && close <= s.Ema50[i] * 1.035,
            PositionalStrategyFamily.RiskAdjustedMomentumFactor =>
                s.CrossSectionalMomentumPct[i] >= Math.Max(68.0, (double)g.MinCrossSectionalMomentumPct) &&
                s.AnnualizedVolatility20Pct[i] <= Math.Min(45.0, (double)g.MaxAnnualizedVolatilityPct) &&
                close > s.Ema50[i] && s.Ema50[i] > s.Ema200[i],
            PositionalStrategyFamily.DualMomentumSectorLeader =>
                s.Return60Pct[i] > 4.0 && s.RelativeStrength20Pct[i] > 0.0 && close > s.Ema50[i],
            _ => close > s.Ema50[i]
        };
    }

    public (double StopLoss, double Target1, double Target2) ComputeExitLevels(
        PrecomputedStockData s,
        int signalBarIndex,
        double entryFillPrice,
        StrategyGenome g)
    {
        double atr = Math.Max(entryFillPrice * 0.008, s.Atr14[signalBarIndex]);
        double atrSl = entryFillPrice - ((double)g.AtrStopMultiplier * atr);
        double swingSl = s.Support20[signalBarIndex] * 0.992;
        double emaSl = Math.Min(s.Ema20[signalBarIndex], s.Ema50[signalBarIndex]) * 0.99;

        double sl = g.StopMethod switch
        {
            StopLossMethodology.AtrMultiple => atrSl,
            StopLossMethodology.SwingLowSupport => Math.Min(swingSl, entryFillPrice * 0.98),
            StopLossMethodology.EmaAnchor => Math.Min(emaSl, atrSl),
            _ => Math.Min(atrSl, swingSl)
        };

        // Guardrail: ensure positive valid stop distance
        if (sl >= entryFillPrice * 0.992) sl = entryFillPrice - (1.2 * atr);
        sl = Math.Max(0.5, sl);
        double risk = Math.Max(0.01, entryFillPrice - sl);

        double rT1 = entryFillPrice + (risk * (double)g.Target1R);
        double rT2 = entryFillPrice + (risk * (double)g.Target2R);
        double resT1 = Math.Max(rT1, s.Resistance60[signalBarIndex]);

        double t1 = g.TargetMethod switch
        {
            TargetMethodology.ResistanceAndAtrHybrid => Math.Max(rT1, Math.Min(resT1, entryFillPrice + 3.5 * risk)),
            TargetMethodology.TrailingTrendRunner => entryFillPrice + (risk * Math.Max(1.5, (double)g.Target1R)),
            _ => rT1
        };
        double t2 = Math.Max(t1 + (0.6 * risk), rT2);

        return (sl, t1, t2);
    }

    public int ComputeComplexity(StrategyGenome g)
    {
        int c = 2; // base entry + exit
        if (g.RequireEma20AboveEma50) c++;
        if (g.RequireEma50AboveEma200) c++;
        if (g.RequireAboveEma200) c++;
        if (g.RequireMacdPositive) c++;
        if (g.MinRelativeStrengthPct > 0m) c++;
        if (g.MinCrossSectionalMomentumPct > 55m) c++;
        if (g.MaxAnnualizedVolatilityPct < 50m) c++;
        if (g.UsePartialExitAtT1) c++;
        if (g.TrailToBreakevenOnT1) c++;
        int regimesAllowed = (g.AllowInStrongBullish ? 1 : 0) + (g.AllowInWeakBullish ? 1 : 0) +
                             (g.AllowInSideways ? 1 : 0) + (g.AllowInWeakBearish ? 1 : 0) + (g.AllowInStrongBearish ? 1 : 0);
        if (regimesAllowed <= 2) c++;
        return c;
    }

    public string DescribeGenome(StrategyGenome g)
    {
        string fam = g.Mode == StrategyMode.Positional ? g.PositionalFamily.ToString() : g.SwingFamily.ToString();
        return $"{g.Mode}:{fam} | MomRank>={g.MinCrossSectionalMomentumPct:N0}% | Vol<{g.MaxAnnualizedVolatilityPct:N0}% | RSI[{g.RsiMin:N0}-{g.RsiMax:N0}] | Vol>={g.MinVolumeRatio:N2}x | SL:{g.StopMethod}({g.AtrStopMultiplier:N2}x) | T1:{g.Target1R:N1}R T2:{g.Target2R:N1}R | Hold<={g.MaxHoldingBars}d";
    }

    public double ComputePopulationDiversity(IReadOnlyList<StrategyGenome> population)
    {
        if (population.Count < 2) return 0.0;
        var distinctSignatures = new HashSet<string>();
        foreach (var g in population)
        {
            distinctSignatures.Add($"{g.Mode}|{g.SwingFamily}|{g.PositionalFamily}|{Math.Round(g.RsiMin, 0)}|{Math.Round(g.AtrStopMultiplier, 1)}|{Math.Round(g.Target1R, 1)}|{g.MaxHoldingBars}");
        }
        return Math.Round((double)distinctSignatures.Count / population.Count * 100.0, 1);
    }

    public StrategyGenome CloneWithNewId(StrategyGenome source, string origin)
    {
        return new StrategyGenome
        {
            Id = Guid.NewGuid().ToString("N")[..10],
            Origin = origin,
            Mode = source.Mode,
            SwingFamily = source.SwingFamily,
            PositionalFamily = source.PositionalFamily,
            AllowInStrongBullish = source.AllowInStrongBullish,
            AllowInWeakBullish = source.AllowInWeakBullish,
            AllowInSideways = source.AllowInSideways,
            AllowInWeakBearish = source.AllowInWeakBearish,
            AllowInStrongBearish = source.AllowInStrongBearish,
            RsiMin = source.RsiMin,
            RsiMax = source.RsiMax,
            MinVolumeRatio = source.MinVolumeRatio,
            MinRelativeStrengthPct = source.MinRelativeStrengthPct,
            MinCrossSectionalMomentumPct = source.MinCrossSectionalMomentumPct,
            MaxAnnualizedVolatilityPct = source.MaxAnnualizedVolatilityPct,
            MinAvgDailyTurnoverCrores = source.MinAvgDailyTurnoverCrores,
            VolatilitySqueezeMaxWidthPct = source.VolatilitySqueezeMaxWidthPct,
            StopMethod = source.StopMethod,
            TargetMethod = source.TargetMethod,
            AtrStopMultiplier = source.AtrStopMultiplier,
            Target1R = source.Target1R,
            Target2R = source.Target2R,
            MaxHoldingBars = source.MaxHoldingBars,
            RequireEma20AboveEma50 = source.RequireEma20AboveEma50,
            RequireEma50AboveEma200 = source.RequireEma50AboveEma200,
            RequireAboveEma200 = source.RequireAboveEma200,
            RequireMacdPositive = source.RequireMacdPositive,
            TrailToBreakevenOnT1 = source.TrailToBreakevenOnT1,
            UsePartialExitAtT1 = source.UsePartialExitAtT1,
            ComplexityScore = ComputeComplexity(source),
            Summary = DescribeGenome(source)
        };
    }
}
