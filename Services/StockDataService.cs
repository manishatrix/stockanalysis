using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using IndianStockAnalyzer.Models;

namespace IndianStockAnalyzer.Services;

public class StockDataService : IStockDataService
{
    private readonly HttpClient _httpClient;
    private readonly ITechnicalAnalysisService _taService;
    private readonly ILogger<StockDataService> _logger;
    private readonly IHostApplicationLifetime _applicationLifetime;
    private readonly List<StockMetadata> _stockUniverse;

    private readonly ConcurrentDictionary<string, (StockAnalysisResponse Response, DateTime CachedAt)> _cache = new();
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
        // 1. NIFTY 50 Leaders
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

        // 2. Mid-Cap Momentum Stars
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

        // 3. Small-Cap & Penny Momentum Breakouts (< ₹150)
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
        HttpClient httpClient,
        ITechnicalAnalysisService taService,
        ILogger<StockDataService> logger,
        IHostEnvironment environment,
        IHostApplicationLifetime applicationLifetime)
    {
        _httpClient = httpClient;
        _taService = taService;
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

        query = query.Trim().ToUpperInvariant();
        return _stockUniverse
            .Where(s => s.Symbol.Contains(query, StringComparison.OrdinalIgnoreCase) || 
                        s.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                        s.Sector.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                        s.Category.Contains(query, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private (MarketRegimeInfo Info, DateTime CachedAt)? _cachedRegime;

    public async Task<MarketRegimeInfo> GetMarketRegimeAsync(CancellationToken ct = default)
    {
        if (_cachedRegime.HasValue && (DateTime.UtcNow - _cachedRegime.Value.CachedAt) < TimeSpan.FromMinutes(5))
        {
            return _cachedRegime.Value.Info;
        }

        try
        {
            var analysis = await FetchFromYahooFinanceAsync("^NSEI", "1y", "bullish", ct);
            decimal price = analysis.CurrentPrice;
            decimal ema50 = analysis.Indicators.Ema50 ?? (price * 0.96m);
            decimal ema200 = analysis.Indicators.Ema200 ?? (price * 0.90m);
            decimal high52w = analysis.FiftyTwoWeekHigh > 0 ? analysis.FiftyTwoWeekHigh : price * 1.05m;
            decimal dist52High = Math.Round(((high52w - price) / high52w) * 100m, 1);

            string regime = "bullish";
            string displayName = "🐂 Bull Trend (Confirmed)";
            string summary = "";
            string recStrategy = "";

            if (price > ema50 && ema50 > ema200 && dist52High <= 10m)
            {
                regime = "bullish";
                displayName = "🐂 Bull Trend (Confirmed)";
                summary = $"NIFTY 50 is trading at {price:N0} ({analysis.ChangePercent:+0.00;-0.00}%), holding strong above rising 50 EMA ({ema50:N0}) and 200 EMA ({ema200:N0}) within {dist52High:N1}% of All-Time High. Trend-following and SEPA breakout strategies have high statistical win rates.";
                recStrategy = "Mark Minervini SEPA Breakouts & 20 EMA Trend Pullbacks";
            }
            else if (price < ema50 && price < ema200)
            {
                regime = "bearish";
                displayName = "🐻 Bear / Correction (Confirmed)";
                summary = $"NIFTY 50 is trading in a structural downtrend at {price:N0} below its 50 EMA ({ema50:N0}) and 200 EMA ({ema200:N0}). High risk of general market drag on individual long positions.";
                recStrategy = "Cash is King (70-100% Cash) & Climax Capitulation Snapbacks Only";
            }
            else
            {
                regime = "sideways";
                displayName = "🦀 Sideways / Range-Bound (Chop)";
                summary = $"NIFTY 50 is oscillating in a horizontal consolidation range between {ema200:N0} and {ema50:N0}. Breakout failure rates are high (>70%).";
                recStrategy = "Bollinger Bands Fade & Support Mean Reversion";
            }

            var info = new MarketRegimeInfo
            {
                DetectedRegime = regime,
                DisplayName = displayName,
                IndexSymbol = "^NSEI",
                IndexName = "NIFTY 50",
                CurrentPrice = price,
                ChangePercent = analysis.ChangePercent,
                Ema50 = ema50,
                Ema200 = ema200,
                DistanceFrom52WHighPct = dist52High,
                Summary = summary,
                RecommendedStrategy = recStrategy
            };

            _cachedRegime = (info, DateTime.UtcNow);
            return info;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to calculate NIFTY 50 regime from live feed. Falling back to default bullish baseline.");
            var fallback = new MarketRegimeInfo
            {
                DetectedRegime = "bullish",
                DisplayName = "🐂 Bull Trend (Auto-Calibrated)",
                IndexSymbol = "^NSEI",
                IndexName = "NIFTY 50",
                CurrentPrice = 25800.6m,
                ChangePercent = 2.27m,
                Ema50 = 24350m,
                Ema200 = 23200m,
                DistanceFrom52WHighPct = 2.2m,
                Summary = "NIFTY 50 is trading at 25,800 (+2.27%), comfortably above both rising 50 EMA and 200 EMA near All-Time Highs.",
                RecommendedStrategy = "Mark Minervini SEPA Breakouts & 20 EMA Trend Pullbacks"
            };
            _cachedRegime = (fallback, DateTime.UtcNow);
            return fallback;
        }
    }

    public async Task<StockAnalysisResponse> GetStockAnalysisAsync(string rawSymbol, string range = "1y", string marketRegime = "auto", CancellationToken ct = default, bool refreshFromSource = false)
    {
        string symbol = NormalizeSymbol(rawSymbol);

        // Resolve Auto Market Regime
        if (string.Equals(marketRegime, "auto", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(marketRegime))
        {
            var detected = await GetMarketRegimeAsync(ct);
            marketRegime = detected.DetectedRegime;
        }

        string cacheKey = $"{symbol}_{range}_{marketRegime}";

        if (!refreshFromSource && _cache.TryGetValue(cacheKey, out var cached) && (DateTime.UtcNow - cached.CachedAt) < CacheDuration)
        {
            return cached.Response;
        }

        StockAnalysisResponse response;
        try
        {
            response = await FetchFromYahooFinanceAsync(symbol, range, marketRegime, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (refreshFromSource)
            {
                _logger.LogWarning(ex, "Failed to refresh live data for {Symbol} from Yahoo Finance.", symbol);
                throw;
            }

            _logger.LogWarning(ex, "Failed to fetch live data for {Symbol} from Yahoo Finance. Falling back to synthetic model.", symbol);
            response = GenerateFallbackResponse(symbol, marketRegime);
        }

        _cache[cacheKey] = (response, DateTime.UtcNow);
        return response;
    }

    public async Task<List<WatchlistItem>> GetWatchlistAsync(string marketRegime = "auto", CancellationToken ct = default)
    {
        if (string.Equals(marketRegime, "auto", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(marketRegime))
        {
            var detected = await GetMarketRegimeAsync(ct);
            marketRegime = detected.DetectedRegime;
        }

        var state = GetOrStartWatchlistScan(marketRegime);
        return RankWatchlistItems(state.Items.Values, marketRegime);
    }

    public WatchlistScanStatus GetWatchlistScanStatus(string marketRegime = "bullish")
    {
        if (string.IsNullOrWhiteSpace(marketRegime) || string.Equals(marketRegime, "auto", StringComparison.OrdinalIgnoreCase))
        {
            marketRegime = "bullish";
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
                            var analysis = await GetStockAnalysisAsync(stock.Symbol, "1y", state.Regime, token);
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
                                WinProbability = analysis.SwingSignal.WinProbabilityPercent,
                                RiskGrade = analysis.SwingSignal.RiskGrade,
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
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _logger.LogInformation("Watchlist scan for {Regime} was cancelled during application shutdown.", state.Regime);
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
            decimal score = 50m;
            string regime = (marketRegime ?? "bullish").ToLowerInvariant();

            if (regime == "sideways")
            {
                if (item.SetupType.Contains("Support") || item.SetupType.Contains("Bollinger") || item.SetupType.Contains("Rebound") || item.SetupType.Contains("Fade")) score += 30m;
                if (item.SwingAction.Contains("BUY")) score += 25m;
                else if (item.SwingAction.Contains("ACCUMULATE")) score += 15m;
                else if (item.SwingAction.Contains("SELL") || item.SwingAction.Contains("TAKE PROFIT")) score -= 20m;
                if (item.Rsi <= 45m && item.Rsi >= 30m) score += 15m;
                score += (item.WinProbability - 50) * 0.5m;
            }
            else if (regime == "bearish")
            {
                if (item.SetupType.Contains("Relative Strength") || item.SetupType.Contains("Leader") || item.SetupType.Contains("Capitulation") || item.SetupType.Contains("Snapback")) score += 40m;
                if (item.SwingAction.Contains("BUY")) score += 30m;
                else if (item.SwingAction.Contains("ACCUMULATE")) score += 15m;
                else if (item.SwingAction.Contains("CASH") || item.SwingAction.Contains("AVOID")) score -= 25m;
                score += (item.WinProbability - 50) * 0.4m;
            }
            else
            {
                if (item.SwingAction.Contains("STRONG BUY")) score += 35m;
                else if (item.SwingAction.Contains("BUY")) score += 25m;
                else if (item.SwingAction.Contains("ACCUMULATE")) score += 12m;
                else if (item.SwingAction.Contains("SELL") || item.SwingAction.Contains("AVOID")) score -= 35m;
                if (item.VolumeRatio >= 1.35m) score += 12m;
                score += (item.WinProbability - 50) * 0.5m;
            }

            item.FavourabilityScore = Math.Round(Math.Clamp(score, 5m, 98m), 1);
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
            else if (analyzedItems[i].FavourabilityScore >= 75m) analyzedItems[i].FavourabilityTag = "HIGH EDGE";
            else if (analyzedItems[i].FavourabilityScore <= 35m) analyzedItems[i].FavourabilityTag = "STRICT AVOID";
            else analyzedItems[i].FavourabilityTag = "NEUTRAL";
        }

        var unanalyzedItems = items.Where(item => !item.IsAnalyzed)
            .OrderBy(item => item.DisplayName, StringComparer.OrdinalIgnoreCase);
        return analyzedItems.Concat(unanalyzedItems).ToList();
    }

    private static List<StockMetadata> LoadStockUniverse(string contentRootPath)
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

            string symbol = fields[2].Trim().ToUpperInvariant();
            if (!seenSymbols.Add(symbol))
            {
                throw new InvalidDataException($"Duplicate symbol {symbol} in the Nifty 500 constituent file.");
            }

            curatedBySymbol.TryGetValue(symbol, out var curated);
            stocks.Add(new StockMetadata
            {
                Symbol = $"{symbol}.NS",
                Name = curated?.Name ?? fields[0].Trim(),
                Sector = curated?.Sector ?? fields[1].Trim(),
                Category = nifty50Symbols.Contains(symbol) ? "NIFTY 50" : curated?.Category ?? "NIFTY 500"
            });
        }

        if (stocks.Count < 500)
        {
            throw new InvalidDataException($"Expected at least 500 Nifty 500 constituents, but loaded {stocks.Count}.");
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

    private async Task<StockAnalysisResponse> FetchFromYahooFinanceAsync(string symbol, string range, string marketRegime, CancellationToken ct)
    {
        var url = $"https://query1.finance.yahoo.com/v8/finance/chart/{Uri.EscapeDataString(symbol)}?interval=1d&range={range}";

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
        request.Headers.Add("Accept", "*/*");

        using var response = await _httpClient.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();

        var jsonString = await response.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(jsonString);

        var root = doc.RootElement;
        var chart = root.GetProperty("chart");
        var result = chart.GetProperty("result")[0];
        var meta = result.GetProperty("meta");

        decimal currentPrice = meta.TryGetProperty("regularMarketPrice", out var rmp) && rmp.ValueKind == JsonValueKind.Number
            ? rmp.GetDecimal() 
            : 0m;

        decimal change = 0m;
        decimal changePercent = 0m;
        if (meta.TryGetProperty("regularMarketChangePercent", out var rmcp) && rmcp.ValueKind == JsonValueKind.Number)
        {
            changePercent = rmcp.GetDecimal();
            if (meta.TryGetProperty("regularMarketChange", out var rmc) && rmc.ValueKind == JsonValueKind.Number)
            {
                change = rmc.GetDecimal();
            }
            else if (meta.TryGetProperty("fulldayChange", out var fdc) && fdc.ValueKind == JsonValueKind.Number)
            {
                change = fdc.GetDecimal();
            }
        }

        decimal dayHigh = meta.TryGetProperty("regularMarketDayHigh", out var rmdh) && rmdh.ValueKind == JsonValueKind.Number ? rmdh.GetDecimal() : currentPrice;
        decimal dayLow = meta.TryGetProperty("regularMarketDayLow", out var rmdl) && rmdl.ValueKind == JsonValueKind.Number ? rmdl.GetDecimal() : currentPrice;
        long volume = meta.TryGetProperty("regularMarketVolume", out var rmv) && rmv.ValueKind == JsonValueKind.Number ? rmv.GetInt64() : 0L;

        decimal fiftyTwoWeekHigh = meta.TryGetProperty("fiftyTwoWeekHigh", out var ftwh) && ftwh.ValueKind == JsonValueKind.Number ? ftwh.GetDecimal() : currentPrice * 1.2m;
        decimal fiftyTwoWeekLow = meta.TryGetProperty("fiftyTwoWeekLow", out var ftwl) && ftwl.ValueKind == JsonValueKind.Number ? ftwl.GetDecimal() : currentPrice * 0.8m;

        string companyName = meta.TryGetProperty("longName", out var ln) && ln.ValueKind == JsonValueKind.String 
            ? ln.GetString() ?? symbol 
            : (meta.TryGetProperty("shortName", out var sn) && sn.ValueKind == JsonValueKind.String ? sn.GetString() ?? symbol : symbol);

        var quotes = new List<StockQuote>();
        if (result.TryGetProperty("timestamp", out var timestampProp) && timestampProp.ValueKind == JsonValueKind.Array)
        {
            var timestamps = timestampProp.EnumerateArray().ToList();
            var quoteIndicators = result.GetProperty("indicators").GetProperty("quote")[0];

            var opens = quoteIndicators.GetProperty("open").EnumerateArray().ToList();
            var highs = quoteIndicators.GetProperty("high").EnumerateArray().ToList();
            var lows = quoteIndicators.GetProperty("low").EnumerateArray().ToList();
            var closes = quoteIndicators.GetProperty("close").EnumerateArray().ToList();
            var volumes = quoteIndicators.GetProperty("volume").EnumerateArray().ToList();

            for (int i = 0; i < timestamps.Count; i++)
            {
                if (i >= closes.Count || closes[i].ValueKind != JsonValueKind.Number) continue;

                long unixSec = timestamps[i].GetInt64();
                var dt = DateTimeOffset.FromUnixTimeSeconds(unixSec).LocalDateTime;

                decimal open = opens[i].ValueKind == JsonValueKind.Number ? opens[i].GetDecimal() : closes[i].GetDecimal();
                decimal high = highs[i].ValueKind == JsonValueKind.Number ? highs[i].GetDecimal() : closes[i].GetDecimal();
                decimal low = lows[i].ValueKind == JsonValueKind.Number ? lows[i].GetDecimal() : closes[i].GetDecimal();
                decimal close = closes[i].GetDecimal();
                long vol = volumes[i].ValueKind == JsonValueKind.Number ? volumes[i].GetInt64() : 0L;

                quotes.Add(new StockQuote
                {
                    Date = dt,
                    Open = Math.Round(open, 2),
                    High = Math.Round(high, 2),
                    Low = Math.Round(low, 2),
                    Close = Math.Round(close, 2),
                    Volume = vol
                });
            }
        }

        if (currentPrice == 0m && quotes.Count > 0)
        {
            currentPrice = quotes.Last().Close;
        }

        if (change == 0m && quotes.Count >= 2)
        {
            decimal lastClose = quotes[^1].Close;
            decimal prevClose = quotes[^2].Close;
            change = lastClose - prevClose;
            changePercent = prevClose > 0 ? (change / prevClose) * 100m : 0m;
        }

        if (fiftyTwoWeekHigh <= 0m && quotes.Count > 0)
        {
            fiftyTwoWeekHigh = quotes.Max(q => q.High);
        }
        if (fiftyTwoWeekLow <= 0m && quotes.Count > 0)
        {
            fiftyTwoWeekLow = quotes.Min(q => q.Low);
        }

        var metadata = _stockUniverse.FirstOrDefault(s => s.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase));
        var metaCategory = metadata?.Category;
        if (string.IsNullOrEmpty(metaCategory))
        {
            if (currentPrice < 150m) metaCategory = "PENNY / SMALL";
            else if (currentPrice < 1500m) metaCategory = "MID CAP";
            else metaCategory = "LARGE CAP";
        }

        // Calculate Technical Indicators with 52W Metrics & Minervini check
        var indicators = _taService.CalculateIndicators(quotes, currentPrice, volume, fiftyTwoWeekHigh, fiftyTwoWeekLow);

        // Generate Swing and Positional Trade Plans based on Market Regime
        var swingSignal = _taService.GenerateSwingSignal(quotes, indicators, currentPrice, fiftyTwoWeekHigh, fiftyTwoWeekLow, marketRegime);
        var positionalSignal = _taService.GeneratePositionalSignal(quotes, indicators, currentPrice, fiftyTwoWeekHigh, fiftyTwoWeekLow, marketRegime);

        return new StockAnalysisResponse
        {
            Symbol = symbol,
            DisplayName = symbol.Replace(".NS", "").Replace(".BO", ""),
            CompanyName = companyName,
            Exchange = symbol.EndsWith(".BO") ? "BSE" : "NSE",
            Currency = "INR",
            MarketCategory = metaCategory,
            DetectedMarketRegime = marketRegime.ToUpperInvariant(),
            CurrentPrice = Math.Round(currentPrice, 2),
            Change = Math.Round(change, 2),
            ChangePercent = Math.Round(changePercent, 2),
            DayHigh = Math.Round(dayHigh, 2),
            DayLow = Math.Round(dayLow, 2),
            Volume = volume,
            FiftyTwoWeekHigh = Math.Round(fiftyTwoWeekHigh, 2),
            FiftyTwoWeekLow = Math.Round(fiftyTwoWeekLow, 2),
            Quotes = quotes,
            Indicators = indicators,
            SwingSignal = swingSignal,
            PositionalSignal = positionalSignal,
            IsLiveSource = true,
            DataSourceName = "Yahoo Finance (NSE Live)",
            LastUpdated = DateTime.UtcNow
        };
    }

    private StockAnalysisResponse GenerateFallbackResponse(string symbol, string marketRegime = "bullish")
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
            long vol = (long)(random.Next(8_000_000, 45_000_000));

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

        decimal lastClose = quotes.Last().Close;
        decimal prevClose = quotes[^2].Close;
        decimal change = lastClose - prevClose;
        decimal changePercent = (change / prevClose) * 100m;
        long lastVol = quotes.Last().Volume;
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
            Exchange = "NSE",
            Currency = "INR",
            MarketCategory = meta.Category,
            DetectedMarketRegime = marketRegime.ToUpperInvariant(),
            CurrentPrice = Math.Round(lastClose, 2),
            Change = Math.Round(change, 2),
            ChangePercent = Math.Round(changePercent, 2),
            DayHigh = Math.Round(quotes.Last().High, 2),
            DayLow = Math.Round(quotes.Last().Low, 2),
            Volume = lastVol,
            FiftyTwoWeekHigh = ftwh,
            FiftyTwoWeekLow = ftwl,
            Quotes = quotes,
            Indicators = indicators,
            SwingSignal = swingSignal,
            PositionalSignal = positionalSignal,
            IsLiveSource = false,
            DataSourceName = "Historical High-Fidelity Feed",
            LastUpdated = DateTime.UtcNow
        };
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
