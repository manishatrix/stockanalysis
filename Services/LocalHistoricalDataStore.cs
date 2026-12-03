using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using IndianStockAnalyzer.Models;

namespace IndianStockAnalyzer.Services;

public sealed class HistoricalDatasetManifest
{
    public DateTime LastUpdatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? LastDeltaSyncUtc { get; set; }
    public string SourceArchivePath { get; set; } = "data/historical/nifty500_1999_2026.csv";
    public int TotalStoredSymbols { get; set; }
    public int Nifty500CoveredSymbols { get; set; }
    public int ExtraHistoricalSymbols { get; set; }
    public DateTime? EarliestBarDate { get; set; }
    public DateTime? LatestBarDate { get; set; }
    public long TotalBarsStored { get; set; }
    public int InvalidRowsDropped { get; set; }
    public int SplitGlitchesRepaired { get; set; }
    public int SymbolsStitchedWithYahoo { get; set; }
    public int DeltaBarsAppendedLastSync { get; set; }
    public List<string> AuditNotes { get; set; } = new();
}

public interface ILocalHistoricalDataStore
{
    bool HasLocal1999Archive { get; }
    Task<HistoricalDatasetManifest> EnsureSeededAsync(CancellationToken ct = default);
    Task<HistoricalDatasetManifest> GetManifestAsync(CancellationToken ct = default);
    Task<(List<StockQuote> Quotes, bool CorporateActionsAdjusted, bool FromLocalStore, int DeltaBarsFetched)> GetOrSyncHistoryAsync(
        string symbol,
        string range,
        bool forceDeltaSync = false,
        CancellationToken ct = default);
    Task<HistoricalDatasetManifest> SyncUniverseIncrementalAsync(
        IEnumerable<string> symbols,
        bool forceDeltaSync = false,
        Action<int, int, string>? onProgress = null,
        CancellationToken ct = default);
}

/// <summary>
/// Local-first historical OHLCV data warehouse stored under data/historical/symbols/*.csv.
/// Seeds once from data/historical/nifty500_1999_2026.csv + data/ohlcv_cache/*_5y.json with
/// overlap split/dividend back-adjustment and pre-2010 split-glitch repair. On subsequent runs,
/// fetches ONLY missing trailing bars from Yahoo Finance (period1/period2 delta sync) so the
/// 1999-to-present Nifty 500 dataset stays permanently up-to-date without redundant multi-year queries.
/// </summary>
public class LocalHistoricalDataStore : ILocalHistoricalDataStore
{
    private readonly IMarketDataProvider _marketDataProvider;
    private readonly ILogger<LocalHistoricalDataStore> _logger;
    private readonly string _contentRoot;
    private readonly string _historicalDir;
    private readonly string _symbolsDir;
    private readonly string _archiveCsvPath;
    private readonly string _manifestPath;
    private readonly string _legacyCacheDir;

    private readonly SemaphoreSlim _seedLock = new(1, 1);
    private readonly SemaphoreSlim _deltaFetchGate = new(8);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _symbolLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _lastCheckedUtc = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _seededInProcess;

    private static readonly TimeSpan DeltaRecheckTtl = TimeSpan.FromHours(4);

    // Known NSE ticker renames between legacy 1999-2026 archive and current nifty500.csv
    private static readonly Dictionary<string, string> TickerRenameMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["LTIM"] = "LTM",
        ["ICICIPRULI"] = "ICICILIFE"
    };

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public bool HasLocal1999Archive => File.Exists(_archiveCsvPath) || (Directory.Exists(_symbolsDir) && Directory.EnumerateFiles(_symbolsDir, "*.csv").Any());

    public LocalHistoricalDataStore(
        IMarketDataProvider marketDataProvider,
        IHostEnvironment environment,
        ILogger<LocalHistoricalDataStore> logger)
    {
        _marketDataProvider = marketDataProvider;
        _logger = logger;
        _contentRoot = environment.ContentRootPath;
        _historicalDir = Path.Combine(_contentRoot, "data", "historical");
        _symbolsDir = Path.Combine(_historicalDir, "symbols");
        _archiveCsvPath = Path.Combine(_historicalDir, "nifty500_1999_2026.csv");
        _manifestPath = Path.Combine(_historicalDir, "dataset_manifest.json");
        _legacyCacheDir = Path.Combine(_contentRoot, "data", "ohlcv_cache");
        Directory.CreateDirectory(_symbolsDir);
    }

    public async Task<HistoricalDatasetManifest> GetManifestAsync(CancellationToken ct = default)
    {
        if (File.Exists(_manifestPath))
        {
            try
            {
                var json = await File.ReadAllTextAsync(_manifestPath, ct);
                var m = JsonSerializer.Deserialize<HistoricalDatasetManifest>(json);
                if (m != null) return m;
            }
            catch { }
        }
        return await EnsureSeededAsync(ct);
    }

    public async Task<HistoricalDatasetManifest> EnsureSeededAsync(CancellationToken ct = default)
    {
        if (_seededInProcess && File.Exists(_manifestPath))
        {
            try
            {
                var existing = JsonSerializer.Deserialize<HistoricalDatasetManifest>(await File.ReadAllTextAsync(_manifestPath, ct));
                if (existing != null && existing.TotalStoredSymbols > 0) return existing;
            }
            catch { }
        }

        await _seedLock.WaitAsync(ct);
        try
        {
            // Check again inside lock
            if (File.Exists(_manifestPath) && Directory.EnumerateFiles(_symbolsDir, "*.csv").Skip(50).Any())
            {
                _seededInProcess = true;
                var existing = JsonSerializer.Deserialize<HistoricalDatasetManifest>(await File.ReadAllTextAsync(_manifestPath, ct));
                if (existing != null && existing.TotalStoredSymbols > 0) return existing;
            }

            var manifest = new HistoricalDatasetManifest { LastUpdatedUtc = DateTime.UtcNow };
            var byTicker = new Dictionary<string, List<StockQuote>>(StringComparer.OrdinalIgnoreCase);

            // 1. Stream monolithic 1999-2026 CSV archive if present
            if (File.Exists(_archiveCsvPath))
            {
                _logger.LogInformation("Importing and validating Nifty 500 historical archive from {Path}...", _archiveCsvPath);
                int badRows = 0;

                using var sr = new StreamReader(_archiveCsvPath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 1024 * 1024);
                _ = await sr.ReadLineAsync(ct); // header: Datetime,Ticker,Company,Open,High,Low,Close,Volume

                var commas = new int[5];
                string? line;
                while ((line = await sr.ReadLineAsync(ct)) != null)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    int c1 = line.IndexOf(',');
                    int c2 = c1 >= 0 ? line.IndexOf(',', c1 + 1) : -1;
                    if (c1 < 10 || c2 <= c1) { badRows++; continue; }

                    // Parse last 5 numeric columns from right (handles commas inside Company name safely)
                    int pos = line.Length;
                    bool ok = true;
                    for (int k = 4; k >= 0; k--)
                    {
                        pos = line.LastIndexOf(',', pos - 1);
                        if (pos <= c2) { ok = false; break; }
                        commas[k] = pos;
                    }
                    if (!ok) { badRows++; continue; }

                    var span = line.AsSpan();
                    if (!DateTime.TryParseExact(span.Slice(0, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt) ||
                        !decimal.TryParse(span.Slice(commas[0] + 1, commas[1] - commas[0] - 1), NumberStyles.Any, CultureInfo.InvariantCulture, out var o) ||
                        !decimal.TryParse(span.Slice(commas[1] + 1, commas[2] - commas[1] - 1), NumberStyles.Any, CultureInfo.InvariantCulture, out var h) ||
                        !decimal.TryParse(span.Slice(commas[2] + 1, commas[3] - commas[2] - 1), NumberStyles.Any, CultureInfo.InvariantCulture, out var l) ||
                        !decimal.TryParse(span.Slice(commas[3] + 1, commas[4] - commas[3] - 1), NumberStyles.Any, CultureInfo.InvariantCulture, out var c) ||
                        !decimal.TryParse(span.Slice(commas[4] + 1), NumberStyles.Any, CultureInfo.InvariantCulture, out var vDec))
                    {
                        badRows++;
                        continue;
                    }

                    if (o <= 0m || h <= 0m || l <= 0m || c <= 0m || vDec < 0m) { badRows++; continue; }

                    string rawTicker = line.Substring(c1 + 1, c2 - c1 - 1).Trim().ToUpperInvariant();
                    if (string.IsNullOrEmpty(rawTicker)) { badRows++; continue; }
                    string ticker = TickerRenameMap.TryGetValue(rawTicker, out var mapped) ? mapped : rawTicker;

                    decimal fixedH = Math.Max(h, Math.Max(o, c));
                    decimal fixedL = Math.Min(l, Math.Min(o, c));
                    long vol = (long)Math.Max(0m, Math.Round(vDec));

                    if (!byTicker.TryGetValue(ticker, out var list))
                    {
                        list = new List<StockQuote>(2048);
                        byTicker[ticker] = list;
                    }
                    list.Add(new StockQuote
                    {
                        Date = dt,
                        Open = Math.Round(o, 4),
                        High = Math.Round(fixedH, 4),
                        Low = Math.Round(fixedL, 4),
                        Close = Math.Round(c, 4),
                        Volume = vol
                    });
                }

                manifest.InvalidRowsDropped = badRows;
                manifest.AuditNotes.Add($"Imported {byTicker.Count} tickers from 1999-2026 archive ({badRows} invalid rows dropped).");
            }

            // 2. Clean, deduplicate, repair pre-2010 split glitches, and seamlessly splice with local Yahoo 5y AdjClose cache
            var nifty500Universe = StockDataService.LoadStockUniverse(_contentRoot);
            var nifty500Tickers = new HashSet<string>(
                nifty500Universe.Select(u => StripSuffix(u.Symbol)),
                StringComparer.OrdinalIgnoreCase);

            int glitchesRepaired = 0;
            int stitchedCount = 0;
            long totalBars = 0;
            DateTime? earliest = null;
            DateTime? latest = null;

            // Include every ticker from archive AND every current Nifty 500 constituent (e.g. recent IPOs in ohlcv_cache)
            var allTickers = new HashSet<string>(byTicker.Keys, StringComparer.OrdinalIgnoreCase);
            foreach (var t in nifty500Tickers) allTickers.Add(t);

            foreach (var ticker in allTickers.OrderBy(t => t, StringComparer.OrdinalIgnoreCase))
            {
                ct.ThrowIfCancellationRequested();
                byTicker.TryGetValue(ticker, out var archiveBars);
                archiveBars = CleanAndSortQuotes(archiveBars);

                if (archiveBars.Count > 10)
                {
                    int fixedCount = RepairExtremeSplitGlitches(archiveBars, ticker, manifest.AuditNotes);
                    glitchesRepaired += fixedCount;
                }

                // Splice with existing Yahoo 5y AdjClose-normalized cache if available
                var yahooCacheBars = TryLoadLegacyYahooCache($"{ticker}.NS");
                List<StockQuote> merged;
                if (yahooCacheBars.Count > 0 && archiveBars.Count > 0)
                {
                    merged = SpliceWithOverlapBackAdjustment(archiveBars, yahooCacheBars);
                    stitchedCount++;
                }
                else if (yahooCacheBars.Count > 0)
                {
                    merged = CleanAndSortQuotes(yahooCacheBars);
                }
                else
                {
                    merged = archiveBars;
                }

                if (merged.Count == 0) continue;

                string fullSymbol = $"{ticker}.NS";
                await WriteSymbolCsvAtomicAsync(fullSymbol, merged, ct);

                totalBars += merged.Count;
                if (earliest == null || merged[0].Date < earliest.Value) earliest = merged[0].Date;
                if (latest == null || merged[^1].Date > latest.Value) latest = merged[^1].Date;
            }

            // Also seed index caches (^NSEI, ^INDIAVIX) if present in legacy cache
            foreach (var idxSym in new[] { "^NSEI", "^INDIAVIX", "^CRSLDX" })
            {
                var idxBars = TryLoadLegacyYahooCache(idxSym);
                if (idxBars.Count > 0 && !File.Exists(GetSymbolCsvPath(idxSym)))
                {
                    var cleanIdx = CleanAndSortQuotes(idxBars);
                    await WriteSymbolCsvAtomicAsync(idxSym, cleanIdx, ct);
                }
            }

            manifest.TotalStoredSymbols = Directory.EnumerateFiles(_symbolsDir, "*.csv").Count();
            manifest.Nifty500CoveredSymbols = nifty500Tickers.Count(t => File.Exists(GetSymbolCsvPath($"{t}.NS")));
            manifest.ExtraHistoricalSymbols = Math.Max(0, manifest.TotalStoredSymbols - manifest.Nifty500CoveredSymbols);
            manifest.EarliestBarDate = earliest;
            manifest.LatestBarDate = latest;
            manifest.TotalBarsStored = totalBars;
            manifest.SplitGlitchesRepaired = glitchesRepaired;
            manifest.SymbolsStitchedWithYahoo = stitchedCount;
            manifest.AuditNotes.Add($"Spliced {stitchedCount} symbols with Yahoo AdjClose 5y cache (seamless dividend & split alignment).");
            manifest.AuditNotes.Add($"Repaired {glitchesRepaired} severe unadjusted historical split glitches.");

            await SaveManifestAsync(manifest, ct);
            _seededInProcess = true;
            _logger.LogInformation(
                "Local historical warehouse ready: {Total} symbols ({N500}/501 Nifty 500), {Bars:N0} bars ({First:yyyy-MM-dd}..{Last:yyyy-MM-dd}).",
                manifest.TotalStoredSymbols, manifest.Nifty500CoveredSymbols, manifest.TotalBarsStored, earliest, latest);
            return manifest;
        }
        finally
        {
            _seedLock.Release();
        }
    }

    public async Task<(List<StockQuote> Quotes, bool CorporateActionsAdjusted, bool FromLocalStore, int DeltaBarsFetched)> GetOrSyncHistoryAsync(
        string symbol,
        string range,
        bool forceDeltaSync = false,
        CancellationToken ct = default)
    {
        await EnsureSeededAsync(ct);

        string normalizedSymbol = NormalizeSymbol(symbol);
        var symLock = _symbolLocks.GetOrAdd(normalizedSymbol, _ => new SemaphoreSlim(1, 1));
        await symLock.WaitAsync(ct);
        try
        {
            string csvPath = GetSymbolCsvPath(normalizedSymbol);
            List<StockQuote> localBars = File.Exists(csvPath)
                ? await ReadSymbolCsvAsync(csvPath, ct)
                : new List<StockQuote>();

            DateTime expectedLatestDate = GetExpectedLatestNseSessionDate();
            bool needsInitialFullFetch = localBars.Count == 0;
            bool isIndexNeedingFullHistory = normalizedSymbol.StartsWith("^")
                && IsLongRange(range)
                && (localBars.Count < 800 || localBars[0].Date.Year > 2010);

            bool recentlyChecked = !forceDeltaSync
                && _lastCheckedUtc.TryGetValue(normalizedSymbol, out var checkedAt)
                && (DateTime.UtcNow - checkedAt) < DeltaRecheckTtl;

            bool needsDeltaFetch = !needsInitialFullFetch
                && !isIndexNeedingFullHistory
                && !recentlyChecked
                && localBars[^1].Date < expectedLatestDate;

            int deltaBarsAdded = 0;

            if (needsInitialFullFetch || isIndexNeedingFullHistory)
            {
                await _deltaFetchGate.WaitAsync(ct);
                try
                {
                    // Use explicit period1/period2 with interval=1d instead of range=max (Yahoo silently downgrades range=max to monthly bars on indices!)
                    MarketChartResult chart = (IsLongRange(range) || normalizedSymbol.StartsWith("^"))
                        ? await _marketDataProvider.FetchChartPeriodAsync(normalizedSymbol, new DateTime(1999, 1, 1, 0, 0, 0, DateTimeKind.Utc), DateTime.UtcNow.AddDays(1), ct)
                        : await _marketDataProvider.FetchChartAsync(normalizedSymbol, range, includeExtendedData: false, ct);
                    if (chart.DailyQuotes.Count > 0)
                    {
                        var fetched = CleanAndSortQuotes(chart.DailyQuotes);
                        if (localBars.Count > 0 && localBars.Count > fetched.Count / 2)
                        {
                            localBars = SpliceWithOverlapBackAdjustment(localBars, fetched);
                        }
                        else
                        {
                            localBars = fetched;
                        }
                        deltaBarsAdded = localBars.Count;
                        await WriteSymbolCsvAtomicAsync(normalizedSymbol, localBars, ct);
                        _lastCheckedUtc[normalizedSymbol] = DateTime.UtcNow;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Initial Yahoo history fetch failed for {Symbol}; using available local bars ({Count}).", normalizedSymbol, localBars.Count);
                }
                finally
                {
                    _deltaFetchGate.Release();
                }
            }
            else if (needsDeltaFetch)
            {
                await _deltaFetchGate.WaitAsync(ct);
                try
                {
                    // Fetch ONLY missing tail with a 10-day overlap window to detect any recent split/dividend
                    DateTime lastLocalDate = localBars[^1].Date;
                    DateTime p1 = DateTime.SpecifyKind(lastLocalDate.AddDays(-10), DateTimeKind.Utc);
                    DateTime p2 = DateTime.UtcNow.AddDays(1);

                    var deltaChart = await _marketDataProvider.FetchChartPeriodAsync(normalizedSymbol, p1, p2, ct);
                    _lastCheckedUtc[normalizedSymbol] = DateTime.UtcNow;

                    if (deltaChart.DailyQuotes.Count > 0)
                    {
                        var deltaClean = CleanAndSortQuotes(deltaChart.DailyQuotes);
                        int beforeCount = localBars.Count;
                        DateTime beforeLast = localBars[^1].Date;
                        localBars = SpliceWithOverlapBackAdjustment(localBars, deltaClean);
                        deltaBarsAdded = Math.Max(0, localBars.Count - beforeCount);

                        if (deltaBarsAdded > 0 || localBars[^1].Date > beforeLast)
                        {
                            await WriteSymbolCsvAtomicAsync(normalizedSymbol, localBars, ct);
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Incremental delta sync skipped for {Symbol} (keeping {Count} local bars).", normalizedSymbol, localBars.Count);
                }
                finally
                {
                    _deltaFetchGate.Release();
                }
            }
            else
            {
                _lastCheckedUtc[normalizedSymbol] = DateTime.UtcNow;
            }

            var sliced = SliceToRange(localBars, range);
            return (sliced, true, !needsInitialFullFetch, deltaBarsAdded);
        }
        finally
        {
            symLock.Release();
        }
    }

    public async Task<HistoricalDatasetManifest> SyncUniverseIncrementalAsync(
        IEnumerable<string> symbols,
        bool forceDeltaSync = false,
        Action<int, int, string>? onProgress = null,
        CancellationToken ct = default)
    {
        var manifest = await EnsureSeededAsync(ct);
        var list = symbols
            .Concat(new[] { "^NSEI", "^CRSLDX", "^INDIAVIX" })
            .Select(NormalizeSymbol)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        int processed = 0;
        int totalDelta = 0;

        await Parallel.ForEachAsync(
            list,
            new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct },
            async (sym, token) =>
            {
                try
                {
                    var (_, _, _, added) = await GetOrSyncHistoryAsync(sym, "max", forceDeltaSync, token);
                    if (added > 0) Interlocked.Add(ref totalDelta, added);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Incremental sync failed for {Symbol}", sym);
                }
                finally
                {
                    int done = Interlocked.Increment(ref processed);
                    if (done % 25 == 0 || done == list.Count)
                    {
                        onProgress?.Invoke(done, list.Count, $"Synced {done}/{list.Count} symbols (+{Volatile.Read(ref totalDelta)} missing bars)");
                    }
                }
            });

        // Refresh manifest summary
        var allCsvs = Directory.EnumerateFiles(_symbolsDir, "*.csv").ToList();
        DateTime? latest = manifest.LatestBarDate;
        foreach (var probe in new[] { "RELIANCE.NS", "TCS.NS", "^NSEI" })
        {
            var p = GetSymbolCsvPath(probe);
            if (File.Exists(p))
            {
                var bars = await ReadSymbolCsvAsync(p, ct);
                if (bars.Count > 0 && (latest == null || bars[^1].Date > latest.Value))
                {
                    latest = bars[^1].Date;
                }
            }
        }

        manifest.LastUpdatedUtc = DateTime.UtcNow;
        manifest.LastDeltaSyncUtc = DateTime.UtcNow;
        manifest.TotalStoredSymbols = allCsvs.Count;
        manifest.LatestBarDate = latest;
        manifest.DeltaBarsAppendedLastSync = totalDelta;
        await SaveManifestAsync(manifest, ct);
        return manifest;
    }

    /// <summary>
    /// Splices historical bars (older) with newer Yahoo AdjClose-normalized bars using the median
    /// overlap ratio so dividends/splits never create an artificial price jump at the stitch boundary.
    /// </summary>
    public static List<StockQuote> SpliceWithOverlapBackAdjustment(List<StockQuote> older, List<StockQuote> newer)
    {
        if (older == null || older.Count == 0) return CleanAndSortQuotes(newer);
        if (newer == null || newer.Count == 0) return CleanAndSortQuotes(older);

        var oldClean = CleanAndSortQuotes(older);
        var newClean = CleanAndSortQuotes(newer);
        DateTime stitchStart = newClean[0].Date;

        var newByDate = new Dictionary<DateTime, StockQuote>(newClean.Count);
        foreach (var q in newClean) newByDate[q.Date] = q;

        // Gather up to 7 earliest overlapping dates for a noise-resistant scale factor
        var overlapRatios = new List<decimal>();
        foreach (var q in oldClean)
        {
            if (q.Date >= stitchStart && newByDate.TryGetValue(q.Date, out var nq) && q.Close > 0m && nq.Close > 0m)
            {
                decimal ratio = nq.Close / q.Close;
                if (ratio > 0.02m && ratio < 50m)
                {
                    overlapRatios.Add(ratio);
                    if (overlapRatios.Count >= 7) break;
                }
            }
        }

        decimal scale = 1.0m;
        if (overlapRatios.Count > 0)
        {
            overlapRatios.Sort();
            scale = overlapRatios[overlapRatios.Count / 2];
        }
        else
        {
            // No direct date overlap (gap between older and newer); keep scale = 1.0 unless massive obvious discontinuity
            scale = 1.0m;
        }

        // Only adjust volume inversely when a major split/bonus (>18% ratio shift) occurred
        bool isMajorSplit = scale < 0.82m || scale > 1.18m;
        bool applyScale = Math.Abs(scale - 1.0m) > 0.0005m;

        var merged = new List<StockQuote>(oldClean.Count + newClean.Count);
        foreach (var q in oldClean)
        {
            if (q.Date >= stitchStart) break;
            if (applyScale)
            {
                decimal o = Math.Round(q.Open * scale, 4);
                decimal h = Math.Round(q.High * scale, 4);
                decimal l = Math.Round(q.Low * scale, 4);
                decimal c = Math.Round(q.Close * scale, 4);
                long vol = isMajorSplit && scale > 0m ? (long)Math.Round(q.Volume / scale) : q.Volume;
                merged.Add(new StockQuote
                {
                    Date = q.Date,
                    Open = o,
                    High = Math.Max(h, Math.Max(o, c)),
                    Low = Math.Min(l, Math.Min(o, c)),
                    Close = c,
                    Volume = Math.Max(0L, vol),
                    AdjustedClose = c
                });
            }
            else
            {
                merged.Add(q);
            }
        }

        merged.AddRange(newClean);
        return CleanAndSortQuotes(merged);
    }

    /// <summary>
    /// Detects persistent >3x or <0.33x single-day unadjusted split glitches (e.g. ALKYLAMINE 2007-11-26 12.03x)
    /// where the price stays at the new level for the next 5 bars, and back-adjusts the pre-glitch segment.
    /// </summary>
    public static int RepairExtremeSplitGlitches(List<StockQuote> sortedQuotes, string ticker, List<string>? notes = null)
    {
        int repaired = 0;
        for (int i = 5; i < sortedQuotes.Count - 5; i++)
        {
            decimal prevC = sortedQuotes[i - 1].Close;
            decimal curC = sortedQuotes[i].Close;
            if (prevC <= 0m || curC <= 0m) continue;

            decimal ratio = curC / prevC;
            if (ratio >= 2.8m || ratio <= 0.36m)
            {
                // Verify persistence: compare 5-bar median before vs 5-bar median after
                decimal preMed = Median5(sortedQuotes, i - 5);
                decimal postMed = Median5(sortedQuotes, i);
                if (preMed <= 0m || postMed <= 0m) continue;

                decimal persistentRatio = postMed / preMed;
                if (persistentRatio >= 2.5m || persistentRatio <= 0.40m)
                {
                    // Back-adjust all bars [0 .. i-1] by ratio so return across day i is continuous
                    for (int k = 0; k < i; k++)
                    {
                        var q = sortedQuotes[k];
                        decimal o = Math.Round(q.Open * ratio, 4);
                        decimal h = Math.Round(q.High * ratio, 4);
                        decimal l = Math.Round(q.Low * ratio, 4);
                        decimal c = Math.Round(q.Close * ratio, 4);
                        sortedQuotes[k] = new StockQuote
                        {
                            Date = q.Date,
                            Open = o,
                            High = Math.Max(h, Math.Max(o, c)),
                            Low = Math.Min(l, Math.Min(o, c)),
                            Close = c,
                            Volume = Math.Max(0L, (long)Math.Round(q.Volume / ratio)),
                            AdjustedClose = c
                        };
                    }
                    repaired++;
                    notes?.Add($"Back-adjusted persistent split glitch on {ticker} ({sortedQuotes[i].Date:yyyy-MM-dd}, {ratio:F2}x).");
                }
            }
        }
        return repaired;
    }

    public static List<StockQuote> SliceToRange(List<StockQuote> quotes, string range)
    {
        if (quotes.Count == 0) return quotes;
        string r = (range ?? "max").Trim().ToLowerInvariant();
        if (r is "max" or "all" or "1999" or "full" or "25y" or "27y")
        {
            return quotes;
        }

        DateTime last = quotes[^1].Date;
        DateTime cutoff = r switch
        {
            "1mo" => last.AddMonths(-1),
            "3mo" => last.AddMonths(-3),
            "6mo" => last.AddMonths(-6),
            "1y" => last.AddYears(-1),
            "2y" => last.AddYears(-2),
            "3y" => last.AddYears(-3),
            "5y" => last.AddYears(-5),
            "10y" => last.AddYears(-10),
            "15y" => last.AddYears(-15),
            _ => last.AddYears(-5)
        };

        int idx = quotes.FindIndex(q => q.Date >= cutoff);
        return idx <= 0 ? quotes : quotes.GetRange(idx, quotes.Count - idx);
    }

    public static DateTime GetExpectedLatestNseSessionDate()
    {
        var istNow = YahooFinanceMarketDataProvider.GetIstNow();
        DateTime d = istNow.Date;
        // Before 15:35 IST on a weekday, the latest closed daily bar is the previous trading weekday
        if (istNow.DayOfWeek is >= DayOfWeek.Monday and <= DayOfWeek.Friday && istNow.TimeOfDay < new TimeSpan(15, 35, 0))
        {
            d = d.AddDays(-1);
        }
        while (d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
        {
            d = d.AddDays(-1);
        }
        return d;
    }

    private static bool IsLongRange(string? range)
    {
        string r = (range ?? "").Trim().ToLowerInvariant();
        return r is "max" or "all" or "1999" or "full" or "10y" or "15y" or "25y" or "27y";
    }

    private static decimal Median5(List<StockQuote> list, int start)
    {
        var vals = new decimal[5];
        for (int k = 0; k < 5; k++) vals[k] = list[start + k].Close;
        Array.Sort(vals);
        return vals[2];
    }

    private List<StockQuote> TryLoadLegacyYahooCache(string symbol)
    {
        string safe = $"{symbol.Replace("^", "IDX_").Replace(".", "_")}_5y.json";
        string path = Path.Combine(_legacyCacheDir, safe);
        if (!File.Exists(path)) return new List<StockQuote>();

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (!doc.RootElement.TryGetProperty("Quotes", out var qArr) || qArr.ValueKind != JsonValueKind.Array)
                return new List<StockQuote>();

            var list = new List<StockQuote>(qArr.GetArrayLength());
            foreach (var item in qArr.EnumerateArray())
            {
                if (!item.TryGetProperty("Date", out var dProp) || !DateTime.TryParse(dProp.GetString(), out var dt)) continue;
                decimal o = item.TryGetProperty("Open", out var oP) ? oP.GetDecimal() : 0m;
                decimal h = item.TryGetProperty("High", out var hP) ? hP.GetDecimal() : 0m;
                decimal l = item.TryGetProperty("Low", out var lP) ? lP.GetDecimal() : 0m;
                decimal c = item.TryGetProperty("Close", out var cP) ? cP.GetDecimal() : 0m;
                long v = item.TryGetProperty("Volume", out var vP) ? vP.GetInt64() : 0L;
                if (o > 0m && h > 0m && l > 0m && c > 0m && v >= 0L)
                {
                    list.Add(new StockQuote
                    {
                        Date = dt.Date,
                        Open = o,
                        High = Math.Max(h, Math.Max(o, c)),
                        Low = Math.Min(l, Math.Min(o, c)),
                        Close = c,
                        Volume = v,
                        AdjustedClose = c
                    });
                }
            }
            return CleanAndSortQuotes(list);
        }
        catch
        {
            return new List<StockQuote>();
        }
    }

    private static List<StockQuote> CleanAndSortQuotes(List<StockQuote>? raw)
    {
        if (raw == null || raw.Count == 0) return new List<StockQuote>();
        var map = new SortedDictionary<DateTime, StockQuote>();
        foreach (var q in raw)
        {
            if (q == null || q.Open <= 0m || q.High <= 0m || q.Low <= 0m || q.Close <= 0m || q.Volume < 0L) continue;
            var d = q.Date.Date;
            map[d] = new StockQuote
            {
                Date = d,
                Open = q.Open,
                High = Math.Max(q.High, Math.Max(q.Open, q.Close)),
                Low = Math.Min(q.Low, Math.Min(q.Open, q.Close)),
                Close = q.Close,
                Volume = q.Volume,
                AdjustedClose = q.AdjustedClose ?? q.Close
            };
        }
        return map.Values.ToList();
    }

    private static string NormalizeSymbol(string symbol)
    {
        string s = (symbol ?? string.Empty).Trim().ToUpperInvariant();
        if (s.StartsWith("^")) return s;
        if (!s.EndsWith(".NS") && !s.EndsWith(".BO")) s += ".NS";
        return s;
    }

    private static string StripSuffix(string symbol)
    {
        string s = (symbol ?? string.Empty).Trim().ToUpperInvariant();
        if (s.EndsWith(".NS") || s.EndsWith(".BO")) return s[..^3];
        return s;
    }

    private string GetSymbolCsvPath(string symbol)
    {
        string safe = NormalizeSymbol(symbol).Replace("^", "IDX_").Replace(".", "_").Replace("&", "_AMP_");
        return Path.Combine(_symbolsDir, $"{safe}.csv");
    }

    private async Task<List<StockQuote>> ReadSymbolCsvAsync(string path, CancellationToken ct)
    {
        var list = new List<StockQuote>(2048);
        using var sr = new StreamReader(path, Encoding.UTF8);
        _ = await sr.ReadLineAsync(ct); // header
        string? line;
        while ((line = await sr.ReadLineAsync(ct)) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var parts = line.Split(',');
            if (parts.Length < 6) continue;
            if (DateTime.TryParseExact(parts[0], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt) &&
                decimal.TryParse(parts[1], NumberStyles.Any, CultureInfo.InvariantCulture, out var o) &&
                decimal.TryParse(parts[2], NumberStyles.Any, CultureInfo.InvariantCulture, out var h) &&
                decimal.TryParse(parts[3], NumberStyles.Any, CultureInfo.InvariantCulture, out var l) &&
                decimal.TryParse(parts[4], NumberStyles.Any, CultureInfo.InvariantCulture, out var c) &&
                long.TryParse(parts[5], NumberStyles.Any, CultureInfo.InvariantCulture, out var v) &&
                o > 0m && h > 0m && l > 0m && c > 0m && v >= 0L)
            {
                list.Add(new StockQuote
                {
                    Date = dt,
                    Open = o,
                    High = h,
                    Low = l,
                    Close = c,
                    Volume = v,
                    AdjustedClose = c
                });
            }
        }
        return list;
    }

    private async Task WriteSymbolCsvAtomicAsync(string symbol, List<StockQuote> quotes, CancellationToken ct)
    {
        string path = GetSymbolCsvPath(symbol);
        string tmp = path + ".tmp";
        var sb = new StringBuilder(quotes.Count * 56);
        sb.AppendLine("Date,Open,High,Low,Close,Volume");
        foreach (var q in quotes)
        {
            sb.Append(q.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append(',')
              .Append(q.Open.ToString("0.####", CultureInfo.InvariantCulture)).Append(',')
              .Append(q.High.ToString("0.####", CultureInfo.InvariantCulture)).Append(',')
              .Append(q.Low.ToString("0.####", CultureInfo.InvariantCulture)).Append(',')
              .Append(q.Close.ToString("0.####", CultureInfo.InvariantCulture)).Append(',')
              .Append(q.Volume.ToString(CultureInfo.InvariantCulture)).AppendLine();
        }

        await File.WriteAllTextAsync(tmp, sb.ToString(), Encoding.UTF8, ct);
        File.Move(tmp, path, overwrite: true);
    }

    private async Task SaveManifestAsync(HistoricalDatasetManifest manifest, CancellationToken ct)
    {
        string tmp = _manifestPath + ".tmp";
        var json = JsonSerializer.Serialize(manifest, JsonOpts);
        await File.WriteAllTextAsync(tmp, json, Encoding.UTF8, ct);
        File.Move(tmp, _manifestPath, overwrite: true);
    }
}
