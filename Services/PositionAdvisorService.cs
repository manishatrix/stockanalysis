using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using IndianStockAnalyzer.Models;
using IndianStockAnalyzer.Services.Evolution;

namespace IndianStockAnalyzer.Services;

public interface IPositionAdvisorService
{
    Task<PositionAdviceReport> AdvisePositionsAsync(
        IReadOnlyList<PositionAdvisorInput> positions,
        CancellationToken ct = default);
}

/// <summary>
/// Strategy-Aware, Emotion-Proof Hold vs Sell / Trim / Cut-Loss Position Advisor.
/// Defeats Profit-Giveback &amp; Sunk-Cost biases while avoiding false Day-0 panic sells:
///   - 3-Day Settling Gate (daysHeld &lt; 3 suppresses behavioral sells unless hard stop breached)
///   - Strategy-specific exit rubrics (SupportCoil judged on StructuralFloor/SMA200, not short-term momentum RS)
///   - Core (Long-Term Demat) vs Active Trading bucket separation + Micro-Dust (&lt; ₹5k) &amp; Demerger Cost-Basis alerts
///   - Asymmetric Exit Ladder: T+0 (1.8x ATR / Structural Floor) -&gt; +1.0R (Breakeven + 0.15R tax buffer) -&gt; +2.0R (Book 50% + 22D Chandelier 2.5x ATR)
///   - Unified FmtSignedPct() formatting (eliminates C# "+0.1" literal-digit multiplier bug &amp; double signs).
/// </summary>
public class PositionAdvisorService : IPositionAdvisorService
{
    private readonly IUniverseDataService _universeDataService;
    private readonly IMarketDataProvider _marketDataProvider;
    private readonly IBreakoutSupportScreenerService _screenerService;
    private readonly IInstitutionalDataScraperService? _institutionalScraper;
    private readonly ILogger<PositionAdvisorService> _logger;
    private readonly string _intelCacheDir;

    public PositionAdvisorService(
        IUniverseDataService universeDataService,
        IMarketDataProvider marketDataProvider,
        IBreakoutSupportScreenerService screenerService,
        IHostEnvironment environment,
        ILogger<PositionAdvisorService> logger,
        IInstitutionalDataScraperService? institutionalScraper = null)
    {
        _universeDataService = universeDataService;
        _marketDataProvider = marketDataProvider;
        _screenerService = screenerService;
        _institutionalScraper = institutionalScraper;
        _logger = logger;
        _intelCacheDir = Path.Combine(environment.ContentRootPath, "data", "intelligence_cache");
    }

    public static string FmtSignedPct(double value, int decimals = 1)
    {
        double rounded = Math.Round(value, decimals);
        if (Math.Abs(rounded) < Math.Pow(10, -decimals) * 0.5) rounded = 0.0;
        string fmt = "F" + decimals;
        return rounded > 0
            ? "+" + rounded.ToString(fmt, CultureInfo.InvariantCulture) + "%"
            : rounded.ToString(fmt, CultureInfo.InvariantCulture) + "%";
    }

    public static string FmtPct(double value, int decimals = 1)
        => Math.Round(value, decimals).ToString("F" + decimals, CultureInfo.InvariantCulture) + "%";

    public async Task<PositionAdviceReport> AdvisePositionsAsync(
        IReadOnlyList<PositionAdvisorInput> positions,
        CancellationToken ct = default)
    {
        var report = new PositionAdviceReport { GeneratedAtUtc = DateTime.UtcNow };
        if (positions == null || positions.Count == 0)
            return report;

        UniverseHistoricalDataset? dataset = null;
        try
        {
            dataset = await _universeDataService.LoadAndValidateUniverseAsync("2y", null, ct);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not load local universe dataset for PositionAdvisor; falling back to live provider.");
        }

        var benchmark = dataset?.BenchmarkNifty50Quotes ?? new List<StockQuote>();
        if (benchmark.Count < 70)
        {
            try
            {
                var benchChart = await _marketDataProvider.FetchChartAsync("^NSEI", "1y", false, ct);
                if (benchChart.DailyQuotes.Count >= 60)
                    benchmark = benchChart.DailyQuotes;
            }
            catch { }
        }

        var screenerReport = _screenerService.GetLatestReport();
        var evoSymbols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (screenerReport?.BreakoutMomentumPicks != null)
        {
            foreach (var p in screenerReport.BreakoutMomentumPicks.Where(x => x.IsEvoEarlySmartMoney))
            {
                evoSymbols.Add(p.Symbol);
                evoSymbols.Add(StripSuffix(p.Symbol));
            }
            report.TopRotationCandidates = screenerReport.BreakoutMomentumPicks
                .Where(x => x.IsEvoEarlySmartMoney && x.LiquidityBucket == "Large/Liquid")
                .Take(3)
                .Select(x => $"{StripSuffix(x.Symbol)} (Carry {x.MomentumCarryScore}, {x.EarlySmTag})")
                .ToList();
        }

        var finMap = LoadCachedFinancialRatings();
        var results = new ConcurrentBag<PositionAdviceItem>();
        using var sem = new SemaphoreSlim(8);

        var tasks = positions.Select(async pos =>
        {
            await sem.WaitAsync(ct);
            try
            {
                var item = await EvaluateSingleHoldingAsync(pos, dataset, benchmark, evoSymbols, finMap, ct);
                results.Add(item);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "PositionAdvisor failed for {Symbol}", pos.Symbol);
                results.Add(new PositionAdviceItem
                {
                    PositionId = pos.Id,
                    Symbol = pos.Symbol,
                    DataAvailable = false,
                    DataWarning = ex.Message,
                    VerdictCode = "HOLD_TIGHT_STOP",
                    VerdictCategory = "WATCH",
                    VerdictLabel = "🟡 DATA UNAVAILABLE",
                    UrgencyRank = 3,
                    BiasGuardTag = "Refresh Needed",
                    HeadlineAction = "Could not load 1Y history to audit this holding — click Refresh Prices or Analyze.",
                    ActionRuleSummary = "Awaiting quote history"
                });
            }
            finally
            {
                sem.Release();
            }
        });

        await Task.WhenAll(tasks);

        var ordered = results
            .OrderBy(x => x.UrgencyRank)
            .ThenByDescending(x => x.PositionValueInr)
            .ToList();

        report.Items = ordered;
        report.TotalEvaluated = ordered.Count;
        foreach (var item in ordered)
        {
            if (item.ResolvedBucket == "core") report.CoreBucketCount++;
            else report.TradingBucketCount++;
            if (item.IsMicroDust) report.MicroDustCount++;

            switch (item.VerdictCategory)
            {
                case "SELL":
                    report.SellNowCount++;
                    report.SellNowValueInr += item.PositionValueInr;
                    break;
                case "TRIM":
                    report.TrimOrRotateCount++;
                    report.TrimOrRotateValueInr += item.PositionValueInr;
                    break;
                case "HOLD":
                    report.StrongHoldCount++;
                    report.StrongHoldValueInr += item.PositionValueInr;
                    break;
                default:
                    report.WatchTightStopCount++;
                    report.WatchTightStopValueInr += item.PositionValueInr;
                    break;
            }
        }
        report.SellNowValueInr = Math.Round(report.SellNowValueInr, 0);
        report.TrimOrRotateValueInr = Math.Round(report.TrimOrRotateValueInr, 0);
        report.WatchTightStopValueInr = Math.Round(report.WatchTightStopValueInr, 0);
        report.StrongHoldValueInr = Math.Round(report.StrongHoldValueInr, 0);

        return report;
    }

    private async Task<PositionAdviceItem> EvaluateSingleHoldingAsync(
        PositionAdvisorInput pos,
        UniverseHistoricalDataset? dataset,
        List<StockQuote> benchmark,
        HashSet<string> evoSymbols,
        Dictionary<string, string> finMap,
        CancellationToken ct)
    {
        string rawSym = (pos.Symbol ?? string.Empty).Trim().ToUpperInvariant();
        string baseSym = StripSuffix(rawSym);
        string nsSym = $"{baseSym}.NS";

        List<StockQuote>? quotes = null;
        string resolvedSym = rawSym;
        string resolvedSector = string.Empty;
        decimal livePx = pos.LivePriceOverride ?? 0m;
        decimal dayHigh = pos.DayHighOverride ?? 0m;
        var sectorMapper = new TechnicalIndicatorService();

        if (dataset?.Stocks != null)
        {
            if (dataset.Stocks.TryGetValue(nsSym, out var hist) && hist.Quotes.Count >= 60)
            {
                quotes = hist.Quotes.Count > 320 ? hist.Quotes.GetRange(hist.Quotes.Count - 320, 320) : new List<StockQuote>(hist.Quotes);
                resolvedSym = nsSym;
                if (!string.IsNullOrWhiteSpace(hist.Metadata?.Sector))
                    resolvedSector = sectorMapper.MapToSectorGroup(hist.Metadata.Sector);
            }
            else if (dataset.Stocks.TryGetValue(rawSym, out var histRaw) && histRaw.Quotes.Count >= 60)
            {
                quotes = histRaw.Quotes.Count > 320 ? histRaw.Quotes.GetRange(histRaw.Quotes.Count - 320, 320) : new List<StockQuote>(histRaw.Quotes);
                resolvedSym = rawSym;
                if (!string.IsNullOrWhiteSpace(histRaw.Metadata?.Sector))
                    resolvedSector = sectorMapper.MapToSectorGroup(histRaw.Metadata.Sector);
            }
        }

        if (quotes == null || quotes.Count < 45)
        {
            MarketChartResult? fetched = null;
            // Try primary symbol first, then .NS equivalent (fixes BANCOINDIA.BO!), then 6mo fallback
            var attempts = new List<(string Sym, string Range)> { (rawSym, "1y") };
            if (!string.Equals(rawSym, nsSym, StringComparison.OrdinalIgnoreCase))
                attempts.Add((nsSym, "1y"));
            attempts.Add((rawSym, "6mo"));
            if (!string.Equals(rawSym, nsSym, StringComparison.OrdinalIgnoreCase))
                attempts.Add((nsSym, "6mo"));

            foreach (var (symTry, rngTry) in attempts)
            {
                try
                {
                    var res = await _marketDataProvider.FetchChartAsync(symTry, rngTry, false, ct);
                    if (res != null && res.DailyQuotes.Count >= 25)
                    {
                        fetched = res;
                        resolvedSym = symTry;
                        break;
                    }
                }
                catch { }
            }

            if (fetched != null && fetched.DailyQuotes.Count >= 25)
            {
                quotes = fetched.DailyQuotes;
                if (livePx <= 0m && fetched.CurrentPrice > 0m) livePx = fetched.CurrentPrice;
                if (dayHigh <= 0m && fetched.DayHigh > 0m) dayHigh = fetched.DayHigh;
            }
        }

        if (quotes == null || quotes.Count < 25)
        {
            return new PositionAdviceItem
            {
                PositionId = pos.Id,
                Symbol = rawSym,
                ResolvedDataSymbol = resolvedSym,
                DataAvailable = false,
                DataWarning = "Insufficient 1Y price history available.",
                VerdictCode = "HOLD_TIGHT_STOP",
                VerdictCategory = "WATCH",
                VerdictLabel = "🟡 DATA UNAVAILABLE",
                UrgencyRank = 3,
                BiasGuardTag = "Insufficient Data",
                HeadlineAction = "Insufficient daily bars to score trend health — click Analyze to inspect manually.",
                ActionRuleSummary = "Manual review required"
            };
        }

        if (livePx > 0m)
        {
            var last = quotes[^1];
            decimal mergedHigh = Math.Max(last.High, Math.Max(livePx, dayHigh));
            decimal mergedLow = last.Low > 0 ? Math.Min(last.Low, livePx) : livePx;
            if (last.Date.Date < DateTime.UtcNow.AddHours(5.5).Date)
            {
                quotes.Add(new StockQuote
                {
                    Date = DateTime.UtcNow.AddHours(5.5).Date,
                    Open = last.Close > 0 ? last.Close : livePx,
                    High = Math.Max(livePx, dayHigh > 0 ? dayHigh : livePx),
                    Low = livePx,
                    Close = livePx,
                    Volume = last.Volume
                });
            }
            else
            {
                quotes[^1] = new StockQuote
                {
                    Date = last.Date,
                    Open = last.Open,
                    High = mergedHigh,
                    Low = mergedLow,
                    Close = livePx,
                    Volume = last.Volume
                };
            }
        }

        var delivery = _institutionalScraper?.GetDeliverySeries(nsSym);
        var shp = _institutionalScraper?.GetShareholdingHistory(nsSym);
        SmartMoneyAnalysis? sm = null;
        SmartMoneyDetectorService.BarFeature? lastFeat = null;
        try
        {
            if (quotes.Count >= 65)
            {
                var feats = SmartMoneyDetectorService.ComputeCausalFeatures(quotes, benchmark, new SmartMoneyGaGenome(), out _, delivery, null, shp);
                if (feats.Length > 0)
                {
                    var curF = feats[^1];
                    lastFeat = (!curF.DeliveryPct.HasValue && feats.Length >= 2 && feats[^2].DeliveryPct.HasValue) ? feats[^2] : curF;
                }
                sm = SmartMoneyDetectorService.AnalyzeSeries(quotes, benchmark, null, delivery, null, shp);
            }
        }
        catch { }

        bool isEvo = evoSymbols.Contains(rawSym) || evoSymbols.Contains(nsSym) || evoSymbols.Contains(baseSym);
        finMap.TryGetValue(NormalizeCacheKey(nsSym), out string? finRating);
        if (string.IsNullOrEmpty(finRating))
            finMap.TryGetValue(NormalizeCacheKey(rawSym), out finRating);

        var item = EvaluatePosition(pos, quotes, benchmark, lastFeat, sm, isEvo, finRating, resolvedSym);
        if (string.IsNullOrWhiteSpace(resolvedSector))
            resolvedSector = ResolveFallbackCanonicalSector(baseSym);
        item.ResolvedSector = !string.IsNullOrWhiteSpace(resolvedSector)
            ? resolvedSector
            : (!string.IsNullOrWhiteSpace(pos.Sector) && pos.Sector != "Indian Equity" ? sectorMapper.MapToSectorGroup(pos.Sector) : string.Empty);
        return item;
    }

    private static string ResolveFallbackCanonicalSector(string baseSym) => baseSym.ToUpperInvariant() switch
    {
        "MUTHOOTMF" or "PFC" or "HDFCBANK" or "ICICIGI" => "Financial Services",
        "SURAJEST" => "Realty",
        "SPICEJET" => "Services",
        "PCJEWELLER" or "ASIANPAINT" => "Consumer Durables",
        "BANCOINDIA" or "BHARATFORG" or "TMCV" or "TMPV" => "Automobile",
        "INNOVACAP" or "ABBOTINDIA" or "DRREDDY" or "SUNPHARMA" => "Healthcare",
        "VAML" or "VEDPOWER" or "VISL" or "VOGL" or "VEDL" or "HINDZINC" or "TATASTEEL" or "JINDALSTEL" => "Metals & Mining",
        "COALINDIA" or "BPCL" or "HINDPETRO" or "IOC" or "OIL" or "RELIANCE" => "Energy",
        "TATAPOWER" => "Power",
        "INFY" or "TCS" => "Information Technology",
        "NESTLEIND" or "ITC" or "DMART" => "FMCG",
        "LT" => "Capital Goods",
        "BHARTIARTL" => "Telecom",
        "TATACHEM" => "Chemicals",
        "ITCHOTELS" => "Consumer Services",
        "WELSPUNLIV" or "KPRMILL" => "Textiles",
        _ => string.Empty
    };

    public static PositionAdviceItem EvaluatePosition(
        PositionAdvisorInput pos,
        List<StockQuote> quotes,
        List<StockQuote>? benchmark,
        SmartMoneyDetectorService.BarFeature? feat,
        SmartMoneyAnalysis? sm,
        bool isEvoEarlySm,
        string? financialRating,
        string resolvedSym,
        DateTime? asOfIstDate = null)
    {
        int n = quotes.Count;
        var closes = new double[n];
        var highs = new double[n];
        var lows = new double[n];
        for (int i = 0; i < n; i++)
        {
            closes[i] = (double)quotes[i].Close;
            highs[i] = (double)quotes[i].High;
            lows[i] = (double)quotes[i].Low;
        }

        double price = closes[n - 1];
        double buyPrice = (double)pos.BuyPrice;
        double qty = (double)pos.Quantity;
        double pnlPct = buyPrice > 0 ? (price - buyPrice) / buyPrice * 100.0 : 0.0;
        double posVal = price * qty;
        bool isMicroDust = posVal > 0 && posVal < 2500.0;

        // Resolve Strategy Tag & Portfolio Bucket ("core" vs "trading")
        string notes = pos.Notes ?? string.Empty;
        string resolvedStrategy = !string.IsNullOrWhiteSpace(pos.StrategyTag)
            ? pos.StrategyTag.Trim()
            : (notes.Contains("SupportCoil", StringComparison.OrdinalIgnoreCase) || notes.Contains("Support Coil", StringComparison.OrdinalIgnoreCase) ? "SupportCoil"
                : notes.Contains("AutoTrade:Breakout", StringComparison.OrdinalIgnoreCase) || notes.Contains("Evo", StringComparison.OrdinalIgnoreCase) ? "Breakout"
                : notes.Contains("Synced from Zerodha", StringComparison.OrdinalIgnoreCase) && !pos.PlanLocked ? "Core"
                : "Manual");

        string resolvedBucket = !string.IsNullOrWhiteSpace(pos.Bucket)
            ? pos.Bucket.Trim().ToLowerInvariant()
            : ((notes.Contains("Synced from Zerodha", StringComparison.OrdinalIgnoreCase) && !pos.PlanLocked) || resolvedStrategy == "Core"
                ? "core"
                : "trading");

        bool isSupportCoil = resolvedStrategy.Equals("SupportCoil", StringComparison.OrdinalIgnoreCase);
        bool isCoreBucket = resolvedBucket == "core";

        double ema20 = ComputeLastEma(closes, Math.Min(20, n));
        double ema50 = ComputeLastEma(closes, Math.Min(50, n));
        double sma200 = ComputeLastSma(closes, Math.Min(200, n));
        double atr14 = ComputeLastAtr(highs, lows, closes, Math.Min(14, n - 1));
        double rsi14 = ComputeLastRsi(closes, 14);
        var (macdNow, macdPrev) = ComputeLastMacdPair(closes);
        bool macdFalling = macdNow < macdPrev;
        double rs60d = ComputeRs60d(quotes, benchmark);

        // Peak since entry (or recent 60D peak for legacy Demat holdings synced without true original purchase date)
        double highSinceEntry = price;
        DateTime todayIst = (asOfIstDate ?? DateTime.UtcNow.AddHours(5.5)).Date;
        DateTime? openedDate = pos.EntryTimestampUtc.HasValue
            ? pos.EntryTimestampUtc.Value.AddHours(5.5).Date
            : (DateTime.TryParse(pos.OpenedAt, out var dtParsed) ? dtParsed.Date : null);

        int lookbackStart = Math.Max(0, n - 60);
        if (openedDate.HasValue && pos.PlanLocked)
        {
            for (int i = 0; i < n; i++)
            {
                if (quotes[i].Date.Date >= openedDate.Value) { lookbackStart = i; break; }
            }
        }
        for (int i = lookbackStart; i < n; i++)
            if (highs[i] > highSinceEntry) highSinceEntry = highs[i];

        double high22d = MaxSlice(highs, Math.Max(0, n - 22), n);
        double chandelier22d = Math.Max(0.05, Math.Round(high22d - 2.5 * atr14, 2));

        double peak = Math.Max(Math.Max(price, buyPrice), Math.Max((double)pos.HighestPriceSeen, highSinceEntry));
        double ddFromPeakPct = peak > 0 ? Math.Max(0.0, (peak - price) / peak * 100.0) : 0.0;
        double profitGivebackPct = (peak > buyPrice * 1.05 && buyPrice > 0)
            ? Math.Clamp((peak - price) / (peak - buyPrice) * 100.0, 0.0, 100.0)
            : 0.0;
        double breakevenClimbPct = (pnlPct < 0 && price > 0) ? (buyPrice / price - 1.0) * 100.0 : 0.0;

        bool above200 = price >= sma200;
        bool above50 = price >= ema50;
        bool above20 = price >= ema20;
        bool stage2 = above200 && above50 && ema50 >= sma200 * 0.99 && above20;
        bool stage4 = !above200 && ema50 < sma200 * 0.995;
        bool stage3 = above200 && !above50 && ema20 < ema50;
        string stage = stage2 ? "Stage 2 Uptrend"
            : stage4 ? "Stage 4 Downtrend"
            : stage3 ? "Stage 3 Topping"
            : above200 ? "Stage 2 Consolidation"
            : "Stage 1 Basing";

        double downDayRs = feat?.DownDayRsPct ?? 0.0;
        double? delivPct = feat?.DeliveryPct;
        double churn = feat?.ChurnRatio ?? 0.0;
        double? promDelta = feat?.PriorPublishedPromoterQoQDelta;
        bool promoterDumping = promDelta.HasValue && promDelta.Value < -1.0;
        double distScore = sm?.DistributionScore ?? 0.0;

        // Fresh-Cash Test Score (0..100)
        double fc = 50.0;
        if (stage2) fc += 18.0;
        else if (above200 && above50) fc += 10.0;
        else if (above200) fc += 3.0;
        else if (stage4) fc -= 20.0;
        else fc -= 10.0;

        if (rs60d >= 8.0) fc += 12.0;
        else if (rs60d >= 0.0) fc += 5.0;
        else if (rs60d <= -16.0) fc -= 16.0;
        else if (rs60d <= -7.0) fc -= 10.0;

        if (downDayRs >= 0.30) fc += 8.0;
        else if (downDayRs <= -0.40) fc -= 8.0;

        if (delivPct.HasValue)
        {
            if (delivPct.Value >= 45.0 && churn <= 1.0) fc += 6.0;
            else if (churn > 1.8) fc -= 10.0;
        }
        if (distScore >= 65.0) fc -= 15.0;
        else if (distScore >= 52.0) fc -= 7.0;
        if (promoterDumping) fc -= 16.0;
        if (isEvoEarlySm) fc += 12.0;
        if (financialRating is "Strong" or "Good") fc += 5.0;
        else if (financialRating is "Weak" or "Bad") fc -= 10.0;

        int freshCashScore = Math.Clamp((int)Math.Round(fc), 0, 100);
        string wouldBuy = freshCashScore >= 65 ? "YES" : freshCashScore >= 45 ? "WAIT" : "NO";

        // Detect Demerger / Corporate-Action Cost-Basis Distortion (e.g., ITCHOTELS -67% while Stage-2 & FC=100, or VAML +2273%)
        string? corpActionWarn = null;
        string baseSym = StripSuffix(pos.Symbol);
        bool knownSplitOrDemerger = baseSym is "ITCHOTELS" or "TMPV" or "TMCV" or "VAML" or "VEDPOWER" or "VISL" or "VOGL";
        if ((pnlPct <= -50.0 && (stage2 || freshCashScore >= 65)) || pnlPct >= 500.0 || (knownSplitOrDemerger && Math.Abs(pnlPct) >= 45.0))
        {
            corpActionWarn = $"Verify Zerodha Cost Basis ({FmtSignedPct(pnlPct)} likely distorted by demerger/split)";
        }

        // Days held + 3-Day Settling Gate for active trading entries
        int daysHeld = openedDate.HasValue ? Math.Max(0, (int)(todayIst - openedDate.Value).TotalDays) : 0;
        bool isSettling = !isCoreBucket && openedDate.HasValue && daysHeld < 3;
        int maxDays = pos.MaxHoldDays > 0 ? pos.MaxHoldDays : (pos.Style == "positional" ? 45 : 15);

        double activeLockedSl = pos.PlanLocked ? (double)Math.Max(pos.InitialStopLoss, pos.TrailingStopLoss) : 0.0;
        double initSlForR = pos.PlanLocked && pos.InitialStopLoss > 0
            ? (double)pos.InitialStopLoss
            : (pos.StructuralFloor > 0 && (double)pos.StructuralFloor < buyPrice
                ? (double)pos.StructuralFloor
                : Math.Max(0.05, buyPrice - 1.8 * atr14));
        double oneR = Math.Max(buyPrice * 0.02, buyPrice - initSlForR);
        double rMult = oneR > 0 ? (price - buyPrice) / oneR : 0.0;
        double bePlusTaxStop = Math.Round(buyPrice + 0.15 * oneR, 2); // +0.15R covers Indian STT/stamp/slippage

        // Asymmetric Exit Ladder Stage & Recommended Stop-Loss
        string exitLadderStage;
        double rec20Low = MinSlice(lows, Math.Max(0, n - 20), n);
        double rec10Low = MinSlice(lows, Math.Max(0, n - 10), n);
        double recStop;
        string recStopReason;

        if (rMult >= 2.0 || pnlPct >= 25.0)
        {
            exitLadderStage = "+2R Runner (Book 50% + 22D Chandelier)";
            double ema20Floor = ema20 - 0.5 * atr14;
            double ema50Floor = ema50 - 0.5 * atr14;
            if (isCoreBucket && pnlPct >= 50.0)
            {
                // Core Demat multi-bagger: use wide structural EMA50 floor (don't shake out on minor swing noise!)
                recStop = Math.Max(ema50Floor, buyPrice * 1.15);
                recStopReason = "Core EMA50 Structural Floor";
            }
            else
            {
                recStop = Math.Max(bePlusTaxStop, Math.Max(chandelier22d, ema20Floor));
                recStopReason = recStop >= chandelier22d - 0.05 ? "22D Chandelier (2.5×ATR)" : "EMA20 Profit-Lock";
            }
            if (recStop >= price * 0.992) recStop = Math.Round(price * 0.955, 2);
        }
        else if (rMult >= 1.0 || pnlPct >= 8.0)
        {
            exitLadderStage = "+1R Breakeven Lock (+0.15R Tax Buffer)";
            double trailFloor = Math.Max(bePlusTaxStop, Math.Min(chandelier22d, price * 0.965));
            recStop = trailFloor;
            recStopReason = recStop <= bePlusTaxStop * 1.01 ? "Breakeven + 0.15R Tax Lock" : "Chandelier Profit Trail";
            if (recStop >= price * 0.992) recStop = Math.Round(Math.Max(bePlusTaxStop, price * 0.965), 2);
        }
        else if (pnlPct >= -8.0)
        {
            exitLadderStage = "T+0 Initial Risk (1.8×ATR / Structural Floor)";
            double structFloor = pos.StructuralFloor > 0 && (double)pos.StructuralFloor < price
                ? (double)pos.StructuralFloor
                : Math.Max(buyPrice - 1.8 * atr14, rec20Low * 0.99);
            recStop = Math.Max(buyPrice * 0.92, Math.Min(structFloor, price * 0.965));
            recStopReason = isSupportCoil ? "Support Coil Structural Floor" : "1.8×ATR / Structural Stop";
            if (recStop >= price * 0.992) recStop = Math.Round(price * 0.95, 2);
        }
        else
        {
            exitLadderStage = "Underwater Risk Cap";
            recStop = Math.Min(rec10Low * 0.99, price * 0.96);
            recStopReason = "Hard 10D Low Invalidation";
        }

        if (activeLockedSl > recStop && activeLockedSl < price)
        {
            recStop = activeLockedSl;
            recStopReason = "Locked Active SL";
        }
        recStop = Math.Max(0.05, Math.Round(recStop, 2));
        double distToStopPct = price > 0 ? (price - recStop) / price * 100.0 : 0.0;

        // =========================================================================
        // DECISIVE STRATEGY-AWARE ANTI-BIAS VERDICT ENGINE
        // =========================================================================
        string code, cat, label, biasTag, headline, actionRule;
        int urgency;
        double extFromEma50 = ema50 > 0 ? (price - ema50) / ema50 * 100.0 : 0.0;

        // 0. Locked Hard Stop Hit ALWAYS takes priority (even during 3-day settling!)
        if (pos.PlanLocked && activeLockedSl > 0 && price <= activeLockedSl)
        {
            bool inProfit = pnlPct >= 0;
            code = inProfit ? "SELL_LOCK_PROFIT" : "SELL_CUT_LOSS";
            cat = "SELL";
            label = inProfit ? "🔴 SELL — LOCK PROFIT" : "🔴 SELL — CUT LOSS";
            urgency = 1;
            biasTag = inProfit ? "Trailing Stop Hit" : "Hard Stop Hit";
            headline = inProfit
                ? $"Active Trailing Stop ₹{activeLockedSl:F1} breached — bank your {FmtSignedPct(pnlPct)} gain now before it shrinks."
                : $"Locked Stop-Loss ₹{activeLockedSl:F1} breached ({FmtSignedPct(pnlPct)}) — execute exit immediately, do not widen stop.";
            actionRule = $"Exit full position now (SL ₹{activeLockedSl:F1} broken)";
        }
        // 1. 3-Day Settling Gate (Module 8 & 9 Fix: prevents Day-0 panic sells on fresh AutoTrade / SupportCoil entries!)
        else if (isSettling && pnlPct > -7.5)
        {
            code = "HOLD_TIGHT_STOP";
            cat = "WATCH";
            label = "🟡 HOLD · SETTLING (T+" + daysHeld + ")";
            urgency = 3;
            biasTag = isSupportCoil ? "Support Coil Settling" : "3-Day Settling Gate";
            headline = $"Opened {daysHeld}d ago ({resolvedStrategy}, {FmtSignedPct(pnlPct)}) — behavioral sells suppressed for 3 trading days; honor hard stop ₹{recStop:F1}.";
            actionRule = $"Hold through settling · Hard stop ₹{recStop:F1}";
        }
        // 2. SupportCoil Strategy-Specific Rubric (Module 8 Fix: Support Coils naturally have low/negative 60D RS — judge by StructuralFloor & SMA200, NOT momentum RS!)
        else if (isSupportCoil && pnlPct < 5.0)
        {
            double floorRef = pos.StructuralFloor > 0 ? (double)pos.StructuralFloor : rec20Low * 0.99;
            bool floorBroken = price < floorRef * 0.99 || price < sma200 * 0.95;
            if (floorBroken || promoterDumping)
            {
                code = "SELL_CUT_LOSS";
                cat = "SELL";
                label = "🔴 SELL — FLOOR BROKEN";
                urgency = 1;
                biasTag = "Support Coil Failed";
                headline = $"Support Coil floor ₹{floorRef:F1} broken ({FmtSignedPct(pnlPct)}) — thesis invalidated, exit cleanly.";
                actionRule = $"Exit full position (Support floor ₹{floorRef:F1} lost)";
            }
            else
            {
                code = "HOLD_TIGHT_STOP";
                cat = "WATCH";
                label = "🟡 HOLD · COIL FLOOR";
                urgency = 3;
                biasTag = "Support Coil Active";
                headline = $"Support Coil holding above floor ₹{floorRef:F1} ({FmtSignedPct(pnlPct)}, DnRS {FmtSignedPct(downDayRs)}) — let coil resolve; cut only if close < ₹{recStop:F1}.";
                actionRule = $"Hold coil · Hard floor ₹{recStop:F1}";
            }
        }
        // 3. Corporate-Action / Demerger Cost-Basis Quarantine (quarantines BOTH ITCHOTELS -67% AND VAML +2273% from P&L-based profit/loss triggers!)
        else if (!string.IsNullOrEmpty(corpActionWarn))
        {
            code = "HOLD_TIGHT_STOP";
            cat = "WATCH";
            label = "🟡 VERIFY COST BASIS";
            urgency = 3;
            biasTag = "Demerger / Split Anomaly";
            headline = $"{corpActionWarn} — quarantined from P&L triggers; technical trend is {stage} (Fresh-Cash {freshCashScore}/100). Verify cost basis & use technical floor ₹{recStop:F1}.";
            actionRule = $"Verify cost basis · Technical floor ₹{recStop:F1}";
        }
        // 4. Core Long-Term Demat Compounders (Module 9 Fix: don't trigger short-term swing sells on +100% legacy Demat compounders unless major Stage-4 breakdown!)
        else if (isCoreBucket && pnlPct >= 50.0)
        {
            bool majorStage4 = stage4 && ddFromPeakPct >= 15.0 && freshCashScore < 35;
            bool majorTrim = ddFromPeakPct >= 12.0 && !above50;
            if (majorStage4 || (promoterDumping && !above50))
            {
                code = "SELL_LOCK_PROFIT";
                cat = "SELL";
                label = "🔴 SELL — LOCK PROFIT";
                urgency = 1;
                biasTag = "Core Stage-4 Breakdown";
                headline = $"Core holding up {FmtSignedPct(pnlPct)} fell -{FmtPct(ddFromPeakPct)} from ₹{peak:F1} peak into {stage} — lock long-term gains.";
                actionRule = $"Exit or heavily trim core gain (below 200-DMA)";
            }
            else if (majorTrim || rsi14 >= 78.0)
            {
                code = "TRIM_BOOK_PROFIT";
                cat = "TRIM";
                label = "🟠 TRIM 30–50% PROFIT";
                urgency = 2;
                biasTag = rsi14 >= 78.0 ? "Core Overextended" : "Core Profit-Lock";
                headline = $"Core compounder up {FmtSignedPct(pnlPct)} ({(rsi14 >= 78.0 ? $"RSI {rsi14:F0}" : $"-{FmtPct(ddFromPeakPct)} off ₹{peak:F1} peak")}) — book partial profit & trail core at ₹{recStop:F1}.";
                actionRule = $"Trim 30–50% · Core structural floor ₹{recStop:F1}";
            }
            else if (stage2 && freshCashScore >= 60)
            {
                code = "STRONG_HOLD";
                cat = "HOLD";
                label = "🟢 CORE STRONG HOLD";
                urgency = 4;
                biasTag = "Core Compounder";
                headline = $"Core Stage-2 compounder ({FmtSignedPct(pnlPct)}, 60D RS {FmtSignedPct(rs60d)}, Fresh-Cash {freshCashScore}/100) — keep compounding above ₹{recStop:F1}.";
                actionRule = $"Hold core · Structural floor ₹{recStop:F1}";
            }
            else
            {
                code = "HOLD_TIGHT_STOP";
                cat = "WATCH";
                label = "🟡 CORE HOLD · WATCH";
                urgency = 3;
                biasTag = "Core Consolidation";
                headline = $"Core holding up {FmtSignedPct(pnlPct)} ({stage}, -{FmtPct(ddFromPeakPct)} off peak) — hold while above structural floor ₹{recStop:F1}.";
                actionRule = $"Core review if daily close < ₹{recStop:F1}";
            }
        }
        // 5. In Profit (>= +5%) — Guard Against Profit-Giveback Attachment
        else if (pnlPct >= 5.0)
        {
            bool trendBroken = !above200 || (!above50 && ema20 < ema50 && rs60d < -4.0);
            bool severeGiveback = (ddFromPeakPct >= 15.0 && !above50)
                || (profitGivebackPct >= 45.0 && (distScore >= 60.0 || promoterDumping || (!above20 && macdFalling)));
            bool hitLockedT2 = pos.PlanLocked && pos.Target2 > 0 && price >= (double)pos.Target2;
            bool hitLockedT1 = pos.PlanLocked && !pos.Target1Booked && pos.Target1 > 0 && price >= (double)pos.Target1;
            bool parabolicOverextended = pnlPct >= 18.0 && (rsi14 >= 76.0 || extFromEma50 >= 22.0);
            bool losingPeakMomentum = pnlPct >= 12.0 && ddFromPeakPct >= 8.0 && (!above20 || distScore >= 60.0 || macdNow < 0);
            bool fadingModerateGain = pnlPct >= 8.0 && pnlPct < 25.0 && freshCashScore < 42;

            if (trendBroken || severeGiveback || (promoterDumping && !above20))
            {
                code = "SELL_LOCK_PROFIT";
                cat = "SELL";
                label = "🔴 SELL — LOCK PROFIT";
                urgency = 1;
                biasTag = promoterDumping ? "Promoter Dumping" : "Profit-Giveback Trap";
                headline = $"Still up {FmtSignedPct(pnlPct)} (down -{FmtPct(ddFromPeakPct)} from ₹{peak:F1} peak) but trend broke ({stage}) — lock remaining profit now before it evaporates.";
                actionRule = $"Sell full position to protect {FmtSignedPct(pnlPct)} remaining gain";
            }
            else if (hitLockedT2 || hitLockedT1 || parabolicOverextended || losingPeakMomentum || fadingModerateGain)
            {
                code = "TRIM_BOOK_PROFIT";
                cat = "TRIM";
                label = "🟠 BOOK 50% PROFIT";
                urgency = 2;
                biasTag = parabolicOverextended ? "Climax / Overextended"
                    : losingPeakMomentum ? "Peak Profit Slipping"
                    : hitLockedT1 || hitLockedT2 ? "+2R Target Reached"
                    : "Momentum Fading";
                headline = parabolicOverextended
                    ? $"Up {FmtSignedPct(pnlPct)} & overextended (RSI {rsi14:F0}, +{extFromEma50:F0}% above 50-DMA) — book 50% profit into strength & trail balance at ₹{recStop:F1}."
                    : losingPeakMomentum
                        ? $"Up {FmtSignedPct(pnlPct)} but slipped -{FmtPct(ddFromPeakPct)} from ₹{peak:F1} peak — book 50% profit now & trail balance at ₹{recStop:F1}."
                        : $"Up {FmtSignedPct(pnlPct)} with fading momentum (Fresh-Cash {freshCashScore}/100) — bank 50% profit & lock stop at ₹{recStop:F1}.";
                actionRule = $"Sell 50% now · Trail remaining 50% at ₹{recStop:F1} ({recStopReason})";
            }
            else if (stage2 && rs60d >= -2.0 && distScore < 60.0 && ddFromPeakPct < 8.5 && freshCashScore >= 60)
            {
                code = "STRONG_HOLD";
                cat = "HOLD";
                label = "🟢 STRONG HOLD";
                urgency = 4;
                biasTag = isEvoEarlySm ? "Evo + Early SM Leader" : "Stage-2 Winner";
                headline = $"Healthy Stage-2 winner ({FmtSignedPct(pnlPct)}, 60D RS {FmtSignedPct(rs60d)}, Fresh-Cash {freshCashScore}/100) — let profit run; only sell on close below ₹{recStop:F1}.";
                actionRule = $"Hold & ride trend · Trail SL at ₹{recStop:F1} ({recStopReason})";
            }
            else
            {
                code = "HOLD_TIGHT_STOP";
                cat = "WATCH";
                label = "🟡 HOLD · TIGHT STOP";
                urgency = 3;
                biasTag = "Protect Open Gain";
                headline = $"Up {FmtSignedPct(pnlPct)} ({stage}, -{FmtPct(ddFromPeakPct)} off peak) — hold ONLY above ₹{recStop:F1}; exit immediately if daily close breaks it.";
                actionRule = $"Lock stop at ₹{recStop:F1} ({recStopReason})";
            }
        }
        // 6. Underwater (< 0%) — Defeat Sunk-Cost Attachment
        else if (pnlPct < 0.0)
        {
            bool deepBroken = pnlPct <= -12.0 && (!above200 || (!above50 && rs60d < -6.0));
            bool stage4Laggard = stage4 && rs60d < -5.0 && freshCashScore < 45;
            bool severeLossCap = pnlPct <= -20.0 && freshCashScore < 55;
            bool instExitUnderwater = (distScore >= 65.0 || promoterDumping) && !above50;
            bool weakBelow50 = !above50 && freshCashScore < 45;
            bool timeStopRed = pos.PlanLocked && daysHeld >= maxDays;

            if (deepBroken || stage4Laggard || severeLossCap || instExitUnderwater)
            {
                code = "SELL_CUT_LOSS";
                cat = "SELL";
                label = "🔴 SELL — CUT LOSS";
                urgency = 1;
                biasTag = "Sunk-Cost Trap";
                headline = $"Down {FmtSignedPct(pnlPct)} (needs +{breakevenClimbPct:F0}% just to break even) in {stage}, Fresh-Cash {freshCashScore}/100 (NO) — stop anchoring to buy price & free capital.";
                actionRule = "Cut loss now · Rotate freed cash to Evo + Early SM leaders";
            }
            else if (weakBelow50 || timeStopRed || freshCashScore < 40)
            {
                code = "ROTATE_DEAD_MONEY";
                cat = "TRIM";
                label = "🟠 EXIT DEAD MONEY";
                urgency = 2;
                biasTag = "Opportunity Cost Drag";
                headline = $"Down {FmtSignedPct(pnlPct)} below 50-DMA with weak RS ({FmtSignedPct(rs60d)}) & Fresh-Cash {freshCashScore}/100 — exit on bounce or close < ₹{recStop:F1} and rotate.";
                actionRule = $"Rotate out · Hard line in sand ₹{recStop:F1}";
            }
            else
            {
                code = "HOLD_TIGHT_STOP";
                cat = "WATCH";
                label = "🟡 HOLD · TIGHT STOP";
                urgency = 3;
                biasTag = downDayRs >= 0.30 ? "Inst Floor Support" : "Normal Dip — Cap Risk";
                headline = $"Mild dip ({FmtSignedPct(pnlPct)}) while structure holds ({stage}, Fresh-Cash {freshCashScore}/100) — hold ONLY above ₹{recStop:F1} so it never becomes a sunk-cost trap.";
                actionRule = $"Strict cut-loss if daily close < ₹{recStop:F1}";
            }
        }
        // 7. Flat / Small Gain (0% to +5%)
        else
        {
            if (stage4 || promoterDumping || freshCashScore < 38)
            {
                code = "ROTATE_DEAD_MONEY";
                cat = "TRIM";
                label = "🟠 EXIT DEAD MONEY";
                urgency = 2;
                biasTag = "Stagnant / Weak Trend";
                headline = $"Flat ({FmtSignedPct(pnlPct)}) in {stage} with Fresh-Cash {freshCashScore}/100 (NO) — exit near break-even instead of waiting for a breakdown.";
                actionRule = "Exit near break-even & rotate to stronger Stage-2 leader";
            }
            else if ((pos.PlanLocked && daysHeld >= maxDays) || (daysHeld >= 30 && rs60d < -4.0 && freshCashScore < 48))
            {
                code = "ROTATE_DEAD_MONEY";
                cat = "TRIM";
                label = "🟠 EXIT DEAD MONEY";
                urgency = 2;
                biasTag = "Time Stop / Dead Money";
                headline = $"Tied up {daysHeld}d at {FmtSignedPct(pnlPct)} while lagging Nifty ({FmtSignedPct(rs60d)}) — rotate capital into fresh momentum leaders.";
                actionRule = "Free capital or tighten stop to break-even";
            }
            else if (stage2 || isEvoEarlySm || freshCashScore >= 65)
            {
                code = "STRONG_HOLD";
                cat = "HOLD";
                label = "🟢 STRONG HOLD";
                urgency = 4;
                biasTag = isEvoEarlySm ? "Evo + Early SM Setup" : "Early Stage-2";
                headline = $"Constructive setup ({FmtSignedPct(pnlPct)}, {stage}, Fresh-Cash {freshCashScore}/100) — hold with hard floor at ₹{recStop:F1}.";
                actionRule = $"Hold · Protect downside at ₹{recStop:F1}";
            }
            else
            {
                code = "HOLD_TIGHT_STOP";
                cat = "WATCH";
                label = "🟡 HOLD · TIGHT STOP";
                urgency = 3;
                biasTag = "Prove It Zone";
                headline = $"Near entry ({FmtSignedPct(pnlPct)}, {stage}) — give it room ONLY above ₹{recStop:F1}; exit if support fails.";
                actionRule = $"Hard stop ₹{recStop:F1} ({recStopReason})";
            }
        }

        // Crisp, clean-formatted drivers (ZERO double-signs or 10x digits!)
        var drivers = new List<string>
        {
            $"Fresh-Cash Test: {freshCashScore}/100 ({wouldBuy}) · {stage} · Bucket: {(isCoreBucket ? "Core Demat" : "Trading")}",
            $"60D RS vs Nifty: {FmtSignedPct(rs60d)} · RSI {rsi14:F0} · Ladder: {exitLadderStage}"
        };
        if (pnlPct >= 5.0 && ddFromPeakPct >= 2.0)
            drivers.Add($"Off Peak: -{FmtPct(ddFromPeakPct)} from ₹{peak:F1} ({profitGivebackPct:F0}% of peak gain given back)");
        else if (pnlPct < 0)
            drivers.Add($"Breakeven Math: Down {FmtSignedPct(pnlPct)} → needs +{FmtPct(breakevenClimbPct)} rally to recover");
        if (delivPct.HasValue)
            drivers.Add($"NSE Deliv: {delivPct.Value:F0}% · Down-Day RS: {FmtSignedPct(downDayRs)} · Churn: {churn:F1}");
        if (distScore >= 55.0)
            drivers.Add($"⚠️ Smart Money Distribution Score: {distScore:F0}/100");
        if (promoterDumping)
            drivers.Add($"🚨 Promoter Holding Cut: {FmtSignedPct(promDelta!.Value)} QoQ");
        if (isEvoEarlySm)
            drivers.Add("🔥 Active Evo + Early Smart Money Leader today");
        if (!string.IsNullOrWhiteSpace(corpActionWarn))
            drivers.Add($"⚠️ {corpActionWarn}");
        if (!string.IsNullOrWhiteSpace(financialRating))
            drivers.Add($"Screener Financials: {financialRating}");

        return new PositionAdviceItem
        {
            PositionId = pos.Id,
            Symbol = pos.Symbol,
            ResolvedDataSymbol = resolvedSym,
            DataAvailable = true,
            VerdictCode = code,
            VerdictCategory = cat,
            VerdictLabel = label,
            UrgencyRank = urgency,
            BiasGuardTag = biasTag,
            HeadlineAction = headline,
            ActionRuleSummary = actionRule,
            Drivers = drivers,
            FreshCashScore = freshCashScore,
            WouldBuyFreshToday = wouldBuy,
            CurrentPrice = Math.Round((decimal)price, 2),
            PositionValueInr = Math.Round((decimal)posVal, 0),
            PnlPct = Math.Round((decimal)pnlPct, 2),
            PeakPrice = Math.Round((decimal)peak, 2),
            DrawdownFromPeakPct = Math.Round((decimal)ddFromPeakPct, 1),
            ProfitGivebackPct = Math.Round((decimal)profitGivebackPct, 1),
            BreakevenClimbNeededPct = Math.Round((decimal)breakevenClimbPct, 1),
            RecommendedStopLoss = Math.Round((decimal)recStop, 2),
            RecommendedStopReason = recStopReason,
            DistanceToStopPct = Math.Round((decimal)distToStopPct, 1),
            BreakevenPlusTaxStop = Math.Round((decimal)bePlusTaxStop, 2),
            Chandelier22dStop = Math.Round((decimal)chandelier22d, 2),
            ExitLadderStage = exitLadderStage,
            DaysHeld = daysHeld,
            IsSettlingPeriod = isSettling,
            ResolvedBucket = resolvedBucket,
            ResolvedStrategyTag = resolvedStrategy,
            IsMicroDust = isMicroDust,
            CorporateActionWarning = corpActionWarn,
            MarketStage = stage,
            Ema20 = Math.Round((decimal)ema20, 2),
            Ema50 = Math.Round((decimal)ema50, 2),
            Sma200 = Math.Round((decimal)sma200, 2),
            Rsi14 = Math.Round(rsi14, 1),
            Rs60dVsNiftyPct = Math.Round(rs60d, 1),
            DownDayRsPct = Math.Round(downDayRs, 2),
            DeliveryPct = delivPct.HasValue ? Math.Round(delivPct.Value, 1) : null,
            ChurnRatio = Math.Round(churn, 2),
            DistributionScore = Math.Round(distScore, 0),
            PromoterQoQDeltaPct = promDelta.HasValue ? Math.Round(promDelta.Value, 2) : null,
            IsEvoEarlySmartMoney = isEvoEarlySm,
            FinancialRating = financialRating
        };
    }

    private Dictionary<string, string> LoadCachedFinancialRatings()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(_intelCacheDir)) return map;
        foreach (var file in Directory.EnumerateFiles(_intelCacheDir, "*.json"))
        {
            try
            {
                string key = Path.GetFileNameWithoutExtension(file);
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                if (doc.RootElement.TryGetProperty("Report", out var rep)
                    && rep.TryGetProperty("RecentFinancials", out var fin)
                    && fin.TryGetProperty("Rating", out var rEl))
                {
                    string rating = rEl.GetString() ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(rating))
                        map[key] = rating;
                }
            }
            catch { }
        }
        return map;
    }

    private static string StripSuffix(string sym)
    {
        string s = (sym ?? string.Empty).Trim().ToUpperInvariant();
        if (s.EndsWith(".NS", StringComparison.Ordinal)) return s[..^3];
        if (s.EndsWith(".BO", StringComparison.Ordinal)) return s[..^3];
        return s;
    }

    private static string NormalizeCacheKey(string symbol)
        => symbol.Trim().ToUpperInvariant().Replace(".", "_");

    private static double ComputeLastSma(double[] values, int period)
    {
        if (values.Length == 0 || period <= 0) return 0;
        int start = Math.Max(0, values.Length - period);
        double sum = 0;
        for (int i = start; i < values.Length; i++) sum += values[i];
        return sum / (values.Length - start);
    }

    private static double ComputeLastEma(double[] values, int period)
    {
        if (values.Length == 0) return 0;
        double k = 2.0 / (period + 1.0);
        double ema = values[0];
        for (int i = 1; i < values.Length; i++)
            ema = values[i] * k + ema * (1.0 - k);
        return ema;
    }

    private static double ComputeLastAtr(double[] highs, double[] lows, double[] closes, int period)
    {
        if (closes.Length < 2 || period <= 0) return closes.Length > 0 ? closes[^1] * 0.025 : 0;
        int start = Math.Max(1, closes.Length - period);
        double sum = 0;
        for (int i = start; i < closes.Length; i++)
        {
            double tr = Math.Max(highs[i] - lows[i], Math.Max(Math.Abs(highs[i] - closes[i - 1]), Math.Abs(lows[i] - closes[i - 1])));
            sum += tr;
        }
        return sum / (closes.Length - start);
    }

    private static double ComputeLastRsi(double[] closes, int period)
    {
        if (closes.Length <= period) return 50.0;
        double avgGain = 0, avgLoss = 0;
        for (int i = 1; i <= period; i++)
        {
            double d = closes[i] - closes[i - 1];
            if (d > 0) avgGain += d; else avgLoss -= d;
        }
        avgGain /= period;
        avgLoss /= period;
        for (int i = period + 1; i < closes.Length; i++)
        {
            double d = closes[i] - closes[i - 1];
            avgGain = (avgGain * (period - 1) + (d > 0 ? d : 0)) / period;
            avgLoss = (avgLoss * (period - 1) + (d < 0 ? -d : 0)) / period;
        }
        return avgLoss < 1e-9 ? 100.0 : 100.0 - 100.0 / (1.0 + avgGain / avgLoss);
    }

    private static (double Now, double Prev) ComputeLastMacdPair(double[] closes)
    {
        if (closes.Length < 30) return (0, 0);
        double e12 = closes[0], e26 = closes[0], sig = 0;
        double prevHist = 0, curHist = 0;
        for (int i = 1; i < closes.Length; i++)
        {
            e12 = e12 * (11.0 / 13.0) + closes[i] * (2.0 / 13.0);
            e26 = e26 * (25.0 / 27.0) + closes[i] * (2.0 / 27.0);
            double macd = e12 - e26;
            sig = sig * (8.0 / 10.0) + macd * (2.0 / 10.0);
            prevHist = curHist;
            curHist = macd - sig;
        }
        return (curHist, prevHist);
    }

    private static double ComputeRs60d(List<StockQuote> quotes, List<StockQuote>? benchmark)
    {
        int n = quotes.Count;
        int lb = Math.Min(60, n - 1);
        if (lb < 10) return 0.0;
        double c0 = (double)quotes[n - 1 - lb].Close;
        double c1 = (double)quotes[n - 1].Close;
        if (c0 <= 0) return 0.0;
        double stockRet = (c1 / c0 - 1.0) * 100.0;
        if (benchmark == null || benchmark.Count < lb + 1) return stockRet;

        double b0 = (double)benchmark[^Math.Min(benchmark.Count, lb + 1)].Close;
        double b1 = (double)benchmark[^1].Close;
        double benchRet = b0 > 0 ? (b1 / b0 - 1.0) * 100.0 : 0.0;
        return stockRet - benchRet;
    }

    private static double MinSlice(double[] arr, int start, int endExclusive)
    {
        double m = double.MaxValue;
        for (int i = start; i < endExclusive; i++)
            if (arr[i] < m) m = arr[i];
        return m == double.MaxValue ? 0.0 : m;
    }

    private static double MaxSlice(double[] arr, int start, int endExclusive)
    {
        double m = double.MinValue;
        for (int i = start; i < endExclusive; i++)
            if (arr[i] > m) m = arr[i];
        return m == double.MinValue ? 0.0 : m;
    }
}
