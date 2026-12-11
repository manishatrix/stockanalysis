using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using IndianStockAnalyzer.Models;
using IndianStockAnalyzer.Services.Evolution;

namespace IndianStockAnalyzer.Services;

public interface IStrategyArenaService
{
    StrategyArenaReport GetArenaReport();
    Task<StrategyArenaReport> RefreshLiveMarkToMarketAsync(CancellationToken ct = default);
    Task<StrategyArenaReport> RunArenaCycleAsync(bool allowNewEntries = true, CancellationToken ct = default);
    Task<ArenaSquaredOffAttributionReport> BuildSquaredOffAttributionReportAsync(string? profileId = null, bool includeOpenPreview = false, CancellationToken ct = default);
    Task<string> ExportSquaredOffReportCsvAsync(string? profileId = null, bool includeOpenPreview = false, CancellationToken ct = default);
    Task<string> ExportSquaredOffReportHtmlAsync(string? profileId = null, bool includeOpenPreview = false, CancellationToken ct = default);
}

/// <summary>
/// 8-Profile Autonomous 5-Day Strategy &amp; Execution-Timing Arena (100% Automatic, Zero Off-Hours Trades):
///   Tests 4 dashboard strategies across 2 live NSE execution windows (8 dedicated real profiles in data/users/):
///     Group A — Open + 30 min (09:45–10:15 IST, after opening gap settles):
///       1. Arena_Wyckoff_Open30m
///       2. Arena_SmartMoney_Wyckoff_Open30m
///       3. Arena_K12_Gene_Open30m
///       4. Arena_Tomorrow_Gainers_Open30m
///     Group B — Close - 30 min (15:00–15:25 IST, institutional close confirmation):
///       5. Arena_Wyckoff_Close30m
///       6. Arena_SmartMoney_Wyckoff_Close30m
///       7. Arena_K12_Gene_Close30m
///       8. Arena_Tomorrow_Gainers_Close30m
///   Hard Safety &amp; Anti-Overtrading Rules:
///     - NEVER executes buys or square-offs outside live NSE execution windows (09:45–10:15 IST / 15:00–15:25 IST).
///     - ₹5,00,000 equal capital · ₹50,000/trade · Max 3 new buys/day · Max 10 open slots · Zero duplicates.
///     - Buys ONLY green/OK dashboard signals · Mandatory 5-trading-day square-off (net of 0.38% Indian costs).
/// </summary>
public sealed class StrategyArenaService : BackgroundService, IStrategyArenaService
{
    public const string StrategyWyckoff = "WYCKOFF";
    public const string StrategySmartMoneyWyckoff = "SMARTMONEY_WYCKOFF";
    public const string StrategyK12 = "K12_GENE";
    public const string StrategyTomorrowGainers = "TOMORROW_GAINERS";

    public const string WindowOpen30m = "OPEN_30M";   // 09:45 – 10:15 IST (30m after 09:15 NSE open)
    public const string WindowClose30m = "CLOSE_30M"; // 15:00 – 15:25 IST (30m before 15:30 NSE close)

    public const int MandatoryHoldTradingDays = 5;
    public const int MaxNewBuysPerDay = 3;
    public const int MaxOpenSlots = 10;
    public const decimal PerTradeNotionalInr = 50_000m;
    public const decimal StartingCapitalInr = 500_000m;
    public const decimal RoundTripCostPct = 0.38m;
    public const string NiftyBenchmarkSymbol = "^NSEI";
    public const decimal NiftyRegimeThresholdPct = 0.75m;

    private readonly IUserProfilePersistenceService _userProfiles;
    private readonly IWyckoffScreenerService _wyckoffScreener;
    private readonly ISmartMoneyGaService _smartMoneyGa;
    private readonly INifty500RuleGaService _ruleGa;
    private readonly IDailyMoversPatternService _dailyMovers;
    private readonly ILiveMarketStreamService _liveStream;
    private readonly IUniverseDataService _universeData;
    private readonly ILogger<StrategyArenaService> _logger;
    private readonly string _ledgerPath;
    private readonly string _niftyDailyCsvPath;
    private readonly SemaphoreSlim _lock = new(1, 1);

    private StrategyArenaPersistedState _state = new();
    private DateTime _lastLiveMtmUtc = DateTime.MinValue;
    private string _statusMessage = "Armed & Waiting for Live NSE Windows (09:45 IST Open+30m & 15:00 IST Close-30m) — zero off-hours trades.";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public sealed record ArenaSignalCandidate(
        string Symbol,
        string CompanyName,
        string Sector,
        decimal Price,
        string SignalReason);

    public StrategyArenaService(
        IUserProfilePersistenceService userProfiles,
        IWyckoffScreenerService wyckoffScreener,
        ISmartMoneyGaService smartMoneyGa,
        INifty500RuleGaService ruleGa,
        IDailyMoversPatternService dailyMovers,
        ILiveMarketStreamService liveStream,
        IUniverseDataService universeData,
        IHostEnvironment env,
        ILogger<StrategyArenaService> logger)
    {
        _userProfiles = userProfiles;
        _wyckoffScreener = wyckoffScreener;
        _smartMoneyGa = smartMoneyGa;
        _ruleGa = ruleGa;
        _dailyMovers = dailyMovers;
        _liveStream = liveStream;
        _universeData = universeData;
        _logger = logger;

        var dir = Path.Combine(env.ContentRootPath, "data", "evolution");
        Directory.CreateDirectory(dir);
        _ledgerPath = Path.Combine(dir, "strategy_arena_ledger.json");
        _niftyDailyCsvPath = Path.Combine(env.ContentRootPath, "data", "historical", "symbols", "IDX_NSEI.csv");
        LoadOrSeedStateSync();
    }

    public StrategyArenaReport GetArenaReport() => BuildReport(_state, _statusMessage, YahooFinanceMarketDataProvider.GetIstNow());

    /// <summary>
    /// Ultra-fast (&lt;0.4s, 8-second TTL) live tick mark-to-market for all open Arena positions so
    /// the UI always shows real-time % P&amp;L during NSE hours instead of lagging behind a 2-minute loop.
    /// Never executes buys or exits — purely live mark-to-market pricing.
    /// </summary>
    public async Task<StrategyArenaReport> RefreshLiveMarkToMarketAsync(CancellationToken ct = default)
    {
        var nowIst = YahooFinanceMarketDataProvider.GetIstNow();
        if (GetActiveExecutionWindowIst(nowIst) == "CLOSED")
            return BuildReport(_state, _statusMessage, nowIst);

        if ((DateTime.UtcNow - _lastLiveMtmUtc).TotalSeconds < 8)
            return BuildReport(_state, _statusMessage, nowIst);

        if (!await _lock.WaitAsync(0, ct))
            return BuildReport(_state, _statusMessage, nowIst);

        try
        {
            if ((DateTime.UtcNow - _lastLiveMtmUtc).TotalSeconds < 8)
                return BuildReport(_state, _statusMessage, nowIst);

            var openSyms = _state.Profiles
                .SelectMany(p => p.OpenPositions)
                .Select(x => x.Symbol)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(65)
                .ToList();

            if (openSyms.Count > 0)
            {
                if (!openSyms.Contains(NiftyBenchmarkSymbol, StringComparer.OrdinalIgnoreCase))
                    openSyms.Add(NiftyBenchmarkSymbol);

                var batch = await _liveStream.FetchBatchQuotesAsync(openSyms, 0, ct);
                var priceMap = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
                foreach (var t in batch.Ticks)
                    if (t.Price > 0m) priceMap[t.Symbol] = Math.Round(t.Price, 2);

                decimal? niftySpot = priceMap.TryGetValue(NiftyBenchmarkSymbol, out var ns) && ns > 0m ? ns : null;

                if (priceMap.Count > 0)
                {
                    string todayIst = nowIst.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    foreach (var profile in _state.Profiles)
                    {
                        ProcessMarkToMarketAnd5DaySquareOff(
                            profile, todayIst, priceMap,
                            allowSquareOffNow: false,
                            RoundTripCostPct, MandatoryHoldTradingDays,
                            niftySpot);
                    }
                    _state.LastUpdatedUtc = DateTime.UtcNow;
                }
            }

            _lastLiveMtmUtc = DateTime.UtcNow;
            return BuildReport(_state, _statusMessage, nowIst);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Live MTM refresh skipped on StrategyArenaService");
            return BuildReport(_state, _statusMessage, nowIst);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Strict NSE execution window classifier (pure, deterministic, unit-testable):
    ///   - Mon–Fri 09:45:00..10:15:00 IST => "OPEN_30M"
    ///   - Mon–Fri 15:00:00..15:25:00 IST => "CLOSE_30M"
    ///   - Other Mon–Fri 09:15:00..15:30:00 IST => "LIVE_MONITOR" (mark-to-market only, NO buys/exits)
    ///   - Weekends or outside 09:15..15:30 IST => "CLOSED" (strictly NO buys/exits!)
    /// </summary>
    public static string GetActiveExecutionWindowIst(DateTime istNow)
    {
        if (istNow.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            return "CLOSED";

        var t = istNow.TimeOfDay;
        if (t < new TimeSpan(9, 15, 0) || t > new TimeSpan(15, 30, 0))
            return "CLOSED";

        if (t >= new TimeSpan(9, 45, 0) && t <= new TimeSpan(10, 15, 0))
            return WindowOpen30m;

        if (t >= new TimeSpan(15, 0, 0) && t <= new TimeSpan(15, 25, 0))
            return WindowClose30m;

        return "LIVE_MONITOR";
    }

    public static bool CanProfileExecuteNow(string profileWindow, DateTime istNow)
    {
        string active = GetActiveExecutionWindowIst(istNow);
        return string.Equals(active, profileWindow, StringComparison.OrdinalIgnoreCase);
    }

    public async Task<StrategyArenaReport> RunArenaCycleAsync(bool allowNewEntries = true, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            var nowIst = YahooFinanceMarketDataProvider.GetIstNow();
            string activeWindow = GetActiveExecutionWindowIst(nowIst);
            string todayIst = nowIst.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            // HARD MARKET-HOURS LOCK: Never buy or square off while NSE is closed!
            bool inOpenWindow = activeWindow == WindowOpen30m;
            bool inCloseWindow = activeWindow == WindowClose30m;
            bool isMarketOpen = activeWindow != "CLOSED";

            // Ensure all 8 user profile files exist cleanly on disk even before market open
            if (!isMarketOpen)
            {
                foreach (var p in _state.Profiles)
                    await SyncToUserProfileFileAsync(p, ct);

                _statusMessage = $"Market CLOSED ({nowIst:dd MMM HH:mm} IST) — 0 trades executed off-hours. Next live execution windows: 09:45 IST (Open+30m) & 15:00 IST (Close-30m).";
                return BuildReport(_state, _statusMessage, nowIst);
            }

            // Collect live prices for open positions + eligible strategies if inside an active execution window
            var latestPrices = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
            var candidatesByStrategy = new Dictionary<string, List<ArenaSignalCandidate>>(StringComparer.OrdinalIgnoreCase);

            bool anyWindowProfileNeedsEntry = allowNewEntries && _state.Profiles.Any(p =>
                CanProfileExecuteNow(p.ExecutionWindow, nowIst) && p.LastTradeDateIst != todayIst);

            if (anyWindowProfileNeedsEntry)
            {
                // Refresh live signals for all 4 strategies right inside the live 09:45 or 15:00 window!
                candidatesByStrategy[StrategyWyckoff] = await GetGreenWyckoffCandidatesAsync(ct);
                candidatesByStrategy[StrategySmartMoneyWyckoff] = await GetGreenSmartMoneyWyckoffCandidatesAsync(ct);
                candidatesByStrategy[StrategyK12] = await GetGreenK12CandidatesAsync(latestPrices, ct);
                candidatesByStrategy[StrategyTomorrowGainers] = await GetGreenTomorrowGainersCandidatesAsync(ct);
            }

            var liveSyms = _state.Profiles.SelectMany(p => p.OpenPositions).Select(x => x.Symbol)
                .Concat(candidatesByStrategy.Values.SelectMany(l => l).Select(c => c.Symbol))
                .Append(NiftyBenchmarkSymbol)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(66)
                .ToList();

            if (liveSyms.Count > 0)
            {
                try
                {
                    var batch = await _liveStream.FetchBatchQuotesAsync(liveSyms, 0, ct);
                    foreach (var t in batch.Ticks)
                    {
                        if (t.Price > 0m) latestPrices[t.Symbol] = Math.Round(t.Price, 2);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Live quote overlay skipped on StrategyArenaService");
                }
            }

            decimal? niftySpotNow = latestPrices.TryGetValue(NiftyBenchmarkSymbol, out var nsNow) && nsNow > 0m ? nsNow : null;

            int totalClosedNow = 0;
            int totalOpenedNow = 0;

            foreach (var profile in _state.Profiles)
            {
                bool profileInItsWindow = CanProfileExecuteNow(profile.ExecutionWindow, nowIst);

                // 1. Mark-to-market live prices continuously; square off Day-5 trades STRICTLY inside the profile's own window (09:45 or 15:00 IST)!
                totalClosedNow += ProcessMarkToMarketAnd5DaySquareOff(
                    profile,
                    todayIst,
                    latestPrices,
                    allowSquareOffNow: profileInItsWindow,
                    RoundTripCostPct,
                    MandatoryHoldTradingDays,
                    niftySpotNow);

                // 2. Execute strict green/OK entries ONLY inside the profile's own live window (once per trading day)
                if (allowNewEntries && profileInItsWindow && profile.LastTradeDateIst != todayIst)
                {
                    var cands = candidatesByStrategy.GetValueOrDefault(profile.StrategyKey) ?? new List<ArenaSignalCandidate>();
                    var liveCands = cands.Select(c => latestPrices.TryGetValue(c.Symbol, out var lp) && lp > 0m
                        ? c with { Price = lp }
                        : c).ToList();

                    totalOpenedNow += ExecuteStrictEntriesForProfile(
                        profile,
                        liveCands,
                        todayIst,
                        MaxNewBuysPerDay,
                        MaxOpenSlots,
                        PerTradeNotionalInr,
                        MandatoryHoldTradingDays,
                        niftySpotNow);

                    profile.LastTradeDateIst = todayIst;
                }

                await SyncToUserProfileFileAsync(profile, ct);
            }

            _state.LastUpdatedUtc = DateTime.UtcNow;
            await PersistStateAsync(ct);

            string winLabel = inOpenWindow ? "🌅 09:45 IST (Open+30m)" : inCloseWindow ? "🌇 15:00 IST (Close-30m)" : "📊 Live Monitor";
            _statusMessage = $"Live {winLabel} @ {nowIst:HH:mm} IST: {totalOpenedNow} new green buy(s), {totalClosedNow} 5-day square-off(s) · 8 profiles synced.";
            return BuildReport(_state, _statusMessage, nowIst);
        }
        finally
        {
            _lock.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
        }
        catch (OperationCanceledException) { return; }

        // Ensure all 8 user profiles exist on disk cleanly at startup (never trades off-hours!)
        try
        {
            await RunArenaCycleAsync(allowNewEntries: true, stoppingToken);
        }
        catch { }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var nowIst = YahooFinanceMarketDataProvider.GetIstNow();
                string activeWin = GetActiveExecutionWindowIst(nowIst);

                if (activeWin != "CLOSED")
                {
                    await RunArenaCycleAsync(allowNewEntries: true, stoppingToken);
                    // Poll every 2 minutes during live NSE hours so 09:45 IST & 15:00 IST windows fire accurately!
                    await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken);
                }
                else
                {
                    // Off-hours: light 15-minute idle check (zero trades ever executed!)
                    await Task.Delay(TimeSpan.FromMinutes(15), stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "StrategyArenaService background loop warning");
                await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken);
            }
        }
    }

    // ==================== PURE DETERMINISTIC ARENA ENGINE (100% UNIT-TESTABLE) ====================

    public static int ProcessMarkToMarketAnd5DaySquareOff(
        StrategyArenaProfileState profile,
        string todayIst,
        IReadOnlyDictionary<string, decimal> pricesBySymbol,
        bool allowSquareOffNow = true,
        decimal roundTripCostPct = RoundTripCostPct,
        int mandatoryHoldDays = MandatoryHoldTradingDays,
        decimal? niftySpotPrice = null)
    {
        int closedCount = 0;
        var remaining = new List<StrategyArenaPosition>(profile.OpenPositions.Count);

        foreach (var pos in profile.OpenPositions)
        {
            decimal livePrice = pricesBySymbol.TryGetValue(pos.Symbol, out var px) && px > 0m ? px : pos.LastPrice;
            if (livePrice <= 0m) livePrice = pos.EntryPrice;

            pos.LastPrice = Math.Round(livePrice, 2);
            pos.TradingDaysHeld = CountTradingDaysBetween(pos.EntryDateIst, todayIst);

            decimal grossPct = pos.EntryPrice > 0m ? (livePrice - pos.EntryPrice) / pos.EntryPrice * 100m : 0m;
            decimal netPct = Math.Round(grossPct - roundTripCostPct, 2);
            pos.NetReturnPct = netPct;
            pos.NetPnlInr = Math.Round(pos.InvestedInr * (netPct / 100m), 2);

            if (niftySpotPrice is > 0m)
            {
                decimal roundedNifty = Math.Round(niftySpotPrice.Value, 2);
                if ((pos.NiftyEntryPrice is null or <= 0m) && string.Equals(pos.EntryDateIst, todayIst, StringComparison.Ordinal))
                    pos.NiftyEntryPrice = roundedNifty;

                if (pos.NiftyEntryPrice is > 0m)
                {
                    pos.NiftyExitPrice = roundedNifty;
                    decimal nRet = Math.Round((roundedNifty - pos.NiftyEntryPrice.Value) / pos.NiftyEntryPrice.Value * 100m, 2);
                    pos.NiftyReturnPct = nRet;
                    pos.AlphaVsNiftyPct = Math.Round(pos.NetReturnPct - nRet, 2);
                    pos.NiftyRegime = ClassifyNiftyRegime(nRet);
                }
            }

            if (allowSquareOffNow && pos.TradingDaysHeld >= mandatoryHoldDays)
            {
                pos.IsClosed = true;
                pos.ExitDateIst = todayIst;
                pos.ExitUtc = DateTime.UtcNow;
                pos.ExitPrice = pos.LastPrice;
                pos.ExitReason = $"Mandatory {mandatoryHoldDays}D Square-Off ({profile.ExecutionWindowLabel})";
                profile.ClosedPositions.Add(pos);
                closedCount++;
            }
            else
            {
                remaining.Add(pos);
            }
        }

        profile.OpenPositions = remaining;
        if (profile.ClosedPositions.Count > 250)
            profile.ClosedPositions = profile.ClosedPositions.TakeLast(250).ToList();

        return closedCount;
    }

    public static int ExecuteStrictEntriesForProfile(
        StrategyArenaProfileState profile,
        IReadOnlyList<ArenaSignalCandidate> greenCandidates,
        string todayIst,
        int maxNewBuysPerDay = MaxNewBuysPerDay,
        int maxOpenSlots = MaxOpenSlots,
        decimal perTradeNotionalInr = PerTradeNotionalInr,
        int mandatoryHoldDays = MandatoryHoldTradingDays,
        decimal? niftySpotPrice = null)
    {
        if (greenCandidates == null || greenCandidates.Count == 0) return 0;

        var openSyms = new HashSet<string>(profile.OpenPositions.Select(p => p.Symbol), StringComparer.OrdinalIgnoreCase);
        int opened = 0;

        foreach (var c in greenCandidates)
        {
            if (opened >= maxNewBuysPerDay) break;
            if (profile.OpenPositions.Count >= maxOpenSlots) break;
            if (c.Price <= 0m) continue;
            if (openSyms.Contains(c.Symbol)) continue;

            int qty = Math.Max(1, (int)Math.Floor(perTradeNotionalInr / c.Price));
            decimal invested = Math.Round(qty * c.Price, 2);

            var pos = new StrategyArenaPosition
            {
                Id = $"{profile.ProfileId}-{todayIst}-{c.Symbol.Replace(".NS", "")}-{Guid.NewGuid().ToString("N")[..4]}",
                ProfileId = profile.ProfileId,
                ProfileLabel = profile.DisplayName,
                ExecutionWindow = profile.ExecutionWindow,
                Symbol = c.Symbol,
                CompanyName = c.CompanyName,
                Sector = c.Sector,
                SignalReason = c.SignalReason,
                EntryDateIst = todayIst,
                EntryUtc = DateTime.UtcNow,
                EntryPrice = Math.Round(c.Price, 2),
                Quantity = qty,
                InvestedInr = invested,
                LastPrice = Math.Round(c.Price, 2),
                TradingDaysHeld = 0,
                TargetHoldDays = mandatoryHoldDays,
                NetReturnPct = -RoundTripCostPct,
                NetPnlInr = Math.Round(-invested * (RoundTripCostPct / 100m), 2),
                NiftyEntryPrice = niftySpotPrice is > 0m ? Math.Round(niftySpotPrice.Value, 2) : null
            };

            profile.OpenPositions.Add(pos);
            openSyms.Add(c.Symbol);
            opened++;
        }

        return opened;
    }

    public static int CountTradingDaysBetween(string? startDateStr, string? endDateStr)
    {
        if (!DateTime.TryParseExact(startDateStr, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var s)) return 0;
        if (!DateTime.TryParseExact(endDateStr, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var e)) return 0;
        if (e.Date <= s.Date) return 0;
        int days = 0;
        for (var d = s.Date.AddDays(1); d <= e.Date; d = d.AddDays(1))
        {
            if (d.DayOfWeek != DayOfWeek.Saturday && d.DayOfWeek != DayOfWeek.Sunday) days++;
        }
        return days;
    }

    public static StrategyArenaReport BuildReport(StrategyArenaPersistedState state, string statusMessage, DateTime? istNowOverride = null)
    {
        var nowIst = istNowOverride ?? YahooFinanceMarketDataProvider.GetIstNow();
        string activeWin = GetActiveExecutionWindowIst(nowIst);
        var metricsList = new List<StrategyArenaProfileMetrics>();

        foreach (var p in state.Profiles)
        {
            decimal realizedPnl = p.ClosedPositions.Sum(x => x.NetPnlInr);
            decimal unrealizedPnl = p.OpenPositions.Sum(x => x.NetPnlInr);
            decimal deployedCap = Math.Round(p.OpenPositions.Sum(x => x.InvestedInr), 2);
            decimal deployedRetPct = deployedCap > 0m ? Math.Round(unrealizedPnl / deployedCap * 100m, 2) : 0m;
            decimal totalPnl = Math.Round(realizedPnl + unrealizedPnl, 2);
            decimal startCap = p.StartingCapitalInr > 0m ? p.StartingCapitalInr : StartingCapitalInr;
            decimal equity = Math.Round(startCap + totalPnl, 2);
            decimal totalRetPct = Math.Round(totalPnl / startCap * 100m, 2);

            int closedCnt = p.ClosedPositions.Count;
            int wins = p.ClosedPositions.Count(x => x.NetPnlInr > 0m);
            decimal wr = closedCnt > 0 ? Math.Round((decimal)wins / closedCnt * 100m, 1) : 0m;
            decimal avgClosedRet = closedCnt > 0 ? Math.Round(p.ClosedPositions.Average(x => x.NetReturnPct), 2) : 0m;

            decimal grossWin = p.ClosedPositions.Where(x => x.NetPnlInr > 0m).Sum(x => x.NetPnlInr);
            decimal grossLoss = Math.Abs(p.ClosedPositions.Where(x => x.NetPnlInr < 0m).Sum(x => x.NetPnlInr));
            decimal pf = grossLoss > 0m ? Math.Round(grossWin / grossLoss, 2) : (grossWin > 0m ? 9.99m : 0m);

            metricsList.Add(new StrategyArenaProfileMetrics
            {
                ProfileId = p.ProfileId,
                DisplayName = p.DisplayName,
                StrategyKey = p.StrategyKey,
                ExecutionWindow = p.ExecutionWindow,
                ExecutionWindowLabel = p.ExecutionWindowLabel,
                DashboardSource = p.DashboardSource,
                EntryRuleSummary = p.EntryRuleSummary,
                StartingCapitalInr = startCap,
                DeployedCapitalInr = deployedCap,
                DeployedReturnPct = deployedRetPct,
                CurrentEquityInr = equity,
                TotalNetPnlInr = totalPnl,
                TotalNetReturnPct = totalRetPct,
                RealizedPnlInr = Math.Round(realizedPnl, 2),
                UnrealizedPnlInr = Math.Round(unrealizedPnl, 2),
                OpenCount = p.OpenPositions.Count,
                MaxOpenSlots = state.MaxOpenPositionsPerProfile,
                ClosedCount = closedCnt,
                WinningClosedCount = wins,
                WinRatePct = wr,
                AvgClosedReturnPct = avgClosedRet,
                ProfitFactor = pf,
                LastTradeDateIst = p.LastTradeDateIst
            });
        }

        var ranked = metricsList
            .OrderByDescending(m => m.TotalNetReturnPct)
            .ThenByDescending(m => m.WinRatePct)
            .ThenBy(m => m.ExecutionWindow, StringComparer.Ordinal)
            .ThenBy(m => m.DisplayName, StringComparer.Ordinal)
            .ToList();
        for (int i = 0; i < ranked.Count; i++) ranked[i].LeaderboardRank = i + 1;

        var open30 = metricsList.Where(m => m.ExecutionWindow == WindowOpen30m).ToList();
        var close30 = metricsList.Where(m => m.ExecutionWindow == WindowClose30m).ToList();
        decimal avgOpenRet = open30.Count > 0 ? Math.Round(open30.Average(m => m.TotalNetReturnPct), 2) : 0m;
        decimal avgCloseRet = close30.Count > 0 ? Math.Round(close30.Average(m => m.TotalNetReturnPct), 2) : 0m;
        int openTrades = open30.Sum(m => m.OpenCount + m.ClosedCount);
        int closeTrades = close30.Sum(m => m.OpenCount + m.ClosedCount);

        string timingSummary = (openTrades + closeTrades) > 0
            ? $"🌅 Open+30m (09:45 IST): Avg {avgOpenRet:+0.00;-0.00}% ({openTrades} trades)  vs  🌇 Close-30m (15:00 IST): Avg {avgCloseRet:+0.00;-0.00}% ({closeTrades} trades)"
            : "🌅 Open+30m (09:45–10:15 IST) vs 🌇 Close-30m (15:00–15:25 IST) — armed for next live NSE session (zero off-hours trades).";

        var leader = ranked.FirstOrDefault();
        string leaderText = leader != null && (leader.OpenCount > 0 || leader.ClosedCount > 0)
            ? $"🏆 Current Leader: {leader.DisplayName} ({leader.TotalNetReturnPct:+0.00;-0.00}% net · {(leader.TotalNetPnlInr >= 0 ? "+" : "-")}₹{Math.Abs(leader.TotalNetPnlInr):N0} · {leader.OpenCount} open, {leader.ClosedCount} closed)"
            : "⏳ 8 Profiles Armed (4 Open+30m @ 09:45 IST · 4 Close-30m @ 15:00 IST) — awaiting live NSE market open.";

        var allOpen = state.Profiles
            .SelectMany(p => p.OpenPositions)
            .OrderByDescending(x => x.EntryDateIst, StringComparer.Ordinal)
            .ThenBy(x => x.ProfileLabel, StringComparer.Ordinal)
            .ToList();

        var recentClosed = state.Profiles
            .SelectMany(p => p.ClosedPositions)
            .OrderByDescending(x => x.ExitDateIst ?? "", StringComparer.Ordinal)
            .Take(50)
            .ToList();

        return new StrategyArenaReport
        {
            GeneratedAtUtc = DateTime.UtcNow,
            GeneratedAtIst = nowIst.ToString("dd MMM yyyy HH:mm:ss IST", CultureInfo.InvariantCulture),
            StatusMessage = statusMessage,
            MandatoryHoldTradingDays = state.MandatoryHoldTradingDays,
            MaxNewBuysPerDayPerProfile = state.MaxNewBuysPerDayPerProfile,
            MaxOpenPositionsPerProfile = state.MaxOpenPositionsPerProfile,
            PerTradeNotionalInr = state.PerTradeNotionalInr,
            RoundTripCostPct = state.RoundTripCostPct,
            LeadingProfileSummary = leaderText,
            TimingComparisonSummary = timingSummary,
            IsMarketOpenNow = activeWin != "CLOSED",
            ActiveWindowNow = activeWin,
            Leaderboard = ranked,
            AllOpenPositions = allOpen,
            RecentClosedPositions = recentClosed
        };
    }

    // ==================== SQUARED-OFF TRADE & NIFTY-REGIME ATTRIBUTION REPORT + EXPORTS ====================

    public async Task<ArenaSquaredOffAttributionReport> BuildSquaredOffAttributionReportAsync(
        string? profileId = null,
        bool includeOpenPreview = false,
        CancellationToken ct = default)
    {
        IReadOnlyList<StockQuote>? niftyQuotes = LoadRealNiftyDailyCsv(_niftyDailyCsvPath);
        decimal? liveNifty = null;

        if (niftyQuotes == null || niftyQuotes.Count == 0)
        {
            try
            {
                var ds = await _universeData.LoadAndValidateUniverseAsync("1y", null, ct);
                if (ds?.BenchmarkNifty50Quotes is { Count: > 0 } bq && bq[^1].Close >= 5000m)
                    niftyQuotes = bq;
            }
            catch { }
        }

        try
        {
            var batch = await _liveStream.FetchBatchQuotesAsync(new[] { NiftyBenchmarkSymbol }, 0, ct);
            var tk = batch.Ticks.FirstOrDefault(t => t.Price >= 5000m);
            if (tk != null) liveNifty = Math.Round(tk.Price, 2);
        }
        catch { }

        return BuildAttributionReport(_state, niftyQuotes, liveNifty, profileId, includeOpenPreview, YahooFinanceMarketDataProvider.GetIstNow());
    }

    private static List<StockQuote>? LoadRealNiftyDailyCsv(string csvPath)
    {
        try
        {
            if (!File.Exists(csvPath)) return null;
            var lines = File.ReadAllLines(csvPath);
            var quotes = new List<StockQuote>(lines.Length);
            foreach (var line in lines)
            {
                if (string.IsNullOrWhiteSpace(line) || line.StartsWith("Date", StringComparison.OrdinalIgnoreCase)) continue;
                var parts = line.Split(',');
                if (parts.Length < 5) continue;
                if (!DateTime.TryParseExact(parts[0].Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)) continue;
                if (!decimal.TryParse(parts[4].Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out var close) || close < 5000m) continue;
                decimal.TryParse(parts[1].Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out var open);
                decimal.TryParse(parts[2].Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out var high);
                decimal.TryParse(parts[3].Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out var low);
                quotes.Add(new StockQuote { Date = dt, Open = open > 0m ? open : close, High = high > 0m ? high : close, Low = low > 0m ? low : close, Close = close });
            }
            return quotes.Count > 0 ? quotes : null;
        }
        catch
        {
            return null;
        }
    }

    public async Task<string> ExportSquaredOffReportCsvAsync(
        string? profileId = null,
        bool includeOpenPreview = false,
        CancellationToken ct = default)
    {
        var report = await BuildSquaredOffAttributionReportAsync(profileId, includeOpenPreview, ct);
        return FormatAttributionReportCsv(report);
    }

    public async Task<string> ExportSquaredOffReportHtmlAsync(
        string? profileId = null,
        bool includeOpenPreview = false,
        CancellationToken ct = default)
    {
        var report = await BuildSquaredOffAttributionReportAsync(profileId, includeOpenPreview, ct);
        return FormatAttributionReportHtml(report);
    }

    public static string ClassifyNiftyRegime(decimal niftyReturnPct, decimal thresholdPct = NiftyRegimeThresholdPct)
    {
        if (niftyReturnPct >= thresholdPct) return "UP";
        if (niftyReturnPct <= -thresholdPct) return "DOWN";
        return "SIDEWAYS";
    }

    public static decimal? ResolveNiftyCloseOnOrBefore(IReadOnlyList<StockQuote>? niftyQuotes, string? dateIstStr)
    {
        if (niftyQuotes == null || niftyQuotes.Count == 0 || string.IsNullOrWhiteSpace(dateIstStr)) return null;
        if (!DateTime.TryParseExact(dateIstStr, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var targetDate))
            return null;

        StockQuote? best = null;
        for (int i = niftyQuotes.Count - 1; i >= 0; i--)
        {
            var q = niftyQuotes[i];
            if (q.Close <= 0m) continue;
            if (q.Date.Date <= targetDate.Date)
            {
                best = q;
                break;
            }
        }
        return best != null ? Math.Round(best.Close, 2) : null;
    }

    public static ArenaSquaredOffAttributionReport BuildAttributionReport(
        StrategyArenaPersistedState state,
        IReadOnlyList<StockQuote>? niftyQuotes,
        decimal? liveNiftyPrice = null,
        string? filterProfileId = null,
        bool includeOpenPreview = false,
        DateTime? istNowOverride = null)
    {
        var nowIst = istNowOverride ?? YahooFinanceMarketDataProvider.GetIstNow();
        string todayIst = nowIst.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var profiles = string.IsNullOrWhiteSpace(filterProfileId)
            ? state.Profiles
            : state.Profiles.Where(p =>
                p.ProfileId.Equals(filterProfileId, StringComparison.OrdinalIgnoreCase) ||
                p.DisplayName.Equals(filterProfileId, StringComparison.OrdinalIgnoreCase)).ToList();

        var profileSummaries = new List<ArenaProfileAttributionSummary>(profiles.Count);
        var allClosedEnriched = new List<StrategyArenaPosition>();
        var allOpenEnriched = new List<StrategyArenaPosition>();

        static StrategyArenaPosition EnrichClone(
            StrategyArenaPosition src,
            IReadOnlyList<StockQuote>? niftyQs,
            decimal? liveNifty,
            string todayIstStr,
            bool isClosed)
        {
            decimal? nEntry = src.NiftyEntryPrice is > 0m
                ? Math.Round(src.NiftyEntryPrice.Value, 2)
                : ResolveNiftyCloseOnOrBefore(niftyQs, src.EntryDateIst);
            if (nEntry is null && string.Equals(src.EntryDateIst, todayIstStr, StringComparison.Ordinal) && liveNifty is > 0m)
                nEntry = Math.Round(liveNifty.Value, 2);

            string? endDate = isClosed ? src.ExitDateIst : todayIstStr;
            decimal? nExit = isClosed && src.NiftyExitPrice is > 0m
                ? Math.Round(src.NiftyExitPrice.Value, 2)
                : (!isClosed && liveNifty is > 0m
                    ? Math.Round(liveNifty.Value, 2)
                    : ResolveNiftyCloseOnOrBefore(niftyQs, endDate));
            if (nExit is null && liveNifty is > 0m)
                nExit = Math.Round(liveNifty.Value, 2);

            bool scaleValid = nEntry is > 0m && nExit is > 0m
                && (Math.Max(nEntry.Value, nExit.Value) / Math.Min(nEntry.Value, nExit.Value)) < 3.0m;
            decimal? nRet = scaleValid
                ? Math.Round((nExit!.Value - nEntry!.Value) / nEntry.Value * 100m, 2)
                : src.NiftyReturnPct;
            decimal? alpha = nRet.HasValue ? Math.Round(src.NetReturnPct - nRet.Value, 2) : src.AlphaVsNiftyPct;
            string? regime = nRet.HasValue ? ClassifyNiftyRegime(nRet.Value) : src.NiftyRegime;

            return new StrategyArenaPosition
            {
                Id = src.Id,
                ProfileId = src.ProfileId,
                ProfileLabel = src.ProfileLabel,
                ExecutionWindow = src.ExecutionWindow,
                Symbol = src.Symbol,
                CompanyName = src.CompanyName,
                Sector = src.Sector,
                SignalReason = src.SignalReason,
                EntryDateIst = src.EntryDateIst,
                EntryUtc = src.EntryUtc,
                EntryPrice = src.EntryPrice,
                Quantity = src.Quantity,
                InvestedInr = src.InvestedInr,
                LastPrice = src.LastPrice,
                TradingDaysHeld = src.TradingDaysHeld,
                TargetHoldDays = src.TargetHoldDays,
                NetReturnPct = src.NetReturnPct,
                NetPnlInr = src.NetPnlInr,
                IsClosed = src.IsClosed,
                ExitDateIst = src.ExitDateIst,
                ExitUtc = src.ExitUtc,
                ExitPrice = src.ExitPrice,
                ExitReason = src.ExitReason,
                NiftyEntryPrice = nEntry,
                NiftyExitPrice = nExit,
                NiftyReturnPct = nRet,
                AlphaVsNiftyPct = alpha,
                NiftyRegime = regime
            };
        }

        static ArenaRegimeBucketStats ComputeBucket(string regimeName, IReadOnlyList<StrategyArenaPosition> trades)
        {
            int n = trades.Count;
            if (n == 0) return new ArenaRegimeBucketStats { Regime = regimeName };

            int wins = trades.Count(t => t.NetPnlInr > 0m);
            var withNifty = trades.Where(t => t.NiftyReturnPct.HasValue && t.AlphaVsNiftyPct.HasValue).ToList();
            int beatNifty = withNifty.Count(t => t.AlphaVsNiftyPct!.Value > 0m);

            return new ArenaRegimeBucketStats
            {
                Regime = regimeName,
                ClosedTrades = n,
                Wins = wins,
                WinRatePct = Math.Round((decimal)wins / n * 100m, 1),
                AvgNetReturnPct = Math.Round(trades.Average(t => t.NetReturnPct), 2),
                AvgNiftyReturnPct = withNifty.Count > 0 ? Math.Round(withNifty.Average(t => t.NiftyReturnPct!.Value), 2) : 0m,
                AvgAlphaVsNiftyPct = withNifty.Count > 0 ? Math.Round(withNifty.Average(t => t.AlphaVsNiftyPct!.Value), 2) : 0m,
                TotalNetPnlInr = Math.Round(trades.Sum(t => t.NetPnlInr), 2),
                BeatNiftyCount = beatNifty,
                BeatNiftyPct = withNifty.Count > 0 ? Math.Round((decimal)beatNifty / withNifty.Count * 100m, 1) : 0m
            };
        }

        foreach (var p in profiles)
        {
            var closed = p.ClosedPositions
                .Select(c => EnrichClone(c, niftyQuotes, liveNiftyPrice, todayIst, isClosed: true))
                .ToList();
            allClosedEnriched.AddRange(closed);

            if (includeOpenPreview)
            {
                allOpenEnriched.AddRange(p.OpenPositions
                    .Select(o => EnrichClone(o, niftyQuotes, liveNiftyPrice, todayIst, isClosed: false)));
            }

            var allStats = ComputeBucket("ALL", closed);
            var upStats = ComputeBucket("UP", closed.Where(c => c.NiftyRegime == "UP").ToList());
            var flatStats = ComputeBucket("SIDEWAYS", closed.Where(c => c.NiftyRegime == "SIDEWAYS").ToList());
            var downStats = ComputeBucket("DOWN", closed.Where(c => c.NiftyRegime == "DOWN").ToList());
            var flatOrDownStats = ComputeBucket("SIDEWAYS_OR_DOWN", closed.Where(c => c.NiftyRegime is "SIDEWAYS" or "DOWN").ToList());

            var (code, label, detail) = EvaluateAlphaVerdict(allStats, upStats, flatOrDownStats);

            profileSummaries.Add(new ArenaProfileAttributionSummary
            {
                ProfileId = p.ProfileId,
                DisplayName = p.DisplayName,
                StrategyKey = p.StrategyKey,
                ExecutionWindow = p.ExecutionWindow,
                ExecutionWindowLabel = p.ExecutionWindowLabel,
                DashboardSource = p.DashboardSource,
                AllClosed = allStats,
                NiftyUp = upStats,
                NiftySideways = flatStats,
                NiftyDown = downStats,
                NiftySidewaysOrDown = flatOrDownStats,
                AlphaVerdictCode = code,
                AlphaVerdictLabel = label,
                AlphaVerdictDetail = detail
            });
        }

        var orderedClosed = allClosedEnriched
            .OrderByDescending(c => c.ExitDateIst ?? "", StringComparer.Ordinal)
            .ThenBy(c => c.ProfileLabel, StringComparer.Ordinal)
            .ToList();

        var orderedOpen = allOpenEnriched
            .OrderByDescending(o => o.EntryDateIst, StringComparer.Ordinal)
            .ThenBy(o => o.ProfileLabel, StringComparer.Ordinal)
            .ToList();

        int allWeatherCount = profileSummaries.Count(x => x.AlphaVerdictCode == "GENUINE_ALL_WEATHER_ALPHA");
        int betaOnlyCount = profileSummaries.Count(x => x.AlphaVerdictCode == "BETA_DEPENDENT_UP_ONLY");

        string overall = orderedClosed.Count == 0
            ? $"0 squared-off trades yet ({state.Profiles.Sum(p => p.OpenPositions.Count)} open positions counting down to Day-5 exit). Nifty 50 benchmark is stamped on every entry & square-off so you can separate genuine alpha from rising-Nifty tailwinds."
            : $"{orderedClosed.Count} squared-off trades analyzed across {profileSummaries.Count} profile(s) · {allWeatherCount} Genuine All-Weather Alpha · {betaOnlyCount} Beta-Dependent (Up-Market Only). Threshold: Nifty UP ≥ +{NiftyRegimeThresholdPct:F2}%, Sideways ±{NiftyRegimeThresholdPct:F2}%, Down ≤ -{NiftyRegimeThresholdPct:F2}%.";

        return new ArenaSquaredOffAttributionReport
        {
            GeneratedAtUtc = DateTime.UtcNow,
            GeneratedAtIst = nowIst.ToString("dd MMM yyyy HH:mm:ss IST", CultureInfo.InvariantCulture),
            FilterProfileId = string.IsNullOrWhiteSpace(filterProfileId) ? null : filterProfileId,
            IncludesOpenPreview = includeOpenPreview,
            NiftyUpDownThresholdPct = NiftyRegimeThresholdPct,
            TotalClosedTrades = orderedClosed.Count,
            TotalOpenPreviewTrades = orderedOpen.Count,
            OverallVerdictSummary = overall,
            ProfileAttribution = profileSummaries,
            SquaredOffTrades = orderedClosed,
            OpenPreviewTrades = orderedOpen
        };
    }

    private static (string Code, string Label, string Detail) EvaluateAlphaVerdict(
        ArenaRegimeBucketStats all,
        ArenaRegimeBucketStats up,
        ArenaRegimeBucketStats flatOrDown)
    {
        if (all.ClosedTrades == 0)
            return ("AWAITING_DATA", "⏳ Awaiting 5D Square-Offs", "No closed trades yet — verdict unlocks automatically as Day-5 exits complete.");

        if (all.ClosedTrades < 3)
            return ("SMALL_SAMPLE", $"🟡 Early Sample (n={all.ClosedTrades})", $"Avg Net {all.AvgNetReturnPct:+0.00;-0.00}% vs Nifty {all.AvgNiftyReturnPct:+0.00;-0.00}% (Alpha {all.AvgAlphaVsNiftyPct:+0.00;-0.00}%). Need ≥3 squared-off trades for regime verdict.");

        if (all.AvgNetReturnPct <= 0m)
            return ("NEGATIVE_EDGE", "🔴 Negative Net Edge", $"Losing net of 0.38% costs (Avg {all.AvgNetReturnPct:+0.00;-0.00}%, Alpha {all.AvgAlphaVsNiftyPct:+0.00;-0.00}%).");

        if (flatOrDown.ClosedTrades == 0)
            return ("UP_MARKET_ONLY_SAMPLE", "🟡 Untested in Flat/Down Nifty", $"Profitable so far ({all.AvgNetReturnPct:+0.00;-0.00}%, Alpha {all.AvgAlphaVsNiftyPct:+0.00;-0.00}%), but all {up.ClosedTrades} closed trades occurred in UP Nifty weeks.");

        if (flatOrDown.AvgNetReturnPct > 0m && flatOrDown.AvgAlphaVsNiftyPct > 0m && all.AvgAlphaVsNiftyPct > 0m)
            return ("GENUINE_ALL_WEATHER_ALPHA", "🟢 Genuine All-Weather Alpha", $"Wins even when Nifty is Flat/Down ({flatOrDown.AvgNetReturnPct:+0.00;-0.00}% net, {flatOrDown.WinRatePct:F0}% WR, Alpha {flatOrDown.AvgAlphaVsNiftyPct:+0.00;-0.00}% across n={flatOrDown.ClosedTrades}).");

        if (up.ClosedTrades > 0 && up.AvgNetReturnPct > 0m && flatOrDown.AvgNetReturnPct <= 0m)
            return ("BETA_DEPENDENT_UP_ONLY", "🟠 Beta-Dependent (Up-Nifty Only)", $"Made {up.AvgNetReturnPct:+0.00;-0.00}% when Nifty was UP, but lost {flatOrDown.AvgNetReturnPct:+0.00;-0.00}% when Nifty was Sideways/Down.");

        if (all.AvgAlphaVsNiftyPct > 0m)
            return ("POSITIVE_ALPHA_MIXED", "🟢 Positive Alpha vs Nifty", $"Outperforms Nifty overall by {all.AvgAlphaVsNiftyPct:+0.00;-0.00}% (Flat/Down avg {flatOrDown.AvgNetReturnPct:+0.00;-0.00}%).");

        return ("INDEX_BETA_DRIVEN", "🟠 Market-Beta Driven", $"Positive return ({all.AvgNetReturnPct:+0.00;-0.00}%), but trails Nifty by {all.AvgAlphaVsNiftyPct:+0.00;-0.00}% — gains largely index-driven.");
    }

    public static string FormatAttributionReportCsv(ArenaSquaredOffAttributionReport report)
    {
        static string Csv(string? v)
        {
            if (string.IsNullOrEmpty(v)) return "";
            if (v.Contains(',') || v.Contains('"') || v.Contains('\n') || v.Contains('\r'))
                return "\"" + v.Replace("\"", "\"\"") + "\"";
            return v;
        }

        var sb = new StringBuilder();
        sb.AppendLine("BHARATSTOCK AI — SQUARED-OFF TRADE & NIFTY 50 REGIME ATTRIBUTION REPORT");
        sb.AppendLine($"Generated IST,{Csv(report.GeneratedAtIst)},Nifty Regime Threshold,+/-{report.NiftyUpDownThresholdPct:F2}%,Total Squared-Off Trades,{report.TotalClosedTrades}");
        sb.AppendLine($"Summary,{Csv(report.OverallVerdictSummary)}");
        sb.AppendLine();

        sb.AppendLine("SECTION 1: PROFILE-BY-PROFILE NIFTY 50 REGIME ATTRIBUTION (SQUARED-OFF TRADES)");
        sb.AppendLine(string.Join(",",
            "Profile", "Window", "Strategy",
            "All_Closed_N", "All_WR_Pct", "All_Avg_Net_Pct", "All_Avg_Nifty_Pct", "All_Avg_Alpha_Pct", "All_Beat_Nifty_Pct", "All_Net_PnL_INR",
            "NiftyUP_N", "NiftyUP_WR_Pct", "NiftyUP_Avg_Net_Pct", "NiftyUP_Avg_Alpha_Pct",
            "NiftySideways_N", "NiftySideways_WR_Pct", "NiftySideways_Avg_Net_Pct", "NiftySideways_Avg_Alpha_Pct",
            "NiftyDOWN_N", "NiftyDOWN_WR_Pct", "NiftyDOWN_Avg_Net_Pct", "NiftyDOWN_Avg_Alpha_Pct",
            "SidewaysOrDown_N", "SidewaysOrDown_WR_Pct", "SidewaysOrDown_Avg_Net_Pct", "SidewaysOrDown_Avg_Alpha_Pct",
            "Alpha_Verdict", "Alpha_Verdict_Detail"));

        foreach (var p in report.ProfileAttribution)
        {
            sb.AppendLine(string.Join(",",
                Csv(p.DisplayName), Csv(p.ExecutionWindow), Csv(p.StrategyKey),
                p.AllClosed.ClosedTrades, p.AllClosed.WinRatePct.ToString("F1", CultureInfo.InvariantCulture), p.AllClosed.AvgNetReturnPct.ToString("F2", CultureInfo.InvariantCulture),
                p.AllClosed.AvgNiftyReturnPct.ToString("F2", CultureInfo.InvariantCulture), p.AllClosed.AvgAlphaVsNiftyPct.ToString("F2", CultureInfo.InvariantCulture),
                p.AllClosed.BeatNiftyPct.ToString("F1", CultureInfo.InvariantCulture), p.AllClosed.TotalNetPnlInr.ToString("F2", CultureInfo.InvariantCulture),
                p.NiftyUp.ClosedTrades, p.NiftyUp.WinRatePct.ToString("F1", CultureInfo.InvariantCulture), p.NiftyUp.AvgNetReturnPct.ToString("F2", CultureInfo.InvariantCulture), p.NiftyUp.AvgAlphaVsNiftyPct.ToString("F2", CultureInfo.InvariantCulture),
                p.NiftySideways.ClosedTrades, p.NiftySideways.WinRatePct.ToString("F1", CultureInfo.InvariantCulture), p.NiftySideways.AvgNetReturnPct.ToString("F2", CultureInfo.InvariantCulture), p.NiftySideways.AvgAlphaVsNiftyPct.ToString("F2", CultureInfo.InvariantCulture),
                p.NiftyDown.ClosedTrades, p.NiftyDown.WinRatePct.ToString("F1", CultureInfo.InvariantCulture), p.NiftyDown.AvgNetReturnPct.ToString("F2", CultureInfo.InvariantCulture), p.NiftyDown.AvgAlphaVsNiftyPct.ToString("F2", CultureInfo.InvariantCulture),
                p.NiftySidewaysOrDown.ClosedTrades, p.NiftySidewaysOrDown.WinRatePct.ToString("F1", CultureInfo.InvariantCulture), p.NiftySidewaysOrDown.AvgNetReturnPct.ToString("F2", CultureInfo.InvariantCulture), p.NiftySidewaysOrDown.AvgAlphaVsNiftyPct.ToString("F2", CultureInfo.InvariantCulture),
                Csv(p.AlphaVerdictCode), Csv(p.AlphaVerdictDetail)));
        }

        sb.AppendLine();
        sb.AppendLine("SECTION 2: SQUARED-OFF TRADES LEDGER (WITH EXACT NIFTY 50 BENCHMARK & ALPHA)");
        sb.AppendLine(string.Join(",",
            "Status", "Profile", "Window", "Symbol", "Company", "Sector",
            "Entry_Date_IST", "Exit_Date_IST", "Trading_Days_Held", "Qty",
            "Entry_Price", "Exit_Price", "Invested_INR", "Net_Return_Pct", "Net_PnL_INR",
            "Nifty_Entry", "Nifty_Exit", "Nifty_Return_Pct", "Alpha_Vs_Nifty_Pct", "Nifty_Regime", "Beat_Nifty",
            "Signal_Reason", "Exit_Reason"));

        static void AppendTradeRows(StringBuilder s, IReadOnlyList<StrategyArenaPosition> list, string statusTag)
        {
            foreach (var t in list)
            {
                decimal exitPx = t.ExitPrice ?? t.LastPrice;
                string beat = t.AlphaVsNiftyPct.HasValue ? (t.AlphaVsNiftyPct.Value > 0m ? "YES" : "NO") : "";
                s.AppendLine(string.Join(",",
                    statusTag, Csv(t.ProfileLabel), Csv(t.ExecutionWindow), Csv(t.Symbol), Csv(t.CompanyName), Csv(t.Sector),
                    Csv(t.EntryDateIst), Csv(t.ExitDateIst ?? ""), t.TradingDaysHeld, t.Quantity,
                    t.EntryPrice.ToString("F2", CultureInfo.InvariantCulture), exitPx.ToString("F2", CultureInfo.InvariantCulture),
                    t.InvestedInr.ToString("F2", CultureInfo.InvariantCulture), t.NetReturnPct.ToString("F2", CultureInfo.InvariantCulture), t.NetPnlInr.ToString("F2", CultureInfo.InvariantCulture),
                    t.NiftyEntryPrice?.ToString("F2", CultureInfo.InvariantCulture) ?? "",
                    t.NiftyExitPrice?.ToString("F2", CultureInfo.InvariantCulture) ?? "",
                    t.NiftyReturnPct?.ToString("F2", CultureInfo.InvariantCulture) ?? "",
                    t.AlphaVsNiftyPct?.ToString("F2", CultureInfo.InvariantCulture) ?? "",
                    Csv(t.NiftyRegime ?? ""), beat,
                    Csv(t.SignalReason), Csv(t.ExitReason ?? "")));
            }
        }

        AppendTradeRows(sb, report.SquaredOffTrades, "SQUARED_OFF");

        if (report.IncludesOpenPreview && report.OpenPreviewTrades.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("SECTION 3: OPEN POSITIONS MTM PREVIEW (NOT YET SQUARED OFF)");
            AppendTradeRows(sb, report.OpenPreviewTrades, "OPEN_MTM");
        }

        return sb.ToString();
    }

    public static string FormatAttributionReportHtml(ArenaSquaredOffAttributionReport report)
    {
        static string H(string? s) => WebUtility.HtmlEncode(s ?? "");
        static string Pct(decimal v) => $"{(v >= 0m ? "+" : "")}{v:F2}%";
        static string Cls(decimal v) => v >= 0m ? "pos" : "neg";
        static string BucketCell(ArenaRegimeBucketStats b) => b.ClosedTrades == 0
            ? "<span class='muted'>— (0)</span>"
            : $"<div><b class='{Cls(b.AvgNetReturnPct)}'>{Pct(b.AvgNetReturnPct)}</b> <span class='muted'>({b.Wins}/{b.ClosedTrades} · {b.WinRatePct:F0}%)</span></div><div class='sub'>α <span class='{Cls(b.AvgAlphaVsNiftyPct)}'>{Pct(b.AvgAlphaVsNiftyPct)}</span> · N50 {Pct(b.AvgNiftyReturnPct)}</div>";

        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE html><html lang='en'><head><meta charset='utf-8'/><title>BharatStock AI — Squared-Off Trade &amp; Nifty Regime Attribution Report</title>");
        sb.AppendLine("<style>body{font-family:-apple-system,BlinkMacSystemFont,'Segoe UI',Roboto,sans-serif;background:#0f172a;color:#e2e8f0;margin:0;padding:24px;}h1{margin:0 0 6px;font-size:20px;color:#34d399;}h2{margin:22px 0 8px;font-size:15px;color:#38bdf8;}.meta{font-size:12px;color:#94a3b8;margin-bottom:14px;}.btn{background:#10b981;color:#052e16;border:none;border-radius:6px;padding:7px 14px;font-weight:700;cursor:pointer;float:right;}table{width:100%;border-collapse:collapse;font-size:12px;margin-bottom:16px;background:#1e293b;border-radius:8px;overflow:hidden;}th,td{padding:8px 10px;border-bottom:1px solid #334155;text-align:left;vertical-align:top;}th{background:#0b1220;color:#94a3b8;font-size:11px;text-transform:uppercase;}.pos{color:#34d399;font-weight:700;}.neg{color:#f87171;font-weight:700;}.muted{color:#94a3b8;}.sub{font-size:10.5px;color:#94a3b8;}.badge{display:inline-block;padding:2px 7px;border-radius:999px;font-size:10.5px;font-weight:700;background:#334155;color:#e2e8f0;}.b-up{background:rgba(16,185,129,0.2);color:#34d399;}.b-flat{background:rgba(245,158,11,0.2);color:#fbbf24;}.b-down{background:rgba(239,68,68,0.2);color:#f87171;}@media print{body{background:#fff;color:#0f172a;}table{background:#fff;}th{background:#f1f5f9;color:#334155;}td,th{border-color:#cbd5e1;}.btn{display:none;}.pos{color:#047857;}.neg{color:#b91c1c;}}</style></head><body>");
        sb.AppendLine("<button class='btn' onclick='window.print()'>🖨️ Print / Save PDF</button>");
        sb.AppendLine("<h1>🏆 BharatStock AI — Squared-Off Trade &amp; Nifty 50 Regime Attribution Report</h1>");
        sb.AppendLine($"<div class='meta'>Generated: <b>{H(report.GeneratedAtIst)}</b> · Nifty Regime Cutoffs: <b>UP ≥ +{report.NiftyUpDownThresholdPct:F2}%</b> | <b>Sideways ±{report.NiftyUpDownThresholdPct:F2}%</b> | <b>DOWN ≤ -{report.NiftyUpDownThresholdPct:F2}%</b><br/>{H(report.OverallVerdictSummary)}</div>");

        sb.AppendLine("<h2>1. Profile-by-Profile Alpha vs. Nifty 50 Market Regime (Squared-Off Trades)</h2>");
        sb.AppendLine("<table><thead><tr><th>Profile &amp; Window</th><th>All Closed (WR · Avg · Alpha)</th><th>Nifty UP (≥ +0.75%)</th><th>Nifty Sideways (±0.75%)</th><th>Nifty DOWN (≤ -0.75%)</th><th>Sideways + Down Combined</th><th>Alpha Verdict</th></tr></thead><tbody>");
        foreach (var p in report.ProfileAttribution)
        {
            sb.AppendLine($"<tr><td><b>{H(p.DisplayName)}</b><div class='sub'>{H(p.ExecutionWindowLabel)} · {H(p.DashboardSource)}</div></td><td>{BucketCell(p.AllClosed)}</td><td>{BucketCell(p.NiftyUp)}</td><td>{BucketCell(p.NiftySideways)}</td><td>{BucketCell(p.NiftyDown)}</td><td>{BucketCell(p.NiftySidewaysOrDown)}</td><td><b>{H(p.AlphaVerdictLabel)}</b><div class='sub'>{H(p.AlphaVerdictDetail)}</div></td></tr>");
        }
        sb.AppendLine("</tbody></table>");

        sb.AppendLine($"<h2>2. Squared-Off Trades Ledger ({report.TotalClosedTrades} Closed Trades)</h2>");
        if (report.SquaredOffTrades.Count == 0)
        {
            sb.AppendLine("<p class='muted'>No trades have reached mandatory Day-5 square-off yet. This ledger auto-populates as trades square off at 09:45 IST / 15:00 IST.</p>");
        }
        else
        {
            sb.AppendLine("<table><thead><tr><th>Profile</th><th>Stock</th><th>Dates</th><th>Entry → Exit</th><th>Net % / P&amp;L</th><th>Nifty Entry → Exit</th><th>Nifty %</th><th>Alpha vs Nifty</th><th>Regime</th></tr></thead><tbody>");
            foreach (var t in report.SquaredOffTrades)
            {
                string rCls = t.NiftyRegime == "UP" ? "b-up" : t.NiftyRegime == "DOWN" ? "b-down" : "b-flat";
                sb.AppendLine($"<tr><td><b>{H(t.ProfileLabel)}</b></td><td><b>{H(t.Symbol.Replace(".NS", ""))}</b><div class='sub'>{H(t.SignalReason)}</div></td><td>{H(t.EntryDateIst)} → {H(t.ExitDateIst)}</td><td>₹{t.EntryPrice:F1} → ₹{(t.ExitPrice ?? t.LastPrice):F1}</td><td class='{Cls(t.NetReturnPct)}'>{Pct(t.NetReturnPct)}<div class='sub'>{(t.NetPnlInr >= 0m ? "+" : "-")}₹{Math.Abs(t.NetPnlInr):N0}</div></td><td>{(t.NiftyEntryPrice.HasValue ? $"{t.NiftyEntryPrice:N0} → {t.NiftyExitPrice:N0}" : "--")}</td><td class='{(t.NiftyReturnPct.HasValue ? Cls(t.NiftyReturnPct.Value) : "muted")}'>{(t.NiftyReturnPct.HasValue ? Pct(t.NiftyReturnPct.Value) : "--")}</td><td class='{(t.AlphaVsNiftyPct.HasValue ? Cls(t.AlphaVsNiftyPct.Value) : "muted")}'>{(t.AlphaVsNiftyPct.HasValue ? Pct(t.AlphaVsNiftyPct.Value) : "--")}</td><td><span class='badge {rCls}'>{H(t.NiftyRegime ?? "N/A")}</span></td></tr>");
            }
            sb.AppendLine("</tbody></table>");
        }

        if (report.IncludesOpenPreview && report.OpenPreviewTrades.Count > 0)
        {
            sb.AppendLine($"<h2>3. Open Positions MTM Preview ({report.OpenPreviewTrades.Count} Open — Not Yet Squared Off)</h2>");
            sb.AppendLine("<table><thead><tr><th>Profile</th><th>Stock</th><th>Entry Date (Hold)</th><th>Entry → Live</th><th>Net % / P&amp;L</th><th>Nifty %</th><th>Alpha vs Nifty</th><th>Current Regime</th></tr></thead><tbody>");
            foreach (var t in report.OpenPreviewTrades)
            {
                string rCls = t.NiftyRegime == "UP" ? "b-up" : t.NiftyRegime == "DOWN" ? "b-down" : "b-flat";
                sb.AppendLine($"<tr><td><b>{H(t.ProfileLabel)}</b></td><td><b>{H(t.Symbol.Replace(".NS", ""))}</b></td><td>{H(t.EntryDateIst)} (Day {t.TradingDaysHeld}/{t.TargetHoldDays})</td><td>₹{t.EntryPrice:F1} → ₹{t.LastPrice:F1}</td><td class='{Cls(t.NetReturnPct)}'>{Pct(t.NetReturnPct)}</td><td class='{(t.NiftyReturnPct.HasValue ? Cls(t.NiftyReturnPct.Value) : "muted")}'>{(t.NiftyReturnPct.HasValue ? Pct(t.NiftyReturnPct.Value) : "--")}</td><td class='{(t.AlphaVsNiftyPct.HasValue ? Cls(t.AlphaVsNiftyPct.Value) : "muted")}'>{(t.AlphaVsNiftyPct.HasValue ? Pct(t.AlphaVsNiftyPct.Value) : "--")}</td><td><span class='badge {rCls}'>{H(t.NiftyRegime ?? "N/A")}</span></td></tr>");
            }
            sb.AppendLine("</tbody></table>");
        }

        sb.AppendLine("</body></html>");
        return sb.ToString();
    }

    // ==================== 4 STRICT DASHBOARD GREEN/OK SIGNAL EXTRACTORS ====================

    private async Task<List<ArenaSignalCandidate>> GetGreenWyckoffCandidatesAsync(CancellationToken ct)
    {
        try
        {
            var r = await _wyckoffScreener.ScanStrictWyckoffAsync(forceRefresh: true, ct);
            return r.StrictBuyPicks
                .Where(p => p.TierPriority <= 3 && p.CurrentPrice > 0m)
                .Select(p => new ArenaSignalCandidate(
                    p.Symbol, p.CompanyName, p.Sector, p.CurrentPrice,
                    $"{p.ActionVerdict} · {p.WyckoffStageLabel} (Score {p.WyckoffScore:F0})"))
                .ToList();
        }
        catch { return new List<ArenaSignalCandidate>(); }
    }

    private async Task<List<ArenaSignalCandidate>> GetGreenSmartMoneyWyckoffCandidatesAsync(CancellationToken ct)
    {
        try
        {
            var r = await _smartMoneyGa.RefreshLiveOpportunitiesAsync(forceRefresh: true, ct) ?? _smartMoneyGa.GetLatestReport();
            if (r == null) return new List<ArenaSignalCandidate>();
            return r.TopAccumulationOpportunities
                .Where(o => string.Equals(o.WyckoffActionState, "BUY_POINT", StringComparison.OrdinalIgnoreCase) && o.CurrentPrice > 0m)
                .Select(o => new ArenaSignalCandidate(
                    o.Symbol, o.CompanyName, o.Sector, o.CurrentPrice,
                    $"SmartMoney + {o.WyckoffActionLabel} (Age {o.AccumulationAgeDays}d, Score {o.OpportunityRankScore:F0})"))
                .ToList();
        }
        catch { return new List<ArenaSignalCandidate>(); }
    }

    private async Task<List<ArenaSignalCandidate>> GetGreenK12CandidatesAsync(IReadOnlyDictionary<string, decimal> latestPrices, CancellationToken ct)
    {
        try
        {
            var r = _ruleGa.GetLatestReport() ?? await _ruleGa.RefreshTodayPicksFromLatestDataAsync(ct);
            if (r?.TodayPortfolioPicks == null) return new List<ArenaSignalCandidate>();
            return r.TodayPortfolioPicks
                .Where(p => p.CompositeRuleScore >= 60m && p.CurrentPrice > p.StopLossPrice && p.CurrentPrice > 0m)
                .OrderBy(p => p.Rank)
                .Select(p =>
                {
                    decimal px = latestPrices.TryGetValue(p.Symbol, out var lp) && lp > 0m ? lp : p.CurrentPrice;
                    return new ArenaSignalCandidate(
                        p.Symbol, p.CompanyName, p.Sector, px,
                        $"K12 Champion Rank #{p.Rank} (Score {p.CompositeRuleScore:F1}, RS60 {p.Rs60RankPct:F0}%)");
                })
                .ToList();
        }
        catch { return new List<ArenaSignalCandidate>(); }
    }

    private async Task<List<ArenaSignalCandidate>> GetGreenTomorrowGainersCandidatesAsync(CancellationToken ct)
    {
        try
        {
            var snap = await _dailyMovers.GetDashboardAsync(recordIfMissing: true, ct);
            return snap.FlaggedTomorrowGainers
                .Where(f => f.MatchScorePct >= 70m && f.CurrentPrice > 0m)
                .OrderByDescending(f => f.MatchScorePct)
                .Select(f => new ArenaSignalCandidate(
                    f.Symbol, f.CompanyName, f.Sector, f.CurrentPrice,
                    $"Tomorrow Gainer Flag #{f.Rank} ({f.MatchScorePct:F1}% {f.ConfidenceTier})"))
                .ToList();
        }
        catch { return new List<ArenaSignalCandidate>(); }
    }

    // ==================== PERSISTENCE & REAL USER PROFILE SYNC ====================

    private async Task SyncToUserProfileFileAsync(StrategyArenaProfileState arenaProfile, CancellationToken ct)
    {
        try
        {
            var userProfile = await _userProfiles.SelectOrCreateUserAsync(arenaProfile.DisplayName, ct);
            userProfile.RiskSettings ??= new UserRiskSettings();
            userProfile.RiskSettings.Capital = arenaProfile.StartingCapitalInr;
            userProfile.RiskSettings.RiskPerTradePercent = 1.0m;
            userProfile.RiskSettings.MaxConcurrentPositions = MaxOpenSlots;

            userProfile.PortfolioPositions = arenaProfile.OpenPositions.Select(p => new UserPortfolioPosition
            {
                Id = p.Id,
                Symbol = p.Symbol,
                Name = p.CompanyName,
                Sector = p.Sector,
                BuyPrice = p.EntryPrice,
                Quantity = p.Quantity,
                Style = "swing",
                Bucket = "trading",
                OpenedAt = p.EntryDateIst,
                MaxHoldDays = p.TargetHoldDays,
                InitialStopLoss = Math.Round(p.EntryPrice * 0.94m, 2),
                TrailingStopLoss = Math.Round(p.EntryPrice * 0.94m, 2),
                Target1 = Math.Round(p.EntryPrice * 1.10m, 2),
                Target2 = Math.Round(p.EntryPrice * 1.18m, 2),
                HighestPriceSeen = Math.Max(p.EntryPrice, p.LastPrice),
                PlanLocked = true,
                Notes = $"{arenaProfile.DisplayName} ({arenaProfile.ExecutionWindowLabel}): {p.SignalReason} · Auto 5D Square-Off"
            }).ToList();

            await _userProfiles.SaveUserAsync(userProfile.UserId, userProfile, ct);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not sync arena profile {ProfileId} to data/users", arenaProfile.ProfileId);
        }
    }

    private void LoadOrSeedStateSync()
    {
        try
        {
            if (File.Exists(_ledgerPath))
            {
                var loaded = JsonSerializer.Deserialize<StrategyArenaPersistedState>(File.ReadAllText(_ledgerPath), JsonOpts);
                if (loaded != null && loaded.Profiles.Count == 8 && loaded.Profiles.All(p => !string.IsNullOrWhiteSpace(p.ExecutionWindow)))
                {
                    _state = loaded;
                }
            }
        }
        catch { _state = new StrategyArenaPersistedState(); }

        Ensure8TimingProfilesExist();
    }

    private void Ensure8TimingProfilesExist()
    {
        var specs = new[]
        {
            (StrategyWyckoff, "Wyckoff", "🏛️ Wyckoff Screener Only",
                "Buys ONLY strict green Wyckoff Buy Points (LPS / Spring / Fresh SOS). Never buys Watchlist."),
            (StrategySmartMoneyWyckoff, "SmartMoney_Wyckoff", "🏦 Smart Money + Wyckoff",
                "Buys ONLY Smart Money Early Accumulation picks marked green Wyckoff BUY_POINT. Never chases extended."),
            (StrategyK12, "K12_Gene", "🧬 K12 12-Gene Champion",
                "Buys ONLY top green/OK K12 Champion Rule-GA picks (Score ≥ 60, above SL, max 3/day)."),
            (StrategyTomorrowGainers, "Tomorrow_Gainers", "📈 Predicted Tomorrow Gainers",
                "Buys ONLY Daily Movers flagged TOMORROW_GAINER picks (Match ≥ 70%, max 3/day).")
        };

        var windows = new[]
        {
            (WindowOpen30m, "Open30m", "🌅 09:45 IST (Open+30m)"),
            (WindowClose30m, "Close30m", "🌇 15:00 IST (Close-30m)")
        };

        foreach (var (winKey, winSuffix, winLabel) in windows)
        {
            foreach (var (stratKey, stratShort, source, rule) in specs)
            {
                string id = $"arena_{stratShort.ToLowerInvariant()}_{winSuffix.ToLowerInvariant()}";
                string display = $"Arena_{stratShort}_{winSuffix}";
                if (_state.Profiles.Any(p => p.ProfileId.Equals(id, StringComparison.OrdinalIgnoreCase))) continue;

                _state.Profiles.Add(new StrategyArenaProfileState
                {
                    ProfileId = id,
                    DisplayName = display,
                    StrategyKey = stratKey,
                    ExecutionWindow = winKey,
                    ExecutionWindowLabel = winLabel,
                    DashboardSource = source,
                    EntryRuleSummary = $"{rule} Auto 5D square-off @ {winLabel}.",
                    StartingCapitalInr = StartingCapitalInr
                });
            }
        }
    }

    private async Task PersistStateAsync(CancellationToken ct)
    {
        try
        {
            string tmp = _ledgerPath + ".tmp";
            await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(_state, JsonOpts), ct);
            File.Move(tmp, _ledgerPath, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not persist strategy_arena_ledger.json");
        }
    }
}
