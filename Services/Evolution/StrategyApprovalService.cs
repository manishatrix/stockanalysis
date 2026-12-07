using IndianStockAnalyzer.Models;

namespace IndianStockAnalyzer.Services.Evolution;

public interface IStrategyApprovalService
{
    (StrategyApprovalStatus Status, string Reason) EvaluateUniverseApproval(WalkForwardValidationReport validation);

    (string ApprovalStatus, bool Approved, int CalibratedProbPct, int SampleSize, string Reliability, string Rationale) EvaluateStockApproval(
        StockBacktestOutcome fullOutcome,
        StockBacktestOutcome wfOutcome,
        StockBacktestOutcome holdoutOutcome,
        bool eligible,
        bool entryTriggeredNow);
}

/// <summary>
/// Enforces statistical sample size, multi-period consistency, drawdown limits, and untouched
/// holdout confirmation before approving a strategy or stock for paper trading.
/// </summary>
public class StrategyApprovalService : IStrategyApprovalService
{
    public (StrategyApprovalStatus Status, string Reason) EvaluateUniverseApproval(WalkForwardValidationReport v)
    {
        if (v.Folds.Count == 0 || v.AggregateWalkForward.TotalTrades < 30 || v.FinalHoldoutMetrics.TotalTrades < 10)
        {
            return (
                StrategyApprovalStatus.InsufficientEvidence,
                $"Insufficient unseen samples (WF trades: {v.AggregateWalkForward.TotalTrades}, Holdout trades: {v.FinalHoldoutMetrics.TotalTrades}).");
        }

        bool wfPositive = v.AggregateWalkForward.PortfolioCagrPercent > 0m && v.AggregateWalkForward.ProfitFactor >= 1.10m;
        bool holdoutPositive = v.FinalHoldoutMetrics.PortfolioCagrPercent > 0m && v.FinalHoldoutMetrics.ProfitFactor >= 1.05m;
        bool drawdownControlled = v.FinalHoldoutMetrics.PortfolioMaxDrawdownPercent <= 28m && v.AggregateWalkForward.PortfolioMaxDrawdownPercent <= 32m;
        bool lowOverfit = v.ProbabilityOfBacktestOverfittingPercent <= 48m;
        bool stableFolds = v.Folds.Count(f => f.ValidationMetrics.PortfolioCagrPercent > 0m) >= Math.Max(1, v.Folds.Count - 1);

        if (wfPositive && holdoutPositive && drawdownControlled && lowOverfit && stableFolds)
        {
            return (
                StrategyApprovalStatus.ApprovedForPaperTrading,
                $"Approved for paper trading: WF CAGR {v.AggregateWalkForward.PortfolioCagrPercent:+0.0;-0.0}%, Holdout CAGR {v.FinalHoldoutMetrics.PortfolioCagrPercent:+0.0;-0.0}%, Holdout Sharpe {v.FinalHoldoutMetrics.PortfolioSharpeRatio:N2}, PBO {v.ProbabilityOfBacktestOverfittingPercent:N1}%.");
        }

        var reasons = new List<string>();
        if (!wfPositive) reasons.Add($"WF CAGR/PF weak ({v.AggregateWalkForward.PortfolioCagrPercent:N1}% / PF {v.AggregateWalkForward.ProfitFactor:N2})");
        if (!holdoutPositive) reasons.Add($"Holdout CAGR/PF negative ({v.FinalHoldoutMetrics.PortfolioCagrPercent:N1}% / PF {v.FinalHoldoutMetrics.ProfitFactor:N2})");
        if (!drawdownControlled) reasons.Add($"Excessive drawdown (Holdout {v.FinalHoldoutMetrics.PortfolioMaxDrawdownPercent:N1}%)");
        if (!lowOverfit) reasons.Add($"High PBO ({v.ProbabilityOfBacktestOverfittingPercent:N1}%)");
        if (!stableFolds) reasons.Add("Unstable across chronological walk-forward folds");

        return (StrategyApprovalStatus.Rejected, $"Rejected: {string.Join("; ", reasons)}.");
    }

    public (string ApprovalStatus, bool Approved, int CalibratedProbPct, int SampleSize, string Reliability, string Rationale) EvaluateStockApproval(
        StockBacktestOutcome fullOutcome,
        StockBacktestOutcome wfOutcome,
        StockBacktestOutcome holdoutOutcome,
        bool eligible,
        bool entryTriggeredNow)
    {
        if (!eligible || fullOutcome.TotalTrades < 4)
        {
            return (
                "INSUFFICIENT EVIDENCE",
                false,
                0,
                fullOutcome.TotalTrades,
                "Insufficient",
                !eligible
                    ? "Insufficient clean historical OHLCV bars for statistical evaluation."
                    : $"Only {fullOutcome.TotalTrades} historical trades (< 4 minimum sample size).");
        }

        // Calibrate probability strictly from unseen outcomes (Walk-Forward + Holdout) rather than in-sample curve fit
        var unseenTrades = wfOutcome.Trades.Concat(holdoutOutcome.Trades).ToList();
        int unseenSample = unseenTrades.Count;
        double unseenWinRate = unseenSample > 0
            ? (double)unseenTrades.Count(t => t.NetReturnFraction > 0) / unseenSample * 100.0
            : (double)fullOutcome.WinningTrades / fullOutcome.TotalTrades * 100.0;

        // Laplace-smoothed Bayesian posterior around 50% prior so small samples don't produce extreme 100%/0% probabilities
        int sampleWins = unseenSample > 0
            ? unseenTrades.Count(t => t.NetReturnFraction > 0)
            : fullOutcome.WinningTrades;
        int sampleN = unseenSample > 0 ? unseenSample : fullOutcome.TotalTrades;
        double smoothedProb = ((sampleWins + 3.0) / (sampleN + 6.0)) * 100.0;
        int calibratedProb = Math.Clamp((int)Math.Round(smoothedProb), 15, 85);

        string reliability = sampleN switch
        {
            >= 15 => "High",
            >= 10 => "Moderate",
            _ => "Low"
        };

        bool enoughUnseen = unseenSample >= 10;
        if (!enoughUnseen)
        {
            return (
                "INSUFFICIENT EVIDENCE",
                false,
                calibratedProb,
                sampleN,
                reliability,
                $"Only {sampleN} unseen validation trades (< 10 required for statistical approval).");
        }

        bool wfHealthy = wfOutcome.TotalTrades == 0 || (wfOutcome.NetReturnPct >= 3.0 && wfOutcome.ProfitFactor >= 1.10);
        bool holdoutHealthy = holdoutOutcome.TotalTrades == 0 || holdoutOutcome.NetReturnPct >= 3.0;
        bool fullHealthy = fullOutcome.NetReturnPct > 0 && fullOutcome.ProfitFactor >= 1.15 && fullOutcome.MaxDrawdownPct <= 35.0;

        bool approved = fullHealthy && wfHealthy && holdoutHealthy && calibratedProb >= 55 && unseenWinRate >= 50.0;
        string status = approved ? "APPROVED FOR PAPER TRADING" : "REJECTED";
        string rationale = approved
            ? $"Unseen prob {calibratedProb}% / raw win {unseenWinRate:N0}% (n={sampleN}, {reliability} reliability); WF {wfOutcome.NetReturnPct:+0.0;-0.0}%, Holdout {holdoutOutcome.NetReturnPct:+0.0;-0.0}%, Full {fullOutcome.NetReturnPct:+0.0;-0.0}% (PF {fullOutcome.ProfitFactor:N2}){(entryTriggeredNow ? " · Signal Active" : "")}."
            : $"Failed statistical gate (prob {calibratedProb}%, n={sampleN}): Full {fullOutcome.NetReturnPct:+0.0;-0.0}% (PF {fullOutcome.ProfitFactor:N2}), WF {wfOutcome.NetReturnPct:+0.0;-0.0}%, Holdout {holdoutOutcome.NetReturnPct:+0.0;-0.0}%.";

        return (status, approved, calibratedProb, sampleN, reliability, rationale);
    }
}
