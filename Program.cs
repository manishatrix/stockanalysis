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
builder.Services.AddSingleton<IEvolutionReportingService, EvolutionReportingService>();
builder.Services.AddSingleton<IEvolutionEngineService, EvolutionEngineService>();

builder.Services.AddSingleton<IStockDataService, StockDataService>();
builder.Services.AddSingleton<IBacktestService, BacktestService>();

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
app.UseStaticFiles();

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

app.MapPost("/api/evolution/start", async ([FromBody] EvolutionConfig? config, IEvolutionEngineService evo, CancellationToken ct) =>
{
    var exp = await evo.StartExperimentAsync(config, ct);
    return Results.Ok(new { exp.ExperimentId, exp.LifecycleState, exp.StatusMessage });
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

// 2.11 Unified Buy Conviction Rankings (combines Market Analysis + Entry Zones + Sectors + Evolution Lab + Position Sizing)
app.MapGet("/api/recommendations/today", async (
    [FromQuery] string? regime,
    [FromQuery] decimal? capital,
    [FromQuery] decimal? riskPct,
    IStockDataService stockService,
    CancellationToken ct) =>
{
    try
    {
        var result = await stockService.GetUnifiedBuyRankingsAsync(
            regime ?? "auto",
            capital ?? 500000m,
            riskPct ?? 1.0m,
            ct);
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

app.Run();
