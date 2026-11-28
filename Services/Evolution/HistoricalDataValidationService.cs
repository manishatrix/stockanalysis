using IndianStockAnalyzer.Models;

namespace IndianStockAnalyzer.Services.Evolution;

public interface IHistoricalDataValidationService
{
    (List<StockQuote> CleanQuotes, StockDataReadinessItem Readiness) ValidateStockHistory(
        StockMetadata metadata,
        List<StockQuote>? rawQuotes,
        bool corporateActionsAdjusted,
        bool fetchFailed,
        string? fetchError = null);

    UniverseDataReadinessReport BuildUniverseReadinessReport(
        IEnumerable<StockDataReadinessItem> items,
        int totalConstituents);
}

public class HistoricalDataValidationService : IHistoricalDataValidationService
{
    private const int MinSwingTradingBars = 90;
    private const int MinPositionalTradingBars = 220;

    public (List<StockQuote> CleanQuotes, StockDataReadinessItem Readiness) ValidateStockHistory(
        StockMetadata metadata,
        List<StockQuote>? rawQuotes,
        bool corporateActionsAdjusted,
        bool fetchFailed,
        string? fetchError = null)
    {
        if (fetchFailed || rawQuotes == null || rawQuotes.Count == 0)
        {
            return (new List<StockQuote>(), new StockDataReadinessItem
            {
                Symbol = metadata.Symbol,
                CompanyName = metadata.Name,
                Sector = metadata.Sector,
                Category = metadata.Category,
                ValidTradingBars = 0,
                MissingDataPercent = 100m,
                CorporateActionStatus = "Unavailable",
                DataQualityStatus = "Unavailable",
                EligibleForSwing = false,
                EligibleForPositional = false,
                IneligibilityReason = string.IsNullOrWhiteSpace(fetchError)
                    ? "No historical OHLCV bars returned from data provider."
                    : $"Provider fetch error: {fetchError}"
            });
        }

        int invalidRemoved = 0;
        var validList = new List<StockQuote>(rawQuotes.Count);
        foreach (var q in rawQuotes)
        {
            if (q == null ||
                q.Open <= 0m || q.High <= 0m || q.Low <= 0m || q.Close <= 0m ||
                q.High < q.Low || q.Volume < 0)
            {
                invalidRemoved++;
                continue;
            }

            decimal fixedHigh = Math.Max(q.High, Math.Max(q.Open, q.Close));
            decimal fixedLow = Math.Min(q.Low, Math.Min(q.Open, q.Close));

            validList.Add(new StockQuote
            {
                Date = q.Date.Date,
                Open = q.Open,
                High = fixedHigh,
                Low = fixedLow,
                Close = q.Close,
                Volume = q.Volume,
                AdjustedClose = q.AdjustedClose
            });
        }

        // Deduplicate by calendar date (keep latest) and sort strictly ascending
        var ordered = validList
            .GroupBy(q => q.Date)
            .Select(g => g.Last())
            .OrderBy(q => q.Date)
            .ToList();

        int duplicatesRemoved = Math.Max(0, validList.Count - ordered.Count);

        if (ordered.Count == 0)
        {
            return (ordered, new StockDataReadinessItem
            {
                Symbol = metadata.Symbol,
                CompanyName = metadata.Name,
                Sector = metadata.Sector,
                Category = metadata.Category,
                InvalidCandlesRemoved = invalidRemoved,
                DuplicateCandlesRemoved = duplicatesRemoved,
                MissingDataPercent = 100m,
                CorporateActionStatus = "Invalid OHLCV",
                DataQualityStatus = "Unavailable",
                EligibleForSwing = false,
                EligibleForPositional = false,
                IneligibilityReason = "All historical candles failed OHLCV integrity checks."
            });
        }

        // Estimate expected NSE trading days (~248 per year across span) to compute missing data %
        DateTime first = ordered[0].Date;
        DateTime last = ordered[^1].Date;
        double spanDays = Math.Max(1.0, (last - first).TotalDays);
        int expectedTradingBars = Math.Max(ordered.Count, (int)Math.Round(spanDays * (248.0 / 365.25)));
        decimal missingPct = expectedTradingBars > 0
            ? Math.Round(Math.Clamp((decimal)(expectedTradingBars - ordered.Count) / expectedTradingBars * 100m, 0m, 100m), 1)
            : 0m;

        // Detect unadjusted split/bonus jumps (>48% single-day discontinuity without adjustment flag)
        bool suspiciousUnadjustedJump = false;
        if (!corporateActionsAdjusted)
        {
            for (int i = 1; i < ordered.Count; i++)
            {
                decimal ratio = ordered[i].Close / ordered[i - 1].Close;
                if (ratio < 0.45m || ratio > 2.2m)
                {
                    suspiciousUnadjustedJump = true;
                    break;
                }
            }
        }

        bool swingEligible = ordered.Count >= MinSwingTradingBars && missingPct <= 20m;
        bool positionalEligible = ordered.Count >= MinPositionalTradingBars && missingPct <= 20m;

        string qualityStatus = ordered.Count >= MinPositionalTradingBars && missingPct <= 8m && !suspiciousUnadjustedJump
            ? "Valid"
            : swingEligible
                ? (suspiciousUnadjustedJump ? "Degraded (Check Splits)" : "PartialHistory")
                : "Degraded";

        string reason = string.Empty;
        if (!swingEligible)
        {
            reason = ordered.Count < MinSwingTradingBars
                ? $"Only {ordered.Count} valid bars (< {MinSwingTradingBars} required for swing)."
                : $"Missing data {missingPct:N1}% exceeds 20% limit.";
        }
        else if (!positionalEligible)
        {
            reason = $"Eligible for Swing; {ordered.Count} bars (< {MinPositionalTradingBars} required for positional).";
        }

        var item = new StockDataReadinessItem
        {
            Symbol = metadata.Symbol,
            CompanyName = metadata.Name,
            Sector = metadata.Sector,
            Category = metadata.Category,
            FirstBarDate = first,
            LastBarDate = last,
            ValidTradingBars = ordered.Count,
            DuplicateCandlesRemoved = duplicatesRemoved,
            InvalidCandlesRemoved = invalidRemoved,
            MissingDataPercent = missingPct,
            CorporateActionStatus = corporateActionsAdjusted
                ? "AdjClose Normalized"
                : (suspiciousUnadjustedJump ? "Potential Unadjusted Jump" : "No Splits Detected"),
            DataQualityStatus = qualityStatus,
            EligibleForSwing = swingEligible,
            EligibleForPositional = positionalEligible,
            IneligibilityReason = reason
        };

        return (ordered, item);
    }

    public UniverseDataReadinessReport BuildUniverseReadinessReport(
        IEnumerable<StockDataReadinessItem> items,
        int totalConstituents)
    {
        var list = items.OrderBy(i => i.Symbol, StringComparer.OrdinalIgnoreCase).ToList();
        return new UniverseDataReadinessReport
        {
            GeneratedAtUtc = DateTime.UtcNow,
            TotalConstituents = Math.Max(totalConstituents, list.Count),
            AvailableStocks = list.Count(i => i.ValidTradingBars > 0),
            UnavailableStocks = list.Count(i => i.ValidTradingBars == 0),
            SwingEligibleCount = list.Count(i => i.EligibleForSwing),
            PositionalEligibleCount = list.Count(i => i.EligibleForPositional),
            CorporateActionsAdjustedCount = list.Count(i => i.CorporateActionStatus == "AdjClose Normalized"),
            Stocks = list
        };
    }
}
