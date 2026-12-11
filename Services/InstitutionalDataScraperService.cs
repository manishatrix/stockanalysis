using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using IndianStockAnalyzer.Models;

namespace IndianStockAnalyzer.Services;

public interface IInstitutionalDataScraperService
{
    bool IsSyncing { get; }
    string StatusMessage { get; }
    InstitutionalWarehouseManifest GetManifest();
    Task<InstitutionalWarehouseManifest> SyncAsync(int backfillTradingDays = 1000, CancellationToken ct = default);
    List<DeliveryBarRecord> GetDeliverySeries(string symbol);
    List<InstitutionalDealRecord> GetDealsForSymbol(string symbol);
    List<ShareholdingQuarterRecord> GetShareholdingHistory(string symbol);
    bool WasInNifty500OnDate(string symbol, DateTime date);
    IReadOnlyDictionary<string, List<DeliveryBarRecord>> GetAllDeliverySeries();
    IReadOnlyDictionary<string, List<InstitutionalDealRecord>> GetAllDealsBySymbol();
}

/// <summary>
/// Automated free public NSE & PIT institutional archive scraper & permanent local warehouse:
/// - Multi-year Daily Full Bhavcopy Delivery data (2020-present: DELIV_QTY, DELIV_PER, TURNOVER_LACS)
///   from https://nsearchives.nseindia.com/products/content/sec_bhavdata_full_DDMMYYYY.csv
/// - Daily NSE Bulk Deals & Block Deals
///   from https://nsearchives.nseindia.com/content/equities/bulk.csv and block.csv
/// - Point-in-Time (PIT) Quarterly SEBI XBRL Shareholding Patterns (3,047 symbols, 2001-2026) &
///   Historical Point-in-Time Nifty 500 Membership (2014-2026)
///   from https://github.com/aditya-jha/nse-historical-membership
/// Strictly keyed to PublicationDate (zero look-ahead leakage).
/// </summary>
public class InstitutionalDataScraperService : IInstitutionalDataScraperService
{
    private const string BhavcopyUrlTemplate = "https://nsearchives.nseindia.com/products/content/sec_bhavdata_full_{0}.csv";
    private const string BulkDealsUrl = "https://nsearchives.nseindia.com/content/equities/bulk.csv";
    private const string BlockDealsUrl = "https://nsearchives.nseindia.com/content/equities/block.csv";
    private const string ShareholdingFlatUrl = "https://raw.githubusercontent.com/aditya-jha/nse-historical-membership/main/shareholding_history/data/parsed/_flat.csv";
    private const string IndexMembershipUrl = "https://raw.githubusercontent.com/aditya-jha/nse-historical-membership/main/index_history/data/index_membership_history.csv";

    private static readonly string[] LongHorizonKeywords =
    {
        "MUTUAL FUND", "ASSET MANAGEMENT", "AMC", "FPI", "FII", "INSURANCE", "LIFE ",
        "PENSION", "SOVEREIGN", "ENDOWMENT", "AIF", "NOMURA", "GOLDMAN SACHS",
        "MORGAN STANLEY", "BLACKROCK", "VANGUARD", "NORGES", "GOVERNMENT OF SINGAPORE",
        "GIC ", "ADIA", "TEMASEK", "CPPIB", "FIDELITY", "SMALLCAP WORLD", "CAPITAL GROUP",
        "T. ROWE", "INVEL", "SBI MUTUAL", "SBI LIFE", "HDFC MUTUAL", "HDFC LIFE", "ICICI PRUDENTIAL",
        "NIPPON LIFE", "NIPPON INDIA", "KOTAK MAHINDRA", "AXIS MUTUAL", "MIRAE ASSET",
        "PARAG PARIKH", "PPFAS", "QUANT MUTUAL", "QUANT MF", "MOTILAL OSWAL", "ADITYA BIRLA",
        "DSP ", "FRANKLIN TEMPLETON", "TATA AIA", "BAJAJ ALLIANZ", "LIC ", "UTI MUTUAL",
        "BANDHAN MUTUAL", "HSBC MUTUAL", "INVESCO", "EDELWEISS MUTUAL", "CANARA ROBECO",
        "SUNDARAM MUTUAL", "PGIM INDIA", "WHITE OAK", "HELIOS", "360 ONE", "MALABAR",
        "NALANDA", "WESTBRIDGE", "SEQUOIA", "PEAK XV", "WARBURG", "CARLYLE"
    };

    private static readonly string[] ShortTermPropKeywords =
    {
        "HRTI", "GRAVITON", "QE SECURITIES", "NK SECURITIES", "JUMP TRADING", "MANSI SHARE",
        "SETU SECURITIES", "INTRADAY", "ARBITRAGE", "ALGO ", "PROP ", "JAINAM BROKING",
        "GKN SECURITIES", "SWASTIKA", "MULTIPLIER SHARE", "SMART EQUITY", "BLITZQUANT"
    };

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private readonly HttpClient _http;
    private readonly ILogger<InstitutionalDataScraperService> _logger;
    private readonly string _rootDir;
    private readonly string _deliveryDir;
    private readonly string _doneDatesPath;
    private readonly string _dealsCsvPath;
    private readonly string _shareholdingCsvPath;
    private readonly string _indexMembershipCsvPath;
    private readonly string _manifestPath;
    private readonly HashSet<string> _universeTickers;
    private readonly SemaphoreSlim _syncLock = new(1, 1);

    private readonly ConcurrentDictionary<string, List<DeliveryBarRecord>> _deliveryCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, List<InstitutionalDealRecord>> _dealsCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, List<ShareholdingQuarterRecord>> _shareholdingCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, List<IndexMembershipInterval>> _nifty500MembershipCache = new(StringComparer.OrdinalIgnoreCase);
    private InstitutionalWarehouseManifest _manifest = new();

    public bool IsSyncing { get; private set; }
    public string StatusMessage { get; private set; } = "Idle";

    public InstitutionalDataScraperService(
        IHttpClientFactory httpClientFactory,
        IHostEnvironment environment,
        ILogger<InstitutionalDataScraperService> logger)
    {
        _http = httpClientFactory.CreateClient("NseArchives");
        _http.Timeout = TimeSpan.FromSeconds(15);
        if (!_http.DefaultRequestHeaders.Contains("User-Agent"))
        {
            _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
            _http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "*/*");
        }
        _logger = logger;

        _rootDir = Path.Combine(environment.ContentRootPath, "data", "institutional");
        _deliveryDir = Path.Combine(_rootDir, "delivery_by_symbol");
        _doneDatesPath = Path.Combine(_rootDir, "bhavcopy_checked_dates.txt");
        _dealsCsvPath = Path.Combine(_rootDir, "bulk_block_deals.csv");
        _shareholdingCsvPath = Path.Combine(_rootDir, "shareholding_flat.csv");
        _indexMembershipCsvPath = Path.Combine(_rootDir, "index_membership_history.csv");
        _manifestPath = Path.Combine(_rootDir, "manifest.json");

        Directory.CreateDirectory(_rootDir);
        Directory.CreateDirectory(_deliveryDir);

        _universeTickers = LoadUniverseTickers(environment.ContentRootPath);
        LoadExistingArchiveIntoMemory();
    }

    public InstitutionalWarehouseManifest GetManifest() => _manifest;

    public List<DeliveryBarRecord> GetDeliverySeries(string symbol)
    {
        string clean = CleanTicker(symbol);
        return _deliveryCache.TryGetValue(clean, out var list) ? list : new List<DeliveryBarRecord>();
    }

    public List<InstitutionalDealRecord> GetDealsForSymbol(string symbol)
    {
        string clean = CleanTicker(symbol);
        return _dealsCache.TryGetValue(clean, out var list) ? list : new List<InstitutionalDealRecord>();
    }

    public List<ShareholdingQuarterRecord> GetShareholdingHistory(string symbol)
    {
        string clean = CleanTicker(symbol);
        return _shareholdingCache.TryGetValue(clean, out var list) ? list : new List<ShareholdingQuarterRecord>();
    }

    public bool WasInNifty500OnDate(string symbol, DateTime date)
    {
        if (_nifty500MembershipCache.IsEmpty) return true; // Fallback when membership CSV not loaded (e.g. synthetic tests)
        string clean = CleanTicker(symbol);
        if (!_nifty500MembershipCache.TryGetValue(clean, out var intervals)) return false;
        DateTime d = date.Date;
        foreach (var iv in intervals)
        {
            if (d >= iv.ValidFrom && (!iv.ValidTo.HasValue || d <= iv.ValidTo.Value))
                return true;
        }
        return false;
    }

    public IReadOnlyDictionary<string, List<DeliveryBarRecord>> GetAllDeliverySeries() => _deliveryCache;
    public IReadOnlyDictionary<string, List<InstitutionalDealRecord>> GetAllDealsBySymbol() => _dealsCache;

    public static bool IsLongHorizonInstitutionalClient(string clientName)
    {
        if (string.IsNullOrWhiteSpace(clientName)) return false;
        string upper = clientName.Trim().ToUpperInvariant();
        if (ShortTermPropKeywords.Any(k => upper.Contains(k, StringComparison.Ordinal))) return false;
        return LongHorizonKeywords.Any(k => upper.Contains(k, StringComparison.Ordinal));
    }

    public static string CleanTicker(string symbol)
    {
        if (string.IsNullOrWhiteSpace(symbol)) return string.Empty;
        string s = symbol.Trim().ToUpperInvariant();
        if (s.EndsWith(".NS", StringComparison.Ordinal)) s = s[..^3];
        else if (s.EndsWith(".BO", StringComparison.Ordinal)) s = s[..^3];
        return s;
    }

    public async Task<InstitutionalWarehouseManifest> SyncAsync(int backfillTradingDays = 1000, CancellationToken ct = default)
    {
        await _syncLock.WaitAsync(ct);
        try
        {
            IsSyncing = true;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            DateTime nowIst = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, TimeZoneInfo.Utc).AddHours(5.5);
            DateTime latestTargetDate = PostMarketReconciliationService.GetLatestCompletedTradingDateIst(nowIst);

            // 0. Sync Point-in-Time Quarterly Shareholding Patterns & Historical Nifty 500 Membership from GitHub
            //    (aditya-jha/nse-historical-membership — 3,047 symbols 2001-2026; refreshes weekly if already on disk)
            StatusMessage = "Syncing PIT Quarterly FII/DII Shareholding Patterns & Nifty 500 Membership history...";
            await SyncGitHubPitArchivesAsync(ct);

            // 1. Determine missing weekday dates in the requested multi-year backfill window (up to 1,600 trading days / ~6.5 yrs)
            var checkedDates = LoadCheckedDates();
            var candidateDates = new List<DateTime>();
            DateTime cursor = latestTargetDate;
            int weekdaysChecked = 0;
            int targetWeekdays = Math.Clamp(backfillTradingDays, 5, 1600);
            while (weekdaysChecked < targetWeekdays)
            {
                if (cursor.DayOfWeek != DayOfWeek.Saturday && cursor.DayOfWeek != DayOfWeek.Sunday)
                {
                    weekdaysChecked++;
                    string dateKey = cursor.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    if (!checkedDates.Contains(dateKey))
                    {
                        candidateDates.Add(cursor);
                    }
                }
                cursor = cursor.AddDays(-1);
            }

            // 2. Download missing Bhavcopy full delivery CSVs concurrently in chunks of 180 dates (throttled to 12 parallel requests)
            int downloadedDays = 0;
            int processedCount = 0;

            if (candidateDates.Count > 0)
            {
                int totalPending = candidateDates.Count;
                foreach (var chunk in candidateDates.Chunk(180))
                {
                    ct.ThrowIfCancellationRequested();
                    var perSymbolNewRows = new ConcurrentDictionary<string, ConcurrentBag<DeliveryBarRecord>>(StringComparer.OrdinalIgnoreCase);
                    var newlyCheckedDates = new ConcurrentBag<string>();

                    using var sem = new SemaphoreSlim(12);
                    var tasks = chunk.Select(async d =>
                    {
                        await sem.WaitAsync(ct);
                        try
                        {
                            string ddMMyyyy = d.ToString("ddMMyyyy", CultureInfo.InvariantCulture);
                            string url = string.Format(CultureInfo.InvariantCulture, BhavcopyUrlTemplate, ddMMyyyy);
                            using var resp = await _http.GetAsync(url, ct);
                            string dateKey = d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

                            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
                            {
                                if (d < nowIst.Date)
                                    newlyCheckedDates.Add(dateKey);
                                return;
                            }
                            if (!resp.IsSuccessStatusCode) return;

                            string csv = await resp.Content.ReadAsStringAsync(ct);
                            var parsed = ParseBhavcopyDeliveryCsv(csv, d, _universeTickers);
                            if (parsed.Count > 0)
                            {
                                foreach (var (sym, rec) in parsed)
                                {
                                    perSymbolNewRows.GetOrAdd(sym, _ => new ConcurrentBag<DeliveryBarRecord>()).Add(rec);
                                }
                                newlyCheckedDates.Add(dateKey);
                                Interlocked.Increment(ref downloadedDays);
                            }
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            _logger.LogDebug(ex, "Bhavcopy scrape skipped for {Date}", d.ToString("yyyy-MM-dd"));
                        }
                        finally
                        {
                            int doneNow = Interlocked.Increment(ref processedCount);
                            if (doneNow % 25 == 0 || doneNow == totalPending)
                                StatusMessage = $"Scraping multi-year NSE Bhavcopy delivery ({doneNow}/{totalPending} sessions, +{downloadedDays} archived)...";
                            sem.Release();
                        }
                    }).ToList();

                    await Task.WhenAll(tasks);

                    // Flush chunk to disk so progress is permanently saved even across restarts
                    foreach (var kv in perSymbolNewRows)
                    {
                        MergeAndSaveDeliveryForSymbol(kv.Key, kv.Value);
                    }

                    if (!newlyCheckedDates.IsEmpty)
                    {
                        foreach (var dk in newlyCheckedDates) checkedDates.Add(dk);
                        await File.WriteAllLinesAsync(_doneDatesPath, checkedDates.OrderBy(x => x), ct);
                    }
                }
            }

            // 3. Scrape today's NSE Bulk & Block Deals and merge into permanent publication-date archive
            StatusMessage = "Scraping NSE Bulk & Block Deals archives...";
            int newDealsAdded = await ScrapeAndMergeBulkBlockDealsAsync(nowIst.Date, ct);

            // 4. Rebuild & persist manifest
            sw.Stop();
            _manifest = BuildManifest(
                lastScrapedIstDate: latestTargetDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                statusMessage: $"Synced NSE & PIT archives in {sw.Elapsed.TotalSeconds:F1}s (+{downloadedDays} delivery days, +{newDealsAdded} deals; {_deliveryCache.Count} delivery symbols, {_shareholdingCache.Count} PIT shareholding symbols).");
            await File.WriteAllTextAsync(_manifestPath, JsonSerializer.Serialize(_manifest, JsonOpts), ct);
            StatusMessage = _manifest.StatusMessage;
            _logger.LogInformation("InstitutionalDataScraper: {Msg}", _manifest.StatusMessage);
            return _manifest;
        }
        finally
        {
            IsSyncing = false;
            _syncLock.Release();
        }
    }

    private async Task SyncGitHubPitArchivesAsync(CancellationToken ct)
    {
        bool needShpDownload = !File.Exists(_shareholdingCsvPath)
                               || (DateTime.UtcNow - File.GetLastWriteTimeUtc(_shareholdingCsvPath)) > TimeSpan.FromDays(7);
        bool needIdxDownload = !File.Exists(_indexMembershipCsvPath)
                               || (DateTime.UtcNow - File.GetLastWriteTimeUtc(_indexMembershipCsvPath)) > TimeSpan.FromDays(7);

        if (needShpDownload)
        {
            try
            {
                using var resp = await _http.GetAsync(ShareholdingFlatUrl, ct);
                if (resp.IsSuccessStatusCode)
                {
                    var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
                    if (bytes.Length > 100_000)
                    {
                        string tmp = _shareholdingCsvPath + ".tmp";
                        await File.WriteAllBytesAsync(tmp, bytes, ct);
                        File.Move(tmp, _shareholdingCsvPath, overwrite: true);
                        LoadShareholdingCsvIntoMemory();
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not download shareholding_flat.csv from GitHub; using local cache if present.");
            }
        }
        else if (_shareholdingCache.IsEmpty)
        {
            LoadShareholdingCsvIntoMemory();
        }

        if (needIdxDownload)
        {
            try
            {
                using var resp = await _http.GetAsync(IndexMembershipUrl, ct);
                if (resp.IsSuccessStatusCode)
                {
                    var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
                    if (bytes.Length > 10_000)
                    {
                        string tmp = _indexMembershipCsvPath + ".tmp";
                        await File.WriteAllBytesAsync(tmp, bytes, ct);
                        File.Move(tmp, _indexMembershipCsvPath, overwrite: true);
                        LoadIndexMembershipCsvIntoMemory();
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not download index_membership_history.csv from GitHub; using local cache if present.");
            }
        }
        else if (_nifty500MembershipCache.IsEmpty)
        {
            LoadIndexMembershipCsvIntoMemory();
        }
    }

    public static Dictionary<string, List<ShareholdingQuarterRecord>> ParseShareholdingFlatCsv(
        IEnumerable<string> lines,
        HashSet<string>? universeFilter = null)
    {
        // Header: ticker,period,filing_date,submission_date,promoter_pct,fii_pct,dii_pct,public_pct,noninst_pct,total_shares,taxonomy,source_filename
        var bySym = new Dictionary<string, Dictionary<string, ShareholdingQuarterRecord>>(StringComparer.OrdinalIgnoreCase);

        foreach (var line in lines.Skip(1))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var cols = line.Split(',');
            if (cols.Length < 10) continue;

            string sym = CleanTicker(cols[0]);
            if (string.IsNullOrEmpty(sym)) continue;
            if (universeFilter != null && universeFilter.Count > 0 && !universeFilter.Contains(sym)) continue;

            string period = cols[1].Trim();
            if (!DateTime.TryParse(cols[2].Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var qEnd)) continue;

            // Strictly resolve PublicationDate: submission_date -> XBRL filename DDMMYYYY -> quarterEnd + 21d SEBI deadline
            DateTime pubDate = qEnd.Date.AddDays(21);
            if (!string.IsNullOrWhiteSpace(cols[3])
                && DateTime.TryParse(cols[3].Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var subDt))
            {
                pubDate = subDt.Date;
            }
            else if (cols.Length >= 12 && TryParseXbrlFilenameDate(cols[11], out var xbrlDt))
            {
                pubDate = xbrlDt;
            }
            // Guard against corrupted timestamps earlier than quarter-end
            if (pubDate < qEnd.Date) pubDate = qEnd.Date.AddDays(1);

            decimal? prom = TryDec(cols[4]);
            decimal? fii = TryDec(cols[5]);
            decimal? dii = TryDec(cols[6]);
            decimal? pub = TryDec(cols[7]);
            decimal? nonInst = TryDec(cols[8]);

            // Institutional % = FII + DII when reported; else Public - NonInst (exact SEBI XBRL identity on older taxonomies)
            decimal instPct;
            if (fii.HasValue || dii.HasValue)
            {
                instPct = Math.Clamp((fii ?? 0m) + (dii ?? 0m), 0m, 100m);
            }
            else if (pub.HasValue && nonInst.HasValue)
            {
                instPct = Math.Clamp(pub.Value - nonInst.Value, 0m, 100m);
            }
            else
            {
                continue;
            }

            if (!bySym.TryGetValue(sym, out var perPeriod))
            {
                perPeriod = new Dictionary<string, ShareholdingQuarterRecord>(StringComparer.OrdinalIgnoreCase);
                bySym[sym] = perPeriod;
            }

            // Keep latest submission per period (if revised filing exists, keep higher publication date)
            if (!perPeriod.TryGetValue(period, out var existing) || pubDate >= existing.PublicationDate)
            {
                perPeriod[period] = new ShareholdingQuarterRecord
                {
                    Symbol = sym,
                    Period = period,
                    QuarterEndDate = qEnd.Date,
                    PublicationDate = pubDate,
                    PromoterPct = prom,
                    FiiPct = fii,
                    DiiPct = dii,
                    InstitutionalPct = Math.Round(instPct, 2),
                    PublicPct = pub,
                    NonInstPct = nonInst
                };
            }
        }

        // Sort chronologically per symbol & compute exact QoQ deltas
        var result = new Dictionary<string, List<ShareholdingQuarterRecord>>(bySym.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var kv in bySym)
        {
            var ordered = kv.Value.Values.OrderBy(r => r.QuarterEndDate).ToList();
            for (int i = 1; i < ordered.Count; i++)
            {
                var prev = ordered[i - 1];
                var cur = ordered[i];
                // Only compute QoQ delta if consecutive quarters are within ~130 days
                if ((cur.QuarterEndDate - prev.QuarterEndDate).TotalDays <= 135)
                {
                    cur.InstQoQDeltaPct = Math.Round(cur.InstitutionalPct - prev.InstitutionalPct, 2);
                    if (cur.FiiPct.HasValue && prev.FiiPct.HasValue)
                        cur.FiiQoQDeltaPct = Math.Round(cur.FiiPct.Value - prev.FiiPct.Value, 2);
                    if (cur.DiiPct.HasValue && prev.DiiPct.HasValue)
                        cur.DiiQoQDeltaPct = Math.Round(cur.DiiPct.Value - prev.DiiPct.Value, 2);
                    if (cur.PromoterPct.HasValue && prev.PromoterPct.HasValue)
                        cur.PromoterQoQDeltaPct = Math.Round(cur.PromoterPct.Value - prev.PromoterPct.Value, 2);
                }
            }
            result[kv.Key] = ordered;
        }

        return result;
    }

    private static bool TryParseXbrlFilenameDate(string filename, out DateTime date)
    {
        date = default;
        if (string.IsNullOrWhiteSpace(filename)) return false;
        // Format: SHP_126560_20087_11072018105850_WEB.xml -> token before _WEB is DDMMYYYYHHMMSS
        var parts = filename.Trim().Split('_');
        foreach (var part in parts)
        {
            if (part.Length >= 8 && part.Length <= 14 && part.All(char.IsDigit))
            {
                if (DateTime.TryParseExact(part[..8], "ddMMyyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)
                    && dt.Year >= 2005 && dt.Year <= 2030)
                {
                    date = dt.Date;
                    return true;
                }
            }
        }
        return false;
    }

    private static decimal? TryDec(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        return decimal.TryParse(s.Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    private void LoadShareholdingCsvIntoMemory()
    {
        if (!File.Exists(_shareholdingCsvPath)) return;
        try
        {
            var parsed = ParseShareholdingFlatCsv(File.ReadLines(_shareholdingCsvPath), _universeTickers);
            _shareholdingCache.Clear();
            foreach (var kv in parsed) _shareholdingCache[kv.Key] = kv.Value;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not parse shareholding_flat.csv");
        }
    }

    private void LoadIndexMembershipCsvIntoMemory()
    {
        if (!File.Exists(_indexMembershipCsvPath)) return;
        try
        {
            var map = new Dictionary<string, List<IndexMembershipInterval>>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in File.ReadLines(_indexMembershipCsvPath).Skip(1))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var cols = SplitCsvRespectingQuotes(line);
                if (cols.Count < 5) continue;
                string idxName = cols[1].Trim();
                if (!idxName.Equals("Nifty 500", StringComparison.OrdinalIgnoreCase)) continue;

                string sym = CleanTicker(cols[2]);
                if (string.IsNullOrEmpty(sym)) continue;
                if (!DateTime.TryParse(cols[3].Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var vf)) continue;
                DateTime? vt = null;
                if (!string.IsNullOrWhiteSpace(cols[4])
                    && DateTime.TryParse(cols[4].Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedVt))
                {
                    vt = parsedVt.Date;
                }

                if (!map.TryGetValue(sym, out var list))
                {
                    list = new List<IndexMembershipInterval>();
                    map[sym] = list;
                }
                list.Add(new IndexMembershipInterval
                {
                    IndexName = idxName,
                    Symbol = sym,
                    ValidFrom = vf.Date,
                    ValidTo = vt
                });
            }

            _nifty500MembershipCache.Clear();
            foreach (var kv in map) _nifty500MembershipCache[kv.Key] = kv.Value;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not parse index_membership_history.csv");
        }
    }

    public static List<(string Symbol, DeliveryBarRecord Record)> ParseBhavcopyDeliveryCsv(
        string csvContent,
        DateTime fallbackTradeDate,
        HashSet<string>? universeFilter = null)
    {
        var results = new List<(string, DeliveryBarRecord)>();
        if (string.IsNullOrWhiteSpace(csvContent)) return results;

        using var reader = new StringReader(csvContent);
        string? headerLine = reader.ReadLine();
        if (string.IsNullOrWhiteSpace(headerLine)) return results;

        var headers = headerLine.Split(',').Select(h => h.Trim().ToUpperInvariant()).ToArray();
        int idxSym = Array.IndexOf(headers, "SYMBOL");
        int idxSeries = Array.IndexOf(headers, "SERIES");
        int idxDate = Array.IndexOf(headers, "DATE1");
        int idxQty = Array.IndexOf(headers, "TTL_TRD_QNTY");
        int idxTurn = Array.IndexOf(headers, "TURNOVER_LACS");
        int idxTrades = Array.IndexOf(headers, "NO_OF_TRADES");
        int idxDelivQty = Array.IndexOf(headers, "DELIV_QTY");
        int idxDelivPer = Array.IndexOf(headers, "DELIV_PER");

        if (idxSym < 0 || idxDelivQty < 0 || idxDelivPer < 0) return results;

        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var cols = line.Split(',');
            if (cols.Length <= Math.Max(idxDelivQty, idxDelivPer)) continue;

            if (idxSeries >= 0)
            {
                string series = cols[idxSeries].Trim().ToUpperInvariant();
                if (series != "EQ" && series != "BE") continue;
            }

            string sym = CleanTicker(cols[idxSym]);
            if (string.IsNullOrEmpty(sym)) continue;
            if (universeFilter != null && universeFilter.Count > 0 && !universeFilter.Contains(sym)) continue;

            if (!long.TryParse(cols[idxDelivQty].Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out long delivQty)) continue;
            if (!decimal.TryParse(cols[idxDelivPer].Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out decimal delivPer)) continue;

            long ttlQty = idxQty >= 0 && long.TryParse(cols[idxQty].Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out long q) ? q : 0;
            decimal turnLacs = idxTurn >= 0 && decimal.TryParse(cols[idxTurn].Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out decimal t) ? t : 0m;
            long numTrades = idxTrades >= 0 && long.TryParse(cols[idxTrades].Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out long nt) ? nt : 0;

            DateTime tradeDate = fallbackTradeDate.Date;
            if (idxDate >= 0 && DateTime.TryParse(cols[idxDate].Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDt))
            {
                tradeDate = parsedDt.Date;
            }

            results.Add((sym, new DeliveryBarRecord
            {
                TradeDate = tradeDate,
                PublicationDate = tradeDate, // Published same evening after NSE close (~18:00 IST)
                TotalTradedQty = ttlQty,
                DeliveryQty = delivQty,
                DeliveryPct = Math.Clamp(delivPer, 0m, 100m),
                TurnoverLakhs = turnLacs,
                NumTrades = numTrades
            }));
        }

        return results;
    }

    public static List<InstitutionalDealRecord> ParseBulkOrBlockCsv(string csvContent, string dealType, DateTime fallbackPubDate)
    {
        var results = new List<InstitutionalDealRecord>();
        if (string.IsNullOrWhiteSpace(csvContent)) return results;

        using var reader = new StringReader(csvContent);
        string? headerLine = reader.ReadLine();
        if (string.IsNullOrWhiteSpace(headerLine)) return results;

        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var cols = SplitCsvRespectingQuotes(line);
            if (cols.Count < 7) continue;

            DateTime tradeDate = fallbackPubDate.Date;
            if (DateTime.TryParse(cols[0].Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDt))
            {
                tradeDate = parsedDt.Date;
            }

            string sym = CleanTicker(cols[1]);
            string client = cols[3].Trim();
            string side = cols[4].Trim().ToUpperInvariant().StartsWith("B", StringComparison.Ordinal) ? "BUY" : "SELL";
            long.TryParse(cols[5].Trim().Replace(",", ""), NumberStyles.Any, CultureInfo.InvariantCulture, out long qty);
            decimal.TryParse(cols[6].Trim().Replace(",", ""), NumberStyles.Any, CultureInfo.InvariantCulture, out decimal price);

            if (string.IsNullOrEmpty(sym) || qty <= 0) continue;

            results.Add(new InstitutionalDealRecord
            {
                TradeDate = tradeDate,
                PublicationDate = tradeDate, // Published same evening after market close
                Symbol = sym,
                ClientName = client,
                DealType = dealType,
                Side = side,
                Quantity = qty,
                Price = price,
                IsLongHorizonInstitution = IsLongHorizonInstitutionalClient(client)
            });
        }

        return results;
    }

    private async Task<int> ScrapeAndMergeBulkBlockDealsAsync(DateTime pubDateFallback, CancellationToken ct)
    {
        var incoming = new List<InstitutionalDealRecord>();

        foreach (var (url, type) in new[] { (BulkDealsUrl, "BULK"), (BlockDealsUrl, "BLOCK") })
        {
            try
            {
                using var resp = await _http.GetAsync(url, ct);
                if (!resp.IsSuccessStatusCode) continue;
                string csv = await resp.Content.ReadAsStringAsync(ct);
                incoming.AddRange(ParseBulkOrBlockCsv(csv, type, pubDateFallback));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "NSE {Type} deals scrape failed", type);
            }
        }

        if (incoming.Count == 0) return 0;

        // Deduplicate against existing archive by (TradeDate, Symbol, ClientName, DealType, Side, Quantity)
        var existingAll = _dealsCache.Values.SelectMany(v => v).ToList();
        var seen = new HashSet<string>(
            existingAll.Select(DealKey),
            StringComparer.OrdinalIgnoreCase);

        int added = 0;
        foreach (var deal in incoming)
        {
            if (seen.Add(DealKey(deal)))
            {
                existingAll.Add(deal);
                added++;
            }
        }

        if (added > 0)
        {
            existingAll.Sort((a, b) => a.TradeDate.CompareTo(b.TradeDate));
            _dealsCache.Clear();
            foreach (var grp in existingAll.GroupBy(d => d.Symbol, StringComparer.OrdinalIgnoreCase))
            {
                _dealsCache[grp.Key] = grp.OrderBy(d => d.TradeDate).ToList();
            }

            var sb = new StringBuilder();
            sb.AppendLine("TradeDate,PublicationDate,Symbol,ClientName,DealType,Side,Quantity,Price,IsLongHorizonInstitution");
            foreach (var d in existingAll)
            {
                string safeClient = d.ClientName.Replace("\"", "\"\"");
                sb.AppendLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "{0:yyyy-MM-dd},{1:yyyy-MM-dd},{2},\"{3}\",{4},{5},{6},{7:F2},{8}",
                    d.TradeDate, d.PublicationDate, d.Symbol, safeClient, d.DealType, d.Side, d.Quantity, d.Price, d.IsLongHorizonInstitution));
            }
            string tmp = _dealsCsvPath + ".tmp";
            await File.WriteAllTextAsync(tmp, sb.ToString(), ct);
            File.Move(tmp, _dealsCsvPath, overwrite: true);
        }

        return added;
    }

    private static string DealKey(InstitutionalDealRecord d)
        => $"{d.TradeDate:yyyy-MM-dd}|{d.Symbol}|{d.ClientName}|{d.DealType}|{d.Side}|{d.Quantity}";

    private void MergeAndSaveDeliveryForSymbol(string symbol, IEnumerable<DeliveryBarRecord> incoming)
    {
        var map = new Dictionary<DateTime, DeliveryBarRecord>();
        if (_deliveryCache.TryGetValue(symbol, out var existing))
        {
            foreach (var r in existing) map[r.TradeDate.Date] = r;
        }
        foreach (var r in incoming)
        {
            map[r.TradeDate.Date] = r;
        }

        var merged = map.Values.OrderBy(r => r.TradeDate).ToList();
        _deliveryCache[symbol] = merged;

        string path = Path.Combine(_deliveryDir, $"{symbol}.csv");
        var sb = new StringBuilder();
        sb.AppendLine("TradeDate,PublicationDate,TotalTradedQty,DeliveryQty,DeliveryPct,TurnoverLakhs,NumTrades");
        foreach (var r in merged)
        {
            sb.AppendLine(string.Format(
                CultureInfo.InvariantCulture,
                "{0:yyyy-MM-dd},{1:yyyy-MM-dd},{2},{3},{4:F2},{5:F2},{6}",
                r.TradeDate, r.PublicationDate, r.TotalTradedQty, r.DeliveryQty, r.DeliveryPct, r.TurnoverLakhs, r.NumTrades));
        }
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, sb.ToString());
        File.Move(tmp, path, overwrite: true);
    }

    private void LoadExistingArchiveIntoMemory()
    {
        try
        {
            if (Directory.Exists(_deliveryDir))
            {
                foreach (var file in Directory.EnumerateFiles(_deliveryDir, "*.csv"))
                {
                    string sym = Path.GetFileNameWithoutExtension(file);
                    var rows = new List<DeliveryBarRecord>();
                    foreach (var line in File.ReadLines(file).Skip(1))
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        var cols = line.Split(',');
                        if (cols.Length < 7) continue;
                        if (!DateTime.TryParse(cols[0], CultureInfo.InvariantCulture, DateTimeStyles.None, out var td)) continue;
                        if (!DateTime.TryParse(cols[1], CultureInfo.InvariantCulture, DateTimeStyles.None, out var pd)) pd = td;
                        long.TryParse(cols[2], NumberStyles.Any, CultureInfo.InvariantCulture, out long ttl);
                        long.TryParse(cols[3], NumberStyles.Any, CultureInfo.InvariantCulture, out long dq);
                        decimal.TryParse(cols[4], NumberStyles.Any, CultureInfo.InvariantCulture, out decimal dp);
                        decimal.TryParse(cols[5], NumberStyles.Any, CultureInfo.InvariantCulture, out decimal tl);
                        long.TryParse(cols[6], NumberStyles.Any, CultureInfo.InvariantCulture, out long nt);
                        rows.Add(new DeliveryBarRecord
                        {
                            TradeDate = td.Date,
                            PublicationDate = pd.Date,
                            TotalTradedQty = ttl,
                            DeliveryQty = dq,
                            DeliveryPct = dp,
                            TurnoverLakhs = tl,
                            NumTrades = nt
                        });
                    }
                    if (rows.Count > 0)
                    {
                        rows.Sort((a, b) => a.TradeDate.CompareTo(b.TradeDate));
                        _deliveryCache[sym] = rows;
                    }
                }
            }

            if (File.Exists(_dealsCsvPath))
            {
                foreach (var line in File.ReadLines(_dealsCsvPath).Skip(1))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    var cols = SplitCsvRespectingQuotes(line);
                    if (cols.Count < 9) continue;
                    if (!DateTime.TryParse(cols[0], CultureInfo.InvariantCulture, DateTimeStyles.None, out var td)) continue;
                    if (!DateTime.TryParse(cols[1], CultureInfo.InvariantCulture, DateTimeStyles.None, out var pd)) pd = td;
                    long.TryParse(cols[6], NumberStyles.Any, CultureInfo.InvariantCulture, out long qty);
                    decimal.TryParse(cols[7], NumberStyles.Any, CultureInfo.InvariantCulture, out decimal px);
                    bool.TryParse(cols[8], out bool isLongHorizon);
                    var rec = new InstitutionalDealRecord
                    {
                        TradeDate = td.Date,
                        PublicationDate = pd.Date,
                        Symbol = CleanTicker(cols[2]),
                        ClientName = cols[3],
                        DealType = cols[4],
                        Side = cols[5],
                        Quantity = qty,
                        Price = px,
                        IsLongHorizonInstitution = isLongHorizon
                    };
                    _dealsCache.GetOrAdd(rec.Symbol, _ => new List<InstitutionalDealRecord>()).Add(rec);
                }
            }

            LoadShareholdingCsvIntoMemory();
            LoadIndexMembershipCsvIntoMemory();

            if (File.Exists(_manifestPath))
            {
                var loaded = JsonSerializer.Deserialize<InstitutionalWarehouseManifest>(File.ReadAllText(_manifestPath));
                if (loaded != null) _manifest = loaded;
                // Keep shareholding/membership counts fresh even if CSVs were just added
                _manifest.ShareholdingSymbolsArchived = _shareholdingCache.Count;
                _manifest.ShareholdingQuartersArchived = _shareholdingCache.Values.Sum(v => v.Count);
                _manifest.IndexMembershipIntervalsArchived = _nifty500MembershipCache.Values.Sum(v => v.Count);
            }
            else if (_deliveryCache.Count > 0 || _dealsCache.Count > 0 || _shareholdingCache.Count > 0)
            {
                _manifest = BuildManifest(string.Empty, "Loaded local NSE & PIT institutional archive.");
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not load existing NSE institutional archive");
        }
    }

    private InstitutionalWarehouseManifest BuildManifest(string lastScrapedIstDate, string statusMessage)
    {
        var allDeliveryDates = _deliveryCache.Values.SelectMany(l => l.Select(r => r.TradeDate)).Distinct().OrderBy(d => d).ToList();
        var allDeals = _dealsCache.Values.SelectMany(l => l).ToList();
        var allShpDates = _shareholdingCache.Values.SelectMany(l => l.Select(r => r.QuarterEndDate)).OrderBy(d => d).ToList();
        return new InstitutionalWarehouseManifest
        {
            LastUpdatedUtc = DateTime.UtcNow,
            LastScrapedIstDate = string.IsNullOrEmpty(lastScrapedIstDate)
                ? (allDeliveryDates.Count > 0 ? allDeliveryDates[^1].ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : string.Empty)
                : lastScrapedIstDate,
            BhavcopyDaysArchived = allDeliveryDates.Count,
            SymbolsWithDelivery = _deliveryCache.Count,
            EarliestDeliveryDate = allDeliveryDates.Count > 0 ? allDeliveryDates[0].ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : string.Empty,
            LatestDeliveryDate = allDeliveryDates.Count > 0 ? allDeliveryDates[^1].ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : string.Empty,
            TotalBulkBlockDealsArchived = allDeals.Count,
            LongHorizonInstitutionalDeals = allDeals.Count(d => d.IsLongHorizonInstitution),
            LatestDealDate = allDeals.Count > 0 ? allDeals.Max(d => d.TradeDate).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : string.Empty,
            ShareholdingSymbolsArchived = _shareholdingCache.Count,
            ShareholdingQuartersArchived = allShpDates.Count,
            EarliestShareholdingDate = allShpDates.Count > 0 ? allShpDates[0].ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : string.Empty,
            LatestShareholdingDate = allShpDates.Count > 0 ? allShpDates[^1].ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : string.Empty,
            IndexMembershipIntervalsArchived = _nifty500MembershipCache.Values.Sum(v => v.Count),
            StatusMessage = statusMessage
        };
    }

    private HashSet<string> LoadCheckedDates()
    {
        if (!File.Exists(_doneDatesPath)) return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return File.ReadLines(_doneDatesPath)
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Select(l => l.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static HashSet<string> LoadUniverseTickers(string contentRootPath)
    {
        try
        {
            var universe = StockDataService.LoadStockUniverse(contentRootPath);
            return universe.Select(s => CleanTicker(s.Symbol)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static List<string> SplitCsvRespectingQuotes(string line)
    {
        var result = new List<string>();
        var sb = new StringBuilder();
        bool inQuotes = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '"')
            {
                if (inQuotes && i + 1 < line.Length && line[i + 1] == '"')
                {
                    sb.Append('"');
                    i++;
                }
                else inQuotes = !inQuotes;
            }
            else if (c == ',' && !inQuotes)
            {
                result.Add(sb.ToString());
                sb.Clear();
            }
            else sb.Append(c);
        }
        result.Add(sb.ToString());
        return result;
    }
}
