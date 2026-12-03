using IndianStockAnalyzer.Models;

namespace IndianStockAnalyzer.Services.Evolution;

public interface IFitnessEvaluationService
{
    decimal ComputeCompositeFitness(
        StrategyPerformanceMetrics inSample,
        StrategyPerformanceMetrics? walkForward,
        int complexityScore);
}

/// <summary>
/// Multi-objective normalized composite fitness function that rewards sustainable risk-adjusted
/// net-of-cost CAGR, Sharpe/Sortino, positive stock breadth, median return, and regime stability,
/// while penalizing drawdowns, sparse samples, over-trading, complexity, and OOS degradation.
/// </summary>
public class FitnessEvaluationService : IFitnessEvaluationService
{
    public decimal ComputeCompositeFitness(
        StrategyPerformanceMetrics inSample,
        StrategyPerformanceMetrics? walkForward,
        int complexityScore)
    {
        var primary = walkForward ?? inSample;
        var penalties = new List<string>();

        int minTrades = primary.StocksEvaluated >= 100 ? 80 : 20;
        int minStocks = primary.StocksEvaluated >= 100 ? 35 : 10;

        if (primary.TotalTrades < minTrades || primary.StocksWithTrades < minStocks)
        {
            primary.PenaltyReasons.Add($"Insufficient trade sample ({primary.TotalTrades}<{minTrades} trades or {primary.StocksWithTrades}<{minStocks} stocks).");
            primary.CompositeFitness = 2.0m;
            return 2.0m;
        }

        // Normalized [0..100] components including Calmar (CAGR / MaxDD)
        decimal calmar = primary.PortfolioMaxDrawdownPercent > 1m
            ? primary.PortfolioCagrPercent / primary.PortfolioMaxDrawdownPercent
            : primary.PortfolioCagrPercent;

        decimal cagrScore = Math.Clamp(35m + primary.PortfolioCagrPercent * 2.1m, 0m, 100m);
        decimal sharpeScore = Math.Clamp(35m + primary.PortfolioSharpeRatio * 24m, 0m, 100m);
        decimal sortinoScore = Math.Clamp(35m + primary.PortfolioSortinoRatio * 18m, 0m, 100m);
        decimal calmarScore = Math.Clamp(35m + calmar * 22m, 0m, 100m);
        decimal breadthScore = Math.Clamp(primary.PositiveStocksBreadthPercent, 0m, 100m);
        decimal medianScore = Math.Clamp(45m + primary.EqualWeightedMedianReturnPercent * 2.5m, 0m, 100m);
        decimal pfScore = Math.Clamp((primary.ProfitFactor - 0.8m) * 45m, 0m, 100m);
        decimal winRateScore = Math.Clamp(primary.WinRatePercent, 0m, 100m);
        decimal regimeConsistency = Math.Clamp(primary.RegimeConsistencyScore, 0m, 100m);

        decimal baseScore =
            (0.20m * cagrScore) +
            (0.17m * sharpeScore) +
            (0.10m * sortinoScore) +
            (0.10m * calmarScore) +
            (0.15m * breadthScore) +
            (0.08m * medianScore) +
            (0.08m * pfScore) +
            (0.06m * winRateScore) +
            (0.06m * regimeConsistency);

        decimal penalty = 0m;

        // 1. Excessive drawdown penalty
        if (primary.PortfolioMaxDrawdownPercent > 15m)
        {
            decimal ddPen = (primary.PortfolioMaxDrawdownPercent - 15m) * 1.15m;
            penalty += ddPen;
            penalties.Add($"Drawdown penalty (-{ddPen:N1})");
        }

        // 2. Insufficient universe coverage penalty (dependence on small number of stocks)
        decimal coverageRatio = primary.StocksEvaluated > 0
            ? (decimal)primary.StocksWithTrades / primary.StocksEvaluated
            : 0m;
        if (coverageRatio < 0.35m)
        {
            decimal covPen = (0.35m - coverageRatio) * 45m;
            penalty += covPen;
            penalties.Add($"Low stock breadth (-{covPen:N1})");
        }

        // 3. Excessive annual turnover cost penalty (Section 12.1: cap at 12x annual portfolio turnover)
        if (primary.TurnoverRatio > 12m)
        {
            decimal turnPen = Math.Min(15m, (primary.TurnoverRatio - 12m) * 0.55m);
            penalty += turnPen;
            penalties.Add($"High annual turnover ({primary.TurnoverRatio:N1}x > 12x cap: -{turnPen:N1})");
        }

        // 4. Complexity penalty
        if (complexityScore > 7)
        {
            decimal compPen = (complexityScore - 7) * 1.8m;
            penalty += compPen;
            penalties.Add($"Complexity penalty (-{compPen:N1})");
        }

        // 5. Out-of-sample / Walk-Forward degradation penalty
        if (walkForward != null && inSample.PortfolioCagrPercent > 0m)
        {
            decimal deg = inSample.PortfolioCagrPercent - walkForward.PortfolioCagrPercent;
            if (deg > 6m)
            {
                decimal degPen = Math.Min(22m, (deg - 6m) * 0.85m);
                penalty += degPen;
                penalties.Add($"OOS degradation (-{degPen:N1})");
            }
        }

        // 6. Regime instability penalty
        if (primary.RegimeConsistencyScore < 45m)
        {
            decimal regPen = (45m - primary.RegimeConsistencyScore) * 0.25m;
            penalty += regPen;
            penalties.Add($"Regime instability (-{regPen:N1})");
        }

        decimal finalFitness = Math.Round(Math.Clamp(baseScore - penalty, 0m, 100m), 2);
        primary.PenaltyReasons = penalties;
        primary.CompositeFitness = finalFitness;
        return finalFitness;
    }
}
