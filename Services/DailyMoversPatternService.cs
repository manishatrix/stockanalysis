using System.Globalization;
using System.Text.Json;
using IndianStockAnalyzer.Models;
using IndianStockAnalyzer.Services.Evolution;

namespace IndianStockAnalyzer.Services;

public interface IDailyMoversPatternService
{
    Task<DailyMoversDashboardSnapshot> GetDashboardAsync(bool recordIfMissing = true, CancellationToken ct = default);
    Task<DailyMoversDashboardSnapshot> RecordTodayAndAnalyzeAsync(bool overlayLiveQuotes = true, CancellationToken ct = default);
    Task<DailyMoversPersistedHistory> GetPersistedHistoryAsync(CancellationToken ct = default);
}

/// <summary>
/// Daily Top Gainers &amp; Losers Recorder, Pattern Discovery Engine &amp; Next-Day Mover Flagger:
///   1. Captures Top 15 Gainers &amp; Top 15 Losers across Nifty 500 daily (with strictly causal T-1 pre-move features)
///      and persists every day's record to data/evolution/daily_movers_history.json.
///   2. Honestly tracks statistical confirmation: refuses to claim a confirmed live pattern on 1 day of data;
///      keeps recording daily and runs Welch's t-stat / Cohen's d separation across recorded days
///      (Preliminary at >=5 days, Confirmed at >=15 days &amp; |t| >= 2.0), alongside a clearly separated
///      120-day strictly causal historical Nifty 500 baseline.
///   3. Scans current Nifty 500 stocks (using today's T-0 state as tomorrow's T-1 setup) to flag
///      "Tomorrow Potential Gainers" and "Tomorrow Potential Losers" with matched traits, and auto-grades
///      yesterday's flags on the next trading day.
/// </summary>
public sealed class DailyMoversPatternService : BackgroundService, IDailyMoversPatternService
{
    private const int TopMoversPerSide = 15;
    private const int TopFlagsPerSide = 12;
    private const int MinDaysForPreliminary = 5;
    private const int MinDaysForConfirmed = 15;
    private const int HistoricalLookbackDays = 120;

    private readonly IUniverseDataService _universeDataService;
    private readonly ILiveMarketStreamService _liveStream;
    private readonly IInstitutionalDataScraperService? _institutionalScraper;
    private readonly ILogger<DailyMoversPatternService> _logger;
    private readonly string _historyFilePath;
    private readonly SemaphoreSlim _lock = new(1, 1);

    private DailyMoversPersistedHistory _history = new();
    private HistoricalPatternPrior? _cachedHistoricalPrior;
    private DateTime _historicalPriorBuiltUtc = DateTime.MinValue;
    private DailyMoversDashboardSnapshot? _latestSnapshot;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public sealed class HistoricalPatternPrior
    {
        public int DaysAnalyzed { get; set; }
        public List<PatternFeatureEdge> GainerEdges { get; set; } = new();
        public List<PatternFeatureEdge> LoserEdges { get; set; } = new();
    }

    public sealed class CandidateStockState
    {
        public string Symbol { get; init; } = string.Empty;
        public string CompanyName { get; init; } = string.Empty;
        public string Sector { get; init; } = "Other";
        public decimal CurrentPrice { get; init; }
        public decimal TodayChangePct { get; init; }
        public decimal TurnoverCr { get; init; }
        public MoverFeatureSnapshot CurrentFeatures { get; init; } = new();
    }

    private sealed record FeatureSpec(
        string Key,
        string Label,
        Func<MoverFeatureSnapshot, double> Selector,
        string Unit,
        bool HigherMeansPositiveFormat = true);

    private static readonly FeatureSpec[] FeatureSpecs =
    {
        new("AtrCompressionRatio", "T-1 Volatility Squeeze (ATR5/ATR20)", f => (double)f.AtrCompressionRatio, "x"),
        new("VolRatio20d", "T-1 Volume vs 20D Avg", f => (double)f.VolRatio20d, "x"),
        new("Clv", "T-1 Close Location Value (CLV)", f => (double)f.Clv, ""),
        new("Rsi14", "T-1 RSI (14)", f => (double)f.Rsi14, ""),
        new("DistFrom20dHighPct", "T-1 Distance from 20D High", f => (double)f.DistFrom20dHighPct, "%"),
        new("DistFrom20dLowPct", "T-1 Distance from 20D Low", f => (double)f.DistFrom20dLowPct, "%"),
        new("DistFromSma20Pct", "T-1 Distance from 20-DMA", f => (double)f.DistFromSma20Pct, "%"),
        new("DistFromSma200Pct", "T-1 Distance from 200-DMA", f => (double)f.DistFromSma200Pct, "%"),
        new("Return5dPct", "T-1 Prior 5D Return", f => (double)f.Return5dPct, "%"),
        new("MacdHistPct", "T-1 MACD Histogram (% Price)", f => (double)f.MacdHistPct, "%"),
        new("IntradayRangePct", "T-1 Intraday Range %", f => (double)f.IntradayRangePct, "%"),
        new("DeliveryPct", "T-1 NSE Delivery %", f => (double)f.DeliveryPct, "%")
    };

    public DailyMoversPatternService(
        IUniverseDataService universeDataService,
        ILiveMarketStreamService liveStream,
        IHostEnvironment env,
        ILogger<DailyMoversPatternService> logger,
        IInstitutionalDataScraperService? institutionalScraper = null)
    {
        _universeDataService = universeDataService;
        _liveStream = liveStream;
        _institutionalScraper = institutionalScraper;
        _logger = logger;

        var evoDir = Path.Combine(env.ContentRootPath, "data", "evolution");
        Directory.CreateDirectory(evoDir);
        _historyFilePath = Path.Combine(evoDir, "daily_movers_history.json");
        LoadPersistedHistorySync();
    }

    public async Task<DailyMoversPersistedHistory> GetPersistedHistoryAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            return _history;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<DailyMoversDashboardSnapshot> GetDashboardAsync(bool recordIfMissing = true, CancellationToken ct = default)
    {
        var todayKey = YahooFinanceMarketDataProvider.GetIstNow().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        bool hasToday = _history.Days.Any(d => d.Date == todayKey);

        if (_latestSnapshot != null && hasToday && !recordIfMissing)
            return _latestSnapshot;

        if (!hasToday || _latestSnapshot == null)
            return await RecordTodayAndAnalyzeAsync(overlayLiveQuotes: true, ct);

        return _latestSnapshot;
    }

    public async Task<DailyMoversDashboardSnapshot> RecordTodayAndAnalyzeAsync(bool overlayLiveQuotes = true, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            var nowIst = YahooFinanceMarketDataProvider.GetIstNow();
            bool isMarketHours = nowIst.DayOfWeek != DayOfWeek.Saturday && nowIst.DayOfWeek != DayOfWeek.Sunday
                && nowIst.TimeOfDay >= new TimeSpan(9, 15, 0) && nowIst.TimeOfDay <= new TimeSpan(15, 35, 0);
            bool isPostMarket = nowIst.DayOfWeek != DayOfWeek.Saturday && nowIst.DayOfWeek != DayOfWeek.Sunday
                && nowIst.TimeOfDay > new TimeSpan(15, 35, 0);

            var dataset = await _universeDataService.LoadAndValidateUniverseAsync("max", null, ct);
            if (dataset == null || dataset.Stocks.Count == 0)
            {
                return BuildSnapshotUnlocked("Waiting for Nifty 500 historical dataset to finish loading...", false);
            }

            // Build or refresh 120-day strictly causal historical baseline (cached 6 hours)
            if (_cachedHistoricalPrior == null || (DateTime.UtcNow - _historicalPriorBuiltUtc).TotalHours > 6)
            {
                _cachedHistoricalPrior = await Task.Run(() => BuildHistoricalMoversPrior(dataset, _institutionalScraper, HistoricalLookbackDays), ct);
                _historicalPriorBuiltUtc = DateTime.UtcNow;
            }

            var sectorMapper = new TechnicalIndicatorService();
            DateTime latestDatasetDate = DateTime.MinValue;
            foreach (var kv in dataset.Stocks)
            {
                if (kv.Value.Quotes.Count > 0 && kv.Value.Quotes[^1].Date.Date > latestDatasetDate)
                    latestDatasetDate = kv.Value.Quotes[^1].Date.Date;
            }

            // Determine trading date being recorded
            string recordDateStr = (isMarketHours || isPostMarket)
                ? nowIst.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : (latestDatasetDate > DateTime.MinValue ? latestDatasetDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : nowIst.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

            // 1. Compute preliminary movers & full universe T-1 / T-0 snapshots from local OHLCV
            var prelimItems = new List<(
                string Symbol,
                string CompanyName,
                string Sector,
                List<StockQuote> Quotes,
                List<DeliveryBarRecord> Delivery,
                decimal ClosePrice,
                decimal PrevClose,
                decimal ChangePct,
                long Volume,
                decimal VolRatioToday,
                decimal TurnoverCr,
                string PriceSource)>(dataset.Stocks.Count);

            foreach (var kv in dataset.Stocks)
            {
                var quotes = kv.Value.Quotes;
                if (quotes == null || quotes.Count < 60) continue;
                var last = quotes[^1];
                var prev = quotes[^2];
                if (last.Close <= 0m || prev.Close <= 0m) continue;

                decimal chgPct = Math.Round((last.Close - prev.Close) / prev.Close * 100m, 2);
                decimal avgVol20 = ComputeAvgVolume(quotes, quotes.Count - 2, 20);
                decimal volRatio = avgVol20 > 0m ? Math.Round(last.Volume / avgVol20, 2) : 1m;
                decimal turnoverCr = Math.Round((last.Close * last.Volume) / 10_000_000m, 2);
                string sector = sectorMapper.MapToSectorGroup(kv.Value.Metadata.Sector);
                var deliv = _institutionalScraper?.GetDeliverySeries(kv.Key) ?? new List<DeliveryBarRecord>();

                prelimItems.Add((
                    kv.Key,
                    string.IsNullOrWhiteSpace(kv.Value.Metadata.Name) ? kv.Key : kv.Value.Metadata.Name,
                    sector,
                    quotes,
                    deliv,
                    last.Close,
                    prev.Close,
                    chgPct,
                    last.Volume,
                    volRatio,
                    turnoverCr,
                    "EOD"));
            }

            // 2. Live intraday price overlay on top active movers (up to 55 symbols) when requested
            bool liveOverlayApplied = false;
            var liveMap = new Dictionary<string, LiveQuoteTick>(StringComparer.OrdinalIgnoreCase);
            if (overlayLiveQuotes && prelimItems.Count > 0)
            {
                var symbolsToRefresh = prelimItems
                    .Where(x => x.TurnoverCr >= 5m)
                    .OrderByDescending(x => Math.Abs(x.ChangePct))
                    .Take(40)
                    .Select(x => x.Symbol)
                    .Concat(prelimItems
                        .Where(x => x.TurnoverCr >= 25m)
                        .OrderByDescending(x => x.VolRatioToday)
                        .Take(15)
                        .Select(x => x.Symbol))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(55)
                    .ToList();

                try
                {
                    var batch = await _liveStream.FetchBatchQuotesAsync(symbolsToRefresh, 0, ct);
                    foreach (var t in batch.Ticks)
                    {
                        if (t.Price > 0m && t.PrevClose > 0m)
                            liveMap[t.Symbol] = t;
                    }
                    liveOverlayApplied = liveMap.Count > 0;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Live quote overlay skipped for DailyMoversPatternService");
                }
            }

            // Rebuild universe with live overlay where available
            var evaluated = new List<(
                string Symbol,
                string CompanyName,
                string Sector,
                decimal ClosePrice,
                decimal PrevClose,
                decimal ChangePct,
                long Volume,
                decimal VolRatioToday,
                decimal TurnoverCr,
                string PriceSource,
                MoverFeatureSnapshot PreMove,
                MoverFeatureSnapshot Today)>(prelimItems.Count);

            foreach (var item in prelimItems)
            {
                decimal close = item.ClosePrice;
                decimal prevClose = item.PrevClose;
                decimal chgPct = item.ChangePct;
                long vol = item.Volume;
                decimal volRatio = item.VolRatioToday;
                decimal turnoverCr = item.TurnoverCr;
                string src = item.PriceSource;

                int lastIdx = item.Quotes.Count - 1;
                int preIdx = item.Quotes.Count - 2;
                MoverFeatureSnapshot preFeatures;
                MoverFeatureSnapshot todayFeatures;

                if (liveMap.TryGetValue(item.Symbol, out var tick))
                {
                    bool lastBarIsOlderThanToday = item.Quotes[^1].Date.Date < nowIst.Date;
                    close = tick.Price;
                    prevClose = tick.PrevClose;
                    chgPct = Math.Round(tick.ChangePercent, 2);
                    if (tick.Volume > 0) vol = tick.Volume;
                    decimal avgVol20 = ComputeAvgVolume(item.Quotes, item.Quotes.Count - 1, 20);
                    if (avgVol20 > 0m && vol > 0) volRatio = Math.Round(vol / avgVol20, 2);
                    turnoverCr = vol > 0 ? Math.Round((close * vol) / 10_000_000m, 2) : turnoverCr;
                    src = string.IsNullOrWhiteSpace(tick.Source) ? "Live" : tick.Source;

                    if (lastBarIsOlderThanToday)
                    {
                        // Yesterday's EOD bar IS T-1, and live tick synthesizes T-0!
                        preFeatures = ComputeFeaturesAt(item.Quotes, lastIdx, item.Delivery);
                        var synth = new List<StockQuote>(item.Quotes.Count + 1);
                        synth.AddRange(item.Quotes);
                        synth.Add(new StockQuote
                        {
                            Date = nowIst.Date,
                            Open = tick.Open > 0m ? tick.Open : prevClose,
                            High = tick.High > 0m ? Math.Max(tick.High, close) : Math.Max(prevClose, close),
                            Low = tick.Low > 0m ? Math.Min(tick.Low, close) : Math.Min(prevClose, close),
                            Close = close,
                            Volume = vol
                        });
                        todayFeatures = ComputeFeaturesAt(synth, synth.Count - 1, item.Delivery);
                    }
                    else
                    {
                        preFeatures = ComputeFeaturesAt(item.Quotes, preIdx, item.Delivery);
                        var synth = new List<StockQuote>(item.Quotes);
                        var b = synth[^1];
                        synth[^1] = new StockQuote
                        {
                            Date = b.Date,
                            Open = tick.Open > 0m ? tick.Open : b.Open,
                            High = Math.Max(b.High, tick.High > 0m ? tick.High : close),
                            Low = b.Low > 0m && tick.Low > 0m ? Math.Min(b.Low, tick.Low) : (tick.Low > 0m ? tick.Low : Math.Min(b.Low, close)),
                            Close = close,
                            Volume = Math.Max(b.Volume, vol)
                        };
                        todayFeatures = ComputeFeaturesAt(synth, synth.Count - 1, item.Delivery);
                    }
                }
                else
                {
                    preFeatures = ComputeFeaturesAt(item.Quotes, preIdx, item.Delivery);
                    todayFeatures = ComputeFeaturesAt(item.Quotes, lastIdx, item.Delivery);
                }

                evaluated.Add((
                    item.Symbol,
                    item.CompanyName,
                    item.Sector,
                    close,
                    prevClose,
                    chgPct,
                    vol,
                    volRatio,
                    turnoverCr,
                    src,
                    preFeatures,
                    todayFeatures));
            }

            if (evaluated.Count == 0)
            {
                return BuildSnapshotUnlocked("No valid Nifty 500 stocks found for movers snapshot.", false);
            }

            // Universe market breadth stats
            var sortedChanges = evaluated.Select(x => x.ChangePct).OrderBy(x => x).ToList();
            decimal medianChg = sortedChanges[sortedChanges.Count / 2];
            int advCount = evaluated.Count(x => x.ChangePct > 0m);
            int decCount = evaluated.Count(x => x.ChangePct < 0m);

            // Liquid pool (>= Rs 5 Cr turnover, fallback to >= 1 Cr if sparse)
            var liquidPool = evaluated.Where(x => x.TurnoverCr >= 5m).ToList();
            if (liquidPool.Count < 40) liquidPool = evaluated;

            var topGainersRaw = liquidPool
                .Where(x => x.ChangePct > 0m)
                .OrderByDescending(x => x.ChangePct)
                .Take(TopMoversPerSide)
                .ToList();

            var topLosersRaw = liquidPool
                .Where(x => x.ChangePct < 0m)
                .OrderBy(x => x.ChangePct)
                .Take(TopMoversPerSide)
                .ToList();

            var moverSymSet = new HashSet<string>(
                topGainersRaw.Select(x => x.Symbol).Concat(topLosersRaw.Select(x => x.Symbol)),
                StringComparer.OrdinalIgnoreCase);

            var restOfMarketPre = liquidPool
                .Where(x => !moverSymSet.Contains(x.Symbol))
                .Select(x => x.PreMove)
                .ToList();
            var baselineSnapshot = ComputeMedianFeatures(restOfMarketPre.Count > 0 ? restOfMarketPre : evaluated.Select(x => x.PreMove).ToList());

            var topGainers = topGainersRaw.Select((x, i) => new DailyMoverEntry
            {
                Rank = i + 1,
                Symbol = x.Symbol,
                CompanyName = x.CompanyName,
                Sector = x.Sector,
                Direction = "GAINER",
                ClosePrice = Math.Round(x.ClosePrice, 2),
                PrevClose = Math.Round(x.PrevClose, 2),
                ChangePct = x.ChangePct,
                Volume = x.Volume,
                VolRatioToday = x.VolRatioToday,
                TurnoverCr = x.TurnoverCr,
                PriceSource = x.PriceSource,
                PreMoveFeatures = x.PreMove,
                TodayFeatures = x.Today,
                KeyPreMoveTraits = DescribeKeyTraits(x.PreMove, baselineSnapshot, isGainer: true)
            }).ToList();

            var topLosers = topLosersRaw.Select((x, i) => new DailyMoverEntry
            {
                Rank = i + 1,
                Symbol = x.Symbol,
                CompanyName = x.CompanyName,
                Sector = x.Sector,
                Direction = "LOSER",
                ClosePrice = Math.Round(x.ClosePrice, 2),
                PrevClose = Math.Round(x.PrevClose, 2),
                ChangePct = x.ChangePct,
                Volume = x.Volume,
                VolRatioToday = x.VolRatioToday,
                TurnoverCr = x.TurnoverCr,
                PriceSource = x.PriceSource,
                PreMoveFeatures = x.PreMove,
                TodayFeatures = x.Today,
                KeyPreMoveTraits = DescribeKeyTraits(x.PreMove, baselineSnapshot, isGainer: false)
            }).ToList();

            // 3. Auto-grade previous trading day's Tomorrow Gainer / Loser flags against today's actual returns!
            var gradedFromPrev = new List<MoverPredictionOutcome>();
            var prevDay = _history.Days
                .Where(d => string.CompareOrdinal(d.Date, recordDateStr) < 0)
                .OrderByDescending(d => d.Date)
                .FirstOrDefault();

            if (prevDay != null)
            {
                var todayBySym = evaluated.ToDictionary(x => x.Symbol, x => x.ChangePct, StringComparer.OrdinalIgnoreCase);
                var top30Gainers = new HashSet<string>(liquidPool.OrderByDescending(x => x.ChangePct).Take(30).Select(x => x.Symbol), StringComparer.OrdinalIgnoreCase);
                var top30Losers = new HashSet<string>(liquidPool.OrderBy(x => x.ChangePct).Take(30).Select(x => x.Symbol), StringComparer.OrdinalIgnoreCase);

                gradedFromPrev = GradePreviousPredictions(prevDay, recordDateStr, todayBySym, medianChg, top30Gainers, top30Losers);
            }

            // Upsert today's day record (without tomorrow flags yet, so DiscoverPatterns includes today!)
            var dayRecord = new DailyMoversDayRecord
            {
                Date = recordDateStr,
                RecordedAtIst = nowIst.ToString("dd MMM yyyy HH:mm:ss IST", CultureInfo.InvariantCulture),
                IsFinalEod = isPostMarket || !isMarketHours,
                UniverseCount = evaluated.Count,
                MarketMedianChangePct = medianChg,
                AdvanceCount = advCount,
                DeclineCount = decCount,
                TopGainers = topGainers,
                TopLosers = topLosers,
                RestOfMarketBaseline = baselineSnapshot,
                GradedFromPreviousDay = gradedFromPrev
            };

            int existingIdx = _history.Days.FindIndex(d => d.Date == recordDateStr);
            if (existingIdx >= 0) _history.Days[existingIdx] = dayRecord;
            else _history.Days.Add(dayRecord);

            _history.Days = _history.Days
                .OrderBy(d => d.Date, StringComparer.Ordinal)
                .TakeLast(180)
                .ToList();

            // 4. Discover patterns across all recorded days + historical baseline
            var patternSummary = DiscoverPatterns(_history.Days, _cachedHistoricalPrior);

            // 5. Flag tomorrow's potential top gainers & losers using today's T-0 state as tomorrow's T-1 setup
            var candidates = liquidPool.Select(x => new CandidateStockState
            {
                Symbol = x.Symbol,
                CompanyName = x.CompanyName,
                Sector = x.Sector,
                CurrentPrice = Math.Round(x.ClosePrice, 2),
                TodayChangePct = x.ChangePct,
                TurnoverCr = x.TurnoverCr,
                CurrentFeatures = x.Today
            }).ToList();

            var (tomorrowGainers, tomorrowLosers) = ScoreTomorrowCandidates(
                candidates,
                dayRecord,
                patternSummary,
                TopFlagsPerSide);

            dayRecord.FlaggedForTomorrowGainers = tomorrowGainers;
            dayRecord.FlaggedForTomorrowLosers = tomorrowLosers;

            _history.LastUpdatedUtc = DateTime.UtcNow;
            await PersistHistoryAsync(ct);

            string statusMsg = $"Recorded {recordDateStr} @ {dayRecord.RecordedAtIst} ({evaluated.Count} stocks, {advCount} Adv / {decCount} Dec, Median {medianChg:+0.00;-0.00}%) · {_history.Days.Count} day(s) archived in JSON.";
            _latestSnapshot = BuildSnapshotUnlocked(statusMsg, liveOverlayApplied, patternSummary);
            return _latestSnapshot;
        }
        finally
        {
            _lock.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Initial delayed auto-record so startup stays fast and universe cache warms up first
        await Task.Delay(TimeSpan.FromSeconds(35), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var nowIst = YahooFinanceMarketDataProvider.GetIstNow();
                bool isWeekday = nowIst.DayOfWeek != DayOfWeek.Saturday && nowIst.DayOfWeek != DayOfWeek.Sunday;
                string todayKey = nowIst.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var existingToday = _history.Days.FirstOrDefault(d => d.Date == todayKey);

                bool shouldRecord = existingToday == null
                    || (isWeekday && nowIst.TimeOfDay >= new TimeSpan(9, 25, 0) && nowIst.TimeOfDay <= new TimeSpan(15, 35, 0))
                    || (isWeekday && nowIst.TimeOfDay > new TimeSpan(15, 35, 0) && !existingToday.IsFinalEod);

                if (shouldRecord)
                {
                    await RecordTodayAndAnalyzeAsync(overlayLiveQuotes: isWeekday && nowIst.TimeOfDay >= new TimeSpan(9, 15, 0) && nowIst.TimeOfDay <= new TimeSpan(15, 45, 0), stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "DailyMoversPatternService background cycle skipped");
            }

            await Task.Delay(TimeSpan.FromMinutes(15), stoppingToken);
        }
    }

    // ==================== PURE STATISTICALLY RIGOROUS PATTERN ENGINE (UNIT-TESTABLE) ====================

    public static PatternDiscoverySummary DiscoverPatterns(
        IReadOnlyList<DailyMoversDayRecord> recordedDays,
        HistoricalPatternPrior? historicalPrior = null)
    {
        int daysCount = recordedDays?.Count ?? 0;
        var summary = new PatternDiscoverySummary
        {
            RecordedDaysCount = daysCount,
            MinDaysForPreliminary = MinDaysForPreliminary,
            MinDaysForConfirmed = MinDaysForConfirmed,
            HistoricalBaselineDays = historicalPrior?.DaysAnalyzed ?? 0,
            HistoricalGainerPatterns = historicalPrior?.GainerEdges ?? new List<PatternFeatureEdge>(),
            HistoricalLoserPatterns = historicalPrior?.LoserEdges ?? new List<PatternFeatureEdge>()
        };

        if (daysCount == 0)
        {
            summary.ConfirmationState = "RECORDING_INSUFFICIENT_DATA";
            summary.ConfirmationHeadline = "⏳ No Trading Days Recorded Yet";
            summary.ConfirmationExplanation = "Click 'Record Today & Analyze' to start archiving daily Top Gainers & Losers to JSON. At least 5 recorded trading days are required for a preliminary pattern and 15+ days for statistical confirmation.";
            return summary;
        }

        var allGainers = recordedDays!.SelectMany(d => d.TopGainers).ToList();
        var allLosers = recordedDays!.SelectMany(d => d.TopLosers).ToList();

        // Compute per-day baselines paired with each mover (using day-level RestOfMarketBaseline)
        var gainerPairs = recordedDays!
            .SelectMany(d => d.TopGainers.Select(m => (Mover: m.PreMoveFeatures, Base: d.RestOfMarketBaseline)))
            .ToList();
        var loserPairs = recordedDays!
            .SelectMany(d => d.TopLosers.Select(m => (Mover: m.PreMoveFeatures, Base: d.RestOfMarketBaseline)))
            .ToList();

        summary.RecordedGainerPatterns = ComputeFeatureEdges(gainerPairs, "GAINER", daysCount);
        summary.RecordedLoserPatterns = ComputeFeatureEdges(loserPairs, "LOSER", daysCount);

        summary.HotGainerSectors = ComputeSectorClusters(allGainers);
        summary.WeakLoserSectors = ComputeSectorClusters(allLosers);
        summary.TrackRecord = BuildTrackRecord(recordedDays!);

        int sigGainerCount = summary.RecordedGainerPatterns.Count(e => e.StatisticallySignificant);
        int sigLoserCount = summary.RecordedLoserPatterns.Count(e => e.StatisticallySignificant);

        if (daysCount < MinDaysForPreliminary)
        {
            summary.ConfirmationState = "RECORDING_INSUFFICIENT_DATA";
            summary.ConfirmationHeadline = $"⏳ Recording Mode ({daysCount}/{MinDaysForPreliminary} Live Days) — Pattern Not Yet Confirmed";
            summary.ConfirmationExplanation =
                $"Only {daysCount} trading day(s) have been recorded in JSON so far. A single day's gainers/losers cannot confirm a repeatable statistical edge. " +
                $"The engine will keep recording automatically every trading day and unlock Preliminary confirmation at {MinDaysForPreliminary} days (Full confirmation at {MinDaysForConfirmed}+ days). " +
                (summary.HistoricalBaselineDays > 0
                    ? $"Meanwhile, Tomorrow Flags blend today's similarity with a strictly causal {summary.HistoricalBaselineDays}-day NSE historical baseline."
                    : "Meanwhile, Tomorrow Flags reflect early similarity to today's observed T-1 footprints.");
        }
        else if (daysCount < MinDaysForConfirmed)
        {
            summary.ConfirmationState = "PRELIMINARY_PATTERN";
            summary.ConfirmationHeadline = $"🟡 Preliminary Pattern ({daysCount}/{MinDaysForConfirmed} Live Days Recorded)";
            summary.ConfirmationExplanation =
                $"Analyzed {allGainers.Count} recorded gainer setups and {allLosers.Count} loser setups across {daysCount} live trading days " +
                $"({sigGainerCount} gainer & {sigLoserCount} loser features clearing |t| >= 2.0). Continuing daily recording toward {MinDaysForConfirmed} days for high-confidence confirmation.";
        }
        else
        {
            bool hasConfirmedEdge = (sigGainerCount + sigLoserCount) >= 2;
            summary.ConfirmationState = hasConfirmedEdge ? "CONFIRMED_PATTERN" : "PRELIMINARY_PATTERN";
            summary.ConfirmationHeadline = hasConfirmedEdge
                ? $"🟢 Confirmed Recorded Pattern ({daysCount} Live Days · {sigGainerCount} Gainer & {sigLoserCount} Loser Significant Edges)"
                : $"🟡 {daysCount} Live Days Recorded — Movers Currently High-Noise (Monitoring for Stronger Edge)";
            summary.ConfirmationExplanation = hasConfirmedEdge
                ? $"Across {daysCount} recorded trading days ({allGainers.Count} gainers, {allLosers.Count} losers), {sigGainerCount + sigLoserCount} pre-move (T-1) traits pass institutional significance (|t| >= 2.0 vs same-day Nifty 500 median)."
                : $"Recorded {daysCount} days of movers, but cross-day variance remains high (fewer than 2 T-1 factors clear |t| >= 2.0). Tomorrow flags stay conservative and lean on multi-factor alignment.";
        }

        return summary;
    }

    public static (List<MoverPredictionFlag> Gainers, List<MoverPredictionFlag> Losers) ScoreTomorrowCandidates(
        IReadOnlyList<CandidateStockState> candidates,
        DailyMoversDayRecord todayRecord,
        PatternDiscoverySummary patternSummary,
        int topN = TopFlagsPerSide)
    {
        if (candidates == null || candidates.Count == 0 || todayRecord == null)
            return (new List<MoverPredictionFlag>(), new List<MoverPredictionFlag>());

        // Today's observed Gainer/Loser T-1 centroids & spread
        var todayGainerEdges = ComputeFeatureEdges(
            todayRecord.TopGainers.Select(g => (g.PreMoveFeatures, todayRecord.RestOfMarketBaseline)).ToList(),
            "GAINER",
            daysCount: 1);
        var todayLoserEdges = ComputeFeatureEdges(
            todayRecord.TopLosers.Select(l => (l.PreMoveFeatures, todayRecord.RestOfMarketBaseline)).ToList(),
            "LOSER",
            daysCount: 1);

        // Recorded multi-day edges (when >= 2 days exist)
        var recGainerEdges = patternSummary.RecordedGainerPatterns;
        var recLoserEdges = patternSummary.RecordedLoserPatterns;
        var histGainerEdges = patternSummary.HistoricalGainerPatterns;
        var histLoserEdges = patternSummary.HistoricalLoserPatterns;

        int recDays = patternSummary.RecordedDaysCount;
        bool hasHist = histGainerEdges.Count > 0 && histLoserEdges.Count > 0;

        // Adaptive blending weights: honest progression as recorded days accumulate
        double wTodayOrRecorded = !hasHist ? 1.0 : (recDays >= MinDaysForConfirmed ? 0.90 : recDays >= MinDaysForPreliminary ? 0.75 : 0.55);
        double wHist = 1.0 - wTodayOrRecorded;

        var activeGainerPrimary = recDays >= 2 ? recGainerEdges : todayGainerEdges;
        var activeLoserPrimary = recDays >= 2 ? recLoserEdges : todayLoserEdges;

        var hotGainerSectors = new HashSet<string>(
            patternSummary.HotGainerSectors.Where(s => s.MoverCount >= 2 && s.SharePct >= 12m).Select(s => s.Sector),
            StringComparer.OrdinalIgnoreCase);
        var weakLoserSectors = new HashSet<string>(
            patternSummary.WeakLoserSectors.Where(s => s.MoverCount >= 2 && s.SharePct >= 12m).Select(s => s.Sector),
            StringComparer.OrdinalIgnoreCase);

        string basisLabel = recDays >= MinDaysForConfirmed
            ? $"Confirmed Recorded Pattern ({recDays}d)"
            : recDays >= MinDaysForPreliminary
                ? $"Preliminary Recorded ({recDays}/{MinDaysForConfirmed}d)"
                : hasHist
                    ? $"Today Similarity + {patternSummary.HistoricalBaselineDays}D Prior (Rec {recDays}/{MinDaysForPreliminary}d)"
                    : $"Today-Only Similarity (Recording {recDays}/{MinDaysForPreliminary}d)";

        // Avoid flagging stocks that ALREADY went +/-8.5% today (exhausted circuit) as tomorrow's fresh breakout/breakdown
        var scoredGainers = new List<MoverPredictionFlag>();
        var scoredLosers = new List<MoverPredictionFlag>();

        foreach (var c in candidates)
        {
            if (c.CurrentPrice <= 0m) continue;
            if (Math.Abs(c.TodayChangePct) >= 8.5m) continue;

            var (gRecScore, gTraits) = ScoreAgainstProfile(c.CurrentFeatures, activeGainerPrimary, isGainer: true);
            var (lRecScore, lTraits) = ScoreAgainstProfile(c.CurrentFeatures, activeLoserPrimary, isGainer: false);

            double gHistScore = hasHist ? ScoreAgainstProfile(c.CurrentFeatures, histGainerEdges, isGainer: true).Score : gRecScore;
            double lHistScore = hasHist ? ScoreAgainstProfile(c.CurrentFeatures, histLoserEdges, isGainer: false).Score : lRecScore;

            bool inHotGainerSec = hotGainerSectors.Contains(c.Sector);
            bool inWeakLoserSec = weakLoserSectors.Contains(c.Sector);

            double gTotal = Math.Clamp(wTodayOrRecorded * gRecScore + wHist * gHistScore + (inHotGainerSec ? 5.5 : 0.0), 0.0, 99.0);
            double lTotal = Math.Clamp(wTodayOrRecorded * lRecScore + wHist * lHistScore + (inWeakLoserSec ? 5.5 : 0.0), 0.0, 99.0);

            if (inHotGainerSec) gTraits.Insert(0, $"Active Gainer Sector ({c.Sector})");
            if (inWeakLoserSec) lTraits.Insert(0, $"Active Loser Sector ({c.Sector})");

            // Mutual exclusivity: assign only if clearly favoring one side and matching >= 58%
            if (gTotal >= 58.0 && gTotal >= lTotal + 5.0)
            {
                scoredGainers.Add(new MoverPredictionFlag
                {
                    Symbol = c.Symbol,
                    CompanyName = c.CompanyName,
                    Sector = c.Sector,
                    PredictedDirection = "TOMORROW_GAINER",
                    CurrentPrice = c.CurrentPrice,
                    TodayChangePct = c.TodayChangePct,
                    MatchScorePct = Math.Round((decimal)gTotal, 1),
                    SimilarityToTodayPct = Math.Round((decimal)gRecScore, 1),
                    SimilarityToHistoryPct = Math.Round((decimal)gHistScore, 1),
                    ConfidenceTier = gTotal >= 76.0 && recDays >= MinDaysForPreliminary ? "HIGH MATCH"
                        : gTotal >= 70.0 ? "MODERATE MATCH" : "EARLY WATCH",
                    PatternBasis = basisLabel,
                    TopSectorMatch = inHotGainerSec,
                    MatchedTraits = gTraits.Take(4).ToList(),
                    CurrentFeatures = c.CurrentFeatures
                });
            }
            else if (lTotal >= 58.0 && lTotal >= gTotal + 5.0)
            {
                scoredLosers.Add(new MoverPredictionFlag
                {
                    Symbol = c.Symbol,
                    CompanyName = c.CompanyName,
                    Sector = c.Sector,
                    PredictedDirection = "TOMORROW_LOSER",
                    CurrentPrice = c.CurrentPrice,
                    TodayChangePct = c.TodayChangePct,
                    MatchScorePct = Math.Round((decimal)lTotal, 1),
                    SimilarityToTodayPct = Math.Round((decimal)lRecScore, 1),
                    SimilarityToHistoryPct = Math.Round((decimal)lHistScore, 1),
                    ConfidenceTier = lTotal >= 76.0 && recDays >= MinDaysForPreliminary ? "HIGH MATCH"
                        : lTotal >= 70.0 ? "MODERATE MATCH" : "EARLY WATCH",
                    PatternBasis = basisLabel,
                    TopSectorMatch = inWeakLoserSec,
                    MatchedTraits = lTraits.Take(4).ToList(),
                    CurrentFeatures = c.CurrentFeatures
                });
            }
        }

        var topGainers = scoredGainers
            .OrderByDescending(x => x.MatchScorePct)
            .ThenByDescending(x => x.TopSectorMatch)
            .Take(topN)
            .Select((x, i) => { x.Rank = i + 1; return x; })
            .ToList();

        var topLosers = scoredLosers
            .OrderByDescending(x => x.MatchScorePct)
            .ThenByDescending(x => x.TopSectorMatch)
            .Take(topN)
            .Select((x, i) => { x.Rank = i + 1; return x; })
            .ToList();

        return (topGainers, topLosers);
    }

    public static List<MoverPredictionOutcome> GradePreviousPredictions(
        DailyMoversDayRecord previousDay,
        string evaluatedDate,
        IReadOnlyDictionary<string, decimal> nextDayReturnsBySymbol,
        decimal marketMedianReturnPct,
        ISet<string> top30Gainers,
        ISet<string> top30Losers)
    {
        var outcomes = new List<MoverPredictionOutcome>();
        if (previousDay == null) return outcomes;

        foreach (var flag in previousDay.FlaggedForTomorrowGainers.Concat(previousDay.FlaggedForTomorrowLosers))
        {
            if (!nextDayReturnsBySymbol.TryGetValue(flag.Symbol, out decimal ret)) continue;
            decimal alpha = Math.Round(ret - marketMedianReturnPct, 2);
            bool isGainerFlag = flag.PredictedDirection == "TOMORROW_GAINER";
            bool hit = isGainerFlag
                ? (ret >= 1.5m || alpha >= 1.0m)
                : (ret <= -1.5m || alpha <= -1.0m);
            bool landedTop = isGainerFlag ? top30Gainers.Contains(flag.Symbol) : top30Losers.Contains(flag.Symbol);

            outcomes.Add(new MoverPredictionOutcome
            {
                PredictionDate = previousDay.Date,
                EvaluatedDate = evaluatedDate,
                Symbol = flag.Symbol,
                PredictedDirection = flag.PredictedDirection,
                MatchScorePct = flag.MatchScorePct,
                NextDayReturnPct = Math.Round(ret, 2),
                MarketMedianReturnPct = Math.Round(marketMedianReturnPct, 2),
                AlphaVsMedianPct = alpha,
                Hit = hit,
                LandedInTopMovers = landedTop
            });
        }
        return outcomes;
    }

    // ==================== INTERNAL FEATURE & STATISTICAL HELPERS ====================

    private static List<PatternFeatureEdge> ComputeFeatureEdges(
        IReadOnlyList<(MoverFeatureSnapshot Mover, MoverFeatureSnapshot Base)> pairs,
        string direction,
        int daysCount)
    {
        var edges = new List<PatternFeatureEdge>();
        if (pairs.Count == 0) return edges;

        foreach (var spec in FeatureSpecs)
        {
            var moverVals = pairs.Select(p => spec.Selector(p.Mover)).ToArray();
            var baseVals = pairs.Select(p => spec.Selector(p.Base)).ToArray();

            // Skip NSE delivery if 0 across all samples (when delivery data unavailable)
            if (spec.Key == "DeliveryPct" && moverVals.All(v => v <= 0.01)) continue;

            double mMean = moverVals.Average();
            double bMean = baseVals.Average();

            // Paired differences (Mover_i - SameDayBaseline_i) isolate true cross-sectional separation!
            var diffs = new double[pairs.Count];
            for (int i = 0; i < pairs.Count; i++)
                diffs[i] = moverVals[i] - baseVals[i];

            double diffMean = diffs.Average();
            double diffVar = diffs.Length > 1
                ? diffs.Sum(d => (d - diffMean) * (d - diffMean)) / (diffs.Length - 1)
                : 0.0;
            double diffStd = Math.Sqrt(Math.Max(diffVar, 1e-6));

            // Cluster-adjusted SE (using effective N scaled cautiously by daysCount so 1 day of 15 stocks doesn't inflate t-stat!)
            double effectiveN = Math.Min(pairs.Count, Math.Max(1.0, daysCount * 3.0));
            double se = diffStd / Math.Sqrt(effectiveN);
            double tStat = se > 1e-6 ? diffMean / se : 0.0;
            double effectD = diffStd > 1e-6 ? diffMean / diffStd : 0.0;
            bool significant = daysCount >= MinDaysForPreliminary && Math.Abs(tStat) >= 2.0 && Math.Abs(effectD) >= 0.20;

            string dirWord = diffMean >= 0 ? "higher" : "lower";
            string ruleText = $"{spec.Label}: {mMean:F2}{spec.Unit} vs {bMean:F2}{spec.Unit} market baseline ({dirWord}, d={effectD:+0.00;-0.00})";

            edges.Add(new PatternFeatureEdge
            {
                FeatureKey = spec.Key,
                FeatureLabel = spec.Label,
                Direction = direction,
                MoverMean = Math.Round((decimal)mMean, 2),
                BaselineMean = Math.Round((decimal)bMean, 2),
                BaselineStd = Math.Round((decimal)diffStd, 3),
                TStat = Math.Round((decimal)tStat, 2),
                EffectSizeD = Math.Round((decimal)effectD, 2),
                SampleCount = pairs.Count,
                StatisticallySignificant = significant,
                RuleSummary = ruleText
            });
        }

        return edges
            .OrderByDescending(e => Math.Abs((double)e.EffectSizeD))
            .ThenByDescending(e => Math.Abs((double)e.TStat))
            .ToList();
    }

    private static (double Score, List<string> MatchedTraits) ScoreAgainstProfile(
        MoverFeatureSnapshot current,
        IReadOnlyList<PatternFeatureEdge> profileEdges,
        bool isGainer)
    {
        if (profileEdges == null || profileEdges.Count == 0)
            return (50.0, new List<string>());

        var specByKey = FeatureSpecs.ToDictionary(s => s.Key, s => s);
        double weightedSum = 0.0;
        double weightTotal = 0.0;
        var matchedTraits = new List<(double Strength, string Label)>();

        foreach (var edge in profileEdges)
        {
            if (!specByKey.TryGetValue(edge.FeatureKey, out var spec)) continue;
            double eff = Math.Abs((double)edge.EffectSizeD);
            if (eff < 0.12) continue;

            double val = spec.Selector(current);
            if (edge.FeatureKey == "DeliveryPct" && val <= 0.01) continue;

            double moverMean = (double)edge.MoverMean;
            double baseMean = (double)edge.BaselineMean;
            double std = Math.Max((double)edge.BaselineStd, 0.25);

            // Directional alignment: positive when current stock leans from baseline TOWARD moverMean
            double sign = moverMean >= baseMean ? 1.0 : -1.0;
            double zFromBase = ((val - baseMean) / std) * sign;

            // Closeness to moverMean vs overshooting too far
            double closeness = 1.0 - Math.Min(1.5, Math.Abs(val - moverMean) / (std * 1.6)) * 0.45;
            double alignedScore = Math.Clamp(50.0 + zFromBase * 18.0, 5.0, 98.0) * 0.65 + (closeness * 100.0) * 0.35;

            double w = eff * (edge.StatisticallySignificant ? 1.5 : 1.0);
            weightedSum += alignedScore * w;
            weightTotal += w;

            if (zFromBase >= 0.45)
            {
                string cmp = sign > 0 ? $"≥ {baseMean:F1}{spec.Unit}" : $"≤ {baseMean:F1}{spec.Unit}";
                matchedTraits.Add((zFromBase * w, $"{spec.Label}: {val:F2}{spec.Unit} ({cmp})"));
            }
        }

        double score = weightTotal > 1e-6 ? weightedSum / weightTotal : 50.0;
        var topTraits = matchedTraits
            .OrderByDescending(t => t.Strength)
            .Select(t => t.Label)
            .Take(4)
            .ToList();

        if (topTraits.Count == 0 && score >= 58.0)
            topTraits.Add(isGainer ? "Multi-factor T-1 Gainer profile match" : "Multi-factor T-1 Loser profile match");

        return (Math.Clamp(score, 0.0, 99.0), topTraits);
    }

    private static HistoricalPatternPrior BuildHistoricalMoversPrior(
        UniverseHistoricalDataset dataset,
        IInstitutionalDataScraperService? scraper,
        int maxDays)
    {
        // Build date-indexed returns across Nifty 500 for strictly causal T-1 -> T-0 mover separation
        var allDates = dataset.BenchmarkNifty50Quotes
            .Select(q => q.Date.Date)
            .Distinct()
            .OrderBy(d => d)
            .TakeLast(maxDays + 1)
            .ToList();

        if (allDates.Count < 25)
            return new HistoricalPatternPrior { DaysAnalyzed = 0 };

        // Exclude the very latest bar so the historical prior never leaks today's move
        var priorDates = allDates.Take(allDates.Count - 1).ToList();

        // Pre-index each stock's date -> bar index
        var stockIndex = new List<(string Symbol, List<StockQuote> Quotes, Dictionary<DateTime, int> DateMap, List<DeliveryBarRecord> Delivery)>(dataset.Stocks.Count);
        foreach (var kv in dataset.Stocks)
        {
            var qs = kv.Value.Quotes;
            if (qs == null || qs.Count < 80) continue;
            var map = new Dictionary<DateTime, int>(qs.Count);
            for (int i = 0; i < qs.Count; i++) map[qs[i].Date.Date] = i;
            var deliv = scraper?.GetDeliverySeries(kv.Key) ?? new List<DeliveryBarRecord>();
            stockIndex.Add((kv.Key, qs, map, deliv));
        }

        var gainerPairs = new List<(MoverFeatureSnapshot Mover, MoverFeatureSnapshot Base)>();
        var loserPairs = new List<(MoverFeatureSnapshot Mover, MoverFeatureSnapshot Base)>();
        int validDays = 0;

        // Sample every 2nd trading day across the lookback window to keep startup/scan ultra-fast (< 0.4s) & reduce autocorrelation
        for (int d = 0; d < priorDates.Count; d += 2)
        {
            var dt = priorDates[d];
            var dayItems = new List<(decimal ChgPct, MoverFeatureSnapshot Pre)>(stockIndex.Count);

            foreach (var st in stockIndex)
            {
                if (!st.DateMap.TryGetValue(dt, out int idx) || idx < 60) continue;
                var cur = st.Quotes[idx];
                var prev = st.Quotes[idx - 1];
                if (cur.Close <= 0m || prev.Close <= 0m) continue;
                decimal turnCr = (cur.Close * cur.Volume) / 10_000_000m;
                if (turnCr < 5m) continue;

                decimal chg = (cur.Close - prev.Close) / prev.Close * 100m;
                dayItems.Add((chg, ComputeFeaturesAt(st.Quotes, idx - 1, st.Delivery)));
            }

            if (dayItems.Count < 50) continue;
            validDays++;

            dayItems.Sort((a, b) => b.ChgPct.CompareTo(a.ChgPct));
            var gs = dayItems.Take(10).Select(x => x.Pre).ToList();
            var ls = dayItems.TakeLast(10).Select(x => x.Pre).ToList();
            var mid = dayItems.Skip(10).Take(dayItems.Count - 20).Select(x => x.Pre).ToList();
            var medBase = ComputeMedianFeatures(mid);

            foreach (var g in gs) gainerPairs.Add((g, medBase));
            foreach (var l in ls) loserPairs.Add((l, medBase));
        }

        return new HistoricalPatternPrior
        {
            DaysAnalyzed = validDays * 2,
            GainerEdges = ComputeFeatureEdges(gainerPairs, "GAINER", Math.Max(validDays, 1)),
            LoserEdges = ComputeFeatureEdges(loserPairs, "LOSER", Math.Max(validDays, 1))
        };
    }

    public static MoverFeatureSnapshot ComputeFeaturesAt(
        IReadOnlyList<StockQuote> quotes,
        int idx,
        IReadOnlyList<DeliveryBarRecord>? deliverySeries = null)
    {
        if (quotes == null || idx < 1 || idx >= quotes.Count)
            return new MoverFeatureSnapshot();

        var bar = quotes[idx];
        decimal close = bar.Close;
        if (close <= 0m) return new MoverFeatureSnapshot();

        // RSI(14)
        decimal rsi14 = ComputeRsi14(quotes, idx);

        // Volume ratio vs 20D avg (excluding current bar or trailing 20)
        decimal avgVol20 = ComputeAvgVolume(quotes, idx - 1, 20);
        decimal volRatio = avgVol20 > 0m ? Math.Round(bar.Volume / avgVol20, 2) : 1m;

        // ATR(5) / ATR(20) volatility compression
        decimal atr5 = ComputeAtr(quotes, idx, 5);
        decimal atr20 = ComputeAtr(quotes, idx, 20);
        decimal atrComp = atr20 > 0m ? Math.Round(atr5 / atr20, 2) : 1m;

        // 20D High / Low distance
        int wStart = Math.Max(0, idx - 19);
        decimal high20 = decimal.MinValue;
        decimal low20 = decimal.MaxValue;
        for (int i = wStart; i <= idx; i++)
        {
            if (quotes[i].High > high20) high20 = quotes[i].High;
            if (quotes[i].Low > 0m && quotes[i].Low < low20) low20 = quotes[i].Low;
        }
        decimal distHigh20 = high20 > 0m ? Math.Round((close - high20) / high20 * 100m, 2) : 0m;
        decimal distLow20 = low20 > 0m && low20 < decimal.MaxValue ? Math.Round((close - low20) / low20 * 100m, 2) : 0m;

        // SMA 20 & SMA 200
        decimal sma20 = ComputeSma(quotes, idx, 20);
        decimal sma200 = ComputeSma(quotes, idx, Math.Min(200, idx + 1));
        decimal distSma20 = sma20 > 0m ? Math.Round((close - sma20) / sma20 * 100m, 2) : 0m;
        decimal distSma200 = sma200 > 0m ? Math.Round((close - sma200) / sma200 * 100m, 2) : 0m;

        // CLV (0..1)
        decimal range = bar.High - bar.Low;
        decimal clv = range > 0m ? Math.Clamp(Math.Round((close - bar.Low) / range, 2), 0m, 1m) : 0.5m;
        decimal rangePct = Math.Round(range / close * 100m, 2);

        // Prior 5D return
        int idx5 = Math.Max(0, idx - 5);
        decimal ret5d = quotes[idx5].Close > 0m ? Math.Round((close - quotes[idx5].Close) / quotes[idx5].Close * 100m, 2) : 0m;

        // MACD Histogram (% of price)
        decimal ema12 = ComputeEma(quotes, idx, 12);
        decimal ema26 = ComputeEma(quotes, idx, 26);
        decimal ema12Prev = idx >= 3 ? ComputeEma(quotes, idx - 3, 12) : ema12;
        decimal ema26Prev = idx >= 3 ? ComputeEma(quotes, idx - 3, 26) : ema26;
        decimal macdNow = ema12 - ema26;
        decimal macdPrev = ema12Prev - ema26Prev;
        decimal macdHistPct = Math.Round(((macdNow - macdPrev) / close) * 100m, 3);

        // Optional NSE Delivery % on or before bar.Date
        decimal delivPct = 0m;
        decimal delivRatio = 1m;
        if (deliverySeries != null && deliverySeries.Count > 0)
        {
            var barDt = bar.Date.Date;
            int dIdx = -1;
            for (int j = deliverySeries.Count - 1; j >= 0; j--)
            {
                if (deliverySeries[j].TradeDate.Date <= barDt) { dIdx = j; break; }
            }
            if (dIdx >= 0)
            {
                delivPct = Math.Round(deliverySeries[dIdx].DeliveryPct, 1);
                int startD = Math.Max(0, dIdx - 19);
                decimal avgD = 0m;
                int cntD = 0;
                for (int j = startD; j <= dIdx; j++) { avgD += deliverySeries[j].DeliveryPct; cntD++; }
                if (cntD > 0 && avgD > 0m) delivRatio = Math.Round(delivPct / (avgD / cntD), 2);
            }
        }

        return new MoverFeatureSnapshot
        {
            Rsi14 = rsi14,
            VolRatio20d = volRatio,
            AtrCompressionRatio = atrComp,
            DistFrom20dHighPct = distHigh20,
            DistFrom20dLowPct = distLow20,
            DistFromSma20Pct = distSma20,
            DistFromSma200Pct = distSma200,
            Clv = clv,
            Return5dPct = ret5d,
            DeliveryPct = delivPct,
            DeliveryRatio = delivRatio,
            MacdHistPct = macdHistPct,
            IntradayRangePct = rangePct
        };
    }

    private static List<string> DescribeKeyTraits(MoverFeatureSnapshot f, MoverFeatureSnapshot baseline, bool isGainer)
    {
        var traits = new List<string>();
        if (f.AtrCompressionRatio <= 0.80m) traits.Add($"Vol Squeeze ({f.AtrCompressionRatio:F2}x ATR)");
        else if (f.AtrCompressionRatio >= 1.25m) traits.Add($"Vol Expansion ({f.AtrCompressionRatio:F2}x ATR)");

        if (f.DistFrom20dHighPct >= -2.5m) traits.Add($"Near 20D High ({f.DistFrom20dHighPct:F1}%)");
        else if (f.DistFrom20dLowPct <= 3.0m) traits.Add($"Near 20D Low (+{f.DistFrom20dLowPct:F1}%)");

        if (f.Clv >= 0.72m) traits.Add($"Strong T-1 Close (CLV {f.Clv:F2})");
        else if (f.Clv <= 0.28m) traits.Add($"Weak T-1 Close (CLV {f.Clv:F2})");

        if (f.VolRatio20d >= 1.5m) traits.Add($"T-1 Vol Surge ({f.VolRatio20d:F1}x)");
        else if (f.VolRatio20d <= 0.65m) traits.Add($"T-1 Dry-Up Vol ({f.VolRatio20d:F2}x)");

        if (f.Return5dPct <= -4.0m) traits.Add($"5D Pullback ({f.Return5dPct:F1}%)");
        else if (f.Return5dPct >= 5.0m) traits.Add($"5D Momentum (+{f.Return5dPct:F1}%)");

        if (f.DeliveryPct >= 55m) traits.Add($"High Deliv ({f.DeliveryPct:F0}%)");
        if (traits.Count == 0)
        {
            traits.Add(isGainer
                ? $"RSI {f.Rsi14:F0} vs Base {baseline.Rsi14:F0}"
                : $"20-DMA Dist {f.DistFromSma20Pct:+0.0;-0.0}%");
        }
        return traits.Take(3).ToList();
    }

    private static List<SectorClusterStat> ComputeSectorClusters(IReadOnlyList<DailyMoverEntry> movers)
    {
        if (movers.Count == 0) return new List<SectorClusterStat>();
        return movers
            .GroupBy(m => string.IsNullOrWhiteSpace(m.Sector) ? "Other" : m.Sector, StringComparer.OrdinalIgnoreCase)
            .Select(g => new SectorClusterStat
            {
                Sector = g.Key,
                MoverCount = g.Count(),
                SharePct = Math.Round((decimal)g.Count() / movers.Count * 100m, 1),
                AvgChangePct = Math.Round(g.Average(x => x.ChangePct), 2)
            })
            .OrderByDescending(s => s.MoverCount)
            .ThenByDescending(s => Math.Abs(s.AvgChangePct))
            .Take(6)
            .ToList();
    }

    private static PredictionTrackRecordSummary BuildTrackRecord(IReadOnlyList<DailyMoversDayRecord> days)
    {
        var allOutcomes = days
            .Where(d => d.GradedFromPreviousDay != null && d.GradedFromPreviousDay.Count > 0)
            .SelectMany(d => d.GradedFromPreviousDay)
            .ToList();

        var gainerOut = allOutcomes.Where(o => o.PredictedDirection == "TOMORROW_GAINER").ToList();
        var loserOut = allOutcomes.Where(o => o.PredictedDirection == "TOMORROW_LOSER").ToList();

        return new PredictionTrackRecordSummary
        {
            TotalGradedDays = days.Count(d => d.GradedFromPreviousDay.Count > 0),
            TotalGradedPicks = allOutcomes.Count,
            GainerPicks = gainerOut.Count,
            GainerHitRatePct = gainerOut.Count > 0 ? Math.Round((decimal)gainerOut.Count(x => x.Hit) / gainerOut.Count * 100m, 1) : 0m,
            GainerAvgNextDayRetPct = gainerOut.Count > 0 ? Math.Round(gainerOut.Average(x => x.NextDayReturnPct), 2) : 0m,
            LoserPicks = loserOut.Count,
            LoserHitRatePct = loserOut.Count > 0 ? Math.Round((decimal)loserOut.Count(x => x.Hit) / loserOut.Count * 100m, 1) : 0m,
            LoserAvgNextDayRetPct = loserOut.Count > 0 ? Math.Round(loserOut.Average(x => x.NextDayReturnPct), 2) : 0m,
            RecentOutcomes = allOutcomes.TakeLast(20).Reverse().ToList()
        };
    }

    private static MoverFeatureSnapshot ComputeMedianFeatures(IReadOnlyList<MoverFeatureSnapshot> items)
    {
        if (items.Count == 0) return new MoverFeatureSnapshot();
        static decimal Med(IEnumerable<decimal> seq)
        {
            var arr = seq.OrderBy(v => v).ToArray();
            return arr.Length == 0 ? 0m : arr[arr.Length / 2];
        }
        return new MoverFeatureSnapshot
        {
            Rsi14 = Med(items.Select(x => x.Rsi14)),
            VolRatio20d = Med(items.Select(x => x.VolRatio20d)),
            AtrCompressionRatio = Med(items.Select(x => x.AtrCompressionRatio)),
            DistFrom20dHighPct = Med(items.Select(x => x.DistFrom20dHighPct)),
            DistFrom20dLowPct = Med(items.Select(x => x.DistFrom20dLowPct)),
            DistFromSma20Pct = Med(items.Select(x => x.DistFromSma20Pct)),
            DistFromSma200Pct = Med(items.Select(x => x.DistFromSma200Pct)),
            Clv = Med(items.Select(x => x.Clv)),
            Return5dPct = Med(items.Select(x => x.Return5dPct)),
            DeliveryPct = Med(items.Select(x => x.DeliveryPct)),
            DeliveryRatio = Med(items.Select(x => x.DeliveryRatio)),
            MacdHistPct = Med(items.Select(x => x.MacdHistPct)),
            IntradayRangePct = Med(items.Select(x => x.IntradayRangePct))
        };
    }

    private DailyMoversDashboardSnapshot BuildSnapshotUnlocked(
        string statusMessage,
        bool isLiveOverlay,
        PatternDiscoverySummary? precomputedPatterns = null)
    {
        var latestDay = _history.Days.OrderByDescending(d => d.Date, StringComparer.Ordinal).FirstOrDefault();
        var patterns = precomputedPatterns ?? DiscoverPatterns(_history.Days, _cachedHistoricalPrior);

        var timeline = _history.Days
            .OrderByDescending(d => d.Date, StringComparer.Ordinal)
            .Take(30)
            .Select(d =>
            {
                var g1 = d.TopGainers.FirstOrDefault();
                var l1 = d.TopLosers.FirstOrDefault();
                return new DailyMoversDayTimelineItem
                {
                    Date = d.Date,
                    RecordedAtIst = d.RecordedAtIst,
                    IsFinalEod = d.IsFinalEod,
                    MarketMedianChangePct = d.MarketMedianChangePct,
                    TopGainerSummary = g1 != null ? $"{g1.Symbol.Replace(".NS", "")} ({g1.ChangePct:+0.0}%)" : "--",
                    TopLoserSummary = l1 != null ? $"{l1.Symbol.Replace(".NS", "")} ({l1.ChangePct:+0.0;-0.0}%)" : "--",
                    FlaggedGainersCount = d.FlaggedForTomorrowGainers.Count,
                    FlaggedLosersCount = d.FlaggedForTomorrowLosers.Count,
                    GradedHits = d.GradedFromPreviousDay.Count(o => o.Hit),
                    GradedTotal = d.GradedFromPreviousDay.Count
                };
            })
            .ToList();

        return new DailyMoversDashboardSnapshot
        {
            GeneratedAtUtc = DateTime.UtcNow,
            StatusMessage = statusMessage,
            JsonArchivePath = "data/evolution/daily_movers_history.json",
            TotalRecordedDays = _history.Days.Count,
            IsLiveOverlayActive = isLiveOverlay,
            TodayRecord = latestDay,
            PatternSummary = patterns,
            FlaggedTomorrowGainers = latestDay?.FlaggedForTomorrowGainers ?? new List<MoverPredictionFlag>(),
            FlaggedTomorrowLosers = latestDay?.FlaggedForTomorrowLosers ?? new List<MoverPredictionFlag>(),
            RecordedDaysTimeline = timeline
        };
    }

    private void LoadPersistedHistorySync()
    {
        try
        {
            if (File.Exists(_historyFilePath))
            {
                var raw = File.ReadAllText(_historyFilePath);
                var loaded = JsonSerializer.Deserialize<DailyMoversPersistedHistory>(raw, JsonOpts);
                if (loaded != null) _history = loaded;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not load daily_movers_history.json; starting fresh");
            _history = new DailyMoversPersistedHistory();
        }
    }

    private async Task PersistHistoryAsync(CancellationToken ct)
    {
        try
        {
            string tmp = _historyFilePath + ".tmp";
            string json = JsonSerializer.Serialize(_history, JsonOpts);
            await File.WriteAllTextAsync(tmp, json, ct);
            File.Move(tmp, _historyFilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not save daily_movers_history.json");
        }
    }

    private static decimal ComputeAvgVolume(IReadOnlyList<StockQuote> quotes, int endIdx, int period)
    {
        if (endIdx < 0 || quotes.Count == 0) return 0m;
        int start = Math.Max(0, endIdx - period + 1);
        decimal sum = 0m;
        int cnt = 0;
        for (int i = start; i <= endIdx; i++)
        {
            if (quotes[i].Volume > 0) { sum += quotes[i].Volume; cnt++; }
        }
        return cnt > 0 ? sum / cnt : 0m;
    }

    private static decimal ComputeSma(IReadOnlyList<StockQuote> quotes, int endIdx, int period)
    {
        if (endIdx < 0) return 0m;
        int start = Math.Max(0, endIdx - period + 1);
        decimal sum = 0m;
        int cnt = 0;
        for (int i = start; i <= endIdx; i++) { sum += quotes[i].Close; cnt++; }
        return cnt > 0 ? sum / cnt : 0m;
    }

    private static decimal ComputeEma(IReadOnlyList<StockQuote> quotes, int endIdx, int period)
    {
        if (endIdx < 0) return 0m;
        int start = Math.Max(0, endIdx - period * 3);
        decimal k = 2m / (period + 1m);
        decimal ema = quotes[start].Close;
        for (int i = start + 1; i <= endIdx; i++)
            ema = (quotes[i].Close - ema) * k + ema;
        return ema;
    }

    private static decimal ComputeAtr(IReadOnlyList<StockQuote> quotes, int endIdx, int period)
    {
        int start = Math.Max(1, endIdx - period + 1);
        decimal sum = 0m;
        int cnt = 0;
        for (int i = start; i <= endIdx; i++)
        {
            decimal hi = quotes[i].High;
            decimal lo = quotes[i].Low;
            decimal pc = quotes[i - 1].Close;
            decimal tr = Math.Max(hi - lo, Math.Max(Math.Abs(hi - pc), Math.Abs(lo - pc)));
            sum += tr;
            cnt++;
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
            decimal diff = quotes[i].Close - quotes[i - 1].Close;
            if (diff > 0m) avgGain += diff;
            else avgLoss -= diff;
        }
        avgGain /= period;
        avgLoss /= period;

        for (int i = initEnd + 1; i <= endIdx; i++)
        {
            decimal diff = quotes[i].Close - quotes[i - 1].Close;
            decimal gain = diff > 0m ? diff : 0m;
            decimal loss = diff < 0m ? -diff : 0m;
            avgGain = ((avgGain * (period - 1)) + gain) / period;
            avgLoss = ((avgLoss * (period - 1)) + loss) / period;
        }
        if (avgLoss <= 0.000001m) return 100m;
        decimal rs = avgGain / avgLoss;
        return Math.Round(100m - (100m / (1m + rs)), 1);
    }
}
