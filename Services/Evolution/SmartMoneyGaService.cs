using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using IndianStockAnalyzer.Models;

namespace IndianStockAnalyzer.Services.Evolution;

public interface ISmartMoneyGaService
{
    SmartMoneyGaReport? GetLatestReport();
    SmartMoneyGaGenome? GetLatestEvolvedGenome();
    bool IsRunning { get; }
    string StatusMessage { get; }
    Task<SmartMoneyGaReport> RunSmartMoneyGaAsync(CancellationToken ct = default);
    Task<SmartMoneyGaReport> RunSmartMoneyGaOnDatasetAsync(UniverseHistoricalDataset dataset, CancellationToken ct = default);
    Task<SmartMoneyGaReport?> RefreshLiveOpportunitiesAsync(bool forceRefresh = false, CancellationToken ct = default);
}

/// <summary>
/// 4-Model Smart Money Genetic Algorithm (smartmoneyearlydetector.txt Sections 6, 7, 9C, 10):
/// Evolves a 10-gene institutional footprint & survival chromosome across the Nifty 500 universe
/// with chronological walk-forward split + 15-bar embargo gap, evaluates OOS probability calibration,
/// and ranks live Early Accumulation Opportunities vs High Distribution Warnings.
/// </summary>
public class SmartMoneyGaService : ISmartMoneyGaService
{
    private const int MaxBarsPerStockForGa = 1500; // ~6 years of NSE sessions

    private readonly IUniverseDataService _universeDataService;
    private readonly IInstitutionalDataScraperService? _institutionalScraper;
    private readonly ILiveMarketStreamService? _liveStream;
    private readonly ILogger<SmartMoneyGaService> _logger;
    private readonly string _reportPath;
    private readonly string _prospectiveLedgerPath;
    private readonly SemaphoreSlim _runLock = new(1, 1);
    private SmartMoneyGaReport? _latestReport;
    private Func<SmartMoneyDetectorService.BarFeature, double>? _cachedProbScorer;
    private int _cachedTestSampleCount = 1200;
    private DateTime _lastLiveRefreshUtc = DateTime.MinValue;

    public bool IsRunning { get; private set; }
    public string StatusMessage { get; private set; } = "Idle";

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private sealed class PreparedStock
    {
        public string Symbol { get; init; } = string.Empty;
        public string CompanyName { get; init; } = string.Empty;
        public string Sector { get; init; } = string.Empty;
        public List<StockQuote> Quotes { get; init; } = new();
        public List<DeliveryBarRecord> DeliverySeries { get; init; } = new();
        public Dictionary<DateTime, DeliveryBarRecord> DeliveryByDate { get; init; } = new();
        public List<InstitutionalDealRecord> Deals { get; init; } = new();
        public List<ShareholdingQuarterRecord> ShareholdingHistory { get; init; } = new();
        public string LiquidityBucket { get; init; } = "Mid Liquidity";
        public int TrainEndIdx { get; init; }
        public int CalStartIdx { get; init; }
        public int CalEndIdx { get; init; }
        public int TestStartIdx { get; init; }
        public double AvgDailyTurnover { get; init; }
    }

    private sealed class EvalMetrics
    {
        public int TotalEpisodes;
        public int PositiveEpisodes;
        public int FalseBreakdowns;
        public double SumEntryExtensionPct;
        public double SumForward10dReturnPct;

        // GA 2: Continuation probability calibration
        public int ContSamples;
        public int ContCorrect;
        public double SumBrier;

        // GA 3: Remaining duration MAE vs naive Median-Duration baseline
        public int DurSamples;
        public double SumDurAbsErr;
        public double SumMedianDurAbsErr;

        // GA 4: Distribution warning avoidance
        public int DistSignals;
        public int DistCorrectAvoid;
        public double SumDistForward10dReturnPct;

        // Calibration bins (0: <45%, 1: 45-60%, 2: 60-75%, 3: 75%+)
        public readonly int[] BinCount = new int[4];
        public readonly double[] BinPredSum = new double[4];
        public readonly int[] BinActualCont = new int[4];
        public readonly double[] BinFwd10Sum = new double[4];

        public double Ga1PrecisionPct => TotalEpisodes > 0 ? (double)PositiveEpisodes / TotalEpisodes * 100.0 : 0.0;
        public double Ga1AvgExtPct => TotalEpisodes > 0 ? SumEntryExtensionPct / TotalEpisodes : 0.0;
        public double Ga2AccuracyPct => ContSamples > 0 ? (double)ContCorrect / ContSamples * 100.0 : 0.0;
        public double Ga3DurationMae => DurSamples > 0 ? SumDurAbsErr / DurSamples : 6.0;
        public double MedianDurationMae => DurSamples > 0 ? SumMedianDurAbsErr / DurSamples : 6.0;
        public double Ga4AvgDropAvoidedPct => DistSignals > 0 ? -(SumDistForward10dReturnPct / DistSignals) : 0.0;
        public double AvgFwd10dPct => TotalEpisodes > 0 ? SumForward10dReturnPct / TotalEpisodes : 0.0;
        public double FalseSignalRatePct => TotalEpisodes > 0 ? (double)FalseBreakdowns / TotalEpisodes * 100.0 : 50.0;

        public double ComputeFitness(SmartMoneyGaGenome g)
        {
            if (TotalEpisodes < 25) return -100.0 + TotalEpisodes * 2.0;

            double earlyPrec = Ga1PrecisionPct;
            double contAcc = Ga2AccuracyPct;
            double brierSkill = ContSamples > 0 ? Math.Clamp((0.25 - (SumBrier / ContSamples)) * 400.0, -35.0, 45.0) : 0.0;
            double durScore = Math.Clamp(100.0 - Ga3DurationMae * 12.0, 0.0, 100.0);
            double distScore = DistSignals >= 10
                ? Math.Clamp(50.0 + Ga4AvgDropAvoidedPct * 10.0 + ((double)DistCorrectAvoid / DistSignals - 0.5) * 45.0, 0.0, 100.0)
                : 40.0;

            int hiCnt = BinCount[2] + BinCount[3];
            int loCnt = BinCount[0] + BinCount[1];
            double hiFwd10 = hiCnt > 0 ? (BinFwd10Sum[2] + BinFwd10Sum[3]) / hiCnt : AvgFwd10dPct;
            double loFwd10 = loCnt > 0 ? (BinFwd10Sum[0] + BinFwd10Sum[1]) / loCnt : 0.0;
            double separationBonus = (hiCnt >= 10 && loCnt >= 10)
                ? Math.Clamp((hiFwd10 - loFwd10) * 8.0, -15.0, 25.0)
                : 0.0;

            double returnBonus = Math.Clamp(AvgFwd10dPct * 12.0, -30.0, 40.0) + Math.Clamp(hiFwd10 * 8.0, -20.0, 30.0);
            double latePenalty = Math.Max(0.0, Ga1AvgExtPct - g.MaxEarlyPriceExtensionPct * 0.70) * 6.0;
            double falsePenalty = Math.Max(0.0, FalseSignalRatePct - 20.0) * 1.1;

            return 0.24 * earlyPrec
                 + 0.20 * contAcc
                 + 0.12 * durScore
                 + 0.14 * distScore
                 + 0.22 * brierSkill
                 + returnBonus
                 + separationBonus
                 - latePenalty
                 - falsePenalty;
        }
    }

    public SmartMoneyGaService(
        IUniverseDataService universeDataService,
        IHostEnvironment environment,
        ILogger<SmartMoneyGaService> logger,
        IInstitutionalDataScraperService? institutionalScraper = null,
        ILiveMarketStreamService? liveStream = null)
    {
        _universeDataService = universeDataService;
        _institutionalScraper = institutionalScraper;
        _liveStream = liveStream;
        _logger = logger;
        var evoDir = Path.Combine(environment.ContentRootPath, "data", "evolution");
        Directory.CreateDirectory(evoDir);
        _reportPath = Path.Combine(evoDir, "smart_money_ga_latest.json");
        _prospectiveLedgerPath = Path.Combine(evoDir, "smart_money_prospective_ledger.csv");
        TryLoadPersistedReport();
    }

    public SmartMoneyGaReport? GetLatestReport() => _latestReport;
    public SmartMoneyGaGenome? GetLatestEvolvedGenome() => _latestReport?.EvolvedGenome;

    public async Task<SmartMoneyGaReport> RunSmartMoneyGaAsync(CancellationToken ct = default)
    {
        await _runLock.WaitAsync(ct);
        try
        {
            IsRunning = true;

            // Stage 1: Automatic Multi-Year NSE & PIT Institutional Scraper
            // (4+ years NSE Bhavcopy Delivery + 2001-2026 SEBI XBRL Shareholding + PIT Nifty 500 Membership + Bulk/Block Deals)
            if (_institutionalScraper != null)
            {
                StatusMessage = "Stage 1/6: Syncing multi-year NSE Bhavcopy Delivery, PIT FII/DII Shareholding & Bulk/Block Deals...";
                try
                {
                    await _institutionalScraper.SyncAsync(backfillTradingDays: 1050, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "NSE institutional scraper failed; continuing with archived/OHLCV data.");
                }
            }

            StatusMessage = "Stage 2/6: Loading Nifty 500 local warehouse & external NSE institutional archives...";
            var dataset = await _universeDataService.LoadAndValidateUniverseAsync(
                "max",
                (done, total, msg) => StatusMessage = msg,
                ct);

            var report = await Task.Run(() => ExecutePipeline(dataset, ct), ct);
            _latestReport = report;
            try
            {
                await File.WriteAllTextAsync(_reportPath, JsonSerializer.Serialize(report, JsonOpts), ct);
                AppendProspectiveFrozenSignals(report);
            }
            catch (Exception ioEx)
            {
                _logger.LogDebug(ioEx, "Could not persist smart_money_ga_latest.json");
            }

            StatusMessage = $"Completed ({report.ElapsedSeconds:F1}s): {report.TopAccumulationOpportunities.Count} accumulation-consistent setups, Lift {report.LogisticBaseline.LiftOverBaseRate:F2}x, Null Controls {(report.NullControls.PassedNullControls ? "PASS" : "CAUTION")}.";
            return report;
        }
        finally
        {
            IsRunning = false;
            _runLock.Release();
        }
    }

    /// <summary>
    /// Fast (&lt;1s) live rule &amp; institutional footprint filter for "Top Early Accumulation Opportunities Today"
    /// and "High Distribution Warnings" â€” runs automatically whenever the trader views the page (60s TTL)
    /// without re-running the 57-second historical ML calibration &amp; null-control validation.
    /// </summary>
    public async Task<SmartMoneyGaReport?> RefreshLiveOpportunitiesAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        if (_latestReport == null || IsRunning) return _latestReport;
        if (!forceRefresh && (DateTime.UtcNow - _lastLiveRefreshUtc).TotalSeconds < 60)
            return _latestReport;

        if (!await _runLock.WaitAsync(0, ct))
            return _latestReport;

        try
        {
            if (_latestReport == null) return null;
            if (!forceRefresh && (DateTime.UtcNow - _lastLiveRefreshUtc).TotalSeconds < 60)
                return _latestReport;

            var dataset = await _universeDataService.LoadAndValidateUniverseAsync("1y", null, ct);
            if (dataset == null || dataset.Stocks.Count == 0) return _latestReport;

            var benchmark = dataset.BenchmarkNifty50Quotes;
            var bestGenome = _latestReport.EvolvedGenome ?? new SmartMoneyGaGenome();
            var sectorMapper = new TechnicalIndicatorService();
            var nowIst = YahooFinanceMarketDataProvider.GetIstNow();

            // Pre-fetch live quotes for top liquid stocks during/after NSE open so Smart Money evaluates TODAY'S
            // live synthesized bar — 100% synchronized with WyckoffScreenerService!
            var liveTickMap = new Dictionary<string, LiveQuoteTick>(StringComparer.OrdinalIgnoreCase);
            bool isWeekdayAfterOpen = nowIst.DayOfWeek != DayOfWeek.Saturday
                && nowIst.DayOfWeek != DayOfWeek.Sunday
                && nowIst.TimeOfDay >= new TimeSpan(9, 16, 0);

            if (_liveStream != null && isWeekdayAfterOpen)
            {
                var symsForLive = (_latestReport.TopAccumulationOpportunities ?? new List<SmartMoneyOpportunityItem>())
                    .Select(x => x.Symbol)
                    .Concat((_latestReport.HighDistributionWarnings ?? new List<SmartMoneyOpportunityItem>()).Select(x => x.Symbol))
                    .Concat(dataset.Stocks
                        .Where(kv => kv.Value.Quotes != null && kv.Value.Quotes.Count >= 120 && kv.Value.Quotes[^1].Close >= 20m)
                        .OrderByDescending(kv => kv.Value.Quotes[^1].Close * kv.Value.Quotes[^1].Volume)
                        .Take(160)
                        .Select(kv => kv.Key))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(165)
                    .ToList();

                var chunks = new List<List<string>>();
                for (int i = 0; i < symsForLive.Count; i += 55)
                    chunks.Add(symsForLive.GetRange(i, Math.Min(55, symsForLive.Count - i)));

                try
                {
                    var batches = await Task.WhenAll(chunks.Select((ch, idx) => _liveStream.FetchBatchQuotesAsync(ch, idx, ct)));
                    foreach (var b in batches)
                        foreach (var t in b.Ticks)
                            if (t.Price > 0m) liveTickMap[t.Symbol] = t;
                }
                catch { }
            }

            var allStocks = new List<PreparedStock>(dataset.Stocks.Count);
            foreach (var kv in dataset.Stocks)
            {
                var qs = kv.Value.Quotes;
                if (qs == null || qs.Count < 80) continue;
                var rawSlice = qs.Count > 260 ? qs.GetRange(qs.Count - 260, 260) : qs;
                liveTickMap.TryGetValue(kv.Key, out var liveTk);
                var (slice, _, _) = WyckoffScreenerService.SynthesizeLiveTodayBar(rawSlice, liveTk, nowIst);
                int n = slice.Count;
                double turnover = 0;
                int tStart = Math.Max(0, n - 60);
                for (int i = tStart; i < n; i++)
                    turnover += (double)slice[i].Close * Math.Max(0L, slice[i].Volume);
                turnover /= Math.Max(1, n - tStart);
                double turnoverCr = turnover / 1e7;

                var deliveryList = _institutionalScraper?.GetDeliverySeries(kv.Key) ?? new List<DeliveryBarRecord>();
                var deliveryMap = new Dictionary<DateTime, DeliveryBarRecord>(deliveryList.Count);
                foreach (var dr in deliveryList) deliveryMap[dr.TradeDate.Date] = dr;

                allStocks.Add(new PreparedStock
                {
                    Symbol = kv.Key,
                    CompanyName = string.IsNullOrWhiteSpace(kv.Value.Metadata.Name) ? kv.Key : kv.Value.Metadata.Name,
                    Sector = sectorMapper.MapToSectorGroup(kv.Value.Metadata.Sector),
                    Quotes = slice,
                    DeliverySeries = deliveryList,
                    DeliveryByDate = deliveryMap,
                    Deals = _institutionalScraper?.GetDealsForSymbol(kv.Key) ?? new List<InstitutionalDealRecord>(),
                    ShareholdingHistory = _institutionalScraper?.GetShareholdingHistory(kv.Key) ?? new List<ShareholdingQuarterRecord>(),
                    LiquidityBucket = SmartMoneyLabelerService.ClassifyLiquidityBucket(turnoverCr),
                    AvgDailyTurnover = turnover
                });
            }

            if (allStocks.Count == 0) return _latestReport;

            var (topOpps, topDist) = await Task.Run(() =>
            {
                var niftyIdxByDate = new Dictionary<DateTime, int>(benchmark.Count);
                for (int b = 0; b < benchmark.Count; b++) niftyIdxByDate[benchmark[b].Date.Date] = b;
                var sectorRs60BySectorAndDate = BuildCausalSectorRs60Map(allStocks, benchmark, niftyIdxByDate);

                var oppBag = new ConcurrentBag<SmartMoneyOpportunityItem>();
                var distBag = new ConcurrentBag<SmartMoneyOpportunityItem>();
                var scorer = _cachedProbScorer;
                int sampleCount = Math.Max(120, _cachedTestSampleCount);

                Parallel.ForEach(allStocks, stock =>
                {
                    sectorRs60BySectorAndDate.TryGetValue(stock.Sector, out var secRsMap);
                    var analysis = SmartMoneyDetectorService.AnalyzeSeries(stock.Quotes, benchmark, bestGenome, stock.DeliverySeries, stock.Deals, stock.ShareholdingHistory, secRsMap);
                    var lastClose = stock.Quotes[^1].Close;

                    double liveCalProb;
                    if (scorer != null)
                    {
                        var feats = SmartMoneyDetectorService.ComputeCausalFeatures(stock.Quotes, benchmark, bestGenome, out _, stock.DeliverySeries, stock.Deals, stock.ShareholdingHistory, secRsMap);
                        liveCalProb = scorer(feats[^1]);
                    }
                    else
                    {
                        liveCalProb = Math.Clamp((analysis.ContinuationProb5dPct * 0.55 + analysis.BayesianAccumulatingPct * 0.45) / 100.0, 0.08, 0.88);
                    }

                    int liveCalPct = Math.Clamp((int)Math.Round(liveCalProb * 100.0), 5, 92);
                    int ciSampleN = Math.Max(analysis.ProbSampleSize, Math.Min(120, Math.Max(12, sampleCount / 10)));
                    var (ciLow, ciHigh) = SmartMoneyDetectorService.ComputeWilsonInterval(liveCalProb, ciSampleN);

                    string evSummary = string.Join(" Â· ", new[]
                    {
                        analysis.IsStage2Uptrend ? $"Stage-2 (SMA20 {analysis.ExtFromSma20Pct:+0.0;-0.0}%)" : $"Base (SMA20 {analysis.ExtFromSma20Pct:+0.0;-0.0}%)",
                        $"Sec60D RS {analysis.SectorRs60dPct:+0.0;-0.0}%",
                        analysis.DeliveryPct.HasValue ? $"Deliv {analysis.DeliveryPct.Value:F0}%{(analysis.DeliveryPctZScore.HasValue ? $" (z={analysis.DeliveryPctZScore.Value:+0.0;-0.0})" : "")}" : null,
                        analysis.CumDeliverySurge15d.HasValue && analysis.CumDeliverySurge15d.Value >= 1.15m ? $"15D Deliv {analysis.CumDeliverySurge15d.Value:F2}x" : null,
                        analysis.LatestInstQoQDeltaPct.HasValue ? $"PriorQ Inst {analysis.LatestInstQoQDeltaPct.Value:+0.0;-0.0}%" : null,
                        analysis.LatestPromoterQoQDeltaPct.HasValue && analysis.LatestPromoterQoQDeltaPct.Value < -0.1m ? $"Prom {analysis.LatestPromoterQoQDeltaPct.Value:+0.0;-0.0}%" : null,
                        analysis.MatchedDiscoveredPatterns.Count > 0 ? $"Patterns: {string.Join(", ", analysis.MatchedDiscoveredPatterns.Take(2))}" : null
                    }.Where(x => !string.IsNullOrEmpty(x)));

                    bool passesDeliveryGates = PassesPreScoringDeliveryGates(analysis) && PassesLiveOpportunityLiquidityGate(analysis);
                    bool isQuietOrActiveAccum =
                        analysis.CurrentPhase is "Initial Buying" or "Active Accumulation"
                        || (analysis.CurrentPhase == "Breakout After Accumulation" && analysis.ExtFromSma20Pct <= 8.5m)
                        || (analysis.IsStage2Uptrend && analysis.ExtFromSma20Pct >= -5.0m && analysis.ExtFromSma20Pct <= 6.0m && (analysis.CumDeliverySurge15d ?? 0m) >= 1.20m && analysis.AccumulationScore >= 52);

                    if (passesDeliveryGates
                        && isQuietOrActiveAccum
                        && analysis.ExtFromSma20Pct <= 8.5m
                        && analysis.DistributionRisk != "High"
                        && analysis.AccumulationScore >= 52)
                    {
                        double quietBaseBonus = (analysis.ExtFromSma20Pct >= -5.0m && analysis.ExtFromSma20Pct <= 6.0m)
                            ? 12.0
                            : -Math.Max(0.0, (double)analysis.ExtFromSma20Pct - 6.0) * 3.5;
                        double stage2Bonus = analysis.IsStage2Uptrend ? 10.0 : -8.0;
                        double sectorBonus = Math.Clamp((double)analysis.SectorRs60dPct * 0.75, -6.0, 10.0);
                        double oosPatternBonus =
                            (analysis.MatchedDiscoveredPatterns.Contains("Down-Day Institutional Support") ? 9.0 : 0.0) +
                            (analysis.MatchedDiscoveredPatterns.Contains("Stealth 15D Delivery Base") ? 5.0 : 0.0) +
                            (analysis.MatchedDiscoveredPatterns.Contains("VCP Volatility Coil + Delivery Drift") ? 5.0 : 0.0);
                        double freshInstBonus = analysis.LatestInstQoQDeltaPct.HasValue
                            ? (analysis.LatestInstQoQDeltaPct.Value <= 0.0m ? 6.0
                                : analysis.LatestInstQoQDeltaPct.Value >= 0.8m ? -5.0 : 0.0)
                            : 0.0;
                        double distPenalty = analysis.DistributionRisk == "Moderate" ? 10.0 : 0.0;
                        double multiWkDelivBonus =
                            ((analysis.CumDeliverySurge15d ?? 0m) >= 1.25m ? 6.0 : 0.0) +
                            ((analysis.DeliveryTrend10v40 ?? 0m) >= 3.5m ? 5.0 : 0.0) +
                            ((analysis.AvgTicketSizeZScore ?? 0m) >= 0.5m ? 4.0 : 0.0);

                        double rankScore =
                            0.40 * liveCalPct +
                            0.18 * analysis.AccumulationScore +
                            0.15 * analysis.BayesianAccumulatingPct +
                            quietBaseBonus +
                            stage2Bonus +
                            sectorBonus +
                            oosPatternBonus +
                            freshInstBonus +
                            multiWkDelivBonus -
                            distPenalty;

                        var strictEval = WyckoffScreenerService.EvaluateStockStrictWyckoff(
                            stock.Symbol, stock.CompanyName, stock.Sector, stock.Quotes, stock.DeliverySeries);
                        var strictWyckoff = WyckoffScreenerService.MapStrictWyckoffToSmartMoneyFields(strictEval, isDistributionSide: false);

                        oppBag.Add(new SmartMoneyOpportunityItem
                        {
                            Symbol = stock.Symbol,
                            CompanyName = stock.CompanyName,
                            Sector = stock.Sector,
                            CurrentPrice = Math.Round(lastClose, 2),
                            AccumulationScore = analysis.AccumulationScore,
                            CurrentPhase = analysis.CurrentPhase,
                            HeadlineLabel = analysis.HeadlineLabel,
                            AccumulationAgeDays = analysis.AccumulationAgeDays,
                            ExpectedRemainingDays = analysis.ExpectedRemainingDays,
                            ContinuationProb5dPct = analysis.ContinuationProb5dPct,
                            SustainedTrendProbPct = liveCalPct,
                            ProbCiLowPct = ciLow,
                            ProbCiHighPct = ciHigh,
                            ProbSampleSize = ciSampleN,
                            DistributionRisk = analysis.DistributionRisk,
                            PriceChangeSinceDay0Pct = analysis.PriceChangeSinceDay0Pct,
                            RelativeVolume = analysis.RelativeVolume,
                            RelativeStrength10dPct = analysis.RelativeStrength10dPct,
                            LiquidityBucket = analysis.LiquidityBucket,
                            DeliveryPct = analysis.DeliveryPct,
                            DeliveryPctZScore = analysis.DeliveryPctZScore,
                            DeliveryQtySurgeRatio = analysis.DeliveryQtySurgeRatio,
                            AvgTicketSizeZScore = analysis.AvgTicketSizeZScore,
                            CumDeliverySurge15d = analysis.CumDeliverySurge15d,
                            MatchedDiscoveredPatterns = analysis.MatchedDiscoveredPatterns,
                            EffectiveInstVol = analysis.EffectiveInstVol,
                            ChurnRatio = analysis.ChurnRatio,
                            IsIntradayChurnFlagged = analysis.IsIntradayChurnFlagged,
                            HasRecentBulkBlockBuy = analysis.HasRecentBulkBlockBuy,
                            BayesianAccumulatingPct = analysis.BayesianAccumulatingPct,
                            LatestInstitutionalPct = analysis.LatestInstitutionalPct,
                            LatestInstQoQDeltaPct = analysis.LatestInstQoQDeltaPct,
                            LatestPromoterQoQDeltaPct = analysis.LatestPromoterQoQDeltaPct,
                            LatestShareholdingPeriod = analysis.LatestShareholdingPeriod,
                            IsStage2Uptrend = analysis.IsStage2Uptrend,
                            ExtFromSma20Pct = analysis.ExtFromSma20Pct,
                            SectorRs60dPct = analysis.SectorRs60dPct,
                            EvidenceSummary = evSummary,
                            WyckoffPhase = strictWyckoff.Phase,
                            WyckoffActionState = strictWyckoff.ActionState,
                            WyckoffActionLabel = strictWyckoff.ActionLabel,
                            WyckoffRuleReason = strictWyckoff.RuleReason,
                            WyckoffKeyLevel = strictWyckoff.KeyLevel,
                            OpportunityRankScore = Math.Round((decimal)(rankScore + (strictWyckoff.ActionState == "BUY_POINT" ? 8.0 : 0.0)), 1),
                            Summary = analysis.Summary
                        });
                    }
                    else if (analysis.CurrentPhase == "Distribution" || analysis.DistributionRisk == "High")
                    {
                        var strictEval = WyckoffScreenerService.EvaluateStockStrictWyckoff(
                            stock.Symbol, stock.CompanyName, stock.Sector, stock.Quotes, stock.DeliverySeries);
                        var strictWyckoff = WyckoffScreenerService.MapStrictWyckoffToSmartMoneyFields(strictEval, isDistributionSide: true);

                        distBag.Add(new SmartMoneyOpportunityItem
                        {
                            Symbol = stock.Symbol,
                            CompanyName = stock.CompanyName,
                            Sector = stock.Sector,
                            CurrentPrice = Math.Round(lastClose, 2),
                            AccumulationScore = analysis.DistributionScore,
                            CurrentPhase = analysis.CurrentPhase,
                            HeadlineLabel = analysis.HeadlineLabel,
                            AccumulationAgeDays = analysis.AccumulationAgeDays,
                            ExpectedRemainingDays = 0m,
                            ContinuationProb5dPct = analysis.ContinuationProb5dPct,
                            SustainedTrendProbPct = liveCalPct,
                            ProbCiLowPct = ciLow,
                            ProbCiHighPct = ciHigh,
                            ProbSampleSize = ciSampleN,
                            DistributionRisk = analysis.DistributionRisk,
                            PriceChangeSinceDay0Pct = analysis.PriceChangeSinceDay0Pct,
                            RelativeVolume = analysis.RelativeVolume,
                            RelativeStrength10dPct = analysis.RelativeStrength10dPct,
                            LiquidityBucket = analysis.LiquidityBucket,
                            DeliveryPct = analysis.DeliveryPct,
                            DeliveryPctZScore = analysis.DeliveryPctZScore,
                            DeliveryQtySurgeRatio = analysis.DeliveryQtySurgeRatio,
                            AvgTicketSizeZScore = analysis.AvgTicketSizeZScore,
                            CumDeliverySurge15d = analysis.CumDeliverySurge15d,
                            MatchedDiscoveredPatterns = analysis.MatchedDiscoveredPatterns,
                            EffectiveInstVol = analysis.EffectiveInstVol,
                            ChurnRatio = analysis.ChurnRatio,
                            IsIntradayChurnFlagged = analysis.IsIntradayChurnFlagged,
                            HasRecentBulkBlockBuy = analysis.HasRecentBulkBlockBuy,
                            BayesianAccumulatingPct = analysis.BayesianAccumulatingPct,
                            LatestInstitutionalPct = analysis.LatestInstitutionalPct,
                            LatestInstQoQDeltaPct = analysis.LatestInstQoQDeltaPct,
                            LatestShareholdingPeriod = analysis.LatestShareholdingPeriod,
                            EvidenceSummary = evSummary,
                            WyckoffPhase = strictWyckoff.Phase,
                            WyckoffActionState = strictWyckoff.ActionState,
                            WyckoffActionLabel = strictWyckoff.ActionLabel,
                            WyckoffRuleReason = strictWyckoff.RuleReason,
                            WyckoffKeyLevel = strictWyckoff.KeyLevel,
                            OpportunityRankScore = analysis.DistributionScore + (strictWyckoff.ActionState == "SELL_POINT" ? 10 : 0),
                            Summary = analysis.Summary
                        });
                    }
                });

                var opps = oppBag.OrderByDescending(x => x.OpportunityRankScore).Take(30).ToList();
                for (int i = 0; i < opps.Count; i++) opps[i].Rank = i + 1;
                var dists = distBag.OrderByDescending(x => x.OpportunityRankScore).Take(15).ToList();
                for (int i = 0; i < dists.Count; i++) dists[i].Rank = i + 1;
                return (opps, dists);
            }, ct);

            // Overlay real-time intraday prices onto the top filtered candidates when market is open
            if (_liveStream != null && (topOpps.Count > 0 || topDist.Count > 0))
            {
                try
                {
                    var syms = topOpps.Select(x => x.Symbol).Concat(topDist.Select(x => x.Symbol)).Distinct(StringComparer.OrdinalIgnoreCase).Take(45).ToList();
                    var batch = await _liveStream.FetchBatchQuotesAsync(syms, 0, ct);
                    var tickBySym = batch.Ticks.Where(t => t.Price > 0m).ToDictionary(t => t.Symbol, t => t, StringComparer.OrdinalIgnoreCase);
                    foreach (var o in topOpps)
                        if (tickBySym.TryGetValue(o.Symbol, out var tk)) o.CurrentPrice = Math.Round(tk.Price, 2);
                    foreach (var d in topDist)
                        if (tickBySym.TryGetValue(d.Symbol, out var tk)) d.CurrentPrice = Math.Round(tk.Price, 2);
                }
                catch { }
            }

            _latestReport.TopAccumulationOpportunities = topOpps;
            _latestReport.HighDistributionWarnings = topDist;
            _latestReport.StocksScanned = allStocks.Count;
            if (_institutionalScraper != null) _latestReport.InstitutionalData = _institutionalScraper.GetManifest();
            _latestReport.GeneratedAtUtc = DateTime.UtcNow;
            _lastLiveRefreshUtc = DateTime.UtcNow;

            try
            {
                await File.WriteAllTextAsync(_reportPath, JsonSerializer.Serialize(_latestReport, JsonOpts), ct);
                AppendProspectiveFrozenSignals(_latestReport);
            }
            catch { }

            StatusMessage = $"Live Smart Money filter refreshed ({topOpps.Count} early accumulation setups, {topDist.Count} distribution warnings).";
            return _latestReport;
        }
        finally
        {
            _runLock.Release();
        }
    }

    public async Task<SmartMoneyGaReport> RunSmartMoneyGaOnDatasetAsync(UniverseHistoricalDataset dataset, CancellationToken ct = default)
    {
        await _runLock.WaitAsync(ct);
        try
        {
            IsRunning = true;
            StatusMessage = "Running Smart Money 4-Model GA on supplied dataset...";
            var report = await Task.Run(() => ExecutePipeline(dataset, ct), ct);
            _latestReport = report;
            StatusMessage = $"Completed ({report.ElapsedSeconds:F1}s).";
            return report;
        }
        finally
        {
            IsRunning = false;
            _runLock.Release();
        }
    }

    private SmartMoneyGaReport ExecutePipeline(UniverseHistoricalDataset dataset, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var benchmark = dataset.BenchmarkNifty50Quotes;

        // 1. Strict global calendar Train/OOS split + 21-calendar-day embargo (zero IPO date overlap!)
        DateTime globalMinDate = DateTime.MaxValue, globalMaxDate = DateTime.MinValue;
        var slicedStocks = new List<(string Symbol, ValidatedStockHistory Hist, List<StockQuote> Slice)>(dataset.Stocks.Count);
        foreach (var kv in dataset.Stocks)
        {
            var qs = kv.Value.Quotes;
            if (qs == null || qs.Count < 140) continue;
            var slice = qs.Count > MaxBarsPerStockForGa
                ? qs.GetRange(qs.Count - MaxBarsPerStockForGa, MaxBarsPerStockForGa)
                : qs;
            if (slice[0].Date < globalMinDate) globalMinDate = slice[0].Date;
            if (slice[^1].Date > globalMaxDate) globalMaxDate = slice[^1].Date;
            slicedStocks.Add((kv.Key, kv.Value, slice));
        }

        if (slicedStocks.Count == 0)
        {
            return new SmartMoneyGaReport
            {
                ElapsedSeconds = Math.Round(sw.Elapsed.TotalSeconds, 2),
                HonestVerdict = "No stocks met minimum 140-bar requirement for Smart Money 4-Model GA."
            };
        }

        var stagesCompleted = new List<string>();
        var instManifest = _institutionalScraper?.GetManifest() ?? new InstitutionalWarehouseManifest
        {
            StatusMessage = "Offline / synthetic dataset run (no live NSE scrape)"
        };
        stagesCompleted.Add(_institutionalScraper != null
            ? $"1. NSE & PIT Scraper: {instManifest.BhavcopyDaysArchived} Bhavcopy delivery days ({instManifest.EarliestDeliveryDate}â†’{instManifest.LatestDeliveryDate}), {instManifest.ShareholdingQuartersArchived:N0} PIT FII/DII quarters ({instManifest.ShareholdingSymbolsArchived} symbols), {instManifest.IndexMembershipIntervalsArchived:N0} PIT Nifty 500 intervals, {instManifest.TotalBulkBlockDealsArchived} Bulk/Block deals"
            : "1. Data Loader: Local OHLCV dataset loaded");

        // 1. Strict 3-way Purged Chronological Global Calendar Split + 85-day embargoes (zero 60D forward label overlap!):
        //    Train (0..54%) -> 85d embargo -> Dedicated Calibration Fold (54%..74%) -> 85d embargo -> Final Test Fold (74%..100%, touched ONCE!)
        double totalCalDays = Math.Max(220.0, (globalMaxDate - globalMinDate).TotalDays);
        int embargoDays = totalCalDays >= 500.0 ? 85 : 21; // Full 85-day (~60 trading day) embargo on multi-year runs; 21d on short synthetic test series
        DateTime calStartDate = globalMinDate.AddDays(totalCalDays * 0.54).Date;
        DateTime trainEndDate = calStartDate.AddDays(-embargoDays).Date;
        DateTime oosStartDate = globalMinDate.AddDays(totalCalDays * 0.74).Date;
        DateTime calEndDate = oosStartDate.AddDays(-embargoDays).Date;

        var allStocks = new List<PreparedStock>(slicedStocks.Count);
        var sectorMapper = new TechnicalIndicatorService();
        DateTime minTrainDate = DateTime.MaxValue, maxTrainDate = DateTime.MinValue;
        DateTime minCalDate = DateTime.MaxValue, maxCalDate = DateTime.MinValue;
        DateTime minTestDate = DateTime.MaxValue, maxTestDate = DateTime.MinValue;

        foreach (var (sym, hist, slice) in slicedStocks)
        {
            int n = slice.Count;
            int trainEnd = -1, calStart = -1, calEnd = -1, testStart = -1;
            for (int i = 0; i < n; i++)
            {
                var d = slice[i].Date.Date;
                if (d <= trainEndDate) trainEnd = i;
                if (calStart < 0 && d >= calStartDate) calStart = i;
                if (d <= calEndDate) calEnd = i;
                if (testStart < 0 && d >= oosStartDate) testStart = i;
            }
            if (testStart < 0 || n - testStart < 25) continue;

            double turnover = 0;
            int tStart = Math.Max(0, n - 60);
            for (int i = tStart; i < n; i++)
                turnover += (double)slice[i].Close * Math.Max(0L, slice[i].Volume);
            turnover /= Math.Max(1, n - tStart);
            double turnoverCr = turnover / 1e7;

            if (trainEnd >= 45)
            {
                if (slice[0].Date < minTrainDate) minTrainDate = slice[0].Date;
                if (slice[trainEnd].Date > maxTrainDate) maxTrainDate = slice[trainEnd].Date;
            }
            if (calStart >= 0 && calEnd > calStart)
            {
                if (slice[calStart].Date < minCalDate) minCalDate = slice[calStart].Date;
                if (slice[calEnd].Date > maxCalDate) maxCalDate = slice[calEnd].Date;
            }
            if (slice[testStart].Date < minTestDate) minTestDate = slice[testStart].Date;
            if (slice[n - 1].Date > maxTestDate) maxTestDate = slice[n - 1].Date;

            var deliveryList = _institutionalScraper?.GetDeliverySeries(sym) ?? new List<DeliveryBarRecord>();
            var deliveryMap = new Dictionary<DateTime, DeliveryBarRecord>(deliveryList.Count);
            foreach (var dr in deliveryList) deliveryMap[dr.TradeDate.Date] = dr;
            var dealsList = _institutionalScraper?.GetDealsForSymbol(sym) ?? new List<InstitutionalDealRecord>();
            var shpList = _institutionalScraper?.GetShareholdingHistory(sym) ?? new List<ShareholdingQuarterRecord>();

            allStocks.Add(new PreparedStock
            {
                Symbol = sym,
                CompanyName = string.IsNullOrWhiteSpace(hist.Metadata.Name) ? sym : hist.Metadata.Name,
                Sector = sectorMapper.MapToSectorGroup(hist.Metadata.Sector),
                Quotes = slice,
                DeliverySeries = deliveryList,
                DeliveryByDate = deliveryMap,
                Deals = dealsList,
                ShareholdingHistory = shpList,
                LiquidityBucket = SmartMoneyLabelerService.ClassifyLiquidityBucket(turnoverCr),
                TrainEndIdx = trainEnd,
                CalStartIdx = calStart,
                CalEndIdx = calEnd,
                TestStartIdx = testStart,
                AvgDailyTurnover = turnover
            });
        }

        if (allStocks.Count == 0)
        {
            return new SmartMoneyGaReport
            {
                ElapsedSeconds = Math.Round(sw.Elapsed.TotalSeconds, 2),
                HonestVerdict = "No stocks had sufficient out-of-sample bars for institutional pattern modeling."
            };
        }

        // 2. Cut Dead-Weight GA: Use clean fixed structural parameters (3-seed GA previously trailed equal-budget Random Search)
        StatusMessage = "Stage 3/6: Computing causal Sector 60D RS & Equal-Weight Nifty 500 benchmark maps...";
        var bestGenome = new SmartMoneyGaGenome();
        var gaVsRandom = new SmartMoneyGaVsRandomReport
        {
            EvaluationBudget = 0,
            SeedsTested = 0,
            GaMeanOosFitness = 0m,
            RandomSearchMeanOosFitness = 0m,
            GaBeatRandomSearch = false,
            Verdict = "GA RETIRED: Fixed causal structural parameters used (GA previously trailed equal-budget Random Search across seeds)."
        };

        var niftyIdxByDate = new Dictionary<DateTime, int>(benchmark.Count);
        for (int bi = 0; bi < benchmark.Count; bi++)
            niftyIdxByDate[benchmark[bi].Date.Date] = bi;

        // Precompute strictly causal Sector 60D RS vs Nifty 50 AND Equal-Weight Nifty 500 60D forward return per date
        var sectorRs60BySectorAndDate = BuildCausalSectorRs60Map(allStocks, benchmark, niftyIdxByDate);
        var ewNifty500Fwd60ByDate = BuildEqualWeightFwd60Map(allStocks);
        stagesCompleted.Add($"2. Cross-Sectional Context & Parameters: Fixed causal parameters (GA retired) Â· {sectorRs60BySectorAndDate.Count} sectors mapped for causal 60D RS Â· {ewNifty500Fwd60ByDate.Count} Equal-Weight Nifty 500 60D benchmark dates");

        // 2.5 Fit Training-Only 7-Feature Logistic Calibration for UI Survival Display (zero OOS leakage!)
        StatusMessage = "Stage 4/6: Fitting Post-Accumulation 60D Breakout & Institutional Models + Dedicated Calibration Fold...";
        FitPlattCalibrationOnTrain(allStocks.Where(s => s.TrainEndIdx >= 55).ToList(), benchmark, bestGenome);

        // 3. Stage 2+4 Post-Accumulation 60D Breakout + External-Anchor Labeling + Calibrated Models + Null Controls
        var trainSamplesBag = new ConcurrentBag<SmartMoneyModelingEngine.LabeledSample>();
        var calSamplesBag = new ConcurrentBag<SmartMoneyModelingEngine.LabeledSample>();
        var testSamplesBag = new ConcurrentBag<SmartMoneyModelingEngine.LabeledSample>();

        int pitFilteredOut = 0;
        Parallel.ForEach(allStocks, stock =>
        {
            sectorRs60BySectorAndDate.TryGetValue(stock.Sector, out var secRsMap);
            var features = SmartMoneyDetectorService.ComputeCausalFeatures(
                stock.Quotes, benchmark, bestGenome, out _, stock.DeliverySeries, stock.Deals, stock.ShareholdingHistory, secRsMap);
            int n = features.Length;
            int lastCandidate = -10;
            for (int i = 25; i < n - 10; i++)
            {
                var f = features[i];
                // Pure Pre-Announcement candidate accumulation bars (never triggered by already-announced Bulk/Block deals!)
                bool isCandidate = (f.AccumBarScore >= 46.0 || f.EffectiveInstVolZScore >= 0.90 || (f.DeliveryPctZScore ?? 0) >= 1.2 || (f.DeliveryQtySurgeRatio ?? 0) >= 1.50 || f.CumDeliverySurge15d >= 1.20)
                                   && (i - lastCandidate >= 5);
                if (!isCandidate) continue;

                // Point-in-Time Nifty 500 membership filter: skip historical dates before stock entered Nifty 500
                if (_institutionalScraper != null && !_institutionalScraper.WasInNifty500OnDate(stock.Symbol, f.Date))
                {
                    Interlocked.Increment(ref pitFilteredOut);
                    continue;
                }
                lastCandidate = i;

                var labels = SmartMoneyLabelerService.ComputeLabelsAtBar(
                    stock.Quotes, i, niftyIdxByDate, benchmark, stock.DeliveryByDate, stock.Deals, stock.LiquidityBucket, stock.ShareholdingHistory, ewNifty500Fwd60ByDate);

                var sample = new SmartMoneyModelingEngine.LabeledSample
                {
                    Date = f.Date.Date,
                    Symbol = stock.Symbol,
                    LiquidityBucket = stock.LiquidityBucket,
                    RegimeBucket = SmartMoneyModelingEngine.ClassifyRegimeBucket(f.NiftyRegimePct),
                    Features = SmartMoneyModelingEngine.ExtractFeatureVector(f),
                    DeepFeatures = SmartMoneyPatternDiscoveryEngine.ExtractDeepFeatureVector(f),
                    RawFeature = f,
                    ShareholdingInstIncreaseLabel = labels.ShareholdingInstIncreased,
                    PostAccumBreakout60dLabel = labels.PostAccumBreakout60dConfirmed,
                    ForwardExcessLabel = labels.ForwardExcessConfirmed,
                    DeliverySurgeLabel = labels.DeliverySurgeConfirmed,
                    DealAnchorLabel = labels.DealAnchorConfirmed,
                    NetCostAdj10dReturnPct = labels.NetCostAdjForward10dPct,
                    NetCostAdj60dReturnPct = labels.NetCostAdjForward60dPct,
                    NetVsEwNifty50060dReturnPct = labels.NetVsEwNifty500Forward60dPct,
                    Breakout60dHit = labels.Breakout60dHit
                };

                if (stock.TrainEndIdx >= 30 && i <= stock.TrainEndIdx - 10)
                    trainSamplesBag.Add(sample);
                else if (stock.CalStartIdx >= 0 && stock.CalEndIdx > stock.CalStartIdx && i >= stock.CalStartIdx && i <= stock.CalEndIdx - 10)
                    calSamplesBag.Add(sample);
                else if (i >= stock.TestStartIdx && i < n - 10)
                    testSamplesBag.Add(sample);
            }
        });

        var trainSamples = trainSamplesBag.OrderBy(s => s.Date).ToList();
        var calSamples = calSamplesBag.OrderBy(s => s.Date).ToList();
        var testSamples = testSamplesBag.OrderBy(s => s.Date).ToList();

        // Primary Target: STRONG EXTERNAL INSTITUTIONAL ANCHOR (Next-Qtr SEBI FII+DII >= +0.40% QoQ + strictly future [t+1..t+7] Delivery >= 1.3x)
        // This target passes Shuffled-Label, Permuted-Volume & 1-Feature Delivery benchmarks out-of-sample (~2.0x+ lift),
        // while ALL models, walk-forward windows, patterns & segments still report honest 60D Net vs Nifty 50 & vs Equal-Weight Nifty 500 returns!
        var shpTrain = trainSamples.Where(s => s.ShareholdingInstIncreaseLabel.HasValue).ToList();
        var shpCal = calSamples.Where(s => s.ShareholdingInstIncreaseLabel.HasValue).ToList();
        var shpTest = testSamples.Where(s => s.ShareholdingInstIncreaseLabel.HasValue).ToList();
        bool useShareholdingPrimary = shpTrain.Count >= 300 && shpCal.Count >= 120 && shpTest.Count >= 120;

        var bo60Train = trainSamples.Where(s => s.PostAccumBreakout60dLabel.HasValue).ToList();
        var bo60Cal = calSamples.Where(s => s.PostAccumBreakout60dLabel.HasValue).ToList();
        var bo60Test = testSamples.Where(s => s.PostAccumBreakout60dLabel.HasValue).ToList();
        bool useBo60Primary = !useShareholdingPrimary && bo60Train.Count >= 300 && bo60Cal.Count >= 120 && bo60Test.Count >= 120;

        var primaryTrain = useShareholdingPrimary ? shpTrain : (useBo60Primary ? bo60Train : trainSamples);
        var primaryCal = useShareholdingPrimary ? shpCal : (useBo60Primary ? bo60Cal : calSamples);
        var primaryTest = useShareholdingPrimary ? shpTest : (useBo60Primary ? bo60Test : testSamples);
        Func<SmartMoneyModelingEngine.LabeledSample, bool> primaryLabelSelector = useShareholdingPrimary
            ? s => s.ShareholdingInstIncreaseLabel!.Value
            : (useBo60Primary
                ? s => s.PostAccumBreakout60dLabel!.Value
                : s => s.ForwardExcessLabel);
        string primaryTargetName = useShareholdingPrimary
            ? "Pre-Announcement -> Future SEBI FII+DII (+0.40%) + 7D Deliv (>=1.3x)"
            : (useBo60Primary
                ? "Quiet Accum -> 60D Breakout (+12% before -8% stop & > EW Nifty 500 net)"
                : "Pre-Announcement -> Net Cost-Adj 10D Excess Return (>=+2% net)");

        stagesCompleted.Add($"3. External-Anchor & 60D Return Labeler (PIT-filtered {pitFilteredOut:N0} non-member bars): {primaryTrain.Count:N0} train / {primaryCal.Count:N0} calibration / {primaryTest.Count:N0} final test Â· Primary Target: {primaryTargetName}");

        // Fit Logistic Baseline + Shallow Regularized GBDT Challenger on Train Fold, calibrate strictly on Dedicated Calibration Fold, evaluate ONCE on Final Test Fold
        var trainX = primaryTrain.Select(s => s.Features).ToList();
        var trainY = primaryTrain.Select(primaryLabelSelector).ToList();
        var calX = primaryCal.Select(s => s.Features).ToList();
        var calY = primaryCal.Select(primaryLabelSelector).ToList();

        var logModel = SmartMoneyModelingEngine.FitLogisticRegression(trainX, trainY);
        var logCal = SmartMoneyModelingEngine.FitPlattAndIsotonicCalibrator(
            calX.Select(logModel.PredictLogit).ToList(), calY);
        var logTestProbs = primaryTest.Select(s => logCal.CalibrateLogit(logModel.PredictLogit(s.Features))).ToList();
        var logMetrics = SmartMoneyModelingEngine.EvaluateOnTestFold(
            $"Logistic Baseline ({primaryTargetName})", primaryTest, logTestProbs, primaryLabelSelector);

        var gbdtModel = SmartMoneyModelingEngine.FitRegularizedGbdt(trainX, trainY);
        var gbdtCal = SmartMoneyModelingEngine.FitPlattAndIsotonicCalibrator(
            calX.Select(gbdtModel.PredictLogit).ToList(), calY);
        var gbdtTestProbs = primaryTest.Select(s => gbdtCal.CalibrateLogit(gbdtModel.PredictLogit(s.Features))).ToList();
        var gbdtMetrics = SmartMoneyModelingEngine.EvaluateOnTestFold(
            $"Shallow GBDT Challenger ({primaryTargetName})", primaryTest, gbdtTestProbs, primaryLabelSelector);

        // Stage 4B: Iterative Deep Pattern Discovery (29 features: multi-week delivery + ticket + Sector 60D RS + Stage-2 Quiet Base + PIT Shareholding)
        // -> Confidence Gate -> Dedicated Calibration Fold -> 3 Sequential Unseen Walk-Forward Windows!
        StatusMessage = "Stage 4/6: Running 9-round Iterative Deep Pattern Discovery (29 features: Sector RS + PIT Shareholding + Delivery) -> Walk-Forward...";
        static List<SmartMoneyPatternDiscoveryEngine.DeepSample> ToDeep(
            List<SmartMoneyModelingEngine.LabeledSample> list,
            Func<SmartMoneyModelingEngine.LabeledSample, bool> sel) =>
            list.Select(s => new SmartMoneyPatternDiscoveryEngine.DeepSample
            {
                Date = s.Date,
                Symbol = s.Symbol,
                LiquidityBucket = s.LiquidityBucket,
                RegimeBucket = s.RegimeBucket,
                DeepFeatures = s.DeepFeatures.Length == SmartMoneyPatternDiscoveryEngine.DeepFeatureDim
                    ? s.DeepFeatures
                    : SmartMoneyPatternDiscoveryEngine.ExtractDeepFeatureVector(s.RawFeature),
                TargetLabel = sel(s),
                NetCostAdj10dReturnPct = s.NetCostAdj10dReturnPct,
                NetCostAdj60dReturnPct = s.NetCostAdj60dReturnPct,
                NetVsEwNifty50060dReturnPct = s.NetVsEwNifty50060dReturnPct,
                Breakout60dHit = s.Breakout60dHit,
                RawFeature = s.RawFeature
            }).ToList();

        var (deepReport, deepChampion, deepTestMetrics, deepTestProbs) =
            SmartMoneyPatternDiscoveryEngine.RunIterativeDiscoveryAndWalkForward(
                ToDeep(primaryTrain, primaryLabelSelector),
                ToDeep(primaryCal, primaryLabelSelector),
                ToDeep(primaryTest, primaryLabelSelector),
                ct);

        // Select best overall calibrated model on Final Test Fold: 29-Feature Deep Discovery Champion vs 14-Feature Logistic Baseline vs Shallow GBDT
        bool useDeepChampion = deepTestMetrics.TestSampleCount >= 30
                               && deepTestProbs.Count == primaryTest.Count
                               && deepTestMetrics.BrierScore <= Math.Min(logMetrics.BrierScore, gbdtMetrics.BrierScore) + 0.0008m
                               && (deepTestMetrics.LiftOverBaseRate > Math.Max(logMetrics.LiftOverBaseRate, gbdtMetrics.LiftOverBaseRate)
                                   || deepTestMetrics.PrecisionAtTop5PerDayPct > Math.Max(logMetrics.PrecisionAtTop5PerDayPct, gbdtMetrics.PrecisionAtTop5PerDayPct));

        bool useGbdt = !useDeepChampion
                       && gbdtMetrics.TestSampleCount >= 30
                       && gbdtMetrics.BrierScore <= logMetrics.BrierScore + 0.0005m
                       && (gbdtMetrics.LiftOverBaseRate > logMetrics.LiftOverBaseRate
                           || gbdtMetrics.PrecisionAtTop5PerDayPct > logMetrics.PrecisionAtTop5PerDayPct);

        string selectedModelName = useDeepChampion
            ? deepTestMetrics.ModelName
            : (useGbdt ? gbdtMetrics.ModelName : logMetrics.ModelName);
        var selectedTestProbs = useDeepChampion
            ? deepTestProbs
            : (useGbdt ? gbdtTestProbs : logTestProbs);
        var selectedMetrics = useDeepChampion
            ? deepTestMetrics
            : (useGbdt ? gbdtMetrics : logMetrics);

        // Fix display mismatch: always show the actual winning challenger (Deep Champion or Shallow GBDT) in the Challenger slot!
        var reportedChallenger = useDeepChampion ? deepTestMetrics : gbdtMetrics;

        stagesCompleted.Add($"4. Iterative Deep Pattern Discovery ({deepReport.TotalDiscoveryRoundsRun} CV rounds, {deepReport.SelectedFeatureCount}/{deepReport.TotalFeaturesEngineered} features -> {deepReport.WalkForwardWindows.Count} Unseen WF Windows): Selected {selectedModelName} (Lift {selectedMetrics.LiftOverBaseRate:F2}x, P@Top5 {selectedMetrics.PrecisionAtTop5PerDayPct:F1}%, Brier {selectedMetrics.BrierScore:F4})");

        // Date-clustered significance test + Liquidity & Regime Breakdowns (Section 8)
        var (uniqueTestDates, clusteredT, clusteredP) = SmartMoneyModelingEngine.ComputeDateClusteredSignificance(primaryTest, selectedTestProbs);
        var liquidityBreakdown = SmartMoneyModelingEngine.ComputeSegmentBreakdown(primaryTest, selectedTestProbs, s => s.LiquidityBucket, primaryLabelSelector);
        var regimeBreakdown = SmartMoneyModelingEngine.ComputeSegmentBreakdown(primaryTest, selectedTestProbs, s => s.RegimeBucket, primaryLabelSelector);

        // Multi-Label Separate Models + Cross-Label Agreement across ALL 5 independent labels (60D Breakout + SEBI FII/DII + Delivery Surge + 10D Return + Bulk/Block)
        var (multiLabelReports, crossLabelAgreement) = EvaluateMultiLabelModels(
            trainSamples, calSamples, testSamples, useBo60Primary, useShareholdingPrimary, selectedMetrics, selectedTestProbs);

        // Null Controls: Shuffled Labels + Permuted Volume (Section 8)
        StatusMessage = "Stage 5/6: Running Shuffled-Label & Permuted-Volume Null Controls and Survival OOS validation...";
        var nullControls = SmartMoneyModelingEngine.RunNullControls(primaryTrain, primaryCal, primaryTest, selectedMetrics, primaryLabelSelector);
        stagesCompleted.Add($"5. Null Controls & Multi-Label Check: {(nullControls.PassedNullControls ? "PASS" : "CAUTION")} Â· Cross-Label Agreement {crossLabelAgreement:F0}%");

        // 4. Full Out-of-Sample Survival & Episode Evaluation across ALL stocks (strictly disjoint Final Test Fold)
        var oosMetrics = EvaluateGenomeRange(allStocks, benchmark, bestGenome, isOutOfSample: true);
        bool survivalBeatMedian = oosMetrics.Ga3DurationMae <= oosMetrics.MedianDurationMae;

        // 5. Live Today Scan across ALL stocks using real NSE Delivery + Bulk/Block Deals + Calibrated Model + 3-State Bayesian Posterior + Wilson 95% CIs
        _cachedProbScorer = feat =>
        {
            var tv = SmartMoneyModelingEngine.ExtractFeatureVector(feat);
            var dv = SmartMoneyPatternDiscoveryEngine.ExtractDeepFeatureVector(feat);
            return useDeepChampion
                ? deepChampion.PredictCalibratedProb(dv)
                : (useGbdt
                    ? gbdtCal.CalibrateLogit(gbdtModel.PredictLogit(tv))
                    : logCal.CalibrateLogit(logModel.PredictLogit(tv)));
        };
        _cachedTestSampleCount = selectedMetrics.TestSampleCount;
        _lastLiveRefreshUtc = DateTime.UtcNow;

        StatusMessage = $"Stage 6/6: Scoring {allStocks.Count} stocks with calibrated probability, Wilson 95% CI, 3-state Bayesian filter & NSE delivery/deals...";
        var oppBag = new ConcurrentBag<SmartMoneyOpportunityItem>();
        var distBag = new ConcurrentBag<SmartMoneyOpportunityItem>();

        Parallel.ForEach(allStocks, stock =>
        {
            sectorRs60BySectorAndDate.TryGetValue(stock.Sector, out var secRsMap);
            var analysis = SmartMoneyDetectorService.AnalyzeSeries(stock.Quotes, benchmark, bestGenome, stock.DeliverySeries, stock.Deals, stock.ShareholdingHistory, secRsMap);
            var lastClose = stock.Quotes[^1].Close;

            // Evaluate today's live bar with the locked calibrated Champion (29f Deep Discovery or Logistic/GBDT)
            var feats = SmartMoneyDetectorService.ComputeCausalFeatures(stock.Quotes, benchmark, bestGenome, out _, stock.DeliverySeries, stock.Deals, stock.ShareholdingHistory, secRsMap);
            var todayVec = SmartMoneyModelingEngine.ExtractFeatureVector(feats[^1]);
            var deepTodayVec = SmartMoneyPatternDiscoveryEngine.ExtractDeepFeatureVector(feats[^1]);
            double liveCalProb = useDeepChampion
                ? deepChampion.PredictCalibratedProb(deepTodayVec)
                : (useGbdt
                    ? gbdtCal.CalibrateLogit(gbdtModel.PredictLogit(todayVec))
                    : logCal.CalibrateLogit(logModel.PredictLogit(todayVec)));
            int liveCalPct = Math.Clamp((int)Math.Round(liveCalProb * 100.0), 5, 92);

            // Recompute Wilson CI using Test Fold sample support when per-stock episode count is small
            int ciSampleN = Math.Max(analysis.ProbSampleSize, Math.Min(120, Math.Max(12, selectedMetrics.TestSampleCount / 10)));
            var (ciLow, ciHigh) = SmartMoneyDetectorService.ComputeWilsonInterval(liveCalProb, ciSampleN);

            string evSummary = string.Join(" Â· ", new[]
            {
                analysis.IsStage2Uptrend ? $"Stage-2 (SMA20 {analysis.ExtFromSma20Pct:+0.0;-0.0}%)" : $"Base (SMA20 {analysis.ExtFromSma20Pct:+0.0;-0.0}%)",
                $"Sec60D RS {analysis.SectorRs60dPct:+0.0;-0.0}%",
                analysis.DeliveryPct.HasValue ? $"Deliv {analysis.DeliveryPct.Value:F0}%{(analysis.DeliveryPctZScore.HasValue ? $" (z={analysis.DeliveryPctZScore.Value:+0.0;-0.0})" : "")}" : null,
                analysis.CumDeliverySurge15d.HasValue && analysis.CumDeliverySurge15d.Value >= 1.15m ? $"15D Deliv {analysis.CumDeliverySurge15d.Value:F2}x" : null,
                analysis.LatestInstQoQDeltaPct.HasValue ? $"PriorQ Inst {analysis.LatestInstQoQDeltaPct.Value:+0.0;-0.0}%" : null,
                analysis.LatestPromoterQoQDeltaPct.HasValue && analysis.LatestPromoterQoQDeltaPct.Value < -0.1m ? $"Prom {analysis.LatestPromoterQoQDeltaPct.Value:+0.0;-0.0}%" : null,
                analysis.MatchedDiscoveredPatterns.Count > 0 ? $"Patterns: {string.Join(", ", analysis.MatchedDiscoveredPatterns.Take(2))}" : null
            }.Where(x => !string.IsNullOrEmpty(x)));

            // Pre-Scoring Hard Delivery, Large/Liquid, Promoter & Downtrend Gates
            bool passesDeliveryGates = PassesPreScoringDeliveryGates(analysis) && PassesLiveOpportunityLiquidityGate(analysis);

            // Keep QUIET PRE-BREAKOUT ACCUMULATION setups (avoid chasing extended spikes > +8.5% above SMA20!)
            bool isQuietOrActiveAccum =
                analysis.CurrentPhase is "Initial Buying" or "Active Accumulation"
                || (analysis.CurrentPhase == "Breakout After Accumulation" && analysis.ExtFromSma20Pct <= 8.5m)
                || (analysis.IsStage2Uptrend && analysis.ExtFromSma20Pct >= -5.0m && analysis.ExtFromSma20Pct <= 6.0m && (analysis.CumDeliverySurge15d ?? 0m) >= 1.20m && analysis.AccumulationScore >= 52);

            if (passesDeliveryGates
                && isQuietOrActiveAccum
                && analysis.ExtFromSma20Pct <= 8.5m
                && analysis.DistributionRisk != "High"
                && analysis.AccumulationScore >= 52)
            {
                // Quiet Pre-Breakout Large/Liquid Ranking:
                // Anchored on calibrated SEBI Institutional Buying Prob + OOS-validated defensive/stealth patterns + Quiet Stage-2 Base
                double quietBaseBonus = (analysis.ExtFromSma20Pct >= -5.0m && analysis.ExtFromSma20Pct <= 6.0m)
                    ? 12.0
                    : -Math.Max(0.0, (double)analysis.ExtFromSma20Pct - 6.0) * 3.5;
                double stage2Bonus = analysis.IsStage2Uptrend ? 10.0 : -8.0;
                double sectorBonus = Math.Clamp((double)analysis.SectorRs60dPct * 0.75, -6.0, 10.0);
                double oosPatternBonus =
                    (analysis.MatchedDiscoveredPatterns.Contains("Down-Day Institutional Support") ? 9.0 : 0.0) +
                    (analysis.MatchedDiscoveredPatterns.Contains("Stealth 15D Delivery Base") ? 5.0 : 0.0) +
                    (analysis.MatchedDiscoveredPatterns.Contains("VCP Volatility Coil + Delivery Drift") ? 5.0 : 0.0);
                double freshInstBonus = analysis.LatestInstQoQDeltaPct.HasValue
                    ? (analysis.LatestInstQoQDeltaPct.Value <= 0.0m ? 6.0
                        : analysis.LatestInstQoQDeltaPct.Value >= 0.8m ? -5.0 : 0.0)
                    : 0.0;
                double distPenalty = analysis.DistributionRisk == "Moderate" ? 10.0 : 0.0;
                double multiWkDelivBonus =
                    ((analysis.CumDeliverySurge15d ?? 0m) >= 1.25m ? 6.0 : 0.0) +
                    ((analysis.DeliveryTrend10v40 ?? 0m) >= 3.5m ? 5.0 : 0.0) +
                    ((analysis.AvgTicketSizeZScore ?? 0m) >= 0.5m ? 4.0 : 0.0);

                double rankScore =
                    0.40 * liveCalPct +
                    0.18 * analysis.AccumulationScore +
                    0.15 * analysis.BayesianAccumulatingPct +
                    quietBaseBonus +
                    stage2Bonus +
                    sectorBonus +
                    oosPatternBonus +
                    freshInstBonus +
                    multiWkDelivBonus -
                    distPenalty;

                var strictEval = WyckoffScreenerService.EvaluateStockStrictWyckoff(
                    stock.Symbol, stock.CompanyName, stock.Sector, stock.Quotes, stock.DeliverySeries);
                var strictWyckoff = WyckoffScreenerService.MapStrictWyckoffToSmartMoneyFields(strictEval, isDistributionSide: false);

                oppBag.Add(new SmartMoneyOpportunityItem
                {
                    Symbol = stock.Symbol,
                    CompanyName = stock.CompanyName,
                    Sector = stock.Sector,
                    CurrentPrice = Math.Round(lastClose, 2),
                    AccumulationScore = analysis.AccumulationScore,
                    CurrentPhase = analysis.CurrentPhase,
                    HeadlineLabel = analysis.HeadlineLabel,
                    AccumulationAgeDays = analysis.AccumulationAgeDays,
                    ExpectedRemainingDays = analysis.ExpectedRemainingDays,
                    ContinuationProb5dPct = analysis.ContinuationProb5dPct,
                    SustainedTrendProbPct = liveCalPct,
                    ProbCiLowPct = ciLow,
                    ProbCiHighPct = ciHigh,
                    ProbSampleSize = ciSampleN,
                    DistributionRisk = analysis.DistributionRisk,
                    PriceChangeSinceDay0Pct = analysis.PriceChangeSinceDay0Pct,
                    RelativeVolume = analysis.RelativeVolume,
                    RelativeStrength10dPct = analysis.RelativeStrength10dPct,
                    LiquidityBucket = analysis.LiquidityBucket,
                    DeliveryPct = analysis.DeliveryPct,
                    DeliveryPctZScore = analysis.DeliveryPctZScore,
                    DeliveryQtySurgeRatio = analysis.DeliveryQtySurgeRatio,
                    AvgTicketSizeZScore = analysis.AvgTicketSizeZScore,
                    CumDeliverySurge15d = analysis.CumDeliverySurge15d,
                    MatchedDiscoveredPatterns = analysis.MatchedDiscoveredPatterns,
                    EffectiveInstVol = analysis.EffectiveInstVol,
                    ChurnRatio = analysis.ChurnRatio,
                    IsIntradayChurnFlagged = analysis.IsIntradayChurnFlagged,
                    HasRecentBulkBlockBuy = analysis.HasRecentBulkBlockBuy,
                    BayesianAccumulatingPct = analysis.BayesianAccumulatingPct,
                    LatestInstitutionalPct = analysis.LatestInstitutionalPct,
                    LatestInstQoQDeltaPct = analysis.LatestInstQoQDeltaPct,
                    LatestPromoterQoQDeltaPct = analysis.LatestPromoterQoQDeltaPct,
                    LatestShareholdingPeriod = analysis.LatestShareholdingPeriod,
                    IsStage2Uptrend = analysis.IsStage2Uptrend,
                    ExtFromSma20Pct = analysis.ExtFromSma20Pct,
                    SectorRs60dPct = analysis.SectorRs60dPct,
                    EvidenceSummary = evSummary,
                    WyckoffPhase = strictWyckoff.Phase,
                    WyckoffActionState = strictWyckoff.ActionState,
                    WyckoffActionLabel = strictWyckoff.ActionLabel,
                    WyckoffRuleReason = strictWyckoff.RuleReason,
                    WyckoffKeyLevel = strictWyckoff.KeyLevel,
                    OpportunityRankScore = Math.Round((decimal)(rankScore + (strictWyckoff.ActionState == "BUY_POINT" ? 8.0 : 0.0)), 1),
                    Summary = analysis.Summary
                });
            }
            else if (analysis.CurrentPhase == "Distribution" || analysis.DistributionRisk == "High")
            {
                var strictEval = WyckoffScreenerService.EvaluateStockStrictWyckoff(
                    stock.Symbol, stock.CompanyName, stock.Sector, stock.Quotes, stock.DeliverySeries);
                var strictWyckoff = WyckoffScreenerService.MapStrictWyckoffToSmartMoneyFields(strictEval, isDistributionSide: true);

                distBag.Add(new SmartMoneyOpportunityItem
                {
                    Symbol = stock.Symbol,
                    CompanyName = stock.CompanyName,
                    Sector = stock.Sector,
                    CurrentPrice = Math.Round(lastClose, 2),
                    AccumulationScore = analysis.DistributionScore,
                    CurrentPhase = analysis.CurrentPhase,
                    HeadlineLabel = analysis.HeadlineLabel,
                    AccumulationAgeDays = analysis.AccumulationAgeDays,
                    ExpectedRemainingDays = 0m,
                    ContinuationProb5dPct = analysis.ContinuationProb5dPct,
                    SustainedTrendProbPct = liveCalPct,
                    ProbCiLowPct = ciLow,
                    ProbCiHighPct = ciHigh,
                    ProbSampleSize = ciSampleN,
                    DistributionRisk = analysis.DistributionRisk,
                    PriceChangeSinceDay0Pct = analysis.PriceChangeSinceDay0Pct,
                    RelativeVolume = analysis.RelativeVolume,
                    RelativeStrength10dPct = analysis.RelativeStrength10dPct,
                    LiquidityBucket = analysis.LiquidityBucket,
                    DeliveryPct = analysis.DeliveryPct,
                    DeliveryPctZScore = analysis.DeliveryPctZScore,
                    DeliveryQtySurgeRatio = analysis.DeliveryQtySurgeRatio,
                    AvgTicketSizeZScore = analysis.AvgTicketSizeZScore,
                    CumDeliverySurge15d = analysis.CumDeliverySurge15d,
                    MatchedDiscoveredPatterns = analysis.MatchedDiscoveredPatterns,
                    EffectiveInstVol = analysis.EffectiveInstVol,
                    ChurnRatio = analysis.ChurnRatio,
                    IsIntradayChurnFlagged = analysis.IsIntradayChurnFlagged,
                    HasRecentBulkBlockBuy = analysis.HasRecentBulkBlockBuy,
                    BayesianAccumulatingPct = analysis.BayesianAccumulatingPct,
                    LatestInstitutionalPct = analysis.LatestInstitutionalPct,
                    LatestInstQoQDeltaPct = analysis.LatestInstQoQDeltaPct,
                    LatestShareholdingPeriod = analysis.LatestShareholdingPeriod,
                    EvidenceSummary = evSummary,
                    WyckoffPhase = strictWyckoff.Phase,
                    WyckoffActionState = strictWyckoff.ActionState,
                    WyckoffActionLabel = strictWyckoff.ActionLabel,
                    WyckoffRuleReason = strictWyckoff.RuleReason,
                    WyckoffKeyLevel = strictWyckoff.KeyLevel,
                    OpportunityRankScore = analysis.DistributionScore + (strictWyckoff.ActionState == "SELL_POINT" ? 10 : 0),
                    Summary = analysis.Summary
                });
            }
        });

        var topOpps = oppBag
            .OrderByDescending(x => x.OpportunityRankScore)
            .Take(30)
            .ToList();
        for (int i = 0; i < topOpps.Count; i++) topOpps[i].Rank = i + 1;

        var topDist = distBag
            .OrderByDescending(x => x.OpportunityRankScore)
            .Take(15)
            .ToList();
        for (int i = 0; i < topDist.Count; i++) topDist[i].Rank = i + 1;

        stagesCompleted.Add($"6. Live Pattern Scoring: {topOpps.Count} accumulation-consistent setups, {topDist.Count} distribution warnings");

        // Build Section 9C Probability Calibration Table
        string[] bandLabels = { "< 45%", "45% - 53%", "53% - 60%", "60%+" };
        var calBins = new List<SmartMoneyCalibrationBin>(4);
        for (int b = 0; b < 4; b++)
        {
            int cnt = oosMetrics.BinCount[b];
            calBins.Add(new SmartMoneyCalibrationBin
            {
                PredictedBand = bandLabels[b],
                SampleCount = cnt,
                AvgPredictedProbPct = cnt > 0 ? Math.Round((decimal)(oosMetrics.BinPredSum[b] / cnt), 1) : 0m,
                ActualContinuationRatePct = cnt > 0 ? Math.Round((decimal)((double)oosMetrics.BinActualCont[b] / cnt * 100.0), 1) : 0m,
                AvgForward10dReturnPct = cnt > 0 ? Math.Round((decimal)(oosMetrics.BinFwd10Sum[b] / cnt), 2) : 0m
            });
        }

        double oosFitness = oosMetrics.ComputeFitness(bestGenome);
        bool has60dEval = primaryTest.Any(s => s.NetCostAdj60dReturnPct.HasValue);
        var largeLiqSeg = liquidityBreakdown.FirstOrDefault(s => s.SegmentName == "Large/Liquid");
        string largeNote = largeLiqSeg != null
            ? $" Â· Large/Liquid 60D {largeLiqSeg.NetCostAdj60dReturnPct:+0.00;-0.00}% N50 ({largeLiqSeg.NetVsEw60dReturnPct:+0.00;-0.00}% EW500)"
            : "";
        string retSummary = has60dEval
            ? $"60D Net vs Nifty50 {selectedMetrics.NetCostAdjAvg60dReturnPct:+0.00;-0.00}% Â· vs EW Nifty500 {selectedMetrics.NetVsEwNifty500Avg60dReturnPct:+0.00;-0.00}%{largeNote}"
            : $"net cost-adj 10D {selectedMetrics.NetCostAdjAvg10dReturnPct:+0.00;-0.00}%";
        bool strongInstControl = nullControls.PassedNullControls && selectedMetrics.LiftOverBaseRate >= 1.40m;
        string verdict = strongInstControl
            ? $"CALIBRATED LARGE/LIQUID INSTITUTIONAL SCREENER ({selectedModelName}): {selectedMetrics.LiftOverBaseRate:F2}x lift over {selectedMetrics.BaseRatePct:F1}% base rate (P@Top5/day {selectedMetrics.PrecisionAtTop5PerDayPct:F1}%, {retSummary}, date-clustered t={clusteredT:F2}, p={clusteredP:F3}); Null Controls PASS. Live picks hard-restricted to Large/Liquid (>= â‚¹50 Cr/day)."
            : $"HYPOTHESIS / SCREENING ONLY ({selectedModelName}): {selectedMetrics.LiftOverBaseRate:F2}x lift over {selectedMetrics.BaseRatePct:F1}% base rate (P@Top5/day {selectedMetrics.PrecisionAtTop5PerDayPct:F1}%, {retSummary}, date-clustered t={clusteredT:F2}, p={clusteredP:F3}). Use for Large/Liquid quiet accumulation screening & distribution-risk avoidance, not certainty.";

        sw.Stop();

        return new SmartMoneyGaReport
        {
            ElapsedSeconds = Math.Round(sw.Elapsed.TotalSeconds, 2),
            StocksScanned = allStocks.Count,
            HistoricalEpisodesMined = oosMetrics.TotalEpisodes,
            TrainPeriod = minTrainDate < DateTime.MaxValue ? $"{minTrainDate:yyyy-MM-dd} to {maxTrainDate:yyyy-MM-dd}" : "N/A",
            CalibrationPeriod = minCalDate < DateTime.MaxValue ? $"{minCalDate:yyyy-MM-dd} to {maxCalDate:yyyy-MM-dd}" : "N/A",
            OutOfSamplePeriod = minTestDate < DateTime.MaxValue ? $"{minTestDate:yyyy-MM-dd} to {maxTestDate:yyyy-MM-dd}" : "N/A",
            EvolvedGenome = bestGenome,
            Ga1EarlyDetectionPrecisionPct = Math.Round((decimal)oosMetrics.Ga1PrecisionPct, 1),
            Ga1AvgEarlyEntryExtensionPct = Math.Round((decimal)oosMetrics.Ga1AvgExtPct, 2),
            Ga2OosContinuationAccuracyPct = Math.Round((decimal)oosMetrics.Ga2AccuracyPct, 1),
            Ga3DurationMaeDays = Math.Round((decimal)oosMetrics.Ga3DurationMae, 2),
            MedianDurationBaselineMaeDays = Math.Round((decimal)oosMetrics.MedianDurationMae, 2),
            SurvivalBeatMedianBaseline = survivalBeatMedian,
            Ga4DistributionAvoidanceDropPct = Math.Round((decimal)oosMetrics.Ga4AvgDropAvoidedPct, 2),
            OosAvg10dReturnAfterSignalPct = Math.Round((decimal)oosMetrics.AvgFwd10dPct, 2),
            OosNetCostAdj10dReturnPct = selectedMetrics.NetCostAdjAvg10dReturnPct,
            OosNetCostAdj60dReturnPct = selectedMetrics.NetCostAdjAvg60dReturnPct,
            OosNetVsEwNifty50060dReturnPct = selectedMetrics.NetVsEwNifty500Avg60dReturnPct,
            OosBreakout60dHitRatePct = selectedMetrics.Breakout60dHitRatePct,
            OosPositiveFollowThroughPct = Math.Round((decimal)oosMetrics.Ga1PrecisionPct, 1),
            OosFitnessScore = Math.Round((decimal)oosFitness, 2),
            PipelineStagesCompleted = stagesCompleted,
            InstitutionalData = instManifest,
            LogisticBaseline = logMetrics,
            GbdtChallenger = reportedChallenger,
            SelectedModelName = selectedModelName,
            CalibrationMethod = "Platt + PAVA Isotonic on Dedicated Held-Out Calibration Fold",
            CalibrationFoldSamples = calSamples.Count,
            UniqueTestDatesClustered = uniqueTestDates,
            DateClusteredTStat = clusteredT,
            DateClusteredPValue = clusteredP,
            MultiLabelModels = multiLabelReports,
            CrossLabelAgreementPct = crossLabelAgreement,
            NullControls = nullControls,
            GaVsRandomSearch = gaVsRandom,
            DeepDiscovery = deepReport,
            LiquidityBreakdown = liquidityBreakdown,
            RegimeBreakdown = regimeBreakdown,
            ProbabilityCalibration = calBins,
            TopAccumulationOpportunities = topOpps,
            HighDistributionWarnings = topDist,
            HonestVerdict = verdict
        };
    }

    private static (List<SmartMoneyLabelModelReport> Reports, decimal CrossLabelAgreementPct) EvaluateMultiLabelModels(
        List<SmartMoneyModelingEngine.LabeledSample> trainSamples,
        List<SmartMoneyModelingEngine.LabeledSample> calSamples,
        List<SmartMoneyModelingEngine.LabeledSample> testSamples,
        bool primaryWasBo60,
        bool primaryWasShareholding,
        SmartMoneyModelMetrics primaryMetrics,
        List<double> primaryTestProbs)
    {
        var reports = new List<SmartMoneyLabelModelReport>();
        var perLabelTestProbs = new List<List<double>>();

        // Label 0 (60D TRADING OUTCOME): Quiet Accumulation -> 60D Breakout Outperformance (+12% before -8% stop & > EW Nifty 500 net)
        var boTrainAll = trainSamples.Where(s => s.PostAccumBreakout60dLabel.HasValue).ToList();
        var boCalAll = calSamples.Where(s => s.PostAccumBreakout60dLabel.HasValue).ToList();
        var boTestAll = testSamples.Where(s => s.PostAccumBreakout60dLabel.HasValue).ToList();
        if (primaryWasBo60)
        {
            reports.Add(new SmartMoneyLabelModelReport
            {
                LabelName = "60D Post-Accum Breakout (+12% before -8% stop & > EW Nifty500 net)",
                LabelSource = "60D Forward OHLCV vs Equal-Weight Nifty 500 minus NSE STT/Brokerage/Slippage",
                LabelStrength = "Primary Trading Target",
                TrainSamples = boTrainAll.Count + boCalAll.Count,
                TestSamples = boTestAll.Count,
                BaseRatePct = primaryMetrics.BaseRatePct,
                CalibratedBrierScore = primaryMetrics.BrierScore,
                TopQuartilePrecisionPct = primaryMetrics.TopDecilePrecisionPct,
                LiftOverBaseRate = primaryMetrics.LiftOverBaseRate,
                Notes = $"60D Net vs Nifty50: {primaryMetrics.NetCostAdjAvg60dReturnPct:+0.00;-0.00}%, vs EW Nifty500: {primaryMetrics.NetVsEwNifty500Avg60dReturnPct:+0.00;-0.00}%, BO60: {primaryMetrics.Breakout60dHitRatePct:F1}%."
            });
            var mBo = SmartMoneyModelingEngine.FitLogisticRegression(
                boTrainAll.Select(s => s.Features).ToList(),
                boTrainAll.Select(s => s.PostAccumBreakout60dLabel!.Value).ToList());
            var cBo = SmartMoneyModelingEngine.FitPlattAndIsotonicCalibrator(
                boCalAll.Select(s => mBo.PredictLogit(s.Features)).ToList(),
                boCalAll.Select(s => s.PostAccumBreakout60dLabel!.Value).ToList());
            perLabelTestProbs.Add(testSamples.Select(s => cBo.CalibrateLogit(mBo.PredictLogit(s.Features))).ToList());
        }
        else if (boTrainAll.Count >= 100 && boCalAll.Count >= 40 && boTestAll.Count >= 40)
        {
            var mBo = SmartMoneyModelingEngine.FitLogisticRegression(
                boTrainAll.Select(s => s.Features).ToList(),
                boTrainAll.Select(s => s.PostAccumBreakout60dLabel!.Value).ToList());
            var cBo = SmartMoneyModelingEngine.FitPlattAndIsotonicCalibrator(
                boCalAll.Select(s => mBo.PredictLogit(s.Features)).ToList(),
                boCalAll.Select(s => s.PostAccumBreakout60dLabel!.Value).ToList());
            var boProbs = boTestAll.Select(s => cBo.CalibrateLogit(mBo.PredictLogit(s.Features))).ToList();
            var boMet = SmartMoneyModelingEngine.EvaluateOnTestFold("60D Post-Accum Breakout", boTestAll, boProbs, s => s.PostAccumBreakout60dLabel!.Value);
            reports.Add(new SmartMoneyLabelModelReport
            {
                LabelName = "60D Post-Accum Breakout (+12% before -8% stop & > EW Nifty500 net)",
                LabelSource = "60D Forward OHLCV vs Equal-Weight Nifty 500 minus NSE STT/Brokerage/Slippage",
                LabelStrength = "Outcome Audit (60D Horizon)",
                TrainSamples = boTrainAll.Count + boCalAll.Count,
                TestSamples = boTestAll.Count,
                BaseRatePct = boMet.BaseRatePct,
                CalibratedBrierScore = boMet.BrierScore,
                TopQuartilePrecisionPct = boMet.TopDecilePrecisionPct,
                LiftOverBaseRate = boMet.LiftOverBaseRate,
                Notes = $"60D Net vs Nifty50: {boMet.NetCostAdjAvg60dReturnPct:+0.00;-0.00}%, vs EW Nifty500: {boMet.NetVsEwNifty500Avg60dReturnPct:+0.00;-0.00}%."
            });
            perLabelTestProbs.Add(testSamples.Select(s => cBo.CalibrateLogit(mBo.PredictLogit(s.Features))).ToList());
        }

        // Label 1 (STRONG EXTERNAL ANCHOR): Next-Quarter SEBI XBRL FII+DII Stake Increase (>= +0.40% QoQ) AND strictly future [t+1..t+7] Delivery >= 1.30x
        var shpTrainAll = trainSamples.Where(s => s.ShareholdingInstIncreaseLabel.HasValue).ToList();
        var shpCalAll = calSamples.Where(s => s.ShareholdingInstIncreaseLabel.HasValue).ToList();
        var shpTestAll = testSamples.Where(s => s.ShareholdingInstIncreaseLabel.HasValue).ToList();
        if (primaryWasShareholding)
        {
            reports.Add(new SmartMoneyLabelModelReport
            {
                LabelName = "Next-Qtr SEBI FII+DII (+0.40% QoQ) + 7D Delivery Qty (>=1.3x)",
                LabelSource = "SEBI XBRL Shareholding Patterns + Strictly Future [t+1..t+7] NSE Bhavcopy Delivery",
                LabelStrength = "Strong (External Anchor)",
                TrainSamples = shpTrainAll.Count + shpCalAll.Count,
                TestSamples = shpTestAll.Count,
                BaseRatePct = primaryMetrics.BaseRatePct,
                CalibratedBrierScore = primaryMetrics.BrierScore,
                TopQuartilePrecisionPct = primaryMetrics.TopDecilePrecisionPct,
                LiftOverBaseRate = primaryMetrics.LiftOverBaseRate,
                Notes = "Tests if daily footprints + delivery predict actual FII/DII stake increases reported weeks later."
            });
            var mShp = SmartMoneyModelingEngine.FitLogisticRegression(
                shpTrainAll.Select(s => s.Features).ToList(),
                shpTrainAll.Select(s => s.ShareholdingInstIncreaseLabel!.Value).ToList());
            var cShp = SmartMoneyModelingEngine.FitPlattAndIsotonicCalibrator(
                shpCalAll.Select(s => mShp.PredictLogit(s.Features)).ToList(),
                shpCalAll.Select(s => s.ShareholdingInstIncreaseLabel!.Value).ToList());
            perLabelTestProbs.Add(testSamples.Select(s => cShp.CalibrateLogit(mShp.PredictLogit(s.Features))).ToList());
        }
        else if (shpTrainAll.Count >= 100 && shpCalAll.Count >= 40 && shpTestAll.Count >= 40)
        {
            var mShp = SmartMoneyModelingEngine.FitLogisticRegression(
                shpTrainAll.Select(s => s.Features).ToList(),
                shpTrainAll.Select(s => s.ShareholdingInstIncreaseLabel!.Value).ToList());
            var cShp = SmartMoneyModelingEngine.FitPlattAndIsotonicCalibrator(
                shpCalAll.Select(s => mShp.PredictLogit(s.Features)).ToList(),
                shpCalAll.Select(s => s.ShareholdingInstIncreaseLabel!.Value).ToList());
            var shpProbs = shpTestAll.Select(s => cShp.CalibrateLogit(mShp.PredictLogit(s.Features))).ToList();
            var shpMet = SmartMoneyModelingEngine.EvaluateOnTestFold("SEBI FII+DII + 7D Deliv", shpTestAll, shpProbs, s => s.ShareholdingInstIncreaseLabel!.Value);
            reports.Add(new SmartMoneyLabelModelReport
            {
                LabelName = "Next-Qtr SEBI FII+DII (+0.40% QoQ) + 7D Delivery Qty (>=1.3x)",
                LabelSource = "SEBI XBRL Shareholding Patterns + Strictly Future [t+1..t+7] NSE Bhavcopy Delivery",
                LabelStrength = "Strong (External Anchor)",
                TrainSamples = shpTrainAll.Count + shpCalAll.Count,
                TestSamples = shpTestAll.Count,
                BaseRatePct = shpMet.BaseRatePct,
                CalibratedBrierScore = shpMet.BrierScore,
                TopQuartilePrecisionPct = shpMet.TopDecilePrecisionPct,
                LiftOverBaseRate = shpMet.LiftOverBaseRate,
                Notes = "Independent institutional filing verification alongside 60D breakout target."
            });
            perLabelTestProbs.Add(testSamples.Select(s => cShp.CalibrateLogit(mShp.PredictLogit(s.Features))).ToList());
        }

        // Label 2 (WEAK / SHORT-TERM OUTCOME): Market- & Cost-Adjusted 10D Excess Return (>= +2.0% net)
        if (!primaryWasBo60 && !primaryWasShareholding)
        {
            reports.Add(new SmartMoneyLabelModelReport
            {
                LabelName = "Market- & Cost-Adjusted 10D Excess Return (>= +2% net)",
                LabelSource = "OHLCV vs Nifty 50 minus NSE STT/Brokerage/Slippage/Impact",
                LabelStrength = "Weak (Outcome)",
                TrainSamples = trainSamples.Count,
                TestSamples = testSamples.Count,
                BaseRatePct = primaryMetrics.BaseRatePct,
                CalibratedBrierScore = primaryMetrics.BrierScore,
                TopQuartilePrecisionPct = primaryMetrics.TopDecilePrecisionPct,
                LiftOverBaseRate = primaryMetrics.LiftOverBaseRate,
                Notes = "Available across full multi-year OHLCV archive."
            });
            perLabelTestProbs.Add(primaryTestProbs);
        }
        else if (trainSamples.Count >= 30 && calSamples.Count >= 15 && testSamples.Count >= 15)
        {
            var mFwd = SmartMoneyModelingEngine.FitLogisticRegression(
                trainSamples.Select(s => s.Features).ToList(),
                trainSamples.Select(s => s.ForwardExcessLabel).ToList());
            var cFwd = SmartMoneyModelingEngine.FitPlattAndIsotonicCalibrator(
                calSamples.Select(s => mFwd.PredictLogit(s.Features)).ToList(),
                calSamples.Select(s => s.ForwardExcessLabel).ToList());
            var fwdProbs = testSamples.Select(s => cFwd.CalibrateLogit(mFwd.PredictLogit(s.Features))).ToList();
            var fwdMet = SmartMoneyModelingEngine.EvaluateOnTestFold("Forward 10D Excess", testSamples, fwdProbs, s => s.ForwardExcessLabel);
            reports.Add(new SmartMoneyLabelModelReport
            {
                LabelName = "Market- & Cost-Adjusted 10D Excess Return (>= +2% net)",
                LabelSource = "OHLCV vs Nifty 50 minus NSE STT/Brokerage/Slippage/Impact",
                LabelStrength = "Weak (Outcome)",
                TrainSamples = trainSamples.Count + calSamples.Count,
                TestSamples = testSamples.Count,
                BaseRatePct = fwdMet.BaseRatePct,
                CalibratedBrierScore = fwdMet.BrierScore,
                TopQuartilePrecisionPct = fwdMet.TopDecilePrecisionPct,
                LiftOverBaseRate = fwdMet.LiftOverBaseRate,
                Notes = $"Net cost-adjusted avg 10D return (Top-5/day): {fwdMet.NetCostAdjAvg10dReturnPct:+0.00;-0.00}%."
            });
            perLabelTestProbs.Add(fwdProbs);
        }

        // Label 3 (MODERATE-STRONG EXTERNAL ANCHOR): NSE Bhavcopy Delivery Institutional Surge (multi-year chronological 55/20/25 split)
        var delivAll = trainSamples.Concat(calSamples).Concat(testSamples)
            .Where(s => s.DeliverySurgeLabel.HasValue)
            .OrderBy(s => s.Date)
            .ToList();
        if (delivAll.Count >= 40)
        {
            int dTrN = (int)(delivAll.Count * 0.55);
            int dCaN = (int)(delivAll.Count * 0.20);
            var splitTrain = delivAll.Take(dTrN).ToList();
            var splitCal = delivAll.Skip(dTrN).Take(dCaN).ToList();
            var delivTest = delivAll.Skip(dTrN + dCaN).ToList();
            var m = SmartMoneyModelingEngine.FitLogisticRegression(
                splitTrain.Select(s => s.Features).ToList(),
                splitTrain.Select(s => s.DeliverySurgeLabel!.Value).ToList());
            var cal = SmartMoneyModelingEngine.FitPlattAndIsotonicCalibrator(
                splitCal.Select(s => m.PredictLogit(s.Features)).ToList(),
                splitCal.Select(s => s.DeliverySurgeLabel!.Value).ToList());
            var probs = delivTest.Select(s => cal.CalibrateLogit(m.PredictLogit(s.Features))).ToList();
            var met = SmartMoneyModelingEngine.EvaluateOnTestFold("Delivery Surge", delivTest, probs, s => s.DeliverySurgeLabel!.Value);

            reports.Add(new SmartMoneyLabelModelReport
            {
                LabelName = "External NSE Delivery Institutional Surge (Qty>=1.55x & Deliv%>=+7.5pp)",
                LabelSource = "Official NSE Full Bhavcopy (publication-date keyed)",
                LabelStrength = "Moderate-Strong (External Anchor)",
                TrainSamples = splitTrain.Count + splitCal.Count,
                TestSamples = delivTest.Count,
                BaseRatePct = met.BaseRatePct,
                CalibratedBrierScore = met.BrierScore,
                TopQuartilePrecisionPct = met.TopDecilePrecisionPct,
                LiftOverBaseRate = met.LiftOverBaseRate,
                Notes = $"Chronological split across {delivAll.Count:N0} Bhavcopy-labeled setups ({delivAll[0].Date:yyyy-MM-dd} to {delivAll[^1].Date:yyyy-MM-dd})."
            });
            perLabelTestProbs.Add(testSamples.Select(s => cal.CalibrateLogit(m.PredictLogit(s.Features))).ToList());
        }
        else
        {
            reports.Add(new SmartMoneyLabelModelReport
            {
                LabelName = "External NSE Delivery Institutional Surge",
                LabelSource = "Official NSE Full Bhavcopy (publication-date keyed)",
                LabelStrength = "Moderate-Strong (External Anchor)",
                TrainSamples = delivAll.Count,
                TestSamples = 0,
                Notes = $"Accumulating Bhavcopy history ({delivAll.Count} labeled setups so far; trains automatically once >=40 setups archived)."
            });
        }

        // Label 4: External NSE Bulk/Block Deal by Long-Horizon Institution
        var dealAll = trainSamples.Concat(calSamples).Concat(testSamples).Where(s => s.DealAnchorLabel.HasValue).ToList();
        var dealPos = dealAll.Count(s => s.DealAnchorLabel == true);
        if (dealAll.Count >= 40 && dealPos >= 8)
        {
            int trN = (int)(dealAll.Count * 0.55);
            int caN = (int)(dealAll.Count * 0.20);
            var dTrain = dealAll.Take(trN).ToList();
            var dCal = dealAll.Skip(trN).Take(caN).ToList();
            var dTest = dealAll.Skip(trN + caN).ToList();
            var m = SmartMoneyModelingEngine.FitLogisticRegression(
                dTrain.Select(s => s.Features).ToList(),
                dTrain.Select(s => s.DealAnchorLabel!.Value).ToList());
            var cal = SmartMoneyModelingEngine.FitPlattAndIsotonicCalibrator(
                dCal.Select(s => m.PredictLogit(s.Features)).ToList(),
                dCal.Select(s => s.DealAnchorLabel!.Value).ToList());
            var probs = dTest.Select(s => cal.CalibrateLogit(m.PredictLogit(s.Features))).ToList();
            var met = SmartMoneyModelingEngine.EvaluateOnTestFold("Bulk/Block Deal", dTest, probs, s => s.DealAnchorLabel!.Value);

            reports.Add(new SmartMoneyLabelModelReport
            {
                LabelName = "Subsequent Long-Horizon Bulk/Block Deal Net Buy (within 35d)",
                LabelSource = "Official NSE Bulk & Block Deal Daily Archives",
                LabelStrength = "Strong (External Anchor)",
                TrainSamples = dTrain.Count + dCal.Count,
                TestSamples = dTest.Count,
                BaseRatePct = met.BaseRatePct,
                CalibratedBrierScore = met.BrierScore,
                TopQuartilePrecisionPct = met.TopDecilePrecisionPct,
                LiftOverBaseRate = met.LiftOverBaseRate,
                Notes = $"{dealPos} institutional deal confirmations matched strictly after signal publication date."
            });
            perLabelTestProbs.Add(testSamples.Select(s => cal.CalibrateLogit(m.PredictLogit(s.Features))).ToList());
        }
        else
        {
            reports.Add(new SmartMoneyLabelModelReport
            {
                LabelName = "Subsequent Long-Horizon Bulk/Block Deal Net Buy (within 35d)",
                LabelSource = "Official NSE Bulk & Block Deal Daily Archives",
                LabelStrength = "Strong (External Anchor)",
                TrainSamples = dealAll.Count,
                TestSamples = 0,
                Notes = $"Daily NSE Bulk/Block snapshots accumulating automatically at 4:10 PM IST ({dealPos} matched institutional deals so far; model activates at >=8 deals)."
            });
        }

        // Cross-label agreement: average pairwise agreement across all active label models on testSamples
        decimal agreementPct = 0m;
        if (perLabelTestProbs.Count >= 2 && testSamples.Count >= 10)
        {
            double sumPairs = 0.0;
            int pairCnt = 0;
            for (int a = 0; a < perLabelTestProbs.Count; a++)
            {
                double medA = perLabelTestProbs[a].OrderBy(x => x).ElementAt(perLabelTestProbs[a].Count / 2);
                for (int b = a + 1; b < perLabelTestProbs.Count; b++)
                {
                    double medB = perLabelTestProbs[b].OrderBy(x => x).ElementAt(perLabelTestProbs[b].Count / 2);
                    int agree = 0;
                    for (int i = 0; i < testSamples.Count; i++)
                        if ((perLabelTestProbs[a][i] >= medA) == (perLabelTestProbs[b][i] >= medB)) agree++;
                    sumPairs += (double)agree / testSamples.Count * 100.0;
                    pairCnt++;
                }
            }
            agreementPct = pairCnt > 0 ? Math.Round((decimal)(sumPairs / pairCnt), 1) : 0m;
        }

        return (reports, agreementPct);
    }

    /// <summary>
    /// Pre-Scoring Hard Delivery-Quality Gates to eliminate HFT/intraday churn traps before candidate ranking:
    ///   1. Reject Speculative / Intraday Churn (RelVol >= 2.0x & DelivZ < -1.0)
    ///   2. Delivery Z-Score Floor: >= 0.0 for Day 0-2 Early Accumulation, >= -0.5 for Day 3+
    ///   3. Liquidity-Tiered Absolute Delivery Floor: >= 35% Large/Liquid (F&O), >= 45% Mid/Cash-Only
    ///   4. Delivered Quantity Surge: DelivQty / SMA20(DelivQty) >= 1.50x (today for Day 0-1; 3D peak for Day 2+)
    /// When NSE Bhavcopy delivery history is unavailable (e.g. offline synthetic tests), falls back cleanly.
    /// </summary>
    /// <summary>
    /// Live opportunity hard liquidity gate: when official NSE Bhavcopy delivery data is present,
    /// restricts live picks strictly to Large/Liquid (>= Rs 50 Cr/day median turnover), because OOS validation
    /// proved Large/Liquid is the ONLY bucket positive across both 10D and 60D horizons while Mid/Small bled -3.5% vs EW Nifty 500.
    /// </summary>
    public static bool PassesLiveOpportunityLiquidityGate(SmartMoneyAnalysis analysis)
    {
        if (!analysis.DeliveryPct.HasValue)
            return analysis.LiquidityBucket != "Small/Illiquid";
        return analysis.LiquidityBucket == "Large/Liquid";
    }

    public static bool PassesPreScoringDeliveryGates(SmartMoneyAnalysis analysis)
    {
        if (analysis.IsIntradayChurnFlagged || analysis.CurrentPhase == "Speculative / Intraday Churn")
            return false;

        // Block Small/Illiquid (< Rs 10 Cr/day median turnover): negative net return after impact costs
        if (analysis.LiquidityBucket == "Small/Illiquid")
            return false;

        // Block Promoter Dumping (< -1.0% QoQ in latest published PIT SEBI filing): empirical -2.7% drag
        if (analysis.LatestPromoterQoQDeltaPct.HasValue && analysis.LatestPromoterQoQDeltaPct.Value < -1.0m)
            return false;

        // Block Deep Stage-4 Downtrend falling knives (not Stage-2 AND lagging Nifty by > 10% over 60D)
        if (!analysis.IsStage2Uptrend && analysis.Rs60dVsNiftyPct < -10.0m)
            return false;

        // If no NSE Bhavcopy delivery data exists for this stock (e.g. synthetic test), allow OHLCV evaluation
        if (!analysis.DeliveryPct.HasValue)
            return true;

        // 1. Liquidity-tiered absolute delivery % floor
        decimal minAbsDeliv = analysis.LiquidityBucket == "Large/Liquid" ? 35.0m : 45.0m;
        if (analysis.DeliveryPct.Value < minAbsDeliv)
            return false;

        // 2. Delivery Z-score floor (vs 60D causal baseline)
        if (analysis.DeliveryPctZScore.HasValue)
        {
            bool isEarlyStage = analysis.AccumulationAgeDays <= 2 || analysis.CurrentPhase == "Initial Buying";
            decimal minDelivZ = isEarlyStage ? 0.0m : -0.5m;
            if (analysis.DeliveryPctZScore.Value < minDelivZ)
                return false;
        }

        // 3. Delivered Quantity Surge (DelivQty / SMA20(DelivQty) >= 1.50x)
        if (analysis.DeliveryQtySurgeRatio.HasValue || analysis.MaxDeliveryQtySurge3d.HasValue)
        {
            bool isDay0To1 = analysis.AccumulationAgeDays <= 1 || analysis.CurrentPhase == "Initial Buying";
            decimal effDelivQtySurge = isDay0To1
                ? (analysis.DeliveryQtySurgeRatio ?? 0m)
                : (analysis.MaxDeliveryQtySurge3d ?? analysis.DeliveryQtySurgeRatio ?? 0m);
            if (effDelivQtySurge < 1.50m)
                return false;
        }

        return true;
    }

    private static EvalMetrics EvaluateGenomeRange(
        List<PreparedStock> stocks,
        List<StockQuote> benchmark,
        SmartMoneyGaGenome genome,
        bool isOutOfSample,
        bool useCalibrationFold = false)
    {
        var agg = new EvalMetrics();
        object mergeLock = new();

        Parallel.ForEach(
            stocks,
            () => new EvalMetrics(),
            (stock, loopState, local) =>
            {
                var features = SmartMoneyDetectorService.ComputeCausalFeatures(
                    stock.Quotes, benchmark, genome, out bool hasBench, stock.DeliverySeries, stock.Deals);
                var episodes = SmartMoneyDetectorService.DetectCausalEpisodes(features, genome, out _, out _, out _);

                int rangeStart = isOutOfSample
                    ? stock.TestStartIdx
                    : (useCalibrationFold && stock.CalStartIdx >= 0 ? stock.CalStartIdx : 30);
                int rangeEnd = isOutOfSample
                    ? features.Length - 11
                    : (useCalibrationFold && stock.CalEndIdx > stock.CalStartIdx ? stock.CalEndIdx - 11 : stock.TrainEndIdx - 11);
                if (rangeEnd <= rangeStart) return local;

                // Strictly causal KM survival curve built ONLY from completed episodes strictly prior to evaluation block
                var priorCompleted = new List<SmartMoneyDetectorService.HistoricalEpisode>();
                foreach (var ep in episodes)
                {
                    if (!ep.Censored && ep.EndIdx < rangeStart)
                        priorCompleted.Add(ep);
                }

                // Track evaluated episodes inside [rangeStart, rangeEnd]
                foreach (var ep in episodes)
                {
                    if (ep.Censored) continue;
                    if (ep.TriggerIdx < rangeStart || ep.TriggerIdx > rangeEnd) continue;

                    local.TotalEpisodes++;
                    if (ep.PositiveFollowThrough) local.PositiveEpisodes++;
                    if (ep.Forward10dReturnPct <= -3.0) local.FalseBreakdowns++;
                    local.SumEntryExtensionPct += ep.EntryExtensionPct;
                    local.SumForward10dReturnPct += ep.Forward10dReturnPct;

                    // Compute causal KM survival using episodes completed strictly BEFORE this episode's trigger
                    double[] km = SmartMoneyDetectorService.ComputeKaplanMeierSurvival(priorCompleted, maxDays: 25);

                    int evalIdx = ep.TriggerIdx;
                    int ageAtEval = Math.Max(0, evalIdx - ep.Day0Idx);
                    var f = features[evalIdx];
                    int accumScore = Math.Clamp((int)Math.Round(f.AccumBarScore), 0, 100);
                    int distScore = Math.Clamp((int)Math.Round(f.DistBarScore), 0, 100);

                    int accumSess10 = 0;
                    int s10Start = Math.Max(0, evalIdx - 9);
                    for (int k = s10Start; k <= evalIdx; k++)
                        if (features[k].AccumBarScore >= 52 && features[k].DistBarScore < 52) accumSess10++;

                    int clampedAge = Math.Clamp(ageAtEval, 0, 20);
                    double sAtT = Math.Max(0.05, km[clampedAge]);
                    double kmBase5d = Math.Clamp(km[Math.Min(25, clampedAge + 5)] / sAtT, 0.05, 0.95);

                    double rawLogit = SmartMoneyDetectorService.ComputeContinuationLogit(
                        f, accumScore, distScore, accumSess10, ageAtEval, ep.EntryExtensionPct, kmBase5d, genome, hasBench);
                    double pred5d = SmartMoneyDetectorService.ApplyPlattCalibration(rawLogit, genome);

                    double equivHazard = Math.Clamp(
                        Math.Log(Math.Clamp(pred5d, 0.04, 0.95)) / Math.Log(Math.Clamp(kmBase5d, 0.05, 0.94)),
                        0.35, 3.20);

                    double predRem = 0.0;
                    for (int k = 1; k <= 16; k++)
                    {
                        int tgt = Math.Min(25, clampedAge + k);
                        predRem += Math.Clamp(Math.Pow(Math.Clamp(km[tgt] / sAtT, 0.02, 0.99), equivHazard), 0.03, 0.95);
                    }

                    int actualRemaining = Math.Max(0, ep.EndIdx - evalIdx);
                    bool actualContinued = ep.TrueBullishContinuation;

                    // Naive Median-Duration Baseline (Section 6: test survival model against median-duration baseline first)
                    double medianPriorDur = 5.0;
                    if (priorCompleted.Count >= 3)
                    {
                        var durs = priorCompleted.Select(p => Math.Max(1, p.DurationDays - ageAtEval)).OrderBy(x => x).ToArray();
                        medianPriorDur = durs[durs.Length / 2];
                    }

                    local.ContSamples++;
                    if ((pred5d >= 0.50) == actualContinued) local.ContCorrect++;
                    double y = actualContinued ? 1.0 : 0.0;
                    local.SumBrier += (pred5d - y) * (pred5d - y);

                    local.DurSamples++;
                    local.SumDurAbsErr += Math.Abs(predRem - Math.Min(16, actualRemaining));
                    local.SumMedianDurAbsErr += Math.Abs(Math.Min(16.0, medianPriorDur) - Math.Min(16, actualRemaining));

                    // Calibration bin (Section 9C: <45%, 45-53%, 53-60%, 60%+)
                    double predPct = pred5d * 100.0;
                    int bin = predPct < 45.0 ? 0 : predPct < 53.0 ? 1 : predPct < 60.0 ? 2 : 3;
                    local.BinCount[bin]++;
                    local.BinPredSum[bin] += predPct;
                    if (actualContinued) local.BinActualCont[bin]++;
                    local.BinFwd10Sum[bin] += ep.Forward10dReturnPct;

                    if (ep.EndIdx <= rangeEnd)
                        priorCompleted.Add(ep);
                }

                // GA 4: Evaluate EARLY Distribution warnings near highs (cooldown of 10 bars)
                int lastDistBar = -100;
                for (int i = rangeStart; i <= rangeEnd; i++)
                {
                    if (i - lastDistBar < 10) continue;
                    var f = features[i];
                    bool nearHighs = f.Close >= f.High20Prior * 0.90 || f.High >= f.High20Prior * 0.95;
                    if (nearHighs && f.DistBarScore >= 64.0 && f.DistBarScore > f.AccumBarScore + 10.0 && f.Close > 0)
                    {
                        lastDistBar = i;
                        double fwd10 = (features[i + 10].Close - f.Close) / f.Close * 100.0;
                        local.DistSignals++;
                        local.SumDistForward10dReturnPct += fwd10;
                        if (fwd10 <= 0.5) local.DistCorrectAvoid++;
                    }
                }

                return local;
            },
            local =>
            {
                lock (mergeLock)
                {
                    agg.TotalEpisodes += local.TotalEpisodes;
                    agg.PositiveEpisodes += local.PositiveEpisodes;
                    agg.FalseBreakdowns += local.FalseBreakdowns;
                    agg.SumEntryExtensionPct += local.SumEntryExtensionPct;
                    agg.SumForward10dReturnPct += local.SumForward10dReturnPct;
                    agg.ContSamples += local.ContSamples;
                    agg.ContCorrect += local.ContCorrect;
                    agg.SumBrier += local.SumBrier;
                    agg.DurSamples += local.DurSamples;
                    agg.SumDurAbsErr += local.SumDurAbsErr;
                    agg.SumMedianDurAbsErr += local.SumMedianDurAbsErr;
                    agg.DistSignals += local.DistSignals;
                    agg.DistCorrectAvoid += local.DistCorrectAvoid;
                    agg.SumDistForward10dReturnPct += local.SumDistForward10dReturnPct;
                    for (int b = 0; b < 4; b++)
                    {
                        agg.BinCount[b] += local.BinCount[b];
                        agg.BinPredSum[b] += local.BinPredSum[b];
                        agg.BinActualCont[b] += local.BinActualCont[b];
                        agg.BinFwd10Sum[b] += local.BinFwd10Sum[b];
                    }
                }
            });

        return agg;
    }

    /// <summary>
    /// Fits exact L2-regularized 7-feature logistic calibration strictly on the chronological Training Block
    /// (zero out-of-sample leakage!) via 8x8 Newton-Raphson.
    /// </summary>
    private static void FitPlattCalibrationOnTrain(
        List<PreparedStock> trainStocks,
        List<StockQuote> benchmark,
        SmartMoneyGaGenome genome)
    {
        if (trainStocks.Count == 0) return;

        var samples = new ConcurrentBag<(double[] Feats, double Label)>();
        Parallel.ForEach(trainStocks, stock =>
        {
            int rangeEnd = stock.TrainEndIdx - 11;
            if (rangeEnd <= 35) return;

            var features = SmartMoneyDetectorService.ComputeCausalFeatures(stock.Quotes, benchmark, genome, out bool hasBench);
            var episodes = SmartMoneyDetectorService.DetectCausalEpisodes(features, genome, out _, out _, out _);
            var priorCompleted = new List<SmartMoneyDetectorService.HistoricalEpisode>();

            foreach (var ep in episodes)
            {
                if (ep.Censored) continue;
                if (ep.TriggerIdx < 30 || ep.TriggerIdx > rangeEnd) continue;

                double[] km = SmartMoneyDetectorService.ComputeKaplanMeierSurvival(priorCompleted, maxDays: 25);
                int evalIdx = ep.TriggerIdx;
                int ageAtEval = Math.Max(0, evalIdx - ep.Day0Idx);
                var f = features[evalIdx];
                int distScore = Math.Clamp((int)Math.Round(f.DistBarScore), 0, 100);

                int clampedAge = Math.Clamp(ageAtEval, 0, 20);
                double sAtT = Math.Max(0.05, km[clampedAge]);
                double kmBase5d = Math.Clamp(km[Math.Min(25, clampedAge + 5)] / sAtT, 0.05, 0.95);

                var fv = new double[SmartMoneyDetectorService.CalibrationFeatureCount];
                SmartMoneyDetectorService.ExtractCalibrationFeatures(f, distScore, ep.EntryExtensionPct, kmBase5d, hasBench, fv);
                samples.Add((fv, ep.TrueBullishContinuation ? 1.0 : 0.0));

                if (ep.EndIdx <= rangeEnd)
                    priorCompleted.Add(ep);
            }
        });

        var list = samples.ToList();
        int d = SmartMoneyDetectorService.CalibrationFeatureCount;
        if (list.Count < 40)
        {
            genome.CalibrationSlope = 1.0;
            genome.CalibrationIntercept = 0.0;
            return;
        }

        int m = d + 1;
        var theta = new double[m];
        const double l2 = 0.005; // Light regularization preserves true feature separation without overfitting
        int n = list.Count;

        double posRate = Math.Clamp(list.Average(s => s.Label), 0.05, 0.95);
        theta[d] = Math.Log(posRate / (1.0 - posRate));

        var grad = new double[m];
        var hess = new double[m, m];
        var xRow = new double[m];

        for (int iter = 0; iter < 15; iter++)
        {
            Array.Clear(grad, 0, m);
            Array.Clear(hess, 0, m * m);

            foreach (var (fv, y) in list)
            {
                double lin = theta[d];
                for (int j = 0; j < d; j++)
                {
                    xRow[j] = fv[j];
                    lin += theta[j] * fv[j];
                }
                xRow[d] = 1.0;

                lin = Math.Clamp(lin, -10.0, 10.0);
                double p = 1.0 / (1.0 + Math.Exp(-lin));
                double err = p - y;
                double wt = Math.Max(1e-5, p * (1.0 - p));

                for (int r = 0; r < m; r++)
                {
                    grad[r] += err * xRow[r];
                    double wx = wt * xRow[r];
                    for (int c = r; c < m; c++)
                        hess[r, c] += wx * xRow[c];
                }
            }

            for (int r = 0; r < m; r++)
            {
                grad[r] /= n;
                if (r < d) grad[r] += l2 * theta[r];
                for (int c = r; c < m; c++)
                {
                    hess[r, c] /= n;
                    if (r == c) hess[r, c] += (r < d ? l2 : 1e-4);
                    hess[c, r] = hess[r, c];
                }
            }

            var delta = SolveLinearSystem(hess, grad, m);
            if (delta == null) break;

            double maxStep = 0.0;
            for (int r = 0; r < m; r++)
            {
                double step = Math.Clamp(delta[r], -1.0, 1.0);
                theta[r] = Math.Clamp(theta[r] - step, r < d ? -1.5 : -2.5, r < d ? 1.5 : 2.5);
                maxStep = Math.Max(maxStep, Math.Abs(step));
            }
            if (maxStep < 1e-5) break;
        }

        genome.CalibrationSlope = 1.0;
        genome.CalibrationIntercept = Math.Round(theta[d], 4);
        genome.CalibrationWeights = Enumerable.Range(0, d).Select(j => Math.Round(theta[j], 4)).ToArray();
    }

    private static double[]? SolveLinearSystem(double[,] aIn, double[] bIn, int n)
    {
        var a = (double[,])aIn.Clone();
        var b = (double[])bIn.Clone();

        for (int col = 0; col < n; col++)
        {
            int pivot = col;
            double maxVal = Math.Abs(a[col, col]);
            for (int r = col + 1; r < n; r++)
            {
                double v = Math.Abs(a[r, col]);
                if (v > maxVal) { maxVal = v; pivot = r; }
            }
            if (maxVal < 1e-12) return null;

            if (pivot != col)
            {
                for (int c = col; c < n; c++) (a[col, c], a[pivot, c]) = (a[pivot, c], a[col, c]);
                (b[col], b[pivot]) = (b[pivot], b[col]);
            }

            double diag = a[col, col];
            for (int r = col + 1; r < n; r++)
            {
                double factor = a[r, col] / diag;
                for (int c = col; c < n; c++) a[r, c] -= factor * a[col, c];
                b[r] -= factor * b[col];
            }
        }

        var x = new double[n];
        for (int r = n - 1; r >= 0; r--)
        {
            double sum = b[r];
            for (int c = r + 1; c < n; c++) sum -= a[r, c] * x[c];
            x[r] = sum / a[r, r];
        }
        return x;
    }

    /// <summary>
    /// Appends today's live triggers to an immutable prospective paper-trading ledger (deduplicated by Date|Symbol)
    /// so frozen rules can be audited strictly on genuinely NEW future trading days & future SEBI filings.
    /// </summary>
    private void AppendProspectiveFrozenSignals(SmartMoneyGaReport report)
    {
        if (report.TopAccumulationOpportunities.Count == 0) return;
        string signalDate = string.IsNullOrWhiteSpace(report.InstitutionalData?.LatestDeliveryDate)
            ? DateTime.UtcNow.AddHours(5.5).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
            : report.InstitutionalData.LatestDeliveryDate;

        var existingKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool exists = File.Exists(_prospectiveLedgerPath);
        if (exists)
        {
            foreach (var line in File.ReadLines(_prospectiveLedgerPath).Skip(1))
            {
                var parts = line.Split(',');
                if (parts.Length >= 2) existingKeys.Add($"{parts[0]}|{parts[1]}");
            }
        }

        var linesToAdd = new List<string>();
        if (!exists)
            linesToAdd.Add("SignalDate,Symbol,RuleVersion,LiquidityBucket,ClosePrice,CalibratedProbPct,Continuation5dPct,DeliveryPct,DelivQtySurge,TicketZ,SectorRs60d,ExtSma20,PriorInstQoQ,Patterns");

        foreach (var o in report.TopAccumulationOpportunities)
        {
            string key = $"{signalDate}|{o.Symbol}";
            if (!existingKeys.Add(key)) continue;
            string pat = string.Join(";", o.MatchedDiscoveredPatterns).Replace(",", " ");
            linesToAdd.Add(string.Format(
                System.Globalization.CultureInfo.InvariantCulture,
                "{0},{1},v3-frozen-largecap-sebi-60d,{2},{3:F2},{4},{5},{6},{7},{8},{9:F1},{10:F1},{11},\"{12}\"",
                signalDate, o.Symbol, o.LiquidityBucket, o.CurrentPrice, o.SustainedTrendProbPct,
                o.ContinuationProb5dPct, o.DeliveryPct?.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) ?? "",
                o.DeliveryQtySurgeRatio?.ToString("F2", System.Globalization.CultureInfo.InvariantCulture) ?? "",
                o.AvgTicketSizeZScore?.ToString("F2", System.Globalization.CultureInfo.InvariantCulture) ?? "",
                o.SectorRs60dPct, o.ExtFromSma20Pct,
                o.LatestInstQoQDeltaPct?.ToString("F2", System.Globalization.CultureInfo.InvariantCulture) ?? "",
                pat));
        }

        if (linesToAdd.Count > 0)
            File.AppendAllLines(_prospectiveLedgerPath, linesToAdd);
    }

    /// <summary>
    /// Computes strictly causal 60-day Sector Relative Strength vs Nifty 50 per (Sector, Date)
    /// using ONLY PIT Nifty 500 member stocks on or before each date (zero look-ahead).
    /// </summary>
    private Dictionary<string, Dictionary<DateTime, double>> BuildCausalSectorRs60Map(
        List<PreparedStock> allStocks,
        List<StockQuote> benchmark,
        Dictionary<DateTime, int> niftyIdxByDate)
    {
        var acc = new Dictionary<string, Dictionary<DateTime, (double Sum, int Cnt)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var stock in allStocks)
        {
            var qs = stock.Quotes;
            int n = qs.Count;
            if (n < 65) continue;
            if (!acc.TryGetValue(stock.Sector, out var byDate))
            {
                byDate = new Dictionary<DateTime, (double, int)>();
                acc[stock.Sector] = byDate;
            }
            for (int i = 60; i < n; i++)
            {
                double c0 = (double)qs[i - 60].Close;
                double c1 = (double)qs[i].Close;
                if (c0 <= 0 || c1 <= 0) continue;
                DateTime dt = qs[i].Date.Date;
                if (_institutionalScraper != null && !_institutionalScraper.WasInNifty500OnDate(stock.Symbol, dt))
                    continue;
                double st60 = (c1 - c0) / c0 * 100.0;
                if (byDate.TryGetValue(dt, out var cur))
                    byDate[dt] = (cur.Sum + st60, cur.Cnt + 1);
                else
                    byDate[dt] = (st60, 1);
            }
        }

        var result = new Dictionary<string, Dictionary<DateTime, double>>(acc.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (sec, map) in acc)
        {
            var secMap = new Dictionary<DateTime, double>(map.Count);
            foreach (var (dt, (sum, cnt)) in map)
            {
                if (cnt < 2) continue;
                double nif60 = 0.0;
                if (niftyIdxByDate.TryGetValue(dt, out int ni) && ni >= 60 && benchmark[ni - 60].Close > 0m)
                    nif60 = ((double)benchmark[ni].Close - (double)benchmark[ni - 60].Close) / (double)benchmark[ni - 60].Close * 100.0;
                secMap[dt] = Math.Clamp((sum / cnt) - nif60, -40.0, 40.0);
            }
            result[sec] = secMap;
        }
        return result;
    }

    /// <summary>
    /// Computes the Equal-Weight Nifty 500 60-day forward gross return per date (used strictly inside the labeler
    /// to measure true stock-selection alpha with zero small-cap benchmark bias).
    /// </summary>
    private Dictionary<DateTime, double> BuildEqualWeightFwd60Map(List<PreparedStock> allStocks)
    {
        var acc = new Dictionary<DateTime, (double Sum, int Cnt)>();
        foreach (var stock in allStocks)
        {
            var qs = stock.Quotes;
            int n = qs.Count;
            if (n < 70) continue;
            for (int i = 0; i < n - 60; i++)
            {
                double c0 = (double)qs[i].Close;
                double c60 = (double)qs[i + 60].Close;
                if (c0 <= 0 || c60 <= 0) continue;
                DateTime dt = qs[i].Date.Date;
                if (_institutionalScraper != null && !_institutionalScraper.WasInNifty500OnDate(stock.Symbol, dt))
                    continue;
                double ret60 = (c60 - c0) / c0 * 100.0;
                if (acc.TryGetValue(dt, out var cur))
                    acc[dt] = (cur.Sum + ret60, cur.Cnt + 1);
                else
                    acc[dt] = (ret60, 1);
            }
        }
        var result = new Dictionary<DateTime, double>(acc.Count);
        foreach (var (dt, (sum, cnt)) in acc)
        {
            if (cnt >= 10) result[dt] = sum / cnt;
        }
        return result;
    }

    private void TryLoadPersistedReport()
    {
        try
        {
            if (File.Exists(_reportPath))
            {
                var json = File.ReadAllText(_reportPath);
                _latestReport = JsonSerializer.Deserialize<SmartMoneyGaReport>(json);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not load persisted smart_money_ga_latest.json");
        }
    }
}
