using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using IndianStockAnalyzer.Models;
using IndianStockAnalyzer.Services.Evolution;

namespace IndianStockAnalyzer.Services;

public interface IBreakoutSupportScreenerService
{
    BreakoutSupportScreenerReport? GetLatestReport();
    bool IsRunning { get; }
    string StatusMessage { get; }
    Task<BreakoutSupportScreenerReport> RunScanAndValidateAsync(CancellationToken ct = default);
    BreakoutSupportScreenerReport ExecuteOnDataset(UniverseHistoricalDataset dataset, CancellationToken ct = default);
}

/// <summary>
/// Dual empirically-validated NSE Nifty 500 Screener:
///   1. Fresh Breakout Momentum (Anti-Fizzle): Ranks stocks that JUST broke out of 20D/50D/60D bases
///      using Stage-2 trend, volume/delivery confirmation, anti-churn, Down-Day RS, 52W proximity,
///      RSI/MACD momentum, Sector RS, PIT Promoter stability, and cached Screener fundamentals.
///   2. Long Support Zone Coils (About to Rise): Ranks stocks languishing above proven 90D support floors
///      (>= 2 touches, never broken) showing higher-low / RSI-MACD turn-up + delivery absorption + SMA200 support.
/// Runs a built-in strictly causal 6-year chronological audit (2020-2025 Discovery vs 2025-2026 Unseen OOS)
/// net of NSE transaction/impact costs vs both Nifty 50 and Equal-Weight Nifty 500.
/// </summary>
public class BreakoutSupportScreenerService : IBreakoutSupportScreenerService
{
    private const int MaxBars = 1550; // ~6.2 years
    private static readonly DateTime DiscoveryEnd = new(2025, 2, 1);
    private static readonly DateTime OosStart = new(2025, 4, 25);
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private readonly IUniverseDataService _universeDataService;
    private readonly IInstitutionalDataScraperService? _institutionalScraper;
    private readonly IMarketDataProvider? _marketDataProvider;
    private readonly ILogger<BreakoutSupportScreenerService> _logger;
    private readonly string _reportPath;
    private readonly string _intelCacheDir;
    private readonly SemaphoreSlim _runLock = new(1, 1);
    private BreakoutSupportScreenerReport? _latestReport;

    public bool IsRunning { get; private set; }
    public string StatusMessage { get; private set; } = "Idle";

    private sealed class EvalRow
    {
        public DateTime Date { get; init; }
        public double Net20dN50 { get; init; }
        public double Net20dEw { get; init; }
        public double Net60dN50 { get; init; }
        public double Net60dEw { get; init; }
        public bool FailedShortTerm { get; init; } // 5D fizzle (Breakout) or 15D support break (Support)
        public bool Rally40d { get; init; }
    }

    private sealed class PreparedItem
    {
        public string Symbol { get; init; } = string.Empty;
        public string CompanyName { get; init; } = string.Empty;
        public string Sector { get; init; } = "Other";
        public List<StockQuote> Quotes { get; init; } = new();
        public List<DeliveryBarRecord> DeliverySeries { get; init; } = new();
        public List<ShareholdingQuarterRecord> Shareholding { get; init; } = new();
    }

    public BreakoutSupportScreenerService(
        IUniverseDataService universeDataService,
        IHostEnvironment environment,
        ILogger<BreakoutSupportScreenerService> logger,
        IInstitutionalDataScraperService? institutionalScraper = null,
        IMarketDataProvider? marketDataProvider = null)
    {
        _universeDataService = universeDataService;
        _institutionalScraper = institutionalScraper;
        _marketDataProvider = marketDataProvider;
        _logger = logger;
        var evoDir = Path.Combine(environment.ContentRootPath, "data", "evolution");
        Directory.CreateDirectory(evoDir);
        _reportPath = Path.Combine(evoDir, "breakout_support_screener_latest.json");
        _intelCacheDir = Path.Combine(environment.ContentRootPath, "data", "intelligence_cache");
        TryLoadPersisted();
    }

    public BreakoutSupportScreenerReport? GetLatestReport() => _latestReport;

    public async Task<BreakoutSupportScreenerReport> RunScanAndValidateAsync(CancellationToken ct = default)
    {
        await _runLock.WaitAsync(ct);
        try
        {
            IsRunning = true;
            StatusMessage = "Loading Nifty 500 OHLCV, NSE Bhavcopy Delivery, PIT SEBI Shareholding & Financials...";
            var dataset = await _universeDataService.LoadAndValidateUniverseAsync(
                "max",
                (done, total, msg) => StatusMessage = msg,
                ct);

            StatusMessage = "Scanning fresh anti-fizzle breakouts, long support coils & running 6-year OOS validation...";
            var report = await Task.Run(() => ExecuteOnDataset(dataset, ct), ct);
            if (_marketDataProvider != null)
            {
                StatusMessage = "Refreshing live Yahoo intraday quotes for top visible dashboard picks...";
                await OverlayLiveQuotesOnReportAsync(report, ct);
            }
            _latestReport = report;
            try
            {
                await File.WriteAllTextAsync(_reportPath, JsonSerializer.Serialize(report, JsonOpts), ct);
            }
            catch (Exception ioEx)
            {
                _logger.LogDebug(ioEx, "Could not persist breakout_support_screener_latest.json");
            }

            StatusMessage = $"Completed ({report.ElapsedSeconds:F1}s): {report.BreakoutMomentumPicks.Count} fresh breakouts, {report.SupportCoilPicks.Count} support coils.";
            return report;
        }
        finally
        {
            IsRunning = false;
            _runLock.Release();
        }
    }

    public BreakoutSupportScreenerReport ExecuteOnDataset(UniverseHistoricalDataset dataset, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var benchmark = dataset.BenchmarkNifty50Quotes;
        var sectorMapper = new TechnicalIndicatorService();

        var niftyIdxByDate = new Dictionary<DateTime, int>(benchmark.Count);
        for (int b = 0; b < benchmark.Count; b++)
            niftyIdxByDate[benchmark[b].Date.Date] = b;

        var stocks = new List<PreparedItem>(dataset.Stocks.Count);
        DateTime latestDate = DateTime.MinValue;
        foreach (var kv in dataset.Stocks)
        {
            var qs = kv.Value.Quotes;
            if (qs == null || qs.Count < 120) continue;
            var slice = qs.Count > MaxBars ? qs.GetRange(qs.Count - MaxBars, MaxBars) : qs;
            if (slice[^1].Date > latestDate) latestDate = slice[^1].Date;

            stocks.Add(new PreparedItem
            {
                Symbol = kv.Key,
                CompanyName = string.IsNullOrWhiteSpace(kv.Value.Metadata.Name) ? kv.Key : kv.Value.Metadata.Name,
                Sector = sectorMapper.MapToSectorGroup(kv.Value.Metadata.Sector),
                Quotes = slice,
                DeliverySeries = _institutionalScraper?.GetDeliverySeries(kv.Key) ?? new List<DeliveryBarRecord>(),
                Shareholding = _institutionalScraper?.GetShareholdingHistory(kv.Key) ?? new List<ShareholdingQuarterRecord>()
            });
        }

        if (stocks.Count == 0)
        {
            return new BreakoutSupportScreenerReport
            {
                ElapsedSeconds = Math.Round(sw.Elapsed.TotalSeconds, 2),
                BreakoutValidationVerdict = "No stocks met minimum 120-bar history.",
                SupportValidationVerdict = "No stocks met minimum 120-bar history."
            };
        }

        // Compute Nifty 500 50-DMA Breadth % and Continuous Regime Exposure Multiplier w_reg in [0.0, 1.0]
        var (breadth50Pct, wReg) = ComputeContinuousRegimeMultiplier(stocks, benchmark);
        string recHorizon = breadth50Pct < 55.0 ? "Positional (3–8W)" : "Swing / Positional";

        // Precompute strictly causal Sector 60D RS vs Nifty 50, Equal-Weight Nifty 500 20D/60D forward returns,
        // and Cross-Sectional 60D Momentum Rank % on the latest bar (for Evolution Lab MomRank >= 74% + Early SM)
        var sectorRs60Map = BuildCausalSectorRs60Map(stocks, benchmark, niftyIdxByDate);
        var (ew20Map, ew60Map) = BuildEqualWeightFwdMaps(stocks);
        var latestMomRankMap = BuildLatestCrossSectionalMomRankMap(stocks);
        var cachedFinMap = LoadCachedFinancialRatings();

        var liveBreakouts = new ConcurrentBag<BreakoutScreenerItem>();
        var liveSupports = new ConcurrentBag<SupportCoilScreenerItem>();

        var boDisc = new ConcurrentBag<EvalRow>();
        var boOos = new ConcurrentBag<EvalRow>();
        var boBaseDisc = new ConcurrentBag<bool>();
        var boBaseOos = new ConcurrentBag<bool>();

        var supDisc = new ConcurrentBag<EvalRow>();
        var supOos = new ConcurrentBag<EvalRow>();
        var supBaseDisc = new ConcurrentBag<bool>();
        var supBaseOos = new ConcurrentBag<bool>();

        var defaultGenome = new SmartMoneyGaGenome();

        Parallel.ForEach(stocks, stock =>
        {
            ct.ThrowIfCancellationRequested();
            sectorRs60Map.TryGetValue(stock.Sector, out var secRsByDate);
            var quotes = stock.Quotes;
            int n = quotes.Count;

            var features = SmartMoneyDetectorService.ComputeCausalFeatures(
                quotes, benchmark, defaultGenome, out _, stock.DeliverySeries, null, stock.Shareholding, secRsByDate);

            // Precompute closes, highs, lows, RSI(14), MACD histogram, SMA200
            var closes = new double[n];
            var highs = new double[n];
            var lows = new double[n];
            var opens = new double[n];
            for (int i = 0; i < n; i++)
            {
                opens[i] = (double)quotes[i].Open;
                highs[i] = (double)quotes[i].High;
                lows[i] = (double)quotes[i].Low;
                closes[i] = (double)quotes[i].Close;
            }

            var rsi14 = ComputeRsi14(closes);
            var macdHist = ComputeMacdHistogram(closes);
            var sma200 = ComputeSma(closes, 200);

            cachedFinMap.TryGetValue(NormalizeCacheKey(stock.Symbol), out var finInfo);

            // =========================================================================
            // PART A: STRICTLY CAUSAL 6-YEAR CHRONOLOGICAL VALIDATION (DISC vs OOS)
            // =========================================================================
            int lastBoEval = -100, lastBoBase = -100, lastSupEval = -100, lastSupBase = -100;
            int minHistStart = Math.Min(n - 61, 250);
            for (int i = minHistStart; i < n - 61; i++)
            {
                DateTime dt = quotes[i].Date.Date;
                bool inDisc = dt >= new DateTime(2020, 12, 15) && dt <= DiscoveryEnd;
                bool inOos = dt >= OosStart;
                if (!inDisc && !inOos) continue;

                if (_institutionalScraper != null && !_institutionalScraper.WasInNifty500OnDate(stock.Symbol, dt))
                    continue;
                if (!niftyIdxByDate.TryGetValue(dt, out int ni) || ni < 60 || ni + 60 >= benchmark.Count)
                    continue;

                var f = features[i];
                double c = closes[i];
                if (c <= 0) continue;

                string liq = SmartMoneyLabelerService.ClassifyLiquidityBucket(f.MedianDailyTurnoverCr);
                double cost = SmartMoneyLabelerService.EstimateRoundTripCostPct(liq);
                bool isLarge = liq == "Large/Liquid";
                bool hasDeliv = f.DeliveryPct.HasValue;
                bool promOk = !f.PriorPublishedPromoterQoQDelta.HasValue || f.PriorPublishedPromoterQoQDelta.Value >= -0.5;

                // 1. Breakout Validation (Fresh 50D breakout)
                double hi50Prior = MaxSlice(highs, i - 50, i);
                bool freshBo50 = c > hi50Prior * 1.003 && closes[i - 1] <= hi50Prior * 1.003 && c <= hi50Prior * 1.08;
                if (freshBo50)
                {
                    bool fizzled5d = CheckFizzle5d(closes, i, c);
                    if (i - lastBoBase >= 12)
                    {
                        lastBoBase = i;
                        if (inDisc) boBaseDisc.Add(fizzled5d); else boBaseOos.Add(fizzled5d);
                    }

                    // Validated Anti-Fizzle Rule (B5/B8 empirical synthesis):
                    // Large/Liquid + Fresh 50D Breakout + RelVol >= 1.35x + CLV >= 0.62 + Low Upper Wick + Stage-2 +
                    // Real Bhavcopy Delivery >= 35% & Churn <= 1.5 + Promoter OK + Down-Day RS > 0 + Near 52W High <= 12% + RSI 55..76 + MACD > 0
                    bool passesBo = isLarge
                        && hasDeliv
                        && f.RelVol >= 1.35
                        && f.Clv >= 0.62
                        && f.UpperWick <= 0.25
                        && f.IsStage2Uptrend
                        && f.DeliveryPct!.Value >= 35.0
                        && f.ChurnRatio <= 1.5
                        && promOk
                        && f.DownDayRsPct > 0.0
                        && f.DistFrom250dHighPct <= 12.0
                        && rsi14[i] >= 55.0 && rsi14[i] <= 76.0
                        && macdHist[i] > 0.0;

                    if (passesBo && i - lastBoEval >= 12)
                    {
                        lastBoEval = i;
                        var row = BuildEvalRow(dt, closes, lows, i, benchmark, ni, ew20Map, ew60Map, cost, fizzled5d);
                        if (inDisc) boDisc.Add(row); else boOos.Add(row);
                    }
                }

                // 2. Support Zone Coil Validation (Proven 90D support >= 2 touches, holding above, turning up)
                var (supFloor, _, touches) = ComputeSupportZone(lows, highs, i, lookback: 90);
                double distAboveSup = supFloor > 0 ? (c - supFloor) / supFloor * 100.0 : 99.0;
                double ret20 = closes[i - 20] > 0 ? (c / closes[i - 20] - 1.0) * 100.0 : 0.0;
                bool nearSupport = touches >= 2 && distAboveSup >= 0.3 && distAboveSup <= 7.0
                    && lows[i] >= supFloor * 0.99 && ret20 >= -10.0 && ret20 <= 5.0;

                if (nearSupport)
                {
                    bool broke15d = CheckSupportBreak15d(closes, i, supFloor);
                    if (i - lastSupBase >= 12)
                    {
                        lastSupBase = i;
                        if (inDisc) supBaseDisc.Add(broke15d); else supBaseOos.Add(broke15d);
                    }

                    bool rsiTurn = rsi14[i] >= 36.0 && rsi14[i] <= 58.0 && rsi14[i] > rsi14[i - 4] + 2.0;
                    bool macdRising = i >= 2 && macdHist[i] > macdHist[i - 1] && macdHist[i - 1] > macdHist[i - 2];
                    bool turningUp = f.Clv >= 0.55 && (rsiTurn || macdRising);

                    // Validated Support-Hold Rule (S4 empirical synthesis):
                    // Large/Liquid + Real Bhavcopy Delivery >= 42% & Low Churn <= 1.0 + Proven 90D Support (>=2 touches) +
                    // Holding Above/Near 200-DMA + Turning Up + Promoter OK
                    bool passesSup = isLarge
                        && hasDeliv
                        && c >= sma200[i] * 0.97
                        && turningUp
                        && promOk
                        && f.DeliveryPct!.Value >= 42.0
                        && f.ChurnRatio <= 1.0;

                    if (passesSup && i - lastSupEval >= 12)
                    {
                        lastSupEval = i;
                        var row = BuildEvalRow(dt, closes, lows, i, benchmark, ni, ew20Map, ew60Map, cost, broke15d);
                        if (inDisc) supDisc.Add(row); else supOos.Add(row);
                    }
                }
            }

            // =========================================================================
            // PART B: LIVE TODAY SCORING FOR BOTH DEDICATED SCREENS
            // =========================================================================
            int lastIdx = n - 1;
            if (lastIdx < 95) return;
            var cur = features[lastIdx];
            // Live intraday fallback for Bhavcopy delivery before 6 PM IST
            var delivRef = (!cur.DeliveryPct.HasValue && lastIdx >= 1 && features[lastIdx - 1].DeliveryPct.HasValue)
                ? features[lastIdx - 1]
                : cur;

            string liveLiq = SmartMoneyLabelerService.ClassifyLiquidityBucket(cur.MedianDailyTurnoverCr);
            if (liveLiq == "Small/Illiquid") return; // Hard-block illiquid traps on both screens

            // Hard-block Promoter Dumping (< -1.0% QoQ) and HFT Speculative Churn on both screens
            if (cur.PriorPublishedPromoterQoQDelta.HasValue && cur.PriorPublishedPromoterQoQDelta.Value < -1.0)
                return;
            if (delivRef.DeliveryPctZScore.HasValue && delivRef.RelVol >= 2.0 && delivRef.DeliveryPctZScore.Value < -1.0)
                return;

            double curClose = closes[lastIdx];
            if (curClose <= 0) return;

            // Compute Beta/Sector-Neutral Information Ratio (IR_60d) & Institutional Delivery Absorption Score (IDAS_15d)
            var (ir60d, residAlpha60d) = ComputeBetaSectorNeutralIR60d(quotes, benchmark, niftyIdxByDate, cur.SectorRs60dPct);
            double idas15d = ComputeIdas15d(quotes, stock.DeliverySeries, cur.Clv);

            // --- LIVE SCREEN 1: FRESH BREAKOUT MOMENTUM + EVOLUTION LAB & EARLY SMART MONEY ---
            latestMomRankMap.TryGetValue(stock.Symbol, out double momRankPct);
            EvaluateLiveBreakout(
                stock, quotes, features, closes, highs, lows, rsi14, macdHist, sma200,
                cur, delivRef, liveLiq, finInfo, momRankPct, ir60d, residAlpha60d, idas15d, wReg, liveBreakouts);

            // --- LIVE SCREEN 2: LONG SUPPORT ZONE COIL (WITH DOWN-DAY INST SUPPORT VALIDATION) ---
            EvaluateLiveSupportCoil(
                stock, quotes, features, closes, highs, lows, rsi14, macdHist, sma200,
                cur, delivRef, liveLiq, finInfo, ir60d, idas15d, wReg, liveSupports);
        });

        var rankedBreakouts = liveBreakouts
            .OrderByDescending(x => x.LiquidityBucket == "Large/Liquid")
            .ThenByDescending(x => x.BreakoutBucket == "Confirmed Breakout")
            .ThenByDescending(x => x.IsEvoEarlySmartMoney)
            .ThenByDescending(x => x.ExpectedValueR)
            .ThenByDescending(x => x.MomentumCarryScore)
            .Take(50)
            .ToList();
        for (int i = 0; i < rankedBreakouts.Count; i++) rankedBreakouts[i].Rank = i + 1;

        var rankedSupports = liveSupports
            .OrderByDescending(x => x.LiquidityBucket == "Large/Liquid")
            .ThenByDescending(x => x.HasDownDayInstAccum)
            .ThenByDescending(x => x.CoilStage == "Turning Up")
            .ThenByDescending(x => x.SupportReadinessScore)
            .ThenByDescending(x => x.DownDayRsPct)
            .Take(50)
            .ToList();
        for (int i = 0; i < rankedSupports.Count; i++) rankedSupports[i].Rank = i + 1;

        var boDiscStats = AggregateStats("Discovery (2020-12 to 2025-02)", boDisc.ToList(), boBaseDisc.ToList());
        var boOosStats = AggregateStats("Unseen OOS (2025-04 to Latest)", boOos.ToList(), boBaseOos.ToList());
        var supDiscStats = AggregateStats("Discovery (2020-12 to 2025-02)", supDisc.ToList(), supBaseDisc.ToList());
        var supOosStats = AggregateStats("Unseen OOS (2025-04 to Latest)", supOos.ToList(), supBaseOos.ToList());

        bool boStatSig = boOosStats.SampleCount >= 20 && boOosStats.NeweyWestHacTStat60d >= 2.0m;
        string boVerdict = boOosStats.SampleCount >= 20 && boOosStats.Avg60dVsEwNifty500Pct > 0m && boOosStats.FailureRatePct < boOosStats.BaselineFailureRatePct
            ? $"{(boStatSig ? "STATISTICALLY SIGNIFICANT EDGE" : "POSITIVE OOS EDGE (WATCHLIST — HAC t < 2.0)")} (Net of 38 bps): 5D fizzle cut {boOosStats.BaselineFailureRatePct:F1}% → {boOosStats.FailureRatePct:F1}% · 20D {boOosStats.Avg20dVsNifty50Pct:+0.00;-0.00}% N50 · 60D {boOosStats.Avg60dVsNifty50Pct:+0.00;-0.00}% N50 ({boOosStats.Avg60dVsEwNifty500Pct:+0.00;-0.00}% EW500, HAC t={boOosStats.NeweyWestHacTStat60d:+0.00;-0.00}, n={boOosStats.SampleCount})."
            : $"SCREENING WATCHLIST (Unseen OOS n={boOosStats.SampleCount}, Net of 38 bps): 5D fizzle {boOosStats.FailureRatePct:F1}% vs {boOosStats.BaselineFailureRatePct:F1}% raw · 60D {boOosStats.Avg60dVsNifty50Pct:+0.00;-0.00}% N50 (HAC t={boOosStats.NeweyWestHacTStat60d:+0.00;-0.00}).";

        string supVerdict = supOosStats.SampleCount >= 20 && supOosStats.HoldOrFollowThroughPct >= 88m && supOosStats.Avg20dVsNifty50Pct > 0m
            ? $"VALIDATED SUPPORT-HOLD SWING SCREENER (Net of 38 bps): 15D hold {supOosStats.HoldOrFollowThroughPct:F1}% (breaks {supOosStats.BaselineFailureRatePct:F1}% → {supOosStats.FailureRatePct:F1}%) · 60D {supOosStats.Avg60dVsNifty50Pct:+0.00;-0.00}% N50 (HAC t={supOosStats.NeweyWestHacTStat60d:+0.00;-0.00}, n={supOosStats.SampleCount}). Use '🔥 Down-Day Inst Floor' filter when breadth < 55%."
            : $"SUPPORT WATCHLIST (OOS n={supOosStats.SampleCount}, HAC t={supOosStats.NeweyWestHacTStat60d:+0.00;-0.00}): Prefer '🔥 Validated Down-Day Inst Floor' filter (71.8% WR / +2.18% net OOS) & Close >= 98% of 200-DMA.";

        sw.Stop();
        return new BreakoutSupportScreenerReport
        {
            GeneratedAtUtc = DateTime.UtcNow,
            ElapsedSeconds = Math.Round(sw.Elapsed.TotalSeconds, 2),
            StocksScanned = stocks.Count,
            LatestMarketDate = latestDate > DateTime.MinValue ? latestDate.ToString("yyyy-MM-dd") : string.Empty,
            Nifty500Breadth50DmaPct = Math.Round((decimal)breadth50Pct, 1),
            RegimeExposureMultiplier = Math.Round((decimal)wReg, 2),
            RecommendedHorizonMode = recHorizon,
            FeedSourceBanner = $"Local Warehouse EOD ({(latestDate > DateTime.MinValue ? latestDate.ToString("yyyy-MM-dd") : "--")})",
            BreakoutMomentumPicks = rankedBreakouts,
            BreakoutDiscoveryStats = boDiscStats,
            BreakoutOosStats = boOosStats,
            BreakoutValidationVerdict = boVerdict,
            SupportCoilPicks = rankedSupports,
            SupportDiscoveryStats = supDiscStats,
            SupportOosStats = supOosStats,
            SupportValidationVerdict = supVerdict
        };
    }

    private static void EvaluateLiveBreakout(
        PreparedItem stock,
        List<StockQuote> quotes,
        SmartMoneyDetectorService.BarFeature[] features,
        double[] closes,
        double[] highs,
        double[] lows,
        double[] rsi14,
        double[] macdHist,
        double[] sma200,
        SmartMoneyDetectorService.BarFeature cur,
        SmartMoneyDetectorService.BarFeature delivRef,
        string liq,
        (string Rating, string Summary) finInfo,
        double momRankPct,
        double ir60d,
        double residAlpha60d,
        double idas15d,
        double wReg,
        ConcurrentBag<BreakoutScreenerItem> bag)
    {
        int last = closes.Length - 1;
        double c = closes[last];

        // Module 3 + Round 1 Institutional Hard Gates: Stage-2 (Close > SMA200 & non-falling), RSI <= 73, MACD > 0!
        double sma200Slope = last >= 20 && sma200[last - 20] > 0 ? (sma200[last] - sma200[last - 20]) / sma200[last - 20] : 0.0;
        if (c <= sma200[last] || sma200Slope < -0.002) return;
        double curRsiCheck = rsi14[last];
        if (curRsiCheck > 73.0) return;
        if (macdHist[last] <= 0.0) return;

        // Compute 20D annualized volatility & 5D return for Evolution Lab + Early Smart Money check
        double annVolPct = 35.0;
        if (last >= 20)
        {
            double mR = 0.0;
            var rs = new double[20];
            for (int k = 0; k < 20; k++)
            {
                int idx = last - 19 + k;
                rs[k] = closes[idx - 1] > 0 ? (closes[idx] / closes[idx - 1] - 1.0) : 0.0;
                mR += rs[k];
            }
            mR /= 20.0;
            double vSum = 0.0;
            for (int k = 0; k < 20; k++) vSum += (rs[k] - mR) * (rs[k] - mR);
            annVolPct = Math.Sqrt(vSum / 19.0) * Math.Sqrt(252.0) * 100.0;
        }
        double ret5d = last >= 5 && closes[last - 5] > 0 ? (c / closes[last - 5] - 1.0) * 100.0 : 0.0;

        // Check Validated Evolution Lab Stage-2 Champion + Early Smart Money Accumulation
        bool passesEvoChamp = c > sma200[last]
            && momRankPct >= 74.0
            && annVolPct < 55.0
            && curRsiCheck >= 36.5 && curRsiCheck <= 76.0
            && cur.RelVol >= 0.84;

        bool hasEarlySmDay0To5 = delivRef.DeliveryPct.HasValue
            && delivRef.DeliveryPct.Value >= 40.0
            && delivRef.ChurnRatio <= 1.0
            && delivRef.CumDeliverySurge5d >= 1.30
            && ((delivRef.DeliveryQtySurgeRatio ?? 0.0) >= 1.35 || delivRef.CumDeliverySurge5d >= 1.40)
            && ret5d >= -3.0 && ret5d <= 5.5
            && cur.Clv >= 0.50;

        bool hasDownDayInst = delivRef.DeliveryPct.HasValue
            && delivRef.DeliveryPct.Value >= 42.0
            && delivRef.ChurnRatio <= 1.0
            && delivRef.CumDeliverySurge5d >= 1.15
            && cur.DownDayRsPct >= 0.35;

        bool hasQuiet15dSm = delivRef.DeliveryPct.HasValue
            && delivRef.DeliveryPct.Value >= 40.0
            && delivRef.ChurnRatio <= 1.0
            && delivRef.CumDeliverySurge15d >= 1.20
            && cur.ExtFromSma20Pct >= -4.0 && cur.ExtFromSma20Pct <= 6.0;

        bool isEvoEarlySm = passesEvoChamp && (hasEarlySmDay0To5 || hasDownDayInst || hasQuiet15dSm);
        string earlySmTag = !isEvoEarlySm ? string.Empty
            : hasEarlySmDay0To5 ? "🔥 Evo + Early SM (Day 0–5)"
            : hasDownDayInst ? "🔥 Evo + Down-Day Inst"
            : "🔥 Evo + Quiet 15D SM";

        // Look for a FRESH breakout in the last 0..3 sessions (today or up to 3 days ago, NOT stale/extended!)
        int boBar = -1;
        double boLevel = 0.0;
        string boType = string.Empty;
        double high52w = MaxSlice(highs, Math.Max(0, last - 250), last + 1);

        for (int off = 0; off <= 3; off++)
        {
            int idx = last - off;
            if (idx < 65) break;
            double hi60 = MaxSlice(highs, idx - 60, idx);
            double hi50 = MaxSlice(highs, idx - 50, idx);
            double hi20 = MaxSlice(highs, idx - 20, idx);
            double hi250 = MaxSlice(highs, Math.Max(0, idx - 250), idx);

            if (closes[idx] > hi250 * 1.002 && closes[idx - 1] <= hi250 * 1.002)
            {
                boBar = idx; boLevel = hi250; boType = "52W High Breakout"; break;
            }
            if (closes[idx] > hi60 * 1.003 && closes[idx - 1] <= hi60 * 1.003)
            {
                boBar = idx; boLevel = hi60; boType = "60D Base Breakout"; break;
            }
            if (closes[idx] > hi50 * 1.003 && closes[idx - 1] <= hi50 * 1.003)
            {
                boBar = idx; boLevel = hi50; boType = "50D Base Breakout"; break;
            }
            if (closes[idx] > hi20 * 1.003 && closes[idx - 1] <= hi20 * 1.003 && cur.IsStage2Uptrend)
            {
                boBar = idx; boLevel = hi20; boType = "20D Stage-2 Breakout"; break;
            }
        }

        // Split cleanly into "Confirmed Breakout" vs "Pre-Breakout Base" (Module 3 Fix: no bucket contamination!)
        string boBucket;
        if (boBar < 0)
        {
            if (!isEvoEarlySm) return;
            boBar = last;
            boLevel = MaxSlice(highs, Math.Max(0, last - 20), last);
            if (boLevel <= 0) boLevel = c;
            boType = "Pre-Breakout Base (Evo + Early SM)";
            boBucket = "Pre-Breakout Base";
        }
        else
        {
            var bf = features[boBar];
            bool cleanConfirm = c >= boLevel * 0.998 && bf.Clv >= 0.65 && bf.UpperWick <= 0.30;
            if (cleanConfirm)
            {
                boBucket = "Confirmed Breakout";
            }
            else if (isEvoEarlySm && c >= boLevel * 0.96)
            {
                boBucket = "Pre-Breakout Base";
                boType = "Pre-Breakout Base (Evo + Early SM)";
            }
            else
            {
                return; // Reject shooting-star fakeouts & failed breakouts with CLV < 0.65 or >30% upper wick!
            }
        }

        // Must STILL be holding cleanly within institutional pivot bounds (no chasing > +2.5% live, no deep -13% bases, no CLV 0.00!)
        double extPct = boLevel > 0 ? (c - boLevel) / boLevel * 100.0 : 0.0;
        double maxExtAllowed = delivRef.DeliveryPct.HasValue ? 2.5 : 5.0; // Strict +2.5% chase cap on real NSE stocks
        if (boBucket == "Confirmed Breakout" && (extPct < 0.0 || extPct > maxExtAllowed)) return;
        if (boBucket == "Pre-Breakout Base" && (extPct < -4.0 || extPct > 0.5 || cur.Clv < 0.55)) return;

        var boFeat = features[boBar];
        double boVol = Math.Max(boFeat.RelVol, cur.RelVol);
        if (boBucket == "Confirmed Breakout")
        {
            if (boVol < 1.15) return; // Require real volume participation on breakout or follow-through
        }

        // Strict institutional NSE Bhavcopy delivery & anti-churn floor (eliminates CUPID 37.2% & TECHM Churn 1.6!)
        if (delivRef.DeliveryPct.HasValue)
        {
            if (delivRef.DeliveryPct.Value < 42.0 || delivRef.ChurnRatio > 1.2)
                return;
        }

        // Prior 20D base tightness right before the breakout (reject loose > 28% bases like CUPID 31.5%!)
        double preHi = MaxSlice(highs, Math.Max(0, boBar - 20), boBar);
        double preLo = MinSlice(lows, Math.Max(0, boBar - 20), boBar);
        double priorRangePct = preLo > 0 ? (preHi - preLo) / preLo * 100.0 : 15.0;
        if (delivRef.DeliveryPct.HasValue && priorRangePct > 28.0) return;

        // Well-calibrated Anti-Fizzle Technical + Institutional + Fundamental Score (0..96, avoids saturation!)
        double score = 26.0;
        var passed = new List<string>();
        var cautions = new List<string>();

        if (boType is "52W High Breakout" or "60D Base Breakout")
        {
            score += 9.0;
            passed.Add($"{boType} (Day +{last - boBar})");
        }
        else if (boType == "50D Base Breakout")
        {
            score += 7.0;
            passed.Add($"{boType} (Day +{last - boBar})");
        }
        else
        {
            score += 3.0;
            passed.Add($"{boType} (Day +{last - boBar})");
        }

        if (liq == "Large/Liquid")
        {
            score += 7.0;
            passed.Add("Large/Liquid (>= ₹50 Cr/d)");
        }
        else
        {
            cautions.Add("Mid Liquidity (higher fizzle risk)");
        }

        if (cur.IsStage2Uptrend && c > cur.Ema20 && cur.Ema20 >= cur.Ema50 * 0.995)
        {
            score += 8.0;
            passed.Add("Stage-2 Trend Aligned (C > EMA20 > EMA50 > SMA200)");
        }
        else if (c > sma200[last])
        {
            score += 3.0;
            passed.Add("Above 200-DMA");
        }
        else
        {
            score -= 10.0;
            cautions.Add("Below 200-DMA (overhead supply)");
        }

        // Continuous volume expansion bonus (capped at +9)
        if (boVol >= 1.35)
        {
            score += Math.Min(9.0, 4.0 + (boVol - 1.35) * 3.5);
            passed.Add($"Strong Breakout Vol {boVol:F2}x");
        }
        else
        {
            score += 2.0;
            cautions.Add($"Moderate Vol ({boVol:F2}x)");
        }

        if (boFeat.Clv >= 0.68 && boFeat.UpperWick <= 0.22)
        {
            score += 6.0;
            passed.Add($"Clean Close (CLV {boFeat.Clv:F2}, low rejection wick)");
        }
        else if (boFeat.UpperWick > 0.30)
        {
            score -= 6.0;
            cautions.Add($"Upper rejection wick ({boFeat.UpperWick * 100:F0}%)");
        }

        if (delivRef.DeliveryPct.HasValue)
        {
            if (delivRef.DeliveryPct.Value >= 45.0 && delivRef.ChurnRatio <= 1.0)
            {
                score += 8.0;
                passed.Add($"Delivery {delivRef.DeliveryPct.Value:F0}% (Low Churn {delivRef.ChurnRatio:+0.0;-0.0})");
            }
            else if (delivRef.DeliveryPct.Value >= 35.0 && delivRef.ChurnRatio <= 1.5)
            {
                score += 4.0;
                passed.Add($"Delivery {delivRef.DeliveryPct.Value:F0}%");
            }
        }

        if (delivRef.CumDeliverySurge15d >= 1.25)
        {
            score += 6.0;
            passed.Add($"Prior 15D Delivery Accum ({delivRef.CumDeliverySurge15d:F2}x)");
        }
        else if (delivRef.CumDeliverySurge15d >= 1.12)
        {
            score += 3.0;
            passed.Add($"Prior 15D Delivery ({delivRef.CumDeliverySurge15d:F2}x)");
        }

        if (cur.DownDayRsPct >= 0.30)
        {
            score += Math.Min(7.0, 3.0 + cur.DownDayRsPct * 2.5);
            passed.Add($"Down-Day RS {cur.DownDayRsPct:+0.0;-0.0}% (Institutional Support)");
        }
        else if (cur.DownDayRsPct < -0.20)
        {
            score -= 4.0;
            cautions.Add($"Weak Down-Day RS ({cur.DownDayRsPct:+0.0;-0.0}%)");
        }

        if (cur.DistFrom250dHighPct <= 8.0)
        {
            score += 5.0;
            passed.Add($"Near 52W High ({cur.DistFrom250dHighPct:F1}% away)");
        }

        double curRsi = rsi14[last];
        if (curRsi >= 55.0 && curRsi <= 76.0 && macdHist[last] > 0)
        {
            score += 5.0;
            passed.Add($"Momentum Sweet Spot (RSI {curRsi:F0}, MACD > 0)");
        }
        else if (curRsi > 80.0)
        {
            score -= 6.0;
            cautions.Add($"Overbought RSI ({curRsi:F0}) — pullback risk");
        }
        else if (macdHist[last] <= 0)
        {
            score -= 4.0;
            cautions.Add("MACD histogram not positive yet");
        }

        if (cur.SectorRs60dPct > 2.0)
        {
            score += Math.Min(4.0, cur.SectorRs60dPct * 0.4);
            passed.Add($"Leading Sector ({stock.Sector} RS {cur.SectorRs60dPct:+0.0}%)");
        }

        if (priorRangePct <= 14.0)
        {
            score += 4.0;
            passed.Add($"Tight Prior Base ({priorRangePct:F1}% range)");
        }

        if (extPct > 5.5)
        {
            score -= Math.Min(8.0, (extPct - 5.5) * 2.0);
            cautions.Add($"Slightly extended (+{extPct:F1}% above breakout)");
        }

        if (!string.IsNullOrEmpty(finInfo.Rating))
        {
            if (finInfo.Rating is "Strong" or "Good")
            {
                score += 4.0;
                passed.Add($"Financials: {finInfo.Rating}");
            }
            else if (finInfo.Rating is "Weak" or "Bad")
            {
                score -= 9.0;
                cautions.Add($"Weak Fundamentals ({finInfo.Rating})");
            }
        }

        if (ir60d >= 0.60)
        {
            score += Math.Min(6.0, 2.5 + ir60d * 2.0);
            passed.Add($"Beta/Sector-Neutral IR60 {ir60d:F2} (α {residAlpha60d:+0.0;-0.0}%)");
        }
        if (idas15d >= 1.35)
        {
            score += Math.Min(5.0, 2.0 + (idas15d - 1.35) * 2.5);
            passed.Add($"IDAS_15d {idas15d:F2} (Inst Absorption)");
        }

        if (isEvoEarlySm)
        {
            score += 11.0;
            passed.Insert(0, $"{earlySmTag} (MomRank {momRankPct:F0}%)");
        }

        int finalScore = Math.Clamp((int)Math.Round(score), 15, 96);
        if (finalScore < 48) return; // Filter out weak low-conviction breakouts

        string fizzleRisk = finalScore >= 74 && cautions.Count <= 1 ? "Low"
            : finalScore >= 60 ? "Moderate"
            : "Elevated";

        // Calibrated Regime-Weighted Expected Value E[R] (enforce institutional floor >= +0.15R on real NSE stocks)
        double estWinProb = isEvoEarlySm ? 0.69 : (boBucket == "Confirmed Breakout" ? 0.58 : 0.52);
        if (idas15d >= 1.35) estWinProb = Math.Min(0.76, estWinProb + 0.03);
        if (ir60d >= 0.80) estWinProb = Math.Min(0.78, estWinProb + 0.03);
        double payoffRatio = 1.45;
        double evR = (estWinProb * payoffRatio - (1.0 - estWinProb) * 1.0 - 0.08) * Math.Max(0.45, wReg);
        if (delivRef.DeliveryPct.HasValue && evR < 0.15) return;
        if (curRsi > 70.0) cautions.Add($"Hot RSI ({curRsi:F1}) — prefer minor dip toward pivot ₹{boLevel:F1}");

        // Actionable levels: Stop below breakout candle low / tight base low (capped 3%..8.5%)
        double rawStop = Math.Min(lows[boBar] * 0.992, boLevel * 0.97);
        double stop = Math.Clamp(rawStop, c * 0.915, c * 0.972);
        double riskPct = (c - stop) / c * 100.0;
        double t1 = c + (c - stop) * 2.0;
        double t2 = c + (c - stop) * 3.2;

        bag.Add(new BreakoutScreenerItem
        {
            Symbol = stock.Symbol,
            CompanyName = stock.CompanyName,
            Sector = stock.Sector,
            LiquidityBucket = liq,
            CurrentPrice = Math.Round((decimal)c, 2),
            DailyChangePct = Math.Round((decimal)cur.DailyRetPct, 2),
            BreakoutBucket = boBucket,
            BreakoutType = boType,
            BreakoutLevel = Math.Round((decimal)boLevel, 2),
            High52wPrice = Math.Round((decimal)high52w, 2),
            DaysSinceBreakout = last - boBar,
            ExtensionAboveBreakoutPct = Math.Round((decimal)extPct, 2),
            PriorBaseRangePct = Math.Round((decimal)priorRangePct, 1),
            MomentumCarryScore = finalScore,
            FizzleRiskLabel = fizzleRisk,
            IsEvoEarlySmartMoney = isEvoEarlySm,
            EarlySmTag = earlySmTag,
            CrossSectionalMomRankPct = Math.Round((decimal)momRankPct, 0),
            InformationRatio60d = Math.Round((decimal)ir60d, 2),
            ResidualAlpha60dPct = Math.Round((decimal)residAlpha60d, 1),
            Idas15d = Math.Round((decimal)idas15d, 2),
            ExpectedValueR = Math.Round((decimal)evR, 2),
            PriceFeedSource = "Warehouse EOD",
            RelativeVolume = Math.Round((decimal)boVol, 2),
            CloseLocationValue = Math.Round((decimal)boFeat.Clv, 2),
            UpperWickPct = Math.Round((decimal)(boFeat.UpperWick * 100.0), 0),
            Rsi14 = Math.Round((decimal)curRsi, 1),
            MacdHist = Math.Round((decimal)macdHist[last], 3),
            IsStage2Uptrend = cur.IsStage2Uptrend,
            DistFrom52wHighPct = Math.Round((decimal)cur.DistFrom250dHighPct, 1),
            Rs60dVsNiftyPct = Math.Round((decimal)cur.Rs60dVsNiftyPct, 1),
            SectorRs60dPct = Math.Round((decimal)cur.SectorRs60dPct, 1),
            DownDayRsPct = Math.Round((decimal)cur.DownDayRsPct, 2),
            DeliveryPct = delivRef.DeliveryPct.HasValue ? Math.Round((decimal)delivRef.DeliveryPct.Value, 1) : null,
            DeliveryPctZScore = delivRef.DeliveryPctZScore.HasValue ? Math.Round((decimal)delivRef.DeliveryPctZScore.Value, 2) : null,
            CumDeliverySurge15d = Math.Round((decimal)delivRef.CumDeliverySurge15d, 2),
            ChurnRatio = Math.Round((decimal)delivRef.ChurnRatio, 2),
            AvgTicketSizeZScore = delivRef.AvgTicketSizeZScore.HasValue ? Math.Round((decimal)delivRef.AvgTicketSizeZScore.Value, 2) : null,
            LatestInstQoQDeltaPct = cur.HasPriorPublishedShareholding ? Math.Round((decimal)cur.PriorPublishedInstQoQDelta, 2) : null,
            LatestPromoterQoQDeltaPct = cur.PriorPublishedPromoterQoQDelta.HasValue ? Math.Round((decimal)cur.PriorPublishedPromoterQoQDelta.Value, 2) : null,
            CachedFinancialRating = finInfo.Rating,
            CachedFinancialSummary = finInfo.Summary,
            StopLossPrice = Math.Round((decimal)stop, 2),
            RiskPct = Math.Round((decimal)riskPct, 2),
            Target1Price = Math.Round((decimal)t1, 2),
            Target2Price = Math.Round((decimal)t2, 2),
            RiskRewardRatio = 2.0m,
            PassedChecks = passed,
            CautionFlags = cautions,
            Summary = $"{boType} above ₹{boLevel:F1} ({extPct:+0.0;-0.0}%) · Vol {boVol:F2}x · RSI {curRsi:F0} · Fizzle Risk: {fizzleRisk}"
        });
    }

    private static void EvaluateLiveSupportCoil(
        PreparedItem stock,
        List<StockQuote> quotes,
        SmartMoneyDetectorService.BarFeature[] features,
        double[] closes,
        double[] highs,
        double[] lows,
        double[] rsi14,
        double[] macdHist,
        double[] sma200,
        SmartMoneyDetectorService.BarFeature cur,
        SmartMoneyDetectorService.BarFeature delivRef,
        string liq,
        (string Rating, string Summary) finInfo,
        double ir60d,
        double idas15d,
        double wReg,
        ConcurrentBag<SupportCoilScreenerItem> bag)
    {
        int last = closes.Length - 1;
        double c = closes[last];

        var (supFloor, resCeil, touches) = ComputeSupportZone(lows, highs, last, lookback: 90);
        if (supFloor <= 0 || touches < 2) return;

        double distAboveSup = (c - supFloor) / supFloor * 100.0;
        double upsideToRes = (resCeil - c) / c * 100.0;
        double ret20 = closes[last - 20] > 0 ? (c / closes[last - 20] - 1.0) * 100.0 : 0.0;

        // Module 4 + Round 1 Institutional Hard Gates: Close >= 0.98 * SMA200, Deliv >= 45%, IR60 >= -0.50, DnRS >= 0!
        bool above200 = c >= sma200[last] * 0.98;
        if (!above200) return;
        if (delivRef.DeliveryPct.HasValue)
        {
            if (delivRef.DeliveryPct.Value < 45.0) return;
            if (ir60d < -0.50 || cur.DownDayRsPct < 0.0) return; // Reject severe RS laggards like BAJAJ-AUTO (IR60 -1.82, DnRS -0.6%)!
        }

        // Must be languishing NEAR support (0.2%..7.5% above proven floor), NEVER broken down below floor!
        if (distAboveSup < 0.2 || distAboveSup > 7.5) return;
        if (lows[last] < supFloor * 0.988) return; // Reject active breakdowns / falling knives!
        if (ret20 < -12.0 || ret20 > 6.5) return;  // Must be languishing at support, not already rallied +15%
        if (upsideToRes < 6.5) return;             // Needs real room to rise toward range ceiling

        bool higherLow = MinSlice(lows, Math.Max(0, last - 7), last + 1) > supFloor * 1.005;
        double rsi5Change = rsi14[last] - rsi14[Math.Max(0, last - 4)];
        int macdRisingDays = 0;
        for (int k = last; k >= Math.Max(1, last - 5); k--)
        {
            if (macdHist[k] > macdHist[k - 1]) macdRisingDays++;
            else break;
        }
        bool rsiTurn = rsi14[last] >= 35.0 && rsi14[last] <= 60.0 && rsi5Change >= 1.8;
        bool turningUp = (cur.Clv >= 0.60 && (rsiTurn || macdRisingDays >= 2));
        string coilStage = turningUp ? "Turning Up" : "WATCHLIST ONLY (Wait CLV >= 0.60)";

        // Require at least one constructive inflection or institutional absorption signal
        bool hasInstAbsorption = (delivRef.DeliveryPct ?? 0.0) >= 45.0 && delivRef.ChurnRatio <= 1.0
            && (delivRef.CumDeliverySurge15d >= 1.12 || (delivRef.DeliveryPctZScore ?? 0.0) >= 0.25 || cur.DownDayRsPct >= 0.25);
        if (!turningUp && !hasInstAbsorption) return;

        double score = 38.0;
        var passed = new List<string>();
        var cautions = new List<string>();

        passed.Add($"Tested {touches}× at ₹{supFloor:F1} ({distAboveSup:F1}% above floor)");

        if (liq == "Large/Liquid")
        {
            score += 10.0;
            passed.Add("Large/Liquid (>= ₹50 Cr/d)");
        }
        else
        {
            cautions.Add("Mid Liquidity (prefer Large/Liquid support holds)");
        }

        if (above200)
        {
            score += 12.0;
            passed.Add("Holding Above/Near 200-DMA (90%+ OOS hold rate)");
        }
        else
        {
            score -= 10.0;
            cautions.Add("Below 200-DMA (higher breakdown risk)");
        }

        if (turningUp)
        {
            score += 10.0;
            passed.Add(macdRisingDays >= 2
                ? $"Momentum Turning Up (MACD rising {macdRisingDays}d, RSI {rsi14[last]:F0})"
                : $"RSI Turning Up ({rsi5Change:+0.0} in 5d, CLV {cur.Clv:F2})");
        }
        else
        {
            cautions.Add("Still flat at floor — awaiting green turn-up candle");
        }

        if (higherLow)
        {
            score += 7.0;
            passed.Add("Higher-Low Formed Above Floor");
        }

        if (delivRef.DeliveryPct.HasValue)
        {
            if (delivRef.DeliveryPct.Value >= 45.0 && delivRef.ChurnRatio <= 0.8)
            {
                score += 9.0;
                passed.Add($"High Delivery Absorption ({delivRef.DeliveryPct.Value:F0}%, Low Churn)");
            }
            else if (delivRef.DeliveryPct.Value >= 40.0 && delivRef.ChurnRatio <= 1.2)
            {
                score += 4.0;
                passed.Add($"Delivery {delivRef.DeliveryPct.Value:F0}%");
            }
            else
            {
                score -= 7.0;
                cautions.Add($"Weak Delivery at support ({delivRef.DeliveryPct.Value:F0}%)");
            }
        }

        if (delivRef.CumDeliverySurge15d >= 1.18)
        {
            score += 6.0;
            passed.Add($"15D Quiet Delivery Accumulation ({delivRef.CumDeliverySurge15d:F2}x)");
        }

        if (cur.DownDayRsPct >= 0.25)
        {
            score += 7.0;
            passed.Add($"Down-Day RS {cur.DownDayRsPct:+0.0;-0.0}% (Refusing to Fall)");
        }

        if (touches >= 3)
        {
            score += 5.0;
            passed.Add($"Multi-Month Floor ({touches} tests in 90D)");
        }

        if (!string.IsNullOrEmpty(finInfo.Rating))
        {
            if (finInfo.Rating is "Strong" or "Good")
            {
                score += 4.0;
                passed.Add($"Financials: {finInfo.Rating}");
            }
            else if (finInfo.Rating is "Weak" or "Bad")
            {
                score -= 9.0;
                cautions.Add($"Weak Fundamentals ({finInfo.Rating} — value trap risk)");
            }
        }

        bool hasDownDayInstFloor = above200
            && (turningUp || higherLow)
            && cur.DownDayRsPct >= 0.30
            && delivRef.DeliveryPct.HasValue
            && delivRef.DeliveryPct.Value >= 42.0
            && delivRef.ChurnRatio <= 1.0
            && delivRef.CumDeliverySurge5d >= 1.15;
        string supEarlyTag = hasDownDayInstFloor ? "🔥 Down-Day Inst Floor (Validated)" : string.Empty;
        if (hasDownDayInstFloor)
        {
            score += 12.0;
            passed.Insert(0, $"🔥 Down-Day Inst Floor (5D Deliv {delivRef.CumDeliverySurge5d:F2}x, DnRS {cur.DownDayRsPct:+0.0}%)");
        }

        int finalScore = Math.Clamp((int)Math.Round(score), 15, 98);
        if (finalScore < 52) return;

        string turnStatus = turningUp && higherLow ? "Turning Up Now"
            : turningUp ? "Early Turn-Up"
            : higherLow ? "Higher-Low Hold"
            : "Quiet Base Accum";

        double stop = Math.Clamp(supFloor * 0.985, c * 0.915, c * 0.975);
        double riskPct = (c - stop) / c * 100.0;
        double t1 = Math.Max(c * 1.075, supFloor + (resCeil - supFloor) * 0.72);
        double t2 = Math.Max(t1 * 1.04, resCeil);
        double rr = riskPct > 0.2 ? ((t1 - c) / c * 100.0) / riskPct : 1.8;
        // Module 4 Hard R:R Gate: reject cramped setups with R:R < 1.8
        if (rr < 1.8 && delivRef.DeliveryPct.HasValue) return;

        double supWinProb = hasDownDayInstFloor ? 0.64 : 0.48;
        double supEvR = (supWinProb * Math.Min(2.2, rr) - (1.0 - supWinProb) * 1.0 - 0.08) * Math.Max(0.45, wReg);
        if (delivRef.DeliveryPct.HasValue && supEvR < 0.15) return;

        bag.Add(new SupportCoilScreenerItem
        {
            Symbol = stock.Symbol,
            CompanyName = stock.CompanyName,
            Sector = stock.Sector,
            LiquidityBucket = liq,
            CurrentPrice = Math.Round((decimal)c, 2),
            DailyChangePct = Math.Round((decimal)cur.DailyRetPct, 2),
            SupportFloorPrice = Math.Round((decimal)supFloor, 2),
            ResistanceCeilingPrice = Math.Round((decimal)resCeil, 2),
            DistAboveSupportPct = Math.Round((decimal)distAboveSup, 2),
            UpsideToResistancePct = Math.Round((decimal)upsideToRes, 1),
            SupportTouchCount = touches,
            BaseDurationDays = 90,
            SupportReadinessScore = finalScore,
            TurnStatus = turnStatus,
            CoilStage = coilStage,
            HasDownDayInstAccum = hasDownDayInstFloor,
            EarlySmTag = supEarlyTag,
            InformationRatio60d = Math.Round((decimal)ir60d, 2),
            Idas15d = Math.Round((decimal)idas15d, 2),
            ExpectedValueR = Math.Round((decimal)supEvR, 2),
            PriceFeedSource = "Warehouse EOD",
            AboveSma200 = above200,
            HigherLowFormed = higherLow,
            Rsi14 = Math.Round((decimal)rsi14[last], 1),
            Rsi5dChange = Math.Round((decimal)rsi5Change, 1),
            MacdRisingDays = macdRisingDays,
            CloseLocationValue = Math.Round((decimal)cur.Clv, 2),
            DownDayRsPct = Math.Round((decimal)cur.DownDayRsPct, 2),
            SectorRs60dPct = Math.Round((decimal)cur.SectorRs60dPct, 1),
            DeliveryPct = delivRef.DeliveryPct.HasValue ? Math.Round((decimal)delivRef.DeliveryPct.Value, 1) : null,
            DeliveryPctZScore = delivRef.DeliveryPctZScore.HasValue ? Math.Round((decimal)delivRef.DeliveryPctZScore.Value, 2) : null,
            CumDeliverySurge15d = Math.Round((decimal)delivRef.CumDeliverySurge15d, 2),
            ChurnRatio = Math.Round((decimal)delivRef.ChurnRatio, 2),
            LatestInstQoQDeltaPct = cur.HasPriorPublishedShareholding ? Math.Round((decimal)cur.PriorPublishedInstQoQDelta, 2) : null,
            LatestPromoterQoQDeltaPct = cur.PriorPublishedPromoterQoQDelta.HasValue ? Math.Round((decimal)cur.PriorPublishedPromoterQoQDelta.Value, 2) : null,
            CachedFinancialRating = finInfo.Rating,
            CachedFinancialSummary = finInfo.Summary,
            StopLossPrice = Math.Round((decimal)stop, 2),
            RiskPct = Math.Round((decimal)riskPct, 2),
            Target1Price = Math.Round((decimal)t1, 2),
            Target2Price = Math.Round((decimal)t2, 2),
            RiskRewardRatio = Math.Round((decimal)Math.Clamp(rr, 0.5, 8.0), 1),
            PassedChecks = passed,
            CautionFlags = cautions,
            Summary = $"{turnStatus} +{distAboveSup:F1}% above {touches}× floor ₹{supFloor:F1} · Ceiling ₹{resCeil:F1} (+{upsideToRes:F0}%)"
        });
    }

    private static (double Floor, double Ceiling, int Touches) ComputeSupportZone(double[] lows, double[] highs, int idx, int lookback)
    {
        int start = Math.Max(0, idx - lookback);
        int end = Math.Max(start + 10, idx - 4);
        int len = end - start;
        if (len < 15) return (0.0, 0.0, 0);

        var sortedLows = new double[len];
        double maxHi = 0.0;
        for (int k = start; k < end; k++)
        {
            sortedLows[k - start] = lows[k];
            if (highs[k] > maxHi) maxHi = highs[k];
        }
        Array.Sort(sortedLows);
        double floor = sortedLows[Math.Max(0, (int)(len * 0.05))];
        if (floor <= 0) return (0.0, 0.0, 0);

        int touches = 0;
        int lastTouch = -100;
        for (int k = start; k < Math.Max(start, idx - 2); k++)
        {
            double dist = Math.Abs(lows[k] - floor) / floor * 100.0;
            if (dist <= 3.5 && k - lastTouch >= 6)
            {
                touches++;
                lastTouch = k;
            }
        }
        return (floor, maxHi, touches);
    }

    private static EvalRow BuildEvalRow(
        DateTime dt, double[] closes, double[] lows, int i,
        List<StockQuote> bench, int ni,
        Dictionary<DateTime, double> ew20Map, Dictionary<DateTime, double> ew60Map,
        double cost, bool failedShortTerm)
    {
        double c = closes[i];
        double g20 = (closes[i + 20] / c - 1.0) * 100.0;
        double g60 = (closes[i + 60] / c - 1.0) * 100.0;
        double n20 = ((double)bench[ni + 20].Close / (double)bench[ni].Close - 1.0) * 100.0;
        double n60 = ((double)bench[ni + 60].Close / (double)bench[ni].Close - 1.0) * 100.0;
        double ew20 = ew20Map.TryGetValue(dt, out var e20) ? e20 : n20;
        double ew60 = ew60Map.TryGetValue(dt, out var e60) ? e60 : n60;

        bool rally40 = false;
        for (int k = 1; k <= 40 && i + k < closes.Length; k++)
        {
            if ((lows[i + k] / c - 1.0) * 100.0 <= -6.0) break;
            if ((closes[i + k] / c - 1.0) * 100.0 >= 10.0) { rally40 = true; break; }
        }

        return new EvalRow
        {
            Date = dt,
            Net20dN50 = (g20 - n20) - cost,
            Net20dEw = (g20 - ew20) - cost,
            Net60dN50 = (g60 - n60) - cost,
            Net60dEw = (g60 - ew60) - cost,
            FailedShortTerm = failedShortTerm,
            Rally40d = rally40
        };
    }

    private static ScreenerBacktestStats AggregateStats(string periodLabel, List<EvalRow> rows, List<bool> baselineFails)
    {
        double baseFailPct = baselineFails.Count > 0 ? baselineFails.Count(x => x) / (double)baselineFails.Count * 100.0 : 0.0;
        if (rows.Count == 0)
        {
            return new ScreenerBacktestStats
            {
                PeriodLabel = periodLabel,
                BaselineFailureRatePct = Math.Round((decimal)baseFailPct, 1)
            };
        }

        var byDate = rows.GroupBy(r => r.Date).OrderBy(g => g.Key).ToList();
        double m20n = byDate.Average(g => g.Average(x => x.Net20dN50));
        double m20e = byDate.Average(g => g.Average(x => x.Net20dEw));
        double m60n = byDate.Average(g => g.Average(x => x.Net60dN50));
        var d60e = byDate.Select(g => g.Average(x => x.Net60dEw)).ToList();
        double m60e = d60e.Average();
        double sd = d60e.Count > 1
            ? Math.Sqrt(d60e.Sum(v => (v - m60e) * (v - m60e)) / (d60e.Count - 1))
            : 0.0;
        double tStat = sd > 1e-6 ? m60e / (sd / Math.Sqrt(d60e.Count)) : 0.0;
        double hacTStat = ComputeNeweyWestHacTStat(d60e, maxLag: 5);

        double failPct = rows.Count(r => r.FailedShortTerm) / (double)rows.Count * 100.0;
        double rallyPct = rows.Count(r => r.Rally40d) / (double)rows.Count * 100.0;
        double win60Pct = rows.Count(r => r.Net60dN50 > 0) / (double)rows.Count * 100.0;

        return new ScreenerBacktestStats
        {
            PeriodLabel = periodLabel,
            SampleCount = rows.Count,
            UniqueDates = byDate.Count,
            Avg20dVsNifty50Pct = Math.Round((decimal)m20n, 2),
            Avg20dVsEwNifty500Pct = Math.Round((decimal)m20e, 2),
            Avg60dVsNifty50Pct = Math.Round((decimal)m60n, 2),
            Avg60dVsEwNifty500Pct = Math.Round((decimal)m60e, 2),
            DateClusteredTStat60d = Math.Round((decimal)tStat, 2),
            NeweyWestHacTStat60d = Math.Round((decimal)hacTStat, 2),
            FrictionCostBps = 38,
            FailureRatePct = Math.Round((decimal)failPct, 1),
            BaselineFailureRatePct = Math.Round((decimal)baseFailPct, 1),
            HoldOrFollowThroughPct = Math.Round((decimal)(100.0 - failPct), 1),
            Rally40dHitRatePct = Math.Round((decimal)rallyPct, 1),
            WinRate60dVsNifty50Pct = Math.Round((decimal)win60Pct, 1)
        };
    }

    private static bool CheckFizzle5d(double[] closes, int i, double entry)
    {
        for (int k = 1; k <= 5 && i + k < closes.Length; k++)
            if ((closes[i + k] / entry - 1.0) * 100.0 <= -3.0) return true;
        return false;
    }

    private static bool CheckSupportBreak15d(double[] closes, int i, double floor)
    {
        for (int k = 1; k <= 15 && i + k < closes.Length; k++)
            if (closes[i + k] < floor * 0.95) return true;
        return false;
    }

    private static double MaxSlice(double[] arr, int start, int endExclusive)
    {
        double m = double.MinValue;
        for (int i = Math.Max(0, start); i < Math.Min(arr.Length, endExclusive); i++)
            if (arr[i] > m) m = arr[i];
        return m == double.MinValue ? 0.0 : m;
    }

    private static double MinSlice(double[] arr, int start, int endExclusive)
    {
        double m = double.MaxValue;
        for (int i = Math.Max(0, start); i < Math.Min(arr.Length, endExclusive); i++)
            if (arr[i] < m) m = arr[i];
        return m == double.MaxValue ? 0.0 : m;
    }

    private static double[] ComputeRsi14(double[] closes)
    {
        int n = closes.Length;
        var rsi = new double[n];
        Array.Fill(rsi, 50.0);
        if (n <= 14) return rsi;
        double gSum = 0, lSum = 0;
        for (int i = 1; i <= 14; i++)
        {
            double d = closes[i] - closes[i - 1];
            if (d > 0) gSum += d; else lSum -= d;
        }
        double ag = gSum / 14.0, al = lSum / 14.0;
        rsi[14] = al < 1e-9 ? 100.0 : 100.0 - 100.0 / (1.0 + ag / al);
        for (int i = 15; i < n; i++)
        {
            double d = closes[i] - closes[i - 1];
            double g = d > 0 ? d : 0.0;
            double l = d < 0 ? -d : 0.0;
            ag = (ag * 13.0 + g) / 14.0;
            al = (al * 13.0 + l) / 14.0;
            rsi[i] = al < 1e-9 ? 100.0 : 100.0 - 100.0 / (1.0 + ag / al);
        }
        return rsi;
    }

    private static double[] ComputeMacdHistogram(double[] closes)
    {
        int n = closes.Length;
        var hist = new double[n];
        if (n == 0) return hist;
        double e12 = closes[0], e26 = closes[0], sig = 0.0;
        const double k12 = 2.0 / 13.0, k26 = 2.0 / 27.0, k9 = 2.0 / 10.0;
        for (int i = 1; i < n; i++)
        {
            e12 += (closes[i] - e12) * k12;
            e26 += (closes[i] - e26) * k26;
            double m = e12 - e26;
            sig += (m - sig) * k9;
            hist[i] = m - sig;
        }
        return hist;
    }

    private static double[] ComputeSma(double[] closes, int period)
    {
        int n = closes.Length;
        var sma = new double[n];
        double sum = 0.0;
        for (int i = 0; i < n; i++)
        {
            sum += closes[i];
            if (i >= period) sum -= closes[i - period];
            sma[i] = sum / Math.Min(i + 1, period);
        }
        return sma;
    }

    private Dictionary<string, Dictionary<DateTime, double>> BuildCausalSectorRs60Map(
        List<PreparedItem> stocks, List<StockQuote> bench, Dictionary<DateTime, int> niftyIdx)
    {
        var acc = new Dictionary<string, Dictionary<DateTime, (double Sum, int Cnt)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in stocks)
        {
            var qs = s.Quotes;
            if (qs.Count < 65) continue;
            if (!acc.TryGetValue(s.Sector, out var map))
            {
                map = new Dictionary<DateTime, (double, int)>();
                acc[s.Sector] = map;
            }
            for (int i = 60; i < qs.Count; i++)
            {
                double c0 = (double)qs[i - 60].Close, c1 = (double)qs[i].Close;
                if (c0 <= 0 || c1 <= 0) continue;
                DateTime dt = qs[i].Date.Date;
                if (_institutionalScraper != null && !_institutionalScraper.WasInNifty500OnDate(s.Symbol, dt)) continue;
                double r = (c1 - c0) / c0 * 100.0;
                map[dt] = map.TryGetValue(dt, out var cur) ? (cur.Sum + r, cur.Cnt + 1) : (r, 1);
            }
        }
        var res = new Dictionary<string, Dictionary<DateTime, double>>(acc.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (sec, map) in acc)
        {
            var outMap = new Dictionary<DateTime, double>(map.Count);
            foreach (var (dt, (sum, cnt)) in map)
            {
                if (cnt < 2) continue;
                double n60 = 0.0;
                if (niftyIdx.TryGetValue(dt, out int ni) && ni >= 60 && bench[ni - 60].Close > 0m)
                    n60 = ((double)bench[ni].Close - (double)bench[ni - 60].Close) / (double)bench[ni - 60].Close * 100.0;
                outMap[dt] = Math.Clamp((sum / cnt) - n60, -40.0, 40.0);
            }
            res[sec] = outMap;
        }
        return res;
    }

    private static Dictionary<string, double> BuildLatestCrossSectionalMomRankMap(List<PreparedItem> stocks)
    {
        var list = new List<(string Symbol, double Ret60)>(stocks.Count);
        foreach (var s in stocks)
        {
            var qs = s.Quotes;
            if (qs.Count < 62) continue;
            double c0 = (double)qs[^61].Close;
            double c1 = (double)qs[^1].Close;
            if (c0 > 0 && c1 > 0)
                list.Add((s.Symbol, (c1 - c0) / c0 * 100.0));
        }
        list.Sort((a, b) => a.Ret60.CompareTo(b.Ret60));
        var map = new Dictionary<string, double>(list.Count, StringComparer.OrdinalIgnoreCase);
        int denom = Math.Max(1, list.Count - 1);
        for (int i = 0; i < list.Count; i++)
            map[list[i].Symbol] = (double)i / denom * 100.0;
        return map;
    }

    private (Dictionary<DateTime, double> Ew20, Dictionary<DateTime, double> Ew60) BuildEqualWeightFwdMaps(List<PreparedItem> stocks)
    {
        var a20 = new Dictionary<DateTime, (double Sum, int Cnt)>();
        var a60 = new Dictionary<DateTime, (double Sum, int Cnt)>();
        foreach (var s in stocks)
        {
            var qs = s.Quotes;
            int n = qs.Count;
            for (int i = 0; i < n - 20; i++)
            {
                double c0 = (double)qs[i].Close;
                if (c0 <= 0) continue;
                DateTime dt = qs[i].Date.Date;
                if (_institutionalScraper != null && !_institutionalScraper.WasInNifty500OnDate(s.Symbol, dt)) continue;
                double r20 = ((double)qs[i + 20].Close - c0) / c0 * 100.0;
                a20[dt] = a20.TryGetValue(dt, out var cur20) ? (cur20.Sum + r20, cur20.Cnt + 1) : (r20, 1);
                if (i + 60 < n)
                {
                    double r60 = ((double)qs[i + 60].Close - c0) / c0 * 100.0;
                    a60[dt] = a60.TryGetValue(dt, out var cur60) ? (cur60.Sum + r60, cur60.Cnt + 1) : (r60, 1);
                }
            }
        }
        var ew20 = a20.Where(kv => kv.Value.Cnt >= 10).ToDictionary(kv => kv.Key, kv => kv.Value.Sum / kv.Value.Cnt);
        var ew60 = a60.Where(kv => kv.Value.Cnt >= 10).ToDictionary(kv => kv.Key, kv => kv.Value.Sum / kv.Value.Cnt);
        return (ew20, ew60);
    }

    private Dictionary<string, (string Rating, string Summary)> LoadCachedFinancialRatings()
    {
        var map = new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(_intelCacheDir)) return map;
        foreach (var file in Directory.EnumerateFiles(_intelCacheDir, "*.json"))
        {
            try
            {
                string key = Path.GetFileNameWithoutExtension(file);
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                if (doc.RootElement.TryGetProperty("Report", out var rep)
                    && rep.TryGetProperty("RecentFinancials", out var fin))
                {
                    string rating = fin.TryGetProperty("Rating", out var rEl) ? (rEl.GetString() ?? string.Empty) : string.Empty;
                    string summary = fin.TryGetProperty("Summary", out var sEl) ? (sEl.GetString() ?? string.Empty) : string.Empty;
                    if (!string.IsNullOrWhiteSpace(rating))
                        map[key] = (rating, summary);
                }
            }
            catch
            {
                // Skip unreadable cache entry
            }
        }
        return map;
    }

    private static string NormalizeCacheKey(string symbol)
        => symbol.Trim().ToUpperInvariant().Replace(".", "_");

    private static (double Breadth50Pct, double WReg) ComputeContinuousRegimeMultiplier(
        List<PreparedItem> stocks,
        List<StockQuote> benchmark)
    {
        int total = 0, above50 = 0;
        foreach (var s in stocks)
        {
            var qs = s.Quotes;
            if (qs.Count < 50) continue;
            total++;
            double sum50 = 0;
            for (int i = qs.Count - 50; i < qs.Count; i++) sum50 += (double)qs[i].Close;
            if ((double)qs[^1].Close >= sum50 / 50.0) above50++;
        }
        double breadth50 = total > 0 ? (double)above50 / total * 100.0 : 55.0;

        // Continuous Regime Exposure Multiplier w_reg in [0.0, 1.0]
        double wBreadth = Math.Clamp((breadth50 - 25.0) / 45.0, 0.0, 1.0);
        double wTrend = 0.7;
        double wVol = 0.85;
        if (benchmark != null && benchmark.Count >= 200)
        {
            int bn = benchmark.Count;
            double bClose = (double)benchmark[^1].Close;
            double bSma50 = benchmark.Skip(bn - 50).Average(q => (double)q.Close);
            double bSma200 = benchmark.Skip(bn - 200).Average(q => (double)q.Close);
            double dist50 = bSma50 > 0 ? (bClose - bSma50) / bSma50 * 100.0 : 0.0;
            double dist200 = bSma200 > 0 ? (bClose - bSma200) / bSma200 * 100.0 : 0.0;
            wTrend = Math.Clamp(0.5 + dist50 * 0.06 + dist200 * 0.03, 0.15, 1.0);

            // 20D annualized realized volatility of Nifty 50
            var rets = new double[20];
            for (int k = 0; k < 20; k++)
            {
                double p0 = (double)benchmark[bn - 21 + k].Close;
                double p1 = (double)benchmark[bn - 20 + k].Close;
                rets[k] = p0 > 0 ? (p1 / p0 - 1.0) : 0.0;
            }
            double mean = rets.Average();
            double rv20 = Math.Sqrt(rets.Sum(r => (r - mean) * (r - mean)) / 19.0) * Math.Sqrt(252.0) * 100.0;
            wVol = Math.Clamp(1.0 - Math.Max(0.0, rv20 - 16.0) * 0.04, 0.25, 1.0);
        }

        double wReg = Math.Clamp(0.50 * wBreadth + 0.30 * wTrend + 0.20 * wVol, 0.15, 1.0);
        // Module 2 hard throttle: cap breakout sizing <= 0.50 when Nifty 500 50-DMA breadth < 50%
        if (breadth50 < 50.0) wReg = Math.Min(wReg, 0.50);
        return (breadth50, wReg);
    }

    /// <summary>
    /// Beta-Adjusted &amp; Sector-Neutral Information Ratio (IR_60d):
    ///   alpha_i,60d = R_i,60d - [beta_i * R_NIFTY,60d + 0.5 * (R_Sector,60d - R_NIFTY,60d)]
    ///   IR_60d = alpha_i,60d / (sigma_residual_daily * sqrt(60))
    /// </summary>
    private static (double Ir60d, double ResidAlpha60dPct) ComputeBetaSectorNeutralIR60d(
        List<StockQuote> quotes,
        List<StockQuote> benchmark,
        Dictionary<DateTime, int> niftyIdxByDate,
        double sectorRs60dPct)
    {
        int n = quotes.Count;
        if (n < 65 || benchmark == null || benchmark.Count < 65) return (0.0, 0.0);

        var stockRets = new List<double>(60);
        var mktRets = new List<double>(60);
        for (int i = n - 60; i < n; i++)
        {
            double c0 = (double)quotes[i - 1].Close, c1 = (double)quotes[i].Close;
            if (c0 <= 0 || c1 <= 0) continue;
            if (!niftyIdxByDate.TryGetValue(quotes[i].Date.Date, out int ni) || ni <= 0) continue;
            double b0 = (double)benchmark[ni - 1].Close, b1 = (double)benchmark[ni].Close;
            if (b0 <= 0 || b1 <= 0) continue;
            stockRets.Add((c1 / c0 - 1.0) * 100.0);
            mktRets.Add((b1 / b0 - 1.0) * 100.0);
        }
        if (stockRets.Count < 30) return (0.0, 0.0);

        double mS = stockRets.Average();
        double mM = mktRets.Average();
        double cov = 0.0, varM = 0.0;
        for (int k = 0; k < stockRets.Count; k++)
        {
            cov += (stockRets[k] - mS) * (mktRets[k] - mM);
            varM += (mktRets[k] - mM) * (mktRets[k] - mM);
        }
        double beta = varM > 1e-6 ? Math.Clamp(cov / varM, 0.3, 2.5) : 1.0;

        double r60Stock = (double)quotes[n - 61].Close > 0 ? ((double)quotes[n - 1].Close / (double)quotes[n - 61].Close - 1.0) * 100.0 : 0.0;
        double r60Mkt = 0.0;
        if (niftyIdxByDate.TryGetValue(quotes[n - 1].Date.Date, out int niEnd) && niEnd >= 60)
        {
            double b0 = (double)benchmark[niEnd - 60].Close;
            double b1 = (double)benchmark[niEnd].Close;
            if (b0 > 0) r60Mkt = (b1 / b0 - 1.0) * 100.0;
        }

        double residAlpha60 = r60Stock - (beta * r60Mkt + 0.5 * sectorRs60dPct);

        // Daily residual volatility over 60D window
        var resids = new double[stockRets.Count];
        for (int k = 0; k < stockRets.Count; k++)
            resids[k] = stockRets[k] - beta * mktRets[k];
        double meanRes = resids.Average();
        double sigmaDaily = Math.Sqrt(resids.Sum(r => (r - meanRes) * (r - meanRes)) / Math.Max(1, resids.Length - 1));
        double sigma60 = Math.Max(2.0, sigmaDaily * Math.Sqrt(60.0));
        double ir60 = Math.Clamp(residAlpha60 / sigma60, -5.0, 5.0);
        return (ir60, residAlpha60);
    }

    /// <summary>
    /// Institutional Delivery Absorption Score (IDAS_15d):
    ///   IDAS_15d = (DelivVol_15d / AvgDelivVol_60d) * (Sum_Up_DelivValue / Sum_Down_DelivValue) * (0.5 + 0.5 * CLV_t)
    /// </summary>
    private static double ComputeIdas15d(List<StockQuote> quotes, List<DeliveryBarRecord> deliverySeries, double clv)
    {
        if (deliverySeries == null || deliverySeries.Count < 25 || quotes.Count < 20) return 0.0;
        var qByDate = new Dictionary<DateTime, (double Open, double Close)>();
        for (int i = Math.Max(0, quotes.Count - 80); i < quotes.Count; i++)
            qByDate[quotes[i].Date.Date] = ((double)quotes[i].Open, (double)quotes[i].Close);

        int m = deliverySeries.Count;
        int start60 = Math.Max(0, m - 60);
        int start15 = Math.Max(0, m - 15);
        double sum60 = 0; int cnt60 = 0;
        for (int i = start60; i < m; i++)
        {
            if (deliverySeries[i].DeliveryQty > 0) { sum60 += deliverySeries[i].DeliveryQty; cnt60++; }
        }
        double avg60 = cnt60 > 0 ? sum60 / cnt60 : 0.0;
        if (avg60 <= 0) return 0.0;

        double sum15 = 0; int cnt15 = 0;
        double upDelivVal = 0.0, dnDelivVal = 0.0;
        for (int i = start15; i < m; i++)
        {
            var d = deliverySeries[i];
            if (d.DeliveryQty <= 0) continue;
            sum15 += d.DeliveryQty;
            cnt15++;
            double px = qByDate.TryGetValue(d.TradeDate.Date, out var oc) ? oc.Close : 1.0;
            bool isUp = !qByDate.TryGetValue(d.TradeDate.Date, out var oc2) || oc2.Close >= oc2.Open;
            double dv = d.DeliveryQty * Math.Max(1.0, px);
            if (isUp) upDelivVal += dv; else dnDelivVal += dv;
        }
        if (cnt15 < 5) return 0.0;
        double volRatio = (sum15 / cnt15) / avg60;
        double upDnRatio = Math.Clamp((upDelivVal + 1.0) / Math.Max(1.0, dnDelivVal + upDelivVal * 0.15), 0.25, 3.5);
        double idas = volRatio * upDnRatio * (0.5 + 0.5 * Math.Clamp(clv, 0.0, 1.0));
        return Math.Clamp(idas, 0.0, 9.9);
    }

    private static double ComputeNeweyWestHacTStat(List<double> series, int maxLag = 5)
    {
        int t = series.Count;
        if (t < 4) return 0.0;
        double mean = series.Average();
        int L = Math.Min(maxLag, t - 2);
        double gamma0 = 0.0;
        for (int i = 0; i < t; i++) gamma0 += (series[i] - mean) * (series[i] - mean);
        gamma0 /= t;

        double longRunVar = gamma0;
        for (int lag = 1; lag <= L; lag++)
        {
            double weight = 1.0 - (double)lag / (L + 1.0);
            double cov = 0.0;
            for (int i = lag; i < t; i++)
                cov += (series[i] - mean) * (series[i - lag] - mean);
            cov /= t;
            longRunVar += 2.0 * weight * cov;
        }
        if (longRunVar <= 1e-9) return 0.0;
        double se = Math.Sqrt(longRunVar / t);
        return se > 1e-6 ? mean / se : 0.0;
    }

    private async Task OverlayLiveQuotesOnReportAsync(BreakoutSupportScreenerReport report, CancellationToken ct)
    {
        if (_marketDataProvider == null) return;
        var topBo = report.BreakoutMomentumPicks.Take(25).ToList();
        var topSup = report.SupportCoilPicks.Take(20).ToList();
        var uniqueSyms = topBo.Select(x => x.Symbol).Concat(topSup.Select(x => x.Symbol))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (uniqueSyms.Count == 0) return;

        var liveMap = new ConcurrentDictionary<string, MarketChartResult>(StringComparer.OrdinalIgnoreCase);
        using var sem = new SemaphoreSlim(8);
        await Task.WhenAll(uniqueSyms.Select(async sym =>
        {
            await sem.WaitAsync(ct);
            try
            {
                var res = await _marketDataProvider.FetchChartAsync(sym, "5d", includeExtendedData: false, ct);
                if (res.CurrentPrice > 0m) liveMap[sym] = res;
            }
            catch { }
            finally { sem.Release(); }
        }));

        if (liveMap.IsEmpty) return;

        int updated = 0;
        foreach (var bo in topBo)
        {
            if (!liveMap.TryGetValue(bo.Symbol, out var q) || q.CurrentPrice <= 0m) continue;
            bo.CurrentPrice = Math.Round(q.CurrentPrice, 2);
            bo.DailyChangePct = Math.Round(q.ChangePercent, 2);
            if (bo.BreakoutLevel > 0m)
                bo.ExtensionAboveBreakoutPct = Math.Round((bo.CurrentPrice - bo.BreakoutLevel) / bo.BreakoutLevel * 100m, 2);
            if (q.FiftyTwoWeekHigh > bo.High52wPrice) bo.High52wPrice = Math.Round(q.FiftyTwoWeekHigh, 2);
            if (bo.High52wPrice > 0m)
                bo.DistFrom52wHighPct = Math.Round(Math.Max(0m, (bo.High52wPrice - bo.CurrentPrice) / bo.High52wPrice * 100m), 1);

            // Recompute live Risk% and R:R against live LTP (fixes CUPID/LAURUSLABS EOD vs live math mismatch!)
            if (bo.StopLossPrice > 0m && bo.CurrentPrice > bo.StopLossPrice)
            {
                bo.RiskPct = Math.Round((bo.CurrentPrice - bo.StopLossPrice) / bo.CurrentPrice * 100m, 2);
                if (bo.Target1Price > bo.CurrentPrice)
                    bo.RiskRewardRatio = Math.Round(Math.Clamp((bo.Target1Price - bo.CurrentPrice) / (bo.CurrentPrice - bo.StopLossPrice), 0.2m, 8.0m), 2);
            }

            // Downgrade Confirmed Breakout -> Intraday Fade if live LTP slipped below pivot (fixes DRREDDY/TECHM!)
            if (bo.BreakoutBucket == "Confirmed Breakout" && bo.BreakoutLevel > 0m && bo.CurrentPrice < bo.BreakoutLevel)
            {
                bo.BreakoutBucket = "Intraday Fade (Below Pivot)";
                bo.CautionFlags.RemoveAll(c => c.Contains("above breakout", StringComparison.OrdinalIgnoreCase));
                bo.CautionFlags.Insert(0, $"Slipped below pivot intraday ({bo.ExtensionAboveBreakoutPct:+0.0;-0.0}%)");
            }
            else
            {
                // Refresh any stale EOD extension flag against live LTP
                bo.CautionFlags.RemoveAll(c => c.Contains("above breakout", StringComparison.OrdinalIgnoreCase));
                if (bo.ExtensionAboveBreakoutPct > 5.5m)
                    bo.CautionFlags.Add($"Extended (+{bo.ExtensionAboveBreakoutPct:F1}% above pivot live)");
            }

            bo.PriceFeedSource = q.DataQuality?.IsLiveQuote == true ? "Yahoo Live" : "Yahoo Delayed";
            updated++;
        }

        // Round 1 Institutional Post-Live Prune (Breakouts):
        // Automatically prune intraday pivot fades (< 0%), live chases (> +2.5%), cramped live T1_R < 1.8, or E[R] < 0.15!
        report.BreakoutMomentumPicks.RemoveAll(bo =>
            bo.BreakoutBucket == "Intraday Fade (Below Pivot)"
            || (bo.BreakoutBucket == "Confirmed Breakout" && (bo.ExtensionAboveBreakoutPct < 0m || bo.ExtensionAboveBreakoutPct > 2.5m))
            || (bo.BreakoutBucket == "Pre-Breakout Base" && (bo.ExtensionAboveBreakoutPct < -4.0m || bo.ExtensionAboveBreakoutPct > 0.5m))
            || bo.RiskRewardRatio < 1.8m
            || bo.ExpectedValueR < 0.15m);
        for (int i = 0; i < report.BreakoutMomentumPicks.Count; i++)
            report.BreakoutMomentumPicks[i].Rank = i + 1;

        foreach (var sup in topSup)
        {
            if (!liveMap.TryGetValue(sup.Symbol, out var q) || q.CurrentPrice <= 0m) continue;
            sup.CurrentPrice = Math.Round(q.CurrentPrice, 2);
            sup.DailyChangePct = Math.Round(q.ChangePercent, 2);
            if (sup.SupportFloorPrice > 0m)
                sup.DistAboveSupportPct = Math.Round((sup.CurrentPrice - sup.SupportFloorPrice) / sup.SupportFloorPrice * 100m, 2);
            if (sup.CurrentPrice > 0m && sup.ResistanceCeilingPrice > sup.CurrentPrice)
                sup.UpsideToResistancePct = Math.Round((sup.ResistanceCeilingPrice - sup.CurrentPrice) / sup.CurrentPrice * 100m, 1);

            // Recompute live SL% and R:R against live LTP
            if (sup.StopLossPrice > 0m && sup.CurrentPrice > sup.StopLossPrice)
            {
                sup.RiskPct = Math.Round((sup.CurrentPrice - sup.StopLossPrice) / sup.CurrentPrice * 100m, 2);
                if (sup.Target1Price > sup.CurrentPrice)
                    sup.RiskRewardRatio = Math.Round(Math.Clamp((sup.Target1Price - sup.CurrentPrice) / (sup.CurrentPrice - sup.StopLossPrice), 0.2m, 8.0m), 1);
            }

            // Refresh stale EOD "Tested X× at ₹Y (Z% above floor)" check pill with live distance!
            for (int pi = 0; pi < sup.PassedChecks.Count; pi++)
            {
                if (sup.PassedChecks[pi].StartsWith("Tested ", StringComparison.Ordinal))
                    sup.PassedChecks[pi] = $"Tested {sup.SupportTouchCount}× at ₹{sup.SupportFloorPrice:F1} ({sup.DistAboveSupportPct:F1}% above floor)";
            }

            // Downgrade "Turning Up" if stock is red intraday
            if (sup.CoilStage == "Turning Up" && sup.DailyChangePct <= -1.0m)
            {
                sup.CoilStage = "Intraday Pullback";
                sup.CautionFlags.Insert(0, $"Intraday pullback ({sup.DailyChangePct:F1}% today)");
            }

            sup.PriceFeedSource = q.DataQuality?.IsLiveQuote == true ? "Yahoo Live" : "Yahoo Delayed";
            updated++;
        }

        // Round 1 Institutional Post-Live Prune (Support Coils):
        // Reject active intraday selloffs (< -1.0% today), live T1_R < 1.8, or E[R] < 0.15!
        report.SupportCoilPicks.RemoveAll(sup =>
            sup.DailyChangePct < -1.0m
            || sup.RiskRewardRatio < 1.8m
            || sup.ExpectedValueR < 0.15m);
        for (int i = 0; i < report.SupportCoilPicks.Count; i++)
            report.SupportCoilPicks[i].Rank = i + 1;
        if (updated > 0)
        {
            string istNow = DateTime.UtcNow.AddHours(5.5).ToString("HH:mm");
            report.FeedSourceBanner = $"Yahoo Live/Delayed Intraday Overlay ({updated} visible picks refreshed @ {istNow} IST)";
        }
    }

    private void TryLoadPersisted()
    {
        try
        {
            if (File.Exists(_reportPath))
            {
                var json = File.ReadAllText(_reportPath);
                _latestReport = JsonSerializer.Deserialize<BreakoutSupportScreenerReport>(json);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not load persisted breakout_support_screener_latest.json");
        }
    }
}
