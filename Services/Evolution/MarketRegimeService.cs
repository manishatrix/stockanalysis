using IndianStockAnalyzer.Models;

namespace IndianStockAnalyzer.Services.Evolution;

public interface IMarketRegimeService
{
    (Dictionary<DateTime, double> NiftyCloseByDate, Dictionary<DateTime, MacroRegime5> RegimeByDate) BuildCausalRegimeTimeline(
        UniverseHistoricalDataset dataset);
}

/// <summary>
/// Classifies every historical trading date into 5 macro market regimes
/// (StrongBullish, WeakBullish, Sideways, WeakBearish, StrongBearish) strictly from
/// information available up to that date: Nifty 50 EMAs, India VIX, Nifty 500 breadth (% > 50 EMA),
/// and cross-sectional Advance/Decline ratio.
/// </summary>
public class MarketRegimeService : IMarketRegimeService
{
    public (Dictionary<DateTime, double> NiftyCloseByDate, Dictionary<DateTime, MacroRegime5> RegimeByDate) BuildCausalRegimeTimeline(
        UniverseHistoricalDataset dataset)
    {
        var nifty = dataset.BenchmarkNifty50Quotes
            .OrderBy(q => q.Date)
            .GroupBy(q => q.Date.Date)
            .Select(g => g.Last())
            .ToList();

        var niftyCloseMap = nifty.ToDictionary(q => q.Date, q => (double)q.Close);
        var regimeMap = new Dictionary<DateTime, MacroRegime5>();

        if (nifty.Count == 0)
        {
            return (niftyCloseMap, regimeMap);
        }

        var vixMap = dataset.IndiaVixQuotes
            .GroupBy(q => q.Date.Date)
            .ToDictionary(g => g.Key, g => (double)g.Last().Close);

        // Precompute cross-sectional daily advance/decline & >50EMA breadth across Nifty 500 by date (strictly causal)
        var breadthStatsByDate = new Dictionary<DateTime, (int Advances, int Declines, int Above50Ema, int Total)>();
        foreach (var stock in dataset.Stocks.Values)
        {
            var q = stock.Quotes;
            if (q.Count < 60) continue;
            var closes = q.Select(x => (double)x.Close).ToArray();
            var ema50 = TechnicalIndicatorService.RollingEma(closes, 50);
            for (int i = 1; i < q.Count; i++)
            {
                var dt = q[i].Date.Date;
                breadthStatsByDate.TryGetValue(dt, out var cur);
                int adv = cur.Advances + (closes[i] > closes[i - 1] ? 1 : 0);
                int dec = cur.Declines + (closes[i] < closes[i - 1] ? 1 : 0);
                int abv = cur.Above50Ema + (i >= 50 && closes[i] > ema50[i] ? 1 : 0);
                int tot = cur.Total + 1;
                breadthStatsByDate[dt] = (adv, dec, abv, tot);
            }
        }

        var niftyCloses = nifty.Select(q => (double)q.Close).ToArray();
        var niftyEma50 = TechnicalIndicatorService.RollingEma(niftyCloses, 50);
        var niftyEma200 = TechnicalIndicatorService.RollingEma(niftyCloses, 200);

        for (int i = 0; i < nifty.Count; i++)
        {
            var dt = nifty[i].Date;
            double price = niftyCloses[i];
            double e50 = niftyEma50[i];
            double e200 = niftyEma200[i];

            int score = 50;
            if (price > e50 && e50 > e200) score += 22;
            else if (price > e200) score += 10;
            else if (price < e50 && price < e200) score -= 24;
            else if (price < e50) score -= 10;

            if (vixMap.TryGetValue(dt, out double vix))
            {
                if (vix <= 14.5) score += 10;
                else if (vix <= 19.0) score += 3;
                else if (vix >= 24.0) score -= 15;
            }

            if (breadthStatsByDate.TryGetValue(dt, out var b) && b.Total >= 30)
            {
                double breadthPct = (double)b.Above50Ema / b.Total * 100.0;
                if (breadthPct >= 65.0) score += 12;
                else if (breadthPct >= 50.0) score += 4;
                else if (breadthPct <= 30.0) score -= 12;

                double adRatio = b.Declines > 0 ? (double)b.Advances / b.Declines : 2.0;
                if (adRatio >= 1.5) score += 5;
                else if (adRatio <= 0.65) score -= 5;
            }

            MacroRegime5 regime = score switch
            {
                >= 72 => MacroRegime5.StrongBullish,
                >= 56 => MacroRegime5.WeakBullish,
                >= 42 => MacroRegime5.Sideways,
                >= 28 => MacroRegime5.WeakBearish,
                _ => MacroRegime5.StrongBearish
            };
            regimeMap[dt] = regime;
        }

        return (niftyCloseMap, regimeMap);
    }
}
