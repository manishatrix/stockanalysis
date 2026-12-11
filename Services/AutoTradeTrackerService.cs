using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using IndianStockAnalyzer.Models;
using IndianStockAnalyzer.Services.Evolution;

namespace IndianStockAnalyzer.Services;

public interface IAutoTradeTrackerService
{
    AutoTradeTrackingReport GetTrackingReport();
    Task<AutoTradeTrackingReport> ExecuteMarketOpenBuyNowAsync(bool forceEvenIfAlreadyBoughtToday = false, CancellationToken ct = default);
    Task<AutoTradeTrackingReport> RefreshPricesAndCheckExitsAsync(CancellationToken ct = default);
    Task<AutoTradeTrackingReport> RunHistorical5d5PctComparisonAsync(CancellationToken ct = default);
    Task<AutoTradeTrackingReport> SetAutoEnabledAsync(bool enabled, CancellationToken ct = default);
    Task<AutoTradeTrackingReport> UpdateExitRuleAsync(int maxHoldTradingDays, decimal targetUpsidePct, CancellationToken ct = default);
}

/// <summary>
/// Automated "AutoTrade" User Profile Paper-Trading & Strategy Comparison Engine:
///   - Maintains user profile "autotrade" (data/users/autotrade.json) synced with open positions, paper trades & closed journal.
///   - Every weekday at NSE Market Open (9:16 AM IST), buys Top 5 Large/Liquid Breakout Momentum stocks
///     AND Top 5 Large/Liquid Support Zone Coil stocks at live current price.
///   - Monitors open positions every 5 minutes during NSE hours (9:15 AM - 3:35 PM IST):
///     sells immediately when +5.0% upside is hit OR after 5 trading days, whichever comes first.
///   - Tracks live % profit & runs a 6-year historical audit of this exact 5-day / +5% rule comparing
///     Breakout Momentum vs Support Zone Coil vs Combined 50/50.
/// </summary>
public class AutoTradeTrackerService : BackgroundService, IAutoTradeTrackerService
{
    public const string AutoTradeUserId = "autotrade";
    public const string AutoTradeDisplayName = "AutoTrade";

    private static readonly TimeSpan MarketOpenBuyTimeIst = new(9, 16, 0);   // 9:16 AM IST
    private static readonly TimeSpan MarketCloseTimeIst = new(15, 35, 0);    // 3:35 PM IST
    private static readonly DateTime DiscoveryEnd = new(2025, 2, 1);
    private static readonly DateTime OosStart = new(2025, 4, 25);
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

    private readonly IUserProfilePersistenceService _userProfileService;
    private readonly IBreakoutSupportScreenerService _screenerService;
    private readonly IMarketDataProvider _marketDataProvider;
    private readonly IUniverseDataService _universeDataService;
    private readonly IInstitutionalDataScraperService? _institutionalScraper;
    private readonly ILogger<AutoTradeTrackerService> _logger;
    private readonly string _ledgerPath;
    private readonly SemaphoreSlim _opLock = new(1, 1);
    private AutoTradeLedgerState _state = new();

    public bool IsRunning { get; private set; }
    public string StatusMessage { get; private set; } = "Scheduled: Daily Market Open (9:16 AM IST) buy + 5-min intraday +5% / 5-day exit monitor.";

    public AutoTradeTrackerService(
        IUserProfilePersistenceService userProfileService,
        IBreakoutSupportScreenerService screenerService,
        IMarketDataProvider marketDataProvider,
        IUniverseDataService universeDataService,
        IHostEnvironment environment,
        ILogger<AutoTradeTrackerService> logger,
        IInstitutionalDataScraperService? institutionalScraper = null)
    {
        _userProfileService = userProfileService;
        _screenerService = screenerService;
        _marketDataProvider = marketDataProvider;
        _universeDataService = universeDataService;
        _institutionalScraper = institutionalScraper;
        _logger = logger;

        var dir = Path.Combine(environment.ContentRootPath, "data", "evolution");
        Directory.CreateDirectory(dir);
        _ledgerPath = Path.Combine(dir, "autotrade_ledger.json");
        TryLoadLedger();
    }

    public AutoTradeTrackingReport GetTrackingReport()
    {
        return BuildReportSnapshot();
    }

    public async Task<AutoTradeTrackingReport> SetAutoEnabledAsync(bool enabled, CancellationToken ct = default)
    {
        await _opLock.WaitAsync(ct);
        try
        {
            _state.AutoEnabled = enabled;
            StatusMessage = enabled
                ? $"AutoTrade ENABLED: Buys Top-5 Evo+EarlySM/Breakout + Top-5 Support+DownDayInst at 9:16 AM IST (Exit: +{_state.TargetUpsidePct:F0}% or {_state.MaxHoldTradingDays} trading days)."
                : "AutoTrade PAUSED: Automatic daily buys paused (manual triggers still available).";
            await PersistLedgerAsync(ct);
            return BuildReportSnapshot();
        }
        finally
        {
            _opLock.Release();
        }
    }

    public async Task<AutoTradeTrackingReport> UpdateExitRuleAsync(int maxHoldTradingDays, decimal targetUpsidePct, CancellationToken ct = default)
    {
        await _opLock.WaitAsync(ct);
        try
        {
            IsRunning = true;
            _state.MaxHoldTradingDays = Math.Clamp(maxHoldTradingDays, 3, 90);
            _state.TargetUpsidePct = Math.Clamp(targetUpsidePct, 0m, 50m); // 0 = Uncapped
            decimal targetMult = _state.TargetUpsidePct > 0m ? (1m + _state.TargetUpsidePct / 100m) : 1.50m;
            foreach (var open in _state.Trades.Where(t => !t.IsClosed))
                open.TargetPrice = _state.TargetUpsidePct > 0m ? Math.Round(open.EntryPrice * targetMult, 2) : 0m;

            StatusMessage = $"Updated AutoTrade exit rule to {_state.MaxHoldTradingDays}D / {(_state.TargetUpsidePct > 0m ? $"+{_state.TargetUpsidePct:F0}%" : "Uncapped")} — re-running 6-year comparison...";
            await RunHistoricalComparisonInternalAsync(ct);
            await PersistLedgerAsync(ct);
            await SyncToAutoTradeUserProfileAsync(ct);
            StatusMessage = $"Active rule: {_state.MaxHoldTradingDays} trading days or {(_state.TargetUpsidePct > 0m ? $"+{_state.TargetUpsidePct:F0}% target" : "Uncapped")}, whichever comes first.";
            return BuildReportSnapshot();
        }
        finally
        {
            IsRunning = false;
            _opLock.Release();
        }
    }

    public async Task<AutoTradeTrackingReport> ExecuteMarketOpenBuyNowAsync(bool forceEvenIfAlreadyBoughtToday = false, CancellationToken ct = default)
    {
        await _opLock.WaitAsync(ct);
        try
        {
            IsRunning = true;
            DateTime nowIst = YahooFinanceMarketDataProvider.GetIstNow();
            string todayIst = nowIst.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            if (!forceEvenIfAlreadyBoughtToday && string.Equals(_state.LastBuyDateIst, todayIst, StringComparison.Ordinal))
            {
                StatusMessage = $"Already executed market-open buys for {todayIst}.";
                return BuildReportSnapshot();
            }

            // Ensure "autotrade" user profile exists on disk
            await _userProfileService.SelectOrCreateUserAsync(AutoTradeDisplayName, ct);

            // First check exits on existing open trades so freed slots are accurate
            StatusMessage = "AutoTrade: Checking +5% / 5-day exits on existing open positions...";
            await CheckExitsInternalAsync(nowIst, ct);

            // Refresh screener to get latest Top 5 Breakout Momentum & Top 5 Support Zone Coils
            StatusMessage = "AutoTrade: Refreshing Breakout Momentum & Support Zone Coil rankings...";
            var screener = _screenerService.GetLatestReport();
            if (screener == null || (DateTime.UtcNow - screener.GeneratedAtUtc).TotalHours >= 6)
            {
                screener = await _screenerService.RunScanAndValidateAsync(ct);
            }

            int topN = Math.Clamp(_state.TopNPerBucket, 1, 10);
            decimal targetMult = 1m + (_state.TargetUpsidePct / 100m);

            var openBreakoutSyms = new HashSet<string>(
                _state.Trades.Where(t => !t.IsClosed && t.StrategyBucket == "Breakout").Select(t => t.Symbol),
                StringComparer.OrdinalIgnoreCase);
            var openSupportSyms = new HashSet<string>(
                _state.Trades.Where(t => !t.IsClosed && t.StrategyBucket == "SupportCoil").Select(t => t.Symbol),
                StringComparer.OrdinalIgnoreCase);

            // Track open positions per NSE Sector to enforce Module 10 Max-2-Per-Sector concentration cap
            var sectorCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var open in _state.Trades.Where(t => !t.IsClosed))
            {
                string secKey = string.IsNullOrWhiteSpace(open.Sector) ? "Other" : open.Sector.Trim();
                sectorCounts[secKey] = sectorCounts.GetValueOrDefault(secKey, 0) + 1;
            }
            const int maxPerSector = 2;
            decimal wReg = screener.RegimeExposureMultiplier > 0m ? Math.Clamp(screener.RegimeExposureMultiplier, 0.25m, 1.0m) : 1.0m;
            const decimal tradingCapitalInr = 1_000_000m;
            decimal riskBudgetInr = tradingCapitalInr * 0.01m * wReg; // Fixed Fractional ATR Risk Sizing: Capital * 1% * w_reg

            // Pick Top 5 Large/Liquid Confirmed Breakouts / Evo+EarlySM (enforcing Max 2 per Sector)
            var boCandidates = new List<BreakoutScreenerItem>();
            foreach (var p in screener.BreakoutMomentumPicks
                .Where(p => !openBreakoutSyms.Contains(p.Symbol))
                .OrderByDescending(p => p.LiquidityBucket == "Large/Liquid")
                .ThenByDescending(p => p.BreakoutBucket == "Confirmed Breakout")
                .ThenByDescending(p => p.IsEvoEarlySmartMoney)
                .ThenBy(p => p.Rank))
            {
                if (boCandidates.Count >= topN) break;
                string secKey = string.IsNullOrWhiteSpace(p.Sector) ? "Other" : p.Sector.Trim();
                if (sectorCounts.GetValueOrDefault(secKey, 0) >= maxPerSector) continue;
                sectorCounts[secKey] = sectorCounts.GetValueOrDefault(secKey, 0) + 1;
                boCandidates.Add(p);
            }

            // Pick Top 5 Large/Liquid Support Zone Coils (prioritizing Validated Down-Day Inst Floor & enforcing Max 2 per Sector)
            var supCandidates = new List<SupportCoilScreenerItem>();
            foreach (var p in screener.SupportCoilPicks
                .Where(p => !openSupportSyms.Contains(p.Symbol))
                .OrderByDescending(p => p.LiquidityBucket == "Large/Liquid")
                .ThenByDescending(p => p.HasDownDayInstAccum)
                .ThenBy(p => p.Rank))
            {
                if (supCandidates.Count >= topN) break;
                string secKey = string.IsNullOrWhiteSpace(p.Sector) ? "Other" : p.Sector.Trim();
                if (sectorCounts.GetValueOrDefault(secKey, 0) >= maxPerSector) continue;
                sectorCounts[secKey] = sectorCounts.GetValueOrDefault(secKey, 0) + 1;
                supCandidates.Add(p);
            }

            StatusMessage = $"AutoTrade (w_reg={wReg:F2}, Max {maxPerSector}/Sector): Fetching live prices for {boCandidates.Count} Breakout + {supCandidates.Count} Support Coil picks...";
            int boughtBo = 0, boughtSup = 0;

            foreach (var pick in boCandidates)
            {
                decimal fillPrice = await FetchCurrentMarketPriceAsync(pick.Symbol, pick.CurrentPrice, ct);
                if (fillPrice <= 0m) continue;
                decimal structStop = pick.StopLossPrice > 0m && pick.StopLossPrice < fillPrice
                    ? pick.StopLossPrice
                    : Math.Round(fillPrice * 0.94m, 2);
                decimal riskPerShare = Math.Max(fillPrice * 0.03m, fillPrice - structStop);
                decimal atrShares = Math.Floor(riskBudgetInr / riskPerShare);
                decimal maxNotionalShares = Math.Floor(60_000m / fillPrice);
                decimal qty = Math.Max(1m, Math.Min(Math.Max(1m, atrShares), Math.Max(1m, maxNotionalShares)));
                decimal notional = Math.Round(qty * fillPrice, 2);

                _state.Trades.Add(new AutoTradeRecord
                {
                    Id = $"AT-BO-{todayIst}-{pick.Symbol.Replace(".NS", "")}-{Guid.NewGuid().ToString("N")[..5]}",
                    StrategyBucket = "Breakout",
                    ScreenerRank = pick.Rank,
                    ScreenerScore = pick.MomentumCarryScore,
                    Symbol = pick.Symbol,
                    CompanyName = pick.CompanyName,
                    Sector = pick.Sector,
                    EntryDateIst = todayIst,
                    EntryTimeUtc = DateTime.UtcNow,
                    EntryPrice = fillPrice,
                    StructuralFloor = structStop,
                    TargetPrice = Math.Round(fillPrice * targetMult, 2),
                    Quantity = qty,
                    AllocatedNotionalInr = notional,
                    RegimeMultiplierAtEntry = wReg,
                    LastPrice = fillPrice,
                    HighestPriceSeen = fillPrice,
                    TradingDaysHeld = 0,
                    IsClosed = false,
                    ExitReason = "Open",
                    GrossReturnPct = 0m,
                    NetReturnPct = -_state.RoundTripCostPct,
                    NetPnlInr = Math.Round(notional * (-_state.RoundTripCostPct / 100m), 2)
                });
                boughtBo++;
            }

            foreach (var pick in supCandidates)
            {
                decimal fillPrice = await FetchCurrentMarketPriceAsync(pick.Symbol, pick.CurrentPrice, ct);
                if (fillPrice <= 0m) continue;
                decimal structStop = pick.StopLossPrice > 0m && pick.StopLossPrice < fillPrice
                    ? pick.StopLossPrice
                    : (pick.SupportFloorPrice > 0m && pick.SupportFloorPrice < fillPrice
                        ? Math.Round(pick.SupportFloorPrice * 0.985m, 2)
                        : Math.Round(fillPrice * 0.94m, 2));
                decimal riskPerShare = Math.Max(fillPrice * 0.03m, fillPrice - structStop);
                decimal atrShares = Math.Floor(riskBudgetInr / riskPerShare);
                decimal maxNotionalShares = Math.Floor(60_000m / fillPrice);
                decimal qty = Math.Max(1m, Math.Min(Math.Max(1m, atrShares), Math.Max(1m, maxNotionalShares)));
                decimal notional = Math.Round(qty * fillPrice, 2);

                _state.Trades.Add(new AutoTradeRecord
                {
                    Id = $"AT-SUP-{todayIst}-{pick.Symbol.Replace(".NS", "")}-{Guid.NewGuid().ToString("N")[..5]}",
                    StrategyBucket = "SupportCoil",
                    ScreenerRank = pick.Rank,
                    ScreenerScore = pick.SupportReadinessScore,
                    Symbol = pick.Symbol,
                    CompanyName = pick.CompanyName,
                    Sector = pick.Sector,
                    EntryDateIst = todayIst,
                    EntryTimeUtc = DateTime.UtcNow,
                    EntryPrice = fillPrice,
                    StructuralFloor = structStop,
                    TargetPrice = Math.Round(fillPrice * targetMult, 2),
                    Quantity = qty,
                    AllocatedNotionalInr = notional,
                    RegimeMultiplierAtEntry = wReg,
                    LastPrice = fillPrice,
                    HighestPriceSeen = fillPrice,
                    TradingDaysHeld = 0,
                    IsClosed = false,
                    ExitReason = "Open",
                    GrossReturnPct = 0m,
                    NetReturnPct = -_state.RoundTripCostPct,
                    NetPnlInr = Math.Round(notional * (-_state.RoundTripCostPct / 100m), 2)
                });
                boughtSup++;
            }

            _state.LastBuyDateIst = todayIst;
            _state.LastMonitorCheckUtc = DateTime.UtcNow;

            // Also ensure the 6-year historical 5-day / +5% rule comparison is populated
            if (_state.OosBacktest == null || _state.DiscoveryBacktest == null)
            {
                StatusMessage = "AutoTrade: Running 6-year historical simulation of the exact 5-day / +5% rule...";
                await RunHistoricalComparisonInternalAsync(ct);
            }

            await PersistLedgerAsync(ct);
            await SyncToAutoTradeUserProfileAsync(ct);

            StatusMessage = $"Executed {todayIst} open buys: +{boughtBo} Breakout Momentum, +{boughtSup} Support Zone Coil (Exit: +{_state.TargetUpsidePct:F0}% or {_state.MaxHoldTradingDays} trading days).";
            return BuildReportSnapshot();
        }
        finally
        {
            IsRunning = false;
            _opLock.Release();
        }
    }

    public async Task<AutoTradeTrackingReport> RefreshPricesAndCheckExitsAsync(CancellationToken ct = default)
    {
        await _opLock.WaitAsync(ct);
        try
        {
            IsRunning = true;
            DateTime nowIst = YahooFinanceMarketDataProvider.GetIstNow();
            int closedNow = await CheckExitsInternalAsync(nowIst, ct);
            _state.LastMonitorCheckUtc = DateTime.UtcNow;
            await PersistLedgerAsync(ct);
            await SyncToAutoTradeUserProfileAsync(ct);

            int openCnt = _state.Trades.Count(t => !t.IsClosed);
            StatusMessage = closedNow > 0
                ? $"Checked {nowIst:HH:mm} IST: Closed {closedNow} trade(s) (+5% target or 5-day exit); {openCnt} open."
                : $"Prices updated {nowIst:HH:mm} IST: {openCnt} open trades monitored (0 exits triggered).";
            return BuildReportSnapshot();
        }
        finally
        {
            IsRunning = false;
            _opLock.Release();
        }
    }

    public async Task<AutoTradeTrackingReport> RunHistorical5d5PctComparisonAsync(CancellationToken ct = default)
    {
        await _opLock.WaitAsync(ct);
        try
        {
            IsRunning = true;
            StatusMessage = "Simulating exact 5-day / +5% exit rule (Breakout vs Support Coil vs Combined) across 6 years of Nifty 500...";
            await RunHistoricalComparisonInternalAsync(ct);
            await PersistLedgerAsync(ct);
            StatusMessage = "Updated 6-year historical comparison (Chasing Breakout Momentum vs Support Zone Coil vs Combined).";
            return BuildReportSnapshot();
        }
        finally
        {
            IsRunning = false;
            _opLock.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // On startup: ensure the "autotrade" user profile exists and seed historical comparison if missing
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(8), stoppingToken);
            await _userProfileService.SelectOrCreateUserAsync(AutoTradeDisplayName, stoppingToken);
            if (_state.OosBacktest == null)
            {
                await RunHistorical5d5PctComparisonAsync(stoppingToken);
            }
            await SyncToAutoTradeUserProfileAsync(stoppingToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "AutoTrade startup initialization note");
        }

        // Main loop: checks every 5 minutes during IST weekdays
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                DateTime nowIst = YahooFinanceMarketDataProvider.GetIstNow();
                bool isWeekday = nowIst.DayOfWeek != DayOfWeek.Saturday && nowIst.DayOfWeek != DayOfWeek.Sunday;
                string todayIst = nowIst.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

                if (isWeekday && _state.AutoEnabled)
                {
                    // 1. Daily Market-Open Buy Window (9:16 AM - 3:20 PM IST catch-up if missed at exact 9:16 AM)
                    if (nowIst.TimeOfDay >= MarketOpenBuyTimeIst
                        && nowIst.TimeOfDay <= new TimeSpan(15, 20, 0)
                        && !string.Equals(_state.LastBuyDateIst, todayIst, StringComparison.Ordinal))
                    {
                        _logger.LogInformation("AutoTrade triggering daily market-open Top-5 Breakout + Top-5 Support Coil buy for {Date}.", todayIst);
                        await ExecuteMarketOpenBuyNowAsync(forceEvenIfAlreadyBoughtToday: false, stoppingToken);
                    }
                    // 2. Intraday +5% Target & 5-Day Time-Exit Monitor (9:15 AM - 3:40 PM IST)
                    else if (nowIst.TimeOfDay >= new TimeSpan(9, 15, 0)
                             && nowIst.TimeOfDay <= new TimeSpan(15, 40, 0)
                             && _state.Trades.Any(t => !t.IsClosed))
                    {
                        await RefreshPricesAndCheckExitsAsync(stoppingToken);
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "AutoTrade background scheduler tick encountered an error.");
            }

            try
            {
                await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task<int> CheckExitsInternalAsync(DateTime nowIst, CancellationToken ct)
    {
        var openTrades = _state.Trades.Where(t => !t.IsClosed).ToList();
        if (openTrades.Count == 0) return 0;

        string todayIst = nowIst.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        DateTime todayDate = nowIst.Date;
        int closedCount = 0;

        // Fetch unique symbols once
        var uniqueSyms = openTrades.Select(t => t.Symbol).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var priceMap = new Dictionary<string, (decimal Last, decimal DayHigh)>(StringComparer.OrdinalIgnoreCase);

        foreach (var sym in uniqueSyms)
        {
            var quote = await FetchLatestQuoteDetailAsync(sym, ct);
            if (quote.Last > 0m) priceMap[sym] = quote;
        }

        foreach (var trade in openTrades)
        {
            DateTime entryDt = DateTime.TryParseExact(trade.EntryDateIst, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
                ? parsed.Date
                : todayDate;

            int tradingDays = CountTradingDaysBetween(entryDt, todayDate);
            trade.TradingDaysHeld = tradingDays;

            decimal curPrice = trade.LastPrice;
            decimal dayHigh = trade.LastPrice;
            if (priceMap.TryGetValue(trade.Symbol, out var q))
            {
                curPrice = q.Last;
                dayHigh = Math.Max(q.Last, q.DayHigh);
            }

            if (curPrice <= 0m) continue;
            trade.LastPrice = curPrice;
            if (dayHigh > trade.HighestPriceSeen) trade.HighestPriceSeen = dayHigh;

            // Check target upside hit FIRST (when TargetUpsidePct > 0; 0 = Uncapped hold to MaxHoldTradingDays)
            bool hasTarget = _state.TargetUpsidePct > 0m && trade.TargetPrice > 0m;
            bool hitTarget = hasTarget && (curPrice >= trade.TargetPrice
                || (tradingDays >= 1 && dayHigh >= trade.TargetPrice));

            // Whichever comes first: target upside OR MaxHoldTradingDays!
            if (hitTarget)
            {
                decimal exitPx = curPrice >= trade.TargetPrice ? curPrice : trade.TargetPrice;
                CloseTrade(trade, exitPx, todayIst, $"Target +{_state.TargetUpsidePct:F0}% Hit");
                closedCount++;
            }
            else if (tradingDays >= _state.MaxHoldTradingDays)
            {
                CloseTrade(trade, curPrice, todayIst, $"{_state.MaxHoldTradingDays}-Day Time Exit");
                closedCount++;
            }
            else
            {
                // Update mark-to-market unrealized return
                decimal gross = (curPrice - trade.EntryPrice) / trade.EntryPrice * 100m;
                decimal net = gross - _state.RoundTripCostPct;
                trade.GrossReturnPct = Math.Round(gross, 2);
                trade.NetReturnPct = Math.Round(net, 2);
                trade.NetPnlInr = Math.Round(trade.AllocatedNotionalInr * (net / 100m), 2);
            }
        }

        return closedCount;
    }

    private void CloseTrade(AutoTradeRecord trade, decimal exitPrice, string exitDateIst, string reason)
    {
        trade.IsClosed = true;
        trade.ExitDateIst = exitDateIst;
        trade.ExitTimeUtc = DateTime.UtcNow;
        trade.ExitPrice = Math.Round(exitPrice, 2);
        trade.LastPrice = Math.Round(exitPrice, 2);
        trade.ExitReason = reason;

        decimal gross = trade.EntryPrice > 0m ? (exitPrice - trade.EntryPrice) / trade.EntryPrice * 100m : 0m;
        decimal net = gross - _state.RoundTripCostPct;
        trade.GrossReturnPct = Math.Round(gross, 2);
        trade.NetReturnPct = Math.Round(net, 2);
        trade.NetPnlInr = Math.Round(trade.AllocatedNotionalInr * (net / 100m), 2);
    }

    /// <summary>
    /// Synchronizes all open & closed AutoTrade records directly into data/users/autotrade.json
    /// so switching to user profile "AutoTrade" displays live positions, paper trades & trade journal seamlessly.
    /// </summary>
    private async Task SyncToAutoTradeUserProfileAsync(CancellationToken ct)
    {
        var profile = await _userProfileService.SelectOrCreateUserAsync(AutoTradeDisplayName, ct);
        profile.RiskSettings ??= new UserRiskSettings();
        profile.RiskSettings.Capital = 1_000_000m; // ₹10L paper tracking capital (50 slots × ₹20k max concurrent)

        profile.PortfolioPositions = _state.Trades
            .Where(t => !t.IsClosed)
            .OrderByDescending(t => t.EntryDateIst)
            .ThenBy(t => t.StrategyBucket)
            .ThenBy(t => t.ScreenerRank)
            .Select(t =>
            {
                decimal floor = t.StructuralFloor > 0m && t.StructuralFloor < t.EntryPrice
                    ? t.StructuralFloor
                    : Math.Round(t.EntryPrice * 0.94m, 2);
                decimal oneR = Math.Max(t.EntryPrice * 0.02m, t.EntryPrice - floor);
                return new UserPortfolioPosition
                {
                    Id = t.Id,
                    Symbol = t.Symbol,
                    Name = t.CompanyName,
                    Sector = t.Sector,
                    BuyPrice = t.EntryPrice,
                    Quantity = t.Quantity,
                    Style = "positional",
                    OpenedAt = t.EntryDateIst,
                    MaxHoldDays = _state.MaxHoldTradingDays,
                    InitialStopLoss = floor,
                    TrailingStopLoss = floor,
                    Target1 = t.TargetPrice > 0m ? t.TargetPrice : Math.Round(t.EntryPrice + oneR * 2.0m, 2),
                    Target2 = Math.Round(t.EntryPrice + oneR * 3.0m, 2),
                    HighestPriceSeen = t.HighestPriceSeen,
                    PlanLocked = true,
                    Bucket = "trading",
                    StrategyTag = t.StrategyBucket,
                    StructuralFloor = floor,
                    EntryTimestampUtc = t.EntryTimeUtc,
                    Notes = $"[AutoTrade:{t.StrategyBucket}] Rank #{t.ScreenerRank} (Score {t.ScreenerScore}, w_reg={t.RegimeMultiplierAtEntry:F2}) · Exit: {(_state.TargetUpsidePct > 0m ? $"+{_state.TargetUpsidePct:F0}% or " : "")}{_state.MaxHoldTradingDays}D"
                };
            })
            .ToList();

        profile.PaperTrades = _state.Trades
            .Where(t => !t.IsClosed)
            .OrderByDescending(t => t.EntryDateIst)
            .Select(t => new UserPaperTrade
            {
                Id = t.Id,
                Symbol = t.Symbol,
                Style = t.StrategyBucket == "Breakout" ? "breakout" : "support-coil",
                EntryPrice = t.EntryPrice,
                CurrentPrice = t.LastPrice,
                StopLoss = Math.Round(t.EntryPrice * 0.94m, 2),
                Target1 = t.TargetPrice,
                Quantity = t.Quantity,
                OpenedAt = t.EntryDateIst,
                Notes = $"[{t.StrategyBucket}] #{t.ScreenerRank} · Day {t.TradingDaysHeld}/{_state.MaxHoldTradingDays} · Net {t.NetReturnPct:+0.00;-0.00}%"
            })
            .ToList();

        profile.JournalEntries = _state.Trades
            .Where(t => t.IsClosed)
            .OrderByDescending(t => t.ExitDateIst)
            .ThenByDescending(t => t.ExitTimeUtc)
            .Take(250)
            .Select(t => new UserJournalEntry
            {
                Id = t.Id,
                ClosedDate = t.ExitDateIst ?? t.EntryDateIst,
                Symbol = t.Symbol,
                Style = t.StrategyBucket == "Breakout" ? "breakout" : "support-coil",
                Quantity = t.Quantity,
                EntryPrice = t.EntryPrice,
                ExitPrice = t.ExitPrice ?? t.LastPrice,
                NetPnl = t.NetPnlInr,
                RMultiple = Math.Round(t.NetReturnPct / 5.0m, 2),
                Notes = $"[{t.StrategyBucket}] {t.ExitReason} in {t.TradingDaysHeld}d · Gross {t.GrossReturnPct:+0.00;-0.00}% · Net {t.NetReturnPct:+0.00;-0.00}%"
            })
            .ToList();

        await _userProfileService.SaveUserAsync(AutoTradeUserId, profile, ct);
    }

    /// <summary>
    /// Simulates the EXACT user rule historically across 6 years of Nifty 500 OHLCV + Bhavcopy:
    /// Buy Top-5 Breakout Momentum & Top-5 Support Zone Coils at next-day Open,
    /// sell immediately on intraday High >= Entry * 1.05 (+5% target) OR at Close on Day 5, whichever comes first,
    /// net of 0.38% NSE round-trip transaction + impact costs.
    /// </summary>
    private async Task RunHistoricalComparisonInternalAsync(CancellationToken ct)
    {
        var dataset = await _universeDataService.LoadAndValidateUniverseAsync("max", null, ct);
        var (disc, oos) = SimulateHistorical5d5PctRule(dataset, _institutionalScraper, _state.TopNPerBucket, (double)_state.TargetUpsidePct, _state.MaxHoldTradingDays, (double)_state.RoundTripCostPct, ct);
        _state.DiscoveryBacktest = disc;
        _state.OosBacktest = oos;
    }

    public static (AutoTradeRuleBacktestComparison Discovery, AutoTradeRuleBacktestComparison Oos) SimulateHistorical5d5PctRule(
        UniverseHistoricalDataset dataset,
        IInstitutionalDataScraperService? scraper,
        int topNPerDay = 5,
        double targetPct = 5.0,
        int maxHoldDays = 5,
        double roundTripCostPct = 0.38,
        CancellationToken ct = default)
    {
        var benchmark = dataset.BenchmarkNifty50Quotes;
        var defaultGenome = new SmartMoneyGaGenome();
        double targetMult = targetPct > 0.0 ? (1.0 + targetPct / 100.0) : 0.0;

        // Precompute cross-sectional 74th-percentile 60D return threshold per date (for Evolution Lab MomRank >= 74%)
        var ret60ByDate = new Dictionary<DateTime, List<double>>();
        foreach (var kv in dataset.Stocks)
        {
            var qs = kv.Value.Quotes;
            if (qs == null || qs.Count < 270) continue;
            var slice = qs.Count > 1550 ? qs.GetRange(qs.Count - 1550, 1550) : qs;
            for (int i = 60; i < slice.Count - maxHoldDays - 2; i++)
            {
                DateTime dt = slice[i].Date.Date;
                if (dt < new DateTime(2020, 12, 1)) continue;
                if (scraper != null && !scraper.WasInNifty500OnDate(kv.Key, dt)) continue;
                double c0 = (double)slice[i - 60].Close, c1 = (double)slice[i].Close;
                if (c0 <= 0 || c1 <= 0) continue;
                if (!ret60ByDate.TryGetValue(dt, out var lst)) { lst = new List<double>(); ret60ByDate[dt] = lst; }
                lst.Add((c1 / c0 - 1.0) * 100.0);
            }
        }
        var mom74ByDate = new Dictionary<DateTime, double>(ret60ByDate.Count);
        foreach (var (dt, lst) in ret60ByDate)
        {
            if (lst.Count < 30) continue;
            lst.Sort();
            mom74ByDate[dt] = lst[(int)(lst.Count * 0.74)];
        }

        // Collect daily candidate signals across all stocks (keyed by Date)
        var boCandByDate = new ConcurrentDictionary<DateTime, ConcurrentBag<(string Symbol, double Score, double Entry, double Exit, int Days, bool HitTarget, DateTime ExitDate)>>();
        var supCandByDate = new ConcurrentDictionary<DateTime, ConcurrentBag<(string Symbol, double Score, double Entry, double Exit, int Days, bool HitTarget, DateTime ExitDate)>>();

        Parallel.ForEach(dataset.Stocks, kv =>
        {
            ct.ThrowIfCancellationRequested();
            var qs = kv.Value.Quotes;
            if (qs == null || qs.Count < 270) return;
            var slice = qs.Count > 1550 ? qs.GetRange(qs.Count - 1550, 1550) : qs;
            int n = slice.Count;

            var deliv = scraper?.GetDeliverySeries(kv.Key) ?? new List<DeliveryBarRecord>();
            var shp = scraper?.GetShareholdingHistory(kv.Key) ?? new List<ShareholdingQuarterRecord>();
            var features = SmartMoneyDetectorService.ComputeCausalFeatures(slice, benchmark, defaultGenome, out _, deliv, null, shp);

            var closes = new double[n];
            var highs = new double[n];
            var lows = new double[n];
            var opens = new double[n];
            for (int i = 0; i < n; i++)
            {
                opens[i] = (double)slice[i].Open;
                highs[i] = (double)slice[i].High;
                lows[i] = (double)slice[i].Low;
                closes[i] = (double)slice[i].Close;
            }

            var rsi = ComputeRsi14(closes);
            var macd = ComputeMacdHist(closes);
            var sma200 = ComputeSma(closes, 200);

            for (int i = 250; i < n - maxHoldDays - 2; i++)
            {
                DateTime sigDate = slice[i].Date.Date;
                bool inDisc = sigDate >= new DateTime(2020, 12, 15) && sigDate <= DiscoveryEnd;
                bool inOos = sigDate >= OosStart;
                if (!inDisc && !inOos) continue;
                if (scraper != null && !scraper.WasInNifty500OnDate(kv.Key, sigDate)) continue;

                var f = features[i];
                double c = closes[i];
                if (c <= 0) continue;

                string liq = SmartMoneyLabelerService.ClassifyLiquidityBucket(f.MedianDailyTurnoverCr);
                if (liq != "Large/Liquid") continue;
                if (f.PriorPublishedPromoterQoQDelta.HasValue && f.PriorPublishedPromoterQoQDelta.Value < -1.0) continue;
                if (f.DeliveryPct.HasValue && f.RelVol >= 2.0 && (f.DeliveryPctZScore ?? 0) < -1.0) continue;

                int entryIdx = i + 1;
                double entryPx = opens[entryIdx] > 0 ? opens[entryIdx] : closes[i];
                if (entryPx <= 0) continue;

                // Bucket 1: Validated Evolution Lab Stage-2 Momentum + Early Smart Money (Day 0-5 / Down-Day Inst / Quiet 15D) OR Fresh 50D Breakout
                double ret60 = closes[i - 60] > 0 ? (c / closes[i - 60] - 1.0) * 100.0 : 0.0;
                double ret5 = closes[i - 5] > 0 ? (c / closes[i - 5] - 1.0) * 100.0 : 0.0;
                bool passesMom74 = mom74ByDate.TryGetValue(sigDate, out double m74) && ret60 >= m74;
                bool passesEvoBase = c > sma200[i] && passesMom74 && rsi[i] >= 36.5 && rsi[i] <= 78.0 && f.RelVol >= 0.84;

                bool earlySm05 = f.DeliveryPct.HasValue && f.DeliveryPct.Value >= 40.0 && f.ChurnRatio <= 1.0
                    && f.CumDeliverySurge5d >= 1.30 && ret5 >= -3.0 && ret5 <= 5.5 && f.Clv >= 0.50;
                bool ddrsSm = f.DeliveryPct.HasValue && f.DeliveryPct.Value >= 42.0 && f.ChurnRatio <= 1.0
                    && f.CumDeliverySurge5d >= 1.15 && f.DownDayRsPct >= 0.35;
                bool quiet15Sm = f.DeliveryPct.HasValue && f.DeliveryPct.Value >= 40.0 && f.ChurnRatio <= 1.0
                    && f.CumDeliverySurge15d >= 1.20 && f.ExtFromSma20Pct >= -4.0 && f.ExtFromSma20Pct <= 6.0;

                bool isEvoEarlySm = passesEvoBase && (earlySm05 || ddrsSm || quiet15Sm);

                if (isEvoEarlySm)
                {
                    var (exitPx, daysHeld, hitTgt, exitIdx) = SimulateSingleTrade5d5Pct(opens, highs, closes, entryIdx, entryPx, targetMult, maxHoldDays);
                    double score = ret60 + f.DownDayRsPct * 8.0 + (f.CumDeliverySurge5d - 1.0) * 15.0 + (f.DeliveryPct ?? 45.0) * 0.3;
                    boCandByDate.GetOrAdd(sigDate, _ => new()).Add((kv.Key, score, entryPx, exitPx, daysHeld, hitTgt, slice[exitIdx].Date.Date));
                }

                // Bucket 2: Validated Support Zone Coil + Down-Day Institutional Support + Fresh Delivery
                var (supFloor, _, touches) = ComputeSupportFloor(lows, i, 90);
                double distSup = supFloor > 0 ? (c - supFloor) / supFloor * 100.0 : 99.0;
                double ret20 = closes[i - 20] > 0 ? (c / closes[i - 20] - 1.0) * 100.0 : 0.0;
                bool rsiTurn = rsi[i] >= 35.0 && rsi[i] <= 60.0 && rsi[i] > rsi[i - 4] + 1.8;
                bool macdRise = macd[i] > macd[i - 1] && macd[i - 1] > macd[i - 2];
                bool higherLow = true;
                for (int k = i - 7; k <= i; k++) if (lows[k] <= supFloor * 1.005) { higherLow = false; break; }
                bool isSupInst = touches >= 2 && distSup >= 0.2 && distSup <= 7.5 && lows[i] >= supFloor * 0.99
                    && ret20 >= -10.0 && ret20 <= 6.5 && c >= sma200[i] * 0.97
                    && ((f.Clv >= 0.52 && (rsiTurn || macdRise)) || higherLow)
                    && f.DownDayRsPct >= 0.30
                    && f.DeliveryPct.HasValue && f.DeliveryPct.Value >= 42.0 && f.ChurnRatio <= 1.0
                    && f.CumDeliverySurge5d >= 1.15;

                if (isSupInst)
                {
                    var (exitPx, daysHeld, hitTgt, exitIdx) = SimulateSingleTrade5d5Pct(opens, highs, closes, entryIdx, entryPx, targetMult, maxHoldDays);
                    double score = touches * 6.0 + (f.DeliveryPct ?? 48.0) * 0.5 + f.DownDayRsPct * 10.0 + (f.CumDeliverySurge5d - 1.0) * 15.0;
                    supCandByDate.GetOrAdd(sigDate, _ => new()).Add((kv.Key, score, entryPx, exitPx, daysHeld, hitTgt, slice[exitIdx].Date.Date));
                }
            }
        });

        var disc = BuildBacktestComparison("Discovery (2020-12 to 2025-02)", boCandByDate, supCandByDate, d => d <= DiscoveryEnd, topNPerDay, roundTripCostPct);
        var oos = BuildBacktestComparison("Unseen OOS (2025-04 to Latest)", boCandByDate, supCandByDate, d => d >= OosStart, topNPerDay, roundTripCostPct);
        return (disc, oos);
    }

    private static (double ExitPx, int DaysHeld, bool HitTarget, int ExitIdx) SimulateSingleTrade5d5Pct(
        double[] opens, double[] highs, double[] closes, int entryIdx, double entryPx, double targetMult, int maxHoldDays)
    {
        int maxIdx = Math.Min(closes.Length - 1, entryIdx + maxHoldDays);
        if (targetMult > 1.0)
        {
            double targetPx = entryPx * targetMult;
            for (int k = entryIdx; k <= maxIdx; k++)
            {
                if (opens[k] >= targetPx)
                    return (opens[k], Math.Max(1, k - entryIdx), true, k);
                if (highs[k] >= targetPx)
                    return (targetPx, Math.Max(1, k - entryIdx), true, k);
            }
        }
        return (closes[maxIdx], Math.Max(1, maxIdx - entryIdx), false, maxIdx);
    }

    private static AutoTradeRuleBacktestComparison BuildBacktestComparison(
        string periodLabel,
        ConcurrentDictionary<DateTime, ConcurrentBag<(string Symbol, double Score, double Entry, double Exit, int Days, bool HitTarget, DateTime ExitDate)>> boByDate,
        ConcurrentDictionary<DateTime, ConcurrentBag<(string Symbol, double Score, double Entry, double Exit, int Days, bool HitTarget, DateTime ExitDate)>> supByDate,
        Func<DateTime, bool> dateFilter,
        int topN,
        double costPct)
    {
        var boTrades = new List<(double Gross, double Net, int Days, bool HitTarget)>();
        var supTrades = new List<(double Gross, double Net, int Days, bool HitTarget)>();
        var boOpenUntil = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        var supOpenUntil = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        foreach (var kv in boByDate.Where(kv => dateFilter(kv.Key)).OrderBy(kv => kv.Key))
        {
            int taken = 0;
            foreach (var t in kv.Value.OrderByDescending(x => x.Score))
            {
                if (taken >= topN) break;
                if (boOpenUntil.TryGetValue(t.Symbol, out var until) && kv.Key <= until) continue;
                boOpenUntil[t.Symbol] = t.ExitDate;
                taken++;
                double gross = (t.Exit / t.Entry - 1.0) * 100.0;
                boTrades.Add((gross, gross - costPct, t.Days, t.HitTarget));
            }
        }
        foreach (var kv in supByDate.Where(kv => dateFilter(kv.Key)).OrderBy(kv => kv.Key))
        {
            int taken = 0;
            foreach (var t in kv.Value.OrderByDescending(x => x.Score))
            {
                if (taken >= topN) break;
                if (supOpenUntil.TryGetValue(t.Symbol, out var until) && kv.Key <= until) continue;
                supOpenUntil[t.Symbol] = t.ExitDate;
                taken++;
                double gross = (t.Exit / t.Entry - 1.0) * 100.0;
                supTrades.Add((gross, gross - costPct, t.Days, t.HitTarget));
            }
        }

        var combTrades = boTrades.Concat(supTrades).ToList();
        var boM = ComputeSimulatedMetrics("Breakout Momentum (Top 5/d)", boTrades);
        var supM = ComputeSimulatedMetrics("Support Zone Coil (Top 5/d)", supTrades);
        var combM = ComputeSimulatedMetrics("Combined 50/50 (All 10/d)", combTrades);

        var ranked = new[] { ("Chasing Breakout Momentum", boM), ("Support Zone Coil", supM), ("Combined 50/50", combM) }
            .OrderByDescending(x => x.Item2.AvgNetReturnPct)
            .ThenByDescending(x => x.Item2.ProfitFactor)
            .ToList();

        string winner = ranked[0].Item2.TotalTrades == 0 ? "Insufficient Data" : ranked[0].Item1;
        string verdict = boM.TotalTrades == 0 && supM.TotalTrades == 0
            ? "Insufficient historical trades in this window."
            : $"{winner} led on net expectancy: Breakout {boM.AvgNetReturnPct:+0.00;-0.00}%/trade ({boM.TargetHitRatePct:F0}% hit +5%, PF {boM.ProfitFactor:F2}, n={boM.TotalTrades}) vs Support Coil {supM.AvgNetReturnPct:+0.00;-0.00}%/trade ({supM.TargetHitRatePct:F0}% hit +5%, PF {supM.ProfitFactor:F2}, n={supM.TotalTrades}) vs Combined {combM.AvgNetReturnPct:+0.00;-0.00}%/trade (PF {combM.ProfitFactor:F2}).";

        return new AutoTradeRuleBacktestComparison
        {
            PeriodLabel = periodLabel,
            BreakoutMetrics = boM,
            SupportCoilMetrics = supM,
            CombinedMetrics = combM,
            WinnerLabel = winner,
            Verdict = verdict
        };
    }

    private static AutoTradeBucketMetrics ComputeSimulatedMetrics(string name, List<(double Gross, double Net, int Days, bool HitTarget)> trades)
    {
        if (trades.Count == 0) return new AutoTradeBucketMetrics { BucketName = name };
        int n = trades.Count;
        int hits = trades.Count(t => t.HitTarget);
        int wins = trades.Count(t => t.Net > 0);
        double avgGross = trades.Average(t => t.Gross);
        double avgNet = trades.Average(t => t.Net);
        double gainSum = trades.Where(t => t.Net > 0).Sum(t => t.Net);
        double lossSum = Math.Abs(trades.Where(t => t.Net < 0).Sum(t => t.Net));
        double pf = lossSum > 1e-6 ? gainSum / lossSum : (gainSum > 0 ? 5.0 : 0.0);
        // Realistic portfolio % return assuming 25 concurrent slots (5/day × 5 days = 100% deployed, each trade = 4% weight)
        double portfolioCumPct = trades.Sum(t => t.Net * 0.04);

        return new AutoTradeBucketMetrics
        {
            BucketName = name,
            TotalTrades = n,
            ClosedTrades = n,
            Target5PctHits = hits,
            TimeExit5dCount = n - hits,
            TargetHitRatePct = Math.Round((decimal)((double)hits / n * 100.0), 1),
            WinRatePct = Math.Round((decimal)((double)wins / n * 100.0), 1),
            AvgGrossReturnPct = Math.Round((decimal)avgGross, 2),
            AvgNetReturnPct = Math.Round((decimal)avgNet, 2),
            RealizedProfitPct = Math.Round((decimal)portfolioCumPct, 2),
            TotalNetProfitPct = Math.Round((decimal)portfolioCumPct, 2),
            ProfitFactor = Math.Round((decimal)Math.Min(9.99, pf), 2),
            AvgHoldDays = Math.Round((decimal)trades.Average(t => t.Days), 1)
        };
    }

    private AutoTradeTrackingReport BuildReportSnapshot()
    {
        var boTrades = _state.Trades.Where(t => t.StrategyBucket == "Breakout").ToList();
        var supTrades = _state.Trades.Where(t => t.StrategyBucket == "SupportCoil").ToList();

        var liveBo = ComputeLiveBucketMetrics("Breakout Momentum (Top 5/day)", boTrades);
        var liveSup = ComputeLiveBucketMetrics("Support Zone Coil (Top 5/day)", supTrades);
        var liveComb = ComputeLiveBucketMetrics("Combined 50/50 (All 10/day)", _state.Trades);

        int totalClosed = liveComb.ClosedTrades;
        string liveWinner;
        string liveVerdict;
        if (_state.Trades.Count == 0)
        {
            liveWinner = "Awaiting First Market Open";
            liveVerdict = "No live trades yet. Click 'Execute Today's Open Buy Now' or wait for 9:16 AM IST market open.";
        }
        else if (totalClosed < 10)
        {
            var leader = liveBo.TotalNetProfitPct > liveSup.TotalNetProfitPct + 0.15m ? "Chasing Breakout Momentum (early)"
                : liveSup.TotalNetProfitPct > liveBo.TotalNetProfitPct + 0.15m ? "Support Zone Coil (early)"
                : "Combined 50/50 (tied early)";
            liveWinner = leader;
            liveVerdict = $"Early live sample ({_state.Trades.Count} total, {totalClosed} closed): Breakout {liveBo.TotalNetProfitPct:+0.00;-0.00}% vs Support Coil {liveSup.TotalNetProfitPct:+0.00;-0.00}% vs Combined {liveComb.TotalNetProfitPct:+0.00;-0.00}%. Need >= 20 closed trades for statistical confidence; see 6-Year OOS Backtest below.";
        }
        else
        {
            var best = new[] { ("Chasing Breakout Momentum", liveBo), ("Support Zone Coil", liveSup), ("Combined 50/50", liveComb) }
                .OrderByDescending(x => x.Item2.AvgNetReturnPct)
                .First();
            liveWinner = best.Item1;
            liveVerdict = $"{liveWinner} is leading live ({totalClosed} closed trades): Breakout {liveBo.TotalNetProfitPct:+0.00;-0.00}% (Win {liveBo.WinRatePct:F0}%, +5% hits {liveBo.TargetHitRatePct:F0}%) vs Support Coil {liveSup.TotalNetProfitPct:+0.00;-0.00}% (Win {liveSup.WinRatePct:F0}%, +5% hits {liveSup.TargetHitRatePct:F0}%) vs Combined {liveComb.TotalNetProfitPct:+0.00;-0.00}%.";
        }

        return new AutoTradeTrackingReport
        {
            UserId = _state.UserId,
            DisplayName = _state.DisplayName,
            AutoEnabled = _state.AutoEnabled,
            IsRunning = IsRunning,
            StatusMessage = StatusMessage,
            LastBuyDateIst = _state.LastBuyDateIst,
            LastMonitorCheckUtc = _state.LastMonitorCheckUtc,
            NextScheduledMarketOpenIst = ComputeNextMarketOpenIst(YahooFinanceMarketDataProvider.GetIstNow()).ToString("yyyy-MM-dd HH:mm 'IST'"),
            TopNPerBucket = _state.TopNPerBucket,
            TargetUpsidePct = _state.TargetUpsidePct,
            MaxHoldTradingDays = _state.MaxHoldTradingDays,
            AllocationPerTradeInr = _state.AllocationPerTradeInr,
            LiveBreakout = liveBo,
            LiveSupportCoil = liveSup,
            LiveCombined = liveComb,
            LiveComparisonWinner = liveWinner,
            LiveComparisonVerdict = liveVerdict,
            DiscoveryBacktest = _state.DiscoveryBacktest,
            OosBacktest = _state.OosBacktest,
            OpenTrades = _state.Trades.Where(t => !t.IsClosed).OrderByDescending(t => t.EntryDateIst).ThenBy(t => t.StrategyBucket).ThenBy(t => t.ScreenerRank).ToList(),
            ClosedTrades = _state.Trades.Where(t => t.IsClosed).OrderByDescending(t => t.ExitDateIst).ThenByDescending(t => t.ExitTimeUtc).Take(150).ToList()
        };
    }

    private static AutoTradeBucketMetrics ComputeLiveBucketMetrics(string name, List<AutoTradeRecord> trades)
    {
        if (trades.Count == 0) return new AutoTradeBucketMetrics { BucketName = name };
        var open = trades.Where(t => !t.IsClosed).ToList();
        var closed = trades.Where(t => t.IsClosed).ToList();
        int hits = closed.Count(t => t.ExitReason.Contains("Target", StringComparison.OrdinalIgnoreCase));
        int wins = closed.Count(t => t.NetReturnPct > 0m);
        decimal deployed = trades.Sum(t => t.AllocatedNotionalInr);
        decimal realizedPnl = closed.Sum(t => t.NetPnlInr);
        decimal unrealizedPnl = open.Sum(t => t.NetPnlInr);
        decimal totalPnl = realizedPnl + unrealizedPnl;
        decimal gainSum = closed.Where(t => t.NetPnlInr > 0m).Sum(t => t.NetPnlInr);
        decimal lossSum = Math.Abs(closed.Where(t => t.NetPnlInr < 0m).Sum(t => t.NetPnlInr));
        decimal pf = lossSum > 0.01m ? Math.Round(gainSum / lossSum, 2) : (gainSum > 0m ? 5.0m : 0m);

        return new AutoTradeBucketMetrics
        {
            BucketName = name,
            TotalTrades = trades.Count,
            OpenTrades = open.Count,
            ClosedTrades = closed.Count,
            Target5PctHits = hits,
            TimeExit5dCount = closed.Count - hits,
            TargetHitRatePct = closed.Count > 0 ? Math.Round((decimal)hits / closed.Count * 100m, 1) : 0m,
            WinRatePct = closed.Count > 0 ? Math.Round((decimal)wins / closed.Count * 100m, 1) : 0m,
            AvgGrossReturnPct = Math.Round(trades.Average(t => t.GrossReturnPct), 2),
            AvgNetReturnPct = Math.Round(trades.Average(t => t.NetReturnPct), 2),
            RealizedProfitPct = deployed > 0m ? Math.Round(realizedPnl / deployed * 100m, 2) : 0m,
            UnrealizedProfitPct = deployed > 0m ? Math.Round(unrealizedPnl / deployed * 100m, 2) : 0m,
            TotalNetProfitPct = deployed > 0m ? Math.Round(totalPnl / deployed * 100m, 2) : 0m,
            TotalNetPnlInr = Math.Round(totalPnl, 2),
            TotalCapitalDeployedInr = Math.Round(deployed, 2),
            ProfitFactor = Math.Min(9.99m, pf),
            AvgHoldDays = closed.Count > 0 ? Math.Round((decimal)closed.Average(t => t.TradingDaysHeld), 1) : 0m
        };
    }

    private async Task<decimal> FetchCurrentMarketPriceAsync(string symbol, decimal fallbackPrice, CancellationToken ct)
    {
        var q = await FetchLatestQuoteDetailAsync(symbol, ct);
        return q.Last > 0m ? q.Last : fallbackPrice;
    }

    private async Task<(decimal Last, decimal DayHigh)> FetchLatestQuoteDetailAsync(string symbol, CancellationToken ct)
    {
        try
        {
            var chart = await _marketDataProvider.FetchChartAsync(symbol, "5d", includeExtendedData: false, ct);
            if (chart.CurrentPrice > 0m)
            {
                decimal hi = chart.DayHigh > 0m ? chart.DayHigh : chart.CurrentPrice;
                return (Math.Round(chart.CurrentPrice, 2), Math.Round(hi, 2));
            }
            if (chart.DailyQuotes.Count > 0)
            {
                var last = chart.DailyQuotes[^1];
                return (Math.Round(last.Close, 2), Math.Round(Math.Max(last.Close, last.High), 2));
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Live quote fallback for {Symbol}", symbol);
        }
        return (0m, 0m);
    }

    public static int CountTradingDaysBetween(DateTime startDate, DateTime endDate)
    {
        if (endDate <= startDate) return 0;
        int days = 0;
        for (var d = startDate.AddDays(1); d <= endDate; d = d.AddDays(1))
        {
            if (d.DayOfWeek != DayOfWeek.Saturday && d.DayOfWeek != DayOfWeek.Sunday)
                days++;
        }
        return days;
    }

    private static DateTime ComputeNextMarketOpenIst(DateTime nowIst)
    {
        DateTime candidate = nowIst.Date.Add(MarketOpenBuyTimeIst);
        if (nowIst.TimeOfDay >= MarketOpenBuyTimeIst) candidate = candidate.AddDays(1);
        while (candidate.DayOfWeek == DayOfWeek.Saturday || candidate.DayOfWeek == DayOfWeek.Sunday)
            candidate = candidate.AddDays(1);
        return candidate;
    }

    private static (double Floor, double Ceiling, int Touches) ComputeSupportFloor(double[] lows, int idx, int lookback)
    {
        int start = Math.Max(0, idx - lookback);
        int end = Math.Max(start + 10, idx - 4);
        int len = end - start;
        if (len < 15) return (0.0, 0.0, 0);
        var sorted = new double[len];
        Array.Copy(lows, start, sorted, 0, len);
        Array.Sort(sorted);
        double floor = sorted[Math.Max(0, (int)(len * 0.05))];
        if (floor <= 0) return (0.0, 0.0, 0);
        int touches = 0, lastT = -100;
        for (int k = start; k < Math.Max(start, idx - 2); k++)
        {
            if (Math.Abs(lows[k] - floor) / floor * 100.0 <= 3.5 && k - lastT >= 6)
            {
                touches++;
                lastT = k;
            }
        }
        return (floor, 0.0, touches);
    }

    private static double[] ComputeRsi14(double[] closes)
    {
        int n = closes.Length;
        var rsi = new double[n];
        Array.Fill(rsi, 50.0);
        if (n <= 14) return rsi;
        double gs = 0, ls = 0;
        for (int i = 1; i <= 14; i++) { double d = closes[i] - closes[i - 1]; if (d > 0) gs += d; else ls -= d; }
        double ag = gs / 14.0, al = ls / 14.0;
        rsi[14] = al < 1e-9 ? 100.0 : 100.0 - 100.0 / (1.0 + ag / al);
        for (int i = 15; i < n; i++)
        {
            double d = closes[i] - closes[i - 1];
            ag = (ag * 13.0 + (d > 0 ? d : 0.0)) / 14.0;
            al = (al * 13.0 + (d < 0 ? -d : 0.0)) / 14.0;
            rsi[i] = al < 1e-9 ? 100.0 : 100.0 - 100.0 / (1.0 + ag / al);
        }
        return rsi;
    }

    private static double[] ComputeMacdHist(double[] closes)
    {
        int n = closes.Length;
        var h = new double[n];
        if (n == 0) return h;
        double e12 = closes[0], e26 = closes[0], sig = 0;
        for (int i = 1; i < n; i++)
        {
            e12 += (closes[i] - e12) * (2.0 / 13.0);
            e26 += (closes[i] - e26) * (2.0 / 27.0);
            double m = e12 - e26;
            sig += (m - sig) * (2.0 / 10.0);
            h[i] = m - sig;
        }
        return h;
    }

    private static double[] ComputeSma(double[] closes, int period)
    {
        int n = closes.Length;
        var s = new double[n];
        double sum = 0;
        for (int i = 0; i < n; i++)
        {
            sum += closes[i];
            if (i >= period) sum -= closes[i - period];
            s[i] = sum / Math.Min(i + 1, period);
        }
        return s;
    }

    private async Task PersistLedgerAsync(CancellationToken ct)
    {
        try
        {
            await File.WriteAllTextAsync(_ledgerPath, JsonSerializer.Serialize(_state, JsonOpts), ct);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not persist autotrade_ledger.json");
        }
    }

    private void TryLoadLedger()
    {
        try
        {
            if (File.Exists(_ledgerPath))
            {
                var loaded = JsonSerializer.Deserialize<AutoTradeLedgerState>(File.ReadAllText(_ledgerPath), JsonOpts);
                if (loaded != null)
                {
                    // Normalize any legacy fractional share counts to real NSE integer shares
                    foreach (var t in loaded.Trades)
                    {
                        if (t.Quantity != Math.Truncate(t.Quantity))
                        {
                            t.Quantity = Math.Max(1m, Math.Round(t.Quantity, 0));
                            t.AllocatedNotionalInr = Math.Round(t.Quantity * t.EntryPrice, 2);
                        }
                    }
                    _state = loaded;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not load autotrade_ledger.json");
        }
    }
}
