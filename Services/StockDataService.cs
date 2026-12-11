using System.Collections.Concurrent;
using System.Text;
using IndianStockAnalyzer.Models;
using IndianStockAnalyzer.Services.Evolution;

namespace IndianStockAnalyzer.Services;

public class StockDataService : IStockDataService
{
    private readonly IMarketDataProvider _marketDataProvider;
    private readonly IStockIntelligenceService _intelligenceService;
    private readonly ITechnicalAnalysisService _taService;
    private readonly IPositionSizingService _positionSizingService;
    private readonly IUniverseAlgoOptimizerService _algoOptimizer;
    private readonly IEvolutionEngineService _evolutionEngine;
    private readonly ILocalHistoricalDataStore? _localStore;
    private readonly ISmartMoneyGaService? _smartMoneyGa;
    private readonly IInstitutionalDataScraperService? _institutionalScraper;
    private readonly ILogger<StockDataService> _logger;
    private readonly IHostApplicationLifetime _applicationLifetime;
    private readonly List<StockMetadata> _stockUniverse;
    private List<StockQuote>? _cachedNiftyBenchmarkQuotes;

    private readonly ConcurrentDictionary<string, (StockAnalysisResponse Response, DateTime CachedAt)> _cache = new();
    private readonly ConcurrentDictionary<string, (UnifiedBuyRankingsResponse Response, int AnalyzedCount, DateTime CachedAt)> _unifiedRankingsCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, StockAnalysisResponse> _latestAnalysisBySymbol = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, List<StockQuote>> _universeQuotes = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _optimizerLock = new(1, 1);
    private UniverseOptimizationResult? _latestOptimizationResult;
    private readonly object _watchlistScansLock = new();
    private readonly Dictionary<string, WatchlistScanState> _watchlistScans = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _watchlistConcurrencyGate = new(8);
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(2);

    private sealed class WatchlistScanState
    {
        public string Regime { get; }
        public ConcurrentDictionary<string, WatchlistItem> Items { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int ProcessedSymbols;
        public int FailedSymbols;
        public bool IsComplete;
        public DateTime CompletedAt;

        public WatchlistScanState(string regime)
        {
            Regime = regime;
        }
    }

    public static readonly List<StockMetadata> CuratedStocks = new()
    {
        new() { Symbol = "RELIANCE.NS", Name = "Reliance Industries Ltd", Sector = "Energy & Conglomerate", Category = "NIFTY 50" },
        new() { Symbol = "TCS.NS", Name = "Tata Consultancy Services", Sector = "Information Tech", Category = "NIFTY 50" },
        new() { Symbol = "INFY.NS", Name = "Infosys Limited", Sector = "Information Tech", Category = "NIFTY 50" },
        new() { Symbol = "HDFCBANK.NS", Name = "HDFC Bank Limited", Sector = "Private Banking", Category = "NIFTY 50" },
        new() { Symbol = "ICICIBANK.NS", Name = "ICICI Bank Limited", Sector = "Private Banking", Category = "NIFTY 50" },
        new() { Symbol = "SBIN.NS", Name = "State Bank of India", Sector = "PSU Banking", Category = "NIFTY 50" },
        new() { Symbol = "TATAMOTORS.NS", Name = "Tata Motors Limited", Sector = "Automobile", Category = "NIFTY 50" },
        new() { Symbol = "BHARTIARTL.NS", Name = "Bharti Airtel Limited", Sector = "Telecommunications", Category = "NIFTY 50" },
        new() { Symbol = "ITC.NS", Name = "ITC Limited", Sector = "FMCG", Category = "NIFTY 50" },
        new() { Symbol = "LT.NS", Name = "Larsen & Toubro Ltd", Sector = "Infrastructure", Category = "NIFTY 50" },
        new() { Symbol = "TRENT.NS", Name = "Trent Limited (Tata)", Sector = "Retail & Consumer", Category = "MID CAP" },
        new() { Symbol = "BEL.NS", Name = "Bharat Electronics Ltd", Sector = "Aerospace & Defence", Category = "MID CAP" },
        new() { Symbol = "HAL.NS", Name = "Hindustan Aeronautics Ltd", Sector = "Defence & Aviation", Category = "MID CAP" },
        new() { Symbol = "MAZDOCK.NS", Name = "Mazagon Dock Shipbuilders", Sector = "Defence / Marine", Category = "MID CAP" },
        new() { Symbol = "BSE.NS", Name = "BSE Limited", Sector = "Financial Exchange", Category = "MID CAP" },
        new() { Symbol = "CDSL.NS", Name = "Central Depository Services", Sector = "Financial Services", Category = "MID CAP" },
        new() { Symbol = "POLYCAB.NS", Name = "Polycab India Limited", Sector = "Cables & Electricals", Category = "MID CAP" },
        new() { Symbol = "DIXON.NS", Name = "Dixon Technologies Ltd", Sector = "Electronics Mfg", Category = "MID CAP" },
        new() { Symbol = "PERSISTENT.NS", Name = "Persistent Systems Ltd", Sector = "IT Services", Category = "MID CAP" },
        new() { Symbol = "TATAPOWER.NS", Name = "Tata Power Company Ltd", Sector = "Power & Green Energy", Category = "MID CAP" },
        new() { Symbol = "ZOMATO.NS", Name = "Zomato Limited", Sector = "Consumer Internet", Category = "MID CAP" },
        new() { Symbol = "KALYANKJIL.NS", Name = "Kalyan Jewellers India", Sector = "Gems & Jewellery", Category = "MID CAP" },
        new() { Symbol = "SUZLON.NS", Name = "Suzlon Energy Limited", Sector = "Wind Renewable Energy", Category = "PENNY / SMALL" },
        new() { Symbol = "YESBANK.NS", Name = "Yes Bank Limited", Sector = "Private Banking", Category = "PENNY / SMALL" },
        new() { Symbol = "IDEA.NS", Name = "Vodafone Idea Limited", Sector = "Telecom Services", Category = "PENNY / SMALL" },
        new() { Symbol = "JPPOWER.NS", Name = "Jaiprakash Power Ventures", Sector = "Thermal & Hydro Power", Category = "PENNY / SMALL" },
        new() { Symbol = "RPOWER.NS", Name = "Reliance Power Limited", Sector = "Power Generation", Category = "PENNY / SMALL" },
        new() { Symbol = "SOUTHBANK.NS", Name = "South Indian Bank Ltd", Sector = "Private Banking", Category = "PENNY / SMALL" },
        new() { Symbol = "IRFC.NS", Name = "Indian Railway Finance Corp", Sector = "Railway NBFC", Category = "PENNY / SMALL" },
        new() { Symbol = "NHPC.NS", Name = "NHPC Limited", Sector = "Hydroelectric Power", Category = "PENNY / SMALL" },
        new() { Symbol = "UCOBANK.NS", Name = "UCO Bank", Sector = "PSU Banking", Category = "PENNY / SMALL" },
        new() { Symbol = "IRB.NS", Name = "IRB Infrastructure Developers", Sector = "Highways & Tolls", Category = "PENNY / SMALL" }
    };

    public StockDataService(
        IMarketDataProvider marketDataProvider,
        IStockIntelligenceService intelligenceService,
        ITechnicalAnalysisService taService,
        IPositionSizingService positionSizingService,
        IUniverseAlgoOptimizerService algoOptimizer,
        IEvolutionEngineService evolutionEngine,
        ILogger<StockDataService> logger,
        IHostEnvironment environment,
        IHostApplicationLifetime applicationLifetime,
        ILocalHistoricalDataStore? localStore = null,
        ISmartMoneyGaService? smartMoneyGa = null,
        IInstitutionalDataScraperService? institutionalScraper = null)
    {
        _marketDataProvider = marketDataProvider;
        _intelligenceService = intelligenceService;
        _taService = taService;
        _positionSizingService = positionSizingService;
        _algoOptimizer = algoOptimizer;
        _evolutionEngine = evolutionEngine;
        _localStore = localStore;
        _smartMoneyGa = smartMoneyGa;
        _institutionalScraper = institutionalScraper;
        _logger = logger;
        _applicationLifetime = applicationLifetime;
        _stockUniverse = LoadStockUniverse(environment.ContentRootPath);
    }

    public List<StockMetadata> SearchSymbols(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return _stockUniverse.Take(12).ToList();
        }

        string q = query.Trim().ToUpperInvariant();
        string qNoSuffix = q.Replace(".NS", "").Replace(".BO", "");
        string? aliasTarget = SymbolAliases.TryGetValue(qNoSuffix, out var mapped) ? mapped : null;

        return _stockUniverse
            .Where(s => s.Symbol.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        s.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        s.Sector.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        s.Category.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        (aliasTarget != null && s.Symbol.Equals(aliasTarget, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(s => aliasTarget != null && s.Symbol.Equals(aliasTarget, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(s => s.Symbol.Equals($"{qNoSuffix}.NS", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(s => s.Symbol.StartsWith(qNoSuffix, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(s => string.Equals(s.Category, "NIFTY 50", StringComparison.OrdinalIgnoreCase))
            .ThenBy(s => s.Symbol.Length)
            .ToList();
    }

    private (MarketRegimeInfo Info, DateTime CachedAt)? _cachedRegime;

    public void InvalidateCaches()
    {
        _cache.Clear();
        _unifiedRankingsCache.Clear();
        _cachedRegime = null;
        _intelligenceService.InvalidateCache();
        lock (_watchlistScansLock)
        {
            _watchlistScans.Clear();
        }
    }

    private static MarketChartResult BuildChartResultFromLocalQuotes(string symbol, string companyName, List<StockQuote> quotes, bool adjusted)
    {
        var last = quotes[^1];
        decimal prevClose = quotes.Count >= 2 ? quotes[^2].Close : last.Open;
        decimal change = last.Close - prevClose;
        decimal changePct = prevClose > 0m ? (change / prevClose) * 100m : 0m;
        var lastYear = quotes.Skip(Math.Max(0, quotes.Count - 252)).ToList();
        decimal high52 = lastYear.Count > 0 ? lastYear.Max(q => q.High) : last.High;
        decimal low52 = lastYear.Count > 0 ? lastYear.Min(q => q.Low) : last.Low;

        return new MarketChartResult
        {
            Symbol = symbol,
            CompanyName = companyName,
            CurrentPrice = Math.Round(last.Close, 2),
            Change = Math.Round(change, 2),
            ChangePercent = Math.Round(changePct, 2),
            DayHigh = Math.Round(last.High, 2),
            DayLow = Math.Round(last.Low, 2),
            Volume = last.Volume,
            FiftyTwoWeekHigh = Math.Round(high52, 2),
            FiftyTwoWeekLow = Math.Round(low52, 2),
            DailyQuotes = quotes,
            DataQuality = new DataQualityInfo
            {
                ProviderName = "Local 1999-2026 Warehouse + Yahoo Delta",
                FreshnessStatus = "EndOfDay",
                IsLiveQuote = false,
                IsCached = true,
                QuoteTimestampUtc = DateTime.UtcNow,
                LastBarDate = last.Date,
                CandleCount = quotes.Count,
                CorporateActionsAdjusted = adjusted
            }
        };
    }

    public Task<StockIntelligenceReport> GetStockIntelligenceAsync(string rawSymbol, bool forceRefresh = false, CancellationToken ct = default)
    {
        string symbol = NormalizeSymbol(rawSymbol);
        var meta = _stockUniverse.FirstOrDefault(s => s.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase));
        return _intelligenceService.GetStockIntelligenceAsync(symbol, meta?.Name, forceRefresh, ct, allowGemini: false);
    }

    public async Task<GeminiStockVerdictInfo> RunGeminiStockAnalysisAsync(
        string rawSymbol,
        string range = "1y",
        string marketRegime = "auto",
        bool forceRefresh = false,
        CancellationToken ct = default)
    {
        var analysis = await GetStockAnalysisAsync(rawSymbol, range, marketRegime, ct, refreshFromSource: false, includeExtendedData: true);
        var verdict = await _intelligenceService.AnalyzeStockWithGeminiAsync(analysis, forceRefresh, ct);
        analysis.GeminiVerdict = verdict;

        // Keep cached analysis and watchlist items in sync with the explicit Gemini rating
        string symbol = analysis.Symbol;
        _latestAnalysisBySymbol[symbol] = analysis;
        foreach (var kv in _cache)
        {
            if (kv.Key.StartsWith(symbol + "_", StringComparison.OrdinalIgnoreCase))
            {
                kv.Value.Response.GeminiVerdict = verdict;
            }
        }
        if (verdict.AnalyzedByGemini)
        {
            foreach (var scan in _watchlistScans.Values)
            {
                if (scan.Items.TryGetValue(symbol, out var wItem))
                {
                    wItem.GeminiOverallRating = verdict.OverallRating;
                    wItem.GeminiSwingRating = verdict.SwingEntryRating;
                    wItem.GeminiPositionalRating = verdict.PositionalEntryRating;
                }
            }
        }

        return verdict;
    }

    public async Task<MarketRegimeInfo> GetMarketRegimeAsync(CancellationToken ct = default)
    {
        if (_cachedRegime.HasValue && (DateTime.UtcNow - _cachedRegime.Value.CachedAt) < TimeSpan.FromMinutes(3))
        {
            // Immediately refresh pre-scan cache as soon as live Nifty 500 breadth becomes available
            if (_cachedRegime.Value.Info.BreadthFromLiveScan || !ComputeBreadthAndSectorsFromActiveScan().HasBreadth)
            {
                return _cachedRegime.Value.Info;
            }
        }

        try
        {
            var niftyTask = _marketDataProvider.FetchChartAsync("^NSEI", "1y", includeExtendedData: false, ct);
            var vixTask = TryFetchIndiaVixAsync(ct);
            await Task.WhenAll(niftyTask, vixTask);

            var niftyChart = niftyTask.Result;
            var (vixVal, vixChgPct) = vixTask.Result;
            if (niftyChart.DailyQuotes.Count >= 60)
            {
                _cachedNiftyBenchmarkQuotes = niftyChart.DailyQuotes;
            }

            var niftyInd = _taService.CalculateIndicators(
                niftyChart.DailyQuotes,
                niftyChart.CurrentPrice,
                niftyChart.Volume,
                niftyChart.FiftyTwoWeekHigh,
                niftyChart.FiftyTwoWeekLow);

            decimal price = niftyChart.CurrentPrice;
            decimal ema50 = niftyInd.Ema50 ?? (price * 0.96m);
            decimal ema200 = niftyInd.Ema200 ?? (price * 0.90m);
            decimal high52w = niftyChart.FiftyTwoWeekHigh > 0 ? niftyChart.FiftyTwoWeekHigh : price * 1.05m;
            decimal dist52High = Math.Round(((high52w - price) / high52w) * 100m, 1);

            // Incorporate Nifty 500 breadth & A/D ratio from active watchlist scan if available
            var (breadthPct, advances, declines, adRatio, hasBreadth, topSectors) = ComputeBreadthAndSectorsFromActiveScan();

            string volEnv = vixVal switch
            {
                > 22m => "Elevated Volatility",
                > 16m => "Moderate Volatility",
                > 0m => "Low / Calm Volatility",
                _ => "Normal"
            };

            // Composite regime score (0-100) across Nifty trend, VIX, and Nifty 500 breadth
            int regimeScore = 50;
            if (price > ema50 && ema50 > ema200) regimeScore += 22;
            else if (price > ema200) regimeScore += 10;
            else if (price < ema50 && price < ema200) regimeScore -= 25;

            if (dist52High <= 6m) regimeScore += 10;
            else if (dist52High > 15m) regimeScore -= 10;

            if (vixVal.HasValue)
            {
                if (vixVal.Value <= 15m) regimeScore += 10;
                else if (vixVal.Value <= 20m) regimeScore += 3;
                else if (vixVal.Value > 23m) regimeScore -= 14;
            }

            bool weakBreadthDivergence = false;
            if (hasBreadth && breadthPct.HasValue)
            {
                bool adWeak = adRatio.HasValue && adRatio.Value < 0.80m;
                if (breadthPct.Value >= 62m && (!adRatio.HasValue || adRatio.Value >= 1.15m)) regimeScore += 10;
                else if (breadthPct.Value >= 50m && !adWeak) regimeScore += 4;
                else if (breadthPct.Value < 45m || (adRatio.HasValue && adRatio.Value < 0.75m))
                {
                    regimeScore -= 14;
                    weakBreadthDivergence = true;
                }
                else
                {
                    regimeScore -= 6;
                    weakBreadthDivergence = true;
                }
            }
            regimeScore = Math.Clamp(regimeScore, 0, 100);
            // Hard breadth cap: NEVER declare Strong Bullish when >50% of Nifty 500 is declining (breadth < 50% or A/D < 0.80)
            if (weakBreadthDivergence)
            {
                regimeScore = Math.Min(regimeScore, 68);
            }

            string regime;
            string displayName;
            string summary;
            string recStrategy;

            if (price < ema50 && price < ema200 && regimeScore < 42)
            {
                regime = "bearish";
                displayName = "🐻 Bearish / Correction";
                summary = $"NIFTY 50 at {price:N0} ({niftyChart.ChangePercent:+0.00;-0.00}%) is below both 50 EMA ({ema50:N0}) and 200 EMA ({ema200:N0}).{(vixVal.HasValue ? $" India VIX: {vixVal:N2}." : string.Empty)} Capital preservation mode active.";
                recStrategy = "70-100% Cash Preservation · Relative Strength Leaders & Extreme Washouts Only";
            }
            else if (price > ema50 && ema50 > ema200 && dist52High <= 10m && (!vixVal.HasValue || vixVal.Value <= 20m) && !weakBreadthDivergence && regimeScore >= 72)
            {
                regime = "strong_bullish";
                displayName = "🚀 Strong Bullish";
                summary = $"NIFTY 50 at {price:N0} ({niftyChart.ChangePercent:+0.00;-0.00}%) holds firmly above rising 50 EMA ({ema50:N0}) and 200 EMA ({ema200:N0}), {dist52High:N1}% off 52W High.{(vixVal.HasValue ? $" India VIX {vixVal:N2} ({volEnv})." : string.Empty)}";
                recStrategy = "Minervini SEPA Breakouts & Stage-2 Trend Following";
            }
            else if (price > ema200 && (price >= ema50 || ema50 > ema200) && regimeScore >= 52)
            {
                regime = "weak_bullish";
                displayName = weakBreadthDivergence ? "🐂 Weak Bullish (Narrow Breadth)" : "🐂 Weak Bullish (Selective)";
                summary = weakBreadthDivergence
                    ? $"NIFTY 50 at {price:N0} is supported by heavyweights above 200 EMA ({ema200:N0}), but broad Nifty 500 breadth is weak ({breadthPct:N0}%, A/D {adRatio:N2}) — breakout failure risk is elevated."
                    : $"NIFTY 50 at {price:N0} remains above 200 EMA ({ema200:N0}), but momentum/breadth or VIX ({vixVal?.ToString("N2") ?? "--"}) warrants selectivity.";
                recStrategy = "Pullback Entries on Leading Sectors · Tighter Position Sizing";
            }
            else
            {
                regime = "sideways";
                displayName = "🦀 Sideways / Range-Bound";
                summary = $"NIFTY 50 at {price:N0} is oscillating between {ema200:N0} and {ema50:N0} with mixed breadth. Breakout failure risk is elevated.";
                recStrategy = "Support & Lower Bollinger Band Mean Reversion";
            }

            // Module 2: Continuous Regime Exposure Multiplier w_reg in [0.0, 1.0]
            double bEff = breadthPct.HasValue ? (double)breadthPct.Value : (weakBreadthDivergence ? 45.0 : 60.0);
            double wBreadth = Math.Clamp((bEff - 25.0) / 45.0, 0.0, 1.0);
            double dist50Pct = ema50 > 0m ? (double)((price - ema50) / ema50 * 100m) : 0.0;
            double dist200Pct = ema200 > 0m ? (double)((price - ema200) / ema200 * 100m) : 0.0;
            double wTrend = Math.Clamp(0.50 + dist50Pct * 0.06 + dist200Pct * 0.03, 0.15, 1.0);
            double vixEff = vixVal.HasValue ? (double)vixVal.Value : 15.0;
            double wVol = Math.Clamp(1.0 - Math.Max(0.0, vixEff - 16.0) * 0.045, 0.20, 1.0);
            double wReg = Math.Clamp(0.50 * wBreadth + 0.30 * wTrend + 0.20 * wVol, 0.15, 1.0);
            if (bEff < 50.0 || weakBreadthDivergence) wReg = Math.Min(wReg, 0.50); // 50% throttle when breadth < 50%
            string recHorizon = bEff < 55.0 ? "Positional (3–8W)" : "Swing / Positional";

            var info = new MarketRegimeInfo
            {
                DetectedRegime = regime,
                DisplayName = displayName,
                IndexSymbol = "^NSEI",
                IndexName = "NIFTY 50",
                CurrentPrice = price,
                ChangePercent = niftyChart.ChangePercent,
                Ema50 = ema50,
                Ema200 = ema200,
                DistanceFrom52WHighPct = dist52High,
                IndiaVix = vixVal,
                IndiaVixChangePercent = vixChgPct,
                VolatilityEnvironment = volEnv,
                Nifty500BreadthPct = breadthPct,
                AdvanceCount = advances,
                DeclineCount = declines,
                AdvanceDeclineRatio = adRatio,
                BreadthFromLiveScan = hasBreadth,
                RegimeScore = regimeScore,
                TopSectors = topSectors,
                Summary = summary,
                RecommendedStrategy = recStrategy,
                RegimeExposureMultiplier = Math.Round((decimal)wReg, 2),
                RecommendedHorizonMode = recHorizon,
                FeedSourceLabel = niftyChart.DataQuality.IsLiveQuote ? "YF Live Tick" : $"YF {niftyChart.DataQuality.FreshnessStatus}",
                DataFreshness = niftyChart.DataQuality.FreshnessStatus
            };

            _cachedRegime = (info, DateTime.UtcNow);
            return info;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to calculate NIFTY 50 regime from live feed. Falling back to default baseline.");
            var fallback = new MarketRegimeInfo
            {
                DetectedRegime = "weak_bullish",
                DisplayName = "🐂 Weak Bullish (Baseline Fallback)",
                IndexSymbol = "^NSEI",
                IndexName = "NIFTY 50",
                CurrentPrice = 24800m,
                ChangePercent = 0.0m,
                Ema50 = 24350m,
                Ema200 = 23200m,
                DistanceFrom52WHighPct = 5.0m,
                VolatilityEnvironment = "Unavailable (Fallback)",
                RegimeScore = 58,
                Summary = "Live macro feed unavailable; operating on conservative Weak Bullish baseline.",
                RecommendedStrategy = "Selective Pullbacks & Strict Risk Control",
                DataFreshness = "SyntheticFallback"
            };
            _cachedRegime = (fallback, DateTime.UtcNow);
            return fallback;
        }
    }

    private async Task<(decimal? Vix, decimal? ChangePct)> TryFetchIndiaVixAsync(CancellationToken ct)
    {
        try
        {
            var vixChart = await _marketDataProvider.FetchChartAsync("^INDIAVIX", "1mo", includeExtendedData: false, ct);
            return (vixChart.CurrentPrice, vixChart.ChangePercent);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Could not fetch ^INDIAVIX; continuing without VIX.");
            return (null, null);
        }
    }

    private (decimal? BreadthPct, int Advances, int Declines, decimal? AdRatio, bool HasBreadth, List<SectorStrengthItem> TopSectors) ComputeBreadthAndSectorsFromActiveScan()
    {
        WatchlistScanState? bestScan;
        lock (_watchlistScansLock)
        {
            bestScan = _watchlistScans.Values
                .OrderByDescending(s => s.Items.Values.Count(i => i.IsAnalyzed))
                .FirstOrDefault();
        }

        if (bestScan == null)
        {
            return (null, 0, 0, null, false, new List<SectorStrengthItem>());
        }

        var analyzed = bestScan.Items.Values.Where(i => i.IsAnalyzed).ToList();
        if (analyzed.Count < 15)
        {
            return (null, 0, 0, null, false, new List<SectorStrengthItem>());
        }

        int advances = analyzed.Count(i => i.ChangePercent > 0);
        int declines = analyzed.Count(i => i.ChangePercent < 0);
        decimal adRatio = declines > 0 ? Math.Round((decimal)advances / declines, 2) : advances;
        decimal breadthPct = Math.Round((decimal)analyzed.Count(i => i.TradeQualityScore >= 60 || i.SwingAction.Contains("BUY") || i.PositionalAction.Contains("BUY")) / analyzed.Count * 100m, 1);

        var topSectors = ComputeSectorStrength(analyzed).Take(5).ToList();
        return (breadthPct, advances, declines, adRatio, true, topSectors);
    }

    public async Task<StockAnalysisResponse> GetStockAnalysisAsync(
        string rawSymbol,
        string range = "1y",
        string marketRegime = "auto",
        CancellationToken ct = default,
        bool refreshFromSource = false,
        bool includeExtendedData = true)
    {
        string symbol = ResolveSymbol(rawSymbol);

        if (string.Equals(marketRegime, "auto", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(marketRegime))
        {
            var detected = await GetMarketRegimeAsync(ct);
            marketRegime = detected.DetectedRegime;
        }
        else
        {
            marketRegime = _taService.NormalizeRegime(marketRegime);
        }

        string cacheKey = $"{symbol}_{range}_{marketRegime}_{(includeExtendedData ? "ext" : "std")}";

        if (!refreshFromSource && _cache.TryGetValue(cacheKey, out var cached) && (DateTime.UtcNow - cached.CachedAt) < CacheDuration)
        {
            var cachedResp = CloneAsCachedResponse(cached.Response, cached.CachedAt);
            cachedResp.AlgoConfirmation = ResolveStockAlgoConfirmation(symbol, marketRegime);
            if (includeExtendedData && !symbol.StartsWith("^"))
            {
                var intel = _intelligenceService.TryGetCached(symbol)
                            ?? await _intelligenceService.GetStockIntelligenceAsync(symbol, cachedResp.CompanyName, forceRefresh: false, ct, allowGemini: false);
                cachedResp.NewsSentiment = intel.NewsSentiment;
                cachedResp.RecentFinancials = intel.RecentFinancials;
                // NEVER auto-call Gemini API on stock load; only reuse an already-cached Gemini verdict or show On-Demand prompt
                cachedResp.GeminiVerdict = _intelligenceService.TryGetCachedGeminiVerdict(symbol, marketRegime)
                    ?? _intelligenceService.BuildOnDemandGeminiVerdict(symbol, marketRegime);
            }
            return cachedResp;
        }

        var metaForIntel = _stockUniverse.FirstOrDefault(s => s.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase));
        Task<StockIntelligenceReport>? intelTask = (includeExtendedData && !symbol.StartsWith("^"))
            ? _intelligenceService.GetStockIntelligenceAsync(symbol, metaForIntel?.Name, refreshFromSource, ct, allowGemini: false)
            : null;

        StockAnalysisResponse response;
        try
        {
            MarketChartResult chartResult;
            // For background 501-stock scanner (non-extended) or long-range history, serve local-first with incremental Yahoo delta sync!
            if (!includeExtendedData && !refreshFromSource && _localStore != null && !symbol.StartsWith("^"))
            {
                var (localQuotes, adj, _, _) = await _localStore.GetOrSyncHistoryAsync(symbol, range, forceDeltaSync: false, ct);
                if (localQuotes.Count >= 35)
                {
                    chartResult = BuildChartResultFromLocalQuotes(symbol, metaForIntel?.Name ?? symbol, localQuotes, adj);
                }
                else
                {
                    chartResult = await _marketDataProvider.FetchChartAsync(symbol, range, includeExtendedData, ct);
                }
            }
            else
            {
                chartResult = await _marketDataProvider.FetchChartAsync(symbol, range, includeExtendedData, ct);
            }
            if (_cachedNiftyBenchmarkQuotes == null && _localStore != null && !symbol.StartsWith("^"))
            {
                try
                {
                    var (niftyLocal, _, _, _) = await _localStore.GetOrSyncHistoryAsync("^NSEI", "2y", forceDeltaSync: false, ct);
                    if (niftyLocal.Count >= 60)
                        _cachedNiftyBenchmarkQuotes = niftyLocal;
                }
                catch { /* non-fatal */ }
            }
            response = BuildAnalysisResponse(chartResult, marketRegime);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (refreshFromSource)
            {
                _logger.LogWarning(ex, "Failed to refresh live data for {Symbol} from source.", symbol);
                throw;
            }

            // Before ever showing fake synthetic numbers, try serving REAL local historical warehouse data!
            if (_localStore != null && !symbol.StartsWith("^", StringComparison.Ordinal))
            {
                try
                {
                    var (localQuotes, adj, _, _) = await _localStore.GetOrSyncHistoryAsync(symbol, range, forceDeltaSync: false, ct);
                    if (localQuotes.Count >= 35)
                    {
                        _logger.LogWarning(ex, "Live fetch failed for {Symbol}; serving real local warehouse EOD history ({Bars} bars).", symbol, localQuotes.Count);
                        var localChart = BuildChartResultFromLocalQuotes(symbol, metaForIntel?.Name ?? symbol, localQuotes, adj);
                        response = BuildAnalysisResponse(localChart, marketRegime);
                        goto AfterPrimaryFetch;
                    }
                }
                catch { /* fall through to synthetic only as absolute last resort */ }
            }

            _logger.LogWarning(ex, "Failed to fetch live data for {Symbol}. Falling back to synthetic model.", symbol);
            response = GenerateFallbackResponse(symbol, marketRegime);
        }
        AfterPrimaryFetch:

        if (intelTask != null)
        {
            try
            {
                var intel = await intelTask;
                response.NewsSentiment = intel.NewsSentiment;
                response.RecentFinancials = intel.RecentFinancials;
            }
            catch (Exception intelEx) when (!ct.IsCancellationRequested)
            {
                _logger.LogDebug(intelEx, "Intelligence fetch failed for {Symbol}", symbol);
            }
        }

        if (response.Quotes.Count >= 60)
        {
            _universeQuotes[symbol] = response.Quotes;
        }
        response.AlgoConfirmation = ResolveStockAlgoConfirmation(symbol, marketRegime);

        if (includeExtendedData && !symbol.StartsWith("^"))
        {
            // NEVER auto-call Gemini API on stock load; only reuse cached verdict or show On-Demand prompt
            response.GeminiVerdict = _intelligenceService.TryGetCachedGeminiVerdict(symbol, marketRegime)
                ?? _intelligenceService.BuildOnDemandGeminiVerdict(symbol, marketRegime);
        }

        _latestAnalysisBySymbol[symbol] = response;
        _cache[cacheKey] = (response, DateTime.UtcNow);
        return response;
    }

    private List<StockQuote>? GetCachedNiftyBenchmarkQuotes()
    {
        if (_cachedNiftyBenchmarkQuotes != null && _cachedNiftyBenchmarkQuotes.Count >= 60)
            return _cachedNiftyBenchmarkQuotes;
        if (_universeQuotes.TryGetValue("^NSEI", out var q) && q.Count >= 60)
            return q;
        return null;
    }

    private StockAnalysisResponse BuildAnalysisResponse(MarketChartResult chart, string marketRegime)
    {
        var metadata = _stockUniverse.FirstOrDefault(s => s.Symbol.Equals(chart.Symbol, StringComparison.OrdinalIgnoreCase));
        var metaCategory = metadata?.Category;
        if (string.IsNullOrEmpty(metaCategory))
        {
            if (chart.CurrentPrice < 150m) metaCategory = "PENNY / SMALL";
            else if (chart.CurrentPrice < 1500m) metaCategory = "MID CAP";
            else metaCategory = "LARGE CAP";
        }

        var indicators = _taService.CalculateIndicators(
            chart.DailyQuotes,
            chart.CurrentPrice,
            chart.Volume,
            chart.FiftyTwoWeekHigh,
            chart.FiftyTwoWeekLow);

        if (!chart.Symbol.StartsWith("^", StringComparison.Ordinal))
        {
            var niftyBench = GetCachedNiftyBenchmarkQuotes();
            var evolvedSmGenome = _smartMoneyGa?.GetLatestEvolvedGenome();
            var deliverySeries = _institutionalScraper?.GetDeliverySeries(chart.Symbol);
            var deals = _institutionalScraper?.GetDealsForSymbol(chart.Symbol);
            var shpHistory = _institutionalScraper?.GetShareholdingHistory(chart.Symbol);
            if (niftyBench != null || evolvedSmGenome != null || (deliverySeries?.Count ?? 0) > 0 || (deals?.Count ?? 0) > 0 || (shpHistory?.Count ?? 0) > 0)
            {
                indicators.SmartMoney = SmartMoneyDetectorService.AnalyzeSeries(
                    chart.DailyQuotes,
                    niftyBench,
                    evolvedSmGenome,
                    deliverySeries,
                    deals,
                    shpHistory);
            }
        }

        var swingSignal = _taService.GenerateSwingSignal(
            chart.DailyQuotes,
            indicators,
            chart.CurrentPrice,
            chart.FiftyTwoWeekHigh,
            chart.FiftyTwoWeekLow,
            marketRegime,
            chart.IntradayQuotes);

        var positionalSignal = _taService.GeneratePositionalSignal(
            chart.DailyQuotes,
            indicators,
            chart.CurrentPrice,
            chart.FiftyTwoWeekHigh,
            chart.FiftyTwoWeekLow,
            marketRegime);

        return new StockAnalysisResponse
        {
            Symbol = chart.Symbol,
            DisplayName = chart.Symbol.Replace(".NS", "").Replace(".BO", ""),
            CompanyName = chart.CompanyName,
            Sector = metadata?.Sector ?? "Indian Equity",
            Exchange = chart.Symbol.EndsWith(".BO") ? "BSE" : "NSE",
            Currency = "INR",
            MarketCategory = metaCategory,
            DetectedMarketRegime = marketRegime.ToUpperInvariant(),
            CurrentPrice = chart.CurrentPrice,
            Change = chart.Change,
            ChangePercent = chart.ChangePercent,
            DayHigh = chart.DayHigh,
            DayLow = chart.DayLow,
            Volume = chart.Volume,
            FiftyTwoWeekHigh = chart.FiftyTwoWeekHigh,
            FiftyTwoWeekLow = chart.FiftyTwoWeekLow,
            Quotes = chart.DailyQuotes,
            Indicators = indicators,
            SwingSignal = swingSignal,
            PositionalSignal = positionalSignal,
            CorporateEvents = chart.Events,
            DataQuality = chart.DataQuality,
            IsLiveSource = chart.DataQuality.IsLiveQuote,
            DataSourceName = $"{chart.DataQuality.ProviderName} · {chart.DataQuality.FreshnessStatus}",
            LastUpdated = chart.DataQuality.QuoteTimestampUtc ?? DateTime.UtcNow
        };
    }

    private static StockAnalysisResponse CloneAsCachedResponse(StockAnalysisResponse original, DateTime cachedAt)
    {
        var istNow = YahooFinanceMarketDataProvider.GetIstNow();
        bool isWeekday = istNow.DayOfWeek >= DayOfWeek.Monday && istNow.DayOfWeek <= DayOfWeek.Friday;
        bool isMarketHours = isWeekday && istNow.TimeOfDay >= new TimeSpan(9, 15, 0) && istNow.TimeOfDay <= new TimeSpan(15, 30, 0);

        string freshness = original.DataQuality.FreshnessStatus == "SyntheticFallback"
            ? "SyntheticFallback"
            : (isMarketHours ? "Delayed" : "EndOfDay");

        var clonedQuality = new DataQualityInfo
        {
            ProviderName = original.DataQuality.ProviderName,
            FreshnessStatus = freshness,
            IsLiveQuote = false, // NEVER mark cached quote as Live
            IsCached = true,
            QuoteTimestampUtc = cachedAt,
            LastBarDate = original.DataQuality.LastBarDate,
            CandleCount = original.DataQuality.CandleCount,
            HasMissingCandles = original.DataQuality.HasMissingCandles,
            CorporateActionsAdjusted = original.DataQuality.CorporateActionsAdjusted,
            DetectedSplitsCount = original.DataQuality.DetectedSplitsCount,
            DetectedDividendsCount = original.DataQuality.DetectedDividendsCount,
            Warnings = new List<string>(original.DataQuality.Warnings)
        };

        return new StockAnalysisResponse
        {
            Symbol = original.Symbol,
            DisplayName = original.DisplayName,
            CompanyName = original.CompanyName,
            Sector = original.Sector,
            Exchange = original.Exchange,
            Currency = original.Currency,
            MarketCategory = original.MarketCategory,
            DetectedMarketRegime = original.DetectedMarketRegime,
            CurrentPrice = original.CurrentPrice,
            Change = original.Change,
            ChangePercent = original.ChangePercent,
            DayHigh = original.DayHigh,
            DayLow = original.DayLow,
            Volume = original.Volume,
            FiftyTwoWeekHigh = original.FiftyTwoWeekHigh,
            FiftyTwoWeekLow = original.FiftyTwoWeekLow,
            Quotes = original.Quotes,
            Indicators = original.Indicators,
            SwingSignal = original.SwingSignal,
            PositionalSignal = original.PositionalSignal,
            CorporateEvents = original.CorporateEvents,
            DataQuality = clonedQuality,
            AlgoConfirmation = original.AlgoConfirmation,
            NewsSentiment = original.NewsSentiment,
            RecentFinancials = original.RecentFinancials,
            GeminiVerdict = original.GeminiVerdict,
            IsLiveSource = false,
            DataSourceName = $"{clonedQuality.ProviderName} · Cached ({freshness})",
            LastUpdated = cachedAt
        };
    }

    public async Task<List<WatchlistItem>> GetWatchlistAsync(string marketRegime = "auto", CancellationToken ct = default)
    {
        if (string.Equals(marketRegime, "auto", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(marketRegime))
        {
            var detected = await GetMarketRegimeAsync(ct);
            marketRegime = detected.DetectedRegime;
        }
        else
        {
            marketRegime = _taService.NormalizeRegime(marketRegime);
        }

        var state = GetOrStartWatchlistScan(marketRegime);
        ApplyOptimizationApprovals(state.Items.Values, _latestOptimizationResult, _evolutionEngine.GetLatestCompletedExperiment(marketRegime), _intelligenceService);
        return RankWatchlistItems(state.Items.Values, marketRegime);
    }

    private (EvolutionExperimentRecord? EvoExp, UniverseOptimizationResult? OptRes, bool PreferEvolution) SelectFreshestAlgoSource(string? marketRegime = null)
    {
        var evoExp = _evolutionEngine.GetLatestCompletedExperiment(marketRegime);
        var optRes = _latestOptimizationResult;
        bool hasEvo = evoExp != null && evoExp.StockReports.Count > 0;
        bool hasOpt = optRes != null && optRes.StockApprovals.Count > 0;

        // Evolution Lab (5-year multi-generation walk-forward + holdout) is ALWAYS the authoritative
        // source of Evolution Validation approvals once completed, so the background 1-year watchlist
        // quick-optimizer can never silently override it and cause Top Picks vs Evolution Lab mismatches.
        if (hasEvo) return (evoExp, optRes, true);
        if (hasOpt) return (evoExp, optRes, false);
        return (evoExp, optRes, false);
    }

    private StockAlgoApproval? ResolveStockAlgoConfirmation(string symbol, string? marketRegime = null)
    {
        var (evoExp, optRes, preferEvo) = SelectFreshestAlgoSource(marketRegime);
        if (preferEvo && evoExp != null)
        {
            var stockReport = evoExp.StockReports.FirstOrDefault(r => r.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase));
            if (stockReport != null)
            {
                return new StockAlgoApproval
                {
                    Symbol = stockReport.Symbol,
                    BacktestedAlgoApproved = stockReport.BacktestedAlgoApproved,
                    ApprovalStatus = stockReport.ApprovalStatus,
                    ConfirmationProbability = stockReport.CalibratedProbabilityPct,
                    FullSampleReturnPct = stockReport.NetReturnPct,
                    OutOfSampleReturnPct = stockReport.OutOfSampleReturnPct,
                    WinRatePct = stockReport.WinRatePct,
                    ProfitFactor = stockReport.ProfitFactor,
                    TotalTrades = stockReport.TotalTrades,
                    EntryTriggeredNow = stockReport.EntryTriggeredNow,
                    Rationale = stockReport.Rationale
                };
            }
        }

        if (optRes != null && optRes.StockApprovals.TryGetValue(symbol, out var approval))
        {
            return approval;
        }

        if (!preferEvo && evoExp != null)
        {
            var stockReport = evoExp.StockReports.FirstOrDefault(r => r.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase));
            if (stockReport != null)
            {
                return new StockAlgoApproval
                {
                    Symbol = stockReport.Symbol,
                    BacktestedAlgoApproved = stockReport.BacktestedAlgoApproved,
                    ApprovalStatus = stockReport.ApprovalStatus,
                    ConfirmationProbability = stockReport.CalibratedProbabilityPct,
                    FullSampleReturnPct = stockReport.NetReturnPct,
                    OutOfSampleReturnPct = stockReport.OutOfSampleReturnPct,
                    WinRatePct = stockReport.WinRatePct,
                    ProfitFactor = stockReport.ProfitFactor,
                    TotalTrades = stockReport.TotalTrades,
                    EntryTriggeredNow = stockReport.EntryTriggeredNow,
                    Rationale = stockReport.Rationale
                };
            }
        }

        return null;
    }

    public UniverseOptimizationResult? GetLatestUniverseOptimization() => _latestOptimizationResult;

    public async Task<UniverseOptimizationResult> RunUniverseAlgoOptimizationAsync(int iterations = 8, CancellationToken ct = default)
    {
        // Ensure all Nifty 500 symbols have historical OHLCV quotes loaded before evolving across the universe
        var missingSymbols = _stockUniverse
            .Where(s => !_universeQuotes.ContainsKey(s.Symbol))
            .ToList();

        if (missingSymbols.Count > 0)
        {
            await Parallel.ForEachAsync(
                missingSymbols,
                new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct },
                async (stock, token) =>
                {
                    await _watchlistConcurrencyGate.WaitAsync(token);
                    try
                    {
                        await GetStockAnalysisAsync(stock.Symbol, "1y", "strong_bullish", token, refreshFromSource: false, includeExtendedData: false);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "Skipping {Symbol} during universe quote warmup.", stock.Symbol);
                    }
                    finally
                    {
                        _watchlistConcurrencyGate.Release();
                    }
                });
        }

        await _optimizerLock.WaitAsync(ct);
        try
        {
            var result = _algoOptimizer.OptimizeUniverse(_universeQuotes, _stockUniverse.Count, iterations);
            _latestOptimizationResult = result;

            lock (_watchlistScansLock)
            {
                foreach (var scan in _watchlistScans.Values)
                {
                    ApplyOptimizationApprovals(scan.Items.Values, result, _evolutionEngine.GetLatestCompletedExperiment(), _intelligenceService);
                }
            }

            return result;
        }
        finally
        {
            _optimizerLock.Release();
        }
    }

    public static void ApplyOptimizationApprovals(
        IEnumerable<WatchlistItem> items,
        UniverseOptimizationResult? optimization,
        EvolutionExperimentRecord? evolutionExperiment = null,
        IStockIntelligenceService? intelligenceService = null)
    {
        bool hasEvo = evolutionExperiment?.StockReports != null && evolutionExperiment.StockReports.Count > 0;
        bool hasOpt = optimization?.StockApprovals != null && optimization.StockApprovals.Count > 0;
        // Evolution Lab is always authoritative over the legacy 1-year quick optimizer whenever available
        bool preferEvo = hasEvo;

        var evoBySymbol = hasEvo
            ? evolutionExperiment!.StockReports.ToDictionary(r => r.Symbol, StringComparer.OrdinalIgnoreCase)
            : null;

        foreach (var item in items)
        {
            if (intelligenceService != null)
            {
                var cachedIntel = intelligenceService.TryGetCached(item.Symbol);
                if (cachedIntel != null)
                {
                    item.NewsSentimentRating = cachedIntel.NewsSentiment.Rating;
                    item.IsNewsTrending = cachedIntel.NewsSentiment.IsTrending;
                    item.FinancialsRating = cachedIntel.RecentFinancials.Rating;
                }
                var cachedGem = intelligenceService.TryGetCachedGeminiVerdict(item.Symbol);
                if (cachedGem != null && cachedGem.AnalyzedByGemini)
                {
                    item.GeminiOverallRating = cachedGem.OverallRating;
                    item.GeminiSwingRating = cachedGem.SwingEntryRating;
                    item.GeminiPositionalRating = cachedGem.PositionalEntryRating;
                }
            }

            if (preferEvo && evoBySymbol != null && evoBySymbol.TryGetValue(item.Symbol, out var report))
            {
                item.BacktestedAlgoApproved = report.BacktestedAlgoApproved;
                item.AlgoApprovalStatus = report.ApprovalStatus;
                item.AlgoConfirmationProbability = report.CalibratedProbabilityPct;
                item.AlgoBacktestReturnPct = report.NetReturnPct;
                item.AlgoBacktestWinRatePct = report.WinRatePct;
                item.AlgoEntryTriggeredNow = report.EntryTriggeredNow;
                continue;
            }

            if (hasOpt && optimization!.StockApprovals.TryGetValue(item.Symbol, out var approval))
            {
                item.BacktestedAlgoApproved = approval.BacktestedAlgoApproved;
                item.AlgoApprovalStatus = approval.ApprovalStatus;
                item.AlgoConfirmationProbability = approval.ConfirmationProbability;
                item.AlgoBacktestReturnPct = approval.FullSampleReturnPct;
                item.AlgoBacktestWinRatePct = approval.WinRatePct;
                item.AlgoEntryTriggeredNow = approval.EntryTriggeredNow;
                continue;
            }

            if (!preferEvo && evoBySymbol != null && evoBySymbol.TryGetValue(item.Symbol, out var fallbackReport))
            {
                item.BacktestedAlgoApproved = fallbackReport.BacktestedAlgoApproved;
                item.AlgoApprovalStatus = fallbackReport.ApprovalStatus;
                item.AlgoConfirmationProbability = fallbackReport.CalibratedProbabilityPct;
                item.AlgoBacktestReturnPct = fallbackReport.NetReturnPct;
                item.AlgoBacktestWinRatePct = fallbackReport.WinRatePct;
                item.AlgoEntryTriggeredNow = fallbackReport.EntryTriggeredNow;
                continue;
            }

            item.BacktestedAlgoApproved = false;
            item.AlgoApprovalStatus = "PENDING";
            item.AlgoConfirmationProbability = 0;
            item.AlgoBacktestReturnPct = 0m;
            item.AlgoBacktestWinRatePct = 0m;
            item.AlgoEntryTriggeredNow = false;
        }
    }

    public async Task<List<SectorStrengthItem>> GetSectorStrengthAsync(string marketRegime = "auto", CancellationToken ct = default)
    {
        var items = await GetWatchlistAsync(marketRegime, ct);
        return ComputeSectorStrength(items);
    }

    public async Task<UnifiedBuyRankingsResponse> GetUnifiedBuyRankingsAsync(
        string marketRegime = "auto",
        decimal capital = 500000m,
        decimal riskPerTradePct = 1.0m,
        CancellationToken ct = default,
        bool forceRefresh = false)
    {
        if (forceRefresh)
        {
            _cachedRegime = null;
            _unifiedRankingsCache.Clear();
        }

        var regimeInfo = await GetMarketRegimeAsync(ct);
        string resolvedRegime = string.Equals(marketRegime, "auto", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(marketRegime)
            ? regimeInfo.DetectedRegime
            : _taService.NormalizeRegime(marketRegime);

        var watchlist = await GetWatchlistAsync(resolvedRegime, ct);
        var scanStatus = GetWatchlistScanStatus(resolvedRegime);
        var analyzedItems = watchlist.Where(w => w.IsAnalyzed).ToList();

        string rankingsCacheKey = $"{resolvedRegime}|{Math.Round(capital, 0)}|{Math.Round(riskPerTradePct, 2)}";
        if (!forceRefresh
            && !scanStatus.IsScanning
            && _unifiedRankingsCache.TryGetValue(rankingsCacheKey, out var cachedRankings)
            && cachedRankings.AnalyzedCount == analyzedItems.Count
            && (DateTime.UtcNow - cachedRankings.CachedAt) < TimeSpan.FromMinutes(2))
        {
            return cachedRankings.Response;
        }

        var sectors = ComputeSectorStrength(watchlist).ToDictionary(s => s.Sector, StringComparer.OrdinalIgnoreCase);

        var (evoExp, optRes, preferEvo) = SelectFreshestAlgoSource(resolvedRegime);
        var evoReports = (preferEvo && evoExp != null && evoExp.StockReports.Count > 0)
            ? evoExp.StockReports.ToDictionary(r => r.Symbol, StringComparer.OrdinalIgnoreCase)
            : null;

        // First pass: score all analyzed stocks with technicals + MACD sustainability + Anti-Trap + freshest evolution approvals
        var preliminary = new List<(WatchlistItem Item, StockAnalysisResponse? Analysis, SectorStrengthItem? Sector, StockResearchReport? EvoReport, UnifiedBuyRecommendation BaseRec)>(analyzedItems.Count);
        foreach (var item in analyzedItems)
        {
            _latestAnalysisBySymbol.TryGetValue(item.Symbol, out var fullAnalysis);
            sectors.TryGetValue(item.Sector, out var sectorInfo);
            StockResearchReport? evoReport = null;
            evoReports?.TryGetValue(item.Symbol, out evoReport);
            var cachedIntel = _intelligenceService.TryGetCached(item.Symbol);

            var rec = BuildUnifiedRecommendation(
                item,
                fullAnalysis,
                sectorInfo,
                evoReport,
                capital,
                Math.Round(riskPerTradePct * Math.Clamp(regimeInfo.RegimeExposureMultiplier, 0.25m, 1.0m), 2),
                _positionSizingService,
                cachedIntel);
            preliminary.Add((item, fullAnalysis, sectorInfo, evoReport, rec));
        }

        // Efficient enrichment: only fetch live News & Recent Financials for top 25 NON-TRAP, non-AVOID candidates in parallel (10x concurrency)
        var topCandidates = preliminary
            .Where(x => !x.BaseRec.IsTrapFlagged && x.BaseRec.ActionVerdict != "⛔ AVOID")
            .OrderByDescending(x => x.BaseRec.UnifiedScore)
            .ThenByDescending(x => x.BaseRec.BacktestedAlgoApproved && x.BaseRec.EvolutionEntryTriggeredNow)
            .Take(25)
            .ToList();

        var freshIntelMap = new ConcurrentDictionary<string, StockIntelligenceReport>(StringComparer.OrdinalIgnoreCase);
        if (topCandidates.Count > 0)
        {
            await Parallel.ForEachAsync(
                topCandidates,
                new ParallelOptions { MaxDegreeOfParallelism = 10, CancellationToken = ct },
                async (cand, token) =>
                {
                    try
                    {
                        var report = await _intelligenceService.GetStockIntelligenceAsync(
                            cand.Item.Symbol,
                            cand.Item.Name,
                            forceRefresh,
                            token);
                        freshIntelMap[cand.Item.Symbol] = report;
                    }
                    catch (Exception ex) when (!token.IsCancellationRequested)
                    {
                        _logger.LogDebug(ex, "Top Picks intelligence enrichment skipped for {Symbol}", cand.Item.Symbol);
                    }
                });
        }

        var recommendations = new List<UnifiedBuyRecommendation>(preliminary.Count);
        foreach (var entry in preliminary)
        {
            var rec = freshIntelMap.TryGetValue(entry.Item.Symbol, out var freshIntel)
                ? BuildUnifiedRecommendation(
                    entry.Item,
                    entry.Analysis,
                    entry.Sector,
                    entry.EvoReport,
                    capital,
                    Math.Round(riskPerTradePct * Math.Clamp(regimeInfo.RegimeExposureMultiplier, 0.25m, 1.0m), 2),
                    _positionSizingService,
                    freshIntel)
                : entry.BaseRec;

            var cachedGem = _intelligenceService.TryGetCachedGeminiVerdict(entry.Item.Symbol, resolvedRegime);
            if (cachedGem != null && cachedGem.AnalyzedByGemini)
            {
                rec.GeminiOverallRating = cachedGem.OverallRating;
                rec.GeminiSwingRating = cachedGem.SwingEntryRating;
                rec.GeminiPositionalRating = cachedGem.PositionalEntryRating;
                rec.GeminiSummary = cachedGem.Summary;

                string activeModeGemRating = rec.RecommendedMode == "Positional"
                    ? cachedGem.PositionalEntryRating
                    : cachedGem.SwingEntryRating;
                bool geminiBad = cachedGem.OverallRating == "Bad" || activeModeGemRating == "Bad";
                bool geminiCautious = cachedGem.OverallRating == "Cautious" || activeModeGemRating == "Cautious";

                if (geminiBad && rec.ActionVerdict is "🔥 TOP BUY TODAY" or "✅ STRONG CANDIDATE")
                {
                    rec.ActionVerdict = "👀 WAIT PULLBACK";
                    rec.UnifiedScore = Math.Min(rec.UnifiedScore, 55.0m);
                    rec.WhyRankedHere = string.IsNullOrWhiteSpace(rec.WhyRankedHere)
                        ? "✨ Gemini Bad rating cap"
                        : $"{rec.WhyRankedHere} · ✨ Gemini Bad rating cap";
                }
                else if (geminiCautious && rec.ActionVerdict == "🔥 TOP BUY TODAY")
                {
                    rec.ActionVerdict = "✅ STRONG CANDIDATE";
                    rec.UnifiedScore = Math.Min(rec.UnifiedScore, 69.5m);
                    rec.WhyRankedHere = string.IsNullOrWhiteSpace(rec.WhyRankedHere)
                        ? "✨ Gemini Cautious rating cap"
                        : $"{rec.WhyRankedHere} · ✨ Gemini Cautious rating cap";
                }
            }
            recommendations.Add(rec);
        }

        static int VerdictRankTier(string verdict) => verdict switch
        {
            "🔥 TOP BUY TODAY" => 3,
            "✅ STRONG CANDIDATE" => 2,
            "👀 WAIT PULLBACK" => 1,
            _ => 0
        };

        var ordered = recommendations
            .OrderByDescending(r => VerdictRankTier(r.ActionVerdict))
            .ThenByDescending(r => r.UnifiedScore)
            .ThenByDescending(r => r.BacktestedAlgoApproved && r.EvolutionEntryTriggeredNow)
            .ThenByDescending(r => r.TechnicalQualityScore)
            .ThenByDescending(r => r.UnseenProbabilityPct)
            .ToList();

        for (int i = 0; i < ordered.Count; i++)
        {
            ordered[i].Rank = i + 1;
        }

        string evolutionSummary;
        if (preferEvo && evoExp != null)
        {
            var istStamp = TimeZoneInfo.ConvertTimeFromUtc(evoExp.CompletedAtUtc ?? evoExp.StartedAtUtc, TimeZoneInfo.Utc).AddHours(5.5).ToString("hh:mm tt");
            string evoRegimeTag = FormatTargetRegimeLabel(evoExp.Config?.TargetMarketRegime);
            evolutionSummary = $"Evolution #{evoExp.ExperimentId} [{evoRegimeTag}] ({istStamp} IST) · {evoExp.StockReports.Count(r => r.BacktestedAlgoApproved)} Approved · {evoExp.BestOverallGenome?.Summary ?? ""}";
        }
        else if (optRes != null)
        {
            var istStamp = optRes.GeneratedAtUtc.AddHours(5.5).ToString("hh:mm tt");
            evolutionSummary = $"500-Stock Algo Optimizer ({istStamp} IST) · {optRes.ApprovedStocksCount} Approved · {optRes.BestGenome.Describe()}";
        }
        else
        {
            evolutionSummary = "Evolution Lab not completed yet (ranking uses live technicals, entry zones, MTF, news & financials).";
        }

        var response = new UnifiedBuyRankingsResponse
        {
            GeneratedAtUtc = DateTime.UtcNow,
            MarketRegime = resolvedRegime,
            RegimeDisplayName = regimeInfo.DisplayName,
            RegimeGuidance = regimeInfo.RecommendedStrategy,
            EvolutionDataAvailable = (evoReports != null && evoReports.Count > 0) || optRes != null,
            EvolutionSummary = evolutionSummary,
            TotalScannedStocks = ordered.Count,
            TopBuyTodayCount = ordered.Count(r => r.ActionVerdict == "🔥 TOP BUY TODAY"),
            StrongCandidateCount = ordered.Count(r => r.ActionVerdict == "✅ STRONG CANDIDATE"),
            WaitPullbackCount = ordered.Count(r => r.ActionVerdict == "👀 WAIT PULLBACK"),
            IsScanning = scanStatus.IsScanning,
            Recommendations = ordered
        };

        if (!scanStatus.IsScanning)
        {
            _unifiedRankingsCache[rankingsCacheKey] = (response, analyzedItems.Count, DateTime.UtcNow);
        }

        return response;
    }

    public static UnifiedBuyRecommendation BuildUnifiedRecommendation(
        WatchlistItem item,
        StockAnalysisResponse? fullAnalysis,
        SectorStrengthItem? sectorInfo,
        StockResearchReport? evoReport,
        decimal capital,
        decimal riskPerTradePct,
        IPositionSizingService sizingService,
        StockIntelligenceReport? intelligence = null)
    {
        var swing = fullAnalysis?.SwingSignal;
        var pos = fullAnalysis?.PositionalSignal;

        // Pick stronger mode between Swing and Positional for this stock
        bool usePositional = pos != null &&
                             (pos.QualityScore.TotalScore > (swing?.QualityScore.TotalScore ?? item.TradeQualityScore) + 3 ||
                              (pos.Action.Contains("BUY") && !(swing?.Action.Contains("BUY") ?? false)));
        var bestSignal = usePositional ? pos : swing;
        string recMode = usePositional ? "Positional" : "Swing";

        int techQuality = bestSignal?.QualityScore.TotalScore ?? item.TradeQualityScore;
        string activeAction = bestSignal?.Action ?? (usePositional ? item.PositionalAction : item.SwingAction);
        decimal entry = bestSignal?.EntryZone.BestEntryPrice > 0
            ? bestSignal.EntryZone.BestEntryPrice
            : (bestSignal?.EntryZone.IdealEntry > 0 ? bestSignal.EntryZone.IdealEntry : (bestSignal?.SuggestedEntry ?? item.Price));
        decimal distToBestEntryPct = entry > 0m ? Math.Round(((item.Price - entry) / entry) * 100m, 2) : 0m;
        string bestEntryReason = bestSignal?.EntryZone.BestEntryReason ?? string.Empty;
        decimal rangeMin = bestSignal?.EntryZone.AcceptableRangeMin > 0 ? bestSignal.EntryZone.AcceptableRangeMin : Math.Round(entry * 0.992m, 2);
        decimal rangeMax = bestSignal?.EntryZone.AcceptableRangeMax > 0 ? bestSignal.EntryZone.AcceptableRangeMax : Math.Round(entry * 1.008m, 2);
        decimal noChase = bestSignal?.EntryZone.NoChasePrice > 0 ? bestSignal.EntryZone.NoChasePrice : Math.Round(entry * 1.02m, 2);
        bool isExtended = bestSignal?.EntryZone.IsExtendedAboveNoChase ?? false;
        decimal sl = bestSignal?.StopLoss ?? item.StopLoss;
        decimal slPct = bestSignal?.StopLossPercent ?? (entry > 0 && sl > 0 ? Math.Round((entry - sl) / entry * 100m, 2) : 0m);
        bool exceedsRisk = bestSignal?.ExceedsMaxRiskLimit ?? false;
        decimal t1 = bestSignal?.Target1 ?? item.Target1;
        decimal t2 = bestSignal?.Target2 ?? Math.Round(t1 * 1.04m, 2);
        decimal rrr = bestSignal?.RiskRewardRatio ?? item.RiskReward;
        int mtfAligned = bestSignal?.MultiTimeframe?.AlignedCount ?? 0;
        int mtfTotal = bestSignal?.MultiTimeframe?.TotalCount ?? 3;

        var ind = fullAnalysis?.Indicators;
        var macdInfo = ind?.MacdCrossover;
        var trapInfo = ind?.EntryTrap;
        string macdState = macdInfo?.State ?? "Neutral";
        string macdVerdict = macdInfo?.SustainabilityVerdict ?? "N/A";
        int macdScore = macdInfo?.SustainabilityScore ?? 0;
        string trapRisk = trapInfo?.TrapRisk ?? "Safe Entry Zone";
        bool isTopTrap = trapInfo?.IsTopBuyingTrap ?? false;
        bool isKnifeTrap = trapInfo?.IsFallingKnifeTrap ?? false;
        bool isChoppyTrap = trapInfo?.IsChoppyTrap ?? false;
        bool isTrapFlagged = isTopTrap || isKnifeTrap || isChoppyTrap;
        decimal? adx14 = ind?.Adx14;
        decimal? mfi14 = ind?.Mfi14;
        string obvTrend = ind?.ObvTrend ?? "Neutral";
        bool isObvDistribution = obvTrend is "Distribution" or "Bearish Divergence";
        bool isBearishMacdSwing = recMode == "Swing" && (macdState == "Bearish Crossover" || macdState == "Bearish");

        string secRating = sectorInfo?.StrengthRating ?? "Neutral";
        decimal secScore = sectorInfo?.StrengthScore ?? 50m;

        bool evoApproved = evoReport?.BacktestedAlgoApproved ?? item.BacktestedAlgoApproved;
        bool evoEntryNow = evoReport?.EntryTriggeredNow ?? item.AlgoEntryTriggeredNow;
        string evoStatus = evoReport?.ApprovalStatus ?? item.AlgoApprovalStatus;
        int unseenProb = evoReport?.CalibratedProbabilityPct ?? item.AlgoConfirmationProbability;
        int unseenN = evoReport?.ProbabilitySampleSize ?? 0;
        decimal holdoutRet = evoReport?.HoldoutReturnPct ?? item.AlgoBacktestReturnPct;

        // Unified Conviction Score (0 - 100) combining all platform layers
        decimal score = 0.35m * techQuality;

        bool isBuy = activeAction.Contains("BUY") && !activeAction.Contains("AVOID") && !activeAction.Contains("SELL");
        bool isAccum = activeAction.Contains("ACCUMULATE");
        bool isAvoid = activeAction.Contains("SELL") || activeAction.Contains("AVOID") || activeAction.Contains("CASH");

        if (isBuy && !isExtended) score += 20m;
        else if (isAccum && !isExtended) score += 14m;
        else if (isBuy || isAccum) score += 7m;
        else if (isAvoid) score -= 24m;
        else score += 5m; // HOLD

        if (evoApproved)
        {
            score += 14m;
            if (evoEntryNow) score += 6m;
        }
        else if (evoStatus == "REJECTED")
        {
            score -= 8m;
        }

        if (unseenProb > 0) score += Math.Clamp(unseenProb * 0.10m, 0m, 8.5m);
        // Cap single-stock outlier holdout return bias at +40% (+3.2 max credit) and penalize thin sample n < 10
        if (holdoutRet > 0) score += Math.Clamp(holdoutRet, 0m, 40m) * 0.08m;
        if (evoApproved && unseenN > 0 && unseenN < 10) score -= 4m;

        if (secRating == "Leading") score += 5m;
        else if (secRating == "Improving") score += 3m;
        else if (secRating == "Lagging") score -= 3m;

        if (mtfAligned >= 3) score += 5m;
        else if (mtfAligned == 2) score += 3m;

        if (exceedsRisk) score -= 7m;
        if (isExtended) score -= 9m;

        // MACD Crossover Sustainability + Anti-Trap Efficiency + ADX/OBV Flow Scoring
        if (macdInfo != null)
        {
            if (macdInfo.IsBullishCrossover && macdInfo.IsLikelyToSustain) score += 7.5m;
            else if (macdInfo.IsLikelyToSustain && macdInfo.State == "Bullish Continuation") score += 3.5m;
            else if (macdInfo.IsBullishCrossover && macdInfo.IsLikelyTemporary) score -= 6m;
            else if (macdInfo.IsBearishCrossover) score -= 7m;
            else if (macdInfo.State == "Bearish") score -= (recMode == "Swing" ? 6m : 3m);
        }
        if (isKnifeTrap) score -= 24m;
        else if (isTopTrap) score -= 14m;
        else if (isChoppyTrap) score -= 9m;

        if (adx14.HasValue && adx14.Value >= 20m && (ind?.PlusDi14 ?? 0m) > (ind?.MinusDi14 ?? 0m)
            && obvTrend is "Accumulation" or "Bullish Divergence")
        {
            score += 4m;
        }
        else if (isObvDistribution)
        {
            score -= 7m;
        }

        // Entry Efficiency: reward actionable stocks close to Suggested Best Entry; penalize stretched chases
        if (!isTrapFlagged && distToBestEntryPct >= -0.5m && distToBestEntryPct <= 1.8m)
        {
            score += 4.5m;
        }
        else if (distToBestEntryPct > 4.0m)
        {
            score -= 4m;
        }

        // Smart Money Early Detection & Survival Probability scoring
        var sm = ind?.SmartMoney;
        string smPhase = sm?.CurrentPhase ?? "Neutral";
        int smScore = sm?.AccumulationScore ?? 0;
        int smAge = sm?.AccumulationAgeDays ?? 0;
        decimal smRemaining = sm?.ExpectedRemainingDays ?? 0m;
        int smCont5d = sm?.ContinuationProb5dPct ?? 0;
        int smSustained = sm?.SustainedTrendProbPct ?? 0;
        string smDistRisk = sm?.DistributionRisk ?? "Low";
        bool isEarlySm = sm?.IsEarlyEntryOpportunity ?? false;
        bool isSmHighDist = smDistRisk == "High" || smPhase == "Distribution";
        bool isSmWeakening = smPhase == "Accumulation Weakening";
        bool isSmIntradayChurn = smPhase == "Speculative / Intraday Churn" || (sm?.IsIntradayChurnFlagged ?? false);

        if (isSmIntradayChurn) score -= 6.0m;
        else if (isEarlySm) score += 6.5m;
        else if (smPhase is "Initial Buying" or "Active Accumulation" or "Breakout After Accumulation" && smDistRisk == "Low" && smSustained >= 56)
            score += 3.5m;
        else if (isSmHighDist) score -= 12m;
        else if (isSmWeakening) score -= 4.5m;
        else if (smDistRisk == "Moderate") score -= 4m;

        // Minervini VCP Squeeze & O'Neil Volume Dry-Up (VDU) Pre-Breakout Edge + High-Volatility Guardrail
        bool isVcpSqueeze = ind?.IsVcpSqueeze ?? false;
        bool isVduPullback = ind?.IsVolumeDryUpPullback ?? false;
        decimal atrPct = ind?.AtrPercent ?? 2.5m;
        bool hasNegativeEv = bestSignal != null && (bestSignal.ExpectedValue < 0m || (bestSignal.EmpiricalSetupSampleSize >= 4 && bestSignal.ExpectedValue <= 0m));

        if (isVcpSqueeze) score += 5.5m;
        if (isVduPullback) score += 4.0m;
        if (atrPct >= 6.5m) score -= 6.0m;
        if (hasNegativeEv) score -= 8.0m;

        // Incorporate Live Internet News Sentiment & Recent Financials Health
        string newsRating = intelligence?.NewsSentiment?.Rating ?? "Not Scanned";
        int newsScore = intelligence?.NewsSentiment?.SentimentScore ?? 0;
        bool newsTrending = intelligence?.NewsSentiment?.IsTrending ?? false;
        string newsSnippet = intelligence?.NewsSentiment?.Headlines.FirstOrDefault()?.Title ?? string.Empty;

        string finRating = intelligence?.RecentFinancials?.Rating ?? "Not Scanned";
        int finScore = intelligence?.RecentFinancials?.FinancialScore ?? 0;
        string finSummary = intelligence?.RecentFinancials?.Summary ?? string.Empty;

        if (newsRating == "Extremely Good News") score += newsTrending ? 8m : 6.5m;
        else if (newsRating == "Good News") score += 3.5m;
        else if (newsRating == "Bad News") score -= 5m;
        else if (newsRating == "Extremely Bad News") score -= 14m;

        if (finRating == "Excellent") score += 7m;
        else if (finRating == "Good") score += 3m;
        else if (finRating == "Bad") score -= 5m;
        else if (finRating == "Pathetic") score -= 12m;

        bool severeNewsOrFinRedFlag = newsRating == "Extremely Bad News" || finRating == "Pathetic";
        bool hasBadFinancials = finRating is "Bad" or "Pathetic";
        bool isLaggingThinSample = secRating == "Lagging" && unseenN > 0 && unseenN < 10;

        // Round 1 Institutional Gates (Gemini Audit): eliminate weak Evo%, OBV Bearish Div, SM Weakening, ADX < 20, cramped RRR < 1.8, E[R] < +0.15R, and >2% chases!
        bool failsEvoProbFloor = unseenN >= 5 && unseenProb < 50;
        bool failsAdxTrendFloor = adx14.HasValue && adx14.Value < 20m;
        bool failsRrrFloor = rrr < 1.8m;
        decimal estWinP = Math.Clamp((unseenProb > 0 ? unseenProb : 52m) / 100m, 0.30m, 0.75m);
        decimal estEvR = estWinP * Math.Clamp(rrr, 1.0m, 3.0m) - (1m - estWinP) - 0.08m;
        bool failsEvFloor = estEvR < 0.15m;
        bool failsBestEntryChase = distToBestEntryPct > 2.0m;
        bool failsCautionWideStop = trapRisk.Contains("Caution", StringComparison.OrdinalIgnoreCase) && slPct > 6.0m && rrr < 2.0m;

        bool topBuyDisqualified = isTrapFlagged || isSmHighDist || isSmWeakening || isSmIntradayChurn || isObvDistribution
                                  || isBearishMacdSwing || macdState == "Bearish Crossover" || hasNegativeEv || hasBadFinancials
                                  || isLaggingThinSample || severeNewsOrFinRedFlag || evoStatus == "REJECTED"
                                  || failsEvoProbFloor || failsAdxTrendFloor || failsRrrFloor || failsEvFloor
                                  || failsBestEntryChase || failsCautionWideStop;

        decimal finalScore = Math.Round(Math.Clamp(score, 1m, 99m), 1);

        string verdict;
        if (isAvoid || isKnifeTrap || finalScore < 42m)
        {
            verdict = "⛔ AVOID";
        }
        else if (isExtended || failsBestEntryChase || isTopTrap || isChoppyTrap || (!isBuy && !isAccum && (evoApproved || techQuality >= 65)))
        {
            verdict = "👀 WAIT PULLBACK";
        }
        else if (finalScore >= 70m && (isBuy || isAccum) && !isExtended && !topBuyDisqualified)
        {
            verdict = "🔥 TOP BUY TODAY";
        }
        else if (finalScore >= 56m && (isBuy || isAccum || evoApproved) && !topBuyDisqualified)
        {
            verdict = "✅ STRONG CANDIDATE";
        }
        else
        {
            verdict = "👀 WAIT PULLBACK";
        }

        var sizing = sizingService.Calculate(new PositionSizingRequest
        {
            Capital = capital,
            RiskPerTradePercent = riskPerTradePct,
            MaxPortfolioExposurePercent = 100m,
            MaxSectorExposurePercent = 25m,
            MaxConcurrentPositions = 10,
            EntryPrice = entry,
            StopLossPrice = sl
        });

        var reasons = new List<string>
        {
            $"{recMode} {activeAction} (Quality {techQuality}/100, RRR 1:{rrr:N1})"
        };
        if (evoApproved)
            reasons.Add($"Evolution Approved ({unseenProb}% unseen prob, n={unseenN}{(evoEntryNow ? ", Active Now" : "")})");
        else if (evoStatus == "REJECTED")
            reasons.Add($"Evolution Rejected ({unseenProb}% unseen prob)");
        if (newsRating is not "Not Scanned" and not "Neutral")
            reasons.Add($"{(newsTrending ? "Trending: " : "")}{newsRating} ({newsScore:+#;-#;0})");
        if (finRating is not "Not Scanned" and not "Unavailable")
            reasons.Add($"Financials: {finRating} ({finScore}/100)");
        if (secRating is "Leading" or "Improving")
            reasons.Add($"{secRating} Sector ({item.Sector})");
        if (macdInfo != null && macdInfo.IsBullishCrossover && macdInfo.IsLikelyToSustain)
            reasons.Add($"Sustained MACD Cross ({macdScore}%)");
        else if (macdInfo != null && macdInfo.IsBullishCrossover && macdInfo.IsLikelyTemporary)
            reasons.Add($"Temporary MACD Cross risk ({macdScore}%)");
        else if (isBearishMacdSwing)
            reasons.Add($"Swing MACD {macdState} — wait momentum turn");
        if (isKnifeTrap)
            reasons.Add("Falling Knife Trap blocked");
        else if (isTopTrap)
            reasons.Add($"Top-Buying Trap — wait near ₹{entry:N1}");
        else if (isChoppyTrap)
            reasons.Add($"Weak/Choppy Trap (ADX {adx14:N0}) — await trend");
        if (adx14.HasValue && adx14.Value >= 20m && obvTrend is "Accumulation" or "Bullish Divergence")
            reasons.Add($"ADX {adx14:N0} + OBV {obvTrend}");
        else if (isObvDistribution)
            reasons.Add($"⚠️ OBV {obvTrend}");
        if (isEarlySm)
            reasons.Add($"🏦 Early Smart Money (Day {smAge}, ~{smRemaining:F1}d left, {smSustained}% sustained)");
        else if (smPhase is "Active Accumulation" or "Breakout After Accumulation" && smDistRisk == "Low")
            reasons.Add($"🏦 Smart Money {smPhase} ({smSustained}% sustained)");
        else if (isSmHighDist)
            reasons.Add($"⚠️ Smart Money {smPhase} ({smDistRisk} Dist Risk)");
        else if (isSmIntradayChurn)
            reasons.Add($"⚡ Speculative / Intraday Churn (Deliv {sm?.DeliveryPct ?? 0:F0}%, z={sm?.DeliveryPctZScore ?? 0:F1})");
        else if (isSmWeakening)
            reasons.Add($"⚠️ Smart Money Weakening (Day {smAge})");
        if (isVcpSqueeze)
            reasons.Add($"🎯 VCP Squeeze (ATR5/20 {ind?.VcpContractionRatio:N2})");
        if (isVduPullback)
            reasons.Add("💧 Volume Dry-Up Pullback");
        if (isExtended)
            reasons.Add($"Extended above No-Chase ₹{noChase:N1} — await pullback");
        else if (exceedsRisk)
            reasons.Add($"Wide structural SL ({slPct:N1}%) — position resized");

        return new UnifiedBuyRecommendation
        {
            Symbol = item.Symbol,
            DisplayName = item.DisplayName,
            CompanyName = item.Name,
            Sector = item.Sector,
            Category = item.Category,
            CurrentPrice = item.Price,
            ChangePercent = item.ChangePercent,
            RecommendedMode = recMode,
            ActionVerdict = verdict,
            UnifiedScore = finalScore,
            TechnicalQualityScore = techQuality,
            SwingAction = item.SwingAction,
            PositionalAction = item.PositionalAction,
            SetupType = bestSignal?.SetupType ?? item.SetupType,
            IdealEntry = entry,
            SuggestedBestEntry = entry,
            DistanceToBestEntryPct = distToBestEntryPct,
            BestEntryReason = bestEntryReason,
            EntryRangeMin = rangeMin,
            EntryRangeMax = rangeMax,
            NoChasePrice = noChase,
            IsExtendedAboveNoChase = isExtended,
            MacdCrossoverState = macdState,
            MacdSustainabilityVerdict = macdVerdict,
            MacdSustainabilityScore = macdScore,
            TrapRisk = trapRisk,
            IsTrapFlagged = isTrapFlagged,
            Adx14 = adx14,
            Mfi14 = mfi14,
            ObvTrend = obvTrend,
            SmartMoneyPhase = smPhase,
            SmartMoneyScore = smScore,
            SmartMoneyAgeDays = smAge,
            SmartMoneyRemainingDays = smRemaining,
            SmartMoneyContinuationProbPct = smCont5d,
            SmartMoneySustainedTrendProbPct = smSustained,
            SmartMoneyDistributionRisk = smDistRisk,
            IsEarlySmartMoneyEntry = isEarlySm,
            StopLoss = sl,
            StopLossPercent = slPct,
            ExceedsMaxRiskLimit = exceedsRisk,
            Target1 = t1,
            Target2 = t2,
            RiskRewardRatio = rrr,
            MtfAlignedCount = mtfAligned,
            MtfTotalCount = mtfTotal,
            SectorRating = secRating,
            SectorStrengthScore = secScore,
            EvolutionStatus = evoStatus,
            BacktestedAlgoApproved = evoApproved,
            EvolutionEntryTriggeredNow = evoEntryNow,
            UnseenProbabilityPct = unseenProb,
            UnseenSampleSize = unseenN,
            HoldoutReturnPct = holdoutRet,
            RecommendedShares = sizing.RecommendedQuantity,
            PositionValueInr = sizing.PositionValue,
            RiskAmountInr = sizing.ActualRiskAmount,
            FreshnessStatus = item.FreshnessStatus,
            NewsSentimentRating = newsRating,
            NewsSentimentScore = newsScore,
            IsNewsTrending = newsTrending,
            NewsHeadlineSnippet = newsSnippet,
            FinancialsRating = finRating,
            FinancialsScore = finScore,
            FinancialsSummary = finSummary,
            WhyRankedHere = string.Join(" · ", reasons)
        };
    }

    private static List<SectorStrengthItem> ComputeSectorStrength(IEnumerable<WatchlistItem> items)
    {
        var mapper = new TechnicalIndicatorService();
        return items
            .GroupBy(i => mapper.MapToSectorGroup(string.IsNullOrWhiteSpace(i.Sector) ? "Other" : i.Sector))
            .Select(g =>
            {
                var analyzed = g.Where(x => x.IsAnalyzed).ToList();
                int total = g.Count();
                if (analyzed.Count == 0)
                {
                    return new SectorStrengthItem
                    {
                        Sector = g.Key,
                        StockCount = total,
                        AnalyzedCount = 0,
                        StrengthRating = "Scanning"
                    };
                }

                decimal avgChg = Math.Round(analyzed.Average(x => x.ChangePercent), 2);
                decimal avgQual = Math.Round((decimal)analyzed.Average(x => x.TradeQualityScore), 1);
                decimal bullishBreadth = Math.Round((decimal)analyzed.Count(x => x.SwingAction.Contains("BUY") || x.PositionalAction.Contains("BUY") || x.TradeQualityScore >= 68) / analyzed.Count * 100m, 1);
                // Empirical Bayesian shrinkage toward 50 when constituent count < 5 so 1-stock sectors never hijack Top 10!
                decimal rawScore = Math.Clamp((avgQual * 0.65m) + (bullishBreadth * 0.25m) + (avgChg * 3m), 0m, 100m);
                decimal shrinkWeight = Math.Min(1.0m, analyzed.Count / 5.0m);
                decimal strengthScore = Math.Round(50m * (1m - shrinkWeight) + rawScore * shrinkWeight, 1);

                string rating = analyzed.Count < 5 ? (strengthScore >= 55m ? "Thin Sample" : "Neutral")
                    : strengthScore >= 65m ? "Leading"
                    : strengthScore >= 52m ? "Improving"
                    : strengthScore >= 40m ? "Neutral"
                    : "Lagging";

                return new SectorStrengthItem
                {
                    Sector = g.Key,
                    StockCount = total,
                    AnalyzedCount = analyzed.Count,
                    AvgChangePercent = avgChg,
                    AvgQualityScore = avgQual,
                    BullishBreadthPct = bullishBreadth,
                    StrengthScore = strengthScore,
                    StrengthRating = rating
                };
            })
            .OrderByDescending(s => s.AnalyzedCount > 0)
            .ThenByDescending(s => s.StrengthScore)
            .ToList();
    }

    public WatchlistScanStatus GetWatchlistScanStatus(string marketRegime = "strong_bullish")
    {
        if (string.IsNullOrWhiteSpace(marketRegime) || string.Equals(marketRegime, "auto", StringComparison.OrdinalIgnoreCase))
        {
            marketRegime = "strong_bullish";
        }
        else
        {
            marketRegime = _taService.NormalizeRegime(marketRegime);
        }

        lock (_watchlistScansLock)
        {
            if (!_watchlistScans.TryGetValue(marketRegime, out var state))
            {
                return new WatchlistScanStatus { TotalSymbols = _stockUniverse.Count, Regime = marketRegime };
            }

            return new WatchlistScanStatus
            {
                TotalSymbols = _stockUniverse.Count,
                ProcessedSymbols = Volatile.Read(ref state.ProcessedSymbols),
                AnalyzedSymbols = state.Items.Values.Count(item => item.IsAnalyzed),
                FailedSymbols = Volatile.Read(ref state.FailedSymbols),
                IsScanning = !state.IsComplete,
                IsComplete = state.IsComplete,
                Regime = state.Regime
            };
        }
    }

    private WatchlistScanState GetOrStartWatchlistScan(string marketRegime)
    {
        lock (_watchlistScansLock)
        {
            if (_watchlistScans.TryGetValue(marketRegime, out var existing) &&
                (!existing.IsComplete || DateTime.UtcNow - existing.CompletedAt < CacheDuration))
            {
                return existing;
            }

            var state = new WatchlistScanState(marketRegime);
            foreach (var stock in _stockUniverse)
            {
                state.Items[stock.Symbol] = new WatchlistItem
                {
                    Symbol = stock.Symbol,
                    DisplayName = stock.Symbol.Replace(".NS", "").Replace(".BO", ""),
                    Name = stock.Name,
                    Sector = stock.Sector,
                    Category = stock.Category,
                    SwingAction = "SCANNING",
                    PositionalAction = "SCANNING"
                };
            }

            _watchlistScans[marketRegime] = state;
            _ = Task.Run(() => ScanWatchlistAsync(state, _applicationLifetime.ApplicationStopping));
            return state;
        }
    }

    private async Task ScanWatchlistAsync(WatchlistScanState state, CancellationToken ct)
    {
        try
        {
            await Parallel.ForEachAsync(
                _stockUniverse,
                new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct },
                async (stock, token) =>
                {
                    try
                    {
                        await _watchlistConcurrencyGate.WaitAsync(token);
                        try
                        {
                            var analysis = await GetStockAnalysisAsync(stock.Symbol, "1y", state.Regime, token, refreshFromSource: false, includeExtendedData: false);
                            state.Items[stock.Symbol] = new WatchlistItem
                            {
                                Symbol = stock.Symbol,
                                DisplayName = stock.Symbol.Replace(".NS", "").Replace(".BO", ""),
                                Name = stock.Name,
                                Sector = stock.Sector,
                                Category = stock.Category,
                                Price = analysis.CurrentPrice,
                                ChangePercent = analysis.ChangePercent,
                                Volume = analysis.Volume,
                                VolumeRatio = analysis.Indicators.VolumeRatio,
                                Rsi = analysis.Indicators.Rsi14 ?? 50m,
                                SwingAction = analysis.SwingSignal.Action,
                                PositionalAction = analysis.PositionalSignal.Action,
                                SetupType = analysis.SwingSignal.SetupType,
                                Target1 = analysis.SwingSignal.Target1,
                                StopLoss = analysis.SwingSignal.StopLoss,
                                RiskReward = analysis.SwingSignal.RiskRewardRatio,
                                TradeQualityScore = analysis.SwingSignal.QualityScore.TotalScore,
                                QualityLabel = analysis.SwingSignal.QualityScore.RatingLabel,
                                WinProbability = analysis.SwingSignal.WinProbabilityPercent,
                                RiskGrade = analysis.SwingSignal.RiskGrade,
                                FreshnessStatus = analysis.DataQuality.FreshnessStatus,
                                IsAnalyzed = true
                            };
                        }
                        finally
                        {
                            _watchlistConcurrencyGate.Release();
                        }
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Error processing watchlist stock {Symbol}", stock.Symbol);
                        state.Items[stock.Symbol].SwingAction = "UNAVAILABLE";
                        state.Items[stock.Symbol].PositionalAction = "UNAVAILABLE";
                        Interlocked.Increment(ref state.FailedSymbols);
                    }
                    finally
                    {
                        Interlocked.Increment(ref state.ProcessedSymbols);
                    }
                });

            if (!ct.IsCancellationRequested && _universeQuotes.Count >= 20)
            {
                await _optimizerLock.WaitAsync(ct);
                try
                {
                    var optResult = _algoOptimizer.OptimizeUniverse(_universeQuotes, _stockUniverse.Count, iterations: 8);
                    _latestOptimizationResult = optResult;
                    ApplyOptimizationApprovals(state.Items.Values, optResult, _evolutionEngine.GetLatestCompletedExperiment(), _intelligenceService);
                }
                finally
                {
                    _optimizerLock.Release();
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _logger.LogInformation("Watchlist scan for {Regime} cancelled during shutdown.", state.Regime);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Watchlist scan failed for market regime {Regime}", state.Regime);
        }
        finally
        {
            state.CompletedAt = DateTime.UtcNow;
            state.IsComplete = true;
        }
    }

    private static List<WatchlistItem> RankWatchlistItems(IEnumerable<WatchlistItem> source, string marketRegime)
    {
        var items = source.ToList();
        foreach (var item in items.Where(item => item.IsAnalyzed))
        {
            decimal score = item.TradeQualityScore > 0 ? item.TradeQualityScore : 50m;
            if (item.SwingAction.Contains("STRONG BUY")) score += 8m;
            else if (item.SwingAction.Contains("BUY")) score += 4m;
            else if (item.SwingAction.Contains("SELL") || item.SwingAction.Contains("AVOID") || item.SwingAction.Contains("CASH")) score -= 18m;

            item.FavourabilityScore = Math.Round(Math.Clamp(score, 5m, 99m), 1);
        }

        var analyzedItems = items.Where(item => item.IsAnalyzed)
            .OrderByDescending(item => item.FavourabilityScore)
            .ToList();

        for (int i = 0; i < analyzedItems.Count; i++)
        {
            analyzedItems[i].FavourabilityRank = i + 1;
            if (i == 0) analyzedItems[i].FavourabilityTag = "🥇 #1 TOP PICK";
            else if (i == 1) analyzedItems[i].FavourabilityTag = "🥈 #2 PICK";
            else if (i == 2) analyzedItems[i].FavourabilityTag = "🥉 #3 PICK";
            else if (analyzedItems[i].TradeQualityScore >= 75) analyzedItems[i].FavourabilityTag = "STRONG SETUP";
            else if (analyzedItems[i].TradeQualityScore < 50) analyzedItems[i].FavourabilityTag = "AVOID";
            else analyzedItems[i].FavourabilityTag = "MODERATE";
        }

        var unanalyzedItems = items.Where(item => !item.IsAnalyzed)
            .OrderBy(item => item.DisplayName, StringComparer.OrdinalIgnoreCase);
        return analyzedItems.Concat(unanalyzedItems).ToList();
    }

    public static List<StockMetadata> LoadStockUniverse(string contentRootPath)
    {
        string nifty500Path = Path.Combine(contentRootPath, "data", "nifty500.csv");
        string nifty50Path = Path.Combine(contentRootPath, "data", "nifty50.csv");
        if (!File.Exists(nifty500Path) || !File.Exists(nifty50Path))
        {
            throw new FileNotFoundException("The Nifty constituent data files are missing from the data directory.");
        }

        var nifty50Rows = File.ReadLines(nifty50Path).Skip(1)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Select(ParseCsvLine)
            .ToList();
        var nifty50Symbols = nifty50Rows
            .Where(fields => fields.Length >= 3)
            .Select(fields => fields[2].Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var curatedBySymbol = CuratedStocks.ToDictionary(
            stock => stock.Symbol.Replace(".NS", "").Replace(".BO", ""),
            StringComparer.OrdinalIgnoreCase);

        var stocks = new List<StockMetadata>();
        var seenSymbols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in File.ReadLines(nifty500Path).Skip(1))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;

            var fields = ParseCsvLine(line);
            if (fields.Length < 4 || string.IsNullOrWhiteSpace(fields[2]))
            {
                throw new InvalidDataException("A Nifty 500 constituent row is missing required fields.");
            }

            string companyName = fields[0].Trim();
            string symbol = fields[2].Trim().ToUpperInvariant();
            string isin = fields.Length >= 5 ? fields[4].Trim().ToUpperInvariant() : string.Empty;

            // Purge NSE demerger/corporate-action placeholder tickers (e.g., DUMMYHEG / DUM* ISIN)
            if (symbol.StartsWith("DUMMY", StringComparison.OrdinalIgnoreCase) ||
                companyName.StartsWith("Dummy ", StringComparison.OrdinalIgnoreCase) ||
                isin.StartsWith("DUM", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!seenSymbols.Add(symbol))
            {
                throw new InvalidDataException($"Duplicate symbol {symbol} in the Nifty 500 constituent file.");
            }

            curatedBySymbol.TryGetValue(symbol, out var curated);
            stocks.Add(new StockMetadata
            {
                Symbol = $"{symbol}.NS",
                Name = curated?.Name ?? companyName,
                Sector = curated?.Sector ?? fields[1].Trim(),
                Category = nifty50Symbols.Contains(symbol) ? "NIFTY 50" : curated?.Category ?? "NIFTY 500"
            });
        }

        if (stocks.Count < 490)
        {
            throw new InvalidDataException($"Expected at least 490 Nifty 500 constituents, but loaded {stocks.Count}.");
        }

        return stocks;
    }

    private static string[] ParseCsvLine(string line)
    {
        var fields = new List<string>();
        var field = new StringBuilder();
        bool insideQuotes = false;

        for (int i = 0; i < line.Length; i++)
        {
            char current = line[i];
            if (current == '"')
            {
                if (insideQuotes && i + 1 < line.Length && line[i + 1] == '"')
                {
                    field.Append('"');
                    i++;
                }
                else
                {
                    insideQuotes = !insideQuotes;
                }
            }
            else if (current == ',' && !insideQuotes)
            {
                fields.Add(field.ToString());
                field.Clear();
            }
            else
            {
                field.Append(current);
            }
        }

        if (insideQuotes)
        {
            throw new InvalidDataException("A Nifty constituent CSV row contains an unterminated quoted field.");
        }

        fields.Add(field.ToString());
        return fields.ToArray();
    }

    private StockAnalysisResponse GenerateFallbackResponse(string symbol, string marketRegime = "strong_bullish")
    {
        var meta = _stockUniverse.FirstOrDefault(s => s.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase))
                   ?? new StockMetadata { Symbol = symbol, Name = symbol.Replace(".NS", ""), Sector = "Indian Equity", Category = "MID CAP" };

        decimal basePrice = symbol switch
        {
            "SUZLON.NS" => 36.9m,
            "YESBANK.NS" => 17.9m,
            "IDEA.NS" => 12.1m,
            "JPPOWER.NS" => 13.4m,
            "RPOWER.NS" => 17.6m,
            "SOUTHBANK.NS" => 58.3m,
            "IRFC.NS" => 83.7m,
            "NHPC.NS" => 76.6m,
            "TRENT.NS" => 3256.0m,
            "BEL.NS" => 402.0m,
            "HAL.NS" => 4809.0m,
            "MAZDOCK.NS" => 1841.0m,
            "BSE.NS" => 3781.0m,
            "CDSL.NS" => 1430.0m,
            "ZOMATO.NS" => 346.0m,
            "RELIANCE.NS" => 1377.5m,
            "TCS.NS" => 2376.2m,
            "INFY.NS" => 1098.0m,
            _ => 150.0m
        };

        var quotes = new List<StockQuote>();
        var random = new Random(symbol.GetHashCode());
        decimal current = basePrice * 0.88m;
        var startDate = DateTime.UtcNow.AddDays(-140);

        for (int i = 0; i < 140; i++)
        {
            var date = startDate.AddDays(i);
            if (date.DayOfWeek == DayOfWeek.Saturday || date.DayOfWeek == DayOfWeek.Sunday) continue;

            decimal dailyReturn = (decimal)((random.NextDouble() - 0.47) * 0.04);
            current = Math.Max(2m, current * (1m + dailyReturn));

            decimal open = current * (1m + (decimal)((random.NextDouble() - 0.5) * 0.008));
            decimal high = Math.Max(open, current) * (1m + (decimal)(random.NextDouble() * 0.015));
            decimal low = Math.Min(open, current) * (1m - (decimal)(random.NextDouble() * 0.015));
            long vol = (long)random.Next(8_000_000, 45_000_000);

            quotes.Add(new StockQuote
            {
                Date = date,
                Open = Math.Round(open, 2),
                High = Math.Round(high, 2),
                Low = Math.Round(low, 2),
                Close = Math.Round(current, 2),
                Volume = vol
            });
        }

        decimal lastClose = quotes[^1].Close;
        decimal prevClose = quotes[^2].Close;
        decimal change = lastClose - prevClose;
        decimal changePercent = (change / prevClose) * 100m;
        long lastVol = quotes[^1].Volume;
        decimal ftwh = Math.Round(quotes.Max(q => q.High) * 1.05m, 2);
        decimal ftwl = Math.Round(quotes.Min(q => q.Low) * 0.95m, 2);

        var indicators = _taService.CalculateIndicators(quotes, lastClose, lastVol, ftwh, ftwl);
        var swingSignal = _taService.GenerateSwingSignal(quotes, indicators, lastClose, ftwh, ftwl, marketRegime);
        var positionalSignal = _taService.GeneratePositionalSignal(quotes, indicators, lastClose, ftwh, ftwl, marketRegime);

        return new StockAnalysisResponse
        {
            Symbol = symbol,
            DisplayName = symbol.Replace(".NS", "").Replace(".BO", ""),
            CompanyName = meta.Name,
            Sector = meta.Sector,
            Exchange = "NSE",
            Currency = "INR",
            MarketCategory = meta.Category,
            DetectedMarketRegime = marketRegime.ToUpperInvariant(),
            CurrentPrice = Math.Round(lastClose, 2),
            Change = Math.Round(change, 2),
            ChangePercent = Math.Round(changePercent, 2),
            DayHigh = Math.Round(quotes[^1].High, 2),
            DayLow = Math.Round(quotes[^1].Low, 2),
            Volume = lastVol,
            FiftyTwoWeekHigh = ftwh,
            FiftyTwoWeekLow = ftwl,
            Quotes = quotes,
            Indicators = indicators,
            SwingSignal = swingSignal,
            PositionalSignal = positionalSignal,
            DataQuality = new DataQualityInfo
            {
                ProviderName = "Synthetic Fallback Model",
                FreshnessStatus = "SyntheticFallback",
                IsLiveQuote = false,
                IsCached = false,
                QuoteTimestampUtc = DateTime.UtcNow,
                LastBarDate = quotes[^1].Date,
                CandleCount = quotes.Count,
                Warnings = new List<string> { "Live market feed unavailable; displaying deterministic fallback simulation." }
            },
            IsLiveSource = false,
            DataSourceName = "Synthetic Fallback Model",
            LastUpdated = DateTime.UtcNow
        };
    }

    private static string FormatTargetRegimeLabel(string? targetRegime)
    {
        return GeneticOperatorsService.NormalizeTargetRegime(targetRegime) switch
        {
            "strong_bullish" => "🚀 STRONG BULL",
            "weak_bullish" => "🐂 WEAK BULL",
            "sideways" => "🦀 SIDEWAYS",
            "bearish" => "🐻 BEARISH",
            _ => "🌐 ALL REGIMES"
        };
    }

    private static readonly Dictionary<string, string> SymbolAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["HDFC"] = "HDFCBANK.NS",           // Merged into HDFC Bank (Jul 2023)
        ["HDFCBANK"] = "HDFCBANK.NS",
        ["ZOMATO"] = "ETERNAL.NS",          // Renamed to Eternal Ltd (2025)
        ["LTI"] = "LTIM.NS",                // Merged into LTIMindtree
        ["MINDTREE"] = "LTIM.NS",
        ["PVR"] = "PVRINOX.NS",
        ["IDFC"] = "IDFCFIRSTB.NS",
        ["INFRATEL"] = "INDUSTOWER.NS",
        ["KOTAK"] = "KOTAKBANK.NS",
        ["ICICI"] = "ICICIBANK.NS",
        ["AXIS"] = "AXISBANK.NS",
        ["SBI"] = "SBIN.NS",
        ["AIRTEL"] = "BHARTIARTL.NS",
        ["L&T"] = "LT.NS",
        ["LARSEN"] = "LT.NS",
        ["BAJAJ"] = "BAJFINANCE.NS"
    };

    public string ResolveSymbol(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return "RELIANCE.NS";
        string clean = input.Trim().ToUpperInvariant();
        if (clean.StartsWith("^")) return clean;

        string normalized = NormalizeSymbol(clean);
        if (_stockUniverse.Any(s => s.Symbol.Equals(normalized, StringComparison.OrdinalIgnoreCase)))
            return normalized;

        string noSuffix = clean.Replace(".NS", "").Replace(".BO", "");
        if (SymbolAliases.TryGetValue(noSuffix, out var aliased))
            return aliased;

        // If user typed a partial name/symbol without explicit .NS/.BO (e.g., "hdfc bank", "infosys"), resolve to top match
        if (!clean.Contains('.'))
        {
            var matches = SearchSymbols(clean);
            if (matches.Count > 0)
                return matches[0].Symbol;
        }

        return normalized;
    }

    private static string NormalizeSymbol(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return "RELIANCE.NS";

        string clean = input.Trim().ToUpperInvariant();
        if (clean.StartsWith("^")) return clean;
        if (clean.Contains('.')) return clean;

        return $"{clean}.NS";
    }
}
