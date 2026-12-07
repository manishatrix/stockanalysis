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
    public IntradayWarehouseManifest IntradayWarehouse { get; set; } = new();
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

    private readonly ILocalHistoricalDataStore _dailyStore;
    private readonly IIntradayHistoricalDataStore _intradayStore;
    private readonly IUniverseDataService _universeDataService;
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
        ILogger<PostMarketReconciliationService> logger)
    {
        _dailyStore = dailyStore;
        _intradayStore = intradayStore;
        _universeDataService = universeDataService;
        _logger = logger;
        var dir = Path.Combine(environment.ContentRootPath, "data", "historical");
        Directory.CreateDirectory(dir);
        _statePath = Path.Combine(dir, "reconciliation_state.json");
        TryLoadState();
        _status.IntradayWarehouse = _intradayStore.GetManifest();
        _status.NextScheduledRunIst = ComputeNextScheduledRunIst(YahooFinanceMarketDataProvider.GetIstNow());
    }

    public ReconciliationStatusSnapshot GetStatus()
    {
        _status.IntradayWarehouse = _intradayStore.GetManifest();
        _status.NextScheduledRunIst = ComputeNextScheduledRunIst(YahooFinanceMarketDataProvider.GetIstNow());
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

            sw.Stop();
            var latestTradingDate = GetLatestCompletedTradingDateIst(YahooFinanceMarketDataProvider.GetIstNow());
            _status.LastReconciledTradingDateIst = latestTradingDate.ToString("yyyy-MM-dd");
            _status.LastCompletedUtc = DateTime.UtcNow;
            _status.LastElapsedSeconds = Math.Round(sw.Elapsed.TotalSeconds, 1);
            _status.NextScheduledRunIst = ComputeNextScheduledRunIst(YahooFinanceMarketDataProvider.GetIstNow());
            _status.StatusMessage = $"Reconciled {_status.LastReconciledTradingDateIst} in {_status.LastElapsedSeconds:F1}s (+{_status.LastDailyDeltaBarsAppended:N0} daily, +{_status.LastIntraday5mBarsAppended:N0} 5m, +{_status.LastIntraday15mBarsAppended:N0} 15m bars).";

            await PersistStateAsync(ct);
            _logger.LogInformation("Post-market reconciliation finished: {Message}", _status.StatusMessage);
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
