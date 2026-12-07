using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using IndianStockAnalyzer.Models;

namespace IndianStockAnalyzer.Services;

public sealed class IntradayWarehouseManifest
{
    public DateTime LastUpdatedUtc { get; set; } = DateTime.UtcNow;
    public string LastReconciledIstDate { get; set; } = string.Empty;
    public int TotalSymbols5m { get; set; }
    public long TotalBars5m { get; set; }
    public int TotalSymbols15m { get; set; }
    public long TotalBars15m { get; set; }
    public int NewBarsAppendedLastRun5m { get; set; }
    public int NewBarsAppendedLastRun15m { get; set; }
    public int FailedSymbolsLastRun { get; set; }
    public DateTime? EarliestTimestampIst { get; set; }
    public DateTime? LatestTimestampIst { get; set; }
    public string Notes { get; set; } = string.Empty;
}

public interface IIntradayHistoricalDataStore
{
    IntradayWarehouseManifest GetManifest();
    List<StockQuote> ReadIntradayHistory(string symbol, string interval, DateTime? fromIst = null);
    Task<(int TotalBars, int NewBarsAppended)> SyncSymbolIntervalAsync(
        string symbol,
        string interval,
        CancellationToken ct = default);
    Task<IntradayWarehouseManifest> SyncUniverseIntradayAsync(
        IEnumerable<string> symbols,
        string[]? intervals = null,
        Action<int, int, string>? onProgress = null,
        CancellationToken ct = default);
}

/// <summary>
/// Permanent, incrementally growing local 5-minute & 15-minute OHLCV dataset builder under
/// data/historical/intraday/{5m,15m}/*.csv.
/// Yahoo Finance normally expires free 5m/15m bars after ~60 days; by reconciling and deduplicating
/// chronologically after market close each day, this store builds a permanent multi-year intraday archive.
/// </summary>
public class IntradayHistoricalDataStore : IIntradayHistoricalDataStore
{
    private const string TimestampFormat = "yyyy-MM-dd HH:mm:ss";

    private readonly IMarketDataProvider _marketDataProvider;
    private readonly ILogger<IntradayHistoricalDataStore> _logger;
    private readonly string _intradayRootDir;
    private readonly string _manifestPath;
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _fileLocks = new(StringComparer.OrdinalIgnoreCase);
    private IntradayWarehouseManifest _manifest = new();

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public IntradayHistoricalDataStore(
        IMarketDataProvider marketDataProvider,
        IHostEnvironment environment,
        ILogger<IntradayHistoricalDataStore> logger)
    {
        _marketDataProvider = marketDataProvider;
        _logger = logger;
        _intradayRootDir = Path.Combine(environment.ContentRootPath, "data", "historical", "intraday");
        Directory.CreateDirectory(Path.Combine(_intradayRootDir, "5m"));
        Directory.CreateDirectory(Path.Combine(_intradayRootDir, "15m"));
        _manifestPath = Path.Combine(_intradayRootDir, "manifest.json");
        TryLoadManifest();
    }

    public IntradayWarehouseManifest GetManifest() => _manifest;

    public List<StockQuote> ReadIntradayHistory(string symbol, string interval, DateTime? fromIst = null)
    {
        string normInterval = NormalizeInterval(interval);
        string path = GetSymbolFilePath(symbol, normInterval);
        if (!File.Exists(path)) return new List<StockQuote>();

        var rows = ReadCsvInternal(path);
        if (fromIst.HasValue)
            return rows.Where(q => q.Date >= fromIst.Value).ToList();
        return rows;
    }

    public async Task<(int TotalBars, int NewBarsAppended)> SyncSymbolIntervalAsync(
        string symbol,
        string interval,
        CancellationToken ct = default)
    {
        string normSymbol = NormalizeSymbol(symbol);
        string normInterval = NormalizeInterval(interval);
        string path = GetSymbolFilePath(normSymbol, normInterval);
        var fileGate = _fileLocks.GetOrAdd($"{normInterval}:{normSymbol}", _ => new SemaphoreSlim(1, 1));

        await fileGate.WaitAsync(ct);
        try
        {
            var existing = File.Exists(path) ? ReadCsvInternal(path) : new List<StockQuote>();
            string range = ChooseFetchRange(existing);

            var fetched = await _marketDataProvider.FetchIntradayQuotesAsync(normSymbol, normInterval, range, ct);
            if (fetched == null || fetched.Count == 0)
            {
                return (existing.Count, 0);
            }

            var merged = new SortedDictionary<DateTime, StockQuote>();
            foreach (var q in existing)
            {
                if (IsValidQuote(q))
                    merged[TruncateToSecond(q.Date)] = q;
            }

            int prevCount = merged.Count;
            foreach (var q in fetched)
            {
                if (!IsValidQuote(q)) continue;
                var ts = TruncateToSecond(q.Date);
                merged[ts] = new StockQuote
                {
                    Date = ts,
                    Open = Math.Round(q.Open, 2),
                    High = Math.Round(Math.Max(q.High, Math.Max(q.Open, q.Close)), 2),
                    Low = Math.Round(Math.Min(q.Low, Math.Min(q.Open, q.Close)), 2),
                    Close = Math.Round(q.Close, 2),
                    Volume = Math.Max(0L, q.Volume)
                };
            }

            int newBars = Math.Max(0, merged.Count - prevCount);
            if (newBars > 0 || existing.Count == 0 || fetched.Count > 0)
            {
                await WriteCsvAtomicAsync(path, merged.Values, ct);
            }

            return (merged.Count, newBars);
        }
        finally
        {
            fileGate.Release();
        }
    }

    public async Task<IntradayWarehouseManifest> SyncUniverseIntradayAsync(
        IEnumerable<string> symbols,
        string[]? intervals = null,
        Action<int, int, string>? onProgress = null,
        CancellationToken ct = default)
    {
        await _syncLock.WaitAsync(ct);
        try
        {
            var targetIntervals = (intervals == null || intervals.Length == 0)
                ? new[] { "5m", "15m" }
                : intervals.Select(NormalizeInterval).Distinct().ToArray();

            var symbolList = symbols
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(NormalizeSymbol)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            int totalJobs = symbolList.Count * targetIntervals.Length;
            int doneJobs = 0;
            int new5m = 0;
            int new15m = 0;
            int failed = 0;

            using var gate = new SemaphoreSlim(4, 4);
            var tasks = new List<Task>(totalJobs);

            foreach (var interval in targetIntervals)
            {
                foreach (var sym in symbolList)
                {
                    tasks.Add(Task.Run(async () =>
                    {
                        await gate.WaitAsync(ct);
                        try
                        {
                            var (_, added) = await SyncSymbolIntervalAsync(sym, interval, ct);
                            if (interval == "5m") Interlocked.Add(ref new5m, added);
                            else if (interval == "15m") Interlocked.Add(ref new15m, added);
                            // Gentle pacing so Yahoo Finance never rate-limits the user's IP
                            await Task.Delay(55, ct);
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            Interlocked.Increment(ref failed);
                            _logger.LogDebug(ex, "Intraday {Interval} sync skipped for {Symbol}", interval, sym);
                        }
                        finally
                        {
                            int cur = Interlocked.Increment(ref doneJobs);
                            if (cur % 25 == 0 || cur == totalJobs)
                            {
                                onProgress?.Invoke(cur, totalJobs,
                                    $"Intraday 5m/15m sync {cur}/{totalJobs} (+{new5m:N0} 5m, +{new15m:N0} 15m bars)");
                            }
                            gate.Release();
                        }
                    }, ct));
                }
            }

            await Task.WhenAll(tasks);

            var manifest = RebuildManifest(new5m, new15m, failed);
            _manifest = manifest;
            try
            {
                await File.WriteAllTextAsync(_manifestPath, JsonSerializer.Serialize(manifest, JsonOpts), ct);
            }
            catch (Exception ioEx)
            {
                _logger.LogDebug(ioEx, "Could not persist intraday manifest.json");
            }

            return manifest;
        }
        finally
        {
            _syncLock.Release();
        }
    }

    private IntradayWarehouseManifest RebuildManifest(int new5m, int new15m, int failed)
    {
        var (sym5, bars5, min5, max5) = ScanIntervalDirectory("5m");
        var (sym15, bars15, min15, max15) = ScanIntervalDirectory("15m");

        DateTime? earliest = min5.HasValue && min15.HasValue ? (min5 < min15 ? min5 : min15) : (min5 ?? min15);
        DateTime? latest = max5.HasValue && max15.HasValue ? (max5 > max15 ? max5 : max15) : (max5 ?? max15);
        var istNow = YahooFinanceMarketDataProvider.GetIstNow();

        return new IntradayWarehouseManifest
        {
            LastUpdatedUtc = DateTime.UtcNow,
            LastReconciledIstDate = latest?.ToString("yyyy-MM-dd") ?? istNow.ToString("yyyy-MM-dd"),
            TotalSymbols5m = sym5,
            TotalBars5m = bars5,
            TotalSymbols15m = sym15,
            TotalBars15m = bars15,
            NewBarsAppendedLastRun5m = new5m,
            NewBarsAppendedLastRun15m = new15m,
            FailedSymbolsLastRun = failed,
            EarliestTimestampIst = earliest,
            LatestTimestampIst = latest,
            Notes = $"Local permanent intraday archive: {sym5} symbols (5m: {bars5:N0} bars), {sym15} symbols (15m: {bars15:N0} bars)."
        };
    }

    private (int Symbols, long Bars, DateTime? Earliest, DateTime? Latest) ScanIntervalDirectory(string interval)
    {
        string dir = Path.Combine(_intradayRootDir, interval);
        if (!Directory.Exists(dir)) return (0, 0, null, null);

        int symCount = 0;
        long totalBars = 0;
        DateTime? earliest = null;
        DateTime? latest = null;

        foreach (var file in Directory.GetFiles(dir, "*.csv"))
        {
            string? firstData = null;
            string? lastData = null;
            long lineBars = 0;

            foreach (var line in File.ReadLines(file))
            {
                if (string.IsNullOrWhiteSpace(line) || line.StartsWith("DateTimeIST", StringComparison.OrdinalIgnoreCase))
                    continue;
                firstData ??= line;
                lastData = line;
                lineBars++;
            }

            if (lineBars == 0) continue;
            symCount++;
            totalBars += lineBars;

            if (TryParseTimestampPrefix(firstData, out var dtFirst) && (!earliest.HasValue || dtFirst < earliest.Value))
                earliest = dtFirst;
            if (TryParseTimestampPrefix(lastData, out var dtLast) && (!latest.HasValue || dtLast > latest.Value))
                latest = dtLast;
        }

        return (symCount, totalBars, earliest, latest);
    }

    private static string ChooseFetchRange(List<StockQuote> existing)
    {
        if (existing.Count == 0)
        {
            // Initial seed: Yahoo serves up to 60 days of free 5m & 15m candles
            return "60d";
        }

        var istNow = YahooFinanceMarketDataProvider.GetIstNow();
        double gapDays = (istNow - existing[^1].Date).TotalDays;
        if (gapDays <= 4.5) return "5d";
        if (gapDays <= 25.0) return "1mo";
        return "60d";
    }

    private string GetSymbolFilePath(string symbol, string interval)
    {
        string safe = NormalizeSymbol(symbol)
            .Replace("^", "IDX_")
            .Replace(".", "_")
            .Replace("/", "_")
            .Replace("\\", "_")
            .Replace(":", "_");
        return Path.Combine(_intradayRootDir, interval, $"{safe}.csv");
    }

    private static string NormalizeSymbol(string symbol) => symbol.Trim().ToUpperInvariant();

    private static string NormalizeInterval(string interval)
    {
        string lower = (interval ?? "5m").Trim().ToLowerInvariant();
        return lower is "5m" or "15m" or "60m" ? lower : "5m";
    }

    private static DateTime TruncateToSecond(DateTime dt)
        => new(dt.Year, dt.Month, dt.Day, dt.Hour, dt.Minute, dt.Second, DateTimeKind.Unspecified);

    private static bool IsValidQuote(StockQuote q)
        => q != null && q.Date.Year >= 1999 && q.Close > 0m && q.High >= q.Low;

    private static List<StockQuote> ReadCsvInternal(string path)
    {
        var list = new List<StockQuote>();
        foreach (var line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith("DateTimeIST", StringComparison.OrdinalIgnoreCase))
                continue;
            var p = line.Split(',');
            if (p.Length < 6) continue;
            if (!DateTime.TryParseExact(p[0], TimestampFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
                continue;
            if (!decimal.TryParse(p[1], CultureInfo.InvariantCulture, out var o)) continue;
            if (!decimal.TryParse(p[2], CultureInfo.InvariantCulture, out var h)) continue;
            if (!decimal.TryParse(p[3], CultureInfo.InvariantCulture, out var l)) continue;
            if (!decimal.TryParse(p[4], CultureInfo.InvariantCulture, out var c)) continue;
            long.TryParse(p[5], CultureInfo.InvariantCulture, out var v);
            list.Add(new StockQuote { Date = dt, Open = o, High = h, Low = l, Close = c, Volume = Math.Max(0L, v) });
        }
        return list;
    }

    private static async Task WriteCsvAtomicAsync(string path, IEnumerable<StockQuote> quotes, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var sb = new StringBuilder(4096);
        sb.AppendLine("DateTimeIST,Open,High,Low,Close,Volume");
        foreach (var q in quotes)
        {
            sb.Append(q.Date.ToString(TimestampFormat, CultureInfo.InvariantCulture)).Append(',')
              .Append(q.Open.ToString("0.00", CultureInfo.InvariantCulture)).Append(',')
              .Append(q.High.ToString("0.00", CultureInfo.InvariantCulture)).Append(',')
              .Append(q.Low.ToString("0.00", CultureInfo.InvariantCulture)).Append(',')
              .Append(q.Close.ToString("0.00", CultureInfo.InvariantCulture)).Append(',')
              .Append(q.Volume.ToString(CultureInfo.InvariantCulture)).AppendLine();
        }

        string tmpPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(tmpPath, sb.ToString(), ct);
            File.Move(tmpPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmpPath))
            {
                try { File.Delete(tmpPath); } catch { }
            }
        }
    }

    private static bool TryParseTimestampPrefix(string? line, out DateTime dt)
    {
        dt = default;
        if (string.IsNullOrWhiteSpace(line)) return false;
        int comma = line.IndexOf(',');
        if (comma <= 0) return false;
        return DateTime.TryParseExact(line[..comma], TimestampFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out dt);
    }

    private void TryLoadManifest()
    {
        try
        {
            if (File.Exists(_manifestPath))
            {
                var loaded = JsonSerializer.Deserialize<IntradayWarehouseManifest>(File.ReadAllText(_manifestPath));
                if (loaded != null) _manifest = loaded;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not load intraday manifest.json");
        }
    }
}
