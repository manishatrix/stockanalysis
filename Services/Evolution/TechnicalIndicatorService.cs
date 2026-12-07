using IndianStockAnalyzer.Models;

namespace IndianStockAnalyzer.Services.Evolution;

public sealed class PrecomputedStockData
{
    public string Symbol { get; init; } = string.Empty;
    public string CompanyName { get; init; } = string.Empty;
    public string Sector { get; init; } = string.Empty;
    public string SectorGroup { get; init; } = "Other";
    public StockDataReadinessItem Readiness { get; init; } = new();
    public int Count { get; init; }
    public DateTime[] Dates { get; init; } = Array.Empty<DateTime>();
    public double[] Open { get; init; } = Array.Empty<double>();
    public double[] High { get; init; } = Array.Empty<double>();
    public double[] Low { get; init; } = Array.Empty<double>();
    public double[] Close { get; init; } = Array.Empty<double>();
    public double[] Volume { get; init; } = Array.Empty<double>();
    public double[] Ema20 { get; init; } = Array.Empty<double>();
    public double[] Ema50 { get; init; } = Array.Empty<double>();
    public double[] Ema200 { get; init; } = Array.Empty<double>();
    public double[] Rsi14 { get; init; } = Array.Empty<double>();
    public double[] Atr14 { get; init; } = Array.Empty<double>();
    public double[] AvgVol20 { get; init; } = Array.Empty<double>();
    public double[] VolRatio { get; init; } = Array.Empty<double>();
    public double[] Support20 { get; init; } = Array.Empty<double>();
    public double[] Resistance20 { get; init; } = Array.Empty<double>();
    public double[] Support60 { get; init; } = Array.Empty<double>();
    public double[] Resistance60 { get; init; } = Array.Empty<double>();
    public double[] MacdHist { get; init; } = Array.Empty<double>();
    public double[] BbWidthPct { get; init; } = Array.Empty<double>();
    public double[] RelativeStrength20Pct { get; init; } = Array.Empty<double>();
    public double[] Return60Pct { get; init; } = Array.Empty<double>();
    public double[] AnnualizedVolatility20Pct { get; init; } = Array.Empty<double>();
    public double[] AvgTurnover20Crores { get; init; } = Array.Empty<double>();
    public double[] RiskAdjustedMomentum60 { get; init; } = Array.Empty<double>();
    public double[] CrossSectionalMomentumPct { get; init; } = Array.Empty<double>();
    public MacroRegime5[] RegimeByBar { get; init; } = Array.Empty<MacroRegime5>();
}

public interface ITechnicalIndicatorService
{
    PrecomputedStockData PrecomputeStock(
        ValidatedStockHistory stock,
        IReadOnlyDictionary<DateTime, double> niftyCloseByDate,
        IReadOnlyDictionary<DateTime, MacroRegime5> regimeByDate);

    void PopulateCrossSectionalMomentumRanks(IReadOnlyList<PrecomputedStockData> stocks);

    string MapToSectorGroup(string rawSector);
}

public class TechnicalIndicatorService : ITechnicalIndicatorService
{
    public PrecomputedStockData PrecomputeStock(
        ValidatedStockHistory stock,
        IReadOnlyDictionary<DateTime, double> niftyCloseByDate,
        IReadOnlyDictionary<DateTime, MacroRegime5> regimeByDate)
    {
        var quotes = stock.Quotes;
        int n = quotes.Count;
        var dates = new DateTime[n];
        var open = new double[n];
        var high = new double[n];
        var low = new double[n];
        var close = new double[n];
        var vol = new double[n];

        for (int i = 0; i < n; i++)
        {
            dates[i] = quotes[i].Date.Date;
            open[i] = (double)quotes[i].Open;
            high[i] = (double)quotes[i].High;
            low[i] = (double)quotes[i].Low;
            close[i] = (double)quotes[i].Close;
            vol[i] = quotes[i].Volume;
        }

        var ema20 = RollingEma(close, 20);
        var ema50 = RollingEma(close, 50);
        var ema200 = RollingEma(close, Math.Min(200, Math.Max(60, n / 2)));
        var rsi14 = RollingRsi(close, 14);
        var atr14 = RollingAtr(high, low, close, 14);
        var (avgVol20, volRatio) = RollingVolume(vol, 20);
        var support20 = RollingMin(low, 20);
        var resistance20 = RollingMax(high, 20);
        var support60 = RollingMin(low, 60);
        var resistance60 = RollingMax(high, 60);
        var macdHist = RollingMacdHistogram(close);
        var bbWidth = RollingBollingerWidthPct(close, 20);
        var rs20 = ComputeRelativeStrength20(dates, close, niftyCloseByDate);
        var ret60 = ComputeRollingReturnPct(close, 60);
        var vol20Pct = ComputeAnnualizedVolatility20Pct(close);
        var turnover20Cr = new double[n];
        var riskAdjMom60 = new double[n];
        var csMomPct = new double[n];
        Array.Fill(csMomPct, 50.0);

        for (int i = 0; i < n; i++)
        {
            turnover20Cr[i] = (close[i] * avgVol20[i]) / 10_000_000.0; // ₹ Crores
            riskAdjMom60[i] = ret60[i] / Math.Max(12.0, vol20Pct[i]);
        }

        var regimes = new MacroRegime5[n];
        MacroRegime5 lastRegime = MacroRegime5.WeakBullish;
        for (int i = 0; i < n; i++)
        {
            if (regimeByDate.TryGetValue(dates[i], out var reg))
            {
                lastRegime = reg;
            }
            regimes[i] = lastRegime;
        }

        return new PrecomputedStockData
        {
            Symbol = stock.Metadata.Symbol,
            CompanyName = stock.Metadata.Name,
            Sector = stock.Metadata.Sector,
            SectorGroup = MapToSectorGroup(stock.Metadata.Sector),
            Readiness = stock.Readiness,
            Count = n,
            Dates = dates,
            Open = open,
            High = high,
            Low = low,
            Close = close,
            Volume = vol,
            Ema20 = ema20,
            Ema50 = ema50,
            Ema200 = ema200,
            Rsi14 = rsi14,
            Atr14 = atr14,
            AvgVol20 = avgVol20,
            VolRatio = volRatio,
            Support20 = support20,
            Resistance20 = resistance20,
            Support60 = support60,
            Resistance60 = resistance60,
            MacdHist = macdHist,
            BbWidthPct = bbWidth,
            RelativeStrength20Pct = rs20,
            Return60Pct = ret60,
            AnnualizedVolatility20Pct = vol20Pct,
            AvgTurnover20Crores = turnover20Cr,
            RiskAdjustedMomentum60 = riskAdjMom60,
            CrossSectionalMomentumPct = csMomPct,
            RegimeByBar = regimes
        };
    }

    public void PopulateCrossSectionalMomentumRanks(IReadOnlyList<PrecomputedStockData> stocks)
    {
        if (stocks.Count < 2) return;

        // Group (StockIndex, BarIndex, RiskAdjMom60) strictly by exact calendar Date (zero look-ahead)
        var byDate = new Dictionary<DateTime, List<(int StockIdx, int BarIdx, double Score)>>();
        for (int sIdx = 0; sIdx < stocks.Count; sIdx++)
        {
            var st = stocks[sIdx];
            for (int b = 60; b < st.Count; b++)
            {
                var dt = st.Dates[b];
                if (!byDate.TryGetValue(dt, out var bucket))
                {
                    bucket = new List<(int, int, double)>(stocks.Count);
                    byDate[dt] = bucket;
                }
                bucket.Add((sIdx, b, st.RiskAdjustedMomentum60[b]));
            }
        }

        foreach (var bucket in byDate.Values)
        {
            int m = bucket.Count;
            if (m < 2) continue;
            bucket.Sort((a, b) => a.Score.CompareTo(b.Score));
            for (int r = 0; r < m; r++)
            {
                var (sIdx, bIdx, _) = bucket[r];
                stocks[sIdx].CrossSectionalMomentumPct[bIdx] = (double)r / (m - 1) * 100.0;
            }
        }
    }

    private static double[] ComputeAnnualizedVolatility20Pct(double[] close)
    {
        int n = close.Length;
        var res = new double[n];
        Array.Fill(res, 25.0);
        if (n < 22) return res;

        var dailyRets = new double[n];
        for (int i = 1; i < n; i++)
        {
            dailyRets[i] = close[i - 1] > 0 ? (close[i] - close[i - 1]) / close[i - 1] : 0.0;
        }

        for (int i = 20; i < n; i++)
        {
            double mean = 0;
            for (int j = i - 19; j <= i; j++) mean += dailyRets[j];
            mean /= 20.0;

            double sq = 0;
            for (int j = i - 19; j <= i; j++)
            {
                double d = dailyRets[j] - mean;
                sq += d * d;
            }
            double stdDaily = Math.Sqrt(sq / 20.0);
            res[i] = stdDaily * Math.Sqrt(252.0) * 100.0;
        }
        return res;
    }

    public string MapToSectorGroup(string rawSector)
    {
        if (string.IsNullOrWhiteSpace(rawSector)) return "Other";
        string s = rawSector.Trim().ToUpperInvariant();

        // Check specific NSE industries FIRST and NEVER match substring "IT" inside "CAPITAL" / "HOSPITAL" / "UTILITIES"
        if (s.Contains("BANK")) return "Banking";
        if (s.Contains("FINANCIAL") || s.Contains("NBFC") || s.Contains("INSURANCE") || s.Contains("EXCHANGE")) return "Financial Services";
        if (s.Contains("DEFENCE") || s.Contains("AEROSPACE")) return "Defence";
        if (s.Contains("CAPITAL GOODS") || s.Contains("CONSTRUCTION") || s.Contains("INFRA") || s.Contains("INDUSTRIAL") || s.Contains("CABLES") || s.Contains("ENGINEERING")) return "Capital Goods";
        if (s.Contains("AUTO")) return "Automobile";
        if (s.Contains("PHARMA")) return "Pharma";
        if (s.Contains("HEALTH") || s.Contains("HOSPITAL")) return "Healthcare";
        if (s.Contains("INFORMATION TECH") || s.Contains("SOFTWARE") || s == "IT" || s.StartsWith("IT ") || s.EndsWith(" IT") || s.Contains(" IT ")) return "Information Technology";
        if (s.Contains("OIL") || s.Contains("GAS") || s.Contains("POWER") || s.Contains("ENERGY") || s.Contains("RENEWABLE") || s.Contains("UTIL")) return "Energy";
        if (s.Contains("METAL") || s.Contains("MINING") || s.Contains("STEEL")) return "Metals";
        if (s.Contains("CHEMICAL")) return "Chemicals";
        if (s.Contains("REALTY") || s.Contains("REAL ESTATE")) return "Realty";
        if (s.Contains("TELECOM")) return "Telecom";
        if (s.Contains("FMCG") || s.Contains("FAST MOVING") || s.Contains("CONSUMER")) return "FMCG";
        return "Other";
    }

    public static double[] RollingEma(double[] values, int period)
    {
        int n = values.Length;
        var res = new double[n];
        if (n == 0) return res;
        double k = 2.0 / (period + 1.0);
        double ema = values[0];
        res[0] = ema;
        double prefixSum = values[0];
        for (int i = 1; i < n; i++)
        {
            if (i < period)
            {
                prefixSum += values[i];
                ema = prefixSum / (i + 1);
            }
            else
            {
                ema = (values[i] - ema) * k + ema;
            }
            res[i] = ema;
        }
        return res;
    }

    public static double[] RollingRsi(double[] values, int period)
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

    public static double[] RollingAtr(double[] high, double[] low, double[] close, int period)
    {
        int n = close.Length;
        var res = new double[n];
        if (n == 0) return res;
        res[0] = Math.Max(0.01, high[0] - low[0]);
        double atr = res[0];
        for (int i = 1; i < n; i++)
        {
            double tr = Math.Max(high[i] - low[i], Math.Max(Math.Abs(high[i] - close[i - 1]), Math.Abs(low[i] - close[i - 1])));
            atr = i < period ? ((atr * i) + tr) / (i + 1) : ((atr * (period - 1)) + tr) / period;
            res[i] = Math.Max(0.01, atr);
        }
        return res;
    }

    private static (double[] AvgVol, double[] VolRatio) RollingVolume(double[] vol, int period)
    {
        int n = vol.Length;
        var avgArr = new double[n];
        var ratioArr = new double[n];
        double sum = 0;
        for (int i = 0; i < n; i++)
        {
            sum += vol[i];
            if (i >= period) sum -= vol[i - period];
            int count = Math.Min(i + 1, period);
            long avg = count > 0 ? (long)(sum / count) : 0;
            avgArr[i] = avg;
            ratioArr[i] = avg > 0 ? vol[i] / avg : 1.0;
        }
        return (avgArr, ratioArr);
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

    private static double[] RollingMax(double[] values, int window)
    {
        int n = values.Length;
        var res = new double[n];
        for (int i = 0; i < n; i++)
        {
            int start = Math.Max(0, i - window + 1);
            double max = values[start];
            for (int j = start + 1; j <= i; j++)
            {
                if (values[j] > max) max = values[j];
            }
            res[i] = max;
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

    private static double[] RollingBollingerWidthPct(double[] values, int period)
    {
        int n = values.Length;
        var res = new double[n];
        Array.Fill(res, 10.0);
        for (int i = period - 1; i < n; i++)
        {
            double sum = 0;
            for (int j = i - period + 1; j <= i; j++) sum += values[j];
            double mean = sum / period;
            if (mean <= 0) continue;

            double sq = 0;
            for (int j = i - period + 1; j <= i; j++)
            {
                double d = values[j] - mean;
                sq += d * d;
            }
            double std = Math.Sqrt(sq / period);
            res[i] = (4.0 * std / mean) * 100.0;
        }
        return res;
    }

    private static double[] ComputeRelativeStrength20(DateTime[] dates, double[] close, IReadOnlyDictionary<DateTime, double> niftyCloseByDate)
    {
        int n = close.Length;
        var res = new double[n];
        for (int i = 20; i < n; i++)
        {
            if (close[i - 20] <= 0) continue;
            double stockRet = (close[i] - close[i - 20]) / close[i - 20] * 100.0;
            if (niftyCloseByDate.TryGetValue(dates[i], out double nNow) &&
                niftyCloseByDate.TryGetValue(dates[i - 20], out double nPrev) &&
                nPrev > 0)
            {
                double niftyRet = (nNow - nPrev) / nPrev * 100.0;
                res[i] = stockRet - niftyRet;
            }
            else
            {
                res[i] = stockRet;
            }
        }
        return res;
    }

    private static double[] ComputeRollingReturnPct(double[] close, int lookback)
    {
        int n = close.Length;
        var res = new double[n];
        for (int i = lookback; i < n; i++)
        {
            if (close[i - lookback] > 0)
            {
                res[i] = (close[i] - close[i - lookback]) / close[i - lookback] * 100.0;
            }
        }
        return res;
    }
}
