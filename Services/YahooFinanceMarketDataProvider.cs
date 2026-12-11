using System.Text.Json;
using IndianStockAnalyzer.Models;

namespace IndianStockAnalyzer.Services;

public class YahooFinanceMarketDataProvider : IMarketDataProvider
{
    private readonly Func<HttpClient> _httpClientAccessor;
    private readonly ILogger<YahooFinanceMarketDataProvider> _logger;
    private readonly SemaphoreSlim _rateLimitGate = new(8);

    public string ProviderName => "Yahoo Finance (NSE/BSE)";

    public YahooFinanceMarketDataProvider(IHttpClientFactory httpClientFactory, ILogger<YahooFinanceMarketDataProvider> logger)
    {
        _httpClientAccessor = () => httpClientFactory.CreateClient("MarketData");
        _logger = logger;
    }

    private YahooFinanceMarketDataProvider(HttpClient httpClient, ILogger<YahooFinanceMarketDataProvider> logger)
    {
        _httpClientAccessor = () => httpClient;
        _logger = logger;
    }

    public static YahooFinanceMarketDataProvider WithHttpClient(HttpClient httpClient, ILogger<YahooFinanceMarketDataProvider> logger)
        => new(httpClient, logger);

    public async Task<MarketChartResult> FetchChartAsync(string symbol, string range, bool includeExtendedData, CancellationToken ct = default)
    {
        string eventsQuery = includeExtendedData ? "&events=div,split" : string.Empty;
        string url = $"https://query1.finance.yahoo.com/v8/finance/chart/{Uri.EscapeDataString(symbol)}?interval=1d&range={Uri.EscapeDataString(range)}{eventsQuery}";
        return await FetchChartFromUrlAsync(symbol, url, includeExtendedData, ct);
    }

    public async Task<MarketChartResult> FetchChartPeriodAsync(string symbol, DateTime period1Utc, DateTime period2Utc, CancellationToken ct = default)
    {
        long p1 = new DateTimeOffset(DateTime.SpecifyKind(period1Utc, DateTimeKind.Utc)).ToUnixTimeSeconds();
        long p2 = new DateTimeOffset(DateTime.SpecifyKind(period2Utc, DateTimeKind.Utc)).ToUnixTimeSeconds();
        if (p2 <= p1) p2 = p1 + 86400;
        string url = $"https://query1.finance.yahoo.com/v8/finance/chart/{Uri.EscapeDataString(symbol)}?interval=1d&period1={p1}&period2={p2}";
        return await FetchChartFromUrlAsync(symbol, url, includeExtendedData: false, ct);
    }

    private async Task<MarketChartResult> FetchChartFromUrlAsync(string symbol, string url, bool includeExtendedData, CancellationToken ct)
    {
        using var doc = await SendWithRetryAsync(url, ct);
        var root = doc.RootElement;
        var chart = root.GetProperty("chart");
        if (chart.TryGetProperty("error", out var errorProp) && errorProp.ValueKind != JsonValueKind.Null)
        {
            throw new InvalidOperationException($"Provider error for {symbol}: {errorProp}");
        }

        var result = chart.GetProperty("result")[0];
        var meta = result.GetProperty("meta");

        decimal currentPrice = GetDecimal(meta, "regularMarketPrice");
        decimal change = 0m;
        decimal changePercent = 0m;
        if (meta.TryGetProperty("regularMarketChangePercent", out var rmcp) && rmcp.ValueKind == JsonValueKind.Number)
        {
            changePercent = rmcp.GetDecimal();
            change = meta.TryGetProperty("regularMarketChange", out var rmc) && rmc.ValueKind == JsonValueKind.Number
                ? rmc.GetDecimal()
                : (meta.TryGetProperty("fulldayChange", out var fdc) && fdc.ValueKind == JsonValueKind.Number ? fdc.GetDecimal() : 0m);
        }

        decimal dayHigh = GetDecimal(meta, "regularMarketDayHigh", currentPrice);
        decimal dayLow = GetDecimal(meta, "regularMarketDayLow", currentPrice);
        long volume = meta.TryGetProperty("regularMarketVolume", out var rmv) && rmv.ValueKind == JsonValueKind.Number ? rmv.GetInt64() : 0L;
        decimal fiftyTwoWeekHigh = GetDecimal(meta, "fiftyTwoWeekHigh", 0m);
        decimal fiftyTwoWeekLow = GetDecimal(meta, "fiftyTwoWeekLow", 0m);

        string companyName = meta.TryGetProperty("longName", out var ln) && ln.ValueKind == JsonValueKind.String
            ? ln.GetString() ?? symbol
            : (meta.TryGetProperty("shortName", out var sn) && sn.ValueKind == JsonValueKind.String ? sn.GetString() ?? symbol : symbol);

        string marketState = meta.TryGetProperty("marketState", out var ms) && ms.ValueKind == JsonValueKind.String
            ? ms.GetString() ?? string.Empty
            : string.Empty;

        DateTime? regularMarketTimeUtc = null;
        if (meta.TryGetProperty("regularMarketTime", out var rmt) && rmt.ValueKind == JsonValueKind.Number)
        {
            regularMarketTimeUtc = DateTimeOffset.FromUnixTimeSeconds(rmt.GetInt64()).UtcDateTime;
        }

        var warnings = new List<string>();
        bool corporateActionsAdjusted = false;
        var quotes = ParseDailyQuotes(result, warnings, ref corporateActionsAdjusted);

        decimal metaPrevClose = GetDecimal(meta, "previousClose", GetDecimal(meta, "chartPreviousClose", 0m));
        decimal regularOpen = GetDecimal(meta, "regularMarketOpen", 0m);

        // Module 1 Fix: Synthesize/overlay live intraday bar whenever regularMarketTime (IST) is newer than or equal to last EOD candle
        if (currentPrice > 0m && quotes.Count > 0)
        {
            DateTime marketIstDate = (regularMarketTimeUtc ?? DateTime.UtcNow).AddHours(5.5).Date;
            var lastQ = quotes[^1];
            decimal synthHigh = Math.Max(currentPrice, dayHigh > 0m ? dayHigh : currentPrice);
            decimal synthLow = dayLow > 0m ? Math.Min(currentPrice, dayLow) : currentPrice;

            if (marketIstDate > lastQ.Date.Date && marketIstDate.DayOfWeek != DayOfWeek.Saturday && marketIstDate.DayOfWeek != DayOfWeek.Sunday)
            {
                decimal openPx = regularOpen > 0m ? regularOpen : (metaPrevClose > 0m ? metaPrevClose : lastQ.Close);
                quotes.Add(new StockQuote
                {
                    Date = marketIstDate,
                    Open = Math.Round(openPx, 2),
                    High = Math.Round(Math.Max(openPx, synthHigh), 2),
                    Low = Math.Round(Math.Min(openPx, synthLow), 2),
                    Close = Math.Round(currentPrice, 2),
                    Volume = volume > 0 ? volume : lastQ.Volume
                });
            }
            else if (marketIstDate == lastQ.Date.Date)
            {
                quotes[^1] = new StockQuote
                {
                    Date = lastQ.Date,
                    Open = lastQ.Open > 0m ? lastQ.Open : (regularOpen > 0m ? regularOpen : currentPrice),
                    High = Math.Round(Math.Max(lastQ.High, synthHigh), 2),
                    Low = Math.Round(lastQ.Low > 0m ? Math.Min(lastQ.Low, synthLow) : synthLow, 2),
                    Close = Math.Round(currentPrice, 2),
                    Volume = volume > lastQ.Volume ? volume : lastQ.Volume
                };
            }
        }

        if (currentPrice == 0m && quotes.Count > 0)
        {
            currentPrice = quotes[^1].Close;
        }

        if (change == 0m && currentPrice > 0m)
        {
            decimal prevClose = metaPrevClose > 0m
                ? metaPrevClose
                : (quotes.Count >= 2 ? quotes[^2].Close : 0m);
            if (prevClose > 0m)
            {
                change = currentPrice - prevClose;
                changePercent = (change / prevClose) * 100m;
            }
        }

        if (fiftyTwoWeekHigh <= 0m && quotes.Count > 0)
        {
            fiftyTwoWeekHigh = quotes.Max(q => q.High);
        }
        if (fiftyTwoWeekLow <= 0m && quotes.Count > 0)
        {
            fiftyTwoWeekLow = quotes.Min(q => q.Low);
        }

        var events = new List<CorporateEventInfo>();
        int splitCount = 0;
        int divCount = 0;
        if (includeExtendedData && result.TryGetProperty("events", out var eventsProp) && eventsProp.ValueKind == JsonValueKind.Object)
        {
            (events, splitCount, divCount) = ParseCorporateEvents(eventsProp);
        }

        var hasMissingCandles = DetectMissingCandles(quotes, warnings);
        var (freshnessStatus, isLiveQuote) = ClassifyFreshness(marketState, regularMarketTimeUtc, isCached: false);

        var quality = new DataQualityInfo
        {
            ProviderName = ProviderName,
            FreshnessStatus = freshnessStatus,
            IsLiveQuote = isLiveQuote,
            IsCached = false,
            QuoteTimestampUtc = regularMarketTimeUtc ?? DateTime.UtcNow,
            LastBarDate = quotes.Count > 0 ? quotes[^1].Date : null,
            CandleCount = quotes.Count,
            HasMissingCandles = hasMissingCandles,
            CorporateActionsAdjusted = corporateActionsAdjusted,
            DetectedSplitsCount = splitCount,
            DetectedDividendsCount = divCount,
            Warnings = warnings
        };

        var intradayQuotes = new List<StockQuote>();
        if (includeExtendedData && !symbol.StartsWith("^"))
        {
            try
            {
                intradayQuotes = await FetchIntradayQuotesAsync(symbol, "60m", "1mo", ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "Intraday 60m quotes unavailable for {Symbol}; using daily fallback for MTF.", symbol);
            }
        }

        return new MarketChartResult
        {
            Symbol = symbol,
            CompanyName = companyName,
            CurrentPrice = Math.Round(currentPrice, 2),
            Change = Math.Round(change, 2),
            ChangePercent = Math.Round(changePercent, 2),
            DayHigh = Math.Round(dayHigh > 0 ? dayHigh : currentPrice, 2),
            DayLow = Math.Round(dayLow > 0 ? dayLow : currentPrice, 2),
            Volume = volume,
            FiftyTwoWeekHigh = Math.Round(fiftyTwoWeekHigh > 0 ? fiftyTwoWeekHigh : currentPrice * 1.15m, 2),
            FiftyTwoWeekLow = Math.Round(fiftyTwoWeekLow > 0 ? fiftyTwoWeekLow : currentPrice * 0.85m, 2),
            DailyQuotes = quotes,
            IntradayQuotes = intradayQuotes,
            Events = events,
            DataQuality = quality
        };
    }

    public async Task<List<StockQuote>> FetchIntradayQuotesAsync(string symbol, string interval = "60m", string range = "1mo", CancellationToken ct = default)
    {
        string url = $"https://query1.finance.yahoo.com/v8/finance/chart/{Uri.EscapeDataString(symbol)}?interval={Uri.EscapeDataString(interval)}&range={Uri.EscapeDataString(range)}";
        using var doc = await SendWithRetryAsync(url, ct, maxAttempts: 2);
        var result = doc.RootElement.GetProperty("chart").GetProperty("result")[0];
        var warnings = new List<string>();
        bool dummy = false;
        return ParseDailyQuotes(result, warnings, ref dummy, adjustForCorporateActions: false);
    }

    private async Task<JsonDocument> SendWithRetryAsync(string url, CancellationToken ct, int maxAttempts = 3)
    {
        Exception? lastException = null;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            await _rateLimitGate.WaitAsync(ct);
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
                request.Headers.Add("Accept", "application/json");

                using var response = await _httpClientAccessor().SendAsync(request, ct);
                if ((int)response.StatusCode == 429 || (int)response.StatusCode >= 500)
                {
                    throw new HttpRequestException($"Transient HTTP {(int)response.StatusCode} from market data provider.");
                }

                response.EnsureSuccessStatusCode();
                var json = await response.Content.ReadAsStringAsync(ct);
                return JsonDocument.Parse(json);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (attempt < maxAttempts)
            {
                lastException = ex;
                await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt), ct);
            }
            catch (Exception ex)
            {
                lastException = ex;
            }
            finally
            {
                _rateLimitGate.Release();
            }
        }

        throw lastException ?? new InvalidOperationException("Failed to fetch market data.");
    }

    private static List<StockQuote> ParseDailyQuotes(JsonElement result, List<string> warnings, ref bool corporateActionsAdjusted, bool adjustForCorporateActions = true)
    {
        var quotes = new List<StockQuote>();
        if (!result.TryGetProperty("timestamp", out var timestampProp) || timestampProp.ValueKind != JsonValueKind.Array)
        {
            warnings.Add("No historical candle timestamps returned by provider.");
            return quotes;
        }

        var timestamps = timestampProp.EnumerateArray().ToList();
        var indicators = result.GetProperty("indicators");
        var quoteIndicators = indicators.GetProperty("quote")[0];

        var opens = quoteIndicators.GetProperty("open").EnumerateArray().ToList();
        var highs = quoteIndicators.GetProperty("high").EnumerateArray().ToList();
        var lows = quoteIndicators.GetProperty("low").EnumerateArray().ToList();
        var closes = quoteIndicators.GetProperty("close").EnumerateArray().ToList();
        var volumes = quoteIndicators.GetProperty("volume").EnumerateArray().ToList();

        List<JsonElement>? adjCloses = null;
        if (adjustForCorporateActions &&
            indicators.TryGetProperty("adjclose", out var adjArr) &&
            adjArr.ValueKind == JsonValueKind.Array &&
            adjArr.GetArrayLength() > 0 &&
            adjArr[0].TryGetProperty("adjclose", out var adjValues))
        {
            adjCloses = adjValues.EnumerateArray().ToList();
        }

        int skippedNullBars = 0;
        for (int i = 0; i < timestamps.Count; i++)
        {
            if (i >= closes.Count || closes[i].ValueKind != JsonValueKind.Number)
            {
                skippedNullBars++;
                continue;
            }

            long unixSec = timestamps[i].GetInt64();
            var dt = DateTimeOffset.FromUnixTimeSeconds(unixSec).ToOffset(TimeSpan.FromHours(5.5)).DateTime;

            decimal rawClose = closes[i].GetDecimal();
            if (rawClose <= 0m)
            {
                skippedNullBars++;
                continue;
            }

            decimal open = i < opens.Count && opens[i].ValueKind == JsonValueKind.Number ? opens[i].GetDecimal() : rawClose;
            decimal high = i < highs.Count && highs[i].ValueKind == JsonValueKind.Number ? highs[i].GetDecimal() : rawClose;
            decimal low = i < lows.Count && lows[i].ValueKind == JsonValueKind.Number ? lows[i].GetDecimal() : rawClose;
            long vol = i < volumes.Count && volumes[i].ValueKind == JsonValueKind.Number ? volumes[i].GetInt64() : 0L;

            decimal? adjClose = null;
            decimal adjFactor = 1.0m;
            if (adjCloses != null && i < adjCloses.Count && adjCloses[i].ValueKind == JsonValueKind.Number)
            {
                decimal candidateAdj = adjCloses[i].GetDecimal();
                if (candidateAdj > 0m)
                {
                    adjClose = Math.Round(candidateAdj, 2);
                    decimal ratio = candidateAdj / rawClose;
                    if (Math.Abs(ratio - 1.0m) > 0.002m && ratio > 0.01m && ratio < 100m)
                    {
                        adjFactor = ratio;
                        corporateActionsAdjusted = true;
                    }
                }
            }

            decimal normOpen = Math.Round(open * adjFactor, 2);
            decimal normHigh = Math.Round(high * adjFactor, 2);
            decimal normLow = Math.Round(low * adjFactor, 2);
            decimal normClose = Math.Round(rawClose * adjFactor, 2);

            // Enforce OHLC consistency after rounding
            normHigh = Math.Max(normHigh, Math.Max(normOpen, normClose));
            normLow = Math.Min(normLow, Math.Min(normOpen, normClose));

            quotes.Add(new StockQuote
            {
                Date = dt,
                Open = normOpen,
                High = normHigh,
                Low = normLow,
                Close = normClose,
                Volume = Math.Max(0L, vol),
                AdjustedClose = adjClose
            });
        }

        if (skippedNullBars > 3)
        {
            warnings.Add($"Skipped {skippedNullBars} incomplete/null candle bars from source.");
        }

        return quotes;
    }

    private static (List<CorporateEventInfo> Events, int SplitsCount, int DividendsCount) ParseCorporateEvents(JsonElement eventsProp)
    {
        var list = new List<CorporateEventInfo>();
        int splitsCount = 0;
        int dividendsCount = 0;

        if (eventsProp.TryGetProperty("splits", out var splits) && splits.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in splits.EnumerateObject())
            {
                splitsCount++;
                var val = prop.Value;
                long ts = val.TryGetProperty("date", out var d) && d.ValueKind == JsonValueKind.Number ? d.GetInt64() : 0;
                string ratio = val.TryGetProperty("splitRatio", out var sr) && sr.ValueKind == JsonValueKind.String ? sr.GetString() ?? "Split" : "Split";
                var dt = DateTimeOffset.FromUnixTimeSeconds(ts).ToOffset(TimeSpan.FromHours(5.5)).DateTime;
                list.Add(new CorporateEventInfo
                {
                    EventType = "Split",
                    Title = $"Stock Split ({ratio})",
                    Date = dt,
                    IsUpcoming = dt.Date >= DateTime.UtcNow.AddHours(5.5).Date,
                    Details = $"Historical prices adjusted for {ratio} split."
                });
            }
        }

        if (eventsProp.TryGetProperty("dividends", out var dividends) && dividends.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in dividends.EnumerateObject())
            {
                dividendsCount++;
                var val = prop.Value;
                long ts = val.TryGetProperty("date", out var d) && d.ValueKind == JsonValueKind.Number ? d.GetInt64() : 0;
                decimal amt = val.TryGetProperty("amount", out var a) && a.ValueKind == JsonValueKind.Number ? a.GetDecimal() : 0m;
                var dt = DateTimeOffset.FromUnixTimeSeconds(ts).ToOffset(TimeSpan.FromHours(5.5)).DateTime;
                list.Add(new CorporateEventInfo
                {
                    EventType = "Dividend",
                    Title = $"Dividend ₹{amt:N2}/share",
                    Date = dt,
                    IsUpcoming = dt.Date >= DateTime.UtcNow.AddHours(5.5).Date,
                    Details = $"Ex-date cash dividend of ₹{amt:N2}."
                });
            }
        }

        return (list.OrderByDescending(e => e.Date).Take(8).ToList(), splitsCount, dividendsCount);
    }

    private static bool DetectMissingCandles(List<StockQuote> quotes, List<string> warnings)
    {
        if (quotes.Count < 10)
        {
            warnings.Add("Insufficient historical candles (< 10 bars) for reliable indicators.");
            return true;
        }

        int longGaps = 0;
        for (int i = 1; i < quotes.Count; i++)
        {
            var gapDays = (quotes[i].Date.Date - quotes[i - 1].Date.Date).TotalDays;
            if (gapDays > 5)
            {
                longGaps++;
            }
        }

        if (longGaps > 2)
        {
            warnings.Add($"Detected {longGaps} multi-day gaps (>5 calendar days) in OHLCV series.");
            return true;
        }

        return false;
    }

    public static (string FreshnessStatus, bool IsLiveQuote) ClassifyFreshness(string marketState, DateTime? regularMarketTimeUtc, bool isCached)
    {
        var istNow = GetIstNow();
        bool isWeekday = istNow.DayOfWeek >= DayOfWeek.Monday && istNow.DayOfWeek <= DayOfWeek.Friday;
        bool isMarketHours = isWeekday && istNow.TimeOfDay >= new TimeSpan(9, 15, 0) && istNow.TimeOfDay <= new TimeSpan(15, 30, 0);

        if (isCached)
        {
            // Never display a cached quote as Live!
            return (isMarketHours ? "Delayed" : "EndOfDay", false);
        }

        bool isFreshQuote = regularMarketTimeUtc.HasValue && (DateTime.UtcNow - regularMarketTimeUtc.Value) <= TimeSpan.FromMinutes(5);
        if (isMarketHours && (string.IsNullOrWhiteSpace(marketState) || string.Equals(marketState, "REGULAR", StringComparison.OrdinalIgnoreCase)) && isFreshQuote)
        {
            return ("Live", true);
        }

        if (isMarketHours)
        {
            return ("Delayed", false);
        }

        return ("EndOfDay", false);
    }

    public static DateTime GetIstNow()
    {
        try
        {
            var ist = TimeZoneInfo.FindSystemTimeZoneById("India Standard Time");
            return TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, ist);
        }
        catch
        {
            return DateTime.UtcNow.AddHours(5.5);
        }
    }

    private static decimal GetDecimal(JsonElement element, string propertyName, decimal defaultValue = 0m)
    {
        return element.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.Number
            ? prop.GetDecimal()
            : defaultValue;
    }
}
