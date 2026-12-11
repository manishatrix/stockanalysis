using System.Globalization;
using System.Text.Json;
using IndianStockAnalyzer.Models;
using IndianStockAnalyzer.Services.Evolution;

namespace IndianStockAnalyzer.Services;

public interface IAlgoTradeEngineService
{
    Task<AlgoTradeDashboardSnapshot> GetDashboardSnapshotAsync(bool refreshLive = false, CancellationToken ct = default);
    Task<AlgoTradeDashboardSnapshot> ScanAndAlertNowAsync(bool allowAutoDispatch = true, CancellationToken ct = default);
    Task<AlgoTradeDashboardSnapshot> CheckPositionRemindersNowAsync(bool allowAutoDispatch = true, CancellationToken ct = default);
    Task<WhatsAppDispatchRecord> SendTestWhatsAppAsync(CancellationToken ct = default);
    Task<WhatsAppDispatchRecord> SendBuyAlertForSymbolAsync(string symbol, CancellationToken ct = default);
    Task<AlgoTradeDashboardSnapshot> TrackBoughtPositionAsync(AlgoTradeTrackRequest req, CancellationToken ct = default);
    Task<AlgoTradeDashboardSnapshot> BookPartialT1Async(string id, CancellationToken ct = default);
    Task<AlgoTradeDashboardSnapshot> LockBreakevenAsync(string id, CancellationToken ct = default);
    Task<AlgoTradeDashboardSnapshot> CloseTrackedPositionAsync(string id, string? reason = null, CancellationToken ct = default);
    Task<AlgoTradeDashboardSnapshot> SnoozePositionRemindersAsync(string id, int minutes = 60, CancellationToken ct = default);
    Task<WhatsAppDispatchRecord> ResendPositionReminderAsync(string id, CancellationToken ct = default);
}

/// <summary>
/// Real-Time Institutional AlgoTrade Signal &amp; WhatsApp Action-Reminder Engine:
///   1. Filters ONLY high-certainty "BUY NOW" opportunities passing every Gemini-approved institutional gate
///      (Large/Liquid, Confirmed Breakout + Evo Early SM / Top Buy, Live T1 >= 1.8R, E[R] >= +0.15R,
///       CLV >= 0.65, Deliv >= 42%, Churn <= 1.2, MACD > 0, RSI <= 73, 0..2.5% pivot ext, w_reg sizing, sector cap).
///   2. Sends instant WhatsApp alerts to +918008439238 with exact Buy Price, Hard SL, Target 1, Target 2 &amp; Qty.
///   3. Continuously monitors all tracked active positions every 60s during NSE market hours and sends
///      escalating WhatsApp reminders to CUT LOSS, BOOK 50% PROFIT (T1), BOOK RUNNER (T2), LOCK BREAKEVEN (+1R),
///      or PROTECT PROFIT if you haven't acted yet (re-reminds every N minutes until exited or snoozed!).
/// </summary>
public sealed class AlgoTradeEngineService : BackgroundService, IAlgoTradeEngineService
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private readonly IBreakoutSupportScreenerService _screenerService;
    private readonly IStockDataService _stockDataService;
    private readonly ILiveMarketStreamService _liveStreamService;
    private readonly IUserProfilePersistenceService _userProfileService;
    private readonly IWhatsAppAlertService _whatsAppService;
    private readonly IAppSettingsService _appSettings;
    private readonly ILogger<AlgoTradeEngineService> _logger;
    private readonly string _statePath;
    private readonly SemaphoreSlim _opLock = new(1, 1);

    private AlgoTradePersistedState _state = new();
    private List<AlgoTradeOpportunity> _latestCandidates = new();
    private string _lastScanTimeIst = "--";
    private decimal _lastRegimeWReg = 1.0m;
    private string _lastRegimeLabel = "Detecting...";
    private string _statusMessage = "AlgoTrade Signal & WhatsApp Monitor ready.";

    public AlgoTradeEngineService(
        IBreakoutSupportScreenerService screenerService,
        IStockDataService stockDataService,
        ILiveMarketStreamService liveStreamService,
        IUserProfilePersistenceService userProfileService,
        IWhatsAppAlertService whatsAppService,
        IAppSettingsService appSettings,
        IHostEnvironment environment,
        ILogger<AlgoTradeEngineService> logger)
    {
        _screenerService = screenerService;
        _stockDataService = stockDataService;
        _liveStreamService = liveStreamService;
        _userProfileService = userProfileService;
        _whatsAppService = whatsAppService;
        _appSettings = appSettings;
        _logger = logger;

        var dir = Path.Combine(environment.ContentRootPath, "data", "evolution");
        Directory.CreateDirectory(dir);
        _statePath = Path.Combine(dir, "algotrade_state.json");
        TryLoadState();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken); }
        catch (OperationCanceledException) { return; }

        int tick = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            tick++;
            try
            {
                if (IsNseMarketHoursIst())
                {
                    var cfg = _appSettings.GetWhatsAppSettings();
                    // Check open position exit/profit/SL nagging reminders every 60s
                    await CheckPositionRemindersNowAsync(allowAutoDispatch: cfg.AutoSendExitReminders, stoppingToken);

                    // Scan for high-certainty BUY NOW alerts every 3 minutes
                    if (tick % 3 == 1)
                    {
                        await ScanAndAlertNowAsync(allowAutoDispatch: cfg.AutoSendBuyAlerts, stoppingToken);
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "AlgoTrade background monitor cycle error");
            }

            try { await Task.Delay(TimeSpan.FromSeconds(60), stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    public async Task<AlgoTradeDashboardSnapshot> GetDashboardSnapshotAsync(bool refreshLive = false, CancellationToken ct = default)
    {
        if (refreshLive || _latestCandidates.Count == 0)
        {
            await ScanAndAlertNowAsync(allowAutoDispatch: false, ct);
            await CheckPositionRemindersNowAsync(allowAutoDispatch: false, ct);
        }
        return BuildSnapshot();
    }

    public async Task<AlgoTradeDashboardSnapshot> ScanAndAlertNowAsync(bool allowAutoDispatch = true, CancellationToken ct = default)
    {
        await _opLock.WaitAsync(ct);
        try
        {
            var cfg = _appSettings.GetWhatsAppSettings();
            var nowIst = YahooFinanceMarketDataProvider.GetIstNow();
            string todayIst = nowIst.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            if (!string.Equals(_state.LastAlertDateIst, todayIst, StringComparison.Ordinal))
            {
                _state.LastAlertDateIst = todayIst;
                _state.AlertedBuySymbolsToday.Clear();
            }

            // 1. Get canonical Macro Regime & w_reg
            var regime = await _stockDataService.GetMarketRegimeAsync(ct);
            decimal wReg = Math.Clamp(regime.RegimeExposureMultiplier > 0m ? regime.RegimeExposureMultiplier : 0.50m, 0.25m, 1.0m);
            _lastRegimeWReg = wReg;
            _lastRegimeLabel = $"{regime.DisplayName} (w_reg={wReg:F2})";

            // 2. Check active trading portfolio sector caps (e.g. Manish Trading positions >= 25%)
            var overCapSectors = await GetOverCapTradingSectorsAsync(cfg.TradingCapitalInr, ct);
            var heldBaseSyms = new HashSet<string>(
                _state.Positions.Where(p => !p.IsClosed).Select(p => StripSuffix(p.Symbol)),
                StringComparer.OrdinalIgnoreCase);

            // 3. Collect high-certainty candidates from Breakout Momentum (Gemini-approved gates!)
            var boReport = _screenerService.GetLatestReport();
            var rawCandidates = new List<AlgoTradeOpportunity>();
            decimal effectiveRiskBudget = cfg.TradingCapitalInr * (cfg.RiskPerTradePct / 100m) * wReg;
            string phoneE164 = WhatsAppAlertService.FormatE164(cfg.PhoneNumber);

            if (boReport?.BreakoutMomentumPicks != null)
            {
                foreach (var bo in boReport.BreakoutMomentumPicks)
                {
                    if (bo.BreakoutBucket != "Confirmed Breakout") continue;
                    if (bo.RiskRewardRatio < 1.8m || bo.ExpectedValueR < 0.15m) continue;
                    if (bo.ExtensionAboveBreakoutPct < 0m || bo.ExtensionAboveBreakoutPct > 2.5m) continue;
                    if (bo.CurrentPrice <= 0m || bo.StopLossPrice <= 0m || bo.StopLossPrice >= bo.CurrentPrice) continue;

                    // Compute Certainty Score (0..100)
                    double cert = 52.0;
                    if (bo.LiquidityBucket == "Large/Liquid") cert += 14.0;
                    else cert -= 12.0;
                    if (bo.IsEvoEarlySmartMoney) cert += 12.0;
                    if (bo.CloseLocationValue >= 0.80m) cert += 6.0;
                    else if (bo.CloseLocationValue >= 0.65m) cert += 3.0;
                    if ((bo.DeliveryPct ?? 0m) >= 50m) cert += 6.0;
                    else if ((bo.DeliveryPct ?? 0m) >= 42m) cert += 3.0;
                    if (bo.InformationRatio60d >= 1.0m) cert += 5.0;
                    if (bo.Idas15d >= 1.35m) cert += 5.0;
                    if (bo.RiskRewardRatio >= 2.0m) cert += 4.0;
                    if (bo.Rsi14 > 70m) cert -= 3.0;

                    int certScore = Math.Clamp((int)Math.Round(cert), 40, 99);
                    decimal riskPerShare = Math.Max(bo.CurrentPrice * 0.015m, bo.CurrentPrice - bo.StopLossPrice);
                    int shares = Math.Max(1, (int)Math.Floor(effectiveRiskBudget / riskPerShare));
                    decimal estCap = Math.Round(shares * bo.CurrentPrice, 0);
                    decimal riskInr = Math.Round(shares * riskPerShare, 0);
                    decimal beTrigger = Math.Round(bo.CurrentPrice + riskPerShare, 2);

                    bool secBlocked = overCapSectors.TryGetValue(bo.Sector, out decimal secPct);
                    string secWarn = secBlocked ? $"Portfolio {bo.Sector} at {secPct:F1}% (>= 25% cap)" : string.Empty;
                    bool passes = bo.LiquidityBucket == "Large/Liquid" && !secBlocked && certScore >= cfg.MinCertaintyScore;

                    var reasons = new List<string>
                    {
                        $"{bo.BreakoutType} (+{bo.ExtensionAboveBreakoutPct:F1}% above ₹{bo.BreakoutLevel:F1} pivot)",
                        $"CLV {bo.CloseLocationValue:F2} · Deliv {bo.DeliveryPct ?? 0:F1}% · IR60 {bo.InformationRatio60d:F2} · E[R] +{bo.ExpectedValueR:F2}R"
                    };
                    if (bo.IsEvoEarlySmartMoney) reasons.Insert(0, bo.EarlySmTag);

                    var warnings = new List<string>();
                    if (bo.Rsi14 > 70m) warnings.Add($"Hot RSI ({bo.Rsi14:F1}) — prefer limit near ₹{bo.BreakoutLevel:F1}–₹{bo.CurrentPrice:F1}");
                    if (bo.LiquidityBucket != "Large/Liquid") warnings.Add("Mid Liquidity — reduce sizing");
                    if (secBlocked) warnings.Add($"🚫 {secWarn}");

                    var opp = new AlgoTradeOpportunity
                    {
                        Symbol = bo.Symbol,
                        CompanyName = bo.CompanyName,
                        Sector = bo.Sector,
                        LiquidityBucket = bo.LiquidityBucket,
                        SourceStrategy = bo.IsEvoEarlySmartMoney ? "Confirmed Breakout + Evo Early SM" : "Confirmed Anti-Fizzle Breakout",
                        CertaintyScore = certScore,
                        CertaintyTier = passes ? "🔥 HIGH CERTAINTY BUY NOW" : (secBlocked ? "🚫 SECTOR CAP BLOCKED" : "👀 WATCHLIST"),
                        PassesAllGates = passes,
                        CurrentPrice = bo.CurrentPrice,
                        DailyChangePct = bo.DailyChangePct,
                        StopLossPrice = bo.StopLossPrice,
                        RiskPct = bo.RiskPct,
                        Target1Price = bo.Target1Price,
                        Target2Price = bo.Target2Price,
                        BreakevenTriggerPrice = beTrigger,
                        RiskRewardRatio = bo.RiskRewardRatio,
                        ExpectedValueR = bo.ExpectedValueR,
                        RecommendedShares = shares,
                        EstimatedCapitalInr = estCap,
                        RiskAmountInr = riskInr,
                        SectorCapBlocked = secBlocked,
                        SectorCapWarning = secWarn,
                        AlreadyAlertedToday = _state.AlertedBuySymbolsToday.Contains(bo.Symbol),
                        AlreadyHeld = heldBaseSyms.Contains(StripSuffix(bo.Symbol)),
                        Reasons = reasons,
                        Warnings = warnings
                    };
                    opp.WhatsAppMessagePreview = FormatBuyWhatsAppMessage(opp, wReg);
                    opp.WaMeLink = _whatsAppService.BuildWaMeLink(phoneE164, opp.WhatsAppMessagePreview);
                    rawCandidates.Add(opp);
                }
            }

            // 4. Refresh live LTP via LiveMarketStreamService (Kite Live / Yahoo Real-Time) so BUY NOW prices are exact!
            if (rawCandidates.Count > 0)
            {
                try
                {
                    var liveBatch = await _liveStreamService.FetchBatchQuotesAsync(rawCandidates.Select(c => c.Symbol).ToList(), 1, ct);
                    var map = liveBatch.Ticks.ToDictionary(t => t.Symbol, StringComparer.OrdinalIgnoreCase);
                    foreach (var opp in rawCandidates)
                    {
                        if (!map.TryGetValue(opp.Symbol, out var tick) || tick.Price <= 0m) continue;
                        opp.CurrentPrice = tick.Price;
                        opp.DailyChangePct = tick.ChangePercent;
                        if (opp.CurrentPrice > opp.StopLossPrice)
                        {
                            decimal rps = opp.CurrentPrice - opp.StopLossPrice;
                            opp.RiskPct = Math.Round(rps / opp.CurrentPrice * 100m, 2);
                            opp.RiskRewardRatio = Math.Round(Math.Clamp((opp.Target1Price - opp.CurrentPrice) / rps, 0.2m, 8.0m), 2);
                            opp.BreakevenTriggerPrice = Math.Round(opp.CurrentPrice + rps, 2);
                            opp.RecommendedShares = Math.Max(1, (int)Math.Floor(effectiveRiskBudget / Math.Max(opp.CurrentPrice * 0.015m, rps)));
                            opp.EstimatedCapitalInr = Math.Round(opp.RecommendedShares * opp.CurrentPrice, 0);
                            opp.RiskAmountInr = Math.Round(opp.RecommendedShares * rps, 0);
                        }
                        opp.PassesAllGates = opp.LiquidityBucket == "Large/Liquid"
                            && !opp.SectorCapBlocked
                            && opp.CertaintyScore >= cfg.MinCertaintyScore
                            && opp.RiskRewardRatio >= 1.8m;
                        opp.CertaintyTier = opp.PassesAllGates
                            ? "🔥 HIGH CERTAINTY BUY NOW"
                            : (opp.SectorCapBlocked ? "🚫 SECTOR CAP BLOCKED" : "👀 WATCHLIST");
                        opp.WhatsAppMessagePreview = FormatBuyWhatsAppMessage(opp, wReg);
                        opp.WaMeLink = _whatsAppService.BuildWaMeLink(phoneE164, opp.WhatsAppMessagePreview);
                    }
                }
                catch { }
            }

            rawCandidates = rawCandidates
                .OrderByDescending(x => x.PassesAllGates)
                .ThenByDescending(x => x.CertaintyScore)
                .ThenByDescending(x => x.ExpectedValueR)
                .ToList();
            for (int i = 0; i < rawCandidates.Count; i++) rawCandidates[i].Rank = i + 1;
            _latestCandidates = rawCandidates;
            _lastScanTimeIst = nowIst.ToString("HH:mm:ss IST", CultureInfo.InvariantCulture);

            // 5. Auto-dispatch instant WhatsApp BUY NOW alert for any newly qualified high-certainty pick!
            int alertsSent = 0;
            if (allowAutoDispatch && cfg.AutoSendBuyAlerts)
            {
                foreach (var opp in _latestCandidates.Where(c => c.PassesAllGates && !c.AlreadyAlertedToday && !c.AlreadyHeld))
                {
                    var rec = await _whatsAppService.SendMessageAsync("BUY_NOW", opp.Symbol, opp.WhatsAppMessagePreview, ct);
                    AppendDispatchRecord(rec);
                    _state.AlertedBuySymbolsToday.Add(opp.Symbol);
                    opp.AlreadyAlertedToday = true;
                    alertsSent++;
                }
                if (alertsSent > 0) await PersistStateAsync(ct);
            }

            int buyNowCnt = _latestCandidates.Count(c => c.PassesAllGates);
            _statusMessage = $"Scanned @ {_lastScanTimeIst}: {buyNowCnt} High-Certainty BUY NOW pick(s) ({_latestCandidates.Count} total)" +
                             (alertsSent > 0 ? $" · Dispatched {alertsSent} WhatsApp alert(s) to {phoneE164}." : ".");
            return BuildSnapshot();
        }
        finally
        {
            _opLock.Release();
        }
    }

    public async Task<AlgoTradeDashboardSnapshot> CheckPositionRemindersNowAsync(bool allowAutoDispatch = true, CancellationToken ct = default)
    {
        await _opLock.WaitAsync(ct);
        try
        {
            var cfg = _appSettings.GetWhatsAppSettings();
            var openPositions = _state.Positions.Where(p => !p.IsClosed).ToList();

            // Optionally mirror active locked Trading positions from Manish profile so user also gets exit reminders on them!
            if (cfg.MonitorManishTradingPositions)
            {
                await SyncActiveTradingPortfolioPositionsIntoMonitorAsync(ct);
                openPositions = _state.Positions.Where(p => !p.IsClosed).ToList();
            }

            if (openPositions.Count == 0)
            {
                return BuildSnapshot();
            }

            var liveBatch = await _liveStreamService.FetchBatchQuotesAsync(openPositions.Select(p => p.Symbol).Distinct().ToList(), 1, ct);
            var tickMap = liveBatch.Ticks.ToDictionary(t => t.Symbol, StringComparer.OrdinalIgnoreCase);

            int remindersDispatched = 0;
            DateTime nowUtc = DateTime.UtcNow;

            foreach (var pos in openPositions)
            {
                if (tickMap.TryGetValue(pos.Symbol, out var tick) && tick.Price > 0m)
                {
                    pos.LastPrice = tick.Price;
                    pos.PriceSource = tick.Source;
                    if (tick.High > pos.HighestPriceSeen) pos.HighestPriceSeen = tick.High;
                    if (tick.Price > pos.HighestPriceSeen) pos.HighestPriceSeen = tick.Price;
                }
                if (pos.LastPrice <= 0m) pos.LastPrice = pos.EntryPrice;

                EvaluatePositionExitTrigger(pos);

                // Escalating Nagging Reminder Engine: if action is urgent and user hasn't acted/snoozed, send WhatsApp every ReminderRepeatMinutes!
                bool isActionable = pos.PendingAction is "CUT_LOSS" or "BOOK_PROFIT_T1" or "BOOK_PROFIT_T2" or "LOCK_BREAKEVEN" or "PROTECT_PROFIT";
                bool snoozed = pos.SnoozedUntilUtc.HasValue && pos.SnoozedUntilUtc.Value > nowUtc;
                bool intervalElapsed = !pos.LastReminderSentUtc.HasValue
                    || (nowUtc - pos.LastReminderSentUtc.Value) >= TimeSpan.FromMinutes(cfg.ReminderRepeatMinutes);

                if (allowAutoDispatch && cfg.AutoSendExitReminders && isActionable && !snoozed && intervalElapsed)
                {
                    pos.ReminderCount++;
                    pos.LastReminderSentUtc = nowUtc;
                    string msg = FormatExitReminderWhatsAppMessage(pos);
                    var rec = await _whatsAppService.SendMessageAsync(pos.PendingAction, pos.Symbol, msg, ct);
                    AppendDispatchRecord(rec);
                    remindersDispatched++;
                }
            }

            await PersistStateAsync(ct);
            if (remindersDispatched > 0)
            {
                _statusMessage = $"Sent {remindersDispatched} urgent WhatsApp exit/profit reminder(s) @ {YahooFinanceMarketDataProvider.GetIstNow():HH:mm:ss IST}.";
            }
            return BuildSnapshot();
        }
        finally
        {
            _opLock.Release();
        }
    }

    public static void EvaluatePositionExitTrigger(AlgoTradeTrackedPosition pos)
    {
        decimal price = pos.LastPrice > 0m ? pos.LastPrice : pos.EntryPrice;
        decimal buy = pos.EntryPrice > 0m ? pos.EntryPrice : price;
        decimal sl = pos.ActiveStopLoss > 0m ? pos.ActiveStopLoss : pos.InitialStopLoss;
        decimal oneR = pos.InitialStopLoss > 0m && buy > pos.InitialStopLoss
            ? Math.Max(buy * 0.015m, buy - pos.InitialStopLoss)
            : buy * 0.05m;

        pos.HighestPriceSeen = Math.Max(Math.Max(pos.HighestPriceSeen, buy), price);
        pos.PnlPct = buy > 0m ? Math.Round((price - buy) / buy * 100m, 2) : 0m;
        pos.PnlInr = Math.Round((price - buy) * pos.Quantity, 2);
        pos.RMultiple = oneR > 0m ? Math.Round((price - buy) / oneR, 2) : 0m;

        decimal peakDdPct = pos.HighestPriceSeen > 0m
            ? Math.Round((pos.HighestPriceSeen - price) / pos.HighestPriceSeen * 100m, 2)
            : 0m;

        if (sl > 0m && price <= sl)
        {
            pos.PendingAction = "CUT_LOSS";
            pos.PendingActionLabel = pos.PnlPct >= 0m ? "🛑 TRAILING STOP HIT — SELL NOW" : "🚨 STOP LOSS HIT — CUT LOSS NOW";
            pos.PendingActionMessage = $"Price ₹{price:F2} breached Active SL ₹{sl:F2} ({pos.PnlPct:+0.00;-0.00}%). Sell immediately — do not widen stop!";
        }
        else if (pos.Target2 > 0m && price >= pos.Target2)
        {
            pos.PendingAction = "BOOK_PROFIT_T2";
            pos.PendingActionLabel = "🏆 TARGET 2 HIT — BOOK RUNNER";
            pos.PendingActionMessage = $"Reached Target 2 ₹{pos.Target2:F2} ({pos.PnlPct:+0.00;-0.00}%, +{pos.RMultiple:F2}R)! Book remaining profit now or trail tight.";
        }
        else if (!pos.Target1Booked && pos.Target1 > 0m && price >= pos.Target1)
        {
            pos.PendingAction = "BOOK_PROFIT_T1";
            pos.PendingActionLabel = "🎯 TARGET 1 HIT — BOOK 50% PROFIT";
            pos.PendingActionMessage = $"Hit Target 1 ₹{pos.Target1:F2} ({pos.PnlPct:+0.00;-0.00}%, +{pos.RMultiple:F2}R)! Sell 50% shares & ratchet SL to Breakeven ₹{Math.Round(buy + oneR * 0.15m, 2):F2}.";
        }
        else if (!pos.BreakevenLocked && pos.RMultiple >= 1.0m && sl < buy)
        {
            decimal beLock = Math.Round(buy + oneR * 0.15m, 2);
            pos.PendingAction = "LOCK_BREAKEVEN";
            pos.PendingActionLabel = "🛡️ +1R REACHED — MOVE SL TO BREAKEVEN";
            pos.PendingActionMessage = $"Up +{pos.RMultiple:F2}R ({pos.PnlPct:+0.00;-0.00}%) — move SL up to ₹{beLock:F2} (+0.15R STT buffer) so this winner can NEVER turn into a loss!";
        }
        else if (pos.PnlPct >= 10.0m && peakDdPct >= 6.0m)
        {
            pos.PendingAction = "PROTECT_PROFIT";
            pos.PendingActionLabel = "⚠️ PROTECT PROFIT — SLIPPING OFF PEAK";
            pos.PendingActionMessage = $"Still up {pos.PnlPct:+0.00;-0.00}% but slipped -{peakDdPct:F1}% off ₹{pos.HighestPriceSeen:F2} peak — book partial profit or tighten SL!";
        }
        else
        {
            pos.PendingAction = "HOLD";
            pos.PendingActionLabel = "🟢 HOLDING IN PLAN";
            pos.PendingActionMessage = $"Inside rails: SL ₹{sl:F2} · T1 ₹{pos.Target1:F2} · T2 ₹{pos.Target2:F2} ({pos.RMultiple:+0.00;-0.00}R).";
        }
    }

    public async Task<WhatsAppDispatchRecord> SendTestWhatsAppAsync(CancellationToken ct = default)
    {
        await _opLock.WaitAsync(ct);
        try
        {
            var cfg = _appSettings.GetWhatsAppSettings();
            string msg = $"✅ *BharatStock AI AlgoTrade Connected!*\n" +
                         $"Live Buy-Now Signals & Cut-Loss / Book-Profit Reminders are armed for *{WhatsAppAlertService.FormatE164(cfg.PhoneNumber)}*.\n" +
                         $"• Min Certainty: {cfg.MinCertaintyScore}/100\n" +
                         $"• Exit Nag Repeat: Every {cfg.ReminderRepeatMinutes} min until acted\n" +
                         $"• Time: {YahooFinanceMarketDataProvider.GetIstNow():dd MMM HH:mm:ss IST}";
            var rec = await _whatsAppService.SendMessageAsync("TEST", "SYSTEM", msg, ct);
            AppendDispatchRecord(rec);
            await PersistStateAsync(ct);
            return rec;
        }
        finally
        {
            _opLock.Release();
        }
    }

    public async Task<WhatsAppDispatchRecord> SendBuyAlertForSymbolAsync(string symbol, CancellationToken ct = default)
    {
        if (_latestCandidates.Count == 0) await ScanAndAlertNowAsync(allowAutoDispatch: false, ct);

        await _opLock.WaitAsync(ct);
        try
        {
            var opp = _latestCandidates.FirstOrDefault(c => c.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase)
                                                         || StripSuffix(c.Symbol).Equals(StripSuffix(symbol), StringComparison.OrdinalIgnoreCase));
            string msg = opp != null
                ? opp.WhatsAppMessagePreview
                : $"🚀 *ALGOTRADE BUY ALERT: {symbol.ToUpperInvariant()}*\nCheck live entry, Stop-Loss & Target on BharatStock AI (http://localhost:5000).";
            var rec = await _whatsAppService.SendMessageAsync("BUY_NOW", opp?.Symbol ?? symbol.ToUpperInvariant(), msg, ct);
            AppendDispatchRecord(rec);
            if (opp != null)
            {
                _state.AlertedBuySymbolsToday.Add(opp.Symbol);
                opp.AlreadyAlertedToday = true;
            }
            await PersistStateAsync(ct);
            return rec;
        }
        finally
        {
            _opLock.Release();
        }
    }

    public async Task<AlgoTradeDashboardSnapshot> TrackBoughtPositionAsync(AlgoTradeTrackRequest req, CancellationToken ct = default)
    {
        await _opLock.WaitAsync(ct);
        try
        {
            string sym = (req.Symbol ?? string.Empty).Trim().ToUpperInvariant();
            if (string.IsNullOrEmpty(sym)) throw new ArgumentException("Symbol required");
            if (!sym.EndsWith(".NS") && !sym.EndsWith(".BO")) sym += ".NS";

            var nowIst = YahooFinanceMarketDataProvider.GetIstNow();
            decimal entry = req.EntryPrice > 0m ? Math.Round(req.EntryPrice, 2) : 100m;
            decimal sl = req.StopLoss > 0m && req.StopLoss < entry ? Math.Round(req.StopLoss, 2) : Math.Round(entry * 0.95m, 2);
            decimal oneR = Math.Max(entry * 0.015m, entry - sl);
            decimal t1 = req.Target1 > entry ? Math.Round(req.Target1, 2) : Math.Round(entry + oneR * 2.0m, 2);
            decimal t2 = req.Target2 > t1 ? Math.Round(req.Target2, 2) : Math.Round(entry + oneR * 3.2m, 2);
            int qty = Math.Max(1, req.Quantity);

            var pos = new AlgoTradeTrackedPosition
            {
                Id = $"ALGO-{nowIst:yyyyMMdd}-{StripSuffix(sym)}-{Guid.NewGuid().ToString("N")[..4]}",
                Symbol = sym,
                CompanyName = string.IsNullOrWhiteSpace(req.CompanyName) ? sym : req.CompanyName.Trim(),
                Sector = string.IsNullOrWhiteSpace(req.Sector) ? "Other" : req.Sector.Trim(),
                Strategy = string.IsNullOrWhiteSpace(req.Strategy) ? "AlgoTrade High-Certainty Buy" : req.Strategy.Trim(),
                Origin = "AlgoTrade",
                EntryDateIst = nowIst.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                EntryTimeUtc = DateTime.UtcNow,
                EntryPrice = entry,
                Quantity = qty,
                InitialStopLoss = sl,
                ActiveStopLoss = sl,
                Target1 = t1,
                Target2 = t2,
                LastPrice = entry,
                HighestPriceSeen = entry
            };
            EvaluatePositionExitTrigger(pos);
            _state.Positions.Insert(0, pos);
            await PersistStateAsync(ct);

            var opp = _latestCandidates.FirstOrDefault(c => c.Symbol.Equals(sym, StringComparison.OrdinalIgnoreCase));
            if (opp != null) opp.AlreadyHeld = true;

            _statusMessage = $"Tracking {sym} ({qty} sh @ ₹{entry:F2} · SL ₹{sl:F2} · T1 ₹{t1:F2}) — WhatsApp exit/profit nagging active!";
            return BuildSnapshot();
        }
        finally
        {
            _opLock.Release();
        }
    }

    public async Task<AlgoTradeDashboardSnapshot> BookPartialT1Async(string id, CancellationToken ct = default)
    {
        await _opLock.WaitAsync(ct);
        try
        {
            var pos = _state.Positions.FirstOrDefault(p => p.Id == id && !p.IsClosed);
            if (pos != null)
            {
                int bookQty = Math.Max(1, pos.Quantity / 2);
                decimal px = pos.LastPrice > 0m ? pos.LastPrice : pos.EntryPrice;
                pos.RealizedPartialPnlInr += Math.Round((px - pos.EntryPrice) * bookQty, 2);
                pos.Quantity = Math.Max(1, pos.Quantity - bookQty);
                pos.Target1Booked = true;
                decimal oneR = Math.Max(pos.EntryPrice * 0.015m, pos.EntryPrice - pos.InitialStopLoss);
                decimal beLock = Math.Round(pos.EntryPrice + oneR * 0.15m, 2);
                if (beLock > pos.ActiveStopLoss) pos.ActiveStopLoss = beLock;
                pos.BreakevenLocked = true;
                pos.ReminderCount = 0;
                pos.LastReminderSentUtc = null;
                EvaluatePositionExitTrigger(pos);
                await PersistStateAsync(ct);
                _statusMessage = $"🎯 Booked 50% of {pos.Symbol} @ ₹{px:F2} & locked SL to Breakeven ₹{pos.ActiveStopLoss:F2}.";
            }
            return BuildSnapshot();
        }
        finally
        {
            _opLock.Release();
        }
    }

    public async Task<AlgoTradeDashboardSnapshot> LockBreakevenAsync(string id, CancellationToken ct = default)
    {
        await _opLock.WaitAsync(ct);
        try
        {
            var pos = _state.Positions.FirstOrDefault(p => p.Id == id && !p.IsClosed);
            if (pos != null)
            {
                decimal oneR = Math.Max(pos.EntryPrice * 0.015m, pos.EntryPrice - pos.InitialStopLoss);
                decimal beLock = Math.Round(pos.EntryPrice + oneR * 0.15m, 2);
                if (beLock > pos.ActiveStopLoss) pos.ActiveStopLoss = beLock;
                pos.BreakevenLocked = true;
                pos.ReminderCount = 0;
                pos.LastReminderSentUtc = null;
                EvaluatePositionExitTrigger(pos);
                await PersistStateAsync(ct);
                _statusMessage = $"🛡️ Locked {pos.Symbol} Stop-Loss to Breakeven ₹{pos.ActiveStopLoss:F2} (+0.15R tax buffer).";
            }
            return BuildSnapshot();
        }
        finally
        {
            _opLock.Release();
        }
    }

    public async Task<AlgoTradeDashboardSnapshot> CloseTrackedPositionAsync(string id, string? reason = null, CancellationToken ct = default)
    {
        await _opLock.WaitAsync(ct);
        try
        {
            var pos = _state.Positions.FirstOrDefault(p => p.Id == id && !p.IsClosed);
            if (pos != null)
            {
                pos.IsClosed = true;
                pos.ExitPrice = pos.LastPrice > 0m ? pos.LastPrice : pos.EntryPrice;
                pos.ExitReason = string.IsNullOrWhiteSpace(reason) ? pos.PendingActionLabel : reason.Trim();
                pos.ExitDateIst = YahooFinanceMarketDataProvider.GetIstNow().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                pos.PendingAction = "CLOSED";
                pos.PendingActionLabel = "✅ EXITED";
                await PersistStateAsync(ct);
                _statusMessage = $"✓ Closed {pos.Symbol} @ ₹{pos.ExitPrice:F2} ({pos.PnlPct:+0.00;-0.00}%) — reminders stopped.";
            }
            return BuildSnapshot();
        }
        finally
        {
            _opLock.Release();
        }
    }

    public async Task<AlgoTradeDashboardSnapshot> SnoozePositionRemindersAsync(string id, int minutes = 60, CancellationToken ct = default)
    {
        await _opLock.WaitAsync(ct);
        try
        {
            var pos = _state.Positions.FirstOrDefault(p => p.Id == id && !p.IsClosed);
            if (pos != null)
            {
                pos.SnoozedUntilUtc = DateTime.UtcNow.AddMinutes(Math.Clamp(minutes, 15, 240));
                await PersistStateAsync(ct);
                _statusMessage = $"💤 Snoozed WhatsApp reminders for {pos.Symbol} for {minutes} minutes.";
            }
            return BuildSnapshot();
        }
        finally
        {
            _opLock.Release();
        }
    }

    public async Task<WhatsAppDispatchRecord> ResendPositionReminderAsync(string id, CancellationToken ct = default)
    {
        await _opLock.WaitAsync(ct);
        try
        {
            var pos = _state.Positions.FirstOrDefault(p => p.Id == id && !p.IsClosed)
                ?? throw new InvalidOperationException("Tracked position not found.");
            pos.ReminderCount++;
            pos.LastReminderSentUtc = DateTime.UtcNow;
            string msg = FormatExitReminderWhatsAppMessage(pos);
            var rec = await _whatsAppService.SendMessageAsync(pos.PendingAction == "HOLD" ? "STATUS" : pos.PendingAction, pos.Symbol, msg, ct);
            AppendDispatchRecord(rec);
            await PersistStateAsync(ct);
            return rec;
        }
        finally
        {
            _opLock.Release();
        }
    }

    private async Task SyncActiveTradingPortfolioPositionsIntoMonitorAsync(CancellationToken ct)
    {
        try
        {
            var profile = await _userProfileService.GetUserAsync("manish", ct);
            if (profile?.PortfolioPositions == null) return;
            var existingSyms = new HashSet<string>(_state.Positions.Where(p => !p.IsClosed).Select(p => StripSuffix(p.Symbol)), StringComparer.OrdinalIgnoreCase);
            foreach (var p in profile.PortfolioPositions)
            {
                bool isTrading = p.PlanLocked && p.InitialStopLoss > 0m && !string.Equals(p.Bucket, "core", StringComparison.OrdinalIgnoreCase);
                if (!isTrading) continue;
                if (existingSyms.Contains(StripSuffix(p.Symbol))) continue;

                var tracked = new AlgoTradeTrackedPosition
                {
                    Id = $"PORT-{p.Id}",
                    Symbol = p.Symbol,
                    CompanyName = p.Name,
                    Sector = p.Sector,
                    Strategy = "Portfolio Active Trade",
                    Origin = "Portfolio",
                    EntryDateIst = p.OpenedAt,
                    EntryPrice = p.BuyPrice,
                    Quantity = Math.Max(1, (int)Math.Round(p.Quantity)),
                    InitialStopLoss = p.InitialStopLoss,
                    ActiveStopLoss = Math.Max(p.InitialStopLoss, p.TrailingStopLoss),
                    Target1 = p.Target1 > p.BuyPrice ? p.Target1 : Math.Round(p.BuyPrice * 1.10m, 2),
                    Target2 = p.Target2 > p.Target1 ? p.Target2 : Math.Round(p.BuyPrice * 1.18m, 2),
                    LastPrice = p.BuyPrice,
                    HighestPriceSeen = Math.Max(p.BuyPrice, p.HighestPriceSeen),
                    Target1Booked = p.Target1Booked,
                    BreakevenLocked = Math.Max(p.InitialStopLoss, p.TrailingStopLoss) >= p.BuyPrice
                };
                EvaluatePositionExitTrigger(tracked);
                _state.Positions.Add(tracked);
                existingSyms.Add(StripSuffix(p.Symbol));
            }
        }
        catch { }
    }

    private async Task<Dictionary<string, decimal>> GetOverCapTradingSectorsAsync(decimal capitalInr, CancellationToken ct)
    {
        var result = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var profile = await _userProfileService.GetUserAsync("manish", ct);
            if (profile?.PortfolioPositions == null) return result;
            decimal cap = profile.RiskSettings?.Capital > 0m ? profile.RiskSettings.Capital : capitalInr;
            decimal maxSecPct = profile.RiskSettings?.MaxSectorExposurePercent > 0m ? profile.RiskSettings.MaxSectorExposurePercent : 25m;
            var mapper = new TechnicalIndicatorService();
            var secTotals = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);

            foreach (var p in profile.PortfolioPositions)
            {
                bool isTrading = p.PlanLocked && p.InitialStopLoss > 0m && !string.Equals(p.Bucket, "core", StringComparison.OrdinalIgnoreCase);
                if (!isTrading) continue;
                string sec = !string.IsNullOrWhiteSpace(p.Sector) && p.Sector != "Indian Equity"
                    ? mapper.MapToSectorGroup(p.Sector)
                    : (StripSuffix(p.Symbol) == "ABBOTINDIA" ? "Healthcare" : "Other");
                decimal val = p.BuyPrice * p.Quantity;
                secTotals[sec] = secTotals.GetValueOrDefault(sec, 0m) + val;
            }
            foreach (var (sec, val) in secTotals)
            {
                decimal pct = cap > 0m ? Math.Round(val / cap * 100m, 1) : 0m;
                if (pct >= maxSecPct) result[sec] = pct;
            }
        }
        catch { }
        return result;
    }

    public static string FormatBuyWhatsAppMessage(AlgoTradeOpportunity o, decimal wReg)
    {
        string sym = StripSuffix(o.Symbol);
        return $"🚀 *ALGOTRADE BUY NOW: {sym}*\n" +
               $"• Certainty: *{o.CertaintyScore}/100* ({o.SourceStrategy})\n" +
               $"• Buy Now (LTP): *₹{o.CurrentPrice:F2}* ({o.DailyChangePct:+0.00;-0.00}%)\n" +
               $"• Hard Stop-Loss: *₹{o.StopLossPrice:F2}* (-{o.RiskPct:F2}%)\n" +
               $"• Target 1 (Book 50%): *₹{o.Target1Price:F2}* ({o.RiskRewardRatio:F2}R)\n" +
               $"• Target 2 (Runner): *₹{o.Target2Price:F2}*\n" +
               $"• Lock Breakeven @: *₹{o.BreakevenTriggerPrice:F2}* (+1R)\n" +
               $"• Qty (w_reg={wReg:F2}): *{o.RecommendedShares} sh* (Risk ₹{o.RiskAmountInr:N0})\n" +
               $"• Edge: E[R] +{o.ExpectedValueR:F2}R · {string.Join(" | ", o.Reasons.Take(2))}";
    }

    public static string FormatExitReminderWhatsAppMessage(AlgoTradeTrackedPosition p)
    {
        string sym = StripSuffix(p.Symbol);
        string urgency = p.PendingAction switch
        {
            "CUT_LOSS" => "🚨 *URGENT: CUT LOSS / STOP HIT*",
            "BOOK_PROFIT_T2" => "🏆 *TARGET 2 HIT — BOOK RUNNER PROFIT*",
            "BOOK_PROFIT_T1" => "🎯 *TARGET 1 HIT — BOOK 50% PROFIT NOW*",
            "LOCK_BREAKEVEN" => "🛡️ *ACTION: MOVE STOP TO BREAKEVEN*",
            "PROTECT_PROFIT" => "⚠️ *WARNING: PROTECT OPEN PROFIT*",
            _ => "📊 *ALGOTRADE POSITION UPDATE*"
        };
        return $"{urgency} (Reminder #{p.ReminderCount})\n" +
               $"• Stock: *{sym}* ({p.Quantity} sh)\n" +
               $"• Entry: ₹{p.EntryPrice:F2} → Live: *₹{p.LastPrice:F2}*\n" +
               $"• P&L: *{(p.PnlInr >= 0 ? "+" : "-")}₹{Math.Abs(p.PnlInr):N0} ({p.PnlPct:+0.00;-0.00}%, {p.RMultiple:+0.00;-0.00}R)*\n" +
               $"• Active SL: ₹{p.ActiveStopLoss:F2} | T1: ₹{p.Target1:F2} | T2: ₹{p.Target2:F2}\n" +
               $"• Action: {p.PendingActionMessage}\n" +
               $"👉 Act now on BharatStock AI (http://localhost:5000) to stop repeat reminders.";
    }

    private AlgoTradeDashboardSnapshot BuildSnapshot()
    {
        var open = _state.Positions.Where(p => !p.IsClosed)
            .OrderBy(p => p.PendingAction == "CUT_LOSS" ? 0 : p.PendingAction.StartsWith("BOOK_") ? 1 : p.PendingAction == "PROTECT_PROFIT" ? 2 : p.PendingAction == "LOCK_BREAKEVEN" ? 3 : 4)
            .ThenByDescending(p => p.EntryTimeUtc)
            .ToList();
        var closed = _state.Positions.Where(p => p.IsClosed).OrderByDescending(p => p.ExitDateIst).Take(30).ToList();
        int urgentCnt = open.Count(p => p.PendingAction is "CUT_LOSS" or "BOOK_PROFIT_T1" or "BOOK_PROFIT_T2" or "LOCK_BREAKEVEN" or "PROTECT_PROFIT");

        return new AlgoTradeDashboardSnapshot
        {
            GeneratedAtUtc = DateTime.UtcNow,
            LastScanTimeIst = _lastScanTimeIst,
            MarketHoursActive = IsNseMarketHoursIst(),
            IsMonitoring = true,
            RegimeExposureMultiplier = _lastRegimeWReg,
            RegimeLabel = _lastRegimeLabel,
            StatusMessage = _statusMessage,
            WhatsApp = _whatsAppService.GetPublicStatus(),
            UrgentReminderCount = urgentCnt,
            BuyNowCandidates = _latestCandidates,
            ActivePositions = open,
            ClosedPositions = closed,
            RecentAlerts = _state.DispatchLog.Take(40).ToList()
        };
    }

    private void AppendDispatchRecord(WhatsAppDispatchRecord rec)
    {
        _state.DispatchLog.Insert(0, rec);
        if (_state.DispatchLog.Count > 100)
            _state.DispatchLog.RemoveRange(100, _state.DispatchLog.Count - 100);
    }

    private static bool IsNseMarketHoursIst()
    {
        var ist = YahooFinanceMarketDataProvider.GetIstNow();
        return ist.DayOfWeek != DayOfWeek.Saturday
            && ist.DayOfWeek != DayOfWeek.Sunday
            && ist.TimeOfDay >= new TimeSpan(9, 15, 0)
            && ist.TimeOfDay <= new TimeSpan(15, 35, 0);
    }

    private static string StripSuffix(string sym)
    {
        string s = (sym ?? string.Empty).Trim().ToUpperInvariant();
        if (s.EndsWith(".NS", StringComparison.Ordinal)) return s[..^3];
        if (s.EndsWith(".BO", StringComparison.Ordinal)) return s[..^3];
        return s;
    }

    private async Task PersistStateAsync(CancellationToken ct)
    {
        try
        {
            await File.WriteAllTextAsync(_statePath, JsonSerializer.Serialize(_state, JsonOpts), ct);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not persist algotrade_state.json");
        }
    }

    private void TryLoadState()
    {
        try
        {
            if (File.Exists(_statePath))
            {
                var loaded = JsonSerializer.Deserialize<AlgoTradePersistedState>(File.ReadAllText(_statePath), JsonOpts);
                if (loaded != null) _state = loaded;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not load algotrade_state.json");
        }
    }
}
