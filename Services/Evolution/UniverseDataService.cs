using System.Collections.Concurrent;
using System.Text.Json;
using IndianStockAnalyzer.Models;

namespace IndianStockAnalyzer.Services.Evolution;

public sealed class ValidatedStockHistory
{
    public StockMetadata Metadata { get; init; } = new();
    public List<StockQuote> Quotes { get; init; } = new();
    public StockDataReadinessItem Readiness { get; init; } = new();
}

public sealed class UniverseHistoricalDataset
{
    public UniverseDataReadinessReport ReadinessReport { get; init; } = new();
    public List<StockQuote> BenchmarkNifty50Quotes { get; init; } = new();
    public List<StockQuote> BenchmarkNifty500Quotes { get; init; } = new();
    public List<StockQuote> IndiaVixQuotes { get; init; } = new();
    public Dictionary<string, ValidatedStockHistory> Stocks { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

public interface IUniverseDataService
{
    List<StockMetadata> GetUniverseConstituents();
    Task<UniverseHistoricalDataset> LoadAndValidateUniverseAsync(
        string range,
        Action<int, int, string>? onProgress = null,
        CancellationToken ct = default);
}

/// <summary>
/// Loads and validates full historical OHLCV data for all Nifty 500 constituents plus ^NSEI and ^INDIAVIX.
/// Uses a local disk OHLCV cache (TTL 12 hours) to avoid overwhelming Yahoo Finance on restarts,
/// while never replacing failed symbols with synthetic data.
/// </summary>
public class UniverseDataService : IUniverseDataService
{
    private readonly IMarketDataProvider _marketDataProvider;
    private readonly IHistoricalDataValidationService _validationService;
    private readonly ILocalHistoricalDataStore? _localStore;
    private readonly ILogger<UniverseDataService> _logger;
    private readonly List<StockMetadata> _constituents;
    private readonly string _cacheDirectory;
    private readonly SemaphoreSlim _fetchGate = new(8);
    private static readonly TimeSpan DiskCacheTtl = TimeSpan.FromHours(12);

    private sealed class CachedSymbolRecord
    {
        public DateTime FetchedAtUtc { get; set; }
        public string Range { get; set; } = "5y";
        public bool CorporateActionsAdjusted { get; set; }
        public List<StockQuote> Quotes { get; set; } = new();
    }

    public UniverseDataService(
        IMarketDataProvider marketDataProvider,
        IHistoricalDataValidationService validationService,
        IHostEnvironment environment,
        ILogger<UniverseDataService> logger,
        ILocalHistoricalDataStore? localStore = null)
    {
        _marketDataProvider = marketDataProvider;
        _validationService = validationService;
        _localStore = localStore;
        _logger = logger;
        _constituents = StockDataService.LoadStockUniverse(environment.ContentRootPath);
        _cacheDirectory = Path.Combine(environment.ContentRootPath, "data", "ohlcv_cache");
        Directory.CreateDirectory(_cacheDirectory);
    }

    public List<StockMetadata> GetUniverseConstituents() => _constituents;

    public async Task<UniverseHistoricalDataset> LoadAndValidateUniverseAsync(
        string range,
        Action<int, int, string>? onProgress = null,
        CancellationToken ct = default)
    {
        range = string.IsNullOrWhiteSpace(range)
            ? (_localStore?.HasLocal1999Archive == true ? "max" : "5y")
            : range.Trim().ToLowerInvariant();

        if (_localStore != null)
        {
            await _localStore.EnsureSeededAsync(ct);
        }

        var benchmarkTask = FetchSymbolWithDiskCacheAsync("^NSEI", range, ct);
        var nifty500BenchTask = FetchSymbolWithDiskCacheAsync("^CRSLDX", range, ct);
        var vixTask = FetchSymbolWithDiskCacheAsync("^INDIAVIX", range, ct);

        var validatedStocks = new ConcurrentDictionary<string, ValidatedStockHistory>(StringComparer.OrdinalIgnoreCase);
        var readinessItems = new ConcurrentBag<StockDataReadinessItem>();
        int processed = 0;
        int total = _constituents.Count;

        await Parallel.ForEachAsync(
            _constituents,
            new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct },
            async (meta, token) =>
            {
                try
                {
                    var (quotes, adj, failed, err) = await FetchSymbolWithDiskCacheAsync(meta.Symbol, range, token);
                    var (cleanQuotes, readiness) = _validationService.ValidateStockHistory(meta, quotes, adj, failed, err);
                    readinessItems.Add(readiness);
                    validatedStocks[meta.Symbol] = new ValidatedStockHistory
                    {
                        Metadata = meta,
                        Quotes = cleanQuotes,
                        Readiness = readiness
                    };
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Validation failure for {Symbol}", meta.Symbol);
                    var (_, readiness) = _validationService.ValidateStockHistory(meta, null, false, true, ex.Message);
                    readinessItems.Add(readiness);
                    validatedStocks[meta.Symbol] = new ValidatedStockHistory
                    {
                        Metadata = meta,
                        Quotes = new List<StockQuote>(),
                        Readiness = readiness
                    };
                }
                finally
                {
                    int done = Interlocked.Increment(ref processed);
                    if (done % 25 == 0 || done == total)
                    {
                        onProgress?.Invoke(done, total, $"Validated {done}/{total} Nifty 500 histories ({range}, local-first)");
                    }
                }
            });

        var (benchQuotes, _, _, _) = await benchmarkTask;
        var (n500BenchQuotes, _, _, _) = await nifty500BenchTask;
        var (vixQuotes, _, _, _) = await vixTask;

        // If ^NSEI or ^CRSLDX doesn't cover the full 1999 span, synthesize an equal-weight Nifty 500 benchmark from the stocks themselves (Section 3)
        var effectiveNifty500 = (n500BenchQuotes != null && n500BenchQuotes.Count >= 500)
            ? n500BenchQuotes
            : BuildEqualWeightBenchmark(validatedStocks.Values);
        var effectiveNifty50 = (benchQuotes != null && benchQuotes.Count >= 250)
            ? benchQuotes
            : effectiveNifty500;

        var report = _validationService.BuildUniverseReadinessReport(readinessItems, _constituents.Count);
        return new UniverseHistoricalDataset
        {
            ReadinessReport = report,
            BenchmarkNifty50Quotes = effectiveNifty50,
            BenchmarkNifty500Quotes = effectiveNifty500,
            IndiaVixQuotes = vixQuotes ?? new List<StockQuote>(),
            Stocks = new Dictionary<string, ValidatedStockHistory>(validatedStocks, StringComparer.OrdinalIgnoreCase)
        };
    }

    private static List<StockQuote> BuildEqualWeightBenchmark(IEnumerable<ValidatedStockHistory> stocks)
    {
        var returnsByDate = new SortedDictionary<DateTime, (double SumRet, int Count)>();
        foreach (var s in stocks)
        {
            var q = s.Quotes;
            for (int i = 1; i < q.Count; i++)
            {
                if (q[i - 1].Close <= 0m || q[i].Close <= 0m) continue;
                double ret = (double)((q[i].Close - q[i - 1].Close) / q[i - 1].Close);
                if (Math.Abs(ret) > 0.35) continue; // ignore extreme outlier bar in benchmark synthesis
                var dt = q[i].Date.Date;
                if (returnsByDate.TryGetValue(dt, out var cur))
                    returnsByDate[dt] = (cur.SumRet + ret, cur.Count + 1);
                else
                    returnsByDate[dt] = (ret, 1);
            }
        }

        var result = new List<StockQuote>(returnsByDate.Count);
        double level = 1000.0;
        foreach (var (dt, agg) in returnsByDate)
        {
            if (agg.Count < 10) continue;
            double avgRet = agg.SumRet / agg.Count;
            double open = level;
            level = Math.Max(1.0, level * (1.0 + avgRet));
            decimal o = (decimal)Math.Round(open, 2);
            decimal c = (decimal)Math.Round(level, 2);
            result.Add(new StockQuote
            {
                Date = dt,
                Open = o,
                High = Math.Max(o, c),
                Low = Math.Min(o, c),
                Close = c,
                Volume = agg.Count
            });
        }
        return result;
    }

    private async Task<(List<StockQuote>? Quotes, bool Adjusted, bool Failed, string? Error)> FetchSymbolWithDiskCacheAsync(
        string symbol,
        string range,
        CancellationToken ct)
    {
        // Primary path: local-first 1999-present warehouse with incremental Yahoo delta sync ONLY for missing tail bars
        if (_localStore != null)
        {
            try
            {
                var (localQuotes, adj, _, _) = await _localStore.GetOrSyncHistoryAsync(symbol, range, forceDeltaSync: false, ct);
                if (localQuotes.Count > 0)
                {
                    return (localQuotes, adj, false, null);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "LocalHistoricalDataStore fallback triggered for {Symbol}", symbol);
            }
        }

        string safeFile = $"{symbol.Replace("^", "IDX_").Replace(".", "_")}_{range}.json";
        string cachePath = Path.Combine(_cacheDirectory, safeFile);

        if (File.Exists(cachePath))
        {
            try
            {
                var json = await File.ReadAllTextAsync(cachePath, ct);
                var cached = JsonSerializer.Deserialize<CachedSymbolRecord>(json);
                if (cached != null &&
                    string.Equals(cached.Range, range, StringComparison.OrdinalIgnoreCase) &&
                    (DateTime.UtcNow - cached.FetchedAtUtc) < DiskCacheTtl &&
                    cached.Quotes.Count > 0)
                {
                    return (cached.Quotes, cached.CorporateActionsAdjusted, false, null);
                }
            }
            catch
            {
                // Corrupt cache file; fall through to live fetch
            }
        }

        await _fetchGate.WaitAsync(ct);
        try
        {
            var chart = await _marketDataProvider.FetchChartAsync(symbol, range, includeExtendedData: false, ct);
            var record = new CachedSymbolRecord
            {
                FetchedAtUtc = DateTime.UtcNow,
                Range = range,
                CorporateActionsAdjusted = chart.DataQuality.CorporateActionsAdjusted,
                Quotes = chart.DailyQuotes
            };

            try
            {
                var serialized = JsonSerializer.Serialize(record);
                await File.WriteAllTextAsync(cachePath, serialized, ct);
            }
            catch (Exception ioEx)
            {
                _logger.LogDebug(ioEx, "Could not write OHLCV cache for {Symbol}", symbol);
            }

            return (chart.DailyQuotes, chart.DataQuality.CorporateActionsAdjusted, false, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Never replace real historical data with synthetic data!
            return (null, false, true, ex.Message);
        }
        finally
        {
            _fetchGate.Release();
        }
    }
}
