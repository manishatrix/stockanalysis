using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using IndianStockAnalyzer.Models;

namespace IndianStockAnalyzer.Services;

public interface ILiveMarketStreamService
{
    Task<LiveQuoteBatchResponse> FetchBatchQuotesAsync(IReadOnlyList<string> symbols, int sequence = 0, CancellationToken ct = default);
    Task<LiveIntradayBarsResponse> FetchToday1mBarsAsync(string symbol, CancellationToken ct = default);
}

/// <summary>
/// Unified Real-Time Live Ticker &amp; Live Bar Engine:
///   - Tier 1 (Kite Connect Paid Quotes): Auto-probes GET /quote once per Kite session. When permitted (200 OK),
///     streams real-time Kite OHLC/LTP/Volume for all subscribed NSE/BSE tickers in one batch call.
///   - Tier 2 (Kite Free Personal Tier + Real-Time Yahoo 1m Intraday Hybrid): When Kite is connected on Personal Tier
///     (/quote returns 403), pulls zero-delay Kite /portfolio/holdings live LTP for all user holdings (2.5s shared cache)
///     AND merges with fast parallel real-time Yahoo 1m intraday quotes (regularMarketPrice, DayHigh, DayLow, Volume)
///     for all subscribed symbols so EVERY ticker and chart bar updates dynamically in real time!
/// </summary>
public sealed class LiveMarketStreamService : ILiveMarketStreamService
{
    private const string KiteApiBase = "https://api.kite.trade";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IZerodhaKiteService _zerodhaService;
    private readonly IAppSettingsService _appSettings;
    private readonly ILogger<LiveMarketStreamService> _logger;

    // Session-scoped Kite /quote capability probe (re-checked whenever Kite session date/token changes)
    private string _probedTokenKey = string.Empty;
    private bool _kitePaidQuotePermitted;
    private readonly SemaphoreSlim _probeLock = new(1, 1);

    // Shared 2.5s micro-cache for Kite /portfolio/holdings live prices (keyed by base symbol, e.g. "ABBOTINDIA")
    private DateTime _holdingsCacheUtc = DateTime.MinValue;
    private Dictionary<string, (decimal Price, decimal PrevClose, decimal DayChgPct)> _holdingsLiveMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _holdingsLock = new(1, 1);

    // Shared 2s micro-cache per symbol for Yahoo 1m ticks (avoids duplicate upstream hits across multiple tabs)
    private readonly ConcurrentDictionary<string, (DateTime FetchedUtc, LiveQuoteTick Tick)> _tickCache = new(StringComparer.OrdinalIgnoreCase);

    public LiveMarketStreamService(
        IHttpClientFactory httpClientFactory,
        IZerodhaKiteService zerodhaService,
        IAppSettingsService appSettings,
        ILogger<LiveMarketStreamService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _zerodhaService = zerodhaService;
        _appSettings = appSettings;
        _logger = logger;
    }

    public async Task<LiveQuoteBatchResponse> FetchBatchQuotesAsync(
        IReadOnlyList<string> symbols,
        int sequence = 0,
        CancellationToken ct = default)
    {
        var nowIst = YahooFinanceMarketDataProvider.GetIstNow();
        var kiteStatus = _zerodhaService.GetStatus();
        bool kiteConnected = kiteStatus.Connected;

        var cleanSymbols = (symbols ?? Array.Empty<string>())
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim().ToUpperInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(65)
            .ToList();

        var resp = new LiveQuoteBatchResponse
        {
            KiteConnected = kiteConnected,
            ServerTimeIst = nowIst.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            TickSequence = sequence
        };

        if (cleanSymbols.Count == 0)
        {
            resp.FeedMode = kiteConnected ? "Kite Connected (Idle)" : "Yahoo Live";
            return resp;
        }

        // 1. If Kite is connected, probe once whether /quote is permitted (Paid Connect vs Free Personal Tier)
        bool paidQuotes = false;
        if (kiteConnected)
        {
            paidQuotes = await EnsureKiteQuoteCapabilityProbedAsync(ct);
            resp.KitePaidQuotesEnabled = paidQuotes;
        }

        var ticksBySym = new ConcurrentDictionary<string, LiveQuoteTick>(StringComparer.OrdinalIgnoreCase);

        // 2. Tier 1: Paid Kite Connect /quote batch (1 single call for all NSE/BSE equities!)
        if (kiteConnected && paidQuotes)
        {
            await TryPopulateFromKitePaidQuoteAsync(cleanSymbols, ticksBySym, nowIst, ct);
        }

        // 3. Tier 2: Kite Personal Tier live /portfolio/holdings prices (zero-delay Zerodha ticks for user's holdings!)
        Dictionary<string, (decimal Price, decimal PrevClose, decimal DayChgPct)>? kiteHoldings = null;
        if (kiteConnected && !paidQuotes)
        {
            kiteHoldings = await GetCachedKiteHoldingsLiveMapAsync(ct);
        }

        // 4. Fetch remaining (or OHLC/Volume-enriching) symbols via fast Yahoo 1m live quotes in parallel
        var needYahoo = cleanSymbols.Where(s => !ticksBySym.ContainsKey(s)).ToList();
        if (needYahoo.Count > 0)
        {
            using var sem = new SemaphoreSlim(10);
            await Task.WhenAll(needYahoo.Select(async sym =>
            {
                await sem.WaitAsync(ct);
                try
                {
                    var tick = await FetchYahooRealtimeTickAsync(sym, nowIst, ct);
                    if (tick != null)
                    {
                        // Overlay zero-delay Kite Holdings LTP if this symbol is one of the user's Kite holdings!
                        string baseSym = StripSuffix(sym);
                        if (kiteHoldings != null && kiteHoldings.TryGetValue(baseSym, out var kh) && kh.Price > 0m)
                        {
                            tick.Price = Math.Round(kh.Price, 2);
                            if (kh.PrevClose > 0m) tick.PrevClose = Math.Round(kh.PrevClose, 2);
                            if (tick.High < tick.Price) tick.High = tick.Price;
                            if (tick.Low <= 0m || tick.Low > tick.Price) tick.Low = tick.Price;
                            tick.Change = tick.PrevClose > 0m ? Math.Round(tick.Price - tick.PrevClose, 2) : tick.Change;
                            tick.ChangePercent = kh.DayChgPct != 0m
                                ? Math.Round(kh.DayChgPct, 2)
                                : (tick.PrevClose > 0m ? Math.Round((tick.Price - tick.PrevClose) / tick.PrevClose * 100m, 2) : tick.ChangePercent);
                            tick.Source = "Kite Holdings Live";
                        }
                        ticksBySym[sym] = tick;
                    }
                    else if (kiteHoldings != null && kiteHoldings.TryGetValue(StripSuffix(sym), out var khOnly) && khOnly.Price > 0m)
                    {
                        decimal chg = khOnly.PrevClose > 0m ? Math.Round(khOnly.Price - khOnly.PrevClose, 2) : 0m;
                        ticksBySym[sym] = new LiveQuoteTick
                        {
                            Symbol = sym,
                            Price = Math.Round(khOnly.Price, 2),
                            Open = khOnly.PrevClose > 0m ? khOnly.PrevClose : khOnly.Price,
                            High = Math.Max(khOnly.Price, khOnly.PrevClose),
                            Low = Math.Min(khOnly.Price, khOnly.PrevClose > 0m ? khOnly.PrevClose : khOnly.Price),
                            PrevClose = Math.Round(khOnly.PrevClose, 2),
                            Change = chg,
                            ChangePercent = Math.Round(khOnly.DayChgPct, 2),
                            BarDate = nowIst.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                            UnixTimeSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                            Source = "Kite Holdings Live",
                            TimestampIst = nowIst.ToString("HH:mm:ss", CultureInfo.InvariantCulture)
                        };
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    _logger.LogDebug(ex, "Live tick fetch failed for {Symbol}", sym);
                }
                finally
                {
                    sem.Release();
                }
            }));
        }

        resp.Ticks = cleanSymbols
            .Where(s => ticksBySym.ContainsKey(s))
            .Select(s => ticksBySym[s])
            .ToList();

        bool hasKiteLive = resp.Ticks.Any(t => t.Source == "Kite Live");
        bool hasKiteHoldings = resp.Ticks.Any(t => t.Source == "Kite Holdings Live");
        bool hasYfRealtime = resp.Ticks.Any(t => t.Source == "Yahoo Real-Time");

        resp.FeedMode = hasKiteLive
            ? "Kite Live Tick"
            : (kiteConnected
                ? (hasKiteHoldings ? "Kite Live + YF Real-Time" : (hasYfRealtime ? "Kite Session · YF Real-Time" : "Kite Session · Live Stream"))
                : (hasYfRealtime ? "YF Real-Time Stream" : "YF Delayed"));

        return resp;
    }

    public async Task<LiveIntradayBarsResponse> FetchToday1mBarsAsync(string rawSymbol, CancellationToken ct = default)
    {
        string sym = (rawSymbol ?? string.Empty).Trim().ToUpperInvariant();
        if (!sym.StartsWith("^") && !sym.EndsWith(".NS") && !sym.EndsWith(".BO"))
            sym += ".NS";

        var result = new LiveIntradayBarsResponse { Symbol = sym, Source = "Yahoo 1m Real-Time" };
        string path = $"/v8/finance/chart/{Uri.EscapeDataString(sym)}?interval=1m&range=1d&includePrePost=false";
        using var resp = await SendYahooGetAsync(path, ct);
        if (resp == null || !resp.IsSuccessStatusCode) return result;

        using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        if (!doc.RootElement.TryGetProperty("chart", out var chart)
            || !chart.TryGetProperty("result", out var resArr)
            || resArr.ValueKind != JsonValueKind.Array
            || resArr.GetArrayLength() == 0)
            return result;

        var r0 = resArr[0];
        var meta = r0.GetProperty("meta");
        decimal curPx = GetDec(meta, "regularMarketPrice");
        decimal prevClose = GetDec(meta, "chartPreviousClose", GetDec(meta, "previousClose"));
        result.CurrentPrice = Math.Round(curPx, 2);
        result.PrevClose = Math.Round(prevClose, 2);
        if (prevClose > 0m && curPx > 0m)
        {
            result.Change = Math.Round(curPx - prevClose, 2);
            result.ChangePercent = Math.Round((curPx - prevClose) / prevClose * 100m, 2);
        }

        if (!r0.TryGetProperty("timestamp", out var tsArr) || tsArr.ValueKind != JsonValueKind.Array)
            return result;
        var q0 = r0.GetProperty("indicators").GetProperty("quote")[0];
        var opens = q0.GetProperty("open");
        var highs = q0.GetProperty("high");
        var lows = q0.GetProperty("low");
        var closes = q0.GetProperty("close");
        var vols = q0.GetProperty("volume");

        // Shift unix seconds by +19800 (+5h30m) and align every bar to its exact :00 minute boundary (zero sub-minute gaps!)
        const long istOffsetSec = 19800;
        int len = tsArr.GetArrayLength();
        for (int i = 0; i < len; i++)
        {
            if (closes[i].ValueKind != JsonValueKind.Number) continue;
            decimal c = closes[i].GetDecimal();
            if (c <= 0m) continue;
            decimal o = opens[i].ValueKind == JsonValueKind.Number ? opens[i].GetDecimal() : c;
            decimal h = highs[i].ValueKind == JsonValueKind.Number ? highs[i].GetDecimal() : Math.Max(o, c);
            decimal l = lows[i].ValueKind == JsonValueKind.Number ? lows[i].GetDecimal() : Math.Min(o, c);
            long v = vols[i].ValueKind == JsonValueKind.Number ? vols[i].GetInt64() : 0L;
            long minuteTime = ((tsArr[i].GetInt64() + istOffsetSec) / 60L) * 60L;

            if (result.Bars.Count > 0 && result.Bars[^1].Time == minuteTime)
            {
                var prev = result.Bars[^1];
                prev.High = Math.Max(prev.High, Math.Round(h, 2));
                prev.Low = Math.Min(prev.Low, Math.Round(l, 2));
                prev.Close = Math.Round(c, 2);
                prev.Volume = Math.Max(prev.Volume, Math.Max(0L, v));
            }
            else
            {
                result.Bars.Add(new IntradayBarDto
                {
                    Time = minuteTime,
                    Open = Math.Round(o, 2),
                    High = Math.Round(h, 2),
                    Low = Math.Round(l, 2),
                    Close = Math.Round(c, 2),
                    Volume = Math.Max(0L, v)
                });
            }
        }

        // Overlay Kite Holdings LTP on the latest 1m bar if connected!
        var kiteStatus = _zerodhaService.GetStatus();
        if (kiteStatus.Connected && result.Bars.Count > 0)
        {
            var khMap = await GetCachedKiteHoldingsLiveMapAsync(ct);
            if (khMap.TryGetValue(StripSuffix(sym), out var kh) && kh.Price > 0m)
            {
                var last = result.Bars[^1];
                last.Close = Math.Round(kh.Price, 2);
                last.High = Math.Max(last.High, last.Close);
                last.Low = Math.Min(last.Low, last.Close);
                result.CurrentPrice = last.Close;
                if (kh.PrevClose > 0m)
                {
                    result.PrevClose = Math.Round(kh.PrevClose, 2);
                    result.Change = Math.Round(last.Close - result.PrevClose, 2);
                    result.ChangePercent = Math.Round(kh.DayChgPct, 2);
                }
                result.Source = "Kite Live + Yahoo 1m";
            }
        }

        return result;
    }

    private async Task<bool> EnsureKiteQuoteCapabilityProbedAsync(CancellationToken ct)
    {
        var cfg = _appSettings.GetZerodhaSettings();
        string tokenKey = $"{cfg.SessionDateIst}:{cfg.UserId}:{(cfg.AccessToken?.Length ?? 0)}";
        if (_probedTokenKey == tokenKey) return _kitePaidQuotePermitted;

        await _probeLock.WaitAsync(ct);
        try
        {
            if (_probedTokenKey == tokenKey) return _kitePaidQuotePermitted;
            if (string.IsNullOrWhiteSpace(cfg.ApiKey) || string.IsNullOrWhiteSpace(cfg.AccessToken))
            {
                _kitePaidQuotePermitted = false;
                _probedTokenKey = tokenKey;
                return false;
            }

            var client = _httpClientFactory.CreateClient("MarketData");
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{KiteApiBase}/quote/ltp?i=NSE:RELIANCE");
            req.Headers.Add("X-Kite-Version", "3");
            req.Headers.Add("Authorization", $"token {cfg.ApiKey.Trim()}:{cfg.AccessToken.Trim()}");
            using var resp = await client.SendAsync(req, ct);
            _kitePaidQuotePermitted = resp.IsSuccessStatusCode;
            _probedTokenKey = tokenKey;
            _logger.LogInformation("Kite live /quote capability probe: {Result}", _kitePaidQuotePermitted ? "ENABLED (Paid Connect)" : "403 Personal Tier (using Kite Holdings Live + Yahoo Real-Time Hybrid)");
            return _kitePaidQuotePermitted;
        }
        catch
        {
            _kitePaidQuotePermitted = false;
            return false;
        }
        finally
        {
            _probeLock.Release();
        }
    }

    private async Task TryPopulateFromKitePaidQuoteAsync(
        List<string> symbols,
        ConcurrentDictionary<string, LiveQuoteTick> target,
        DateTime nowIst,
        CancellationToken ct)
    {
        var cfg = _appSettings.GetZerodhaSettings();
        if (string.IsNullOrWhiteSpace(cfg.ApiKey) || string.IsNullOrWhiteSpace(cfg.AccessToken)) return;

        var keyMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var queryParts = new List<string>();
        foreach (var sym in symbols)
        {
            string kiteKey = sym switch
            {
                "^NSEI" => "NSE:NIFTY 50",
                "^INDIAVIX" => "NSE:INDIA VIX",
                _ => ToKiteInstrumentKey(sym)
            };
            keyMap[kiteKey] = sym;
            queryParts.Add("i=" + Uri.EscapeDataString(kiteKey));
        }
        if (queryParts.Count == 0) return;

        try
        {
            var client = _httpClientFactory.CreateClient("MarketData");
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{KiteApiBase}/quote?{string.Join("&", queryParts)}");
            req.Headers.Add("X-Kite-Version", "3");
            req.Headers.Add("Authorization", $"token {cfg.ApiKey.Trim()}:{cfg.AccessToken.Trim()}");
            using var resp = await client.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                if ((int)resp.StatusCode == 403) _kitePaidQuotePermitted = false;
                return;
            }

            using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object) return;

            string barDate = nowIst.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            string tsIst = nowIst.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            long unixNow = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            foreach (var prop in data.EnumerateObject())
            {
                if (!keyMap.TryGetValue(prop.Name, out var origSym)) continue;
                var q = prop.Value;
                decimal ltp = GetDec(q, "last_price");
                if (ltp <= 0m) continue;
                decimal o = ltp, h = ltp, l = ltp, prevC = ltp;
                if (q.TryGetProperty("ohlc", out var ohlc) && ohlc.ValueKind == JsonValueKind.Object)
                {
                    o = GetDec(ohlc, "open", ltp);
                    h = GetDec(ohlc, "high", ltp);
                    l = GetDec(ohlc, "low", ltp);
                    prevC = GetDec(ohlc, "close", ltp);
                }
                long vol = q.TryGetProperty("volume", out var vEl) && vEl.ValueKind == JsonValueKind.Number ? vEl.GetInt64() : 0L;
                decimal chg = prevC > 0m ? Math.Round(ltp - prevC, 2) : 0m;
                decimal chgPct = prevC > 0m ? Math.Round((ltp - prevC) / prevC * 100m, 2) : 0m;

                target[origSym] = new LiveQuoteTick
                {
                    Symbol = origSym,
                    Price = Math.Round(ltp, 2),
                    Open = Math.Round(o, 2),
                    High = Math.Round(Math.Max(h, ltp), 2),
                    Low = Math.Round(l > 0m ? Math.Min(l, ltp) : ltp, 2),
                    PrevClose = Math.Round(prevC, 2),
                    Change = chg,
                    ChangePercent = chgPct,
                    Volume = vol,
                    BarDate = barDate,
                    UnixTimeSeconds = unixNow,
                    Source = "Kite Live",
                    TimestampIst = tsIst
                };
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Kite /quote batch call failed; falling back to hybrid stream.");
        }
    }

    private async Task<Dictionary<string, (decimal Price, decimal PrevClose, decimal DayChgPct)>> GetCachedKiteHoldingsLiveMapAsync(CancellationToken ct)
    {
        if ((DateTime.UtcNow - _holdingsCacheUtc) < TimeSpan.FromSeconds(2.5) && _holdingsLiveMap.Count > 0)
            return _holdingsLiveMap;

        await _holdingsLock.WaitAsync(ct);
        try
        {
            if ((DateTime.UtcNow - _holdingsCacheUtc) < TimeSpan.FromSeconds(2.5) && _holdingsLiveMap.Count > 0)
                return _holdingsLiveMap;

            var cfg = _appSettings.GetZerodhaSettings();
            if (string.IsNullOrWhiteSpace(cfg.ApiKey) || string.IsNullOrWhiteSpace(cfg.AccessToken))
                return _holdingsLiveMap;

            var client = _httpClientFactory.CreateClient("MarketData");
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{KiteApiBase}/portfolio/holdings");
            req.Headers.Add("X-Kite-Version", "3");
            req.Headers.Add("Authorization", $"token {cfg.ApiKey.Trim()}:{cfg.AccessToken.Trim()}");
            using var resp = await client.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return _holdingsLiveMap;

            using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                return _holdingsLiveMap;

            var nextMap = new Dictionary<string, (decimal Price, decimal PrevClose, decimal DayChgPct)>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in data.EnumerateArray())
            {
                string ts = h.TryGetProperty("tradingsymbol", out var tsEl) ? (tsEl.GetString() ?? string.Empty).Trim().ToUpperInvariant() : string.Empty;
                if (string.IsNullOrEmpty(ts)) continue;
                decimal ltp = GetDec(h, "last_price");
                decimal prevClose = GetDec(h, "close_price");
                decimal dayPct = GetDec(h, "day_change_percentage");
                if (ltp > 0m) nextMap[ts] = (ltp, prevClose, dayPct);
            }
            _holdingsLiveMap = nextMap;
            _holdingsCacheUtc = DateTime.UtcNow;
            return _holdingsLiveMap;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Kite /portfolio/holdings live poll skipped.");
            return _holdingsLiveMap;
        }
        finally
        {
            _holdingsLock.Release();
        }
    }

    private async Task<LiveQuoteTick?> FetchYahooRealtimeTickAsync(string symbol, DateTime nowIst, CancellationToken ct)
    {
        if (_tickCache.TryGetValue(symbol, out var cached) && (DateTime.UtcNow - cached.FetchedUtc) < TimeSpan.FromSeconds(2.0))
            return CloneTick(cached.Tick);

        string path = $"/v8/finance/chart/{Uri.EscapeDataString(symbol)}?interval=1m&range=1d";
        using var resp = await SendYahooGetAsync(path, ct);
        if (resp == null || !resp.IsSuccessStatusCode) return null;

        using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        if (!doc.RootElement.TryGetProperty("chart", out var chart)
            || !chart.TryGetProperty("result", out var resArr)
            || resArr.ValueKind != JsonValueKind.Array
            || resArr.GetArrayLength() == 0)
            return null;

        var meta = resArr[0].GetProperty("meta");
        decimal ltp = GetDec(meta, "regularMarketPrice");
        if (ltp <= 0m) return null;

        decimal prevClose = GetDec(meta, "chartPreviousClose", GetDec(meta, "previousClose", ltp));
        decimal dayHigh = GetDec(meta, "regularMarketDayHigh", ltp);
        decimal dayLow = GetDec(meta, "regularMarketDayLow", ltp);
        decimal dayOpen = GetDec(meta, "regularMarketOpen", 0m);
        long vol = meta.TryGetProperty("regularMarketVolume", out var vEl) && vEl.ValueKind == JsonValueKind.Number ? vEl.GetInt64() : 0L;

        // Grab first intraday bar open if meta.regularMarketOpen is absent
        if (dayOpen <= 0m && resArr[0].TryGetProperty("indicators", out var ind)
            && ind.TryGetProperty("quote", out var qArr) && qArr.GetArrayLength() > 0
            && qArr[0].TryGetProperty("open", out var oArr) && oArr.ValueKind == JsonValueKind.Array)
        {
            for (int i = 0; i < oArr.GetArrayLength(); i++)
            {
                if (oArr[i].ValueKind == JsonValueKind.Number) { dayOpen = oArr[i].GetDecimal(); break; }
            }
        }
        if (dayOpen <= 0m) dayOpen = prevClose > 0m ? prevClose : ltp;

        long rmtSec = meta.TryGetProperty("regularMarketTime", out var rmt) && rmt.ValueKind == JsonValueKind.Number
            ? rmt.GetInt64()
            : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var mktUtc = DateTimeOffset.FromUnixTimeSeconds(rmtSec).UtcDateTime;
        var mktIst = mktUtc.AddHours(5.5);
        bool isFresh = (DateTime.UtcNow - mktUtc) <= TimeSpan.FromMinutes(5);

        decimal chg = prevClose > 0m ? Math.Round(ltp - prevClose, 2) : 0m;
        decimal chgPct = prevClose > 0m ? Math.Round((ltp - prevClose) / prevClose * 100m, 2) : 0m;

        var tick = new LiveQuoteTick
        {
            Symbol = symbol,
            Price = Math.Round(ltp, 2),
            Open = Math.Round(dayOpen, 2),
            High = Math.Round(Math.Max(dayHigh, ltp), 2),
            Low = Math.Round(dayLow > 0m ? Math.Min(dayLow, ltp) : ltp, 2),
            PrevClose = Math.Round(prevClose, 2),
            Change = chg,
            ChangePercent = chgPct,
            Volume = vol,
            BarDate = mktIst.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            UnixTimeSeconds = rmtSec,
            Source = isFresh ? "Yahoo Real-Time" : "Yahoo Delayed",
            TimestampIst = mktIst.ToString("HH:mm:ss", CultureInfo.InvariantCulture)
        };

        _tickCache[symbol] = (DateTime.UtcNow, tick);
        return CloneTick(tick);
    }

    private async Task<HttpResponseMessage?> SendYahooGetAsync(string pathAndQuery, CancellationToken ct)
    {
        var client = _httpClientFactory.CreateClient("MarketData");
        foreach (string host in new[] { "https://query1.finance.yahoo.com", "https://query2.finance.yahoo.com" })
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, host + pathAndQuery);
                req.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
                req.Headers.Add("Accept", "application/json");
                var resp = await client.SendAsync(req, ct);
                if (resp.IsSuccessStatusCode) return resp;
                resp.Dispose();
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "Yahoo host {Host} failed for {Path}", host, pathAndQuery);
            }
        }
        return null;
    }

    private static LiveQuoteTick CloneTick(LiveQuoteTick t) => new()
    {
        Symbol = t.Symbol,
        Price = t.Price,
        Open = t.Open,
        High = t.High,
        Low = t.Low,
        PrevClose = t.PrevClose,
        Change = t.Change,
        ChangePercent = t.ChangePercent,
        Volume = t.Volume,
        BarDate = t.BarDate,
        UnixTimeSeconds = t.UnixTimeSeconds,
        Source = t.Source,
        TimestampIst = t.TimestampIst
    };

    private static string ToKiteInstrumentKey(string sym)
    {
        var (ex, ts) = ZerodhaKiteService.ToKiteExchangeAndSymbol(sym);
        return $"{ex}:{ts}";
    }

    private static string StripSuffix(string sym)
    {
        string s = (sym ?? string.Empty).Trim().ToUpperInvariant();
        if (s.EndsWith(".NS", StringComparison.Ordinal)) return s[..^3];
        if (s.EndsWith(".BO", StringComparison.Ordinal)) return s[..^3];
        return s;
    }

    private static decimal GetDec(JsonElement el, string prop, decimal fallback = 0m)
        => el.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.Number ? p.GetDecimal() : fallback;
}
