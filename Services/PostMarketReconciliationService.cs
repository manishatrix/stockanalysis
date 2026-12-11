using System.Text.Json;
using IndianStockAnalyzer.Models;
using IndianStockAnalyzer.Services.Evolution;

namespace IndianStockAnalyzer.Services;

public sealed class ReconciliationStatusSnapshot
{
    public bool IsRunning { get; set; }
    public string StatusMessage { get; set; } = "Scheduled daily at 4:10 PM IST (post-market)";
    public string LastReconciledTradingDateIst { get; set; } = string.Empty;
    public DateTime? LastCompletedUtc { get; set; }
    public DateTime NextScheduledRunIst { get; set; }
    public int LastDailyDeltaBarsAppended { get; set; }
    public int LastIntraday5mBarsAppended { get; set; }
    public int LastIntraday15mBarsAppended { get; set; }
    public double LastElapsedSeconds { get; set; }
    public string LastWeeklyHealthCheckDateIst { get; set; } = string.Empty;
    public string NextWeeklyHealthCheckDateIst { get; set; } = string.Empty;
    public string LastMonthlyFullEvolutionDateIst { get; set; } = string.Empty;
    public string NextMonthlyFullEvolutionDateIst { get; set; } = string.Empty;
    public string AutoPilotSummary { get; set; } = string.Empty;
    public IntradayWarehouseManifest IntradayWarehouse { get; set; } = new();
    public InstitutionalWarehouseManifest InstitutionalWarehouse { get; set; } = new();
}

public interface IPostMarketReconciliationService
{
    ReconciliationStatusSnapshot GetStatus();
    Task<ReconciliationStatusSnapshot> RunReconciliationNowAsync(bool includeIntraday = true, CancellationToken ct = default);
}

/// <summary>
/// Automated post-market reconciliation hosted service:
/// - Runs automatically every weekday at 4:10 PM IST (after NSE 3:30 PM close & Yahoo EOD settlement).
/// - Also performs an automatic catch-up shortly after app startup/10 AM restart if the latest
///   completed trading day was missed (e.g., computer was powered off at 4:10 PM yesterday).
/// - Reconciles both Daily (1999-present) AND permanent local 5m & 15m intraday datasets.
/// </summary>
public class PostMarketReconciliationService : BackgroundService, IPostMarketReconciliationService
{
    private static readonly TimeSpan PostMarketRunTimeIst = new(16, 10, 0); // 4:10 PM IST
    private const int WeeklyHealthCheckCadenceDays = 7;     // Weekly off-market walk-forward check
    private const int MonthlyFullEvolutionCadenceDays = 28; // ~20 NSE trading sessions (industry-standard monthly re-evolution)

    private readonly ILocalHistoricalDataStore _dailyStore;
    private readonly IIntradayHistoricalDataStore _intradayStore;
    private readonly IUniverseDataService _universeDataService;
    private readonly IInstitutionalDataScraperService? _institutionalScraper;
    private readonly IBreakoutSupportScreenerService? _breakoutScreener;
    private readonly IDailyMoversPatternService? _dailyMovers;
    private readonly IAlgoTradeEngineService? _algoTrade;
    private readonly INifty500RuleGaService? _ruleGaService;
    private readonly IEvolutionEngineService? _evolutionEngine;
    private readonly ISmartMoneyGaService? _smartMoneyGa;
    private readonly IWyckoffScreenerService? _wyckoffScreener;
    private readonly ILogger<PostMarketReconciliationService> _logger;
    private readonly string _statePath;
    private readonly SemaphoreSlim _runLock = new(1, 1);
    private ReconciliationStatusSnapshot _status = new();

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public PostMarketReconciliationService(
        ILocalHistoricalDataStore dailyStore,
        IIntradayHistoricalDataStore intradayStore,
        IUniverseDataService universeDataService,
        IHostEnvironment environment,
        ILogger<PostMarketReconciliationService> logger,
        IInstitutionalDataScraperService? institutionalScraper = null,
        IBreakoutSupportScreenerService? breakoutScreener = null,
        IDailyMoversPatternService? dailyMovers = null,
        IAlgoTradeEngineService? algoTrade = null,
        INifty500RuleGaService? ruleGaService = null,
        IEvolutionEngineService? evolutionEngine = null,
        ISmartMoneyGaService? smartMoneyGa = null,
        IWyckoffScreenerService? wyckoffScreener = null)
    {
        _dailyStore = dailyStore;
        _intradayStore = intradayStore;
        _universeDataService = universeDataService;
        _institutionalScraper = institutionalScraper;
        _breakoutScreener = breakoutScreener;
        _dailyMovers = dailyMovers;
        _algoTrade = algoTrade;
        _ruleGaService = ruleGaService;
        _evolutionEngine = evolutionEngine;
        _smartMoneyGa = smartMoneyGa;
        _wyckoffScreener = wyckoffScreener;
        _logger = logger;
        var dir = Path.Combine(environment.ContentRootPath, "data", "historical");
        Directory.CreateDirectory(dir);
        _statePath = Path.Combine(dir, "reconciliation_state.json");
        TryLoadState();
        SeedScheduleDatesFromExistingArtifacts();
        _status.IntradayWarehouse = _intradayStore.GetManifest();
        if (_institutionalScraper != null) _status.InstitutionalWarehouse = _institutionalScraper.GetManifest();
        RefreshAutoPilotScheduleMetadata(YahooFinanceMarketDataProvider.GetIstNow());
    }

    public ReconciliationStatusSnapshot GetStatus()
    {
        _status.IntradayWarehouse = _intradayStore.GetManifest();
        if (_institutionalScraper != null) _status.InstitutionalWarehouse = _institutionalScraper.GetManifest();
        RefreshAutoPilotScheduleMetadata(YahooFinanceMarketDataProvider.GetIstNow());
        return _status;
    }

    public async Task<ReconciliationStatusSnapshot> RunReconciliationNowAsync(bool includeIntraday = true, CancellationToken ct = default)
    {
        if (!await _runLock.WaitAsync(0, ct))
        {
            return GetStatus();
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            _status.IsRunning = true;
            _status.StatusMessage = "Reconciling Daily EOD bars across Nifty 500 + indices...";
            _logger.LogInformation("Starting post-market reconciliation (Daily EOD + 5m/15m intraday={IncludeIntraday}).", includeIntraday);

            await _dailyStore.EnsureSeededAsync(ct);

            var symbols = _universeDataService.GetUniverseConstituents()
                .Select(c => c.Symbol)
                .Concat(new[] { "^NSEI", "^CRSLDX", "^INDIAVIX" })
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var dailyManifest = await _dailyStore.SyncUniverseIncrementalAsync(
                symbols,
                forceDeltaSync: true,
                (done, total, msg) => _status.StatusMessage = $"Daily EOD reconciliation: {msg}",
                ct);

            _status.LastDailyDeltaBarsAppended = dailyManifest.DeltaBarsAppendedLastSync;

            if (includeIntraday)
            {
                _status.StatusMessage = "Appending latest 5m & 15m intraday candles to local permanent archive...";
                var intradayManifest = await _intradayStore.SyncUniverseIntradayAsync(
                    symbols,
                    new[] { "5m", "15m" },
                    (done, total, msg) => _status.StatusMessage = msg,
                    ct);

                _status.IntradayWarehouse = intradayManifest;
                _status.LastIntraday5mBarsAppended = intradayManifest.NewBarsAppendedLastRun5m;
                _status.LastIntraday15mBarsAppended = intradayManifest.NewBarsAppendedLastRun15m;
            }

            if (_institutionalScraper != null)
            {
                _status.StatusMessage = "Scraping NSE Bhavcopy Delivery % & Bulk/Block Deals archives...";
                try
                {
                    _status.InstitutionalWarehouse = await _institutionalScraper.SyncAsync(backfillTradingDays: 20, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception instEx)
                {
                    _logger.LogWarning(instEx, "Post-market NSE institutional scrape warning");
                }
            }

            sw.Stop();
            var latestTradingDate = GetLatestCompletedTradingDateIst(YahooFinanceMarketDataProvider.GetIstNow());
            _status.LastReconciledTradingDateIst = latestTradingDate.ToString("yyyy-MM-dd");
            _status.LastCompletedUtc = DateTime.UtcNow;
            _status.LastElapsedSeconds = Math.Round(sw.Elapsed.TotalSeconds, 1);
            _status.NextScheduledRunIst = ComputeNextScheduledRunIst(YahooFinanceMarketDataProvider.GetIstNow());
            _status.StatusMessage = $"Reconciled {_status.LastReconciledTradingDateIst} in {_status.LastElapsedSeconds:F1}s (+{_status.LastDailyDeltaBarsAppended:N0} daily, +{_status.LastIntraday5mBarsAppended:N0} 5m, +{_status.LastIntraday15mBarsAppended:N0} 15m bars).";

            await PersistStateAsync(ct);
            _logger.LogInformation("Post-market reconciliation finished: {Message}", _status.StatusMessage);

            // Auto-refresh downstream screeners so Breakout/Support, Daily Movers & AlgoTrade
            // are always up-to-date with finalized EOD bars without manual clicks.
            await RefreshDownstreamScreenersAsync(ct);

            // Autonomous Weekly (7d) & Monthly (~20 trading sessions / 28d) off-market walk-forward evolution
            await RunScheduledQuantMaintenanceIfDueAsync(ct);

            return GetStatus();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _status.StatusMessage = "Reconciliation cancelled on shutdown.";
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Post-market reconciliation encountered an error.");
            _status.StatusMessage = $"Reconciliation warning: {ex.Message}";
            return GetStatus();
        }
        finally
        {
            _status.IsRunning = false;
            _runLock.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Wait 45s after startup so web UI & dashboard respond instantaneously
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(45), stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        // 1. Startup / 10 AM restart catch-up: if latest completed trading session wasn't reconciled yet
        // (e.g., PC was turned off yesterday at 4:10 PM IST), reconcile now automatically!
        try
        {
            var istNow = YahooFinanceMarketDataProvider.GetIstNow();
            var expectedDateStr = GetLatestCompletedTradingDateIst(istNow).ToString("yyyy-MM-dd");
            if (!string.Equals(_status.LastReconciledTradingDateIst, expectedDateStr, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogInformation(
                    "Startup catch-up reconciliation needed (last={Last}, expected={Expected}). Running now...",
                    _status.LastReconciledTradingDateIst,
                    expectedDateStr);
                await RunReconciliationNowAsync(includeIntraday: true, stoppingToken);
            }
            else if (IsBreakoutScreenerStale())
            {
                _logger.LogInformation("Breakout/Support screener predates latest EOD reconciliation ({Date}). Auto-refreshing now...", expectedDateStr);
                await RefreshDownstreamScreenersAsync(stoppingToken);
            }

            // Also run any overdue Weekly / Monthly (20-trading-day) evolution silently if outside market hours
            await RunScheduledQuantMaintenanceIfDueAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Startup catch-up reconciliation failed (will retry at next 4:10 PM IST).");
        }

        // 2. Daily post-market loop (4:10 PM IST every weekday)
        while (!stoppingToken.IsCancellationRequested)
        {
            var istNow = YahooFinanceMarketDataProvider.GetIstNow();
            var nextRunIst = ComputeNextScheduledRunIst(istNow);
            _status.NextScheduledRunIst = nextRunIst;
            var delay = nextRunIst - istNow;
            if (delay < TimeSpan.FromMinutes(1)) delay = TimeSpan.FromMinutes(1);

            _logger.LogInformation("Next automated post-market reconciliation scheduled for {NextRunIst:yyyy-MM-dd HH:mm} IST.", nextRunIst);
            try
            {
                await Task.Delay(delay, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (stoppingToken.IsCancellationRequested) break;
            await RunReconciliationNowAsync(includeIntraday: true, stoppingToken);
        }
    }

    private bool IsBreakoutScreenerStale()
    {
        if (_breakoutScreener != null)
        {
            var report = _breakoutScreener.GetLatestReport();
            if (report == null) return true;
            if (_status.LastCompletedUtc.HasValue && report.GeneratedAtUtc < _status.LastCompletedUtc.Value)
                return true;
        }
        if (_ruleGaService != null)
        {
            var gaReport = _ruleGaService.GetLatestReport();
            if (gaReport != null && _status.LastCompletedUtc.HasValue && gaReport.GeneratedAtUtc < _status.LastCompletedUtc.Value)
                return true;
        }
        if (_smartMoneyGa != null)
        {
            var smReport = _smartMoneyGa.GetLatestReport();
            if (smReport == null || (_status.LastCompletedUtc.HasValue && smReport.GeneratedAtUtc < _status.LastCompletedUtc.Value))
                return true;
        }
        return false;
    }

    private async Task RefreshDownstreamScreenersAsync(CancellationToken ct)
    {
        if (_smartMoneyGa != null)
        {
            try
            {
                _logger.LogInformation("Auto-refreshing Smart Money Early Accumulation Opportunities (Age vs Remaining Life) on reconciled EOD + NSE Delivery data...");
                await _smartMoneyGa.RefreshLiveOpportunitiesAsync(forceRefresh: true, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { _logger.LogWarning(ex, "Auto Smart Money Early Accumulation daily refresh failed"); }
        }

        if (_ruleGaService != null)
        {
            try
            {
                _logger.LogInformation("Auto-re-scoring frozen 12-Gene Rule GA Top-K picks on reconciled EOD data...");
                await _ruleGaService.RefreshTodayPicksFromLatestDataAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { _logger.LogWarning(ex, "Auto 12-Gene Rule GA pick re-score failed"); }
        }

        if (_breakoutScreener != null)
        {
            try
            {
                _logger.LogInformation("Auto-running Breakout & Support Scan & Validate on reconciled EOD data...");
                await _breakoutScreener.RunScanAndValidateAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { _logger.LogWarning(ex, "Auto Breakout/Support screener refresh failed"); }
        }

        if (_dailyMovers != null)
        {
            try
            {
                await _dailyMovers.RecordTodayAndAnalyzeAsync(overlayLiveQuotes: false, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { _logger.LogWarning(ex, "Auto Daily Movers EOD refresh failed"); }
        }

        if (_wyckoffScreener != null)
        {
            try
            {
                _logger.LogInformation("Auto-refreshing Strict Wyckoff Screener on reconciled EOD data...");
                await _wyckoffScreener.ScanStrictWyckoffAsync(forceRefresh: true, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { _logger.LogWarning(ex, "Auto Strict Wyckoff screener refresh failed"); }
        }

        if (_algoTrade != null)
        {
            try
            {
                await _algoTrade.ScanAndAlertNowAsync(allowAutoDispatch: false, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { _logger.LogWarning(ex, "Auto AlgoTrade post-EOD watchlist refresh failed"); }
        }
    }

    private void SeedScheduleDatesFromExistingArtifacts()
    {
        var istNow = YahooFinanceMarketDataProvider.GetIstNow();
        if (string.IsNullOrWhiteSpace(_status.LastWeeklyHealthCheckDateIst))
        {
            var smUtc = _smartMoneyGa?.GetLatestReport()?.GeneratedAtUtc;
            var latestExpUtc = _evolutionEngine?.GetLatestCompletedExperiment()?.CompletedAtUtc;
            var bestUtc = smUtc ?? latestExpUtc;
            if (bestUtc.HasValue)
            {
                var istDt = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(bestUtc.Value, DateTimeKind.Utc), TimeZoneInfo.FindSystemTimeZoneById("India Standard Time"));
                _status.LastWeeklyHealthCheckDateIst = istDt.ToString("yyyy-MM-dd");
            }
        }
        if (string.IsNullOrWhiteSpace(_status.LastMonthlyFullEvolutionDateIst))
        {
            var latestExpUtc = _evolutionEngine?.GetLatestCompletedExperiment()?.CompletedAtUtc;
            var ruleUtc = _ruleGaService?.GetLatestReport()?.GeneratedAtUtc;
            var bestUtc = latestExpUtc ?? ruleUtc;
            if (bestUtc.HasValue)
            {
                var istDt = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(bestUtc.Value, DateTimeKind.Utc), TimeZoneInfo.FindSystemTimeZoneById("India Standard Time"));
                _status.LastMonthlyFullEvolutionDateIst = istDt.ToString("yyyy-MM-dd");
            }
            else
            {
                _status.LastMonthlyFullEvolutionDateIst = istNow.ToString("yyyy-MM-dd");
            }
        }
    }

    private void RefreshAutoPilotScheduleMetadata(DateTime istNow)
    {
        _status.NextScheduledRunIst = ComputeNextScheduledRunIst(istNow);
        _status.NextWeeklyHealthCheckDateIst = ComputeNextCadenceDateIst(istNow, _status.LastWeeklyHealthCheckDateIst, WeeklyHealthCheckCadenceDays);
        _status.NextMonthlyFullEvolutionDateIst = ComputeNextCadenceDateIst(istNow, _status.LastMonthlyFullEvolutionDateIst, MonthlyFullEvolutionCadenceDays);
        _status.AutoPilotSummary =
            $"🤖 Quant Auto-Pilot Active (Hands-Free) · Daily EOD Re-Score: {_status.NextScheduledRunIst:dd MMM HH:mm} IST · " +
            $"Weekly Walk-Forward Check: {_status.NextWeeklyHealthCheckDateIst} · " +
            $"Monthly Full Re-Evolution (20 Trading Days): {_status.NextMonthlyFullEvolutionDateIst} (always runs off-market)";
    }

    private async Task RunScheduledQuantMaintenanceIfDueAsync(CancellationToken ct)
    {
        var istNow = YahooFinanceMarketDataProvider.GetIstNow();
        if (IsNseMarketHoursIst(istNow)) return; // Never steal CPU/feeds during live NSE trading (09:10–15:40 IST)

        bool monthlyDue = IsMonthlyFullEvolutionDue(istNow, _status.LastMonthlyFullEvolutionDateIst);
        bool weeklyDue = !monthlyDue && IsWeeklyHealthCheckDue(istNow, _status.LastWeeklyHealthCheckDateIst);

        if (!monthlyDue && !weeklyDue) return;

        string todayIstStr = istNow.ToString("yyyy-MM-dd");

        if (monthlyDue)
        {
            _logger.LogInformation("Auto-Pilot: Monthly (~20 trading sessions) full walk-forward re-evolution is due. Running silently off-market...");
            _status.StatusMessage = "🤖 Auto-Pilot: Running scheduled monthly (~20 trading day) full walk-forward re-evolution off-market...";
            try
            {
                if (_ruleGaService != null)
                    await _ruleGaService.RunWalkForwardRuleGaAsync(null, ct);
                if (_smartMoneyGa != null)
                    await _smartMoneyGa.RunSmartMoneyGaAsync(ct);
                if (_evolutionEngine != null)
                    await _evolutionEngine.StartExperimentAsync(null, ct, ifNotRunning: true);

                _status.LastMonthlyFullEvolutionDateIst = todayIstStr;
                _status.LastWeeklyHealthCheckDateIst = todayIstStr;
                RefreshAutoPilotScheduleMetadata(YahooFinanceMarketDataProvider.GetIstNow());
                await PersistStateAsync(ct);
                await RefreshDownstreamScreenersAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Auto-Pilot monthly full re-evolution warning");
            }
            return;
        }

        if (weeklyDue)
        {
            _logger.LogInformation("Auto-Pilot: Weekly off-market walk-forward health check is due. Running silently...");
            _status.StatusMessage = "🤖 Auto-Pilot: Running scheduled weekly walk-forward health check & Smart Money calibration...";
            try
            {
                if (_smartMoneyGa != null)
                    await _smartMoneyGa.RunSmartMoneyGaAsync(ct);
                if (_evolutionEngine != null)
                    await _evolutionEngine.RefreshSavedElitesAsync(null, ct, ifNotRunning: true, maxEliteAgeDays: MonthlyFullEvolutionCadenceDays);

                _status.LastWeeklyHealthCheckDateIst = todayIstStr;
                RefreshAutoPilotScheduleMetadata(YahooFinanceMarketDataProvider.GetIstNow());
                await PersistStateAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Auto-Pilot weekly health check warning");
            }
        }
    }

    public static bool IsNseMarketHoursIst(DateTime istNow)
    {
        if (istNow.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) return false;
        return istNow.TimeOfDay >= new TimeSpan(9, 10, 0) && istNow.TimeOfDay <= new TimeSpan(15, 40, 0);
    }

    public static bool IsWeeklyHealthCheckDue(DateTime istNow, string? lastWeeklyDateIst)
    {
        if (IsNseMarketHoursIst(istNow)) return false;
        if (!DateTime.TryParseExact(lastWeeklyDateIst, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var lastDt))
            return true;
        return (istNow.Date - lastDt.Date).TotalDays >= WeeklyHealthCheckCadenceDays;
    }

    public static bool IsMonthlyFullEvolutionDue(DateTime istNow, string? lastMonthlyDateIst)
    {
        if (IsNseMarketHoursIst(istNow)) return false;
        if (!DateTime.TryParseExact(lastMonthlyDateIst, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var lastDt))
            return true;
        return (istNow.Date - lastDt.Date).TotalDays >= MonthlyFullEvolutionCadenceDays;
    }

    public static string ComputeNextCadenceDateIst(DateTime istNow, string? lastRunDateIst, int cadenceDays)
    {
        if (!DateTime.TryParseExact(lastRunDateIst, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var lastDt))
            return istNow.Date.ToString("yyyy-MM-dd");
        var next = lastDt.Date.AddDays(cadenceDays);
        if (next < istNow.Date) next = istNow.Date;
        return next.ToString("yyyy-MM-dd");
    }

    public static DateTime GetLatestCompletedTradingDateIst(DateTime istNow)
    {
        var d = istNow.Date;
        if (d.DayOfWeek == DayOfWeek.Saturday) return d.AddDays(-1);
        if (d.DayOfWeek == DayOfWeek.Sunday) return d.AddDays(-2);
        if (istNow.TimeOfDay >= PostMarketRunTimeIst) return d;

        // Before 4:10 PM IST on a weekday => previous trading day (Friday if Monday)
        return d.DayOfWeek == DayOfWeek.Monday ? d.AddDays(-3) : d.AddDays(-1);
    }

    public static DateTime ComputeNextScheduledRunIst(DateTime istNow)
    {
        var candidate = istNow.Date.Add(PostMarketRunTimeIst);
        if (istNow.DayOfWeek is >= DayOfWeek.Monday and <= DayOfWeek.Friday && istNow < candidate)
        {
            return candidate;
        }

        var nextDay = istNow.Date.AddDays(1);
        while (nextDay.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            nextDay = nextDay.AddDays(1);

        return nextDay.Add(PostMarketRunTimeIst);
    }

    private void TryLoadState()
    {
        try
        {
            if (File.Exists(_statePath))
            {
                var loaded = JsonSerializer.Deserialize<ReconciliationStatusSnapshot>(File.ReadAllText(_statePath));
                if (loaded != null)
                {
                    loaded.IsRunning = false;
                    _status = loaded;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not load reconciliation_state.json");
        }
    }

    private async Task PersistStateAsync(CancellationToken ct)
    {
        try
        {
            await File.WriteAllTextAsync(_statePath, JsonSerializer.Serialize(_status, JsonOpts), ct);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not persist reconciliation_state.json");
        }
    }
}
