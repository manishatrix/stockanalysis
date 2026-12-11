using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using IndianStockAnalyzer.Models;

namespace IndianStockAnalyzer.Services.Evolution;

public interface INifty500RuleGaService
{
    Nifty500RuleGaReport? GetLatestReport();
    bool IsRunning { get; }
    string StatusMessage { get; }
    Task<Nifty500RuleGaReport> RunWalkForwardRuleGaAsync(
        Nifty500RuleGaConfig? config = null,
        CancellationToken ct = default);
    Task<Nifty500RuleGaReport> RunWalkForwardRuleGaOnDatasetAsync(
        UniverseHistoricalDataset dataset,
        Nifty500RuleGaConfig? config = null,
        CancellationToken ct = default);
    Task<Nifty500RuleGaReport?> RefreshTodayPicksFromLatestDataAsync(CancellationToken ct = default);
}

/// <summary>
/// Full implementation of Part II (Sections 11-21) of
/// "Genetic Algorithm Portfolio Selection on the Nifty 500: Adaptation and Validation".
/// Evolves a 12-gene cross-sectional rule genome using point-in-time relative liquidity masks,
/// zero look-ahead (close s -> open s+1), era-aware Indian delivery costs & 20% STCG tax,
/// fold-based worst-regime fitness, distinct elitism, adaptive tournament, BLX-alpha crossover,
/// annealed Gaussian mutation, diversity-collapse immigrants, validation early stopping,
/// parameter-plateau robustness selection, Deflated Sharpe Ratio, permutation null test,
/// 4 mandatory baselines, 2x cost stress test, and untouched final hold-out.
/// </summary>
public class Nifty500RuleGaService : INifty500RuleGaService
{
    private const double TradingDaysPerYear = 250.0; // NSE calendar (~250 days, Section 5)

    private readonly IUniverseDataService _universeDataService;
    private readonly IRuleGaAccelerator? _accelerator;
    private readonly ILogger<Nifty500RuleGaService> _logger;
    private readonly string _reportPath;
    private readonly SemaphoreSlim _runLock = new(1, 1);
    private Nifty500RuleGaReport? _latestReport;

    public bool IsRunning { get; private set; }
    public string StatusMessage { get; private set; } = "Idle";

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public Nifty500RuleGaService(
        IUniverseDataService universeDataService,
        IHostEnvironment environment,
        ILogger<Nifty500RuleGaService> logger,
        IRuleGaAccelerator? accelerator = null)
    {
        _universeDataService = universeDataService;
        _accelerator = accelerator;
        _logger = logger;
        var evoDir = Path.Combine(environment.ContentRootPath, "data", "evolution");
        Directory.CreateDirectory(evoDir);
        _reportPath = Path.Combine(evoDir, "rule_ga_latest.json");
        TryLoadPersistedReport();
    }

    public Nifty500RuleGaReport? GetLatestReport() => _latestReport;

    public async Task<Nifty500RuleGaReport> RunWalkForwardRuleGaAsync(
        Nifty500RuleGaConfig? config = null,
        CancellationToken ct = default)
    {
        var cfg = NormalizeConfig(config ?? new Nifty500RuleGaConfig());
        await _runLock.WaitAsync(ct);
        try
        {
            IsRunning = true;
            StatusMessage = $"Loading & validating Nifty 500 historical dataset ({cfg.HistoricalRange})...";
            var dataset = await _universeDataService.LoadAndValidateUniverseAsync(
                cfg.HistoricalRange,
                (done, total, msg) => StatusMessage = msg,
                ct);

            var report = await Task.Run(() => ExecuteRuleGaPipeline(dataset, cfg, ct), ct);
            _latestReport = report;
            try
            {
                await File.WriteAllTextAsync(_reportPath, JsonSerializer.Serialize(report, JsonOpts), ct);
            }
            catch (Exception ioEx)
            {
                _logger.LogDebug(ioEx, "Could not persist rule_ga_latest.json");
            }
            StatusMessage = $"Completed ({report.ElapsedSeconds:F1}s): {report.HonestVerdict}";
            return report;
        }
        finally
        {
            IsRunning = false;
            _runLock.Release();
        }
    }

    public Task<Nifty500RuleGaReport> RunWalkForwardRuleGaOnDatasetAsync(
        UniverseHistoricalDataset dataset,
        Nifty500RuleGaConfig? config = null,
        CancellationToken ct = default)
    {
        var cfg = NormalizeConfig(config ?? new Nifty500RuleGaConfig());
        return Task.Run(() => ExecuteRuleGaPipeline(dataset, cfg, ct), ct);
    }

    /// <summary>
    /// Fast daily post-EOD re-scoring of the already-evolved ChampionGenome across the latest Nifty 500 bars
    /// (preserves the frozen out-of-sample validated 12-gene weights without re-evolving/overfitting daily).
    /// </summary>
    public async Task<Nifty500RuleGaReport?> RefreshTodayPicksFromLatestDataAsync(CancellationToken ct = default)
    {
        if (_latestReport?.ChampionGenome == null) return _latestReport;
        await _runLock.WaitAsync(ct);
        try
        {
            if (_latestReport?.ChampionGenome == null) return _latestReport;
            IsRunning = true;
            StatusMessage = "Re-scoring frozen 12-gene champion genome on latest Nifty 500 EOD bars...";

            var dataset = await _universeDataService.LoadAndValidateUniverseAsync("2y", null, ct);
            if (dataset == null || dataset.Stocks.Count == 0) return _latestReport;

            var cfg = NormalizeConfig(_latestReport.Config ?? new Nifty500RuleGaConfig());
            var freshPicks = await Task.Run(() =>
            {
                var panel = BuildPanel(dataset, ct);
                return ScoreTodayPortfolioPicks(panel, _latestReport.ChampionGenome, cfg);
            }, ct);

            if (freshPicks.Count > 0)
            {
                _latestReport.TodayPortfolioPicks = freshPicks;
                _latestReport.GeneratedAtUtc = DateTime.UtcNow;
                try
                {
                    await File.WriteAllTextAsync(_reportPath, JsonSerializer.Serialize(_latestReport, JsonOpts), ct);
                }
                catch (Exception ioEx)
                {
                    _logger.LogDebug(ioEx, "Could not persist refreshed rule_ga_latest.json");
                }
            }

            StatusMessage = $"Re-scored {freshPicks.Count} Top-K picks on latest EOD bars (frozen champion {_latestReport.ChampionGenome.Id}).";
            return _latestReport;
        }
        finally
        {
            IsRunning = false;
            _runLock.Release();
        }
    }

    private void TryLoadPersistedReport()
    {
        try
        {
            if (File.Exists(_reportPath))
            {
                _latestReport = JsonSerializer.Deserialize<Nifty500RuleGaReport>(File.ReadAllText(_reportPath));
            }
        }
        catch { }
    }

    private static Nifty500RuleGaConfig NormalizeConfig(Nifty500RuleGaConfig c)
    {
        c.PopulationSize = Math.Clamp(c.PopulationSize, 24, 400);
        c.MaxGenerations = Math.Clamp(c.MaxGenerations, 6, 120);
        c.EliteFraction = Math.Clamp(c.EliteFraction, 0.03, 0.15);
        c.InitialTournamentK = Math.Clamp(c.InitialTournamentK, 2, 5);
        c.TrainYears = Math.Clamp(c.TrainYears, 2, 8);
        c.TestMonths = Math.Clamp(c.TestMonths, 3, 12);
        c.HoldoutYears = Math.Clamp(c.HoldoutYears, 1, 5);
        if (c.RandomSeeds == null || c.RandomSeeds.Length == 0)
            c.RandomSeeds = new[] { 20261203, 133742, 424242 };
        return c;
    }

    // ==================== HIGH-PERFORMANCE FLAT MATRIX PANEL ====================

    private sealed class RuleGaPanel
    {
        public DateTime[] Dates = Array.Empty<DateTime>();
        public string[] Symbols = Array.Empty<string>();
        public string[] Companies = Array.Empty<string>();
        public string[] Sectors = Array.Empty<string>();
        public int[] SectorIds = Array.Empty<int>();
        public int NumDays;
        public int NumStocks;

        // Flat [d * NumStocks + s] arrays for cache-friendly inner loops
        public double[] Open = Array.Empty<double>();
        public double[] Close = Array.Empty<double>();
        public double[] Atr14 = Array.Empty<double>();
        public bool[] Eligible = Array.Empty<bool>();           // Causal point-in-time mask (shift 1)
        public bool[] LowerLiquidityTier = Array.Empty<bool>(); // Adds impact cost

        // 7 cross-sectional percentile-rank features in [-0.5, +0.5], NaN if unavailable
        public float[] FMom20 = Array.Empty<float>();
        public float[] FMom60 = Array.Empty<float>();
        public float[] FRs60 = Array.Empty<float>();
        public float[] FRev5 = Array.Empty<float>();
        public float[] FTrend = Array.Empty<float>();
        public float[] FLowVol = Array.Empty<float>();
        public float[] FVolSurge = Array.Empty<float>();

        // 12M-1M momentum feature for Section 20.3 baseline
        public float[] FMom12Minus1 = Array.Empty<float>();

        // Benchmark & macro series
        public double[] BenchClose = Array.Empty<double>();
        public double[] BenchOpen = Array.Empty<double>();
        public bool[] BenchBelowSma100 = Array.Empty<bool>();
        public byte[] MarketRegimeTag = Array.Empty<byte>(); // 0=Bull, 1=Sideways, 2=Bear
        public double[] DailyRf = Array.Empty<double>();     // Time-varying India Rf / 250
        public double[] EraBaseCostPerSide = Array.Empty<double>();

        public int[] EligibleCountPerDay = Array.Empty<int>();
    }

    private sealed class SimOutcome
    {
        public double[] DailyNetReturns = Array.Empty<double>();
        public int StartDay;
        public int EndDay;
        public List<double> TradeReturns = new();
        public List<int> TradeHoldingDays = new();
        public double TotalTurnover;
        public double AvgCashFraction;
        public double AfterTaxFinalEquity = 1.0;
    }

    private RuleGaPanel BuildPanel(UniverseHistoricalDataset dataset, CancellationToken ct)
    {
        var stockList = dataset.Stocks.Values
            .Where(s => s.Quotes.Count >= 120)
            .OrderBy(s => s.Metadata.Symbol, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var dateSet = new SortedSet<DateTime>();
        foreach (var s in stockList)
            foreach (var q in s.Quotes)
                dateSet.Add(q.Date.Date);

        var dates = dateSet.ToArray();
        int T = dates.Length;
        int S = stockList.Count;
        var dateIndex = new Dictionary<DateTime, int>(T);
        for (int d = 0; d < T; d++) dateIndex[dates[d]] = d;

        var panel = new RuleGaPanel
        {
            Dates = dates,
            Symbols = stockList.Select(x => x.Metadata.Symbol).ToArray(),
            Companies = stockList.Select(x => x.Metadata.Name).ToArray(),
            Sectors = stockList.Select(x => string.IsNullOrWhiteSpace(x.Metadata.Sector) ? "Other" : x.Metadata.Sector).ToArray(),
            SectorIds = new int[S],
            NumDays = T,
            NumStocks = S,
            Open = new double[T * S],
            Close = new double[T * S],
            Atr14 = new double[T * S],
            Eligible = new bool[T * S],
            LowerLiquidityTier = new bool[T * S],
            FMom20 = new float[T * S],
            FMom60 = new float[T * S],
            FRs60 = new float[T * S],
            FRev5 = new float[T * S],
            FTrend = new float[T * S],
            FLowVol = new float[T * S],
            FVolSurge = new float[T * S],
            FMom12Minus1 = new float[T * S],
            BenchClose = new double[T],
            BenchOpen = new double[T],
            BenchBelowSma100 = new bool[T],
            MarketRegimeTag = new byte[T],
            DailyRf = new double[T],
            EraBaseCostPerSide = new double[T],
            EligibleCountPerDay = new int[T]
        };

        var sectorMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int s = 0; s < S; s++)
        {
            if (!sectorMap.TryGetValue(panel.Sectors[s], out int sid))
            {
                sid = sectorMap.Count;
                sectorMap[panel.Sectors[s]] = sid;
            }
            panel.SectorIds[s] = sid;
        }

        // Fill raw features & OHLCV per stock in parallel
        var rawMom20 = new float[T * S];
        var rawMom60 = new float[T * S];
        var rawRev5 = new float[T * S];
        var rawTrend = new float[T * S];
        var rawLowVol = new float[T * S];
        var rawVolSurge = new float[T * S];
        var rawMom12m1 = new float[T * S];
        var tradedValMed120 = new double[T * S];
        var validListingDays = new int[T * S];
        var staleZeroRun = new bool[T * S];

        Array.Fill(rawMom20, float.NaN);
        Array.Fill(rawMom60, float.NaN);
        Array.Fill(rawRev5, float.NaN);
        Array.Fill(rawTrend, float.NaN);
        Array.Fill(rawLowVol, float.NaN);
        Array.Fill(rawVolSurge, float.NaN);
        Array.Fill(rawMom12m1, float.NaN);
        Array.Fill(panel.FMom20, float.NaN);
        Array.Fill(panel.FMom60, float.NaN);
        Array.Fill(panel.FRs60, float.NaN);
        Array.Fill(panel.FRev5, float.NaN);
        Array.Fill(panel.FTrend, float.NaN);
        Array.Fill(panel.FLowVol, float.NaN);
        Array.Fill(panel.FVolSurge, float.NaN);
        Array.Fill(panel.FMom12Minus1, float.NaN);

        // Align benchmark (Nifty 500 preferred, else Nifty 50, else equal-weight)
        var benchSrc = dataset.BenchmarkNifty500Quotes.Count >= 200
            ? dataset.BenchmarkNifty500Quotes
            : dataset.BenchmarkNifty50Quotes;
        var benchByDate = benchSrc.ToDictionary(q => q.Date.Date, q => q);
        double lastBenchC = 0, lastBenchO = 0;
        for (int d = 0; d < T; d++)
        {
            if (benchByDate.TryGetValue(dates[d], out var bq))
            {
                lastBenchO = (double)bq.Open;
                lastBenchC = (double)bq.Close;
            }
            panel.BenchOpen[d] = lastBenchO;
            panel.BenchClose[d] = lastBenchC;

            // Era-aware India Rf & delivery cost schedule (Sections 5 & 18.6)
            int yr = dates[d].Year;
            double annualRf = yr <= 2014 ? 0.075 : yr <= 2019 ? 0.0675 : yr <= 2021 ? 0.055 : 0.070;
            panel.DailyRf[d] = annualRf / TradingDaysPerYear;
            panel.EraBaseCostPerSide[d] = yr < 2004 ? 0.0040 : yr < 2015 ? 0.0025 : 0.0015;
        }

        // Benchmark 100D SMA & regime tags (Bull / Sideways / Bear per Section 18.5)
        double benchPeak = 0.0;
        for (int d = 0; d < T; d++)
        {
            double c = panel.BenchClose[d];
            if (c > benchPeak) benchPeak = c;
            if (d >= 100 && c > 0)
            {
                double sum100 = 0;
                for (int k = d - 99; k <= d; k++) sum100 += panel.BenchClose[k];
                panel.BenchBelowSma100[d] = c < (sum100 / 100.0);
            }
            if (d >= 250 && panel.BenchClose[d - 250] > 0 && c > 0)
            {
                double ret12m = (c / panel.BenchClose[d - 250]) - 1.0;
                double ddPeak = benchPeak > 0 ? (benchPeak - c) / benchPeak : 0.0;
                if (ddPeak >= 0.15 || ret12m <= -0.05) panel.MarketRegimeTag[d] = 2; // Bear
                else if (ret12m >= 0.12 && !panel.BenchBelowSma100[d]) panel.MarketRegimeTag[d] = 0; // Bull
                else panel.MarketRegimeTag[d] = 1; // Sideways
            }
        }

        // Compute per-stock causal features in parallel
        Parallel.For(0, S, new ParallelOptions { CancellationToken = ct }, s =>
        {
            var quotes = stockList[s].Quotes;
            int n = quotes.Count;
            var closes = new double[n];
            var opens = new double[n];
            var highs = new double[n];
            var lows = new double[n];
            var vols = new double[n];
            var dIdx = new int[n];

            for (int i = 0; i < n; i++)
            {
                opens[i] = (double)quotes[i].Open;
                highs[i] = (double)quotes[i].High;
                lows[i] = (double)quotes[i].Low;
                closes[i] = (double)quotes[i].Close;
                vols[i] = quotes[i].Volume;
                dIdx[i] = dateIndex[quotes[i].Date.Date];
            }

            // Rolling ATR(14), daily returns, SMA(50), AvgVol(20), trailing traded value median(120)
            var dailyRets = new double[n];
            var tr = new double[n];
            var atr = new double[n];
            var tv = new double[n];
            var medBuf = new double[64];
            int zeroStreak = 0;

            for (int i = 0; i < n; i++)
            {
                tv[i] = closes[i] * vols[i];
                if (i == 0)
                {
                    tr[0] = highs[0] - lows[0];
                    atr[0] = tr[0];
                }
                else
                {
                    double pc = closes[i - 1];
                    dailyRets[i] = pc > 0 ? (closes[i] - pc) / pc : 0.0;
                    tr[i] = Math.Max(highs[i] - lows[i], Math.Max(Math.Abs(highs[i] - pc), Math.Abs(lows[i] - pc)));
                    atr[i] = i < 14
                        ? ((atr[i - 1] * i) + tr[i]) / (i + 1)
                        : ((atr[i - 1] * 13.0) + tr[i]) / 14.0;
                    if (Math.Abs(closes[i] - pc) < 1e-6) zeroStreak++;
                    else zeroStreak = 0;
                }

                int d = dIdx[i];
                int cell = d * S + s;
                panel.Open[cell] = opens[i];
                panel.Close[cell] = closes[i];
                panel.Atr14[cell] = atr[i];
                validListingDays[cell] = i + 1;
                staleZeroRun[cell] = zeroStreak >= 5;

                // 20D & 60D momentum, 5D reversal
                if (i >= 5 && closes[i - 5] > 0)
                    rawRev5[cell] = (float)(-(closes[i] / closes[i - 5] - 1.0));
                if (i >= 20 && closes[i - 20] > 0)
                    rawMom20[cell] = (float)(closes[i] / closes[i - 20] - 1.0);
                if (i >= 60 && closes[i - 60] > 0)
                    rawMom60[cell] = (float)(closes[i] / closes[i - 60] - 1.0);
                if (i >= 252 && closes[i - 252] > 0 && closes[i - 21] > 0)
                    rawMom12m1[cell] = (float)(closes[i - 21] / closes[i - 252] - 1.0);

                // 50D SMA trend
                if (i >= 49)
                {
                    double s50 = 0;
                    for (int k = i - 49; k <= i; k++) s50 += closes[k];
                    double sma50 = s50 / 50.0;
                    if (sma50 > 0) rawTrend[cell] = (float)(closes[i] / sma50 - 1.0);
                }

                // 20D low volatility (-std20) & 20D volume surge
                if (i >= 20)
                {
                    double meanR = 0, sumV = 0;
                    for (int k = i - 19; k <= i; k++) { meanR += dailyRets[k]; sumV += vols[k]; }
                    meanR /= 20.0;
                    double varR = 0;
                    for (int k = i - 19; k <= i; k++) { double dr = dailyRets[k] - meanR; varR += dr * dr; }
                    double std20 = Math.Sqrt(varR / 20.0);
                    rawLowVol[cell] = (float)(-std20);

                    double avgV = sumV / 20.0;
                    if (avgV > 0) rawVolSurge[cell] = (float)(vols[i] / avgV - 1.0);
                }

                // Trailing 120-day median traded value (Section 18.3)
                if (i >= 60)
                {
                    int wLen = Math.Min(120, i + 1);
                    int step = wLen > 40 ? 2 : 1; // Stride 2 sampling for O(1) fast median
                    int cnt = 0;
                    for (int k = i - wLen + 1; k <= i && cnt < 64; k += step)
                        medBuf[cnt++] = tv[k];
                    Array.Sort(medBuf, 0, cnt);
                    tradedValMed120[cell] = cnt > 0 ? medBuf[cnt / 2] : 0.0;
                }
            }
        });

        // Cross-sectional Point-in-Time Universe Mask (Section 18.3: strictly shift(1)!) + Percentile Ranks
        int minListedDays = T > 1500 ? 250 : 120;
        Parallel.For(1, T, new ParallelOptions { CancellationToken = ct }, d =>
        {
            // Point-in-time mask for day d uses ONLY day (d - 1) liquidity & listing age!
            int prevRow = (d - 1) * S;
            int curRow = d * S;

            var liqList = new List<(int StockIdx, double Tv)>(S);
            for (int s = 0; s < S; s++)
            {
                if (panel.Close[curRow + s] > 0 &&
                    panel.Open[curRow + s] > 0 &&
                    validListingDays[prevRow + s] >= minListedDays &&
                    !staleZeroRun[prevRow + s])
                {
                    liqList.Add((s, tradedValMed120[prevRow + s]));
                }
            }

            if (liqList.Count == 0) return;

            liqList.Sort((a, b) => b.Tv.CompareTo(a.Tv));
            // Relative liquidity filter: top 70% of active stocks by trailing median traded value (Section 18.3)
            int tradableCutoff = Math.Max(Math.Min(liqList.Count, 30), (int)Math.Ceiling(liqList.Count * 0.70));
            int liquidHalfCutoff = Math.Max(1, tradableCutoff / 2);

            for (int r = 0; r < tradableCutoff && r < liqList.Count; r++)
            {
                int s = liqList[r].StockIdx;
                panel.Eligible[curRow + s] = true;
                panel.LowerLiquidityTier[curRow + s] = r >= liquidHalfCutoff;
            }
            panel.EligibleCountPerDay[d] = Math.Min(tradableCutoff, liqList.Count);

            // Compute benchmark 60D return for RS60
            double benchRet60 = (d >= 60 && panel.BenchClose[d - 60] > 0 && panel.BenchClose[d] > 0)
                ? (panel.BenchClose[d] / panel.BenchClose[d - 60]) - 1.0
                : 0.0;

            // Cross-sectional percentile ranks (rank - 0.5 in [-0.5, +0.5]) across eligible stocks
            RankFeatureRow(rawMom20, panel.FMom20, panel.Eligible, curRow, S);
            RankFeatureRow(rawMom60, panel.FMom60, panel.Eligible, curRow, S);
            RankFeatureRow(rawRev5, panel.FRev5, panel.Eligible, curRow, S);
            RankFeatureRow(rawTrend, panel.FTrend, panel.Eligible, curRow, S);
            RankFeatureRow(rawLowVol, panel.FLowVol, panel.Eligible, curRow, S);
            RankFeatureRow(rawVolSurge, panel.FVolSurge, panel.Eligible, curRow, S);
            RankFeatureRow(rawMom12m1, panel.FMom12Minus1, panel.Eligible, curRow, S);

            // RS60 = mom60 - benchRet60 (cross-sectional rank)
            var rsPairs = new List<(int SIdx, float Val)>(tradableCutoff);
            for (int s = 0; s < S; s++)
            {
                if (!panel.Eligible[curRow + s]) continue;
                float m60 = rawMom60[curRow + s];
                if (!float.IsNaN(m60))
                    rsPairs.Add((s, (float)(m60 - benchRet60)));
            }
            AssignCenteredRanks(rsPairs, panel.FRs60, curRow);
        });

        return panel;
    }

    private static PackedRulePanel BuildPackedRulePanel(RuleGaPanel panel)
    {
        int T = panel.NumDays;
        int S = panel.NumStocks;
        int numSectors = panel.SectorIds.Length > 0 ? panel.SectorIds.Max() + 1 : 1;

        var dayOffsets = new int[T + 1];
        var pStock = new List<int>(T * Math.Min(S, 320));
        var pSec = new List<int>(T * Math.Min(S, 320));
        var pF0 = new List<float>(T * Math.Min(S, 320));
        var pF1 = new List<float>(T * Math.Min(S, 320));
        var pF2 = new List<float>(T * Math.Min(S, 320));
        var pF3 = new List<float>(T * Math.Min(S, 320));
        var pF4 = new List<float>(T * Math.Min(S, 320));
        var pF5 = new List<float>(T * Math.Min(S, 320));
        var pF6 = new List<float>(T * Math.Min(S, 320));
        var pInvAtr = new List<float>(T * Math.Min(S, 320));
        var pCost = new List<float>(T * Math.Min(S, 320));

        for (int d = 0; d < T; d++)
        {
            dayOffsets[d] = pStock.Count;
            int execDay = d + 1;
            int nextDay = d + 2;
            if (nextDay >= T) continue;

            int rowSig = d * S;
            int rowExec = execDay * S;
            int rowNext = nextDay * S;
            float baseCost = (float)panel.EraBaseCostPerSide[d];

            for (int s = 0; s < S; s++)
            {
                if (!panel.Eligible[rowSig + s]) continue;
                if (panel.Open[rowExec + s] <= 0 || panel.Open[rowNext + s] <= 0) continue;

                float f0 = panel.FMom20[rowSig + s];
                float f1 = panel.FMom60[rowSig + s];
                if (float.IsNaN(f0) || float.IsNaN(f1)) continue;

                float f2 = panel.FRs60[rowSig + s]; if (float.IsNaN(f2)) f2 = 0f;
                float f3 = panel.FRev5[rowSig + s]; if (float.IsNaN(f3)) f3 = 0f;
                float f4 = panel.FTrend[rowSig + s]; if (float.IsNaN(f4)) f4 = 0f;
                float f5 = panel.FLowVol[rowSig + s]; if (float.IsNaN(f5)) f5 = 0f;
                float f6 = panel.FVolSurge[rowSig + s]; if (float.IsNaN(f6)) f6 = 0f;

                double c = panel.Close[rowSig + s];
                double a = panel.Atr14[rowSig + s];
                float atrPct = (c > 0 && a > 0) ? (float)Math.Clamp(a / c, 0.008, 0.08) : 0.025f;

                pStock.Add(s);
                pSec.Add(panel.SectorIds[s]);
                pF0.Add(f0); pF1.Add(f1); pF2.Add(f2); pF3.Add(f3); pF4.Add(f4); pF5.Add(f5); pF6.Add(f6);
                pInvAtr.Add(1.0f / atrPct);
                pCost.Add(baseCost + (panel.LowerLiquidityTier[rowSig + s] ? 0.0010f : 0f));
            }
        }
        dayOffsets[T] = pStock.Count;

        int totalCells = T * S;
        var openF = new float[totalCells];
        var closeF = new float[totalCells];
        var atr14F = new float[totalCells];
        var lowerLiqByte = new byte[totalCells];
        for (int i = 0; i < totalCells; i++)
        {
            openF[i] = (float)panel.Open[i];
            closeF[i] = (float)panel.Close[i];
            atr14F[i] = (float)panel.Atr14[i];
            lowerLiqByte[i] = panel.LowerLiquidityTier[i] ? (byte)1 : (byte)0;
        }

        var benchBelow = new byte[T];
        var dailyRfF = new float[T];
        var eraCostF = new float[T];
        for (int d = 0; d < T; d++)
        {
            benchBelow[d] = panel.BenchBelowSma100[d] ? (byte)1 : (byte)0;
            dailyRfF[d] = (float)panel.DailyRf[d];
            eraCostF[d] = (float)panel.EraBaseCostPerSide[d];
        }

        return new PackedRulePanel
        {
            NumDays = T,
            NumStocks = S,
            NumSectors = numSectors,
            DayOffsets = dayOffsets,
            PStockId = pStock.ToArray(),
            PSectorId = pSec.ToArray(),
            PFeat0 = pF0.ToArray(),
            PFeat1 = pF1.ToArray(),
            PFeat2 = pF2.ToArray(),
            PFeat3 = pF3.ToArray(),
            PFeat4 = pF4.ToArray(),
            PFeat5 = pF5.ToArray(),
            PFeat6 = pF6.ToArray(),
            PInvAtr = pInvAtr.ToArray(),
            PPerSideCost = pCost.ToArray(),
            OpenF = openF,
            CloseF = closeF,
            Atr14F = atr14F,
            LowerLiqByte = lowerLiqByte,
            BenchBelowSma100Byte = benchBelow,
            DailyRfF = dailyRfF,
            EraBaseCostF = eraCostF
        };
    }

    private static void RankFeatureRow(float[] src, float[] dst, bool[] eligible, int rowOffset, int S)
    {
        var pairs = new List<(int SIdx, float Val)>(S);
        for (int s = 0; s < S; s++)
        {
            if (!eligible[rowOffset + s]) continue;
            float v = src[rowOffset + s];
            if (!float.IsNaN(v) && !float.IsInfinity(v))
                pairs.Add((s, v));
        }
        AssignCenteredRanks(pairs, dst, rowOffset);
    }

    private static void AssignCenteredRanks(List<(int SIdx, float Val)> pairs, float[] dst, int rowOffset)
    {
        int n = pairs.Count;
        if (n < 2) return;
        pairs.Sort((a, b) => a.Val.CompareTo(b.Val));
        float denom = n - 1;
        for (int i = 0; i < n; i++)
        {
            dst[rowOffset + pairs[i].SIdx] = (i / denom) - 0.5f;
        }
    }

    // ==================== ZERO LOOK-AHEAD SIMULATOR (SECTION 11.3 & 17) ====================

    private static SimOutcome SimulateWindow(
        RuleGaPanel panel,
        Nifty500RuleGenome genome,
        int startDay,
        int endDay,
        Nifty500RuleGaConfig cfg,
        double costMultiplier = 1.0,
        int[]? permutedStockMap = null)
    {
        int S = panel.NumStocks;
        int len = Math.Max(0, endDay - startDay);
        var outcome = new SimOutcome
        {
            StartDay = startDay,
            EndDay = endDay,
            DailyNetReturns = new double[len]
        };
        if (len < 5) return outcome;

        // Holdings: map stockIdx -> (weight, entryOpenPrice, entryAtr, entryDay)
        var holdings = new Dictionary<int, (double Weight, double EntryPrice, double EntryAtr, int EntryDay)>(genome.K + 4);
        var scoreBuf = new (int StockIdx, double Score)[S];

        double w1 = genome.WMom20, w2 = genome.WMom60, w3 = genome.WRs60, w4 = genome.WRev5,
               w5 = genome.WTrend, w6 = genome.WLowVol, w7 = genome.WVolSurge;
        int K = genome.K;
        int R = genome.R;
        int bufferRankLimit = Math.Max(K, (int)Math.Round(genome.RankBuffer * K));
        double stopAtrMult = genome.StopAtr;
        double bearExp = genome.RegimeExposure;

        int daysSinceRebalance = R; // trigger initial rebalance on first day
        double sumCashFrac = 0.0;
        double annualRealizedGain = 0.0;
        double afterTaxEquity = 1.0;
        int currentTaxYear = panel.Dates[startDay].Year;

        for (int d = startDay; d < endDay; d++)
        {
            int idxOut = d - startDay;
            int execDay = d + 1;
            int nextOpenDay = d + 2;
            if (nextOpenDay >= panel.NumDays)
            {
                outcome.DailyNetReturns[idxOut] = 0.0;
                continue;
            }

            int rowSignal = d * S;
            int rowExec = execDay * S;
            int rowNext = nextOpenDay * S;
            double baseCost = panel.EraBaseCostPerSide[d] * costMultiplier;

            // 1. Check ATR stops on close[d] -> execute exit at open[d+1] (full gap risk modeled!)
            var toExit = new List<int>();
            foreach (var kv in holdings)
            {
                int s = kv.Key;
                double cSig = panel.Close[rowSignal + s];
                if (cSig <= 0) { toExit.Add(s); continue; }
                double stopLevel = kv.Value.EntryPrice - (stopAtrMult * kv.Value.EntryAtr);
                if (cSig <= stopLevel)
                {
                    toExit.Add(s);
                }
            }

            double txCostToday = 0.0;
            foreach (int s in toExit)
            {
                var h = holdings[s];
                double exitOpen = panel.Open[rowExec + s] > 0 ? panel.Open[rowExec + s] : panel.Close[rowSignal + s];
                double perSide = baseCost + (panel.LowerLiquidityTier[rowSignal + s] ? 0.0010 * costMultiplier : 0.0);
                txCostToday += h.Weight * perSide;
                outcome.TotalTurnover += h.Weight;

                if (h.EntryPrice > 0 && exitOpen > 0)
                {
                    double netTrRet = ((exitOpen - h.EntryPrice) / h.EntryPrice) - (2.0 * perSide);
                    outcome.TradeReturns.Add(netTrRet);
                    outcome.TradeHoldingDays.Add(Math.Max(1, execDay - h.EntryDay));
                    annualRealizedGain += h.Weight * netTrRet;
                }
                holdings.Remove(s);
            }

            // 2. Rebalance every R trading days using signal from close[d] -> fills at open[d+1]
            if (daysSinceRebalance >= R)
            {
                daysSinceRebalance = 0;
                int scoredCount = 0;

                for (int s = 0; s < S; s++)
                {
                    if (!panel.Eligible[rowSignal + s]) continue;
                    if (panel.Open[rowExec + s] <= 0 || panel.Open[rowNext + s] <= 0) continue;

                    int featStock = permutedStockMap != null ? permutedStockMap[s] : s;
                    int fCell = rowSignal + featStock;

                    float f1 = panel.FMom20[fCell];
                    float f2 = panel.FMom60[fCell];
                    float f3 = panel.FRs60[fCell];
                    float f4 = panel.FRev5[fCell];
                    float f5 = panel.FTrend[fCell];
                    float f6 = panel.FLowVol[fCell];
                    float f7 = panel.FVolSurge[fCell];

                    if (float.IsNaN(f1) || float.IsNaN(f2)) continue;

                    double sc = (w1 * f1)
                              + (w2 * f2)
                              + (w3 * (float.IsNaN(f3) ? 0f : f3))
                              + (w4 * (float.IsNaN(f4) ? 0f : f4))
                              + (w5 * (float.IsNaN(f5) ? 0f : f5))
                              + (w6 * (float.IsNaN(f6) ? 0f : f6))
                              + (w7 * (float.IsNaN(f7) ? 0f : f7));
                    scoreBuf[scoredCount++] = (s, sc);
                }

                if (scoredCount > 0)
                {
                    Array.Sort(scoreBuf, 0, scoredCount, Comparer<(int StockIdx, double Score)>.Create((a, b) => b.Score.CompareTo(a.Score)));

                    var rankOfStock = new Dictionary<int, int>(scoredCount);
                    for (int r = 0; r < scoredCount; r++) rankOfStock[scoreBuf[r].StockIdx] = r + 1;

                    // Keep existing holdings still within rank_buffer * K
                    var kept = new List<int>(K);
                    var sectorCounts = new Dictionary<int, int>();
                    int maxPerSector = Math.Max(1, (int)Math.Floor(K * cfg.MaxSectorWeight));

                    foreach (int s in holdings.Keys.ToList())
                    {
                        if (rankOfStock.TryGetValue(s, out int rnk) && rnk <= bufferRankLimit)
                        {
                            kept.Add(s);
                            int sid = panel.SectorIds[s];
                            sectorCounts[sid] = sectorCounts.GetValueOrDefault(sid) + 1;
                        }
                        else
                        {
                            // Sell exited holding at open[d+1]
                            var h = holdings[s];
                            double exitOpen = panel.Open[rowExec + s] > 0 ? panel.Open[rowExec + s] : panel.Close[rowSignal + s];
                            double perSide = baseCost + (panel.LowerLiquidityTier[rowSignal + s] ? 0.0010 * costMultiplier : 0.0);
                            txCostToday += h.Weight * perSide;
                            outcome.TotalTurnover += h.Weight;

                            if (h.EntryPrice > 0 && exitOpen > 0)
                            {
                                double netTrRet = ((exitOpen - h.EntryPrice) / h.EntryPrice) - (2.0 * perSide);
                                outcome.TradeReturns.Add(netTrRet);
                                outcome.TradeHoldingDays.Add(Math.Max(1, execDay - h.EntryDay));
                                annualRealizedGain += h.Weight * netTrRet;
                            }
                            holdings.Remove(s);
                        }
                    }

                    // Fill remaining slots up to K respecting sector cap (25%)
                    var targetStocks = new List<int>(kept);
                    var inTarget = new HashSet<int>(kept);
                    for (int r = 0; r < scoredCount && targetStocks.Count < K; r++)
                    {
                        int s = scoreBuf[r].StockIdx;
                        if (inTarget.Contains(s)) continue;
                        int sid = panel.SectorIds[s];
                        if (sectorCounts.GetValueOrDefault(sid) >= maxPerSector) continue;

                        targetStocks.Add(s);
                        inTarget.Add(s);
                        sectorCounts[sid] = sectorCounts.GetValueOrDefault(sid) + 1;
                    }

                    // Target gross exposure scaled by RegimeExposure when Nifty 500 < 100 SMA
                    double grossExposure = panel.BenchBelowSma100[d] ? bearExp : 1.0;

                    // Inverse-ATR (1/ATR%) or Equal-Weight sizing capped at MaxSingleStockWeight (10%)
                    var rawWeights = new double[targetStocks.Count];
                    double sumRaw = 0.0;
                    for (int i = 0; i < targetStocks.Count; i++)
                    {
                        int s = targetStocks[i];
                        double w = 1.0;
                        if (cfg.UseInverseAtrWeighting)
                        {
                            double c = panel.Close[rowSignal + s];
                            double a = panel.Atr14[rowSignal + s];
                            double atrPct = (c > 0 && a > 0) ? Math.Clamp(a / c, 0.008, 0.08) : 0.025;
                            w = 1.0 / atrPct;
                        }
                        rawWeights[i] = w;
                        sumRaw += w;
                    }

                    var newHoldings = new Dictionary<int, (double Weight, double EntryPrice, double EntryAtr, int EntryDay)>(targetStocks.Count);
                    if (sumRaw > 0 && grossExposure > 0)
                    {
                        for (int i = 0; i < targetStocks.Count; i++)
                        {
                            int s = targetStocks[i];
                            double targetW = Math.Min(cfg.MaxSingleStockWeight, grossExposure * (rawWeights[i] / sumRaw));
                            double oldW = holdings.TryGetValue(s, out var prevH) ? prevH.Weight : 0.0;
                            double deltaW = Math.Abs(targetW - oldW);

                            if (deltaW > 1e-5)
                            {
                                double perSide = baseCost + (panel.LowerLiquidityTier[rowSignal + s] ? 0.0010 * costMultiplier : 0.0);
                                txCostToday += deltaW * perSide;
                                outcome.TotalTurnover += deltaW;
                            }

                            if (holdings.TryGetValue(s, out var keptH))
                            {
                                newHoldings[s] = (targetW, keptH.EntryPrice, keptH.EntryAtr, keptH.EntryDay);
                            }
                            else
                            {
                                double entryO = panel.Open[rowExec + s];
                                double entryAtr = panel.Atr14[rowSignal + s] > 0 ? panel.Atr14[rowSignal + s] : entryO * 0.02;
                                newHoldings[s] = (targetW, entryO, entryAtr, execDay);
                            }
                        }
                    }

                    holdings = newHoldings;
                }
            }
            else
            {
                daysSinceRebalance++;
            }

            // 3. Compute open[d+1] -> open[d+2] portfolio return + cash return at daily India Rf - costs
            double investedW = 0.0;
            double grossRet = 0.0;
            foreach (var kv in holdings)
            {
                int s = kv.Key;
                double w = kv.Value.Weight;
                double o1 = panel.Open[rowExec + s];
                double o2 = panel.Open[rowNext + s];
                if (o1 > 0 && o2 > 0)
                {
                    double rStock = Math.Clamp((o2 - o1) / o1, -0.35, 0.50);
                    grossRet += w * rStock;
                    investedW += w;
                }
            }

            double cashW = Math.Max(0.0, 1.0 - investedW);
            sumCashFrac += cashW;
            double netDayRet = grossRet + (cashW * panel.DailyRf[d]) - txCostToday;
            outcome.DailyNetReturns[idxOut] = netDayRet;

            // Indian 20% STCG annual tax settlement at fiscal/calendar year rollover (Section 5 & 17)
            afterTaxEquity *= (1.0 + netDayRet);
            int dtYear = panel.Dates[d].Year;
            if (dtYear != currentTaxYear)
            {
                if (cfg.ApplyStcgTax20Pct && annualRealizedGain > 0)
                {
                    afterTaxEquity *= Math.Max(0.5, 1.0 - (0.20 * Math.Min(annualRealizedGain, 1.5)));
                }
                annualRealizedGain = 0.0;
                currentTaxYear = dtYear;
            }
        }

        if (cfg.ApplyStcgTax20Pct && annualRealizedGain > 0)
        {
            afterTaxEquity *= Math.Max(0.5, 1.0 - (0.20 * Math.Min(annualRealizedGain, 1.5)));
        }

        outcome.AvgCashFraction = len > 0 ? sumCashFrac / len : 1.0;
        outcome.AfterTaxFinalEquity = Math.Max(0.01, afterTaxEquity);
        return outcome;
    }

    // ==================== SECTION 12 FITNESS FUNCTION ====================

    private static double ComputeFoldFitness(
        RuleGaPanel panel,
        SimOutcome sim,
        List<(int Start, int End)> subFolds,
        Nifty500RuleGaConfig cfg,
        int minRoundTrips)
    {
        if (sim.TradeReturns.Count < minRoundTrips)
        {
            return -1_000_000.0;
        }

        var foldSharpes = new List<double>(subFolds.Count);
        foreach (var (fs, fe) in subFolds)
        {
            int relS = Math.Max(0, fs - sim.StartDay);
            int relE = Math.Min(sim.DailyNetReturns.Length, fe - sim.StartDay);
            if (relE - relS < 40) continue;
            foldSharpes.Add(ComputeSharpe(sim.DailyNetReturns, panel.DailyRf, sim.StartDay, relS, relE));
        }

        if (foldSharpes.Count == 0) return -1_000_000.0;

        // Section 12 & 18.5: 20th percentile (worst-regime) when >= 5 folds, else mean - 0.5 * std
        double baseScore;
        if (foldSharpes.Count >= 5)
        {
            foldSharpes.Sort();
            int p20Idx = Math.Clamp((int)Math.Floor(0.20 * (foldSharpes.Count - 1)), 0, foldSharpes.Count - 1);
            baseScore = foldSharpes[p20Idx];
        }
        else
        {
            double mean = foldSharpes.Average();
            double std = StdDev(foldSharpes, mean);
            baseScore = mean - (0.5 * std);
        }

        double maxDd = ComputeMaxDrawdown(sim.DailyNetReturns);
        double years = Math.Max(0.25, sim.DailyNetReturns.Length / TradingDaysPerYear);
        double annualTurnover = sim.TotalTurnover / years;
        double top5Share = ComputeTop5PctProfitShare(sim.TradeReturns);

        double score = baseScore;
        score -= 0.5 * Math.Abs(maxDd);
        score -= cfg.TurnoverPenaltyWeight * Math.Max(0.0, annualTurnover - cfg.TurnoverCapAnnual);
        if (top5Share > 0.50)
        {
            score -= 0.30;
        }

        return score;
    }

    // ==================== SECTIONS 13-16 GA SEARCH PER WINDOW ====================

    private (Nifty500RuleGenome BestGenome, double TrainFit, double ValSharpe, double PlateauMedFit, int StoppedGen, double FinalDiv, int Evals)
        EvolveOnTrainingWindow(
            RuleGaPanel panel,
            PackedRulePanel packedPanel,
            RuleGaEvalSession? evalSession,
            int trainStart,
            int trainEnd,
            Nifty500RuleGaConfig cfg,
            int seed,
            CancellationToken ct,
            int[]? permutedStockMap = null)
    {
        var rng = new Random(seed);
        int valDays = Math.Min(cfg.ValidationSliceDays, Math.Max(30, (trainEnd - trainStart) / 6));
        int fitEnd = Math.Max(trainStart + 180, trainEnd - valDays);

        // Build 4-6 overlapping 12-month sub-folds inside [trainStart, fitEnd)
        var subFolds = BuildTrainingSubFolds(trainStart, fitEnd);
        double trainYears = Math.Max(0.5, (fitEnd - trainStart) / TradingDaysPerYear);
        int minTrades = Math.Max(25, (int)Math.Round(Math.Min(150.0, trainYears * 30.0)));

        // Initialize diverse population (first 4 seeded with sensible factor archetypes, rest uniform random)
        int popSize = cfg.PopulationSize;
        var pop = new List<Nifty500RuleGenome>(popSize)
        {
            new() { WMom20 = 0.25, WMom60 = 0.30, WRs60 = 0.20, WRev5 = 0.0, WTrend = 0.15, WLowVol = 0.10, WVolSurge = 0.0, K = 20, R = 15, StopAtr = 2.5, RankBuffer = 1.6, RegimeExposure = 0.35 },
            new() { WMom20 = 0.10, WMom60 = 0.35, WRs60 = 0.25, WRev5 = 0.0, WTrend = 0.10, WLowVol = 0.20, WVolSurge = 0.0, K = 25, R = 20, StopAtr = 3.0, RankBuffer = 1.8, RegimeExposure = 0.50 },
            new() { WMom20 = 0.30, WMom60 = 0.15, WRs60 = 0.15, WRev5 = 0.15, WTrend = 0.15, WLowVol = 0.05, WVolSurge = 0.05, K = 15, R = 10, StopAtr = 2.2, RankBuffer = 1.5, RegimeExposure = 0.20 },
            new() { WMom20 = 0.0, WMom60 = 0.25, WRs60 = 0.20, WRev5 = 0.10, WTrend = 0.15, WLowVol = 0.30, WVolSurge = 0.0, K = 22, R = 21, StopAtr = 2.8, RankBuffer = 2.0, RegimeExposure = 0.40 }
        };
        foreach (var g in pop) g.NormalizeAndClamp();
        while (pop.Count < popSize) pop.Add(CreateRandomGenome(rng));

        int tourK = cfg.InitialTournamentK;
        int totalEvals = 0;
        double bestValScore = double.NegativeInfinity;
        Nifty500RuleGenome? bestValGenome = null;
        double bestValTrainFit = double.NegativeInfinity;
        int staleValChecks = 0;
        int stoppedGen = cfg.MaxGenerations;
        double lastDiversity = 0.41;
        double prevBestTrainFit = double.NegativeInfinity;
        int trainStall = 0;

        var topValidationCandidates = new List<(Nifty500RuleGenome Genome, double ValScore, double TrainFit)>();

        for (int g = 1; g <= cfg.MaxGenerations; g++)
        {
            ct.ThrowIfCancellationRequested();

            double[] fits;
            if (permutedStockMap == null)
            {
                // Accelerated batch path: RTX 3050 CUDA GPU (if active) or zero-allocation AVX2 SIMD CPU!
                fits = evalSession != null
                    ? evalSession.EvaluateBatchFitness(pop, trainStart, fitEnd, subFolds, cfg, minTrades, ct)
                    : RuleGaEvalSession.EvaluateBatchCpuAvx2(packedPanel, pop, trainStart, fitEnd, subFolds, cfg, minTrades, ct);
            }
            else
            {
                fits = new double[pop.Count];
                Parallel.For(0, pop.Count, new ParallelOptions { CancellationToken = ct }, i =>
                {
                    var sim = SimulateWindow(panel, pop[i], trainStart, fitEnd, cfg, 1.0, permutedStockMap);
                    fits[i] = ComputeFoldFitness(panel, sim, subFolds, cfg, minTrades);
                });
            }
            totalEvals += pop.Count;

            double genBestFit = fits.Max();
            if (genBestFit > prevBestTrainFit + 0.01) { prevBestTrainFit = genBestFit; trainStall = 0; }
            else trainStall++;

            // Diversity tracking & collapse response (Section 16)
            lastDiversity = ComputeGenomeDiversity(pop, rng);
            double sigma = cfg.InitialMutationSigma * (1.0 - ((double)(g - 1) / cfg.MaxGenerations)) + cfg.MinMutationSigma;
            int nImmigrants = Math.Max(1, (int)Math.Round(cfg.BaseImmigrantFraction * popSize));

            if (lastDiversity < cfg.DiversityCollapseThreshold)
            {
                sigma *= 2.0;
                nImmigrants = Math.Max(2, (int)Math.Round(cfg.CollapseImmigrantFraction * popSize));
                tourK = Math.Max(2, tourK - 1);
            }
            else if (trainStall >= 5 && lastDiversity > 0.22)
            {
                tourK = Math.Min(5, tourK + 1);
                trainStall = 0;
            }

            // Every 5 generations (or final gen): check top 5 distinct genomes on untouched 90D validation slice (Section 13)
            if (g % 5 == 0 || g == cfg.MaxGenerations)
            {
                var top5 = SelectDistinctElites(pop, fits, 5, cfg.MinEliteDistance);
                double checkBestVal = double.NegativeInfinity;
                Nifty500RuleGenome? checkBestG = null;
                double checkBestTr = 0;

                double[] valScores;
                if (permutedStockMap == null)
                {
                    var topGenomes = top5.Select(x => x.Genome).ToList();
                    valScores = evalSession != null
                        ? evalSession.EvaluateBatchValidationScore(topGenomes, fitEnd, trainEnd, cfg, ct)
                        : RuleGaEvalSession.EvaluateBatchCpuAvx2(packedPanel, topGenomes, fitEnd, trainEnd, new[] { (fitEnd, trainEnd) }, cfg, 0, ct, isValidationMode: true);
                }
                else
                {
                    valScores = new double[top5.Count];
                    for (int vi = 0; vi < top5.Count; vi++)
                    {
                        var valSim = SimulateWindow(panel, top5[vi].Genome, fitEnd, trainEnd, cfg, 1.0, permutedStockMap);
                        double vSharpe = ComputeSharpe(valSim.DailyNetReturns, panel.DailyRf, fitEnd, 0, valSim.DailyNetReturns.Length);
                        double vDd = ComputeMaxDrawdown(valSim.DailyNetReturns);
                        valScores[vi] = vSharpe - (0.35 * Math.Abs(vDd));
                    }
                }
                totalEvals += top5.Count;

                for (int vi = 0; vi < top5.Count; vi++)
                {
                    var (cand, trFit) = top5[vi];
                    double vScore = valScores[vi];
                    if (vScore > checkBestVal)
                    {
                        checkBestVal = vScore;
                        checkBestG = cand.Clone();
                        checkBestTr = trFit;
                    }
                    topValidationCandidates.Add((cand.Clone(), vScore, trFit));
                }

                if (checkBestG != null && checkBestVal > bestValScore + 0.02)
                {
                    bestValScore = checkBestVal;
                    bestValGenome = checkBestG;
                    bestValTrainFit = checkBestTr;
                    staleValChecks = 0;
                }
                else
                {
                    staleValChecks++;
                }

                if (g >= 15 && staleValChecks >= cfg.EarlyStopPatienceChecks)
                {
                    stoppedGen = g;
                    break;
                }
            }

            if (g == cfg.MaxGenerations) break;

            // Build next generation: Distinct Elitism (5%) + Adaptive Tournament + BLX-alpha + Annealed Mutation + Random Immigrants
            int eliteCount = Math.Max(2, (int)Math.Round(cfg.EliteFraction * popSize));
            var elites = SelectDistinctElites(pop, fits, eliteCount, cfg.MinEliteDistance);
            var nextPop = new List<Nifty500RuleGenome>(popSize);
            foreach (var (eg, _) in elites) nextPop.Add(eg.Clone());

            int breedingTarget = Math.Max(nextPop.Count, popSize - nImmigrants);
            while (nextPop.Count < breedingTarget)
            {
                var p1 = TournamentSelect(pop, fits, tourK, rng);
                var p2 = TournamentSelect(pop, fits, tourK, rng);
                // Section 14: Never let a genome mate with an exact copy of itself
                for (int tries = 0; tries < 3 && Nifty500RuleGenome.NormalizedDistance(p1, p2) < 1e-4; tries++)
                {
                    p2 = TournamentSelect(pop, fits, tourK, rng);
                }

                var (c1, c2) = BlxAlphaCrossover(p1, p2, cfg.BlxAlpha, cfg.CrossoverRate, rng);
                nextPop.Add(MutateGenome(c1, sigma, rng));
                if (nextPop.Count < breedingTarget) nextPop.Add(MutateGenome(c2, sigma, rng));
            }

            while (nextPop.Count < popSize)
            {
                nextPop.Add(CreateRandomGenome(rng));
            }

            pop = nextPop;
        }

        // Section 13: Parameter-Plateau Robustness Selection — ALL 72 perturbations batched in ONE single GPU/AVX2 call!
        var chosen = bestValGenome ?? pop[0];
        double chosenPlateauMed = bestValTrainFit;

        if (cfg.RunPlateauRobustness && topValidationCandidates.Count > 0 && permutedStockMap == null)
        {
            var distinctTop = new List<(Nifty500RuleGenome Genome, double ValScore, double TrainFit)>();
            foreach (var item in topValidationCandidates.OrderByDescending(x => x.ValScore))
            {
                if (distinctTop.All(d => Nifty500RuleGenome.NormalizedDistance(d.Genome, item.Genome) > 0.05))
                {
                    distinctTop.Add(item);
                    if (distinctTop.Count >= 6) break;
                }
            }

            const int pertPerCand = 12;
            var allPerturbed = new List<Nifty500RuleGenome>(distinctTop.Count * pertPerCand);
            var plateauRng = new Random(seed + 999);
            foreach (var cand in distinctTop)
            {
                for (int p = 0; p < pertPerCand; p++) allPerturbed.Add(Perturb10Pct(cand.Genome, plateauRng));
            }

            var pertFitsAll = evalSession != null
                ? evalSession.EvaluateBatchFitness(allPerturbed, trainStart, fitEnd, subFolds, cfg, minTrades, ct)
                : RuleGaEvalSession.EvaluateBatchCpuAvx2(packedPanel, allPerturbed, trainStart, fitEnd, subFolds, cfg, minTrades, ct);
            totalEvals += allPerturbed.Count;

            double bestMed = double.NegativeInfinity;
            var slice = new double[pertPerCand];
            for (int cIdx = 0; cIdx < distinctTop.Count; cIdx++)
            {
                Array.Copy(pertFitsAll, cIdx * pertPerCand, slice, 0, pertPerCand);
                Array.Sort(slice);
                double med = slice[pertPerCand / 2];
                var cand = distinctTop[cIdx];
                double plateauScore = med + (0.35 * cand.ValScore);
                if (plateauScore > bestMed)
                {
                    bestMed = plateauScore;
                    chosen = cand.Genome.Clone();
                    chosenPlateauMed = med;
                    bestValScore = cand.ValScore;
                    bestValTrainFit = cand.TrainFit;
                }
            }
        }

        return (chosen, bestValTrainFit, bestValScore, chosenPlateauMed, stoppedGen, lastDiversity, totalEvals);
    }

    // ==================== FULL WALK-FORWARD + BASELINES + NULL TEST + HOLDOUT ====================

    private Nifty500RuleGaReport ExecuteRuleGaPipeline(UniverseHistoricalDataset dataset, Nifty500RuleGaConfig cfg, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        StatusMessage = "Building point-in-time Nifty 500 feature matrices (Section 11 & 18.3)...";
        var panel = BuildPanel(dataset, ct);
        var packedPanel = BuildPackedRulePanel(panel);
        using var evalSession = _accelerator?.CreateSession(packedPanel, cfg.ComputeMode);

        string backendDesc = evalSession?.BackendDescription
            ?? $"CPU SIMD ({System.Numerics.Vector<float>.Count * 32}-bit / {Environment.ProcessorCount} Threads)";
        bool usedGpu = evalSession?.UsesGpu ?? false;

        int T = panel.NumDays;
        bool isLongHistory = T >= 2200; // ~9+ years (1999-2026 has ~6,700 days)
        int warmupDays = Math.Min(250, Math.Max(120, T / 8));

        // Section 18.4: Final Hold-out (last 3 years on 1999+ data, else 20% fallback)
        int holdoutStart;
        if (isLongHistory)
        {
            DateTime targetHoldoutDt = panel.Dates[^1].AddYears(-cfg.HoldoutYears);
            holdoutStart = Array.BinarySearch(panel.Dates, targetHoldoutDt);
            if (holdoutStart < 0) holdoutStart = ~holdoutStart;
            holdoutStart = Math.Clamp(holdoutStart, warmupDays + 500, T - 120);
        }
        else
        {
            holdoutStart = Math.Max(warmupDays + 200, (int)(T * 0.80));
        }

        // Build chronological rolling/anchored walk-forward windows inside [warmupDays, holdoutStart)
        var windows = BuildWalkForwardWindows(panel.Dates, warmupDays, holdoutStart, cfg, isLongHistory);

        var report = new Nifty500RuleGaReport
        {
            Config = cfg,
            ComputeBackendUsed = backendDesc,
            UsedGpuAcceleration = usedGpu,
            DataSpan = T > 0 ? $"{panel.Dates[0]:yyyy-MM-dd} to {panel.Dates[^1]:yyyy-MM-dd}" : "N/A",
            TotalTradingDays = T,
            TotalUniverseStocks = panel.NumStocks,
            AvgEligibleStocksPerDay = T > warmupDays ? (int)Math.Round(panel.EligibleCountPerDay.Skip(warmupDays).Average()) : 0,
            UsedLongHistory1999 = isLongHistory,
            HoldoutPeriod = $"{panel.Dates[holdoutStart]:yyyy-MM-dd} to {panel.Dates[^1]:yyyy-MM-dd}"
        };

        if (windows.Count == 0 || panel.NumStocks < 15)
        {
            report.HonestVerdict = "INSUFFICIENT HISTORY — Need at least 2 years & 15 eligible stocks to run walk-forward GA.";
            return report;
        }

        // Run Walk-Forward across all windows, chaining ONLY out-of-sample returns!
        var chainedOosReturns = new List<double>(holdoutStart);
        var chainedOosDayIndices = new List<int>(holdoutStart);
        var chainedOosTrades = new List<double>();
        var chainedOosHoldDays = new List<int>();
        double chainedOosTurnover = 0.0;
        double chainedOosAfterTaxEq = 1.0;

        var doubleCostReturns = new List<double>(holdoutStart);
        var windowBestGenomes = new List<Nifty500RuleGenome>();
        var trainSharpes = new List<double>();
        var testSharpes = new List<double>();
        int totalEvaluations = 0;

        for (int w = 0; w < windows.Count; w++)
        {
            ct.ThrowIfCancellationRequested();
            var (trS, trE, teS, teE) = windows[w];
            StatusMessage = $"Walk-Forward Window {w + 1}/{windows.Count}: Train {panel.Dates[trS]:yyyy-MM}..{panel.Dates[trE]:yyyy-MM} -> Test {panel.Dates[teS]:yyyy-MM}..{panel.Dates[teE - 1]:yyyy-MM}";

            // Multi-seed search on final window (or all windows if <= 6 windows) for seed stability check
            int seedsThisWindow = (w == windows.Count - 1 || windows.Count <= 6) ? cfg.RandomSeeds.Length : 1;
            var seedGenomes = new List<(Nifty500RuleGenome Genome, double ValSharpe, double TrainFit, double PlateauMed, int StopGen, double Div)>();

            for (int si = 0; si < seedsThisWindow; si++)
            {
                int seed = cfg.RandomSeeds[si] + (w * 31);
                var res = EvolveOnTrainingWindow(panel, packedPanel, evalSession, trS, trE, cfg, seed, ct);
                totalEvaluations += res.Evals;
                seedGenomes.Add((res.BestGenome, res.ValSharpe, res.TrainFit, res.PlateauMedFit, res.StoppedGen, res.FinalDiv));
            }

            var bestSeed = seedGenomes.OrderByDescending(x => x.PlateauMed + 0.25 * x.ValSharpe).First();
            if (w == windows.Count - 1 && seedGenomes.Count >= 2)
            {
                // Section 16: Measure seed convergence across independent restarts
                double sumD = 0; int pairs = 0;
                for (int a = 0; a < seedGenomes.Count; a++)
                    for (int b = a + 1; b < seedGenomes.Count; b++)
                    {
                        sumD += Nifty500RuleGenome.NormalizedDistance(seedGenomes[a].Genome, seedGenomes[b].Genome);
                        pairs++;
                    }
                report.SeedConvergenceDistance = pairs > 0 ? Math.Round((decimal)(sumD / pairs), 3) : 0m;
                report.PlateauMedianFitness = Math.Round((decimal)bestSeed.PlateauMed, 3);
            }

            // Evaluate chosen genome ONCE out-of-sample on [teS, teE)
            var testSim = SimulateWindow(panel, bestSeed.Genome, teS, teE, cfg, costMultiplier: 1.0);
            var test2xSim = SimulateWindow(panel, bestSeed.Genome, teS, teE, cfg, costMultiplier: 2.0);
            var trSim = SimulateWindow(panel, bestSeed.Genome, trS, trE, cfg, costMultiplier: 1.0);

            double trSharpe = ComputeSharpe(trSim.DailyNetReturns, panel.DailyRf, trS, 0, trSim.DailyNetReturns.Length);
            double teSharpe = ComputeSharpe(testSim.DailyNetReturns, panel.DailyRf, teS, 0, testSim.DailyNetReturns.Length);
            double teCagr = ComputeCagrPct(testSim.DailyNetReturns);
            double teDd = ComputeMaxDrawdown(testSim.DailyNetReturns) * 100.0;
            double teYears = Math.Max(0.1, testSim.DailyNetReturns.Length / TradingDaysPerYear);

            trainSharpes.Add(trSharpe);
            testSharpes.Add(teSharpe);
            windowBestGenomes.Add(bestSeed.Genome);

            chainedOosReturns.AddRange(testSim.DailyNetReturns);
            for (int d = teS; d < teE; d++) chainedOosDayIndices.Add(d);
            chainedOosTrades.AddRange(testSim.TradeReturns);
            chainedOosHoldDays.AddRange(testSim.TradeHoldingDays);
            chainedOosTurnover += testSim.TotalTurnover;
            chainedOosAfterTaxEq *= testSim.AfterTaxFinalEquity;

            doubleCostReturns.AddRange(test2xSim.DailyNetReturns);

            report.WalkForwardWindows.Add(new RuleWalkForwardWindowResult
            {
                WindowIndex = w + 1,
                TrainPeriod = $"{panel.Dates[trS]:yyyy-MM-dd} to {panel.Dates[trE - 1]:yyyy-MM-dd}",
                TestPeriod = $"{panel.Dates[teS]:yyyy-MM-dd} to {panel.Dates[teE - 1]:yyyy-MM-dd}",
                TrainSharpe = Math.Round((decimal)trSharpe, 2),
                ValidationSharpe = Math.Round((decimal)bestSeed.ValSharpe, 2),
                TestNetCagrPct = Math.Round((decimal)teCagr, 2),
                TestSharpe = Math.Round((decimal)teSharpe, 2),
                TestMaxDrawdownPct = Math.Round((decimal)teDd, 2),
                TestAnnualTurnover = Math.Round((decimal)(testSim.TotalTurnover / teYears), 2),
                TestTrades = testSim.TradeReturns.Count,
                EarlyStoppedAtGen = bestSeed.StopGen,
                FinalDiversity = Math.Round((decimal)bestSeed.Div, 3),
                SelectedGenome = bestSeed.Genome
            });
        }

        // Champion genome = latest walk-forward window's plateau-validated genome
        var champion = windowBestGenomes[^1];
        report.ChampionGenome = champion;
        report.TotalEvaluationsCount = totalEvaluations;
        report.TrainToTestSharpeGap = Math.Round((decimal)(trainSharpes.Average() - testSharpes.Average()), 2);

        // Chained OOS Metrics + Bootstrap 95% CI + Deflated Sharpe Ratio (DSR)
        int oosFirstDay = chainedOosDayIndices[0];
        var oosArr = chainedOosReturns.ToArray();
        report.ChainedOosMetrics = BuildMetrics(
            oosArr,
            panel.DailyRf,
            oosFirstDay,
            chainedOosTrades,
            chainedOosHoldDays,
            chainedOosTurnover,
            0.0,
            chainedOosAfterTaxEq,
            totalEvaluations,
            computeBootstrapAndDsr: true);

        // 2x Transaction Cost Stress Test (Section 18.6 & 20.5)
        report.DoubleCostStressMetrics = BuildMetrics(
            doubleCostReturns.ToArray(),
            panel.DailyRf,
            oosFirstDay,
            chainedOosTrades,
            chainedOosHoldDays,
            chainedOosTurnover,
            0.0,
            1.0,
            totalEvaluations,
            computeBootstrapAndDsr: false);

        // Untouched Final Hold-Out — RUN ONCE after all evolution is frozen! (Section 18.4 & 20.1)
        StatusMessage = $"Running untouched final hold-out ({report.HoldoutPeriod})...";
        var holdoutSim = SimulateWindow(panel, champion, holdoutStart, T - 2, cfg, costMultiplier: 1.0);
        report.FinalHoldoutMetrics = BuildMetrics(
            holdoutSim.DailyNetReturns,
            panel.DailyRf,
            holdoutStart,
            holdoutSim.TradeReturns,
            holdoutSim.TradeHoldingDays,
            holdoutSim.TotalTurnover,
            holdoutSim.AvgCashFraction,
            holdoutSim.AfterTaxFinalEquity,
            totalEvaluations,
            computeBootstrapAndDsr: true);

        // Section 20.3: Mandatory Baselines over the EXACT same chained OOS span
        StatusMessage = "Computing mandatory baselines (Equal-Weight, Index, 12M-1M Momentum, Random Portfolios)...";
        int oosSpanStart = windows[0].TestStart;
        int oosSpanEnd = windows[^1].TestEnd;
        ComputeBaselines(panel, report, champion, oosSpanStart, oosSpanEnd, cfg);

        // Section 18.5: Performance by Regime (Bull / Bear / Sideways) & Rolling 3-Year Edge Decay
        report.RegimeBreakdown = ComputeRegimeBreakdown(oosArr, chainedOosDayIndices, panel);
        report.Rolling3YearEdgeDecay = ComputeRolling3YearEdgeDecay(oosArr, chainedOosDayIndices, panel);

        // Section 20.2: Permutation Null Test on most recent development window
        if (cfg.RunPermutationNullTest && windows.Count > 0)
        {
            StatusMessage = $"Running Permutation Null Test ({cfg.NullTestRepetitions} scrambled noise runs)...";
            var lastWin = windows[^1];
            report.NullTest = RunPermutationNullTest(panel, packedPanel, lastWin.TrainStart, lastWin.TrainEnd, cfg, (double)report.PlateauMedianFitness, ct);
        }

        // Live Today's Top-K Rule Portfolio Picks
        report.TodayPortfolioPicks = ScoreTodayPortfolioPicks(panel, champion, cfg);

        // Honest Validation Gate & Verdict (Section 20)
        var eqBaseline = report.Baselines.FirstOrDefault(b => b.Name.Contains("Equal-Weight"));
        var momBaseline = report.Baselines.FirstOrDefault(b => b.Name.Contains("12M-1M"));

        bool beatsEqWeight = eqBaseline == null || report.ChainedOosMetrics.NetSharpeRatio > eqBaseline.NetSharpe;
        bool beatsRandomP75 = report.GaPercentileVsRandom >= 75m;
        bool survivesDoubleCost = report.DoubleCostStressMetrics.NetSharpeRatio > 0m && report.DoubleCostStressMetrics.NetCagrPct > 0m;
        bool holdoutPositive = report.FinalHoldoutMetrics.NetSharpeRatio > 0.25m && report.FinalHoldoutMetrics.NetCagrPct > 0m;
        bool nullPassed = report.NullTest == null || report.NullTest.PassedNullTest;
        bool dsrOk = report.ChainedOosMetrics.DeflatedSharpeProbabilityPct >= 50m;

        if (!beatsEqWeight) report.Warnings.Add($"OOS Sharpe ({report.ChainedOosMetrics.NetSharpeRatio:N2}) did not beat Equal-Weight Nifty 500 ({eqBaseline!.NetSharpe:N2}).");
        if (momBaseline != null && report.ChainedOosMetrics.NetSharpeRatio <= momBaseline.NetSharpe)
            report.Warnings.Add($"OOS Sharpe ({report.ChainedOosMetrics.NetSharpeRatio:N2}) did not beat simple 12M-1M Monthly Momentum ({momBaseline.NetSharpe:N2}).");
        if (!survivesDoubleCost) report.Warnings.Add("Edge turns negative under 2x transaction cost stress test.");
        if (!nullPassed) report.Warnings.Add($"Failed permutation null test: real fitness did not exceed 95th percentile of scrambled noise ({report.NullTest!.NullP95Fitness:N2}).");
        if (!dsrOk) report.Warnings.Add($"Deflated Sharpe Ratio probability ({report.ChainedOosMetrics.DeflatedSharpeProbabilityPct:N1}%) indicates multiple-testing inflation risk.");
        if (report.TrainToTestSharpeGap > 0.75m) report.Warnings.Add($"Large train-to-test Sharpe gap ({report.TrainToTestSharpeGap:N2}) indicates partial overfitting.");

        report.PassedValidationGates = beatsEqWeight && beatsRandomP75 && survivesDoubleCost && holdoutPositive && nullPassed;
        report.HonestVerdict = report.PassedValidationGates
            ? $"VALIDATED FOR PAPER TRADING — OOS Sharpe {report.ChainedOosMetrics.NetSharpeRatio:N2} (Holdout {report.FinalHoldoutMetrics.NetSharpeRatio:N2}, {report.FinalHoldoutMetrics.NetCagrPct:N1}% CAGR, {report.GaPercentileVsRandom:N0}th pct vs random, survives 2x costs)."
            : $"HYPOTHESIS ONLY (DO NOT LIVE TRADE YET) — OOS Sharpe {report.ChainedOosMetrics.NetSharpeRatio:N2}, Holdout {report.FinalHoldoutMetrics.NetSharpeRatio:N2} ({report.FinalHoldoutMetrics.NetCagrPct:N1}% CAGR). Review {report.Warnings.Count} validation warning(s).";

        sw.Stop();
        report.ElapsedSeconds = Math.Round(sw.Elapsed.TotalSeconds, 2);
        report.EvaluationsPerSecond = sw.Elapsed.TotalSeconds > 0.01
            ? Math.Round(totalEvaluations / sw.Elapsed.TotalSeconds, 1)
            : 0.0;
        return report;
    }

    // ==================== STATISTICAL & BASELINE HELPERS ====================

    private static List<(int TrainStart, int TrainEnd, int TestStart, int TestEnd)> BuildWalkForwardWindows(
        DateTime[] dates, int warmupDays, int holdoutStart, Nifty500RuleGaConfig cfg, bool isLongHistory)
    {
        var list = new List<(int, int, int, int)>();
        if (isLongHistory)
        {
            DateTime t0 = dates[warmupDays];
            DateTime trEndDt = t0.AddYears(cfg.TrainYears);
            DateTime hoDt = dates[holdoutStart];

            while (trEndDt.AddMonths(cfg.TestMonths) <= hoDt)
            {
                DateTime teEndDt = trEndDt.AddMonths(cfg.TestMonths);
                int trS = FindDateIdx(dates, t0);
                int trE = FindDateIdx(dates, trEndDt);
                int teE = FindDateIdx(dates, teEndDt);
                if (trE > trS + 200 && teE > trE + 40)
                {
                    list.Add((trS, trE, trE, teE));
                }
                trEndDt = teEndDt;
                if (!cfg.UseAnchoredWindow) t0 = t0.AddMonths(cfg.TestMonths);
            }
        }
        else
        {
            // Section 18.7 5-year fallback: 540-day training, 63-day tests & steps
            int trS = warmupDays;
            int trainLen = Math.Min(540, Math.Max(220, (holdoutStart - warmupDays) / 2));
            int stepLen = 63;
            while (trS + trainLen + stepLen <= holdoutStart)
            {
                int trE = trS + trainLen;
                int teE = trE + stepLen;
                list.Add((trS, trE, trE, teE));
                if (!cfg.UseAnchoredWindow) trS += stepLen;
                else trainLen += stepLen;
            }
        }
        return list;
    }

    private static List<(int Start, int End)> BuildTrainingSubFolds(int trainStart, int fitEnd)
    {
        var folds = new List<(int, int)>();
        int span = fitEnd - trainStart;
        int foldLen = Math.Min(250, Math.Max(90, span / 3));
        int numFolds = span >= 1000 ? 6 : 4;
        if (span <= foldLen)
        {
            folds.Add((trainStart, fitEnd));
            return folds;
        }
        double step = (double)(span - foldLen) / Math.Max(1, numFolds - 1);
        for (int f = 0; f < numFolds; f++)
        {
            int s = trainStart + (int)Math.Round(f * step);
            int e = Math.Min(fitEnd, s + foldLen);
            folds.Add((s, e));
        }
        return folds;
    }

    private void ComputeBaselines(
        RuleGaPanel panel,
        Nifty500RuleGaReport report,
        Nifty500RuleGenome champion,
        int startDay,
        int endDay,
        Nifty500RuleGaConfig cfg)
    {
        int S = panel.NumStocks;
        int len = Math.Max(1, endDay - startDay);

        // 1. Equal-Weight Nifty 500 (same point-in-time eligible universe)
        var eqRets = new double[len];
        for (int d = startDay; d < endDay && d + 2 < panel.NumDays; d++)
        {
            int rowSig = d * S;
            int rowO1 = (d + 1) * S;
            int rowO2 = (d + 2) * S;
            double sum = 0; int cnt = 0;
            for (int s = 0; s < S; s++)
            {
                if (!panel.Eligible[rowSig + s]) continue;
                double o1 = panel.Open[rowO1 + s], o2 = panel.Open[rowO2 + s];
                if (o1 > 0 && o2 > 0)
                {
                    sum += Math.Clamp((o2 - o1) / o1, -0.35, 0.50);
                    cnt++;
                }
            }
            eqRets[d - startDay] = cnt > 0 ? (sum / cnt) : 0.0;
        }
        report.Baselines.Add(new BaselineComparisonItem
        {
            Name = "Equal-Weight Nifty 500 (Point-in-Time)",
            NetCagrPct = Math.Round((decimal)ComputeCagrPct(eqRets), 2),
            NetSharpe = Math.Round((decimal)ComputeSharpe(eqRets, panel.DailyRf, startDay, 0, len), 2),
            MaxDrawdownPct = Math.Round((decimal)(ComputeMaxDrawdown(eqRets) * 100.0), 2),
            AnnualTurnover = 0.5m,
            Notes = "Zero-skill equal weight across the identical point-in-time eligible universe."
        });

        // 2. Benchmark Index (Nifty 500 / Nifty 50)
        var idxRets = new double[len];
        for (int d = startDay; d < endDay && d + 2 < panel.NumDays; d++)
        {
            double o1 = panel.BenchOpen[d + 1] > 0 ? panel.BenchOpen[d + 1] : panel.BenchClose[d];
            double o2 = panel.BenchOpen[d + 2] > 0 ? panel.BenchOpen[d + 2] : panel.BenchClose[d + 1];
            idxRets[d - startDay] = (o1 > 0 && o2 > 0) ? Math.Clamp((o2 - o1) / o1, -0.25, 0.25) : 0.0;
        }
        report.Baselines.Add(new BaselineComparisonItem
        {
            Name = "Nifty 500 / Nifty 50 Index",
            NetCagrPct = Math.Round((decimal)ComputeCagrPct(idxRets), 2),
            NetSharpe = Math.Round((decimal)ComputeSharpe(idxRets, panel.DailyRf, startDay, 0, len), 2),
            MaxDrawdownPct = Math.Round((decimal)(ComputeMaxDrawdown(idxRets) * 100.0), 2),
            AnnualTurnover = 0.0m,
            Notes = "Buy-and-hold market index benchmark (price index if TRI unavailable)."
        });

        // 3. Hand-Chosen 12M-minus-1M Monthly Momentum Top-20 Baseline (Section 20.3)
        var mom12Rets = Simulate12Minus1MomentumBaseline(panel, startDay, endDay, cfg, out double momTurn);
        double yrs = Math.Max(0.25, len / TradingDaysPerYear);
        report.Baselines.Add(new BaselineComparisonItem
        {
            Name = "Fixed 12M-1M Momentum Top-20 Monthly",
            NetCagrPct = Math.Round((decimal)ComputeCagrPct(mom12Rets), 2),
            NetSharpe = Math.Round((decimal)ComputeSharpe(mom12Rets, panel.DailyRf, startDay, 0, len), 2),
            MaxDrawdownPct = Math.Round((decimal)(ComputeMaxDrawdown(mom12Rets) * 100.0), 2),
            AnnualTurnover = Math.Round((decimal)(momTurn / yrs), 2),
            Notes = "Simple non-evolved momentum factor rule after identical era-aware costs."
        });

        // 4. Random Top-K Portfolios Distribution (120 random rebalanced portfolios on identical schedule — Section 7 & 20.3)
        int randCount = 120;
        var randSharpes = new double[randCount];
        Parallel.For(0, randCount, rIdx =>
        {
            var rRng = new Random(9001 + rIdx * 7919);
            var rRets = SimulateRandomTopKPortfolio(panel, startDay, endDay, champion.K, champion.R, rRng);
            randSharpes[rIdx] = ComputeSharpe(rRets, panel.DailyRf, startDay, 0, rRets.Length);
        });
        Array.Sort(randSharpes);
        double gaSharpe = (double)report.ChainedOosMetrics.NetSharpeRatio;
        int beaten = randSharpes.Count(rs => gaSharpe > rs);

        report.RandomPortfolioMedianSharpe = Math.Round((decimal)randSharpes[randCount / 2], 2);
        report.RandomPortfolioP95Sharpe = Math.Round((decimal)randSharpes[(int)(randCount * 0.95)], 2);
        report.GaPercentileVsRandom = Math.Round((decimal)beaten / randCount * 100m, 1);
    }

    private static double[] Simulate12Minus1MomentumBaseline(RuleGaPanel panel, int startDay, int endDay, Nifty500RuleGaConfig cfg, out double turnover)
    {
        int S = panel.NumStocks;
        int len = Math.Max(0, endDay - startDay);
        var rets = new double[len];
        turnover = 0.0;
        var held = new HashSet<int>();
        var buf = new (int SIdx, float Val)[S];

        for (int d = startDay; d < endDay && d + 2 < panel.NumDays; d++)
        {
            int idx = d - startDay;
            double cost = 0.0;
            if (idx % 21 == 0)
            {
                int cnt = 0;
                int row = d * S;
                for (int s = 0; s < S; s++)
                {
                    if (!panel.Eligible[row + s]) continue;
                    float v = panel.FMom12Minus1[row + s];
                    if (!float.IsNaN(v)) buf[cnt++] = (s, v);
                }
                if (cnt > 0)
                {
                    Array.Sort(buf, 0, cnt, Comparer<(int SIdx, float Val)>.Create((a, b) => b.Val.CompareTo(a.Val)));
                    var nextHeld = new HashSet<int>();
                    for (int i = 0; i < Math.Min(20, cnt); i++) nextHeld.Add(buf[i].SIdx);
                    int changed = held.Count(h => !nextHeld.Contains(h)) + nextHeld.Count(h => !held.Contains(h));
                    double wPer = nextHeld.Count > 0 ? 1.0 / nextHeld.Count : 0.0;
                    double turnStep = changed * wPer;
                    turnover += turnStep;
                    cost = turnStep * panel.EraBaseCostPerSide[d];
                    held = nextHeld;
                }
            }

            if (held.Count > 0)
            {
                int r1 = (d + 1) * S, r2 = (d + 2) * S;
                double sum = 0; int valid = 0;
                foreach (int s in held)
                {
                    double o1 = panel.Open[r1 + s], o2 = panel.Open[r2 + s];
                    if (o1 > 0 && o2 > 0) { sum += Math.Clamp((o2 - o1) / o1, -0.35, 0.50); valid++; }
                }
                rets[idx] = (valid > 0 ? sum / valid : 0.0) - cost;
            }
        }
        return rets;
    }

    private static double[] SimulateRandomTopKPortfolio(RuleGaPanel panel, int startDay, int endDay, int K, int R, Random rng)
    {
        int S = panel.NumStocks;
        int len = Math.Max(0, endDay - startDay);
        var rets = new double[len];
        var held = new List<int>(K);
        var elig = new List<int>(S);

        for (int d = startDay; d < endDay && d + 2 < panel.NumDays; d++)
        {
            int idx = d - startDay;
            double cost = 0.0;
            if (idx % R == 0)
            {
                elig.Clear();
                int row = d * S;
                for (int s = 0; s < S; s++)
                    if (panel.Eligible[row + s]) elig.Add(s);

                var nextHeld = new List<int>(K);
                for (int k = 0; k < Math.Min(K, elig.Count); k++)
                {
                    int pickIdx = rng.Next(k, elig.Count);
                    (elig[k], elig[pickIdx]) = (elig[pickIdx], elig[k]);
                    nextHeld.Add(elig[k]);
                }
                if (held.Count > 0 && nextHeld.Count > 0)
                {
                    int overlap = nextHeld.Count(h => held.Contains(h));
                    double turn = 2.0 * (1.0 - ((double)overlap / Math.Max(1, nextHeld.Count)));
                    cost = turn * panel.EraBaseCostPerSide[d];
                }
                held = nextHeld;
            }

            if (held.Count > 0)
            {
                int r1 = (d + 1) * S, r2 = (d + 2) * S;
                double sum = 0; int valid = 0;
                foreach (int s in held)
                {
                    double o1 = panel.Open[r1 + s], o2 = panel.Open[r2 + s];
                    if (o1 > 0 && o2 > 0) { sum += Math.Clamp((o2 - o1) / o1, -0.35, 0.50); valid++; }
                }
                rets[idx] = (valid > 0 ? sum / valid : 0.0) - cost;
            }
        }
        return rets;
    }

    private PermutationNullTestResult RunPermutationNullTest(
        RuleGaPanel panel, PackedRulePanel packedPanel, int trainStart, int trainEnd, Nifty500RuleGaConfig cfg, double realFitness, CancellationToken ct)
    {
        int reps = Math.Clamp(cfg.NullTestRepetitions, 4, 20);
        var nullCfg = new Nifty500RuleGaConfig
        {
            PopulationSize = Math.Min(cfg.PopulationSize, 48),
            MaxGenerations = Math.Min(cfg.MaxGenerations, 20),
            EliteFraction = cfg.EliteFraction,
            InitialTournamentK = cfg.InitialTournamentK,
            ValidationSliceDays = cfg.ValidationSliceDays,
            RunPlateauRobustness = false,
            RunPermutationNullTest = false
        };

        var nullFits = new double[reps];
        for (int r = 0; r < reps; r++)
        {
            ct.ThrowIfCancellationRequested();
            // Permute stock feature columns randomly, breaking feature-to-return link (Section 20.2)
            var perm = Enumerable.Range(0, panel.NumStocks).ToArray();
            var pRng = new Random(77777 + r * 1013);
            for (int i = perm.Length - 1; i > 0; i--)
            {
                int j = pRng.Next(i + 1);
                (perm[i], perm[j]) = (perm[j], perm[i]);
            }

            var res = EvolveOnTrainingWindow(panel, packedPanel, null, trainStart, trainEnd, nullCfg, 55000 + r, ct, permutedStockMap: perm);
            nullFits[r] = res.ValSharpe;
        }

        Array.Sort(nullFits);
        double p50 = nullFits[reps / 2];
        double p95 = nullFits[Math.Min(reps - 1, (int)Math.Ceiling(0.95 * (reps - 1)))];
        double maxN = nullFits[^1];
        bool passed = realFitness > p95;

        return new PermutationNullTestResult
        {
            Repetitions = reps,
            RealValidationFitness = Math.Round((decimal)realFitness, 3),
            NullMedianFitness = Math.Round((decimal)p50, 3),
            NullP95Fitness = Math.Round((decimal)p95, 3),
            NullMaxFitness = Math.Round((decimal)maxN, 3),
            PassedNullTest = passed,
            Summary = passed
                ? $"Passed: Real fitness ({realFitness:F2}) exceeded 95th percentile of pure-noise permutations ({p95:F2})."
                : $"Caution: Real fitness ({realFitness:F2}) did not clear 95th percentile of scrambled noise ({p95:F2})."
        };
    }

    private static List<RegimePerformanceBreakdown> ComputeRegimeBreakdown(double[] oosRets, List<int> dayIndices, RuleGaPanel panel)
    {
        var names = new[] { "Bull Market", "Sideways / Chop", "Bear / Drawdown" };
        var result = new List<RegimePerformanceBreakdown>(3);
        for (byte tag = 0; tag <= 2; tag++)
        {
            var segRets = new List<double>();
            var segRfs = new List<double>();
            for (int i = 0; i < oosRets.Length && i < dayIndices.Count; i++)
            {
                int d = dayIndices[i];
                if (panel.MarketRegimeTag[d] == tag)
                {
                    segRets.Add(oosRets[i]);
                    segRfs.Add(panel.DailyRf[d]);
                }
            }
            if (segRets.Count < 20) continue;
            var arr = segRets.ToArray();
            var rfArr = segRfs.ToArray();
            result.Add(new RegimePerformanceBreakdown
            {
                Regime = names[tag],
                TradingDays = arr.Length,
                AnnualizedReturnPct = Math.Round((decimal)ComputeCagrPct(arr), 2),
                NetSharpe = Math.Round((decimal)ComputeSharpeArray(arr, rfArr), 2),
                MaxDrawdownPct = Math.Round((decimal)(ComputeMaxDrawdown(arr) * 100.0), 2)
            });
        }
        return result;
    }

    private static List<RollingSharpePoint> ComputeRolling3YearEdgeDecay(double[] oosRets, List<int> dayIndices, RuleGaPanel panel)
    {
        var pts = new List<RollingSharpePoint>();
        int win = 750; // ~3 NSE years
        if (oosRets.Length < win) return pts;

        for (int end = win; end <= oosRets.Length; end += 125) // semi-annual points
        {
            var slice = new double[win];
            var rfSlice = new double[win];
            for (int k = 0; k < win; k++)
            {
                slice[k] = oosRets[end - win + k];
                rfSlice[k] = panel.DailyRf[dayIndices[end - win + k]];
            }
            DateTime endDt = panel.Dates[dayIndices[end - 1]];
            pts.Add(new RollingSharpePoint
            {
                PeriodEnd = endDt.ToString("yyyy-MM"),
                Rolling3YrOosSharpe = Math.Round((decimal)ComputeSharpeArray(slice, rfSlice), 2),
                Rolling3YrCagrPct = Math.Round((decimal)ComputeCagrPct(slice), 2)
            });
        }
        return pts;
    }

    private static List<RuleGaTodayPick> ScoreTodayPortfolioPicks(RuleGaPanel panel, Nifty500RuleGenome g, Nifty500RuleGaConfig cfg)
    {
        int d = panel.NumDays - 1;
        if (d < 60) return new List<RuleGaTodayPick>();
        int S = panel.NumStocks;
        int row = d * S;

        var scored = new List<(int SIdx, double Score)>(S);
        for (int s = 0; s < S; s++)
        {
            if (!panel.Eligible[row + s]) continue;
            float f1 = panel.FMom20[row + s], f2 = panel.FMom60[row + s];
            if (float.IsNaN(f1) || float.IsNaN(f2)) continue;
            double sc = (g.WMom20 * f1) + (g.WMom60 * f2)
                      + (g.WRs60 * (float.IsNaN(panel.FRs60[row + s]) ? 0f : panel.FRs60[row + s]))
                      + (g.WRev5 * (float.IsNaN(panel.FRev5[row + s]) ? 0f : panel.FRev5[row + s]))
                      + (g.WTrend * (float.IsNaN(panel.FTrend[row + s]) ? 0f : panel.FTrend[row + s]))
                      + (g.WLowVol * (float.IsNaN(panel.FLowVol[row + s]) ? 0f : panel.FLowVol[row + s]))
                      + (g.WVolSurge * (float.IsNaN(panel.FVolSurge[row + s]) ? 0f : panel.FVolSurge[row + s]));
            scored.Add((s, sc));
        }

        scored.Sort((a, b) => b.Score.CompareTo(a.Score));
        var selected = new List<(int SIdx, double Score)>(g.K);
        var secCounts = new Dictionary<int, int>();
        int maxPerSec = Math.Max(1, (int)Math.Floor(g.K * cfg.MaxSectorWeight));
        foreach (var item in scored)
        {
            int sid = panel.SectorIds[item.SIdx];
            if (secCounts.GetValueOrDefault(sid) >= maxPerSec) continue;
            selected.Add(item);
            secCounts[sid] = secCounts.GetValueOrDefault(sid) + 1;
            if (selected.Count >= g.K) break;
        }

        double grossExp = panel.BenchBelowSma100[d] ? g.RegimeExposure : 1.0;
        double sumInvAtr = 0;
        var invAtrs = new double[selected.Count];
        for (int i = 0; i < selected.Count; i++)
        {
            int s = selected[i].SIdx;
            double c = panel.Close[row + s], a = panel.Atr14[row + s];
            double atrPct = (c > 0 && a > 0) ? Math.Clamp(a / c, 0.008, 0.08) : 0.025;
            invAtrs[i] = cfg.UseInverseAtrWeighting ? (1.0 / atrPct) : 1.0;
            sumInvAtr += invAtrs[i];
        }

        var picks = new List<RuleGaTodayPick>(selected.Count);
        for (int i = 0; i < selected.Count; i++)
        {
            int s = selected[i].SIdx;
            double c = panel.Close[row + s];
            double a = panel.Atr14[row + s] > 0 ? panel.Atr14[row + s] : c * 0.02;
            double wPct = sumInvAtr > 0 ? Math.Min(cfg.MaxSingleStockWeight, grossExp * (invAtrs[i] / sumInvAtr)) * 100.0 : 0.0;
            picks.Add(new RuleGaTodayPick
            {
                Rank = i + 1,
                Symbol = panel.Symbols[s],
                CompanyName = panel.Companies[s],
                Sector = panel.Sectors[s],
                CurrentPrice = Math.Round((decimal)c, 2),
                CompositeRuleScore = Math.Round((decimal)((selected[i].Score + 0.5) * 100.0), 1),
                SuggestedWeightPct = Math.Round((decimal)wPct, 2),
                StopLossPrice = Math.Round((decimal)Math.Max(0.5, c - (g.StopAtr * a)), 2),
                Mom20RankPct = Math.Round((decimal)((panel.FMom20[row + s] + 0.5f) * 100f), 0),
                Mom60RankPct = Math.Round((decimal)((panel.FMom60[row + s] + 0.5f) * 100f), 0),
                Rs60RankPct = Math.Round((decimal)(((float.IsNaN(panel.FRs60[row + s]) ? 0f : panel.FRs60[row + s]) + 0.5f) * 100f), 0),
                LowVolRankPct = Math.Round((decimal)(((float.IsNaN(panel.FLowVol[row + s]) ? 0f : panel.FLowVol[row + s]) + 0.5f) * 100f), 0)
            });
        }
        return picks;
    }

    // ==================== GA OPERATORS (SECTIONS 14-16) ====================

    private static Nifty500RuleGenome CreateRandomGenome(Random rng)
    {
        var v = new double[12];
        for (int i = 0; i < 12; i++)
            v[i] = Nifty500RuleGenome.LowerBounds[i] + rng.NextDouble() * (Nifty500RuleGenome.UpperBounds[i] - Nifty500RuleGenome.LowerBounds[i]);
        return Nifty500RuleGenome.FromVector(v);
    }

    private static Nifty500RuleGenome TournamentSelect(List<Nifty500RuleGenome> pop, double[] fits, int k, Random rng)
    {
        int bestIdx = rng.Next(pop.Count);
        double bestFit = fits[bestIdx];
        for (int i = 1; i < k; i++)
        {
            int idx = rng.Next(pop.Count);
            if (fits[idx] > bestFit) { bestFit = fits[idx]; bestIdx = idx; }
        }
        return pop[bestIdx];
    }

    private static List<(Nifty500RuleGenome Genome, double Fit)> SelectDistinctElites(
        List<Nifty500RuleGenome> pop, double[] fits, int count, double minDist)
    {
        var order = Enumerable.Range(0, pop.Count).OrderByDescending(i => fits[i]).ToList();
        var chosen = new List<(Nifty500RuleGenome Genome, double Fit)>(count);
        foreach (int idx in order)
        {
            if (chosen.All(c => Nifty500RuleGenome.NormalizedDistance(c.Genome, pop[idx]) > minDist))
            {
                chosen.Add((pop[idx], fits[idx]));
                if (chosen.Count >= count) break;
            }
        }
        // Fallback fill if population completely converged
        if (chosen.Count == 0 && order.Count > 0) chosen.Add((pop[order[0]], fits[order[0]]));
        return chosen;
    }

    private static (Nifty500RuleGenome C1, Nifty500RuleGenome C2) BlxAlphaCrossover(
        Nifty500RuleGenome p1, Nifty500RuleGenome p2, double alpha, double rate, Random rng)
    {
        if (rng.NextDouble() > rate) return (p1.Clone(), p2.Clone());
        var v1 = p1.ToVector();
        var v2 = p2.ToVector();
        var c1 = new double[12];
        var c2 = new double[12];
        for (int i = 0; i < 12; i++)
        {
            double lo = Math.Min(v1[i], v2[i]);
            double hi = Math.Max(v1[i], v2[i]);
            double pad = alpha * (hi - lo);
            double a = Math.Max(Nifty500RuleGenome.LowerBounds[i], lo - pad);
            double b = Math.Min(Nifty500RuleGenome.UpperBounds[i], hi + pad);
            c1[i] = a + rng.NextDouble() * (b - a);
            c2[i] = a + rng.NextDouble() * (b - a);
        }
        return (Nifty500RuleGenome.FromVector(c1), Nifty500RuleGenome.FromVector(c2));
    }

    private static Nifty500RuleGenome MutateGenome(Nifty500RuleGenome g, double sigmaFrac, Random rng)
    {
        var v = g.ToVector();
        double geneProb = 1.0 / 12.0; // Section 15: 1/L per gene
        for (int i = 0; i < 12; i++)
        {
            if (rng.NextDouble() < geneProb)
            {
                double span = Nifty500RuleGenome.UpperBounds[i] - Nifty500RuleGenome.LowerBounds[i];
                double noise = NextGaussian(rng) * sigmaFrac * span;
                v[i] = Math.Clamp(v[i] + noise, Nifty500RuleGenome.LowerBounds[i], Nifty500RuleGenome.UpperBounds[i]);
            }
        }
        return Nifty500RuleGenome.FromVector(v);
    }

    private static Nifty500RuleGenome Perturb10Pct(Nifty500RuleGenome g, Random rng)
    {
        var v = g.ToVector();
        for (int i = 0; i < 12; i++)
        {
            double span = Nifty500RuleGenome.UpperBounds[i] - Nifty500RuleGenome.LowerBounds[i];
            double delta = (rng.NextDouble() * 2.0 - 1.0) * 0.10 * span;
            v[i] = Math.Clamp(v[i] + delta, Nifty500RuleGenome.LowerBounds[i], Nifty500RuleGenome.UpperBounds[i]);
        }
        return Nifty500RuleGenome.FromVector(v);
    }

    private static double ComputeGenomeDiversity(List<Nifty500RuleGenome> pop, Random rng)
    {
        int n = pop.Count;
        if (n < 2) return 0.0;
        int pairs = Math.Min(200, n * (n - 1) / 2);
        double sum = 0.0;
        for (int p = 0; p < pairs; p++)
        {
            int i = rng.Next(n);
            int j = rng.Next(n);
            if (i == j) j = (j + 1) % n;
            sum += Nifty500RuleGenome.NormalizedDistance(pop[i], pop[j]);
        }
        return sum / pairs;
    }

    private static double NextGaussian(Random rng)
    {
        double u1 = Math.Max(1e-12, rng.NextDouble());
        double u2 = rng.NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
    }

    // ==================== METRICS, BOOTSTRAP CI & DEFLATED SHARPE RATIO ====================

    private static RuleBacktestMetrics BuildMetrics(
        double[] dailyRets,
        double[] dailyRf,
        int startDay,
        List<double> tradeReturns,
        List<int> holdDays,
        double totalTurnover,
        double avgCashFrac,
        double afterTaxFinalEq,
        int totalTrials,
        bool computeBootstrapAndDsr)
    {
        var m = new RuleBacktestMetrics();
        if (dailyRets.Length < 5) return m;

        double years = Math.Max(0.25, dailyRets.Length / TradingDaysPerYear);
        double eq = 1.0;
        foreach (double r in dailyRets) eq *= (1.0 + r);

        double cagr = (Math.Pow(Math.Max(0.01, eq), 1.0 / years) - 1.0) * 100.0;
        double afterTaxCagr = (Math.Pow(Math.Max(0.01, afterTaxFinalEq), 1.0 / years) - 1.0) * 100.0;
        double sharpe = ComputeSharpe(dailyRets, dailyRf, startDay, 0, dailyRets.Length);
        double sortino = ComputeSortino(dailyRets, dailyRf, startDay);
        double maxDd = ComputeMaxDrawdown(dailyRets) * 100.0;
        double calmar = maxDd > 0.5 ? cagr / maxDd : cagr;

        m.NetCagrPct = Math.Round((decimal)Math.Clamp(cagr, -99, 300), 2);
        m.AfterTaxCagrPct = Math.Round((decimal)Math.Clamp(afterTaxCagr, -99, 300), 2);
        m.TotalNetReturnPct = Math.Round((decimal)Math.Clamp((eq - 1.0) * 100.0, -99, 99999), 2);
        m.NetSharpeRatio = Math.Round((decimal)Math.Clamp(sharpe, -8, 8), 2);
        m.SortinoRatio = Math.Round((decimal)Math.Clamp(sortino, -10, 12), 2);
        m.CalmarRatio = Math.Round((decimal)Math.Clamp(calmar, -10, 20), 2);
        m.MaxDrawdownPct = Math.Round((decimal)maxDd, 2);
        m.AnnualTurnover = Math.Round((decimal)(totalTurnover / years), 2);
        m.RoundTripTrades = tradeReturns.Count;
        m.AvgCashAllocationPct = Math.Round((decimal)(avgCashFrac * 100.0), 1);
        m.Top5PctProfitSharePct = Math.Round((decimal)(ComputeTop5PctProfitShare(tradeReturns) * 100.0), 1);

        if (tradeReturns.Count > 0)
        {
            var wins = tradeReturns.Where(r => r > 0).ToList();
            var losses = tradeReturns.Where(r => r <= 0).ToList();
            m.HitRatePct = Math.Round((decimal)wins.Count / tradeReturns.Count * 100m, 1);
            double avgW = wins.Count > 0 ? wins.Average() : 0.0;
            double avgL = losses.Count > 0 ? Math.Abs(losses.Average()) : 0.0;
            m.PayoffRatio = avgL > 1e-6 ? Math.Round((decimal)Math.Min(20.0, avgW / avgL), 2) : 0m;
            m.AvgHoldingDays = holdDays.Count > 0 ? Math.Round((decimal)holdDays.Average(), 1) : 0m;
        }

        if (computeBootstrapAndDsr && dailyRets.Length >= 30)
        {
            var (ciLo, ciHi) = ComputeBootstrapSharpeCi(dailyRets, dailyRf, startDay, 250);
            m.BootstrapSharpeCiLow = Math.Round((decimal)ciLo, 2);
            m.BootstrapSharpeCiHigh = Math.Round((decimal)ciHi, 2);
            m.DeflatedSharpeProbabilityPct = Math.Round((decimal)(ComputeDeflatedSharpeProbability(dailyRets, dailyRf, startDay, Math.Max(10, totalTrials)) * 100.0), 1);
        }

        return m;
    }

    private static double ComputeSharpe(double[] rets, double[] dailyRf, int startDay, int relS, int relE)
    {
        int n = relE - relS;
        if (n < 5) return 0.0;
        double sum = 0;
        for (int i = relS; i < relE; i++)
        {
            int rfIdx = Math.Clamp(startDay + i, 0, dailyRf.Length - 1);
            sum += rets[i] - dailyRf[rfIdx];
        }
        double mean = sum / n;
        double varSum = 0;
        for (int i = relS; i < relE; i++)
        {
            int rfIdx = Math.Clamp(startDay + i, 0, dailyRf.Length - 1);
            double ex = (rets[i] - dailyRf[rfIdx]) - mean;
            varSum += ex * ex;
        }
        double std = Math.Sqrt(varSum / n);
        return std > 1e-9 ? (mean / std) * Math.Sqrt(TradingDaysPerYear) : 0.0;
    }

    private static double ComputeSharpeArray(double[] rets, double[] rfArr)
    {
        int n = rets.Length;
        if (n < 5) return 0.0;
        double sum = 0;
        for (int i = 0; i < n; i++) sum += rets[i] - rfArr[i];
        double mean = sum / n;
        double varSum = 0;
        for (int i = 0; i < n; i++) { double ex = (rets[i] - rfArr[i]) - mean; varSum += ex * ex; }
        double std = Math.Sqrt(varSum / n);
        return std > 1e-9 ? (mean / std) * Math.Sqrt(TradingDaysPerYear) : 0.0;
    }

    private static double ComputeSortino(double[] rets, double[] dailyRf, int startDay)
    {
        int n = rets.Length;
        if (n < 5) return 0.0;
        double sum = 0, downSq = 0;
        for (int i = 0; i < n; i++)
        {
            double ex = rets[i] - dailyRf[Math.Clamp(startDay + i, 0, dailyRf.Length - 1)];
            sum += ex;
            if (ex < 0) downSq += ex * ex;
        }
        double mean = sum / n;
        double downStd = Math.Sqrt(downSq / n);
        return downStd > 1e-9 ? (mean / downStd) * Math.Sqrt(TradingDaysPerYear) : 0.0;
    }

    private static double ComputeMaxDrawdown(double[] rets)
    {
        double eq = 1.0, peak = 1.0, maxDd = 0.0;
        for (int i = 0; i < rets.Length; i++)
        {
            eq *= (1.0 + rets[i]);
            if (eq > peak) peak = eq;
            double dd = peak > 0 ? (peak - eq) / peak : 0.0;
            if (dd > maxDd) maxDd = dd;
        }
        return maxDd;
    }

    private static double ComputeCagrPct(double[] rets)
    {
        if (rets.Length == 0) return 0.0;
        double eq = 1.0;
        for (int i = 0; i < rets.Length; i++) eq *= (1.0 + rets[i]);
        double years = Math.Max(0.25, rets.Length / TradingDaysPerYear);
        return (Math.Pow(Math.Max(0.01, eq), 1.0 / years) - 1.0) * 100.0;
    }

    private static double ComputeTop5PctProfitShare(List<double> tradeReturns)
    {
        var wins = tradeReturns.Where(r => r > 0).OrderByDescending(r => r).ToList();
        if (wins.Count < 10) return 0.0;
        double totalProfit = wins.Sum();
        if (totalProfit <= 1e-9) return 0.0;
        int topN = Math.Max(1, (int)Math.Ceiling(wins.Count * 0.05));
        return wins.Take(topN).Sum() / totalProfit;
    }

    private static (double Low, double High) ComputeBootstrapSharpeCi(double[] rets, double[] dailyRf, int startDay, int iterations)
    {
        int n = rets.Length;
        int blockSize = 10; // Block bootstrap preserves short-term autocorrelation
        var rng = new Random(4242);
        var samples = new double[iterations];
        var buf = new double[n];
        var rfBuf = new double[n];

        for (int it = 0; it < iterations; it++)
        {
            int pos = 0;
            while (pos < n)
            {
                int srcStart = rng.Next(0, Math.Max(1, n - blockSize));
                for (int k = 0; k < blockSize && pos < n; k++)
                {
                    buf[pos] = rets[srcStart + k];
                    rfBuf[pos] = dailyRf[Math.Clamp(startDay + srcStart + k, 0, dailyRf.Length - 1)];
                    pos++;
                }
            }
            samples[it] = ComputeSharpeArray(buf, rfBuf);
        }
        Array.Sort(samples);
        return (samples[(int)(iterations * 0.025)], samples[(int)(iterations * 0.975)]);
    }

    /// <summary>
    /// Bailey & Lopez de Prado Deflated Sharpe Ratio (DSR): probability that the observed Sharpe
    /// exceeds the expected maximum Sharpe from N independent noise trials, accounting for skewness & kurtosis.
    /// </summary>
    public static double ComputeDeflatedSharpeProbability(double[] rets, double[] dailyRf, int startDay, int numTrials)
    {
        int T = rets.Length;
        if (T < 20) return 0.0;

        var ex = new double[T];
        double mean = 0;
        for (int i = 0; i < T; i++)
        {
            ex[i] = rets[i] - dailyRf[Math.Clamp(startDay + i, 0, dailyRf.Length - 1)];
            mean += ex[i];
        }
        mean /= T;

        double m2 = 0, m3 = 0, m4 = 0;
        for (int i = 0; i < T; i++)
        {
            double d = ex[i] - mean;
            double d2 = d * d;
            m2 += d2;
            m3 += d2 * d;
            m4 += d2 * d2;
        }
        m2 /= T;
        if (m2 <= 1e-12) return 0.0;
        double std = Math.Sqrt(m2);
        double skew = (m3 / T) / (std * std * std);
        double kurt = Math.Clamp((m4 / T) / (m2 * m2), 1.5, 30.0);

        double srDaily = mean / std;
        // Expected max daily SR under N trials: Euler-Mascheroni approximation
        double nEff = Math.Max(2.0, numTrials);
        double eulerGamma = 0.5772156649;
        double srZeroDaily = Math.Sqrt(1.0 / T) * (((1.0 - eulerGamma) * InverseNormalCdf(1.0 - (1.0 / nEff)))
                           + (eulerGamma * InverseNormalCdf(1.0 - (1.0 / (nEff * Math.E)))));

        double denomSq = Math.Max(1e-9, 1.0 - (skew * srDaily) + (((kurt - 1.0) / 4.0) * srDaily * srDaily));
        double z = ((srDaily - srZeroDaily) * Math.Sqrt(T - 1.0)) / Math.Sqrt(denomSq);
        return NormalCdf(z);
    }

    private static double NormalCdf(double z)
    {
        // Abramowitz & Stegun 7.1.26 erf approximation
        double x = z / Math.Sqrt(2.0);
        double sign = x < 0 ? -1.0 : 1.0;
        x = Math.Abs(x);
        double t = 1.0 / (1.0 + 0.3275911 * x);
        double y = 1.0 - (((((1.061405429 * t - 1.453152027) * t + 1.421413741) * t - 0.284496736) * t + 0.254829592) * t * Math.Exp(-x * x));
        return 0.5 * (1.0 + sign * y);
    }

    private static double InverseNormalCdf(double p)
    {
        p = Math.Clamp(p, 1e-6, 1.0 - 1e-6);
        // Beasley-Springer-Moro / Acklam fast approximation
        double q = p - 0.5;
        if (Math.Abs(q) <= 0.425)
        {
            double r = 0.180625 - q * q;
            return q * (((((((2509.0809287301226727 * r + 33430.575583588128105) * r + 67265.770927008700853) * r + 45921.953931549871457) * r + 13731.693765509461125) * r + 1971.5909503065514427) * r + 133.14166789178437745) * r + 3.387132872796366608)
                     / (((((((5226.495278852854561 * r + 28729.085735721942674) * r + 39307.89580009271061) * r + 21213.794301586595867) * r + 5394.1960214247511077) * r + 687.1870074920579083) * r + 42.313330701600911252) * r + 1.0);
        }
        double r2 = q < 0 ? p : 1.0 - p;
        double s = Math.Sqrt(-Math.Log(r2));
        double val = (s <= 5.0)
            ? (((((((0.00077454501427834140764 * (s - 1.6) + 0.022723844989269184583) * (s - 1.6) + 0.24178072517745061177) * (s - 1.6) + 1.27045825245236838258) * (s - 1.6) + 3.64784832476320460504) * (s - 1.6) + 5.7694972214606914055) * (s - 1.6) + 4.6303378461565452959) * (s - 1.6) + 1.42343711074968357734)
              / (((((((1.05075007164441684324e-9 * (s - 1.6) + 0.0005475938084995344946) * (s - 1.6) + 0.0151986665636164571966) * (s - 1.6) + 0.14810397642748007459) * (s - 1.6) + 0.68976733498510000455) * (s - 1.6) + 1.6763848301838038494) * (s - 1.6) + 2.05319162663775882187) * (s - 1.6) + 1.0)
            : 4.5;
        return q < 0 ? -val : val;
    }

    private static int FindDateIdx(DateTime[] dates, DateTime target)
    {
        int idx = Array.BinarySearch(dates, target);
        return idx < 0 ? Math.Clamp(~idx, 0, dates.Length - 1) : idx;
    }

    private static double StdDev(List<double> vals, double mean)
    {
        if (vals.Count == 0) return 0.0;
        double s = 0;
        foreach (double v in vals) { double d = v - mean; s += d * d; }
        return Math.Sqrt(s / vals.Count);
    }
}
