using IndianStockAnalyzer.Models;
using IndianStockAnalyzer.Services;
using IndianStockAnalyzer.Services.Evolution;
using Microsoft.AspNetCore.Mvc;

var builder = WebApplication.CreateBuilder(args);

// Register Market Data Adapter, Analysis, Risk Sizing, Backtesting & Evolution Research Services
builder.Services.AddHttpClient("MarketData", client =>
{
    client.Timeout = TimeSpan.FromSeconds(15);
});
builder.Services.AddSingleton<IMarketDataProvider, YahooFinanceMarketDataProvider>();
builder.Services.AddSingleton<IAppSettingsService, AppSettingsService>();
builder.Services.AddSingleton<IStockIntelligenceService, StockIntelligenceService>();
builder.Services.AddSingleton<ITechnicalAnalysisService, TechnicalAnalysisService>();
builder.Services.AddSingleton<IPositionSizingService, PositionSizingService>();
builder.Services.AddSingleton<IUniverseAlgoOptimizerService, UniverseAlgoOptimizerService>();

// Self-Evolving Nifty 500 Research Engine Services (Section 13 clean separation)
builder.Services.AddSingleton<IHistoricalDataValidationService, HistoricalDataValidationService>();
builder.Services.AddSingleton<IUniverseDataService, UniverseDataService>();
builder.Services.AddSingleton<IMarketRegimeService, MarketRegimeService>();
builder.Services.AddSingleton<ITechnicalIndicatorService, TechnicalIndicatorService>();
builder.Services.AddSingleton<IStrategyGenomeService, StrategyGenomeService>();
builder.Services.AddSingleton<IGeneticOperatorsService, GeneticOperatorsService>();
builder.Services.AddSingleton<IBacktestingEngineService, BacktestingEngineService>();
builder.Services.AddSingleton<IPortfolioSimulationService, PortfolioSimulationService>();
builder.Services.AddSingleton<IFitnessEvaluationService, FitnessEvaluationService>();
builder.Services.AddSingleton<IWalkForwardValidationService, WalkForwardValidationService>();
builder.Services.AddSingleton<IStrategyApprovalService, StrategyApprovalService>();
builder.Services.AddSingleton<IEvolutionPersistenceService, EvolutionPersistenceService>();
builder.Services.AddSingleton<ILocalHistoricalDataStore, LocalHistoricalDataStore>();
builder.Services.AddSingleton<IIntradayHistoricalDataStore, IntradayHistoricalDataStore>();
builder.Services.AddSingleton<IRuleGaAccelerator, RuleGaAccelerator>();
builder.Services.AddSingleton<IEvolutionReportingService, EvolutionReportingService>();
builder.Services.AddSingleton<IEvolutionEngineService, EvolutionEngineService>();
builder.Services.AddSingleton<INifty500RuleGaService, Nifty500RuleGaService>();
builder.Services.AddSingleton<ISmartMoneyDetectorService, SmartMoneyDetectorService>();
builder.Services.AddSingleton<ISmartMoneyGaService, SmartMoneyGaService>();
builder.Services.AddSingleton<IBreakoutSupportScreenerService, BreakoutSupportScreenerService>();
builder.Services.AddSingleton<IWyckoffScreenerService, WyckoffScreenerService>();
builder.Services.AddSingleton<IPositionAdvisorService, PositionAdvisorService>();
builder.Services.AddSingleton<ILiveMarketStreamService, LiveMarketStreamService>();
builder.Services.AddSingleton<IWhatsAppAlertService, WhatsAppAlertService>();
builder.Services.AddSingleton<AlgoTradeEngineService>();
builder.Services.AddSingleton<IAlgoTradeEngineService>(sp => sp.GetRequiredService<AlgoTradeEngineService>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<AlgoTradeEngineService>());
builder.Services.AddSingleton<DailyMoversPatternService>();
builder.Services.AddSingleton<IDailyMoversPatternService>(sp => sp.GetRequiredService<DailyMoversPatternService>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<DailyMoversPatternService>());
builder.Services.AddSingleton<AutoTradeTrackerService>();
builder.Services.AddSingleton<IAutoTradeTrackerService>(sp => sp.GetRequiredService<AutoTradeTrackerService>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<AutoTradeTrackerService>());
builder.Services.AddSingleton<StrategyArenaService>();
builder.Services.AddSingleton<IStrategyArenaService>(sp => sp.GetRequiredService<StrategyArenaService>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<StrategyArenaService>());
builder.Services.AddSingleton<PostMarketReconciliationService>();
builder.Services.AddSingleton<IPostMarketReconciliationService>(sp => sp.GetRequiredService<PostMarketReconciliationService>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<PostMarketReconciliationService>());

builder.Services.AddSingleton<IInstitutionalDataScraperService, InstitutionalDataScraperService>();
builder.Services.AddSingleton<IStockDataService, StockDataService>();
builder.Services.AddSingleton<IBacktestService, BacktestService>();
builder.Services.AddSingleton<IUserProfilePersistenceService, UserProfilePersistenceService>();
builder.Services.AddSingleton<IZerodhaKiteService, ZerodhaKiteService>();

// Enable CORS for flexibility
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        policy.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader();
    });
});

var app = builder.Build();

// Recover persisted evolution checkpoint on startup without losing completed generations
await app.Services.GetRequiredService<IEvolutionEngineService>().InitializeFromPersistenceAsync();

app.UseCors();
app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        var ext = Path.GetExtension(ctx.File.Name);
        if (ext.Equals(".html", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".css", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".js", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Context.Response.Headers["Cache-Control"] = "no-cache, no-store, must-revalidate";
            ctx.Context.Response.Headers["Pragma"] = "no-cache";
            ctx.Context.Response.Headers["Expires"] = "0";
        }
    }
});

// REST API Endpoints

// 1. Analyze specific stock
app.MapGet("/api/stocks/{symbol}", async (
    string symbol,
    [FromQuery] string? range,
    [FromQuery] string? regime,
    [FromQuery] bool? refreshFromSource,
    IStockDataService stockService,
    CancellationToken ct) =>
{
    try
    {
        var result = await stockService.GetStockAnalysisAsync(symbol, range ?? "1y", regime ?? "auto", ct, refreshFromSource ?? false, includeExtendedData: true);
        return Results.Ok(result);
    }
    catch (Exception ex)
    {
        return Results.Problem(detail: ex.Message, title: "Failed to analyze stock");
    }
});

// 2. Watchlist scanner
app.MapGet("/api/watchlist", async ([FromQuery] string? regime, IStockDataService stockService, CancellationToken ct) =>
{
    try
    {
        var list = await stockService.GetWatchlistAsync(regime ?? "auto", ct);
        return Results.Ok(list);
    }
    catch (Exception ex)
    {
        return Results.Problem(detail: ex.Message, title: "Failed to load watchlist");
    }
});

app.MapGet("/api/watchlist/status", ([FromQuery] string? regime, IStockDataService stockService) =>
{
    return Results.Ok(stockService.GetWatchlistScanStatus(regime ?? "strong_bullish"));
});

// 2.5 Auto Market Regime Engine (NIFTY 50, India VIX, Nifty 500 Breadth, A/D Ratio, Top Sectors)
app.MapGet("/api/market-regime", async (IStockDataService stockService, CancellationToken ct) =>
{
    try
    {
        var info = await stockService.GetMarketRegimeAsync(ct);
        return Results.Ok(info);
    }
    catch (Exception ex)
    {
        return Results.Problem(detail: ex.Message, title: "Failed to calculate market regime");
    }
});

// 2.6 Sector Strength Ranking
app.MapGet("/api/sectors", async ([FromQuery] string? regime, IStockDataService stockService, CancellationToken ct) =>
{
    try
    {
        var sectors = await stockService.GetSectorStrengthAsync(regime ?? "auto", ct);
        return Results.Ok(sectors);
    }
    catch (Exception ex)
    {
        return Results.Problem(detail: ex.Message, title: "Failed to compute sector strength");
    }
});

// 2.7 Position Sizing & Risk Calculator
app.MapPost("/api/position-size", ([FromBody] PositionSizingRequest request, IPositionSizingService sizingService) =>
{
    var result = sizingService.Calculate(request);
    return Results.Ok(result);
});

// 2.8 Historical Backtesting Engine
app.MapPost("/api/backtest", async ([FromBody] BacktestRequest request, IBacktestService backtestService, CancellationToken ct) =>
{
    try
    {
        var result = await backtestService.RunBacktestAsync(request, ct);
        return Results.Ok(result);
    }
    catch (Exception ex)
    {
        return Results.Problem(detail: ex.Message, title: "Failed to execute historical backtest");
    }
});

// 2.9 Iterative 500-Stock Universe Algo Optimizer
app.MapGet("/api/algo-optimizer", (IStockDataService stockService) =>
{
    var latest = stockService.GetLatestUniverseOptimization();
    if (latest == null)
    {
        return Results.Ok(new { isReady = false, message = "Nifty 500 iterative optimization has not completed yet." });
    }
    return Results.Ok(new
    {
        isReady = true,
        latest.GeneratedAtUtc,
        latest.StocksEvaluated,
        latest.TotalUniverseStocks,
        latest.ApprovedStocksCount,
        latest.PositiveReturnStocksCount,
        latest.PositiveReturnStocksPercent,
        latest.OutOfSamplePositivePercent,
        latest.UniverseAvgReturnPercent,
        latest.UniverseMedianReturnPercent,
        latest.UniverseWinRatePercent,
        latest.UniverseProfitFactor,
        latest.ExecutionMilliseconds,
        latest.BestGenome,
        bestParametersSummary = latest.BestGenome.Describe(),
        latest.Iterations
    });
});

app.MapPost("/api/algo-optimizer/run", async ([FromQuery] int? iterations, IStockDataService stockService, CancellationToken ct) =>
{
    try
    {
        var result = await stockService.RunUniverseAlgoOptimizationAsync(iterations ?? 8, ct);
        return Results.Ok(new
        {
            isReady = true,
            result.GeneratedAtUtc,
            result.StocksEvaluated,
            result.TotalUniverseStocks,
            result.ApprovedStocksCount,
            result.PositiveReturnStocksCount,
            result.PositiveReturnStocksPercent,
            result.OutOfSamplePositivePercent,
            result.UniverseAvgReturnPercent,
            result.UniverseMedianReturnPercent,
            result.UniverseWinRatePercent,
            result.UniverseProfitFactor,
            result.ExecutionMilliseconds,
            result.BestGenome,
            bestParametersSummary = result.BestGenome.Describe(),
            result.Iterations
        });
    }
    catch (Exception ex)
    {
        return Results.Problem(detail: ex.Message, title: "Failed to optimize 500-stock universe algorithm");
    }
});

// 2.10 Advanced Self-Evolving Nifty 500 Research & Optimization Engine (Evolution Lab APIs)
app.MapGet("/api/evolution/current", (IEvolutionEngineService evo) =>
{
    var exp = evo.GetCurrentExperiment();
    if (exp == null) return Results.Ok(new { hasExperiment = false });

    return Results.Ok(new
    {
        hasExperiment = true,
        exp.ExperimentId,
        exp.SoftwareVersion,
        exp.StartedAtUtc,
        exp.CompletedAtUtc,
        exp.LifecycleState,
        exp.IsRunning,
        exp.IsPaused,
        exp.IsCancelled,
        exp.CurrentSeedIndex,
        exp.CurrentGeneration,
        exp.TotalGenerations,
        exp.IsEliteRefresh,
        exp.SourceEliteExperimentId,
        exp.ElitesEvolvedAtUtc,
        exp.StatusMessage,
        exp.Config,
        dataReadinessSummary = exp.DataReadiness == null ? null : new
        {
            exp.DataReadiness.GeneratedAtUtc,
            exp.DataReadiness.TotalConstituents,
            exp.DataReadiness.AvailableStocks,
            exp.DataReadiness.UnavailableStocks,
            exp.DataReadiness.SwingEligibleCount,
            exp.DataReadiness.PositionalEligibleCount,
            exp.DataReadiness.CorporateActionsAdjustedCount,
            exp.DataReadiness.SurvivorshipBiasLimitation
        },
        exp.BestGlobalSwingGenome,
        exp.BestGlobalPositionalGenome,
        exp.BestOverallGenome,
        exp.BestInSampleMetrics,
        exp.WalkForwardReport,
        finalApprovalStatus = exp.FinalApprovalStatus.ToString(),
        exp.ApprovalReason,
        exp.GenerationHistory,
        exp.StrategyFamilyRankings,
        exp.SectorReports,
        exp.ComparisonVsOriginal,
        stockReportSummary = new
        {
            total = exp.StockReports.Count,
            approved = exp.StockReports.Count(r => r.BacktestedAlgoApproved),
            rejected = exp.StockReports.Count(r => r.ApprovalStatus == "REJECTED"),
            insufficient = exp.StockReports.Count(r => r.ApprovalStatus == "INSUFFICIENT EVIDENCE")
        }
    });
});

app.MapPost("/api/evolution/start", async ([FromQuery] bool? ifNotRunning, [FromBody] EvolutionConfig? config, IEvolutionEngineService evo, CancellationToken ct) =>
{
    var exp = await evo.StartExperimentAsync(config, ct, ifNotRunning ?? false);
    return Results.Ok(new { exp.ExperimentId, exp.LifecycleState, exp.StatusMessage, exp.IsRunning, exp.IsEliteRefresh });
});

app.MapPost("/api/evolution/refresh-elites", async ([FromQuery] bool? ifNotRunning, [FromQuery] int? maxAgeDays, [FromBody] EvolutionConfig? config, IEvolutionEngineService evo, CancellationToken ct) =>
{
    var exp = await evo.RefreshSavedElitesAsync(config, ct, ifNotRunning ?? false, maxAgeDays ?? 7);
    return Results.Ok(new { exp.ExperimentId, exp.LifecycleState, exp.StatusMessage, exp.IsRunning, exp.IsEliteRefresh, exp.SourceEliteExperimentId });
});

app.MapPost("/api/dashboard/refresh-cache", (IStockDataService stockService) =>
{
    stockService.InvalidateCaches();
    return Results.Ok(new { cleared = true });
});

// 2.12 Local 1999-2026 Historical Warehouse & Incremental Yahoo Delta Sync
app.MapGet("/api/historical/status", async (ILocalHistoricalDataStore store, CancellationToken ct) =>
{
    var manifest = await store.GetManifestAsync(ct);
    return Results.Ok(manifest);
});

app.MapPost("/api/historical/sync", async ([FromQuery] bool? force, ILocalHistoricalDataStore store, IUniverseDataService universe, CancellationToken ct) =>
{
    var symbols = universe.GetUniverseConstituents().Select(u => u.Symbol);
    var manifest = await store.SyncUniverseIncrementalAsync(symbols, forceDeltaSync: force ?? false, ct: ct);
    return Results.Ok(manifest);
});

app.MapGet("/api/historical/reconciliation/status", (IPostMarketReconciliationService recon) =>
{
    return Results.Ok(recon.GetStatus());
});

app.MapPost("/api/historical/reconciliation/run", (
    [FromQuery] bool? includeIntraday,
    IPostMarketReconciliationService recon,
    IHostApplicationLifetime lifetime) =>
{
    var cur = recon.GetStatus();
    if (cur.IsRunning)
    {
        return Results.Ok(new { started = false, isRunning = true, statusMessage = cur.StatusMessage });
    }
    bool incIntraday = includeIntraday ?? true;
    _ = Task.Run(() => recon.RunReconciliationNowAsync(incIntraday, lifetime.ApplicationStopping));
    return Results.Ok(new { started = true, isRunning = true, statusMessage = "Started post-market Daily EOD + 5m/15m intraday reconciliation..." });
});

// 2.13 Section 11-21 12-Gene Walk-Forward Nifty 500 Rule-Learning GA (RTX CUDA GPU + AVX2 SIMD)
app.MapGet("/api/evolution/rule-ga/latest", (INifty500RuleGaService ruleGa, IRuleGaAccelerator accel) =>
{
    return Results.Ok(new
    {
        isRunning = ruleGa.IsRunning,
        statusMessage = ruleGa.StatusMessage,
        computeDevice = accel.DeviceStatus,
        report = ruleGa.GetLatestReport()
    });
});

app.MapPost("/api/evolution/rule-ga/run", ([FromBody] Nifty500RuleGaConfig? config, INifty500RuleGaService ruleGa, IHostApplicationLifetime lifetime) =>
{
    if (ruleGa.IsRunning)
    {
        return Results.Ok(new { started = false, isRunning = true, statusMessage = ruleGa.StatusMessage });
    }
    var cfg = config ?? new Nifty500RuleGaConfig();
    _ = Task.Run(() => ruleGa.RunWalkForwardRuleGaAsync(cfg, lifetime.ApplicationStopping));
    return Results.Ok(new { started = true, isRunning = true, statusMessage = "Started 12-Gene Nifty 500 Walk-Forward Rule GA..." });
});

app.MapGet("/api/evolution/smart-money-ga/latest", async (
    [FromQuery] bool? refreshLive,
    ISmartMoneyGaService smGa,
    CancellationToken ct) =>
{
    var report = (!smGa.IsRunning && (refreshLive ?? true))
        ? await smGa.RefreshLiveOpportunitiesAsync(forceRefresh: false, ct)
        : smGa.GetLatestReport();
    return Results.Ok(new
    {
        isRunning = smGa.IsRunning,
        statusMessage = smGa.StatusMessage,
        report
    });
});

app.MapPost("/api/evolution/smart-money-ga/run", (
    ISmartMoneyGaService smGa,
    IHostApplicationLifetime lifetime) =>
{
    if (smGa.IsRunning)
    {
        return Results.Ok(new { started = false, isRunning = true, statusMessage = smGa.StatusMessage });
    }
    _ = Task.Run(() => smGa.RunSmartMoneyGaAsync(lifetime.ApplicationStopping));
    return Results.Ok(new { started = true, isRunning = true, statusMessage = "Started 4-Model Smart Money Early Detection GA..." });
});

app.MapGet("/api/screeners/breakout-support/latest", (IBreakoutSupportScreenerService screener) =>
{
    return Results.Ok(new
    {
        isRunning = screener.IsRunning,
        statusMessage = screener.StatusMessage,
        report = screener.GetLatestReport()
    });
});

app.MapPost("/api/screeners/breakout-support/run", (
    IBreakoutSupportScreenerService screener,
    IHostApplicationLifetime lifetime) =>
{
    if (screener.IsRunning)
    {
        return Results.Ok(new { started = false, isRunning = true, statusMessage = screener.StatusMessage });
    }
    _ = Task.Run(() => screener.RunScanAndValidateAsync(lifetime.ApplicationStopping));
    return Results.Ok(new { started = true, isRunning = true, statusMessage = "Scanning fresh anti-fizzle breakouts & long support coils across Nifty 500..." });
});

app.MapGet("/api/autotrade/report", (IAutoTradeTrackerService autoTrade) =>
{
    return Results.Ok(autoTrade.GetTrackingReport());
});

app.MapPost("/api/autotrade/execute-open", async (
    [FromQuery] bool? force,
    IAutoTradeTrackerService autoTrade,
    CancellationToken ct) =>
{
    var report = await autoTrade.ExecuteMarketOpenBuyNowAsync(force == true, ct);
    return Results.Ok(report);
});

app.MapPost("/api/autotrade/check-exits", async (
    IAutoTradeTrackerService autoTrade,
    CancellationToken ct) =>
{
    var report = await autoTrade.RefreshPricesAndCheckExitsAsync(ct);
    return Results.Ok(report);
});

app.MapPost("/api/autotrade/run-backtest", async (
    IAutoTradeTrackerService autoTrade,
    CancellationToken ct) =>
{
    var report = await autoTrade.RunHistorical5d5PctComparisonAsync(ct);
    return Results.Ok(report);
});

app.MapPost("/api/autotrade/toggle", async (
    [FromQuery] bool enabled,
    IAutoTradeTrackerService autoTrade,
    CancellationToken ct) =>
{
    var report = await autoTrade.SetAutoEnabledAsync(enabled, ct);
    return Results.Ok(report);
});

app.MapPost("/api/autotrade/config", async (
    [FromQuery] int holdDays,
    [FromQuery] decimal targetPct,
    IAutoTradeTrackerService autoTrade,
    CancellationToken ct) =>
{
    var report = await autoTrade.UpdateExitRuleAsync(holdDays, targetPct, ct);
    return Results.Ok(report);
});

app.MapPost("/api/portfolio/advise", async (
    [FromBody] PositionAdvisorRequest request,
    IPositionAdvisorService advisor,
    CancellationToken ct) =>
{
    var report = await advisor.AdvisePositionsAsync(request?.Positions ?? new List<PositionAdvisorInput>(), ct);
    return Results.Ok(report);
});

app.MapGet("/api/live/quotes", async (
    [FromQuery] string? symbols,
    ILiveMarketStreamService liveStream,
    CancellationToken ct) =>
{
    var list = (symbols ?? string.Empty)
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    var batch = await liveStream.FetchBatchQuotesAsync(list, sequence: 1, ct);
    return Results.Ok(batch);
});

app.MapGet("/api/live/intraday/{symbol}", async (
    string symbol,
    ILiveMarketStreamService liveStream,
    CancellationToken ct) =>
{
    var bars = await liveStream.FetchToday1mBarsAsync(symbol, ct);
    return Results.Ok(bars);
});

// =========================================================================
// ALGOTRADE SIGNALS + INSTANT WHATSAPP BUY/SELL/CUT-LOSS REMINDER ROUTES
// =========================================================================
app.MapGet("/api/algotrade/dashboard", async (
    [FromQuery] bool? refresh,
    IAlgoTradeEngineService algo,
    CancellationToken ct) =>
{
    var snap = await algo.GetDashboardSnapshotAsync(refresh == true, ct);
    return Results.Ok(snap);
});

app.MapPost("/api/algotrade/scan", async (
    [FromQuery] bool? autoSend,
    IAlgoTradeEngineService algo,
    CancellationToken ct) =>
{
    var snap = await algo.ScanAndAlertNowAsync(autoSend != false, ct);
    return Results.Ok(snap);
});

app.MapPost("/api/algotrade/check-reminders", async (
    [FromQuery] bool? autoSend,
    IAlgoTradeEngineService algo,
    CancellationToken ct) =>
{
    var snap = await algo.CheckPositionRemindersNowAsync(autoSend != false, ct);
    return Results.Ok(snap);
});

app.MapPost("/api/algotrade/config", async (
    [FromBody] WhatsAppSettingsUpdateRequest req,
    IAppSettingsService appSettings,
    IAlgoTradeEngineService algo,
    CancellationToken ct) =>
{
    await appSettings.SaveWhatsAppSettingsAsync(req ?? new WhatsAppSettingsUpdateRequest(), ct);
    var snap = await algo.ScanAndAlertNowAsync(allowAutoDispatch: false, ct);
    return Results.Ok(snap);
});

app.MapPost("/api/algotrade/test-whatsapp", async (
    IAlgoTradeEngineService algo,
    CancellationToken ct) =>
{
    var rec = await algo.SendTestWhatsAppAsync(ct);
    var snap = await algo.GetDashboardSnapshotAsync(false, ct);
    return Results.Ok(new { dispatch = rec, dashboard = snap });
});

app.MapPost("/api/algotrade/alert-buy/{symbol}", async (
    string symbol,
    IAlgoTradeEngineService algo,
    CancellationToken ct) =>
{
    var rec = await algo.SendBuyAlertForSymbolAsync(symbol, ct);
    var snap = await algo.GetDashboardSnapshotAsync(false, ct);
    return Results.Ok(new { dispatch = rec, dashboard = snap });
});

app.MapPost("/api/algotrade/positions/track", async (
    [FromBody] AlgoTradeTrackRequest req,
    IAlgoTradeEngineService algo,
    CancellationToken ct) =>
{
    var snap = await algo.TrackBoughtPositionAsync(req, ct);
    return Results.Ok(snap);
});

app.MapPost("/api/algotrade/positions/{id}/book-t1", async (
    string id,
    IAlgoTradeEngineService algo,
    CancellationToken ct) =>
{
    var snap = await algo.BookPartialT1Async(id, ct);
    return Results.Ok(snap);
});

app.MapPost("/api/algotrade/positions/{id}/lock-be", async (
    string id,
    IAlgoTradeEngineService algo,
    CancellationToken ct) =>
{
    var snap = await algo.LockBreakevenAsync(id, ct);
    return Results.Ok(snap);
});

app.MapPost("/api/algotrade/positions/{id}/close", async (
    string id,
    [FromQuery] string? reason,
    IAlgoTradeEngineService algo,
    CancellationToken ct) =>
{
    var snap = await algo.CloseTrackedPositionAsync(id, reason, ct);
    return Results.Ok(snap);
});

app.MapPost("/api/algotrade/positions/{id}/snooze", async (
    string id,
    [FromQuery] int? minutes,
    IAlgoTradeEngineService algo,
    CancellationToken ct) =>
{
    var snap = await algo.SnoozePositionRemindersAsync(id, minutes ?? 60, ct);
    return Results.Ok(snap);
});

app.MapPost("/api/algotrade/positions/{id}/resend-whatsapp", async (
    string id,
    IAlgoTradeEngineService algo,
    CancellationToken ct) =>
{
    var rec = await algo.ResendPositionReminderAsync(id, ct);
    var snap = await algo.GetDashboardSnapshotAsync(false, ct);
    return Results.Ok(new { dispatch = rec, dashboard = snap });
});

app.MapGet("/api/live/stream", async (
    HttpContext ctx,
    [FromQuery] string? symbols,
    ILiveMarketStreamService liveStream,
    CancellationToken ct) =>
{
    var list = (symbols ?? string.Empty)
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    ctx.Response.Headers.ContentType = "text/event-stream";
    ctx.Response.Headers.CacheControl = "no-cache";
    ctx.Response.Headers.Connection = "keep-alive";
    ctx.Response.Headers["X-Accel-Buffering"] = "no";

    var jsonOpts = new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase };
    int seq = 0;
    while (!ct.IsCancellationRequested)
    {
        seq++;
        try
        {
            var batch = await liveStream.FetchBatchQuotesAsync(list, seq, ct);
            string json = System.Text.Json.JsonSerializer.Serialize(batch, jsonOpts);
            await ctx.Response.WriteAsync($"event: tick\ndata: {json}\n\n", ct);
            await ctx.Response.Body.FlushAsync(ct);

            int delayMs = batch.KitePaidQuotesEnabled ? 1500 : 2800;
            await Task.Delay(delayMs, ct);
        }
        catch (OperationCanceledException)
        {
            break;
        }
        catch
        {
            try { await Task.Delay(3500, ct); } catch { break; }
        }
    }
});

app.MapPost("/api/evolution/pause", (IEvolutionEngineService evo) =>
{
    bool paused = evo.PauseCurrentExperiment();
    return Results.Ok(new { paused });
});

app.MapPost("/api/evolution/resume", async ([FromQuery] string? experimentId, IEvolutionEngineService evo, CancellationToken ct) =>
{
    bool resumed = await evo.ResumeExperimentAsync(experimentId, ct);
    return Results.Ok(new { resumed });
});

app.MapPost("/api/evolution/cancel", (IEvolutionEngineService evo) =>
{
    bool cancelled = evo.CancelCurrentExperiment();
    return Results.Ok(new { cancelled });
});

app.MapGet("/api/evolution/readiness", (IEvolutionEngineService evo) =>
{
    var exp = evo.GetCurrentExperiment();
    return Results.Ok(exp?.DataReadiness);
});

app.MapGet("/api/evolution/stocks", (IEvolutionEngineService evo) =>
{
    var exp = evo.GetCurrentExperiment();
    return Results.Ok(exp?.StockReports ?? new List<StockResearchReport>());
});

app.MapGet("/api/evolution/experiments", async (IEvolutionEngineService evo, CancellationToken ct) =>
{
    var list = await evo.ListExperimentsAsync(ct);
    return Results.Ok(list.Select(e => new
    {
        e.ExperimentId,
        e.StartedAtUtc,
        e.CompletedAtUtc,
        e.LifecycleState,
        e.CurrentGeneration,
        e.TotalGenerations,
        e.Config.PopulationSize,
        e.Config.Generations,
        mode = e.Config.Mode.ToString(),
        targetMarketRegime = e.Config.TargetMarketRegime,
        bestSummary = e.BestOverallGenome?.Summary,
        holdoutCagr = e.WalkForwardReport?.FinalHoldoutMetrics.PortfolioCagrPercent,
        holdoutSharpe = e.WalkForwardReport?.FinalHoldoutMetrics.PortfolioSharpeRatio,
        holdoutDd = e.WalkForwardReport?.FinalHoldoutMetrics.PortfolioMaxDrawdownPercent,
        pbo = e.WalkForwardReport?.ProbabilityOfBacktestOverfittingPercent,
        approvedStocks = e.StockReports.Count(r => r.BacktestedAlgoApproved)
    }));
});

app.MapGet("/api/evolution/approved", async (IEvolutionEngineService evo, CancellationToken ct) =>
{
    var registry = await evo.GetApprovedRegistryAsync(ct);
    return Results.Ok(registry);
});

// 1.5 Live Internet News Sentiment & Recent Financials Intelligence
app.MapGet("/api/stocks/{symbol}/intelligence", async (
    string symbol,
    [FromQuery] bool? refresh,
    IStockDataService stockService,
    CancellationToken ct) =>
{
    try
    {
        var report = await stockService.GetStockIntelligenceAsync(symbol, refresh ?? false, ct);
        return Results.Ok(report);
    }
    catch (Exception ex)
    {
        return Results.Problem(detail: ex.Message, title: "Failed to fetch stock intelligence");
    }
});

// 1.6 Explicit On-Demand Gemini AI Stock Analysis (ONLY runs when user clicks Gemini Analysis)
app.MapPost("/api/stocks/{symbol}/gemini-analysis", async (
    string symbol,
    [FromQuery] string? range,
    [FromQuery] string? regime,
    [FromQuery] bool? refresh,
    IStockDataService stockService,
    CancellationToken ct) =>
{
    try
    {
        var verdict = await stockService.RunGeminiStockAnalysisAsync(
            symbol,
            range ?? "1y",
            regime ?? "auto",
            refresh ?? false,
            ct);
        return Results.Ok(verdict);
    }
    catch (Exception ex)
    {
        return Results.Problem(detail: ex.Message, title: "Failed to run Gemini AI analysis");
    }
});

// 2.11 Unified Buy Conviction Rankings (combines Market Analysis + Entry Zones + Sectors + Evolution Lab + News/Financials + Position Sizing)
app.MapGet("/api/recommendations/today", async (
    [FromQuery] string? regime,
    [FromQuery] decimal? capital,
    [FromQuery] decimal? riskPct,
    [FromQuery] bool? refresh,
    IStockDataService stockService,
    CancellationToken ct) =>
{
    try
    {
        var result = await stockService.GetUnifiedBuyRankingsAsync(
            regime ?? "auto",
            capital ?? 500000m,
            riskPct ?? 1.0m,
            ct,
            forceRefresh: refresh ?? false);
        return Results.Ok(result);
    }
    catch (Exception ex)
    {
        return Results.Problem(detail: ex.Message, title: "Failed to build unified buy rankings");
    }
});

// 3. Search / Autocomplete
app.MapGet("/api/search", (string? q, IStockDataService stockService) =>
{
    var results = stockService.SearchSymbols(q ?? string.Empty);
    return Results.Ok(results);
});

// 4. Indian Market Status
app.MapGet("/api/market-status", () =>
{
    var nowIst = YahooFinanceMarketDataProvider.GetIstNow();

    // NSE trading hours: Mon-Fri 09:15 to 15:30 IST
    bool isWeekday = nowIst.DayOfWeek >= DayOfWeek.Monday && nowIst.DayOfWeek <= DayOfWeek.Friday;
    var marketOpen = new TimeSpan(9, 15, 0);
    var marketClose = new TimeSpan(15, 30, 0);
    bool isOpen = isWeekday && nowIst.TimeOfDay >= marketOpen && nowIst.TimeOfDay <= marketClose;

    return Results.Ok(new
    {
        Exchange = "NSE / BSE India",
        CurrentIstTime = nowIst.ToString("dd MMM yyyy, hh:mm:ss tt"),
        IsOpen = isOpen,
        Status = isOpen ? "MARKET OPEN (LIVE)" : "MARKET CLOSED",
        NextSession = isWeekday && nowIst.TimeOfDay < marketOpen ? "Opens Today at 09:15 AM IST" : "Regular Session: 09:15 - 15:30 IST"
    });
});

// 5. Multi-User Local Profile Persistence (Portfolio Positions, Risk Settings, Paper Trades, Journal & Alerts)
app.MapGet("/api/institutional-data/status", (IInstitutionalDataScraperService scraper) =>
{
    return Results.Ok(new
    {
        isSyncing = scraper.IsSyncing,
        statusMessage = scraper.StatusMessage,
        manifest = scraper.GetManifest()
    });
});

app.MapPost("/api/institutional-data/sync", async ([FromQuery] int? days, IInstitutionalDataScraperService scraper, CancellationToken ct) =>
{
    try
    {
        var manifest = await scraper.SyncAsync(Math.Clamp(days ?? 1050, 5, 1600), ct);
        return Results.Ok(manifest);
    }
    catch (Exception ex)
    {
        return Results.Problem(detail: ex.Message, title: "Failed to scrape NSE institutional archives");
    }
});

app.MapGet("/api/users", async (IUserProfilePersistenceService users, CancellationToken ct) =>
{
    var list = await users.ListUsersAsync(ct);
    return Results.Ok(list);
});

app.MapPost("/api/users/select", async ([FromBody] SelectUserRequest request, IUserProfilePersistenceService users, CancellationToken ct) =>
{
    if (request == null || string.IsNullOrWhiteSpace(request.Name))
    {
        return Results.BadRequest(new { error = "Please enter your name." });
    }
    try
    {
        var profile = await users.SelectOrCreateUserAsync(request.Name, ct);
        return Results.Ok(profile);
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapGet("/api/users/{userId}", async (string userId, IUserProfilePersistenceService users, CancellationToken ct) =>
{
    var profile = await users.GetUserAsync(userId, ct);
    return profile == null ? Results.NotFound() : Results.Ok(profile);
});

app.MapPut("/api/users/{userId}", async (string userId, [FromBody] UserProfileData data, IUserProfilePersistenceService users, CancellationToken ct) =>
{
    try
    {
        var saved = await users.SaveUserAsync(userId, data, ct);
        return Results.Ok(saved);
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

// 6. Gemini AI Configuration Settings (stored locally on disk in data/app_settings.json)
app.MapGet("/api/settings/ai", (IAppSettingsService settings) =>
{
    return Results.Ok(new
    {
        configured = settings.HasGeminiApiKey(),
        model = settings.GetGeminiModel(),
        source = settings.GetGeminiKeySource()
    });
});

app.MapPost("/api/settings/ai", async ([FromBody] GeminiSettingsRequest req, IAppSettingsService settings, IStockIntelligenceService intel, CancellationToken ct) =>
{
    await settings.SaveGeminiSettingsAsync(req?.ApiKey, req?.Model, ct);
    intel.InvalidateCache();
    return Results.Ok(new
    {
        configured = settings.HasGeminiApiKey(),
        model = settings.GetGeminiModel(),
        source = settings.GetGeminiKeySource()
    });
});

// 7. Zerodha Kite Connect v3 Broker Integration (Free Personal Tier: Orders, GTT, Holdings, Margins)
app.MapGet("/api/zerodha/status", (HttpRequest httpReq, IZerodhaKiteService kite) =>
{
    string origin = $"{httpReq.Scheme}://{httpReq.Host}";
    return Results.Ok(kite.GetStatus(origin));
});

app.MapPost("/api/zerodha/config", async (HttpRequest httpReq, [FromBody] ZerodhaConfigUpdateRequest req, IAppSettingsService settings, IZerodhaKiteService kite, CancellationToken ct) =>
{
    if (req == null) return Results.BadRequest(new { error = "Invalid Zerodha configuration payload." });
    await settings.SaveZerodhaConfigAsync(req, ct);
    string origin = $"{httpReq.Scheme}://{httpReq.Host}";
    return Results.Ok(kite.GetStatus(origin));
});

app.MapPost("/api/zerodha/disconnect", async (HttpRequest httpReq, IAppSettingsService settings, IZerodhaKiteService kite, CancellationToken ct) =>
{
    await settings.ClearZerodhaSessionAsync(ct);
    string origin = $"{httpReq.Scheme}://{httpReq.Host}";
    return Results.Ok(kite.GetStatus(origin));
});

app.MapGet("/api/zerodha/callback", async (HttpRequest httpReq, [FromQuery] string? request_token, [FromQuery] string? status, IZerodhaKiteService kite, CancellationToken ct) =>
{
    string origin = $"{httpReq.Scheme}://{httpReq.Host}";
    if (!string.Equals(status, "success", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(request_token))
    {
        return Results.Content(
            "<!DOCTYPE html><html><body style='font-family:sans-serif;background:#0b0e14;color:#f87171;padding:2rem;'>" +
            "<h2>Zerodha Login Cancelled or Failed</h2><p>No valid request_token was received. You can close this window and retry from BharatStock AI.</p>" +
            "<p><a href='/' style='color:#38bdf8;'>Return to BharatStock AI</a></p></body></html>",
            "text/html");
    }

    try
    {
        var session = await kite.ExchangeRequestTokenAsync(request_token, origin, ct);
        string safeUser = System.Net.WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(session.UserName) ? session.UserId : $"{session.UserName} ({session.UserId})");
        string html =
            "<!DOCTYPE html><html><body style='font-family:sans-serif;background:#0b0e14;color:#f1f5f9;padding:2rem;text-align:center;'>" +
            "<h2 style='color:#10b981;'>✓ Zerodha Kite Connected!</h2>" +
            $"<p>Signed in as <b>{safeUser}</b> for today's IST trading session.</p>" +
            "<p style='color:#94a3b8;'>Returning to BharatStock AI...</p>" +
            "<script>" +
            "if (window.opener && !window.opener.closed) { window.opener.postMessage({ type: 'zerodha-connected' }, '*'); setTimeout(() => window.close(), 900); }" +
            "else { setTimeout(() => { window.location.href = '/'; }, 1200); }" +
            "</script></body></html>";
        return Results.Content(html, "text/html");
    }
    catch (Exception ex)
    {
        string safeErr = System.Net.WebUtility.HtmlEncode(ex.Message);
        return Results.Content(
            "<!DOCTYPE html><html><body style='font-family:sans-serif;background:#0b0e14;color:#f87171;padding:2rem;'>" +
            $"<h2>Zerodha Token Exchange Failed</h2><p>{safeErr}</p>" +
            "<p><a href='/' style='color:#38bdf8;'>Return to BharatStock AI</a></p></body></html>",
            "text/html");
    }
});

app.MapGet("/api/zerodha/account", async (IZerodhaKiteService kite, CancellationToken ct) =>
{
    var overview = await kite.GetAccountOverviewAsync(ct);
    return Results.Ok(overview);
});

app.MapPost("/api/zerodha/orders", async ([FromBody] ZerodhaOrderRequest req, IZerodhaKiteService kite, CancellationToken ct) =>
{
    try
    {
        var result = await kite.PlaceOrderAsync(req, ct);
        return Results.Ok(result);
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

// 7.1 Kite Publisher Basket Payload (Official Zerodha Offsite Order Window — works with ZERO Static IP!)
app.MapPost("/api/zerodha/publisher-payload", ([FromBody] ZerodhaOrderRequest req, IZerodhaKiteService kite) =>
{
    try
    {
        var payload = kite.BuildPublisherPayload(req);
        return Results.Ok(payload);
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapPost("/api/zerodha/gtt", async ([FromBody] ZerodhaGttRequest req, IZerodhaKiteService kite, CancellationToken ct) =>
{
    try
    {
        var result = await kite.PlaceOcoGttAsync(req, ct);
        return Results.Ok(result);
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapPut("/api/zerodha/gtt/{triggerId:int}", async (int triggerId, [FromBody] ZerodhaGttRequest req, IZerodhaKiteService kite, CancellationToken ct) =>
{
    try
    {
        var result = await kite.ModifyOcoGttAsync(triggerId, req, ct);
        return Results.Ok(result);
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapDelete("/api/zerodha/gtt/{triggerId:int}", async (int triggerId, IZerodhaKiteService kite, CancellationToken ct) =>
{
    try
    {
        bool ok = await kite.DeleteGttAsync(triggerId, ct);
        return Results.Ok(new { deleted = ok, triggerId });
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

// 8. Daily Top Gainers & Losers Recorder, Pattern Discovery & Next-Day Mover Predictor
app.MapGet("/api/movers/dashboard", async (
    [FromQuery] bool? refresh,
    IDailyMoversPatternService movers,
    CancellationToken ct) =>
{
    try
    {
        var snap = (refresh ?? false)
            ? await movers.RecordTodayAndAnalyzeAsync(overlayLiveQuotes: true, ct)
            : await movers.GetDashboardAsync(recordIfMissing: true, ct);
        return Results.Ok(snap);
    }
    catch (Exception ex)
    {
        return Results.Problem(detail: ex.Message, title: "Failed to load Daily Movers dashboard");
    }
});

app.MapPost("/api/movers/record", async (
    [FromQuery] bool? live,
    IDailyMoversPatternService movers,
    CancellationToken ct) =>
{
    try
    {
        var snap = await movers.RecordTodayAndAnalyzeAsync(overlayLiveQuotes: live ?? true, ct);
        return Results.Ok(snap);
    }
    catch (Exception ex)
    {
        return Results.Problem(detail: ex.Message, title: "Failed to record today's movers");
    }
});

app.MapGet("/api/movers/history.json", async (IDailyMoversPatternService movers, CancellationToken ct) =>
{
    var history = await movers.GetPersistedHistoryAsync(ct);
    return Results.Ok(history);
});

// 9. Strict Classical Wyckoff Screener (Best Buy -> Least Ready, zero loosened criteria)
app.MapGet("/api/wyckoff/screener", async (
    [FromQuery] bool? refresh,
    IWyckoffScreenerService wyckoff,
    CancellationToken ct) =>
{
    try
    {
        var report = await wyckoff.ScanStrictWyckoffAsync(forceRefresh: refresh ?? false, ct);
        return Results.Ok(report);
    }
    catch (Exception ex)
    {
        return Results.Problem(detail: ex.Message, title: "Failed to run strict Wyckoff screener");
    }
});

// 10. 8-Profile Autonomous 5-Day Strategy Arena (Wyckoff vs SmartMoney+Wyckoff vs K12 vs Tomorrow Gainers · Open+30m vs Close-30m)
app.MapGet("/api/arena/report", async (IStrategyArenaService arena, CancellationToken ct) =>
{
    var report = await arena.RefreshLiveMarkToMarketAsync(ct);
    return Results.Ok(report);
});

app.MapPost("/api/arena/cycle", async (
    [FromQuery] bool? allowEntries,
    IStrategyArenaService arena,
    CancellationToken ct) =>
{
    try
    {
        var report = await arena.RunArenaCycleAsync(allowNewEntries: allowEntries ?? true, ct);
        return Results.Ok(report);
    }
    catch (Exception ex)
    {
        return Results.Problem(detail: ex.Message, title: "Failed to run Strategy Arena cycle");
    }
});

app.MapGet("/api/arena/attribution", async (
    [FromQuery] string? profileId,
    [FromQuery] bool? includeOpen,
    IStrategyArenaService arena,
    CancellationToken ct) =>
{
    try
    {
        var report = await arena.BuildSquaredOffAttributionReportAsync(profileId, includeOpen ?? false, ct);
        return Results.Ok(report);
    }
    catch (Exception ex)
    {
        return Results.Problem(detail: ex.Message, title: "Failed to build Nifty-regime attribution report");
    }
});

app.MapGet("/api/arena/export/csv", async (
    [FromQuery] string? profileId,
    [FromQuery] bool? includeOpen,
    IStrategyArenaService arena,
    CancellationToken ct) =>
{
    try
    {
        string csv = await arena.ExportSquaredOffReportCsvAsync(profileId, includeOpen ?? false, ct);
        string slug = string.IsNullOrWhiteSpace(profileId) ? "all_profiles" : profileId.Replace(" ", "_");
        string fileName = $"bharatstock_squared_off_nifty_report_{slug}_{YahooFinanceMarketDataProvider.GetIstNow():yyyy-MM-dd}.csv";
        var utf8Bom = System.Text.Encoding.UTF8.GetPreamble();
        var bodyBytes = System.Text.Encoding.UTF8.GetBytes(csv);
        var fullBytes = new byte[utf8Bom.Length + bodyBytes.Length];
        Buffer.BlockCopy(utf8Bom, 0, fullBytes, 0, utf8Bom.Length);
        Buffer.BlockCopy(bodyBytes, 0, fullBytes, utf8Bom.Length, bodyBytes.Length);
        return Results.File(fullBytes, "text/csv; charset=utf-8", fileName);
    }
    catch (Exception ex)
    {
        return Results.Problem(detail: ex.Message, title: "Failed to export CSV report");
    }
});

app.MapGet("/api/arena/export/html", async (
    [FromQuery] string? profileId,
    [FromQuery] bool? includeOpen,
    IStrategyArenaService arena,
    CancellationToken ct) =>
{
    try
    {
        string html = await arena.ExportSquaredOffReportHtmlAsync(profileId, includeOpen ?? false, ct);
        return Results.Content(html, "text/html; charset=utf-8");
    }
    catch (Exception ex)
    {
        return Results.Problem(detail: ex.Message, title: "Failed to export HTML report");
    }
});

app.Run();

public sealed class GeminiSettingsRequest
{
    public string? ApiKey { get; set; }
    public string? Model { get; set; }
}
