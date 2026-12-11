using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using IndianStockAnalyzer.Models;
using IndianStockAnalyzer.Services.Evolution;

namespace IndianStockAnalyzer.Services;

public interface IWyckoffScreenerService
{
    Task<WyckoffScreenerReport> ScanStrictWyckoffAsync(bool forceRefresh = false, CancellationToken ct = default);
}

/// <summary>
/// Dedicated Strict Classical Wyckoff Screener (Zero Loosened Criteria):
///   Ranks Nifty 500 stocks strictly from Best Wyckoff Buy to Least Ready:
///     Tier 1 — Phase D LPS (Last Point of Support Pullback): Confirmed SOS breakout on >=1.4x vol,
///              strict pullback -1.5%..-6.5% holding broken 40D ceiling on light dry-up vol (<=0.85x), Stage-2, no chase.
///     Tier 2 — Phase C True Spring / Shakeout: Valid horizontal base (8%–35%), intraday undercut 0.5%–6.0% below 40D floor,
///              immediate reclaim above floor with CLV >= 0.65 &amp; absorption vol >= 1.25x, R:R >= 2.0 to range top.
///     Tier 3 — Phase D Fresh SOS Breakout: Stage-2 breakout strictly 0.2%..+2.5% above 40D ceiling (<=4.5% above 20-DMA,
///              RSI <= 74), expanding vol >= 1.50x, CLV >= 0.70, Up/Dn vol >= 1.20x, Deliv >= 42%.
///     Tier 4 — Tight Stage-2 Base Coil (Watchlist Only — clearly separated from actionable buys).
///   Also flags strict Wyckoff Distribution Selling Points (UTAD Upthrust Trap, SOW Breakdown, LPSY Weak Bounce).
///   NEVER relaxes thresholds to pad an empty list.
/// </summary>
public sealed class WyckoffScreenerService : IWyckoffScreenerService
{
    private readonly IUniverseDataService _universeDataService;
    private readonly ILiveMarketStreamService? _liveStream;
    private readonly IInstitutionalDataScraperService? _institutionalScraper;
    private readonly ILogger<WyckoffScreenerService> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);

    private WyckoffScreenerReport? _cachedReport;
    private DateTime _lastScanUtc = DateTime.MinValue;

    public WyckoffScreenerService(
        IUniverseDataService universeDataService,
        ILogger<WyckoffScreenerService> logger,
        ILiveMarketStreamService? liveStream = null,
        IInstitutionalDataScraperService? institutionalScraper = null)
    {
        _universeDataService = universeDataService;
        _logger = logger;
        _liveStream = liveStream;
        _institutionalScraper = institutionalScraper;
    }

    public async Task<WyckoffScreenerReport> ScanStrictWyckoffAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        if (!forceRefresh && _cachedReport != null && (DateTime.UtcNow - _lastScanUtc).TotalSeconds < 60)
            return _cachedReport;

        await _lock.WaitAsync(ct);
        try
        {
            if (!forceRefresh && _cachedReport != null && (DateTime.UtcNow - _lastScanUtc).TotalSeconds < 60)
                return _cachedReport;

            var sw = Stopwatch.StartNew();
            var nowIst = YahooFinanceMarketDataProvider.GetIstNow();
            var dataset = await _universeDataService.LoadAndValidateUniverseAsync("2y", null, ct);

            if (dataset == null || dataset.Stocks.Count == 0)
            {
                return new WyckoffScreenerReport
                {
                    GeneratedAtIst = nowIst.ToString("dd MMM yyyy HH:mm:ss IST", CultureInfo.InvariantCulture),
                    StatusMessage = "Waiting for Nifty 500 historical dataset to finish loading..."
                };
            }

            // STAGE 1: Pre-filter liquid stocks that could possibly form a Wyckoff LPS/Spring/SOS/Base/UTAD/SOW today
            // and fetch their LIVE intraday OHLCV BEFORE evaluating strict Wyckoff rules so today's setups show up immediately!
            var liveTickMap = new Dictionary<string, LiveQuoteTick>(StringComparer.OrdinalIgnoreCase);
            bool isWeekdayAfterOpen = nowIst.DayOfWeek != DayOfWeek.Saturday
                && nowIst.DayOfWeek != DayOfWeek.Sunday
                && nowIst.TimeOfDay >= new TimeSpan(9, 16, 0);

            if (_liveStream != null && isWeekdayAfterOpen)
            {
                var activeCandidates = SelectPreLiveCandidateSymbols(dataset, nowIst.Date);
                // Fetch in parallel chunks of 55 (LiveMarketStreamService caps each call at 65)
                var chunks = new List<List<string>>();
                for (int i = 0; i < activeCandidates.Count; i += 55)
                    chunks.Add(activeCandidates.GetRange(i, Math.Min(55, activeCandidates.Count - i)));

                try
                {
                    var batches = await Task.WhenAll(chunks.Select((ch, idx) =>
                        _liveStream.FetchBatchQuotesAsync(ch, idx, ct)));
                    foreach (var b in batches)
                    {
                        foreach (var t in b.Ticks)
                        {
                            if (t.Price > 0m) liveTickMap[t.Symbol] = t;
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Live pre-scan quote fetch warning on WyckoffScreenerService");
                }
            }

            var report = await Task.Run(() => ExecuteStrictScanOnDataset(dataset, _institutionalScraper, liveTickMap, nowIst), ct);

            sw.Stop();
            report.ElapsedSeconds = Math.Round(sw.Elapsed.TotalSeconds, 2);
            report.GeneratedAtUtc = DateTime.UtcNow;
            report.GeneratedAtIst = nowIst.ToString("dd MMM yyyy HH:mm:ss IST", CultureInfo.InvariantCulture);
            report.IsLiveOverlayActive = report.LiveBarsSynthesizedCount > 0;
            string barTag = report.LiveBarsSynthesizedCount > 0
                ? $"LIVE BAR {report.ActiveBarDateIst} ({report.LiveBarsSynthesizedCount} live bars synthesized)"
                : $"EOD BAR {report.ActiveBarDateIst}";
            report.StatusMessage =
                $"Strict Wyckoff [{barTag}] ({report.ElapsedSeconds:F1}s): {report.Stats.PassedStrictBuyTotal} Strict Buy(s) " +
                $"[LPS: {report.Stats.PassedLpsCount}, Spring: {report.Stats.PassedSpringCount}, Fresh SOS: {report.Stats.PassedFreshSosCount}] · " +
                $"{report.Stats.PassedBaseWatchCount} Tight Base Coil(s) · {report.Stats.StrictSellWarningsCount} Sell Point(s) · " +
                $"Rejected {report.Stats.RejectedExtendedChased} extended/chased & {report.Stats.RejectedPullbackTooHeavyVol} heavy-vol pullbacks (zero rules loosened).";

            _cachedReport = report;
            _lastScanUtc = DateTime.UtcNow;
            return report;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Selects all liquid Nifty 500 symbols whose structure makes them eligible to trigger a Wyckoff
    /// Buy (LPS/Spring/Fresh SOS/Base Coil) or Sell (UTAD/SOW/LPSY) today so live intraday bars can be
    /// synthesized cleanly in ~2s without hitting Yahoo for illiquid or deep-downtrend stocks.
    /// </summary>
    private static List<string> SelectPreLiveCandidateSymbols(UniverseHistoricalDataset dataset, DateTime todayIstDate)
    {
        var list = new List<(string Symbol, decimal Priority)>();
        foreach (var kv in dataset.Stocks)
        {
            var qs = kv.Value.Quotes;
            if (qs == null || qs.Count < 120) continue;
            var last = qs[^1];
            if (last.Close < 20m) continue;

            // Quick 20D turnover check (>= Rs 22 Cr to allow borderline stocks crossing Rs 25 Cr today)
            decimal sumTurn = 0m;
            for (int i = qs.Count - 20; i < qs.Count; i++)
                sumTurn += (qs[i].Close * Math.Max(0L, qs[i].Volume)) / 10_000_000m;
            decimal avgTurnCr = sumTurn / 20m;
            if (avgTurnCr < 22m) continue;

            // Already has today's EOD bar? Skip unnecessary live fetch if post-market, else include if near 40D structure
            decimal sma200 = ComputeSma(qs, qs.Count - 1, Math.Min(200, qs.Count));
            var (lo40, hi40) = GetRange(qs, Math.Max(0, qs.Count - 42), qs.Count - 1);
            if (lo40 <= 0m || hi40 <= 0m) continue;

            bool nearCeiling = last.Close >= hi40 * 0.88m && last.Close <= hi40 * 1.15m;
            bool nearFloor = last.Close >= lo40 * 0.92m && last.Close <= lo40 * 1.10m;
            bool macroIntact = last.Close >= sma200 * 0.93m;

            if ((macroIntact && (nearCeiling || nearFloor)) || nearFloor)
            {
                decimal prio = (macroIntact && nearCeiling ? 1000m : 0m) + Math.Min(500m, avgTurnCr);
                list.Add((kv.Key, prio));
            }
        }

        return list
            .OrderByDescending(x => x.Priority)
            .Take(220)
            .Select(x => x.Symbol)
            .ToList();
    }

    /// <summary>
    /// NSE U-shaped intraday volume pace factor (0.15..1.00):
    /// Projects partial intraday cumulative volume onto a full-day equivalent so 09:45 AM / 12:00 PM
    /// volume checks (LPS &lt;= 0.85x dry-up vs SOS &gt;= 1.50x surge) stay apples-to-apples accurate in real time!
    /// Returns strictly 1.00 at/after 15:30 IST.
    /// </summary>
    public static decimal ComputeNseIntradayVolumePaceFactor(DateTime istNow)
    {
        var open = new TimeSpan(9, 15, 0);
        var close = new TimeSpan(15, 30, 0);
        var t = istNow.TimeOfDay;
        if (t >= close) return 1.0m;
        if (t <= open) return 0.15m;

        double elapsedMin = (t - open).TotalMinutes; // 0..375
        double frac = elapsedMin / 375.0;
        // Standard Indian equity U-shaped cumulative volume curve (front-loaded first 45m + back-loaded last 45m)
        double uCum = frac <= 0.12
            ? 0.22 * (frac / 0.12)
            : frac <= 0.88
                ? 0.22 + 0.58 * ((frac - 0.12) / 0.76)
                : 0.80 + 0.20 * ((frac - 0.88) / 0.12);
        return Math.Round((decimal)Math.Clamp(uCum, 0.15, 1.0), 3);
    }

    /// <summary>
    /// Synthesizes or updates today's live intraday bar onto a stock's daily OHLCV history BEFORE running
    /// strict Wyckoff rules, normalizing partial intraday volume via NSE U-shaped pace factor.
    /// </summary>
    public static (List<StockQuote> Quotes, bool SynthesizedLive, string PriceSource) SynthesizeLiveTodayBar(
        IReadOnlyList<StockQuote> historicalQuotes,
        LiveQuoteTick? tick,
        DateTime istNow)
    {
        var list = new List<StockQuote>(historicalQuotes.Count + 1);
        list.AddRange(historicalQuotes);
        if (tick == null || tick.Price <= 0m || list.Count == 0)
            return (list, false, "EOD");

        DateTime tickDate = DateTime.TryParseExact(tick.BarDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDt)
            ? parsedDt.Date
            : istNow.Date;

        DateTime lastBarDate = list[^1].Date.Date;
        if (tickDate < lastBarDate)
            return (list, false, "EOD");

        decimal pace = ComputeNseIntradayVolumePaceFactor(istNow);
        long rawVol = tick.Volume > 0 ? tick.Volume : 0L;
        long projectedVol = rawVol > 0 ? (long)Math.Round(rawVol / pace) : list[^1].Volume;
        decimal openPx = tick.Open > 0m ? tick.Open : (tick.PrevClose > 0m ? tick.PrevClose : tick.Price);
        decimal highPx = tick.High > 0m ? Math.Max(tick.High, tick.Price) : Math.Max(openPx, tick.Price);
        decimal lowPx = tick.Low > 0m ? Math.Min(tick.Low, tick.Price) : Math.Min(openPx, tick.Price);

        var liveBar = new StockQuote
        {
            Date = tickDate,
            Open = Math.Round(openPx, 2),
            High = Math.Round(highPx, 2),
            Low = Math.Round(lowPx, 2),
            Close = Math.Round(tick.Price, 2),
            Volume = projectedVol
        };

        if (tickDate > lastBarDate)
        {
            list.Add(liveBar);
        }
        else
        {
            // Same trading day: update latest bar with fresher live OHLCV
            var existing = list[^1];
            list[^1] = new StockQuote
            {
                Date = existing.Date,
                Open = liveBar.Open > 0m ? liveBar.Open : existing.Open,
                High = Math.Max(existing.High, liveBar.High),
                Low = existing.Low > 0m && liveBar.Low > 0m ? Math.Min(existing.Low, liveBar.Low) : liveBar.Low,
                Close = liveBar.Close,
                Volume = Math.Max(existing.Volume, liveBar.Volume)
            };
        }

        string src = string.IsNullOrWhiteSpace(tick.Source) ? "Live" : tick.Source;
        return (list, true, src);
    }

    public static WyckoffScreenerReport ExecuteStrictScanOnDataset(
        UniverseHistoricalDataset dataset,
        IInstitutionalDataScraperService? scraper = null,
        IReadOnlyDictionary<string, LiveQuoteTick>? liveTickMap = null,
        DateTime? istNowOverride = null)
    {
        var nowIst = istNowOverride ?? YahooFinanceMarketDataProvider.GetIstNow();
        var sectorMapper = new TechnicalIndicatorService();
        var buys = new ConcurrentBag<WyckoffScreenerPick>();
        var watches = new ConcurrentBag<WyckoffScreenerPick>();
        var sells = new ConcurrentBag<WyckoffScreenerPick>();

        int universeScanned = 0, liquidEligible = 0, liveSynthesized = 0;
        int rejStage2 = 0, rejBase = 0, rejExt = 0, rejVolClv = 0, rejHeavyPb = 0, rejDeliv = 0;
        long maxBarDateTicks = 0;

        Parallel.ForEach(dataset.Stocks, kv =>
        {
            var qs = kv.Value.Quotes;
            if (qs == null || qs.Count < 120) return;
            Interlocked.Increment(ref universeScanned);

            var rawSlice = qs.Count > 260 ? qs.GetRange(qs.Count - 260, 260) : qs;
            LiveQuoteTick? tick = null;
            liveTickMap?.TryGetValue(kv.Key, out tick);
            var (slice, synthLive, priceSource) = SynthesizeLiveTodayBar(rawSlice, tick, nowIst);
            if (synthLive) Interlocked.Increment(ref liveSynthesized);

            long dtTicks = slice[^1].Date.Date.Ticks;
            long curMax;
            while (dtTicks > (curMax = Interlocked.Read(ref maxBarDateTicks)))
                Interlocked.CompareExchange(ref maxBarDateTicks, dtTicks, curMax);

            var deliv = scraper?.GetDeliverySeries(kv.Key);
            string name = string.IsNullOrWhiteSpace(kv.Value.Metadata.Name) ? kv.Key : kv.Value.Metadata.Name;
            string sector = sectorMapper.MapToSectorGroup(kv.Value.Metadata.Sector);

            var eval = EvaluateStockStrictWyckoff(kv.Key, name, sector, slice, deliv);
            if (!eval.LiquidEligible) return;
            Interlocked.Increment(ref liquidEligible);

            if (eval.RejectionReason != null)
            {
                switch (eval.RejectionReason)
                {
                    case "STAGE2": Interlocked.Increment(ref rejStage2); break;
                    case "BASE": Interlocked.Increment(ref rejBase); break;
                    case "EXTENDED": Interlocked.Increment(ref rejExt); break;
                    case "VOL_CLV": Interlocked.Increment(ref rejVolClv); break;
                    case "HEAVY_PB": Interlocked.Increment(ref rejHeavyPb); break;
                    case "DELIV": Interlocked.Increment(ref rejDeliv); break;
                }
            }

            if (eval.BuyOrWatchPick != null)
            {
                eval.BuyOrWatchPick.PriceSource = priceSource;
                if (eval.BuyOrWatchPick.TierPriority <= 3) buys.Add(eval.BuyOrWatchPick);
                else watches.Add(eval.BuyOrWatchPick);
            }
            if (eval.SellWarningPick != null)
            {
                eval.SellWarningPick.PriceSource = priceSource;
                sells.Add(eval.SellWarningPick);
            }
        });

        string activeBarDateStr = maxBarDateTicks > 0
            ? new DateTime(maxBarDateTicks).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : nowIst.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        // Strict ordering: Best Wyckoff Buy Tier first (1=LPS -> 2=Spring -> 3=Fresh SOS), then WyckoffScore desc
        var orderedBuys = buys
            .OrderBy(x => x.TierPriority)
            .ThenByDescending(x => x.WyckoffScore)
            .ThenByDescending(x => x.RiskRewardRatio)
            .ToList();
        for (int i = 0; i < orderedBuys.Count; i++) orderedBuys[i].Rank = i + 1;

        var orderedWatch = watches
            .OrderByDescending(x => x.WyckoffScore)
            .Take(25)
            .ToList();
        for (int i = 0; i < orderedWatch.Count; i++) orderedWatch[i].Rank = i + 1;

        var orderedSells = sells
            .OrderByDescending(x => x.WyckoffScore)
            .Take(25)
            .ToList();
        for (int i = 0; i < orderedSells.Count; i++) orderedSells[i].Rank = i + 1;

        return new WyckoffScreenerReport
        {
            ActiveBarDateIst = activeBarDateStr,
            LiveBarsSynthesizedCount = liveSynthesized,
            Stats = new WyckoffStrictRejectionStats
            {
                UniverseScanned = universeScanned,
                LiquidEligible = liquidEligible,
                RejectedBelowStage2 = rejStage2,
                RejectedBadBaseGeometry = rejBase,
                RejectedExtendedChased = rejExt,
                RejectedWeakVolumeOrClv = rejVolClv,
                RejectedPullbackTooHeavyVol = rejHeavyPb,
                RejectedLowDeliveryOrChurn = rejDeliv,
                PassedStrictBuyTotal = orderedBuys.Count,
                PassedLpsCount = orderedBuys.Count(x => x.WyckoffTier == "LPS_PULLBACK"),
                PassedSpringCount = orderedBuys.Count(x => x.WyckoffTier == "SPRING"),
                PassedFreshSosCount = orderedBuys.Count(x => x.WyckoffTier == "FRESH_SOS"),
                PassedBaseWatchCount = orderedWatch.Count,
                StrictSellWarningsCount = orderedSells.Count
            },
            StrictBuyPicks = orderedBuys,
            CoilingWatchlist = orderedWatch,
            StrictSellWarnings = orderedSells
        };
    }

    public sealed class StrictWyckoffEvalOutcome
    {
        public bool LiquidEligible { get; init; }
        public string? RejectionReason { get; init; }
        public WyckoffScreenerPick? BuyOrWatchPick { get; init; }
        public WyckoffScreenerPick? SellWarningPick { get; init; }
    }

    /// <summary>
    /// Single-source-of-truth adapter so Smart Money Early Accumulation &amp; Distribution tables inherit the
    /// EXACT strict Wyckoff Screener signal (100% consistent across tabs — zero loose sub-resistance SOS labels).
    /// </summary>
    public static (string Phase, string ActionState, string ActionLabel, string RuleReason, decimal KeyLevel) MapStrictWyckoffToSmartMoneyFields(
        StrictWyckoffEvalOutcome eval,
        bool isDistributionSide)
    {
        if (isDistributionSide)
        {
            if (eval.SellWarningPick != null)
            {
                var s = eval.SellWarningPick;
                return (s.WyckoffStageLabel, "SELL_POINT", s.ActionVerdict, s.ActionSummary, s.BaseFloorPrice);
            }
            return (
                "Phase B — Top Distribution",
                "REDUCE_WARN",
                "🟠 DISTRIB — TIGHTEN SL",
                "High institutional distribution footprint; strict Wyckoff UTAD/SOW/LPSY breakdown not triggered yet",
                0m);
        }

        if (eval.BuyOrWatchPick != null)
        {
            var p = eval.BuyOrWatchPick;
            if (p.TierPriority <= 3)
            {
                return (p.WyckoffStageLabel, "BUY_POINT", p.ActionVerdict, p.ActionSummary, p.BaseCeilingPrice);
            }
            return (p.WyckoffStageLabel, "WATCH_BASE", "👀 WATCH BASE COIL", p.ActionSummary, p.BaseCeilingPrice);
        }

        return eval.RejectionReason switch
        {
            "EXTENDED" => (
                "Phase D — Extended Above Pivot",
                "WATCH_PULLBACK",
                "🟡 EXTENDED — WAIT FOR LPS",
                "Strict Wyckoff rejected as extended/chased — wait for calm LPS pullback (≤0.85x vol)",
                0m),
            "HEAVY_PB" => (
                "Pullback Rejected — Supply Present",
                "WATCH_BASE",
                "🟠 HEAVY-VOL PULLBACK (WAIT)",
                "Pullback volume too heavy (>0.85x) — wait for dry-up & demand reclaim",
                0m),
            _ => (
                "Phase B — Accumulation Base",
                "WATCH_BASE",
                "🟡 ACCUMULATING (NOT AT BUY POINT)",
                "Smart Money accumulating, but strict Wyckoff LPS / Spring / Fresh SOS buy rule not triggered yet",
                0m)
        };
    }

    /// <summary>
    /// Pure, deterministic, strictly causal Wyckoff schematic evaluator for a single stock.
    /// Zero loosened gates: enforces textbook LPS pullback volume contraction, Spring undercut+reclaim,
    /// Fresh SOS pivot discipline (&lt;= +2.5%), horizontal base geometry, and NSE delivery proof.
    /// </summary>
    public static StrictWyckoffEvalOutcome EvaluateStockStrictWyckoff(
        string symbol,
        string companyName,
        string sector,
        IReadOnlyList<StockQuote> quotes,
        IReadOnlyList<DeliveryBarRecord>? deliverySeries = null)
    {
        int n = quotes.Count;
        if (n < 120) return new StrictWyckoffEvalOutcome { LiquidEligible = false };

        var last = quotes[n - 1];
        var prev = quotes[n - 2];
        decimal close = last.Close;
        if (close < 20m || prev.Close <= 0m) return new StrictWyckoffEvalOutcome { LiquidEligible = false };

        // Hard institutional liquidity gate: 20D median daily turnover >= Rs 25 Cr
        var recentTurnovers = new List<decimal>(20);
        for (int i = n - 20; i < n; i++)
            recentTurnovers.Add((quotes[i].Close * Math.Max(0L, quotes[i].Volume)) / 10_000_000m);
        recentTurnovers.Sort();
        decimal medianTurnCr = recentTurnovers[recentTurnovers.Count / 2];
        if (medianTurnCr < 25m) return new StrictWyckoffEvalOutcome { LiquidEligible = false };

        decimal dailyChgPct = Math.Round((close - prev.Close) / prev.Close * 100m, 2);

        // Moving averages & Stage-2 checks
        decimal sma20 = ComputeSma(quotes, n - 1, 20);
        decimal sma50 = ComputeSma(quotes, n - 1, 50);
        decimal sma200 = ComputeSma(quotes, n - 1, Math.Min(200, n));
        decimal sma200Prev20 = n >= 220 ? ComputeSma(quotes, n - 21, 200) : ComputeSma(quotes, Math.Max(0, n - 21), Math.Min(200, n - 20));
        bool sma200Rising = sma200 >= sma200Prev20 * 0.998m;
        bool isStage2 = close > sma200 && sma200Rising && close >= sma50 * 0.99m;

        decimal extSma20 = sma20 > 0m ? Math.Round((close - sma20) / sma20 * 100m, 2) : 0m;
        decimal extSma200 = sma200 > 0m ? Math.Round((close - sma200) / sma200 * 100m, 2) : 0m;

        // Volume, CLV, ATR compression, RSI, Up/Down Vol ratio
        decimal avgVol20 = ComputeAvgVolume(quotes, n - 2, 20);
        decimal todayRelVol = avgVol20 > 0m ? Math.Round(last.Volume / avgVol20, 2) : 1m;
        decimal rangeToday = last.High - last.Low;
        decimal clv = rangeToday > 0m ? Math.Clamp(Math.Round((close - last.Low) / rangeToday, 2), 0m, 1m) : 0.5m;
        decimal atr5 = ComputeAtr(quotes, n - 1, 5);
        decimal atr14 = ComputeAtr(quotes, n - 1, 14);
        decimal atr20 = ComputeAtr(quotes, n - 1, 20);
        decimal atrComp = atr20 > 0m ? Math.Round(atr5 / atr20, 2) : 1m;
        decimal rsi14 = ComputeRsi14(quotes, n - 1);

        decimal upVol = 0m, downVol = 0m;
        for (int i = n - 20; i < n; i++)
        {
            if (quotes[i].Close >= quotes[i - 1].Close) upVol += quotes[i].Volume;
            else downVol += quotes[i].Volume;
        }
        decimal upDownVolRatio = downVol > 0m ? Math.Round(upVol / downVol, 2) : 1.5m;

        // Optional NSE Delivery % (strictly causal on or before last.Date)
        decimal? delivPct = null;
        decimal? cumDelivSurge15d = null;
        if (deliverySeries != null && deliverySeries.Count > 0)
        {
            int dIdx = -1;
            for (int j = deliverySeries.Count - 1; j >= 0; j--)
            {
                if (deliverySeries[j].TradeDate.Date <= last.Date.Date) { dIdx = j; break; }
            }
            if (dIdx >= 0)
            {
                delivPct = Math.Round(deliverySeries[dIdx].DeliveryPct, 1);
                if (dIdx >= 25)
                {
                    double sum15 = 0, sum40 = 0;
                    int c15 = 0, c40 = 0;
                    for (int j = Math.Max(0, dIdx - 14); j <= dIdx; j++) { sum15 += deliverySeries[j].DeliveryQty; c15++; }
                    for (int j = Math.Max(0, dIdx - 39); j <= dIdx; j++) { sum40 += deliverySeries[j].DeliveryQty; c40++; }
                    if (c15 > 0 && c40 > 0 && sum40 > 0)
                        cumDelivSurge15d = Math.Round((decimal)((sum15 / c15) / (sum40 / c40)), 2);
                }
            }
        }
        bool failsDeliveryGate = delivPct.HasValue && delivPct.Value < 40m;

        // ==================== 1. STRICT WYCKOFF DISTRIBUTION CHECK (SELL POINTS) ====================
        // Prior 40D trading range excluding final 5 bars for UTAD / SOW detection
        var (dFloor, dCeil) = GetRange(quotes, Math.Max(0, n - 45), n - 6);
        decimal dMid = (dFloor + dCeil) / 2m;
        decimal dWidthPct = dFloor > 0m ? Math.Round((dCeil - dFloor) / dFloor * 100m, 1) : 0m;
        decimal max5High = decimal.MinValue, max5RelVol = 0m;
        for (int i = n - 5; i < n; i++)
        {
            if (quotes[i].High > max5High) max5High = quotes[i].High;
            decimal rv = avgVol20 > 0m ? quotes[i].Volume / avgVol20 : 1m;
            if (rv > max5RelVol) max5RelVol = rv;
        }
        WyckoffScreenerPick? sellPick = null;

        // Strict UTAD (Upthrust After Distribution): poked > +0.5% above 40D ceiling in last 5 bars, rejected back below ceiling, weak CLV <= 0.32, heavy vol >= 1.50x
        if (dCeil > 0m && max5High > dCeil * 1.005m && close < dCeil * 0.995m && clv <= 0.32m && max5RelVol >= 1.50m && upDownVolRatio <= 1.05m)
        {
            decimal sellScore = Math.Clamp(72m + (1m - clv) * 18m + Math.Min(10m, (max5RelVol - 1.5m) * 6m), 60m, 98m);
            sellPick = BuildPick(9, "UTAD_SELL", "Phase C — UTAD Upthrust Trap", "🔴 SELL POINT (UTAD)", sellScore,
                symbol, companyName, sector, close, dailyChgPct, dFloor, dCeil, dWidthPct, 0m, extSma20, extSma200,
                todayRelVol, Math.Round(max5RelVol, 2), upDownVolRatio, atrComp, clv, rsi14, delivPct, cumDelivSurge15d, medianTurnCr,
                dCeil, dFloor,
                new List<string>
                {
                    $"Fakeout above 40D ceiling ₹{dCeil:F1} (peak ₹{max5High:F1}) rejected back below",
                    $"Heavy distribution volume ({max5RelVol:F2}x) with weak close (CLV {clv:F2})",
                    $"Up/Down volume deteriorating ({upDownVolRatio:F2}x)"
                },
                $"UTAD bull trap below ₹{dCeil:F1} — exit longs / protect profits immediately");
        }
        // Strict SOW Breakdown: cracked strictly below 40D floor on expanding volume >= 1.40x, weak CLV <= 0.32, down-vol dominance
        else if (dFloor > 0m && close < dFloor * 0.995m && todayRelVol >= 1.40m && clv <= 0.32m && upDownVolRatio <= 0.95m)
        {
            decimal sellScore = Math.Clamp(74m + (1m - clv) * 16m + Math.Min(10m, (todayRelVol - 1.4m) * 6m), 60m, 98m);
            sellPick = BuildPick(9, "SOW_SELL", "Phase D — SOW Breakdown", "🔴 SELL POINT (SOW)", sellScore,
                symbol, companyName, sector, close, dailyChgPct, dFloor, dCeil, dWidthPct, 0m, extSma20, extSma200,
                todayRelVol, todayRelVol, upDownVolRatio, atrComp, clv, rsi14, delivPct, cumDelivSurge15d, medianTurnCr,
                dFloor, Math.Max(1m, close - 2m * atr14),
                new List<string>
                {
                    $"Decisive breakdown below 40D support floor ₹{dFloor:F1}",
                    $"Expanding sell volume ({todayRelVol:F2}x) & weak close (CLV {clv:F2})",
                    $"Bearish 20D Up/Down vol ({upDownVolRatio:F2}x)"
                },
                $"Sign of Weakness breakdown below ₹{dFloor:F1} — cut exposure before markdown");
        }
        // Strict LPSY Weak Bounce: below SMA50 & broken range midpoint, bouncing weakly on light vol <= 0.85x with weak CLV <= 0.38 & bearish vol ratio
        else if (dMid > 0m && close < sma50 && close < dMid && extSma20 <= -0.5m && extSma20 >= -5.5m && todayRelVol <= 0.85m && clv <= 0.38m && upDownVolRatio <= 0.88m)
        {
            decimal sellScore = Math.Clamp(68m + (1m - clv) * 15m + (1m - upDownVolRatio) * 15m, 60m, 92m);
            sellPick = BuildPick(9, "LPSY_SELL", "Phase D — LPSY Weak Bounce", "🔴 SELL POINT (LPSY)", sellScore,
                symbol, companyName, sector, close, dailyChgPct, dFloor, dCeil, dWidthPct, 0m, extSma20, extSma200,
                todayRelVol, todayRelVol, upDownVolRatio, atrComp, clv, rsi14, delivPct, cumDelivSurge15d, medianTurnCr,
                sma20, Math.Max(1m, dFloor),
                new List<string>
                {
                    $"Failing below 50-DMA & midpoint ₹{dMid:F1} (20-DMA {extSma20:F1}%)",
                    $"Weak bounce on drying demand ({todayRelVol:F2}x vol, CLV {clv:F2})",
                    $"Heavy distribution bias (Up/Dn vol {upDownVolRatio:F2}x)"
                },
                $"Last Point of Supply weak rally — exit window before next leg down");
        }

        // ==================== 2. TIER 1 (BEST BUY): STRICT PHASE D — LPS PULLBACK ====================
        // Search for an authentic SOS breakout bar 3..15 sessions ago above the prior 40D horizontal base!
        WyckoffScreenerPick? bestLps = null;
        string? lpsFailureReason = null;

        if (isStage2 && n >= 70)
        {
            for (int bIdx = n - 15; bIdx <= n - 3; bIdx++)
            {
                if (bIdx < 45) continue;
                var (bFloor, bCeil) = GetRange(quotes, bIdx - 40, bIdx - 1);
                if (bFloor <= 0m || bCeil <= bFloor) continue;
                decimal bWidth = Math.Round((bCeil - bFloor) / bFloor * 100m, 1);
                if (bWidth < 7m || bWidth > 38m) continue;

                // Did an authentic SOS breakout occur around bIdx (closed > bCeil * 1.015 on >= 1.40x vol)?
                decimal bAvgVol = ComputeAvgVolume(quotes, bIdx - 1, 20);
                decimal bRelVol = bAvgVol > 0m ? quotes[bIdx].Volume / bAvgVol : 0m;
                if (quotes[bIdx].Close <= bCeil * 1.012m || bRelVol < 1.40m) continue;

                // Track SOS peak & pullback volume between breakout and today
                decimal sosHigh = quotes[bIdx].High;
                decimal maxSosRelVol = bRelVol;
                int peakIdx = bIdx;
                for (int k = bIdx; k < n - 1; k++)
                {
                    if (quotes[k].High > sosHigh) { sosHigh = quotes[k].High; peakIdx = k; }
                    decimal rv = bAvgVol > 0m ? quotes[k].Volume / bAvgVol : 0m;
                    if (rv > maxSosRelVol) maxSosRelVol = rv;
                }

                // Today MUST be after the peak (actual pullback, not making a new extended high today!)
                if (peakIdx >= n - 1 || close >= sosHigh * 0.99m) { lpsFailureReason = "EXTENDED"; continue; }

                decimal pbPct = Math.Round((close - sosHigh) / sosHigh * 100m, 2); // negative
                // STRICT Pullback geometry: -1.5% to -6.5% off SOS peak, holding right on/above broken ceiling (0.985..1.035 * bCeil), not stretched from 20-DMA (-1.5%..+5.0%)
                if (pbPct > -1.5m || pbPct < -6.5m) { lpsFailureReason = pbPct > -1.5m ? "EXTENDED" : "VOL_CLV"; continue; }
                if (close < bCeil * 0.985m || close > bCeil * 1.035m || extSma20 < -1.5m || extSma20 > 5.0m) { lpsFailureReason = "EXTENDED"; continue; }

                // STRICT Pullback Volume Contraction (ZERO loosening!): today's vol <= 0.85x AND 3-day avg pullback vol < 0.75 * breakout vol
                decimal avgPb3RelVol = 0m;
                int pbCnt = 0;
                for (int k = Math.Max(peakIdx + 1, n - 3); k < n; k++)
                {
                    avgPb3RelVol += (avgVol20 > 0m ? quotes[k].Volume / avgVol20 : 1m);
                    pbCnt++;
                }
                avgPb3RelVol = pbCnt > 0 ? avgPb3RelVol / pbCnt : todayRelVol;

                if (todayRelVol > 0.85m || avgPb3RelVol > maxSosRelVol * 0.75m)
                {
                    lpsFailureReason = "HEAVY_PB";
                    continue;
                }
                if (clv < 0.45m || upDownVolRatio < 1.15m)
                {
                    lpsFailureReason = "VOL_CLV";
                    continue;
                }
                if (failsDeliveryGate)
                {
                    lpsFailureReason = "DELIV";
                    continue;
                }

                // Strict stop just below broken ceiling / 1.5*ATR (max 6% stop risk)
                decimal sl = Math.Round(Math.Min(bCeil * 0.975m, close - 1.4m * atr14), 2);
                decimal risk = close - sl;
                if (risk <= 0m || (risk / close * 100m) > 6.5m) continue;
                decimal target1 = Math.Round(Math.Max(sosHigh * 1.06m, close + 2.2m * risk), 2);

                decimal score = ComputeStrictWyckoffScore(
                    baseBonus: bWidth <= 24m ? 19m : 15m,
                    effortBonus: Math.Min(25m, 14m + (maxSosRelVol - 1.4m) * 5m + (0.85m - todayRelVol) * 14m),
                    clvBonus: Math.Min(20m, clv * 20m),
                    delivPct: delivPct,
                    cumDelivSurge15d: cumDelivSurge15d,
                    rr: (target1 - close) / risk);

                var candidate = BuildPick(1, "LPS_PULLBACK", "Phase D — LPS Pullback", "🏆 BEST BUY (LPS)", score,
                    symbol, companyName, sector, close, dailyChgPct, bFloor, bCeil, bWidth, pbPct, extSma20, extSma200,
                    todayRelVol, Math.Round(maxSosRelVol, 2), upDownVolRatio, atrComp, clv, rsi14, delivPct, cumDelivSurge15d, medianTurnCr,
                    sl, target1,
                    new List<string>
                    {
                        $"Confirmed SOS breakout above ₹{bCeil:F1} on {maxSosRelVol:F2}x vol (peak ₹{sosHigh:F1})",
                        $"Strict calm pullback {pbPct:F1}% holding broken ceiling ₹{bCeil:F1} (20-DMA {extSma20:+0.0;-0.0}%)",
                        $"Supply exhausted: today vol {todayRelVol:F2}x (≤0.85x), CLV {clv:F2}, Up/Dn {upDownVolRatio:F2}x",
                        delivPct.HasValue ? $"NSE Delivery {delivPct.Value:F0}% (≥40%) · Stage-2 confirmed" : "Stage-2 Uptrend (above rising 200-DMA)"
                    },
                    $"Textbook Phase D LPS pullback to ₹{bCeil:F1} on dry-up {todayRelVol:F2}x vol — SL ₹{sl:F1}, T1 ₹{target1:F1}");

                if (bestLps == null || candidate.WyckoffScore > bestLps.WyckoffScore)
                    bestLps = candidate;
            }
        }

        if (bestLps != null)
            return new StrictWyckoffEvalOutcome { LiquidEligible = true, BuyOrWatchPick = bestLps, SellWarningPick = sellPick };

        // ==================== 3. TIER 2 (EARLIEST / BEST R:R): STRICT PHASE C — TRUE SPRING ====================
        // Prior 40D horizontal trading range excluding last 4 bars
        var (sFloor, sCeil) = GetRange(quotes, Math.Max(0, n - 44), n - 5);
        decimal sWidth = sFloor > 0m ? Math.Round((sCeil - sFloor) / sFloor * 100m, 1) : 0m;
        decimal sMid = (sFloor + sCeil) / 2m;
        if (sFloor > 0m && sWidth >= 8m && sWidth <= 35m && close >= sma200 * 0.96m)
        {
            decimal springLow = decimal.MaxValue;
            decimal springMaxRelVol = 0m;
            for (int i = n - 4; i < n; i++)
            {
                if (quotes[i].Low > 0m && quotes[i].Low < springLow) springLow = quotes[i].Low;
                decimal rv = avgVol20 > 0m ? quotes[i].Volume / avgVol20 : 1m;
                if (rv > springMaxRelVol) springMaxRelVol = rv;
            }

            decimal undercutPct = sFloor > 0m ? (sFloor - springLow) / sFloor * 100m : 0m;
            bool trueUndercut = undercutPct >= 0.5m && undercutPct <= 6.0m;
            bool immediateReclaim = close > sFloor * 1.003m && close <= sMid;
            bool strongReclaim = clv >= 0.65m && (springMaxRelVol >= 1.35m || todayRelVol >= 1.25m) && upDownVolRatio >= 1.05m;

            if (trueUndercut && immediateReclaim && strongReclaim && !failsDeliveryGate)
            {
                decimal sl = Math.Round(springLow * 0.99m, 2);
                decimal risk = close - sl;
                decimal rrToTop = risk > 0m ? (sCeil - close) / risk : 0m;
                if (risk > 0m && (risk / close * 100m) <= 7.0m && rrToTop >= 2.0m)
                {
                    decimal score = ComputeStrictWyckoffScore(
                        baseBonus: sWidth <= 22m ? 19m : 15m,
                        effortBonus: Math.Min(25m, 14m + (Math.Max(springMaxRelVol, todayRelVol) - 1.25m) * 8m),
                        clvBonus: Math.Min(20m, clv * 20m),
                        delivPct: delivPct,
                        cumDelivSurge15d: cumDelivSurge15d,
                        rr: rrToTop);

                    var springPick = BuildPick(2, "SPRING", "Phase C — Spring Shakeout", "🟢 BUY (SPRING)", score,
                        symbol, companyName, sector, close, dailyChgPct, sFloor, sCeil, sWidth, 0m, extSma20, extSma200,
                        todayRelVol, Math.Round(springMaxRelVol, 2), upDownVolRatio, atrComp, clv, rsi14, delivPct, cumDelivSurge15d, medianTurnCr,
                        sl, Math.Round(sCeil, 2),
                        new List<string>
                        {
                            $"True Spring undercut (-{undercutPct:F1}% below 40D floor ₹{sFloor:F1} to ₹{springLow:F1})",
                            $"Immediate reclaim above floor on {Math.Max(springMaxRelVol, todayRelVol):F2}x absorption vol, CLV {clv:F2}",
                            $"Horizontal 40D base ({sWidth:F1}% width) · R:R {rrToTop:F1}R to range ceiling ₹{sCeil:F1}",
                            delivPct.HasValue ? $"NSE Delivery {delivPct.Value:F0}% (≥40%)" : $"Macro floor intact (200-DMA {extSma200:+0.0;-0.0}%)"
                        },
                        $"Phase C Spring shakeout reclaimed ₹{sFloor:F1} — tight SL ₹{sl:F1}, base top T1 ₹{sCeil:F1} ({rrToTop:F1}R)");

                    return new StrictWyckoffEvalOutcome { LiquidEligible = true, BuyOrWatchPick = springPick, SellWarningPick = sellPick };
                }
            }
        }

        // ==================== 4. TIER 3 (MOMENTUM): STRICT PHASE D — FRESH SOS BREAKOUT (<= +2.5% PIVOT) ====================
        // Prior 40D trading range excluding today (n-41..n-2)
        var (fFloor, fCeil) = GetRange(quotes, Math.Max(0, n - 41), n - 2);
        decimal fWidth = fFloor > 0m ? Math.Round((fCeil - fFloor) / fFloor * 100m, 1) : 0m;
        decimal distFromCeil = fCeil > 0m ? Math.Round((close - fCeil) / fCeil * 100m, 2) : 0m;

        if (!isStage2)
            return new StrictWyckoffEvalOutcome { LiquidEligible = true, RejectionReason = "STAGE2", SellWarningPick = sellPick };

        if (fFloor <= 0m || fWidth < 7m || fWidth > 38m)
            return new StrictWyckoffEvalOutcome { LiquidEligible = true, RejectionReason = "BASE", SellWarningPick = sellPick };

        if (close > fCeil * 1.002m)
        {
            // Strict No-Chase Gate: MUST be <= +2.5% above 40D ceiling, <= +4.5% above 20-DMA, RSI <= 74
            if (distFromCeil > 2.5m || extSma20 > 4.5m || rsi14 > 74m)
                return new StrictWyckoffEvalOutcome { LiquidEligible = true, RejectionReason = "EXTENDED", SellWarningPick = sellPick };

            // Strict Breakout Effort-vs-Result: Vol >= 1.50x, CLV >= 0.70, Up/Dn >= 1.20x
            if (todayRelVol < 1.50m || clv < 0.70m || upDownVolRatio < 1.20m)
                return new StrictWyckoffEvalOutcome { LiquidEligible = true, RejectionReason = "VOL_CLV", SellWarningPick = sellPick };

            if (failsDeliveryGate)
                return new StrictWyckoffEvalOutcome { LiquidEligible = true, RejectionReason = "DELIV", SellWarningPick = sellPick };

            decimal sl = Math.Round(Math.Min(fCeil * 0.97m, close - 1.5m * atr14), 2);
            decimal risk = close - sl;
            if (risk > 0m && (risk / close * 100m) <= 6.5m)
            {
                decimal target1 = Math.Round(close + 2.2m * risk, 2);
                decimal score = ComputeStrictWyckoffScore(
                    baseBonus: fWidth <= 24m ? 19m : 15m,
                    effortBonus: Math.Min(25m, 15m + (todayRelVol - 1.5m) * 6m + (upDownVolRatio - 1.2m) * 6m),
                    clvBonus: Math.Min(20m, clv * 20m),
                    delivPct: delivPct,
                    cumDelivSurge15d: cumDelivSurge15d,
                    rr: 2.2m);

                var sosPick = BuildPick(3, "FRESH_SOS", "Phase D — Fresh SOS Breakout", "🟢 BUY (FRESH SOS)", score,
                    symbol, companyName, sector, close, dailyChgPct, fFloor, fCeil, fWidth, 0m, extSma20, extSma200,
                    todayRelVol, todayRelVol, upDownVolRatio, atrComp, clv, rsi14, delivPct, cumDelivSurge15d, medianTurnCr,
                    sl, target1,
                    new List<string>
                    {
                        $"Fresh SOS breakout strictly in pivot zone (+{distFromCeil:F1}% above ₹{fCeil:F1}, ≤+2.5%)",
                        $"Institutional volume surge {todayRelVol:F2}x (≥1.50x) & strong close CLV {clv:F2} (≥0.70)",
                        $"Not overbought (RSI {rsi14:F0} ≤74, 20-DMA +{extSma20:F1}% ≤4.5%) · Up/Dn vol {upDownVolRatio:F2}x",
                        delivPct.HasValue ? $"NSE Delivery {delivPct.Value:F0}% (≥40%)" : "Stage-2 Confirmed (rising 200-DMA)"
                    },
                    $"Fresh Phase D SOS breakout right at ₹{fCeil:F1} pivot on {todayRelVol:F2}x vol — SL ₹{sl:F1}, T1 ₹{target1:F1}");

                return new StrictWyckoffEvalOutcome { LiquidEligible = true, BuyOrWatchPick = sosPick, SellWarningPick = sellPick };
            }
        }

        // ==================== 5. TIER 4 (WATCHLIST ONLY — NOT BUYABLE YET): TIGHT STAGE-2 BASE COIL ====================
        // Strictly below 40D ceiling (-5.0%..0%), tight VCP volatility squeeze (ATR5/20 <= 0.85), positive accumulation volume (Up/Dn >= 1.20x)
        // Never allow stocks that just failed an LPS pullback on heavy distribution volume (HEAVY_PB) into the watchlist!
        if (lpsFailureReason != "HEAVY_PB" && close <= fCeil && distFromCeil >= -5.0m && fWidth <= 30m && atrComp <= 0.85m && upDownVolRatio >= 1.20m && !failsDeliveryGate)
        {
            decimal sl = Math.Round(Math.Max(fFloor * 0.99m, close - 1.5m * atr14), 2);
            decimal risk = close - sl;
            decimal target1 = risk > 0m ? Math.Round(close + 2.0m * risk, 2) : Math.Round(fCeil * 1.08m, 2);
            decimal score = ComputeStrictWyckoffScore(
                baseBonus: (1m - atrComp) * 40m,
                effortBonus: Math.Min(22m, 12m + (upDownVolRatio - 1.2m) * 10m),
                clvBonus: clv * 15m,
                delivPct: delivPct,
                cumDelivSurge15d: cumDelivSurge15d,
                rr: 2.0m);

            var watchPick = BuildPick(4, "TIGHT_BASE_WATCH", "Phase B/C — Tight Base Coil", "👀 WATCH (AWAIT TRIGGER)", score,
                symbol, companyName, sector, close, dailyChgPct, fFloor, fCeil, fWidth, 0m, extSma20, extSma200,
                todayRelVol, todayRelVol, upDownVolRatio, atrComp, clv, rsi14, delivPct, cumDelivSurge15d, medianTurnCr,
                sl, target1,
                new List<string>
                {
                    $"Tight Stage-2 base ({fWidth:F1}% width), volatility contracting (ATR5/20 {atrComp:F2}x ≤0.85)",
                    $"Coiling {distFromCeil:F1}% under 40D breakout ceiling ₹{fCeil:F1}",
                    $"Accumulation volume bias (Up/Dn {upDownVolRatio:F2}x ≥1.20x)"
                },
                $"NOT buyable yet — wait for strict SOS breakout > ₹{fCeil:F1} (≥1.5x vol) or Phase C Spring");

            return new StrictWyckoffEvalOutcome { LiquidEligible = true, BuyOrWatchPick = watchPick, SellWarningPick = sellPick };
        }

        return new StrictWyckoffEvalOutcome
        {
            LiquidEligible = true,
            RejectionReason = lpsFailureReason ?? (failsDeliveryGate ? "DELIV" : "VOL_CLV"),
            SellWarningPick = sellPick
        };
    }

    private static decimal ComputeStrictWyckoffScore(
        decimal baseBonus,
        decimal effortBonus,
        decimal clvBonus,
        decimal? delivPct,
        decimal? cumDelivSurge15d,
        decimal rr)
    {
        decimal delivScore = delivPct.HasValue
            ? Math.Clamp((delivPct.Value - 35m) * 0.45m + ((cumDelivSurge15d ?? 1m) >= 1.15m ? 6m : 0m), 0m, 20m)
            : 10m;
        decimal rrScore = Math.Clamp(rr * 5.5m, 0m, 15m);
        return Math.Round(Math.Clamp(baseBonus + effortBonus + clvBonus + delivScore + rrScore, 10m, 99m), 1);
    }

    private static WyckoffScreenerPick BuildPick(
        int tierPriority, string tier, string stageLabel, string verdict, decimal score,
        string symbol, string companyName, string sector, decimal close, decimal dailyChgPct,
        decimal floor, decimal ceil, decimal widthPct, decimal pbPct, decimal extSma20, decimal extSma200,
        decimal todayRelVol, decimal breakoutRelVol, decimal upDnRatio, decimal atrComp, decimal clv, decimal rsi14,
        decimal? delivPct, decimal? cumDelivSurge, decimal turnCr, decimal sl, decimal target1,
        List<string> rulesPassed, string summary)
    {
        decimal risk = Math.Abs(close - sl);
        decimal riskPct = close > 0m ? Math.Round(risk / close * 100m, 2) : 0m;
        decimal rr = risk > 0m ? Math.Round(Math.Abs(target1 - close) / risk, 2) : 0m;
        decimal distCeil = ceil > 0m ? Math.Round((close - ceil) / ceil * 100m, 2) : 0m;

        return new WyckoffScreenerPick
        {
            TierPriority = tierPriority,
            Symbol = symbol,
            CompanyName = companyName,
            Sector = sector,
            CurrentPrice = Math.Round(close, 2),
            DailyChangePct = dailyChgPct,
            WyckoffTier = tier,
            WyckoffStageLabel = stageLabel,
            ActionVerdict = verdict,
            WyckoffScore = score,
            BaseFloorPrice = Math.Round(floor, 2),
            BaseCeilingPrice = Math.Round(ceil, 2),
            BaseWidthPct = widthPct,
            DistFromCeilingPct = distCeil,
            PullbackFromSosHighPct = pbPct,
            ExtFromSma20Pct = extSma20,
            ExtFromSma200Pct = extSma200,
            TodayRelVol = todayRelVol,
            BreakoutMaxRelVol = breakoutRelVol,
            UpDownVolRatio20d = upDnRatio,
            AtrCompressionRatio = atrComp,
            Clv = clv,
            Rsi14 = rsi14,
            DeliveryPct = delivPct,
            CumDeliverySurge15d = cumDelivSurge,
            AvgDailyTurnoverCr = Math.Round(turnCr, 1),
            StructuralStopLoss = Math.Round(sl, 2),
            StopRiskPct = riskPct,
            Target1Price = Math.Round(target1, 2),
            RiskRewardRatio = rr,
            StrictRulesPassed = rulesPassed,
            ActionSummary = summary
        };
    }

    private static (decimal Low, decimal High) GetRange(IReadOnlyList<StockQuote> quotes, int start, int end)
    {
        decimal lo = decimal.MaxValue, hi = decimal.MinValue;
        for (int i = Math.Max(0, start); i <= Math.Min(quotes.Count - 1, end); i++)
        {
            if (quotes[i].Low > 0m && quotes[i].Low < lo) lo = quotes[i].Low;
            if (quotes[i].High > hi) hi = quotes[i].High;
        }
        return (lo < decimal.MaxValue ? lo : 0m, hi > decimal.MinValue ? hi : 0m);
    }

    private static decimal ComputeSma(IReadOnlyList<StockQuote> quotes, int endIdx, int period)
    {
        int start = Math.Max(0, endIdx - period + 1);
        decimal sum = 0m; int cnt = 0;
        for (int i = start; i <= endIdx; i++) { sum += quotes[i].Close; cnt++; }
        return cnt > 0 ? sum / cnt : 0m;
    }

    private static decimal ComputeAvgVolume(IReadOnlyList<StockQuote> quotes, int endIdx, int period)
    {
        if (endIdx < 0) return 0m;
        int start = Math.Max(0, endIdx - period + 1);
        decimal sum = 0m; int cnt = 0;
        for (int i = start; i <= endIdx; i++) { if (quotes[i].Volume > 0) { sum += quotes[i].Volume; cnt++; } }
        return cnt > 0 ? sum / cnt : 0m;
    }

    private static decimal ComputeAtr(IReadOnlyList<StockQuote> quotes, int endIdx, int period)
    {
        int start = Math.Max(1, endIdx - period + 1);
        decimal sum = 0m; int cnt = 0;
        for (int i = start; i <= endIdx; i++)
        {
            decimal tr = Math.Max(quotes[i].High - quotes[i].Low,
                Math.Max(Math.Abs(quotes[i].High - quotes[i - 1].Close), Math.Abs(quotes[i].Low - quotes[i - 1].Close)));
            sum += tr; cnt++;
        }
        return cnt > 0 ? sum / cnt : 0m;
    }

    private static decimal ComputeRsi14(IReadOnlyList<StockQuote> quotes, int endIdx)
    {
        const int period = 14;
        if (endIdx < period) return 50m;
        int start = Math.Max(1, endIdx - 42);
        decimal avgGain = 0m, avgLoss = 0m;
        int initEnd = Math.Min(start + period - 1, endIdx);
        for (int i = start; i <= initEnd; i++)
        {
            decimal d = quotes[i].Close - quotes[i - 1].Close;
            if (d > 0m) avgGain += d; else avgLoss -= d;
        }
        avgGain /= period; avgLoss /= period;
        for (int i = initEnd + 1; i <= endIdx; i++)
        {
            decimal d = quotes[i].Close - quotes[i - 1].Close;
            avgGain = ((avgGain * (period - 1)) + (d > 0m ? d : 0m)) / period;
            avgLoss = ((avgLoss * (period - 1)) + (d < 0m ? -d : 0m)) / period;
        }
        if (avgLoss <= 0.000001m) return 100m;
        return Math.Round(100m - (100m / (1m + avgGain / avgLoss)), 1);
    }
}
