using IndianStockAnalyzer.Models;

namespace IndianStockAnalyzer.Services.Evolution;

public interface IGeneticOperatorsService
{
    List<StrategyGenome> CreateInitialPopulation(int populationSize, StrategyMode mode, Random rng, string targetMarketRegime = "all");
    StrategyGenome Mutate(StrategyGenome parent, Random rng, double mutationRate, bool injectNewFamily, string targetMarketRegime = "all");
    StrategyGenome Crossover(StrategyGenome parentA, StrategyGenome parentB, Random rng, string targetMarketRegime = "all");
    StrategyGenome CreateRandomGenome(StrategyMode mode, Random rng, string origin = "Exploration", string targetMarketRegime = "all");
    void ApplyTargetRegimeConstraints(StrategyGenome genome, string targetMarketRegime);
}

public class GeneticOperatorsService : IGeneticOperatorsService
{
    private readonly IStrategyGenomeService _genomeService;

    public GeneticOperatorsService(IStrategyGenomeService genomeService)
    {
        _genomeService = genomeService;
    }

    public List<StrategyGenome> CreateInitialPopulation(int populationSize, StrategyMode mode, Random rng, string targetMarketRegime = "all")
    {
        var pop = new List<StrategyGenome>(populationSize);
        var swingFamilies = Enum.GetValues<SwingStrategyFamily>();
        var posFamilies = Enum.GetValues<PositionalStrategyFamily>();

        // Inject proven Indian institutional quant archetypes first (clean, low-complexity, broad-coverage rules)
        if (mode is StrategyMode.Positional or StrategyMode.Combined)
        {
            pop.Add(BuildQuantSeed(StrategyMode.Positional, SwingStrategyFamily.CrossSectionalMomentumBreakout, PositionalStrategyFamily.RiskAdjustedMomentumFactor, 70m, 48m, 0.75m, 45m, 78m, 1.8m, 2.2m, 4.0m, 35, true, false));
            pop.Add(BuildQuantSeed(StrategyMode.Positional, SwingStrategyFamily.CrossSectionalMomentumBreakout, PositionalStrategyFamily.DualMomentumSectorLeader, 60m, 52m, 0.75m, 42m, 78m, 2.0m, 2.0m, 3.6m, 30, false, true));
            pop.Add(BuildQuantSeed(StrategyMode.Positional, SwingStrategyFamily.CrossSectionalMomentumBreakout, PositionalStrategyFamily.Stage2TrendFollowing, 50m, 55m, 0.80m, 45m, 76m, 1.8m, 2.0m, 3.8m, 35, true, true));
        }
        if (mode is StrategyMode.Swing or StrategyMode.Combined)
        {
            pop.Add(BuildQuantSeed(StrategyMode.Swing, SwingStrategyFamily.LowVolMomentumPullback, PositionalStrategyFamily.Stage2TrendFollowing, 55m, 42m, 0.75m, 40m, 72m, 1.5m, 1.8m, 3.0m, 15, true, true));
            pop.Add(BuildQuantSeed(StrategyMode.Swing, SwingStrategyFamily.CrossSectionalMomentumBreakout, PositionalStrategyFamily.Stage2TrendFollowing, 65m, 52m, 0.90m, 45m, 76m, 1.6m, 1.9m, 3.2m, 14, true, false));
            pop.Add(BuildQuantSeed(StrategyMode.Swing, SwingStrategyFamily.TrendContinuation, PositionalStrategyFamily.Stage2TrendFollowing, 50m, 55m, 0.85m, 44m, 74m, 1.6m, 1.8m, 3.0m, 15, true, false));
            if (string.Equals(targetMarketRegime, "sideways", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(targetMarketRegime, "bearish", StringComparison.OrdinalIgnoreCase))
            {
                pop.Add(BuildQuantSeed(StrategyMode.Swing, SwingStrategyFamily.MeanReversionOversoldBounce, PositionalStrategyFamily.TrendPullback, 35m, 58m, 0.80m, 32m, 52m, 1.4m, 1.5m, 2.5m, 12, true, false));
                pop.Add(BuildQuantSeed(StrategyMode.Swing, SwingStrategyFamily.SupportBounce, PositionalStrategyFamily.TrendPullback, 40m, 55m, 0.85m, 35m, 58m, 1.4m, 1.6m, 2.6m, 12, true, false));
            }
        }

        // Ensure every strategy family gets initial representation
        if (mode is StrategyMode.Swing or StrategyMode.Combined)
        {
            foreach (var fam in swingFamilies)
            {
                if (pop.Count >= populationSize) break;
                var g = CreateRandomGenome(StrategyMode.Swing, rng, "Seed", targetMarketRegime);
                g.SwingFamily = fam;
                g.MaxHoldingBars = rng.Next(7, 18);
                ApplyTargetRegimeConstraints(g, targetMarketRegime);
                pop.Add(g);
            }
        }

        if (mode is StrategyMode.Positional or StrategyMode.Combined)
        {
            foreach (var fam in posFamilies)
            {
                if (pop.Count >= populationSize) break;
                var g = CreateRandomGenome(StrategyMode.Positional, rng, "Seed", targetMarketRegime);
                g.PositionalFamily = fam;
                g.MaxHoldingBars = rng.Next(20, 46);
                g.AtrStopMultiplier = Math.Round(1.4m + (decimal)rng.NextDouble() * 0.9m, 2);
                g.Target1R = Math.Round(1.8m + (decimal)rng.NextDouble() * 1.0m, 2);
                g.Target2R = Math.Round(g.Target1R + 1.0m + (decimal)rng.NextDouble() * 1.2m, 2);
                ApplyTargetRegimeConstraints(g, targetMarketRegime);
                pop.Add(g);
            }
        }

        while (pop.Count < populationSize)
        {
            var gMode = mode == StrategyMode.Combined
                ? (pop.Count % 2 == 0 ? StrategyMode.Swing : StrategyMode.Positional)
                : mode;
            pop.Add(CreateRandomGenome(gMode, rng, "Seed", targetMarketRegime));
        }

        foreach (var g in pop)
        {
            ApplyTargetRegimeConstraints(g, targetMarketRegime);
        }

        return pop;
    }

    public StrategyGenome CreateRandomGenome(StrategyMode mode, Random rng, string origin = "Exploration", string targetMarketRegime = "all")
    {
        if (mode == StrategyMode.Combined)
        {
            mode = rng.NextDouble() < 0.5 ? StrategyMode.Swing : StrategyMode.Positional;
        }

        var swingFamilies = Enum.GetValues<SwingStrategyFamily>();
        var posFamilies = Enum.GetValues<PositionalStrategyFamily>();
        var stopMethods = Enum.GetValues<StopLossMethodology>();
        var targetMethods = Enum.GetValues<TargetMethodology>();

        decimal rsiMin = Math.Round(34m + (decimal)rng.NextDouble() * 20m, 1);
        decimal rsiMax = Math.Round(Math.Clamp(rsiMin + 14m + (decimal)rng.NextDouble() * 18m, 56m, 80m), 1);
        decimal t1 = Math.Round(1.3m + (decimal)rng.NextDouble() * 1.3m, 2);
        decimal t2 = Math.Round(t1 + 0.6m + (decimal)rng.NextDouble() * 1.6m, 2);

        var g = new StrategyGenome
        {
            Origin = origin,
            Mode = mode,
            SwingFamily = swingFamilies[rng.Next(swingFamilies.Length)],
            PositionalFamily = posFamilies[rng.Next(posFamilies.Length)],
            AllowInStrongBullish = true,
            AllowInWeakBullish = rng.NextDouble() < 0.85,
            AllowInSideways = rng.NextDouble() < 0.55,
            AllowInWeakBearish = rng.NextDouble() < 0.25,
            AllowInStrongBearish = rng.NextDouble() < 0.10,
            RsiMin = rsiMin,
            RsiMax = rsiMax,
            MinVolumeRatio = Math.Round(0.80m + (decimal)rng.NextDouble() * 0.90m, 2),
            MinRelativeStrengthPct = Math.Round((decimal)(rng.NextDouble() * 6.0 - 1.0), 1),
            MinCrossSectionalMomentumPct = Math.Round(35m + (decimal)rng.NextDouble() * 45m, 0),
            MaxAnnualizedVolatilityPct = Math.Round(35m + (decimal)rng.NextDouble() * 30m, 0),
            MinAvgDailyTurnoverCrores = Math.Round(1.0m + (decimal)rng.NextDouble() * 6.0m, 1),
            VolatilitySqueezeMaxWidthPct = Math.Round(6m + (decimal)rng.NextDouble() * 10m, 1),
            StopMethod = stopMethods[rng.Next(stopMethods.Length)],
            TargetMethod = targetMethods[rng.Next(targetMethods.Length)],
            AtrStopMultiplier = Math.Round(1.1m + (decimal)rng.NextDouble() * 1.2m, 2),
            Target1R = t1,
            Target2R = t2,
            MaxHoldingBars = mode == StrategyMode.Positional ? rng.Next(18, 46) : rng.Next(6, 18),
            RequireEma20AboveEma50 = rng.NextDouble() < 0.65,
            RequireEma50AboveEma200 = mode == StrategyMode.Positional && rng.NextDouble() < 0.60,
            RequireAboveEma200 = rng.NextDouble() < 0.60,
            RequireMacdPositive = rng.NextDouble() < 0.55,
            TrailToBreakevenOnT1 = rng.NextDouble() < 0.80,
            UsePartialExitAtT1 = rng.NextDouble() < 0.70
        };

        ApplyTargetRegimeConstraints(g, targetMarketRegime);
        return g;
    }

    public StrategyGenome Mutate(StrategyGenome parent, Random rng, double mutationRate, bool injectNewFamily, string targetMarketRegime = "all")
    {
        var g = _genomeService.CloneWithNewId(parent, "Mutation");
        double scale = Math.Clamp(mutationRate * 1.8, 0.25, 1.0);

        decimal Perturb(decimal val, decimal span, decimal min, decimal max, int decimals = 2)
        {
            if (rng.NextDouble() > mutationRate) return val;
            double delta = (rng.NextDouble() * 2.0 - 1.0) * (double)span * scale;
            return Math.Round(Math.Clamp(val + (decimal)delta, min, max), decimals);
        }

        if (injectNewFamily || rng.NextDouble() < mutationRate * 0.45)
        {
            var swingFams = Enum.GetValues<SwingStrategyFamily>();
            var posFams = Enum.GetValues<PositionalStrategyFamily>();
            if (g.Mode == StrategyMode.Swing) g.SwingFamily = swingFams[rng.Next(swingFams.Length)];
            else g.PositionalFamily = posFams[rng.Next(posFams.Length)];
        }

        if (rng.NextDouble() < mutationRate * 0.35)
        {
            var stops = Enum.GetValues<StopLossMethodology>();
            g.StopMethod = stops[rng.Next(stops.Length)];
        }
        if (rng.NextDouble() < mutationRate * 0.35)
        {
            var targets = Enum.GetValues<TargetMethodology>();
            g.TargetMethod = targets[rng.Next(targets.Length)];
        }

        g.RsiMin = Perturb(g.RsiMin, 8m, 30m, 58m, 1);
        g.RsiMax = Math.Max(g.RsiMin + 10m, Perturb(g.RsiMax, 9m, 55m, 82m, 1));
        g.MinVolumeRatio = Perturb(g.MinVolumeRatio, 0.40m, 0.75m, 1.85m, 2);
        g.MinRelativeStrengthPct = Perturb(g.MinRelativeStrengthPct, 3.0m, -2m, 8m, 1);
        g.MinCrossSectionalMomentumPct = Perturb(g.MinCrossSectionalMomentumPct, 18m, 25m, 85m, 0);
        g.MaxAnnualizedVolatilityPct = Perturb(g.MaxAnnualizedVolatilityPct, 12m, 30m, 75m, 0);
        g.MinAvgDailyTurnoverCrores = Perturb(g.MinAvgDailyTurnoverCrores, 3.0m, 1.0m, 15.0m, 1);
        g.VolatilitySqueezeMaxWidthPct = Perturb(g.VolatilitySqueezeMaxWidthPct, 4.0m, 5m, 18m, 1);
        g.AtrStopMultiplier = Perturb(g.AtrStopMultiplier, 0.45m, 1.0m, 2.6m, 2);
        g.Target1R = Perturb(g.Target1R, 0.5m, 1.2m, 2.8m, 2);
        g.Target2R = Math.Max(g.Target1R + 0.5m, Perturb(g.Target2R, 0.8m, 1.8m, 4.5m, 2));

        if (rng.NextDouble() < mutationRate)
        {
            int minHold = g.Mode == StrategyMode.Positional ? 16 : 5;
            int maxHold = g.Mode == StrategyMode.Positional ? 50 : 20;
            g.MaxHoldingBars = Math.Clamp(g.MaxHoldingBars + rng.Next(-5, 6), minHold, maxHold);
        }

        if (rng.NextDouble() < mutationRate * 0.4) g.AllowInWeakBullish = !g.AllowInWeakBullish;
        if (rng.NextDouble() < mutationRate * 0.4) g.AllowInSideways = !g.AllowInSideways;
        if (rng.NextDouble() < mutationRate * 0.25) g.AllowInWeakBearish = !g.AllowInWeakBearish;
        if (rng.NextDouble() < mutationRate * 0.4) g.RequireEma20AboveEma50 = !g.RequireEma20AboveEma50;
        if (rng.NextDouble() < mutationRate * 0.35) g.RequireAboveEma200 = !g.RequireAboveEma200;
        if (rng.NextDouble() < mutationRate * 0.4) g.RequireMacdPositive = !g.RequireMacdPositive;
        if (rng.NextDouble() < mutationRate * 0.3) g.TrailToBreakevenOnT1 = !g.TrailToBreakevenOnT1;
        if (rng.NextDouble() < mutationRate * 0.3) g.UsePartialExitAtT1 = !g.UsePartialExitAtT1;

        ApplyTargetRegimeConstraints(g, targetMarketRegime);
        return g;
    }

    public StrategyGenome Crossover(StrategyGenome a, StrategyGenome b, Random rng, string targetMarketRegime = "all")
    {
        bool pick(double p = 0.5) => rng.NextDouble() < p;

        var mode = pick() ? a.Mode : b.Mode;
        decimal rsiMin = pick() ? a.RsiMin : b.RsiMin;
        decimal rsiMax = Math.Max(rsiMin + 10m, pick() ? a.RsiMax : b.RsiMax);
        decimal t1 = pick() ? a.Target1R : b.Target1R;
        decimal t2 = Math.Max(t1 + 0.5m, pick() ? a.Target2R : b.Target2R);

        var g = new StrategyGenome
        {
            Origin = "Crossover",
            Mode = mode,
            SwingFamily = pick() ? a.SwingFamily : b.SwingFamily,
            PositionalFamily = pick() ? a.PositionalFamily : b.PositionalFamily,
            AllowInStrongBullish = a.AllowInStrongBullish || b.AllowInStrongBullish,
            AllowInWeakBullish = pick() ? a.AllowInWeakBullish : b.AllowInWeakBullish,
            AllowInSideways = pick() ? a.AllowInSideways : b.AllowInSideways,
            AllowInWeakBearish = pick() ? a.AllowInWeakBearish : b.AllowInWeakBearish,
            AllowInStrongBearish = pick() ? a.AllowInStrongBearish : b.AllowInStrongBearish,
            RsiMin = rsiMin,
            RsiMax = rsiMax,
            MinVolumeRatio = pick() ? a.MinVolumeRatio : b.MinVolumeRatio,
            MinRelativeStrengthPct = pick() ? a.MinRelativeStrengthPct : b.MinRelativeStrengthPct,
            MinCrossSectionalMomentumPct = pick() ? a.MinCrossSectionalMomentumPct : b.MinCrossSectionalMomentumPct,
            MaxAnnualizedVolatilityPct = pick() ? a.MaxAnnualizedVolatilityPct : b.MaxAnnualizedVolatilityPct,
            MinAvgDailyTurnoverCrores = pick() ? a.MinAvgDailyTurnoverCrores : b.MinAvgDailyTurnoverCrores,
            VolatilitySqueezeMaxWidthPct = pick() ? a.VolatilitySqueezeMaxWidthPct : b.VolatilitySqueezeMaxWidthPct,
            StopMethod = pick() ? a.StopMethod : b.StopMethod,
            TargetMethod = pick() ? a.TargetMethod : b.TargetMethod,
            AtrStopMultiplier = pick() ? a.AtrStopMultiplier : b.AtrStopMultiplier,
            Target1R = t1,
            Target2R = t2,
            MaxHoldingBars = mode == StrategyMode.Positional
                ? Math.Clamp((a.MaxHoldingBars + b.MaxHoldingBars) / 2, 16, 50)
                : Math.Clamp((a.MaxHoldingBars + b.MaxHoldingBars) / 2, 5, 20),
            RequireEma20AboveEma50 = pick() ? a.RequireEma20AboveEma50 : b.RequireEma20AboveEma50,
            RequireEma50AboveEma200 = pick() ? a.RequireEma50AboveEma200 : b.RequireEma50AboveEma200,
            RequireAboveEma200 = pick() ? a.RequireAboveEma200 : b.RequireAboveEma200,
            RequireMacdPositive = pick() ? a.RequireMacdPositive : b.RequireMacdPositive,
            TrailToBreakevenOnT1 = pick() ? a.TrailToBreakevenOnT1 : b.TrailToBreakevenOnT1,
            UsePartialExitAtT1 = pick() ? a.UsePartialExitAtT1 : b.UsePartialExitAtT1
        };

        ApplyTargetRegimeConstraints(g, targetMarketRegime);
        return g;
    }

    public void ApplyTargetRegimeConstraints(StrategyGenome g, string targetMarketRegime)
    {
        string norm = NormalizeTargetRegime(targetMarketRegime);
        switch (norm)
        {
            case "strong_bullish":
                g.AllowInStrongBullish = true;
                g.AllowInWeakBullish = false;
                g.AllowInSideways = false;
                g.AllowInWeakBearish = false;
                g.AllowInStrongBearish = false;
                break;
            case "weak_bullish":
                g.AllowInStrongBullish = false;
                g.AllowInWeakBullish = true;
                g.AllowInSideways = false;
                g.AllowInWeakBearish = false;
                g.AllowInStrongBearish = false;
                break;
            case "sideways":
                g.AllowInStrongBullish = false;
                g.AllowInWeakBullish = false;
                g.AllowInSideways = true;
                g.AllowInWeakBearish = false;
                g.AllowInStrongBearish = false;
                break;
            case "bearish":
                g.AllowInStrongBullish = false;
                g.AllowInWeakBullish = false;
                g.AllowInSideways = false;
                g.AllowInWeakBearish = true;
                g.AllowInStrongBearish = true;
                break;
        }

        g.ComplexityScore = _genomeService.ComputeComplexity(g);
        g.Summary = _genomeService.DescribeGenome(g);
    }

    public static string NormalizeTargetRegime(string? regime)
    {
        if (string.IsNullOrWhiteSpace(regime)) return "all";
        return regime.Trim().ToLowerInvariant() switch
        {
            "strong_bullish" or "strong_bull" or "bull" or "bullish" => "strong_bullish",
            "weak_bullish" or "weak_bull" or "slight_bull" => "weak_bullish",
            "sideways" or "range" => "sideways",
            "bearish" or "bear" or "weak_bearish" or "strong_bearish" => "bearish",
            _ => "all"
        };
    }

    private StrategyGenome BuildQuantSeed(
        StrategyMode mode,
        SwingStrategyFamily swingFam,
        PositionalStrategyFamily posFam,
        decimal minMomRank,
        decimal maxVol,
        decimal minVolRatio,
        decimal rsiMin,
        decimal rsiMax,
        decimal atrMult,
        decimal t1R,
        decimal t2R,
        int maxHold,
        bool allowSideways,
        bool requireAbove200)
    {
        var g = new StrategyGenome
        {
            Origin = "QuantSeed",
            Mode = mode,
            SwingFamily = swingFam,
            PositionalFamily = posFam,
            AllowInStrongBullish = true,
            AllowInWeakBullish = true,
            AllowInSideways = allowSideways,
            AllowInWeakBearish = false,
            AllowInStrongBearish = false,
            MinCrossSectionalMomentumPct = minMomRank,
            MaxAnnualizedVolatilityPct = maxVol,
            MinAvgDailyTurnoverCrores = 1.5m,
            MinVolumeRatio = minVolRatio,
            RsiMin = rsiMin,
            RsiMax = rsiMax,
            StopMethod = StopLossMethodology.AtrAndSupportHybrid,
            TargetMethod = TargetMethodology.TrailingTrendRunner,
            AtrStopMultiplier = atrMult,
            Target1R = t1R,
            Target2R = t2R,
            MaxHoldingBars = maxHold,
            RequireEma20AboveEma50 = mode == StrategyMode.Swing,
            RequireEma50AboveEma200 = false,
            RequireAboveEma200 = requireAbove200,
            RequireMacdPositive = false,
            TrailToBreakevenOnT1 = true,
            UsePartialExitAtT1 = true
        };
        g.ComplexityScore = _genomeService.ComputeComplexity(g);
        g.Summary = _genomeService.DescribeGenome(g);
        return g;
    }
}
