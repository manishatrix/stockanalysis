using IndianStockAnalyzer.Models;

namespace IndianStockAnalyzer.Services;

public interface IPositionSizingService
{
    PositionSizingResult Calculate(PositionSizingRequest request);
}

public class PositionSizingService : IPositionSizingService
{
    public PositionSizingResult Calculate(PositionSizingRequest request)
    {
        decimal capital = Math.Max(0m, request.Capital);
        decimal riskPct = Math.Clamp(request.RiskPerTradePercent, 0.1m, 10m);
        decimal maxPortExpPct = Math.Clamp(request.MaxPortfolioExposurePercent, 5m, 100m);
        decimal maxSecExpPct = Math.Clamp(request.MaxSectorExposurePercent, 5m, 100m);
        int maxPositions = Math.Max(1, request.MaxConcurrentPositions);

        decimal entry = request.EntryPrice;
        decimal sl = request.StopLossPrice;
        decimal riskPerShare = entry - sl;

        if (capital <= 0m || entry <= 0m || riskPerShare <= 0m)
        {
            return new PositionSizingResult
            {
                CanOpenPosition = false,
                ConstraintApplied = "Invalid entry, stop loss, or capital",
                Guidance = "Entry price must be strictly above Stop Loss and Trading Capital must be positive."
            };
        }

        if (request.CurrentOpenPositions >= maxPositions)
        {
            return new PositionSizingResult
            {
                MaxPermittedLoss = Math.Round(capital * (riskPct / 100m), 2),
                RiskPerShare = Math.Round(riskPerShare, 2),
                RiskPercent = Math.Round((riskPerShare / entry) * 100m, 2),
                CanOpenPosition = false,
                IsCappedByConstraint = true,
                ConstraintApplied = $"Max concurrent positions reached ({request.CurrentOpenPositions}/{maxPositions})",
                Guidance = "Close or trim an existing position before opening a new trade."
            };
        }

        decimal maxPermittedLoss = capital * (riskPct / 100m);
        int riskBasedQty = (int)Math.Floor(maxPermittedLoss / riskPerShare);

        decimal maxPortfolioValue = capital * (maxPortExpPct / 100m);
        decimal remainingPortfolioBudget = Math.Max(0m, maxPortfolioValue - request.CurrentPortfolioExposureValue);

        decimal maxSectorValue = capital * (maxSecExpPct / 100m);
        decimal remainingSectorBudget = Math.Max(0m, maxSectorValue - request.CurrentSectorExposureValue);

        int maxQtyByPortfolio = (int)Math.Floor(remainingPortfolioBudget / entry);
        int maxQtyBySector = (int)Math.Floor(remainingSectorBudget / entry);
        int maxQtyByCash = (int)Math.Floor(capital / entry);

        int recommendedQty = Math.Min(riskBasedQty, Math.Min(maxQtyByPortfolio, Math.Min(maxQtyBySector, maxQtyByCash)));
        recommendedQty = Math.Max(0, recommendedQty);

        string constraint = "None (Risk-Based)";
        bool isCapped = false;
        if (recommendedQty < riskBasedQty)
        {
            isCapped = true;
            if (maxQtyBySector <= maxQtyByPortfolio && maxQtyBySector <= maxQtyByCash)
            {
                constraint = $"Sector exposure limit ({maxSecExpPct:N0}%)";
            }
            else if (maxQtyByPortfolio <= maxQtyByCash)
            {
                constraint = $"Max portfolio exposure ({maxPortExpPct:N0}%)";
            }
            else
            {
                constraint = "Available capital";
            }
        }

        decimal positionValue = Math.Round(recommendedQty * entry, 2);
        decimal actualRiskAmt = Math.Round(recommendedQty * riskPerShare, 2);
        decimal actualRiskPct = capital > 0m ? Math.Round((actualRiskAmt / capital) * 100m, 2) : 0m;
        decimal allocationPct = capital > 0m ? Math.Round((positionValue / capital) * 100m, 2) : 0m;
        decimal riskPctOfEntry = Math.Round((riskPerShare / entry) * 100m, 2);

        return new PositionSizingResult
        {
            MaxPermittedLoss = Math.Round(maxPermittedLoss, 2),
            RiskPerShare = Math.Round(riskPerShare, 2),
            RiskPercent = riskPctOfEntry,
            RiskBasedQuantity = riskBasedQty,
            RecommendedQuantity = recommendedQty,
            PositionValue = positionValue,
            PortfolioAllocationPercent = allocationPct,
            ActualRiskAmount = actualRiskAmt,
            ActualRiskPercent = actualRiskPct,
            IsCappedByConstraint = isCapped,
            ConstraintApplied = constraint,
            CanOpenPosition = recommendedQty > 0,
            Guidance = recommendedQty == 0
                ? $"Cannot open position under {constraint}. Free exposure or widen capital budget."
                : isCapped
                    ? $"Risk model allows {riskBasedQty} shares, capped to {recommendedQty} shares by {constraint}."
                    : $"Buy up to {recommendedQty} shares (₹{positionValue:N0}, {allocationPct:N1}% of capital) risking ₹{actualRiskAmt:N0} ({actualRiskPct:N2}%)."
        };
    }
}
