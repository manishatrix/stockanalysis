using IndianStockAnalyzer.Models;
using IndianStockAnalyzer.Services;
using Microsoft.AspNetCore.Mvc;

var builder = WebApplication.CreateBuilder(args);

// Register Market Data Adapter, Analysis, Risk Sizing & Backtesting Services
builder.Services.AddHttpClient("MarketData", client =>
{
    client.Timeout = TimeSpan.FromSeconds(15);
});
builder.Services.AddSingleton<IMarketDataProvider, YahooFinanceMarketDataProvider>();
builder.Services.AddSingleton<ITechnicalAnalysisService, TechnicalAnalysisService>();
builder.Services.AddSingleton<IPositionSizingService, PositionSizingService>();
builder.Services.AddSingleton<IUniverseAlgoOptimizerService, UniverseAlgoOptimizerService>();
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
